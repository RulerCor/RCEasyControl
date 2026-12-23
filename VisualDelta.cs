using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// 画面差异仅供观察和提示。授权与动作仍须使用会话自身的校验。
internal static class VisualDelta
{
    const int MaxSide = 16384;
    const int MaxPixels = 32000000;
    const int ScratchBytes = 64 * 1024;
    const int MinimumStripComparisonBytes = 128;
    const int MinimumRowComparisonBytes = 512;
    static readonly Options Defaults = new Options();
    static readonly IReadOnlyList<Block> NoBlocks = Array.AsReadOnly(Array.Empty<Block>());
    [ThreadStatic] static Scratch cachedScratch;

    [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int memcmp(IntPtr first, IntPtr second, UIntPtr length);

    internal sealed class Options
    {
        internal int BrightnessTolerance
        {
            get;
        }
        internal int ColorTolerance
        {
            get;
        }
        internal int MinimumChangedPixels
        {
            get;
        }
        internal double MinimumChangedFraction
        {
            get;
        }
        internal int BlockSize
        {
            get;
        }

        internal Options(int brightnessTolerance = 12, int colorTolerance = 16,
            int minimumChangedPixels = 4, double minimumChangedFraction = 0, int blockSize = 0)
        {
            if (brightnessTolerance < 0 || brightnessTolerance > 255)
                throw new ArgumentOutOfRangeException(nameof(brightnessTolerance), "亮度及不透明度容差须在 0 到 255 之间。");
            if (colorTolerance < 0 || colorTolerance > 510)
                throw new ArgumentOutOfRangeException(nameof(colorTolerance), "颜色容差须在 0 到 510 之间。");
            if (minimumChangedPixels < 1 || minimumChangedPixels > MaxPixels)
                throw new ArgumentOutOfRangeException(nameof(minimumChangedPixels), "变化像素下限超出范围。");
            if (!(minimumChangedFraction >= 0 && minimumChangedFraction <= 1))
                throw new ArgumentOutOfRangeException(nameof(minimumChangedFraction), "变化比例下限须在 0 到 1 之间。");
            if (blockSize != 0 && (blockSize < 32 || blockSize > 1024))
                throw new ArgumentOutOfRangeException(nameof(blockSize), "分块边长须在 32 到 1024 像素之间，0 表示关闭分块。");
            BrightnessTolerance = brightnessTolerance;
            ColorTolerance = colorTolerance;
            MinimumChangedPixels = minimumChangedPixels;
            MinimumChangedFraction = minimumChangedFraction;
            BlockSize = blockSize;
        }
    }

    internal readonly struct Block
    {
        internal Int32Rect Region
        {
            get;
        }
        internal int ChangedPixels
        {
            get;
        }

        internal Block(Int32Rect region, int changedPixels)
        {
            Region = region;
            ChangedPixels = changedPixels;
        }
    }

    internal sealed class Result
    {
        internal Int32Rect Region
        {
            get;
        }
        internal Int32Rect Bounds
        {
            get;
        }
        internal int ChangedPixels
        {
            get;
        }
        internal double ChangedFraction
        {
            get;
        }
        internal bool Changed
        {
            get;
        }
        internal IReadOnlyList<Block> Blocks
        {
            get;
        }

        internal Result(Int32Rect region, Int32Rect bounds, int changedPixels,
            IReadOnlyList<Block> blocks, Options options)
        {
            Region = region;
            Bounds = bounds;
            ChangedPixels = changedPixels;
            ChangedFraction = (double)changedPixels / ((long)region.Width * region.Height);
            Changed = changedPixels >= options.MinimumChangedPixels && ChangedFraction >= options.MinimumChangedFraction;
            Blocks = blocks;
        }
    }

    internal static Result Compare(BitmapSource before, BitmapSource after, Int32Rect? roi = null,
        Options options = null, CancellationToken cancel = default)
    {
        Scan(before, after, roi, options, cancel, true, out var summary);
        return summary;
    }

    internal static bool HasChanged(BitmapSource before, BitmapSource after, Int32Rect? roi = null,
        Options options = null, CancellationToken cancel = default) =>
        Scan(before, after, roi, options, cancel, false, out _);

    static bool Scan(BitmapSource before, BitmapSource after, Int32Rect? roi, Options options, CancellationToken cancel,
        bool summarize, out Result summary)
    {
        summary = null;
        cancel.ThrowIfCancellationRequested();
        CheckFrame(before, nameof(before));
        CheckFrame(after, nameof(after));
        if (before.PixelWidth != after.PixelWidth || before.PixelHeight != after.PixelHeight)
            throw new ArgumentException("两幅画面的像素尺寸必须一致。", nameof(after));
        if (before.DpiX != after.DpiX || before.DpiY != after.DpiY)
            throw new ArgumentException("两幅画面的横向和纵向 DPI 必须分别一致。", nameof(after));
        var region = Clip(roi, before.PixelWidth, before.PixelHeight);
        options = options ?? Defaults;
        if (ReferenceEquals(before, after))
        {
            if (summarize) summary = new Result(region, Int32Rect.Empty, 0, NoBlocks, options);
            return false;
        }

        var first = new Pixels(before);
        var second = new Pixels(after);
        int stride = region.Width * 4;
        int rows = Math.Min(region.Height, ScratchBytes / stride);
        int length = stride * rows;
        // 自定义 CopyPixels 可持有传入的数组，因此仅 WPF 自带的像素源可复用缓冲。
        var wpfAssembly = typeof(BitmapSource).Assembly;
        bool reuse = first.Source.GetType().Assembly == wpfAssembly && second.Source.GetType().Assembly == wpfAssembly;
        var scratch = RentScratch(length, reuse);
        byte[] a = scratch.First, b = scratch.Second;
        int count = 0, left = region.Width, right = -1, top = -1, bottom = -1;
        int size = summarize ? options.BlockSize : 0;
        long area = (long)region.Width * region.Height;
        int columns = size == 0 ? 0 : (region.Width + size - 1) / size;
        int blockCount = size == 0 ? 0 : columns * ((region.Height + size - 1) / size);
        int[] blockCounts = null;
        int dirtyBlocks = 0;
        int brightness = options.BrightnessTolerance, color = options.ColorTolerance;
        bool compareStrips = first.Straight && second.Straight && length >= MinimumStripComparisonBytes;
        bool compareRows = compareStrips && stride >= MinimumRowComparisonBytes;
        GCHandle pinA = default, pinB = default;
        Int32Rect bounds;
        IReadOnlyList<Block> blocks;
        try
        {
            IntPtr bytesA = IntPtr.Zero, bytesB = IntPtr.Zero;
            if (compareStrips)
            {
                pinA = GCHandle.Alloc(a, GCHandleType.Pinned);
                pinB = GCHandle.Alloc(b, GCHandleType.Pinned);
                bytesA = pinA.AddrOfPinnedObject();
                bytesB = pinB.AddrOfPinnedObject();
            }
            for (int start = 0; start < region.Height; start += rows)
            {
                cancel.ThrowIfCancellationRequested();
                int height = Math.Min(rows, region.Height - start);
                var strip = new Int32Rect(region.X, region.Y + start, region.Width, height);
                first.Source.CopyPixels(strip, a, stride, 0);
                cancel.ThrowIfCancellationRequested();
                second.Source.CopyPixels(strip, b, stride, 0);
                // 最后一条可能较短。只比较本次复制的字节。
                if (compareStrips && a[0] == b[0] && memcmp(bytesA, bytesB, (UIntPtr)(uint)(height * stride)) == 0)
                    continue;
                if (blockCounts == null && size != 0)
                    blockCounts = scratch.GetBlockCounts(blockCount);
                for (int row = 0; row < height; row++)
                {
                    int offset = row * stride;
                    if (compareRows && height > 1 && a[offset] == b[offset] &&
                        memcmp(IntPtr.Add(bytesA, offset), IntPtr.Add(bytesB, offset), (UIntPtr)(uint)stride) == 0)
                        continue;
                    int y = start + row;
                    int blockRow = blockCounts == null ? 0 : (y / size) * columns;
                    int rowLeft = region.Width, rowRight = -1;
                    for (int x = 0; x < region.Width; x++, offset += 4)
                    {
                        if (!PixelChanged(a, b, offset, first, second, brightness, color))
                            continue;
                        count++;
                        rowLeft = Math.Min(rowLeft, x);
                        rowRight = x;
                        if (blockCounts != null && blockCounts[blockRow + x / size]++ == 0)
                            dirtyBlocks++;
                    }
                    if (rowRight < 0)
                        continue;
                    left = Math.Min(left, rowLeft);
                    right = Math.Max(right, rowRight);
                    if (top < 0)
                        top = y;
                    bottom = y;
                }
                if (!summarize && count >= options.MinimumChangedPixels &&
                    (double)count / area >= options.MinimumChangedFraction)
                {
                    cancel.ThrowIfCancellationRequested();
                    return true;
                }
            }

            bounds = count == 0 ? Int32Rect.Empty :
                new Int32Rect(region.X + left, region.Y + top, right - left + 1, bottom - top + 1);
            blocks = MakeBlocks(region, size, columns, blockCounts, dirtyBlocks);
        }
        finally
        {
            if (pinB.IsAllocated)
                pinB.Free();
            if (pinA.IsAllocated)
                pinA.Free();
            // 池中未使用的后缀保持上次归还时的零值。
            Array.Clear(a, 0, length);
            Array.Clear(b, 0, length);
            if (blockCounts != null)
                Array.Clear(blockCounts, 0, blockCount);
            if (reuse)
                cachedScratch = scratch;
        }
        cancel.ThrowIfCancellationRequested();
        if (summarize) summary = new Result(region, bounds, count, blocks, options);
        return summary?.Changed ?? false;
    }

    static Scratch RentScratch(int length, bool reuse)
    {
        if (!reuse)
            return new Scratch(length);
        var scratch = cachedScratch;
        cachedScratch = null;
        if (scratch != null && scratch.First.Length >= length)
            return scratch;

        // 按容量增长，尺寸或 ROI 小幅变化时可继续使用已分配的缓冲。
        int capacity = 4096;
        while (capacity < length)
            capacity *= 2;
        return new Scratch(capacity);
    }

    sealed class Scratch
    {
        internal readonly byte[] First, Second;
        int[] blockCounts;

        internal Scratch(int capacity)
        {
            First = new byte[capacity];
            Second = new byte[capacity];
        }

        internal int[] GetBlockCounts(int length)
        {
            if (blockCounts == null || blockCounts.Length < length)
                blockCounts = new int[length];
            return blockCounts;
        }
    }

    static void CheckFrame(BitmapSource image, string parameter)
    {
        if (image == null)
            throw new ArgumentNullException(parameter, "需要一幅内存画面。");
        if (!image.CheckAccess())
            throw new ArgumentException("跨线程比较前，请在所属线程冻结画面。", parameter);
        int width = image.PixelWidth, height = image.PixelHeight;
        if (width < 1 || height < 1 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels)
            throw new ArgumentException("画面尺寸须为正，每边最多 16384 像素，总面积最多 3200 万像素。", parameter);
        if (!(image.DpiX > 0 && image.DpiY > 0) || double.IsInfinity(image.DpiX) || double.IsInfinity(image.DpiY))
            throw new ArgumentException("两个方向的 DPI 都须为有限正数。", parameter);
    }

    static Int32Rect Clip(Int32Rect? roi, int width, int height)
    {
        if (!roi.HasValue)
            return new Int32Rect(0, 0, width, height);
        var requested = roi.Value;
        int x = Math.Max(0, requested.X), y = Math.Max(0, requested.Y);
        long right = Math.Min(width, (long)requested.X + requested.Width);
        long bottom = Math.Min(height, (long)requested.Y + requested.Height);
        if (requested.Width <= 0 || requested.Height <= 0 || right <= x || bottom <= y)
            throw new ArgumentOutOfRangeException(nameof(roi), "比较区域须为正面积，且与画面相交。");
        return new Int32Rect(x, y, (int)(right - x), (int)(bottom - y));
    }

    sealed class Pixels
    {
        internal readonly BitmapSource Source;
        internal readonly bool Opaque, Straight;

        internal Pixels(BitmapSource source)
        {
            var format = source.Format;
            Opaque = format == PixelFormats.Bgr32;
            Straight = format == PixelFormats.Bgra32;
            Source = Opaque || Straight || format == PixelFormats.Pbgra32 ? source :
                new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        }
    }

    static bool PixelChanged(byte[] a, byte[] b, int i, Pixels first, Pixels second, int brightness, int color)
    {
        int alphaA = first.Opaque ? 255 : a[i + 3];
        int alphaB = second.Opaque ? 255 : b[i + 3];
        int alpha = alphaB - alphaA;
        if (alpha > brightness || alpha < -brightness)
            return true;

        // 先按不透明度归一化。全透明像素中的 RGB 对可见画面没有贡献。
        int scaleA = first.Straight ? alphaA : 255;
        int scaleB = second.Straight ? alphaB : 255;
        int blue = b[i] - a[i], green = b[i + 1] - a[i + 1], red = b[i + 2] - a[i + 2];
        if (scaleA == scaleB && (blue | green | red) == 0)
            return false;
        if (scaleA != 255 || scaleB != 255)
        {
            blue = Premultiply(b[i], scaleB) - Premultiply(a[i], scaleA);
            green = Premultiply(b[i + 1], scaleB) - Premultiply(a[i + 1], scaleA);
            red = Premultiply(b[i + 2], scaleB) - Premultiply(a[i + 2], scaleA);
        }

        // 通道差的极差对同幅度的亮度浮动不敏感，也能发现等亮度的换色。
        int low = Math.Min(blue, Math.Min(green, red));
        int high = Math.Max(blue, Math.Max(green, red));
        return high > brightness || low < -brightness || high - low > color;
    }

    static int Premultiply(int channel, int alpha) => (channel * alpha + 127) / 255;

    static IReadOnlyList<Block> MakeBlocks(Int32Rect region, int size, int columns, int[] counts, int occupied)
    {
        if (occupied == 0)
            return NoBlocks;
        var blocks = new Block[occupied];
        int target = 0;
        for (int i = 0; target < occupied; i++)
        {
            if (counts[i] == 0)
                continue;
            int x = (i % columns) * size, y = (i / columns) * size;
            var rect = new Int32Rect(region.X + x, region.Y + y,
                Math.Min(size, region.Width - x), Math.Min(size, region.Height - y));
            blocks[target++] = new Block(rect, counts[i]);
        }
        return Array.AsReadOnly(blocks);
    }

    // 等待器只轮询差异摘要。超时返回 null，外部取消保留调用方的令牌。
    internal static async Task<Result> WaitForChangeAsync(Func<CancellationToken, Task<Result>> compare,
        int timeoutMs, int pollIntervalMs = 100, CancellationToken cancel = default)
    {
        if (compare == null)
            throw new ArgumentNullException(nameof(compare), "需要一个差异摘要提供函数。");
        if (timeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "等待时限须为正整数毫秒。");
        if (pollIntervalMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(pollIntervalMs), "轮询间隔须为正整数毫秒。");
        cancel.ThrowIfCancellationRequested();

        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var clock = Stopwatch.StartNew();
        Task<Result> pending = null;
        try
        {
            var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (stop.Token.Register(() => ended.TrySetResult(true)))
            {
                stop.CancelAfter(timeoutMs);
                while (!stop.IsCancellationRequested && clock.ElapsedMilliseconds < timeoutMs)
                {
                    pending = Task.Run(() => compare(stop.Token) ??
                        throw new InvalidOperationException("差异摘要提供函数须返回任务。"), stop.Token);
                    if (await Task.WhenAny(pending, ended.Task).ConfigureAwait(false) != pending ||
                        stop.IsCancellationRequested || clock.ElapsedMilliseconds >= timeoutMs)
                        break;

                    var result = await pending.ConfigureAwait(false) ??
                        throw new InvalidOperationException("差异摘要提供函数未返回有效结果。");
                    pending = null;
                    cancel.ThrowIfCancellationRequested();
                    if (stop.IsCancellationRequested || clock.ElapsedMilliseconds >= timeoutMs)
                        break;
                    if (result.Changed)
                        return result;

                    await Task.Delay(pollIntervalMs, stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (pending == null)
                stop.Dispose();
            else
            {
                // 提供函数可能需要时间退出。保留令牌源直到该任务结束，并观察迟到的异常。
                _ = pending.ContinueWith(completed =>
                {
                    if (completed.IsFaulted)
                        _ = completed.Exception;
                    stop.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        cancel.ThrowIfCancellationRequested();
        return null;
    }
}
