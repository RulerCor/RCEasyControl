using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using F = System.Windows.Forms;
using W = System.Windows;

static class TargetSignalsChecks
{
    static readonly CancellationToken None = CancellationToken.None;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    sealed class PracticeForm : F.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    sealed class QuietLabel : F.Label
    {
        internal string ReportedName = "Waiting on a quiet provider";
        protected override F.AccessibleObject CreateAccessibilityInstance() => new QuietAccessible(this);
        sealed class QuietAccessible : F.Control.ControlAccessibleObject
        {
            readonly QuietLabel owner;
            internal QuietAccessible(QuietLabel owner) : base(owner) { this.owner = owner; }
            public override string Name
            {
                get => owner.ReportedName; set => base.Name = value;
            }
            public override F.AccessibleRole Role => F.AccessibleRole.StaticText;
        }
    }

    sealed class Practice : IDisposable
    {
        internal readonly Process Process;
        internal readonly string Directory;
        internal Target Target, Sibling;

        internal Practice(string root, string kind)
        {
            Directory = Path.Combine(root, kind + "-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
            string exe = Assembly.GetExecutingAssembly().Location;
            Process = Process.Start(new ProcessStartInfo(exe, "--fixture " + kind + " \"" + Directory + "\"") { UseShellExecute = false });
        }

        internal async Task Attach()
        {
            string ready = Path.Combine(Directory, "ready");
            await Until(() => File.Exists(ready), 6500, "Fixture ready signal");
            // The producer publishes this file via a same-directory rename.
            var handles = File.ReadAllText(ready).Split('\t').Select(s => new IntPtr(long.Parse(s, Invariant))).ToArray();
            long start = Process.StartTime.ToUniversalTime().Ticks;
            var targets = Native.List(Process.Id);
            Target = targets.Single(t => t.Pid == Process.Id && t.Start == start && t.H == handles[0]);
            if (handles.Length > 1)
                Sibling = targets.Single(t => t.Pid == Process.Id && t.Start == start && t.H == handles[1]);
            Target.Check();
        }

        internal Task Send(string command)
        {
            string ack = Path.Combine(Directory, "ack");
            File.Delete(ack);
            Publish(Path.Combine(Directory, "command"), command);
            return Until(() => File.Exists(ack), 1500, "Fixture command " + command);
        }

        public void Dispose()
        {
            using (Process)
            {
                if (Process.HasExited)
                    return;
                File.WriteAllText(Path.Combine(Directory, "exit"), "exit");
                if (!Process.WaitForExit(1800) && !Process.HasExited)
                {
                    Process.Kill();
                    Process.WaitForExit(1800);
                }
            }
        }
    }

    static void Publish(string path, string value)
    {
        string staging = path + ".tmp";
        File.WriteAllText(staging, value);
        File.Move(staging, path);
    }

    static void Serve(string dir, Action<string> command, Action exit)
    {
        if (File.Exists(Path.Combine(dir, "exit")))
        {
            exit();
            return;
        }
        string request = Path.Combine(dir, "command");
        if (!File.Exists(request))
            return;
        string text = File.ReadAllText(request);
        File.Delete(request);
        command(text);
        File.WriteAllText(Path.Combine(dir, "ack"), "received");
    }

    static PracticeForm NewForm(string title, int x, F.Label label)
    {
        var form = new PracticeForm
        {
            Text = title,
            ShowInTaskbar = false,
            Width = 480,
            Height = 165,
            StartPosition = F.FormStartPosition.Manual,
            Left = x,
            Top = 70
        };
        label.AutoSize = true;
        label.Left = 12;
        label.Top = 32;
        form.Controls.Add(label);
        return form;
    }

    static void RunForms(string dir)
    {
        F.Application.EnableVisualStyles();
        F.Application.SetCompatibleTextRenderingDefault(false);
        var normal = new F.Label { Text = "Waiting on the target" };
        var quiet = new QuietLabel { Text = "Quiet label", Top = 64, Left = 12, AutoSize = true };
        var other = new F.Label { Text = "Sibling" };
        using (var first = NewForm("TargetSignals test target", 45, normal))
        using (var second = NewForm("TargetSignals test sibling", 550, other))
        using (var context = new F.ApplicationContext())
        using (var commands = new F.Timer { Interval = 15 })
        using (var burst = new F.Timer { Interval = 10 })
        {
            first.Controls.Add(quiet);
            first.Show();
            second.Show();
            Publish(Path.Combine(dir, "ready"), first.Handle.ToInt64().ToString(Invariant) + "\t" + second.Handle.ToInt64().ToString(Invariant));
            burst.Tick += (_, __) =>
            {
                for (int i = 0; i < 64; i++)
                    NotifyWinEvent(0x800C, normal.Handle, -4, 0);
            };
            commands.Tick += (_, __) => Serve(dir, text =>
            {
                switch (text)
                {
                    case "name":
                        NotifyWinEvent(0x800C, normal.Handle, -4, 0);
                        break;
                    case "value":
                        NotifyWinEvent(0x800E, normal.Handle, -4, 0);
                        break;
                    case "ignored":
                        NotifyWinEvent(0x800D, normal.Handle, -4, 0);
                        break;
                    case "sibling":
                        NotifyWinEvent(0x800C, other.Handle, -4, 0);
                        break;
                    case "fire":
                        normal.Text = "Actual changed target result";
                        NotifyWinEvent(0x800C, normal.Handle, -4, 0);
                        break;
                    case "quiet":
                        quiet.ReportedName = "Actual quiet provider result";
                        break;
                    case "quiet-reset":
                        quiet.ReportedName = "Waiting on a quiet provider";
                        break;
                    case "burst":
                        burst.Start();
                        break;
                    case "quiet-burst":
                        burst.Stop();
                        break;
                    case "close":
                        first.Close();
                        break;
                }
            }, context.ExitThread);
            commands.Start();
            F.Application.Run(context);
        }
    }

    static void RunWpf(string dir)
    {
        var app = new W.Application { ShutdownMode = W.ShutdownMode.OnExplicitShutdown };
        var text = new W.Controls.TextBlock { Text = "Waiting on a WPF automation element", Margin = new W.Thickness(20) };
        var window = new W.Window
        {
            Title = "TargetSignals WPF fixture",
            Width = 470,
            Height = 155,
            Content = text,
            ShowActivated = false,
            ShowInTaskbar = false,
            Left = 45,
            Top = 75
        };
        var commands = new W.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        commands.Tick += (_, __) => Serve(dir, command => text.Text = "Actual WPF virtual element result", app.Shutdown);
        window.Loaded += (_, __) =>
        {
            Publish(Path.Combine(dir, "ready"), new W.Interop.WindowInteropHelper(window).Handle.ToInt64().ToString(Invariant));
            commands.Start();
        };
        app.Run(window);
        commands.Stop();
    }

    static void Check(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException(detail);
    }

    static async Task Until(Func<bool> predicate, int ms, string detail)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate())
        {
            Check(clock.ElapsedMilliseconds < ms, detail);
            await Task.Delay(10);
        }
    }

    static async Task Within(Task task, int ms, string detail)
    {
        Check(await Task.WhenAny(task, Task.Delay(ms)) == task, detail);
        await task;
    }

    static async Task MeasureHint(TargetSignals signals, Practice fixture, string command, bool expected)
    {
        var watch = Stopwatch.StartNew();
        var timing = signals.WaitAsync(420);
        await fixture.Send(command);
        await timing;
        double elapsed = watch.Elapsed.TotalMilliseconds;
        Check(expected ? elapsed < 375 : elapsed >= 395, command + " finished after " + elapsed.ToString("F1", Invariant) + " ms");
        Console.WriteLine("{0}: {1:F1} ms", command, elapsed);
    }

    static async Task Signals(Practice fixture)
    {
        long f = Stopwatch.Frequency;
        Check(TargetSignals.Cooldown(-1, 0, 0, 500) == 0, "First event must not be debounced");
        Check(TargetSignals.Cooldown(f, f, f, 500) == 75, "Second immediate signal must be coalesced");
        Check(TargetSignals.Cooldown(f, f, f, 17) == 17, "Cooldown must not postpone normal polling");
        Check(TargetSignals.Cooldown(f, f, f * 2, 500) == 0, "Elapsed cooldown should not delay a quiet window");
        Check(TargetSignals.Cooldown(f, f, f + f / 25, 25) == 0, "Expired timeout must not be extended");
        uint targetThread = Native.GetWindowThreadProcessId(fixture.Target.H, out int firstPid);
        uint siblingThread = Native.GetWindowThreadProcessId(fixture.Sibling.H, out int secondPid);
        Check(targetThread != 0 && targetThread == siblingThread && firstPid == secondPid, "Sibling must share the target process and UI thread");
        using (var signals = new TargetSignals(fixture.Target, None))
        {
            var startup = signals.WaitAsync(80);
            await Until(() => signals.Listening, 1200, "Local hook registration");
            await startup;
            var pair = Stopwatch.StartNew();
            await MeasureHint(signals, fixture, "name", true);
            await MeasureHint(signals, fixture, "value", true);
            Check(pair.ElapsedMilliseconds >= 60, "Two hints must not bypass the coalescing interval");
            // The next change may arrive while the caller is reading the window.
            await fixture.Send("value");
            await Task.Delay(130);
            await Within(signals.WaitAsync(900), 400, "An event in the gap between reads was dropped");
            await MeasureHint(signals, fixture, "ignored", false);
            await MeasureHint(signals, fixture, "sibling", false);
            await MeasureHint(signals, fixture, "quiet", false);
            using (var valid = new TargetSignals(fixture.Sibling, None))
            {
                var ready = valid.WaitAsync(80);
                await Until(() => valid.Listening, 1200, "Sibling hook registration");
                await ready;
                var unrelated = signals.WaitAsync(390);
                var approved = valid.WaitAsync(390);
                await fixture.Send("sibling");
                await Within(approved, 230, "A separately authorized sibling should wake");
                Check(!unrelated.IsCompleted, "Sibling event woke the wrong source");
                await unrelated;
            }
            signals.Dispose();
            await Within(signals.Completion, 1000, "Hook thread should stop on disposal");
            Check(!signals.Listening, "Disposed hook still listening");
        }
        foreach (var invalid in new[] {
            new Target { Pid = 0, H = fixture.Target.H, Start = fixture.Target.Start },
            new Target { Pid = fixture.Target.Pid, H = fixture.Target.H, Start = fixture.Target.Start - 1 }
        })
        {
            using (var unavailable = new TargetSignals(invalid, None))
            {
                var watch = Stopwatch.StartNew();
                await unavailable.WaitAsync(135);
                Check(!unavailable.Listening && watch.ElapsedMilliseconds >= 120, "Unavailable hook did not use timer fallback");
                await Within(unavailable.Completion, 750, "Unavailable hook thread did not stop");
            }
        }
    }

    static async Task SessionChecks(Practice fixture)
    {
        var scope = new Session(fixture.Target, true, false, false, false);
        try
        {
            var initial = await scope.Read(false, false, None);
            Check(initial.Has("Actual quiet provider result"), "Silent provider changed its readable result");
            var awaiting = scope.WaitText("Actual changed target result", false, 2400, initial, None);
            await Task.Delay(140);
            await fixture.Send("fire");
            Check((await awaiting).Has("Actual changed target result"), "Signaled result was not independently verified");
            await fixture.Send("quiet-reset");
            initial = await scope.Read(false, false, None);
            Check(initial.Has("Waiting on a quiet provider"), "Quiet provider did not reset");
            var silent = scope.WaitText("Actual quiet provider result", false, 2400, initial, None);
            await Task.Delay(140);
            await fixture.Send("quiet");
            Check((await silent).Has("Actual quiet provider result"), "Polling fallback did not verify the silent result");
            string previous = Environment.GetEnvironmentVariable("RCEASYCONTROL_WAIT");
            try
            {
                Environment.SetEnvironmentVariable("RCEASYCONTROL_WAIT", "POLL");
                Check(!TargetSignals.Enabled, "Timer-only selection ignored");
                await fixture.Send("quiet-reset");
                initial = await scope.Read(false, false, None);
                var timerOnly = scope.WaitText("Actual quiet provider result", false, 2400, initial, None);
                await Task.Delay(140);
                await fixture.Send("quiet");
                Check((await timerOnly).Has("Actual quiet provider result"), "Timer-only observation failed");
            }
            finally { Environment.SetEnvironmentVariable("RCEASYCONTROL_WAIT", previous); }
            await fixture.Send("burst");
            using (var signals = new TargetSignals(fixture.Target, None))
            {
                var ready = signals.WaitAsync(100);
                await Until(() => signals.Listening, 1200, "Storm-case subscription");
                await ready;
                var watch = Stopwatch.StartNew();
                for (int i = 0; i < 7; i++)
                    await signals.WaitAsync(400);
                Check(watch.ElapsedMilliseconds >= 480 && watch.ElapsedMilliseconds < 2500, "Event flood overran or starved coalescing");
                Console.WriteLine("Burst: 7 waits in {0} ms", watch.ElapsedMilliseconds);
            }
            var timeout = Stopwatch.StartNew();
            try
            {
                await scope.WaitText("Result absent despite events", false, 420, scope.Last, None);
                throw new InvalidOperationException("An event was accepted as a matching result");
            }
            catch (Exception e) when (e.Message == "未找到指定文字。") { }
            Check(timeout.ElapsedMilliseconds >= 390 && timeout.ElapsedMilliseconds < 2000, "Flood interfered with the existing timeout");

            var task = scope.WaitText("Result still absent", false, 4500, null, None);
            await Task.Delay(140);
            scope.End();
            try
            {
                await Within(task, 1500, "Revoke did not stop the pending wait");
            }
            catch (OperationCanceledException) { }
            Check(task.IsCanceled && scope.Last == null, "Revoked wait reported a result");
            await fixture.Send("quiet-burst");
        }
        finally { scope.End(); }
    }

    static async Task WpfChecks(Practice fixture)
    {
        var element = AutomationElement.FromHandle(fixture.Target.H).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, "Waiting on a WPF automation element"));
        Check(element != null && element.Current.NativeWindowHandle == 0, "WPF label must use a virtual UIA element");
        var scope = new Session(fixture.Target, true, false, false, false);
        try
        {
            var initial = await scope.Read(false, false, None);
            Check(initial.Has("Waiting on a WPF automation element"), "Initial virtual element scan");
            var wait = scope.WaitText("Actual WPF virtual element result", false, 3000, initial, None);
            await Task.Delay(180);
            await fixture.Send("change");
            Check((await wait).Has("Actual WPF virtual element result"), "Wait did not observe the virtual UIA element");
        }
        finally { scope.End(); }
    }

    static async Task Lifetime(Practice fixture, Practice exiting)
    {
        using (var process = Process.GetCurrentProcess())
        {
            CollectFinishedWorkers();
            process.Refresh();
            int handlesBefore = process.HandleCount;
            for (int i = 0; i < 18; i++)
            {
                using (var cancel = new CancellationTokenSource())
                using (var signals = new TargetSignals(fixture.Target, cancel.Token))
                {
                    var wait = signals.WaitAsync(170);
                    if (i % 3 == 0)
                    {
                        signals.Dispose();
                        cancel.Dispose();
                        await wait;
                    }
                    else
                    {
                        await Until(() => signals.Listening, 1200, "Repeated subscription");
                        cancel.Cancel();
                        try
                        {
                            await wait;
                        }
                        catch (OperationCanceledException) { }
                        Check(wait.IsCanceled, "Repeated cancellation did not cancel the wait");
                    }
                    await Within(signals.Completion, 1000, "Repeated dispose and cancel must release worker resources");
                    Check(!signals.Listening, "Repeated shutdown left an installed hook");
                }
            }
            process.Refresh();
            int beforeCollection = process.HandleCount - handlesBefore;
            CollectFinishedWorkers();
            process.Refresh();
            int retained = process.HandleCount - handlesBefore;
            Check(retained < 12, "Repeated wait retained process handles after collection: " + retained);
            Console.WriteLine("Repeated stop: 18 cycles, handle delta before collection {0}, retained {1}", beforeCollection, retained);
        }

        using (var closed = new TargetSignals(fixture.Target, None))
        {
            var wait = closed.WaitAsync(90);
            await Until(() => closed.Listening, 1200, "Window-close subscription");
            await fixture.Send("close");
            await Within(closed.Completion, 1200, "Closing target left its hook behind");
            await wait;
            Check(!fixture.Process.HasExited && !closed.Listening, "The sibling must survive target closure");
        }
        using (var source = new TargetSignals(exiting.Target, None))
        {
            var wait = source.WaitAsync(90);
            await Until(() => source.Listening, 1200, "Process-exit subscription");
            exiting.Process.Kill();
            await Within(source.Completion, 1200, "Process exit did not remove its hooks");
            await wait;
            Check(exiting.Process.WaitForExit(1000) && !source.Listening, "Process-exit hook still listening");
        }
    }

    static void CollectFinishedWorkers()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    static async Task Run(string root)
    {
        using (var forms = new Practice(root, "forms"))
        using (var wpf = new Practice(root, "wpf"))
        {
            await Task.WhenAll(forms.Attach(), wpf.Attach());
            await Signals(forms);
            await SessionChecks(forms);
            await WpfChecks(wpf);
            await Lifetime(forms, wpf);
        }
        Console.WriteLine("TargetSignals checks passed");
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            RequirePrivateDesktop();
            if (args.Length == 3 && args[0] == "--fixture")
            {
                if (args[1] == "forms")
                    RunForms(args[2]);
                else if (args[1] == "wpf")
                    RunWpf(args[2]);
                else
                    throw new ArgumentException("Unknown fixture");
            }
            else
            {
                var root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "checks-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                Run(root).GetAwaiter().GetResult();
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    static void RequirePrivateDesktop()
    {
        var name = new StringBuilder(128);
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        Check(GetUserObjectInformation(desktop, 2, name, (uint)(2 * name.Capacity), out _) &&
            name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Split('-').Last(), "N", out _), "Use the project's PrivateRun launcher");
    }

    [DllImport("user32.dll")] static extern void NotifyWinEvent(uint eventId, IntPtr window, int objectId, int childId);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder name, uint bytes, out uint needed);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}
