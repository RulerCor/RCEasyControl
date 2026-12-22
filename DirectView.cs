using System;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static partial class GraphicsBridge
{
    internal static bool CanVisit => Enabled && (plugin.Value.Features.features & VisitCapability) != 0 && plugin.Value.Visit != null;
    static bool CanBorrow(Plugin loaded) => loaded.VisitRetry.Ready &&
        (loaded.Features.features & VisitCapability) != 0 && loaded.Visit != null;

    // 以预览为弱键，绑定同次采集的不可变原图。
    static readonly ConditionalWeakTable<BitmapSource, ExactPixels> originals =
        new ConditionalWeakTable<BitmapSource, ExactPixels>();
    internal static bool TryOriginal(BitmapSource preview, out ExactPixels full) =>
        originals.TryGetValue(preview, out full);

    // 在借用映射有效期间复制两个平面，由托管端持有副本。
    internal static BitmapSource TryVisit(Target t, bool exact, bool classic, bool burst, CancellationToken token,
        int maximum, Int32Rect region, int expectedWidth, int expectedHeight, out Plane metadata)
    {
        ValidateReadRequest(maximum, region, expectedWidth, expectedHeight);
        if (maximum > 1440)
            throw new ArgumentOutOfRangeException(nameof(maximum));
        token.ThrowIfCancellationRequested();
        metadata = default;
        if (!Enabled)
            return null;

        var loaded = plugin.Value;
        bool crop = region != Int32Rect.Empty;
        if (loaded.DeviceRetry.Ready && CanPair(loaded, exact, crop))
        {
            var image = BorrowFrame(loaded, t, exact, classic: false, burst, token, maximum, region,
                expectedWidth, expectedHeight, pair: true, out metadata);
            if (image != null)
                return image;
        }
        if (!loaded.DeviceRetry.Ready || !CanBorrow(loaded))
            return null;

        return BorrowFrame(loaded, t, exact, CanUseClassic(loaded, classic, exact, crop), burst, token,
            maximum, region, expectedWidth, expectedHeight, pair: false, out metadata);
    }

    static BitmapSource BorrowFrame(Plugin loaded, Target t, bool exact, bool classic, bool burst, CancellationToken token,
        int maximum, Int32Rect region, int expectedWidth, int expectedHeight, bool pair, out Plane metadata)
    {
        metadata = default;
        bool crop = region != Int32Rect.Empty;
        string entry = pair ? "Pair" : "Visit";
        t.Check();
        token.ThrowIfCancellationRequested();
        var formFlags = FormFlags(loaded, classic, maximum);
        var request = new Request
        {
            bytes = (uint)Marshal.SizeOf<Request>(),
            window = t.H,
            process = t.Pid,
            maximum = maximum,
            flags = (exact ? Exact : 0) | formFlags | (burst ? Burst : 0),
            left = region.X,
            top = region.Y,
            width = region.Width,
            height = region.Height,
            expectedWidth = crop ? expectedWidth : 0,
            expectedHeight = crop ? expectedHeight : 0
        };
        BitmapSource image = null, preview = null;
        ExactPixels original = null;
        Plane observed = default;
        int count = 0;
        var handle = token.CanBeCanceled ? token.WaitHandle.SafeWaitHandle : null;
        bool held = false;
        Exception fault = null;
        bool invalid = false;
        BorrowFn visit = (ref Plane f, uint pitch, IntPtr context) =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                int sw = f.sourceWidth, sh = f.sourceHeight, w = f.width, h = f.height;
                bool second = ++count == 2 && pair;
                bool full = exact && !second;
                if (invalid || fault != null || (count != 1 && !second) ||
                    !ValidReadPlane(f, full, classic, maximum, region, expectedWidth, expectedHeight, (formFlags & ScaleForm) != 0) ||
                    !ValidPitch(w, h, pitch) ||
                    second && (observed.sourceWidth != sw || observed.sourceHeight != sh || Math.Max(sw, sh) <= maximum))
                {
                    invalid = true;
                    return unchecked((int)0x80070057);
                }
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
            var read = pair ? loaded.Pair : loaded.Visit;
            using var native = Lifetime.EnterNative();
            var returned = new Plane { bytes = (uint)Marshal.SizeOf<Plane>() };
            int hr = read(ref request, ref returned, visit, IntPtr.Zero);
            token.ThrowIfCancellationRequested();
            if (fault != null)
                throw new CaptureUnavailable("无法建立 RCG " + entry + " 窗口画面：" + fault.Message);
            if (invalid)
                throw InvalidFrame(entry, hr);
            if (hr != 0)
            {
                if (count != 0)
                    throw ReadFailure(entry, hr, crop);
                CheckReadFailure(loaded, pair ? loaded.PairRetry : loaded.VisitRetry, entry, hr, returned, crop, t, token);
                return null;
            }
            bool shouldScale = pair && Math.Max(observed.sourceWidth, observed.sourceHeight) > maximum;
            if (count != (shouldScale ? 2 : 1) || (preview != null) != shouldScale || (shouldScale ? original == null : image == null) ||
                returned.pixels != IntPtr.Zero || returned.bytes != observed.bytes || returned.reserved != 0 ||
                returned.sourceWidth != observed.sourceWidth || returned.sourceHeight != observed.sourceHeight ||
                returned.width != observed.width || returned.height != observed.height || returned.route != observed.route)
                throw InvalidFrame(entry, hr);
            t.Check();
            token.ThrowIfCancellationRequested();
            if (preview != null)
                originals.Add(preview, original);
            metadata = returned;
            return preview ?? image;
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
