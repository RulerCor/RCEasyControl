using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32.SafeHandles;
using UI = System.Windows.Automation.AutomationElement;

class Target
{
    public IntPtr H;
    public int Pid;
    public long Start;
    public string Title, Exe;
    public override string ToString() => Title != null && !string.IsNullOrEmpty(Exe) && Title.StartsWith(Exe, StringComparison.OrdinalIgnoreCase) ? Title : Exe + "   ·   " + Title;
    public void Check()
    {
        const string changed = "窗口已关闭、最小化或身份改变，请重新选择。";
        int id;
        Desktop.Require(H != IntPtr.Zero && Native.IsWindowVisible(H) && !Native.IsIconic(H) && !Native.Cloaked(H) &&
            Native.GetAncestor(H, 2) == H && Native.GetWindowThreadProcessId(H, out id) != 0 && id == Pid, changed);
        try
        {
            Desktop.Require(Native.Start(Pid) == Start, changed);
        }
        catch (ArgumentException) { throw new Exception(changed); }
        catch (InvalidOperationException) { throw new Exception(changed); }
        catch (Win32Exception) { throw new Exception(changed); }
    }
}
sealed class CaptureUnavailable : Exception
{
    internal CaptureUnavailable(string message) : base(message) { }
}
static class Native
{
    [DllImport("kernel32", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    const uint ProcessQueryLimitedInformation = 0x1000;
    public delegate bool Visit(IntPtr h, IntPtr p);
    [DllImport("user32")] static extern bool EnumWindows(Visit callback, IntPtr p);
    [DllImport("user32")] static extern bool EnumChildWindows(IntPtr h, Visit callback, IntPtr p);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32")] internal static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] internal static extern bool IsIconic(IntPtr h);
    [DllImport("user32")] internal static extern IntPtr GetAncestor(IntPtr h, int mode);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int key, out int v, int size);
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int key, out WinRect v, int size);
    [DllImport("user32")] static extern IntPtr MonitorFromRect(ref WinRect rect, uint flags);
    [DllImport("user32")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] internal static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32")] internal static extern bool GetCursorPos(out System.Drawing.Point p);
    [DllImport("user32")] internal static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("RCEasyControl.Capture.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    static extern int Take(IntPtr h, out IntPtr p, out int w, out int height);
    [DllImport("RCEasyControl.Capture.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    static extern int TakeRegion(IntPtr window, int expectedWidth, int expectedHeight,
        int left, int top, int width, int height, out IntPtr pixels);
    static int standardRegionUnavailable;
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder buf, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern uint RealGetWindowClass(IntPtr h, StringBuilder buf, uint size);
    [DllImport("user32")] static extern IntPtr GetWindow(IntPtr h, uint command);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, string text, uint flags, uint timeout, out IntPtr answer);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendScalar(IntPtr h, int msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr answer);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendRichSelection(IntPtr h, int msg, out uint start, out uint end, uint flags, uint timeout, out IntPtr answer);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    static extern IntPtr ReadRichText(IntPtr h, int msg, IntPtr wp, [Out] StringBuilder text, uint flags, uint timeout, out IntPtr answer);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] static extern int Style(IntPtr h, int index);
    [DllImport("user32")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32")] static extern bool IsWindowUnicode(IntPtr h);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out WinRect rect);
    [DllImport("user32")] static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("oleacc")]
    static extern int AccessibleObjectFromWindow(IntPtr h, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible client);
    [StructLayout(LayoutKind.Sequential)]
    struct WinRect
    {
        public int Left, Top, Right, Bottom;
    }
    static readonly Regex ButtonClass = new Regex(@"\A(?:Button\z|WindowsForms\d+\.BUTTON\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex FormsRadioClass = new Regex(@"\AWindowsForms10\.BUTTON\.app\.[0-9a-f]+\.[0-9a-f]+_r[0-9a-f]+_ad[0-9a-f]+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex EditClass = new Regex(@"\A(?:Edit\z|WindowsForms\d+\.EDIT\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex FormsClass = new Regex(@"\AWindowsForms\d+\.Window\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex StaticClass = new Regex(@"\A(?:Static\z|WindowsForms\d+\.STATIC\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Guid AccessibleId = typeof(Accessibility.IAccessible).GUID;
    const int EsMultiline = 0x4, EsPassword = 0x20, EsReadOnly = 0x800;
    const int EmGetSel = 0xB0, EmSetSel = 0xB1, EmReplaceSel = 0xC2, EmGetPasswordChar = 0xD2, EmGetLimitText = 0xD5, WmGetText = 0xD;
    const uint RichSendFlags = 0x23, RichQueryTimeout = 400;
    const string RichChanged = "富文本控件已变化、不可用或为只读，请重新观察。";
    const string RichUncertain = "富文本输入或选区恢复的回执不明确，请检查窗口和撤销历史。不会自动重试。";
    const int BsTypeMask = 0xF, BsRadioButton = 0x4, BsAutoRadioButton = 0x9, WsChild = 0x40000000, WsGroup = 0x20000;
    const int BmGetCheck = 0xF0, BmSetCheck = 0xF1, WmCommand = 0x111, MaxRadioGroup = 32;
    const uint GwNext = 2, GwPrevious = 3, RadioFlags = 0x23, RadioTimeout = 400;
    const string RadioChanged = "单选按钮或分组已变化、不可用或无法核实，请重新观察。";
    const string RadioUncertain = "无法核实单选按钮的操作结果，请检查窗口。不会自动重试。";

    internal static bool Owns(Target t, IntPtr h)
    {
        // Checking the whole HWND chain excludes a same-process child embedded in a foreign host.
        for (int depth = 0; h != IntPtr.Zero && depth < 128; depth++)
        {
            int pid;
            if (GetWindowThreadProcessId(h, out pid) == 0 || pid != t.Pid)
                return false;
            if (h == t.H)
                return true;
            h = GetAncestor(h, 1);
        }
        return false;
    }

    static string ClassName(IntPtr h)
    {
        var name = new StringBuilder(256);
        return GetClassName(h, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    internal static bool IsWpfWindow(IntPtr h)
    {
        string cls = ClassName(h);
        return cls.StartsWith("HwndWrapper[", StringComparison.Ordinal) && cls.EndsWith("]", StringComparison.Ordinal);
    }

    static bool IsRichEdit(string cls) => cls.Equals("RichEdit20W", StringComparison.OrdinalIgnoreCase) ||
        cls.Equals("RichEdit50W", StringComparison.OrdinalIgnoreCase) || cls.Equals("RichEditD2DPT", StringComparison.OrdinalIgnoreCase);

    internal static string RichEditClass(IntPtr h, ControlType type)
    {
        if (h == IntPtr.Zero || (type != ControlType.Edit && type != ControlType.Document) || !IsWindowUnicode(h))
            return null;
        string cls = ClassName(h);
        return IsRichEdit(cls) ? cls : null;
    }

    static bool EnabledThroughTarget(Target t, IntPtr h)
    {
        for (int depth = 0; h != IntPtr.Zero && depth < 128; depth++)
        {
            if (!IsWindowEnabled(h))
                return false;
            if (h == t.H)
                return true;
            h = GetAncestor(h, 1);
        }
        return false;
    }

    static IntPtr RichScalar(IntPtr h, int msg, int wp, int lp, string error)
    {
        IntPtr result;
        Desktop.Require(SendScalar(h, msg, new IntPtr(wp), new IntPtr(lp), RichSendFlags, RichQueryTimeout, out result) != IntPtr.Zero, error);
        return result;
    }

    internal static bool CheckChildren(Target t, CancellationToken cancel, Dictionary<IntPtr, int> inspected = null)
    {
        bool foreign = false, password = false, complete = true, changed = false;
        int count = 0;
        var clock = Stopwatch.StartNew();
        EnumChildWindows(t.H, (h, _) =>
        {
            if (cancel.IsCancellationRequested || ++count > Desktop.MaxRawNodes)
                return false;
            if (inspected != null && !inspected.ContainsKey(h))
                changed = true;
            int pid;
            if (GetWindowThreadProcessId(h, out pid) == 0 || pid != t.Pid)
            {
                foreign = true;
                return true;
            }
            string cls = ClassName(h);
            if (IsRichEdit(cls) || EditClass.IsMatch(cls))
            {
                if ((Style(h, -16) & EsPassword) != 0)
                {
                    password = true;
                    return false;
                }
                IntPtr mask = IntPtr.Zero;
                long remaining = Desktop.ReadTimeout - clock.ElapsedMilliseconds;
                complete = remaining > 0 && SendScalar(h, EmGetPasswordChar, IntPtr.Zero, IntPtr.Zero, RichSendFlags,
                    (uint)Math.Min(remaining, RichQueryTimeout), out mask) != IntPtr.Zero;
                if (!complete)
                    return false;
                if (mask != IntPtr.Zero)
                {
                    password = true;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        cancel.ThrowIfCancellationRequested();
        Desktop.Require(!password, Desktop.Password);
        Desktop.Require(complete && count <= Desktop.MaxRawNodes, Desktop.Incomplete);
        Desktop.Require(foreign || inspected == null || (!changed && count == inspected.Count - 1),
            "读取时窗口控件发生变化，请重新观察。");
        return !foreign;
    }

    internal static bool CanDirect(Target t, IntPtr h, ControlType type, string op)
    {
        if (op == "select")
            return type == ControlType.RadioButton && GetRadioRoute(t, h) != null;
        if (h == IntPtr.Zero || h == t.H || !IsWindowVisible(h) || !IsWindowEnabled(h) || !Owns(t, h))
            return false;
        int style = Style(h, -16);
        if (op == "set")
        {
            if ((style & (EsPassword | EsReadOnly)) != 0)
                return false;
            string cls = ClassName(h);
            if (IsRichEdit(cls))
                return (type == ControlType.Edit || type == ControlType.Document) && IsWindowUnicode(h) && EnabledThroughTarget(t, h);
            return type == ControlType.Edit && EditClass.IsMatch(cls);
        }
        if ((op != "press" && op != "toggle") || !ButtonClass.IsMatch(ClassName(h)))
            return false;
        int buttonType = style & 0xF;
        return op == "press" ? type == ControlType.Button && (buttonType == 0 || buttonType == 1 || buttonType == 0xB || buttonType >= 0xC) :
            type == ControlType.CheckBox && (buttonType == 2 || buttonType == 3 || buttonType == 5 || buttonType == 6 || buttonType == 0xB);
    }

    internal sealed class RadioRoute
    {
        internal readonly IntPtr H, Parent;
        internal readonly uint Thread;
        internal readonly int Id;
        internal readonly string Class;
        internal readonly IntPtr[] Group;

        internal RadioRoute(IntPtr h, IntPtr parent, uint thread, int id, string cls, IntPtr[] group)
        {
            H = h;
            Parent = parent;
            Thread = thread;
            Id = id;
            Class = cls;
            Group = group;
        }

        internal static bool Same(RadioRoute a, RadioRoute b) => a == null ? b == null :
            b != null && a.H == b.H && a.Parent == b.Parent && a.Thread == b.Thread && a.Id == b.Id && a.Class == b.Class && a.Group.SequenceEqual(b.Group);
    }

    internal static RadioRoute GetRadioRoute(Target t, IntPtr h)
    {
        if (h == IntPtr.Zero || h == t.H || !IsWindowVisible(h) || !Owns(t, h) || !EnabledThroughTarget(t, h))
            return null;
        int style = Style(h, -16), type = style & BsTypeMask;
        if ((style & WsChild) == 0 || (type != BsRadioButton && type != BsAutoRadioButton))
            return null;
        var parent = GetAncestor(h, 1);
        uint thread = GetWindowThreadProcessId(h, out int pid);
        if (thread == 0 || pid != t.Pid || GetWindowThreadProcessId(parent, out pid) != thread || pid != t.Pid)
            return null;
        string cls = ClassName(h);
        bool standard = cls.Equals("Button", StringComparison.OrdinalIgnoreCase);
        if (!standard)
        {
            if (type != BsRadioButton || !FormsRadioClass.IsMatch(cls))
                return null;
            var realClass = new StringBuilder(256);
            if (RealGetWindowClass(h, realClass, (uint)realClass.Capacity) == 0)
                return null;
            string baseClass = realClass.ToString();
            // The Windows Forms class may be returned as its own real class when themed.
            if (!baseClass.Equals("Button", StringComparison.OrdinalIgnoreCase) && !baseClass.Equals(cls, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        var group = type == BsAutoRadioButton ? AutoRadioGroup(h, parent, thread, t.Pid) : Array.Empty<IntPtr>();
        return group == null ? null : new RadioRoute(h, parent, thread, GetDlgCtrlID(h), cls, group);
    }

    static IntPtr[] AutoRadioGroup(IntPtr h, IntPtr parent, uint thread, int pid)
    {
        // Win32 groups are contiguous siblings delimited by WS_GROUP. Restrict writes
        // to a small group of visible, enabled standard auto radios in that exact parent.
        var first = h;
        for (int count = 1; (Style(first, -16) & WsGroup) == 0; count++)
        {
            var previous = GetWindow(first, GwPrevious);
            if (previous == IntPtr.Zero)
                break;
            if (count >= MaxRadioGroup || GetAncestor(previous, 1) != parent)
                return null;
            first = previous;
        }
        var group = new List<IntPtr>();
        for (var member = first; member != IntPtr.Zero; member = GetWindow(member, GwNext))
        {
            int style = Style(member, -16);
            if (member != first && (style & WsGroup) != 0)
                break;
            if (group.Count >= MaxRadioGroup || GetAncestor(member, 1) != parent ||
                GetWindowThreadProcessId(member, out int owner) != thread || owner != pid ||
                (style & (WsChild | BsTypeMask)) != (WsChild | BsAutoRadioButton) ||
                !ClassName(member).Equals("Button", StringComparison.OrdinalIgnoreCase) ||
                !IsWindowVisible(member) || !IsWindowEnabled(member))
                return null;
            group.Add(member);
        }
        return group.Contains(h) ? group.ToArray() : null;
    }

    static void CheckRadio(Target t, RadioRoute radio, string error)
    {
        t.Check();
        Desktop.Require(RadioRoute.Same(radio, GetRadioRoute(t, radio.H)), error);
    }

    static IntPtr RadioMessage(IntPtr h, int message, int wp, IntPtr lp, uint timeout, string error)
    {
        Desktop.Require(SendScalar(h, message, new IntPtr(wp), lp, RadioFlags, timeout, out IntPtr value) != IntPtr.Zero, error);
        return value;
    }

    internal static IntPtr ReadRadioSelection(Target t, RadioRoute radio, string error = RadioChanged)
    {
        CheckRadio(t, radio, error);
        var group = radio.Group.Length == 0 ? new[] { radio.H } : radio.Group;
        var clock = Stopwatch.StartNew();
        var checkedMember = IntPtr.Zero;
        foreach (var member in group)
        {
            long left = RadioTimeout - clock.ElapsedMilliseconds;
            Desktop.Require(left > 0, error);
            var state = RadioMessage(member, BmGetCheck, 0, IntPtr.Zero, (uint)left, error);
            Desktop.Require(state == IntPtr.Zero || (state == new IntPtr(1) && checkedMember == IntPtr.Zero), error);
            if (state != IntPtr.Zero)
                checkedMember = member;
        }
        CheckRadio(t, radio, error);
        return checkedMember;
    }

    internal static void SelectRadio(Target t, RadioRoute radio, CancellationToken cancel, Action beforeDispatch = null)
    {
        cancel.ThrowIfCancellationRequested();
        var selected = ReadRadioSelection(t, radio);
        cancel.ThrowIfCancellationRequested();
        if (selected == radio.H)
            return;
        if (radio.Group.Length != 0)
        {
            // BM_SETCHECK does not enforce Win32 group exclusivity. BM_CLICK would move focus.
            if (selected != IntPtr.Zero)
            {
                BeforeControlDispatch(cancel, beforeDispatch);
                RadioMessage(selected, BmSetCheck, 0, IntPtr.Zero, RadioTimeout, RadioUncertain);
                Desktop.Require(ReadRadioSelection(t, radio, RadioUncertain) == IntPtr.Zero, RadioUncertain);
                Desktop.Require(!cancel.IsCancellationRequested, RadioUncertain);
            }
            BeforeControlDispatch(cancel, beforeDispatch);
            RadioMessage(radio.H, BmSetCheck, 1, IntPtr.Zero, RadioTimeout, RadioUncertain);
            Desktop.Require(ReadRadioSelection(t, radio, RadioUncertain) == radio.H, RadioUncertain);
            Desktop.Require(!cancel.IsCancellationRequested, RadioUncertain);
        }
        // BN_CLICKED has a zero high word. The immediate parent owns manual radio
        // semantics and WinForms reflects this notification to its RadioButton.
        BeforeControlDispatch(cancel, beforeDispatch);
        RadioMessage(radio.Parent, WmCommand, radio.Id & 0xFFFF, radio.H, 1200, RadioUncertain);
        Desktop.Require(ReadRadioSelection(t, radio, RadioUncertain) == radio.H, RadioUncertain);
    }

    enum FormsRead
    {
        Privacy, Count, Items, ItemsWithBounds
    }

    internal static View TryForms(Target t, CancellationToken cancel, bool includeBounds = true)
    {
        ReadForms(t, cancel, includeBounds ? FormsRead.ItemsWithBounds : FormsRead.Items, out View view);
        return view;
    }

    internal static bool TryFormsPrivacy(Target t, CancellationToken cancel, bool forConfirmation = false) =>
        ReadForms(t, cancel, FormsRead.Privacy, out _, forConfirmation);

    static bool ReadForms(Target t, CancellationToken cancel, FormsRead read, out View view, bool forConfirmation = false)
    {
        view = null;
        cancel.ThrowIfCancellationRequested();
        if (!FormsClass.IsMatch(ClassName(t.H)))
            return false;
        t.Check();
        var windows = new List<IntPtr>();
        EnumChildWindows(t.H, (h, _) =>
        {
            if (cancel.IsCancellationRequested || windows.Count > Desktop.MaxRawNodes)
                return false;
            windows.Add(h);
            return true;
        }, IntPtr.Zero);
        cancel.ThrowIfCancellationRequested();
        Desktop.Require(windows.Count <= Desktop.MaxRawNodes, Desktop.Incomplete);
        if (windows.Count == 0)
            return false;
        foreach (var h in windows)
        {
            cancel.ThrowIfCancellationRequested();
            if (!Owns(t, h))
                return false;
            string cls = ClassName(h);
            if (EditClass.IsMatch(cls))
                Desktop.Require((Style(h, -16) & EsPassword) == 0, Desktop.Password);
            else if (!ButtonClass.IsMatch(cls) && !StaticClass.IsMatch(cls))
                return false;
        }
        // Enumeration delivers each parent before its descendants. Stable sorting by depth
        // preserves control-view numbering when a standard window has child groups.
        var depth = new Dictionary<IntPtr, int> { { t.H, 0 } };
        var clock = Stopwatch.StartNew();
        foreach (var h in windows)
        {
            cancel.ThrowIfCancellationRequested();
            int parentDepth;
            if (!depth.TryGetValue(GetAncestor(h, 1), out parentDepth))
                return false;
            depth[h] = parentDepth + 1;
        }
        if (!CheckFormsRoot(t.H, depth.Count(x => x.Value == 1)))
            return false;

        // 一个 HWND 最多投影为一项，只有超过上限的窗口树需要读取名称来精确计数。
        if (read == FormsRead.Privacy && windows.Count > Desktop.MaxItems)
            read = FormsRead.Count;
        var items = read == FormsRead.Items || read == FormsRead.ItemsWithBounds ? new Item[windows.Count] : null;
        int privacyWorkers = forConfirmation && read == FormsRead.Privacy ? 2 : 1;
        int fallback = 0, count = 0;
        try
        {
            // A small number of concurrent MSAA calls amortizes cross-process waits on dense forms.
            // After a deadline or fallback, no more controls are scheduled for inspection.
            Parallel.For(0, windows.Count, new ParallelOptions
            {
                MaxDegreeOfParallelism = windows.Count > 24 ? 4 : windows.Count < 3 ? 1 : items != null ? 2 : privacyWorkers,
                CancellationToken = cancel
            }, index =>
            {
                if (Volatile.Read(ref fallback) != 0)
                    return;
                Desktop.Require(clock.ElapsedMilliseconds < Desktop.ReadTimeout, Desktop.Incomplete);
                if (!TryFormsItem(t, windows[index], read, out Item item, out bool contributes))
                    Interlocked.Exchange(ref fallback, 1);
                else if (items != null)
                    items[index] = item;
                else if (contributes)
                    Interlocked.Increment(ref count);
            });
        }
        catch (AggregateException error)
        {
            var causes = error.Flatten().InnerExceptions;
            ExceptionDispatchInfo.Capture(causes.FirstOrDefault(e => e.Message == Desktop.Password) ?? causes[0]).Throw();
        }
        if (fallback != 0 || !CheckChildren(t, cancel, depth))
            return false;
        t.Check();
        if (items == null)
        {
            Desktop.Require(count <= Desktop.MaxItems, Desktop.Incomplete);
            return true;
        }
        var ordered = items.Where(x => x != null).OrderBy(x => depth[x.hwnd]).ToList();
        view = new View { target = t, truncated = ordered.Count > Desktop.MaxItems };
        foreach (var item in ordered.Take(Desktop.MaxItems))
        {
            item.id = view.items.Count + 1;
            view.items.Add(item);
        }
        return true;
    }

    static bool CheckFormsRoot(IntPtr h, int directChildren)
    {
        var iid = AccessibleId;
        Accessibility.IAccessible client;
        if (AccessibleObjectFromWindow(h, 0xFFFFFFFC, ref iid, out client) != 0 || client == null)
            return false;
        try
        {
            object state = client.get_accState(0);
            if (!(state is int flags))
                return false;
            Desktop.Require((flags & 0x20000000) == 0, Desktop.Password);
            return client.accChildCount == directChildren;
        }
        catch (COMException) { return false; }
        finally { Marshal.ReleaseComObject(client); }
    }

    internal static bool TryFormsItem(Target t, IntPtr h, out Item item, bool includeBounds = true) =>
        TryFormsItem(t, h, includeBounds ? FormsRead.ItemsWithBounds : FormsRead.Items, out item, out _);

    static bool TryFormsItem(Target t, IntPtr h, FormsRead read, out Item item, out bool contributes)
    {
        item = null;
        contributes = false;
        if (!Owns(t, h) || h == t.H)
            return false;
        string cls = ClassName(h);
        bool edit = EditClass.IsMatch(cls), button = ButtonClass.IsMatch(cls), label = StaticClass.IsMatch(cls);
        if (!edit && !button && !label)
            return false;
        int style = edit ? Style(h, -16) : 0;
        if (edit)
            Desktop.Require((style & EsPassword) == 0, Desktop.Password);
        var iid = AccessibleId;
        Accessibility.IAccessible client;
        if (AccessibleObjectFromWindow(h, 0xFFFFFFFC, ref iid, out client) != 0 || client == null)
            return false;
        try
        {
            object roleValue = client.get_accRole(0), stateValue = client.get_accState(0);
            if (!(roleValue is int role) || !(stateValue is int state))
                return false;
            Desktop.Require((state & 0x20000000) == 0, Desktop.Password);
            if (!IsWindowVisible(h) || (state & (0x8000 | 0x10000)) != 0)
                return Owns(t, h);
            string kind, op = "";
            if (edit && role == 0x2A)
            {
                kind = "Edit";
                if ((style & 0x800) == 0 && (state & 0x40) == 0)
                    op = "set";
            }
            else if (button && role == 0x2B)
            {
                kind = "Button";
                op = "press";
            }
            else if (button && role == 0x2C)
            {
                kind = "CheckBox";
                op = "toggle";
            }
            else if (button && role == 0x2D)
            {
                kind = "RadioButton";
                op = "select";
            }
            else if (button && role == 0x14)
                kind = "Group";
            else if (label && role == 0x29)
                kind = "Text";
            else
                return false;
            if (op != "" && client.accChildCount != 0)
                return false;
            if ((state & 1) != 0 || !IsWindowEnabled(h))
                op = "";
            var radio = op == "select" ? GetRadioRoute(t, h) : null;
            if (op == "select" ? radio == null : op != "" && !CanDirect(t, h, kind == "Edit" ? ControlType.Edit : kind == "Button" ? ControlType.Button : ControlType.CheckBox, op))
                return false;
            string fullName = read == FormsRead.Privacy ? "" : client.get_accName(0) ?? "";
            if (!Owns(t, h))
                return false;
            if (edit)
                Desktop.Require((Style(h, -16) & EsPassword) == 0, Desktop.Password);
            if (read == FormsRead.Privacy)
                return true;
            string name = Desktop.Short(fullName);
            if (name == "" && op == "")
                return true;
            contributes = true;
            if (read == FormsRead.Count)
                return true;
            if (op == "toggle")
                name += " [" + ((state & 0x20) != 0 ? "Indeterminate" : (state & 0x10) != 0 ? "On" : "Off") + "]";
            if (op == "select" && (state & 0x10) != 0)
                name += " [已选]";
            WinRect rect;
            Rect bounds = read == FormsRead.ItemsWithBounds && GetWindowRect(h, out rect) && rect.Right > rect.Left && rect.Bottom > rect.Top ?
                new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top) : Rect.Empty;
            item = new Item
            {
                hwnd = h,
                rid = "hwnd:" + h.ToInt64() + ":" + GetAncestor(h, 1).ToInt64() + ":" + GetDlgCtrlID(h) + ":" + cls,
                nativeName = fullName,
                checkState = op == "toggle" && (state & 0x20) == 0 ? (bool?)((state & 0x10) != 0) : null,
                kind = kind,
                op = op,
                name = name,
                bounds = bounds,
                direct = op != "",
                radio = radio
            };
            return true;
        }
        catch (COMException) { return false; }
        finally { Marshal.ReleaseComObject(client); }
    }

    public static bool Classic(Target t, UI node, string text = null, bool probe = false) => Classic(t, node, text, probe, CancellationToken.None);

    internal static bool Classic(Target t, UI node, string text, bool probe, CancellationToken cancel,
        string expectedRichClass = null, Action beforeDispatch = null)
    {
        t.Check();
        var c = node.Current;
        Desktop.Require(c.ProcessId == t.Pid, "目标进程不匹配。");
        Desktop.Require(!c.IsPassword, Desktop.Password);
        if (!c.IsEnabled || c.IsOffscreen)
            return false;
        var h = new IntPtr(c.NativeWindowHandle);
        var type = c.ControlType;
        string op = text != null ? "set" : type == ControlType.CheckBox ? "toggle" : "press";
        string richClass = text == null ? null : RichEditClass(h, type);
        if (expectedRichClass != null && richClass != expectedRichClass)
            return false;
        if (!CanDirect(t, h, type, op))
            return false;
        if (probe)
            return true;
        if (richClass != null)
            ReplaceRichText(t, h, richClass, text, cancel, beforeDispatch);
        else
            SendControl(t, h, text, cancel, beforeDispatch);
        return true;
    }

    static void CheckRichEdit(Target t, IntPtr h, string cls, uint thread, string error, bool writable = true)
    {
        int pid;
        Desktop.Require(thread != 0 && GetWindowThreadProcessId(h, out pid) == thread && pid == t.Pid && h != t.H && Owns(t, h) &&
            EnabledThroughTarget(t, h) && IsWindowVisible(h) && IsWindowUnicode(h) && ClassName(h) == cls, error);
        Desktop.Require((Style(h, -16) & EsPassword) == 0 && RichScalar(h, EmGetPasswordChar, 0, 0, error) == IntPtr.Zero, Desktop.Password);
        Desktop.Require(!writable || (Style(h, -16) & EsReadOnly) == 0, error);
    }

    static void CheckRichLimit(IntPtr h, string logical)
    {
        Desktop.Require((Style(h, -16) & EsMultiline) != 0 || logical.IndexOf('\r') < 0, "单行富文本控件不能接收换行。");
        long limit = RichScalar(h, EmGetLimitText, 0, 0, RichChanged).ToInt64();
        Desktop.Require(limit > 0 && logical.Length <= limit, "输入超出富文本控件的字符上限。");
    }

    static void ReplaceRichText(Target t, IntPtr h, string cls, string text, CancellationToken cancel, Action beforeDispatch)
    {
        int pid;
        uint thread = GetWindowThreadProcessId(h, out pid);
        cancel.ThrowIfCancellationRequested();
        Desktop.Require(text.Length >= 1 && text.Length <= 2000, "输入须为 1 至 2000 字符。");
        // Some RichEdit versions treat these payloads as stream input even for EM_REPLACESEL.
        Desktop.Require(!text.StartsWith(@"{\rtf", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith(@"{\urtf", StringComparison.OrdinalIgnoreCase), "富文本控件的后台填写仅接收纯文本，输入不能以 RTF 头开头。");
        const string invalid = "富文本输入含空字符或无效的 Unicode 字符。";
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsSurrogate(c))
                Desktop.Require(i + 1 < text.Length && char.IsSurrogatePair(c, text[++i]), invalid);
            else
                Desktop.Require(c != '\0', invalid);
        }
        string logical = text.Replace("\r\n", "\r").Replace('\n', '\r');
        CheckRichEdit(t, h, cls, thread, RichChanged);
        CheckRichLimit(h, logical);

        uint start, end;
        IntPtr result;
        // The standard EM_GETSEL marshals full 32-bit offsets across processes.
        Desktop.Require(SendRichSelection(h, EmGetSel, out start, out end, RichSendFlags, RichQueryTimeout, out result) != IntPtr.Zero, RichChanged);
        BeforeControlDispatch(cancel, beforeDispatch);
        RichScalar(h, EmSetSel, 0, -1, RichUncertain);
        try
        {
            // Selecting text can notify the host. Check the state again before the only text write.
            CheckRichEdit(t, h, cls, thread, RichChanged);
            CheckRichLimit(h, logical);
            cancel.ThrowIfCancellationRequested();
        }
        catch
        {
            TryRestoreRichSelection(t, h, cls, thread, start, end, beforeDispatch);
            throw;
        }

        // A timed-out send may still be processed. Do not send any more messages to that control.
        BeforeControlDispatch(cancel, beforeDispatch);
        Desktop.Require(SendMessageTimeout(h, EmReplaceSel, new IntPtr(1), logical, RichSendFlags, 1200, out result) != IntPtr.Zero, RichUncertain);
        bool exact = false;
        try
        {
            CheckRichEdit(t, h, cls, thread, RichUncertain);
            exact = RichTextMatches(h, logical);
            Desktop.Require(exact, RichUncertain);
        }
        finally
        {
            if (!exact)
                TryRestoreRichSelection(t, h, cls, thread, start, end, beforeDispatch);
        }

        CheckRichEdit(t, h, cls, thread, RichUncertain);
        int startAfter = RichPosition(logical, start), endAfter = RichPosition(logical, end);
        BeforeControlDispatch(cancel, beforeDispatch);
        RichScalar(h, EmSetSel, startAfter, endAfter, RichUncertain);
        uint actualStart, actualEnd;
        Desktop.Require(SendRichSelection(h, EmGetSel, out actualStart, out actualEnd, RichSendFlags, RichQueryTimeout, out result) != IntPtr.Zero &&
            actualStart == startAfter && actualEnd == endAfter, RichUncertain);
    }

    static bool RichTextMatches(IntPtr h, string logical)
    {
        // Check only a bounded receipt. Never expose the control's text in a view, error or log.
        return ControlTextMatches(h, logical.Replace("\r", "\r\n"));
    }
    static bool ControlTextMatches(IntPtr h, string expected)
    {
        var receipt = new StringBuilder(expected.Length + 2);
        IntPtr result;
        if (ReadRichText(h, WmGetText, new IntPtr(receipt.Capacity), receipt, RichSendFlags, RichQueryTimeout, out result) == IntPtr.Zero ||
            result.ToInt64() != expected.Length || receipt.Length != expected.Length)
            return false;
        for (int i = 0; i < expected.Length; i++)
            if (receipt[i] != expected[i])
                return false;
        return true;
    }

    static int RichPosition(string text, uint original)
    {
        int position = (int)Math.Min(original, text.Length);
        return position > 0 && position < text.Length && char.IsSurrogatePair(text[position - 1], text[position]) ? position - 1 : position;
    }

    static void TryRestoreRichSelection(Target t, IntPtr h, string cls, uint thread, uint start, uint end, Action beforeDispatch)
    {
        try
        {
            CheckRichEdit(t, h, cls, thread, RichUncertain, false);
            beforeDispatch?.Invoke();
            RichScalar(h, EmSetSel, (int)start, (int)end, RichUncertain);
        }
        catch (Exception) {/* Preserve the original failure if the control changed or timed out. */}
    }

    static void ValidateEdit(Target target, IntPtr h, uint thread, string error)
    {
        int pid;
        Desktop.Require(thread != 0 && GetWindowThreadProcessId(h, out pid) == thread && pid == target.Pid &&
            CanDirect(target, h, ControlType.Edit, "set") && EnabledThroughTarget(target, h), error);
        Desktop.Require(RichScalar(h, EmGetPasswordChar, 0, 0, error) == IntPtr.Zero, Desktop.Password);
    }
    internal static void BeforeControlDispatch(CancellationToken cancel, Action beforeDispatch)
    {
        cancel.ThrowIfCancellationRequested();
        beforeDispatch?.Invoke();
        cancel.ThrowIfCancellationRequested();
    }

    internal static bool FocusMovedToTarget(Target target, IntPtr before)
    {
        IntPtr active = GetForegroundWindow();
        if (active == IntPtr.Zero || active == before) return false;
        for (int j = 0; j < 24 && active != IntPtr.Zero; j++)
        {
            if (GetWindowThreadProcessId(active, out int pid) == 0 || pid != target.Pid) return false;
            if (active == target.H) return true;
            active = GetWindow(active, 4); // GW_OWNER
        }
        return false;
    }
    internal static bool EmptyEditor(Target target, IntPtr h)
    {
        if (h == IntPtr.Zero || !CanDirect(target, h, ControlType.Edit, "set") ||
            (Style(h, -16) & (EsPassword | EsMultiline)) != 0 || !EnabledThroughTarget(target, h)) return false;
        // WM_GETTEXTLENGTH checks only emptiness. The prior value is never read.
        return SendScalar(h, 0x000E, IntPtr.Zero, IntPtr.Zero, 0x22, 160, out var n) != IntPtr.Zero && n == IntPtr.Zero;
    }
    internal static void SendControl(Target target, IntPtr h, string text, CancellationToken cancel, Action beforeDispatch = null, bool emptyOnly = false)
    {
        cancel.ThrowIfCancellationRequested();
        if (text == null)
        {
            IntPtr result;
            BeforeControlDispatch(cancel, beforeDispatch);
            Desktop.Require(SendMessageTimeout(h, 0xF5, IntPtr.Zero, null, 0x22, 1200, out result) != IntPtr.Zero,
                "按钮回执不明确，请检查窗口。不会自动重试。");
            return;
        }
        const string error = "输入框已变化或无法核实，请重新读取。";
        const string uncertain = "输入回执不明确，请检查窗口。不会自动重试。";
        Desktop.Require(text.Length >= 1 && text.Length <= 2000 && text.IndexOf('\0') < 0, "输入须为 1 至 2000 字符，不能包含空字符。");
        int pid;
        uint thread = GetWindowThreadProcessId(h, out pid);
        ValidateEdit(target, h, thread, error);
        Desktop.Require((Style(h, -16) & EsMultiline) != 0 || text.IndexOfAny(new[] { '\r', '\n' }) < 0, "单行输入框不能接收换行。");
        long limit = RichScalar(h, EmGetLimitText, 0, 0, error).ToInt64();
        Desktop.Require(limit > 0 && text.Length <= limit, "输入超出控件的字符上限。");
        ValidateEdit(target, h, thread, error);
        IntPtr ok;
        if (emptyOnly)
        {
            Desktop.Require(EmptyEditor(target, h), "输入框已有文字或状态改变，已停止。");
            ValidateEdit(target, h, thread, error);
        }
        BeforeControlDispatch(cancel, beforeDispatch);
        if (emptyOnly)
        {
            Desktop.Require(EmptyEditor(target, h), "输入框已变化，没有执行覆盖。");
            cancel.ThrowIfCancellationRequested();
        }
        if (emptyOnly)
        {
            // Insert at the caret instead of issuing a whole-field replacement.
            // A concurrent user edit should be retained. A differing receipt stops this turn.
            Desktop.Require(SendMessageTimeout(h, EmReplaceSel, new IntPtr(1), text, RichSendFlags, 1200, out ok) != IntPtr.Zero, uncertain);
        }
        else Desktop.Require(SendMessageTimeout(h, 0x000C, IntPtr.Zero, text, RichSendFlags, 1200, out ok) != IntPtr.Zero && ok != IntPtr.Zero, uncertain);
        ValidateEdit(target, h, thread, uncertain);
        // Compare only this write's receipt. No previous value leaves the control.
        Desktop.Require(ControlTextMatches(h, text), uncertain);
    }
    public static long Start(int id)
    {
        // 与 Windows 上的 Process.StartTime 使用相同查询权限和创建时间，每次复验都重新打开进程。
        using (var process = OpenProcess(ProcessQueryLimitedInformation, false, id))
        {
            if (process.IsInvalid || !GetProcessTimes(process, out long created, out _, out _, out _))
                throw new Win32Exception();
            return DateTime.FromFileTimeUtc(created).Ticks;
        }
    }
    public static bool Cloaked(IntPtr h)
    {
        int v;
        return DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0;
    }
    internal static Target Identity(IntPtr h)
    {
        if (h == IntPtr.Zero || GetWindowThreadProcessId(h, out int pid) == 0 || pid <= 0 ||
            !IsWindowVisible(h) || IsIconic(h) || Cloaked(h)) return null;
        using var self = Process.GetCurrentProcess();
        if (pid == self.Id) return null;
        var title = new StringBuilder(256);
        if (GetWindowText(h,title,title.Capacity) == 0) return null;
        using var app = Process.GetProcessById(pid);
        var candidate = new Target { H = h, Pid = pid, Start = app.StartTime.ToUniversalTime().Ticks,
            Title = title.ToString(), Exe = app.ProcessName };
        candidate.Check();
        return candidate;
    }
    public static List<Target> List() => List(0);
    internal static List<Target> List(int onlyProcess) => List(onlyProcess, false);
    internal static List<Target> List(int onlyProcess, bool minimized)
    {
        var targets = new List<Target>();
        int own;
        using (var process = Process.GetCurrentProcess())
            own = process.Id;
        var identities = new Dictionary<int, Tuple<long, string>>();
        EnumWindows((h, _) =>
        {
            try
            {
                int id;
                GetWindowThreadProcessId(h, out id);
                if (id == own || onlyProcess != 0 && onlyProcess != id || !IsWindowVisible(h) || IsIconic(h) != minimized || Cloaked(h))
                    return true;
                var buf = new StringBuilder(256);
                if (GetWindowText(h, buf, 256) == 0)
                    return true;
                Tuple<long, string> identity;
                if (!identities.TryGetValue(id, out identity))
                    using (var p = Process.GetProcessById(id))
                    {
                        identity = Tuple.Create(p.StartTime.ToUniversalTime().Ticks, p.ProcessName);
                        identities.Add(id, identity);
                    }
                targets.Add(new Target { H = h, Pid = id, Start = identity.Item1, Title = buf.ToString(), Exe = identity.Item2 });
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            return true;
        }, IntPtr.Zero);
        return targets;
    }
    public static BitmapSource Shot(Target t) => Shot(t, CancellationToken.None);

    internal static BitmapSource Shot(Target t, CancellationToken cancel)
    {
        Desktop.CheckCapture(t, cancel);
        return CheckedShot(t, cancel);
    }
    internal static void RequireVisibleFrame(IntPtr h)
    {
        uint affinity;
        if (!GetWindowDisplayAffinity(h, out affinity) || affinity != 0)
            throw new CaptureUnavailable("窗口受保护或无法确认画面权限。可关闭画面，仅用控件。");
        WinRect bounds;
        if (DwmGetWindowAttribute(h, 9, out bounds, 16) != 0 || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top ||
            MonitorFromRect(ref bounds, 0) == IntPtr.Zero)
            throw new CaptureUnavailable("窗口不在显示器范围内或尺寸不可用。可移回屏幕或仅用控件。");
    }
    internal static BitmapSource CheckedShot(Target t, CancellationToken cancel, View view = null, bool exact = true, bool burst = false,
        int maximum = 1440, Int32Rect region = default(Int32Rect), int expectedWidth = 0, int expectedHeight = 0)
    {
        bool partial = region != Int32Rect.Empty;
        Desktop.Require(maximum >= 128 && maximum <= 1440 && (!exact || maximum == 1440), "预览尺寸无效。");
        GraphicsBridge.ValidateReadRequest(maximum, region, expectedWidth, expectedHeight);
        cancel.ThrowIfCancellationRequested();
        t.Check();
        RequireVisibleFrame(t.H);
        bool graphics = GraphicsBridge.CanCapture(exact, partial);
        bool waited = false;
        using var capture = graphics ? GraphicsBridge.Lifetime.Enter(t.H, cancel, out waited) : null;
        if (waited)
        {
            Desktop.CheckCapture(t, cancel);
            RequireVisibleFrame(t.H);
        }
        IntPtr ptr = IntPtr.Zero;
        try
        {
            int w, h;
            GraphicsBridge.Plane pixels = default;
            bool classic = view?.classic == true;
            var mapped = graphics ? GraphicsBridge.TryVisit(t, exact, classic, burst, cancel,
                maximum, region, expectedWidth, expectedHeight, out pixels) : null;
            bool accelerated = mapped != null || graphics && GraphicsBridge.TryRead(t, exact, classic, burst, cancel,
                out pixels, maximum, region, expectedWidth, expectedHeight);
            bool standardCrop = false;
            if (accelerated)
            {
                ptr = pixels.pixels;
                w = mapped?.PixelWidth ?? pixels.width;
                h = mapped?.PixelHeight ?? pixels.height;
            }
            else
            {
                cancel.ThrowIfCancellationRequested();
                t.Check();
                RequireVisibleFrame(t.H);
                using var native = GraphicsBridge.Lifetime.EnterNative();
                int hr = TakeStandard(t.H, region, expectedWidth, expectedHeight,
                    out IntPtr standard, out w, out h, out standardCrop);
                if (hr == 0)
                    ptr = standard;
                cancel.ThrowIfCancellationRequested();
                if (standardCrop && hr == unchecked((int)0x8000000B))
                    throw new CaptureUnavailable("窗口尺寸已改变，请重新选取区域。");
                if (hr != 0)
                    throw StandardCaptureFailure(hr);
            }
            Desktop.Require((mapped != null || ptr != IntPtr.Zero) && w > 0 && h > 0 && (long)w * h <= 32000000, "单窗口画面尺寸无效。");
            int sourceW = accelerated ? pixels.sourceWidth : standardCrop ? expectedWidth : w;
            int sourceH = accelerated ? pixels.sourceHeight : standardCrop ? expectedHeight : h;
            if (partial)
                Desktop.Require(sourceW == expectedWidth && sourceH == expectedHeight, "窗口尺寸已改变，请重新选取区域。");
            Desktop.CheckCapture(t, cancel);
            RequireVisibleFrame(t.H);
            cancel.ThrowIfCancellationRequested();
            BitmapSource image = mapped ?? BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, ptr, w * h * 4, w * 4);
            if (partial && !accelerated && !standardCrop)
            {
                image = new CroppedBitmap(image, region);
                w = region.Width;
                h = region.Height;
            }
            if (Math.Max(w, h) > maximum && !(partial && exact))
            {
                double scale = (double)maximum / Math.Max(w, h);
                image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            }
            image.Freeze();
            cancel.ThrowIfCancellationRequested();
            if (view != null)
            {
                view.frameRoute = accelerated ? pixels.route : 0;
                view.setupUs = accelerated ? pixels.setupUs : 0;
                view.frameUs = accelerated ? pixels.frameUs : 0;
                view.copyUs = accelerated ? pixels.copyUs : 0;
                view.sourceWidth = sourceW;
                view.sourceHeight = sourceH;
                view.crop = region;
            }
            return image;
        }
        finally { if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr); }
    }

    static int TakeStandard(IntPtr window, Int32Rect region, int expectedWidth, int expectedHeight,
        out IntPtr pixels, out int width, out int height, out bool cropped)
    {
        cropped = false;
        try
        {
            if (!region.IsEmpty && Volatile.Read(ref standardRegionUnavailable) == 0)
            {
                try
                {
                    int result = TakeRegion(window, expectedWidth, expectedHeight, region.X, region.Y,
                        region.Width, region.Height, out pixels);
                    width = region.Width;
                    height = region.Height;
                    cropped = true;
                    return result;
                }
                catch (EntryPointNotFoundException) { Volatile.Write(ref standardRegionUnavailable, 1); }
            }
            return Take(window, out pixels, out width, out height);
        }
        catch (DllNotFoundException) { throw new CaptureUnavailable("缺少单窗口画面组件。可以关闭画面，仅用控件。"); }
        catch (EntryPointNotFoundException) { throw new CaptureUnavailable("单窗口画面组件版本不兼容。可以关闭画面，仅用控件。"); }
        catch (BadImageFormatException) { throw new CaptureUnavailable("单窗口画面组件无法加载。可以关闭画面，仅用控件。"); }
    }

    static CaptureUnavailable StandardCaptureFailure(int hr)
    {
        string reason;
        switch (hr)
        {
            case unchecked((int)0x80070005): reason = "窗口已关闭或不允许采集画面"; break;
            case unchecked((int)0x8000000B): reason = "窗口没有可用的捕获尺寸"; break;
            case unchecked((int)0x8000000A):
            case unchecked((int)0x800705B4): reason = "等待新画面超时"; break;
            default: reason = "无法取得单窗口画面"; break;
        }
        return new CaptureUnavailable(reason + " (0x" + hr.ToString("X8") + ")。可以关闭画面，仅用控件。");
    }
    public static byte[] Encode(BitmapSource img, bool png = false)
    {
        using (var stream = new MemoryStream())
        {
            WriteImage(img, stream, png);
            return stream.ToArray();
        }
    }

    internal static void WriteImage(BitmapSource img, Stream stream, bool png = false)
    {
        BitmapEncoder enc = png ? (BitmapEncoder)new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = 84 };
        enc.Frames.Add(BitmapFrame.Create(img));
        enc.Save(stream);
    }
}

class Item
{
    public int id;
    public string kind, name, op;
    internal string rid;
    internal UI node;
    internal System.Windows.Rect bounds = System.Windows.Rect.Empty;
    internal bool direct;
    internal string richClass;
    internal Native.RadioRoute radio;
    internal IntPtr hwnd;
    internal string nativeName;
    internal bool? selected;
    internal bool? checkState;
    internal bool wpfCheckBox;
    internal string selectionDenial;
    internal bool SelectionRow => kind == "TreeItem" || kind == "DataItem";
    internal string SelectionName => nativeName != null ? Desktop.Short(nativeName) :
        name?.EndsWith(" [已选]", StringComparison.Ordinal) == true ? name.Substring(0, name.Length - " [已选]".Length) : name;
    internal double? minimum, maximum, position;
    // Some tree providers implement both SelectionItem and ExpandCollapse on the same peer.
    internal ExpandCollapseState? expansion;
    internal bool Supports(string action) => Step.IsExpansion(action) ? expansion.HasValue : !string.IsNullOrEmpty(action) && op == action;
    internal bool IsDirect(string action) => direct && !Step.IsExpansion(action);
    internal string ExpansionName => string.IsNullOrWhiteSpace(nativeName) ? name : Desktop.Short(nativeName);
    internal string ExpansionLabel => expansion == ExpandCollapseState.Expanded ? "已展开" :
        expansion == ExpandCollapseState.Collapsed ? "已收起" : expansion == ExpandCollapseState.PartiallyExpanded ? "部分展开" : "";
    internal bool Numeric => op == "range" || op == "scroll";
    internal string ValueLabel => Numeric ? "  [" + position?.ToString("0.##", CultureInfo.InvariantCulture) +
        (op == "scroll" ? "%" : "  /  " + minimum?.ToString(CultureInfo.InvariantCulture) + "–" + maximum?.ToString(CultureInfo.InvariantCulture)) + "]" : "";
    public override string ToString() => "#" + id + "  " + (op == "set" ? "输入" : op == "press" ? "点击" : op == "toggle" ? "切换" : op == "select" ? "选择" : op == "range" ? "调节" : op == "scroll" ? "滚动" : expansion.HasValue ? "展开/收起" : "文本") + "  " + name + ValueLabel;
}
class View
{
    public string token = Guid.NewGuid().ToString("N");
    public List<Item> items = new List<Item>();
    public BitmapSource image;
    public Target target;
    public DateTime created = DateTime.UtcNow;
    public bool truncated;
    internal bool classic, wpf;
    // A complete controls projection can be usable even when the whole window
    // cannot be shared. This flag is never itself an authorization to capture.
    internal bool controlsOnly, mixedProcesses;
    internal int sourceWidth, sourceHeight;
    internal Int32Rect crop;
    internal uint frameRoute, setupUs, frameUs, copyUs;
    public object Data() => new { token, items, truncated };
}
class Step
{
    public int id;
    public string op, text = "";
    internal string selectionName, expansionName;
    // Keep the name that justified a unique match for the post-confirmation check.
    // Only a scoped, consented model turn can request this narrower write.
    internal bool EmptyOnly;
    internal Step Snapshot() => (Step)MemberwiseClone();
    internal static bool IsExpansion(string action) => action == "expand" || action == "collapse";
    internal string ExpansionVerb => op == "expand" ? "展开" : "收起";
    internal ExpandCollapseState ExpectedExpansion => op == "expand" ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
    internal string Summary(Item i) => IsExpansion(op) ? ExpansionVerb + " #" + id + " 「" + i.ExpansionName + "」" :
        op == "set" ? "填写 #" + id + " " + i.name : i.ToString();
    public string Describe(Item i) => IsExpansion(op) ? Summary(i) + "（当前" + i.ExpansionLabel + "）" :
        op == "set" ? "替换 " + i + " 的全部内容为\n「" + text + "」" : i.Numeric ? "将 " + i + " 调至 " + text + (op == "scroll" ? "%" : "") : "执行 " + i;
}
static class Desktop
{
    internal const string Password = "发现密码控件，已暂停。请关闭敏感页面后重新开始。";
    const string Changed = "界面有变动，已取消本步。请重新观察。";
    const string Foreign = "窗口包含其他进程的内容，无法分享完整画面。";
    static void RequireSingleProcess(bool owned)
    {
        if (!owned) throw new CaptureUnavailable(Foreign);
    }
    internal const string Incomplete = "窗口控件树过大或响应缓慢，无法完整检查。";
    internal const int MaxRawNodes = 2400;
    internal const int MaxItems = 240, ReadTimeout = 4000;
    const int MaxControlNodes = 800;
    static readonly HashSet<IntPtr> reading = new HashSet<IntPtr>();
    static readonly SemaphoreSlim ReadSlots = new SemaphoreSlim(6, 6);
    static readonly CacheRequest Privacy = Cache(TreeScope.Subtree, Automation.RawViewCondition,
        UI.ProcessIdProperty, UI.IsPasswordProperty, UI.NativeWindowHandleProperty, UI.RuntimeIdProperty);
    static readonly AutomationProperty[] ItemProperties ={UI.ProcessIdProperty,UI.IsPasswordProperty,UI.NativeWindowHandleProperty,
        UI.RuntimeIdProperty,UI.ControlTypeProperty,UI.IsEnabledProperty,UI.IsOffscreenProperty,UI.NameProperty,UI.AutomationIdProperty,
        UI.BoundingRectangleProperty,UI.IsValuePatternAvailableProperty,UI.IsInvokePatternAvailableProperty,
        UI.IsTogglePatternAvailableProperty,UI.IsSelectionItemPatternAvailableProperty,ValuePattern.IsReadOnlyProperty,
        TogglePattern.ToggleStateProperty,SelectionItemPattern.IsSelectedProperty,
        UI.IsRangeValuePatternAvailableProperty,RangeValuePattern.MinimumProperty,RangeValuePattern.MaximumProperty,
        RangeValuePattern.ValueProperty,RangeValuePattern.IsReadOnlyProperty,
        UI.IsScrollPatternAvailableProperty,ScrollPattern.VerticallyScrollableProperty,ScrollPattern.VerticalScrollPercentProperty,
        UI.IsExpandCollapsePatternAvailableProperty,ExpandCollapsePattern.ExpandCollapseStateProperty};
    static readonly AutomationProperty[] ValidationProperties = ItemProperties.Where(p => p != UI.BoundingRectangleProperty).ToArray();
    static readonly AutomationProperty[] WpfItemProperties = ItemProperties.Concat(new[] { UI.FrameworkIdProperty, UI.ClassNameProperty }).ToArray();
    static readonly CacheRequest Details = Cache(TreeScope.Element, Automation.RawViewCondition, ValidationProperties);
    static readonly CacheRequest LocationDetails = Cache(TreeScope.Element, Automation.RawViewCondition, ItemProperties);
    static readonly CacheRequest WpfLocationDetails = Cache(TreeScope.Element, Automation.RawViewCondition, WpfItemProperties);

    static CacheRequest Cache(TreeScope scope, System.Windows.Automation.Condition filter, params AutomationProperty[] properties)
    {
        var cache = new CacheRequest { TreeScope = scope, TreeFilter = filter };
        // Cache capabilities and state only. Observation does not request editable values or text.
        foreach (var property in properties)
            cache.Add(property);
        return cache;
    }

    public static void Require(bool ok, string why)
    {
        if (!ok)
            throw new Exception(why);
    }
    internal static string Short(string s) => string.IsNullOrWhiteSpace(s) ? "" : s.Substring(0, Math.Min(120, s.Length)).Trim();

    sealed class WindowTree
    {
        readonly Target target;
        readonly CancellationToken cancel;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Dictionary<IntPtr, bool> handles = new Dictionary<IntPtr, bool>();
        readonly HashSet<string> owned = new HashSet<string>(StringComparer.Ordinal);
        readonly UI root;
        int count;
        internal bool foreign;

        internal WindowTree(Target target, CancellationToken cancel)
        {
            this.target = target;
            this.cancel = cancel;
            cancel.ThrowIfCancellationRequested();
            target.Check();
            foreign = !Native.CheckChildren(target, cancel);
            using (Privacy.Activate())
                root = UI.FromHandle(target.H);
            Require(root != null && root.Cached.ProcessId == target.Pid &&
                new IntPtr(root.Cached.NativeWindowHandle) == target.H, "目标窗口的 UI 自动化身份不匹配。");
            Inspect(root, 0);
        }

        void CheckTime()
        {
            cancel.ThrowIfCancellationRequested();
            Require(clock.ElapsedMilliseconds < ReadTimeout, Incomplete);
        }

        void Inspect(UI e, int depth)
        {
            CheckTime();
            Require(++count <= MaxRawNodes && depth < 96, Incomplete);
            var c = e.Cached;
            if (c.ProcessId != target.Pid)
            {
                foreign = true;
                return;
            }
            var h = new IntPtr(c.NativeWindowHandle);
            bool belongs;
            if (h != IntPtr.Zero)
            {
                if (!handles.TryGetValue(h, out belongs))
                    handles[h] = belongs = Native.Owns(target, h);
                if (!belongs)
                {
                    foreign = true;
                    return;
                }
            }
            Require(!c.IsPassword, Password);
            Require(owned.Add(RuntimeId(e)), "窗口返回了重复的控件身份，请重新读取窗口。");
            foreach (UI child in e.CachedChildren)
                Inspect(child, depth + 1);
        }

        internal View Project(bool includeBounds)
        {
            CheckTime();
            // UIA applies the control-view filter and batches property fetches in the provider.
            // Validate the projection against a raw snapshot that included hidden and non-control peers.
            var filter = new AndCondition(Automation.ControlViewCondition, new PropertyCondition(UI.ProcessIdProperty, target.Pid),
                new PropertyCondition(UI.IsPasswordProperty, false));
            bool wpf = includeBounds && !foreign && Native.IsWpfWindow(target.H);
            var props = wpf ? WpfItemProperties : includeBounds ? ItemProperties : ValidationProperties;
            var tree = root.GetUpdatedCache(Cache(TreeScope.Subtree, filter, props));
            var result = new View { target = target, wpf = wpf };
            var queue = new Queue<UI>();
            foreach (UI child in tree.CachedChildren)
                queue.Enqueue(child);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int visited = 1;
            while (queue.Count > 0)
            {
                CheckTime();
                if (++visited > MaxControlNodes)
                {
                    result.truncated = true;
                    break;
                }
                var e = queue.Dequeue();
                var id = RuntimeId(e);
                if (!owned.Contains(id))
                    continue;
                Require(seen.Add(id), "窗口返回了重复的控件身份，请重新读取窗口。");
                if (e.Cached.ControlType == ControlType.TitleBar)
                    continue;
                var item = ReadItem(target, e, id, includeBounds, wpf);
                if (item != null)
                {
                    if (result.items.Count == MaxItems)
                    {
                        result.truncated = true;
                        break;
                    }
                    item.id = result.items.Count + 1;
                    result.items.Add(item);
                }
                foreach (UI child in e.CachedChildren)
                    queue.Enqueue(child);
            }
            return result;
        }

        internal bool Contains(UI element) => owned.Contains(string.Join(".", element.GetRuntimeId()));
    }

    static T ProviderCall<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (ElementNotAvailableException) { throw new Exception("窗口或控件已变化，请重新读取窗口。"); }
        catch (UnauthorizedAccessException) { throw new Exception("当前权限无法读取此窗口的控件。"); }
        catch (COMException) { throw new Exception("无法读取此窗口的控件，窗口可能正在变化或未响应。"); }
        catch (TimeoutException) { throw new Exception("窗口的 UI 自动化服务没有及时响应。"); }
        catch (InvalidOperationException) { throw new Exception("窗口的 UI 自动化信息不可用，请重新读取窗口。"); }
        catch (ArgumentException) { throw new Exception("窗口的 UI 自动化信息无效，请重新读取窗口。"); }
    }

    static T ReadWindow<T>(Target target, Func<T> read, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        // Managed UIA cannot interrupt an active COM call. Isolate slow providers by HWND.
        // A cancelled reader retains its own slot until the pending system call returns.
        var handle = target.H;
        lock (reading)
            Require(reading.Add(handle), "上一次窗口控件读取仍在等待系统响应，请稍后重新读取。");
        try
        {
            Require(ReadSlots.Wait(350, cancel), "当前读取的窗口较多，请稍后重试。");
        }
        catch { lock (reading) reading.Remove(handle); throw; }
        var task = Task.Run(() =>
        {
            try
            {
                return ProviderCall(read);
            }
            finally { lock (reading) reading.Remove(handle); ReadSlots.Release(); }
        });
        _ = task.ContinueWith(faulted => { var observed = faulted.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            Require(task.Wait(ReadTimeout, cancel), Incomplete);
        }
        catch (AggregateException) {/* GetAwaiter reports the original exception. */}
        return task.GetAwaiter().GetResult();
    }

    internal static void CheckCapture(Target t, CancellationToken cancel) => CheckPrivacy(t, cancel, picture: true);

    internal static void CheckPrivacy(Target t, CancellationToken cancel, bool picture = false, bool forConfirmation = false)
    {
        ReadWindow(t, () =>
        {
            if (!Native.TryFormsPrivacy(t, cancel, forConfirmation && !picture))
            {
                var tree = new WindowTree(t, cancel);
                if (picture) RequireSingleProcess(!tree.foreign);
            }
            return true;
        }, cancel);
        if (picture)
            RequireSingleProcess(Native.CheckChildren(t, cancel));
        t.Check();
    }

    static bool Flag(UI e, AutomationProperty property) => Equals(e.GetCachedPropertyValue(property, true), true);

    static Rect Bounds(Rect rect)
    {
        if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0 || double.IsNaN(rect.Left) || double.IsNaN(rect.Top) ||
            double.IsNaN(rect.Right) || double.IsNaN(rect.Bottom) || double.IsInfinity(rect.Left) ||
            double.IsInfinity(rect.Top) || double.IsInfinity(rect.Right) || double.IsInfinity(rect.Bottom))
            return Rect.Empty;
        return rect;
    }

    static string RuntimeId(UI node)
    {
        var rid = node.GetCachedPropertyValue(UI.RuntimeIdProperty, true) as int[];
        Require(rid != null && rid.Length > 0, "无法识别控件身份，请重新读取窗口。");
        return string.Join(".", rid);
    }

    static Item CurrentItem(Target t, Item item, bool includeBounds = false)
    {
        if (item.hwnd == IntPtr.Zero)
        {
            bool wpf = includeBounds && item.wpfCheckBox && Native.IsWpfWindow(t.H);
            var node = item.node.GetUpdatedCache(wpf ? WpfLocationDetails : includeBounds ? LocationDetails : Details);
            return ReadItem(t, node, RuntimeId(node), includeBounds, wpf);
        }
        Item live;
        return Native.TryFormsItem(t, item.hwnd, out live, includeBounds) ? live : null;
    }

    static Item ReadItem(Target t, UI node, string rid, bool includeBounds, bool wpf)
    {
        var c = node.Cached;
        var h = new IntPtr(c.NativeWindowHandle);
        if (c.ProcessId != t.Pid || (h != IntPtr.Zero && !Native.Owns(t, h)))
            return null;
        Require(!c.IsPassword, Password);
        var type = c.ControlType;
        if (c.IsOffscreen || type == null || type == ControlType.TitleBar)
            return null;
        string richClass = Native.RichEditClass(h, type);
        var radio = c.IsEnabled && type == ControlType.RadioButton ? Native.GetRadioRoute(t, h) : null;
        bool selectionRow = type == ControlType.TreeItem || type == ControlType.DataItem;
        bool? selected = selectionRow ? node.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) as bool? : null;
        string op = "";
        ExpandCollapseState? expansion = null;
        double? minimum = null, maximum = null, position = null;
        if (c.IsEnabled)
        {
            if ((type == ControlType.ComboBox || type == ControlType.TreeItem) && Flag(node, UI.IsExpandCollapsePatternAvailableProperty) &&
                node.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true) is ExpandCollapseState branch &&
                (branch == ExpandCollapseState.Collapsed || branch == ExpandCollapseState.Expanded || branch == ExpandCollapseState.PartiallyExpanded))
                expansion = branch;
            if (richClass != null && !Equals(node.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true), true) &&
                Native.CanDirect(t, h, type, "set"))
                op = "set";
            else if (richClass == null && type == ControlType.Edit && Flag(node, UI.IsValuePatternAvailableProperty) &&
                Equals(node.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true), false))
                op = "set";
            else if ((type == ControlType.Button || type == ControlType.Hyperlink || type == ControlType.MenuItem) &&
                Flag(node, UI.IsInvokePatternAvailableProperty))
                op = "press";
            else if (type == ControlType.CheckBox && Flag(node, UI.IsTogglePatternAvailableProperty))
                op = "toggle";
            else if (((type == ControlType.TabItem || type == ControlType.ListItem || type == ControlType.RadioButton) &&
                (radio != null || Flag(node, UI.IsSelectionItemPatternAvailableProperty))) ||
                (selectionRow && selected.HasValue && Flag(node, UI.IsSelectionItemPatternAvailableProperty)))
                op = "select";
            else if (type == ControlType.Slider && Flag(node, UI.IsRangeValuePatternAvailableProperty) &&
                Equals(node.GetCachedPropertyValue(RangeValuePattern.IsReadOnlyProperty, true), false) &&
                node.GetCachedPropertyValue(RangeValuePattern.MinimumProperty, true) is double low &&
                node.GetCachedPropertyValue(RangeValuePattern.MaximumProperty, true) is double high &&
                node.GetCachedPropertyValue(RangeValuePattern.ValueProperty, true) is double value &&
                !double.IsInfinity(low) && !double.IsInfinity(high) && low < high && value >= low && value <= high)
            {
                op = "range";
                minimum = low;
                maximum = high;
                position = value;
            }
            else if (Flag(node, UI.IsScrollPatternAvailableProperty) && Flag(node, ScrollPattern.VerticallyScrollableProperty) &&
                node.GetCachedPropertyValue(ScrollPattern.VerticalScrollPercentProperty, true) is double percent && percent >= 0 && percent <= 100)
            {
                op = "scroll";
                minimum = 0;
                maximum = 100;
                position = percent;
            }
        }
        // Some RichEdit providers derive Name from the document. Use a stable field label instead.
        string name = richClass == null ? Short(c.Name) : "富文本编辑框";
        if (name == "" && expansion.HasValue)
            name = type == ControlType.ComboBox ? "组合框" : "树节点";
        if (op == "" && name == "")
            return null;
        if (name == "" && op == "scroll")
            name = "垂直滚动区域";
        if (name == "" && op == "range")
            name = "滑块";
        bool wpfCheckBox = wpf && op == "toggle" && h == IntPtr.Zero &&
            Equals(node.GetCachedPropertyValue(UI.FrameworkIdProperty, true), "WPF") &&
            Equals(node.GetCachedPropertyValue(UI.ClassNameProperty, true), "CheckBox");
        bool? checkState = null;
        if (op == "toggle" && node.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, true) is ToggleState state)
        {
            name += " [" + state + "]";
            if (wpfCheckBox && (state == ToggleState.On || state == ToggleState.Off))
                checkState = state == ToggleState.On;
        }
        if (selectionRow ? selected == true : op == "select" && Flag(node, SelectionItemPattern.IsSelectedProperty))
            name += " [已选]";
        return new Item
        {
            node = node,
            kind = type.ProgrammaticName.Replace("ControlType.", ""),
            name = name,
            op = op,
            rid = rid,
            nativeName = richClass == null ? c.Name : name,
            selected = selected,
            checkState = checkState,
            wpfCheckBox = wpfCheckBox,
            selectionDenial = !selectionRow || op == "select" ? null : !c.IsEnabled ? "此项目已禁用，无法选择。" :
                "此项目未提供可核实的辅助功能选择。",
            minimum = minimum,
            maximum = maximum,
            position = position,
            expansion = expansion,
            bounds = includeBounds ? Bounds(c.BoundingRectangle) : Rect.Empty,
            richClass = richClass,
            radio = radio,
            direct = op == "select" ? radio != null : op != "" && ((op == "set" && richClass != null) || Native.CanDirect(t, h, type, op))
        };
    }

    internal static View ReadView(Target t, bool picture, CancellationToken cancel, bool includeBounds)
    {
        return ReadWindow(t, () =>
        {
            var forms = Native.TryForms(t, cancel, includeBounds);
            if (forms != null)
            {
                forms.classic = true;
                return forms;
            }
            var tree = new WindowTree(t, cancel);
            if (picture)
                RequireSingleProcess(!tree.foreign);
            var result = tree.Project(includeBounds);
            bool owned = Native.CheckChildren(t, cancel);
            if (picture)
                RequireSingleProcess(owned);
            result.controlsOnly = result.mixedProcesses = tree.foreign || !owned;
            result.wpf &= owned;
            t.Check();
            return result;
        }, cancel);
    }

    public static View Scan(Target t, bool picture, CancellationToken cancel, bool exact = true, bool burst = false,
        int maximum = 1440, Int32Rect region = default(Int32Rect), int expectedWidth = 0, int expectedHeight = 0,
        bool optionalPicture = false)
    {
        // Always perform the full privacy scan. A mixed window projects only
        // verified controls from the target process. No pixels are requested.
        var view = ReadView(t, picture && !optionalPicture, cancel, true);
        if (optionalPicture && (view.controlsOnly || view.truncated))
        {
            cancel.ThrowIfCancellationRequested();
            view.controlsOnly = true;
            return view;
        }
        if (picture)
        {
            Require(!view.truncated, "页面控件过多，无法完整检查。请关闭画面，仅用控件。");
            // The complete scan above is the pre-capture check. Check again before releasing pixels.
            view.image = Native.CheckedShot(t, cancel, view, exact, burst, maximum, region, expectedWidth, expectedHeight);
        }
        cancel.ThrowIfCancellationRequested();
        return view;
    }
    internal static double ParseNumber(string text)
    {
        double n;
        Require(!string.IsNullOrEmpty(text) && text.Length <= 32 && Regex.IsMatch(text, @"\A-?[0-9]+(?:\.[0-9]+)?\z"), "数值格式无效，请使用十进制数字。");
        Require(double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n) &&
            !double.IsInfinity(n) && !double.IsNaN(n), "数值超出可用范围。");
        return n;
    }
    public static Item Resolve(View v, Step s) => Resolve(v, s, true);
    // For rendering and draft diagnostics only. Act always revalidates the live target.
    internal static Item ResolveSnapshot(View v, Step s) => Resolve(v, s, false);
    static Item Resolve(View v, Step s, bool revalidateRadio)
    {
        Require(v != null && DateTime.UtcNow - v.created < TimeSpan.FromMinutes(2), "观察已过期，请重新读取。");
        Require(s != null, "缺少控件操作。");
        var candidates = v.items.Where(x => x.id == s.id).Take(2).ToList();
        var i = candidates.Count == 1 ? candidates[0] : null;
        if (s.op == "select" && i?.selectionDenial != null)
            throw new Exception(i.selectionDenial);
        Require(i != null && i.Supports(s.op), "控件编号或动作不匹配。");
        if (Step.IsExpansion(s.op))
        {
            Require(!v.truncated, "读取的控件列表不完整，无法确认展开或收起的目标。");
            Require(string.IsNullOrEmpty(s.text), "展开和收起无需输入内容。");
        }
        Require(s.op != "set" || (!string.IsNullOrEmpty(s.text) && s.text.Length <= 2000), "输入须为 1 至 2000 字符。");
        Require(s.op != "set" || s.text.IndexOf('\0') < 0, "输入不能包含空字符。");
        if (s.op == "range" || s.op == "scroll")
        {
            double n = ParseNumber(s.text);
            Require(i.minimum.HasValue && i.maximum.HasValue && n >= i.minimum.Value && n <= i.maximum.Value, "数值不在控件的可用范围内。");
        }
        // Session uses Resolve before the confirmation callback. Revalidate this route
        // there as well as after confirmation, without changing the other controls' flow.
        if (revalidateRadio && s.op == "select" && i.radio != null)
            RevalidateItem(v.target, i);
        return i;
    }
    static Item RevalidateItem(Target target, Item item)
    {
        return ReadWindow(target, () =>
        {
            target.Check();
            if (item.richClass != null || item.radio != null)
                Native.CheckChildren(target, CancellationToken.None);
            var live = CurrentItem(target, item);
            Require(SameItem(item, live), Changed);
            if (live.radio != null)
                Native.ReadRadioSelection(target, live.radio);
            return live;
        }, CancellationToken.None);
    }
    public static bool Direct(View v, Step s) => RevalidateItem(v.target, Resolve(v, s, false)).IsDirect(s.op);
    public static string Warning(View v, Step s, bool strict)
    {
        bool direct = Direct(v, s);
        Require(!strict || direct, "已启用仅定向消息。目标控件需要 UI 自动化，已停止。");
        return direct ? "定向窗口消息。应用本身仍可弹窗或切换焦点。" : "此控件需要 UI 自动化，可能将窗口切到前台。";
    }
    internal static bool SameItem(Item original, Item live, bool selectionReceipt = false)
    {
        if (live == null || live.rid != original.rid || live.op != original.op || live.kind != original.kind ||
            (selectionReceipt ? live.nativeName != original.nativeName : live.name != original.name || live.selected != original.selected ||
                original.hwnd != IntPtr.Zero && live.checkState != original.checkState) ||
            live.direct != original.direct || live.richClass != original.richClass || live.minimum != original.minimum ||
            live.maximum != original.maximum || live.position != original.position || !Native.RadioRoute.Same(original.radio, live.radio))
            return false;
        if (original.hwnd != IntPtr.Zero)
            return live.hwnd == original.hwnd && live.nativeName == original.nativeName;
        var before = original.node.Cached;
        var after = live.node.Cached;
        return before.NativeWindowHandle == after.NativeWindowHandle && before.AutomationId == after.AutomationId &&
            (original.richClass != null || before.Name == after.Name);
    }

    const string SelectionContainerUnavailable = "无法核实此项目所属的窗口内选择组。";
    const string SelectionUncertain = "无法确认此项目是组内唯一选中项，请先检查窗口。";

    static void CheckSelectionContainer(Target target, UI container, CancellationToken cancel)
    {
        Require(container != null, SelectionContainerUnavailable);
        // A windowless container must lead to a window owned by the authorized target.
        var ancestor = container;
        for (int depth = 0; ancestor != null && depth < 96; depth++, ancestor = TreeWalker.RawViewWalker.GetParent(ancestor))
        {
            cancel.ThrowIfCancellationRequested();
            var current = ancestor.Current;
            Require(current.ProcessId == target.Pid, SelectionContainerUnavailable);
            Require(!current.IsPassword, Password);
            if (current.NativeWindowHandle != 0)
            {
                Require(Native.Owns(target, new IntPtr(current.NativeWindowHandle)), SelectionContainerUnavailable);
                return;
            }
        }
        // Some native peers return a detached reference to the same raw-tree element.
        Require(new WindowTree(target, cancel).Contains(container), SelectionContainerUnavailable);
    }

    static bool OnlySelected(AutomationElement[] items, UI node) => items.Length == 1 && items[0] == node;

    static void SelectRow(Target target, Item item, CancellationToken cancel, Action beforeDispatch)
    {
        var route = ReadWindow(target, () =>
        {
            var itemPattern = (SelectionItemPattern)item.node.GetCurrentPattern(SelectionItemPattern.Pattern);
            var container = itemPattern.Current.SelectionContainer;
            CheckSelectionContainer(target, container, cancel);
            Require(container.TryGetCurrentPattern(SelectionPattern.Pattern, out object provider), SelectionContainerUnavailable);
            var group = (SelectionPattern)provider;
            var existing = group.Current.GetSelection();
            Require(existing.Any(x => x == item.node) == (item.selected == true) &&
                SameItem(item, CurrentItem(target, item)), Changed);
            return (itemPattern, container, group, alreadySelected: OnlySelected(existing, item.node));
        }, cancel);
        target.Check();
        cancel.ThrowIfCancellationRequested();
        if (route.alreadySelected)
            return;

        Native.BeforeControlDispatch(cancel, beforeDispatch);
        route.itemPattern.Select();
        bool verified = ReadWindow(target, () =>
        {
            var clock = Stopwatch.StartNew();
            do
            {
                cancel.ThrowIfCancellationRequested();
                target.Check();
                var current = CurrentItem(target, item);
                Require(SameItem(item, current, selectionReceipt: true) &&
                    route.itemPattern.Current.SelectionContainer == route.container, SelectionUncertain);
                if (current.selected == true && OnlySelected(route.group.Current.GetSelection(), current.node))
                    return true;
            } while (clock.ElapsedMilliseconds < 400 && !cancel.WaitHandle.WaitOne(30));
            cancel.ThrowIfCancellationRequested();
            return false;
        }, cancel);
        Require(verified, SelectionUncertain);
    }

    public static void Apply(View v, Step s, CancellationToken cancel, bool strict = false, Action beforeDispatch = null,
        Func<View, Item> verifyObservation = null, Action commitWpfToggle = null)
    {
        cancel.ThrowIfCancellationRequested();
        var original = Resolve(v, s, false);
        bool expansion = Step.IsExpansion(s.op);
        Require(!strict || !expansion, "展开和收起需要辅助功能，后台模式已停止。");
        // 指代操作还须核对所指位置及引导时保留的控件身份。
        bool verifyLocation = verifyObservation != null;
        var fresh = ReadView(v.target, false, cancel, verifyLocation);
        cancel.ThrowIfCancellationRequested();
        var retained = verifyObservation?.Invoke(fresh);
        var item = fresh.items.FirstOrDefault(x => x.id == s.id);
        Require(SameItem(original, item) && fresh.items.Count(x => x.rid == original.rid) == 1 &&
            (!expansion || !fresh.truncated && item.expansion == original.expansion), Changed);
        if (s.selectionName != null)
        {
            var matches = SelectionMatches(fresh, s.selectionName).Take(2).ToArray();
            Require(!fresh.truncated && matches.Length == 1 && matches[0] == item, Changed);
        }
        if (s.expansionName != null)
        {
            var matches = fresh.items.Where(x => x.expansion.HasValue &&
                string.Equals(s.expansionName, x.ExpansionName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            Require(!fresh.truncated && matches.Length == 1 && matches[0] == item, Changed);
        }
        var live = ReadWindow(v.target, () => CurrentItem(v.target, retained ?? item, verifyLocation), cancel);
        Require(SameItem(original, live) && (!expansion || live.expansion == original.expansion) &&
            (!verifyLocation || live.bounds == original.bounds && live.nativeName == original.nativeName), Changed);
        bool wpfSwitch = verifyLocation && s.op == "toggle" && original.wpfCheckBox;
        Require(commitWpfToggle == null || wpfSwitch, Changed);
        if (wpfSwitch)
            Require(live.wpfCheckBox && live.checkState.HasValue && live.checkState == original.checkState, Changed);
        bool direct = live.IsDirect(s.op);
        Require(!strict || direct, "控件不支持定向消息。");
        Require(!s.EmptyOnly || strict && direct && s.op == "set" && live.hwnd != IntPtr.Zero &&
            live.hwnd == original.hwnd && live.richClass == null && live.kind == "Edit", Changed);
        v.target.Check();
        cancel.ThrowIfCancellationRequested();
        try
        {
            if (direct)
            {
                if (live.radio != null)
                {
                    Native.SelectRadio(v.target, live.radio, cancel, beforeDispatch);
                    return;
                }
                if (live.hwnd != IntPtr.Zero)
                {
                    ControlType type = live.kind == "Edit" ? ControlType.Edit : live.kind == "Button" ? ControlType.Button : ControlType.CheckBox;
                    Require(Native.CanDirect(v.target, live.hwnd, type, s.op), Changed);
                    Native.SendControl(v.target, live.hwnd, s.op == "set" ? s.text : null, cancel, beforeDispatch, s.EmptyOnly);
                    return;
                }
                Require(Native.Classic(v.target, live.node, s.op == "set" ? s.text : null, false, cancel, live.richClass, beforeDispatch), Changed);
                return;
            }
            var node = live.node;
            switch (s.op)
            {
                case "expand":
                case "collapse":
                    var branch = (ExpandCollapsePattern)node.GetCurrentPattern(ExpandCollapsePattern.Pattern);
                    var state = branch.Current.ExpandCollapseState;
                    Require(!node.Current.IsPassword, Password);
                    Require(node.Current.IsEnabled && state == original.expansion, Changed);
                    if (state == s.ExpectedExpansion)
                        break;
                    Native.BeforeControlDispatch(cancel, beforeDispatch);
                    if (s.op == "expand")
                        branch.Expand();
                    else
                        branch.Collapse();
                    break;
                case "range":
                    var range = (RangeValuePattern)node.GetCurrentPattern(RangeValuePattern.Pattern);
                    var value = ParseNumber(s.text);
                    Native.BeforeControlDispatch(cancel, beforeDispatch);
                    range.SetValue(value);
                    break;
                case "scroll":
                    var scroll = (ScrollPattern)node.GetCurrentPattern(ScrollPattern.Pattern);
                    var percent = ParseNumber(s.text);
                    Native.BeforeControlDispatch(cancel, beforeDispatch);
                    scroll.SetScrollPercent(ScrollPattern.NoScroll, percent);
                    break;
                case "set":
                    var input = (ValuePattern)node.GetCurrentPattern(ValuePattern.Pattern);
                    Native.BeforeControlDispatch(cancel, beforeDispatch);
                    input.SetValue(s.text);
                    break;
                case "press":
                    var button = (InvokePattern)node.GetCurrentPattern(InvokePattern.Pattern);
                    Native.BeforeControlDispatch(cancel, beforeDispatch);
                    button.Invoke();
                    break;
                case "select":
                    if (live.SelectionRow)
                    {
                        SelectRow(v.target, live, cancel, beforeDispatch);
                        break;
                    }
                    var selection = (SelectionItemPattern)node.GetCurrentPattern(SelectionItemPattern.Pattern);
                    Native.BeforeControlDispatch(cancel, beforeDispatch);
                    selection.Select();
                    break;
                case "toggle":
                    var toggle = (TogglePattern)node.GetCurrentPattern(TogglePattern.Pattern);
                    Native.BeforeControlDispatch(cancel, beforeDispatch);
                    if (wpfSwitch)
                    {
                        // Checking foreground ownership can take time. Read the state again after that check.
                        Require(Equals(node.GetCurrentPropertyValue(TogglePattern.ToggleStateProperty, true),
                            live.checkState == true ? ToggleState.On : ToggleState.Off), Changed);
                        Native.BeforeControlDispatch(cancel, commitWpfToggle);
                    }
                    toggle.Toggle();
                    break;
                default:
                    throw new Exception("未知操作。");
            }
        }
        catch (ElementNotAvailableException) { throw new Exception("控件已变化，请检查窗口和操作结果。"); }
        catch (ElementNotEnabledException) { throw new Exception("控件不可用，请重新读取窗口。"); }
        catch (UnauthorizedAccessException) { throw new Exception("当前权限无法操作此控件。"); }
        catch (COMException) { throw new Exception("操作回执不明确，请检查窗口。不会自动重试。"); }
        catch (TimeoutException) { throw new Exception("操作等待超时，请检查窗口。不会自动重试。"); }
        catch (InvalidOperationException) { throw new Exception("控件状态已变化，请检查窗口和操作结果。"); }
        catch (ArgumentException) { throw new Exception("控件拒绝了操作，请检查窗口和输入内容。"); }
    }
    internal static void CheckExpansion(View prior, View view, Item original, Step step)
    {
        var item = view.items.SingleOrDefault(i => i.rid == original.rid);
        Require(!view.truncated && item?.expansion == step.ExpectedExpansion && item.kind == original.kind &&
            item.node.Cached.NativeWindowHandle == original.node.Cached.NativeWindowHandle &&
            item.node.Cached.AutomationId == original.node.Cached.AutomationId, "未能核对控件的展开或收起状态。");
        if (original.kind != "TreeItem")
            return;
        // Some providers focus and select a different row while toggling a branch.
        // Compare existing peers only. Newly revealed descendants have no prior state.
        foreach (var row in prior.items.Where(r => r.kind == "TreeItem" && r.selected.HasValue))
        {
            var matches = view.items.Where(r => r.kind == row.kind && r.rid == row.rid).Take(2).ToArray();
            if (matches.Length == 0 && row.selected == false)
                continue;
            Require(matches.Length == 1 && matches[0].nativeName == row.nativeName &&
                matches[0].selected == row.selected, "树的选中项已变化或无法核实，已停止后续操作。请重新读取并检查当前选择。");
        }
    }
    internal static readonly Regex ExpansionCommand = new Regex(
        @"\A(?:(?<open>展开)\s*|收起\s*|(?<open>expand)\s+|collapse\s+)(?:(?<number>#[0-9]+)|「(?<label>[^」\r\n]+)」|(?<label>[^#@「」\s][^「」\r\n]*))\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    internal static readonly Regex Adjustment = new Regex(@"^(调节|滚动到|range|scroll to)\s+(#\d+|「[^」]+」|[^#「\s][^「」]*?)\s+(-?[0-9]+(?:\.[0-9]+)?)(%?)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    internal static string AdjustmentOp(Match m)
    {
        bool scroll = m.Groups[1].Value == "滚动到" || m.Groups[1].Value.Equals("scroll to", StringComparison.OrdinalIgnoreCase);
        var n = ParseNumber(m.Groups[3].Value);
        Require(scroll ? n >= 0 && n <= 100 : m.Groups[4].Value == "", "滚动百分比应在 0 到 100 之间，滑块请使用控件数值。");
        return scroll ? "scroll" : "range";
    }

    static IEnumerable<Item> SelectionMatches(View v, string name) => v.items.Where(x =>
        (x.op == "select" || x.SelectionRow) && name.Equals(x.SelectionName, StringComparison.OrdinalIgnoreCase));

    internal static string SelectionKey(View v, Item item)
    {
        string name = item.SelectionName;
        return !v.truncated && !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(new[] { '「', '」', '\n', '\r' }) < 0 &&
            SelectionMatches(v, name).Take(2).Count() == 1 ? "「" + name + "」" : "#" + item.id;
    }

    static Step ParseSelection(View v, string key)
    {
        if (Regex.IsMatch(key, @"\A#[0-9]+\z"))
        {
            var numbered = v.items.FirstOrDefault(x => key == "#" + x.id);
            Require(numbered != null, "找不到此编号，请重新读取窗口。");
            var step = new Step { op = "select", id = numbered.id };
            Resolve(v, step, false);
            return step;
        }
        if (key.StartsWith("「", StringComparison.Ordinal) || key.EndsWith("」", StringComparison.Ordinal))
        {
            Require(key.Length > 2 && key[0] == '「' && key[key.Length - 1] == '」', "请用成对的「」标出项目名称，或使用 #编号。");
            key = key.Substring(1, key.Length - 2);
        }
        Require(key.Length > 0, "请指定要选择的项目名称或 #编号。");
        Require(!v.truncated, "控件列表未完整显示。请用 #编号 指定。");
        var matches = SelectionMatches(v, key).Take(2).ToArray();
        Require(matches.Length == 1, matches.Length == 0 ? "没找到可操作的「" + key + "」，请点读取窗口查看编号。" :
            "匹配到多个控件，请用 #编号 指定。");
        var result = new Step { op = "select", id = matches[0].id, selectionName = key };
        Resolve(v, result, false);
        return result;
    }

    public static Step Parse(View v, string line)
    {
        var branch = ExpansionCommand.Match(line.Trim());
        if (branch.Success)
        {
            var number = branch.Groups["number"];
            string label = branch.Groups["label"].Value.Trim();
            var matches = v.items.Where(i => i.expansion.HasValue && (number.Success ? number.Value == "#" + i.id :
                string.Equals(label, i.ExpansionName, StringComparison.OrdinalIgnoreCase))).Take(2).ToList();
            Require(matches.Count == 1, matches.Count == 0 ? "没找到支持展开或收起的控件，请先读取窗口。" : "匹配到多个控件，请用 #编号 指定。");
            var step = new Step
            {
                id = matches[0].id,
                op = branch.Groups["open"].Success ? "expand" : "collapse",
                expansionName = number.Success ? null : label
            };
            ResolveSnapshot(v, step);
            return step;
        }
        var change = Adjustment.Match(line.Trim());
        if (change.Success)
        {
            string op = AdjustmentOp(change), label = change.Groups[2].Value.Trim('「', '」').Trim();
            var rows = v.items.Where(x => x.op == op && (label == "#" + x.id || label.Equals(x.name, StringComparison.OrdinalIgnoreCase))).ToList();
            Require(rows.Count == 1, "未找到唯一可调控件，请读取窗口后按 #编号 操作。");
            var step = new Step { op = op, id = rows[0].id, text = change.Groups[3].Value };
            Resolve(v, step);
            return step;
        }
        var match = Regex.Match(line.Trim(), @"^(?:在\s*(#\d+|「[^」]+」)\s*)?(输入|填写|点击|单击|选择|切换|按下)\s*(.+)$");
        Require(match.Success, "例如「输入 上海」「在 #2 输入 上海」或「点击 保存」。每行一条。");
        var verb = match.Groups[2].Value;
        bool set = verb == "输入" || verb == "填写";
        string operation = set ? "set" : verb == "选择" ? "select" : verb == "切换" ? "toggle" : verb == "按下" ? "press" : "";
        string val = match.Groups[3].Value.Trim();
        if (operation == "select")
        {
            Require(!match.Groups[1].Success, "请选择一个项目，请使用「选择 项目名称」或「选择 #编号」。");
            return ParseSelection(v, val);
        }
        string key = (set ? match.Groups[1].Value : val).Trim('「', '」');
        var found = v.items.Where(x => x.op != "" && !(x.SelectionRow && x.op == "select") && (x.op == "set") == set && !x.Numeric && (operation == "" || x.op == operation) && (key == "" || key == "#" + x.id || key.Equals(x.name.Split(new[] { " [" }, StringSplitOptions.None)[0], StringComparison.OrdinalIgnoreCase))).ToList();
        Require(found.Count == 1, found.Count == 0 ? "没找到可操作的「" + key + "」，请点读取窗口查看编号。" : "匹配到多个控件，请用 #编号 指定。");
        return new Step { op = found[0].op, id = found[0].id, text = set ? val : "" };
    }
}
