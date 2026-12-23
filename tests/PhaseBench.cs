using System;
using System.Threading.Tasks;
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
static class PhaseBench
{
    const int UpdateTest = 0x81a2;
    static readonly CancellationToken None = CancellationToken.None;
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, IntPtr lp, uint flags, int timeout, out IntPtr reply);
    static Color Chip(int id) => Color.FromArgb((id * 53 + 137) % 239 + 8, (id * 97 + 113) % 233 + 11, (id * 131 + 13) % 229 + 13);
    sealed class Fixture : F.Form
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
        protected override void WndProc(ref F.Message m)
        {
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
    // Delays deliberately precede the fixture's repaint and are excluded from wall times.
    // Each route sees the same set of offsets in a different deterministic order.
    sealed class Pace : IDisposable
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWaitableTimerEx(IntPtr sa, string name, uint flags, uint access);
        [DllImport("kernel32", SetLastError = true)]
        static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr routine, IntPtr arg, bool resume);
        [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
        // The fixture is placed at (0,0) on the primary display. Spread the
        // samples over one reported refresh, including virtual displays.
        [StructLayout(LayoutKind.Explicit, Size = 220)]
        struct DisplayMode
        {
            [FieldOffset(68)] internal ushort size;
            [FieldOffset(72)] internal uint fields;
            [FieldOffset(184)] internal uint frequency;
        }
        [DllImport("user32.dll", ExactSpelling = true)]
        static extern bool EnumDisplaySettingsW(IntPtr name, int index, ref DisplayMode mode);

        static int PhaseSpan()
        {
            if (Environment.GetEnvironmentVariable("RCE_BENCH_NO_PHASE") == "1") return 0;
            var mode = new DisplayMode { size = (ushort)Marshal.SizeOf<DisplayMode>() };
            if (EnumDisplaySettingsW(IntPtr.Zero, -1, ref mode) && (mode.fields & 0x00400000) != 0 &&
                mode.frequency >= 2 && mode.frequency <= 1000)
            {
                Console.WriteLine("Reported primary refresh {0} Hz", mode.frequency);
                return (int)Math.Round(1000000d / mode.frequency);
            }
            Console.WriteLine("Unknown display frequency, using 33333 us phase span");
            return 33333;
        }

        readonly IntPtr timer;
        readonly int[][] offsets;
        public Pace(int rounds, int workers)
        {
            timer = CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x100002);
            if (timer == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception();
            int span = PhaseSpan();
            offsets = new int[workers][];
            for (int k = 0; k < workers; k++)
            {
                var seq = offsets[k] = Enumerable.Range(0, rounds).Select(i => (int)((i + 0.5) * span / rounds)).ToArray();
                var r = new Random(12182 + k * 143 + rounds);
                for (int i = seq.Length - 1; i > 0; i--)
                {
                    int j = r.Next(i + 1);
                    int t = seq[i];
                    seq[i] = seq[j];
                    seq[j] = t;
                }
            }
        }
        internal int Delay(int worker, int i)
        {
            int us = i < 0 ? 0 : offsets[worker][i];
            if (us == 0)
                return 0;
            long due = -10L * us;
            if (!SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false) || WaitForSingleObject(timer, 1000) != 0)
                throw new InvalidOperationException("Phase timer error");
            return us;
        }
        public void Dispose()
        {
            if (timer != IntPtr.Zero)
                CloseHandle(timer);
        }
    }
    static double Ms(long ticks) => 1000.0 * ticks / Stopwatch.Frequency;
    static double P(List<double> data, double p) => data.OrderBy(x => x).ElementAt(Math.Max(0, (int)Math.Ceiling(p * data.Count) - 1));
    static void Validate(BitmapSource image, int id)
    {
        int midX = image.PixelWidth / 2, midY = image.PixelHeight / 2;
        var pixels = new byte[4];
        image.CopyPixels(new System.Windows.Int32Rect(midX, midY, 1, 1), pixels, 4, 0);
        var expected = Chip(id);
        if (Math.Abs(pixels[2] - expected.R) > 4 || Math.Abs(pixels[1] - expected.G) > 4 || Math.Abs(pixels[0] - expected.B) > 4)
            throw new InvalidOperationException("Frame mismatch at sample " + id + " (expected " + expected + ", observed " + pixels[2] + "," + pixels[1] + "," + pixels[0] + ")");
    }
    sealed class Worker : IDisposable
    {
        readonly Process p;
        readonly string name;
        public Worker(string binary, string route, Target target)
        {
            name = route;
            var start = new ProcessStartInfo(Path.GetFullPath(binary), "--read " + target.H.ToInt64() + " " + target.Pid + " " + target.Start + " " + route)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            p = Process.Start(start);
            if (Reply() != "ready")
            {
                Dispose();
                throw new InvalidOperationException(route + " not ready");
            }
        }
        string Reply()
        {
            var task = p.StandardOutput.ReadLineAsync();
            if (!task.Wait(15000) || task.Result == null)
                throw new Exception("Child not responding " + name);
            return task.Result;
        }
        public string Measure(int id, string category, int w, int h)
        {
            p.StandardInput.WriteLine(id + " " + category + " " + w + " " + h);
            var reply = Reply();
            if (reply.StartsWith("ERROR"))
                throw new Exception(reply);
            return name + "," + reply;
        }
        public void Dispose()
        {
            try
            {
                if (!p.HasExited)
                {
                    p.StandardInput.Close();
                    if (!p.WaitForExit(5000))
                        p.Kill();
                }
            }
            finally { p.Dispose(); }
        }
    }
    static void ReadLoop(string[] args)
    {
        var target = new Target { H = (IntPtr)long.Parse(args[1]), Pid = int.Parse(args[2]), Start = long.Parse(args[3]), Title = "Graphics sample" };
        using (var child = Process.GetProcessById(target.Pid))
            target.Exe = child.ProcessName;
        var mode = args[4];
        bool standard = mode.StartsWith("standard", StringComparison.Ordinal);
        Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", standard ? "standard" : "auto");
        if (GraphicsBridge.Enabled == standard)
            throw new InvalidOperationException("Incorrect route " + mode);
        target.Check();
        using var grant = GraphicsBridge.Lifetime.Retain(target.H);
        Console.WriteLine("ready");
        using (var proc = Process.GetCurrentProcess())
        {
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                try
                {
                    var cols = line.Split(' ');
                    int id = int.Parse(cols[0]), w = int.Parse(cols[2]), h = int.Parse(cols[3]);
                    string cat = cols[1];
                    bool crop = cat == "crop";
                    bool exact = cat == "exact" || crop;
                    const int cropW = 640, cropH = 160;
                    var region = crop ? new System.Windows.Int32Rect((w - cropW) / 2, (h - cropH) / 2, cropW, cropH) :
                        System.Windows.Int32Rect.Empty;
                    proc.Refresh();
                    var c = proc.TotalProcessorTime;
                    var g = GC.CollectionCount(0);
                    long begin = Stopwatch.GetTimestamp();
                    var v = Desktop.Scan(target, true, None, exact, false, region: region,
                        expectedWidth: crop ? w : 0, expectedHeight: crop ? h : 0);
                    long encoded = Stopwatch.GetTimestamp();
                    var jpg = Native.Encode(v.image);
                    long finish = Stopwatch.GetTimestamp();
                    proc.Refresh();
                    var cpu = (proc.TotalProcessorTime - c).TotalMilliseconds;
                    if (jpg.Length < 128 || standard != (v.frameRoute == 0))
                        throw new InvalidOperationException("Fallback or empty JPEG");
                    int outputWidth = crop ? cropW : Math.Min(w, 1440);
                    double outputHeight = crop ? cropH : h * (double)outputWidth / w;
                    if (v.image.PixelWidth != outputWidth || Math.Abs(v.image.PixelHeight - outputHeight) > (crop ? 0 : 1) ||
                        crop && (v.sourceWidth != w || v.sourceHeight != h || v.crop != region))
                        throw new Exception("Unexpected dimensions " + v.image.PixelWidth + "x" + v.image.PixelHeight);
                    string status = "PASS";
                    try
                    {
                        Validate(v.image, id);
                    }
                    catch (InvalidOperationException) { status = "STALE"; }
                    Console.WriteLine("{0},{1},{2:F4},{3:F4},{4:F4},{5:F4},{6:F4},{7:F4},{8:F4},{9},{10},{11},{12}",
                        status, v.frameRoute, Ms(finish - begin), Ms(encoded - begin), Ms(finish - encoded), cpu, v.setupUs / 1000d, v.frameUs / 1000d, v.copyUs / 1000d, jpg.Length, GC.CollectionCount(0) - g, proc.PrivateMemorySize64, proc.HandleCount);
                }
                catch (Exception ex) { Console.WriteLine("ERROR " + ex.Message.Replace("\n", " ").Replace("\r", " ")); }
            }
        }

    }
    static void Sweep(int w, int h, int rounds, StreamWriter results, string[] paths, string category)
    {
        using (var self = Process.GetCurrentProcess())
        using (var child = Process.Start(new ProcessStartInfo(self.MainModule.FileName, "--surface " + w + " " + h) { UseShellExecute = false, CreateNoWindow = true }))
        {
            var workers = new List<Worker>();
            try
            {
                Target target = null;
                for (int k = 0; k < 80 && target == null; k++)
                {
                    Thread.Sleep(60);
                    target = Native.List(child.Id).SingleOrDefault(t => t.Pid == child.Id && t.Start == child.StartTime.ToUniversalTime().Ticks);
                }
                target.Check();
                Thread.Sleep(240);
                var names = new List<string>();
                foreach (var path in paths)
                {
                    var split = path.Split('=');
                    workers.Add(new Worker(split[1], split[0], target));
                    names.Add(split[0]);
                }
                int id = 0;
                var samples = names.ToDictionary(s => s, s => new List<double>());
                var stale = names.ToDictionary(s => s, s => 0);
                int n = workers.Count;
                using var pace = new Pace(rounds, n);
                for (int i = -4; i < rounds; i++)
                {
                    // Rotate and reverse to balance first/last placement and driver cadence.
                    for (int j = 0; j < n; j++)
                    {
                        int k = ((i / 2 + 6 * n) + (i % 2 == 0 ? j : n - 1 - j)) % n;
                        id++;
                        long started = Stopwatch.GetTimestamp();
                        int delayUs = pace.Delay(k, i);
                        double actual = Ms(Stopwatch.GetTimestamp() - started);
                        IntPtr result;
                        if (SendMessageTimeout(target.H, UpdateTest, new IntPtr(id), IntPtr.Zero, 0x22, 1800, out result) == IntPtr.Zero || result.ToInt64() != id)
                            throw new Exception("No update receipt.");
                        string m = workers[k].Measure(id, category, w, h);
                        results.WriteLine("{0},{1},{2},{3},{4},{5},{6},{7:F4}", w, h, category, i, id, m, delayUs, actual);
                        if (i < 0)
                            continue;
                        string[] fields = m.Split(',');
                        samples[fields[0]].Add(double.Parse(fields[3], CultureInfo.InvariantCulture));
                        if (fields[1] != "PASS")
                            stale[fields[0]]++;
                    }
                }
                foreach (var key in names)
                    Console.WriteLine("{0}x{1} {2} {3} p50={4:F2} p95={5:F2} ms, {6}/{7} stale", w, h, category, key, P(samples[key], .5), P(samples[key], .95), stale[key], rounds);
                if (stale.Values.Any(n => n != 0))
                    throw new InvalidOperationException("A marker did not match the latest repaint. See the CSV.");
            }
            finally
            {
                foreach (var worker in workers)
                    worker.Dispose();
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
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            if (args.Length > 0 && args[0] == "--read")
            {
                Task.Run(() =>
                {
                    try { ReadLoop(args); }
                    finally { GraphicsBridge.Shutdown(); }
                }).GetAwaiter().GetResult();
                return 0;
            }
            if (args.Length < 5)
                throw new Exception("N path.csv preview,exact,crop 788,1920,2560,3840 standard=bin.exe [standardBaseline=bin.exe rcg=bin.exe]");
            int rounds = int.Parse(args[0]);
            if (rounds < 1 || rounds > 1000)
                throw new Exception("Invalid sample count");
            using (var writer = new StreamWriter(args[1], false, new System.Text.UTF8Encoding(false)) { AutoFlush = true })
            {
                writer.WriteLine("width,height,test,round,id,engine,result,route,total_ms,scan_ms,jpeg_ms,cpu_ms,setup_ms,wait_ms,copy_ms,jpeg_bytes,gen0,process_bytes,handles,planned_us,before_ms");
                foreach (string w in args[3].Split(','))
                {
                    int width = int.Parse(w);
                    foreach (string cat in args[2].Split(','))
                        Sweep(width, width == 788 ? 559 : width * 9 / 16, rounds, writer, args.Skip(4).ToArray(), cat);
                }
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
