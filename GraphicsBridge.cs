using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// Optional RCG API (RC Graphics API) v2. The normal capture path works without the plugin.
static partial class GraphicsBridge
{
    internal static readonly CaptureLifetime Lifetime = new CaptureLifetime(Reset, work => Task.Run(work));

    const string FileName = "RCEasyControl.Graphics.dll";
    const string Expected = "E36705C3DBA7C8239E804754FB4EA63A28AC99EA0C47433A12A77B9E99697A61";
    const uint Exact = 1, Classic = 2, Burst = 4, ScaleForm = 8;
    const uint NativeForms = 4, VisitCapability = 64, PairCapability = 128, ScaledForms = 1024;
    const int NotImplemented = unchecked((int)0x80004001);
    const int NotSupported = unchecked((int)0x80070032);
    const int DxgiUnsupported = unchecked((int)0x887A0004);
    const int DeviceRemoved = unchecked((int)0x887A0005);
    const int DeviceReset = unchecked((int)0x887A0007);
    const int ShutdownWaitMilliseconds = 250;
    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        public uint bytes, flags;
        public IntPtr window;
        public int process, maximum;
        public IntPtr cancelled;
        public int expectedWidth, expectedHeight, left, top, width, height;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Plane
    {
        public uint bytes, route;
        public int width, height, sourceWidth, sourceHeight;
        public IntPtr pixels;
        public uint setupUs, frameUs, copyUs, reserved;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Info
    {
        public uint bytes, abi, features, maxPixels, maxSide, maxTargets;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int InfoFn(ref Info info);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int ReadFn(ref Request req, ref Plane frame);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void CloseFn(IntPtr window);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void ShutdownFn();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int BorrowFn(ref Plane plane, uint pitch, IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int VisitFn(ref Request request, ref Plane plane, BorrowFn copy, IntPtr context);
    [DllImport("RCEasyControl.Capture.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    static extern void RcShutdownCapture();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string name);
    public static void Shutdown()
    {
        // 终止接口要求所有读取、回调和按窗口关闭均已返回。仍忙时由进程退出回收。
        if (!Lifetime.TryBeginShutdown())
            return;
        var loaded = plugin.IsValueCreated ? plugin.Value : null;
        bool standard = GetModuleHandle("RCEasyControl.Capture.dll") != IntPtr.Zero;
        if (loaded == null && !standard)
            return;

        // WinRT 或驱动释放也可能等待外部组件，给正常退出留一个有限的清理时限。
        var cleanup = new Thread(() =>
        {
            try
            {
                if (loaded?.Shutdown != null)
                    loaded.Shutdown();
                else
                    loaded?.Close(IntPtr.Zero);
            }
            finally
            {
                if (standard)
                    try
                    {
                        RcShutdownCapture();
                    }
                    catch (EntryPointNotFoundException) { }
                    catch (DllNotFoundException) { }
            }
        })
        {
            IsBackground = true
        };
        cleanup.Start();
        cleanup.Join(ShutdownWaitMilliseconds);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")]
    static extern bool FreeLibrary(IntPtr module);
    sealed class Plugin
    {
        public Info Features;
        public ReadFn Read;
        public CloseFn Close;
        public ShutdownFn Shutdown;
        public VisitFn Visit, Pair;
        public WatchFn Watch;
        public BoxWatchFn WatchBox;
        public WatchPlaneFn WatchPlane;
        public readonly RetryDelay DeviceRetry = new RetryDelay();
        public readonly RetryDelay ReadRetry = new RetryDelay();
        public readonly RetryDelay VisitRetry = new RetryDelay();
        public readonly RetryDelay PairRetry = new RetryDelay();
        public readonly RetryDelay WatchRetry = new RetryDelay();
    }

    sealed class RetryDelay
    {
        long until;
        public bool Ready => Stopwatch.GetTimestamp() >= Interlocked.Read(ref until);
        public void Defer() => Interlocked.Exchange(ref until, Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency);
    }

    // Only explicit capability or device failures permit another capture. In
    // particular E_INVALIDARG can also mean the target closed during a read.
    internal static bool CanRetryCapture(int hr) => hr == NotImplemented || hr == NotSupported || IsDeviceFailure(hr);
    static bool IsDeviceFailure(int hr) => hr == DxgiUnsupported || hr == DeviceRemoved || hr == DeviceReset;

    static void DeferRetry(Plugin loaded, RetryDelay entry, int hr) =>
        (IsDeviceFailure(hr) ? loaded.DeviceRetry : entry).Defer();

    sealed class WatchAttempt
    {
        public bool Clean = true;
        public int Failure;

        public int Observe(IntPtr plane, int hr)
        {
            Clean &= plane == IntPtr.Zero && hr == 0;
            return hr;
        }

        public int Complete(int hr)
        {
            Failure = Clean && CanRetryCapture(hr) ? hr : 0;
            return hr;
        }
    }

    static readonly AsyncLocal<WatchAttempt> panelWatch = new AsyncLocal<WatchAttempt>();

    static WatchFn TrackWatch(WatchFn watch) =>
        (ref Request request, uint interval, uint duration, PreviewFn callback, IntPtr context) =>
        {
            var attempt = panelWatch.Value;
            if (attempt == null)
                return watch(ref request, interval, duration, callback, context);
            return attempt.Complete(watch(ref request, interval, duration,
                (p, c) => attempt.Observe(p, callback(p, c)), context));
        };

    static WatchPlaneFn TrackWatchPlane(WatchPlaneFn watch) =>
        (ref Request request, IntPtr box, uint interval, uint duration, PreviewPlaneFn callback, IntPtr context) =>
        {
            var attempt = panelWatch.Value;
            if (attempt == null || box != IntPtr.Zero)
                return watch(ref request, box, interval, duration, callback, context);
            return attempt.Complete(watch(ref request, box, interval, duration,
                (p, pitch, c) => attempt.Observe(p, callback(p, pitch, c)), context));
        };

    internal static bool CanStreamWatch => CanWatch && plugin.Value.DeviceRetry.Ready && plugin.Value.WatchRetry.Ready;

    // Record the native startup result, then let Watch finish its cancellation
    // and callback checks before treating a capability failure as recoverable.
    internal static async Task<int> TryStreamWatch(Func<Task> stream)
    {
        var previous = panelWatch.Value;
        var attempt = new WatchAttempt();
        panelWatch.Value = attempt;
        try
        {
            await stream().ConfigureAwait(false);
            return 0;
        }
        catch (CaptureUnavailable) when (attempt.Failure != 0)
        {
            return attempt.Failure;
        }
        finally { panelWatch.Value = previous; }
    }

    internal static void DeferStreamWatch(int hr)
    {
        var loaded = plugin.Value;
        DeferRetry(loaded, loaded.WatchRetry, hr);
    }

    static bool EmptyFailurePlane(Plane plane) => plane.bytes == Marshal.SizeOf<Plane>() && plane.pixels == IntPtr.Zero &&
        plane.route == 0 && plane.width == 0 && plane.height == 0 && plane.sourceWidth == 0 && plane.sourceHeight == 0 &&
        plane.setupUs == 0 && plane.frameUs == 0 && plane.copyUs == 0 && plane.reserved == 0;

    static CaptureUnavailable InvalidFrame(string entry, int hr) =>
        new CaptureUnavailable("RCG " + entry + " 返回的画面数据无效 (0x" + hr.ToString("X8") + ")。");

    static CaptureUnavailable ReadFailure(string entry, int hr, bool crop)
    {
        string reason;
        switch (hr)
        {
            case unchecked((int)0x80070005): reason = "窗口已关闭或不允许采集画面"; break;
            case unchecked((int)0x8000000B):
                reason = crop ? "窗口尺寸已变化，请重新读取并选择区域" : "窗口没有可用的捕获尺寸";
                break;
            case unchecked((int)0x8000000A):
            case unchecked((int)0x800705B4): reason = "等待新画面超时"; break;
            case unchecked((int)0x80004004):
            case unchecked((int)0x800704C7): reason = "窗口采集已中止"; break;
            default: reason = "无法取得经过验证的单窗口画面"; break;
        }
        return new CaptureUnavailable(reason + " (RCG " + entry + " 0x" + hr.ToString("X8") + ")。");
    }

    static void CheckReadFailure(Plugin loaded, RetryDelay entry, string name, int hr, Plane plane, bool crop,
        Target target, CancellationToken cancel)
    {
        if (!EmptyFailurePlane(plane))
            throw InvalidFrame(name, hr);
        if (!CanRetryCapture(hr))
            throw ReadFailure(name, hr, crop);

        // The previous attempt may have waited or called into a driver. Run
        // the same authorization and protection checks before switching paths.
        Desktop.CheckCapture(target, cancel);
        Native.RequireVisibleFrame(target.H);
        cancel.ThrowIfCancellationRequested();
        DeferRetry(loaded, entry, hr);
    }
    static readonly Lazy<Plugin> plugin = new Lazy<Plugin>(Open, true);
    static Plugin Open()
    {
        var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName);
        var module = IntPtr.Zero;
        using var native = Lifetime.TryEnterNative();
        if (native == null)
            return null;
        try
        {
            if (!File.Exists(path) || IntPtr.Size != 8)
                return null;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
            {
                if (stream.Length > 8 * 1024 * 1024 || BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != Expected)
                    return null;
                module = LoadLibraryExW(path, IntPtr.Zero, 0x800);
                if (module == IntPtr.Zero)
                    return null;
                var query = GetProcAddress(module, "RcgQueryV2");
                var read = GetProcAddress(module, "RcgReadV2");
                var close = GetProcAddress(module, "RcgCloseV2");
                var watch = GetProcAddress(module, "RcgWatchV2");
                var watchBox = GetProcAddress(module, "RcgWatchBoxV2");
                var watchPlane = GetProcAddress(module, "RcgWatchPlaneV2");
                var visit = GetProcAddress(module, "RcgVisitV2");
                var pair = GetProcAddress(module, "RcgPairV2");
                var shutdown = GetProcAddress(module, "RcgShutdownV2");
                var features = new Info { bytes = (uint)Marshal.SizeOf<Info>() };
                if (query == IntPtr.Zero || read == IntPtr.Zero || close == IntPtr.Zero ||
                    Marshal.GetDelegateForFunctionPointer<InfoFn>(query)(ref features) != 0 ||
                    !Compatible(features))
                {
                    FreeLibrary(module);
                    return null;
                }
                var loaded = new Plugin
                {
                    Features = features,
                    Visit = visit == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<VisitFn>(visit),
                    Pair = pair == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<VisitFn>(pair),
                    Shutdown = shutdown == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<ShutdownFn>(shutdown),
                    WatchBox = watchBox == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<BoxWatchFn>(watchBox),
                    Read = Marshal.GetDelegateForFunctionPointer<ReadFn>(read),
                    Close = Marshal.GetDelegateForFunctionPointer<CloseFn>(close)
                };
                if (watch != IntPtr.Zero)
                    loaded.Watch = TrackWatch(Marshal.GetDelegateForFunctionPointer<WatchFn>(watch));
                if (watchPlane != IntPtr.Zero)
                    loaded.WatchPlane = TrackWatchPlane(Marshal.GetDelegateForFunctionPointer<WatchPlaneFn>(watchPlane));
                return loaded;
            }
        }
        catch (Exception)
        {
            if (module != IntPtr.Zero)
                FreeLibrary(module);
            return null;
        }
    }
    internal static bool Compatible(Info features) =>
        features.bytes == Marshal.SizeOf<Info>() && features.abi == 2 && (features.features & 11) == 11 &&
        features.maxSide >= 1440 && features.maxPixels >= 32000000 && features.maxTargets > 0;

    // The host accepts a complete raw plane or a proportional reduction.
    // All geometry is checked before reading even the first byte. A preview
    // tile has a separate contract and cannot be used as an owned input.
    internal static bool ValidReadPlane(Plane f, bool exact, bool classic, int maximum,
        System.Windows.Int32Rect region, int expectedWidth, int expectedHeight, bool allowScaledForm = false)
    {
        if (f.bytes != Marshal.SizeOf<Plane>() || f.pixels == IntPtr.Zero || f.reserved != 0 ||
            f.sourceWidth < 1 || f.sourceHeight < 1 || f.sourceWidth > 16384 || f.sourceHeight > 16384 ||
            (long)f.sourceWidth * f.sourceHeight > 32000000 || maximum < 128 || maximum > 16384)
            return false;
        bool crop = region != System.Windows.Int32Rect.Empty;
        if (crop && (expectedWidth != f.sourceWidth || expectedHeight != f.sourceHeight ||
            region.X < 0 || region.Y < 0 || region.Width < 1 || region.Height < 1 ||
            region.Width > f.sourceWidth || region.Height > f.sourceHeight ||
            region.X > f.sourceWidth - region.Width || region.Y > f.sourceHeight - region.Height))
            return false;
        int w = crop ? region.Width : f.sourceWidth, h = crop ? region.Height : f.sourceHeight;
        if (exact || Math.Max(w, h) <= maximum)
            return f.width == w && f.height == h &&
                (crop ? f.route == 5 : f.route == 1 || f.route == 3 && classic && !exact);
        int longest = Math.Max(w, h);
        return (crop ? f.route == 6 : f.route == 2 || f.route == 4 ||
            f.route == 8 && classic && allowScaledForm && maximum <= 1440) &&
            f.width == Math.Max(1, (w * maximum + longest / 2) / longest) &&
            f.height == Math.Max(1, (h * maximum + longest / 2) / longest);
    }

    internal static bool ValidPitch(int width, int height, uint pitch) =>
        width > 0 && height > 0 && width <= 16384 && height <= 16384 &&
        pitch >= width * 4 && pitch <= 131072 && (long)pitch * height <= int.MaxValue;

    internal static void DiscardRead(ref Plane frame, bool owned)
    {
        IntPtr pixels = frame.pixels;
        frame = default;
        if (owned && pixels != IntPtr.Zero)
            Marshal.FreeCoTaskMem(pixels);
    }

    public static bool Enabled => !Lifetime.Stopping &&
        !string.Equals(Environment.GetEnvironmentVariable("RCEASYCONTROL_CAPTURE"), "standard", StringComparison.OrdinalIgnoreCase) && plugin.Value != null;
    internal static Info Capabilities => Enabled ? plugin.Value.Features : default(Info);
    internal static bool CanCapture(bool exact, bool crop)
    {
        if (!Enabled)
            return false;
        var loaded = plugin.Value;
        return loaded.DeviceRetry.Ready && (CanPair(loaded, exact, crop) || CanBorrow(loaded) ||
            loaded.Read != null && loaded.ReadRetry.Ready);
    }

    static bool CanPair(Plugin loaded, bool exact, bool crop) => exact && !crop && loaded.PairRetry.Ready &&
        (loaded.Features.features & PairCapability) != 0 && loaded.Pair != null;

    static bool CanUseClassic(Plugin loaded, bool classic, bool exact, bool crop) =>
        classic && !exact && !crop && (loaded.Features.features & NativeForms) != 0;
    static uint FormFlags(Plugin loaded, bool classic, int maximum)
    {
        if (!classic) return 0;
        return maximum <= 1440 && (loaded.Features.features & ScaledForms) != 0 ? Classic | ScaleForm : Classic;
    }

    internal static string Name => Enabled ? "RCG API v" + Capabilities.abi : "Windows 标准采集";
    internal static string Route(uint id)
    {
        switch (id)
        {
            case 1:
                return "RCG · 原图";
            case 2:
                return "RCG · GPU 缩放";
            case 3:
                return "RCG · 原生窗口";
            case 4:
                return "RCG · GPU 直接采样";
            case 5:
                return "RCG · 局部原图";
            case 6:
                return "RCG · 局部缩放";
            case 7:
                return "RCG · 预览选区";
            case 8:
                return "RCG · 原生表单缩放";
            case 0:
                return "Windows 标准采集";
            default:
                return "未知采集路线 " + id;
        }
    }
    public static void Reset(IntPtr window)
    {
        if (plugin.IsValueCreated)
        {
            using var native = Lifetime.TryEnterNative();
            if (native == null)
                return;
            plugin.Value?.Close(window);
        }
    }
    internal static void ValidateReadRequest(int maximum, System.Windows.Int32Rect region, int expectedWidth, int expectedHeight)
    {
        bool crop = region != System.Windows.Int32Rect.Empty;
        if (maximum < 128 || maximum > 16384 || crop && (region.Width <= 0 || region.Height <= 0 ||
            region.X < 0 || region.Y < 0 || expectedWidth < 1 || expectedHeight < 1 ||
            expectedWidth > 16384 || expectedHeight > 16384 || (long)expectedWidth * expectedHeight > 32000000 ||
            region.Width > expectedWidth || region.Height > expectedHeight ||
            region.X > expectedWidth - region.Width || region.Y > expectedHeight - region.Height))
            throw new ArgumentOutOfRangeException("region");
    }

    internal static bool TryRead(Target target, bool exact, bool classic, bool burst, CancellationToken cancel, out Plane frame,
        int maximum = 1440, System.Windows.Int32Rect region = default(System.Windows.Int32Rect), int expectedWidth = 0, int expectedHeight = 0)
    {
        frame = default;
        ValidateReadRequest(maximum, region, expectedWidth, expectedHeight);
        cancel.ThrowIfCancellationRequested();
        if (!Enabled)
            return false;
        var loaded = plugin.Value;
        if (loaded.Read == null || !loaded.DeviceRetry.Ready || !loaded.ReadRetry.Ready)
            return false;
        bool crop = region != System.Windows.Int32Rect.Empty;
        classic = CanUseClassic(loaded, classic, exact, crop);
        target.Check();
        cancel.ThrowIfCancellationRequested();
        var formFlags = FormFlags(loaded, classic, maximum);
        var req = new Request
        {
            bytes = (uint)Marshal.SizeOf<Request>(),
            window = target.H,
            process = target.Pid,
            maximum = maximum,
            left = region.X,
            top = region.Y,
            width = region.Width,
            height = region.Height,
            expectedWidth = crop ? expectedWidth : 0,
            expectedHeight = crop ? expectedHeight : 0,
            flags = (exact ? Exact : 0) | formFlags | (burst ? Burst : 0)
        };
        SafeWaitHandle handle = cancel.CanBeCanceled ? cancel.WaitHandle.SafeWaitHandle : null;
        bool held = false, accepted = false, owned = false;
        try
        {
            if (handle != null)
            {
                handle.DangerousAddRef(ref held);
                req.cancelled = handle.DangerousGetHandle();
            }
            using var native = Lifetime.EnterNative();
            frame.bytes = (uint)Marshal.SizeOf<Plane>();
            var hr = loaded.Read(ref req, ref frame);
            owned = hr == 0; // Only S_OK transfers a CoTaskMem allocation.
            cancel.ThrowIfCancellationRequested();
            if (hr != 0)
            {
                CheckReadFailure(loaded, loaded.ReadRetry, "Read", hr, frame, crop, target, cancel);
                return false;
            }
            target.Check();
            if (!ValidReadPlane(frame, exact, classic, maximum, region, expectedWidth, expectedHeight, (formFlags & ScaleForm) != 0))
                throw InvalidFrame("Read", hr);
            cancel.ThrowIfCancellationRequested();
            accepted = true;
            return true;
        }
        finally
        {
            if (held)
                handle.DangerousRelease();
            if (!accepted)
                DiscardRead(ref frame, owned);
        }
    }
}
