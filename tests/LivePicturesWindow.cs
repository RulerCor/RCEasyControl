using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Forms = System.Windows.Forms;

sealed class LivePicturesWindow : IDisposable
{
    internal const int Width = 768, Height = 432;
    internal const string ButtonLabel = "样例按钮";
    internal const string EditLabel = "本地编辑区";
    internal const string EditValue = "仅供测试的本地内容";
    internal const string SensitiveLabel = "样例验证码";
    internal const string WindowTitle = "实时画面合成夹具";
    internal static readonly Color BaseColor = Color.FromArgb(28, 202, 68);
    internal static readonly Color ChangedColor = Color.FromArgb(229, 94, 30);
    internal static readonly Color EditColor = Color.FromArgb(211, 32, 190);
    internal static readonly Color BackgroundColor = Color.FromArgb(27, 85, 219);
    internal static readonly Rectangle ButtonBounds = new Rectangle(32, 42, 264, 110);
    internal static readonly Point ButtonSample = new Point(80, 94);
    internal static readonly Point EditSample = new Point(560, 115);
    internal static readonly Point BackgroundSample = new Point(365, 300);

    const int Transparent = 0x20, ToolWindow = 0x80, Layered = 0x80000, NoActivate = 0x08000000;
    const uint NoActivatePosition = 0x0010, ShowWindowPosition = 0x0040, NoOwnerOrder = 0x0200;
    static readonly IntPtr HwndBottom = new IntPtr(1);
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    readonly Process process;
    readonly bool input;
    internal readonly Target Target;

    internal LivePicturesWindow(bool input)
    {
        this.input = input;
        var executable = typeof(LivePicturesWindow).Assembly.Location;
        process = Process.Start(new ProcessStartInfo(executable, input ? "--fixture-input" : "--fixture-private")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        });
        try
        {
            string line = Receipt();
            LivePicturesChecks.Check(line.StartsWith("就绪 ", StringComparison.Ordinal) &&
                long.TryParse(line.Substring(3), NumberStyles.None, Invariant, out _), "独立夹具进程返回窗口句柄");
            var handle = new IntPtr(long.Parse(line.Substring(3), Invariant));
            LivePicturesChecks.Check(Native.GetWindowThreadProcessId(handle, out int owner) != 0 &&
                owner == process.Id && Native.GetAncestor(handle, 2) == handle, "句柄属于测试刚启动的进程及其顶层窗");
            Target = new Target { H = handle, Pid = owner, Start = Native.Start(owner), Title = WindowTitle, Exe = "合成夹具" };
            CheckPlacement();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Present(string command)
    {
        process.StandardInput.WriteLine(command);
        LivePicturesChecks.Check(Receipt() == "零激活 零点击", "夹具已重绘且没有激活或点击");
        CheckPlacement();
    }

    string Receipt()
    {
        var line = LivePicturesChecks.Take(process.StandardOutput.ReadLineAsync());
        if (line == null)
            throw new InvalidOperationException("独立夹具提前退出。" +
                LivePicturesChecks.Take(process.StandardError.ReadToEndAsync()));
        return line;
    }

    void CheckPlacement()
    {
        Target.Check();
        int styles = GetWindowLong(Target.H, -20);
        const int required = Transparent | ToolWindow | Layered | NoActivate;
        LivePicturesChecks.Check((styles & (required | 8)) == required, "夹具为非置顶、点透、无激活工具窗");
        LivePicturesChecks.Check(DwmGetWindowAttribute(Target.H, 9, out Box bounds, Marshal.SizeOf<Box>()) == 0 &&
            bounds.Right - bounds.Left == Width && bounds.Bottom - bounds.Top == Height, "夹具的合成边界及物理尺寸正确");
        if (input)
        {
            var rect = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            int pixels = Forms.Screen.AllScreens.Select(s => Rectangle.Intersect(rect, s.Bounds)).Sum(r => r.Width * r.Height);
            LivePicturesChecks.Check(pixels == 1, "夹具合成范围在所有显示器上仅相交一像素");
        }
    }

    public void Dispose()
    {
        try
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(3000))
            {
                process.Kill();
                process.WaitForExit(3000);
                throw new TimeoutException("独立夹具未在规定时间内退出。");
            }
            if (Target != null)
                LivePicturesChecks.Check(process.ExitCode == 0, "独立夹具正常退出，退出时仍未激活");
        }
        finally { process.Dispose(); }
    }

    internal static void RequireDesktop(bool input)
    {
        string current = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
        if (!input)
        {
            LivePicturesChecks.Check(current.StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
                "隔离模式通过 PrivateRun 启动");
            return;
        }
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        try
        {
            LivePicturesChecks.Check(DesktopName(desktop) == current, "调用线程位于当前输入桌面");
        }
        finally { if (desktop != IntPtr.Zero) CloseDesktop(desktop); }
    }

    static string DesktopName(IntPtr desktop)
    {
        var text = new StringBuilder(256);
        LivePicturesChecks.Check(desktop != IntPtr.Zero &&
            GetUserObjectInformation(desktop, 2, text, text.Capacity * 2, out _), "可确认当前桌面边界");
        return text.ToString();
    }

    internal static int RunChild(bool input)
    {
        Exception error = null;
        var ui = new Thread(() =>
        {
            try
            {
                ShowFixture(input);
            }
            catch (Exception ex) { error = ex; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        if (error != null)
            throw error;
        return 0;
    }

    static void ShowFixture(bool input)
    {
        RequireDesktop(input);
        var display = Forms.Screen.AllScreens.Select(s => s.Bounds)
            .OrderByDescending(r => r.Right).ThenByDescending(r => r.Bottom).First();
        var position = input ? new Point(display.Right - 1, display.Bottom - 1) : display.Location;
        if (input)
        {
            var area = new Rectangle(position, new Size(Width, Height));
            LivePicturesChecks.Check(Forms.Screen.AllScreens.Select(s => Rectangle.Intersect(area, s.Bounds))
                .Sum(r => r.Width * r.Height) == 1, "显示前确认夹具只占屏幕角落一像素");
        }
        Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException, true);
        using (var window = new Surface(position))
        {
            IntPtr handle = window.Handle;
            LivePicturesChecks.Check(SetLayeredWindowAttributes(handle, 0, 255, 2), "设置点透夹具的合成属性");
            // UIA 可请求激活；只拦截此自建进程的窗体 STA，保持其他线程原样。
            Hook preventActivation = (code, wp, lp) => code == 5 && wp == handle
                ? new IntPtr(1) : CallNextHookEx(IntPtr.Zero, code, wp, lp);
            IntPtr hook = SetWindowsHookEx(5, preventActivation, IntPtr.Zero, GetCurrentThreadId());
            LivePicturesChecks.Check(hook != IntPtr.Zero, "安装夹具窗体线程的激活拦截");
            try
            {
                window.FormClosed += (_, __) => Forms.Application.ExitThread();
                window.Show();
                window.Place();
                window.Refresh();
                var commands = new Thread(() =>
                {
                    try
                    {
                        string command;
                        while ((command = Console.ReadLine()) != null)
                        {
                            string next = command;
                            window.Invoke((Action)(() => window.Change(next)));
                            Console.WriteLine("零激活 零点击");
                        }
                    }
                    catch (Exception e) { Console.Error.WriteLine(e.GetBaseException().Message); }
                    finally { window.BeginInvoke((Action)window.Close); }
                })
                {
                    IsBackground = true
                };
                window.BeginInvoke((Action)(() =>
                {
                    window.VerifyInactive();
                    Console.WriteLine("就绪 " + handle.ToInt64().ToString(Invariant));
                    commands.Start();
                }));
                Forms.Application.Run();
                window.VerifyInactive();
            }
            finally { UnhookWindowsHookEx(hook); GC.KeepAlive(preventActivation); }
        }
    }

    sealed class Surface : Forms.Form
    {
        readonly Point position;
        readonly Forms.Button button;
        readonly Forms.TextBox edit;
        readonly Forms.Label label;
        int activations, clicks;

        internal Surface(Point position)
        {
            this.position = position;
            Text = WindowTitle;
            StartPosition = Forms.FormStartPosition.Manual;
            FormBorderStyle = Forms.FormBorderStyle.None;
            AutoScaleMode = Forms.AutoScaleMode.None;
            ShowInTaskbar = false;
            BackColor = BackgroundColor;
            Bounds = new Rectangle(position, new Size(LivePicturesWindow.Width, LivePicturesWindow.Height));
            button = new Forms.Button
            {
                FlatStyle = Forms.FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                Text = ButtonLabel,
                AccessibleName = ButtonLabel,
                BackColor = BaseColor,
                Bounds = ButtonBounds
            };
            button.Click += (_, __) => clicks++;
            edit = new Forms.TextBox
            {
                Multiline = true,
                Text = EditValue,
                AccessibleName = EditLabel,
                BackColor = EditColor,
                Bounds = new Rectangle(370, 58, 335, 108)
            };
            label = new Forms.Label { Text = "仅在夹具本地显示", Bounds = new Rectangle(385, 197, 290, 84) };
            Controls.AddRange(new Forms.Control[] { button, edit, label });
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var values = base.CreateParams;
                values.ExStyle |= Transparent | ToolWindow | Layered | NoActivate;
                values.X = position.X;
                values.Y = position.Y;
                values.Width = LivePicturesWindow.Width;
                values.Height = LivePicturesWindow.Height;
                return values;
            }
        }

        internal void Place() => LivePicturesChecks.Check(SetWindowPos(Handle, HwndBottom, position.X, position.Y,
            LivePicturesWindow.Width, LivePicturesWindow.Height, NoActivatePosition | NoOwnerOrder), "夹具以无激活方式置底");

        internal void VerifyInactive() => LivePicturesChecks.Check(activations == 0 && clicks == 0 &&
            (!IsHandleCreated || Native.GetForegroundWindow() != Handle), "夹具未成为前台且没有收到点击");

        internal void Change(string command)
        {
            switch (command)
            {
                case "初始":
                    button.BackColor = BaseColor;
                    edit.BackColor = EditColor;
                    label.Text = "仅在夹具本地显示";
                    break;
                case "改变按钮":
                    button.BackColor = ChangedColor;
                    break;
                case "改变编辑区":
                    edit.BackColor = Color.Yellow;
                    break;
                case "显示敏感标签":
                    label.Text = SensitiveLabel;
                    break;
                case "核对":
                    break;
                default:
                    throw new InvalidOperationException("夹具收到未知命令。");
            }
            Place();
            Refresh();
            VerifyInactive();
        }

        protected override void WndProc(ref Forms.Message message)
        {
            switch (message.Msg)
            {
                case 0x0084: // WM_NCHITTEST
                    message.Result = new IntPtr(-1);
                    return;
                case 0x0021: // WM_MOUSEACTIVATE
                    message.Result = new IntPtr(4);
                    return;
                case 0x0006: // WM_ACTIVATE
                    if ((message.WParam.ToInt64() & 0xffff) != 0)
                        activations++;
                    break;
            }
            base.WndProc(ref message);
            if (message.Msg == 0x0046 && message.LParam != IntPtr.Zero) // WM_WINDOWPOSCHANGING
            {
                var next = Marshal.PtrToStructure<WindowPosition>(message.LParam);
                next.Flags |= NoActivatePosition;
                next.X = position.X;
                next.Y = position.Y;
                next.W = LivePicturesWindow.Width;
                next.H = LivePicturesWindow.Height;
                if ((next.Flags & ShowWindowPosition) != 0)
                {
                    next.After = HwndBottom;
                    next.Flags &= ~0x0004u; // SWP_NOZORDER
                }
                Marshal.StructureToPtr(next, message.LParam, false);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        internal int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowPosition
    {
        internal IntPtr Hwnd, After; internal int X, Y, W, H; internal uint Flags;
    }
    delegate IntPtr Hook(int code, IntPtr wp, IntPtr lp);

    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out Box value, int bytes);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder text, int bytes, out int needed);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int kind, Hook hook, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}
