using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

static class GuideMotionChecks
{
    const string Prefix = "RCEasyControl-RangeChecks-";
    const string TestValue = "PRIVATE-FIXTURE-SYNTHETIC-TEXT";
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static readonly List<string> Events = new List<string>();
    static readonly List<(string name, DrawingGroup scene, int width, int height)> Frames =
        new List<(string, DrawingGroup, int, int)>();
    static bool Animate => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    [STAThread]
    static int Main()
    {
        try
        {
            var name = new StringBuilder(128);
            var desktop = GetThreadDesktop(GetCurrentThreadId());
            Need(GetUserObjectInformationW(desktop, 2, name, name.Capacity * 2, out _) &&
                name.ToString().StartsWith(Prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.ToString().Substring(Prefix.Length), "N", out _) &&
                DesktopFlag(desktop, 6, out int input, sizeof(int), out _) && input == 0, "PrivateRun guard");
            RunMotion();
            RunReduced();
            RunOcclusionAndSwitch();
            RunWindowCorner();
            RunEditValidation();
            CheckGeometry();
            RunDispatchTiming();
            WriteEvidence();
            Console.WriteLine("GuideMotionChecks: all checks passed. Motion enabled={0}. Frames={1}.", Animate, Frames.Count);
            return 0;
        }
        catch (Exception e)
        {
            foreach (var entry in Events) Console.Error.WriteLine(entry);
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static void RunMotion()
    {
        using (var fx = new Fixture(true))
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fx, stop))
        {
            fx.Activate();
            var frame = fx.Observe();
            var a = new Point(127, 103);
            var b = new Point(394, 135);
            var first = Preview(guide, frame, fx.Action(frame, "click", a), "click-a");
            Shot(fx, "01-click-preview");
            Deliver(guide, first, "click-a", () => fx.Click(a));
            Need(fx.Clicks == 1 && Text() == "点击已发出", "first click dispatched once");
            Shot(fx, "02-click-sent");
            Need(guide.ShowReadBackFeedback(first) && Text() == "点击结果已回读", "click readback");
            Pump(330);

            var second = Preview(guide, frame, fx.Action(frame, "double", b), "double");
            if (Animate) Need(TipAt(fx.At(a)), "trajectory starts at prior landing");
            Need(!guide.ShowReadBackFeedback(second) && !guide.ShowDeliveryFeedback(first), "only current dispatched step can read back");
            Shot(fx, "03-flight-start");
            Pump(32);
            Record("double", "before-receipt-check");
            if (Animate) Need(!TipAt(fx.At(b)), "trajectory visible before delivery");
            Shot(fx, "04-flight-approach");
            Deliver(guide, second, "double", () => fx.Click(b, true));
            Need(fx.Clicks == 3 && Text() == "双击已发出", "double sent two releases");
            if (Animate) Need(!TipAt(fx.At(b)), "delivery keeps in-flight geometry");
            Shot(fx, "05-flight-with-receipt");
            Pump(63);
            Shot(fx, "06-double-response");
            Until(() => TipAt(fx.At(b)), "approach settles on exact point");
            Need(guide.ShowReadBackFeedback(second) && !guide.ShowReadBackFeedback(second), "readback exactly once");
            if (fx.Scale <= 2)
            {
                var glyph = OrderedDrawings().OfType<GlyphRunDrawing>().First();
                Need(glyph.GlyphRun.BaselineOrigin.X > fx.At(b).X, "readback stays beside its target when the right side fits");
            }
            Shot(fx, "07-double-readback");

            var scrollAt = new Point(572, 190);
            var scroll = fx.Action(frame, "scroll", scrollAt);
            scroll.delta = -120;
            var roll = Preview(guide, frame, scroll, "scroll");
            Need(Text() == "准备向下滚动", "signed scroll preview");
            Shot(fx, "08-scroll-preview");
            Deliver(guide, roll, "scroll", () => fx.Wheel());
            Pump(72);
            Need(fx.WheelDelta == -120 && Text() == "滚动已发出", "signed native wheel dispatch");
            Shot(fx, "09-scroll-sent");

            var start = new Point(120, 324);
            var end = new Point(445, 328);
            var move = fx.Action(frame, "drag", start);
            var target = fx.Action(frame, "click", end);
            move.endX = target.x;
            move.endY = target.y;
            var drag = Preview(guide, frame, move, "drag");
            Shot(fx, "10-drag-route");
            Deliver(guide, drag, "drag", () => fx.Drag(start, end));
            Need(fx.DragMoves == 1 && fx.LastRelease == end, "native drag release at observed endpoint");
            Pump(98);
            Shot(fx, "11-drag-sent");
            Until(() => TipAt(fx.At(end)), "drag pointer reaches release point");

            var edit = fx.EditItem();
            frame.View.items.Add(edit);
            var write = guide.ShowAsync(frame, edit);
            Need(write.Status == TaskStatus.RanToCompletion && write.Result, "native edit preview");
            Record("fill", "located");
            Until(() => !TipAt(fx.At(end)), "edit transition");
            Pump(180);
            var inset = edit.bounds;
            inset.Inflate(-2 * fx.Scale, -2 * fx.Scale);
            Need(OrderedDrawings().OfType<GeometryDrawing>().Any(d => d.Brush == null &&
                d.Geometry is StreamGeometry && d.Geometry.Bounds == inset), "edit border follows the verified HWND");
            Need(!TipAt(Center(edit.bounds)), "settled edit keeps the caret area open");
            Need(WindowFromPoint(new Pixel(Center(edit.bounds))) == fx.Edit && GetFocus() == fx.Edit, "edit focus and hit-through");
            var nativeSurface = Surfaces().Single();
            Need(SendMessageW(nativeSurface.Handle, 0x84, IntPtr.Zero, IntPtr.Zero) == new IntPtr(-1) &&
                SendMessageW(nativeSurface.Handle, 0x21, IntPtr.Zero, IntPtr.Zero) == new IntPtr(3), "transparent HWND messages");
            Shot(fx, "12-edit-outline");
            Deliver(guide, write, "fill", fx.Fill);
            Shot(fx, "13-edit-sent");
            Pump(65);
            Need(GetText(fx.Edit) == TestValue && Text() == "填写已发出", "native write and receipt without value projection");
            Need(guide.ShowReadBackFeedback(write) && Text() == "填写结果已回读", "verified native readback state");
            Record("fill", "readback");
            Shot(fx, "14-edit-readback");
            Pump(320);

            CheckSteady("settled", nativeSurface);
            Shot(fx, "15-waiting-static");

            var windDown = Preview(guide, frame, fx.Action(frame, "click", a), "cancel");
            Shot(fx, "16-cancel-before");
            using (var removal = new NativeRemoval(Surfaces().Select(s => s.Handle).ToArray()))
            {
                var cancel = Task.Run(stop.Cancel);
                removal.Check(guide, "cancel");
                cancel.GetAwaiter().GetResult();
            }
            Need(!guide.ShowDeliveryFeedback(windDown) && !guide.ShowReadBackFeedback(write), "late events cannot revive canceled layers");
            Need(fx.Clicks == 4 && GetFocus() == fx.Edit, "cancellation delivered no input and kept focus");
            Shot(fx, "17-cancel-after");
        }
    }

    static void RunReduced()
    {
        using (var fx = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fx, stop, true))
        {
            fx.Activate();
            var frame = fx.Observe();
            var first = new Point(127, 103);
            var last = new Point(394, 135);
            Preview(guide, frame, fx.Action(frame, "click", first), "reduced-a");
            var next = Preview(guide, frame, fx.Action(frame, "click", last), "reduced-b");
            Need(TipAt(fx.At(last)) && !AnimatedDrawing(), "reduced motion snaps with no transient drawing");
            Shot(fx, "18-reduced-preview");
            Deliver(guide, next, "reduced-b", () => fx.Click(last));
            Need(Text() == "点击已发出" && !AnimatedDrawing(), "reduced motion retains static receipt");
            Shot(fx, "19-reduced-sent");
        }
    }

    static void RunOcclusionAndSwitch()
    {
        using (var a = new Fixture(framed: true))
        using (var b = new Fixture(true, 162, 112))
        using (var stopA = new CancellationTokenSource())
        using (var stopB = new CancellationTokenSource())
        using (var guideA = Open(a, stopA))
        using (var guideB = Open(b, stopB))
        {
            a.Activate();
            var oldFrame = a.Observe();
            var otherFrame = b.Observe();
            var p = new Point(120, 105);
            var old = Preview(guideA, oldFrame, a.Action(oldFrame, "click", p), "foreground-a");
            Until(() => Surfaces(corners: true).Length == 1, "foreground has its own corner");
            Need(!guideB.ShowAsync(otherFrame, b.Action(otherFrame, "click", p)).Result, "background window gets no overlay");
            using (var removal = new NativeRemoval(Surfaces().Concat(Surfaces(corners: true)).Select(s => s.Handle).ToArray()))
            {
                b.Activate();
                removal.Check(guideA, "foreground-switch");
            }
            var fresh = Preview(guideB, otherFrame, b.Action(otherFrame, "click", p), "foreground-b");
            Need(!guideA.ShowDeliveryFeedback(old) && !guideB.ShowReadBackFeedback(old), "overlay state cannot cross windows");
            Need(guideB.HasVisibleLayers && GetFocus() == b.Edit && Surfaces().Length == 1 &&
                Surfaces(corners: true).Length == 0, "sole active overlay and no fabricated border on a popup");

            var at = b.At(p);
            var cover = CreateWindowExW(0x080800A0, "STATIC", "Fixture occlusion", unchecked((int)0x80000000),
                (int)at.X - 10, (int)at.Y - 10, 35, 35, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Need(cover != IntPtr.Zero, "create nonactivating cover");
            try
            {
                Need(SetLayeredWindowAttributes(cover, 0, 208, 2) &&
                    SetWindowPos(cover, new IntPtr(-1), 0, 0, 0, 0, 0x53), "show nonactivating cover");
                Until(() => !guideB.HasVisibleLayers, "foreign top-level occlusion clears overlay");
                Need(GetActiveWindow() == b.Handle && !guideB.ShowDeliveryFeedback(fresh), "occluded delivery is suppressed");
            }
            finally { DestroyWindow(cover); }
        }
    }

    static void RunEditValidation()
    {
        using (var fx = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fx, stop, true))
        {
            fx.Activate();
            var frame = fx.Observe();
            var edit = fx.EditItem();
            var node = AutomationElement.FromHandle(fx.Edit);
            edit.hwnd = IntPtr.Zero;
            edit.node = node;
            edit.rid = string.Join(".", node.GetRuntimeId());
            edit.bounds = node.Current.BoundingRectangle;
            frame.View.items.Add(edit);
            var task = guide.ShowAsync(frame, edit);
            Until(() => task.IsCompleted, "UIA edit bounds probe");
            Need(task.Result && Text() == "准备填写", "verified UIA edit preview");
            Need(SendMessageW(fx.Edit, 0xCF, new IntPtr(1), IntPtr.Zero) != IntPtr.Zero, "fixture edit is read-only");
            Deliver(guide, task, "rejected-fill", () => SendMessageW(fx.Edit, 0x102, new IntPtr('X'), IntPtr.Zero));
            Need(GetText(fx.Edit).Length == 0 && Text() == "填写已发出", "rejected input cannot imply a verified result");
            Need(SetWindowPos(fx.Edit, IntPtr.Zero, 67, 213, 0, 0, 0x15), "move the actual native edit");
            Until(() => !guide.HasVisibleLayers, "UIA bounding change clears edit cue");
            Need(!guide.ShowReadBackFeedback(task), "stale edit readback cannot revive it");
        }
    }

    static void RunWindowCorner()
    {
        using (var fx = new Fixture(true, framed: true))
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fx, stop, true))
        {
            fx.Activate();
            var frame = fx.Observe();
            var start = new Point(127, 103);
            var step = Preview(guide, frame, fx.Action(frame, "click", start), "window-corner");
            var clock = Stopwatch.StartNew();
            Until(() => Surfaces(corners: true).Length == 1, "verified native framed window has an optional corner");
            Record("window-corner", "visible-after-primary-ms", clock.Elapsed.TotalMilliseconds);
            var corner = Surfaces(corners: true).Single();
            Rect box = Bounds(corner.Handle);
            var hit = WindowFromPoint(new Pixel(Center(box)));
            Rect intersection = Rect.Intersect(fx.Box, box);
            Need(fx.Artboard.Contains(box) && (intersection.IsEmpty || intersection.Width == 0 || intersection.Height == 0) &&
                GetFocus() == fx.Edit && hit == fx.Handle,
                $"corner is click-through and outside the client (frame {fx.Artboard}, client {fx.Box}, corner {box}, " +
                $"hit target {hit == fx.Handle}, edit focused {GetFocus() == fx.Edit})");
            Shot(fx, "20-window-corner");
            Need(guide.ShowDeliveryFeedback(step) && Surfaces(corners: true).Single() == corner,
                "receipt reuses the window corner");
            Shot(fx, "21-corner-click");
            CheckSteady("corner-settled", Surfaces().Single(), corner);

            var cover = CreateWindowExW(0x080800A0, "STATIC", "Window corner occlusion", unchecked((int)0x80000000),
                (int)box.Left, (int)box.Top, (int)box.Width, (int)box.Height, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Need(cover != IntPtr.Zero, "create detached corner cover");
            try
            {
                Need(SetLayeredWindowAttributes(cover, 0, 208, 2) &&
                    SetWindowPos(cover, new IntPtr(-1), 0, 0, 0, 0, 0x53), "show corner-only cover");
                Until(() => Surfaces(corners: true).Length == 0, "covered decorative corner is removed independently");
                Need(guide.HasVisibleLayers && Surfaces().Length == 1 && GetFocus() == fx.Edit,
                    "corner-only occlusion does not discard or refocus the target");
                Shot(fx, "22-corner-occluded");
            }
            finally { DestroyWindow(cover); }
            var next = new Point(394, 135);
            Preview(guide, frame, fx.Action(frame, "click", next), "window-corner-next");
            Until(() => Surfaces(corners: true).Length == 1, "next authorized action can show the frame again");
            using (var removal = new NativeRemoval(Surfaces().Concat(Surfaces(corners: true)).Select(s => s.Handle).ToArray()))
            {
                stop.Cancel();
                removal.Check(guide, "window-corner-cancel");
            }
            Shot(fx, "23-corner-cancelled");
        }
    }

    static void CheckSteady(string name, params HwndSource[] sources)
    {
        using (var process = Process.GetCurrentProcess())
        {
            int positions = 0;
            HwndSourceHook count = (IntPtr h, int m, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (m == 0x47) positions++;
                return IntPtr.Zero;
            };
            foreach (var source in sources)
                source.AddHook(count);
            var cpu = process.TotalProcessorTime;
            var duration = Stopwatch.StartNew();
            try
            {
                Pump(980);
                Record(name, "steady-cpu-ms", (process.TotalProcessorTime - cpu).TotalMilliseconds);
                Record(name, "wall-ms", duration.Elapsed.TotalMilliseconds);
                Need(positions == 0 && !AnimatedDrawing(), name + " stays static without moving its HWNDs");
                Record(name, "window-position-events", positions);
            }
            finally
            {
                foreach (var source in sources)
                    source.RemoveHook(count);
            }
        }
    }

    static void CheckGeometry()
    {
        var contrast = new DrawingGroup();
        using (var dc = contrast.Open())
        {
            GuideMotion.DrawCursor(dc, false, true);
            GuideMotion.DrawWindowCorner(dc, new Size(30, 2), true, true, true);
        }
        var contrastPalette = Flatten(contrast).OfType<GeometryDrawing>()
            .SelectMany(d => new[] { d.Brush, d.Pen?.Brush }).OfType<SolidColorBrush>().Select(b => b.Color).ToArray();
        Need(contrastPalette.Contains(SystemColors.WindowColor) && contrastPalette.Contains(SystemColors.WindowTextColor) &&
            contrastPalette.All(c => c == SystemColors.WindowColor || c == SystemColors.WindowTextColor),
            "high-contrast cursor and corner use system colors");
        foreach (double scale in new[] { 1.0, 1.5, 2.0 })
        {
            var monitor = new Rect(-900, -540, 900, 540);
            var from = new Point(-535, -326);
            var to = new Point(-285, -172);
            var bend = GuideMotion.Bend(from, to, monitor, scale);
            var envelope = GuideMotion.FlightExtent(from, to, bend, scale);
            Need(GuideMotion.Flight(from, to, bend, 0) == from && GuideMotion.Flight(from, to, bend, 1) == to,
                "physical trajectory exact endpoints");
            for (int i = 0; i <= 20; i++)
            {
                var point = GuideMotion.Flight(from, to, bend, GuideMotion.Ease(i / 20.0));
                Need(monitor.Contains(point) && envelope.Contains(point), "negative-coordinate flight stays in monitor and surface");
            }
        }
    }

    static void RunDispatchTiming()
    {
        using (var fx = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fx, stop, true))
        {
            fx.Activate();
            var frame = fx.Observe();
            var at = new Point(127, 103);
            fx.Click(at);
            for (int block = 0; block < 8; block++)
            {
                bool overlay = block % 2 != 0;
                if (overlay)
                    Preview(guide, frame, fx.Action(frame, "click", at), "timing-warm-preview");
                else
                    guide.Clear();
                for (int i = 0; i < 8; i++)
                {
                    int before = fx.Clicks;
                    var clock = Stopwatch.StartNew();
                    fx.Click(at);
                    double elapsed = clock.Elapsed.TotalMilliseconds;
                    Need(fx.Clicks == before + 1, "timed click was received exactly once");
                    Record("dispatch-sample", overlay ? "static-layer" : "bare-window", elapsed);
                }
            }
        }
    }

    static GuideOverlay Open(Fixture fx, CancellationTokenSource stop, bool reduced = false) =>
        new GuideOverlay(fx.Target, stop.Token, reduced, GetActiveWindow) { OperationPreview = true };

    static Task<bool> Preview(GuideOverlay guide, Frame frame, PointAction op, string step)
    {
        var clock = Stopwatch.StartNew();
        var preview = guide.ShowAsync(frame, op);
        Need(preview.Status == TaskStatus.RanToCompletion && preview.Result, "preview " + step);
        Record(step, "preview-call-ms", clock.Elapsed.TotalMilliseconds);
        return preview;
    }

    static void Deliver(GuideOverlay guide, Task<bool> preview, string name, Action input)
    {
        var clock = Stopwatch.StartNew();
        input();
        Record(name, "native-dispatch-ms", clock.Elapsed.TotalMilliseconds);
        clock.Restart();
        Need(guide.ShowDeliveryFeedback(preview), "receipt " + name);
        Record(name, "receipt-call-ms", clock.Elapsed.TotalMilliseconds);
    }

    static void Shot(Fixture fixture, string name)
    {
        var scene = new DrawingGroup();
        using (var dc = scene.Open())
        {
            Rect artboard = fixture.Artboard;
            if (artboard != fixture.Box)
            {
                dc.DrawRectangle(GuideMotion.Deep, null, new Rect(artboard.Size));
                dc.DrawText(new FormattedText("窗口定位", CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 16, GuideMotion.Paper, 1),
                    new Point(24, (fixture.Box.Top - artboard.Top - 18) / 2));
            }
            dc.PushTransform(new MatrixTransform(fixture.Scale, 0, 0, fixture.Scale,
                fixture.Box.X - artboard.X, fixture.Box.Y - artboard.Y));
            dc.DrawDrawing(fixture.Art.Drawing);
            dc.Pop();
            foreach (var source in Surfaces().Concat(Surfaces(corners: true)))
            {
                var visible = Bounds(source.Handle);
                double scale = GetDpiForWindow(source.Handle) / 96.0;
                dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, visible.X - artboard.X, visible.Y - artboard.Y));
                dc.DrawDrawing(((DrawingVisual)source.RootVisual).Drawing);
                dc.Pop();
            }
        }
        scene.Freeze();
        Frames.Add((name, scene, (int)fixture.Artboard.Width, (int)fixture.Artboard.Height));
        Record(name, "captured");
    }

    static void WriteEvidence()
    {
        var output = AppDomain.CurrentDomain.BaseDirectory;
        var frames = Path.Combine(output, "frames");
        Directory.CreateDirectory(frames);
        foreach (var shot in Frames)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) dc.DrawDrawing(shot.scene);
            var bitmap = new RenderTargetBitmap(shot.width, shot.height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(frames, shot.name + ".png"))) png.Save(stream);
        }
        File.WriteAllLines(Path.Combine(output, "motion-timing.csv"),
            new[] { "step,event,elapsed_ms,event_duration_ms" }.Concat(Events), Encoding.UTF8);
    }

    static void Record(string step, string e, double? duration = null) =>
        Events.Add(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:F3},{3:F3}", step, e, Clock.Elapsed.TotalMilliseconds, duration));

    static void Need(bool value, string check)
    {
        if (!value) throw new InvalidOperationException(check);
    }

    static void Until(Func<bool> check, string label)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!check() && stopwatch.ElapsedMilliseconds < 1000) Pump(12);
        Need(check(), label);
    }

    static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, __) => frame.Continue = false;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
    }

    // Sample the actual HWNDs independently of Dispatcher pumping and its test timer.
    sealed class NativeRemoval : IDisposable
    {
        readonly Thread observer;
        readonly IntPtr[] windows;
        readonly Stopwatch clock = Stopwatch.StartNew();
        long hiddenAt = -1;
        int stopping;

        public NativeRemoval(IntPtr[] windows)
        {
            Need(windows.Length != 0, "measure at least one native overlay");
            this.windows = windows;
            observer = new Thread(() =>
            {
                while (Volatile.Read(ref stopping) == 0)
                {
                    if (windows.All(h => !Native.IsWindowVisible(h)))
                    {
                        Interlocked.Exchange(ref hiddenAt, clock.ElapsedTicks);
                        return;
                    }
                    Thread.Sleep(1);
                }
            }) { IsBackground = true };
            observer.Start();
        }

        public void Check(GuideOverlay guide, string step)
        {
            Until(() => !guide.HasVisibleLayers && Interlocked.Read(ref hiddenAt) >= 0,
                step + " removes the native layer and the logical presentation");
            Record(step, "native-hidden-ms", Interlocked.Read(ref hiddenAt) * 1000.0 / Stopwatch.Frequency);
            Record(step, "dispatcher-observed-removed-ms", clock.Elapsed.TotalMilliseconds);
            Need(windows.All(h => !IsWindow(h)), step + " destroys the retired HWNDs");
        }

        public void Dispose()
        {
            Volatile.Write(ref stopping, 1);
            observer.Join();
        }
    }

    static HwndSource[] Surfaces(bool corners = false)
    {
        var result = new List<HwndSource>();
        EnumThreadWindows(GetCurrentThreadId(), (h, _) =>
        {
            var source = HwndSource.FromHwnd(h);
            if (source?.RootVisual is DrawingVisual && GetText(h) == (corners ? "桌面引导窗口角" : "桌面引导") && Native.IsWindowVisible(h))
                result.Add(source);
            return true;
        }, IntPtr.Zero);
        return result.ToArray();
    }

    static IEnumerable<Drawing> OrderedDrawings() => Surfaces().SelectMany(s => Flatten(((DrawingVisual)s.RootVisual).Drawing));
    static IEnumerable<Drawing> Flatten(Drawing drawing)
    {
        yield return drawing;
        if (drawing is DrawingGroup group)
            foreach (var child in group.Children.SelectMany(Flatten)) yield return child;
    }
    static string Text() => string.Concat(OrderedDrawings().OfType<GlyphRunDrawing>().Select(g => new string(g.GlyphRun.Characters.ToArray())));
    static bool AnimatedDrawing() => OrderedDrawings().OfType<DrawingGroup>().Any(g => g.Opacity > 0 && g.Opacity < 1);
    static bool TipAt(Point p) => OrderedDrawings().OfType<DrawingGroup>().Any(g => g.Transform is MatrixTransform t &&
        t.Matrix.OffsetX == p.X && t.Matrix.OffsetY == p.Y && g.Children.OfType<GeometryDrawing>().Any(d =>
            d.Brush != null && d.Geometry is StreamGeometry && d.Geometry.Bounds.Width == 22));
    static Point Center(Rect box) => new Point(Math.Floor(box.X + box.Width / 2), Math.Floor(box.Y + box.Height / 2));
    static Rect Bounds(IntPtr h)
    {
        Need(GetWindowRect(h, out Box box), "native bounds");
        return box.Rect;
    }
    static string GetText(IntPtr h)
    {
        var text = new StringBuilder(256);
        GetWindowTextW(h, text, text.Capacity);
        return text.ToString();
    }

    sealed class Fixture : IDisposable
    {
        readonly HwndSource host;
        readonly bool dark;
        public readonly DrawingVisual Art = new DrawingVisual();
        public readonly Target Target;
        public readonly Rect Box;
        public readonly Rect Artboard;
        public readonly IntPtr Edit;
        public readonly double Scale;
        public int Clicks, WheelDelta, DragMoves;
        public Point LastRelease;
        public IntPtr Handle => host.Handle;

        public Fixture(bool dark = false, int x = 55, int y = 52, bool framed = false)
        {
            this.dark = dark;
            host = new HwndSource(new HwndSourceParameters("Guide motion native fixture")
            {
                PositionX = x, PositionY = y, Width = 720, Height = 425,
                WindowStyle = framed ? 0x10CF0000 : unchecked((int)0x90000000)
            });
            host.RootVisual = Art;
            host.AddHook(Message);
            var info = new WindowInfo { Size = Marshal.SizeOf(typeof(WindowInfo)) };
            Need(GetWindowInfo(Handle, ref info), "native fixture client");
            Box = info.Client.Rect;
            Need(DwmGetWindowAttribute(Handle, 9, out Box frame, 16) == 0, "fixture visible frame");
            Artboard = frame.Rect;
            Scale = GetDpiForWindow(Handle) / 96.0;
            Edit = CreateWindowExW(0, "EDIT", "", 0x50010080, 54, 207, 212, 31, Handle,
                new IntPtr(11), IntPtr.Zero, IntPtr.Zero);
            Need(Edit != IntPtr.Zero, "native edit child");
            var id = Process.GetCurrentProcess().Id;
            Target = new Target { H = Handle, Pid = id, Start = Native.Start(id) };
            Draw();
        }

        public void Activate()
        {
            SetActiveWindow(Handle);
            SetFocus(Edit);
            Need(GetActiveWindow() == Handle && GetFocus() == Edit, "activate and focus isolated edit");
        }

        public Frame Observe()
        {
            Need(DwmGetWindowAttribute(Handle, 9, out Box outer, 16) == 0, "fixture DWM frame");
            int w = (int)outer.Rect.Width, h = (int)outer.Rect.Height;
            var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, new byte[w * h * 4], w * 4);
            bitmap.Freeze();
            return new Frame { Bounds = outer.Rect, PointGrant = true, View = new View { target = Target, image = bitmap } };
        }

        public Point At(Point p) => p + (Vector)Box.TopLeft;

        public PointAction Action(Frame frame, string op, Point p) =>
            new PointAction { op = op, x = (int)(At(p).X - frame.Bounds.Left), y = (int)(At(p).Y - frame.Bounds.Top) };

        public Item EditItem() => new Item { hwnd = Edit, bounds = Bounds(Edit), op = "set", kind = "Edit", name = TestValue };

        public void Click(Point point, bool twice = false)
        {
            SendMessageW(Handle, 0x201, new IntPtr(1), Pack(point));
            SendMessageW(Handle, 0x202, IntPtr.Zero, Pack(point));
            if (twice)
            {
                SendMessageW(Handle, 0x203, new IntPtr(1), Pack(point));
                SendMessageW(Handle, 0x202, IntPtr.Zero, Pack(point));
            }
        }

        public void Wheel() => SendMessageW(Handle, 0x20A, new IntPtr(-120 << 16), Pack(At(new Point(572, 190))));

        public void Drag(Point start, Point end)
        {
            SendMessageW(Handle, 0x201, new IntPtr(1), Pack(start));
            SendMessageW(Handle, 0x200, new IntPtr(1), Pack(start + (end - start) * 0.5));
            SendMessageW(Handle, 0x202, IntPtr.Zero, Pack(end));
        }

        public void Fill()
        {
            Need(SendMessageText(Edit, 0xC, IntPtr.Zero, TestValue) != IntPtr.Zero, "WM_SETTEXT received by fixture");
            Draw();
        }

        static IntPtr Pack(Point p) => new IntPtr(((int)p.Y << 16) | ((int)p.X & 0xFFFF));

        IntPtr Message(IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled)
        {
            if (m == 0x202)
            {
                LastRelease = new Point((short)(long)l, (short)((long)l >> 16));
                Clicks++;
            }
            else if (m == 0x200 && w == new IntPtr(1)) DragMoves++;
            else if (m == 0x20A) WheelDelta += (short)((long)w >> 16);
            else if (m != 0x201 && m != 0x203) return IntPtr.Zero;
            handled = true;
            Draw();
            return IntPtr.Zero;
        }

        void Draw()
        {
            var canvas = dark ? Brush("#12181C") : Brush("#EAF0EB");
            var panel = dark ? Brush("#1E2629") : Brush("#F7F9F5");
            var ink = dark ? Brush("#F7F9F5") : Brush("#12181C");
            var mute = dark ? Brush("#CFDBD9") : Brush("#455B55");
            var accent = dark ? Brush("#60F3CA") : Brush("#18695B");
            var onAccent = dark ? Brush("#071B18") : Brushes.White;
            using (var dc = Art.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(1 / Scale, 1 / Scale));
                dc.DrawRectangle(canvas, null, new Rect(0, 0, Box.Width, Box.Height));
                dc.DrawRectangle(panel, null, new Rect(28, 24, Math.Min(660, Box.Width - 55), Math.Min(375, Box.Height - 34)));
                TextAt("任务记录", 53, 45, 23, ink);
                TextAt("操作", 53, 79, 13, mute);
                Pill(new Rect(53, 96, 147, 31), accent);
                TextAt("打开任务", 81, 102, 15, onAccent);
                Pill(new Rect(332, 119, 124, 32), accent);
                TextAt("查看详情", 351, 125, 15, onAccent);
                TextAt("备注", 54, 184, 15, ink);
                Pill(new Rect(53, 205, 214, 35), canvas);
                TextAt(GetText(Edit).Length > 0 ? "备注已更新" : "填写备注", 66, 215, 13, mute);
                TextAt("最近记录", 497, 90, 15, ink);
                for (int i = 0; i < 5; i++)
                    Pill(new Rect(497, 123 + i * 27, 116 - i * 9, 10), i == 2 ? accent : canvas);
                TextAt("移动草稿", 54, 275, 15, ink);
                Pill(new Rect(78, 308, 100, 31), canvas);
                Pill(new Rect(418, 312, 99, 31), canvas);
                TextAt("草稿", 93, 315, 14, mute);
                TextAt("归档", 456, 320, 14, mute);
                if (Box.Height >= 395)
                    TextAt("已接收 " + Clicks + " 次操作", 54, 370, 13, mute);
                dc.Pop();

                void Pill(Rect r, Brush b) => dc.DrawGeometry(b, null, GuideMotion.CutPlate(r, 4));
                void TextAt(string value, double x, double y, double size, Brush b) =>
                    dc.DrawText(new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        new Typeface("Segoe UI"), size, b, 1), new Point(x, y));
            }
        }

        static Brush Brush(string value) => (Brush)new BrushConverter().ConvertFromString(value);
        public void Dispose() => host.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;
        public Rect Rect => new Rect(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Pixel
    {
        public int X, Y;
        public Pixel(Point p) { X = (int)p.X; Y = (int)p.Y; }
    }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowInfo
    {
        public int Size;
        public Box Window, Client;
        public int Style, ExStyle, Status, BorderX, BorderY;
        public ushort Type, Version;
    }

    delegate bool Visit(IntPtr hwnd, IntPtr data);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32")] static extern bool EnumThreadWindows(uint thread, Visit visitor, IntPtr data);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformationW(IntPtr desktop, int kind, StringBuilder value, int size, out int length);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")] static extern bool DesktopFlag(IntPtr desktop, int kind, out int value, int size, out int length);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr arg);
    [DllImport("user32")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, int flags);
    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32")] static extern IntPtr GetActiveWindow();
    [DllImport("user32")] static extern IntPtr SetActiveWindow(IntPtr hwnd);
    [DllImport("user32")] static extern IntPtr GetFocus();
    [DllImport("user32")] static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(Pixel point);
    [DllImport("user32")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out Box box);
    [DllImport("user32")] static extern bool GetWindowInfo(IntPtr hwnd, ref WindowInfo info);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int size);
    [DllImport("user32")] static extern IntPtr SendMessageW(IntPtr target, int msg, IntPtr w, IntPtr l);
    [DllImport("user32", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageText(IntPtr target, int msg, IntPtr w, string text);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out Box box, int size);
}
