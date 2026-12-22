using System;
using System.Collections.Generic;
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
using Color = System.Drawing.Color;
using FontFamily = System.Drawing.FontFamily;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

static class PreviewQuality
{
    const string CaptureMode = "RCEASYCONTROL_CAPTURE";
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    const int PreviewWidth = 1440, PreviewHeight = 810;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly CancellationToken None = CancellationToken.None;

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string originalMode = Environment.GetEnvironmentVariable(CaptureMode);
        try
        {
            Require(args.All(arg => arg == "--edge" || arg == "--png") && args.Distinct().Count() == args.Length,
                "用法：PreviewQuality.exe [--edge] [--png]。默认需通过 PrivateRun 启动。");
            bool edge = args.Contains("--edge");
            Position(edge);
            VerifyAreaResampling();
            string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "results",
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", Invariant) + (edge ? "-edge" : "-private"));
            Directory.CreateDirectory(directory);
            Console.WriteLine("结果目录 " + Path.GetFileName(directory));
            using (var report = new Report(directory, args.Contains("--png")))
            {
                bool allCaptured = true;
                foreach (int width in new[] { 1920, 2560, 3840 })
                {
                    using (var chart = new Chart(width))
                        allCaptured &= Measure(chart, edge, report);
                }
                return allCaptured ? 0 : 1;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(ErrorLabel(error));
            return 1;
        }
        finally { Environment.SetEnvironmentVariable(CaptureMode, originalMode); }
    }

    static bool Measure(Chart chart, bool edge, Report report)
    {
        Pixels reference = AreaResample(chart.Source, PreviewWidth, PreviewHeight);
        report.Ocr(chart, reference, "area", "rgb");
        report.Save(chart.Width, reference, "area", "rgb");
        using (var fixture = new ChartWindow(chart, Position(edge)))
        {
            bool complete = Capture(chart, fixture, report, "standard_full", chart.Source);
            complete &= Capture(chart, fixture, report, "standard", reference);
            complete &= Capture(chart, fixture, report, "rcg", reference);
            return complete;
        }
    }

    static bool Capture(Chart chart, ChartWindow fixture, Report report, string mode, Pixels reference)
    {
        bool full = mode == "standard_full";
        bool gpu = mode == "rcg";
        using var grant = GraphicsBridge.Lifetime.Retain(fixture.Target.H);
        uint? route = null;
        try
        {
            Environment.SetEnvironmentVariable(CaptureMode, gpu ? "auto" : "standard");
            Require(!gpu || GraphicsBridge.Enabled, "RCG v2 DLL 缺失或未通过程序加载校验。");
            BitmapSource image;
            if (full)
            {
                image = FullStandard(fixture.Target);
                route = 0;
            }
            else
            {
                View view = Desktop.Scan(fixture.Target, true, None, exact: false, maximum: PreviewWidth);
                route = view.frameRoute;
                Require(gpu ? route == 2 || route == 4 : route == 0, "未走所需的标准或 GPU 预览路径。");
                Require(view.sourceWidth == chart.Width && view.sourceHeight == chart.Height, "预览报告的源尺寸与测试图不同。");
                image = view.image;
            }
            fixture.CheckPlacement();
            Require(image.PixelWidth == reference.Width && image.PixelHeight == reference.Height, "采集图像尺寸与参考不同。");
            var measured = Pixels.From(image);
            CheckMarkers(chart, measured);
            report.Image(chart, measured, reference, mode, "rgb", route.Value);
            if (!full)
            {
                using (var stream = new MemoryStream(Native.Encode(image)))
                {
                    var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    report.Image(chart, Pixels.From(frame), reference, mode, "jpeg84", route.Value);
                }
                report.Save(chart.Width, measured, mode, "rgb");
            }
            report.Status(chart, mode, route, "成功", "");
            Console.WriteLine("{0}×{1} {2} route {3} 通过尺寸和来源校验", chart.Width, chart.Height, mode, route);
            return true;
        }
        catch (Exception error)
        {
            string reason = ErrorLabel(error);
            report.Status(chart, mode, route, "失败", reason);
            Console.Error.WriteLine("{0}×{1} {2} {3}", chart.Width, chart.Height, mode, reason);
            return false;
        }
        finally
        {
            // The lifetime grant owns the target through the final validation.
            if (!gpu)
                ReleaseStandard();
        }
    }

    static BitmapSource FullStandard(Target target)
    {
        Desktop.CheckCapture(target, None);
        Native.RequireVisibleFrame(target.H);
        IntPtr memory = IntPtr.Zero;
        try
        {
            int hr = Take(target.H, out memory, out int width, out int height);
            Require(hr == 0, "标准原图采集失败 (0x" + hr.ToString("X8", Invariant) + ")。");
            Require(memory != IntPtr.Zero && width > 0 && height > 0 && (long)width * height <= 32000000,
                "标准原图返回无效像素。");
            Desktop.CheckCapture(target, None);
            Native.RequireVisibleFrame(target.H);
            int stride = width * 4;
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, memory, stride * height, stride);
            image.Freeze();
            return image;
        }
        finally { if (memory != IntPtr.Zero) Marshal.FreeCoTaskMem(memory); }
    }

    static string ErrorLabel(Exception error)
    {
        if (error is CaptureUnavailable || error is InvalidOperationException || error is Win32Exception)
            return error.Message;
        // 某些加载异常的消息包含本地安装路径。
        return error.GetType().Name + " (0x" + error.HResult.ToString("X8", Invariant) + ")";
    }

    sealed class Pixels
    {
        internal readonly int Width, Height;
        internal readonly byte[] Data;

        internal Pixels(int width, int height, byte[] data)
        {
            Width = width;
            Height = height;
            Data = data;
        }

        internal int Offset(int x, int y) => (y * Width + x) * 4;

        internal static Pixels From(BitmapSource source)
        {
            BitmapSource converted = source.Format == PixelFormats.Bgra32 ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var data = new byte[checked(source.PixelWidth * source.PixelHeight * 4)];
            converted.CopyPixels(data, source.PixelWidth * 4, 0);
            return new Pixels(source.PixelWidth, source.PixelHeight, data);
        }

        internal BitmapSource ToBitmap() =>
            BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, Data, Width * 4);
    }

    // 用整数区间表达源像素覆盖面积。两个轴的权重之和分别为源宽和源高。
    struct Coverage
    {
        internal readonly int Start, End, First, Last;

        internal Coverage(int index, int sourceLength, int outputLength)
        {
            int lo = index * sourceLength;
            int hi = lo + sourceLength;
            Start = lo / outputLength;
            End = (hi - 1) / outputLength;
            First = Math.Min(hi, (Start + 1) * outputLength) - lo;
            Last = hi - End * outputLength;
        }

        internal int Weight(int index, int interior) => index == Start ? First : index == End ? Last : interior;
    }

    static Pixels AreaResample(Pixels input, int width, int height)
    {
        var xCoverage = Enumerable.Range(0, width).Select(x => new Coverage(x, input.Width, width)).ToArray();
        var yCoverage = Enumerable.Range(0, height).Select(y => new Coverage(y, input.Height, height)).ToArray();
        var output = new Pixels(width, height, new byte[checked(width * height * 4)]);
        long area = (long)input.Width * input.Height;
        for (int y = 0; y < height; y++)
        {
            Coverage rows = yCoverage[y];
            for (int x = 0; x < width; x++)
            {
                Coverage columns = xCoverage[x];
                long red = 0, green = 0, blue = 0;
                for (int sy = rows.Start; sy <= rows.End; sy++)
                {
                    int vertical = rows.Weight(sy, height);
                    int from = input.Offset(columns.Start, sy);
                    for (int sx = columns.Start; sx <= columns.End; sx++, from += 4)
                    {
                        int weight = vertical * columns.Weight(sx, width);
                        blue += input.Data[from] * weight;
                        green += input.Data[from + 1] * weight;
                        red += input.Data[from + 2] * weight;
                    }
                }
                int to = output.Offset(x, y);
                output.Data[to] = (byte)((blue + area / 2) / area);
                output.Data[to + 1] = (byte)((green + area / 2) / area);
                output.Data[to + 2] = (byte)((red + area / 2) / area);
                output.Data[to + 3] = 255;
            }
        }
        return output;
    }

    static void VerifyAreaResampling()
    {
        var input = new Pixels(3, 2, new byte[]
        {
            0, 6, 12, 255, 120, 66, 42, 255, 240, 126, 72, 255,
            1, 12, 24, 255, 121, 72, 54, 255, 241, 132, 84, 255
        });
        Require(AreaResample(input, 2, 1).Data.SequenceEqual(new byte[] { 41, 29, 28, 255, 201, 109, 68, 255 }),
            "面积参考未通过手算的双轴覆盖和舍入校验。");
        Require(AreaResample(input, 3, 2).Data.SequenceEqual(input.Data), "面积参考未通过原尺寸恒等校验。");
    }

    static Rectangle Project(Rectangle source, Chart chart, Pixels image)
    {
        int left = source.Left * image.Width / chart.Width;
        int top = source.Top * image.Height / chart.Height;
        int right = (source.Right * image.Width + chart.Width - 1) / chart.Width;
        int bottom = (source.Bottom * image.Height + chart.Height - 1) / chart.Height;
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    static int PixelAt(Pixels image, Chart chart, Rectangle source)
    {
        return image.Offset((2 * source.Left + source.Width) * image.Width / (2 * chart.Width),
            (2 * source.Top + source.Height) * image.Height / (2 * chart.Height));
    }

    static void CheckMarkers(Chart chart, Pixels image)
    {
        foreach (var marker in chart.Markers)
        {
            int offset = PixelAt(image, chart, marker.Bounds);
            Require(Math.Abs(image.Data[offset] - marker.Color.B) <= 48 &&
                Math.Abs(image.Data[offset + 1] - marker.Color.G) <= 48 &&
                Math.Abs(image.Data[offset + 2] - marker.Color.R) <= 48, "测试图定位标记不匹配。");
        }
    }

    sealed class Chart : IDisposable
    {
        internal static readonly int[] FontSizes = { 16, 19, 23, 27, 34, 42 };
        internal const int RowHeight = 61;
        internal readonly int Width, Height;
        internal readonly Bitmap Bitmap;
        internal readonly Pixels Source;
        internal readonly Rectangle[] TextBounds = new Rectangle[3];
        internal readonly string[][] Text =
        {
            new[] { "窗口预览测试", "细线清晰可辨", "检查窗口尺寸", "色阶逐级变化", "图像边缘对齐", "读取中文样本" },
            new[] { "Window preview", "Focus detail", "Measure the width", "Calibrate colors", "Align the edges", "Read this sample" },
            new[] { "9071352468", "2086419753", "3750912648", "6318042597", "1473095682", "5894703162" }
        };
        internal readonly List<Swatch> Markers = new List<Swatch>(), Swatches = new List<Swatch>();
        internal readonly List<KeyValuePair<string, Rectangle>> Regions = new List<KeyValuePair<string, Rectangle>>();
        internal readonly string ChineseFont, LatinFont;

        internal Chart(int width)
        {
            Width = width;
            Height = width * 9 / 16;
            Bitmap = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                using (var graphics = Graphics.FromImage(Bitmap))
                using (var chinese = new Font("Microsoft YaHei UI", 16, GraphicsUnit.Pixel))
                using (var latin = new Font("Segoe UI", 16, GraphicsUnit.Pixel))
                {
                    ChineseFont = chinese.Name;
                    LatinFont = latin.Name;
                    graphics.Clear(Color.FromArgb(248, 249, 250));
                    DrawText(graphics, chinese.FontFamily, latin.FontFamily);
                    DrawPatterns(graphics);
                    DrawMarkers(graphics);
                }
                Source = CopyBitmap();
            }
            catch { Bitmap.Dispose(); throw; }
        }

        void DrawText(Graphics graphics, FontFamily chinese, FontFamily latin)
        {
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var ink = new SolidBrush(Color.FromArgb(25, 29, 34)))
            {
                int columnWidth = (Width - 96) / Text.Length;
                for (int script = 0; script < Text.Length; script++)
                {
                    var box = new Rectangle(48 + script * columnWidth, 64, columnWidth - 16, FontSizes.Length * RowHeight);
                    TextBounds[script] = box;
                    Regions.Add(new KeyValuePair<string, Rectangle>(Report.Scripts[script], box));
                    for (int row = 0; row < FontSizes.Length; row++)
                    {
                        using (var font = new Font(script == 0 ? chinese : latin, FontSizes[row], GraphicsUnit.Pixel))
                        {
                            float y = box.Top + row * RowHeight + (RowHeight - font.GetHeight(graphics)) / 2;
                            graphics.DrawString(Text[script][row], font, ink, box.Left + 8, y, StringFormat.GenericTypographic);
                        }
                    }
                }
            }
        }

        void DrawPatterns(Graphics graphics)
        {
            var ramp = new Rectangle(48, 452, Width - 96, 112);
            Regions.Add(new KeyValuePair<string, Rectangle>("ramps", ramp));
            using (var brush = new SolidBrush(Color.Black))
            {
                for (int level = 0; level < 256; level++)
                {
                    int left = ramp.Left + level * ramp.Width / 256;
                    int right = ramp.Left + (level + 1) * ramp.Width / 256;
                    for (int band = 0; band < 4; band++)
                    {
                        brush.Color = Color.FromArgb(band <= 1 ? level : 0, band == 0 || band == 2 ? level : 0,
                            band == 0 || band == 3 ? level : 0);
                        graphics.FillRectangle(brush, left, ramp.Top + 28 * band, right - left, 28);
                    }
                }
            }

            var tones = new Rectangle(48, ramp.Bottom + 12, Width - 96, 64);
            Regions.Add(new KeyValuePair<string, Rectangle>("swatches", tones));
            var colors = new[] { 0, 1, 2, 4, 8, 16, 32, 64, 96, 128, 160, 192, 224, 248, 254, 255 }
                .Select(gray => Color.FromArgb(gray, gray, gray))
                .Concat(new[] { Color.Red, Color.Lime, Color.Blue, Color.Cyan, Color.Magenta, Color.Yellow,
                    Color.FromArgb(223, 112, 41), Color.FromArgb(18, 121, 163) }).ToArray();
            for (int i = 0; i < colors.Length; i++)
            {
                var patch = Rectangle.FromLTRB(tones.Left + i * tones.Width / colors.Length, tones.Top,
                    tones.Left + (i + 1) * tones.Width / colors.Length, tones.Bottom);
                var swatch = new Swatch("swatch_" + i.ToString("D2", Invariant), patch, colors[i]);
                Swatches.Add(swatch);
                Paint(graphics, swatch);
            }

            int top = tones.Bottom + 24, patternWidth = (Width - 112) / 2;
            var lines = new Rectangle(48, top, patternWidth, Height - top - 52);
            var edges = new Rectangle(lines.Right + 16, top, patternWidth, lines.Height);
            Regions.Add(new KeyValuePair<string, Rectangle>("fine_lines", lines));
            Regions.Add(new KeyValuePair<string, Rectangle>("edges", edges));
            DrawLines(graphics, lines);
            DrawEdges(graphics, edges);
        }

        static void DrawLines(Graphics graphics, Rectangle area)
        {
            graphics.FillRectangle(System.Drawing.Brushes.White, area);
            int midY = area.Top + area.Height / 2;
            for (int lineWidth = 1; lineWidth <= 4; lineWidth++)
            {
                int left = area.Left + (lineWidth - 1) * area.Width / 4 + 5;
                int right = area.Left + lineWidth * area.Width / 4 - 5;
                int period = lineWidth * 2 + 3;
                for (int x = left; x + lineWidth <= right; x += period)
                    graphics.FillRectangle(System.Drawing.Brushes.Black, x, area.Top + 6, lineWidth, midY - area.Top - 12);
                for (int y = midY + 7; y + lineWidth <= area.Bottom - 6; y += period)
                    graphics.FillRectangle(System.Drawing.Brushes.Black, left, y, right - left, lineWidth);
            }
        }

        static void DrawEdges(Graphics graphics, Rectangle area)
        {
            graphics.FillRectangle(System.Drawing.Brushes.White, area);
            int x = area.Left + area.Width / 2, y = area.Top + area.Height / 2;
            graphics.FillPolygon(System.Drawing.Brushes.Black, new[]
            {
                area.Location, new Point(x - 30, area.Top), new Point(x + 5, area.Bottom), new Point(area.Left, area.Bottom)
            });
            graphics.FillPolygon(System.Drawing.Brushes.Blue, new[]
            {
                new Point(x + 12, y), new Point(area.Right, area.Top), new Point(area.Right, y)
            });
            graphics.FillPolygon(System.Drawing.Brushes.Red, new[]
            {
                new Point(x + 12, y + 1), new Point(area.Right, y + 1), new Point(area.Right, area.Bottom)
            });
        }

        void DrawMarkers(Graphics graphics)
        {
            var points = new[] { new Point(16, 16), new Point(Width - 40, 16), new Point(16, Height - 40),
                new Point(Width - 40, Height - 40), new Point(Width / 2, 16) };
            var colors = new[] { Color.FromArgb(18, 61, 202), Color.FromArgb(232, 43, 77), Color.FromArgb(41, 153, 51),
                Color.FromArgb(143, 46, 195), Color.FromArgb(27, 114, Width / 20) };
            for (int i = 0; i < points.Length; i++)
            {
                var marker = new Swatch("", new Rectangle(points[i], new Size(24, 24)), colors[i]);
                Markers.Add(marker);
                Paint(graphics, marker);
            }
        }

        static void Paint(Graphics graphics, Swatch swatch)
        {
            using (var brush = new SolidBrush(swatch.Color))
                graphics.FillRectangle(brush, swatch.Bounds);
        }

        Pixels CopyBitmap()
        {
            var bounds = new Rectangle(0, 0, Width, Height);
            var locked = Bitmap.LockBits(bounds, ImageLockMode.ReadOnly, Bitmap.PixelFormat);
            var data = new byte[checked(Width * Height * 4)];
            try
            {
                for (int row = 0; row < Height; row++)
                    Marshal.Copy(IntPtr.Add(locked.Scan0, row * locked.Stride), data, row * Width * 4, Width * 4);
                return new Pixels(Width, Height, data);
            }
            finally { Bitmap.UnlockBits(locked); }
        }

        public void Dispose() => Bitmap.Dispose();
    }

    sealed class Swatch
    {
        internal readonly string Name;
        internal readonly Rectangle Bounds;
        internal readonly Color Color;

        internal Swatch(string name, Rectangle bounds, Color color)
        {
            Name = name;
            Bounds = bounds;
            Color = color;
        }
    }

    sealed class Report : IDisposable
    {
        internal static readonly string[] Scripts = { "zh", "en", "digits" };
        readonly StreamWriter status, quality, colors, ocr;
        readonly string path, chinese, english, languageError;
        readonly bool png;

        internal Report(string path, bool png)
        {
            this.path = path;
            this.png = png;
            try
            {
                string[] installed = LocalOcr.Languages();
                chinese = Language(installed, "zh", "zh-Hans");
                english = Language(installed, "en", "en-US");
            }
            catch (Exception error) { languageError = ErrorLabel(error); }
            Console.WriteLine("Windows OCR 中文 {0}，英文 {1}", chinese ?? "不可用", english ?? "不可用");
            status = Open("capture-status.csv", "source_width,source_height,engine,route,status,detail");
            quality = Open("preview-quality.csv", "source_width,source_height,engine,format,route,width,height,region,pixels,mae_rgb,mae_r,mae_g,mae_b,rmse_rgb,max_abs_rgb,psnr_db");
            colors = Open("color-patches.csv", "source_width,source_height,engine,format,route,patch,expected_r,expected_g,expected_b,actual_r,actual_g,actual_b");
            ocr = Open("preview-ocr.csv", "source_width,source_height,engine,format,script,language,font,font_px,expected,recognized,edits,characters,cer,exact_line,status,detail");
        }

        static string Language(IEnumerable<string> installed, string prefix, string preferred) =>
            installed.Where(tag => tag == prefix || tag.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(tag => tag.StartsWith(preferred, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

        StreamWriter Open(string filename, string header)
        {
            var file = new StreamWriter(Path.Combine(path, filename), false, new UTF8Encoding(true)) { AutoFlush = true };
            file.WriteLine(header);
            return file;
        }

        internal void Status(Chart chart, string engine, uint? route, string result, string detail) =>
            Row(status, chart.Width, chart.Height, engine, route, result, detail);

        internal void Image(Chart chart, Pixels image, Pixels reference, string engine, string format, uint route)
        {
            Require(image.Width == reference.Width && image.Height == reference.Height, "待评分图像与参考尺寸不同。");
            Score(chart, image, reference, engine, format, route, "full_frame", new Rectangle(0, 0, image.Width, image.Height));
            foreach (var region in chart.Regions)
                Score(chart, image, reference, engine, format, route, region.Key, Project(region.Value, chart, image));
            foreach (var patch in chart.Swatches)
            {
                int offset = PixelAt(image, chart, patch.Bounds);
                Row(colors, chart.Width, chart.Height, engine, format, route, patch.Name,
                    patch.Color.R, patch.Color.G, patch.Color.B, image.Data[offset + 2], image.Data[offset + 1], image.Data[offset]);
            }
            if (engine != "standard_full")
                Ocr(chart, image, engine, format);
        }

        void Score(Chart chart, Pixels image, Pixels reference, string engine, string format, uint route,
            string region, Rectangle bounds)
        {
            var absolute = new long[3];
            long squared = 0;
            int maximum = 0;
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            {
                int offset = image.Offset(bounds.Left, y);
                for (int x = bounds.Left; x < bounds.Right; x++, offset += 4)
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int delta = Math.Abs(image.Data[offset + channel] - reference.Data[offset + channel]);
                        absolute[channel] += delta;
                        squared += delta * delta;
                        maximum = Math.Max(delta, maximum);
                    }
            }
            int pixels = bounds.Width * bounds.Height;
            double mse = squared / (3.0 * pixels);
            Row(quality, chart.Width, chart.Height, engine, format, route, image.Width, image.Height, region, pixels,
                Number(absolute.Sum() / (3.0 * pixels)), Number(absolute[2] / (double)pixels), Number(absolute[1] / (double)pixels),
                Number(absolute[0] / (double)pixels), Number(Math.Sqrt(mse)), maximum, mse == 0 ? "inf" : Number(10 * Math.Log10(255.0 * 255 / mse)));
        }

        internal void Save(int width, Pixels pixels, string engine, string format)
        {
            if (!png)
                return;
            string filename = width.ToString(Invariant) + "-" + engine + "-" + format + ".png";
            File.WriteAllBytes(Path.Combine(path, filename), Native.Encode(pixels.ToBitmap(), png: true));
        }

        internal void Ocr(Chart chart, Pixels image, string engine, string format)
        {
            BitmapSource bitmap = image.ToBitmap();
            for (int script = 0; script < Scripts.Length; script++)
            {
                string language = script == 0 ? chinese : script == 1 ? english : english ?? chinese;
                Rectangle bounds = Project(chart.TextBounds[script], chart, image);
                OcrLine[] lines = Array.Empty<OcrLine>();
                string state = "成功", detail = "";
                if (language == null)
                {
                    state = "跳过";
                    detail = languageError ?? "Windows OCR 缺少对应语言。";
                }
                else
                {
                    try
                    {
                        var crop = new CroppedBitmap(bitmap, new Int32Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
                        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                            lines = LocalOcr.Read(crop, language, timeout.Token);
                    }
                    catch (Exception error) { state = "失败"; detail = ErrorLabel(error); }
                }
                for (int row = 0; row < Chart.FontSizes.Length; row++)
                {
                    Rectangle text = chart.TextBounds[script];
                    double top = (text.Y + row * Chart.RowHeight) * (double)image.Height / chart.Height;
                    double bottom = (text.Y + (row + 1) * Chart.RowHeight) * (double)image.Height / chart.Height;
                    string recognized = string.Join(" ", lines.Where(line =>
                    {
                        double center = line.y + line.height / 2.0 + bounds.Top;
                        return center >= top && center < bottom;
                    }).OrderBy(line => line.x).Select(line => line.text));
                    string expected = chart.Text[script][row];
                    string normalized = Normalize(expected);
                    int edits = EditDistance(normalized, Normalize(recognized));
                    bool scored = state == "成功";
                    Row(ocr, chart.Width, chart.Height, engine, format, Scripts[script], language,
                        script == 0 ? chart.ChineseFont : chart.LatinFont, Chart.FontSizes[row], expected, recognized,
                        scored ? (int?)edits : null, normalized.Length, scored ? Number(edits / (double)normalized.Length) : "",
                        scored ? (int?)(edits == 0 ? 1 : 0) : null, state, detail);
                }
            }
        }

        static string Normalize(string text) =>
            new string(text.Normalize(NormalizationForm.FormKC).ToUpperInvariant().Where(character => !char.IsWhiteSpace(character)).ToArray());

        static int EditDistance(string expected, string recognized)
        {
            var distances = new int[expected.Length + 1, recognized.Length + 1];
            for (int i = 0; i <= expected.Length; i++)
                distances[i, 0] = i;
            for (int j = 0; j <= recognized.Length; j++)
                distances[0, j] = j;
            for (int i = 1; i <= expected.Length; i++)
                for (int j = 1; j <= recognized.Length; j++)
                    distances[i, j] = Math.Min(Math.Min(distances[i - 1, j], distances[i, j - 1]) + 1,
                        distances[i - 1, j - 1] + (expected[i - 1] == recognized[j - 1] ? 0 : 1));
            return distances[expected.Length, recognized.Length];
        }

        static string Number(double value) => value.ToString("F6", Invariant);

        static void Row(StreamWriter file, params object[] values)
        {
            file.WriteLine(string.Join(",", values.Select(value =>
            {
                string field = Convert.ToString(value, Invariant) ?? "";
                return field.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0 ? field : "\"" + field.Replace("\"", "\"\"") + "\"";
            })));
        }

        public void Dispose()
        {
            ocr.Dispose();
            colors.Dispose();
            quality.Dispose();
            status.Dispose();
        }
    }

    static void RequirePrivateDesktop()
    {
        Require(DesktopName(GetThreadDesktop(GetCurrentThreadId())).StartsWith(DesktopPrefix, StringComparison.Ordinal),
            "请使用 PrivateRun 在隔离桌面运行此测试。");
    }

    static string DesktopName(IntPtr desktop)
    {
        var name = new StringBuilder(128);
        Require(GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out _), "无法确认测试桌面身份。");
        return name.ToString();
    }

    static Point Position(bool edge)
    {
        if (!edge)
        {
            RequirePrivateDesktop();
            return Point.Empty;
        }
        var input = OpenInputDesktop(0, false, 1);
        Require(input != IntPtr.Zero, "无法确认输入桌面。");
        try
        {
            Require(string.Equals(DesktopName(input), DesktopName(GetThreadDesktop(GetCurrentThreadId())), StringComparison.OrdinalIgnoreCase),
                "边缘模式需要在当前输入桌面运行。");
        }
        finally { CloseDesktop(input); }
        var bounds = Forms.Screen.AllScreens.Select(screen => screen.Bounds)
            .OrderByDescending(rect => rect.Right).ThenByDescending(rect => rect.Bottom).First();
        return new Point(bounds.Right - 1, bounds.Bottom - 1);
    }

    sealed class ChartWindow : IDisposable
    {
        readonly Thread thread;
        readonly TaskCompletionSource<ChartForm> ready = new TaskCompletionSource<ChartForm>();
        ChartForm form;
        public Target Target
        {
            get;
        }

        public ChartWindow(Chart chart, Point position)
        {
            thread = new Thread(() => Run(chart, position)) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Require(SpinWait.SpinUntil(() => ready.Task.IsCompleted, 5000), "测试窗口启动超时。");
            form = ready.Task.GetAwaiter().GetResult();
            using (var process = Process.GetCurrentProcess())
                Target = new Target { H = form.WindowHandle, Pid = process.Id, Start = process.StartTime.ToUniversalTime().Ticks, Title = ChartForm.Caption };
            Target.Check();
        }

        void Run(Chart chart, Point position)
        {
            try
            {
                Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException, true);
                using (var window = new ChartForm(chart.Bitmap, position))
                {
                    window.PlaceAtBottom();
                    window.Present();
                    window.Shown += (_, __) =>
                    {
                        try
                        {
                            window.PlaceAtBottom();
                            ready.TrySetResult(window);
                        }
                        catch (Exception error) { ready.TrySetException(error); window.Close(); }
                    };
                    Forms.Application.Run(window);
                }
            }
            catch (Exception error) { ready.TrySetException(error); }
        }

        internal void CheckPlacement() => form.Invoke((Action)form.CheckPlacement);

        public void Dispose()
        {
            if (!thread.IsAlive || form == null)
                return;
            form.BeginInvoke((Action)form.Close);
            Require(thread.Join(3000), "测试窗口关闭超时。");
        }
    }

    sealed class ChartForm : Forms.Form
    {
        internal const string Caption = "预览质量自测图";
        readonly Bitmap picture;
        readonly Size size;
        readonly Point position;
        internal IntPtr WindowHandle
        {
            get; private set;
        }
        bool activated;

        public ChartForm(Bitmap picture, Point position)
        {
            this.picture = picture;
            size = picture.Size;
            this.position = position;
            Text = Caption;
            FormBorderStyle = Forms.FormBorderStyle.None;
            AutoScaleMode = Forms.AutoScaleMode.None;
            StartPosition = Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
            Location = position;
            ClientSize = size;
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                // WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
                parameters.ExStyle |= 0x080800A0;
                return parameters;
            }
        }

        internal void PlaceAtBottom()
        {
            const uint noActivate = 0x10, noOwnerZOrder = 0x200;
            WindowHandle = Handle;
            if (!SetWindowPos(Handle, new IntPtr(1), position.X, position.Y, size.Width, size.Height, noActivate | noOwnerZOrder))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法将测试窗口无激活置底。");
            CheckPlacement();
        }

        internal void CheckPlacement()
        {
            Require(Location == position && ClientSize == size && !activated, "测试窗口位置、尺寸或激活状态异常。");
        }

        internal void Present()
        {
            var memory = CreateCompatibleDC(IntPtr.Zero);
            Require(memory != IntPtr.Zero, "无法创建测试图内存设备。");
            var image = IntPtr.Zero;
            var previous = IntPtr.Zero;
            try
            {
                image = picture.GetHbitmap(Color.Black);
                previous = SelectObject(memory, image);
                Require(previous != IntPtr.Zero && previous != new IntPtr(-1), "无法选择测试图位图。");
                Point origin = Point.Empty;
                Size dimensions = size;
                var blend = new Blend { alpha = 255, format = 1 };
                if (!UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref dimensions, memory, ref origin, 0, ref blend, 2))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法呈交测试窗口的完整位图。");
            }
            finally
            {
                if (previous != IntPtr.Zero && previous != new IntPtr(-1))
                    SelectObject(memory, previous);
                if (image != IntPtr.Zero)
                    DeleteObject(image);
                DeleteDC(memory);
            }
        }

        protected override void WndProc(ref Forms.Message message)
        {
            base.WndProc(ref message);
            if (message.Msg == 0x0006 && (message.WParam.ToInt64() & 0xffff) != 0)
                activated = true;
            if (message.Msg == 0x0024 && message.LParam != IntPtr.Zero)
            {
                Marshal.WriteInt32(message.LParam, 32, 4096);
                Marshal.WriteInt32(message.LParam, 36, 2304);
            }
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder data, int size, out int needed);
    [DllImport("user32")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr desktop);
    [StructLayout(LayoutKind.Sequential)]
    struct Blend
    {
        public byte op, flags, alpha, format;
    }
    [DllImport("user32", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screenDc, IntPtr destination, ref Size size,
        IntPtr sourceDc, ref Point origin, uint key, ref Blend blend, uint flags);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("RCEasyControl.Capture.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    static extern int Take(IntPtr window, out IntPtr memory, out int width, out int height);
    [DllImport("RCEasyControl.Capture.dll", EntryPoint = "RcReleaseCapture"),
        DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    static extern void ReleaseStandard();
}
