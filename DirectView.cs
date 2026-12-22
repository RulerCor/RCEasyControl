using System;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static partial class GraphicsBridge
{
    internal static bool CanVisit => Enabled && (plugin.Value.Features.features & 64) != 0 && plugin.Value.Visit != null;

    // 以预览为弱键，绑定同次采集的不可变原图。
    static readonly ConditionalWeakTable<BitmapSource, ExactPixels> originals =
        new ConditionalWeakTable<BitmapSource, ExactPixels>();
    internal static bool TryOriginal(BitmapSource preview, out ExactPixels full) =>
        originals.TryGetValue(preview, out full);

    // 在借用映射有效期间复制两个平面，由托管端持有副本。
    internal static BitmapSource TryVisit(Target t, bool exact, bool classic, bool burst, CancellationToken token,
        int maximum, Int32Rect region, int expectedWidth, int expectedHeight, out Plane metadata)
    {
        metadata = new Plane { bytes = (uint)Marshal.SizeOf<Plane>() };
        if (!CanVisit)
            return null;
        bool crop = region != Int32Rect.Empty;
        if (maximum < 128 || maximum > 1440 || crop &&
            (region.X < 0 || region.Y < 0 || region.Width < 1 || region.Height < 1 || expectedWidth < 1 || expectedHeight < 1 ||
            expectedWidth > 16384 || expectedHeight > 16384 || (long)expectedWidth * expectedHeight > 32000000 ||
            region.Width > expectedWidth || region.Height > expectedHeight || region.X > expectedWidth - region.Width || region.Y > expectedHeight - region.Height))
            throw new ArgumentOutOfRangeException("region");
        t.Check();
        token.ThrowIfCancellationRequested();
        var request = new Request
        {
            bytes = (uint)Marshal.SizeOf<Request>(),
            window = t.H,
            process = t.Pid,
            maximum = maximum,
            flags = (exact ? Exact : 0) | (classic ? Classic : 0) | (burst ? Burst : 0),
            left = region.X,
            top = region.Y,
            width = region.Width,
            height = region.Height,
            expectedWidth = crop ? expectedWidth : 0,
            expectedHeight = crop ? expectedHeight : 0
        };
        bool pair = exact && !crop && plugin.Value.Pair != null && (plugin.Value.Features.features & 128) != 0;
        BitmapSource image = null, preview = null;
        ExactPixels original = null;
        Plane observed = default;
        int count = 0;
        var handle = token.CanBeCanceled ? token.WaitHandle.SafeWaitHandle : null;
        bool held = false;
        Exception fault = null;
        BorrowFn visit = (ref Plane f, uint pitch, IntPtr context) =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                int sw = f.sourceWidth, sh = f.sourceHeight, w = f.width, h = f.height;
                int rw = crop ? region.Width : sw, rh = crop ? region.Height : sh;
                bool second = ++count == 2 && pair;
                bool full = exact && !second;
                if ((count != 1 && !second) || f.bytes != Marshal.SizeOf<Plane>() || f.pixels == IntPtr.Zero ||
                    sw < 1 || sh < 1 || sw > 16384 || sh > 16384 || (long)sw * sh > 32000000 ||
                    w < 1 || h < 1 || w > rw || h > rh || pitch < w * 4 || pitch > 131072 ||
                    (long)pitch * h > int.MaxValue || f.route == 0 || f.route > 6 || crop != (f.route == 5 || f.route == 6) ||
                    crop && (expectedWidth != sw || expectedHeight != sh) ||
                    f.route == 3 && !classic || full && (f.route != (crop ? 5u : 1u) || w != rw || h != rh) ||
                    second && (observed.sourceWidth != sw || observed.sourceHeight != sh || Math.Max(rw, rh) <= maximum ||
                        f.route != 2 && f.route != 4 || Math.Abs((long)w * rh - (long)h * rw) > Math.Max(rw, rh)) ||
                    !full && Math.Max(w, h) != Math.Min(maximum, Math.Max(rw, rh)))
                    return unchecked((int)0x80070057);
                if (pair && full && Math.Max(w, h) > maximum)
                    original = ExactPixels.CopyFrom(f.pixels, (int)pitch, w, h);
                else
                {
                    var copy = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, f.pixels, checked((h - 1) * (int)pitch + w * 4), (int)pitch);
                    copy.Freeze();
                    if (second)
                    {
                        preview = copy;
                        return 0;
                    }
                    image = copy;
                }
                observed = f;
                observed.pixels = IntPtr.Zero;
                return 0;
            }
            catch (Exception e) { fault = e; return unchecked((int)0x80004004); }
        };
        try
        {
            if (handle != null)
            {
                handle.DangerousAddRef(ref held);
                request.cancelled = handle.DangerousGetHandle();
            }
            var read = pair ? plugin.Value.Pair : plugin.Value.Visit;
            using var native = Lifetime.EnterNative();
            int hr = read(ref request, ref metadata, visit, IntPtr.Zero);
            token.ThrowIfCancellationRequested();
            if (fault != null)
                throw new CaptureUnavailable("无法建立窗口画面。");
            if (hr == unchecked((int)0x80070005))
                throw new CaptureUnavailable("窗口已关闭或不允许采集。");
            if (crop && hr == unchecked((int)0x8000000B))
                throw new CaptureUnavailable("窗口尺寸已变化，请重新读取。");
            bool shouldScale = pair && Math.Max(observed.sourceWidth, observed.sourceHeight) > maximum;
            if (hr != 0 || count != (shouldScale ? 2 : 1) || (preview != null) != shouldScale || (shouldScale ? original == null : image == null) ||
                metadata.pixels != IntPtr.Zero || metadata.bytes != observed.bytes ||
                metadata.sourceWidth != observed.sourceWidth || metadata.sourceHeight != observed.sourceHeight ||
                metadata.width != observed.width || metadata.height != observed.height || metadata.route != observed.route)
                return null;
            t.Check();
            if (preview == null)
                return image;
            originals.Add(preview, original);
            return preview;
        }
        finally
        {
            if (held)
                handle.DangerousRelease();
            GC.KeepAlive(visit);
        }
    }
}

// 不可变 BGRA32 原图，支持紧凑平面和已冻结的位图。
internal sealed class ExactPixels
{
    readonly byte[] pixels;
    readonly int stride;
    readonly BitmapSource bitmap;

    internal int PixelWidth
    {
        get;
    }
    internal int PixelHeight
    {
        get;
    }

    internal ExactPixels(BitmapSource bitmap)
    {
        if (!bitmap.IsFrozen || bitmap.Format != PixelFormats.Bgra32)
            throw new ArgumentException("原图必须是冻结的 BGRA32 位图。", nameof(bitmap));
        this.bitmap = bitmap;
        PixelWidth = bitmap.PixelWidth;
        PixelHeight = bitmap.PixelHeight;
    }

    ExactPixels(int width, int height)
    {
        PixelWidth = width;
        PixelHeight = height;
        stride = checked(width * 4);
        pixels = new byte[checked(stride * height)];
    }

    // 调用方在映射有效期间验证尺寸、可读跨度与行距。
    internal static ExactPixels CopyFrom(IntPtr source, int pitch, int width, int height)
    {
        var frame = new ExactPixels(width, height);
        if (pitch == frame.stride)
            Marshal.Copy(source, frame.pixels, 0, frame.pixels.Length);
        else
            for (int y = 0; y < height; y++)
                Marshal.Copy(IntPtr.Add(source, y * pitch), frame.pixels, y * frame.stride, frame.stride);
        return frame;
    }

    internal void CopyPixels(Int32Rect area, byte[] destination, int destinationStride, int offset)
    {
        if (area.X < 0 || area.Y < 0 || area.Width < 1 || area.Height < 1 ||
            area.Width > PixelWidth || area.Height > PixelHeight ||
            area.X > PixelWidth - area.Width || area.Y > PixelHeight - area.Height)
            throw new ArgumentOutOfRangeException(nameof(area));
        if (destination == null)
            throw new ArgumentNullException(nameof(destination));
        int rowBytes = area.Width * 4;
        if (destinationStride < rowBytes || offset < 0 ||
            offset + (long)destinationStride * (area.Height - 1) + rowBytes > destination.Length)
            throw new ArgumentOutOfRangeException(nameof(destination));
        if (bitmap != null)
        {
            bitmap.CopyPixels(area, destination, destinationStride, offset);
            return;
        }
        int start = area.Y * stride + area.X * 4;
        if (rowBytes == stride && destinationStride == stride)
            Buffer.BlockCopy(pixels, start, destination, offset, rowBytes * area.Height);
        else
            for (int y = 0; y < area.Height; y++)
                Buffer.BlockCopy(pixels, start + y * stride, destination, offset + y * destinationStride, rowBytes);
    }
}
