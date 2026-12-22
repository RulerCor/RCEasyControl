using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

static class LeaseChecks
{
    static readonly Target Granted = new Target { H = new IntPtr(10), Pid = 20, Start = 30 };
    static readonly CancellationToken None = CancellationToken.None;
    static int passed;

    sealed class FakeSource : IControlLeaseSource
    {
        internal ulong Now = 10000;
        internal uint Input = 9990;
        internal ControlLeaseWindow Window = ControlLeaseWindow.OtherWindow;
        internal bool Busy;
        internal int Reads, Disposals;
        internal Action DuringRead;

        public ControlLeaseObservation Read()
        {
            Interlocked.Increment(ref Reads);
            DuringRead?.Invoke();
            return new ControlLeaseObservation(Now, Window, Input, Busy);
        }

        internal void Advance(ControlLease lease, int milliseconds)
        {
            while (milliseconds != 0)
            {
                int step = Math.Min(milliseconds, 100);
                Now += (uint)step;
                milliseconds -= step;
                lease.Refresh();
            }
        }

        internal void Switch(ControlLease lease, bool held = false)
        {
            Now += 100;
            Input = unchecked((uint)Now);
            Window = ControlLeaseWindow.TargetActive;
            Busy = held;
            lease.Refresh();
        }

        internal void InputNow(ControlLease lease)
        {
            Now += 10;
            Input = unchecked((uint)Now);
            lease.Refresh();
        }

        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    static string UniqueReservation() => @"Local\RCEasyControl.LeaseChecks." + Guid.NewGuid().ToString("N");

    static ControlLease Begin(FakeSource source, string name = null, CancellationToken authorization = default,
        CancellationToken operation = default, bool monitor = false)
    {
        Check(ControlLease.TryBegin(Granted, authorization, operation, name ?? UniqueReservation(), _ => source, monitor, out var lease),
            "无法取得独立测试租约。");
        return lease;
    }

    static ControlLease Activate(FakeSource source)
    {
        var lease = Begin(source);
        source.Switch(lease);
        source.Advance(lease, ControlLease.CountdownMilliseconds);
        Check(lease.Ready.IsCompleted && lease.Ready.Result && lease.TryUse(Granted), "测试租约未进入可用状态。");
        return lease;
    }

    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static void CheckStop(ControlLease lease, ControlLeaseStop reason)
    {
        Check(lease.Status.Phase == ControlLeasePhase.Stopped && lease.Status.Reason == reason &&
            lease.Ended.IsCompleted && lease.Ended.Result == reason && !lease.TryUse(Granted),
            "终止原因应为 " + reason + "，实际为 " + lease.Status.Reason + "。");
    }

    static void Case(string title, Action run)
    {
        run();
        Console.WriteLine("通过  " + title);
        passed++;
    }

    static void ExplicitSwitch()
    {
        var already = new FakeSource { Window = ControlLeaseWindow.TargetActive };
        using (var lease = Begin(already))
        {
            CheckStop(lease, ControlLeaseStop.ManualSwitchRequired);
            Check(!lease.Ready.Result, "初始前台窗口不能直接取得租约。");
        }
        var noInput = new FakeSource();
        using (var lease = Begin(noInput))
        {
            Check(lease.Status.Phase == ControlLeasePhase.WaitingForTarget && !lease.Ready.IsCompleted && !lease.TryUse(Granted),
                "等待用户切换期间必须禁止投递。");
            noInput.Window = ControlLeaseWindow.TargetActive;
            noInput.Advance(lease, 100);
            CheckStop(lease, ControlLeaseStop.ManualSwitchRequired);
            noInput.InputNow(lease);
            Check(!lease.Ready.Result, "后续活动不能补发租约。");
        }
        var stale = new FakeSource();
        using (var lease = Begin(stale))
        {
            stale.InputNow(lease);
            stale.Advance(lease, ControlLease.SwitchInputMilliseconds);
            stale.Window = ControlLeaseWindow.TargetActive;
            stale.Advance(lease, 1);
            CheckStop(lease, ControlLeaseStop.ManualSwitchRequired);
        }
    }

    static void ReleaseAndCountdown()
    {
        var source = new FakeSource();
        using (var lease = Begin(source))
        {
            source.Switch(lease, held: true);
            source.Advance(lease, ControlLease.CountdownMilliseconds + 100);
            Check(lease.Status.Phase == ControlLeasePhase.WaitingForRelease && !lease.Ready.IsCompleted && !lease.TryUse(Granted),
                "持续按住按键或鼠标按钮时不得开始倒计时。");
            source.Busy = false;
            source.InputNow(lease);
            Check(lease.Status.Phase == ControlLeasePhase.Countdown && lease.Status.RemainingMilliseconds == ControlLease.CountdownMilliseconds,
                "松键后应从完整时长开始倒计时。");
            source.Advance(lease, 750);
            Check(lease.Status.RemainingMilliseconds == ControlLease.CountdownMilliseconds - 750, "倒计时剩余时间错误。");
            source.InputNow(lease);
            Check(lease.Status.RemainingMilliseconds == ControlLease.CountdownMilliseconds, "活动应重启倒计时。");
            source.Advance(lease, ControlLease.CountdownMilliseconds - 1);
            Check(!lease.Ready.IsCompleted && !lease.TryUse(Granted), "倒计时提前授权。");
            source.Advance(lease, 1);
            Check(lease.Ready.Result && lease.TryUse(Granted) && lease.Status.RemainingMilliseconds == ControlLease.LeaseMilliseconds,
                "完整静止时长结束后应取得租约。");
        }
    }

    static void UserTakeover()
    {
        var source = new FakeSource();
        using (var lease = Activate(source))
        {
            source.Now++;
            source.Input = unchecked((uint)source.Now);
            Check(!lease.TryUse(Granted), "投递前同步核查必须先于定时采样发现活动。");
            CheckStop(lease, ControlLeaseStop.UserInput);
            source.Advance(lease, 1500);
            CheckStop(lease, ControlLeaseStop.UserInput);
        }
        source = new FakeSource();
        using (var lease = Activate(source))
        {
            source.Busy = true;
            Check(!lease.TryUse(Granted), "活动戳未改变时，观察到按下也必须停止。");
            CheckStop(lease, ControlLeaseStop.UserInput);
        }
    }

    static void LostTarget()
    {
        var windows = new[] { ControlLeaseWindow.OtherWindow, ControlLeaseWindow.NoForeground,
            ControlLeaseWindow.TargetInactive, ControlLeaseWindow.TargetUnavailable, ControlLeaseWindow.DesktopUnavailable };
        var reasons = new[] { ControlLeaseStop.ForegroundLost, ControlLeaseStop.ForegroundLost,
            ControlLeaseStop.TargetInactive, ControlLeaseStop.TargetUnavailable, ControlLeaseStop.DesktopUnavailable };
        for (int i = 0; i < windows.Length; i++)
        {
            foreach (bool active in new[] { false, true })
            {
                var source = new FakeSource();
                using (var lease = active ? Activate(source) : Begin(source))
                {
                    if (!active)
                        source.Switch(lease);
                    source.Window = windows[i];
                    source.Advance(lease, 50);
                    CheckStop(lease, reasons[i]);
                    source.Switch(lease);
                    CheckStop(lease, reasons[i]);
                }
            }
        }

        using (var lease = Activate(new FakeSource()))
        {
            var sibling = new Target { H = new IntPtr(11), Pid = Granted.Pid, Start = Granted.Start };
            Check(!lease.TryUse(sibling), "同进程的另一窗口不能使用本租约。");
            CheckStop(lease, ControlLeaseStop.TargetUnavailable);
        }
    }

    static void Timing()
    {
        var source = new FakeSource();
        using (var lease = Begin(source))
        {
            source.Advance(lease, ControlLease.WaitMilliseconds - 1);
            Check(lease.Status.RemainingMilliseconds == 1 && !lease.Ready.IsCompleted, "等待截止时间错误。");
            source.Advance(lease, 1);
            CheckStop(lease, ControlLeaseStop.WaitExpired);
        }
        source = new FakeSource();
        using (var lease = Begin(source))
        {
            source.Switch(lease, held: true);
            source.Advance(lease, ControlLease.WaitMilliseconds - 100);
            CheckStop(lease, ControlLeaseStop.WaitExpired);
            Check(!lease.Ready.Result, "持续按住时等待也应超时。");
        }
        source = new FakeSource();
        using (var lease = Activate(source))
        {
            source.Advance(lease, ControlLease.LeaseMilliseconds - 1);
            Check(lease.TryUse(Granted) && lease.Status.RemainingMilliseconds == 1, "租约截止时间错误。");
            source.Now++;
            Check(!lease.TryUse(Granted), "截止时刻不得投递。");
            CheckStop(lease, ControlLeaseStop.LeaseExpired);
        }
        source = new FakeSource();
        using (var lease = Activate(source))
        {
            source.Now += ControlLease.MaximumGapMilliseconds + 1;
            Check(!lease.TryUse(Granted), "采样中断后必须重新确认。");
            CheckStop(lease, ControlLeaseStop.ObservationGap);
        }
        source = new FakeSource { Now = uint.MaxValue - 50UL, Input = uint.MaxValue - 75U };
        using (var lease = Begin(source))
        {
            source.Switch(lease);
            source.Advance(lease, ControlLease.CountdownMilliseconds);
            Check(lease.TryUse(Granted), "系统活动戳回绕不能干扰正常切换。");
            source.InputNow(lease);
            CheckStop(lease, ControlLeaseStop.UserInput);
        }
    }

    static void CancellationAndDisposal()
    {
        using (var authorization = new CancellationTokenSource())
        {
            var source = new FakeSource();
            using (var lease = Begin(source, authorization: authorization.Token))
            {
                source.Switch(lease);
                source.Advance(lease, ControlLease.CountdownMilliseconds);
                source.DuringRead = authorization.Cancel;
                Check(!lease.TryUse(Granted), "采样期间撤销授权必须阻止执行。");
                CheckStop(lease, ControlLeaseStop.AuthorizationRevoked);
            }
            Check(source.Disposals == 1, "撤销后应释放采样源一次。");
            var cancelledBeforeStart = new FakeSource();
            using (var lease = Begin(cancelledBeforeStart, authorization: authorization.Token))
            {
                CheckStop(lease, ControlLeaseStop.AuthorizationRevoked);
                Check(cancelledBeforeStart.Reads == 0 && !lease.Ready.Result, "已撤销的授权不应采样。");
            }
        }

        using (var operation = new CancellationTokenSource())
        {
            var source = new FakeSource();
            using (var lease = Begin(source, operation: operation.Token, monitor: true))
            {
                Check(SpinWait.SpinUntil(() => Volatile.Read(ref source.Reads) >= 2, 3000), "定时采样未运行。");
                operation.Cancel();
                Check(lease.Ended.Wait(3000), "任务取消未唤醒等待方。");
                CheckStop(lease, ControlLeaseStop.Cancelled);
                int reads = Volatile.Read(ref source.Reads);
                Thread.Sleep(2 * ControlLease.PollMilliseconds);
                Check(source.Reads == reads, "租约终止后仍在采样。");
                lease.Dispose();
            }
            Check(source.Disposals == 1, "重复释放应安全。");
        }

        var fault = new FakeSource();
        using (var lease = Activate(fault))
        {
            fault.DuringRead = () => { throw new Win32Exception(); };
            Check(!lease.TryUse(Granted), "无法核验时必须停止。");
            CheckStop(lease, ControlLeaseStop.DesktopUnavailable);
        }
    }

    static void Exclusion()
    {
        string name = UniqueReservation();
        var winners = new ControlLease[8];
        try
        {
            Parallel.For(0, winners.Length, i =>
                ControlLease.TryBegin(Granted, None, None, name, _ => new FakeSource(), false, out winners[i]));
            ControlLease winner = null;
            foreach (var candidate in winners)
            {
                if (candidate == null)
                    continue;
                Check(winner == null, "多个并发任务取得了同一租约。");
                winner = candidate;
            }
            Check(winner != null, "并发测试应有一个任务取得租约。");
            Check(ChildExit(name) == 3, "不同进程不能同时持有同一租约。");
            winner.Dispose();
            Check(ChildExit(name) == 0, "释放后另一进程应能取得租约。");
        }
        finally
        {
            foreach (var winner in winners)
                winner?.Dispose();
        }

        var source = new FakeSource();
        using (var lease = Begin(source, name))
        {
            source.Switch(lease);
            source.Advance(lease, ControlLease.CountdownMilliseconds);
            source.InputNow(lease);
            CheckStop(lease, ControlLeaseStop.UserInput);
            Check(!ControlLease.TryBegin(Granted, None, None, name, _ => { throw new Exception("争用方不应打开采样源。"); },
                false, out _), "已中止的任务需保留互斥，直到调用方结束在途工作并释放。");
        }
        using (var lease = Begin(new FakeSource(), name))
            Check(lease.Status.Phase == ControlLeasePhase.WaitingForTarget, "新任务应从手动切换开始。");

        try
        {
            ControlLease.TryBegin(Granted, None, None, name, _ => { throw new Win32Exception(); }, false, out _);
            throw new InvalidOperationException("采样源初始化失败必须传递给调用方。");
        }
        catch (Win32Exception) { }
        using (var lease = Begin(new FakeSource(), name))
            Check(lease.Status.Phase == ControlLeasePhase.WaitingForTarget, "初始化失败必须释放互斥对象。");
    }

    static int ChildExit(string name)
    {
        string executable = typeof(LeaseChecks).Assembly.Location;
        using (var process = Process.Start(new ProcessStartInfo(executable, "--claim " + name)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }))
        {
            if (!process.WaitForExit(5000))
            {
                process.Kill();
                process.WaitForExit(3000);
                throw new TimeoutException("互斥测试子进程未退出。");
            }
            return process.ExitCode;
        }
    }

    sealed class PracticeWindow : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    static void PrivateWindows()
    {
        using (var form = new PracticeWindow { Text = "前台租约测试", ShowInTaskbar = false })
        using (var textbox = new Forms.TextBox())
        using (var process = Process.GetCurrentProcess())
        {
            form.Controls.Add(textbox);
            form.Show();
            var target = new Target { H = form.Handle, Pid = process.Id, Start = process.StartTime.ToUniversalTime().Ticks };
            using (var native = new ControlLeaseWindows(target))
            {
                Check(native.IsTargetAvailable(), "自建根窗口应可核验。");
                Check(native.Read().Window == ControlLeaseWindow.DesktopUnavailable, "非输入桌面必须拒绝前台租约。");
                form.WindowState = Forms.FormWindowState.Minimized;
                Check(!native.IsTargetAvailable(), "应识别最小化的目标。");
                form.WindowState = Forms.FormWindowState.Normal;
                Check(native.IsTargetAvailable(), "还原后自建窗口应可核验。");
                form.Enabled = false;
                Check(!native.IsTargetAvailable(), "应识别被禁用的目标。");
                form.Enabled = true;
                form.Hide();
                Check(!native.IsTargetAvailable(), "应识别隐藏的目标。");
                form.Show();
                form.Close();
                Check(!native.IsTargetAvailable(), "应识别已关闭的目标。");
            }
        }
        using (var form = new PracticeWindow { Text = "窗口身份测试", ShowInTaskbar = false })
        using (var textbox = new Forms.TextBox())
        using (var process = Process.GetCurrentProcess())
        {
            form.Controls.Add(textbox);
            form.Show();
            long start = process.StartTime.ToUniversalTime().Ticks;
            using (var wrongStart = new ControlLeaseWindows(new Target { H = form.Handle, Pid = process.Id, Start = start - 1 }))
            using (var wrongPid = new ControlLeaseWindows(new Target { H = form.Handle, Pid = process.Id + 1, Start = start }))
            using (var child = new ControlLeaseWindows(new Target { H = textbox.Handle, Pid = process.Id, Start = start }))
            {
                Check(!wrongStart.IsTargetAvailable() && !wrongPid.IsTargetAvailable(), "进程身份必须一致。");
                Check(!child.IsTargetAvailable(), "子控件不能充当顶层目标。");
            }
        }
    }

    static void RequirePrivateDesktop()
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        var name = new StringBuilder(128);
        Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name,
            (uint)(name.Capacity * sizeof(char)), out _) && name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _), "请使用 PrivateRun.exe 启动测试。");
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            RequirePrivateDesktop();
            if (args.Length == 2 && args[0] == "--claim")
            {
                if (!ControlLease.TryBegin(Granted, None, None, args[1], _ => new FakeSource(), false, out var lease))
                    return 3;
                lease.Dispose();
                return 0;
            }
            Check(args.Length == 0, "请直接通过 PrivateRun 运行 LeaseChecks。");
            Case("须观察到本次手动切换", ExplicitSwitch);
            Case("松键、静止和倒计时", ReleaseAndCountdown);
            Case("用户活动即时中止投递", UserTakeover);
            Case("离开、失活、目标不可用和桌面切换", LostTarget);
            Case("等待超时、租约超时、采样中断和计时回绕", Timing);
            Case("撤销、取消、核验失败和资源释放", CancellationAndDisposal);
            Case("多任务与跨进程互斥", Exclusion);
            Case("隔离桌面的自建窗口与身份核验", PrivateWindows);
            Console.WriteLine("共通过 " + passed + " 组前台租约测试。");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr obj, uint index, StringBuilder info, uint bytes, out uint needed);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}
