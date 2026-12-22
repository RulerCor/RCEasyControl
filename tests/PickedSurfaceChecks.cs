using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using Windows.Graphics.DirectX.Direct3D11;

static class PickedSurfaceChecks
{
    const int WaitLimit = 5000;
    static readonly CancellationToken NoCancel = CancellationToken.None;
    static int checks;

    [MTAThread]
    static int Main()
    {
        try
        {
            var clock = Stopwatch.StartNew();
            GeometryAndFreshness();
            PickerRejection();
            LatestCadenceAndFeedback();
            AvailabilityLoss();
            CancellationDuringRead();
            StopWhilePublishing();
            Expiration();
            IndependentSessions();
            D3DProjection();
            OffscreenTextures();
            Console.WriteLine("PickedSurfaceChecks 通过 {0} 项断言，耗时 {1} ms。", checks, clock.ElapsedMilliseconds);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static void GeometryAndFreshness()
    {
        CheckFit(1920, 1080, 960, 960, 540);
        CheckFit(1080, 1920, 960, 540, 960);
        CheckFit(7680, 4320, 1440, 1440, 810);
        CheckFit(80, 19, 320, 80, 19);
        CheckFit(1920, 1, 320, 320, 1);
        CheckFit(19, 9, 8, 8, 4);
        CheckFit(1, 16384, 1440, 1, 1440);
        Reject<ArgumentOutOfRangeException>(() => PickedSurface.Fit(0, 30, 320, out _, out _));

        var epoch = TimeSpan.FromMilliseconds(900);
        var frame = TimeSpan.FromMilliseconds(1000);
        var ageLimit = TimeSpan.FromMilliseconds(1250);
        Check(PickedSurface.IsFresh(frame, epoch, epoch, ageLimit), "接受 250 毫秒内的新帧");
        Check(!PickedSurface.IsFresh(frame, epoch, epoch, ageLimit.Add(TimeSpan.FromTicks(1))), "丢弃旧帧");
        Check(!PickedSurface.IsFresh(frame, frame, epoch, ageLimit), "丢弃重建前的帧");
        Check(!PickedSurface.IsFresh(frame, epoch, frame, ageLimit), "丢弃重复时间戳");
        Check(!PickedSurface.IsFresh(frame, epoch, epoch, epoch), "丢弃未来时间戳");
    }

    static void PickerRejection()
    {
        Reject<ArgumentException>(() => PickedSurface.PickAsync(IntPtr.Zero, NoCancel));
        Check(PickedSurface.PickAsync(IntPtr.Zero, new CancellationToken(true)).IsCanceled, "预取消跳过系统选择");
        using (var source = new Fixture())
        using (var picked = new PickedSurface(source))
        {
            Reject<ArgumentOutOfRangeException>(() => picked.RunAsync(319, 100, 1000, _ => true, NoCancel));
            Reject<ArgumentOutOfRangeException>(() => picked.RunAsync(1441, 100, 1000, _ => true, NoCancel));
            Reject<ArgumentOutOfRangeException>(() => picked.RunAsync(320, 99, 1000, _ => true, NoCancel));
            Reject<ArgumentOutOfRangeException>(() => picked.RunAsync(320, 100, 120001, _ => true, NoCancel));
            Reject<ArgumentOutOfRangeException>(() => picked.RunAsync(320, 100, 0, _ => true, NoCancel));
            Reject<ArgumentNullException>(() => picked.RunAsync(320, 100, 1000, null, NoCancel));
            Check(source.Starts == 0 && source.Reads == 0, "无效调用未启动来源");
        }
    }

    static void LatestCadenceAndFeedback()
    {
        using (var source = new Fixture())
        using (var picked = new PickedSurface(source))
        using (var delivering = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            var seen = new List<int>();
            var times = new List<long>();
            int caller = Thread.CurrentThread.ManagedThreadId;
            long resumed = 0;
            var run = picked.RunAsync(320, 100, 4000, bitmap =>
            {
                Check(Thread.CurrentThread.ManagedThreadId != caller, "在后台发布");
                Check(bitmap.IsFrozen && bitmap.Format == PixelFormats.Bgra32, "发布冻结的 BGRA32");
                times.Add(Stopwatch.GetTimestamp());
                seen.Add(FirstBlue(bitmap));
                if (seen.Count == 1)
                {
                    Check(bitmap.PixelWidth == 320 && bitmap.PixelHeight == 180, "横图尺寸");
                    delivering.Set();
                    Await(release, "解除测试消费者的阻塞");
                    resumed = Stopwatch.GetTimestamp();
                    return true;
                }
                Check(bitmap.PixelWidth == 160 && bitmap.PixelHeight == 320, "替换为纵图尺寸");
                return false;
            }, NoCancel);

            try
            {
                Await(source.Started, "启动合成来源");
                Check(picked.Active, "启动时授权有效");
                Reject<InvalidOperationException>(() => picked.RunAsync(320, 100, 1000, _ => true, NoCancel));
                Thread.Sleep(150);
                Check(source.Reads == 0, "空闲不读图");
                source.Offer(1, 640, 360);
                Await(delivering, "首次发布");
                source.Offer(2, 720, 720);
                source.Offer(3, 360, 720);
                Thread.Sleep(150);
                Check(source.Reads == 1 && !run.IsCompleted, "消费者阻塞期间无读回");
            }
            finally { release.Set(); }

            Complete(run);
            Check(seen.Count == 2 && seen[0] == 1 && seen[1] == 3, "消费积压时只用最新帧");
            Check(times[1] - resumed >= Stopwatch.Frequency / 10, "上一次回调返回后间隔至少 100 毫秒");
            Check(source.Reads == 2 && source.Releases == 1 && !picked.Active, "收到停止反馈后立即关闭来源");
            source.Offer(4);
            Check(source.Reads == 2, "停止反馈后不再读图");
        }
    }

    static void AvailabilityLoss()
    {
        using (var source = new Fixture())
        using (var picked = new PickedSurface(source))
        {
            var run = picked.RunAsync(320, 100, 3000, _ =>
                throw new InvalidOperationException("来源不可用时不得发布"), NoCancel);
            Await(source.Started, "开始等候来源");
            source.LoseAvailability();
            Complete(run);
            source.Offer(5);
            Check(source.Reads == 0 && source.Releases == 1 && !picked.Active, "失去可用性后不读图并释放");
        }
    }

    static void CancellationDuringRead()
    {
        using (var source = new Fixture())
        using (var picked = new PickedSurface(source))
        {
            var run = picked.RunAsync(320, 100, 1000, _ => true, new CancellationToken(true));
            Reject<OperationCanceledException>(() => Complete(run));
            Check(source.Starts == 0 && source.Reads == 0 && source.Releases == 1, "预取消释放且未启动捕获");
        }

        using (var source = new Fixture { BlockRead = true })
        using (var picked = new PickedSurface(source))
        using (var cancel = new CancellationTokenSource())
        {
            var run = picked.RunAsync(320, 100, 3000, _ =>
                throw new InvalidOperationException("取消中的读回应被丢弃"), cancel.Token);
            Await(source.Started, "读回前启动");
            source.Offer(6);
            Await(source.Reading, "进入合成读回");
            cancel.Cancel();
            Reject<OperationCanceledException>(() => Complete(run));
            source.Offer(7);
            Check(!picked.Active && source.Reads == 1 && source.Releases == 1, "取消唤醒读回并且恰好释放一次");
        }
    }

    static void StopWhilePublishing()
    {
        using (var source = new Fixture())
        using (var picked = new PickedSurface(source))
        using (var delivering = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        using (var returned = new ManualResetEventSlim())
        {
            var run = picked.RunAsync(320, 100, 4000, _ =>
            {
                delivering.Set();
                try
                {
                    Await(release, "从显式停止的回调返回");
                }
                finally { returned.Set(); }
                return true;
            }, NoCancel);

            try
            {
                Await(source.Started, "显式停止用来源已启动");
                source.Offer(8);
                Await(delivering, "开始阻塞回调");
                picked.Dispose();
                picked.Dispose();
                source.Offer(9);
                Complete(run);
                Check(!returned.IsSet && source.Reads == 1 && source.Releases == 1 && !picked.Active,
                    "跨线程 Dispose 能在回调退出前关闭来源");
            }
            finally { release.Set(); }

            Await(returned, "等待显式停止用回调退出");
        }
    }

    static void Expiration()
    {
        using (var source = new Fixture())
        using (var picked = new PickedSurface(source, 80))
        {
            Await(source.Released, "未启动的授权过期");
            Check(source.Starts == 0 && source.Releases == 1 && !picked.Active, "未使用授权自动释放");
            Reject<ObjectDisposedException>(() => picked.RunAsync(320, 100, 3000, _ => true, NoCancel));
        }

        using (var source = new Fixture())
        using (var picked = new PickedSurface(source, 1500))
        using (var delivering = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        using (var returned = new ManualResetEventSlim())
        {
            var run = picked.RunAsync(320, 100, 45000, _ =>
            {
                delivering.Set();
                try
                {
                    Await(release, "从过期回调返回");
                }
                finally { returned.Set(); }
                return true;
            }, NoCancel);
            try
            {
                Await(source.Started, "授权过期用来源已启动");
                source.Offer(10);
                Await(delivering, "过期前进入回调");
                source.Offer(11);
                Complete(run);
                Check(!returned.IsSet && source.Reads == 1 && source.Releases == 1 && !picked.Active,
                    "原始授权上限覆盖长请求，回调阻塞时也停止并释放");
            }
            finally { release.Set(); }

            Await(returned, "等待过期用回调退出");
        }

        using (var source = new Fixture())
        using (var picked = new PickedSurface(source))
        {
            long start = Stopwatch.GetTimestamp();
            var run = picked.RunAsync(320, 100, 180, _ => true, NoCancel);
            Complete(run);
            Check(Stopwatch.GetTimestamp() - start >= Stopwatch.Frequency * 179 / 1000 &&
                source.Releases == 1 && !picked.Active, "运行期单独过期并释放");
        }
    }

    static void IndependentSessions()
    {
        using (var first = new Fixture())
        using (var second = new Fixture())
        using (var a = new PickedSurface(first))
        using (var b = new PickedSurface(second))
        using (var displaying = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        using (var returned = new ManualResetEventSlim())
        {
            var firstRun = a.RunAsync(320, 100, 4000, _ =>
            {
                displaying.Set();
                try
                {
                    Await(release, "解除第一路回调");
                }
                finally { returned.Set(); }
                return true;
            }, NoCancel);

            try
            {
                Await(first.Started, "启动第一路");
                first.Offer(12);
                Await(displaying, "第一路回调已阻塞");
                var secondRun = b.RunAsync(320, 100, 2000, bitmap =>
                {
                    Check(FirstBlue(bitmap) == 13, "第二路只收到自己的合成帧");
                    return false;
                }, NoCancel);

                Await(second.Started, "启动第二路");
                second.Offer(13);
                Complete(secondRun);
                Check(a.Active && !b.Active && first.Releases == 0 && second.Releases == 1, "两路并发互不阻塞或关闭");
            }
            finally
            {
                a.Dispose();
                release.Set();
            }

            Complete(firstRun);
            Await(returned, "等待第一路回调退出");
        }
    }

    static void D3DProjection()
    {
        Marshal.ThrowExceptionForHR(RoInitialize(1));
        try
        {
            Marshal.ThrowExceptionForHR(RcPickedDeviceCreate(out IntPtr device, out IntPtr inspectable));
            try
            {
                var projected = Marshal.GetObjectForIUnknown(inspectable) as IDirect3DDevice;
                Check(projected != null, "原生 D3D11 设备可以投影到 .NET Framework 的 WinRT 类型");
                projected.Dispose();
            }
            finally
            {
                Marshal.Release(inspectable);
                RcPickedDeviceRelease(device);
            }
        }
        finally { RoUninitialize(); }
    }

    static void OffscreenTextures()
    {
        var unscaled = new byte[19 * 9 * 4];
        Check(RcPickedOffscreenCheck(0, unscaled, (uint)unscaled.Length) == 0, "离屏原尺寸读回");
        Pixel(unscaled, 19, 0, 0, 0, 0);
        Pixel(unscaled, 19, 18, 8, 180, 160);

        var scaled = new byte[8 * 4 * 4];
        Check(RcPickedOffscreenCheck(1, scaled, (uint)scaled.Length) == 0, "离屏可采样纹理缩小");
        Pixel(scaled, 8, 0, 0, 7, 13, 2);
        Pixel(scaled, 8, 7, 3, 173, 148, 2);

        Array.Clear(scaled, 0, scaled.Length);
        Check(RcPickedOffscreenCheck(2, scaled, (uint)scaled.Length) == 0, "离屏中转纹理缩小");
        Pixel(scaled, 8, 0, 0, 7, 13, 2);
        Pixel(scaled, 8, 7, 3, 173, 148, 2);
        Check(RcPickedOffscreenCheck(3, scaled, (uint)scaled.Length) == 1, "取消后原生桥跳过 GPU 读回");
        Pixel(scaled, 8, 0, 0, 7, 13, 2);

        BitmapSource image;
        var buffer = Marshal.AllocCoTaskMem(scaled.Length);
        try
        {
            Marshal.Copy(scaled, 0, buffer, scaled.Length);
            image = PickedSurface.FrozenBgra(buffer, 8, 4);
            for (int i = 0; i < scaled.Length; i++)
                Marshal.WriteByte(buffer, i, 0);
        }
        finally { Marshal.FreeCoTaskMem(buffer); }
        Check(image.IsFrozen && image.Format == PixelFormats.Bgra32 && Math.Abs(FirstBlue(image) - 7) <= 2,
            "冻结图与可复用原生缓冲区脱钩");
    }

    static void Pixel(byte[] frame, int width, int x, int y, int blue, int green, int tolerance = 0)
    {
        int index = (y * width + x) * 4;
        Check(Math.Abs(frame[index] - blue) <= tolerance && Math.Abs(frame[index + 1] - green) <= tolerance &&
            frame[index + 2] == 180 && frame[index + 3] == 255, "行跨度、插值、BGRA 次序和不透明度");
    }

    static int FirstBlue(BitmapSource bitmap)
    {
        var pixel = new byte[4];
        bitmap.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return pixel[0];
    }

    static void CheckFit(int width, int height, int max, int expectedWidth, int expectedHeight)
    {
        PickedSurface.Fit(width, height, max, out int w, out int h);
        Check(w == expectedWidth && h == expectedHeight, "宽高比缩放");
    }

    static void Await(ManualResetEventSlim signal, string description)
    {
        if (!signal.Wait(WaitLimit))
            throw new TimeoutException(description);
    }

    static void Complete(Task task)
    {
        if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(WaitLimit))
            throw new TimeoutException("后台任务未结束");
        task.GetAwaiter().GetResult();
    }

    static void Check(bool ok, string description)
    {
        if (!ok)
            throw new InvalidOperationException(description);
        Interlocked.Increment(ref checks);
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T) { Interlocked.Increment(ref checks); return; }
        throw new InvalidOperationException("需要拒绝调用或取消任务");
    }

    sealed class Fixture : PickedSurface.IFrames
    {
        readonly object gate = new object();
        Action ready;
        int blue, width, height;
        volatile bool available = true;
        public bool Available => available;
        internal bool BlockRead;
        internal int Starts, Reads, Releases;
        internal readonly ManualResetEventSlim Started = new ManualResetEventSlim();
        internal readonly ManualResetEventSlim Reading = new ManualResetEventSlim();
        internal readonly ManualResetEventSlim Released = new ManualResetEventSlim();

        public void Start(Action arrived, Func<bool> allowed)
        {
            Interlocked.Increment(ref Starts);
            lock (gate)
                ready = arrived;
            Started.Set();
        }

        internal void LoseAvailability() => available = false;

        internal void Offer(int color, int w = 64, int h = 32)
        {
            Action hint;
            lock (gate)
            {
                blue = color;
                width = w;
                height = h;
                hint = ready;
            }
            hint?.Invoke();
        }

        public PickedSurface.Sample TakeLatest(int maximum, Func<bool> allowed, SafeWaitHandle stopped)
        {
            Interlocked.Increment(ref Reads);
            Reading.Set();
            if (BlockRead)
            {
                uint result = WaitForSingleObject(stopped, WaitLimit);
                if (result != 0)
                    throw new TimeoutException("未收到原生取消事件");
            }

            if (!allowed())
                return default;
            int w, h, color;
            lock (gate)
            {
                PickedSurface.Fit(width, height, maximum, out w, out h);
                color = blue;
            }

            int stride = w * 4;
            var pixels = new byte[stride * h];
            pixels[0] = (byte)color;
            pixels[3] = 255;
            var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            bitmap.Freeze();
            return new PickedSurface.Sample(bitmap, Stopwatch.GetTimestamp() + Stopwatch.Frequency);
        }

        public void Dispose()
        {
            Interlocked.Increment(ref Releases);
            Released.Set();
        }
    }

    const string Capture = "RCEasyControl.Capture.dll";
    const DllImportSearchPath Search = DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32;

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(SafeWaitHandle handle, uint wait);
    [DllImport("combase.dll")] static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] static extern void RoUninitialize();
    [DllImport(Capture), DefaultDllImportSearchPaths(Search)]
    static extern int RcPickedDeviceCreate(out IntPtr device, out IntPtr inspectable);
    [DllImport(Capture), DefaultDllImportSearchPaths(Search)]
    static extern void RcPickedDeviceRelease(IntPtr device);
    [DllImport(Capture), DefaultDllImportSearchPaths(Search)]
    static extern int RcPickedOffscreenCheck(uint mode, [Out] byte[] pixels, uint length);
}
