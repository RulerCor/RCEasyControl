using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// Optional, versioned capture ABI. The normal capture path works without the plugin.
static class GraphicsBridge
{
    const string FileName = "RCEasyControl.Graphics.dll";
    const string Expected = "F720F4654024F35DC5C682C02377E6B1B237F1101FF96FDF459B5E53004F3481";
    const uint Exact = 1, Classic = 2, Burst = 4;
    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        public uint bytes, flags;
        public IntPtr window;
        public int process, maximum;
        public IntPtr cancelled;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Plane
    {
        public uint bytes, route;
        public int width, height, sourceWidth, sourceHeight;
        public IntPtr pixels;
        public uint setupUs, frameUs, copyUs, reserved;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int ReadFn(ref Request req, ref Plane frame);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void CloseFn(IntPtr window);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")]
    static extern bool FreeLibrary(IntPtr module);
    sealed class Plugin
    {
        public ReadFn Read;
        public CloseFn Close;
    }
    static readonly Lazy<Plugin> plugin = new Lazy<Plugin>(Open, true);
    static Plugin Open()
    {
        var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName);
        var module = IntPtr.Zero;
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
                var read = GetProcAddress(module, "RcFrameReadV1");
                var close = GetProcAddress(module, "RcFrameCloseV1");
                if (read == IntPtr.Zero || close == IntPtr.Zero)
                {
                    FreeLibrary(module);
                    return null;
                }
                return new Plugin
                {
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
    public static bool Enabled => !string.Equals(Environment.GetEnvironmentVariable("RCEASYCONTROL_CAPTURE"), "standard", StringComparison.OrdinalIgnoreCase) && plugin.Value != null;
    public static void Reset(IntPtr window)
    {
        if (plugin.IsValueCreated)
            plugin.Value?.Close(window);
    }
    internal static bool TryRead(Target target, bool exact, bool classic, bool burst, CancellationToken cancel, out Plane frame)
    {
        frame = new Plane { bytes = (uint)Marshal.SizeOf<Plane>() };
        if (!Enabled)
            return false;
        target.Check();
        cancel.ThrowIfCancellationRequested();
        var req = new Request
        {
            bytes = (uint)Marshal.SizeOf<Request>(),
            window = target.H,
            process = target.Pid,
            maximum = 1440,
            flags = (exact ? Exact : 0) | (classic ? Classic : 0) | (burst ? Burst : 0)
        };
        SafeWaitHandle handle = cancel.CanBeCanceled ? cancel.WaitHandle.SafeWaitHandle : null;
        bool held = false, accepted = false;
        try
        {
            if (handle != null)
            {
                handle.DangerousAddRef(ref held);
                req.cancelled = handle.DangerousGetHandle();
            }
            var hr = plugin.Value.Read(ref req, ref frame);
            cancel.ThrowIfCancellationRequested();
            if (hr == unchecked((int)0x80070005))
                throw new CaptureUnavailable("窗口已关闭或不允许采集画面。");
            if (hr != 0)
                return false;
            target.Check();
            if (frame.pixels == IntPtr.Zero || frame.sourceWidth < 1 || frame.sourceHeight < 1 ||
                (long)frame.sourceWidth * frame.sourceHeight > 32000000 || frame.width < 1 || frame.height < 1 ||
                frame.width > frame.sourceWidth || frame.height > frame.sourceHeight ||
                exact && (frame.width != frame.sourceWidth || frame.height != frame.sourceHeight))
                return false;
            accepted = true;
            return true;
        }
        finally
        {
            if (held)
                handle.DangerousRelease();
            if (!accepted && frame.pixels != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(frame.pixels);
                frame.pixels = IntPtr.Zero;
            }
        }
    }
}
