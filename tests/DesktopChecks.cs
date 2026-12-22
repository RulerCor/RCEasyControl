#if DESKTOP_CHECKS
using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using F = System.Windows.Forms;
using W = System.Windows;
using C = System.Windows.Controls;
using I = System.Windows.Interop;

// Compile with /define:DESKTOP_CHECKS /main:DesktopChecks alongside Desktop.cs.
// Run in an interactive Windows session next to RCEasyControl.Capture.dll. The checks use only their own fixtures.
// Pass --edit-safety to run only the native Edit safety checks.
static class DesktopChecks
{
    const string FixtureTitle = "RCEasyControl desktop checks";
    const string FixtureValue = "FixtureValue-53f9";
    const string RewrittenValue = "FixtureWrote-9ca7";
    const int MutateMessage = 0x8037;
    const int EditWriteCountMessage = 0x8038, EditReadbackCountMessage = 0x8039, EditSetMaskMessage = 0x803A;
    const int WmSetText = 0x000C, WmGetText = 0x000D, EmSetLimitText = 0x00C5, EmGetLimitText = 0x00D5;
    const int EmSetPasswordChar = 0x00CC, EmGetPasswordChar = 0x00D2;
    static readonly CancellationToken NoCancel = CancellationToken.None;
    static readonly WindowProc NativeProc = OnNativeMessage;
    static readonly SubclassProc EditProc = OnEditMessage;
    static IntPtr nativeEdit, nativeResult;
    static int editWrites, editReadbacks;
    static bool rewriteEdit, editRewritten;

    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Length == 3 && args[0] == "--fixture")
        {
            if (args[1] == "forms")
                RunForms(args[2]);
            else if (args[1] == "forms-4" || args[1] == "forms-84" || args[1] == "forms-260")
                RunBenchmarkFixture(args[2], int.Parse(args[1].Substring(6), CultureInfo.InvariantCulture));
            else if (args[1] == "wpf" || args[1] == "wpf-password" || args[1] == "wpf-slow")
                RunWpf(args[2], args[1] == "wpf-password", args[1] == "wpf-slow");
            else if (args[1] == "win32" || args[1] == "win32-password" || args[1] == "win32-edit-safety")
                RunNative(args[2], args[1] == "win32-password", args[1] == "win32-edit-safety");
            else
                return 2;
            return 0;
        }
        try
        {
            // UIA client calls run on an MTA, while .NET Framework UI fixtures have an STA pump.
            System.Threading.Tasks.Task.Run(() => RunChecks(args)).GetAwaiter().GetResult();
            Console.WriteLine("PASS RCEasyControl desktop checks");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    static void RunChecks(string[] args)
    {
        if (args.Contains("--benchmark"))
        {
            using (var small = new Fixture("forms-4"))
                Measure(small.Target, 4);
            using (var large = new Fixture("forms-84"))
                Measure(large.Target, 84);
            return;
        }
        using (var editSafety = new Fixture("win32-edit-safety"))
            CheckNativeEditSafety(editSafety);
        if (args.Contains("--edit-safety"))
            return;
        using (var forms = new Fixture("forms"))
            CheckForms(forms.Target);
        using (var wpf = new Fixture("wpf"))
            CheckWpf(wpf.Target);
        using (var native = new Fixture("win32"))
            CheckNative(native);
        using (var password = new Fixture("win32-password"))
            CheckPassword(password.Target);
        using (var password = new Fixture("wpf-password"))
            CheckPassword(password.Target);
        Console.WriteLine("PASS Win32 and WPF password checks");
        using (var many = new Fixture("forms-260"))
        {
            var view = Desktop.Scan(many.Target, false, NoCancel);
            Assert(view.truncated && view.items.Count == 240, "control list limit");
            Reject(() => Desktop.Scan(many.Target, true, NoCancel), "控件过多");
        }
        Console.WriteLine("PASS control list and screenshot limits");
        using (var slow = new Fixture("wpf-slow"))
            CheckTimeout(slow.Target);
        Console.WriteLine("PASS stalled WPF provider timeout and recovery");
    }

    static void CheckForms(Target target)
    {
        var view = Desktop.Scan(target, false, NoCancel);
        var edit = view.items.Single(x => x.op == "set");
        var press = Desktop.Parse(view, "点击 Apply");
        var set = Desktop.Parse(view, "在 「Destination」 输入 南京");
        Assert(view.items.Any(x => x.name == "Read only" && x.op == ""), "read-only edit advertised as writable");
        Assert(view.items.Any(x => x.name == "Disabled" && x.op == ""), "disabled button advertised as actionable");
        Assert(!new JavaScriptSerializer().Serialize(view.Data()).Contains(FixtureValue), "serialized editable value");
        Reject(() => Desktop.Parse(view, "点击 Duplicate"), "多个控件");
        Reject(() => Desktop.Resolve(view, new Step { id = edit.id, op = "set", text = "a\0b" }), "空字符");
        CheckBounds(edit);

        var foreground = Native.GetForegroundWindow();
        Point cursor, after;
        bool cursorAvailable = Native.GetCursorPos(out cursor);
        Assert(Desktop.Direct(view, set) && Desktop.Direct(view, press), "WinForms direct routes");
        Desktop.Apply(view, set, NoCancel, true);
        Desktop.Apply(view, press, NoCancel, true);
        Assert(Eventually(target, v => v.items.Any(x => x.name == "Result 南京")), "WinForms result");
        bool afterAvailable = Native.GetCursorPos(out after);
        var currentForeground = Native.GetForegroundWindow();
        bool stableForeground = foreground != IntPtr.Zero && currentForeground == foreground;
        bool stableCursor = cursorAvailable && afterAvailable && after == cursor;
        Console.WriteLine("Direct WinForms observations: foreground_known={0}, foreground_stable={1}, fixture_foreground={2}, cursor_known={3}, cursor_stable={4}",
            foreground != IntPtr.Zero && currentForeground != IntPtr.Zero, stableForeground,
            currentForeground == target.H, cursorAvailable && afterAvailable, stableCursor);
        Assert(stableForeground && stableCursor, "Foreground or cursor changed or could not be verified during direct actions.");

        var changed = Desktop.Scan(target, false, NoCancel);
        var toggle = Desktop.Parse(changed, "切换 Enable fixture");
        Desktop.Apply(changed, toggle, NoCancel);
        Assert(Eventually(target, v => v.items.Any(x => x.name == "Enable fixture [On]")), "WinForms toggle");
        Reject(() => Desktop.Apply(changed, toggle, NoCancel), "变动");
        var beforeRename = Desktop.Scan(target, false, NoCancel);
        var longName = beforeRename.items.Single(x => x.name == new string('R', 120));
        Mutate(target.H, 1);
        Reject(() => Desktop.Apply(beforeRename, new Step { id = longName.id, op = "press" }, NoCancel), "变动");
        Assert(!Desktop.Scan(target, false, NoCancel).items.Any(x => x.name == "Wrong button invoked"), "stale action reached handler");

        Reject(() => Desktop.Scan(new Target { H = target.H, Pid = target.Pid, Start = target.Start - 1 }, false, NoCancel), "身份改变");
        Reject(() => Desktop.Scan(new Target { H = target.H, Pid = target.Pid + 1, Start = target.Start }, false, NoCancel), "身份改变");
        try
        {
            Desktop.Scan(target, false, new CancellationToken(true));
            throw new Exception("cancellation ignored");
        }
        catch (OperationCanceledException) { }
        var beforePassword = Desktop.Scan(target, false, NoCancel);
        Mutate(target.H, 2);
        Reject(() => Desktop.Apply(beforePassword, Desktop.Parse(beforePassword, "输入 fixture"), NoCancel, true), "密码");
        CheckPassword(target);
        Native.ShowWindow(target.H, 7); // Minimize this fixture without making another window active.
        Assert(Native.IsIconic(target.H), "fixture did not minimize");
        Reject(() => Desktop.Scan(target, false, NoCancel), "最小化");
        Console.WriteLine("PASS WinForms action, names, bounds, identity, privacy, cancellation and stale checks");
    }

    static void CheckWpf(Target target)
    {
        var view = Desktop.Scan(target, false, NoCancel);
        var set = Desktop.Parse(view, "在 「Destination」 输入 苏州");
        var press = Desktop.Parse(view, "点击 Apply");
        var select = Desktop.Parse(view, "选择 Second");
        Reject(() => Desktop.Warning(view, set, true), "仅定向消息");
        Reject(() => Desktop.Apply(view, set, NoCancel, true), "不支持定向消息");
        Assert(!new JavaScriptSerializer().Serialize(view.Data()).Contains(FixtureValue), "serialized WPF editable value");
        Desktop.Apply(view, set, NoCancel);
        Desktop.Apply(view, press, NoCancel);
        Assert(Eventually(target, v => v.items.Any(x => x.name == "Result 苏州")), "WPF invoke result");
        Desktop.Apply(view, select, NoCancel);
        Assert(Eventually(target, v => v.items.Any(x => x.name == "Second [已选]")), "WPF selection result");
        var image = Desktop.Scan(target, true, NoCancel).image;
        Assert(image != null && image.IsFrozen && image.PixelWidth > 0 && image.PixelHeight > 0, "WPF window capture");
        var png = Native.Encode(image, true);
        var jpeg = Native.Encode(image);
        Assert(png[0] == 137 && png[1] == 80 && jpeg[0] == 255 && jpeg[1] == 216, "image signatures");
        Console.WriteLine("PASS WPF value, invoke, selection, strict routing and WGC encoding");
    }

    static void CheckNative(Fixture fixture)
    {
        var target = fixture.Target;
        var view = Desktop.Scan(target, false, NoCancel);
        var edit = view.items.Single(x => x.op == "set");
        Assert(!new JavaScriptSerializer().Serialize(view.Data()).Contains(FixtureValue), "serialized Win32 editable value");
        var set = new Step { id = edit.id, op = "set", text = "广州" };
        Assert(Desktop.Direct(view, set), "Win32 Edit direct route");
        Desktop.Apply(view, set, NoCancel, true);
        Desktop.Apply(view, Desktop.Parse(view, "点击 Apply"), NoCancel, true);
        Assert(Eventually(target, v => v.items.Any(x => x.name == "Result 广州")), "Win32 message result");
        CheckBounds(edit);
        using (var other = new Fixture("win32"))
        {
            var editH = other.Control;
            Assert(SetParent(editH, target.H) == other.Target.H, "foreign fixture attachment failed");
            try
            {
                var scoped = Desktop.Scan(target, false, NoCancel);
                Assert(scoped.items.Count(x => x.op == "set") == 1, "foreign child included in scan");
                var foreign = System.Windows.Automation.AutomationElement.FromHandle(editH);
                Reject(() => Native.Classic(target, foreign, "wrong", true), "进程");
                Reject(() => Desktop.Scan(target, true, NoCancel), "其他进程");
                Reject(() => Native.Shot(target), "其他进程");
            }
            finally { SetParent(editH, other.Target.H); }
        }
        Console.WriteLine("PASS Win32 direct actions and foreign child isolation");
    }

    static void CheckNativeEditSafety(Fixture fixture)
    {
        const int limit = 8;
        const string boundaryValue = "Set-8b3e";
        var target = fixture.Target;
        var hwnd = fixture.Control;
        var view = Desktop.Scan(target, false, NoCancel);
        var step = new Step { id = view.items.Single(x => x.op == "set").id, op = "set", text = boundaryValue };
        Assert(Desktop.Direct(view, step), "Edit safety fixture must use directed messages");

        EditMessage(hwnd, EmSetLimitText, limit);
        Assert(EditMessage(hwnd, EmGetLimitText) == limit, "fixture edit limit did not change");
        step.text = new string('X', limit + 1);
        Reject(() => Desktop.Apply(view, step, NoCancel, true), "字符上限");
        Assert(EditMessage(hwnd, EditWriteCountMessage) == 0, "over-limit input reached WM_SETTEXT");
        AssertEditText(hwnd, FixtureValue);

        foreach (string newline in new[] { "\n", "\r", "\r\n" })
        {
            step.text = "a" + newline + "b";
            Reject(() => Desktop.Apply(view, step, NoCancel, true), "不能接收换行");
            Assert(EditMessage(hwnd, EditWriteCountMessage) == 0, "single-line input reached WM_SETTEXT with a newline");
            AssertEditText(hwnd, FixtureValue);
        }
        Console.WriteLine("PASS Win32 Edit limit and single-line validation");

        step.text = boundaryValue;
        const char mask = '*';
        Assert(EditMessage(hwnd, EmGetPasswordChar) == 0, "fixture edit started masked");
        EditMessage(hwnd, EditSetMaskMessage, mask);
        Assert(EditMessage(hwnd, EmGetPasswordChar) == mask, "fixture password character did not change");
        Reject(() => Desktop.Apply(view, step, NoCancel, true), "密码");
        CheckPassword(target);
        Assert(EditMessage(hwnd, EditWriteCountMessage) == 0, "masked edit received WM_SETTEXT");
        EditMessage(hwnd, EditSetMaskMessage, 0);
        Assert(EditMessage(hwnd, EmGetPasswordChar) == 0, "fixture password character did not clear");
        AssertEditText(hwnd, FixtureValue);

        view = Desktop.Scan(target, false, NoCancel);
        step.id = view.items.Single(x => x.op == "set").id;
        Desktop.Apply(view, step, NoCancel, true);
        Assert(EditMessage(hwnd, EditWriteCountMessage) == 1, "exact-limit input did not write once");
        AssertEditText(hwnd, boundaryValue);
        Console.WriteLine("PASS dynamic Win32 Edit password protection and recovery");

        CheckRewrittenEdit(fixture, boundaryValue);
    }

    static void CheckRewrittenEdit(Fixture fixture, string previousValue)
    {
        const string requestedValue = "FixtureAsked-64b2";
        var hwnd = fixture.Control;
        var view = Desktop.Scan(fixture.Target, false, NoCancel);
        var step = new Step { id = view.items.Single(x => x.op == "set").id, op = "set", text = requestedValue };
        // Equal lengths require verification of the characters, even when WM_SETTEXT succeeds.
        Assert(requestedValue.Length == RewrittenValue.Length, "rewrite fixture text lengths differ");
        EditMessage(hwnd, EmSetLimitText, requestedValue.Length);
        int writesBefore = EditMessage(hwnd, EditWriteCountMessage);
        Mutate(hwnd, 1);

        Exception error = null;
        string output;
        var stdout = Console.Out;
        var stderr = Console.Error;
        using (var captured = new StringWriter(CultureInfo.InvariantCulture))
        {
            Console.SetOut(captured);
            Console.SetError(captured);
            try
            {
                Desktop.Apply(view, step, NoCancel, true);
            }
            catch (Exception e) { error = e; }
            finally { Console.SetOut(stdout); Console.SetError(stderr); }
            output = captured.ToString();
        }
        Assert(EditMessage(hwnd, EditReadbackCountMessage) > 0, "no verification read after successful rewritten WM_SETTEXT");
        Assert(EditMessage(hwnd, EditWriteCountMessage) == writesBefore + 1, "rewritten input must have exactly one write attempt");
        AssertEditText(hwnd, RewrittenValue);
        var serializer = new JavaScriptSerializer();
        var after = Desktop.Scan(fixture.Target, false, NoCancel);
        var exposed = new[] { output, error?.ToString() ?? "", serializer.Serialize(view.Data()), serializer.Serialize(after.Data()) };
        var privateValues = new[] { FixtureValue, previousValue, requestedValue, RewrittenValue };
        Assert(!privateValues.Any(value => exposed.Any(surface => surface.Contains(value))), "edit text leaked into the error, console or serialized view");
        Assert(error != null && error.Message.Contains("回执不明确") && error.Message.Contains("不会自动重试"),
            "rewritten input did not report uncertainty without retry");
        Console.WriteLine("PASS Win32 Edit readback mismatch, single write attempt and text privacy");
    }

    static int EditMessage(IntPtr hwnd, int message, int value = 0)
    {
        IntPtr result;
        if (SendMessageTimeout(hwnd, message, new IntPtr(value), IntPtr.Zero, 0x22, 1500, out result) == IntPtr.Zero)
            throw new Exception(string.Format(CultureInfo.InvariantCulture, "fixture edit message 0x{0:X} failed ({1})",
                message, Marshal.GetLastWin32Error()));
        return result.ToInt32();
    }

    static void AssertEditText(IntPtr hwnd, string expected)
    {
        var text = new StringBuilder(expected.Length + 2);
        IntPtr result;
        Assert(SendMessageTimeout(hwnd, WmGetText, new IntPtr(text.Capacity), text, 0x22, 1500, out result) != IntPtr.Zero &&
            result.ToInt64() == expected.Length && string.Equals(text.ToString(), expected, StringComparison.Ordinal),
            "fixture edit text did not match the expected value");
    }

    static void CheckPassword(Target t)
    {
        Reject(() => Desktop.Scan(t, false, NoCancel), "密码");
        Reject(() => Desktop.Scan(t, true, NoCancel), "密码");
        Reject(() => Native.Shot(t), "密码");
    }

    static void CheckTimeout(Target target)
    {
        Desktop.Scan(target, false, NoCancel);
        Mutate(target.H, 1);
        var clock = Stopwatch.StartNew();
        Reject(() => Desktop.Scan(target, false, NoCancel), "响应缓慢");
        Assert(clock.ElapsedMilliseconds < 6000, "overdue UIA call detained caller");
        Reject(() => Desktop.Scan(target, false, NoCancel), "仍在等待");
        while (clock.ElapsedMilliseconds < 12000)
        {
            try
            {
                Desktop.Scan(target, false, NoCancel);
                return;
            }
            catch (Exception e) { if (!e.Message.Contains("仍在等待")) throw; }
            Thread.Sleep(100);
        }
        throw new Exception("UIA read slot did not recover");
    }

    static bool Eventually(Target target, Func<View, bool> condition)
    {
        for (int i = 0; i < 15; i++)
        {
            if (condition(Desktop.Scan(target, false, NoCancel)))
                return true;
            Thread.Sleep(40);
        }
        return false;
    }

    static void Measure(Target target, int count)
    {
        for (int i = 0; i < 3; i++)
        {
            var warmup = Desktop.Scan(target, false, NoCancel);
            Assert(warmup.items.Count == count && !warmup.truncated, "benchmark control count");
        }
        var times = new double[31];
        for (int i = 0; i < times.Length; i++)
        {
            var tick = Stopwatch.StartNew();
            Desktop.Scan(target, false, NoCancel);
            times[i] = tick.Elapsed.TotalMilliseconds;
        }
        Report("WinForms " + count + " controls, 31 scans", times);
        if (count != 4)
            return;
        var cycles = new double[21];
        for (int i = 0; i < cycles.Length; i++)
        {
            string text = "Cycle " + i;
            var view = Desktop.Scan(target, false, NoCancel);
            var set = Desktop.Parse(view, "输入 " + text);
            var press = Desktop.Parse(view, "点击 Apply");
            var tick = Stopwatch.StartNew();
            Desktop.Apply(view, set, NoCancel, true);
            Desktop.Apply(view, press, NoCancel, true);
            Assert(Desktop.Scan(target, false, NoCancel).items.Any(x => x.name == text), "benchmark action result");
            cycles[i] = tick.Elapsed.TotalMilliseconds;
        }
        Report("WinForms 21 input/click/verification cycles after observation", cycles);
    }

    static void Report(string label, double[] times)
    {
        Array.Sort(times);
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0}: p50 {1:F2} ms, p95 {2:F2} ms",
            label, times[times.Length / 2], times[(int)Math.Ceiling(times.Length * 0.95) - 1]));
    }

    static void CheckBounds(Item edit)
    {
        var field = typeof(Item).GetField("bounds", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(field != null, "missing internal bounds");
        var bounds = (W.Rect)field.GetValue(edit);
        var h = edit.node != null ? new IntPtr(edit.node.Current.NativeWindowHandle) :
            (IntPtr)typeof(Item).GetField("hwnd", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(edit);
        Box rect;
        Assert(GetWindowRect(h, out rect) && !bounds.IsEmpty && Math.Abs(bounds.Left - rect.Left) <= 1 &&
            Math.Abs(bounds.Top - rect.Top) <= 1 && Math.Abs(bounds.Right - rect.Right) <= 1 && Math.Abs(bounds.Bottom - rect.Bottom) <= 1,
            "UIA bounds do not match screen pixels");
        var data = new JavaScriptSerializer().Serialize(new View { items = new System.Collections.Generic.List<Item> { edit } }.Data());
        Assert(!data.Contains("bounds") && !data.Contains("BoundingRectangle") && !data.Contains("\"Left\""), "bounds escaped into JSON");
    }

    static void Assert(bool ok, string message)
    {
        if (!ok)
            throw new Exception(message);
    }
    static void Reject(Action action, string expected)
    {
        try
        {
            action();
        }
        catch (Exception e) { if (e.Message.Contains(expected)) return; throw; }
        throw new Exception("Expected rejection: " + expected);
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        readonly string directory;
        internal readonly Target Target;
        internal readonly IntPtr Control;

        internal Fixture(string mode)
        {
            directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "desktop-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string ready = Path.Combine(directory, "ready.txt");
            using (var self = Process.GetCurrentProcess())
                child = Process.Start(new ProcessStartInfo(self.MainModule.FileName,
                "--fixture " + mode + " \"" + ready + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = directory
                });
            try
            {
                var clock = Stopwatch.StartNew();
                while (!File.Exists(ready) && !child.HasExited && clock.ElapsedMilliseconds < 10000)
                    Thread.Sleep(25);
                Assert(File.Exists(ready) && !child.HasExited, "fixture readiness: " + mode);
                var handles = File.ReadAllLines(ready);
                var h = new IntPtr(long.Parse(handles[0], CultureInfo.InvariantCulture));
                Control = new IntPtr(long.Parse(handles[1], CultureInfo.InvariantCulture));
                Target = new Target { H = h, Pid = child.Id, Start = Native.Start(child.Id), Title = FixtureTitle, Exe = "RCEasyControl" };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (child != null)
            {
                if (!child.HasExited)
                {
                    child.CloseMainWindow();
                    if (!child.WaitForExit(1200))
                    {
                        child.Kill();
                        child.WaitForExit(1500);
                    }
                }
                child.Dispose();
            }
            foreach (string file in new[] { "ready.txt", "ready.txt.pending" })
                File.Delete(Path.Combine(directory, file));
            Directory.Delete(directory);
        }
    }

    static void Ready(string path, IntPtr window, IntPtr control)
    {
        string pending = path + ".pending";
        File.WriteAllLines(pending, new[] { window.ToInt64().ToString(CultureInfo.InvariantCulture), control.ToInt64().ToString(CultureInfo.InvariantCulture) });
        File.Move(pending, path);
    }

    sealed class QuietForm : F.Form
    {
        internal Action<int> Mutate;
        protected override bool ShowWithoutActivation => true;
        protected override void WndProc(ref F.Message message)
        {
            if (message.Msg == MutateMessage)
            {
                Mutate(message.WParam.ToInt32());
                message.Result = new IntPtr(1);
                return;
            }
            base.WndProc(ref message);
        }
    }

    static void RunForms(string ready)
    {
        F.Application.EnableVisualStyles();
        using (var form = new QuietForm
        {
            Text = FixtureTitle,
            ClientSize = new Size(360, 240),
            Location = new Point(80, 100),
            StartPosition = F.FormStartPosition.Manual,
            ShowInTaskbar = false
        })
        {
            var edit = new F.TextBox { Text = FixtureValue, AccessibleName = "Destination", Location = new Point(12, 14), Width = 160 };
            var readOnly = new F.TextBox { AccessibleName = "Read only", Location = new Point(12, 50), ReadOnly = true };
            var click = new F.Button { Text = "Apply", Location = new Point(185, 14) };
            var disabled = new F.Button { Text = "Disabled", Location = new Point(185, 50), Enabled = false };
            var result = new F.Label { Text = "Ready", Location = new Point(12, 90), AutoSize = true };
            var toggle = new F.CheckBox { Text = "Enable fixture", Location = new Point(12, 115), AutoSize = true };
            var renamed = new F.Button { Text = "Rename", AccessibleName = new string('R', 130) + "1", Location = new Point(185, 90) };
            var group = new F.GroupBox { Text = "Duplicate checks", Location = new Point(12, 146), Size = new Size(235, 80) };
            group.Controls.AddRange(new F.Control[]{new F.Button{Text="Duplicate",Location=new Point(10,24)},
                new F.Button{Text="Duplicate",Location=new Point(98,24)}});
            click.Click += (s, e) => result.Text = "Result " + edit.Text;
            renamed.Click += (s, e) => result.Text = "Wrong button invoked";
            form.Mutate = change =>
            {
                if (change == 1)
                    renamed.AccessibleName = new string('R', 130) + "2";
                if (change == 2)
                    edit.UseSystemPasswordChar = true;
            };
            form.Controls.AddRange(new F.Control[] { edit, readOnly, click, disabled, result, toggle, renamed, group });
            form.Shown += (s, e) => form.BeginInvoke((Action)(() => Ready(ready, form.Handle, edit.Handle)));
            F.Application.Run(form);
        }
    }

    static void RunBenchmarkFixture(string ready, int count)
    {
        F.Application.EnableVisualStyles();
        using (var form = new QuietForm
        {
            Text = FixtureTitle,
            ClientSize = new Size(count == 4 ? 320 : 550, count == 4 ? 126 : 450),
            Location = new Point(80, 100),
            StartPosition = F.FormStartPosition.Manual,
            ShowInTaskbar = false
        })
        {
            var edit = new F.TextBox { AccessibleName = "Destination", Location = new Point(12, 14), Width = 160 };
            var click = new F.Button { Text = "Apply", Location = new Point(185, 14) };
            var result = new F.Label { Text = "Ready", Location = new Point(12, 52), AutoSize = true };
            var toggle = new F.CheckBox { Text = "Enable fixture", Location = new Point(12, 76), AutoSize = true };
            click.Click += (s, e) => result.Text = edit.Text;
            form.Controls.AddRange(new F.Control[] { edit, click, result, toggle });
            for (int i = 4; i < count; i++)
                form.Controls.Add(new F.Label
                {
                    Text = "Cell " + i,
                    AutoSize = true,
                    Location = new Point(12 + 66 * ((i - 4) % 8), 106 + 10 * ((i - 4) / 8))
                });
            form.Shown += (s, e) => form.BeginInvoke((Action)(() => Ready(ready, form.Handle, edit.Handle)));
            F.Application.Run(form);
        }
    }

    sealed class SlowButton : C.Button
    {
        internal bool Stall;
        protected override W.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new SlowPeer(this);
        sealed class SlowPeer : W.Automation.Peers.ButtonAutomationPeer
        {
            readonly SlowButton button;
            internal SlowPeer(SlowButton button) : base(button) { this.button = button; }
            protected override string GetNameCore()
            {
                if (button.Stall)
                {
                    button.Stall = false;
                    Thread.Sleep(7000);
                }
                return base.GetNameCore();
            }
        }
    }

    static void RunWpf(string ready, bool password, bool slow)
    {
        var app = new W.Application();
        var layout = new C.StackPanel { Margin = new W.Thickness(12) };
        var edit = new C.TextBox { Text = FixtureValue, Height = 28 };
        W.Automation.AutomationProperties.SetName(edit, "Destination");
        var click = slow ? new SlowButton() : new C.Button();
        click.Content = "Apply";
        click.Height = 28;
        var result = new C.TextBlock { Text = "Ready" };
        var list = new C.ListBox();
        list.Items.Add(new C.ListBoxItem { Content = "First" });
        list.Items.Add(new C.ListBoxItem { Content = "Second" });
        click.Click += (s, e) => result.Text = "Result " + edit.Text;
        layout.Children.Add(edit);
        layout.Children.Add(click);
        layout.Children.Add(result);
        layout.Children.Add(list);
        if (password)
            layout.Children.Add(new C.PasswordBox { Password = FixtureValue, Height = 28 });
        var window = new W.Window
        {
            Title = FixtureTitle,
            Content = layout,
            Width = 350,
            Height = 230,
            Left = 106,
            Top = 124,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        if (slow)
            window.SourceInitialized += (s, e) =>
            {
                var source = I.HwndSource.FromHwnd(new I.WindowInteropHelper(window).Handle);
                source.AddHook((IntPtr hwnd, int message, IntPtr wp, IntPtr lp, ref bool handled) =>
                {
                    if (message != MutateMessage)
                        return IntPtr.Zero;
                    ((SlowButton)click).Stall = true;
                    handled = true;
                    return new IntPtr(1);
                });
            };
        window.Loaded += (s, e) => window.Dispatcher.BeginInvoke((Action)(() => Ready(ready, new I.WindowInteropHelper(window).Handle, IntPtr.Zero)));
        app.Run(window);
    }

    static void RunNative(string ready, bool password, bool editSafety)
    {
        var module = GetModuleHandle(null);
        var name = "RCEasyControlDesktopCheck";
        var cls = new WindowClass { Procedure = NativeProc, Instance = module, Background = new IntPtr(6), Name = name };
        Assert(RegisterClass(ref cls) != 0, "native fixture class");
        var root = CreateWindowEx(0, name, FixtureTitle, 0x00CF0000, 132, 145, 350, 205, IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        Assert(root != IntPtr.Zero, "native fixture window");
        const uint child = 0x50000000;
        CreateWindowEx(0, "Static", "Destination", child, 12, 12, 125, 22, root, new IntPtr(1), module, IntPtr.Zero);
        nativeEdit = CreateWindowEx(0x200, "Edit", FixtureValue, child | 0x10080u | (password ? 0x20u : 0u), 12, 38, 150, 24, root, new IntPtr(2), module, IntPtr.Zero);
        CreateWindowEx(0, "Button", "Apply", child | 0x10000u, 175, 38, 90, 24, root, new IntPtr(3), module, IntPtr.Zero);
        nativeResult = CreateWindowEx(0, "Static", "Ready", child, 12, 80, 230, 22, root, new IntPtr(4), module, IntPtr.Zero);
        Assert(nativeEdit != IntPtr.Zero && nativeResult != IntPtr.Zero, "native fixture controls");
        if (editSafety)
            Assert(SetWindowSubclass(nativeEdit, EditProc, new UIntPtr(1), UIntPtr.Zero), "native edit fixture subclass");
        Native.ShowWindow(root, 4);
        Ready(ready, root, nativeEdit);
        Message msg;
        while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    static IntPtr OnEditMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (msg == EditWriteCountMessage)
            return new IntPtr(editWrites);
        if (msg == EditReadbackCountMessage)
            return new IntPtr(editReadbacks);
        // Windows restricts EM_SETPASSWORDCHAR to the process that owns the edit.
        if (msg == EditSetMaskMessage)
            return SendMessage(hwnd, EmSetPasswordChar, wParam, IntPtr.Zero);
        if (msg == MutateMessage)
        {
            rewriteEdit = true;
            return new IntPtr(1);
        }
        if (msg == WmGetText && editRewritten)
            editReadbacks++;
        if (msg == WmSetText)
        {
            editWrites++;
            if (rewriteEdit)
            {
                var replacement = Marshal.StringToHGlobalUni(RewrittenValue);
                try
                {
                    var result = DefSubclassProc(hwnd, msg, wParam, replacement);
                    editRewritten = result != IntPtr.Zero;
                    return result;
                }
                finally { Marshal.FreeHGlobal(replacement); }
            }
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    static IntPtr OnNativeMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x111 && wParam.ToInt64() == 3)
        {
            var text = new StringBuilder(256);
            GetWindowText(nativeEdit, text, text.Capacity);
            SetWindowText(nativeResult, "Result " + text);
            return IntPtr.Zero;
        }
        if (msg == 2)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    static void Mutate(IntPtr hwnd, int change)
    {
        IntPtr result;
        Assert(SendMessageTimeout(hwnd, MutateMessage, new IntPtr(change), IntPtr.Zero, 0x22, 1500, out result) != IntPtr.Zero &&
            result == new IntPtr(1), "fixture mutation acknowledgement");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Message
    {
        public IntPtr Window; public uint Id; public IntPtr WP, LP; public uint Time; public Point Pt; public uint Private;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WindowClass
    {
        public uint Style;
        public WindowProc Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string Menu, Name;
    }
    delegate IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);
    [DllImport("comctl32")] static extern bool SetWindowSubclass(IntPtr h, SubclassProc proc, UIntPtr id, UIntPtr data);
    [DllImport("comctl32")] static extern IntPtr DefSubclassProc(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out Box rect);
    [DllImport("user32", SetLastError = true)] static extern IntPtr SetParent(IntPtr h, IntPtr parent);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WindowClass cls);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetMessage(out Message msg, IntPtr h, uint first, uint last);
    [DllImport("user32")] static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr DispatchMessage(ref Message msg);
    [DllImport("user32")] static extern void PostQuitMessage(int exitCode);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder value, int capacity);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool SetWindowText(IntPtr hwnd, string value);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, [Out] StringBuilder lp, uint flags, uint timeout, out IntPtr result);
}
#endif
