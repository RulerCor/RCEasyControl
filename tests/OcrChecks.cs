using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

// Build with Ocr.cs and select OcrChecks as the console entry point.
internal static class OcrChecks
{
    [STAThread]
    public static int Main()
    {
        try
        {
            Run();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Run()
    {
        var blank = BitmapSource.Create(157, 93, 144, 144, PixelFormats.Gray8, null, new byte[157 * 93], 157);
        blank.Freeze();
        Expect<ArgumentNullException>(() => LocalOcr.Read(null, null, CancellationToken.None));
        Expect<ArgumentException>(() => LocalOcr.Read(blank, "%%%invalid", CancellationToken.None));
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            var error = Expect<OperationCanceledException>(() => LocalOcr.Read(blank, null, cancellation.Token));
            Require(error.CancellationToken == cancellation.Token, "Cancellation token was lost.");
        }

        var tags = LocalOcr.Languages();
        Console.WriteLine("Installed OCR languages: " + string.Join(", ", tags));
        if (tags.Length == 0)
        {
            Expect<InvalidOperationException>(() => LocalOcr.Read(blank, null, CancellationToken.None));
            Console.WriteLine("SKIP text recognition: no installed Windows OCR language.");
            return;
        }

        Require(LocalOcr.Read(blank, "", CancellationToken.None).Length == 0, "Blank image produced a line.");
        var english = tags.FirstOrDefault(tag => tag == "en" || tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase));
        var chinese = tags.FirstOrDefault(tag =>
            new Windows.Globalization.Language(tag).Script == "Hans" &&
            tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase));

        if (english != null)
        {
            var stopwatch = Stopwatch.StartNew();
            var sample = Sample(943, 311, 267, "QUALITY CHECK", "BLUE WINDOW", "Segoe UI");
            CheckEnglish(sample, 267, english);

            // A caller may instead provide a frozen capture to a worker.
            Task.Run(() => CheckEnglish(sample, 267, english)).GetAwaiter().GetResult();

            // An odd width exercises row padding in the WinRT Gray8 plane.
            var gray = new FormatConvertedBitmap(sample, PixelFormats.Gray8, null, 0);
            var colorLines = LocalOcr.Read(sample, english, CancellationToken.None, (151, 203));
            var grayLines = LocalOcr.Read(gray, english, CancellationToken.None, (151, 203));
            Require(colorLines.Length == 2 && grayLines.Length == colorLines.Length &&
                colorLines.Zip(grayLines, (a, b) => a.text == b.text && a.x == b.x && a.y == b.y &&
                    a.width == b.width && a.height == b.height).All(equal => equal),
                "Gray8 input and on-demand conversion gave different text or mapped rectangles.");

            int maximum = checked((int)Windows.Media.Ocr.OcrEngine.MaxImageDimension);
            int secondX = maximum + 80;
            var wide = Sample(maximum + 641, 353, secondX, "QUALITY CHECK", "BLUE WINDOW", "Segoe UI");
            CheckEnglish(wide, secondX, english);
            Console.WriteLine("PASS English OCR on STA, MTA, odd-width Gray8 and an oversized raster ({0} ms total).",
                stopwatch.ElapsedMilliseconds);
        }
        else
        {
            Console.WriteLine("SKIP English recognition: the English OCR language is unavailable.");
        }

        if (chinese != null)
        {
            var sample = Sample(943, 311, 267, "简体中文测试", "WINDOW SAMPLE", "Microsoft YaHei UI");
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var lines = LocalOcr.Read(sample, null, CancellationToken.None);
                CheckBounds(sample, lines);
                CheckLine(lines, "简体中文测试", 49, 31);
                CheckLine(lines, "WINDOW SAMPLE", 267, 154);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
            Console.WriteLine("PASS automatic Simplified Chinese OCR with an English line on a WPF dispatcher.");
        }
        else if (english != null)
        {
            // A locale with another OCR language may legitimately be preferred over English.
            var lines = LocalOcr.Read(Sample(943, 311, 267, "QUALITY CHECK", "BLUE WINDOW", "Segoe UI"),
                null, CancellationToken.None);
            Require(lines.Length > 0, "Automatic OCR returned no lines for the text fixture.");
        }

        Console.WriteLine("PASS blank image, invalid arguments, pre-cancellation and original-pixel line bounds.");
    }

    private static BitmapSource Sample(int width, int height, int secondX, string first, string second, string family)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var typeface = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            drawing.DrawText(new FormattedText(first, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, 52, Brushes.Black, 1), new Point(49, 31));
            drawing.DrawText(new FormattedText(second, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, 52, Brushes.Black, 1), new Point(secondX, 154));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void CheckEnglish(BitmapSource image, int secondX, string language)
    {
        var lines = LocalOcr.Read(image, language, CancellationToken.None);
        CheckBounds(image, lines);
        CheckLine(lines, "QUALITY CHECK", 49, 31);
        CheckLine(lines, "BLUE WINDOW", secondX, 154);
    }

    private static void CheckBounds(BitmapSource image, OcrLine[] lines)
    {
        Require(lines.Length >= 2, "The fixture should produce two separate lines.");
        foreach (var line in lines)
        {
            Require(line.x >= 0 && line.y >= 0 && line.width > 0 && line.height > 0 &&
                line.x + line.width <= image.PixelWidth && line.y + line.height <= image.PixelHeight,
                "A line rectangle is outside the image.");
        }
    }

    private static void CheckLine(OcrLine[] lines, string text, int x, int y)
    {
        var line = lines.FirstOrDefault(item => Compact(item.text) == Compact(text));
        Require(line != null, "Missing fixture text: " + text + ". Got " + string.Join(" | ", lines.Select(item => item.text)));
        Require(Math.Abs(line.x - x) <= 30 && line.y >= y - 8 && line.y <= y + 45 && line.width >= 100,
            "Unexpected rectangle for " + text + ": " + line.x + ", " + line.y + ", " + line.width + ", " + line.height);
    }

    private static string Compact(string text)
    {
        return string.Concat(text.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();
    }

    private static T Expect<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T error) { return error; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
