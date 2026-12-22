using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Only generated pixels and in-memory streams. No capture or app startup.
static class JpegMemoryChecks
{
    const string Prefix = "data:image/jpeg;base64,";
    const int MaxBytes = 3 * 1024 * 1024;
    static StreamWriter report;

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            if (args.Length == 0 || args.Length == 1 && args[0] == "--checks-only")
            {
                CheckSnapshots();
                CheckLimit();
                CheckConcurrentUrls();
                Console.WriteLine("通过 BGRA 快照所有权、同尺寸交替、裁切、JPEG 码流和 3 MiB 上限检查。");
            }
            else if ((args.Length == 2 || args.Length == 4 && args[2] == "--csv") && args[0] == "--pairs" && int.TryParse(args[1], out int pairs) && pairs >= 20 && pairs <= 401)
            {
                AppDomain.MonitoringIsEnabled = true;
                using var output = args.Length == 4 ?
                    new StreamWriter(new FileStream(args[3], FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)) : null;
                report = output;
                report?.WriteLine("source_w,source_h,image,pair,frame,mode,order,ms,managed_bytes,equal");
                Console.WriteLine("每组 {0} 对。耗时为同步编码及 Base64，分配为 AppDomain 托管字节。", pairs);
                Measure(640, 360, false, pairs);
                Measure(1440, 810, false, pairs);
                Measure(1440, 810, true, pairs);
            }
            else
                throw new ArgumentException("用法：JpegMemoryChecks.exe [--checks-only | --pairs 20..401 [--csv output.csv]]");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    // Reference path with the same JPEG quality and a separate exact-length byte array.
    static byte[] BaselineJpeg(BitmapSource image)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = 84 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = new MemoryStream())
        {
            encoder.Save(stream);
            return stream.ToArray();
        }
    }

    static string Baseline(BitmapSource image)
    {
        byte[] jpeg = BaselineJpeg(image);
        if (jpeg.Length > MaxBytes)
            throw new InvalidOperationException("窗口图像过大。请关闭画面后重试。");
        return Prefix + Convert.ToBase64String(jpeg);
    }

    static void CheckConcurrentUrls()
    {
        // Each caller supplies its own data. Include a partial buffer, boundary
        // changes for Base64 padding and a frame larger than the shared buffer.
        var lengths = new[] { 0, 1, 2, 3, 11, 12345, 32771, 786411, 786414, 910001 };
        System.Threading.Tasks.Parallel.For(0, lengths.Length * 3,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
            {
                int length = lengths[i % lengths.Length];
                var data = new byte[length + 61];
                new Random(97 + i).NextBytes(data);
                var expected = Prefix + Convert.ToBase64String(data, 0, length);
                Require(JpegDataUrl.Create(data, length) == expected, "并发编码与当前画面不一致。");
            });
        var sample = new byte[] { 1, 2 };
        Require(JpegDataUrl.Create(sample, 2) == Prefix + Convert.ToBase64String(sample),
            "大图编码后紧接的小图有残留。");
        Console.WriteLine("通过六路并发、Base64 边界、超长画面和连续切换。");
    }

    static void CheckSnapshots()
    {
        const int width = 319, height = 181, pitch = 1536;
        byte[] red = Pixels(width, height, 0, false), blue = Pixels(width, height, 1, false);
        BitmapSource first, second;
        IntPtr buffer = Marshal.AllocCoTaskMem(pitch * height);
        try
        {
            first = Snapshot(buffer, width, height, pitch, red);
            second = Snapshot(buffer, width, height, pitch, blue);
            Marshal.Copy(new byte[pitch * height], 0, buffer, pitch * height);
            CheckPixels(first, red);
            CheckPixels(second, blue);
        }
        finally { Marshal.FreeCoTaskMem(buffer); }

        string expectedFirst = Baseline(first), expectedSecond = Baseline(second);
        string firstUrl = Planner.ImageUrl(first);
        string secondUrl = Planner.ImageUrl(second);
        Require(firstUrl == expectedFirst && secondUrl == expectedSecond && firstUrl != secondUrl &&
            Planner.ImageUrl(first) == expectedFirst, "交替快照的 JPEG 与各自基线不一致。");
        CheckDecoded(firstUrl, width, height, true);
        CheckDecoded(secondUrl, width, height, false);

        var crop = new CroppedBitmap(second, new Int32Rect(37, 19, 119, 79));
        crop.Freeze();
        string cropped = Planner.ImageUrl(crop);
        Require(cropped == Baseline(crop), "裁切后的 JPEG 与基线不一致。");
        CheckDecoded(cropped, crop.PixelWidth, crop.PixelHeight, false);
        Require(Planner.ImageUrl(second) == expectedSecond, "小图编码后返回了错误的画面。");

        var unfrozen = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, red, width * 4);
        Require(Planner.ImageUrl(unfrozen) == expectedFirst, "未冻结的源位图编码与基线不一致。");
    }

    static BitmapSource Snapshot(IntPtr buffer, int width, int height, int pitch, byte[] pixels)
    {
        int rowBytes = width * 4;
        var padding = new byte[pitch - rowBytes];
        for (int i = 0; i < padding.Length; i++)
            padding[i] = 0xE7;
        for (int y = 0; y < height; y++)
        {
            IntPtr row = IntPtr.Add(buffer, y * pitch);
            Marshal.Copy(pixels, y * rowBytes, row, rowBytes);
            Marshal.Copy(padding, 0, IntPtr.Add(row, rowBytes), padding.Length);
        }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            buffer, (height - 1) * pitch + rowBytes, pitch);
        image.Freeze();
        return image;
    }

    static void CheckPixels(BitmapSource image, byte[] expected)
    {
        var actual = new byte[expected.Length];
        image.CopyPixels(actual, image.PixelWidth * 4, 0);
        for (int i = 0; i < actual.Length; i++)
            Require(actual[i] == expected[i], "借用平面覆盖后，位图像素或行距不正确。");
    }

    static void CheckDecoded(string url, int width, int height, bool red)
    {
        Require(url.StartsWith(Prefix, StringComparison.Ordinal), "JPEG data URL 前缀错误。");
        using (var stream = new MemoryStream(Convert.FromBase64String(url.Substring(Prefix.Length)), false))
        {
            var frame = new JpegBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            Require(frame.PixelWidth == width && frame.PixelHeight == height, "JPEG 解码尺寸不正确。");
            var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var sample = new byte[4];
            bitmap.CopyPixels(new Int32Rect(width / 2, height / 2, 1, 1), sample, 4, 0);
            Require(red ? sample[2] > sample[0] + 48 : sample[0] > sample[2] + 48,
                "JPEG 解码内容与该帧颜色不符。");
        }
    }

    static void CheckLimit()
    {
        var image = Fixture(4096, 2560, 683, true);
        Require(BaselineJpeg(image).Length > MaxBytes, "高熵夹具未超过 3 MiB。");
        try { Planner.ImageUrl(image); }
        catch (InvalidOperationException error) when (error.Message == "窗口图像过大。请关闭画面后重试。") { return; }
        throw new InvalidOperationException("JPEG 超限后仍返回了画面。");
    }

    static BitmapSource Fixture(int width, int height, int seed, bool noise)
    {
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            Pixels(width, height, seed, noise), width * 4);
        frame.Freeze();
        return frame;
    }

    static byte[] Pixels(int width, int height, int seed, bool noise)
    {
        var pixels = new byte[width * height * 4];
        if (noise)
            new Random(seed).NextBytes(pixels);
        else
        {
            bool red = (seed & 1) == 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = (y * width + x) * 4;
                    byte accent = (byte)(32 + 40 * ((x / 32 + y / 24) & 1));
                    pixels[at] = red ? accent : (byte)220;
                    pixels[at + 1] = (byte)(48 + y / 24 * 7 % 144);
                    pixels[at + 2] = red ? (byte)220 : accent;
                }
        }
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        return pixels;
    }

    static void Measure(int width, int height, bool noise, int pairs)
    {
        var frames = new[] { Fixture(width, height, 816, noise), Fixture(width, height, 817, noise) };
        var expected = new[] { Baseline(frames[0]), Baseline(frames[1]) };
        Require(expected[0] != expected[1], "同尺寸基准夹具内容相同。");
        for (int i = 0; i < 8; i++)
        {
            int frame = i & 1;
            Require(Baseline(frames[frame]) == expected[frame], "基线预热产生了不同码流。");
            Require(Planner.ImageUrl(frames[frame]) == expected[frame], "候选预热产生了不同码流。");
        }

        Func<BitmapSource, string> baseline = Baseline, candidate = Planner.ImageUrl;
        var oldSamples = new Samples(pairs);
        var newSamples = new Samples(pairs);
        for (int i = 0; i < pairs; i++)
        {
            int frame = i & 1;
            if ((i & 2) == 0)
            {
                oldSamples.Take(i, baseline, frames[frame], expected[frame]);
                newSamples.Take(i, candidate, frames[frame], expected[frame]);
            }
            else
            {
                newSamples.Take(i, candidate, frames[frame], expected[frame]);
                oldSamples.Take(i, baseline, frames[frame], expected[frame]);
            }
        }
        Console.WriteLine("{0}x{1} {2}，两帧 JPEG 字节 {3}/{4}", width, height, noise ? "噪声" : "色块",
            Convert.FromBase64String(expected[0].Substring(Prefix.Length)).Length,
            Convert.FromBase64String(expected[1].Substring(Prefix.Length)).Length);
        if (report != null)
            for (int i = 0; i < pairs; i++)
            {
                oldSamples.Record(width, height, noise, i, "copy", (i & 2) == 0 ? 1 : 2);
                newSamples.Record(width, height, noise, i, "stream", (i & 2) == 0 ? 2 : 1);
            }
        oldSamples.Report("基线");
        newSamples.Report("候选");
    }

    sealed class Samples
    {
        readonly double[] millis;
        long allocated;
        readonly long[] bytesPerSample;

        internal Samples(int count)
        {
            millis = new double[count];
            bytesPerSample = new long[count];
        }
        internal void Record(int width, int height, bool noise, int i, string mode, int order)
        {
            report.WriteLine("{0},{1},{2},{3},{4},{5},{6},{7:F6},{8},1", width, height, noise ? "noise" : "blocks",
                i + 1, i & 1, mode, order, millis[i], bytesPerSample[i]);
        }

        internal void Take(int index, Func<BitmapSource, string> encode, BitmapSource image, string expected)
        {
            var domain = AppDomain.CurrentDomain;
            long bytes = domain.MonitoringTotalAllocatedMemorySize;
            long start = Stopwatch.GetTimestamp();
            string url = encode(image);
            long elapsed = Stopwatch.GetTimestamp() - start;
            bytesPerSample[index] = domain.MonitoringTotalAllocatedMemorySize - bytes;
            allocated += bytesPerSample[index];
            millis[index] = elapsed * 1000.0 / Stopwatch.Frequency;
            Require(url == expected, "计时样本的 JPEG 与本帧基线不一致。");
        }

        internal void Report(string label)
        {
            Array.Sort(millis);
            int p50 = (int)Math.Ceiling(millis.Length * 0.50) - 1;
            int p95 = (int)Math.Ceiling(millis.Length * 0.95) - 1;
            Console.WriteLine("  {0} P50 {1:F3} ms  P95 {2:F3} ms  平均托管分配 {3:F0} B/次",
                label, millis[p50], millis[p95], (double)allocated / millis.Length);
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
