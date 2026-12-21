using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading;
using System.Threading.Tasks;

// A low-frequency local monitor. It never queues another observation while one is in flight.
sealed partial class PanelUI
{
    static ulong Sample(BitmapSource source)
    {
        if (source == null)
            return 0;
        var scale = Math.Min(1.0, 88.0 / Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource small = scale < 1 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
        var w = small.PixelWidth;
        var h = small.PixelHeight;
        var pixels = new byte[w * h * 4];
        small.CopyPixels(pixels, w * 4, 0);
        ulong hash = 14695981039346656037UL;
        unchecked
        {
            foreach (byte b in pixels)
                hash = (hash ^ (byte)(b >> 3)) * 1099511628211UL;
        }
        return hash;
    }
    async Task Watch()
    {
        if (working || mcp || voiceCancel != null || InSheet)
            return;
        var target = picker.SelectedItem as Target;
        if (target == null)
        {
            Status("请选择目标窗口。", true);
            return;
        }
        long id = ++revision;
        var c = current = new CancellationTokenSource();
        var ct = c.Token;
        B("Stop").Content = "停止观察";
        Busy(true);
        ResetSurface();
        var scope = task = CreateScope(target, false);
        Status("持续观察中，仅读取本地窗口。");
        var clock = Stopwatch.StartNew();
        int count = 0, changes = 0, unchanged = 0;
        ulong previous = 0;
        try
        {
            while (clock.Elapsed < TimeSpan.FromMinutes(10))
            {
                ct.ThrowIfCancellationRequested();
                if (W.WindowState == WindowState.Minimized)
                {
                    await Task.Delay(550, ct);
                    continue;
                }
                var t = Stopwatch.StartNew();
                var f = await scope.Read(scope.Picture, scope.Ocr, ct);
                ct.ThrowIfCancellationRequested();
                var hash = await Task.Run(() => Sample(f.View.image), ct);
                ct.ThrowIfCancellationRequested();
                count++;
                bool changed = f.Added + f.Removed > 0 || hash != previous;
                previous = hash;
                if (count == 1 || changed)
                {
                    if (count > 1)
                        changes++;
                    unchanged = 0;
                    Present(f);
                }
                else
                    unchanged++;
                Status("本机观察中    " + count + " 次读取   ·   " + changes + " 次变化");
                int floor = scope.Ocr ? 900 : scope.Picture ? 420 : 280;
                int goal = unchanged > 10 ? 2200 : unchanged > 3 ? 1100 : floor;
                await Task.Delay((int)Math.Max(180, goal - t.ElapsedMilliseconds), ct);
            }
            Status("本次观察已满 10 分钟。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (id == revision) { Status(ex.Message, true); Note(ex.Message); } }
        finally
        {
            if (id == revision)
            {
                scope.End();
                task = null;
                current = null;
                Busy(false);
            }
            c.Dispose();
        }
    }
}
