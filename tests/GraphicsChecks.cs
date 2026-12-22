using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Linq;
using System.Globalization;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Drawing;
using F = System.Windows.Forms;

// This test uses only its own generated window. Each sample has a new, independently
// verifiable colour in its centre. Timings include both privacy checks and JPEG.
static class GraphicsChecks
{
    internal const int UpdateTest = 0x81a2;
    static readonly CancellationToken None = CancellationToken.None;
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, IntPtr lp, uint flags, int timeout, out IntPtr reply);
    internal static Color Chip(int id) => Color.FromArgb((id * 53 + 137) % 239 + 8, (id * 97 + 113) % 239 + 8, (id * 131 + 13) % 239 + 8);
    internal sealed class Fixture : F.Form
    {
        int id;
        public Fixture(int w, int h)
        {
            StartPosition = F.FormStartPosition.Manual;
            Location = new Point(2, 2);
            FormBorderStyle = F.FormBorderStyle.None;
            Text = "Graphics sample";
            AutoScaleMode = F.AutoScaleMode.None;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            ClientSize = new Size(w, h);
            Shown += (sender, eventArgs) => { SetWindowPos(Handle, new IntPtr(1), 0, 0, w, h, 0x10); Refresh(); };
            var label = new F.Label { AutoSize = true, Text = "RCEasyControl   图形回读  0123456789", Left = 42, Top = 52, Font = new Font("Microsoft YaHei UI", 18), BackColor = Color.White };
            var second = new F.Label { AutoSize = true, Text = "上海     苏州     Windows", Left = 42, Top = 132, BackColor = Color.White };
            var input = new F.TextBox { AccessibleName = "Destination", Left = 42, Top = 180, Width = 200, Text = "RCEasyControl" };
            var button = new F.Button { Left = 260, Top = 180, Text = "查询" };
            Controls.AddRange(new F.Control[] { label, second, input, button });
        }
        protected override bool ShowWithoutActivation => true;
        protected override void OnPaint(F.PaintEventArgs e)
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            var g = e.Graphics;
            g.Clear(Color.White);
            using (var a = new Pen(Color.FromArgb(217, 219, 216), 2))
                for (int x = 0; x < w; x += 64)
                    g.DrawLine(a, x, 0, x, h);
            using (var ink = new SolidBrush(Color.FromArgb(23, 26, 27)))
                g.FillRectangle(ink, 0, 0, w, 38);
            using (var accent = new SolidBrush(Color.FromArgb(255, 107, 57)))
                g.FillRectangle(accent, 12, 12, 82, 12);
            using (var p = new SolidBrush(Chip(id)))
                g.FillRectangle(p, w / 2 - 36, h / 2 - 36, 72, 72);
            using (var b = new SolidBrush(Color.Black))
            {
                for (int i = 0; i < 128; i++)
                    g.FillRectangle(b, 30 + i * 4, h - 112, 1 + (i / 32), 80);
            }
        }
        [DllImport("user32")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
        protected override void WndProc(ref F.Message m)
        {
            if (m.Msg == UpdateTest + 1)
            {
                m.Result = SetWindowDisplayAffinity(Handle, (uint)m.WParam.ToInt32()) ? new IntPtr(1) : IntPtr.Zero;
                return;
            }
            if (m.Msg == UpdateTest)
            {
                id = m.WParam.ToInt32();
                Refresh();
                m.Result = (IntPtr)id;
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == 0x24 && m.LParam != IntPtr.Zero)
            {
                Marshal.WriteInt32(m.LParam, 32, 6000);
                Marshal.WriteInt32(m.LParam, 36, 4000);
            }
        }
    }
    static double Ms(long ticks) => 1000.0 * ticks / Stopwatch.Frequency;
    static double P(List<double> data, double p) => data.OrderBy(x => x).ElementAt(Math.Max(0, (int)Math.Ceiling(p * data.Count) - 1));
    internal static void Validate(BitmapSource image, int id)
    {
        int midX = image.PixelWidth / 2, midY = image.PixelHeight / 2;
        var pixels = new byte[4];
        image.CopyPixels(new System.Windows.Int32Rect(midX, midY, 1, 1), pixels, 4, 0);
        var expected = Chip(id);
        if (Math.Abs(pixels[2] - expected.R) > 4 || Math.Abs(pixels[1] - expected.G) > 4 || Math.Abs(pixels[0] - expected.B) > 4)
            throw new InvalidOperationException("Frame mismatch at sample " + id + " (expected " + expected + ", observed " + pixels[2] + "," + pixels[1] + "," + pixels[0] + ")");
    }
    static void Test(int w, int h, int rounds, string folder, bool exact)
    {
        using (var self = Process.GetCurrentProcess())
        using (var child = Process.Start(new ProcessStartInfo(self.MainModule.FileName, "--surface " + w + " " + h) { UseShellExecute = false, CreateNoWindow = true }))
        {
            try
            {
                Target target = null;
                for (int k = 0; k < 80 && target == null; k++)
                {
                    Thread.Sleep(60);
                    target = Native.List(child.Id).SingleOrDefault(t => t.Pid == child.Id && t.Start == child.StartTime.ToUniversalTime().Ticks);
                }
                if (target == null)
                    throw new Exception("Surface failed to open.");
                target.Check();
                Thread.Sleep(240);
                int id = 0;
                Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", "auto");
                using var grant = GraphicsBridge.Lifetime.Retain(target.H);
                var modes = GraphicsBridge.Enabled ? new[] { "standard", "auto" } : new[] { "standard" };
                var all = modes.ToDictionary(m => m, m => new List<double>());
                var jpeg = modes.ToDictionary(m => m, m => new List<double>());
                var gpu = modes.ToDictionary(m => m, m => new List<double>());
                var setup = modes.ToDictionary(m => m, m => new List<double>());
                var wait = modes.ToDictionary(m => m, m => new List<double>());
                var cpu = modes.ToDictionary(m => m, m => 0.0);
                var routes = modes.ToDictionary(m => m, m => 0u);
                foreach (string name in modes)
                {
                    Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", name);
                    var cold = Stopwatch.StartNew();
                    var initial = Desktop.Scan(target, true, None, exact, false);
                    Native.Encode(initial.image);
                    if (initial.image.PixelWidth != Math.Min(w, 1440) || Math.Abs(initial.image.PixelHeight - h * (double)Math.Min(w, 1440) / w) > 1)
                        throw new Exception("Unexpected size for " + w + "x" + h + " = " + initial.image.PixelWidth + "x" + initial.image.PixelHeight);
                    Validate(initial.image, 0);
                    Console.WriteLine("{0}x{1} {2} route {3}, first pass {4} ms, image {5}x{6}", w, h, name, initial.frameRoute, cold.ElapsedMilliseconds, initial.image.PixelWidth, initial.image.PixelHeight);
                    if (!string.IsNullOrEmpty(folder))
                        File.WriteAllBytes(Path.Combine(folder, name + "-" + w + ".png"), Native.Encode(initial.image, true));
                }
                for (int i = -2; i < rounds; i++)
                {
                    foreach (string mode in (i % 2 == 0 ? modes : modes.Reverse()))
                    {
                        Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", mode);
                        id++;
                        target.Check();
                        IntPtr result;
                        if (SendMessageTimeout(target.H, UpdateTest, new IntPtr(id), IntPtr.Zero, 0x22, 1500, out result) == IntPtr.Zero || result.ToInt64() != id)
                            throw new Exception("No update receipt.");
                        self.Refresh();
                        var c = self.TotalProcessorTime;
                        long start = Stopwatch.GetTimestamp();
                        var current = Desktop.Scan(target, true, None, exact, false);
                        long encoded = Stopwatch.GetTimestamp();
                        var jpg = Native.Encode(current.image);
                        long finish = Stopwatch.GetTimestamp();
                        self.Refresh();
                        var used = (self.TotalProcessorTime - c).TotalMilliseconds;
                        if (jpg.Length < 128)
                            throw new Exception("Empty JPEG.");
                        Validate(current.image, id);
                        if (mode == "auto" && current.frameRoute == 0)
                            throw new Exception("Plugin unexpectedly fell back to standard.");
                        if (i < 0)
                            continue;
                        all[mode].Add(Ms(finish - start));
                        jpeg[mode].Add(Ms(finish - encoded));
                        gpu[mode].Add(current.copyUs / 1000.0);
                        setup[mode].Add(current.setupUs / 1000.0);
                        wait[mode].Add(current.frameUs / 1000.0);
                        routes[mode] = current.frameRoute;
                        cpu[mode] += used;
                    }
                }
                foreach (string m in modes)
                {
                    Console.WriteLine(
                        "{0}x{1} {2} route={3} n={4} total p50={5:F2} p95={6:F2} cpu={7:F2} encodeP50={8:F2} setupP50={9:F2} waitP50={10:F2} copyP50={11:F2} ms",
                        w, h, m, routes[m], rounds, P(all[m], .5), P(all[m], .95), cpu[m] / rounds, P(jpeg[m], .5), P(setup[m], .5), P(wait[m], .5), P(gpu[m], .5));
                }
                Console.WriteLine("PASS " + id + " new frames validated");
            }
            finally
            {
                // Closing the last lease releases this fixture without touching other windows.
                child.Refresh();
                if (!child.HasExited)
                {
                    child.CloseMainWindow();
                    if (!child.WaitForExit(1800))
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
            if (args.Length == 3 && args[0] == "--surface")
            {
                F.Application.EnableVisualStyles();
                F.Application.Run(new Fixture(int.Parse(args[1]), int.Parse(args[2])));
                return 0;
            }
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            int n = args.Length > 0 ? int.Parse(args[0]) : 8;
            if (n < 1 || n > 500)
                throw new ArgumentException("Choose 1–500 samples.");
            string folder = args.Length > 1 ? args[1] : null;
            if (folder != null)
                Directory.CreateDirectory(folder);
            System.Threading.Tasks.Task.Run(() =>
            {
                Test(788, 559, n, folder, false);
                Test(1920, 1080, n, folder, false);
                Test(2560, 1440, n, folder, false);
                Test(3840, 2160, n, folder, false);
            }).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
