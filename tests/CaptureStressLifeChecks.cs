using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// 默认通过 PrivateRun 启动内存后端。真实 DLL 仅在 --wgc-* 下加载，显式选择后可使用当前桌面上的自建表单。
static class CaptureStressLifeChecks
{
    const int Deadline = 5000;
    const int Abort = unchecked((int)0x80004004);
    static readonly CancellationToken None = CancellationToken.None;

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var desktop = new StringBuilder(160);
            string mode = args.Length == 0 ? "offline" : args[0];
            bool real = mode == "--wgc-standard" || mode == "--wgc-auto";
            bool interactive = real && args.Length == 2 && args[1] == "--input-desktop";
            if (!interactive)
                Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop, desktop.Capacity * 2, out _) &&
                    desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal), "请通过 PrivateRun 启动。");
            if (!real)
                foreach (string name in new[] { "RCEasyControl.Capture.dll", "RCEasyControl.Graphics.dll" })
                    Check(!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name)), "离线目录不能含有采集 DLL。");
            Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", mode == "--wgc-standard" ? "standard" : "auto");
            using var fixture = new CaptureLifetimeChecks.Fixture(interactive);
            switch (mode)
            {
                case "offline":
                    DisconnectAndClose(fixture);
                    break;
                case "--watch":
                    ShutdownWithWatch(fixture.First);
                    break;
                case "--read":
                    ShutdownWithRead(fixture);
                    break;
                case "--close":
                    ShutdownWithClose(fixture.First);
                    break;
                case "--idle":
                    ShutdownWhileIdle(fixture.First);
                    break;
                case "--wgc-standard":
                    return RealCapture(fixture, false);
                case "--wgc-auto":
                    return RealCapture(fixture, true);
                default:
                    throw new ArgumentException("未知测试模式。");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void DisconnectAndClose(CaptureLifetimeChecks.Fixture fixture)
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        bool delay = false;
        GraphicsBridge.InstallLifetimeFixture((_, emit) => emit(), (_, _, emit) =>
        {
            if (!delay)
                return emit();
            entered.Set();
            Check(finish.Wait(Deadline), "旧窗夹具允许返回。");
            Check(emit() == Abort, "关闭的旧窗口不能再输出画面。");
            return Abort;
        }, _ => { });
        var old = Grant(fixture.First);
        var next = Grant(fixture.First);
        var other = Grant(fixture.Second);
        Task late = null;
        try
        {
            var before = Complete(old.Read(true, false, None));
            int frames = 0;
            Complete(old.Stream(144, 100, 500, frame =>
            {
                Check(frame.View.token == null, "流式预览无操作令牌。");
                frames++;
                return false;
            }, None));
            Check(frames == 1 && old.Active && old.Last == null, "接收方断开后，已完成的流释放操作槽及旧令牌。");
            Reject(() => old.Match(before.View.token), "观察已失效");
            Check(Complete(old.Read(true, false, None)).View.image != null, "同一授权可在流结束后执行新读取。");
            var fresh = Complete(next.Read(true, false, None));
            old.End();
            Check(next.Match(fresh.View.token) == fresh, "已完成旧轮次结束时保留同窗新授权令牌。");
            delay = true;
            late = next.Stream(144, 100, 500, _ => throw new Exception("旧窗关闭后发布了画面。"), None);
            Check(entered.Wait(Deadline), "旧窗开始观察。");
            fixture.CloseFirst();
            Check(Complete(other.Read(true, false, None)).View.image != null, "旧窗关闭和回调未返回时可读取另一窗口。");
            finish.Set();
            Reject(() => Complete(late), "窗口已关闭");
            Check(!next.IsValid() && next.Last == null, "关闭的旧窗授权和预览均不可复用。");
        }
        finally
        {
            finish.Set();
            old.End();
            next.End();
            other.End();
            if (late != null)
                WaitUntilDone(late);
        }
        Console.WriteLine("通过流正常断开、旧轮次结束、旧窗关闭和跨窗读取。");
    }

    static void ShutdownWithWatch(Target target)
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        int shutdowns = 0;
        GraphicsBridge.InstallLifetimeFixture((_, emit) => emit(), (_, _, emit) =>
        {
            entered.Set();
            Check(finish.Wait(Deadline), "放行已撤销的原生观察。");
            Check(emit() == Abort, "撤销后丢弃迟到的预览。");
            return Abort;
        }, _ => { }, () => Interlocked.Increment(ref shutdowns));
        var scope = Grant(target);
        var stream = scope.Stream(144, 100, 500, _ => throw new Exception("撤销后发布了画面。"), None);
        try
        {
            Check(entered.Wait(Deadline), "观察已进入自建原生后端。");
            scope.End();
            Check(!scope.Active && scope.Last == null && !stream.IsCompleted, "撤回已立即生效，原生观察尚未返回。");
            Complete(Task.Run(GraphicsBridge.Shutdown));
            Check(Volatile.Read(ref shutdowns) == 0 && !stream.IsCompleted, "终止接口不能与正在返回的观察交叠。");
            Check(!GraphicsBridge.Enabled, "退出封住之后的采集入口。");
        }
        finally
        {
            finish.Set();
            scope.End();
            WaitUntilDone(stream);
        }
        Check(stream.IsCanceled, "已撤销的观察最终取消。");
        GraphicsBridge.Shutdown();
        Check(shutdowns == 0, "同一退出过程不能再调用原生终止接口。");
        Console.WriteLine("通过原生观察未退出时的安全退出。");
    }

    static void ShutdownWithClose(Target target)
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        int shutdowns = 0;
        GraphicsBridge.InstallLifetimeFixture((_, emit) => emit(), (_, _, emit) => emit(), _ =>
        {
            entered.Set();
            try
            {
                finish.Wait(Deadline);
            }
            finally { returned.Set(); }
        }, () => Interlocked.Increment(ref shutdowns));
        var scope = Grant(target);
        try
        {
            Complete(scope.Read(true, false, None));
            Complete(Task.Run(scope.End));
            Check(entered.Wait(Deadline) && !returned.IsSet, "结束授权后原生关闭仍可单独运行。");
            Complete(Task.Run(GraphicsBridge.Shutdown));
            Check(shutdowns == 0 && !returned.IsSet, "终止接口不能越过已提交的窗口关闭。");
        }
        finally
        {
            scope.End();
            finish.Set();
            if (entered.IsSet)
                Check(returned.Wait(Deadline), "窗口关闭退出夹具。");
        }
        Console.WriteLine("通过已提交关闭未返回时的安全退出。");
    }

    static void ShutdownWithRead(CaptureLifetimeChecks.Fixture fixture)
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        int shutdowns = 0;
        GraphicsBridge.InstallLifetimeFixture((_, emit) =>
        {
            entered.Set();
            Check(finish.Wait(Deadline), "放行已撤销的借用画面读取。");
            Check(emit() == Abort, "撤回后拒绝迟到的借用像素。");
            return Abort;
        }, (_, _, emit) => emit(), _ => { }, () => Interlocked.Increment(ref shutdowns));
        var scope = Grant(fixture.First);
        var other = Grant(fixture.Second);
        var read = scope.Read(true, false, None);
        try
        {
            Check(entered.Wait(Deadline), "借用画面的读取已进入后端。");
            scope.End();
            Complete(Task.Run(GraphicsBridge.Shutdown));
            Check(shutdowns == 0 && !read.IsCompleted, "读取仍可能返回借用像素时应跳过原生终止接口。");
            Reject(() => Complete(other.Read(true, false, None)), "采集组件正在退出");
        }
        finally
        {
            finish.Set();
            scope.End();
            other.End();
            WaitUntilDone(read);
        }
        Check(read.IsCanceled && scope.Last == null, "被撤销的读取退出后没有留下画面。");
        Console.WriteLine("通过借用画面读取未返回时的安全退出和终止后的标准路径拒绝。");
    }

    static void ShutdownWhileIdle(Target target)
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        int shutdowns = 0;
        GraphicsBridge.InstallLifetimeFixture((_, emit) => emit(), (_, _, emit) => emit(), _ => { }, () =>
        {
            Interlocked.Increment(ref shutdowns);
            entered.Set();
            try
            {
                finish.Wait(Deadline);
            }
            finally { returned.Set(); }
        });
        Check(GraphicsBridge.Enabled, "空闲后端已加载。");
        var scope = Grant(target);
        var shutdown = Task.Run(GraphicsBridge.Shutdown);
        try
        {
            Check(entered.Wait(Deadline), "空闲后端进入终止接口。");
            Check(Task.WhenAny(shutdown, Task.Delay(2000)).GetAwaiter().GetResult() == shutdown && !returned.IsSet,
                "原生终止接口阻塞时，进程退出调用应有等待上限。");
            Complete(shutdown);
            GraphicsBridge.Shutdown();
            Check(shutdowns == 1 && !GraphicsBridge.Enabled, "终止只执行一次，已禁止读取。");
        }
        finally
        {
            scope.End();
            finish.Set();
            WaitUntilDone(shutdown);
            if (entered.IsSet)
                Check(returned.Wait(Deadline), "终止接口退出夹具。");
        }
        Console.WriteLine("通过空闲退出、重复退出及原生终止等待上限。");
    }

    static int RealCapture(CaptureLifetimeChecks.Fixture fixture, bool accelerated)
    {
        Check(GraphicsBridge.Enabled == accelerated, "已选择指定的真实捕获路径。");
        var previous = Grant(fixture.First);
        var next = Grant(fixture.First);
        var other = Grant(fixture.Second);
        using var external = new CancellationTokenSource(Deadline);
        try
        {
            // 非活动桌面可能没有 WGC 尺寸。仅在预检失败时返回跳过，后续阶段失败仍报错。
            try
            {
                var first = Complete(previous.Read(true, false, external.Token));
                Check(first.View.image.IsFrozen && (first.View.frameRoute != 0) == accelerated, "取得自建窗的已冻结画面。");
            }
            catch (CaptureUnavailable error) when (error.Message.Contains("0x8000000B"))
            {
                Console.WriteLine("未运行真实交替测试。此次桌面的首帧没有有效尺寸（0x8000000B）。");
                return 3;
            }
            if (accelerated)
            {
                int frames = 0;
                Complete(previous.Stream(256, 100, 1000, frame =>
                {
                    Check(frame.View.token == null, "真实预览无操作令牌。");
                    frames++;
                    return false;
                }, external.Token));
                Check(frames == 1, "首条真实流输出一帧后断开。");
                var canceled = next.Stream(256, 100, 1000, _ =>
                {
                    previous.End();
                    next.End();
                    return true;
                }, external.Token);
                WaitUntilDone(canceled);
                Check(canceled.IsCanceled && next.Last == null, "交替观察可撤回并阻止保留预览。");
            }
            else
            {
                previous.End();
                using var cancel = new CancellationTokenSource();
                var canceled = next.Read(true, false, cancel.Token);
                cancel.Cancel();
                next.End();
                WaitUntilDone(canceled);
                Check(!canceled.IsFaulted && next.Last == null, "标准路径交替读取撤回后无可用旧观察。");
            }
            fixture.CloseFirst();
            Check(Complete(other.Read(true, false, external.Token)).View.image.IsFrozen, "旧窗口关闭后另一窗口仍可读取。");
            Console.WriteLine("通过{0}的自建窗口捕获、取消与旧窗口关闭。", accelerated ? "图形扩展" : "标准 WGC");
            return 0;
        }
        finally
        {
            previous.End();
            next.End();
            other.End();
            GraphicsBridge.Shutdown();
        }
    }

    static Session Grant(Target target) => new Session(target, true, true, false, false);
    static void Check(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }
    static void WaitUntilDone(Task task) => Check(Task.WhenAny(task, Task.Delay(Deadline)).GetAwaiter().GetResult() == task, "操作超出夹具等待时限。");
    static void Complete(Task task)
    {
        WaitUntilDone(task);
        task.GetAwaiter().GetResult();
    }
    static T Complete<T>(Task<T> task)
    {
        Complete((Task)task);
        return task.GetAwaiter().GetResult();
    }
    static void Reject(Action test, string message)
    {
        try
        {
            test();
        }
        catch (Exception error) when (error.Message.Contains(message)) { return; }
        throw new InvalidOperationException("没有出现预期的拒绝。" + message);
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
}
