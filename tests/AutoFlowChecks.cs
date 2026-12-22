using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

sealed partial class Session
{
    partial void FixtureLease(CancellationToken operation, ref bool? claimed, ref ControlLease lease)
        => AutoFlowChecks.BeginLease(this, operation, out claimed, out lease);
}

static partial class TargetKeys
{
    static partial void FixtureForeground(ref IntPtr? result) => result = AutoFlowChecks.KeyForeground;
}

static class AutoFlowChecks
{
    const string EditLabel = "练习输入", UiaEditLabel = "辅助输入", SendLabel = "模拟发送", BranchLabel = "练习目录";
    const string InitialText = "练习原文";
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    static readonly string Reservation = @"Local\RCEasyControl.AutoFlow." + Guid.NewGuid().ToString("N");
    static readonly ConcurrentDictionary<Session, LeasePlan> Plans = new ConcurrentDictionary<Session, LeasePlan>();
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static CancellationToken deadline;
    internal static IntPtr KeyForeground;

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            RequirePrivateDesktop();
            if (args.Length == 2 && args[0] == "--fixture" && Guid.TryParseExact(args[1], "N", out _))
            {
                ServeFixture(args[1]);
                return 0;
            }
            Check(args.Length == 0, "请使用 PrivateRun 启动测试。");
            using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
            {
                deadline = stop.Token;
                Run().GetAwaiter().GetResult();
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static async Task Run()
    {
        using (var first = new Fixture())
        using (var second = new Fixture())
        {
            Check(first.Native.Pid != second.Native.Pid, "两个工作目标必须属于独立进程。");
            await Background(first);
            Console.WriteLine("通过 自动模式后台优先、真实输入和选区回读、拒绝与撤销确认。");
            await Parallel(first, second);
            Console.WriteLine("通过 两处同时等待确认与独立完成、同窗排队和取消后重新分配。");
            await NativeObserver(first);
            Console.WriteLine("通过 真实桌面观察器拒绝在隔离桌面启用前台协作。");
            await BeforeSend(first);
            Console.WriteLine("通过 前台人工切换、松开、倒计时、失焦与接管前拒绝。");
            await UiaWrite(first);
            Console.WriteLine("通过 已确认的 UIA ValuePattern 写入和重新观察。");
            await UiaExpansion(first);
            Console.WriteLine("通过 展开租约、收起前接管，以及状态未到达时保留未核实提示。");
            await LateClick(first, second, revoke: false);
            await LateClick(first, second, revoke: true);
            await LoseFocusBeforePublish(first);
            Console.WriteLine("通过 UIA 点击投递后提示、接管与撤销后的迟到结果、租约释放和重新读取。");
        }
    }

    static Session Scope(Target target, InputPolicy policy = InputPolicy.Automatic) =>
        new Session(target, false, false, false, false, mode: policy);

    static Task<Frame> Read(Session session) => session.Read(false, false, deadline);
    static Item Item(Frame frame, string op, string name = null) =>
        frame.View.items.Single(i => i.op == op && (name == null || i.name == name));
    static Step Step(Item item, string text = null) => new Step { id = item.id, op = item.op, text = text };
    static Task<Frame> Act(Session session, Frame frame, Step step, Func<Review, Task<bool>> confirm) =>
        session.Act(frame, step, null, false, confirm, deadline);
    static Task<bool> Approve(Review review) => Task.FromResult(true);
    static TaskCompletionSource<T> Gate<T>() => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task<T> Soon<T>(Task<T> task)
    {
        await Soon((Task)task);
        return await task;
    }

    static async Task Soon(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(6000, deadline)) != task)
            throw new TimeoutException("等待测试步骤超时。");
        await task;
    }

    static async Task Reject(Task operation, string message = null)
    {
        try
        {
            await Soon(operation);
        }
        catch (OperationCanceledException) when (message == null) { return; }
        catch (Exception error) when (message != null && error.Message.Contains(message)) { return; }
        throw new InvalidOperationException("操作没有按预期拒绝。" + message);
    }

    static async Task Background(Fixture fixture)
    {
        var session = Scope(fixture.Native);
        var started = Gate<Review>();
        var answer = Gate<bool>();
        try
        {
            string before = fixture.Command("native");
            var frame = await Read(session);
            var item = Item(frame, "set");
            Check(item.direct, "练习输入必须使用原生定向路由。");
            var action = Act(session, frame, Step(item, "改写原文"), review => { started.SetResult(review); return answer.Task; });
            var reviewShown = await Soon(started.Task);
            Check(reviewShown.Control == item && reviewShown.Snapshot == frame && !reviewShown.Title.Contains("前台"), "后台确认有误。");
            Check(fixture.Command("native") == before && session.StopWarning == null, "确认前出现写入或误报。");
            answer.SetResult(false);
            await Reject(action);
            Check(session.Last == null && fixture.Command("native") == before, "拒绝后仍写入或发表了旧观察。");

            frame = await Read(session);
            var edited = await Soon(Act(session, frame, Step(Item(frame, "set"), "后台文本"), Approve));
            Check(!edited.FocusChanged && fixture.Command("native") == "后台文本|1|0|0", "后台填写改变了焦点、输入流或其他状态。");

            var keyReview = Gate<Review>();
            var keyAnswer = Gate<bool>();
            int id = Item(edited, "set").id;
            var key = session.EditKeys(edited, id, "Ctrl+A", review => { keyReview.SetResult(review); return keyAnswer.Task; }, false, false, deadline);
            Check((await Soon(keyReview.Task)).Warning.Contains("选区"), "选区确认缺少范围说明。");
            Check(fixture.Command("selection") != "0|4", "确认前已改变选区。");
            keyAnswer.SetResult(true);
            var selected = await Soon(key);
            Check(!selected.FocusChanged && fixture.Command("selection") == "0|4" &&
                fixture.Command("native") == "后台文本|1|0|0", "选区操作生成了键盘消息或改变其他状态。");

            id = Item(selected, "set").id;
            var keyDenied = session.EditKeys(selected, id, "Ctrl+Home", _ =>
            {
                KeyForeground = fixture.Native.H;
                return Approve(null);
            }, false, false, deadline);
            await Reject(keyDenied, "目标已在前台");
            Check(fixture.Command("selection") == "0|4" && session.StopWarning == null, "前台拒绝后出现选区写入或误报。");

            frame = await Read(session);
            var cancelledReview = Gate<bool>();
            var cancelledAnswer = Gate<bool>();
            var cancelled = Act(session, frame, Step(Item(frame, "set"), "迟到的确认"), _ =>
            {
                cancelledReview.SetResult(true);
                return cancelledAnswer.Task;
            });
            await Soon(cancelledReview.Task);
            session.End();
            cancelledAnswer.SetResult(true);
            await Reject(cancelled);
            Check(fixture.Command("native") == "后台文本|1|0|0" && session.Last == null, "撤销后的确认仍写入或发表结果。");
        }
        finally { KeyForeground = IntPtr.Zero; answer.TrySetResult(false); session.End(); }
    }

    static async Task Parallel(Fixture first, Fixture second)
    {
        var one = Scope(first.Native);
        var two = Scope(second.Native);
        var queued = Scope(first.Native);
        var readyOne = Gate<string>();
        var readyTwo = Gate<string>();
        var waiting = Gate<bool>();
        var releaseOne = Gate<bool>();
        var releaseTwo = Gate<bool>();
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline))
        {
            Runbook Job(Session scope, string value, Func<Review, Task<bool>> ask, Action<string> phase = null) => new Runbook
            {
                Scope = scope,
                TaskText = "输入 " + value,
                Ask = ask,
                Phase = phase ?? (_ => { }),
                Note = _ => { },
                Show = _ => { },
                Highlight = (_, __, ___) => { }
            };
            try
            {
                string oldOne = first.Command("native"), oldTwo = second.Command("native");
                var jobOne = Job(one, "甲处写入", review => { readyOne.SetResult(review.Message); return releaseOne.Task; });
                var jobTwo = Job(two, "乙处写入", review => { readyTwo.SetResult(review.Message); return releaseTwo.Task; });
                var runOne = jobOne.Start(deadline);
                var runTwo = jobTwo.Start(deadline);
                Check((await Soon(readyOne.Task)).Contains("甲处写入") && (await Soon(readyTwo.Task)).Contains("乙处写入"), "并发确认内容串窗。");
                var queuedJob = Job(queued, "取消的写入", _ => throw new Exception("同窗任务提前进入确认。"),
                    phase => { if (phase == WindowQueue.Waiting) waiting.TrySetResult(true); });
                var waitingTask = queuedJob.Start(cancel.Token);
                await Soon(waiting.Task);
                cancel.Cancel();
                await Reject(waitingTask);
                Check(first.Command("native") == oldOne && second.Command("native") == oldTwo, "确认前改变了夹具状态。");
                releaseTwo.SetResult(true);
                await Soon(runTwo);
                Check(second.Command("native") == "乙处写入|1|0|0" && first.Command("native") == oldOne && !runOne.IsCompleted,
                    "乙处完成影响甲处任务。");
                releaseOne.SetResult(true);
                await Soon(runOne);
                Check(first.Command("native") == "甲处写入|2|0|0" && jobOne.Steps == 1 && jobTwo.Steps == 1, "两处任务回执或状态有误。");
                await Soon(Job(queued, "重新分配", Approve).Start(deadline));
                Check(first.Command("native") == "重新分配|3|0|0", "完成或取消后同一窗口未重新分配。");
            }
            finally
            {
                releaseOne.TrySetResult(false);
                releaseTwo.TrySetResult(false);
                one.End();
                two.End();
                queued.End();
            }
        }
    }

    static async Task NativeObserver(Fixture fixture)
    {
        var scope = Scope(fixture.Native, InputPolicy.Foreground);
        try
        {
            var plan = Attach(scope, useWindows: true);
            var frame = await Read(scope);
            string before = fixture.Command("native");
            await Reject(Act(scope, frame, Step(Item(frame, "set"), "禁止写入"), Approve), "无法确认当前桌面");
            Check((await Soon(plan.Started.Task)).Status.Reason == ControlLeaseStop.DesktopUnavailable &&
                scope.StopWarning == null && fixture.Command("native") == before, "隔离桌面实际拒绝后出现写入或误报。");
        }
        finally { Detach(scope); }
    }

    static async Task BeforeSend(Fixture fixture)
    {
        foreach (bool manualInput in new[] { false, true })
        {
            var scope = Scope(fixture.Uia);
            try
            {
                var plan = Attach(scope);
                var frame = await Read(scope);
                var item = Item(frame, "press", SendLabel);
                Check(!item.direct, "辅助功能按钮必须使用真实 UIA 路由。");
                var pendingReview = Gate<Review>();
                var confirm = Gate<bool>();
                var action = Act(scope, frame, Step(item), review => { pendingReview.SetResult(review); return confirm.Task; });
                var shown = await Soon(pendingReview.Task);
                Check(shown.Title.Contains("前台") && shown.Warning.Contains("松开") && !plan.Started.Task.IsCompleted &&
                    fixture.Command("uia") == "|0", "批准前出现租约、写入或确认提示有误。");
                confirm.SetResult(true);
                var lease = await Soon(plan.Started.Task);
                Check(lease.Status.Phase == ControlLeasePhase.WaitingForTarget && scope.StopWarning == null, "未切换时应等待。");
                var source = plan.Observer;
                source.Switch(held: true);
                lease.Refresh();
                Check(lease.Status.Phase == ControlLeasePhase.WaitingForRelease && !action.IsCompleted, "未松开时应等待。");
                source.Release();
                lease.Refresh();
                Check(lease.Status.Phase == ControlLeasePhase.Countdown && fixture.Command("uia") == "|0", "倒计时之前出现操作。");
                if (manualInput)
                {
                    Activate(plan, lease, takeOverAtDispatch: true);
                }
                else
                {
                    source.LoseFocus();
                    lease.Refresh();
                }
                await Reject(action, "手动接管或焦点变化");
                Check(lease.Status.Reason == (manualInput ? ControlLeaseStop.UserInput : ControlLeaseStop.ForegroundLost) &&
                    scope.Last == null && scope.StopWarning == null && fixture.Command("uia") == "|0" && source.Disposed,
                    "投递前停止后仍点击、发布结果、误报已点或未释放租约。");
            }
            finally { Detach(scope); }
        }
    }

    static async Task UiaWrite(Fixture fixture)
    {
        var scope = Scope(fixture.Uia);
        try
        {
            var plan = Attach(scope);
            var frame = await Read(scope);
            var item = Item(frame, "set", UiaEditLabel);
            Check(!item.direct && item.node.Cached.ProcessId == fixture.Uia.Pid, "辅助输入控件未由夹具提供。");
            var result = Act(scope, frame, Step(item, "辅助功能写入"), Approve);
            var lease = await Soon(plan.Started.Task);
            SwitchAndActivate(plan, lease);
            var fresh = await Soon(result);
            Check(fresh == scope.Last && fresh.PreviousToken == frame.View.token && scope.StopWarning == null &&
                fixture.Command("uia") == "辅助功能写入|0" && plan.Observer.Disposed, "UIA 写入、结果或租约释放不正确。");
        }
        finally { Detach(scope); }
    }

    static async Task UiaExpansion(Fixture fixture)
    {
        var scope = Scope(fixture.Uia);
        try
        {
            var plan = Attach(scope);
            var frame = await Read(scope);
            var expand = Desktop.Parse(frame.View, "展开 " + BranchLabel);
            var result = Act(scope, frame, expand, review =>
            {
                Check(review.Title.Contains("前台") && review.Message.Contains("展开 #" + expand.id), "展开的租约确认缺少动作说明。");
                return Approve(review);
            });
            var lease = await Soon(plan.Started.Task);
            Check(lease.Status.Phase == ControlLeasePhase.WaitingForTarget && fixture.Command("tree") == "0|0",
                "租约未生效时出现了展开动作。");
            SwitchAndActivate(plan, lease);
            frame = await Soon(result);
            Check(frame == scope.Last && fixture.Command("tree") == "1|1" && plan.Observer.Disposed,
                "展开未核实或租约未释放。");

            plan = Attach(scope);
            var collapse = Desktop.Parse(frame.View, "收起 " + BranchLabel);
            result = Act(scope, frame, collapse, Approve);
            lease = await Soon(plan.Started.Task);
            plan.Observer.Switch(held: false);
            lease.Refresh();
            Activate(plan, lease, takeOverAtDispatch: true);
            await Reject(result, "手动接管");
            Check(fixture.Command("tree") == "1|1" && scope.StopWarning == null,
                "手动接管后仍投递了收起，或把未投递记成结果不明。");

            plan = Attach(scope);
            frame = await Read(scope);
            Check(fixture.Command("ignore-collapse") == "好", "无法设置夹具收起回执。");
            result = Act(scope, frame, Desktop.Parse(frame.View, "收起 " + BranchLabel), Approve);
            lease = await Soon(plan.Started.Task);
            SwitchAndActivate(plan, lease);
            await Reject(result, "操作已发出，无法核实结果");
            Check(fixture.Command("tree") == "1|2" && scope.Last == null && scope.StopWarning.Contains("收起") && plan.Observer.Disposed,
                "未核实的收起被重新投递、发布为成功或未释放租约。");
        }
        finally { Detach(scope); }
    }

    static async Task LateClick(Fixture first, Fixture second, bool revoke)
    {
        var scope = Scope(first.Uia);
        var other = Scope(second.Native, InputPolicy.Foreground);
        var background = Scope(second.Native);
        var observe = Scope(first.Uia);
        string original = first.Command("uia");
        int expectedClicks = int.Parse(original.Split('|')[1], Invariant) + 1;
        try
        {
            var plan = Attach(scope);
            var otherPlan = Attach(other);
            first.HoldNextClick();
            var frame = await Read(scope);
            var action = Act(scope, frame, Step(Item(frame, "press", SendLabel)), Approve);
            var lease = await Soon(plan.Started.Task);
            SwitchAndActivate(plan, lease);
            Check(first.Entered.WaitOne(3000), "真实 UIA Invoke 未进入夹具。");
            Check(scope.StopWarning?.Contains("点击结果未核实") == true && scope.Last == null,
                "已投递、未读回的点击缺少状态提醒。");

            if (revoke)
            {
                scope.End();
                lease.Refresh();
                Check(lease.Status.Reason == ControlLeaseStop.AuthorizationRevoked, "撤销未停止租约。");
            }
            else
            {
                plan.Observer.TakeOver();
                lease.Refresh();
                Check(lease.Status.Reason == ControlLeaseStop.UserInput, "读取结果前的手动接管未停止租约。");
            }
            Check(!action.IsCompleted && scope.Last == null && scope.StopWarning?.Contains("勿重复操作") == true,
                "暂停期间未保留在途状态、误发结果或丢失提醒。");
            if (!revoke)
            {
                var otherFrame = await Read(other);
                var otherStep = Step(Item(otherFrame, "set"), "其他窗口写入");
                await Reject(Act(other, otherFrame, otherStep, Approve), "已有其他前台任务");
                Check(await Soon(otherPlan.Started.Task) == null && second.Command("native") == "乙处写入|1|0|0",
                    "前台互斥时另一窗口发出了写入。");

                var backgroundFrame = await Read(background);
                var backgroundResult = await Soon(Act(background, backgroundFrame,
                    Step(Item(backgroundFrame, "set"), "并行后台写入"), Approve));
                Check(backgroundResult == background.Last && second.Command("native") == "并行后台写入|2|0|0" && !action.IsCompleted,
                    "甲处点击在途时乙处后台操作未独立完成。");
            }
            first.Release.Set();
            await Reject(action, revoke ? null : "操作已发出，无法核实结果");
            Check(scope.Last == null && plan.Observer.Disposed && first.Command("uia") == "辅助功能写入|" + expectedClicks,
                "迟到点击结果被发布、点击重复或租约未释放。");
            var fresh = await Read(observe);
            Check(fresh.Has("已模拟发送 " + expectedClicks), "主动重新读取未反映实际发生的点击。");

            if (!revoke)
            {
                // 上一个前台操作的读回完成后，同一登记名应可立即取得。
                otherPlan = Attach(other);
                var otherFrame = await Read(other);
                var retry = Act(other, otherFrame, Step(Item(otherFrame, "set"), "其他窗口写入"), Approve);
                var next = await Soon(otherPlan.Started.Task);
                Check(next != null, "在途点击结束后未能分配另一窗口的前台租约。");
                Check(second.Command("native") == "并行后台写入|2|0|0", "强制前台模式在完成手动切换前写入。");
                SwitchAndActivate(otherPlan, next);
                Check(await Soon(retry) == other.Last && otherPlan.Observer.Disposed &&
                    second.Command("native") == "其他窗口写入|3|0|0", "完成前台协作后未释放租约或未正确写入。");
            }
        }
        finally { first.Release.Set(); Detach(scope); Detach(other); background.End(); observe.End(); }
    }

    static async Task LoseFocusBeforePublish(Fixture fixture)
    {
        var scope = Scope(fixture.Uia);
        try
        {
            int before = int.Parse(fixture.Command("uia").Split('|')[1], Invariant);
            var plan = Attach(scope);
            scope.Progress = message =>
            {
                if (message.Contains("正在核对结果"))
                    plan.Observer.LoseFocus();
            };
            var frame = await Read(scope);
            var action = Act(scope, frame, Step(Item(frame, "press", SendLabel)), Approve);
            var lease = await Soon(plan.Started.Task);
            SwitchAndActivate(plan, lease);
            await Reject(action, "操作已发出，无法核实结果");
            Check(lease.Status.Reason == ControlLeaseStop.ForegroundLost && scope.Last == null && plan.Observer.Disposed &&
                scope.StopWarning?.Contains("点击结果未核实") == true,
                "已回读的迟到结果必须在发布前因失焦而丢弃。");
            Check((await Read(scope)).Has("已模拟发送 " + (before + 1)), "失焦后应可主动核对已投递的点击。");
        }
        finally { Detach(scope); }
    }

    static void SwitchAndActivate(LeasePlan plan, ControlLease lease)
    {
        plan.Observer.Switch(held: false);
        lease.Refresh();
        Activate(plan, lease);
    }

    static void Activate(LeasePlan plan, ControlLease lease, bool takeOverAtDispatch = false)
    {
        for (int elapsed = 0; elapsed < ControlLease.CountdownMilliseconds; elapsed += 200)
        {
            int interval = Math.Min(200, ControlLease.CountdownMilliseconds - elapsed);
            plan.Observer.Advance(interval);
            if (takeOverAtDispatch && elapsed + interval == ControlLease.CountdownMilliseconds)
                plan.Observer.TakeOverAfterNextSample();
            lease.Refresh();
        }
        Check(lease.Ready.IsCompleted && lease.Ready.Result, "本次手动切换和倒计时未进入活动状态。");
    }

    static LeasePlan Attach(Session scope, bool useWindows = false)
    {
        var plan = new LeasePlan { UseWindows = useWindows };
        Plans[scope] = plan;
        return plan;
    }

    static void Detach(Session scope)
    {
        scope.End();
        Plans.TryRemove(scope, out _);
    }

    internal static void BeginLease(Session scope, CancellationToken operation, out bool? claimed, out ControlLease lease)
    {
        Check(Plans.TryGetValue(scope, out var plan), "后台操作请求了前台租约。");
        claimed = ControlLease.TryBegin(scope.Target, scope.Token, operation, Reservation, target =>
            plan.UseWindows ? (IControlLeaseSource)new ControlLeaseWindows(target) : (plan.Observer = new Observer(target)), false, out lease);
        plan.Started.SetResult(lease);
    }

    sealed class LeasePlan
    {
        internal readonly TaskCompletionSource<ControlLease> Started = Gate<ControlLease>();
        internal Observer Observer;
        internal bool UseWindows;
    }

    sealed class Observer : IControlLeaseSource
    {
        readonly ControlLeaseWindows windows;
        readonly object sync = new object();
        ulong time = 1000;
        uint lastInput = 900;
        bool held;
        int samplesUntilTakeover = -1;
        ControlLeaseWindow window = ControlLeaseWindow.OtherWindow;
        internal volatile bool Disposed;

        internal Observer(Target target)
        {
            windows = new ControlLeaseWindows(target);
        }
        internal void Switch(bool held)
        {
            lock (sync)
            {
                time += 100;
                lastInput = (uint)time;
                window = ControlLeaseWindow.TargetActive;
                this.held = held;
            }
        }
        internal void Release()
        {
            lock (sync)
            {
                time += 20;
                lastInput = (uint)time;
                held = false;
            }
        }
        internal void Advance(int milliseconds)
        {
            lock (sync)
                time += (uint)milliseconds;
        }
        internal void LoseFocus()
        {
            lock (sync)
            {
                time += 20;
                window = ControlLeaseWindow.OtherWindow;
            }
        }
        internal void TakeOver()
        {
            lock (sync)
            {
                time += 20;
                lastInput = (uint)time;
            }
        }
        internal void TakeOverAfterNextSample()
        {
            lock (sync)
                samplesUntilTakeover = 1;
        }

        public ControlLeaseObservation Read()
        {
            lock (sync)
            {
                // 时间、用户活动和前台归属来自夹具，进程与 HWND 由正式观察器核验。
                if (!windows.IsTargetAvailable())
                    return new ControlLeaseObservation(time, ControlLeaseWindow.TargetUnavailable);
                if (samplesUntilTakeover >= 0 && samplesUntilTakeover-- == 0)
                {
                    time++;
                    lastInput = (uint)time;
                }
                return new ControlLeaseObservation(time, window, lastInput, held);
            }
        }
        public void Dispose()
        {
            windows.Dispose();
            Disposed = true;
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly EventWaitHandle Entered, Release;
        internal readonly Target Native, Uia;

        internal Fixture()
        {
            string id = Guid.NewGuid().ToString("N");
            Entered = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, "进入"));
            Release = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, "放行"));
            try
            {
                child = Process.Start(new ProcessStartInfo(typeof(AutoFlowChecks).Assembly.Location, "--fixture " + id)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                });
                string[] handles = Line().Split('|');
                Check(handles.Length == 2, "夹具窗口启动回执无效。");
                Native = TargetFrom(handles[0], "后台练习");
                Uia = TargetFrom(handles[1], "辅助功能练习");
            }
            catch { Dispose(); throw; }
        }

        Target TargetFrom(string handle, string name)
        {
            var target = new Target
            {
                H = new IntPtr(long.Parse(handle, Invariant)),
                Pid = child.Id,
                Start = global::Native.Start(child.Id),
                Title = name,
                Exe = "AutoFlowChecks"
            };
            target.Check();
            return target;
        }

        string Line()
        {
            var line = child.StandardOutput.ReadLineAsync();
            Check(line.Wait(6000) && line.Result != null, "夹具未及时回复。");
            return line.Result;
        }

        internal string Command(string command)
        {
            child.StandardInput.WriteLine(command);
            return Line();
        }

        internal void HoldNextClick()
        {
            Entered.Reset();
            Release.Reset();
            Check(Command("hold") == "好", "无法阻塞夹具点击回执。");
        }

        public void Dispose()
        {
            Release.Set();
            try
            {
                if (child == null)
                    return;
                using (child)
                {
                    child.StandardInput.Close();
                    if (!child.WaitForExit(2000))
                    {
                        child.Kill();
                        child.WaitForExit(2000);
                    }
                }
            }
            finally { Entered.Dispose(); Release.Dispose(); }
        }
    }

    sealed class NativeWindow : Forms.Form
    {
        internal int Activations;
        protected override bool ShowWithoutActivation => true;
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 6 && (message.WParam.ToInt64() & 0xffff) != 0)
                Activations++;
            base.WndProc(ref message);
        }
    }

    sealed class EditReceipt : Forms.NativeWindow
    {
        internal int Writes, KeyOrFocus;
        internal EditReceipt(IntPtr edit)
        {
            AssignHandle(edit);
        }
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0xC)
                Writes++;
            if (message.Msg == 7 || (message.Msg >= 0x100 && message.Msg <= 0x109) ||
                (message.Msg >= 0x200 && message.Msg <= 0x20E))
                KeyOrFocus++;
            base.WndProc(ref message);
        }
    }

    sealed class SendButton : Button
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new SendPeer(this);

        sealed class SendPeer : ButtonAutomationPeer, IInvokeProvider
        {
            internal SendPeer(SendButton owner) : base(owner) { }
            void IInvokeProvider.Invoke() => ((SendButton)Owner).OnClick();
        }
    }

    sealed class BranchItem : TreeViewItem
    {
        internal int Calls;
        internal bool IgnoreCollapse;
        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        sealed class Peer : TreeViewItemAutomationPeer, IExpandCollapseProvider
        {
            readonly BranchItem branch;
            internal Peer(BranchItem branch) : base(branch) { this.branch = branch; }
            public override object GetPattern(PatternInterface pattern) => pattern == PatternInterface.ExpandCollapse ? this : base.GetPattern(pattern);
            ExpandCollapseState IExpandCollapseProvider.ExpandCollapseState =>
                branch.IsExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
            void IExpandCollapseProvider.Expand()
            {
                branch.Calls++;
                branch.IsExpanded = true;
            }
            void IExpandCollapseProvider.Collapse()
            {
                branch.Calls++;
                if (!branch.IgnoreCollapse)
                    branch.IsExpanded = false;
                branch.IgnoreCollapse = false;
            }
        }
    }

    static void ServeFixture(string id)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using (var entered = EventWaitHandle.OpenExisting(EventName(id, "进入")))
        using (var release = EventWaitHandle.OpenExisting(EventName(id, "放行")))
        using (var native = new NativeWindow { Text = "后台练习", Width = 310, Height = 170 })
        using (var uia = new HwndSource(new HwndSourceParameters("辅助功能练习", 360, 210)
        {
            WindowStyle = unchecked((int)0x80C80000),
            ExtendedWindowStyle = 0x08000080
        }))
        {
            var label = new Forms.Label { Text = EditLabel, Left = 14, Top = 18 };
            native.Controls.Add(label);
            var edit = CreateWindowEx(0, "Edit", InitialText, 0x50810000, 14, 48, 240, 27,
                native.Handle, new IntPtr(101), IntPtr.Zero, IntPtr.Zero);
            Check(edit != IntPtr.Zero, "创建原生输入夹具失败。");
            var receipt = new EditReceipt(edit);
            var input = new TextBox();
            AutomationProperties.SetName(input, UiaEditLabel);
            var send = new SendButton { Content = SendLabel };
            // Keep the lease success fixture selected. CompatibilityChecks covers selection side effects.
            var branch = new BranchItem { Header = BranchLabel, IsSelected = true };
            branch.Items.Add(new TreeViewItem { Header = "练习子节点" });
            var tree = new TreeView { Height = 66 };
            tree.Items.Add(branch);
            var status = new TextBlock { Text = "尚未模拟发送" };
            int clicks = 0;
            bool hold = false;
            send.Click += (_, __) =>
            {
                if (hold)
                {
                    hold = false;
                    entered.Set();
                    Check(release.WaitOne(8000), "夹具未收到点击放行信号。");
                }
                status.Text = "已模拟发送 " + (++clicks);
            };
            // HwndSource constructor sizes are device pixels. Let WPF fit the tree and its
            // non-client chrome at the current monitor DPI so UIA sees the entire row.
            uia.SizeToContent = SizeToContent.WidthAndHeight;
            var panel = new StackPanel { Margin = new Thickness(18), Width = 320, MinHeight = 156 };
            panel.Children.Add(input);
            panel.Children.Add(send);
            panel.Children.Add(status);
            panel.Children.Add(tree);
            uia.RootVisual = panel;
            native.Show();
            global::Native.ShowWindow(uia.Handle, 4);
            var dispatcher = uia.Dispatcher;
            dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                Console.WriteLine(native.Handle.ToInt64() + "|" + uia.Handle.ToInt64());
                _ = Task.Run(() =>
                {
                    try
                    {
                        string line;
                        while ((line = Console.ReadLine()) != null)
                        {
                            string command = line;
                            Console.WriteLine(dispatcher.Invoke(() =>
                            {
                                switch (command)
                                {
                                    case "native":
                                        var text = new StringBuilder(128);
                                        GetWindowText(edit, text, text.Capacity);
                                        return text + "|" + receipt.Writes + "|" + native.Activations + "|" + receipt.KeyOrFocus;
                                    case "selection":
                                        GetSelection(edit, 0xB0, out int start, out int end);
                                        return start + "|" + end;
                                    case "uia":
                                        return input.Text + "|" + clicks;
                                    case "tree":
                                        return (branch.IsExpanded ? "1" : "0") + "|" + branch.Calls;
                                    case "ignore-collapse":
                                        branch.IgnoreCollapse = true;
                                        return "好";
                                    case "hold":
                                        hold = true;
                                        return "好";
                                    default:
                                        throw new InvalidOperationException("未知夹具指令。");
                                }
                            }, DispatcherPriority.ApplicationIdle));
                        }
                    }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                });
            }));
            try
            {
                Dispatcher.Run();
            }
            finally { receipt.ReleaseHandle(); }
        }
    }

    static string EventName(string id, string kind) => @"Local\RCEasyControl.AutoFlow." + id + "." + kind;
    static void Check(bool condition, string error)
    {
        if (!condition)
            throw new InvalidOperationException(error);
    }

    static void RequirePrivateDesktop()
    {
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Check(GetDesktopName(desktop, 2, name, (uint)(name.Capacity * sizeof(char)), out _) &&
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _) &&
            GetDesktopFlag(desktop, 6, out int receivesInput, sizeof(int), out _) && receivesInput == 0,
            "必须由 PrivateRun 在不接收输入的隔离桌面上启动。");
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")] static extern bool GetDesktopFlag(IntPtr desktop, uint index, out int flag, uint size, out uint needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)] static extern bool GetDesktopName(IntPtr desktop, uint index, StringBuilder name, uint size, out uint needed);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(int extended, string cls, string text, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr id, IntPtr instance, IntPtr args);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32", EntryPoint = "SendMessageW")] static extern IntPtr GetSelection(IntPtr edit, int message, out int start, out int end);
}
