using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using F = System.Windows.Forms;

// One self-owned, non-activating WinForms surface. Never sample the desktop.
// Check the entire result against an independent integer area integral of
// the unscaled WGC frame, including text, line art and a new marker per read.
static class ScaledFormChecks
{
    static readonly CancellationToken None = CancellationToken.None;
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr w, IntPtr l, uint flags, int timeout, out IntPtr reply);

    static void Require(bool ok, string cause)
    {
        if (!ok) throw new InvalidOperationException(cause);
    }

    static byte[] BitmapBytes(BitmapSource image)
    {
        Require(image.IsFrozen && image.Format == PixelFormats.Bgra32, "Unexpected preview format");
        var result = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(result, image.PixelWidth * 4, 0);
        return result;
    }

    static byte[] Original(View exact, int width, int height)
    {
        Require(exact.frameRoute == 1 && exact.sourceWidth == width && exact.sourceHeight == height,
            "Exact input must use the full original");
        if (exact.image.PixelWidth == width && exact.image.PixelHeight == height)
            return BitmapBytes(exact.image);
        Require(GraphicsBridge.TryOriginal(exact.image, out var pixels) &&
            pixels.PixelWidth == width && pixels.PixelHeight == height, "Expected original from Pair");
        var result = new byte[width * height * 4];
        pixels.CopyPixels(new Int32Rect(0, 0, width, height), result, width * 4, 0);
        return result;
    }

    static void Area(byte[] raw, int width, int height, byte[] reduced, int w, int h)
    {
        long sum = 0, differing = 0, total = (long)width * height;
        int peak = 0, nonOpaque = 0;
        for (int y = 0; y < h; y++)
        {
            int top = y * height, bottom = top + height;
            for (int x = 0; x < w; x++)
            {
                int left = x * width, right = left + width;
                long blue = 0, green = 0, red = 0;
                for (int row = top / h; row * h < bottom; row++)
                {
                    int dy = Math.Min(bottom, (row + 1) * h) - Math.Max(top, row * h);
                    for (int col = left / w; col * w < right; col++)
                    {
                        int dx = Math.Min(right, (col + 1) * w) - Math.Max(left, col * w);
                        int p = 4 * (row * width + col);
                        long weight = (long)dx * dy;
                        blue += weight * raw[p];
                        green += weight * raw[p + 1];
                        red += weight * raw[p + 2];
                    }
                }
                int i = 4 * (y * w + x);
                if (reduced[i + 3] != 255) nonOpaque++;
                int b = Math.Abs(reduced[i] - (int)((blue + total / 2) / total));
                int g = Math.Abs(reduced[i + 1] - (int)((green + total / 2) / total));
                int r = Math.Abs(reduced[i + 2] - (int)((red + total / 2) / total));
                sum += b + g + r;
                int error = Math.Max(b, Math.Max(g, r));
                peak = Math.Max(peak, error);
                if (error > 1) differing++;
            }
        }
        Console.WriteLine("{0}x{1} -> {2}x{3}: mean {4:F6}, peak {5}, >1 {6}/{7}, nonopaque {8}",
            width, height, w, h, sum / (3d * w * h), peak, differing, w * h, nonOpaque);
        Require(peak <= 1 && nonOpaque == 0, "Full-plane comparison failed");
    }

    static void Check(int width, int height, int maximum, bool expectedFast, bool border = false)
    {
        using var self = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(self.MainModule.FileName, (border ? "--border " : "--fixture ") + width + " " + height)
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        using var child = Process.Start(start);
        try
        {
            Target target = null;
            for (int i = 0; i < 80 && target == null; i++)
            {
                Thread.Sleep(60);
                target = Native.List(child.Id).SingleOrDefault(t => t.Pid == child.Id &&
                    t.Start == child.StartTime.ToUniversalTime().Ticks);
            }
            Require(target != null, "No form");
            target.Check();
            Thread.Sleep(240);
            using var grant = GraphicsBridge.Lifetime.Retain(target.H);
            if (border)
            {
                var windows = Desktop.Scan(target, true, None, true);
                Require(windows.frameRoute == 1, "Original cannot use form paint");
                width = windows.sourceWidth;
                height = windows.sourceHeight;
                Require(Math.Max(width, height) > maximum, "Decorated window is too small");
            }
            int longest = Math.Max(width, height);
            int w = Math.Max(1, (width * maximum + longest / 2) / longest);
            int h = Math.Max(1, (height * maximum + longest / 2) / longest);
            for (int pass = 1; pass <= 2; ++pass)
            {
                var mark = (IntPtr)(pass + maximum);
                Require(SendMessageTimeout(target.H, GraphicsChecks.UpdateTest, mark, IntPtr.Zero,
                    0x22, 1800, out var receipt) != IntPtr.Zero && receipt == mark, "Repaint failed");
                var view = Desktop.Scan(target, true, None, false, false, maximum);
                Require(view.classic && view.sourceWidth == width && view.sourceHeight == height &&
                    view.image.PixelWidth == w && view.image.PixelHeight == h, "Geometry or source mismatch");
                Console.WriteLine("Visit route " + view.frameRoute);
                GraphicsChecks.Validate(view.image, mark.ToInt32());
                if (!expectedFast)
                {
                    Require(view.frameRoute == 2 || view.frameRoute == 4, "Excluded form did not use WGC");
                    continue;
                }
                Require(view.frameRoute == 8, "Expected scaled form route");
                byte[] received = BitmapBytes(view.image);
                byte[] raw = Original(Desktop.Scan(target, true, None, true), width, height);
                Area(raw, width, height, received, w, h);
                Desktop.CheckCapture(target, None);
                Require(GraphicsBridge.TryRead(target, false, true, false, None, out var plane, maximum), "No owned result");
                try
                {
                    Require(plane.route == 8 && plane.width == w && plane.height == h &&
                        plane.sourceWidth == width && plane.sourceHeight == height, "Owned geometry");
                    var owned = new byte[w * h * 4];
                    Marshal.Copy(plane.pixels, owned, 0, owned.Length);
                    Desktop.CheckCapture(target, None);
                    Require(owned.SequenceEqual(received), "Visit and Read disagree");
                }
                finally { GraphicsBridge.DiscardRead(ref plane, true); }
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                try
                {
                    Desktop.Scan(target, true, cancelled.Token, false, false, maximum);
                    throw new InvalidOperationException("Accepted a cancelled request");
                }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.CloseMainWindow();
                if (!child.WaitForExit(1600)) child.Kill();
            }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            if (args.Length == 3 && (args[0] == "--fixture" || args[0] == "--border"))
            {
                F.Application.EnableVisualStyles();
                using var form = new GraphicsChecks.Fixture(int.Parse(args[1]), int.Parse(args[2]));
                if (args[0] == "--border") form.FormBorderStyle = F.FormBorderStyle.Sizable;
                F.Application.Run(form);
                return 0;
            }
            Require(args.Length == 1 && args[0] == "--own-windows", "Use --own-windows to run the self-owned window test");
            Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", "auto");
            Require(GraphicsBridge.Enabled && (GraphicsBridge.Capabilities.features & 1024) != 0, "Matching graphics module required");
            Task.Run(() =>
            {
                Check(1920, 1080, 1440, true);
                Check(1601, 901, 1440, true);
                Check(907, 1603, 1279, true);
                Check(788, 559, 384, true);
                Check(1597, 899, 321, true);
                Check(1441, 811, 1440, true);
                Check(2048, 1152, 1440, true);
                Check(2048, 1153, 1440, false);
                Check(2561, 579, 1280, false);
                Check(1920, 1080, 1440, false, border: true);
                Check(3840, 2160, 1440, false);
            }).GetAwaiter().GetResult();
            Console.WriteLine("PASS scaled forms, original, geometry, full-plane reference, ownership and cancellation");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { GraphicsBridge.Shutdown(); }
    }
}
