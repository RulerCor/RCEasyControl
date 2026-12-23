using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static class VisualDeltaFastChecks
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly VisualDelta.Options Exact = new VisualDelta.Options(0, 0, 1, 0, 32);
    static readonly PixelFormat[] Formats =
    {
        PixelFormats.Bgra32, PixelFormats.Pbgra32, PixelFormats.Bgr32,
        PixelFormats.Rgb24, PixelFormats.Bgr24, PixelFormats.Gray8
    };

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            Randomized();
            Console.WriteLine("通过 · 480 组固定种子的完整 A/B 差分（每组双向）");
            TailMixedAndMutable();
            Console.WriteLine("通过 · 尾条、同字节混合格式和可写源更新");
            Cleanup();
            Console.WriteLine("通过 · 完成、取消和复制故障后清零");
            if (args.Length == 2)
            {
                int pairs = int.Parse(args[1], Invariant);
                Benchmark(args[0], pairs);
                BenchmarkChanged(pairs);
            }
            else if (args.Length != 0)
                throw new ArgumentException("基准参数须为 CSV 目录和每个场景的配对次数。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Randomized()
    {
        var random = new Random(1625);
        int[] widths = { 1, 9, 31, 32, 33, 63, 64, 65, 127, 128, 129, 511, 512, 513, 1023, 1024, 1025, 16383, 16384 };
        int[] blockSizes = { 0, 32, 33, 64, 257, 1024 };
        for (int trial = 0; trial < 480; trial++)
        {
            int width = trial < 4 * widths.Length ? widths[trial % widths.Length] : random.Next(1, 1026);
            int height = random.Next(1, width >= 16383 ? 5 : 100);
            var formatA = trial % 3 == 0 ? PixelFormats.Bgra32 : Formats[random.Next(Formats.Length)];
            var formatB = trial % 3 == 2 ? Formats[random.Next(Formats.Length)] : formatA;
            int strideA = width * (formatA.BitsPerPixel / 8) + trial % 5;
            int strideB = width * (formatB.BitsPerPixel / 8) + trial % 5;
            var a = new byte[strideA * height];
            var b = new byte[strideB * height];
            random.NextBytes(a);
            if (a.Length == b.Length)
                Array.Copy(a, b, a.Length);
            else
                random.NextBytes(b);
            int mode = trial % 5;
            if (mode == 1 || mode == 2)
            {
                int last = Math.Min(b.Length, random.Next(0, b.Length) + random.Next(1, 256));
                for (int i = Math.Max(0, last - (mode == 1 ? 1 : 255)); i < last; i++)
                    b[i] ^= (byte)random.Next(1, 256);
            }
            else if (mode == 3)
            {
                for (int i = 0; i < b.Length; i += 3)
                    b[i] = (byte)Math.Min(255, b[i] + random.Next(1, 16));
            }
            else if (mode == 4)
                random.NextBytes(b);
            LimitPremultiplied(a, strideA, formatA, width, height);
            LimitPremultiplied(b, strideB, formatB, width, height);

            var before = Frame(width, height, formatA, a, strideA);
            var after = Frame(width, height, formatB, b, strideB);
            int x = random.Next(-width, width), y = random.Next(-height, height);
            int endX = random.Next(Math.Max(0, x) + 1, 2 * width + 1);
            int endY = random.Next(Math.Max(0, y) + 1, 2 * height + 1);
            Int32Rect? roi = trial % 4 == 0 ? (Int32Rect?)null : new Int32Rect(x, y, endX - x, endY - y);
            int brightness = trial % 4 == 0 ? random.Next(256) : random.Next(17);
            int color = trial % 4 == 0 ? random.Next(511) : random.Next(33);
            var options = new VisualDelta.Options(brightness, color, random.Next(1, 17),
                trial % 2 == 0 ? 0 : random.NextDouble(), blockSizes[trial % blockSizes.Length]);
            var baseline = BaselineOptions(options);
            Match(before, after, roi, options, baseline, "随机组 " + trial);
            Match(after, before, roi, options, baseline, "随机组反向 " + trial);
        }
    }

    static void LimitPremultiplied(byte[] bytes, int stride, PixelFormat format, int width, int height)
    {
        if (format != PixelFormats.Pbgra32)
            return;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4;
                for (int channel = 0; channel < 3; channel++)
                    bytes[i + channel] = Math.Min(bytes[i + channel], bytes[i + 3]);
            }
        }
    }

    static void TailMixedAndMutable()
    {
        // 每条 15 行，末条仅有 2 行。变化落在末条最后一个像素。
        const int width = 1025, height = 32, stride = width * 4;
        var bytes = new byte[stride * height];
        new Random(1025).NextBytes(bytes);
        var bgra = Frame(width, height, PixelFormats.Bgra32, bytes, stride);
        bytes[bytes.Length - 1] ^= 255;
        var changed = Frame(width, height, PixelFormats.Bgra32, bytes, stride);
        var baseline = BaselineOptions(Exact);
        Require(Match(bgra, changed, null, Exact, baseline, "末条").Bounds ==
            new Int32Rect(width - 1, height - 1, 1, 1), "漏报末条的最后一个像素。");
        bytes[bytes.Length - 1] ^= 255;

        var writable = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        var full = new Int32Rect(0, 0, width, height);
        var point = new Int32Rect(width - 1, height - 1, 1, 1);
        writable.WritePixels(full, bytes, stride, 0);
        Require(!Match(bgra, writable, null, Exact, baseline, "写入相同内容").Changed, "同字节图应相同。");
        writable.WritePixels(point, new byte[] { 0, 0, 0, (byte)(bytes[bytes.Length - 1] ^ 255) }, 4, 0);
        Require(Match(bgra, writable, null, Exact, baseline, "更新可写源").Bounds == point, "同一可写源的更新应可见。");
        writable.WritePixels(full, bytes, stride, 0);
        Require(!Match(bgra, writable, null, Exact, baseline, "恢复可写源").Changed, "恢复后的块计数应为空。");

        const int mixedWidth = 257, mixedHeight = 129;
        var mixed = new byte[mixedWidth * mixedHeight * 4];
        for (int i = 0; i < mixed.Length; i += 4)
        {
            mixed[i] = 120;
            mixed[i + 3] = 128;
        }
        var straight = Frame(mixedWidth, mixedHeight, PixelFormats.Bgra32, mixed, mixedWidth * 4);
        var premultiplied = Frame(mixedWidth, mixedHeight, PixelFormats.Pbgra32, mixed, mixedWidth * 4);
        var opaque = Frame(mixedWidth, mixedHeight, PixelFormats.Bgr32, mixed, mixedWidth * 4);
        foreach (var next in new[] { premultiplied, opaque })
            Require(Match(straight, next, null, Exact, baseline, "混合格式同字节").ChangedPixels == mixedWidth * mixedHeight,
                "相同字节的不同像素解释应遵循原有的透明度规则。");
    }

    static void Cleanup()
    {
        const int width = 1025, height = 31;
        var bytes = new byte[width * height * 4];
        new Random(31).NextBytes(bytes);
        var frame = Frame(width, height, PixelFormats.Bgra32, bytes, width * 4);
        var before = new CopyProbe(frame);
        var after = new CopyProbe(frame);
        Require(!VisualDelta.Compare(before, after).Changed, "探针源的像素应相同。");
        AssertCleared(before.Buffer);
        AssertCleared(after.Buffer);
        var prior = before.Buffer;
        using (var cancel = new CancellationTokenSource())
        {
            before = new CopyProbe(frame);
            after = new CopyProbe(frame, cancel.Cancel, height - 1);
            var error = Expect<OperationCanceledException>(() => VisualDelta.Compare(before, after, cancel: cancel.Token));
            Require(error.CancellationToken == cancel.Token, "最后一条相等时也应返回原取消令牌。");
            Require(!ReferenceEquals(prior, before.Buffer), "自定义像素源持有的缓冲应归属单次调用。");
            AssertCleared(before.Buffer);
            AssertCleared(after.Buffer);
        }
        var fault = new InvalidOperationException("夹具复制故障。");
        before = new CopyProbe(frame);
        after = new CopyProbe(frame, () => { throw fault; });
        Require(ReferenceEquals(Expect<InvalidOperationException>(() => VisualDelta.Compare(before, after)), fault),
            "读取故障应原样传递。");
        AssertCleared(before.Buffer);
        AssertCleared(after.Buffer);
    }

    sealed class CopyProbe : BitmapSource
    {
        readonly BitmapSource frame;
        readonly Action onCopy;
        readonly int firstY;
        internal byte[] Buffer
        {
            get; private set;
        }

        internal CopyProbe(BitmapSource frame, Action onCopy = null, int firstY = 0)
        {
            this.frame = frame;
            this.onCopy = onCopy;
            this.firstY = firstY;
        }

        public override int PixelWidth => frame.PixelWidth;
        public override int PixelHeight => frame.PixelHeight;
        public override double DpiX => frame.DpiX;
        public override double DpiY => frame.DpiY;
        public override PixelFormat Format => frame.Format;

        public override void CopyPixels(Int32Rect rect, Array pixels, int stride, int offset)
        {
            Buffer = (byte[])pixels;
            frame.CopyPixels(rect, pixels, stride, offset);
            if (rect.Y >= firstY)
                onCopy?.Invoke();
        }

        protected override Freezable CreateInstanceCore() => new CopyProbe(frame, onCopy, firstY);
    }

    static void AssertCleared(byte[] buffer)
    {
        Require(buffer != null && Array.TrueForAll(buffer, value => value == 0),
            "退出后应清零整个像素缓冲。");
    }

    static BitmapSource Frame(int width, int height, PixelFormat format, byte[] bytes, int stride)
    {
        var frame = BitmapSource.Create(width, height, 96, 96, format, null, bytes, stride);
        frame.Freeze();
        return frame;
    }

    static VisualDeltaOriginal.Options BaselineOptions(VisualDelta.Options options) =>
        new VisualDeltaOriginal.Options(options.BrightnessTolerance, options.ColorTolerance,
            options.MinimumChangedPixels, options.MinimumChangedFraction, options.BlockSize);

    static VisualDelta.Result Match(BitmapSource before, BitmapSource after, Int32Rect? roi,
        VisualDelta.Options options, VisualDeltaOriginal.Options baseline, string name)
    {
        var expected = VisualDeltaOriginal.Compare(before, after, roi, baseline);
        var actual = VisualDelta.Compare(before, after, roi, options);
        Require(VisualDelta.HasChanged(before, after, roi, options) == expected.Changed, name + " 变化判定不一致。");
        Require(actual.Region == expected.Region && actual.Bounds == expected.Bounds &&
            actual.ChangedPixels == expected.ChangedPixels && actual.ChangedFraction == expected.ChangedFraction &&
            actual.Changed == expected.Changed && actual.Blocks.Count == expected.Blocks.Count, name + " 摘要差分失败。");
        for (int i = 0; i < expected.Blocks.Count; i++)
            Require(actual.Blocks[i].Region == expected.Blocks[i].Region &&
                actual.Blocks[i].ChangedPixels == expected.Blocks[i].ChangedPixels, name + " 分块差分失败。");
        return actual;
    }

    static void BenchmarkChanged(int pairs)
    {
        const int width = 1440, height = 810, stride = width * 4;
        var pixels = new byte[stride * height];
        new Random(325).NextBytes(pixels);
        var before = Frame(width, height, PixelFormats.Bgra32, pixels, stride);
        var options = new VisualDelta.Options();
        foreach (string scenario in new[] { "identical", "top change", "bottom change", "full update" })
        {
            var changed = (byte[])pixels.Clone();
            int start = scenario == "bottom change" ? changed.Length - 64 : 0;
            int end = scenario == "full update" ? changed.Length : scenario == "identical" ? 0 : start + 64;
            for (int i = start + 3; i < end; i += 4) changed[i] = (byte)(changed[i] ^ 128);
            var after = Frame(width, height, PixelFormats.Bgra32, changed, stride);
            Func<bool>[] methods = { () => VisualDelta.Compare(before, after, options: options).Changed,
                () => VisualDelta.HasChanged(before, after, options: options) };
            var times = new[] { new double[pairs], new double[pairs] };
            for (int sample = -4; sample < pairs; sample++)
            {
                for (int pass = 0; pass < methods.Length; pass++)
                {
                    int method = (sample + pass) & 1;
                    long begin = Stopwatch.GetTimestamp();
                    bool result = methods[method]();
                    long elapsed = Stopwatch.GetTimestamp() - begin;
                    Require(result == (scenario != "identical"), "变化判定基准结果错误。");
                    if (sample >= 0) times[method][sample] = 1000.0 * elapsed / Stopwatch.Frequency;
                }
            }
            foreach (var data in times) Array.Sort(data);
            int middle = (pairs - 1) / 2, tail = (int)Math.Ceiling(.95 * pairs) - 1;
            Console.WriteLine("HasChanged {0}: full summary {1:F3}/{2:F3} ms, predicate {3:F3}/{4:F3} ms (P50/P95, {5} pairs)",
                scenario, times[0][middle], times[0][tail], times[1][middle], times[1][tail], pairs);
        }
    }

    readonly struct Sample
    {
        internal readonly long Ticks, Allocated;
        internal readonly ulong Cycles;
        internal readonly bool Original;

        internal Sample(long ticks, long allocated, ulong cycles, bool original)
        {
            Ticks = ticks;
            Allocated = allocated;
            Cycles = cycles;
            Original = original;
        }
    }

    static void Benchmark(string directory, int pairs)
    {
        Require(pairs >= 20 && pairs <= 401, "基准配对次数须在 20 到 401 之间。");
        using (var process = Process.GetCurrentProcess())
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        AppDomain.MonitoringIsEnabled = true;
        IntPtr thread = GetCurrentThread();
        var raw = new StringBuilder("宽度,高度,场景,配对编号,组内顺序,实现,耗时刻度,计时频率_Hz,耗时_ms,线程周期,托管分配_B\r\n");
        var summary = new StringBuilder("宽度,高度,场景,实现,样本数,P50_ms,P95_ms,P50_线程周期,平均托管分配_B\r\n");
        var sizes = new[] { (Width: 640, Height: 480), (Width: 1920, Height: 1080), (Width: 3840, Height: 2160) };
        foreach (var size in sizes)
        {
            int width = size.Width, height = size.Height, stride = width * 4;
            var input = new byte[stride * height];
            new Random(1625 + width).NextBytes(input);
            for (int i = 3; i < input.Length; i += 4)
                input[i] = 255;
            var before = Frame(width, height, PixelFormats.Bgra32, input, stride);
            foreach (string scene in new[] { "静态", "局部变化", "稀疏变化", "整帧变化" })
            {
                int expected = Alter(input, width, height, scene);
                var after = Frame(width, height, PixelFormats.Bgra32, input, stride);
                Alter(input, width, height, scene);
                Require(Match(before, after, null, null, null, scene).ChangedPixels == expected, "基准夹具的像素计数有误。");
                for (int warm = 0; warm < 5; warm++)
                {
                    Measure(thread, before, after, expected, true);
                    Measure(thread, before, after, expected, false);
                }
                var samples = new Sample[pairs * 2];
                for (int pair = 0; pair < pairs; pair++)
                {
                    bool originalFirst = pair % 2 == 0;
                    samples[pair * 2] = Measure(thread, before, after, expected, originalFirst);
                    samples[pair * 2 + 1] = Measure(thread, before, after, expected, !originalFirst);
                }
                WriteSamples(raw, summary, width, height, scene, samples, pairs);
            }
        }
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "visual-delta-ab-raw.csv"), raw.ToString(), new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(directory, "visual-delta-ab-summary.csv"), summary.ToString(), new UTF8Encoding(true));
    }

    static int Alter(byte[] bytes, int width, int height, string scene)
    {
        switch (scene)
        {
            case "静态":
                return 0;
            case "局部变化":
                for (int y = height / 2; y < height / 2 + 24; y++)
                    for (int x = width / 2; x < width / 2 + 64; x++)
                        bytes[(y * width + x) * 4] ^= 128;
                return 64 * 24;
            case "稀疏变化":
                for (int y = 0; y < height; y += 23)
                    bytes[(y * width + (y * 13) % width) * 4] ^= 128;
                return (height + 22) / 23;
            case "整帧变化":
                for (int i = 0; i < bytes.Length; i += 4)
                    bytes[i] ^= 128;
                return width * height;
            default:
                throw new ArgumentException("未知的基准场景。", nameof(scene));
        }
    }

    static Sample Measure(IntPtr thread, BitmapSource before, BitmapSource after, int expected, bool original)
    {
        var domain = AppDomain.CurrentDomain;
        long allocatedBefore = domain.MonitoringTotalAllocatedMemorySize;
        ulong cyclesBefore = ThreadCycles(thread);
        long start = Stopwatch.GetTimestamp();
        int count = original ? VisualDeltaOriginal.Compare(before, after).ChangedPixels :
            VisualDelta.Compare(before, after).ChangedPixels;
        long ticks = Stopwatch.GetTimestamp() - start;
        ulong cycles = ThreadCycles(thread) - cyclesBefore;
        long allocated = domain.MonitoringTotalAllocatedMemorySize - allocatedBefore;
        Require(count == expected, "计时样本的变化像素计数有误。");
        return new Sample(ticks, allocated, cycles, original);
    }

    static ulong ThreadCycles(IntPtr thread)
    {
        if (!QueryThreadCycleTime(thread, out ulong cycles))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return cycles;
    }

    static void WriteSamples(StringBuilder raw, StringBuilder summary, int width, int height, string scene,
        Sample[] samples, int pairs)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            raw.AppendFormat(Invariant, "{0},{1},{2},{3},{4},{5},{6},{7},{8:F6},{9},{10}\r\n",
                width, height, scene, i / 2 + 1, i % 2 + 1, sample.Original ? "原版" : "优化",
                sample.Ticks, Stopwatch.Frequency, Milliseconds(sample.Ticks), sample.Cycles, sample.Allocated);
        }
        foreach (bool original in new[] { true, false })
        {
            var sorted = new long[pairs];
            var cycles = new ulong[pairs];
            int index = 0;
            long allocated = 0;
            foreach (var sample in samples)
            {
                if (sample.Original != original)
                    continue;
                sorted[index] = sample.Ticks;
                cycles[index++] = sample.Cycles;
                allocated += sample.Allocated;
            }
            Array.Sort(sorted);
            Array.Sort(cycles);
            int median = (int)Math.Ceiling(pairs * 0.50) - 1;
            double p50 = Milliseconds(sorted[median]);
            double p95 = Milliseconds(sorted[(int)Math.Ceiling(pairs * 0.95) - 1]);
            string implementation = original ? "原版" : "优化";
            summary.AppendFormat(Invariant, "{0},{1},{2},{3},{4},{5:F6},{6:F6},{7},{8:F2}\r\n",
                width, height, scene, implementation, pairs, p50, p95, cycles[median], (double)allocated / pairs);
            Console.WriteLine(string.Format(Invariant, "{0}×{1} {2} {3} · P50 {4:F3} ms · P95 {5:F3} ms · {6:F1} KiB/次",
                width, height, scene, implementation, p50, p95, (double)allocated / pairs / 1024));
        }
    }

    static double Milliseconds(long ticks) => 1000.0 * ticks / Stopwatch.Frequency;

    static T Expect<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T error) { return error; }
        throw new InvalidOperationException("未见预期的 " + typeof(T).Name + "。");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
