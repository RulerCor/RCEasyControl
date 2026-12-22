using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

internal static class XprocToggleChecks
{
    const string Label = "深色模式";
    const string Title = "WPF 复选框验证";
    const string PrivatePrefix = "RCEasyControl-RangeChecks-";
    const string DeliveryProgress = "操作已投递，正在核对结果。";
    const string UnknownReceipt = "操作已发出，无法核实结果。请先重新读取，勿重复操作。";

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string desktop = PrivateDesktop();
        if (desktop == null)
            return 2;
        try
        {
            if (args.Length == 2 && args[0] == "--fixture" && args[1] == desktop)
                return RunFixture();
            if (args.Length != 0)
                return 2;
            return RunChecks(desktop).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Console.WriteLine("# fatal\t" + ErrorCode(error));
            return 2;
        }
    }

    static async Task<int> RunChecks(string desktop)
    {
        Console.WriteLine("case\tpolicy\tresult\tstep\tinitial\tlocated\treview\tdispatch_scan\tuia_readback\treadback_source\tchild_final\tchecked\tunchecked\tindeterminate\tdecoy_events\tfixture_injections\tapprovals\tlease_opens\tsession_dispatch_reports\tapply_dispatch_hooks\tpublished\tstop_warning\tdiagnostic\telapsed_ms");
        using var fixture = new Fixture(desktop);
        var cases = new[]
        {
            new Scenario("background_session", InputPolicy.Background),
            new Scenario("background_apply", InputPolicy.Background),
            new Scenario("compatible_session", InputPolicy.Compatible),
            new Scenario("approval_declined", InputPolicy.Automatic),
            new Scenario("lease_denied", InputPolicy.Automatic),
            new Scenario("automatic_on", InputPolicy.Automatic),
            new Scenario("foreground_off", InputPolicy.Foreground, "on", "关闭它"),
            new Scenario("already_on", InputPolicy.Automatic, "on"),
            new Scenario("drift_between_turns", InputPolicy.Automatic),
            new Scenario("drift_during_approval", InputPolicy.Automatic),
            new Scenario("indeterminate_at_bind", InputPolicy.Automatic, "mixed"),
            new Scenario("indeterminate_receipt", InputPolicy.Automatic, "three-on", "关闭它"),
            new Scenario("duplicate_receipt", InputPolicy.Automatic, "duplicate-off"),
            new Scenario("drift_during_lease_check", InputPolicy.Foreground)
        };
        int passed = 0;
        foreach (var test in cases)
        {
            bool pass = await RunCase(fixture, test).ConfigureAwait(false);
            if (pass)
                passed++;
        }
        Console.WriteLine("# summary\t" + passed + "/" + cases.Length);
        return passed == cases.Length ? 0 : 1;
    }

    sealed class Scenario
    {
        internal readonly string Name, Initial, Text;
        internal readonly InputPolicy Policy;

        internal Scenario(string name, InputPolicy policy, string initial = "off", string text = "打开它")
        {
            Name = name;
            Policy = policy;
            Initial = initial;
            Text = text;
        }
    }

    sealed class Evidence
    {
        internal string Stage = "reset", Located = "-", Review = "-", DispatchScan = "-", UiaReadBack = "-", Diagnostic = "-";
        internal string ReadbackSource = "-";
        internal int Approvals, LeaseOpens, Progress, ApplyHooks;
        internal bool Published, StopWarning;
    }

    static async Task<bool> RunCase(Fixture fixture, Scenario test)
    {
        var clock = Stopwatch.StartNew();
        var e = new Evidence();
        var scope = new Session(fixture.Target, test.Policy == InputPolicy.Background,
            picture: false, ocr: false, points: false, mode: test.Policy);
        scope.TestLease = operation =>
        {
            e.LeaseOpens++;
            return OpenLease(scope, operation, test.Name != "lease_denied");
        };
        scope.Progress = message =>
        {
            if (message == DeliveryProgress)
                e.Progress++;
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        string childStatus = "-\t-\t-\t-\t-\t-";
        string initial = "-";
        bool pass = false;
        try
        {
            var before = fixture.Exchange("reset-" + test.Initial);
            initial = before.State;
            e.Stage = "locate";
            var located = await scope.ReadGuideControls(ct).ConfigureAwait(false);
            var observation = LocalGuide.Capture(located, scope);
            var choices = LocalGuide.Resolve(LocalGuide.Parse(Label + "在哪"), observation, DateTime.UtcNow);
            var candidate = choices.Suggested ?? choices.Candidates.Single(x => x.ControlKind == "CheckBox");
            Check(candidate.ControlKind == "CheckBox" &&
                  LocalGuide.Confirm(observation, candidate, DateTime.UtcNow) != null, "guide_selection");
            var item = located.View.items.Single(x => x.id == candidate.ControlId);
            e.Located = ReadState(located, item, fixture.Target);
            Check(e.Located == initial && fixture.Exchange("status").Events == 0, "locate_is_read_only");
            e.Stage = "bind";
            var point = FollowPoint.Bind(located, item, out string bindProblem);
            if (test.Name == "indeterminate_at_bind")
            {
                Check(point == null && bindProblem.Contains("仅支持状态明确") && e.Located == "Indeterminate", "mixed_bind_gate");
                e.Diagnostic = "bind_rejected_indeterminate";
            }
            else
            {
                Check(point != null && point.IsSwitch && bindProblem == null, "bind_failed");
                await Follow(fixture, scope, test, point, e, ct).ConfigureAwait(false);
            }
            e.Stage = "counts";
            // A second observation after the action returns detects late extra state changes.
            var final = fixture.Exchange("status");
            await Task.Delay(90, ct).ConfigureAwait(false);
            var settled = fixture.Exchange("status");
            childStatus = settled.Raw;
            e.StopWarning = scope.StopWarning != null;
            Check(final.Raw == settled.Raw && settled.DecoyEvents == 0, "extra_or_decoy_transition");
            CheckExpected(test, e, settled);
            e.Stage = "completed";
            pass = true;
        }
        catch (Exception error)
        {
            e.Diagnostic = ErrorCode(error);
            try { childStatus = fixture.Exchange("status").Raw; }
            catch (Exception) { }
            e.StopWarning = scope.StopWarning != null;
        }
        finally { scope.End(); }
        Console.WriteLine(string.Join("\t", test.Name, test.Policy, pass ? "PASS" : "FAIL", e.Stage, initial,
            e.Located, e.Review, e.DispatchScan, e.UiaReadBack, e.ReadbackSource, childStatus, e.Approvals, e.LeaseOpens, e.Progress,
            e.ApplyHooks, e.Published ? 1 : 0, e.StopWarning ? 1 : 0, e.Diagnostic, clock.ElapsedMilliseconds));
        return pass;
    }

    static async Task Follow(Fixture fixture, Session scope, Scenario test, FollowPoint point, Evidence e, CancellationToken ct)
    {
        e.Stage = "review_read";
        bool desired = FollowPoint.Desired(FollowPoint.Parse(test.Text)) ?? throw new CheckFailure("parse_switch");
        Check(desired == (test.Text == "打开它"), "parse_direction");
        if (test.Name == "drift_between_turns")
            Check(fixture.Exchange("set-on").State == "On", "inject_between_turns");
        var reviewFrame = await scope.Read(false, false, ct, false).ConfigureAwait(false);
        e.Review = ReadState(reviewFrame, Find(reviewFrame.View), fixture.Target);
        e.Stage = "revalidate";
        if (test.Name == "drift_between_turns")
        {
            await Reject(() => Task.FromResult(point.Revalidate(reviewFrame.View, DateTime.UtcNow)), "位置已变化");
            e.Diagnostic = "revalidate_rejected_drift";
            return;
        }
        var item = point.Revalidate(reviewFrame.View, DateTime.UtcNow);
        if (item.checkState == desired)
        {
            Check(test.Name == "already_on" && scope.Last == reviewFrame, "unexpected_noop");
            e.Diagnostic = "already_at_requested_state";
            return;
        }

        var step = new Step { id = item.id, op = "toggle" };
        Item Verify(View view)
        {
            if (e.Approvals != 0 || test.Name.EndsWith("_apply", StringComparison.Ordinal) ||
                test.Name == "drift_during_lease_check")
                e.DispatchScan = State(Find(view).checkState);
            return point.RevalidateForDispatch(view, DateTime.UtcNow);
        }

        e.Stage = "apply";
        if (test.Name == "background_apply" || test.Name == "drift_during_lease_check")
        {
            bool strict = test.Name == "background_apply";
            Action beforeDispatch = () =>
            {
                e.ApplyHooks++;
                Check(fixture.Exchange("status").State == "Off", "unexpected_state_at_dispatch_hook");
                Check(fixture.Exchange("set-on").State == "On", "inject_during_lease_check");
            };
            var apply = new Func<Task>(() => Task.Run(() =>
                Desktop.Apply(reviewFrame.View, step, ct, strict, beforeDispatch, Verify), ct));
            if (strict)
            {
                await Reject(apply, "控件不支持定向消息").ConfigureAwait(false);
                e.Diagnostic = "apply_rejected_nondirect";
                return;
            }
            // The controlled state change happens while checking permission. The last UIA read must reject it.
            await Reject(apply, "界面有变动").ConfigureAwait(false);
            var after = await scope.ReadGuideControls(ct).ConfigureAwait(false);
            e.UiaReadBack = ReadState(after, Find(after.View), fixture.Target);
            e.ReadbackSource = "diagnostic_rescan";
            e.Diagnostic = "late_drift_rejected_before_toggle";
            return;
        }

        e.Stage = "session_act";
        Func<Task<Frame>> act = () => scope.Act(reviewFrame, step, null, false, review =>
        {
            e.Approvals++;
            Check(review.Control == item && review.Title.Contains("前台") &&
                review.Message.Contains(desired ? "目标为勾选" : "目标为取消勾选") &&
                fixture.Exchange("status").Events == 0, "approval_content_or_early_delivery");
            if (test.Name == "drift_during_approval")
                Check(fixture.Exchange("set-on").State == "On", "inject_during_approval");
            return Task.FromResult(test.Name != "approval_declined");
        }, ct, false, false, Verify, desired);

        switch (test.Name)
        {
            case "background_session":
                await Reject(act, "后台模式已停止").ConfigureAwait(false);
                e.Diagnostic = "session_rejected_background";
                return;
            case "compatible_session":
                await Reject(act, "辅助功能复选框需要在「自动」或「前台」").ConfigureAwait(false);
                e.Diagnostic = "session_rejected_compatible";
                return;
            case "approval_declined":
                try { await act().ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    e.Diagnostic = "approval_declined";
                    return;
                }
                throw new CheckFailure("decline_did_not_cancel");
            case "lease_denied":
                await Reject(act, "已停止前台协作").ConfigureAwait(false);
                e.Diagnostic = "lease_denied";
                return;
            case "drift_during_approval":
                await Reject(act, "位置已变化").ConfigureAwait(false);
                e.Diagnostic = "dispatch_scan_rejected_drift";
                return;
            case "indeterminate_receipt":
            case "duplicate_receipt":
                await Reject(act, UnknownReceipt + "没有读到预期的勾选状态。").ConfigureAwait(false);
                Check(scope.Last == null && scope.StopWarning?.Contains("勿重复操作") == true, "uncertain_result_published");
                await Reject(act, "本次观察已使用").ConfigureAwait(false);
                var reread = await scope.ReadGuideControls(ct).ConfigureAwait(false);
                bool duplicate = test.Name == "duplicate_receipt";
                var matches = reread.View.items.Where(x => x.kind == "CheckBox" && x.nativeName == Label).ToArray();
                Check(matches.Length == (duplicate ? 2 : 1), "readback_name_count");
                var original = matches.Single(x => x.node.Cached.AutomationId == "PrimarySwitch");
                if (duplicate)
                    Check(FollowPoint.AllowedSwitch(reread.View, original) && original.id == item.id &&
                        original.bounds == item.bounds && Desktop.SameItem(item, original, selectionReceipt: true),
                        "duplicate_receipt_target_identity");
                e.UiaReadBack = ReadState(reread, original, fixture.Target);
                e.ReadbackSource = "diagnostic_rescan";
                e.Diagnostic = duplicate ? "unknown_receipt_new_duplicate" : "unknown_receipt_indeterminate";
                return;
        }

        var result = await act().ConfigureAwait(false);
        e.Stage = "session_receipt";
        e.Published = result == scope.Last && result.PreviousToken == reviewFrame.View.token;
        e.UiaReadBack = ReadState(result, Find(result.View), fixture.Target);
        e.ReadbackSource = "session_receipt";
        Check(e.Published && e.UiaReadBack == State(desired), "session_receipt_state");
        e.Diagnostic = "session_receipt_verified";
    }

    static void CheckExpected(Scenario test, Evidence e, Snapshot final)
    {
        bool success = test.Name == "automatic_on" || test.Name == "foreground_off";
        bool mixed = test.Name == "indeterminate_receipt";
        bool duplicate = test.Name == "duplicate_receipt";
        bool uncertain = mixed || duplicate;
        bool lateDrift = test.Name == "drift_during_lease_check";
        bool drift = test.Name == "drift_between_turns" || test.Name == "drift_during_approval";
        bool consent = success || uncertain || test.Name == "approval_declined" || test.Name == "lease_denied" ||
            test.Name == "drift_during_approval";
        Check(e.Approvals == (consent ? 1 : 0) && e.LeaseOpens == (consent && test.Name != "approval_declined" ? 1 : 0) &&
            e.Progress == (success || uncertain ? 1 : 0) && e.ApplyHooks == (lateDrift ? 1 : 0), "dispatch_counters");
        Check(e.Published == success && e.StopWarning == uncertain, "publish_or_warning");
        Check(final.Injections == (drift || lateDrift ? 1 : 0) &&
            final.Checked == (test.Name == "automatic_on" || duplicate || drift || lateDrift ? 1 : 0) &&
            final.Unchecked == (test.Name == "foreground_off" ? 1 : 0) &&
            final.Indeterminate == (mixed ? 1 : 0), "child_transition_counts");
        string expected = test.Name == "automatic_on" || test.Name == "already_on" || duplicate || drift || lateDrift ? "On" :
            mixed || test.Name == "indeterminate_at_bind" ? "Indeterminate" : "Off";
        Check(final.State == expected, "child_final_state");
        if (uncertain || lateDrift)
            Check(e.UiaReadBack == final.State, "uncertain_reread_state");
    }

    static Item Find(View view) => view.items.Single(item => item.kind == "CheckBox" && item.nativeName == Label);
    static string State(bool? state) => state.HasValue ? state.Value ? "On" : "Off" : "Indeterminate";

    static string ReadState(Frame frame, Item item, Target target)
    {
        Check(frame.View.target == target && frame.View.image == null && !frame.View.truncated && !frame.View.classic &&
            frame.View.wpf && item.wpfCheckBox && item.node != null && item.hwnd == IntPtr.Zero && !item.direct &&
            !item.bounds.IsEmpty && item.op == "toggle", "projected_wpf_identity");
        Check(item.node.Current.ProcessId == target.Pid && item.node.Current.FrameworkId == "WPF" &&
            item.node.Current.ClassName == "CheckBox" && item.node.Current.AutomationId == "PrimarySwitch", "uia_provider_identity");
        var pattern = (TogglePattern)item.node.GetCurrentPattern(TogglePattern.Pattern);
        string state = pattern.Current.ToggleState.ToString();
        Check(state == State(item.checkState) && item.name == Label + " [" + state + "]",
            "uia_projection_state_mismatch");
        return state;
    }

    static async Task Reject(Func<Task> action, string expected)
    {
        try { await action().ConfigureAwait(false); }
        catch (Exception error) when (error.Message.Contains(expected)) { return; }
        throw new CheckFailure("expected_refusal_missing");
    }

    static ControlLease OpenLease(Session scope, CancellationToken operation, bool granted)
    {
        var source = new LeaseSource { Sample = new ControlLeaseObservation(1000,
            granted ? ControlLeaseWindow.OtherWindow : ControlLeaseWindow.DesktopUnavailable, 900) };
        Check(ControlLease.TryBegin(scope.Target, scope.Token, operation, @"Local\RCEasyControl.Xproc." + Guid.NewGuid().ToString("N"),
            _ => source, false, out var lease), "isolated_lease_reservation");
        try
        {
            if (granted)
                for (ulong time = 1100; time <= 2300; time += 300)
                {
                    source.Sample = new ControlLeaseObservation(time, ControlLeaseWindow.TargetActive, 1100);
                    lease.Refresh();
                }
            Check(lease.Ready.IsCompleted && lease.Ready.GetAwaiter().GetResult() == granted, "simulated_lease_result");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    sealed class LeaseSource : IControlLeaseSource
    {
        public ControlLeaseObservation Sample;
        public ControlLeaseObservation Read() => Sample;
        public void Dispose() { }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly Target Target;

        internal Fixture(string desktop)
        {
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--fixture " + desktop)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            child = Process.Start(start);
            try
            {
                string[] ready = ReadLine().Split('\t');
                Check(ready.Length == 3 && ready[0] == "ready" && ready[1] == desktop, "different_desktop");
                var handle = new IntPtr(long.Parse(ready[2], CultureInfo.InvariantCulture));
                Native.GetWindowThreadProcessId(handle, out int pid);
                Check(pid == child.Id && pid != Process.GetCurrentProcess().Id, "different_process");
                Target = new Target { H = handle, Pid = pid, Start = Native.Start(pid), Title = Title, Exe = "WPF fixture" };
                Target.Check();
                Console.WriteLine("# isolation\tPrivateRun desktop verified\tindependent child PID verified");
            }
            catch { Dispose(); throw; }
        }

        string ReadLine()
        {
            var line = child.StandardOutput.ReadLineAsync();
            Check(line.Wait(TimeSpan.FromSeconds(5)) && line.Result != null, "fixture_response_timeout");
            return line.Result;
        }

        internal Snapshot Exchange(string command)
        {
            child.StandardInput.WriteLine(command);
            return new Snapshot(ReadLine());
        }

        public void Dispose()
        {
            using (child)
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(1000))
                {
                    child.Kill();
                    child.WaitForExit(1500);
                }
            }
        }
    }

    sealed class Snapshot
    {
        internal readonly string State, Raw;
        internal readonly int Checked, Unchecked, Indeterminate, DecoyEvents, Injections;
        internal int Events => Checked + Unchecked + Indeterminate;

        internal Snapshot(string line)
        {
            var fields = line.Split('\t');
            Check(fields.Length == 6 && (fields[0] == "On" || fields[0] == "Off" || fields[0] == "Indeterminate") &&
                fields.Skip(1).All(field => int.TryParse(field, out _)), "fixture_protocol");
            Raw = line;
            State = fields[0];
            Checked = int.Parse(fields[1], CultureInfo.InvariantCulture);
            Unchecked = int.Parse(fields[2], CultureInfo.InvariantCulture);
            Indeterminate = int.Parse(fields[3], CultureInfo.InvariantCulture);
            DecoyEvents = int.Parse(fields[4], CultureInfo.InvariantCulture);
            Injections = int.Parse(fields[5], CultureInfo.InvariantCulture);
        }
    }

    static int RunFixture()
    {
        var app = new Application();
        var box = new CheckBox { Content = Label, IsChecked = false, Margin = new Thickness(8) };
        AutomationProperties.SetAutomationId(box, "PrimarySwitch");
        var decoy = new CheckBox { Content = "只看直达", IsChecked = false, Margin = new Thickness(8) };
        var layout = new StackPanel { Margin = new Thickness(12) };
        layout.Children.Add(box);
        layout.Children.Add(decoy);
        var window = new Window
        {
            Title = Title, Content = layout, Width = 340, Height = 190, Left = 92, Top = 90,
            ShowActivated = false, ShowInTaskbar = false
        };
        int checkedCount = 0, uncheckedCount = 0, indeterminateCount = 0, decoyCount = 0, injections = 0;
        bool duplicateOnCheck = false;
        box.Checked += (_, __) =>
        {
            checkedCount++;
            if (duplicateOnCheck)
                decoy.Content = Label;
        };
        box.Unchecked += (_, __) => uncheckedCount++;
        box.Indeterminate += (_, __) => indeterminateCount++;
        decoy.Checked += (_, __) => decoyCount++;
        decoy.Unchecked += (_, __) => decoyCount++;
        decoy.Indeterminate += (_, __) => decoyCount++;

        void Reply(string command)
        {
            switch (command)
            {
                case "reset-off":
                case "reset-on":
                case "reset-three-on":
                case "reset-mixed":
                case "reset-duplicate-off":
                    duplicateOnCheck = false;
                    box.IsThreeState = command == "reset-three-on" || command == "reset-mixed";
                    box.IsChecked = command == "reset-mixed" ? (bool?)null : command == "reset-on" || command == "reset-three-on";
                    decoy.Content = "只看直达";
                    decoy.IsChecked = false;
                    checkedCount = uncheckedCount = indeterminateCount = decoyCount = injections = 0;
                    duplicateOnCheck = command == "reset-duplicate-off";
                    break;
                case "set-on":
                    Check(box.IsChecked == false, "fixture_injection_requires_off");
                    box.IsChecked = true;
                    injections++;
                    break;
                case "status":
                    break;
                default:
                    throw new CheckFailure("unknown_fixture_command");
            }
            Console.WriteLine(string.Join("\t", State(box.IsChecked), checkedCount, uncheckedCount,
                indeterminateCount, decoyCount, injections));
        }

        window.Loaded += (_, __) => window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            Console.WriteLine("ready\t" + PrivateDesktop() + "\t" + handle.ToInt64().ToString(CultureInfo.InvariantCulture));
            var reader = new Thread(() =>
            {
                try
                {
                    string command;
                    while ((command = Console.ReadLine()) != null)
                    {
                        string current = command;
                        window.Dispatcher.Invoke(() => Reply(current));
                    }
                }
                finally { window.Dispatcher.BeginInvoke(new Action(window.Close)); }
            }) { IsBackground = true };
            reader.Start();
        }));
        return app.Run(window);
    }

    static string PrivateDesktop()
    {
        var name = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * sizeof(char), out _))
            return null;
        string value = name.ToString();
        return value.StartsWith(PrivatePrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(value.Substring(PrivatePrefix.Length), "N", out _) ? value : null;
    }

    sealed class CheckFailure : Exception
    {
        internal CheckFailure(string code) : base(code) { }
    }

    static void Check(bool value, string code)
    {
        if (!value)
            throw new CheckFailure(code);
    }

    static string ErrorCode(Exception error) =>
        error is CheckFailure ? error.Message : error.GetType().Name + "_" + error.HResult.ToString("X8", CultureInfo.InvariantCulture);

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
}

sealed partial class Session
{
    internal Func<CancellationToken, ControlLease> TestLease;

    partial void FixtureLease(CancellationToken operation, ref bool? claimed, ref ControlLease lease)
    {
        lease = (TestLease ?? throw new InvalidOperationException("test_lease_required"))(operation);
        claimed = true;
    }
}
