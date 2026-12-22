using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    const string Expected = "A61E51E663E8EE10D7C04FF02032B4BC6DECEDBF3B247314355BFD11AE25A97A";
    const uint Exact = 1, Classic = 2, Burst = 4;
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
                return new Plugin
                {
                    Features = features,
                    Visit = visit == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<VisitFn>(visit),
                    Pair = pair == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<VisitFn>(pair),
                    Shutdown = shutdown == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<ShutdownFn>(shutdown),
                    WatchBox = watchBox == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<BoxWatchFn>(watchBox),
                    WatchPlane = watchPlane == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<WatchPlaneFn>(watchPlane),
                    Watch = watch == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<WatchFn>(watch),
                    Read = Marshal.GetDelegateForFunctionPointer<ReadFn>(read),
                    Close = Marshal.GetDelegateForFunctionPointer<CloseFn>(close)
                };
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
        System.Windows.Int32Rect region, int expectedWidth, int expectedHeight)
    {
        if (f.bytes != Marshal.SizeOf<Plane>() || f.pixels == IntPtr.Zero ||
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
        return (crop ? f.route == 6 : f.route == 2 || f.route == 4) &&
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
    internal static bool TryRead(Target target, bool exact, bool classic, bool burst, CancellationToken cancel, out Plane frame,
        int maximum = 1440, System.Windows.Int32Rect region = default(System.Windows.Int32Rect), int expectedWidth = 0, int expectedHeight = 0)
    {
        frame = new Plane { bytes = (uint)Marshal.SizeOf<Plane>() };
        bool crop = region != System.Windows.Int32Rect.Empty;
        if (maximum < 128 || maximum > 16384 || crop && (region.Width <= 0 || region.Height <= 0 ||
            region.X < 0 || region.Y < 0 || expectedWidth < 1 || expectedHeight < 1 ||
            expectedWidth > 16384 || expectedHeight > 16384 || (long)expectedWidth * expectedHeight > 32000000 ||
            region.Width > expectedWidth || region.Height > expectedHeight ||
            region.X > expectedWidth - region.Width || region.Y > expectedHeight - region.Height))
            throw new ArgumentOutOfRangeException("region");
        if (!Enabled)
            return false;
        target.Check();
        cancel.ThrowIfCancellationRequested();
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
            flags = (exact ? Exact : 0) | (classic ? Classic : 0) | (burst ? Burst : 0)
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
            var hr = plugin.Value.Read(ref req, ref frame);
            owned = hr == 0; // Only S_OK transfers a CoTaskMem allocation.
            cancel.ThrowIfCancellationRequested();
            if (hr == unchecked((int)0x80070005))
                throw new CaptureUnavailable("窗口已关闭或不允许采集画面。");
            if (crop && hr == unchecked((int)0x8000000B))
                throw new CaptureUnavailable("窗口已改变尺寸，请重新读取并选择区域。");
            if (hr != 0)
                return false;
            target.Check();
            if (!ValidReadPlane(frame, exact, classic, maximum, region, expectedWidth, expectedHeight))
                return false;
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
