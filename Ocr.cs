using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using OcrEngine = Windows.Media.Ocr.OcrEngine;

public class OcrLine
{
    public string text;
    public int x, y, width, height;
}

public static class LocalOcr
{
    public static string[] Languages()
    {
        return OcrEngine.AvailableRecognizerLanguages
            .Select(language => language.LanguageTag)
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static OcrLine[] Read(BitmapSource input, string language, CancellationToken ct) =>
        Read(input, language, ct, null);

    internal static OcrLine[] Read(BitmapSource input, string language, CancellationToken ct,
        (int Width, int Height)? outputSize)
    {
        if (input == null)
            throw new ArgumentNullException(nameof(input));
        ct.ThrowIfCancellationRequested();

        var engine = CreateEngine(language);
        int sourceWidth = input.PixelWidth;
        int sourceHeight = input.PixelHeight;
        int maximum = checked((int)OcrEngine.MaxImageDimension);
        BitmapSource image = input;
        int longest = Math.Max(sourceWidth, sourceHeight);
        if (longest > maximum)
        {
            double scale = (double)maximum / longest;
            image = new TransformedBitmap(input, new ScaleTransform(
                Math.Max(scale, 1.0 / sourceWidth), Math.Max(scale, 1.0 / sourceHeight)));
        }
        if (image.Format != PixelFormats.Gray8)
            image = new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);

        ct.ThrowIfCancellationRequested();
        int width = image.PixelWidth;
        int height = image.PixelHeight;
        using (var bitmap = new SoftwareBitmap(BitmapPixelFormat.Gray8, width, height, BitmapAlphaMode.Ignore))
        {
            CopyToBitmap(image, bitmap);
            ct.ThrowIfCancellationRequested();
            var result = engine.RecognizeAsync(bitmap).AsTask(ct).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            return MapLines(result, outputSize?.Width ?? sourceWidth, outputSize?.Height ?? sourceHeight, width, height, ct);
        }
    }

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess
    {
        void GetBuffer(out IntPtr pixels, out uint capacity);
    }

    private static void CopyToBitmap(BitmapSource image, SoftwareBitmap bitmap)
    {
        using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Write);
        using var reference = buffer.CreateReference();
        ((IMemoryBufferByteAccess)reference).GetBuffer(out IntPtr pixels, out uint capacity);
        var plane = buffer.GetPlaneDescription(0);
        int width = image.PixelWidth;
        int height = image.PixelHeight;
        long bytes = (long)plane.Stride * (height - 1) + width;
        if (pixels == IntPtr.Zero || plane.Width != width || plane.Height != height || plane.StartIndex < 0 ||
            plane.Stride < width || bytes > int.MaxValue || plane.StartIndex + bytes > capacity)
            throw new InvalidOperationException("Windows OCR 位图缓冲区无效。");

        image.CopyPixels(Int32Rect.Empty, IntPtr.Add(pixels, plane.StartIndex), (int)bytes, plane.Stride);
    }

    private static OcrEngine CreateEngine(string language)
    {
        if (!string.IsNullOrWhiteSpace(language))
        {
            string tag = language.Trim();
            if (!Language.IsWellFormed(tag))
                throw new ArgumentException("请输入有效的 OCR 语言标签，例如 zh-Hans-CN 或 en-US。", nameof(language));
            var explicitEngine = OcrEngine.TryCreateFromLanguage(new Language(tag));
            if (explicitEngine == null)
                throw new ArgumentException("Windows OCR 未安装所选的识别语言：" + tag, nameof(language));
            return explicitEngine;
        }

        var available = OcrEngine.AvailableRecognizerLanguages;
        var simplifiedChinese = available.FirstOrDefault(item =>
            item.Script == "Hans" && HasLanguage(item.LanguageTag, "zh"));
        var english = available.FirstOrDefault(item => HasLanguage(item.LanguageTag, "en"));
        var engine = TryCreate(simplifiedChinese)
            ?? OcrEngine.TryCreateFromUserProfileLanguages()
            ?? TryCreate(english);
        if (engine != null)
            return engine;

        foreach (var item in available)
        {
            engine = TryCreate(item);
            if (engine != null)
                return engine;
        }
        throw new InvalidOperationException("Windows OCR 未安装可用的识别语言。");
    }

    private static bool HasLanguage(string tag, string primary)
    {
        return tag.Equals(primary, StringComparison.OrdinalIgnoreCase)
            || tag.StartsWith(primary + "-", StringComparison.OrdinalIgnoreCase);
    }

    private static OcrEngine TryCreate(Language language)
    {
        return language == null ? null : OcrEngine.TryCreateFromLanguage(language);
    }

    private static OcrLine[] MapLines(Windows.Media.Ocr.OcrResult result, int outputWidth,
        int outputHeight, int width, int height, CancellationToken ct)
    {
        var lines = new List<OcrLine>();
        double scaleX = (double)outputWidth / width;
        double scaleY = (double)outputHeight / height;
        foreach (var line in result.Lines)
        {
            ct.ThrowIfCancellationRequested();
            Rect bounds = Rect.Empty;
            foreach (var word in line.Words)
            {
                var box = word.BoundingRect;
                if (box.Width > 0 && box.Height > 0)
                    bounds.Union(new Rect(box.X, box.Y, box.Width, box.Height));
            }
            if (bounds.IsEmpty || string.IsNullOrWhiteSpace(line.Text))
                continue;

            int left = Math.Max(0, (int)Math.Floor(bounds.Left * scaleX));
            int top = Math.Max(0, (int)Math.Floor(bounds.Top * scaleY));
            int right = Math.Min(outputWidth, (int)Math.Ceiling(bounds.Right * scaleX));
            int bottom = Math.Min(outputHeight, (int)Math.Ceiling(bounds.Bottom * scaleY));
            if (right > left && bottom > top)
                lines.Add(new OcrLine { text = line.Text, x = left, y = top, width = right - left, height = bottom - top });
        }
        return lines.ToArray();
    }
}
