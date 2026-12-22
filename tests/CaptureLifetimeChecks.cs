using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

// 通过 PrivateRun.exe 启动，只使用隔离桌面上的两个自建窗口和内存像素。
static class CaptureLifetimeChecks
{
    const int Deadline = 6000;
    const int Abort = unchecked((int)0x80004004);
    static readonly CancellationToken None = CancellationToken.None;
    static int assertions;

    [MTAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var desktop = new StringBuilder(160);
            Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop, desktop.Capacity * 2, out _) &&
                desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal), "请通过 PrivateRun 启动。");
            Check(!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RCEasyControl.Capture.dll")) &&
                !File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RCEasyControl.Graphics.dll")), "离线测试目录不能有原生采集库。");
            using var fixture = new Fixture();
            QueuedClose(fixture.First.H, fixture.Second.H);
            CommittedClose(fixture.First.H, fixture.Second.H);
            using var backend = new Backend();
            GraphicsBridge.InstallLifetimeFixture(backend.Read, backend.Watch, backend.Close);
            Check(GraphicsBridge.CanWatch && GraphicsBridge.CanVisit, "自建采集后端已就绪。");
            Native.RequireVisibleFrame(fixture.First.H);
            Native.RequireVisibleFrame(fixture.Second.H);
            WatchHandoff(fixture, backend);
            LateRead(fixture.First, backend, (scope, token) => scope.End(), "撤回");
            LateRead(fixture.First, backend, (scope, token) => scope.Invalidate(), "作废旧操作");
            LateRead(fixture.First, backend, (scope, token) => token.Cancel(), "外部取消");
            RevocationBeforeCallbacks(fixture.First);
            Until(() => Entries(GraphicsBridge.Lifetime) == 0, "所有窗口的授权、调用和清理记录均已退出。");
            Check(backend.Interrupted == 0, "没有关闭仍在原生调用中的窗口。");
            Console.WriteLine("采集生命周期通过 {0} 项断言。", assertions);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void QueuedClose(IntPtr first, IntPtr second)
    {
        var queue = new ConcurrentQueue<Action>();
        var closed = new ConcurrentQueue<IntPtr>();
        var lifetime = new CaptureLifetime(closed.Enqueue, queue.Enqueue);
        var oldGrant = lifetime.Retain(first);
        var read = lifetime.Enter(first, None, out _);
        oldGrant.Dispose();
        Check(queue.IsEmpty, "旧授权结束后，未返回的读取继续保留窗口。");
        using (lifetime.Enter(second, None, out _))
        {
        }
        RunClose(queue);
        Check(closed.SequenceEqual(new[] { second }), "另一窗口能够单独清理。");
        read.Dispose();

        using var replacement = lifetime.Retain(first);
        using var watch = lifetime.Enter(first, None, out bool waited, 1000);
        Check(watch != null && !waited, "新观察直接进入，未与队列中的旧关闭互等。");
        RunClose(queue);
        Check(closed.Count == 1, "旧关闭执行时发现新使用者，跳过原生关闭。");
        oldGrant.Dispose();
        read.Dispose();
        replacement.Dispose();
        Check(queue.IsEmpty, "释放新授权时，未返回的观察仍保留窗口。");
        watch.Dispose();
        RunClose(queue);
        Check(closed.SequenceEqual(new[] { second, first }) && queue.IsEmpty && Entries(lifetime) == 0,
            "重复释放幂等，每个闲置窗口只清理一次。");
        using (lifetime.Retain(first))
        {
        }
        Check(queue.IsEmpty && Entries(lifetime) == 0, "未采集的授权没有原生清理工作。");
        Console.WriteLine("通过新授权抢在异步关闭之前、重复结束和两窗口清理。");
    }

    static void CommittedClose(IntPtr first, IntPtr second)
    {
        var queue = new ConcurrentQueue<Action>();
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var lifetime = new CaptureLifetime(handle =>
        {
            if (handle != first)
                return;
            entered.Set();
            Wait(finish, "释放已开始的关闭");
            throw new InvalidOperationException("自建关闭故障");
        }, queue.Enqueue);
        using (lifetime.Enter(first, None, out _))
        {
        }
        var closing = Task.Run(() => RunClose(queue));
        try
        {
            Wait(entered, "关闭已进入原生边界");
            using var newGrant = lifetime.Retain(first);
            using var cancel = new CancellationTokenSource();
            bool waited = false;
            var waiting = Task.Run(() => lifetime.Enter(first, cancel.Token, out waited), cancel.Token);
            Until(() => Volatile.Read(ref waited), "同窗口的新读取到达等待");
            using (lifetime.Enter(second, None, out var otherWait))
                Check(!otherWait, "另一窗口无需等待关闭。");
            RunClose(queue);
            cancel.Cancel();
            Cancelled(waiting, "取消同窗口的等待");
            finish.Set();
            Reject<InvalidOperationException>(closing, "自建关闭故障");
            using var recovered = lifetime.Enter(first, None, out bool recoveredWait);
            Check(!recoveredWait, "关闭失败后下一次读取可进入。");
        }
        finally { finish.Set(); }
        Reject<InvalidOperationException>(Task.Run(() => RunClose(queue)), "自建关闭故障");
        Check(queue.IsEmpty && Entries(lifetime) == 0, "取消和关闭异常后计数归零。");
        Console.WriteLine("通过关闭已经开始后的隔离、可取消等待和异常恢复。");
    }

    static Session Grant(Target t) => new Session(new Target
    {
        H = t.H,
        Pid = t.Pid,
        Start = t.Start,
        Title = t.Title,
        Exe = t.Exe
    }, true, true, false, false);

    static void WatchHandoff(Fixture fixture, Backend backend)
    {
        var old = Grant(fixture.First);
        var next = Grant(fixture.First);
        var shortRead = Grant(fixture.First);
        var other = Grant(fixture.Second);
        using var oldEntered = new ManualResetEventSlim();
        using var oldReturn = new ManualResetEventSlim();
        using var newEntered = new ManualResetEventSlim();
        using var newReturn = new ManualResetEventSlim();
        int oldPublished = 0, newPublished = 0;
        int firstClose = backend.Closed(fixture.First.H);
        int secondClose = backend.Closed(fixture.Second.H);
        backend.Observe[fixture.First.H] = (cancel, emit) =>
        {
            Check(emit() == 0, "旧流先正常输出一帧。");
            oldEntered.Set();
            Wait(oldReturn, "旧流从原生调用返回");
            Check(WaitForSingleObject(cancel, 0) == 0 && emit() == Abort, "旧流撤回后拒绝迟到回调。");
            return Abort;
        };
        try
        {
            var oldStream = old.Stream(1440, 33, 30000, frame =>
            {
                Check(frame.View.token == null, "预览没有操作令牌。");
                oldPublished++;
                return true;
            }, None);
            Wait(oldEntered, "旧流首次输出");
            Check(Complete(shortRead.Read(true, false, None)).View.image != null, "旧观察有效期间独立授权可以读取。");
            shortRead.End();
            Check(old.Active && backend.Closed(fixture.First.H) == firstClose, "结束同窗口的短读取授权不关闭仍有效的旧观察。");
            Reject<CaptureUnavailable>(next.Stream(1440, 33, 30000, _ => false, None), "已有任务");
            old.End();

            backend.Observe[fixture.Second.H] = (_, emit) => emit();
            Complete(other.Stream(1440, 33, 30000, _ => false, None));
            other.End();
            Until(() => backend.Closed(fixture.Second.H) == secondClose + 1, "旧流退出前另一窗口完成关闭");
            var fresh = Complete(next.Read(true, false, None));
            Check(next.Active && next.Match(fresh.View.token) == fresh && fresh.View.image.PixelWidth == 2,
                "旧流未返回时新授权仍能读取并取得自己的操作令牌。");
            Check(backend.Closed(fixture.First.H) == firstClose, "旧授权结束时没有关闭同一窗口。");

            // 直接在同一个生产协调器上确认进入等待的时序，无需按延时猜测线程是否已运行。
            using var stopWaiting = new CancellationTokenSource();
            bool waiting = false;
            var abandoned = Task.Run(() => GraphicsBridge.Lifetime.Enter(fixture.First.H, stopWaiting.Token, out waiting, 30000), stopWaiting.Token);
            Until(() => Volatile.Read(ref waiting), "新观察真实到达旧流等待点");
            stopWaiting.Cancel();
            Cancelled(abandoned, "等待旧流返回期间取消");
            using (var expired = GraphicsBridge.Lifetime.Enter(fixture.First.H, None, out bool expiredWait, 1))
                Check(expired == null && expiredWait, "等待旧流返回耗尽本次观察时限。");

            backend.Observe[fixture.First.H] = (_, emit) =>
            {
                newEntered.Set();
                Wait(newReturn, "新流从原生调用返回");
                return emit();
            };
            var nextStream = next.Stream(1440, 33, 30000, frame =>
            {
                Check(frame.View.token == null, "新流的预览没有操作令牌。");
                newPublished++;
                return false;
            }, None);
            oldReturn.Set();
            Cancelled(oldStream, "已撤回的旧流");
            Wait(newEntered, "旧流返回后新流接续");
            old.End();
            Check(backend.Closed(fixture.First.H) == firstClose && next.Active, "重复结束旧授权对新流无影响。");
            newReturn.Set();
            Complete(nextStream);
            Check(oldPublished == 1 && newPublished == 1 && old.Last == null,
                "旧流迟到帧丢弃，新流成功发布一帧。");
            next.End();
            Until(() => backend.Closed(fixture.First.H) == firstClose + 1, "最后一个同窗口授权结束后清理");
        }
        finally
        {
            oldReturn.Set();
            newReturn.Set();
            old.End();
            next.End();
            shortRead.End();
            other.End();
        }
        Console.WriteLine("通过同一 HWND 的并发授权、实时观察交接、晚到帧拒绝与跨窗口观察。");
    }

    static void LateRead(Target target, Backend backend, Action<Session, CancellationTokenSource> cancel, string label)
    {
        var scope = Grant(target);
        int closed = backend.Closed(target.H);
        using var token = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        try
        {
            var initial = Complete(scope.Read(true, false, None));
            backend.BeforeRead = () =>
            {
                entered.Set();
                Wait(finish, "延迟返回的自建画面");
            };
            var late = scope.Read(true, false, token.Token);
            Wait(entered, "截图到达原生边界");
            cancel(scope, token);
            Check(scope.Last == null && backend.Closed(target.H) == closed, label + "立即作废观察，同时保留正在返回的原生调用。");
            finish.Set();
            Cancelled(late, label + "之后的迟到读取");
            Check(scope.Last == null, label + "后没有发布迟到读取。");
            try
            {
                scope.Match(initial.View.token);
                throw new InvalidOperationException("旧令牌仍可用。");
            }
            catch (Exception ex) when (ex.Message.Contains("观察已失效")) { }
            backend.BeforeRead = null;
            if (scope.Active)
                Check(Complete(scope.Read(true, false, None)) == scope.Last, label + "之后可以在仍有效的授权内重新读取。");
            scope.End();
            Until(() => backend.Closed(target.H) == closed + 1, label + "之后平衡清理");
        }
        finally
        {
            finish.Set();
            backend.BeforeRead = null;
            scope.End();
        }
        Console.WriteLine("通过{0}及迟到读取拒绝。", label);
    }

    static void RevocationBeforeCallbacks(Target target)
    {
        var scope = Grant(target);
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var releasePublication = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = scope.PublishLifetimeFixture(releasePublication.Task);
        // 最后注册的回调先执行，暂缓把取消信号传给已存在的 Operation。
        using var blockCancellation = scope.Token.Register(() =>
        {
            entered.Set();
            Wait(finish, "撤回通知的夹具回调继续执行");
        });
        var ending = Task.Run(() => scope.End());
        try
        {
            Wait(entered, "撤回进入取消回调");
            Check(!scope.Active && scope.Last == null, "取消回调尚未结束时授权已失效。");
            releasePublication.SetResult(true);
            Cancelled(publishing, "撤回与发布交错时拒绝旧帧");
            Check(scope.Last == null, "撤回后旧帧无法重新填入观察。");
        }
        finally
        {
            releasePublication.TrySetResult(true);
            finish.Set();
            Complete(ending);
        }
        Console.WriteLine("通过撤回通知尚未传递到旧操作时的迟到发布。");
    }

    internal sealed class Fixture : IDisposable
    {
        sealed class Root : Forms.Form
        {
            protected override bool ShowWithoutActivation => true;
        }

        readonly Thread thread;
        readonly TaskCompletionSource<Target[]> ready = new TaskCompletionSource<Target[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Root first, second;
        internal readonly Target First, Second;
        readonly bool bottom;
        [DllImport("user32")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

        internal Fixture(bool showAtBottom = false)
        {
            bottom = showAtBottom;
            thread = new Thread(Run) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var pair = Complete(ready.Task);
            First = pair[0];
            Second = pair[1];
        }

        void Run()
        {
            try
            {
                using var a = Open("甲", 18);
                using var b = Open("乙", 258);
                first = a;
                second = b;
                a.BeginInvoke((Action)(() => ready.SetResult(new[] { Identity(a), Identity(b) })));
                Forms.Application.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
        }

        Root Open(string label, int x)
        {
            var form = new Root
            {
                Text = "生命周期夹具 " + label,
                ShowInTaskbar = false,
                StartPosition = Forms.FormStartPosition.Manual,
                Bounds = new Rectangle(x, 26, 220, 96)
            };
            form.Controls.Add(new Forms.Label { Text = label, AutoSize = true, Location = new Point(12, 15) });
            form.Show();
            if (bottom)
                Check(SetWindowPos(form.Handle, new IntPtr(1), 0, 0, 0, 0, 0x13), "自建窗置底且不激活。");
            return form;
        }

        static Target Identity(Root root)
        {
            using var process = Process.GetCurrentProcess();
            return new Target { H = root.Handle, Pid = process.Id, Start = Native.Start(process.Id), Title = root.Text, Exe = "夹具" };
        }

        internal void CloseFirst()
        {
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            second.BeginInvoke((Action)(() => { first.Close(); closed.SetResult(true); }));
            Complete(closed.Task);
        }

        public void Dispose()
        {
            if (thread.IsAlive)
                second.BeginInvoke((Action)Forms.Application.ExitThread);
            Check(thread.Join(Deadline), "夹具线程和窗口已退出。");
        }
    }

    sealed class Backend : IDisposable
    {
        readonly ConcurrentDictionary<IntPtr, int> active = new ConcurrentDictionary<IntPtr, int>();
        readonly ConcurrentDictionary<IntPtr, int> closed = new ConcurrentDictionary<IntPtr, int>();
        internal readonly ConcurrentDictionary<IntPtr, Func<IntPtr, Func<int>, int>> Observe =
            new ConcurrentDictionary<IntPtr, Func<IntPtr, Func<int>, int>>();
        internal volatile Action BeforeRead;
        internal int Interrupted;

        internal int Read(IntPtr handle, Func<int> emit) => Use(handle, () => { BeforeRead?.Invoke(); return emit(); });
        internal int Watch(IntPtr handle, IntPtr cancel, Func<int> emit) => Use(handle, () => Observe[handle](cancel, emit));
        internal int Closed(IntPtr handle) => closed.TryGetValue(handle, out int count) ? count : 0;

        int Use(IntPtr handle, Func<int> action)
        {
            active.AddOrUpdate(handle, 1, (_, n) => n + 1);
            try
            {
                return action();
            }
            finally { active.AddOrUpdate(handle, 0, (_, n) => n - 1); }
        }

        internal void Close(IntPtr handle)
        {
            if (active.TryGetValue(handle, out int n) && n != 0)
                Interlocked.Increment(ref Interrupted);
            closed.AddOrUpdate(handle, 1, (_, count) => count + 1);
        }

        public void Dispose() => Check(active.Values.All(n => n == 0), "所有自建原生调用已返回。");
    }

    static int Entries(CaptureLifetime lifetime)
    {
        var entries = (IDictionary)typeof(CaptureLifetime).GetField("windows", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(lifetime);
        lock (entries)
            return entries.Count;
    }

    static void RunClose(ConcurrentQueue<Action> queue)
    {
        Check(queue.TryDequeue(out var close), "应有待执行关闭。");
        close();
    }

    static void Until(Func<bool> condition, string name) => Check(SpinWait.SpinUntil(condition, Deadline), name);
    static void Wait(ManualResetEventSlim signal, string name) => Check(signal.Wait(Deadline), name);
    static T Complete<T>(Task<T> task)
    {
        Complete((Task)task);
        return task.GetAwaiter().GetResult();
    }
    static void Complete(Task task)
    {
        Check(Task.WhenAny(task, Task.Delay(Deadline)).GetAwaiter().GetResult() == task, "任务应在夹具时限内结束。");
        task.GetAwaiter().GetResult();
    }

    static void Cancelled(Task task, string name)
    {
        Reject<OperationCanceledException>(task, "");
        Check(task.IsCanceled, name);
    }

    static void Reject<T>(Task task, string message) where T : Exception
    {
        try
        {
            Complete(task);
        }
        catch (T error) when (error.Message.Contains(message)) { return; }
        throw new Exception("预期的拒绝没有发生：" + typeof(T).Name);
    }

    static void Check(bool ok, string text)
    {
        if (!ok)
            throw new Exception(text);
        Interlocked.Increment(ref assertions);
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
}

sealed partial class Session
{
    internal async Task<Frame> PublishLifetimeFixture(Task ready)
    {
        using var op = new Operation(this, null, false, CancellationToken.None);
        await ready.ConfigureAwait(false);
        return op.Publish(new Frame { View = new View { target = Target } }, op.Previous);
    }
}

static partial class GraphicsBridge
{
    // 仅在测试目标编译。以自建内存画面替代 P/Invoke，实际托管检查和回调仍走正常入口。
    internal static void InstallLifetimeFixture(Func<IntPtr, Func<int>, int> read,
        Func<IntPtr, IntPtr, Func<int>, int> watch, Action<IntPtr> close, Action shutdown = null)
    {
        var fixture = new Lazy<Plugin>(() => new Plugin
        {
            Features = new Info { features = 11 + 32 + 64 },
            Close = h => close(h),
            Shutdown = shutdown == null ? null : new ShutdownFn(shutdown),
            Visit = (ref Request request, ref Plane meta, BorrowFn callback, IntPtr context) =>
            {
                Plane result = default;
                int hr = read(request.window, () => MakeFixturePlane(plane =>
                {
                    result = plane;
                    result.pixels = IntPtr.Zero;
                    return callback(ref plane, 8, context);
                }));
                meta = result;
                return hr;
            },
            Watch = (ref Request request, uint interval, uint duration, PreviewFn callback, IntPtr context) =>
            {
                int hr = callback(IntPtr.Zero, context);
                if (hr != 0)
                    return hr;
                return watch(request.window, request.cancelled, () => MakeFixturePlane(plane =>
                {
                    var data = Marshal.AllocHGlobal(Marshal.SizeOf<Plane>());
                    try
                    {
                        Marshal.StructureToPtr(plane, data, false);
                        return callback(data, context);
                    }
                    finally { Marshal.FreeHGlobal(data); }
                }));
            }
        });
        typeof(GraphicsBridge).GetField(nameof(plugin), BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, fixture);
    }

    static int MakeFixturePlane(Func<Plane, int> emit)
    {
        var bytes = new byte[16];
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            return emit(new Plane
            {
                bytes = (uint)Marshal.SizeOf<Plane>(),
                route = 1,
                width = 2,
                height = 2,
                sourceWidth = 2,
                sourceHeight = 2,
                pixels = pinned.AddrOfPinnedObject()
            });
        }
        finally { pinned.Free(); }
    }
}
