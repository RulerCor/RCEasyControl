using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

// Wait for a change made by the test application itself. Measure from the moment
// the fixture has repainted, not from the start of the intentional idle period.
static class TransitionBench
{
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, int msg, IntPtr id, IntPtr other, int flags, int timeout, out IntPtr result);

    static void Paint(Target target, int id)
    {
        target.Check();
        if (SendMessageTimeout(target.H, GraphicsChecks.UpdateTest, new IntPtr(id), IntPtr.Zero, 0x22, 2000, out var result) == IntPtr.Zero
            || result.ToInt64() != id)
            throw new InvalidOperationException("Test window stopped responding");
    }
    static double Milliseconds(long ticks) => 1000d * ticks / Stopwatch.Frequency;
    static double Percentile(List<double> values, double p) => values.OrderBy(v => v).ElementAt((int)Math.Ceiling(values.Count * p) - 1);

    static async Task Run(int count, string path)
    {
        using var process = Process.GetCurrentProcess();
        using var fixture = Process.Start(new ProcessStartInfo(process.MainModule.FileName, "--fixture") { UseShellExecute = false, CreateNoWindow = true });
        Session session = null;
        try
        {
            Target t = null;
            for (int n = 0; n < 80 && t == null; n++)
            {
                await Task.Delay(65);
                t = Native.List(fixture.Id).SingleOrDefault(w => w.Pid == fixture.Id && w.Start == fixture.StartTime.ToUniversalTime().Ticks);
            }
            t.Check();
            using var csv = new StreamWriter(path, false, new System.Text.UTF8Encoding(false));
            csv.WriteLine("id,kind,route,wait_ms,change_to_result_ms,host_cpu_ms,total_ms,changed_pixels,prior_token_invalid");
            var random = new Random(88213);
            var samples = new List<double>();
            var costs = new List<double>();
            int id = 1;
            Paint(t, id);
            session = new Session(t, true, true, false, false);
            var first = await session.Read(true, false, CancellationToken.None, false);
            GraphicsChecks.Validate(first.View.image, id);
            for (int i = -3; i < count; i++)
            {
                // Sweep over the phase of the waiter's sleep, including longer quiet periods.
                int wait = i < 0 ? 200 : i % 5 == 0 ? random.Next(18, 110) : random.Next(200, 1080);
                Int32Rect? roi = (i & 1) == 0 ? new Int32Rect(680, 365, 80, 80) : (Int32Rect?)null;
                using var stop = new CancellationTokenSource(5200);
                var before = process.TotalProcessorTime;
                var start = Stopwatch.GetTimestamp();
                var oldToken = first.View.token;
                var pending = session.WaitChange(first, roi, 3000, stop.Token);
                await Task.Delay(wait, stop.Token);
                Paint(t, ++id);
                long changed = Stopwatch.GetTimestamp();
                var frame = await pending;
                var end = Stopwatch.GetTimestamp();
                var elapsed = Milliseconds(end - changed);
                double cost = (process.TotalProcessorTime - before).TotalMilliseconds;
                GraphicsChecks.Validate(frame.View.image, id);
                bool invalid = false;
                try
                {
                    session.Match(oldToken);
                }
                catch { invalid = true; }
                if (!invalid || frame.Difference?.Changed != true || frame.PointGrant || session.Last != frame || frame.View.token == null ||
                    session.Match(frame.View.token) != frame)
                    throw new Exception("Invalid change acknowledgement");
                first = frame;
                if (i < 0)
                    continue;
                csv.WriteLine("{0},{1},{2},{3},{4:F4},{5:F3},{6:F3},{7},1", i, roi.HasValue ? "region" : "full", frame.View.frameRoute,
                    wait, elapsed, cost, Milliseconds(end - start), frame.Difference.ChangedPixels);
                csv.Flush();
                samples.Add(elapsed);
                costs.Add(cost);
            }
            Console.WriteLine("{0} n={1} valid, repaint to verified change p50/p95/p99={2:F2}/{3:F2}/{4:F2} ms, host mean CPU={5:F2} ms",
                GraphicsBridge.Name, samples.Count, Percentile(samples, .5), Percentile(samples, .95), Percentile(samples, .99), costs.Average());
        }
        finally
        {
            session?.End();
            fixture.Refresh();
            if (!fixture.HasExited)
            {
                fixture.CloseMainWindow();
                if (!fixture.WaitForExit(2000))
                    fixture.Kill();
            }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            if (args.Length == 1 && args[0] == "--fixture")
            {
                Forms.Application.EnableVisualStyles();
                Forms.Application.Run(new GraphicsChecks.Fixture(2560, 1440));
                return 0;
            }
            if (args.Length != 3 || args[0] != "--input-desktop" || !int.TryParse(args[1], out int n) || n < 1 || n > 1000)
                throw new ArgumentException("TransitionBench --input-desktop <n> <output.csv>");
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            Task.Run(() => Run(n, args[2])).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
