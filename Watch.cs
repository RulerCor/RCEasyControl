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
    async Task Watch(bool located = false)
    {
        if (working || mcp || voiceCancel != null || flow != null || liveCancel != null || InSheet)
            return;
        if (ConsumerMode && !located && AutomaticContext)
        {
            await DirectRequest(input, read: true, observe: true);
            return;
        }
        var target = picker.SelectedItem as Target;
        if (target == null)
        {
            Status("请选择目标窗口。", true);
            return;
        }
        ClearDrawing();
        observing = true;
        long id = ++revision;
        var c = current = new CancellationTokenSource();
        var ct = c.Token;
        B("Stop").Content = UiText.Text("停止观察");
        Busy(true);
        ResetSurface();
        // A continuous local preview does not need OCR, input or a model.
        var scope = task = ConsumerMode ?
            new Session(target, true, true, false, false, prefs.Language) : CreateScope(target, false);
        if (ConsumerMode)
        {
            ClearFollowup();
            inspectRequested = true;
            SetDetails(true, true);
            Visible("StopWatch", true);
        }
        Status("持续观察中，仅读取本地窗口。");
        var clock = Stopwatch.StartNew();
        using var activity = Ledger.Shared.BeginTask(ActivityJournal.TaskKind.Watch);
        int count = 0, changes = 0, unchanged = 0;
        ulong previous = 0;
        int streamUnavailable = 0;
        try
        {
            if (scope.Picture && !scope.Ocr && GraphicsBridge.CanStreamWatch)
            {
                streamUnavailable = await GraphicsBridge.TryStreamWatch(() => LiveWatch(id, scope, activity, ct));
                if (streamUnavailable == 0)
                {
                    activity.Complete(true);
                    return;
                }
                ct.ThrowIfCancellationRequested();
                if (id != revision || !scope.Active)
                    throw new OperationCanceledException(scope.Token);
                target.Check();
                GraphicsBridge.DeferStreamWatch(streamUnavailable);
                Status("实时观察暂不可用，正在改用定时读取。");
            }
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
                if (id != revision || !scope.Active)
                    throw new OperationCanceledException(scope.Token);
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
            activity.Complete(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (id == revision)
            {
                string message = streamUnavailable != 0 && count == 0
                    ? "实时观察不可用 (0x" + streamUnavailable.ToString("X8") + ")。" + ex.Message
                    : ex.Message;
                Status(message, true);
                Note(message);
            }
        }
        finally
        {
            scope.End();
            if (id == revision)
            {
                observing = false;
                inspectRequested = false;
                Visible("StopWatch", false);
                task = null;
                current = null;
                Busy(false);
            }
            c.Dispose();
        }
    }

    async Task LiveWatch(long id, Session scope, ActivityJournal.TaskRun activity, CancellationToken ct)
    {
        int count = 0, changes = 0;
        Frame previous = null;
        var clock = Stopwatch.StartNew();
        // The dispatcher only sees the latest verified local preview. Back pressure
        // is intentional. The capture pool drops frames when presentation is slow.
        await scope.Stream(1440, prefs.Pace == 2 ? 34 : prefs.Pace == 1 ? 250 : 100, 600000, f =>
        {
            ct.ThrowIfCancellationRequested();
            var v = f.View;
            activity.RecordPhase(ActivityJournal.PhaseKind.Graphics, TimeSpan.FromTicks(v.copyUs * 10L), true);
            bool changed = previous == null || f.Added + f.Removed > 0;
            if (!changed)
            {
                var a = previous.View.image;
                var b = v.image;
                changed = a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight ||
                    VisualDelta.Compare(a, b, cancel: ct).Changed;
            }
            count++;
            if (changed)
            {
                if (previous != null)
                    changes++;
                previous = f;
            }
            return W.Dispatcher.Invoke(() =>
            {
                if (id != revision || !scope.Active || ct.IsCancellationRequested || W.WindowState == WindowState.Minimized)
                    return false;
                if (changed)
                    Present(f);
                Status("RCG 实时观察    " + count + " 帧   ·   " + changes + " 次变化    仅本机");
                return true;
            });
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (revision == id)
            Status(clock.Elapsed >= TimeSpan.FromMinutes(9.99) ? "实时观察已满 10 分钟。" : "已结束实时观察。");
    }
}
