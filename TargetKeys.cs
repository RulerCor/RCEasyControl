using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static partial class TargetKeys
{
    const string Unsupported = "不支持这个键或组合键。";
    const string Changed = "目标窗口或观察到的控件已变化，请重新观察。";
    const string ForegroundChanged = "窗口或焦点已切换，键盘操作已停止。";
    const string TookOver = "检测到新的输入，已停止快捷键操作。";
    const string Unknown = "键盘操作可能已送达，结果未核实。请重新读取，勿重复执行。";
    const int EsMultiline = 0x4, EsPassword = 0x20, WsChild = 0x40000000;
    const int EmGetSel = 0xB0, EmSetSel = 0xB1, EmGetPasswordChar = 0xD2;
    const int WmGetTextLength = 0xE, WmCommand = 0x111;
    const uint SendFlags = 0x23;
    const int MessageTimeout = 300;

    static readonly HashSet<IntPtr> Active = new HashSet<IntPtr>();
    static readonly Dictionary<string, string> KeyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = "A",
        ["F"] = "F",
        ["G"] = "G",
        ["F3"] = "F3",
        ["F6"] = "F6",
        ["Home"] = "Home",
        ["Pos1"] = "Home",
        ["行首"] = "Home",
        ["End"] = "End",
        ["行尾"] = "End",
    };

    internal static string Normalize(string keys)
    {
        Desktop.Require(!string.IsNullOrWhiteSpace(keys) && keys.Length <= 48, Unsupported);
        string[] parts;
        try
        {
            parts = keys.Normalize(NormalizationForm.FormKC).Split('+');
        }
        catch (ArgumentException) { throw new InvalidOperationException(Unsupported); }
        bool ctrl = false, shift = false;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].Trim().ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                case "控制":
                    Desktop.Require(!ctrl, Unsupported);
                    ctrl = true;
                    break;
                case "SHIFT":
                case "换挡":
                    Desktop.Require(!shift, Unsupported);
                    shift = true;
                    break;
                default:
                    throw new InvalidOperationException(Unsupported);
            }
        }
        Desktop.Require(KeyNames.TryGetValue(parts[parts.Length - 1].Trim(), out string key), Unsupported);
        string chord = (ctrl ? "Ctrl+" : "") + (shift ? "Shift+" : "") + key;
        Desktop.Require(IsEditKey(chord) || IsAppKey(chord), Unsupported);
        return chord;
    }

    internal static bool IsEditKey(string chord) => chord == "Ctrl+A" ||
        chord.EndsWith("Home", StringComparison.Ordinal) || chord.EndsWith("End", StringComparison.Ordinal);

    static bool IsAppKey(string chord) => chord == "Ctrl+F" || chord == "Ctrl+Shift+F" || chord == "Ctrl+G" ||
        chord == "F3" || chord == "Shift+F3" || chord == "Ctrl+F6" || chord == "Ctrl+Shift+F6";

    // A binding comes from a trusted local catalog, never from a recipe, model, or remote caller.
    internal sealed class Registration
    {
        internal readonly string Chord, ImagePath, WindowClass, ButtonName;
        internal readonly int ButtonId;

        internal Registration(string keys, string imagePath, string windowClass, int buttonId, string buttonName)
        {
            Chord = Normalize(keys);
            Desktop.Require(IsAppKey(Chord) && buttonId > 0 && buttonId <= ushort.MaxValue &&
                !string.IsNullOrWhiteSpace(windowClass) && !string.IsNullOrWhiteSpace(buttonName) &&
                !Runbook.IsRisk(buttonName), "快捷键登记无效或涉及敏感操作。");
            Desktop.Require(!string.IsNullOrWhiteSpace(imagePath) && Path.IsPathRooted(imagePath) &&
                Path.GetPathRoot(imagePath).Length > 2, "快捷键登记需要应用的完整路径。");
            ImagePath = Path.GetFullPath(imagePath);
            WindowClass = windowClass;
            ButtonId = buttonId;
            ButtonName = buttonName;
        }
    }

    internal readonly struct SelectionReceipt
    {
        internal readonly int Start, End;
        internal SelectionReceipt(int start, int end)
        {
            Start = start;
            End = end;
        }
    }

    internal readonly struct ShortcutReceipt
    {
        internal readonly bool FocusChanged;
        internal ShortcutReceipt(bool focusChanged)
        {
            FocusChanged = focusChanged;
        }
    }

    internal sealed class Uncertain : Exception
    {
        internal Uncertain(Exception cause) : base(Unknown, cause) { }
    }

    sealed class Operation : IDisposable
    {
        internal readonly Target Target;
        internal readonly Frame Frame;
        readonly uint thread;
        readonly string windowClass;

        internal Operation(Frame frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CheckFrame(frame);
            Frame = frame;
            var original = frame.View.target;
            Target = new Target { H = original.H, Pid = original.Pid, Start = original.Start, Title = original.Title, Exe = original.Exe };
            Desktop.Require(Target.Pid > 0 && Target.Pid != GetCurrentProcessId(), "请选择其他应用的窗口。");
            Target.Check();
            thread = Native.GetWindowThreadProcessId(Target.H, out int pid);
            Desktop.Require(thread != 0 && pid == Target.Pid, Changed);
            windowClass = ClassName(Target.H);
            lock (Active)
                Desktop.Require(Active.Add(Target.H), "此窗口已有键盘操作正在等待或执行。");
        }

        public void Dispose()
        {
            lock (Active)
                Active.Remove(Target.H);
        }

        internal void CheckRoot(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CheckFrame(Frame);
            var original = Frame.View.target;
            Desktop.Require(original.H == Target.H && original.Pid == Target.Pid && original.Start == Target.Start, Changed);
            Target.Check();
            Desktop.Require(Native.GetWindowThreadProcessId(Target.H, out int pid) == thread && pid == Target.Pid &&
                ClassName(Target.H) == windowClass && IsWindowEnabled(Target.H), Changed);
            var popup = GetLastActivePopup(Target.H);
            Desktop.Require(GetWindow(Target.H, 4) == IntPtr.Zero &&
                (popup == Target.H || !Native.IsWindowVisible(popup)), "请先处理目标窗口的弹窗。");
            Desktop.Require(GetWindowDisplayAffinity(Target.H, out uint affinity) && affinity == 0,
                "窗口受保护或无法核实保护状态。");
        }

        internal void CheckProcess(Registration registration)
        {
            var process = OpenProcess(0x1000, false, Target.Pid);
            Desktop.Require(process != IntPtr.Zero, "无法核实目标进程权限。");
            try
            {
                Desktop.Require(GetProcessInformation(process, 7, out uint level, sizeof(uint)) && level == 0xFFFFFFFE,
                    "目标进程受保护或无法核实保护状态。");
                Desktop.Require(IntegrityLevel(process) <= IntegrityLevel(GetCurrentProcess()),
                    "目标应用的完整性级别较高，无法执行键盘操作。");
                if (registration != null)
                {
                    var image = new StringBuilder(32768);
                    int size = image.Capacity;
                    Desktop.Require(QueryFullProcessImageName(process, 0, image, ref size) &&
                        string.Equals(image.ToString(), registration.ImagePath, StringComparison.OrdinalIgnoreCase) &&
                        windowClass == registration.WindowClass, "目标应用与快捷键登记不匹配。");
                }
            }
            finally { CloseHandle(process); }
        }

        internal GuiInfo ReadGui()
        {
            var gui = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
            Desktop.Require(GetGUIThreadInfo(thread, ref gui), "无法核实目标窗口的焦点状态。");
            return gui;
        }

        internal GuiInfo CheckGui()
        {
            var gui = ReadGui();
            Desktop.Require(!gui.Busy, "目标正处于菜单、移动或鼠标操作中。");
            return gui;
        }

        internal Route ReadRoute(Item item, bool editOnly)
        {
            IntPtr h = item.hwnd != IntPtr.Zero ? item.hwnd :
                new IntPtr(item.node == null ? 0 : item.node.Cached.NativeWindowHandle);
            Desktop.Require(h != IntPtr.Zero && h != Target.H && Native.Owns(Target, h), Changed);
            string cls = ClassName(h);
            bool edit = item.kind == "Edit" && cls == "Edit";
            int style = Style(h);
            Desktop.Require((style & WsChild) != 0 && IsWindowUnicode(h) && RealClassName(h) == cls &&
                (edit || !editOnly && item.kind == "Button" && item.op == "press" && cls == "Button" && (style & 0xF) <= 1),
                "需要已观察的标准原生编辑框或命令按钮。");

            var ancestry = new List<IntPtr>();
            for (var ancestor = h; ancestor != Target.H; ancestor = Native.GetAncestor(ancestor, 1))
            {
                Desktop.Require(ancestor != IntPtr.Zero && ancestry.Count < 128 &&
                    Native.GetWindowThreadProcessId(ancestor, out int owner) == thread && owner == Target.Pid &&
                    Native.IsWindowVisible(ancestor) && IsWindowEnabled(ancestor), Changed);
                ancestry.Add(ancestor);
            }
            if (edit)
                Desktop.Require((style & EsPassword) == 0 && Scalar(h, EmGetPasswordChar) == IntPtr.Zero, Desktop.Password);
            return new Route(item, h, ancestry.ToArray(), GetDlgCtrlID(h), edit, (style & EsMultiline) != 0);
        }

        internal void CheckRoute(Route route)
        {
            var live = ReadRoute(route.Item, route.Edit);
            Desktop.Require(live.H == route.H && live.Id == route.Id && live.Edit == route.Edit &&
                live.Multiline == route.Multiline && live.Ancestry.SequenceEqual(route.Ancestry), Changed);
        }

        internal View Refresh(CancellationToken ct)
        {
            CheckRoot(ct);
            Desktop.Require(Native.CheckChildren(Target, ct), "目标窗口包含其他进程的控件。");
            var current = Desktop.Scan(Target, false, ct);
            Desktop.Require(!current.truncated, Desktop.Incomplete);
            CheckRoot(ct);
            Desktop.Require(Native.CheckChildren(Target, ct), "目标窗口包含其他进程的控件。");
            return current;
        }
    }

    sealed class Route
    {
        internal readonly Item Item;
        internal readonly IntPtr H;
        internal readonly IntPtr[] Ancestry;
        internal readonly int Id;
        internal readonly bool Edit, Multiline;
        internal Route(Item item, IntPtr h, IntPtr[] ancestry, int id, bool edit, bool multiline)
        {
            Item = item;
            H = h;
            Ancestry = ancestry;
            Id = id;
            Edit = edit;
            Multiline = multiline;
        }
    }

    static void CheckFrame(Frame frame)
    {
        var view = frame?.View;
        Desktop.Require(view != null && view.target != null && !view.truncated &&
            DateTime.UtcNow - view.created < TimeSpan.FromMinutes(2), "观察已过期或不完整，请重新观察。");
    }

    static Item Observed(View view, int id)
    {
        var matches = view.items.Where(item => item.id == id).Take(2).ToArray();
        Desktop.Require(id > 0 && matches.Length == 1 && !string.IsNullOrEmpty(matches[0].rid) &&
            view.items.Count(item => item.rid == matches[0].rid) == 1, "控件编号不明确，请重新观察。");
        return matches[0];
    }

    static void Match(View current, Item item) =>
        Desktop.Require(Desktop.SameItem(item, Observed(current, item.id)), Changed);

    static GuiInfo CheckBackground(Operation op, CancellationToken ct)
    {
        op.CheckRoot(ct);
        var gui = op.CheckGui();
        Desktop.Require(Foreground() != op.Target.H, "目标已在前台，后台选区操作已停止。");
        return gui;
    }

    // Call on a worker thread, under the session's current observation and linked cancellation token.
    internal static SelectionReceipt EditSelection(Frame frame, int id, string keys, CancellationToken ct,
        Action beforeRevalidate = null, Action beforeDispatch = null)
    {
        var chord = Normalize(keys);
        Desktop.Require(IsEditKey(chord), "后台仅支持原生编辑框的选区和文档首尾。");
        using (var op = new Operation(frame, ct))
        {
            var initialGui = CheckBackground(op, ct);
            op.CheckProcess(null);
            var route = op.ReadRoute(Observed(frame.View, id), true);
            Match(op.Refresh(ct), route.Item);
            op.CheckRoute(route);
            bool all = chord == "Ctrl+A";
            bool extend = chord.Contains("Shift+");
            Desktop.Require(all || !route.Multiline || chord.StartsWith("Ctrl+", StringComparison.Ordinal),
                "多行编辑框请用 Ctrl+Home 或 Ctrl+End。");
            int length = TextLength(route.H);
            var before = ReadSelection(route.H, length);
            Desktop.Require(!extend || before.Start == before.End, "扩选需要插入点。请先收起现有选区。");
            int end = all || chord.EndsWith("End", StringComparison.Ordinal) ? length : 0;
            int anchor = all ? 0 : extend ? before.Start : end;
            beforeRevalidate?.Invoke();
            ct.ThrowIfCancellationRequested();
            op.CheckRoute(route);
            Desktop.Require(TextLength(route.H) == length, "编辑框长度已变化，请重新观察。");
            if (extend)
            {
                var live = ReadSelection(route.H, length);
                Desktop.Require(live.Start == anchor && live.End == anchor, "插入点已变化，请重新观察。");
            }
            var beforeSend = CheckBackground(op, ct);
            Desktop.Require(beforeSend.Active == initialGui.Active && beforeSend.Focus == initialGui.Focus, ForegroundChanged);
            ct.ThrowIfCancellationRequested();
            beforeDispatch?.Invoke();
            try
            {
                Scalar(route.H, EmSetSel, anchor, end);
                var afterSend = CheckBackground(op, ct);
                Desktop.Require(afterSend.Active == beforeSend.Active && afterSend.Focus == beforeSend.Focus, ForegroundChanged);
                op.CheckRoute(route);
                Desktop.Require(TextLength(route.H) == length, Unknown);
                var after = ReadSelection(route.H, length);
                Desktop.Require(after.Start == Math.Min(anchor, end) && after.End == Math.Max(anchor, end), Unknown);
                ct.ThrowIfCancellationRequested();
                return after;
            }
            catch (Exception e) { throw new Uncertain(e); }
        }
    }

    static void CheckCommand(Operation op, Route button, Registration registration)
    {
        op.CheckRoute(button);
        Desktop.Require(!button.Edit && button.Ancestry.Length == 1 && button.Id == registration.ButtonId &&
            IsUniqueCommand(op.Target.H, button) &&
            string.Equals(button.Item.nativeName ?? button.Item.name, registration.ButtonName, StringComparison.Ordinal),
            "命令按钮与快捷键登记不匹配。");
    }

    static bool IsUniqueCommand(IntPtr root, Route button)
    {
        bool found = false;
        int count = 0;
        for (var child = GetWindow(root, 5); child != IntPtr.Zero; child = GetWindow(child, 2))
        {
            if (++count > Desktop.MaxRawNodes || Native.GetAncestor(child, 1) != root)
                return false;
            if (GetDlgCtrlID(child) == button.Id)
            {
                if (child != button.H)
                    return false;
                found = true;
            }
        }
        return found;
    }

    static GuiInfo ReadForeground(Operation op, CancellationToken ct)
    {
        op.CheckRoot(ct);
        var gui = op.CheckGui();
        Desktop.Require(Foreground() == op.Target.H && gui.Active == op.Target.H, ForegroundChanged);
        return gui;
    }

    static async Task<uint> WaitForForeground(Operation op, Route focus, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 8000)
        {
            op.CheckRoot(ct);
            if (Foreground() == op.Target.H)
            {
                var gui = op.ReadGui();
                if (gui.Active == op.Target.H && !gui.Busy)
                {
                    Desktop.Require(gui.Focus == focus.H, ForegroundChanged);
                    return InputStamp();
                }
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("未等到目标窗口切回前台，快捷键已取消。");
    }

    // Completion is a synchronous delivery receipt. Re-observe to verify the application's effect.
    internal static async Task<ShortcutReceipt> InvokeShortcutAsync(Frame frame, int buttonId, int focusId, string keys,
        Registration registration, Func<Review, CancellationToken, Task<bool>> ask, CancellationToken ct,
        Action markPending = null)
    {
        string chord = Normalize(keys);
        Desktop.Require(IsAppKey(chord) && registration != null && registration.Chord == chord && ask != null,
            "此快捷键需要本地登记及逐次确认。");
        using (var op = new Operation(frame, ct))
        {
            var routes = await Task.Run(() =>
            {
                op.CheckRoot(ct);
                op.CheckProcess(registration);
                var button = op.ReadRoute(Observed(frame.View, buttonId), false);
                var focus = op.ReadRoute(Observed(frame.View, focusId), false);
                CheckCommand(op, button, registration);
                var current = op.Refresh(ct);
                Match(current, button.Item);
                Match(current, focus.Item);
                return (Button: button, Focus: focus);
            }, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (!await ask(new Review
            {
                Title = "确认本次应用快捷键",
                Snapshot = frame,
                Control = routes.Button.Item,
                Message = op.Target + "\n\n" + chord + " · " + registration.ButtonName,
                Warning = "确认后，请在 8 秒内手动切回目标窗口，让控件 #" + focusId + " 保持焦点，然后停下键鼠输入。"
            }, ct).ConfigureAwait(false))
                throw new OperationCanceledException(ct);

            return await Task.Run(async () =>
            {
                uint input = await WaitForForeground(op, routes.Focus, ct).ConfigureAwait(false);
                await Task.Delay(160, ct).ConfigureAwait(false);
                Desktop.Require(ReadForeground(op, ct).Focus == routes.Focus.H, ForegroundChanged);
                Desktop.Require(InputStamp() == input, TookOver);
                var current = op.Refresh(ct);
                Match(current, routes.Button.Item);
                Match(current, routes.Focus.Item);
                Desktop.CheckCapture(op.Target, ct);
                markPending?.Invoke();
                ct.ThrowIfCancellationRequested();
                CheckCommand(op, routes.Button, registration);
                op.CheckRoute(routes.Focus);
                Desktop.Require(ReadForeground(op, ct).Focus == routes.Focus.H, ForegroundChanged);
                Desktop.Require(InputStamp() == input, TookOver);
                ct.ThrowIfCancellationRequested();
                try
                {
                    // BN_CLICKED = 0. This registered command goes only to the selected top-level HWND.
                    Scalar(op.Target.H, WmCommand, routes.Button.Id, routes.Button.H);
                    var after = ReadForeground(op, ct);
                    Desktop.Require(after.Focus != IntPtr.Zero && Native.Owns(op.Target, after.Focus), ForegroundChanged);
                    Desktop.Require(InputStamp() == input, TookOver);
                    ct.ThrowIfCancellationRequested();
                    return new ShortcutReceipt(after.Focus != routes.Focus.H);
                }
                catch (Exception e) { throw new Uncertain(e); }
            }, ct).ConfigureAwait(false);
        }
    }

    static uint IntegrityLevel(IntPtr process)
    {
        const string denied = "无法核实目标进程或当前进程的完整性级别。";
        Desktop.Require(OpenProcessToken(process, 8, out IntPtr token), denied);
        try
        {
            GetTokenInformation(token, 25, IntPtr.Zero, 0, out int length);
            Desktop.Require(length >= IntPtr.Size && length <= 4096, denied);
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                Desktop.Require(GetTokenInformation(token, 25, buffer, length, out _), denied);
                var sid = Marshal.ReadIntPtr(buffer);
                int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                Desktop.Require(count > 0, denied);
                return unchecked((uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)count - 1)));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(token); }
    }

    static int TextLength(IntPtr h)
    {
        long length = Scalar(h, WmGetTextLength).ToInt64();
        Desktop.Require(length >= 0 && length <= int.MaxValue, "无法核实编辑框的长度。");
        return (int)length;
    }

    static SelectionReceipt ReadSelection(IntPtr h, int length)
    {
        Desktop.Require(SendGetSelection(h, EmGetSel, out uint start, out uint end, SendFlags, MessageTimeout, out _) != IntPtr.Zero &&
            start <= end && end <= length, "无法核实编辑框的选区。");
        return new SelectionReceipt((int)start, (int)end);
    }

    static IntPtr Scalar(IntPtr h, int message, int wp = 0, int lp = 0) => Scalar(h, message, wp, new IntPtr(lp));

    static IntPtr Scalar(IntPtr h, int message, int wp, IntPtr lp)
    {
        Desktop.Require(SendMessageTimeout(h, message, new IntPtr(wp), lp, SendFlags, MessageTimeout, out IntPtr result) != IntPtr.Zero,
            "目标窗口无响应或当前权限不允许操作。");
        return result;
    }

    static string ClassName(IntPtr h)
    {
        var buffer = new StringBuilder(256);
        Desktop.Require(GetClassName(h, buffer, buffer.Capacity) > 0, Changed);
        return buffer.ToString();
    }

    static string RealClassName(IntPtr h)
    {
        var buffer = new StringBuilder(256);
        Desktop.Require(RealGetWindowClass(h, buffer, (uint)buffer.Capacity) > 0, Changed);
        return buffer.ToString();
    }

    // These partial methods compile away outside the isolated fixture build.
    static partial void FixtureForeground(ref IntPtr? result);
    static partial void FixtureActivity(ref uint? result);

    static IntPtr Foreground()
    {
        IntPtr? result = null;
        FixtureForeground(ref result);
        return result ?? Native.GetForegroundWindow();
    }

    static uint InputStamp()
    {
        uint? result = null;
        FixtureActivity(ref result);
        if (result.HasValue)
            return result.Value;
        var input = new InputInfo { Size = Marshal.SizeOf(typeof(InputInfo)) };
        Desktop.Require(GetLastInputInfo(ref input), "无法核实输入活动，快捷键已停止。");
        return input.Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo
    {
        internal int Size, Flags;
        internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal int Left, Top, Right, Bottom;
        internal bool Busy => (Flags & 0x1E) != 0 || Capture != IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct InputInfo
    {
        internal int Size; internal uint Time;
    }

    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32")] static extern bool GetLastInputInfo(ref InputInfo info);
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(IntPtr h, out uint affinity);
    [DllImport("user32")] static extern IntPtr GetLastActivePopup(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetWindow(IntPtr h, uint command);
    [DllImport("user32")] static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32")] static extern bool IsWindowUnicode(IntPtr h);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder cls, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern uint RealGetWindowClass(IntPtr h, StringBuilder cls, uint size);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int index);
    static int Style(IntPtr h) => GetWindowLong(h, -16);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendGetSelection(IntPtr h, int msg, out uint start, out uint end, uint flags, uint timeout, out IntPtr result);
    [DllImport("kernel32")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32")] static extern int GetCurrentProcessId();
    [DllImport("kernel32")] static extern bool GetProcessInformation(IntPtr process, int kind, out uint info, int size);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32")] static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr data, int size, out int length);
    [DllImport("advapi32")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32")] static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
