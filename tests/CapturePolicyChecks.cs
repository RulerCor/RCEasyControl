using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using PixelFormats = System.Windows.Media.PixelFormats;

// build.ps1 -TestMain CapturePolicyChecks -TestSources tests/CapturePolicyChecks.cs
// Run CapturePolicyChecks.exe on an interactive desktop, with the standard capture DLL.
// The optional graphics DLL is exercised through the host's public frame ABI.
static class CapturePolicyChecks
{
    const int Width = 256, Height = 144, ReplyTimeoutMs = 6000;
    const uint NoActivate = 0x0010, NoOwnerZOrder = 0x0200, NoSize = 0x0001, NoMove = 0x0002;
    const uint ExcludeFromCapture = 0x11, NextInZOrder = 2; // WDA_EXCLUDEFROMCAPTURE, GW_HWNDNEXT
    const string ModeVariable = "RCEASYCONTROL_CAPTURE";
    const string TargetTitle = "RCEasyControl capture policy fixture";
    const string FieldName = "Fixture input", ButtonName = "Fixture submit", CoverName = "Cover only";
    const string StaleTarget = "请重新选择", OutsideMonitor = "不在显示器范围内", Protected = "受保护";
    static readonly IntPtr Bottom = new IntPtr(1);
    static readonly Color Anchor = Color.FromArgb(218, 156, 41);
    static readonly Color Initial = Color.FromArgb(34, 100, 214);
    static readonly Color Changed = Color.FromArgb(40, 177, 99);
    static readonly Color Restored = Color.FromArgb(207, 76, 127);

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            if (args.Length == 1 && args[0] == "--fixture")
            {
                RunFixture();
                return 0;
            }
            Require(args.Length == 0, "Usage: CapturePolicyChecks.exe");
            using (var self = Process.GetCurrentProcess())
            {
                Require(Environment.UserInteractive && self.SessionId != 0,
                    "An interactive Windows session is required.");
                string executable = self.MainModule.FileName;
                string previous = Environment.GetEnvironmentVariable(ModeVariable);
                try
                {
                    Environment.SetEnvironmentVariable(ModeVariable, "standard");
                    RunRoute(executable, "standard", false);

                    Environment.SetEnvironmentVariable(ModeVariable, "auto");
                    bool pluginPresent = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                        "RCEasyControl.Graphics.dll"));
                    Require(GraphicsBridge.Enabled == pluginPresent,
                        "The supplied graphics DLL was not accepted by the host.");
                    RunRoute(executable, pluginPresent ? "auto (graphics ABI)" : "auto (standard fallback)",
                        pluginPresent);
                }
                finally
                {
                    Environment.SetEnvironmentVariable(ModeVariable, previous);
                }
            }
            Console.WriteLine("PASS capture policy checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL CapturePolicyChecks: " + error);
            return 1;
        }
    }

    static void RunRoute(string executable, string route, bool accelerated)
    {
        var start = new ProcessStartInfo(executable, "--fixture")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        using (var child = Process.Start(start))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
        {
            Target target = null;
            try
            {
                string ready = Reply(child);
                if (!ready.StartsWith("ready ", StringComparison.Ordinal) ||
                    !long.TryParse(ready.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out long hwnd))
                    throw new InvalidOperationException("The fixture did not provide a window handle.");
                var handle = new IntPtr(hwnd);
                Require(Native.GetWindowThreadProcessId(handle, out int pid) != 0 && pid == child.Id,
                    "The window handle is not owned by the fixture process.");
                target = new Target
                {
                    H = handle,
                    Pid = child.Id,
                    Start = child.StartTime.ToUniversalTime().Ticks,
                    Title = TargetTitle,
                    Exe = child.ProcessName
                };
                target.Check();
                var token = deadline.Token;

                ReadImages(route, "initial", target, Initial, accelerated, token);
                Command(child, "cover");
                ReadImages(route, "fully covered", target, Initial, accelerated, token);
                Command(child, "repaint");
                ReadImages(route, "repainted under full cover", target, Changed, accelerated, token);

                Command(child, "offscreen");
                RejectImages<CaptureUnavailable>(target, OutsideMonitor, token);
                CheckControls(Desktop.Scan(target, false, token), target, false);
                Console.WriteLine("PASS {0} fully off-screen image refusal and controls-only scan", route);
                Command(child, "onscreen");

                Command(child, "protect");
                RejectImages<CaptureUnavailable>(target, Protected, token);
                CheckControls(Desktop.Scan(target, false, token), target, false);
                Console.WriteLine("PASS {0} WDA_EXCLUDEFROMCAPTURE image refusal and controls-only scan", route);
                Command(child, "unprotect");

                using (var cancellation = new CancellationTokenSource())
                {
                    cancellation.Cancel();
                    var cancelled = cancellation.Token;
                    ExpectCancelled(() => Native.CheckedShot(target, cancelled), cancelled);
                    ExpectCancelled(() => Desktop.Scan(target, true, cancelled), cancelled);
                    ExpectCancelled(() => Desktop.Scan(target, false, cancelled), cancelled);
                }
                Console.WriteLine("PASS {0} cancellation", route);
                ReadImages(route, "after clearing protection and cancellation", target, Restored, accelerated, token);

                Command(child, "minimize");
                RejectImages<Exception>(target, StaleTarget, token);
                ExpectRefusal<Exception>(() => Desktop.Scan(target, false, token), StaleTarget);
                Require(Native.IsIconic(handle), "A read restored the minimized fixture.");

                child.StandardInput.Close();
                Require(child.WaitForExit(ReplyTimeoutMs) && child.ExitCode == 0,
                    "The fixture did not close cleanly.");
                RejectImages<Exception>(target, StaleTarget, token);
                ExpectRefusal<Exception>(() => Desktop.Scan(target, false, token), StaleTarget);
                Console.WriteLine("PASS {0} minimized and closed-window refusal", route);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.StandardInput.Close();
                    if (!child.WaitForExit(ReplyTimeoutMs))
                    {
                        child.Kill();
                        child.WaitForExit(ReplyTimeoutMs);
                    }
                }
                if (target != null)
                    GraphicsBridge.Reset(target.H);
            }
        }
    }

    static void ReadImages(string route, string state, Target target, Color marker, bool accelerated,
        CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        var view = Desktop.Scan(target, true, token, exact: false, burst: true);
        double scanMs = timer.Elapsed.TotalMilliseconds;
        CheckControls(view, target, true);
        Require((view.frameRoute != 0) == accelerated, "Desktop.Scan used an unexpected route.");
        CheckFrame(view.image, marker, state + " Desktop.Scan");

        timer.Restart();
        var image = Native.CheckedShot(target, token);
        double shotMs = timer.Elapsed.TotalMilliseconds;
        CheckFrame(image, marker, state + " Native.CheckedShot");
        Console.WriteLine("PASS {0} {1}, route {2}, Scan {3:F1} ms, CheckedShot {4:F1} ms",
            route, state, view.frameRoute, scanMs, shotMs);
    }

    static void CheckControls(View view, Target target, bool picture)
    {
        Require(view.target.H == target.H && view.target.Pid == target.Pid && view.target.Start == target.Start &&
            !view.truncated && (view.image != null) == picture && (picture || view.frameRoute == 0),
            "Scan returned the wrong target or picture state.");
        Require(view.items.Count(item => item.name == FieldName && item.op == "set") == 1 &&
            view.items.Count(item => item.name == ButtonName && item.op == "press") == 1 &&
            !view.items.Any(item => item.name == CoverName), "Scan did not return the fixture's own controls.");
    }

    static void CheckFrame(BitmapSource image, Color marker, string state)
    {
        Require(image != null && image.IsFrozen && image.Format == PixelFormats.Bgra32 &&
            image.PixelWidth == Width && image.PixelHeight == Height, state + " returned an invalid fixture frame.");
        CheckSwatch(image, 35, 108, Anchor, state);
        CheckSwatch(image, 189, 108, marker, state);
    }

    static void CheckSwatch(BitmapSource image, int x, int y, Color expected, string state)
    {
        var bytes = new byte[36];
        image.CopyPixels(new System.Windows.Int32Rect(x - 1, y - 1, 3, 3), bytes, 12, 0);
        for (int i = 0; i < bytes.Length; i += 4)
        {
            Require(Math.Abs(bytes[i] - expected.B) <= 8 && Math.Abs(bytes[i + 1] - expected.G) <= 8 &&
                Math.Abs(bytes[i + 2] - expected.R) <= 8, state + " did not return the expected fixture swatches.");
        }
    }

    static void RejectImages<T>(Target target, string reason, CancellationToken token) where T : Exception
    {
        ExpectRefusal<T>(() => Native.CheckedShot(target, token, burst: true), reason);
        ExpectRefusal<T>(() => Desktop.Scan(target, true, token, exact: false, burst: true), reason);
    }

    // Match the policy reason so a frame timeout or a missing DLL cannot count as a refusal.
    static void ExpectRefusal<T>(Action read, string reason) where T : Exception
    {
        try
        {
            read();
        }
        catch (T error) when (error.Message.IndexOf(reason, StringComparison.Ordinal) >= 0) { return; }
        throw new InvalidOperationException("Expected a capture policy refusal containing " + reason + ".");
    }

    static void ExpectCancelled(Action read, CancellationToken token)
    {
        try
        {
            read();
        }
        catch (OperationCanceledException error) when (error.CancellationToken == token) { return; }
        throw new InvalidOperationException("The read did not honor the supplied cancellation token.");
    }

    static string Reply(Process child)
    {
        var response = child.StandardOutput.ReadLineAsync();
        Require(response.Wait(ReplyTimeoutMs) && response.Result != null, "The fixture did not reply.");
        return response.Result;
    }

    static void Command(Process child, string command)
    {
        child.StandardInput.WriteLine(command);
        child.StandardInput.Flush();
        Require(Reply(child) == "ok", "Fixture command failed: " + command);
    }

    static void RunFixture()
    {
        Forms.Application.EnableVisualStyles();
        Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException);
        Rectangle work = Forms.Screen.PrimaryScreen.WorkingArea;
        Require(work.Width >= Width + 24 && work.Height >= Height + 24, "The monitor work area is too small.");
        var location = new Point(work.Right - Width - 12, work.Bottom - Height - 12);
        int outsideX = Forms.Screen.AllScreens.Max(screen => screen.Bounds.Right) + 128;
        using (var target = new QuietForm { Text = TargetTitle, Location = location })
        using (var cover = new QuietForm
        {
            Text = "RCEasyControl fixture cover",
            Location = location,
            BackColor = Color.FromArgb(128, 30, 156)
        })
        {
            var edit = new Forms.TextBox
            {
                AccessibleName = FieldName,
                Text = "Example",
                Location = new Point(12, 12),
                Width = 170
            };
            var button = new Forms.Button { Text = ButtonName, Bounds = new Rectangle(12, 41, 135, 29) };
            target.Controls.AddRange(new Forms.Control[] { edit, button });
            cover.Controls.Add(new Forms.Button { Text = CoverName, Bounds = button.Bounds });
            Color marker = Initial;
            target.Paint += (_, e) =>
            {
                using (var anchor = new SolidBrush(Anchor))
                using (var swatch = new SolidBrush(marker))
                {
                    e.Graphics.FillRectangle(anchor, 17, 90, 36, 36);
                    e.Graphics.FillRectangle(swatch, 165, 90, 48, 36);
                }
            };

            Action verifyQuiet = () =>
            {
                var foreground = Native.GetForegroundWindow();
                Require(!target.WasActivated && !cover.WasActivated && foreground != target.Handle &&
                    (!cover.IsHandleCreated || foreground != cover.Handle), "A fixture window became active.");
            };
            Action flushPaint = () =>
            {
                target.Refresh();
                if (cover.Visible)
                    cover.Refresh();
                Marshal.ThrowExceptionForHR(DwmFlush());
                verifyQuiet();
            };
            Action<string> change = command =>
            {
                switch (command)
                {
                    case "cover":
                        cover.Show();
                        Move(cover.Handle, Bottom, location, NoMove | NoSize);
                        Move(target.Handle, cover.Handle, location, NoMove | NoSize);
                        break;
                    case "repaint":
                        marker = Changed;
                        break;
                    case "offscreen":
                        cover.Hide();
                        Move(target.Handle, Bottom, new Point(outsideX, location.Y), NoSize);
                        Require(Native.IsWindowVisible(target.Handle) && !Native.IsIconic(target.Handle) &&
                            MonitorFromWindow(target.Handle, 0) == IntPtr.Zero, "The target is not fully off-screen.");
                        break;
                    case "onscreen":
                        Move(target.Handle, Bottom, location, NoSize);
                        Require(MonitorFromWindow(target.Handle, 0) != IntPtr.Zero, "Could not return to the monitor.");
                        break;
                    case "protect":
                        SetAffinity(target.Handle, ExcludeFromCapture);
                        break;
                    case "unprotect":
                        SetAffinity(target.Handle, 0);
                        marker = Restored;
                        break;
                    case "minimize":
                        Native.ShowWindow(target.Handle, 7); // SW_SHOWMINNOACTIVE
                        Require(Native.IsIconic(target.Handle), "The fixture did not minimize.");
                        break;
                    default:
                        throw new InvalidOperationException("Unknown fixture command.");
                }
                flushPaint();
                if (cover.Visible)
                {
                    Require(cover.Bounds.Contains(target.Bounds) && GetWindow(cover.Handle, NextInZOrder) == target.Handle,
                        "The fixture cover is not directly above the entire target.");
                }
            };

            Task server = null;
            target.Shown += (_, __) =>
            {
                Move(target.Handle, Bottom, location, NoSize);
                flushPaint();
                Console.WriteLine("ready " + target.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
                server = Task.Run(() =>
                {
                    try
                    {
                        string command;
                        while ((command = Console.ReadLine()) != null)
                        {
                            target.Invoke(change, command);
                            Console.WriteLine("ok");
                        }
                        target.Invoke(verifyQuiet);
                    }
                    finally
                    {
                        target.BeginInvoke((Action)target.Close);
                    }
                });
            };
            Forms.Application.Run(target);
            server?.GetAwaiter().GetResult();
        }
    }

    sealed class QuietForm : Forms.Form
    {
        internal bool WasActivated;
        internal QuietForm()
        {
            AutoScaleMode = Forms.AutoScaleMode.None;
            FormBorderStyle = Forms.FormBorderStyle.None;
            StartPosition = Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
            ClientSize = new Size(CapturePolicyChecks.Width, CapturePolicyChecks.Height);
        }
        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return parameters;
            }
        }
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0x0006 && (message.WParam.ToInt64() & 0xffff) != 0)
                WasActivated = true;
            base.WndProc(ref message);
        }
    }

    static void Move(IntPtr window, IntPtr after, Point location, uint flags)
    {
        if (!SetWindowPos(window, after, location.X, location.Y, 0, 0, flags | NoActivate | NoOwnerZOrder))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not position the fixture window.");
    }

    static void SetAffinity(IntPtr window, uint affinity)
    {
        if (!SetWindowDisplayAffinity(window, affinity) || !GetWindowDisplayAffinity(window, out uint actual))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set or verify fixture display affinity.");
        Require(actual == affinity, "The requested display affinity is unavailable on this Windows version.");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
}
