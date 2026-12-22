using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

// --codec uses only generated pixels. The stdio mode shares only its own painted fixture.
static class McpPictureChecks
{
    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.SequenceEqual(new[] { "--codec" }))
            {
                CheckCodecs();
                CheckReplyLines();
                Console.WriteLine("通过 JPEG84、JPEG92、PNG 像素、尺寸、编码体积、响应行及取消检查。");
                return 0;
            }
            bool edge = args.Length > 0 && args[0] == "--edge";
            if (edge) args = args.Skip(1).ToArray();
            bool originalOcr = args.Length > 0 && args[0] == "--original-ocr" &&
                (args.Length == 1 || args.Length == 2 && new[] { "--expire", "--invalidate", "--hold" }.Contains(args[1]));
            Require((args.Length == 0 || originalOcr) && (edge || OnPrivateDesktop()),
                "请通过 PrivateRun 运行，或为自建合成窗口显式指定 --edge。");
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            RunFixture(edge, originalOcr, originalOcr ? args.Last() : "");
            Console.Error.WriteLine("fixture {\"kind\":\"exit\"}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    static void CheckCodecs()
    {
        var source = Noise(117, 65, out var original);
        byte[] jpeg = Encoded(source, Mcp.ImageEncoding.Jpeg, "image/jpeg");
        Require(jpeg.SequenceEqual(Native.Encode(source)), "JPEG84 与原编码结果不一致。");
        byte[] hd = Encoded(source, Mcp.ImageEncoding.JpegHd, "image/jpeg");
        var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using (var expected = new MemoryStream())
        {
            encoder.Save(expected);
            Require(hd.SequenceEqual(expected.ToArray()) && !hd.SequenceEqual(jpeg), "高清模式未按 JPEG92 编码。");
        }
        var png = Encoded(source, Mcp.ImageEncoding.Png, "image/png");
        using (var input = new MemoryStream(png, false))
        {
            var frame = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames.Single();
            Require(frame.PixelWidth == source.PixelWidth && frame.PixelHeight == source.PixelHeight, "PNG 改变了像素尺寸。");
            var copied = new byte[original.Length];
            var pixels = new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            pixels.CopyPixels(copied, source.PixelWidth * 4, 0);
            Require(copied.SequenceEqual(original), "PNG 改变了像素值。");
        }
        Mcp.CheckImageSize(4096, 2048);
        Reject(() => Mcp.CheckImageSize(4097, 1), "4096");
        Reject(() => Mcp.CheckImageSize(4096, 2049), "8388608");
        var large = Noise(1440, 1440, out _, opaque: true);
        Reject(() => Encoded(large, Mcp.ImageEncoding.Png, "image/png"), "5 MiB");
        Require(Encoded(large, Mcp.ImageEncoding.Jpeg, "image/jpeg").Length < 5 * 1024 * 1024,
            "高噪声画面的默认 JPEG 超出编码限制。");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                Mcp.EncodeImage(source, Mcp.ImageEncoding.Png, cancelled.Token);
            }
            catch (OperationCanceledException) { return; }
        }
        throw new InvalidOperationException("取消后仍执行编码。");
    }

    static void CheckReplyLines()
    {
        Require(Mcp.SerializeImageReply(new
        {
            data = "练习"
        }, 8) == Json.Dump(new
        {
            data = "练习"
        }),
            "普通图像响应在序列化时发生变化。");
        CheckOversizedLine(new string('画', 2700000));
        CheckOversizedLine(new string('x', 8000000));
    }

    static void CheckOversizedLine(string data)
    {
        var line = Mcp.SerializeImageReply(new
        {
            jsonrpc = "2.0",
            id = 8,
            result = new
            {
                data
            }
        }, 8);
        Require(line.Length < 500 && line.Contains("单行上限"), "超长图像响应未替换为简短的错误。");
        var reply = Json.Codec().Deserialize<Dictionary<string, object>>(line);
        var result = (Dictionary<string, object>)reply["result"];
        var content = (System.Collections.IList)result["content"];
        Require(Equals(reply["id"], 8) && Equals(result["isError"], true) && content.Count == 1 &&
            Equals(((Dictionary<string, object>)content[0])["type"], "text"), "超长响应错误的协议结构无效。");
    }

    static BitmapSource Noise(int width, int height, out byte[] pixels, bool opaque = false)
    {
        pixels = new byte[width * height * 4];
        new Random(4418).NextBytes(pixels);
        if (opaque)
            for (int i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
        var image = BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    static byte[] Encoded(BitmapSource source, Mcp.ImageEncoding format, string mime)
    {
        var content = Json.Codec().Deserialize<Dictionary<string, string>>(
            Json.Dump(Mcp.EncodeImage(source, format, CancellationToken.None)));
        Require(content["type"] == "image" && content["mimeType"] == mime, "图像内容类型错误。");
        return Convert.FromBase64String(content["data"]);
    }

    static void Reject(Action action, string message)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error.Message.Contains(message)) { return; }
        throw new InvalidOperationException("应拒绝该画面。");
    }

    static void RunFixture(bool edge, bool originalOcr, string mode)
    {
        var ready = new TaskCompletionSource<Surface>();
        var thread = new Thread(() =>
        {
            try
            {
                using (var surface = new Surface(edge, originalOcr))
                {
                    surface.Shown += (sender, args) =>
                    {
                        try
                        {
                            surface.Place();
                            surface.PaintSample();
                            ready.TrySetResult(surface);
                        }
                        catch (Exception error)
                        {
                            ready.TrySetException(error);
                            surface.Close();
                        }
                    };
                    Forms.Application.Run(surface);
                }
            }
            catch (Exception error) { ready.TrySetException(error); }
        })
        {
            IsBackground = true,
            Name = "MCP 合成画面"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Require(SpinWait.SpinUntil(() => ready.Task.IsCompleted, 6000), "合成画面启动超时。");
        var fixture = ready.Task.GetAwaiter().GetResult();
        try
        {
            new Mcp(new Host(fixture, originalOcr, mode)).Serve();
        }
        finally { fixture.BeginInvoke((Action)fixture.Close); }
        Require(thread.Join(4000), "合成画面未及时退出。");
    }

    sealed class Host : IWindowHost
    {
        readonly Surface surface;
        readonly Target target;
        readonly string language, mode;
        Session current;
        public Session Current => Volatile.Read(ref current);

        internal Host(Surface surface, bool originalOcr, string mode)
        {
            this.surface = surface;
            this.mode = mode;
            if (originalOcr)
            {
                language = LocalOcr.Languages().FirstOrDefault(tag => tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase));
                Require(language != null, "精读夹具需要已安装的 Windows 英语 OCR。");
            }
            using (var owner = Process.GetCurrentProcess())
                target = new Target { H = surface.WindowHandle, Pid = owner.Id, Start = owner.StartTime.ToUniversalTime().Ticks, Title = Surface.Caption };
            target.Check();
        }

        public Task<Session> Grant(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            target.Check();
            var next = new Session(target, strict: true, picture: true, ocr: language != null,
                points: language != null, language: language ?? "");
            var previous = Interlocked.Exchange(ref current, next);
            previous?.End();
            if (ct.IsCancellationRequested)
            {
                Stop();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult(next);
        }

        public Task<bool> Review(Session scope, Review action, CancellationToken ct)
        {
            if (language != null)
                Console.Error.WriteLine("fixture {\"kind\":\"review\"}");
            return Task.FromResult(false);
        }

        public void Report(Session scope, Frame frame, string message)
        {
            Require(frame.View.target == target, "观察超出合成窗口。");
            if (Current != scope || !scope.Active || frame.View.image == null)
                return;
            if (language == null && frame.View.crop.IsEmpty)
                surface.Invoke((Action)surface.PaintSample);
            if (mode == "--expire" && frame.View.crop.IsEmpty)
                frame.View.created = DateTime.UtcNow.AddMinutes(-3);
            if (frame.View.crop.IsEmpty || frame.View.token != null)
                return;
            if (mode == "--invalidate")
                scope.Invalidate();
            if (mode == "--hold")
            {
                Console.Error.WriteLine("fixture {\"kind\":\"detail-report\"}");
                Require(scope.Token.WaitHandle.WaitOne(6000), "精读回执等待取消超时。");
            }
        }

        public void Stop() => Interlocked.Exchange(ref current, null)?.End();
    }

    sealed class Surface : Forms.Form
    {
        internal const string Caption = "MCP 合成画面";
        readonly Point position;
        readonly Size dimensions;
        readonly bool originalOcr;
        bool activated;
        bool alternate;
        internal IntPtr WindowHandle
        {
            get; private set;
        }

        internal Surface(bool edge, bool originalOcr)
        {
            this.originalOcr = originalOcr;
            dimensions = originalOcr ? new Size(4160, 2240) : new Size(256, 144);
            Text = Caption;
            FormBorderStyle = Forms.FormBorderStyle.None;
            AutoScaleMode = Forms.AutoScaleMode.None;
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            if (edge)
            {
                // Only one pixel intersects the rightmost monitor. No screen pixels are read.
                var bounds = Forms.Screen.AllScreens.Select(screen => screen.Bounds)
                    .OrderByDescending(rect => rect.Right).ThenByDescending(rect => rect.Bottom).First();
                position = new Point(bounds.Right - 1, bounds.Bottom - 1);
            }
            Location = position;
            ClientSize = dimensions;
            Activated += (sender, args) => activated = true;
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var settings = base.CreateParams;
                // WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
                settings.ExStyle |= 0x080800A0;
                return settings;
            }
        }

        internal void Place()
        {
            WindowHandle = Handle;
            Require(SetWindowPos(Handle, new IntPtr(1), position.X, position.Y,
                dimensions.Width, dimensions.Height, 0x10 | 0x200), "无法无激活置底合成窗口。");
        }

        protected override void WndProc(ref Forms.Message message)
        {
            base.WndProc(ref message);
            if (originalOcr && message.Msg == 0x0024 && message.LParam != IntPtr.Zero)
            {
                Marshal.WriteInt32(message.LParam, 32, dimensions.Width);
                Marshal.WriteInt32(message.LParam, 36, dimensions.Height);
            }
        }

        internal void PaintSample()
        {
            Require(!activated && Location == position && ClientSize == dimensions, "合成窗口位置、尺寸或激活状态异常。");
            using (var sample = new Bitmap(dimensions.Width, dimensions.Height, PixelFormat.Format32bppPArgb))
            {
                using (var graphics = Graphics.FromImage(sample))
                {
                    if (originalOcr)
                    {
                        graphics.Clear(Color.White);
                        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        using var small = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel);
                        using var large = new Font("Segoe UI", 60, FontStyle.Regular, GraphicsUnit.Pixel);
                        graphics.DrawString("Blue lantern ready", small, Brushes.Black, 2180, 840, StringFormat.GenericTypographic);
                        graphics.DrawString("OUTSIDE REGION", large, Brushes.Black, 100, 120, StringFormat.GenericTypographic);
                    }
                    else
                    {
                        graphics.Clear(Color.DarkSlateBlue);
                        graphics.FillRectangle(Brushes.LightSeaGreen, 176, 80, 40, 32);
                        graphics.FillRectangle(alternate ? Brushes.White : Brushes.DarkRed, 34, 27, 60, 40);
                    }
                }
                var dc = CreateCompatibleDC(IntPtr.Zero);
                Require(dc != IntPtr.Zero, "无法创建合成画面的内存设备。");
                IntPtr bitmap = IntPtr.Zero, original = IntPtr.Zero;
                try
                {
                    bitmap = sample.GetHbitmap();
                    original = SelectObject(dc, bitmap);
                    Require(original != IntPtr.Zero && original != new IntPtr(-1), "无法选择合成位图。");
                    var size = dimensions;
                    var origin = Point.Empty;
                    var blend = new Blend { alpha = 255, format = 1 };
                    Require(UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, 2),
                        "无法呈交合成位图。");
                    alternate = !alternate;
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
    }

    static bool OnPrivateDesktop()
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        var name = new StringBuilder(128);
        return GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
            name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _);
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blend
    {
        public byte op, flags, alpha, format;
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")]
    static extern bool UpdateLayeredWindow(IntPtr window, IntPtr destination, IntPtr position, ref Size size, IntPtr source,
        ref Point origin, uint key, ref Blend blend, uint flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr objectHandle);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr objectHandle);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
}
