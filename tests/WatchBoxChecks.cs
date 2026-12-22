using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using F = System.Windows.Forms;

// Never opens a supplied HWND. Each run spawns its own synthetic form. The output
// files contain numbers only. Use the input desktop for a working WGC compositor.
static class WatchBoxChecks
{
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, IntPtr lp, uint flags, int timeout, out IntPtr reply);
    static void Check(bool valid, string message)
    {
        if (!valid)
            throw new InvalidOperationException(message);
    }
    static void Change(Target target, int id, bool protection = false)
    {
        target.Check();
        var result = SendMessageTimeout(target.H, GraphicsChecks.UpdateTest + (protection ? 1 : 0),
            (IntPtr)id, IntPtr.Zero, 0x22, 1800, out var reply);
        Check(result != IntPtr.Zero && reply.ToInt64() == (protection ? 1 : id), "Fixture unavailable");
    }
    static void Deny(Action action, string test)
    {
        try
        {
            action();
        }
        catch (Exception e) when (test == "overflow" && e.Message == "此观察范围不可用。" ||
            test == "stale preview" && e is CaptureUnavailable && e.Message.Contains("0x80070057") ||
            test == "resized source" && e is CaptureUnavailable && e.Message.Contains("目标尺寸已变化") ||
            test == "cancellation" && e is OperationCanceledException ||
            test == "protected target" && e is CaptureUnavailable && e.Message.Contains("保护"))
        {
            return;
        }
        throw new InvalidOperationException("Accepted " + test);
    }
    static View First(Target target, GraphicsBridge.PreviewBox? box)
    {
        using var cut = new CancellationTokenSource(4000);
        View sample = null;
        GraphicsBridge.Watch(target, 1440, 33, 3000, cut.Token, v => { sample = v; return false; }, box);
        Check(sample != null && sample.token == null && sample.image.IsFrozen, "Required read-only preview");
        return sample;
    }
    static void CheckPixels(Target target, View main, Int32Rect requested)
    {
        var box = new GraphicsBridge.PreviewBox(main, requested);
        var v = First(target, box);
        Check(v.frameRoute == 7 && v.image.PixelWidth == box.width && v.image.PixelHeight == box.height &&
            v.sourceWidth == main.sourceWidth && v.sourceHeight == main.sourceHeight, "Wrong box");
        var actual = new byte[4 * box.width * box.height];
        var expected = new byte[actual.Length];
        main.image.CopyPixels(requested, expected, box.width * 4, 0);
        v.image.CopyPixels(actual, box.width * 4, 0);
        Check(actual.SequenceEqual(expected), "Different grid " + requested);
    }
    static void Integrity(Target target, View sample, bool scaled)
    {
        int width = sample.image.PixelWidth, height = sample.image.PixelHeight;
        foreach (var r in new[] {
            new Int32Rect(0, 0, 1, 1), new Int32Rect(width - 1, height - 1, 1, 1),
            new Int32Rect(5, 9, 307, 165), new Int32Rect(width - 155, 0, 155, height),
            new Int32Rect(width / 2 - 41, height / 2 - 39, 83, 81), new Int32Rect(0, 0, width, height)
        })
            CheckPixels(target, sample, r);
        var full = First(target, null);
        Check(full.frameRoute != 7 && full.image.PixelWidth == width, "Full read contaminated");
        CheckPixels(target, full, new Int32Rect(0, 0, width, height));
        var area = new Int32Rect(12, 12, 64, 64);
        var b = new GraphicsBridge.PreviewBox(sample, area);
        b.left = int.MaxValue;
        Deny(() => First(target, b), "overflow");
        b = new GraphicsBridge.PreviewBox(sample, area);
        b.previewWidth--;
        Deny(() => First(target, b), "stale preview");
        b = new GraphicsBridge.PreviewBox(sample, area);
        if (scaled)
        {
            b.sourceWidth += 16;
            b.sourceHeight += 9;
        }
        else
        {
            b.sourceWidth++;
            b.previewWidth++;
        }
        Deny(() => First(target, b), "resized source");
        b = new GraphicsBridge.PreviewBox(sample, area);
        int count = 0;
        using (var cancel = new CancellationTokenSource(4000))
        {
            Deny(() => GraphicsBridge.Watch(target, 1440, 33, 3500, cancel.Token, v =>
            {
                ++count;
                cancel.Cancel();
                return true;
            }, b), "cancellation");
        }
        Check(count == 1, "Delivery after cancellation");
        count = 0;
        try
        {
            using var cancel = new CancellationTokenSource(4000);
            Deny(() => GraphicsBridge.Watch(target, 1440, 33, 3500, cancel.Token, v =>
            {
                ++count;
                Change(target, 17, true);
                return true;
            }, b), "protected target");
        }
        finally { Change(target, 0, true); }
        Check(count == 1, "Read beyond revocation");
        Console.WriteLine("PASS {0}x{1} six boxes, full restore, overflow, size, revoke and cancel", sample.sourceWidth, sample.sourceHeight);
    }
    static double P(List<double> x, double q) => x.OrderBy(v => v).ElementAt((int)Math.Ceiling(x.Count * q) - 1);
    static void Measure(Target target, View sample, int rounds, StreamWriter csv, int batch, bool useTile)
    {
        var area = new Int32Rect(680, 365, 80, 80);
        GraphicsBridge.PreviewBox? box = useTile ? new GraphicsBridge.PreviewBox(sample, area) : (GraphicsBridge.PreviewBox?)null;
        using var cut = new CancellationTokenSource(60000);
        using var host = Process.GetCurrentProcess();
        long cpu = 0;
        int id = 11 + batch * 317, taken = -3, repeated = 0;
        var latency = new List<double>();
        var transfer = new List<double>();
        var clock = new Stopwatch();
        Change(target, id);
        GraphicsBridge.Watch(target, 1440, 33, 55000, cut.Token, v =>
        {
            double ms = clock.Elapsed.TotalMilliseconds;
            Check(v.token == null && v.image.IsFrozen && (v.frameRoute == 7) == useTile, "Misrouted frame");
            try
            {
                GraphicsChecks.Validate(v.image, id);
            }
            catch (InvalidOperationException)
            {
                if (!clock.IsRunning)
                    throw;
                GraphicsChecks.Validate(v.image, id - 1);
                ++repeated;
                return true;
            }
            if (taken >= 0)
            {
                latency.Add(ms);
                transfer.Add(v.copyUs / 1000d);
                csv.WriteLine("{0},{1},{2},{3},{4},{5},{6:F4},{7},{8}", batch, taken, useTile ? "tile" : "full", v.frameRoute, v.image.PixelWidth, v.image.PixelHeight, ms, v.copyUs, repeated);
            }
            if (++taken >= rounds)
                return false;
            if (taken == 0)
                cpu = host.TotalProcessorTime.Ticks;
            Change(target, ++id);
            clock.Restart();
            return true;
        }, box);
        Check(taken == rounds, "Stream did not complete");
        Console.WriteLine("PASS batch {0} {1} samples={2} copy={3:F3}/{4:F3} ms elapsed={5:F2}/{6:F2} ms mean host CPU={7:F2} ms repeats={8}", batch, useTile ? "tile" : "full", rounds, P(transfer, .5), P(transfer, .95), P(latency, .5), P(latency, .95), (host.TotalProcessorTime.Ticks - cpu) / 10000d / rounds, repeated);
    }
    static void Run(int width, int height, int count, StreamWriter csv)
    {
        using var self = Process.GetCurrentProcess();
        using var child = Process.Start(new ProcessStartInfo(self.MainModule.FileName, "--fixture " + width + " " + height)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
        try
        {
            Target target = null;
            for (int i = 0; i < 80 && target == null; i++)
            {
                Thread.Sleep(60);
                target = Native.List(child.Id).SingleOrDefault(t => t.Pid == child.Id && t.Start == child.StartTime.ToUniversalTime().Ticks);
            }
            target.Check();
            using var grant = GraphicsBridge.Lifetime.Retain(target.H);
            Thread.Sleep(200);
            var sample = First(target, null);
            Check(sample.sourceWidth == width && sample.sourceHeight == height, "Wrong original geometry");
            Integrity(target, sample, width > 1440);
            if (count > 0 && width == 3840)
                for (int i = 0; i < 4; i++)
                    Measure(target, sample, count, csv, i, i == 1 || i == 2);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.CloseMainWindow();
                if (!child.WaitForExit(1800))
                    child.Kill();
            }
        }
    }
    [MTAThread]
    static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Length == 3 && args[0] == "--fixture")
        {
            var ui = new Thread(() =>
            {
                F.Application.EnableVisualStyles();
                F.Application.Run(new GraphicsChecks.Fixture(int.Parse(args[1]), int.Parse(args[2])));
            });
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            ui.Join();
            return 0;
        }
        try
        {
            Check((args.Length == 1 || args.Length == 3) && args[0] == "--input-desktop", "Usage: --input-desktop [rounds output.csv]");
            if (!GraphicsBridge.CanWatchBox)
            {
                Console.WriteLine("SKIP optional RCG box observation");
                return 0;
            }
            int count = args.Length == 3 ? int.Parse(args[1]) : 0;
            Check(count >= 0 && count <= 400, "rounds must be in 0..400");
            using var output = count == 0 ? null : new StreamWriter(args[2], false, new System.Text.UTF8Encoding(false));
            output?.WriteLine("batch,round,mode,route,width,height,repaint_ms,copy_us,repeats");
            foreach (var w in new[] { 960, 1920, 2560, 2880, 3840 })
                Run(w, w * 9 / 16, count, output);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { GraphicsBridge.Shutdown(); }
    }
}
