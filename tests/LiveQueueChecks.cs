using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

static class LiveQueueChecks
{
    static readonly CancellationToken None = CancellationToken.None;

    static int Main()
    {
        try
        {
            var checks = Run();
            if (Task.WhenAny(checks, Task.Delay(15000)).GetAwaiter().GetResult() != checks)
                throw new TimeoutException("离线队列测试超时。");
            checks.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static async Task Run()
    {
        await QueueOrder();
        Console.WriteLine("PASS FIFO and status callback cleanup");
        await LiveHandoff();
        Console.WriteLine("PASS same-HWND exclusion, independent HWND and read-back");
        await Invalidated();
        Console.WriteLine("PASS invalidated frame, changed control and aged queued proposal");
        await ExpiredAfterApproval();
        Console.WriteLine("PASS expiry between approval and dispatch");
        await CancelAndClose();
        Console.WriteLine("PASS queued cancellation, close and late approval");
    }

    static async Task ExpiredAfterApproval()
    {
        using var fixture = new Fixture(78);
        fixture.Window.Age = RealtimeLink.ObservationLifetime - TimeSpan.FromSeconds(2);
        fixture.Window.BeforeDispatch = Signal();
        await fixture.Suggest();
        var review = fixture.Live.ReviewAsync(_ => Task.FromResult(true), None);
        try
        {
            await fixture.Window.Approved.Task;
            var successor = WindowQueue.Enter(fixture.Window.Target, null, None);
            await fixture.Window.DispatchCancelled.Task;
            Require(!successor.IsCompleted, "窗口操作退出前提前释放了占用");
            fixture.Window.BeforeDispatch.TrySetResult(true);
            await Reject<OperationCanceledException>(review);
            using var lease = await successor;
            Require(!fixture.Window.Dispatched.Task.IsCompleted, "确认后的过期指令仍被投递");
        }
        finally { fixture.Window.BeforeDispatch.TrySetResult(true); }
    }

    static async Task QueueOrder()
    {
        var handle = new IntPtr(71);
        using var owner = await WindowQueue.Enter(handle, null, None);
        var reporting = Signal();
        var releaseReport = Signal();
        var first = Task.Run(() => WindowQueue.Enter(handle, _ =>
        {
            reporting.TrySetResult(true);
            releaseReport.Task.GetAwaiter().GetResult();
            throw new InvalidOperationException("模拟状态回调失败");
        }, None));
        try
        {
            await reporting.Task;
            var second = WindowQueue.Enter(handle, null, None);
            owner.Dispose();
            Require(await Task.WhenAny(second, Task.Delay(60)) != second,
                "稍晚提交的任务越过了正在报告状态的任务");
            releaseReport.TrySetResult(true);
            await Reject<InvalidOperationException>(first);
            using var next = await second;
        }
        finally { releaseReport.TrySetResult(true); }
    }

    static async Task LiveHandoff()
    {
        using var same = new Fixture(72);
        using var other = new Fixture(73);
        // The Target overload is the entry point used by Runbook.
        using var owner = await WindowQueue.Enter(new Target { H = same.Window.Target.H }, null, None);
        await same.Suggest();
        await other.Suggest();
        var approved = Signal();
        var prompted = Signal();
        same.Window.ReadBack = Signal();
        var review = same.Live.ReviewAsync(_ =>
        {
            prompted.TrySetResult(true);
            return approved.Task;
        }, None);
        await Queued(same.Live);
        var next = WindowQueue.Enter(same.Window.Target, null, None);
        try
        {
            Require(same.Window.Acts == 0 && !prompted.Task.IsCompleted, "实时操作抢占了当前所有者");
            Require(await other.Live.ReviewAsync(_ => Task.FromResult(true), None), "不同 HWND 被阻塞");
            owner.Dispose();
            await prompted.Task;
            Require(same.Window.Rechecks == 1 && !next.IsCompleted, "确认期间没有持有队列");
            approved.TrySetResult(true);
            await same.Window.Dispatched.Task;
            Require(!next.IsCompleted, "读回结束前交给了下一个任务");
            same.Window.ReadBack.TrySetResult(true);
            Require(await review && same.Window.Acts == 1, "重新核对后的有效建议没有恰好执行一次");
            using var lease = await next;
        }
        finally
        {
            approved.TrySetResult(false);
            same.Window.ReadBack.TrySetResult(true);
        }
    }

    static async Task Invalidated()
    {
        using var replaced = new Fixture(74);
        using (var owner = await WindowQueue.Enter(replaced.Window.Target, null, None))
        {
            await replaced.Suggest();
            var review = replaced.Live.ReviewAsync(UnexpectedPrompt, None);
            await Queued(replaced.Live);
            await replaced.Window.Observe(false, None);
            owner.Dispose();
            await Reject<InvalidOperationException>(review);
            Require(replaced.Window.Acts == 0 && replaced.Window.Rechecks == 0, "替换后的旧帧进入了复核");
        }
        using var changed = new Fixture(75);
        using (var owner = await WindowQueue.Enter(changed.Window.Target, null, None))
        {
            await changed.Suggest();
            var review = changed.Live.ReviewAsync(UnexpectedPrompt, None);
            await Queued(changed.Live);
            changed.Window.Label = "新内容";
            owner.Dispose();
            await Reject<InvalidOperationException>(review);
            Require(changed.Window.Rechecks == 1 && changed.Window.Acts == 0, "窗口内容变化后仍准备投递");
        }
        using var expired = new Fixture(76);
        using (await WindowQueue.Enter(expired.Window.Target, null, None))
        {
            expired.Window.Age = RealtimeLink.ObservationLifetime - TimeSpan.FromSeconds(2);
            await expired.Suggest();
            var review = expired.Live.ReviewAsync(UnexpectedPrompt, None);
            await Queued(expired.Live);
            await Reject<OperationCanceledException>(review);
        }
        using var free = await WindowQueue.Enter(expired.Window.Target, null, None);
        Require(expired.Window.Acts == 0 && expired.Window.Rechecks == 0, "过期建议在队列释放后继续处理");
    }

    static async Task CancelAndClose()
    {
        using var fixture = new Fixture(77);
        using (var owner = await WindowQueue.Enter(fixture.Window.Target, null, None))
        {
            await fixture.Suggest();
            using var caller = new CancellationTokenSource();
            var cancelled = fixture.Live.ReviewAsync(UnexpectedPrompt, caller.Token);
            await Queued(fixture.Live);
            caller.Cancel();
            await Reject<OperationCanceledException>(cancelled);

            await fixture.Suggest();
            var stopped = fixture.Live.ReviewAsync(UnexpectedPrompt, None);
            await Queued(fixture.Live);
            fixture.Live.Cancel();
            await Reject<OperationCanceledException>(stopped);
            Require(fixture.Window.Acts == 0, "取消后的排队动作被调用");
        }

        await fixture.Suggest();
        var prompted = Signal();
        var dismissed = Signal();
        var late = Signal();
        var pending = fixture.Live.ReviewAsync((_, token) =>
        {
            token.Register(() => dismissed.TrySetResult(true));
            prompted.TrySetResult(true);
            return late.Task;
        }, None);
        await prompted.Task;
        var successor = WindowQueue.Enter(fixture.Window.Target.H, null, None);
        fixture.Close();
        await Reject<OperationCanceledException>(pending);
        await dismissed.Task;
        await fixture.Live.Completion;
        using var next = await successor;
        late.TrySetResult(true);
        Require(!fixture.Window.Dispatched.Task.IsCompleted, "关闭后晚到的确认触发了投递");

        using var queued = new Fixture(77);
        await queued.Suggest();
        var waiting = queued.Live.ReviewAsync(UnexpectedPrompt, None);
        await Queued(queued.Live);
        queued.Close();
        await Reject<OperationCanceledException>(waiting);
        await queued.Live.Completion;
        next.Dispose();
        using var final = await WindowQueue.Enter(queued.Window.Target, null, None);
        Require(queued.Window.Acts == 0, "关闭后队列仍调用了窗口操作");
    }

    static async Task Queued(LiveSession live)
    {
        var clock = Stopwatch.StartNew();
        while (!live.Read().Notice.Contains("等待此窗口"))
        {
            if (clock.ElapsedMilliseconds >= 1200)
                throw new TimeoutException("未看到实时操作进入窗口队列。");
            await Task.Delay(10);
        }
    }

    static Task<bool> UnexpectedPrompt(Review review) =>
        throw new Exception("失效的建议触发了确认。");

    static async Task Reject<T>(Task task) where T : Exception
    {
        try { await task; }
        catch (T) { return; }
        throw new Exception("预期异常 " + typeof(T).Name);
    }

    static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    sealed class Fixture : IDisposable
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        readonly TaskCompletionSource<bool> disconnected = Signal();
        readonly CancellationTokenSource linkStop = new CancellationTokenSource();
        readonly object linkGate = new object();
        readonly RealtimeLink link;
        internal readonly MockWindow Window;
        internal readonly LiveSession Live;

        internal Fixture(int handle)
        {
            Window = new MockWindow(handle);
            // Suppress only the transport constructor. The real link still owns the
            // observation and expiry checks, and the real LiveSession runs its worker.
            link = (RealtimeLink)FormatterServices.GetUninitializedObject(typeof(RealtimeLink));
            Put("gate", linkGate);
            Put("clock", Stopwatch.StartNew());
            Put("lifetime", linkStop);
            Put("changed", Signal());
            Put("observations", new HashSet<string>(StringComparer.Ordinal));
            Put("cancelEvents", new HashSet<string>(StringComparer.Ordinal));
            Put("tokenBudget", 4096);
            Put("key", "");
            Put("text", "");
            Put("notice", "");
            Put("<Completion>k__BackingField", disconnected.Task);
            var constructor = typeof(LiveSession).GetConstructors(Fields)[0];
            Live = (LiveSession)constructor.Invoke(new object[]
            {
                Window, link, Window.Target, Window.Target.H, Window.Target.Pid, Window.Target.Start,
                false, null, TimeSpan.FromSeconds(30), false
            });
        }

        void Put(string name, object value) => typeof(RealtimeLink).GetField(name, Fields).SetValue(link, value);

        internal async Task Suggest()
        {
            var turn = await Live.SendAsync("点击样例按钮", None);
            lock (linkGate)
            {
                Put("proposal", new RealtimeLink.Suggestion(turn, Window.Last.View.token, "press", 1, ""));
                Put("phase", RealtimeLink.Phase.Completed);
            }
            Require(Live.Read().CanReview, "模拟建议不可核对");
        }

        internal void Close()
        {
            Live.Dispose();
            disconnected.TrySetResult(true);
        }

        public void Dispose()
        {
            Close();
            if (!Live.Completion.Wait(1500))
                throw new TimeoutException("实时会话没有完成退出。");
            linkStop.Dispose();
        }
    }

    sealed class MockWindow : LiveSession.IWindow, LiveSession.ICalloutWindow
    {
        volatile Frame last;
        public Target Target { get; }
        public bool Strict => true;
        public bool Picture => false;
        public CancellationToken Token => None;
        public Frame Last => last;
        public string StopWarning => null;
        public bool IsValid() => true;
        internal volatile string Label = "样例按钮";
        internal TimeSpan Age;
        internal int Acts, Rechecks;
        internal readonly TaskCompletionSource<bool> Dispatched = Signal();
        internal readonly TaskCompletionSource<bool> Approved = Signal();
        internal readonly TaskCompletionSource<bool> DispatchCancelled = Signal();
        internal TaskCompletionSource<bool> BeforeDispatch, ReadBack;

        internal MockWindow(int handle) =>
            Target = new Target { H = new IntPtr(handle), Pid = 1, Start = 1 };

        Frame FrameFor(TimeSpan age)
        {
            var view = new View { target = Target, created = DateTime.UtcNow - age };
            view.items.Add(new Item
            {
                id = 1, kind = "Button", name = Label, nativeName = Label, op = "press",
                rid = "mock_button", hwnd = Target.H, direct = true, bounds = new Rect(0, 0, 40, 20)
            });
            return new Frame { View = view };
        }

        public Task<Frame> Observe(bool picture, CancellationToken ct)
        {
            Require(!picture, "测试禁止获取画面");
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(last = FrameFor(Age));
        }

        public Task<Frame> ReadGuideControls(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Rechecks);
            return Task.FromResult(FrameFor(TimeSpan.Zero));
        }

        public async Task<Frame> Act(Frame expected, Step step, Func<Review, Task<bool>> ask, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Require(expected == last, "操作替换了原建议的帧");
            Interlocked.Increment(ref Acts);
            last = null;
            if (!await ask(new Review()))
                throw new OperationCanceledException();
            Approved.TrySetResult(true);
            if (BeforeDispatch != null)
            {
                using (ct.Register(() => DispatchCancelled.TrySetResult(true)))
                    await BeforeDispatch.Task;
            }
            ct.ThrowIfCancellationRequested();
            Dispatched.TrySetResult(true);
            if (ReadBack != null)
                await ReadBack.Task;
            return await Observe(false, ct);
        }
    }
}
