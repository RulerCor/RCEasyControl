using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

internal static class TaskbarButtons
{
    internal enum Result
    {
        Unavailable, // Nothing was dispatched. Includes a busy worker, unsupported UIA, or a probe timeout.
        Ambiguous,   // More than one visible match in the preferred area. Nothing was dispatched.
        Invoked,     // InvokePattern.Invoke returned. The shell's resulting action has not been verified.
        Uncertain,   // Dispatch was committed and may have taken effect. The caller must not retry automatically.
        Canceled     // Cancellation won before dispatch.
    }

    internal enum Surface { Other, ModernTask, LegacyTask, ModernTray, LegacyTray }

    internal readonly struct Button
    {
        internal readonly Surface Surface;
        internal readonly string Name, Id;
        internal readonly bool Visible, Enabled;

        internal Button(Surface surface, string name, string id, bool visible = true, bool enabled = true)
        {
            Surface = surface;
            Name = name;
            Id = id;
            Visible = visible;
            Enabled = enabled;
        }
    }

    static readonly Dispatcher Worker = new Dispatcher(TimeSpan.FromSeconds(3));
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static readonly Regex Space = new Regex(@"\s+", RegexOptions.CultureInvariant);
    const string TaskStatus = @"(?:[1-9][0-9]{0,3} running windows?|[1-9][0-9]{0,3} ?个(?:正在)?运行的窗口|[1-9][0-9]{0,3} ?个窗口正在运行|[1-9][0-9]{0,3} ?個(?:正在)?執行的視窗|pinned|not running|已固定|未运行|未執行)";
    const string TrayStatus = @"(?:[1-9][0-9]{0,3} (?:new|unread) messages?|[1-9][0-9]{0,3} ?条(?:未读|新)消息|[1-9][0-9]{0,3} ?則(?:未讀|新)訊息)";
    static readonly Regex TaskDecoration = Decoration(TaskStatus);
    static readonly Regex TrayDecoration = Decoration(TrayStatus);
    static readonly Dictionary<string, string> AppIds = new Dictionary<string, string>(Names)
    {
        ["Microsoft.Windows.Explorer"] = "explorer",
        ["Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"] = "notepad",
        ["Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"] = "calculator",
        ["Microsoft.WindowsTerminal_8wekyb3d8bbwe!App"] = "windowsterminal",
        ["Microsoft.MSPaint_8wekyb3d8bbwe!Microsoft.MSPaint"] = "paint",
        ["Microsoft.Office.WINWORD.EXE.15"] = "winword",
        ["Microsoft.Office.EXCEL.EXE.15"] = "excel",
        ["Microsoft.Office.POWERPNT.EXE.15"] = "powerpnt",
        ["Tencent.WeChat"] = "wechat",
        ["Tencent.Weixin"] = "weixin",
        ["Tencent.WXWork"] = "wxwork",
        ["Tencent.WeCom"] = "wecom",
        ["Tencent.QQ"] = "qq",
        ["Tencent.QQNT"] = "qqnt",
        ["WeChat"] = "wechat",
        ["Weixin"] = "weixin",
        ["WXWork"] = "wxwork",
        ["WeCom"] = "wecom",
        ["Telegram.TelegramDesktop"] = "telegram",
        ["Microsoft.VisualStudioCode"] = "code",
        ["Chrome"] = "chrome",
        ["MSEdge"] = "msedge"
    };

    internal static Task<Result> InvokeAsync(string name, CancellationToken token, bool trayOnly = false)
    {
        if (token.IsCancellationRequested)
            return Task.FromResult(Result.Canceled);
        name = AppName(Normalize(name));
        if (!AllowedName(name))
            return Task.FromResult(Result.Unavailable);

        // Scope enumeration to the caller's desktop, including an inactive PrivateRun desktop.
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop == IntPtr.Zero ? Task.FromResult(Result.Unavailable) :
            Worker.Run(token, request => ScanAndInvoke(desktop, name, trayOnly, request));
    }

    static Regex Decoration(string status) => new Regex(
        @"\A(?<app>.+?)(?:\s+[-\u2013\u2014]\s+" + status + @"|\s*\(" + status + @"\))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static string Normalize(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 256)
            return "";
        try { return Space.Replace(value.Normalize(NormalizationForm.FormKC), " ").Trim(); }
        catch (ArgumentException) { return ""; }
    }

    static string AppName(string value) => Names.Equals(value, "WeChat Work") ? "wecom" : value;

    internal static bool AllowedName(string name) => TargetResolver.RecognizedApp(name) &&
        !TargetResolver.SameApplication(name, "systemsettings");

    static bool IsTray(Surface surface) => surface == Surface.ModernTray || surface == Surface.LegacyTray;

    static string Caption(Button button, out bool decorated)
    {
        bool tray = IsTray(button.Surface);
        string caption = button.Name;
        if (tray && caption != null && caption.Length <= 256)
            caption = caption.Replace("\r\n", "\n").Replace("\n", " - ");
        string name = Normalize(caption);
        var match = (tray ? TrayDecoration : TaskDecoration).Match(name);
        decorated = match.Success;
        return AppName(decorated ? match.Groups["app"].Value.TrimEnd() : name);
    }

    static bool Matches(string name, Button button)
    {
        return button.Visible && button.Surface != Surface.Other &&
            (TargetResolver.SameApplication(name, Caption(button, out _)) ||
             (!IsTray(button.Surface) && HasAppId(name, button.Id)));
    }

    // Count every visible contender in the chosen area, including disabled buttons and those lacking InvokePattern.
    internal static int Choose(string name, IReadOnlyList<Button> buttons, bool trayOnly, out bool ambiguous)
    {
        name = AppName(name);
        int task = -1, tray = -1;
        bool multipleTasks = false, multipleTray = false;
        for (int i = 0; i < buttons.Count; i++)
        {
            Button button = buttons[i];
            bool isTray = IsTray(button.Surface);
            if ((trayOnly && !isTray) || !Matches(name, button))
                continue;
            if (isTray)
            {
                multipleTray |= tray >= 0;
                tray = i;
            }
            else
            {
                multipleTasks |= task >= 0;
                task = i;
            }
        }
        ambiguous = task >= 0 ? multipleTasks : multipleTray;
        return ambiguous ? -1 : task >= 0 ? task : tray;
    }

    internal static bool CanInvoke(string name, Button button)
    {
        if (!button.Enabled || !button.Visible || button.Surface == Surface.Other ||
            !TargetResolver.SameApplication(name, Caption(button, out bool decorated)))
            return false;
        if (IsTray(button.Surface))
            return true;
        if (HasAppIdPrefix(button.Id))
            return HasAppId(name, button.Id);

        // The legacy task-list proxy can lack AppUserModelID. Require a shell
        // group/pin status to distinguish its app caption from a bare window title.
        return button.Surface == Surface.LegacyTask && decorated;
    }

    const string AppIdPrefix = "Appid: ";
    static bool HasAppIdPrefix(string id) => id != null && id.StartsWith(AppIdPrefix, StringComparison.OrdinalIgnoreCase);

    static bool HasAppId(string name, string id)
    {
        if (!HasAppIdPrefix(id) || id.Length > 1024)
            return false;
        string identity = id.Substring(AppIdPrefix.Length);
        if (AppIds.TryGetValue(identity, out string alias))
            return TargetResolver.SameApplication(name, alias);

        // Implicit shell AppUserModelIDs can be full executable paths. An arbitrary ID
        // or a browser/PWA ID is insufficient even when its visible caption matches.
        if (identity.Length < 8 || identity[1] != ':' || identity[2] != '\\' ||
            !identity.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return Names.Equals(Path.GetFullPath(identity), identity) &&
                TargetResolver.SameApplication(name, Path.GetFileNameWithoutExtension(identity));
        }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    // There is one MTA worker slot. A provider that never comes back retains the slot.
    // Timing out the caller cannot free it or let a second provider call start.
    internal sealed class Dispatcher
    {
        readonly TimeSpan timeout;
        int busy;

        internal Dispatcher(TimeSpan timeout) { this.timeout = timeout; }

        internal async Task<Result> Run(CancellationToken token, Func<Request, Result> work)
        {
            if (token.IsCancellationRequested)
                return Result.Canceled;
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
                return Result.Unavailable;

            var request = new Request(token, timeout);
            using (token.Register(request.Stop))
            using (var timer = new Timer(_ => request.Stop(), null, timeout, Timeout.InfiniteTimeSpan))
            {
                try
                {
                    var thread = new Thread(() =>
                    {
                        Result result = Result.Unavailable;
                        try
                        {
                            if (request.Active)
                                result = work(request);
                        }
                        catch (Exception)
                        {
                            // A stale shell/provider can fail at any point in the probe.
                        }
                        finally
                        {
                            Volatile.Write(ref busy, 0);
                            request.Complete(result);
                        }
                    }) { IsBackground = true, Name = "RCEasyControl Taskbar UIA" };
                    thread.SetApartmentState(ApartmentState.MTA);
                    thread.Start();
                }
                catch (Exception)
                {
                    Volatile.Write(ref busy, 0);
                    request.Complete(Result.Unavailable);
                }
                return await request.Completion.ConfigureAwait(false);
            }
        }
    }

    internal sealed class Request
    {
        const int Probing = 0, Committed = 1, CompleteState = 2;
        readonly CancellationToken token;
        readonly long deadline;
        readonly TaskCompletionSource<Result> completion =
            new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        int state;

        internal Request(CancellationToken token, TimeSpan timeout)
        {
            this.token = token;
            deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        }

        bool WithinDeadline => Stopwatch.GetTimestamp() < deadline;
        internal bool Active => Volatile.Read(ref state) == Probing && !token.IsCancellationRequested && WithinDeadline;
        internal Task<Result> Completion => completion.Task;
        Result Stopped => token.IsCancellationRequested ? Result.Canceled : Result.Unavailable;

        internal void Stop() => Complete(Stopped);

        internal void Complete(Result result)
        {
            int previous = Interlocked.Exchange(ref state, CompleteState);
            if (previous == CompleteState)
                return;
            if (previous == Committed && result != Result.Invoked)
                result = Result.Uncertain;
            if (previous == Probing && (token.IsCancellationRequested || !WithinDeadline))
                result = Stopped;
            completion.TrySetResult(result);
        }

        internal Result Invoke(Action invoke)
        {
            // All UIA reads and pattern acquisition precede the commit point.
            // A provider already entered by Invoke can finish after the caller returns.
            if (!Active || Interlocked.CompareExchange(ref state, Committed, Probing) != Probing)
                return Stopped;
            if (token.IsCancellationRequested || !WithinDeadline || Volatile.Read(ref state) != Committed)
            {
                Interlocked.CompareExchange(ref state, Probing, Committed);
                return Stopped;
            }
            invoke();
            return Result.Invoked;
        }
    }

    sealed class Bar
    {
        internal readonly IntPtr Handle;
        internal readonly uint Pid, Thread;
        readonly string windowClass;

        internal Bar(IntPtr hwnd, string windowClass)
        {
            Handle = hwnd;
            this.windowClass = windowClass;
            Thread = GetWindowThreadProcessId(hwnd, out Pid);
        }

        internal bool Owns(IntPtr hwnd) => hwnd != IntPtr.Zero && GetAncestor(hwnd, 2) == Handle &&
            GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid == Pid;

        internal bool Current => Thread != 0 && Owns(Handle) && GetWindowThreadProcessId(Handle, out _) == Thread &&
            WindowClass(Handle) == windowClass;
    }

    static Result ScanAndInvoke(IntPtr desktop, string name, bool trayOnly, Request request)
    {
        var bars = new List<Bar>();
        Bar primary = null;
        bool enumerated = EnumDesktopWindows(desktop, (hwnd, _) =>
        {
            if (!request.Active || bars.Count >= 32)
                return false;
            string cls = WindowClass(hwnd);
            if (cls != "Shell_TrayWnd" && cls != "Shell_SecondaryTrayWnd")
                return true;
            var bar = new Bar(hwnd, cls);
            if (cls == "Shell_TrayWnd")
            {
                if (primary != null)
                    return false;
                primary = bar;
            }
            bars.Add(bar);
            return true;
        }, IntPtr.Zero);
        if (!enumerated || primary == null || !primary.Current || !request.Active)
            return Result.Unavailable;

        using (var explorer = OpenProcess(0x1000, false, primary.Pid)) // PROCESS_QUERY_LIMITED_INFORMATION
        {
            if (!IsExplorer(explorer))
                return Result.Unavailable;

            var buttons = new List<Button>();
            var elements = new List<Tuple<Bar, AutomationElement, AutomationElement>>();
            var filter = new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, (int)primary.Pid),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
            foreach (Bar bar in bars)
            {
                if (!request.Active || !bar.Current || bar.Pid != primary.Pid)
                    return Result.Unavailable;
                if (!VisibleWindow(bar.Handle))
                    continue;
                var root = AutomationElement.FromHandle(bar.Handle);
                if (root.Current.ProcessId != bar.Pid || (IntPtr)root.Current.NativeWindowHandle != bar.Handle)
                    return Result.Unavailable;
                var cache = new CacheRequest();
                cache.Add(AutomationElement.NameProperty);
                cache.Add(AutomationElement.AutomationIdProperty);
                cache.Add(AutomationElement.ClassNameProperty);
                cache.Add(AutomationElement.IsEnabledProperty);

                AutomationElementCollection found;
                using (cache.Activate())
                    found = root.FindAll(TreeScope.Descendants, filter);
                if (!request.Active || found.Count > 512)
                    return Result.Unavailable;
                foreach (AutomationElement element in found)
                {
                    if (!request.Active)
                        return Result.Unavailable;
                    var cached = element.Cached;
                    var label = new Button(Surface.ModernTask, cached.Name, cached.AutomationId);
                    var trayLabel = new Button(Surface.ModernTray, cached.Name, cached.AutomationId);
                    if (!Matches(name, trayLabel) && (trayOnly || !Matches(name, label)))
                        continue;
                    Surface surface = ReadSurface(bar, root, element, cached.ClassName, cached.AutomationId, request);
                    var button = new Button(surface, cached.Name, cached.AutomationId, enabled: cached.IsEnabled);
                    if (!Matches(name, button) || (trayOnly && !IsTray(surface)))
                        continue;
                    buttons.Add(button);
                    elements.Add(Tuple.Create(bar, root, element));
                }
            }

            int index = Choose(name, buttons, trayOnly, out bool ambiguous);
            if (ambiguous)
                return Result.Ambiguous;
            if (index < 0 || !CanInvoke(name, buttons[index]) || !request.Active)
                return Result.Unavailable;

            var (owner, ownerRoot, target) = elements[index];
            if (!target.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern) ||
                !(pattern is InvokePattern invoke) || !request.Active)
                return Result.Unavailable;

            // Re-read the selected UIA node and its ancestry after acquiring the pattern.
            // The UIA tree can change while enumerating, and the provider can discard a stale node.
            var current = target.Current;
            string id = current.AutomationId;
            var checkedSurface = ReadSurface(owner, ownerRoot, target, current.ClassName, id, request);
            if (checkedSurface == Surface.Other || !request.Active)
                return Result.Unavailable;
            bool visible = target.GetCurrentPropertyValue(AutomationElement.IsOffscreenProperty, true) is bool offscreen && !offscreen;
            bool enabled = target.GetCurrentPropertyValue(AutomationElement.IsEnabledProperty, true) is bool operable && operable;
            var fresh = new Button(checkedSurface, current.Name, id, visible, enabled);
            if (!request.Active || !owner.Current || !VisibleWindow(owner.Handle) || !IsExplorer(explorer) ||
                current.ControlType != ControlType.Button || fresh.Surface != buttons[index].Surface ||
                !Names.Equals(id, buttons[index].Id) || !CanInvoke(name, fresh))
                return Result.Unavailable;
            return request.Invoke(invoke.Invoke);
        }
    }

    static Surface ReadSurface(Bar bar, AutomationElement root, AutomationElement button, string cls, string id, Request request)
    {
        var walker = TreeWalker.RawViewWalker;
        IntPtr container = IntPtr.Zero;
        var item = button;
        for (int depth = 0; depth < 24 && request.Active && item != null; depth++)
        {
            var info = item.Current;
            var hwnd = (IntPtr)info.NativeWindowHandle;
            if (info.ProcessId != bar.Pid || (hwnd != IntPtr.Zero && (!bar.Owns(hwnd) || !IsWindowVisible(hwnd))))
                return Surface.Other;
            if (Automation.Compare(item, root))
            {
                Surface modern = ClassifyModern(cls, id);
                return modern != Surface.Other ? modern : LegacySurface(bar, container);
            }
            // The virtual buttons in the legacy proxies are direct children of their native control.
            if (depth == 1)
                container = hwnd;
            item = walker.GetParent(item);
        }
        return Surface.Other;
    }

    internal static Surface ClassifyModern(string cls, string id)
    {
        if (cls == "TaskListButton" || cls == "Taskbar.TaskListButton" || cls == "Taskbar.TaskListButtonAutomationPeer")
            return Surface.ModernTask;
        if (id == "NotifyItemIcon" && (cls == "NotifyIconView" || cls == "SystemTray.NotifyIconView" ||
            cls == "SystemTray.NotifyIconViewAutomationPeer" || cls == "SystemTray.IconView" || cls == "IconView"))
            return Surface.ModernTray;
        return Surface.Other;
    }

    static Surface LegacySurface(Bar bar, IntPtr container)
    {
        string parent = WindowClass(container);
        if (parent == "MSTaskListWClass")
            return Surface.LegacyTask;
        if (parent == "ToolbarWindow32")
        {
            IntPtr pager = GetParent(container);
            IntPtr area = GetParent(pager);
            if (bar.Owns(pager) && bar.Owns(area) && WindowClass(pager) == "SysPager" && WindowClass(area) == "TrayNotifyWnd")
                return Surface.LegacyTray;
        }
        return Surface.Other;
    }

    internal static bool IsExplorerPath(string windowsDirectory, string image) =>
        !string.IsNullOrEmpty(windowsDirectory) && Names.Equals(Path.Combine(windowsDirectory, "explorer.exe"), image);

    static bool IsExplorer(SafeProcessHandle process)
    {
        if (process.IsInvalid)
            return false;
        var windows = new StringBuilder(260);
        uint size = GetSystemWindowsDirectory(windows, (uint)windows.Capacity);
        if (size == 0 || size >= windows.Capacity)
            return false;
        var image = new StringBuilder(32768);
        int length = image.Capacity;
        return QueryFullProcessImageName(process, 0, image, ref length) &&
            IsExplorerPath(windows.ToString(), image.ToString());
    }

    static string WindowClass(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "";
        var text = new StringBuilder(256);
        return GetClassName(hwnd, text, text.Capacity) > 0 ? text.ToString() : "";
    }

    static bool VisibleWindow(IntPtr hwnd) => IsWindowVisible(hwnd) &&
        DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked == 0; // DWMWA_CLOAKED

    delegate bool EnumWindowProc(IntPtr hwnd, IntPtr data);

    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr desktop, EnumWindowProc callback, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder text, int capacity);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetSystemWindowsDirectory(StringBuilder text, uint capacity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
}
