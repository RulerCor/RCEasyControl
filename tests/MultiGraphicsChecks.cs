using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Drawing.Color;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

static class MultiGraphicsChecks
{
    const string PrivatePrefix = "RCEasyControl-RangeChecks-";
    const int PresentMessage = 0x81a3;
    const int ValidationLines = 32;
    const int MaxPreview = 1440;
    const uint NoActivate = 0x10, NoOwnerOrder = 0x200;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly int[] Widths = { 1920, 2560, 3840 };
    static readonly int[] Limits = { 720, 960, 1440 };
    static readonly CancellationToken None = CancellationToken.None;

    sealed class Failure : Exception
    {
        public Failure(string reason) : base(reason) { }
    }

    static void Require(bool condition, string reason)
    {
        if (!condition)
            throw new Failure(reason);
    }

    static string Fault(Exception error)
    {
        if (error is Failure || error is CaptureUnavailable)
            return error.Message;
        if (Closed(error))
            return "目标已关闭";
        switch (error.Message)
        {
            case "窗口或控件已变化，请重新读取窗口。":
            case "当前权限无法读取此窗口的控件。":
            case "无法读取此窗口的控件，窗口可能正在变化或未响应。":
            case "窗口的 UI 自动化服务没有及时响应。":
            case "窗口的 UI 自动化信息不可用，请重新读取窗口。":
            case "窗口的 UI 自动化信息无效，请重新读取窗口。":
            case "目标窗口的 UI 自动化身份不匹配。":
            case "无法识别控件身份，请重新读取窗口。":
            case "窗口返回了重复的控件身份，请重新读取。":
            case "窗口包含其他进程的内容。请关闭画面，仅用控件。":
            case "上一次窗口控件读取仍在等待系统响应，请稍后重新读取。":
            case "当前读取的窗口较多，请稍后重试。":
            case Desktop.Incomplete:
                return error.Message;
        }
        return error.GetType().Name + " 0x" + error.HResult.ToString("X8");
    }

    static bool Closed(Exception error) =>
        error.Message.StartsWith("窗口已关闭、最小化或身份改变", StringComparison.Ordinal);

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        CultureInfo.CurrentCulture = Invariant;
        try
        {
            if (args.Length == 4 && args[0] == "--fixture")
            {
                int id = int.Parse(args[1]), shape = int.Parse(args[2]);
                Require(id >= 1 && id <= 6 && shape == (id - 1) % Widths.Length &&
                    (args[3] == "edge" || args[3] == "private"), "合成窗口参数无效。");
                return RunFixture(id, shape, args[3] == "edge");
            }

            Require((args.Length == 4 || args.Length == 5 && args[4] == "--edge") &&
                (args[0] == "standard" || args[0] == "rcg") &&
                (args[1] == "exact" || args[1] == "preview"),
                "用法：MultiGraphicsChecks.exe <standard|rcg> <exact|preview> <3|6> <N> [--edge]");
            int count, n;
            Require(int.TryParse(args[2], out count) && (count == 3 || count == 6), "窗口数须为 3 或 6。");
            Require(int.TryParse(args[3], out n) && n >= 1 && n <= 30, "每窗口暖样本数 N 须为 1 至 30。");
            bool edge = args.Length == 5;
            Placement(edge);
            var run = new Run(args[0], args[1] == "exact", count, n, edge);
            return run.Execute();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(Fault(error));
            return 1;
        }
    }

    static string DesktopName(IntPtr desktop)
    {
        var name = new StringBuilder(256);
        Require(desktop != IntPtr.Zero &&
            GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out _), "无法确认桌面。");
        return name.ToString();
    }

    static Point Placement(bool edge)
    {
        string current = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
        if (!edge)
        {
            Require(current.StartsWith(PrivatePrefix, StringComparison.Ordinal), "请通过 PrivateRun 启动，或显式指定 --edge。");
            return Point.Empty;
        }
        var input = OpenInputDesktop(0, false, 1);
        try
        {
            Require(DesktopName(input) == current, "边角模式需要在当前输入桌面启动。");
        }
        finally { if (input != IntPtr.Zero) CloseDesktop(input); }
        var monitor = Forms.Screen.AllScreens.Select(screen => screen.Bounds)
            .OrderByDescending(rect => rect.Right).ThenByDescending(rect => rect.Bottom).First();
        return new Point(monitor.Right - 1, monitor.Bottom - 1);
    }

    static int RunFixture(int id, int shape, bool edge)
    {
        int result = 1;
        // EOF also stops the fixture if the runner exits before disposing its children.
        var parent = new Thread(() => { Console.In.Read(); Environment.Exit(1); }) { IsBackground = true };
        parent.Start();
        var ui = new Thread(() =>
        {
            try
            {
                Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException, true);
                using (var window = new Surface(id, Placement(edge)))
                {
                    window.Present(shape, 0, false);
                    window.Shown += (_, __) =>
                    {
                        window.Place(shape);
                        Console.WriteLine(window.Handle.ToInt64().ToString(Invariant));
                    };
                    Forms.Application.Run(window);
                    result = window.WasActivated ? 1 : 0;
                }
            }
            catch (Exception error) { Console.Error.WriteLine(Fault(error)); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        return result;
    }

    static uint Stamp(int id, int generation) => ((uint)id << 24) | (uint)generation;

    static Color Background(uint stamp) => Color.FromArgb(
        8 + (int)((stamp * 53UL + 137) % 239),
        8 + (int)((stamp * 97UL + 113) % 233),
        8 + (int)((stamp * 131UL + 13) % 229));

    static Color Tile(uint stamp, bool solid, int x, int y)
    {
        if (solid || (x != 0 && x != 3) || (y != 0 && y != 3))
            return Background(stamp);
        int corner = (x == 0 ? 0 : 1) + (y == 0 ? 0 : 2);
        int value = (int)((stamp >> (8 * corner)) & 255);
        return Color.FromArgb(16 + (value >> 4) * 14, 16 + (value & 15) * 14, 32 + corner * 53);
    }

    sealed class Surface : Forms.Form
    {
        readonly Point position;
        readonly int id;
        public bool WasActivated
        {
            get; private set;
        }

        public Surface(int id, Point position)
        {
            this.id = id;
            this.position = position;
            Text = "多窗口合成图";
            StartPosition = Forms.FormStartPosition.Manual;
            FormBorderStyle = Forms.FormBorderStyle.None;
            AutoScaleMode = Forms.AutoScaleMode.None;
            ShowInTaskbar = false;
            Location = position;
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var settings = base.CreateParams;
                // NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT
                settings.ExStyle |= 0x080800A0;
                return settings;
            }
        }

        public void Place(int shape)
        {
            int w = Widths[shape], h = w * 9 / 16;
            Require(SetWindowPos(Handle, new IntPtr(1), position.X, position.Y, w, h, NoActivate | NoOwnerOrder) &&
                Location == position && ClientSize == new Size(w, h) && !WasActivated, "合成窗口置底、尺寸或激活状态异常。");
        }

        public void Present(int shape, int generation, bool solid)
        {
            int w = Widths[shape], h = w * 9 / 16;
            uint stamp = Stamp(id, generation);
            using (var image = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(image))
                {
                    g.Clear(Background(stamp));
                    if (!solid)
                        for (int y = 0; y <= 3; y += 3)
                            for (int x = 0; x <= 3; x += 3)
                                using (var brush = new SolidBrush(Tile(stamp, false, x, y)))
                                    g.FillRectangle(brush, Rectangle.FromLTRB(x * w / 4, y * h / 4, (x + 1) * w / 4, (y + 1) * h / 4));
                }
                Place(shape);
                var dc = CreateCompatibleDC(IntPtr.Zero);
                Require(dc != IntPtr.Zero, "无法创建合成图内存设备。");
                IntPtr bitmap = IntPtr.Zero, original = IntPtr.Zero;
                try
                {
                    bitmap = image.GetHbitmap(Color.Black);
                    original = SelectObject(dc, bitmap);
                    var dimensions = new Size(w, h);
                    var origin = Point.Empty;
                    var blend = new Blend { alpha = 255, format = 1 };
                    Require(original != IntPtr.Zero && original != new IntPtr(-1) &&
                        UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref dimensions, dc, ref origin, 0, ref blend, 2),
                        "无法呈交合成图。");
                }
                finally
                {
                    if (original != IntPtr.Zero && original != new IntPtr(-1))
                        SelectObject(dc, original);
                    if (bitmap != IntPtr.Zero)
                        DeleteObject(bitmap);
                    DeleteDC(dc);
                }
            }
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == PresentMessage)
            {
                int shape = message.LParam.ToInt32() & 3;
                int generation = message.WParam.ToInt32();
                Present(shape, generation, (message.LParam.ToInt32() & 4) != 0);
                message.Result = new IntPtr(Stamp(id, generation));
                return;
            }
            if (message.Msg == 6 && (message.WParam.ToInt64() & 0xffff) != 0)
                WasActivated = true;
            base.WndProc(ref message);
            if (message.Msg == 0x24 && message.LParam != IntPtr.Zero)
            {
                Marshal.WriteInt32(message.LParam, 32, 4096);
                Marshal.WriteInt32(message.LParam, 36, 2304);
            }
        }
    }

    sealed class Fixture : IDisposable
    {
        public readonly int Id;
        public readonly Target Target;
        public readonly byte[] PreviewPixels;
        readonly Process process;

        public Fixture(int id, bool edge, bool preview)
        {
            Id = id;
            if (preview)
                PreviewPixels = new byte[MaxPreview * (MaxPreview * 9 / 16) * 4];
            process = Process.Start(new ProcessStartInfo(typeof(MultiGraphicsChecks).Assembly.Location,
                "--fixture " + id + " " + ((id - 1) % Widths.Length) + (edge ? " edge" : " private"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            });
            try
            {
                var reply = process.StandardOutput.ReadLineAsync();
                long handle = 0;
                Require(reply.Wait(5000) && long.TryParse(reply.Result, out handle) && handle != 0,
                    "合成窗口启动超时或回执无效。");
                Target = new Target { H = new IntPtr(handle), Pid = process.Id, Start = Native.Start(process.Id) };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }

        public void Paint(Sample sample)
        {
            Target.Check();
            Require(SendMessageTimeout(Target.H, PresentMessage, new IntPtr(sample.Generation),
                new IntPtr(sample.Shape | (sample.Solid ? 4 : 0)), 0x22, 2000, out var reply) != IntPtr.Zero &&
                reply.ToInt64() == Stamp(Id, sample.Generation), "合成窗口重绘超时或回执无效。");
        }

        public void Exit()
        {
            Target.Check();
            Require(PostMessage(Target.H, 0x10, IntPtr.Zero, IntPtr.Zero) && process.WaitForExit(2500) &&
                process.ExitCode == 0, "合成目标未正常退出。");
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    if (Target != null && Native.GetWindowThreadProcessId(Target.H, out int pid) != 0 && pid == process.Id)
                        PostMessage(Target.H, 0x10, IntPtr.Zero, IntPtr.Zero);
                    if (!process.WaitForExit(500))
                    {
                        process.Kill();
                        process.WaitForExit(2000);
                    }
                }
            }
            finally { process.Dispose(); }
        }
    }

    sealed class Sample
    {
        public Fixture Fixture;
        public int Shape, Generation, Maximum, SourceWidth, SourceHeight, Width, Height;
        public bool Solid, ExpectedExit;
        public uint Route, SetupUs, FrameUs, CopyUs;
        public long Start, Finish, Closing, Exited;
        public double Materialize;
        public string Status = "成功", Error = "";
        public BitmapSource Image;
        public ExactPixels Original;
        public double Latency => Ms(Finish - Start);
    }

    sealed class Batch
    {
        public string Phase;
        public int Index, Overlap;
        public Sample[] Samples;
        public double Wall, Cpu;
        public long Working, Private, LifetimePeak;
        public int Passed => Samples.Count(sample => sample.Status == "成功");
        public int Failed => Samples.Count(sample => sample.Status == "失败");
    }

    sealed class Run
    {
        readonly string backend, capture, placement;
        readonly bool exact, edge, graphics;
        readonly int count, repeats;
        readonly string directory;
        readonly List<Fixture> fixtures = new List<Fixture>();
        readonly List<Batch> batches = new List<Batch>();
        readonly byte[] validationBlock = new byte[3840 * 4 * ValidationLines];
        int generation;

        public Run(string backend, bool exact, int count, int repeats, bool edge)
        {
            this.backend = backend;
            this.exact = exact;
            this.edge = edge;
            this.count = count;
            this.repeats = repeats;
            graphics = backend != "standard";
            capture = exact ? "exact" : "preview";
            placement = edge ? "edge" : "private";
            directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "multi-results",
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", Invariant) + "-" + backend + "-" + capture + "-" + count + "-" + placement);
        }

        public int Execute()
        {
            Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", graphics ? "auto" : "standard");
            Require(!graphics || GraphicsBridge.Enabled && (GraphicsBridge.Capabilities.features & 64) != 0,
                "RCG 未通过加载校验，或未提供访问帧接口。");
            Directory.CreateDirectory(directory);
            Console.WriteLine("结果 " + Path.GetFileName(directory));
            var grants = new List<IDisposable>();
            try
            {
                for (int id = 1; id <= count; id++)
                    fixtures.Add(new Fixture(id, edge, !exact));
                // First-use UIA initialization is separate from first-use WGC.
                // Check each provider once without starting a capture session.
                foreach (var fixture in fixtures)
                {
                    grants.Add(GraphicsBridge.Lifetime.Retain(fixture.Target.H));
                    Desktop.ReadView(fixture.Target, true, None, true);
                }
                using (var process = Process.GetCurrentProcess())
                {
                    Measure(process, "cold", false);
                    if (batches[0].Passed == 0)
                        return 1;
                    Measure(process, "warmup", false);
                    Measure(process, "warmup", false);
                    for (int i = 0; i < repeats; i++)
                        Measure(process, "warm", false);
                    Measure(process, "solid", true);
                    Measure(process, "resize", false, rotate: true);
                    Measure(process, "exit", false, rotate: true, exit: true);
                    Measure(process, "survivors", false, rotate: true);
                }
                foreach (var fixture in fixtures.Take(count - 1))
                    fixture.Exit();
                return batches.Any(batch => batch.Failed != 0) || batches.Single(batch => batch.Phase == "exit").Overlap == 0 ? 1 : 0;
            }
            finally
            {
                try
                {
                    WriteReports();
                }
                finally
                {
                    try
                    {
                        foreach (var grant in grants)
                            grant.Dispose();
                        GraphicsBridge.Shutdown();
                    }
                    finally { foreach (var fixture in fixtures) fixture.Dispose(); }
                }
            }
        }

        void Measure(Process process, string phase, bool solid, bool rotate = false, bool exit = false)
        {
            int current = ++generation;
            var batch = new Batch { Phase = phase, Index = current };
            var active = phase == "survivors" ? fixtures.Take(count - 1) : fixtures;
            batch.Samples = active.Select(f => new Sample
            {
                Fixture = f,
                Generation = current,
                Solid = solid,
                ExpectedExit = exit && f.Id == count,
                Shape = (f.Id - 1 + (rotate ? 1 : 0)) % Widths.Length,
                Maximum = exact ? MaxPreview : Limits[(f.Id + current) % Limits.Length]
            }).ToArray();
            foreach (var sample in batch.Samples)
                sample.Fixture.Paint(sample);
            // Keep presentation and the compositor settle interval outside the capture measurements.
            Thread.Sleep(35);
            using (var ready = new CountdownEvent(batch.Samples.Length))
            using (var start = new ManualResetEventSlim())
            {
                var readers = batch.Samples.Select(sample => Task.Factory.StartNew(() =>
                {
                    ready.Signal();
                    start.Wait();
                    Read(sample);
                }, None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                ready.Wait();
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                SampleMemory(batch, process);
                long begin = Stopwatch.GetTimestamp();
                start.Set();
                while (!Task.WaitAll(readers, 10))
                    SampleMemory(batch, process);
                long end = Stopwatch.GetTimestamp();
                process.Refresh();
                batch.Cpu = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                batch.Wall = Ms(end - begin);
                SampleMemory(batch, process);
                batch.LifetimePeak = process.PeakWorkingSet64;
            }
            foreach (var sample in batch.Samples)
            {
                if (sample.Image != null)
                {
                    try
                    {
                        Validate(sample);
                    }
                    catch (Exception error) { sample.Status = "失败"; sample.Error = Fault(error); }
                    finally { sample.Image = null; sample.Original = null; }
                }
                if (sample.Status == "失败")
                    Console.Error.WriteLine("{0} 窗口 {1} 第 {2} 批 {3}", phase, sample.Fixture.Id, current, sample.Error);
            }
            if (exit)
            {
                var victim = batch.Samples.Single(s => s.ExpectedExit);
                if (victim.Exited != 0)
                    batch.Overlap = batch.Samples.Count(s => !s.ExpectedExit && s.Start <= victim.Exited && s.Finish >= victim.Closing);
                if (batch.Overlap == 0)
                    Console.Error.WriteLine("退出阶段没有观测到采集与目标退出重叠。");
            }
            batches.Add(batch);
            Console.WriteLine("{0} 第 {1} 批 {2}/{3} 帧通过，{4:F1} ms", phase, current, batch.Passed,
                batch.Samples.Count(s => !s.ExpectedExit), batch.Wall);
        }

        void Read(Sample sample)
        {
            sample.Start = Stopwatch.GetTimestamp();
            try
            {
                if (sample.ExpectedExit)
                {
                    sample.Closing = Stopwatch.GetTimestamp();
                    sample.Fixture.Exit();
                    sample.Exited = Stopwatch.GetTimestamp();
                }
                Target target = sample.Fixture.Target;
                if (exact)
                    ReadFull(target, sample);
                else
                {
                    var view = Desktop.Scan(target, true, None, exact: false, maximum: sample.Maximum);
                    sample.Image = view.image;
                    sample.SourceWidth = view.sourceWidth;
                    sample.SourceHeight = view.sourceHeight;
                    sample.Route = view.frameRoute;
                    sample.SetupUs = view.setupUs;
                    sample.FrameUs = view.frameUs;
                    sample.CopyUs = view.copyUs;
                }
                Require(!sample.ExpectedExit, "已退出目标仍返回画面。");
                Require(sample.Image != null, "采集没有返回画面。");
                sample.Width = sample.Original?.PixelWidth ?? sample.Image.PixelWidth;
                sample.Height = sample.Original?.PixelHeight ?? sample.Image.PixelHeight;
                if (!exact)
                {
                    Require(sample.Width == sample.Maximum && sample.Height == sample.Maximum * 9 / 16, "预览输出尺寸异常。");
                    long begin = Stopwatch.GetTimestamp();
                    // WPF may defer standard scaling up to the first pixel read.
                    // Both preview paths must deliver full pixels before timing stops.
                    Bgra(sample.Image).CopyPixels(sample.Fixture.PreviewPixels, sample.Width * 4, 0);
                    sample.Materialize = Ms(Stopwatch.GetTimestamp() - begin);
                }
            }
            catch (Exception error)
            {
                sample.Image = null;
                sample.Original = null;
                if (sample.ExpectedExit && sample.Exited != 0 && Closed(error))
                    sample.Status = "已拒绝";
                else
                {
                    sample.Status = "失败";
                    sample.Error = Fault(error);
                }
            }
            finally { sample.Finish = Stopwatch.GetTimestamp(); }
        }

        void ReadFull(Target target, Sample sample)
        {
            // Desktop.Scan caps the displayed image. Read full source pixels with the
            // same target/privacy checks on both sides of the window-only capture.
            Desktop.CheckCapture(target, None);
            Native.RequireVisibleFrame(target.H);
            if (graphics)
            {
                sample.Image = GraphicsBridge.TryVisit(target, true, false, false, None, MaxPreview, Int32Rect.Empty, 0, 0, out var plane);
                Require(sample.Image != null, "RCG 原图访问帧失败。");
                // PairV2 also makes a preview. Validate the full-size plane of the same acquisition.
                GraphicsBridge.TryOriginal(sample.Image, out sample.Original);
                if ((GraphicsBridge.Capabilities.features & 128) != 0 && Math.Max(plane.sourceWidth, plane.sourceHeight) > MaxPreview)
                    Require(sample.Original != null && Math.Max(sample.Image.PixelWidth, sample.Image.PixelHeight) == MaxPreview,
                        "成对采集缺少匹配的原图或预览。");
                sample.SourceWidth = plane.sourceWidth;
                sample.SourceHeight = plane.sourceHeight;
                sample.Route = plane.route;
                sample.SetupUs = plane.setupUs;
                sample.FrameUs = plane.frameUs;
                sample.CopyUs = plane.copyUs;
            }
            else
            {
                IntPtr pixels = IntPtr.Zero;
                try
                {
                    int hr = Take(target.H, out pixels, out int w, out int h);
                    Require(hr == 0, "标准原图失败 0x" + hr.ToString("X8"));
                    Require(pixels != IntPtr.Zero && w > 0 && h > 0 && (long)w * h <= 32000000, "标准原图尺寸无效。");
                    sample.Image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * h * 4, w * 4);
                    sample.Image.Freeze();
                    sample.SourceWidth = w;
                    sample.SourceHeight = h;
                }
                finally { if (pixels != IntPtr.Zero) Marshal.FreeCoTaskMem(pixels); }
            }
            Desktop.CheckCapture(target, None);
            Native.RequireVisibleFrame(target.H);
        }

        void Validate(Sample sample)
        {
            Require(graphics ? exact ? sample.Route == 1 : sample.Route == 2 || sample.Route == 4 : sample.Route == 0,
                "采集路由不符，实际 " + sample.Route);
            int w = Widths[sample.Shape], h = w * 9 / 16;
            int outW = exact ? w : sample.Maximum, outH = outW * 9 / 16;
            Require(sample.SourceWidth == w && sample.SourceHeight == h && sample.Width == outW && sample.Height == outH,
                string.Format(Invariant, "源或输出尺寸异常，实际 {0}×{1} → {2}×{3}", sample.SourceWidth, sample.SourceHeight, sample.Width, sample.Height));
            int stride = outW * 4;
            var image = exact && sample.Original == null ? Bgra(sample.Image) : null;
            var block = exact ? validationBlock : sample.Fixture.PreviewPixels;
            int margin = exact || sample.Solid ? 0 : 2;
            // The bands containing scaled tile boundaries can interpolate two colors.
            // Check all pixels elsewhere, including the whole image for exact/solid.
            var colors = new Color[4, 4];
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                    colors[y, x] = Tile(Stamp(sample.Fixture.Id, sample.Generation), sample.Solid, x, y);
            for (int top = 0; top < outH; top += ValidationLines)
            {
                int rows = Math.Min(ValidationLines, outH - top);
                if (exact)
                {
                    var area = new Int32Rect(0, top, outW, rows);
                    if (sample.Original != null)
                        sample.Original.CopyPixels(area, block, stride, 0);
                    else
                        image.CopyPixels(area, block, stride, 0);
                }
                for (int line = 0; line < rows; line++)
                {
                    int y = top + line, ty = TileAt(y, outH);
                    if (NearSeam(y, ty, outH, margin))
                        continue;
                    for (int tx = 0; tx < 4; tx++)
                    {
                        int left = tx * outW / 4 + (tx > 0 ? margin : 0);
                        int right = (tx + 1) * outW / 4 - (tx < 3 ? margin : 0);
                        Color color = colors[ty, tx];
                        int tolerance = exact ? 0 : 1;
                        int row = exact ? line : y;
                        for (int x = left, p = row * stride + left * 4; x < right; x++, p += 4)
                            if (Math.Abs(block[p] - color.B) > tolerance || Math.Abs(block[p + 1] - color.G) > tolerance ||
                                Math.Abs(block[p + 2] - color.R) > tolerance)
                                throw new Failure(string.Format(Invariant,
                                    "像素不符 ({0},{1})，期望 {2:X6}，实际 {3:X6}", x, y, color.ToArgb() & 0xffffff,
                                    (block[p + 2] << 16) | (block[p + 1] << 8) | block[p]));
                    }
                }
            }
            if (sample.Original != null && sample.Solid && sample.Fixture.Id == 1)
                ValidateExactRegion(sample);
        }

        static void ValidateExactRegion(Sample sample)
        {
            var area = new Int32Rect(sample.SourceWidth - 13, sample.SourceHeight - 13, 13, 13);
            var fresh = Desktop.Scan(sample.Fixture.Target, true, None, region: area,
                expectedWidth: sample.SourceWidth, expectedHeight: sample.SourceHeight);
            Require(fresh.frameRoute == 5 && fresh.crop == area && fresh.image.Format == PixelFormats.Bgra32 &&
                fresh.image.PixelWidth == area.Width && fresh.image.PixelHeight == area.Height, "真实复核区域尺寸或路由异常。");
            int stride = area.Width * 4;
            var expected = new byte[stride * area.Height];
            var actual = new byte[expected.Length];
            sample.Original.CopyPixels(area, expected, stride, 0);
            fresh.image.CopyPixels(actual, stride, 0);
            Require(actual.SequenceEqual(expected), "真实复核区域与同帧原图的 BGRA 字节不一致。");
        }

        static int TileAt(int value, int size) => ((value + 1) * 4 - 1) / size;
        static bool NearSeam(int y, int tile, int h, int margin) =>
            tile > 0 && y < tile * h / 4 + margin || tile < 3 && y >= (tile + 1) * h / 4 - margin;
        static BitmapSource Bgra(BitmapSource source) => source.Format == PixelFormats.Bgra32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        static void SampleMemory(Batch batch, Process process)
        {
            process.Refresh();
            batch.Working = Math.Max(batch.Working, process.WorkingSet64);
            batch.Private = Math.Max(batch.Private, process.PrivateMemorySize64);
        }

        void WriteReports()
        {
            using (var samples = Csv("samples", "phase,batch,window,generation,requested_source_w,requested_source_h,maximum,source_w,source_h,out_w,out_h,route,latency_ms,materialize_ms,setup_us,frame_us,copy_us,status,error"))
            using (var counts = Csv("batches", "phase,batch,passed,failed,rejected,exit_overlapped,elapsed_ms,frames_per_s,cpu_ms,cpu_one_core_pct,peak_ws_mib,peak_private_mib,lifetime_peak_ws_mib"))
            using (var windows = Csv("windows", "phase,window,n,p50_ms,p95_ms"))
            using (var phases = Csv("phases", "phase,batches,passed,failed,rejected,elapsed_ms,frames_per_s,cpu_ms,cpu_one_core_pct,peak_ws_mib,peak_private_mib,lifetime_peak_ws_mib"))
            {
                foreach (var b in batches)
                {
                    Row(counts, b.Phase, b.Index, b.Passed, b.Failed, b.Samples.Count(s => s.Status == "已拒绝"),
                        b.Overlap, b.Wall, Rate(b.Passed, b.Wall), b.Cpu, 100 * b.Cpu / b.Wall, MiB(b.Working), MiB(b.Private), MiB(b.LifetimePeak));
                    foreach (var s in b.Samples)
                        Row(samples, b.Phase, b.Index, s.Fixture.Id, s.Generation, Widths[s.Shape], Widths[s.Shape] * 9 / 16,
                            s.Maximum, s.SourceWidth, s.SourceHeight, s.Width, s.Height, s.Route, s.Latency, s.Materialize,
                            s.SetupUs, s.FrameUs, s.CopyUs, s.Status, s.Error);
                }
                foreach (var group in batches.GroupBy(b => b.Phase))
                {
                    int passed = group.Sum(b => b.Passed);
                    double wall = group.Sum(b => b.Wall), cpu = group.Sum(b => b.Cpu);
                    Row(phases, group.Key, group.Count(), passed, group.Sum(b => b.Failed),
                        group.Sum(b => b.Samples.Count(s => s.Status == "已拒绝")), wall, Rate(passed, wall),
                        cpu, 100 * cpu / wall, MiB(group.Max(b => b.Working)), MiB(group.Max(b => b.Private)), MiB(group.Max(b => b.LifetimePeak)));
                    foreach (var lane in group.SelectMany(b => b.Samples).Where(s => s.Status == "成功").GroupBy(s => s.Fixture.Id))
                    {
                        var values = lane.Select(s => s.Latency).OrderBy(value => value).ToArray();
                        Row(windows, group.Key, lane.Key, values.Length, Percentile(values, .5), Percentile(values, .95));
                    }
                }
            }
        }

        StreamWriter Csv(string name, string header)
        {
            var writer = new StreamWriter(Path.Combine(directory, name + ".csv"), false, new UTF8Encoding(true));
            writer.WriteLine("backend,capture,placement,windows,warm_n," + header);
            return writer;
        }

        void Row(StreamWriter writer, string phase, params object[] values)
        {
            writer.WriteLine(string.Join(",", new object[] { backend, capture, placement, count, repeats, phase }.Concat(values).Select(Cell)));
        }

        static string Cell(object value)
        {
            if (value is double d)
                return d.ToString("0.000", Invariant);
            if (value is string s)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return Convert.ToString(value, Invariant);
        }
    }

    static double Percentile(double[] ordered, double p) => ordered[(int)Math.Ceiling(ordered.Length * p) - 1];
    static double Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);
    static double MiB(long bytes) => bytes / 1048576.0;
    static double Rate(int frames, double ms) => frames * 1000.0 / ms;

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder text, int size, out int needed);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, int msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr reply);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool PostMessage(IntPtr window, uint msg, IntPtr wp, IntPtr lp);
    [StructLayout(LayoutKind.Sequential)]
    struct Blend
    {
        public byte op, flags, alpha, format;
    }
    [DllImport("user32")]
    static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screenDc, IntPtr destination, ref Size size,
        IntPtr sourceDc, ref Point origin, uint key, ref Blend blend, uint flags);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("RCEasyControl.Capture.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    static extern int Take(IntPtr window, out IntPtr pixels, out int width, out int height);
}
