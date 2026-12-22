using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

static partial class GraphicsBridge
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int PreviewFn(IntPtr plane, IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int WatchFn(ref Request req, uint interval, uint duration, PreviewFn callback, IntPtr context);
    internal static bool CanWatch => Enabled && (Capabilities.features & 32) != 0 && plugin.Value.Watch != null;

    [StructLayout(LayoutKind.Sequential)]
    internal struct PreviewBox
    {
        public uint bytes;
        public int sourceWidth, sourceHeight, previewWidth, previewHeight, left, top, width, height;
        internal PreviewBox(View origin, Int32Rect area)
        {
            bytes = (uint)Marshal.SizeOf<PreviewBox>();
            sourceWidth = origin.sourceWidth;
            sourceHeight = origin.sourceHeight;
            previewWidth = origin.image.PixelWidth;
            previewHeight = origin.image.PixelHeight;
            left = area.X;
            top = area.Y;
            width = area.Width;
            height = area.Height;
            Desktop.Require(Valid, "实时观察范围无效。");
        }
        internal bool Valid => bytes == Marshal.SizeOf<PreviewBox>() && sourceWidth > 0 && sourceHeight > 0 &&
            sourceWidth <= 16384 && sourceHeight <= 16384 && (long)sourceWidth * sourceHeight <= 32000000 &&
            previewWidth <= sourceWidth && previewHeight <= sourceHeight && previewWidth <= 1440 && previewHeight <= 1440 &&
            previewWidth > 0 && previewHeight > 0 && width > 0 && height > 0 && left >= 0 && top >= 0 &&
            width <= previewWidth && height <= previewHeight && left <= previewWidth - width && top <= previewHeight - height;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int BoxWatchFn(ref Request req, ref PreviewBox region, uint interval, uint duration, PreviewFn callback, IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int PreviewPlaneFn(IntPtr plane, uint pitch, IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int WatchPlaneFn(ref Request req, IntPtr box, uint interval, uint duration, PreviewPlaneFn callback, IntPtr context);
    internal static bool CanWatchPlane => CanWatch && (Capabilities.features & 512) != 0 && plugin.Value.WatchPlane != null;
    internal static bool CanWatchBox => CanWatch && (Capabilities.features & 256) != 0 && plugin.Value.WatchBox != null;

    // This is a synchronous callback. A plane is borrowed only until the callback returns.
    // Any managed failure stops native observation before the exception is rethrown.
    internal static void Watch(Target target, int maximum, int interval, int duration, CancellationToken ct, Func<View, bool> publish, PreviewBox? tile = null)
    {
        Desktop.Require(CanWatch && maximum >= 128 && maximum <= 1440 && interval >= 33 && interval <= 2000 &&
            duration > 0 && duration <= 600000 && ct.CanBeCanceled && publish != null, "无法开启实时画面观察。");
        ct.ThrowIfCancellationRequested();
        target.Check();
        var box = tile.GetValueOrDefault();
        Desktop.Require(!tile.HasValue || CanWatchBox && box.Valid, "此观察范围不可用。");
        var start = Stopwatch.StartNew();
        using var capture = Lifetime.Enter(target.H, ct, out bool waited, duration);
        ct.ThrowIfCancellationRequested();
        if (capture == null)
            return;
        if (waited)
        {
            duration -= (int)start.ElapsedMilliseconds;
            if (duration <= 0)
                return;
            target.Check();
        }
        var req = new Request
        {
            bytes = (uint)Marshal.SizeOf<Request>(),
            window = target.H,
            process = target.Pid,
            maximum = maximum,
            flags = Burst
        };
        SafeWaitHandle handle = ct.WaitHandle.SafeWaitHandle;
        ExceptionDispatchInfo error = null;
        bool held = false;
        bool strided = CanWatchPlane;
        GCHandle pinned = default;
        int Receive(IntPtr ptr, uint pitch, IntPtr context)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                target.Check();
                Native.RequireVisibleFrame(target.H);
                if (ptr == IntPtr.Zero)
                {
                    Desktop.Require(pitch == 0, "观察检查参数无效。");
                    Desktop.CheckCapture(target, ct);
                    ct.ThrowIfCancellationRequested();
                    return 0;
                }
                var pixels = Marshal.PtrToStructure<Plane>(ptr);
                Desktop.Require(pixels.bytes == Marshal.SizeOf<Plane>() && pixels.pixels != IntPtr.Zero &&
                    (tile.HasValue ?
                        pixels.route == 7 && pixels.sourceWidth == box.sourceWidth && pixels.sourceHeight == box.sourceHeight &&
                        pixels.width == box.width && pixels.height == box.height :
                        ValidReadPlane(pixels, false, false, maximum, Int32Rect.Empty, 0, 0)) &&
                    pixels.sourceWidth >= 1 && pixels.sourceHeight >= 1 &&
                    pixels.sourceWidth <= 16384 && pixels.sourceHeight <= 16384 &&
                    (long)pixels.sourceWidth * pixels.sourceHeight <= 32000000 &&
                    pixels.width > 0 && pixels.height > 0 && pixels.width <= maximum && pixels.height <= maximum &&
                    pixels.width <= pixels.sourceWidth && pixels.height <= pixels.sourceHeight, "实时画面尺寸无效。");
                if (!strided)
                    pitch = checked((uint)pixels.width * 4);
                Desktop.Require(ValidPitch(pixels.width, pixels.height, pitch), "观察画面行距无效。");
                var view = Desktop.ReadView(target, true, ct, true);
                Desktop.Require(!view.truncated, Desktop.Incomplete);
                target.Check();
                Native.RequireVisibleFrame(target.H);
                ct.ThrowIfCancellationRequested();
                view.image = BitmapSource.Create(pixels.width, pixels.height, 96, 96, PixelFormats.Bgra32, null,
                    pixels.pixels, checked((pixels.height - 1) * (int)pitch + pixels.width * 4), (int)pitch);
                view.image.Freeze();
                view.token = null;
                view.frameRoute = pixels.route;
                view.sourceWidth = pixels.sourceWidth;
                view.sourceHeight = pixels.sourceHeight;
                view.setupUs = pixels.setupUs;
                view.frameUs = pixels.frameUs;
                view.copyUs = pixels.copyUs;
                ct.ThrowIfCancellationRequested();
                return publish(view) ? 0 : 1;
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
                return unchecked((int)0x80004004);
            }
        }
        PreviewPlaneFn planeCallback = Receive;
        PreviewFn callback = (ptr, context) => Receive(ptr, 0, context);
        try
        {
            handle.DangerousAddRef(ref held);
            req.cancelled = handle.DangerousGetHandle();
            using var native = Lifetime.EnterNative();
            int hr;
            if (strided)
            {
                if (tile.HasValue)
                    pinned = GCHandle.Alloc(box, GCHandleType.Pinned);
                hr = plugin.Value.WatchPlane(ref req, pinned.IsAllocated ? pinned.AddrOfPinnedObject() : IntPtr.Zero,
                    (uint)interval, (uint)duration, planeCallback, IntPtr.Zero);
            }
            else
                hr = tile.HasValue ?
                    plugin.Value.WatchBox(ref req, ref box, (uint)interval, (uint)duration, callback, IntPtr.Zero) :
                    plugin.Value.Watch(ref req, (uint)interval, (uint)duration, callback, IntPtr.Zero);
            ct.ThrowIfCancellationRequested();
            error?.Throw();
            if (hr == unchecked((int)0x80070005))
                throw new CaptureUnavailable("目标受到保护、最小化或已无法验证。实时观察已停止。");
            if (hr == unchecked((int)0x8000000B))
                throw new CaptureUnavailable("目标尺寸已变化。请重新开始实时观察。");
            if (hr == unchecked((int)0x800700AA))
                throw new CaptureUnavailable("已有任务正在观察同一窗口，请先停止该任务。");
            if (hr < 0)
                throw new CaptureUnavailable("实时观察已停止，可使用标准观察。 (0x" + hr.ToString("X8") + ")");
        }
        finally
        {
            if (held)
                handle.DangerousRelease();
            if (pinned.IsAllocated)
                pinned.Free();
            GC.KeepAlive(planeCallback);
            GC.KeepAlive(callback);
        }
    }
}

sealed partial class Session
{
    // A live preview has no action token. Every operation needs an independent fresh read.
    internal async Task Stream(int maximum, int intervalMs, int durationMs, Func<Frame, bool> publish, CancellationToken ct)
    {
        Desktop.Require(Picture && publish != null, "实时观察需要画面授权。");
        using (var op = new Operation(this, null, false, ct))
        {
            await Task.Factory.StartNew(() =>
            {
                op.Check();
                var clock = Stopwatch.StartNew();
                Frame previous = null;
                GraphicsBridge.Watch(Target, maximum, intervalMs, durationMs, op.Token, view =>
                {
                    op.Check();
                    var frame = new Frame { View = view, Elapsed = clock.ElapsedMilliseconds };
                    frame.Compare(previous);
                    frame.MarkPosition();
                    view.token = null;
                    op.Check();
                    bool more = publish(frame);
                    op.Check();
                    previous = frame;
                    clock.Restart();
                    return more;
                });
            }, op.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            op.Check();
        }
    }

    internal static Int32Rect RegionOf(Frame expected, Int32Rect box)
    {
        var v = expected?.View;
        Desktop.Require(v?.image != null && v.crop == Int32Rect.Empty && v.sourceWidth > 0 && v.sourceHeight > 0,
            "请先读取完整窗口画面，再指定局部区域。");
        int w = v.image.PixelWidth, h = v.image.PixelHeight;
        Desktop.Require(box.X >= 0 && box.Y >= 0 && box.Width > 0 && box.Height > 0 &&
            box.Width <= w && box.Height <= h && box.X <= w - box.Width && box.Y <= h - box.Height, "区域超出窗口画面范围。");
        int left = (int)((long)box.X * v.sourceWidth / w);
        int top = (int)((long)box.Y * v.sourceHeight / h);
        int right = (int)(((long)(box.X + box.Width) * v.sourceWidth + w - 1) / w);
        int bottom = (int)(((long)(box.Y + box.Height) * v.sourceHeight + h - 1) / h);
        return new Int32Rect(left, top, right - left, bottom - top);
    }

    const int DetailPreviewSide = 1440;
    const int DetailOcrSide = 4096;
    const int DetailOcrPixels = 9000000;

    internal async Task<Frame> Detail(Frame expected, Int32Rect selection, bool ocr, CancellationToken ct,
        bool readOriginalForOcr = false)
    {
        Desktop.Require(Picture && (!ocr || Ocr), "未授权读取局部画面或识别文字。");
        using (var op = new Operation(this, expected, true, ct))
        {
            var area = RegionOf(expected, selection);
            var watch = Stopwatch.StartNew();
            var old = expected.View;
            Desktop.Require(old.target == Target && DateTime.UtcNow - old.created < TimeSpan.FromMinutes(2), "请先重新读取窗口。");
            bool original = ocr && readOriginalForOcr;
            if (original)
                Desktop.Require(Math.Max(area.Width, area.Height) <= DetailOcrSide &&
                    (long)area.Width * area.Height <= DetailOcrPixels, "选区过大，请框选更小的文字区域。");
            var result = await Task.Run(() =>
            {
                op.Check();
                var f = new Frame { View = old };
                if (original)
                {
                    Target.Check();
                    CheckDetailPosition(f, expected.Bounds);
                }
                var v = Desktop.Scan(Target, true, op.Token, exact: original, maximum: DetailPreviewSide,
                    region: area, expectedWidth: old.sourceWidth, expectedHeight: old.sourceHeight);
                f.View = v;
                CheckDetailPosition(f, expected.Bounds);
                if (original)
                {
                    ReadOriginalDetailText(f, Language, op.Token);
                    Desktop.CheckCapture(Target, op.Token);
                    Native.RequireVisibleFrame(Target.H);
                    CheckDetailPosition(f, expected.Bounds);
                }
                else if (ocr)
                    f.Text = LocalOcr.Read(v.image, Language, op.Token);
                Target.Check();
                op.Check();
                f.Elapsed = watch.ElapsedMilliseconds;
                return f;
            }, op.Token).ConfigureAwait(false);
            return op.Publish(result, expected);
        }
    }

    static void CheckDetailPosition(Frame frame, Rect expected)
    {
        frame.Bounds = Rect.Empty;
        frame.MarkPosition();
        Desktop.Require(!expected.IsEmpty && frame.Bounds == expected &&
            frame.Bounds.Width > 0 && frame.Bounds.Height > 0, "原窗口位置已变化，请重新框选。");
    }

    internal static void ReadOriginalDetailText(Frame frame, string language, CancellationToken ct)
    {
        var view = frame.View;
        var input = view.image;
        view.image = DetailPreview(input, ct);
        view.token = null;
        frame.Text = LocalOcr.Read(input, language, ct, (view.image.PixelWidth, view.image.PixelHeight));
    }

    static BitmapSource DetailPreview(BitmapSource input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BitmapSource preview = input;
        int longest = Math.Max(input.PixelWidth, input.PixelHeight);
        if (longest > DetailPreviewSide)
        {
            double scale = (double)DetailPreviewSide / longest;
            preview = new TransformedBitmap(input, new ScaleTransform(
                Math.Max(scale, 1.0 / input.PixelWidth), Math.Max(scale, 1.0 / input.PixelHeight)));
        }
        else if (!(input is CroppedBitmap))
            return input; // RCG 已复制选区像素。

        // 解除预览对原始像素的引用，包括标准采集裁切前的整窗位图。
        int width = preview.PixelWidth, height = preview.PixelHeight, stride = width * 4;
        var pixels = new byte[stride * height];
        preview.CopyPixels(pixels, stride, 0);
        ct.ThrowIfCancellationRequested();
        var detached = BitmapSource.Create(width, height, preview.DpiX, preview.DpiY, preview.Format, null, pixels, stride);
        detached.Freeze();
        return detached;
    }

    internal async Task<Frame> WaitChange(Frame expected, Int32Rect? selection, int timeoutMs, CancellationToken ct)
    {
        Desktop.Require(Picture && timeoutMs >= 0 && timeoutMs <= 15000, "请授权画面并选择 0 到 15000 毫秒的等待时长。");
        using (var op = new Operation(this, expected, true, ct))
        {
            var before = expected.View;
            Desktop.Require(before.target == Target && before.image != null && before.crop == Int32Rect.Empty,
                "请先读取完整窗口画面。");
            if (selection.HasValue)
                RegionOf(expected, selection.Value);
            var clock = Stopwatch.StartNew();
            int pause = 45;
            // An ordinary read handles changes which were already present. After
            // that, use arrival events instead of waiting out a 400 ms timer.
            // Only compare like-for-like images. A classic form, the CPU-scaled
            // exact path and the Windows fallback use different rasterizers.
            bool events = GraphicsBridge.CanWatch && timeoutMs >= 180 &&
                (before.frameRoute == 1 || before.frameRoute == 2 || before.frameRoute == 4) &&
                !(before.image is TransformedBitmap);
            int falseStarts = 0;
            for (; ; )
            {
                op.Check();
                var f = await ReadFresh(true, false, op.Token, expected.PointGrant).ConfigureAwait(false);
                Desktop.Require(f.Bounds == expected.Bounds && before.sourceWidth == f.View.sourceWidth &&
                    before.sourceHeight == f.View.sourceHeight, "窗口尺寸或位置已改变，请重新读取。");
                var result = VisualDelta.Compare(before.image, f.View.image, selection, cancel: op.Token);
                if (result.Changed)
                {
                    f.Difference = result;
                    f.Elapsed = clock.ElapsedMilliseconds;
                    return op.Publish(f, expected);
                }
                if (clock.ElapsedMilliseconds >= timeoutMs)
                    throw new TimeoutException("等待结束，未检测到明显画面变化。未再次发送操作。");
                int remaining = timeoutMs - (int)clock.ElapsedMilliseconds;
                if (events && remaining >= 90 && f.View.frameRoute == before.frameRoute && falseStarts < 3)
                {
                    // Preview pixels have no operation token. A signal can only
                    // request another independent read through the usual checks.
                    bool signalled = await WaitForPixels(op, expected, selection, clock, timeoutMs).ConfigureAwait(false);
                    op.Check();
                    if (!signalled)
                        throw new TimeoutException("等待结束，未检测到明显画面变化。未再次发送操作。");
                    falseStarts++;
                    continue;
                }
                await Task.Delay((int)Math.Min(pause, Math.Max(1, remaining)), op.Token).ConfigureAwait(false);
                pause = Math.Min(400, pause * 2);
            }
        }
    }
    async Task<bool> WaitForPixels(Operation op, Frame expected, Int32Rect? selection, Stopwatch elapsed, int timeoutMs)
    {
        return await Task.Factory.StartNew(() =>
        {
            op.Check();
            int remaining = timeoutMs - (int)elapsed.ElapsedMilliseconds;
            if (remaining < 1)
                return false;
            var before = expected.View;
            bool changed = false;
            // A tile is sampled at the full preview's pixel centers. Only the
            // selected pixels cross to CPU memory. Always confirm changes by
            // making an independent authorized read of the complete window.
            GraphicsBridge.PreviewBox? tile = null;
            BitmapSource reference = before.image;
            if (selection.HasValue && GraphicsBridge.CanWatchBox &&
                (long)selection.Value.Width * selection.Value.Height < (long)reference.PixelWidth * reference.PixelHeight)
            {
                tile = new GraphicsBridge.PreviewBox(before, selection.Value);
                reference = new CroppedBitmap(before.image, selection.Value);
                reference.Freeze();
            }
            GraphicsBridge.Watch(Target, 1440, 33, remaining, op.Token, view =>
            {
                op.Check();
                view.token = null;
                var sample = new Frame { View = view };
                sample.MarkPosition();
                Desktop.Require(!sample.Bounds.IsEmpty && sample.Bounds == expected.Bounds &&
                    view.sourceWidth == before.sourceWidth && view.sourceHeight == before.sourceHeight &&
                    view.image.PixelWidth == reference.PixelWidth && view.image.PixelHeight == reference.PixelHeight,
                    "窗口尺寸或位置已改变，请重新读取。");
                Activity.RecordPhase(ActivityJournal.PhaseKind.Graphics, TimeSpan.FromTicks(view.copyUs * 10L), true);
                changed = VisualDelta.Compare(reference, view.image, tile.HasValue ? null : selection, cancel: op.Token).Changed;
                op.Check();
                return !changed;
            }, tile);
            return changed;
        }, op.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
    }
}
