using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

internal interface IPickedSurface : IDisposable
{
    bool Active
    {
        get;
    }
    Task RunAsync(int maxSide, int intervalMs, int durationMs, Func<BitmapSource, bool> publish, CancellationToken ct);
}

internal sealed class PickedSurface : IPickedSurface
{
    internal const int MaximumDurationMs = 120000;
    const int PoolCapacity = 2;
    const int AvailabilityCheckMs = 100;
    const int FrameAgeMs = 250;

    // 生产路径只有系统选择器可以提供 WGC 来源。此接口也用于离线测试调度及清理。
    internal interface IFrames : IDisposable
    {
        bool Available
        {
            get;
        }
        void Start(Action ready, Func<bool> allowed);
        Sample TakeLatest(int maximum, Func<bool> allowed, SafeWaitHandle stopped);
    }

    internal readonly struct Sample
    {
        internal readonly BitmapSource Bitmap;
        internal readonly long PublishBy;
        internal readonly bool DelayNextRead;

        internal Sample(BitmapSource bitmap, long publishBy, bool delayNextRead = true)
        {
            Bitmap = bitmap;
            PublishBy = publishBy;
            DelayNextRead = delayNextRead;
        }
    }

    readonly object gate = new object();
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    readonly ManualResetEvent end = new ManualResetEvent(false);
    readonly Timer expiration;
    readonly long grantDeadline;
    IFrames frames;
    bool started;
    volatile bool stopped;
    long deadline;
    int framePending;

    internal PickedSurface(IFrames frames, int grantMs = MaximumDurationMs)
    {
        this.frames = frames ?? throw new ArgumentNullException(nameof(frames));
        grantMs = Math.Max(1, Math.Min(MaximumDurationMs, grantMs));
        grantDeadline = deadline = Stopwatch.GetTimestamp() + Ticks(grantMs);
        expiration = new Timer(_ => Dispose(), null, Timeout.Infinite, Timeout.Infinite);
        expiration.Change(grantMs, Timeout.Infinite);
    }

    public bool Active => !stopped && Stopwatch.GetTimestamp() < Interlocked.Read(ref deadline);

    public static Task<IPickedSurface> PickAsync(IntPtr owner, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<IPickedSurface>(ct);
        HwndSource source = owner == IntPtr.Zero ? null : HwndSource.FromHwnd(owner);
        if (source == null)
            throw new ArgumentException("请提供本进程的 WPF 顶层窗口。", nameof(owner));

        return source.Dispatcher.InvokeAsync(() => PickOnUiAsync(owner, ct),
            DispatcherPriority.Normal, ct).Task.Unwrap();
    }

    static async Task<IPickedSurface> PickOnUiAsync(IntPtr owner, CancellationToken ct)
    {
        if (Native.GetWindowThreadProcessId(owner, out int process) != GetCurrentThreadId() ||
            process != (int)GetCurrentProcessId() || Native.GetAncestor(owner, 2) != owner ||
            Native.GetForegroundWindow() != owner || !Native.IsWindowVisible(owner) ||
            Native.IsIconic(owner) || !InputDesktop())
            throw new InvalidOperationException("请在本应用的前台窗口中选择共享来源。");

        if (Environment.OSVersion.Version.Build < 19041 || !GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("系统选择器需要支持图形采集的 Windows 10 2004 或更新系统。");

        ct.ThrowIfCancellationRequested();
        var picker = new GraphicsCapturePicker();
        try
        {
            CheckHr(RcPickedInitPicker(picker, owner));
        }
        catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
        {
            throw new InvalidOperationException("系统选择器需要与本版本配套的捕获组件。", ex);
        }

        var item = await picker.PickSingleItemAsync().AsTask(ct);
        ct.ThrowIfCancellationRequested();
        if (item == null || !InputDesktop() || Native.GetWindowThreadProcessId(owner, out int current) == 0 ||
            current != process)
            return null;

        var selected = new WindowsFrames(item, owner);
        var grant = new PickedSurface(selected);
        try
        {
            selected.Watch(grant.Dispose);
            ct.ThrowIfCancellationRequested();
            if (grant.Active && selected.Available)
                return grant;
            grant.Dispose();
            return null;
        }
        catch
        {
            grant.Dispose();
            throw;
        }
    }

    public Task RunAsync(int maxSide, int intervalMs, int durationMs, Func<BitmapSource, bool> publish, CancellationToken ct)
    {
        if (maxSide < 320 || maxSide > 1440)
            throw new ArgumentOutOfRangeException(nameof(maxSide));
        if (intervalMs < 100)
            throw new ArgumentOutOfRangeException(nameof(intervalMs));
        if (durationMs <= 0 || durationMs > MaximumDurationMs)
            throw new ArgumentOutOfRangeException(nameof(durationMs));
        if (publish == null)
            throw new ArgumentNullException(nameof(publish));

        lock (gate)
        {
            if (started)
                throw new InvalidOperationException("一次选择只能开始一次共享。");
            if (!Active)
                throw new ObjectDisposedException(nameof(PickedSurface));
            started = true;
            long limit = Math.Min(grantDeadline, Stopwatch.GetTimestamp() + Ticks(durationMs));
            Interlocked.Exchange(ref deadline, limit);
            expiration.Change(WaitMs(limit - Stopwatch.GetTimestamp()), Timeout.Infinite);
        }

        try
        {
            return Task.Factory.StartNew(() => Run(maxSide, intervalMs, publish, ct), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            Dispose();
            ReleaseWorker();
            throw;
        }
    }

    void Run(int maximum, int interval, Func<BitmapSource, bool> publish, CancellationToken ct)
    {
        try
        {
            using (ct.Register(Dispose))
            {
                bool Allowed()
                {
                    if (!Active || ct.IsCancellationRequested)
                        return false;
                    if (frames.Available)
                        return Active && !ct.IsCancellationRequested;
                    Dispose();
                    return false;
                }

                if (Allowed())
                    frames.Start(OnFrame, Allowed);
                Task<bool> pending = null;
                long next = 0;
                while (Allowed())
                {
                    if (pending != null && pending.IsCompleted)
                    {
                        if (!pending.GetAwaiter().GetResult())
                            break;
                        pending = null;
                        // 从上一次消费结束计时，慢消费者也不会积累读回或回调。
                        next = Stopwatch.GetTimestamp() + Ticks(interval);
                    }

                    long now = Stopwatch.GetTimestamp();
                    if (pending == null && now >= next && Interlocked.Exchange(ref framePending, 0) != 0)
                    {
                        var sample = frames.TakeLatest(maximum, Allowed, end.SafeWaitHandle);
                        if (sample.DelayNextRead)
                            next = Stopwatch.GetTimestamp() + Ticks(interval);
                        if (sample.Bitmap == null)
                            continue;
                        if (!Allowed())
                            break;

                        // 消费者可以阻塞甚至请求停止，捕获线程仍能及时关闭帧池。
                        IFrames current = frames;
                        pending = Task.Run(() => PublishIfCurrent(current, sample, publish, ct));
                        pending.ContinueWith(t =>
                        {
                            if (t.IsFaulted)
                                _ = t.Exception;
                            Signal();
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        continue;
                    }

                    int delay = Math.Min(AvailabilityCheckMs, WaitMs(Interlocked.Read(ref deadline) - now));
                    if (pending == null && now < next)
                        delay = Math.Min(delay, WaitMs(next - now));
                    wake.WaitOne(delay);
                }
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            Dispose();
            ReleaseWorker();
        }
    }

    bool PublishIfCurrent(IFrames current, Sample sample, Func<BitmapSource, bool> publish, CancellationToken ct)
    {
        if (!Active || ct.IsCancellationRequested)
            return false;
        if (!current.Available)
        {
            Dispose();
            return false;
        }
        // 对已准入的回调不持有锁，避免阻塞 UI 停止或帧池清理。
        lock (gate)
        {
            if (!Active || ct.IsCancellationRequested)
                return false;
            if (Stopwatch.GetTimestamp() > sample.PublishBy)
                return true;
        }
        return publish(sample.Bitmap);
    }

    void OnFrame()
    {
        if (Interlocked.Exchange(ref framePending, 1) == 0)
            Signal();
    }

    void Signal()
    {
        lock (gate)
        {
            if (!stopped)
                wake.Set();
        }
    }

    public void Dispose()
    {
        IFrames idle = null;
        lock (gate)
        {
            if (stopped)
                return;
            stopped = true;
            expiration.Dispose();
            end.Set();
            wake.Set();
            if (!started)
            {
                idle = frames;
                frames = null;
                end.Dispose();
                wake.Dispose();
            }
        }
        idle?.Dispose();
    }

    void ReleaseWorker()
    {
        try
        {
            frames.Dispose();
        }
        finally
        {
            lock (gate)
            {
                frames = null;
                end.Dispose();
                wake.Dispose();
            }
        }
    }

    static long Ticks(int ms) => (long)ms * Stopwatch.Frequency / 1000;
    static int WaitMs(long ticks) => (int)Math.Min(int.MaxValue,
        Math.Max(1, Math.Ceiling(ticks * (1000.0 / Stopwatch.Frequency))));

    internal static void Fit(int width, int height, int maximum, out int w, out int h)
    {
        if (width <= 0 || height <= 0 || maximum <= 0)
            throw new ArgumentOutOfRangeException();
        int longest = Math.Max(width, height);
        int side = Math.Min(longest, maximum);
        w = Math.Max(1, (int)(((long)width * side + longest / 2) / longest));
        h = Math.Max(1, (int)(((long)height * side + longest / 2) / longest));
    }

    internal static bool IsFresh(TimeSpan frame, TimeSpan epoch, TimeSpan latest, TimeSpan now) =>
        frame > epoch && frame > latest && frame <= now && now - frame <= TimeSpan.FromMilliseconds(FrameAgeMs);

    internal static BitmapSource FrozenBgra(IntPtr pixels, int width, int height)
    {
        int stride = checked(width * 4);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32,
            null, pixels, checked(stride * height), stride);
        bitmap.Freeze();
        return bitmap;
    }

    static TimeSpan QpcTime() => TimeSpan.FromTicks((long)(Stopwatch.GetTimestamp() *
        ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));

    sealed class WindowsFrames : IFrames
    {
        const int DeviceLimit = 16384;
        const long MaximumPixels = 32L * 1024 * 1024;
        const int ObjectClosed = unchecked((int)0x80000013);
        const DirectXPixelFormat Format = DirectXPixelFormat.B8G8R8A8UIntNormalized;

        GraphicsCaptureItem item;
        readonly IntPtr owner, sourceWindow, sourceMonitor;
        readonly uint ownerThread, windowThread;
        readonly int windowProcess;
        readonly object watchGate = new object();
        Direct3D11CaptureFramePool pool;
        GraphicsCaptureSession session;
        SafePickedDevice device;
        IDirect3DDevice wrapped;
        TypedEventHandler<Direct3D11CaptureFramePool, object> frameArrived;
        SessionSwitchEventHandler sessionChanged;
        Action stop;
        bool winRt, watching;
        int revoked;
        SizeInt32 size;
        TimeSpan epoch, latest;

        internal WindowsFrames(GraphicsCaptureItem item, IntPtr owner)
        {
            this.item = item;
            this.owner = owner;
            ownerThread = Native.GetWindowThreadProcessId(owner, out _);
            CheckHr(RcPickedSourceIdentity(item, out sourceWindow, out sourceMonitor));
            if (sourceWindow != IntPtr.Zero)
                windowThread = Native.GetWindowThreadProcessId(sourceWindow, out windowProcess);
        }

        public bool Available => Volatile.Read(ref revoked) == 0 && InputDesktop() &&
            ownerThread != 0 && Native.GetWindowThreadProcessId(owner, out int ownerProcess) == ownerThread &&
            ownerProcess == (int)GetCurrentProcessId() &&
            (sourceWindow == IntPtr.Zero || (windowThread != 0 &&
                Native.GetWindowThreadProcessId(sourceWindow, out int process) == windowThread &&
                process == windowProcess && Native.IsWindowVisible(sourceWindow) &&
                !Native.IsIconic(sourceWindow) && !Native.Cloaked(sourceWindow))) &&
            (sourceMonitor == IntPtr.Zero || IsMonitorPresent(sourceMonitor));

        internal void Watch(Action revoke)
        {
            lock (watchGate)
            {
                if (item == null)
                    return;
                stop = revoke;
                item.Closed += Closed;
                watching = true;
                sessionChanged = (_, args) =>
                {
                    switch (args.Reason)
                    {
                        case SessionSwitchReason.SessionLock:
                        case SessionSwitchReason.SessionLogoff:
                        case SessionSwitchReason.ConsoleDisconnect:
                        case SessionSwitchReason.RemoteDisconnect:
                            Revoke();
                            break;
                    }
                };
                SystemEvents.SessionSwitch += sessionChanged;
            }
        }

        public void Start(Action ready, Func<bool> allowed)
        {
            CheckHr(RoInitialize(1));
            winRt = true;
            if (!allowed())
                return;

            size = item.Size;
            RequireSize(size);
            CheckHr(RcPickedDeviceCreate(out device, out IntPtr inspectable));
            try
            {
                wrapped = (IDirect3DDevice)Marshal.GetObjectForIUnknown(inspectable);
            }
            finally { Marshal.Release(inspectable); }

            if (!allowed())
                return;
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(wrapped, Format, PoolCapacity, size);
            frameArrived = (_, __) => ready();
            pool.FrameArrived += frameArrived;
            session = pool.CreateCaptureSession(item);
            // 保持系统默认的捕获边框，仅关闭光标叠加。
            session.IsCursorCaptureEnabled = false;
            if (!allowed())
                return;
            epoch = QpcTime();
            session.StartCapture();
        }

        void Closed(GraphicsCaptureItem sender, object args) => Revoke();

        void Revoke()
        {
            // 在事件退出后由后台释放，避免从 WinRT 回调重入事件解绑。
            if (Interlocked.Exchange(ref revoked, 1) == 0)
                ThreadPool.QueueUserWorkItem(_ => stop());
        }

        public Sample TakeLatest(int maximum, Func<bool> allowed, SafeWaitHandle stopped)
        {
            var resized = size;
            Direct3D11CaptureFrame frame = null;
            try
            {
                for (int i = 0; i < PoolCapacity && allowed(); i++)
                {
                    var next = pool.TryGetNextFrame();
                    if (next == null)
                        break;
                    var previous = frame;
                    frame = next;
                    previous?.Dispose();
                }

                if (frame == null || !allowed())
                    return default;
                var time = frame.SystemRelativeTime;
                if (!IsFresh(time, epoch, latest, QpcTime()))
                    return default;
                latest = time;
                resized = frame.ContentSize;

                if (resized.Width <= 0 || resized.Height <= 0)
                {
                    stop();
                    return default;
                }

                if (resized.Width == size.Width && resized.Height == size.Height)
                {
                    Fit(size.Width, size.Height, maximum, out int width, out int height);
                    if (!allowed())
                        return default;
                    int status = RcPickedReadScaled(device, frame, size.Width, size.Height,
                        width, height, stopped, out IntPtr pixels);
                    CheckHr(status);
                    if (status != 0 || !allowed() || !IsFresh(time, epoch, TimeSpan.Zero, QpcTime()))
                        return new Sample(null, 0);

                    long publishBy = (long)(time.Ticks * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond)) +
                        Ticks(FrameAgeMs);
                    return new Sample(FrozenBgra(pixels, width, height), publishBy);
                }
            }
            catch (COMException ex) when (ex.HResult == ObjectClosed)
            {
                stop();
                return default;
            }
            finally { frame?.Dispose(); }

            if (allowed())
            {
                RequireSize(resized);
                RcPickedResetReadback(device);
                epoch = QpcTime();
                pool.Recreate(wrapped, Format, PoolCapacity, resized);
                size = resized;
            }
            return new Sample(null, 0);
        }

        static void RequireSize(SizeInt32 size)
        {
            if (size.Width <= 0 || size.Height <= 0 || size.Width > DeviceLimit || size.Height > DeviceLimit ||
                (long)size.Width * size.Height > MaximumPixels)
                throw new InvalidOperationException("共享来源的尺寸超出图形采集范围。");
        }

        public void Dispose()
        {
            try
            {
                lock (watchGate)
                {
                    try
                    {
                        if (sessionChanged != null)
                            SystemEvents.SessionSwitch -= sessionChanged;
                    }
                    finally
                    {
                        try
                        {
                            if (watching)
                                item.Closed -= Closed;
                        }
                        catch (COMException) { }
                        finally { item = null; }
                    }
                }
            }
            finally
            {
                try
                {
                    if (frameArrived != null)
                        pool.FrameArrived -= frameArrived;
                }
                catch (COMException) { }
                finally
                {
                    try
                    {
                        CloseWinRt(session);
                        CloseWinRt(pool);
                        CloseWinRt(wrapped);
                    }
                    finally
                    {
                        session = null;
                        pool = null;
                        wrapped = null;
                        frameArrived = null;
                        device?.Dispose();
                        device = null;
                        if (winRt)
                            RoUninitialize();
                    }
                }
            }
        }

        static void CloseWinRt(IDisposable value)
        {
            try
            {
                value?.Dispose();
            }
            catch (COMException) { }
        }
    }

    static bool InputDesktop()
    {
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop != IntPtr.Zero && GetUserObjectInformationW(desktop, 6, out int receivesInput,
            sizeof(int), out _) && receivesInput != 0;
    }

    static bool IsMonitorPresent(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfoW(monitor, ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
    }

    static void CheckHr(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr, new IntPtr(-1));
    }

    const string CaptureDll = "RCEasyControl.Capture.dll";
    const DllImportSearchPath CaptureSearch = DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32;

    sealed class SafePickedDevice : SafeHandleZeroOrMinusOneIsInvalid
    {
        SafePickedDevice() : base(true) { }
        protected override bool ReleaseHandle()
        {
            RcPickedDeviceRelease(handle);
            return true;
        }
    }

    [DllImport(CaptureDll), DefaultDllImportSearchPaths(CaptureSearch)]
    static extern int RcPickedInitPicker([MarshalAs(UnmanagedType.IUnknown)] object picker, IntPtr owner);
    [DllImport(CaptureDll), DefaultDllImportSearchPaths(CaptureSearch)]
    static extern int RcPickedSourceIdentity([MarshalAs(UnmanagedType.IUnknown)] object item, out IntPtr window, out IntPtr monitor);
    [DllImport(CaptureDll), DefaultDllImportSearchPaths(CaptureSearch)]
    static extern int RcPickedDeviceCreate(out SafePickedDevice device, out IntPtr inspectable);
    [DllImport(CaptureDll), DefaultDllImportSearchPaths(CaptureSearch)]
    static extern void RcPickedDeviceRelease(IntPtr device);
    [DllImport(CaptureDll), DefaultDllImportSearchPaths(CaptureSearch)]
    static extern void RcPickedResetReadback(SafePickedDevice device);
    [DllImport(CaptureDll), DefaultDllImportSearchPaths(CaptureSearch)]
    static extern int RcPickedReadScaled(SafePickedDevice device, [MarshalAs(UnmanagedType.IUnknown)] object frame,
        int sourceWidth, int sourceHeight, int width, int height, SafeWaitHandle stopped, out IntPtr pixels);

    [DllImport("combase.dll")] static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] static extern void RoUninitialize();
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern bool GetUserObjectInformationW(IntPtr obj, uint index, out int value, uint bytes, out uint needed);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
}
