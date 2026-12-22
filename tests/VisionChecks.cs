using System;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using F = System.Windows.Forms;

// Every pixel comes from the test process's own synthetic surface.
static class VisionChecks
{
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, IntPtr lp, uint flags, int timeout, out IntPtr reply);
    static void Assert(bool value, string message)
    {
        if (!value)
            throw new Exception(message);
    }
    static void Change(Target t, int id, bool privacy = false)
    {
        IntPtr answer;
        Assert(SendMessageTimeout(t.H, GraphicsChecks.UpdateTest + (privacy ? 1 : 0), new IntPtr(id), IntPtr.Zero,
            0x22, 2000, out answer) != IntPtr.Zero && answer.ToInt64() == (privacy ? 1 : id), "Surface update failed");
    }
    static async Task Reject(Func<Task> run)
    {
        try
        {
            await run();
        }
        catch (Exception e) when (e is InvalidOperationException || e is ArgumentException || e is CaptureUnavailable ||
            e is OperationCanceledException || e is TimeoutException || e.GetType() == typeof(Exception))
        {
            return;
        }
        throw new InvalidOperationException("Expected a refusal");
    }
    static async Task Validate(Target t, bool accelerated)
    {
        Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", accelerated ? "auto" : "standard");
        using (var lifetime = new CancellationTokenSource(45000))
        {
            var ct = lifetime.Token;
            var scope = new Session(t, true, true, false, true);
            try
            {
                Change(t, 1);
                var first = await scope.Read(true, false, ct);
                GraphicsChecks.Validate(first.View.image, 1);
                Assert(first.View.sourceWidth == 2560 && first.View.sourceHeight == 1440, "Unscaled dimensions");
                Assert(first.View.image.PixelWidth == 1440 && first.View.image.PixelHeight == 810, "Preview dimensions");
                await Reject(() => scope.Detail(first, new Int32Rect(1436, 0, 8, 8), false, ct));
                Assert(scope.Last == null, "Invalid region must consume previous observation");
                var original = await scope.Read(true, false, ct);
                Change(t, 2);
                var detail = await scope.Detail(original, new Int32Rect(630, 360, 180, 90), false, ct);
                Assert(!detail.PointGrant && detail.View.crop == new Int32Rect(1120, 640, 320, 160), "Region mapping");
                Assert(detail.View.image.PixelWidth == 320 && detail.View.image.PixelHeight == 160, "Region dimensions");
                Assert(detail.View.frameRoute == (accelerated ? 5 : 0), "Region route");
                GraphicsChecks.Validate(detail.View.image, 2);
                await Reject(() => scope.Detail(detail, new Int32Rect(0, 0, 10, 10), false, ct));
                var full = await scope.Read(true, false, ct, false);
                var big = await scope.Detail(full, new Int32Rect(90, 45, 1260, 720), false, ct);
                Assert(big.View.image.PixelWidth == 1440 && big.View.frameRoute == (accelerated ? 6 : 0), "Scaled ROI route");
                GraphicsChecks.Validate(big.View.image, 2);
                full = await scope.Read(true, false, ct, false);
                Change(t, 3);
                var changed = await scope.WaitChange(full, new Int32Rect(696, 380, 48, 50), 1800, ct);
                Assert(changed.Difference.ChangedPixels > 500 && changed.Difference.Bounds.Width >= 38, "Changed area");
                GraphicsChecks.Validate(changed.View.image, 3);
                await Reject(() => scope.WaitChange(changed, new Int32Rect(70, 180, 30, 20), 100, ct));
                var privacy = await scope.Read(true, false, ct, false);
                Change(t, 17, true);
                try
                {
                    await Reject(() => scope.Detail(privacy, new Int32Rect(10, 10, 120, 90), false, ct));
                }
                finally { Change(t, 0, true); }
                Assert(scope.Last == null, "No observation after a protected change");
                var denied = new Session(t, true, false, false, false);
                await Reject(() => denied.Stream(720, 80, 500, f => true, ct));
                denied.End();
                Console.WriteLine("PASS {0} exact and scaled regions, transition, stale IDs, bounds and protected frames", GraphicsBridge.Name);
            }
            finally { scope.End(); }
        }
    }
    static async Task Watch(Target t, int count, string path)
    {
        Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", "auto");
        var session = new Session(t, true, true, false, true);
        var timings = new List<double>();
        var copy = new List<double>();
        var receipt = new Stopwatch();
        int next = 10, frames = 0, repeated = 0;
        int current = -1;
        var data = new List<string> { "id,ms,copy_us,route" };
        try
        {
            Change(t, next);
            using (var deadline = new CancellationTokenSource(40000))
            {
                await session.Stream(960, 33, 32000, f =>
                {
                    Assert(!f.PointGrant && f.View.token == null && session.Last == null, "Preview became actionable");
                    Assert(f.View.image.IsFrozen && f.View.image.PixelWidth == 960 && f.View.image.PixelHeight == 540, "Stream format");
                    frames++;
                    double took = receipt.Elapsed.TotalMilliseconds;
                    try
                    {
                        GraphicsChecks.Validate(f.View.image, next);
                    }
                    catch (InvalidOperationException)
                    {
                        if (current < 0)
                            throw;
                        GraphicsChecks.Validate(f.View.image, current);
                        repeated++;
                        return true;
                    }
                    if (receipt.IsRunning)
                    {
                        timings.Add(took);
                        copy.Add(f.View.copyUs / 1000.0);
                        data.Add(string.Format(CultureInfo.InvariantCulture, "{0},{1:F4},{2},{3}", next, took, f.View.copyUs, f.View.frameRoute));
                    }
                    if (timings.Count >= count)
                        return false;
                    current = next;
                    Change(t, ++next);
                    receipt.Restart();
                    return true;
                }, deadline.Token);
            }
            Assert(timings.Count == count, "Missing stream states " + timings.Count);
            if (path != null)
                File.WriteAllLines(path, data);
            Console.WriteLine("PASS WGC live. n={0}, frames={1}, repeated={2}, repaint-to-managed p50={3:F2} p95={4:F2}, copy p50={5:F2} ms",
                timings.Count, frames, repeated, timings.OrderBy(x => x).ElementAt((int)Math.Ceiling(count * .5) - 1),
                timings.OrderBy(x => x).ElementAt((int)Math.Ceiling(count * .95) - 1), copy.OrderBy(x => x).ElementAt((int)Math.Ceiling(count * .5) - 1));
            using (var cancel = new CancellationTokenSource(4500))
            {
                int observed = 0;
                await Reject(() => session.Stream(720, 100, 10000, f => { observed++; cancel.Cancel(); return true; }, cancel.Token));
                Assert(observed == 1 && session.Last == null, "Cancellation");
            }
            int protectedCount = 0;
            try
            {
                await Reject(() => session.Stream(720, 100, 2000, f =>
                {
                    protectedCount++;
                    Change(t, 17, true);
                    return true;
                }, CancellationToken.None));
            }
            finally { Change(t, 0, true); }
            Assert(protectedCount == 1, "Private content escaped");
            Assert(session.Last == null, "Token retained");
            using (var idleDeadline = new CancellationTokenSource(5000))
            {
                int idleFrames = 0;
                await session.Stream(960, 60, 1100, f => { idleFrames++; return true; }, idleDeadline.Token);
                Assert(idleFrames > 0 && idleFrames < 21, "Unbounded idle observations");
                Console.WriteLine("PASS cancellation, privacy, no action grant and {0} frames during 1.1 s static test", idleFrames);
            }
        }
        finally { session.End(); }
    }
    static async Task Run(int rounds, string path)
    {
        using (var p = Process.GetCurrentProcess())
        using (var child = Process.Start(new ProcessStartInfo(p.MainModule.FileName, "--fixture") { UseShellExecute = false, CreateNoWindow = true }))
        {
            try
            {
                Target target = null;
                for (int n = 0; n < 80 && target == null; n++)
                {
                    await Task.Delay(60);
                    target = Native.List(child.Id).SingleOrDefault(t => t.Pid == child.Id && t.Start == child.StartTime.ToUniversalTime().Ticks);
                }
                target.Check();
                await Task.Delay(200);
                await Validate(target, false);
                Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", "auto");
                if (GraphicsBridge.Enabled)
                {
                    Assert(GraphicsBridge.CanWatch && GraphicsBridge.Capabilities.abi == 2, "Missing RCG watch ABI");
                    await Validate(target, true);
                    await Task.Delay(300);
                    await Watch(target, rounds, path);
                }
            }
            finally
            {
                GraphicsBridge.Reset(IntPtr.Zero);
                child.Refresh();
                if (!child.HasExited)
                {
                    child.CloseMainWindow();
                    if (!child.WaitForExit(2000))
                        child.Kill();
                }
            }
        }
    }
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            if (args.Length > 0 && args[0] == "--fixture")
            {
                F.Application.EnableVisualStyles();
                F.Application.Run(new GraphicsChecks.Fixture(2560, 1440));
                return 0;
            }
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            Task.Run(() => Run(args.Length > 0 ? int.Parse(args[0]) : 10, args.Length > 1 ? args[1] : null)).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
