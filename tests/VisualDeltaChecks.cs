using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static class VisualDeltaChecks
{
    static readonly VisualDelta.Options Exact = new VisualDelta.Options(0, 0, 1);

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            Run("全图、裁剪、边缘分块", Regions);
            Run("亮度浮动、等亮换色、显著性阈值", Thresholds);
            Run("尺寸、DPI、ROI、选项和线程校验", Validation);
            Run("内存像素格式和透明度", Formats);
            Run("分条读取的范围、步长和途中取消", Strips);
            Run("逐像素对照与并发隔离", ReferenceAndConcurrency);
            Run("等待命中、超时、取消与故障传播", () => Waits().GetAwaiter().GetResult());
            Run("结果不保留画面", Release);
            Run("4K、局部 ROI 和托管分配", Performance);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Run(string name, Action check)
    {
        check();
        Console.WriteLine("通过 · " + name);
    }

    static void Regions()
    {
        const int width = 100, height = 90;
        var before = Solid(width, height, Colors.Black);
        var same = Solid(width, height, Colors.Black);
        var blockOptions = new VisualDelta.Options(0, 0, 1, 0, 32);
        var full = new Int32Rect(0, 0, width, height);
        foreach (var other in new[] { before, same })
        {
            var steady = VisualDelta.Compare(before, other, options: blockOptions);
            Require(!steady.Changed && steady.ChangedPixels == 0 && steady.ChangedFraction == 0 &&
                steady.Bounds.IsEmpty && steady.Blocks.Count == 0 && steady.Region == full, "相同画面应返回空边界。");
        }

        var after = Make(width, height, (x, y) =>
            (x == 5 && y == 7) || (x == 36 && y == 38) || (x == 37 && y == 39) ||
            (x == 69 && y == 71) || (x == 4 && y == 7) || (x == 70 && y == 71) ||
            (x == 69 && y == 72) || (x == 99 && y == 89) ? Colors.White : Colors.Black);
        var all = VisualDelta.Compare(before, after, options: blockOptions);
        Require(all.ChangedPixels == 8 && all.Bounds == new Int32Rect(4, 7, 96, 83), "整图边界应包含最右下像素。");

        var region = new Int32Rect(5, 7, 65, 65);
        var delta = VisualDelta.Compare(before, after, region, blockOptions);
        Require(delta.Changed && delta.Region == region && delta.Bounds == region && delta.ChangedPixels == 4 &&
            delta.ChangedFraction == 4.0 / (65 * 65) && delta.Blocks.Count == 3, "局部统计或块数量有误。");
        AssertBlock(delta, 0, new Int32Rect(5, 7, 32, 32), 2);
        AssertBlock(delta, 1, new Int32Rect(37, 39, 32, 32), 1);
        AssertBlock(delta, 2, new Int32Rect(69, 71, 1, 1), 1);
        var summary = VisualDelta.Compare(before, after, region, Exact);
        Require(summary.ChangedPixels == delta.ChangedPixels && summary.Bounds == delta.Bounds &&
            summary.Blocks.Count == 0, "仅摘要模式应保留相同统计。");

        var left = VisualDelta.Compare(before, after, new Int32Rect(-8, -10, 14, 18), Exact);
        Require(left.Region == new Int32Rect(0, 0, 6, 8) && left.Bounds == new Int32Rect(4, 7, 2, 1) &&
            left.ChangedPixels == 2, "负坐标区域应剪裁到左上边界。");
        var right = VisualDelta.Compare(before, after, new Int32Rect(99, 89, int.MaxValue, int.MaxValue), Exact);
        Require(right.Region == new Int32Rect(99, 89, 1, 1) && right.Bounds == right.Region &&
            right.ChangedPixels == 1, "超大正端点应采用无溢出剪裁。");
        var narrow = VisualDelta.Compare(before, after, new Int32Rect(70, 7, 1, 65), Exact);
        Require(narrow.Bounds == new Int32Rect(70, 71, 1, 1), "窄区域应使用自身的步长和坐标。");
    }

    static void Thresholds()
    {
        const int width = 72, height = 51;
        var before = Make(width, height, NoiseBase);
        var noise = Make(width, height, (x, y) => Shift(NoiseBase(x, y), (x + y) % 25 - 12));
        var unchanged = VisualDelta.Compare(before, noise);
        Require(!unchanged.Changed && unchanged.ChangedPixels == 0 && unchanged.Bounds.IsEmpty,
            "容差内的局部明暗浮动应被滤除。");
        var brighter = Make(width, height, (x, y) => Shift(NoiseBase(x, y), 13));
        Require(VisualDelta.Compare(before, brighter).ChangedPixels == width * height,
            "超过亮度容差的整图变化应被报告。");

        var color = Color.FromRgb(100, 130, 90);
        var uniform = Solid(10, 10, color);
        // 平均 RGB 完全相同，单通道差也刚好等于默认亮度容差。
        var swapped = Color.FromRgb(112, 118, 90);
        var changed = Make(10, 10, (x, y) => x >= 6 && y == 5 ? swapped : color);
        var result = VisualDelta.Compare(uniform, changed);
        Require(result.Changed && result.ChangedPixels == 4 && result.Bounds == new Int32Rect(6, 5, 4, 1),
            "平均亮度相同的颜色变化应覆盖四个像素。");
        // 这组值经 BT.709 加权后的亮度差小于 0.001。
        var weighted = VisualDelta.Compare(Solid(2, 2, Color.FromRgb(120, 130, 100)),
            Solid(2, 2, Color.FromRgb(132, 123, 134)));
        Require(weighted.Changed && weighted.ChangedPixels == 4, "应发现等加权亮度的换色。");
        var atColorLimit = new VisualDelta.Options(12, 24, 1);
        Require(VisualDelta.Compare(uniform, changed, options: atColorLimit).ChangedPixels == 0,
            "刚好达到颜色容差的像素应被滤除。");

        var speck = Make(10, 10, (x, y) => x == 6 && y == 5 ? Colors.White : color);
        var almost = VisualDelta.Compare(uniform, speck, options: new VisualDelta.Options(blockSize: 32));
        Require(!almost.Changed && almost.ChangedPixels == 1 && almost.Bounds == new Int32Rect(6, 5, 1, 1) &&
            almost.Blocks.Count == 1, "孤立噪点应保留统计且视为近似相同。");
        var both = new VisualDelta.Options(12, 16, 4, 0.04);
        Require(VisualDelta.Compare(uniform, changed, options: both).Changed, "两项显著性下限包含等号。");
        Require(!VisualDelta.Compare(uniform, changed, options: new VisualDelta.Options(12, 16, 5, 0.01)).Changed &&
            !VisualDelta.Compare(uniform, changed, options: new VisualDelta.Options(12, 16, 1, 0.041)).Changed,
            "整体显著性应同时满足计数和比例下限。");
        Require(VisualDelta.Compare(uniform, changed, new Int32Rect(6, 5, 4, 1),
            new VisualDelta.Options(12, 16, 4, 1)).Changed, "显著性比例应以有效 ROI 的像素数为分母。");
    }

    static Color NoiseBase(int x, int y) => Color.FromRgb((byte)(30 + x % 97), (byte)(100 + y % 43), (byte)(190 + x % 41));

    static Color Shift(Color color, int offset) =>
        Color.FromRgb((byte)(color.R + offset), (byte)(color.G + offset), (byte)(color.B + offset));

    static void Validation()
    {
        var frame = Solid(4, 3, Colors.Black);
        Expect<ArgumentNullException>(() => VisualDelta.Compare(null, frame));
        Expect<ArgumentNullException>(() => VisualDelta.Compare(frame, null));
        Expect<ArgumentException>(() => VisualDelta.Compare(frame, Solid(8, 6, Colors.Black, 192, 192)));
        Expect<ArgumentException>(() => VisualDelta.Compare(frame, Solid(4, 3, Colors.Black, 96.01, 96)));
        Expect<ArgumentException>(() => VisualDelta.Compare(frame, Solid(4, 3, Colors.Black, 96, 144)));
        foreach (double dpi in new[] { 0, -1, double.NaN, double.PositiveInfinity })
            Expect<ArgumentException>(() => VisualDelta.Compare(frame, new StripProbe(frame, dpiX: dpi)));
        var highDpi = Solid(4, 3, Colors.Black, 144, 120);
        Require(VisualDelta.Compare(highDpi, Solid(4, 3, Colors.White, 144, 120),
            new Int32Rect(3, 2, 1, 1), Exact).Bounds == new Int32Rect(3, 2, 1, 1), "高 DPI 结果应仍采用源像素坐标。");

        var hugeSide = Solid(16385, 1, Colors.Black);
        Expect<ArgumentException>(() => VisualDelta.Compare(hugeSide, hugeSide, new Int32Rect(0, 0, 1, 1)));
        var hugeArea = new TransformedBitmap(frame, new ScaleTransform(2048, 1366));
        Require((long)hugeArea.PixelWidth * hugeArea.PixelHeight > 32000000, "尺寸上限夹具无效。");
        Expect<ArgumentException>(() => VisualDelta.Compare(hugeArea, hugeArea));
        var maxSide = Solid(16384, 1, Colors.Black);
        Require(VisualDelta.Compare(maxSide, Solid(16384, 1, Colors.White)).ChangedPixels == 16384,
            "允许的最大行宽应能分条读取。");

        var invalidRegions = new[]
        {
            Int32Rect.Empty, new Int32Rect(0, 0, -1, 1), new Int32Rect(0, 0, 1, -1),
            new Int32Rect(3, 2, 1, 0), new Int32Rect(4, 0, 1, 1), new Int32Rect(-2, 0, 2, 1),
            new Int32Rect(int.MinValue, 0, int.MaxValue, 1)
        };
        foreach (var roi in invalidRegions)
            Expect<ArgumentOutOfRangeException>(() => VisualDelta.Compare(frame, frame, roi));

        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(brightnessTolerance: -1));
        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(brightnessTolerance: 256));
        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(colorTolerance: 511));
        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(minimumChangedPixels: 0));
        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(minimumChangedFraction: double.NaN));
        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(minimumChangedFraction: double.PositiveInfinity));
        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(blockSize: 31));
        Expect<ArgumentOutOfRangeException>(() => new VisualDelta.Options(blockSize: 1025));

        var unfrozen = new WriteableBitmap(4, 3, 96, 96, PixelFormats.Bgra32, null);
        Require(VisualDelta.Compare(unfrozen, frame, options: Exact).Changed, "同一所属线程可比较未冻结的内存源。");
        Task.Run(() => Expect<ArgumentException>(() => VisualDelta.Compare(unfrozen, frame))).GetAwaiter().GetResult();
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            var error = Expect<OperationCanceledException>(() => VisualDelta.Compare(frame, frame, cancel: stop.Token));
            Require(error.CancellationToken == stop.Token, "比较应保留调用方取消令牌。");
        }
    }

    static void Formats()
    {
        var opaque = Solid(2, 1, Color.FromRgb(100, 100, 100));
        var bgr32 = Raw(2, 1, PixelFormats.Bgr32, new byte[] { 100, 100, 100, 0, 100, 100, 100, 17 }, 8);
        var bgr24 = Raw(2, 1, PixelFormats.Bgr24, new byte[] { 100, 100, 100, 100, 100, 100 }, 6);
        var gray8 = Raw(2, 1, PixelFormats.Gray8, new byte[] { 100, 100 }, 2);
        var indexed = Raw(2, 1, PixelFormats.Indexed4, new byte[] { 0x11 }, 1,
            new BitmapPalette(new[] { Colors.White, Color.FromRgb(100, 100, 100) }));
        foreach (var source in new[] { bgr32, bgr24, gray8, indexed })
            Require(VisualDelta.Compare(opaque, source, options: Exact).ChangedPixels == 0,
                "同色像素在不同格式中应保持一致。");

        var rgb = Solid(1, 1, Color.FromRgb(10, 20, 30));
        var rgb24 = Raw(1, 1, PixelFormats.Rgb24, new byte[] { 10, 20, 30 }, 3);
        Require(!VisualDelta.Compare(rgb, rgb24, options: Exact).Changed, "RGB24 转换应保持颜色顺序。");
        var straight = Solid(2, 1, Color.FromArgb(128, 120, 60, 40));
        var premultiplied = Raw(2, 1, PixelFormats.Pbgra32, new byte[] { 20, 30, 60, 128, 20, 30, 60, 128 }, 8);
        Require(!VisualDelta.Compare(straight, premultiplied, options: Exact).Changed, "预乘和直通格式应可比较。");
        var hidden = Solid(2, 1, Color.FromArgb(0, 255, 0, 0));
        var clear = Solid(2, 1, Color.FromArgb(0, 0, 0, 0));
        Require(!VisualDelta.Compare(hidden, clear, options: Exact).Changed, "全透明像素中的颜色应被忽略。");
        Require(VisualDelta.Compare(clear, Solid(2, 1, Colors.Black), options: Exact).ChangedPixels == 2,
            "纯不透明度变化应被检测。");

        var painted = Make(320, 200, (x, y) => x >= 80 && x < 240 && y >= 60 && y < 140 ? Colors.White : Colors.Black);
        var scaled = new TransformedBitmap(painted, new ScaleTransform(0.5, 0.5));
        var flat = new TransformedBitmap(Solid(320, 200, Colors.Black), new ScaleTransform(0.5, 0.5));
        scaled.Freeze();
        flat.Freeze();
        var inner = new Int32Rect(50, 35, 60, 30);
        var scaledDelta = VisualDelta.Compare(flat, scaled, inner);
        Require(scaledDelta.Bounds == inner && scaledDelta.ChangedPixels == 1800,
            "缩放画面应以其自身的像素坐标读取 ROI。");
    }

    static void Strips()
    {
        var frameA = Solid(1200, 90, Colors.Black);
        var frameB = Solid(1200, 90, Colors.White);
        var roi = new Int32Rect(64, 7, 1025, 79);
        int nextA = roi.Y, nextB = roi.Y;
        void CheckStrip(Int32Rect strip, int stride, ref int next)
        {
            Require(strip.X == roi.X && strip.Y == next && strip.Width == roi.Width && stride == roi.Width * 4 &&
                strip.Height > 0 && stride * strip.Height <= 64 * 1024 && strip.Y + strip.Height <= roi.Y + roi.Height,
                "读取应沿有效 ROI 连续分条，且每条缓冲不超过 64 KiB。");
            next += strip.Height;
        }
        var a = new StripProbe(frameA, (strip, stride) => CheckStrip(strip, stride, ref nextA));
        var b = new StripProbe(frameB, (strip, stride) => CheckStrip(strip, stride, ref nextB));
        Require(VisualDelta.Compare(a, b, roi).ChangedPixels == roi.Width * roi.Height &&
            nextA == roi.Y + roi.Height && nextB == nextA, "两幅图应各完整读取一次有效 ROI。");

        int copiesA = 0, copiesB = 0;
        using (var stop = new CancellationTokenSource())
        {
            a = new StripProbe(frameA, (_, __) => { if (++copiesA == 2) stop.Cancel(); });
            b = new StripProbe(frameB, (_, __) => copiesB++);
            var error = Expect<OperationCanceledException>(() => VisualDelta.Compare(a, b, roi, cancel: stop.Token));
            Require(error.CancellationToken == stop.Token && copiesA == 2 && copiesB == 1,
                "中途取消应阻止后续像素复制并保留取消令牌。");
        }
        Require(VisualDelta.Compare(frameA, frameB, roi).Bounds == roi, "取消后应可用相同内存源重新比较。");
    }

    sealed class StripProbe : BitmapSource
    {
        readonly BitmapSource frame;
        readonly Action<Int32Rect, int> copied;
        readonly double dpiX;

        internal StripProbe(BitmapSource frame, Action<Int32Rect, int> copied = null, double? dpiX = null)
        {
            this.frame = frame;
            this.copied = copied;
            this.dpiX = dpiX ?? frame.DpiX;
        }

        public override int PixelWidth => frame.PixelWidth;
        public override int PixelHeight => frame.PixelHeight;
        public override double DpiX => dpiX;
        public override double DpiY => frame.DpiY;
        public override PixelFormat Format => frame.Format;

        public override void CopyPixels(Int32Rect sourceRect, Array pixels, int stride, int offset)
        {
            frame.CopyPixels(sourceRect, pixels, stride, offset);
            copied?.Invoke(sourceRect, stride);
        }

        protected override Freezable CreateInstanceCore() => new StripProbe(frame, copied, dpiX);
    }

    static void ReferenceAndConcurrency()
    {
        const int width = 113, height = 77;
        var random = new Random(331);
        var baseline = new Color[height, width];
        var next = new Color[height, width];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var value = baseline[y, x] = NoiseBase(x, y);
                next[y, x] = (x + y) % 7 == 0 ?
                    Color.FromRgb((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)) :
                    Shift(value, random.Next(-12, 13));
            }
        }
        var before = Make(width, height, (x, y) => baseline[y, x]);
        var after = Make(width, height, (x, y) => next[y, x]);
        var regions = new[] { new Int32Rect(0, 0, width, height), new Int32Rect(7, 5, 69, 66), new Int32Rect(100, 50, 13, 27) };
        var checks = regions.Select(region => Task.Run(() =>
        {
            var expected = (from y in Enumerable.Range(region.Y, region.Height)
                            from x in Enumerable.Range(region.X, region.Width)
                            let a = baseline[y, x]
                            let b = next[y, x]
                            let differences = new[] { b.R - a.R, b.G - a.G, b.B - a.B }
                            where differences.Any(value => Math.Abs(value) > 12) || differences.Max() - differences.Min() > 16
                            select new
                            {
                                X = x,
                                Y = y
                            }).ToArray();
            int x0 = expected.Min(p => p.X), y0 = expected.Min(p => p.Y);
            var bounds = new Int32Rect(x0, y0, expected.Max(p => p.X) - x0 + 1, expected.Max(p => p.Y) - y0 + 1);
            var blocks = expected.GroupBy(p => new { X = (p.X - region.X) / 32 * 32, Y = (p.Y - region.Y) / 32 * 32 }).ToArray();
            var options = new VisualDelta.Options(blockSize: 32);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var result = attempt % 2 == 0 ? VisualDelta.Compare(before, after, region, options) :
                    VisualDelta.Compare(after, before, region, options);
                Require(result.ChangedPixels == expected.Length && result.Bounds == bounds && result.Blocks.Count == blocks.Length,
                    "并发比较应与逐像素参考结果一致。");
                for (int i = 0; i < blocks.Length; i++)
                {
                    var origin = blocks[i].Key;
                    var rect = new Int32Rect(region.X + origin.X, region.Y + origin.Y,
                        Math.Min(32, region.Width - origin.X), Math.Min(32, region.Height - origin.Y));
                    AssertBlock(result, i, rect, blocks[i].Count());
                }
            }
        })).ToArray();
        Task.WhenAll(checks).GetAwaiter().GetResult();
    }

    static async Task Waits()
    {
        var initial = Solid(8, 8, Colors.Black);
        var still = VisualDelta.Compare(initial, initial);
        var moved = VisualDelta.Compare(initial, Solid(8, 8, Colors.White));
        int samples = 0, active = 0;
        var clock = Stopwatch.StartNew();
        var match = await VisualDelta.WaitForChangeAsync(async cancel =>
        {
            Require(Interlocked.Increment(ref active) == 1, "一次等待最多执行一次在途采样。");
            try
            {
                await Task.Delay(8, cancel).ConfigureAwait(false);
                return Interlocked.Increment(ref samples) == 3 ? moved : still;
            }
            finally { Interlocked.Decrement(ref active); }
        }, 2500, 25).ConfigureAwait(false);
        Require(ReferenceEquals(match, moved) && samples == 3 && active == 0 && clock.ElapsedMilliseconds >= 40,
            "应等待到第三份显著变化摘要，且在摘要之间留出轮询间隔。");

        var ready = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unfinished = new TaskCompletionSource<VisualDelta.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = VisualDelta.WaitForChangeAsync(cancel =>
        {
            ready.TrySetResult(cancel);
            return unfinished.Task;
        }, 300);
        var deadlineToken = await Within(ready.Task).ConfigureAwait(false);
        Require(await Within(wait).ConfigureAwait(false) == null && deadlineToken.IsCancellationRequested,
            "超时后应结束等待，并向仍在运行的提供函数发出取消信号。");
        unfinished.SetException(new InvalidOperationException("超时后完成的模拟异常。"));

        samples = 0;
        var expired = await VisualDelta.WaitForChangeAsync(cancel =>
        {
            Interlocked.Increment(ref samples);
            return Task.FromResult(still);
        }, 240, 1000).ConfigureAwait(false);
        Require(expired == null && samples == 1, "等待时限应能中断较长的轮询间隔。");

        using (var stop = new CancellationTokenSource())
        {
            ready = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            unfinished = new TaskCompletionSource<VisualDelta.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = VisualDelta.WaitForChangeAsync(cancel =>
            {
                ready.SetResult(cancel);
                return unfinished.Task;
            }, 5000, cancel: stop.Token);
            var providerToken = await Within(ready.Task).ConfigureAwait(false);
            stop.Cancel();
            var error = Expect<OperationCanceledException>(() => Within(wait).GetAwaiter().GetResult());
            Require(error.CancellationToken == stop.Token && providerToken.IsCancellationRequested,
                "外部取消应取消在途提供函数，并向调用方返回原令牌。");
            unfinished.SetResult(moved);
            error = Expect<OperationCanceledException>(() => VisualDelta.WaitForChangeAsync(_ =>
            {
                throw new InvalidOperationException("预取消时启动了提供函数。");
            }, 5000, cancel: stop.Token).GetAwaiter().GetResult());
            Require(error.CancellationToken == stop.Token, "预取消应在启动提供函数前返回。");
        }

        var fault = new InvalidOperationException("模拟提供函数故障。");
        var observed = Expect<InvalidOperationException>(() => VisualDelta.WaitForChangeAsync(
            _ => Task.FromException<VisualDelta.Result>(fault), 2500).GetAwaiter().GetResult());
        Require(ReferenceEquals(observed, fault), "应传播提供函数的原始异常。");
        Expect<InvalidOperationException>(() => VisualDelta.WaitForChangeAsync(_ => null, 2500).GetAwaiter().GetResult());
        Expect<InvalidOperationException>(() => VisualDelta.WaitForChangeAsync(_ => Task.FromResult<VisualDelta.Result>(null),
            2500).GetAwaiter().GetResult());
        Expect<ArgumentOutOfRangeException>(() => VisualDelta.WaitForChangeAsync(_ => Task.FromResult(still), 0).GetAwaiter().GetResult());
        Expect<ArgumentOutOfRangeException>(() => VisualDelta.WaitForChangeAsync(_ => Task.FromResult(still), 2500, 0).GetAwaiter().GetResult());
    }

    static async Task<T> Within<T>(Task<T> task)
    {
        using (var deadline = new CancellationTokenSource())
        {
            if (await Task.WhenAny(task, Task.Delay(3000, deadline.Token)).ConfigureAwait(false) != task)
                throw new TimeoutException("自建等待夹具未及时完成。");
            deadline.Cancel();
            return await task.ConfigureAwait(false);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static VisualDelta.Result CompareTemporary(out WeakReference beforeReference, out WeakReference afterReference)
    {
        var before = Solid(64, 64, Colors.Black);
        var after = Solid(64, 64, Colors.White);
        beforeReference = new WeakReference(before);
        afterReference = new WeakReference(after);
        return VisualDelta.Compare(before, after, options: new VisualDelta.Options(blockSize: 32));
    }

    static void Release()
    {
        var summary = CompareTemporary(out var beforeReference, out var afterReference);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Require(!beforeReference.IsAlive && !afterReference.IsAlive && summary.ChangedPixels == 4096 &&
            summary.Blocks.Count == 4, "保留摘要时，两幅原画应能够被回收。");
    }

    static void Performance()
    {
        const int width = 3840, height = 2160;
        var before = Solid(width, height, Colors.DarkSlateGray);
        var after = Make(width, height, (x, y) => x >= 320 && x < 352 && y >= 96 && y < 112 ? Colors.Cornsilk : Colors.DarkSlateGray);
        var region = new Int32Rect(304, 80, 96, 64);
        AppDomain.MonitoringIsEnabled = true;
        var full = Measure("4K 整图", before, after, null);
        var roi = Measure("96×64 ROI", before, after, region);
        Require(full < 500 && roi < 25 && roi < full, "中位耗时超过回归上限。");
    }

    static double Measure(string name, BitmapSource before, BitmapSource after, Int32Rect? roi)
    {
        const int repeats = 7;
        var expected = new Int32Rect(320, 96, 32, 16);
        var warm = VisualDelta.Compare(before, after, roi);
        Require(warm.ChangedPixels == 512 && warm.Bounds == expected, "性能夹具的局部变化有误。");
        var domain = AppDomain.CurrentDomain;
        var clock = new Stopwatch();
        double[] samples = new double[repeats];
        long first = domain.MonitoringTotalAllocatedMemorySize;
        for (int i = 0; i < repeats; i++)
        {
            clock.Restart();
            var result = VisualDelta.Compare(before, after, roi);
            clock.Stop();
            samples[i] = clock.Elapsed.TotalMilliseconds;
            Require(result.Changed && result.ChangedPixels == 512 && result.Bounds == expected, "重复比较结果有误。");
        }
        long allocated = domain.MonitoringTotalAllocatedMemorySize - first;
        Array.Sort(samples);
        double bytesPerCall = allocated / (double)repeats;
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "{0} · {1} 次 · 中位 {2:F3} ms · 最大 {3:F3} ms · 托管分配均值 {4:F1} KiB",
            name, repeats, samples[repeats / 2], samples[repeats - 1], bytesPerCall / 1024));
        Require(bytesPerCall <= (roi.HasValue ? 72 : 192) * 1024, "托管分配超过回归上限。");
        return samples[repeats / 2];
    }

    static void AssertBlock(VisualDelta.Result result, int index, Int32Rect region, int pixels) =>
        Require(result.Blocks[index].Region == region && result.Blocks[index].ChangedPixels == pixels, "变化分块位置或像素计数有误。");

    static BitmapSource Solid(int width, int height, Color value, double dpiX = 96, double dpiY = 96) =>
        Make(width, height, (_, __) => value, dpiX, dpiY);

    static BitmapSource Make(int width, int height, Func<int, int, Color> draw, double dpiX = 96, double dpiY = 96)
    {
        var bytes = new byte[width * height * 4];
        int i = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var pixel = draw(x, y);
                bytes[i++] = pixel.B;
                bytes[i++] = pixel.G;
                bytes[i++] = pixel.R;
                bytes[i++] = pixel.A;
            }
        }
        return Raw(width, height, PixelFormats.Bgra32, bytes, width * 4, dpiX: dpiX, dpiY: dpiY);
    }

    static BitmapSource Raw(int width, int height, PixelFormat format, byte[] bytes, int stride,
        BitmapPalette palette = null, double dpiX = 96, double dpiY = 96)
    {
        var frame = BitmapSource.Create(width, height, dpiX, dpiY, format, palette, bytes, stride);
        frame.Freeze();
        return frame;
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static T Expect<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T error) { return error; }
        throw new InvalidOperationException("未得到预期异常 " + typeof(T).Name + "。");
    }
}
