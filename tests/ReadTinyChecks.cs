using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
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
using Brushes = System.Drawing.Brushes;
using Color = System.Drawing.Color;
using FontStyle = System.Drawing.FontStyle;
using Forms = System.Windows.Forms;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

static class ReadTinyChecks
{
    const int Width = 4160, Height = 2240;
    const int FontPixels = 20;
    const int Repeats = 3;
    const string Outside = "OUTSIDE REGION";
    static readonly Int32Rect Selection = new Int32Rect(170, 120, 1100, 450);
    static readonly (string Kind, string Text, int X, int Y)[] Samples =
    {
        ("中文", "星图校准完成", 2180, 840),
        ("数字", "2479385160", 2890, 1030),
        ("英文", "Blue lantern ready", 3310, 1390)
    };

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            bool edge = args.SequenceEqual(new[] { "--edge" });
            if (!edge)
                RequirePrivateDesktop();
            Require(edge || args.Length == 0 || args.SequenceEqual(new[] { "--offline" }), "只支持 --offline 或 --edge。");
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            if (edge)
            {
                var display = Forms.Screen.AllScreens.OrderByDescending(a => a.Bounds.Right).First();
                edgeOrigin = new Point(display.Bounds.Right - 1, display.Bounds.Bottom - 1);
            }
            var language = LocalOcr.Languages().FirstOrDefault(tag =>
                tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) && new Windows.Globalization.Language(tag).Script == "Hans");
            Require(language != null, "测试需要已安装的简体中文 Windows OCR。");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            using var fixture = new Fixture();
            using var results = new StreamWriter(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "readtiny-results.csv"),
                false, new UTF8Encoding(true))
            {
                AutoFlush = true
            };
            results.WriteLine("backend,rep,mode,route,window_width,window_height,roi_x,roi_y,roi_width,roi_height,preview_width,preview_height,language,kind,font_px,expected,recognized,edits,expected_chars,cer,elapsed_ms,status,detail");
            var preview = MeasureSynthetic(results, language, deadline.Token);
            var capture = edge || args.Length == 0;
            bool wgcPassed = true;
            if (capture)
            {
                foreach (var backend in new[] { "standard", "rcg" })
                {
                    try
                    {
                        Measure(fixture, results, backend, language, deadline.Token).GetAwaiter().GetResult();
                    }
                    catch (CaptureUnavailable error)
                    {
                        wgcPassed = false;
                        Row(results, backend, "", "", "", Width, Height, "", "", "", "", "", "", language,
                            "", "", "", "", "", "", "", "", "不可用", error.Message);
                        Console.Error.WriteLine(backend + "：" + error.Message);
                    }
                }
            }
            CheckGuards(fixture, wgcPassed && capture ? null : preview, language, deadline.Token).GetAwaiter().GetResult();
            Console.WriteLine("通过合成图 OCR 对照、坐标、授权、预算、取消、移动、目标失效和隐私检查。");
            return wgcPassed ? 0 : 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + "：" + error.Message);
            return 1;
        }
        finally { GraphicsBridge.Shutdown(); }
    }

    static BitmapSource MeasureSynthetic(StreamWriter results, string language, CancellationToken ct)
    {
        using var chart = MakeChart();
        var data = chart.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        BitmapSource source;
        try
        {
            source = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, data.Scan0, data.Stride * Height, data.Stride);
        }
        finally { chart.UnlockBits(data); }
        source.Freeze();
        double scale = 1440.0 / Width;
        var preview = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        preview.Freeze();
        var full = new Frame { View = new View { image = preview, sourceWidth = Width, sourceHeight = Height } };
        var area = Session.RegionOf(full, Selection);
        for (int rep = 0; rep <= Repeats; rep++)
        {
            var timer = Stopwatch.StartNew();
            full.Text = LocalOcr.Read(preview, language, ct);
            double fullMs = timer.Elapsed.TotalMilliseconds;
            Require(full.Text.Any(line => Normalize(line.text).Contains(Normalize(Outside))), "合成图整窗缺少选区外标记。");
            timer.Restart();
            var crop = new CroppedBitmap(source, area);
            crop.Freeze();
            var detail = new Frame { View = new View { image = crop, crop = area, sourceWidth = Width, sourceHeight = Height } };
            Session.ReadOriginalDetailText(detail, language, ct);
            double detailMs = timer.Elapsed.TotalMilliseconds;
            CheckPreview(full, detail, area, 0);
            int fullErrors = Score(results, "synthetic", rep, "full_preview", full, language, fullMs);
            int detailErrors = Score(results, "synthetic", rep, "selection_original", detail, language, detailMs);
            Require(detailErrors <= 3 && fullErrors > detailErrors,
                "合成图未得到预期的小字识别增益。整窗编辑距离 " + fullErrors + "，框选编辑距离 " + detailErrors +
                "。框选结果 " + string.Join(" / ", detail.Text.Select(line => line.text)));
        }

        var cropForMapping = new CroppedBitmap(source, new Int32Rect(Samples[0].X - 16, Samples[0].Y - 16, 230, 70));
        var raw = LocalOcr.Read(cropForMapping, language, ct).Single();
        var mapped = LocalOcr.Read(cropForMapping, language, ct, (115, 210)).Single();
        Require(mapped.x == raw.x / 2 && mapped.x + mapped.width == (raw.x + raw.width + 1) / 2 &&
            mapped.y == raw.y * 3 && mapped.height == raw.height * 3,
            "文字矩形应按横纵各自比例映射。");
        return preview;
    }

    static async Task Measure(Fixture fixture, StreamWriter results, string backend, string language, CancellationToken ct)
    {
        bool rcg = backend == "rcg";
        Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", rcg ? "auto" : "standard");
        Require(!rcg || GraphicsBridge.Enabled, "RCG DLL 缺失或未通过应用加载校验。");
        var session = new Session(fixture.Target, true, true, true, true, language);
        try
        {
            // 预热两条路径。保留同一个会话减少采集会话反复初始化。
            await Pair(fixture, session, rcg, 0, language, results, ct);
            for (int rep = 1; rep <= Repeats; rep++)
                await Pair(fixture, session, rcg, rep, language, results, ct);

            var full = await session.Read(true, false, ct, false);
            var ordinary = await session.Detail(full, Selection, true, ct);
            Require(ordinary.View.frameRoute == (rcg ? 6u : 0u) && ordinary.View.token != null &&
                !ordinary.PointGrant && ordinary.View.image.PixelWidth == 1440,
                "默认局部 OCR 应保持现有采集路径和观察令牌。");
            full = await session.Read(true, false, ct, false);
            var noText = await session.Detail(full, Selection, false, ct, readOriginalForOcr: true);
            Require(noText.View.frameRoute == ordinary.View.frameRoute && noText.View.token != null &&
                noText.Text.Length == 0 && !noText.PointGrant, "关闭 OCR 时应走普通局部采集。");
            Console.WriteLine(backend + " 完成 " + Repeats + " 组对照。");
        }
        finally { session.End(); }
    }

    static async Task Pair(Fixture fixture, Session session, bool rcg, int rep, string language,
        StreamWriter results, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var full = await session.Read(true, true, ct, false);
        double fullMs = timer.Elapsed.TotalMilliseconds;
        Require(full.View.sourceWidth == Width && full.View.sourceHeight == Height &&
            full.View.image.PixelWidth == 1440 && full.View.crop == Int32Rect.Empty &&
            (rcg ? full.View.frameRoute == 2 || full.View.frameRoute == 4 : full.View.frameRoute == 0),
            "整窗预览尺寸或采集路径异常。");
        Require(full.Text.Any(line => Normalize(line.text).Contains(Normalize(Outside))), "整窗缺少选区外标记。");
        var area = Session.RegionOf(full, Selection);
        timer.Restart();
        var detail = await session.Detail(full, Selection, true, ct, readOriginalForOcr: true);
        double detailMs = timer.Elapsed.TotalMilliseconds;
        CheckPreview(full, detail, area, rcg ? 5u : 0u);
        Require(fixture.Invoke(window => !window.WasActivated), "合成窗被激活。");
        string backend = rcg ? "rcg" : "standard";
        int fullErrors = Score(results, backend, rep, "full_preview", full, language, fullMs);
        int detailErrors = Score(results, backend, rep, "selection_original", detail, language, detailMs);
        Require(detailErrors <= 3 && fullErrors > detailErrors, backend + " 未得到预期的小字识别增益。");
    }

    static void CheckPreview(Frame full, Frame detail, Int32Rect area, uint route)
    {
        var image = detail.View.image;
        Require(detail.View.crop == area && detail.View.sourceWidth == Width && detail.View.sourceHeight == Height &&
            detail.Bounds == full.Bounds && detail.View.frameRoute == route &&
            image.IsFrozen && image.PixelWidth == 1440 &&
            Math.Abs(image.PixelHeight - 1440.0 * area.Height / area.Width) <= 1 &&
            !(image is CroppedBitmap) && !(image is TransformedBitmap) &&
            !GraphicsBridge.TryOriginal(image, out _) && !detail.PointGrant && detail.View.token == null,
            "框选预览尺寸、原像素采集路径、留存像素或操作授权异常。");
        Require(detail.Text.All(line => !Normalize(line.text).Contains(Normalize(Outside)) &&
            line.x >= 0 && line.y >= 0 && line.width > 0 && line.height > 0 &&
            line.x + line.width <= image.PixelWidth && line.y + line.height <= image.PixelHeight),
            "文字越过选区或预览边界。");
    }

    static int Score(StreamWriter report, string backend, int rep, string mode, Frame frame, string language, double ms)
    {
        var view = frame.View;
        var image = view.image;
        var region = view.crop == Int32Rect.Empty ? new Int32Rect(0, 0, Width, Height) : view.crop;
        double scaleX = (double)image.PixelWidth / region.Width;
        double scaleY = (double)image.PixelHeight / region.Height;
        int total = 0;
        foreach (var sample in Samples)
        {
            double x = (sample.X - region.X) * scaleX, y = (sample.Y - region.Y) * scaleY;
            var hits = frame.Text.Where(line => Math.Abs(line.x - x) <= 12 &&
                line.y >= y - 8 && line.y <= y + 30).OrderBy(line => line.x);
            string actual = string.Join(" ", hits.Select(line => line.text));
            string expected = Normalize(sample.Text);
            int edits = Distance(expected, Normalize(actual));
            total += edits;
            if (rep != 0)
            {
                object[] fields = { backend, rep, mode, backend == "synthetic" ? null : (uint?)view.frameRoute, view.sourceWidth, view.sourceHeight,
                    region.X, region.Y, region.Width, region.Height, image.PixelWidth, image.PixelHeight, language,
                    sample.Kind, FontPixels, sample.Text, actual, edits, expected.Length,
                    (edits / (double)expected.Length).ToString("F6", CultureInfo.InvariantCulture),
                    ms.ToString("F3", CultureInfo.InvariantCulture), "通过", "" };
                Row(report, fields);
            }
        }
        return total;
    }

    static string Csv(object value) =>
        "\"" + Convert.ToString(value, CultureInfo.InvariantCulture).Replace("\"", "\"\"") + "\"";

    static void Row(StreamWriter report, params object[] fields) =>
        report.WriteLine(string.Join(",", fields.Select(Csv)));

    static string Normalize(string text) =>
        new string(text.ToUpperInvariant().Where(c => !char.IsWhiteSpace(c)).ToArray());

    static int Distance(string expected, string actual)
    {
        var edits = new int[expected.Length + 1, actual.Length + 1];
        for (int i = 0; i <= expected.Length; i++)
            edits[i, 0] = i;
        for (int j = 0; j <= actual.Length; j++)
            edits[0, j] = j;
        for (int i = 1; i <= expected.Length; i++)
            for (int j = 1; j <= actual.Length; j++)
                edits[i, j] = Math.Min(Math.Min(edits[i - 1, j], edits[i, j - 1]) + 1,
                    edits[i - 1, j - 1] + (expected[i - 1] == actual[j - 1] ? 0 : 1));
        return edits[expected.Length, actual.Length];
    }

    static async Task Reject(Func<Task<Frame>> run, string reason)
    {
        try
        {
            await run();
        }
        catch (OperationCanceledException) when (reason == null) { return; }
        catch (Exception error) when (reason != null && error.Message.Contains(reason)) { return; }
        throw new InvalidOperationException("应拒绝：" + (reason ?? "取消"));
    }

    static async Task CheckGuards(Fixture fixture, BitmapSource syntheticPreview, string language, CancellationToken ct)
    {
        var target = fixture.Target;
        var denied = new Session(target, true, true, false, true, language);
        try
        {
            var preview = await denied.Read(false, false, ct);
            await Reject(() => denied.Detail(preview, Selection, true, ct, readOriginalForOcr: true), "未授权");
        }
        finally { denied.End(); }

        var session = new Session(target, true, true, true, true, language);
        async Task<Frame> Read()
        {
            var frame = await session.Read(syntheticPreview == null, false, ct, false);
            if (syntheticPreview != null)
            {
                frame.View.image = syntheticPreview;
                frame.View.sourceWidth = Width;
                frame.View.sourceHeight = Height;
                frame.MarkPosition();
            }
            return frame;
        }
        Task<Frame> Detail(Frame frame, Int32Rect selection, CancellationToken token) =>
            session.Detail(frame, selection, true, token, readOriginalForOcr: true);
        try
        {
            var full = await Read();
            var tooLong = new Int32Rect(0, 0, full.View.image.PixelWidth, 50);
            var tooMany = new Int32Rect(0, 0, 1417, full.View.image.PixelHeight);
            var wide = Session.RegionOf(full, tooLong);
            var large = Session.RegionOf(full, tooMany);
            Require(wide.Width > 4096 && (long)wide.Width * wide.Height < 9000000 &&
                large.Width <= 4096 && (long)large.Width * large.Height > 9000000, "预算测试尺寸设置错误。");
            await Reject(() => Detail(full, tooLong, ct), "框选更小");
            Require(session.Last == null, "超限操作发布了画面。");
            full = await Read();
            await Reject(() => Detail(full, tooMany, ct), "框选更小");

            full = await Read();
            bool inFlight = GraphicsBridge.Enabled;
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (inFlight ? GraphicsBridge.Lifetime.Enter(target.H, ct, out _) : null)
            {
                if (!inFlight)
                    cancel.Cancel();
                var pending = Detail(full, Selection, cancel.Token);
                if (inFlight)
                    Require(session.Last == null && !pending.IsCompleted, "取消测试未进入待处理状态。");
                cancel.Cancel();
                await Reject(() => pending, null);
            }
            Require(session.Last == (inFlight ? null : full), "取消后发布了画面。");

            full = await Read();
            fixture.Invoke(window => { window.Place(19, 13); return true; });
            await Reject(() => Detail(full, Selection, ct), "位置已变化");
            Require(session.Last == null, "移动后发布了画面。");

            full = await Read();
            fixture.Invoke(window => { window.AddPasswordField(); return true; });
            await Reject(() => Detail(full, Selection, ct), Desktop.Password);
            Require(session.Last == null, "隐私检查后发布了画面。");
            fixture.Invoke(window => { window.RemovePasswordField(); return true; });

            full = await Read();
            fixture.Dispose();
            await Reject(() => Detail(full, Selection, ct), "窗口已关闭");
            Require(session.Last == null, "关闭后发布了画面。");
        }
        finally { session.End(); }
    }

    sealed class Fixture : IDisposable
    {
        readonly Thread thread;
        readonly ChartWindow form;
        internal Target Target
        {
            get;
        }

        internal Fixture()
        {
            var ready = new TaskCompletionSource<ChartWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
            thread = new Thread(() =>
            {
                try
                {
                    Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException, true);
                    using var window = new ChartWindow();
                    window.Shown += (_, __) =>
                    {
                        window.Place(0, 0);
                        window.Draw();
                        ready.SetResult(window);
                    };
                    Forms.Application.Run(window);
                }
                catch (Exception error) { ready.TrySetException(error); }
            })
            {
                IsBackground = true
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Require(SpinWait.SpinUntil(() => ready.Task.IsCompleted, 5000), "合成窗启动超时。");
            form = ready.Task.GetAwaiter().GetResult();
            using var process = Process.GetCurrentProcess();
            Target = new Target { H = form.WindowHandle, Pid = process.Id, Start = Native.Start(process.Id) };
            Target.Check();
        }

        internal T Invoke<T>(Func<ChartWindow, T> action) => (T)form.Invoke(action, form);

        public void Dispose()
        {
            if (!thread.IsAlive)
                return;
            form.BeginInvoke((Action)form.Close);
            Require(thread.Join(3000), "合成窗关闭超时。");
        }
    }

    static Point? edgeOrigin;
    sealed class ChartWindow : Forms.Form
    {
        internal IntPtr WindowHandle
        {
            get; private set;
        }
        internal bool WasActivated
        {
            get; private set;
        }
        Forms.TextBox password;

        internal ChartWindow()
        {
            Text = "框选文字采集合成窗";
            FormBorderStyle = Forms.FormBorderStyle.None;
            AutoScaleMode = Forms.AutoScaleMode.None;
            StartPosition = Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
            ClientSize = new Size(ReadTinyChecks.Width, ReadTinyChecks.Height);
            Location = edgeOrigin ?? Point.Empty;
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x080800A0; // 不激活、分层、工具窗口、输入透明。
                return parameters;
            }
        }

        internal void Place(int x, int y)
        {
            if (edgeOrigin is Point p)
            {
                x = p.X - x;
                y = p.Y - y;
            }
            WindowHandle = Handle;
            if (!SetWindowPos(Handle, new IntPtr(1), x, y, ReadTinyChecks.Width, ReadTinyChecks.Height, 0x210))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法将合成窗置底。");
            Require(Location == new Point(x, y) &&
                ClientSize == new Size(ReadTinyChecks.Width, ReadTinyChecks.Height) && !WasActivated, "合成窗位置、尺寸或激活状态异常。");
        }

        internal void AddPasswordField()
        {
            password = new Forms.TextBox { UseSystemPasswordChar = true, Location = new Point(20, 30), Width = 120 };
            Controls.Add(password);
            password.CreateControl();
        }

        internal void RemovePasswordField()
        {
            Controls.Remove(password);
            password.Dispose();
        }

        internal void Draw()
        {
            using var bitmap = MakeChart();
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            Require(dc != IntPtr.Zero, "无法创建内存设备。");
            IntPtr image = IntPtr.Zero, previous = IntPtr.Zero;
            try
            {
                image = bitmap.GetHbitmap(Color.White);
                previous = SelectObject(dc, image);
                Require(previous != IntPtr.Zero && previous != new IntPtr(-1), "无法选中合成位图。");
                var size = bitmap.Size;
                var origin = Point.Empty;
                var blend = new Blend { Alpha = 255, Format = 1 };
                if (!UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, 2))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法呈交合成位图。");
            }
            finally
            {
                if (previous != IntPtr.Zero && previous != new IntPtr(-1))
                    SelectObject(dc, previous);
                if (image != IntPtr.Zero)
                    DeleteObject(image);
                DeleteDC(dc);
            }
        }

        protected override void WndProc(ref Forms.Message message)
        {
            base.WndProc(ref message);
            if (message.Msg == 0x0006 && (message.WParam.ToInt64() & 0xffff) != 0)
                WasActivated = true;
            if (message.Msg == 0x0024 && message.LParam != IntPtr.Zero)
            {
                Marshal.WriteInt32(message.LParam, 32, ReadTinyChecks.Width);
                Marshal.WriteInt32(message.LParam, 36, ReadTinyChecks.Height);
            }
        }
    }

    static Bitmap MakeChart()
    {
        var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            using var chinese = new Font("Microsoft YaHei UI", FontPixels, FontStyle.Regular, GraphicsUnit.Pixel);
            using var latin = new Font("Segoe UI", FontPixels, FontStyle.Regular, GraphicsUnit.Pixel);
            using var marker = new Font("Segoe UI", 60, FontStyle.Regular, GraphicsUnit.Pixel);
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            foreach (var sample in Samples)
                graphics.DrawString(sample.Text, sample.Kind == "中文" ? chinese : latin, Brushes.Black,
                    sample.X, sample.Y, StringFormat.GenericTypographic);
            graphics.DrawString(Outside, marker, Brushes.Black, 100, 120, StringFormat.GenericTypographic);
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    static void RequirePrivateDesktop()
    {
        var name = new StringBuilder(128);
        Require(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
            name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
            "请用 PrivateRun 在隔离桌面启动测试。");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct Blend
    {
        public byte Op, Flags, Alpha, Format;
    }

    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder data, int size, out int needed);
    [DllImport("user32", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr window, IntPtr target, IntPtr point, ref Size size,
        IntPtr source, ref Point origin, uint key, ref Blend blend, uint flags);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr bitmap);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr bitmap);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
}
