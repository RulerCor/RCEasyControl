using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// 每种存储方式在独立进程测量，输入为离屏合成内存。
static class CompactRawChecks
{
    const int Width = 3840, Height = 2160, Stride = Width * 4, Frames = 12;
    static readonly ConditionalWeakTable<BitmapSource, object> originals = new ConditionalWeakTable<BitmapSource, object>();
    static readonly ConditionalWeakTable<BitmapSource, Pressure> pressures = new ConditionalWeakTable<BitmapSource, Pressure>();

    sealed class Pressure
    {
        readonly long bytes;

        public Pressure(long size)
        {
            GC.AddMemoryPressure(size);
            bytes = size;
        }

        ~Pressure()
        {
            if (bytes > 0)
                GC.RemoveMemoryPressure(bytes);
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        try
        {
            Require(args.Length == 1, "指定 wpf、pressure、managed 或 pixels。");
            if (args[0] == "pixels")
            {
                CheckPixels();
                CheckConsumers();
            }
            else
            {
                Require(args[0] == "wpf" || args[0] == "pressure" || args[0] == "managed", "未知实验模式。");
                Measure(args[0]);
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static void Require(bool pass, string message)
    {
        if (!pass)
            throw new InvalidOperationException(message);
    }

    static double MiB(long bytes) => bytes / 1048576.0;
    static double Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);
    static byte Pixel(int x, int y, int channel, int stamp) => (byte)(x * 7 + y * 13 + channel * 23 + stamp);

    static void Fill(IntPtr source, int width, int height, int pitch, int stamp)
    {
        var row = new byte[pitch];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                for (int c = 0; c < 4; c++)
                    row[x * 4 + c] = Pixel(x, y, c, stamp);
            Marshal.Copy(row, 0, IntPtr.Add(source, y * pitch), pitch);
        }
    }

    static BitmapSource Bitmap(IntPtr source, int width, int height, int pitch)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            source, (height - 1) * pitch + width * 4, pitch);
        bitmap.Freeze();
        return bitmap;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static BitmapSource Pair(string mode, IntPtr source)
    {
        object full;
        if (mode == "managed")
            full = ExactPixels.CopyFrom(source, Stride, Width, Height);
        else
        {
            var bitmap = Bitmap(source, Width, Height, Stride);
            if (mode == "pressure")
                pressures.Add(bitmap, new Pressure((long)Stride * Height));
            full = bitmap;
        }
        var preview = Bitmap(source, 1440, 810, 1440 * 4);
        originals.Add(preview, full);
        return preview;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double Recheck(BitmapSource preview, Int32Rect area, byte[] buffer, int stamp)
    {
        long start = Stopwatch.GetTimestamp();
        Require(originals.TryGetValue(preview, out var original), "预览遗失同帧原图。");
        if (original is ExactPixels pixels)
            pixels.CopyPixels(area, buffer, area.Width * 4, 0);
        else
            ((BitmapSource)original).CopyPixels(area, buffer, area.Width * 4, 0);
        double elapsed = Ms(Stopwatch.GetTimestamp() - start);
        Verify(area, buffer, area.Width * 4, 0, stamp);
        return elapsed;
    }

    static void Verify(Int32Rect area, byte[] buffer, int stride, int offset, int stamp)
    {
        for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
                for (int c = 0; c < 4; c++)
                    if (buffer[offset + y * stride + x * 4 + c] != Pixel(area.X + x, area.Y + y, c, stamp))
                        throw new InvalidOperationException("BGRA 原图字节与合成帧不符。");
    }

    static void Measure(string mode)
    {
        var source = Marshal.AllocHGlobal(Stride * Height);
        try
        {
            Fill(source, Width, Height, Stride, 7);
            var area = new Int32Rect(Width - 25, Height - 25, 25, 25);
            var patch = new byte[area.Width * area.Height * 4];
            BitmapSource first = null;
            using (var process = Process.GetCurrentProcess())
            {
                process.Refresh();
                Console.WriteLine("轮,成对保存_ms,复核_us,工作集_MiB,进程峰值工作集_MiB,私有字节_MiB,托管堆_MiB,GC0,GC1,GC2");
                Report(0, 0, 0, process);
                for (int i = 0; i < Frames; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    var preview = Pair(mode, source);
                    double frameMs = Ms(Stopwatch.GetTimestamp() - start);
                    double patchMs = Recheck(preview, area, patch, 7);
                    Report(i + 1, frameMs, patchMs, process);
                    if (first == null)
                        first = preview;
                }
                Recheck(first, area, patch, 7);
            }
        }
        finally { Marshal.FreeHGlobal(source); }
    }

    static void Report(int round, double frameMs, double patchMs, Process process)
    {
        process.Refresh();
        Console.WriteLine("{0},{1:F3},{2:F3},{3:F2},{4:F2},{5:F2},{6:F2},{7},{8},{9}",
            round, frameMs, patchMs * 1000, MiB(process.WorkingSet64), MiB(process.PeakWorkingSet64),
            MiB(process.PrivateMemorySize64), MiB(GC.GetTotalMemory(false)), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    static void CheckPixels()
    {
        // The snapshot must own its pixels even after releasing an eight MiB source.
        foreach (int height in new[] { 1023, 1024, 1025 })
        {
            const int width = 2048, testStride = width * 4;
            var bufferPtr = Marshal.AllocHGlobal(testStride * height);
            ExactPixels captured;
            try
            {
                Fill(bufferPtr, width, height, testStride, height);
                captured = ExactPixels.CopyFrom(bufferPtr, testStride, width, height);
            }
            finally { Marshal.FreeHGlobal(bufferPtr); }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var stripe = new Int32Rect(0, height - 7, width, 7);
            var target = new byte[testStride * stripe.Height];
            captured.CopyPixels(stripe, target, testStride, 0);
            Verify(stripe, target, testStride, 0, height);
        }
        const int pitch = Stride + 256;
        var source = Marshal.AllocHGlobal(pitch * Height);
        ExactPixels first, second;
        try
        {
            Fill(source, Width, Height, pitch, 7);
            first = ExactPixels.CopyFrom(source, pitch, Width, Height);
            Fill(source, Width, Height, pitch, 109);
            second = ExactPixels.CopyFrom(source, pitch, Width, Height);
        }
        finally { Marshal.FreeHGlobal(source); }
        Parallel.Invoke(() => CheckPacked(first, 7), () => CheckPacked(second, 109), () => CheckPacked(first, 7));
        var patch = new Int32Rect(Width - 13, Height - 13, 13, 13);
        int stride = patch.Width * 4 + 5;
        var buffer = Enumerable.Repeat((byte)0xCD, patch.Height * stride + 3).ToArray();
        first.CopyPixels(patch, buffer, stride, 3);
        Verify(patch, buffer, stride, 3, 7);
        Require(buffer.Take(3).All(b => b == 0xCD), "目标偏移前的数据被改写。");
        for (int y = 0; y < patch.Height; y++)
            Require(buffer.Skip(3 + y * stride + patch.Width * 4).Take(5).All(b => b == 0xCD), "目标行尾填充被改写。");
        Reject(() => first.CopyPixels(new Int32Rect(Width, 0, 1, 1), buffer, stride, 0));
        Reject(() => first.CopyPixels(Int32Rect.Empty, buffer, stride, 0));
        Reject(() => first.CopyPixels(patch, buffer, 1, 0));
        Reject(() => first.CopyPixels(patch, buffer, stride, -1));
        Reject(() => first.CopyPixels(patch, buffer, stride, int.MaxValue));
        Reject(() => first.CopyPixels(patch, buffer, int.MaxValue, 0));
        Reject(() => first.CopyPixels(patch, new byte[1], stride, 0));
        Console.WriteLine("通过 4K 填充行、映射释放、逐字节 BGRA、并发读、精确边缘与目标偏移/越界复核。");
    }

    static void CheckPacked(ExactPixels pixels, int stamp)
    {
        const int rows = 16;
        var block = new byte[Stride * rows];
        for (int y = 0; y < Height; y += rows)
        {
            var area = new Int32Rect(0, y, Width, Math.Min(rows, Height - y));
            pixels.CopyPixels(area, block, Stride, 0);
            Verify(area, block, Stride, 0, stamp);
        }
    }

    static BitmapSource FrozenBitmap(int width, int height, byte[] data)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, data, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    static void CheckConsumers()
    {
        const int width = 341, height = 191, pw = 129, ph = 72;
        var data = new byte[width * height * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = 31;
            data[i + 1] = 72;
            data[i + 2] = 125;
            data[i + 3] = 255;
        }
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        ExactPixels full;
        try
        {
            full = ExactPixels.CopyFrom(handle.AddrOfPinnedObject(), width * 4, width, height);
        }
        finally { handle.Free(); }
        var preview = FrozenBitmap(pw, ph, new byte[pw * ph * 4]);
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var pairs = (ConditionalWeakTable<BitmapSource, ExactPixels>)typeof(GraphicsBridge).GetField("originals", hidden).GetValue(null);
        pairs.Add(preview, full);
        var frame = new Frame { View = new View { image = preview }, Bounds = new Rect(-390, -200, width, height) };
        int x = (int)((pw - .5) * width / pw), y = (int)((ph - .5) * height / ph);
        Require(GuideOverlay.TryMapPoint(frame, pw - 1, ph - 1, out var point) && point == new Point(-390 + x, -200 + y),
            "Guide 未按成对原图的两个轴还原像素中心。");
        frame.Bounds = new Rect(-390, -200, width + 1, height);
        Require(!GuideOverlay.TryMapPoint(frame, pw - 1, ph - 1, out _), "Guide 接受了错误的边界。");

        var pilot = typeof(PilotPointer);
        var box = Activator.CreateInstance(pilot.GetNestedType("Box", BindingFlags.NonPublic));
        box.GetType().GetField("Right").SetValue(box, width);
        box.GetType().GetField("Bottom").SetValue(box, height);
        var mapping = new object[] { preview, box, 0d, 0d };
        var original = (ExactPixels)pilot.GetMethod("Unscaled", hidden).Invoke(null, mapping);
        Require(ReferenceEquals(original, full), "Pointer 未从同一预览取得原图。");
        var convert = pilot.GetMethod("ToPixel", hidden);
        var pixelType = pilot.GetNestedType("Pixel", BindingFlags.NonPublic);
        var points = Array.CreateInstance(pixelType, 2);
        points.SetValue(convert.Invoke(null, new[] { preview, original, mapping[2], mapping[3], pw - 1, ph - 1 }), 0);
        points.SetValue(convert.Invoke(null, new[] { preview, original, mapping[2], mapping[3], pw / 2, ph / 2 }), 1);
        var edge = points.GetValue(0);
        Require((int)pixelType.GetField("X").GetValue(edge) == x && (int)pixelType.GetField("Y").GetValue(edge) == y,
            "Pointer 和 Guide 的成对像素中心不一致。");

        var area = (Int32Rect)pilot.GetMethod("RecheckArea", hidden).Invoke(null, new object[] { original, points });
        var bytes = new byte[area.Width * area.Height * 4];
        original.CopyPixels(area, bytes, area.Width * 4, 0);
        var match = pilot.GetMethod("MatchPixels", hidden);
        Action compare = () => match.Invoke(null, new object[] { original, FrozenBitmap(area.Width, area.Height, bytes), points, area });
        compare();
        int center = ((y - area.Y) * area.Width + x - area.X) * 4;
        bytes[center] += 3;
        compare();
        bytes[center] += 1;
        Refuse(compare, "附近的画面已改变");
        bytes[center] -= 4;
        bytes[center + 3] = 239;
        Refuse(compare, "透明或受保护");
        Console.WriteLine("通过 Guide 双轴像素中心和错误边界，Pointer 同帧原图、精确区域、颜色容差和透明拒绝。");
    }

    static void Refuse(Action action, string reason)
    {
        try
        {
            action();
        }
        catch (TargetInvocationException error) when (error.InnerException.Message.Contains(reason)) { return; }
        throw new InvalidOperationException("Pointer 未按预期拒绝：" + reason);
    }

    static void Reject(Action copy)
    {
        try
        {
            copy();
        }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException("无效区域或目标容量被接受。");
    }
}
