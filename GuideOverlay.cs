using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

// Each instance belongs to one user-initiated guide and its UI dispatcher.
sealed class GuideOverlay : IDisposable
{
    const int CheckInterval = 45, AnimationInterval = 16, MoveMs = 170, LocateMs = 150, ClickMs = 190;
    const int ProbeInterval = 150, ProbeDeadline = 450;
    const int MaxMarks = 48, MaxStrokePoints = 512, MaxNoteLength = 36;
    const int ExTransparent = 0x20, ExToolWindow = 0x80, ExLayered = 0x80000, ExNoActivate = 0x08000000;
    const int ExTopmost = 8, ExStyle = -20;
    const uint ShowWithoutActivation = 0x0250;
    const uint PreviousWindow = 3;
    static readonly IntPtr PerMonitorV2 = new IntPtr(-4);
    static readonly CultureInfo LabelLanguage = CultureInfo.GetCultureInfo("zh-CN");
    static readonly FontFamily LabelFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    static readonly Typeface LabelFont = new Typeface(LabelFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    static readonly Typeface NoteFont = new Typeface(LabelFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly SolidColorBrush Ink = Paint(0x10, 0x18, 0x2C);
    static readonly SolidColorBrush Signal = Paint(0x00, 0x66, 0xCC);
    static readonly SolidColorBrush Rim = Paint(0x9E, 0xEA, 0xFF);
    static readonly CaptionPalette[] CaptionPalettes =
    {
        new CaptionPalette(Paint(0x10, 0x1A, 0x31, 0xF2), Paint(0xF5, 0xF5, 0xF7), Paint(0x80, 0xAF, 0xFF, 0x90)),
        new CaptionPalette(Paint(0xF6, 0xF7, 0xFA), Paint(0x1D, 0x1D, 0x1F), Paint(0xDD, 0xE1, 0xE8)),
        new CaptionPalette(Brushes.Black, Paint(0xFF, 0xDE, 0x57), Paint(0xFF, 0xDE, 0x57)),
        new CaptionPalette(Paint(0x10, 0x27, 0x45), Brushes.White, Paint(0x60, 0x8D, 0xCA))
    };

    readonly Target target;
    readonly CancellationToken authorization;
    readonly bool reduceMotion;
    readonly Dispatcher dispatcher;
    readonly DispatcherTimer timer;
    readonly CancellationTokenRegistration cancellation;
    readonly Func<IntPtr> foreground;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly List<Mark> ink = new List<Mark>();
    readonly EnumChildFilter childFilter;
    List<Screen> screens;
    Placement placement;
    SafeWaitHandle process;
    Aim aim, sampledAim;
    Aim cornerAttempt;
    Surface windowCorner;
    bool cornerLeft, cornerTop, cornerQueued;
    Task<bool> sample;
    long sampleDeadline;
    int captionTone;
    bool disposed, displayChanged, foreignChild, renderedHighContrast;
    Color renderedWindow, renderedWindowText;
    List<Surface> visible = new List<Surface>();
    static readonly TimeSpan WatchCadence = TimeSpan.FromMilliseconds(CheckInterval);
    static readonly TimeSpan DrawCadence = TimeSpan.FromMilliseconds(AnimationInterval);

    internal bool HasVisibleLayers => visible.Count != 0;

    // Captured for each request when it starts. The preview does not dispatch input.
    internal bool OperationPreview { get; set; }

    bool MotionEnabled => !reduceMotion && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    bool SystemColorsChanged => renderedHighContrast != SystemParameters.HighContrast ||
        (renderedHighContrast && (renderedWindow != SystemColors.WindowColor || renderedWindowText != SystemColors.WindowTextColor));

    internal int CaptionTone
    {
        get => captionTone;
        set
        {
            dispatcher.VerifyAccess();
            int tone = value >= 0 && value < CaptionPalettes.Length ? value : 0;
            if (tone == captionTone)
                return;
            captionTone = tone;
            if (visible.Count != 0)
                Render();
        }
    }

    public GuideOverlay(Target target, CancellationToken authorization, bool reduceMotion = false)
        : this(target, authorization, reduceMotion, Native.GetForegroundWindow) { }

    // An inactive test desktop has an active window per queue, but no system foreground window.
    internal GuideOverlay(Target target, CancellationToken authorization, bool reduceMotion, Func<IntPtr> foreground)
    {
        if (target == null)
            throw new ArgumentNullException(nameof(target));
        if (!authorization.CanBeCanceled)
            throw new ArgumentException("引导需要可撤销的授权。", nameof(authorization));
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("引导必须在 WPF 界面线程上创建。");
        this.target = new Target { H = target.H, Pid = target.Pid, Start = target.Start };
        this.authorization = authorization;
        this.reduceMotion = reduceMotion;
        this.foreground = foreground;
        dispatcher = Dispatcher.CurrentDispatcher;
        timer = new DispatcherTimer(DispatcherPriority.Render, dispatcher) { Interval = WatchCadence };
        timer.Tick += OnTick;
        childFilter = CheckChild;
        dispatcher.ShutdownStarted += OnShutdown;
        cancellation = authorization.Register(() =>
        {
            if (dispatcher.CheckAccess())
                Clear();
            else if (!dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(Clear));
        });
    }

    public bool TryGetClientSize(out Size size)
    {
        dispatcher.VerifyAccess();
        size = Size.Empty;
        if (placement != null && StillPlaced())
        {
            size = placement.Client.Size;
            return true;
        }
        if (!TryPlacement(out Placement live))
        {
            Clear();
            return false;
        }
        using (var identity = OpenTargetProcess())
            if (identity == null)
                return false;
        size = live.Client.Size;
        return true;
    }

    // The caller supplies the current observation from this grant. Only its geometry is displayed.
    public Task<bool> ShowAsync(Frame frame, Item item, bool locationOnly = false)
    {
        dispatcher.VerifyAccess();
        if (!Matches(frame) || item == null || !frame.View.items.Contains(item) || !Usable(item.bounds) ||
            (item.hwnd == IntPtr.Zero && item.node == null) || !Prepare())
            return RejectAim();
        if (Usable(frame.Bounds) && frame.Bounds != placement.Frame)
        {
            Clear();
            return Task.FromResult(false);
        }
        var area = Rect.Intersect(item.bounds, placement.Client);
        if (!Usable(area))
            return RejectAim();
        var point = new Point(Math.Floor(area.Left + area.Width / 2), Math.Floor(area.Top + area.Height / 2));
        var receiver = Receiver(point);
        var itemBox = item.bounds;
        IntPtr itemWindow = item.hwnd;
        if (receiver == IntPtr.Zero || (itemWindow != IntPtr.Zero &&
            (!IsChildOrSelf(itemWindow, receiver) || !NativeItem(itemWindow, itemBox))))
            return RejectAim();
        bool preview = OperationPreview;
        var gesture = locationOnly ? GuideMotion.Gesture.Locate : GuideMotion.ForItem(item.op);
        var next = new Aim(Mark.Pointer(point, locationOnly ? "建议位置" : ItemCaption(item.op, preview), preview,
                gesture: gesture, control: itemBox),
            null, receiver, IntPtr.Zero, frame.View.created, preview && !locationOnly && item.op == "press" ? 1 : 0)
        {
            Receipt = preview && !locationOnly ? Delivered(item.op) : null,
            ItemWindow = itemWindow,
            ItemBounds = itemBox,
            Node = item.node,
            RuntimeId = item.rid
        };
        return StartAim(next);
    }

    public Task<bool> ShowAsync(Frame frame, PointAction action)
    {
        dispatcher.VerifyAccess();
        if (!Matches(frame) || action == null || !frame.PointGrant || frame.View.truncated || !Prepare())
            return RejectAim();
        if (frame.Bounds != placement.Frame)
        {
            Clear();
            return Task.FromResult(false);
        }
        bool preview = OperationPreview;
        int clicks = 0;
        string caption;
        switch (action.op)
        {
            case "click":
                caption = preview ? "准备点击" : "在此点击";
                clicks = 1;
                break;
            case "double":
                caption = preview ? "准备双击" : "在此双击";
                clicks = 2;
                break;
            case "scroll":
                if (action.delta == 0 || action.delta < -273 || action.delta > 273)
                    return RejectAim();
                caption = action.delta > 0 ? (preview ? "准备向上滚动" : "在此上滚") :
                    (preview ? "准备向下滚动" : "在此下滚");
                break;
            case "drag":
                caption = preview ? "准备从此拖动" : "拖动起点";
                break;
            default:
                return RejectAim();
        }
        if (!TryMapPoint(frame, action.x, action.y, out Point point))
            return RejectAim();
        var receiver = Receiver(point);
        if (receiver == IntPtr.Zero)
            return RejectAim();
        Point? dragEnd = null;
        IntPtr endReceiver = IntPtr.Zero;
        if (action.op == "drag")
        {
            if (!TryMapPoint(frame, action.endX, action.endY, out Point endPoint) || endPoint == point)
                return RejectAim();
            endReceiver = Receiver(endPoint);
            if (endReceiver == IntPtr.Zero)
                return RejectAim();
            dragEnd = endPoint;
        }
        var gesture = action.op == "drag" ? GuideMotion.Gesture.Drag :
            action.op == "scroll" ? (action.delta > 0 ? GuideMotion.Gesture.Up : GuideMotion.Gesture.Down) :
            clicks == 2 ? GuideMotion.Gesture.Double : GuideMotion.Gesture.Click;
        var start = Mark.Pointer(point, caption, preview, dragEnd, gesture);
        var end = dragEnd.HasValue
            ? new Mark(Kind.Endpoint, new[] { dragEnd.Value }, "拖动终点", preview, point, start, gesture)
            : null;
        var next = new Aim(start, end, receiver, endReceiver, frame.View.created, preview ? clicks : 0)
        {
            Receipt = preview ? Delivered(action.op) : null
        };
        if (preview && end != null)
        {
            var monitor = ScreenAt(point);
            if (monitor != null && Contains(monitor.Clip, end.Point) &&
                (end.Point - point).Length <= GuideMotion.MaxRoute * ScaleFor(monitor))
                next.Route = new Mark(Kind.Route, new[] { point, end.Point }, null, preview);
        }
        return StartAim(next);
    }

    static string Delivered(string action)
    {
        switch (action)
        {
            case "press": case "click": return "点击已发出";
            case "double": return "双击已发出";
            case "set": return "填写已发出";
            case "toggle": return "切换已发出";
            case "select": return "选择已发出";
            case "scroll": return "滚动已发出";
            case "range": return "调节已发出";
            case "drag": return "拖动已发出";
            case "expand": return "展开已发出";
            case "collapse": return "收起已发出";
            default: return "操作已发出";
        }
    }

    // Pass the task returned for this exact preview, after the caller has confirmed click dispatch.
    // A dispatch does not establish the target application's result.
    internal bool ShowClickFeedback(Task<bool> presentation)
    {
        dispatcher.VerifyAccess();
        var current = aim;
        return current != null && current.Clicks > 0 && ShowDeliveryFeedback(presentation);
    }

    internal bool ShowDeliveryFeedback(Task<bool> presentation)
    {
        dispatcher.VerifyAccess();
        var current = aim;
        if (current == null || current.Ready.Task != presentation || current.Receipt == null || current.ReceiptAt >= 0)
            return false;
        if (!StillPlaced())
            return false;
        if (!AimValid(current))
        {
            Clear();
            return false;
        }
        current.ReceiptAt = clock.ElapsedMilliseconds;
        current.Start.SetCaption(current.Receipt);
        if (current.Presented == null)
            return true;
        if (!RefreshAim(current, current.ReceiptAt, true, advance: false))
            return false;
        current.ReceiptAt = clock.ElapsedMilliseconds;
        return true;
    }

    // The caller reports a completed read-back for the same dispatched step.
    internal bool ShowReadBackFeedback(Task<bool> presentation)
    {
        dispatcher.VerifyAccess();
        var current = aim;
        if (current == null || current.Ready.Task != presentation || current.ReceiptAt < 0 || current.Start.ReadBack)
            return false;
        if (!StillPlaced())
            return false;
        if (!AimValid(current))
        {
            Clear();
            return false;
        }
        current.Start.ReadBack = true;
        current.Start.SetCaption(current.ReadBackCaption);
        return current.Presented == null || RefreshAim(current, clock.ElapsedMilliseconds, true, advance: false);
    }

    // Annotation coordinates are physical pixels from the top left of the current client area.
    public bool AddPointer(Point point) => Add(Kind.Pointer, new[] { point });
    public bool AddArrow(Point from, Point to) => Add(Kind.Arrow, new[] { from, to }, "指向此处");
    public bool AddBox(Rect box)
    {
        dispatcher.VerifyAccess();
        return Usable(box) && Add(Kind.Box, new[] { box.TopLeft, box.BottomRight });
    }

    public bool AddStroke(IReadOnlyList<Point> points)
    {
        dispatcher.VerifyAccess();
        if (points == null || points.Count < 2 || points.Count > MaxStrokePoints)
            return false;
        var copy = new Point[points.Count];
        for (int i = 0; i < copy.Length; i++)
            copy[i] = points[i];
        return Add(Kind.Stroke, copy);
    }

    // This text comes only from an explicit note entered by the user.
    public bool AddNote(Point point, string text)
    {
        dispatcher.VerifyAccess();
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxNoteLength ||
            text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ||
                c == '\u2028' || c == '\u2029'))
            return false;
        return Add(Kind.Note, new[] { point }, text.Trim());
    }

    public bool Undo()
    {
        dispatcher.VerifyAccess();
        if (ink.Count == 0 || !StillPlaced())
            return false;
        ink.RemoveAt(ink.Count - 1);
        if (ink.Count == 0 && aim == null)
        {
            Clear();
            return true;
        }
        return Render();
    }

    public void Clear()
    {
        dispatcher.VerifyAccess();
        timer.Stop();
        ForgetAim();
        ink.Clear();
        visible.Clear();
        RemoveWindowCorner();
        cornerAttempt = null;
        if (screens != null)
            foreach (var screen in screens)
                screen.Surface?.Dispose();
        screens = null;
        placement = null;
        process?.Dispose();
        process = null;
        displayChanged = false;
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (disposed)
            return;
        disposed = true;
        dispatcher.ShutdownStarted -= OnShutdown;
        cancellation.Dispose();
        Clear();
    }

    void OnShutdown(object sender, EventArgs e) => Dispose();

    bool Matches(Frame frame)
    {
        var source = frame?.View?.target;
        return source != null && source.H == target.H && source.Pid == target.Pid &&
            source.Start == target.Start && Fresh(frame.View.created);
    }

    static bool Fresh(DateTime time)
    {
        var age = DateTime.UtcNow - time;
        return age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(1);
    }

    internal static bool TryMapPoint(Frame frame, int x, int y, out Point point)
    {
        point = default(Point);
        var image = frame?.View?.image;
        if (image == null || !image.IsFrozen || !Usable(frame.Bounds) || x < 0 || y < 0 ||
            x >= image.PixelWidth || y >= image.PixelHeight)
            return false;
        int width, height;
        double scale = 1, scaleY = 1;
        if (GraphicsBridge.TryOriginal(image, out var paired))
        {
            width = paired.PixelWidth;
            height = paired.PixelHeight;
            if (width < image.PixelWidth || height < image.PixelHeight)
                return false;
            scale = image.PixelWidth / (double)width;
            scaleY = image.PixelHeight / (double)height;
        }
        else
        {
            BitmapSource source = image;
            if (image is TransformedBitmap scaled)
            {
                var transform = scaled.Transform as ScaleTransform;
                if (transform == null || transform.CenterX != 0 || transform.CenterY != 0 ||
                    !(transform.ScaleX > 0 && transform.ScaleX <= 1) || transform.ScaleX != transform.ScaleY)
                    return false;
                source = scaled.Source;
                scale = scaleY = transform.ScaleX;
            }
            if (source == null || source.Format != PixelFormats.Bgra32)
                return false;
            width = source.PixelWidth;
            height = source.PixelHeight;
        }
        // Use the same pixel-center rule as the frame action for a downscaled capture.
        if (width != frame.Bounds.Width || height != frame.Bounds.Height || Math.Abs(width * scale - image.PixelWidth) > 1 ||
            Math.Abs(height * scaleY - image.PixelHeight) > 1)
            return false;
        double px = Math.Floor((x + 0.5) / scale), py = Math.Floor((y + 0.5) / scaleY);
        if (px >= width || py >= height)
            return false;
        point = new Point(frame.Bounds.Left + px, frame.Bounds.Top + py);
        return true;
    }

    static string ItemCaption(string op, bool preview)
    {
        switch (op)
        {
            case "press":
                return preview ? "准备点击" : "在此点击";
            case "set":
                return preview ? "准备填写" : "在此输入";
            case "toggle":
                return preview ? "准备切换" : "在此切换";
            case "select":
                return preview ? "准备选择" : "在此选择";
            case "range":
                return preview ? "准备调节" : "在此调节";
            case "expand":
                return preview ? "准备展开" : "在此展开";
            case "collapse":
                return preview ? "准备收起" : "在此收起";
            case "scroll":
                return preview ? "准备滚动" : "在此滚动";
            default:
                return "查看此处";
        }
    }

    bool Add(Kind kind, Point[] points, string note = null)
    {
        dispatcher.VerifyAccess();
        if (ink.Count >= MaxMarks || !Prepare())
            return false;
        for (int i = 0; i < points.Length; i++)
        {
            Point p = points[i];
            bool boxEdge = kind == Kind.Box && i == 1;
            if (!Finite(p.X) || !Finite(p.Y) || p.X < 0 || p.Y < 0 ||
                p.X > placement.Client.Width || p.Y > placement.Client.Height ||
                (!boxEdge && (p.X == placement.Client.Width || p.Y == placement.Client.Height)))
                return RejectAddition();
            points[i] = new Point(placement.Client.X + p.X, placement.Client.Y + p.Y);
        }
        if ((kind != Kind.Box && (!OnScreen(points[0]) || !OnScreen(points[points.Length - 1]))) ||
            (kind == Kind.Arrow && (points[1] - points[0]).Length < 1) ||
            (kind == Kind.Stroke && points.All(p => p == points[0])))
            return RejectAddition();
        ink.Add(new Mark(kind, points, note));
        if (!Render())
            return false;
        timer.Start();
        return true;
    }

    bool RejectAddition()
    {
        if (aim == null && ink.Count == 0)
            Clear();
        return false;
    }

    Task<bool> RejectAim()
    {
        ForgetAim();
        if (ink.Count == 0)
            Clear();
        else
            Render();
        return Task.FromResult(false);
    }

    Task<bool> StartAim(Aim next)
    {
        Mark previous = aim?.Presented;
        ForgetAim();
        aim = next;
        next.From = next.Start.Point;
        if (previous != null && MotionEnabled && SameScreen(previous.Point, next.Start.Point))
        {
            if (!next.Start.Preview)
                next.From = previous.Point;
            else
            {
                var monitor = ScreenAt(next.Start.Point);
                double scale = ScaleFor(monitor);
                double distance = (next.Start.Point - previous.Point).Length;
                if (distance > 0 && distance <= GuideMotion.MaxFlight * scale)
                {
                    next.From = previous.Point;
                    next.MoveDuration = GuideMotion.FlightDuration(distance, scale);
                    var bend = GuideMotion.Bend(next.From, next.Start.Point, monitor.Clip, scale);
                    Point control = next.From + (next.Start.Point - next.From) * 0.5 + bend * 2;
                    if (Contains(monitor.Clip, control))
                        next.Bend = bend;
                }
            }
        }
        if (!AimValid(next))
            return RejectAim();
        var result = next.Ready.Task;
        timer.Start();
        if (next.ItemWindow != IntPtr.Zero || next.Node == null)
            PresentAim(next);
        else
        {
            if (sample == null || sample.IsCompleted)
                StartSample(next);
            next.NextSample = clock.ElapsedMilliseconds + ProbeDeadline;
            Render();
        }
        return result;
    }

    void PresentAim(Aim next)
    {
        next.Presented = Mark.Cursor(next.From, next.Start.Preview);
        next.Began = clock.ElapsedMilliseconds;
        next.NextSample = next.Began + ProbeInterval;
        if (next.ReceiptAt >= 0)
            next.ReceiptAt = next.Began;
        if (RefreshAim(next, next.Began, true))
        {
            // Visual time starts when the native surface is ready, independent of dispatch.
            long placedAt = clock.ElapsedMilliseconds;
            if (next.Travelling)
                next.Began = placedAt;
            else if (next.Start.Preview)
                next.LocatedAt = placedAt;
            if (next.ReceiptAt >= 0)
                next.ReceiptAt = placedAt;
            next.Ready.TrySetResult(true);
        }
    }

    void ForgetAim()
    {
        var previous = aim;
        aim = null;
        timer.Interval = WatchCadence;
        previous?.Ready.TrySetResult(false);
    }

    void StartSample(Aim next)
    {
        sampledAim = next;
        sampleDeadline = clock.ElapsedMilliseconds + ProbeDeadline;
        var element = next.Node;
        var bounds = next.ItemBounds;
        var runtimeId = next.RuntimeId;
        var selected = target;
        sample = Task.Run(() => CheckElement(element, bounds, runtimeId, selected));
    }

    static bool CheckElement(AutomationElement element, Rect bounds, string runtimeId, Target selected)
    {
        try
        {
            var request = new CacheRequest { TreeScope = TreeScope.Element };
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.IsOffscreenProperty);
            request.Add(AutomationElement.IsPasswordProperty);
            request.Add(AutomationElement.ProcessIdProperty);
            request.Add(AutomationElement.NativeWindowHandleProperty);
            request.Add(AutomationElement.RuntimeIdProperty);
            var current = element.GetUpdatedCache(request);
            var properties = current.Cached;
            var hwnd = new IntPtr(properties.NativeWindowHandle);
            var id = current.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) as int[];
            return id != null && string.Join(".", id) == runtimeId && !properties.IsOffscreen &&
                !properties.IsPassword && properties.ProcessId == selected.Pid && properties.BoundingRectangle == bounds &&
                (hwnd == IntPtr.Zero || Native.Owns(selected, hwnd));
        }
        catch (Exception e) when (e is ElementNotAvailableException || e is InvalidOperationException ||
            e is ArgumentException || e is COMException)
        {
            return false;
        }
    }

    void OnTick(object sender, EventArgs e)
    {
        if (!StillPlaced() || !CheckZ(visible, true, out _))
        {
            Clear();
            return;
        }
        var current = aim;
        if (current == null)
        {
            if (SystemColorsChanged)
                Render();
            return;
        }
        if (!AimValid(current))
        {
            Clear();
            return;
        }
        long now = clock.ElapsedMilliseconds;
        if (current.ItemWindow == IntPtr.Zero && current.Node != null)
        {
            if (sample != null && sample.IsCompleted)
            {
                bool valid = sample.Status == TaskStatus.RanToCompletion && sample.Result;
                if (sample.IsFaulted)
                    _ = sample.Exception;
                bool relevant = sampledAim == current;
                sample = null;
                sampledAim = null;
                if (relevant)
                {
                    if (!valid || now >= sampleDeadline)
                    {
                        Clear();
                        return;
                    }
                    if (current.Presented == null)
                        PresentAim(current);
                    current.NextSample = now + ProbeInterval;
                }
            }
            if ((sample != null && sampledAim == current && now >= sampleDeadline) ||
                (sample != null && sampledAim != current && current.Presented == null && now >= current.NextSample))
            {
                Clear();
                return;
            }
            if (sample == null && (current.Presented == null || now >= current.NextSample))
                StartSample(current);
        }
        if (aim == current && current.Presented != null)
            RefreshAim(current, now, SystemColorsChanged);
    }

    bool RefreshAim(Aim current, long now, bool redraw, bool advance = true)
    {
        bool animate = MotionEnabled;
        bool clicked = current.ReceiptAt >= 0;
        bool preview = current.Start.Preview;
        double elapsed = Math.Max(0, now - current.Began);
        bool travelling = animate && (advance
            ? current.LocatedAt < 0 && current.From != current.Start.Point && elapsed < current.MoveDuration
            : current.Travelling);
        Point position = clicked && current.End != null ? current.End.Point : current.Start.Point;
        if (travelling)
        {
            double progress = GuideMotion.Ease(elapsed / current.MoveDuration);
            position = advance ? GuideMotion.Flight(current.From, current.Start.Point, current.Bend, progress) :
                current.Presented.Point;
        }
        if (travelling && Receiver(position) == IntPtr.Zero)
        {
            Clear();
            return false;
        }
        if (current.Presented.Point != position || current.Presented.Clicked != clicked)
        {
            current.Presented = Mark.Cursor(position, preview);
            current.Presented.Clicked = clicked;
            redraw = true;
        }
        if (travelling != current.Travelling)
        {
            current.Travelling = travelling;
            redraw = true;
        }
        if (!travelling && current.LocatedAt < 0)
            current.LocatedAt = now;

        long cueTime = clicked ? current.ReceiptAt : current.LocatedAt;
        int duration = preview ? (clicked
            ? (current.Clicks == 2 ? GuideMotion.DoubleDeliveryMs : GuideMotion.DeliveryMs) : GuideMotion.LandingMs)
            : (clicked ? ClickMs : LocateMs);
        double phase = animate && cueTime >= 0 ? (double)Math.Max(0, now - cueTime) / duration : 1;
        double pulse = phase < 1 ? phase : -1;
        if (current.Start.Pulse != pulse)
        {
            current.Start.Pulse = pulse;
            redraw = true;
        }
        current.Start.Clicked = clicked;
        // A drag receipt marks the destination. The route remains visible even with motion disabled.
        if (current.End != null)
        {
            current.End.Clicked = clicked;
            current.End.Pulse = clicked ? pulse : -1;
        }
        if (current.Route != null)
        {
            current.Route.Clicked = clicked;
            current.Route.Pulse = clicked ? pulse : -1;
        }
        var cadence = travelling || pulse >= 0 ? DrawCadence : WatchCadence;
        if (timer.Interval != cadence)
            timer.Interval = cadence;
        return !redraw || Render();
    }

    bool AimValid(Aim current)
    {
        return Fresh(current.Created) && Receiver(current.Start.Point) == current.Receiver &&
            SameReceiverBox(current.Receiver, current.ReceiverBounds) &&
            (current.End == null || (Receiver(current.End.Point) == current.EndReceiver &&
                SameReceiverBox(current.EndReceiver, current.EndReceiverBounds))) &&
            (current.ItemWindow == IntPtr.Zero || NativeItem(current.ItemWindow, current.ItemBounds));
    }

    bool Prepare()
    {
        if (placement != null && StillPlaced())
            return true;
        if (!TryPlacement(out Placement live))
            return false;
        process = OpenTargetProcess();
        if (process == null)
            return false;
        screens = new List<Screen>();
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, rect, data) =>
        {
            var monitor = Marshal.PtrToStructure<Box>(rect).Rect;
            var clip = Rect.Intersect(live.VisibleClient, monitor);
            if (Usable(clip))
                screens.Add(new Screen(h, monitor, clip));
            return true;
        }, IntPtr.Zero) || screens.Count == 0 || screens.Count > 16)
        {
            Clear();
            return false;
        }
        placement = live;
        return StillPlaced();
    }

    SafeWaitHandle OpenTargetProcess()
    {
        var handle = OpenProcess(0x00101000, false, target.Pid);
        if (handle != null && !handle.IsInvalid &&
            GetProcessTimes(handle, out long created, out _, out _, out _) &&
            created == target.Start - DateTime.FromFileTimeUtc(0).Ticks && WaitForSingleObject(handle, 0) == 258)
            return handle;
        handle?.Dispose();
        return null;
    }

    bool StillPlaced()
    {
        if (placement != null && !displayChanged && TryPlacement(out Placement live) && placement.Same(live) &&
            screens.All(s => SameMonitor(s)) && visible.All(s => s.IsPlaced()))
            return true;
        Clear();
        return false;
    }

    static bool SameMonitor(Screen screen)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        return GetMonitorInfo(screen.Handle, ref info) && screen.Bounds == info.Monitor.Rect;
    }

    bool TryPlacement(out Placement live)
    {
        live = null;
        if (disposed || authorization.IsCancellationRequested || target.H == IntPtr.Zero || foreground() != target.H ||
            !AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), PerMonitorV2) ||
            (process != null && WaitForSingleObject(process, 0) != 258) ||
            Native.GetAncestor(target.H, 2) != target.H || !Native.IsWindowVisible(target.H) || Native.IsIconic(target.H))
            return false;
        uint thread = Native.GetWindowThreadProcessId(target.H, out int pid);
        var window = new WindowInfo { Size = Marshal.SizeOf(typeof(WindowInfo)) };
        var gui = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
        if (thread == 0 || pid != target.Pid || !GetGUIThreadInfo(thread, ref gui) || (gui.Flags & 0x1E) != 0 ||
            !GetWindowInfo(target.H, ref window) || (window.ExStyle & (ExLayered | ExTransparent)) != 0 ||
            GetWindowRgnBox(target.H, out _) != 0 || !GetWindowDisplayAffinity(target.H, out uint affinity) || affinity != 0 ||
            DwmGetWindowAttribute(target.H, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0 ||
            DwmGetWindowAttribute(target.H, 9, out Box frame, 16) != 0 ||
            GetDpiForWindow(target.H) == 0)
            return false;
        Rect client = Rect.Intersect(window.Client.Rect, frame.Rect);
        if (!Usable(client))
            return false;
        const int resizableCaption = 0x00C40000;
        bool framed = (window.Style & resizableCaption) == resizableCaption && !IsZoomed(target.H);
        live = new Placement(window.Client.Rect, client, frame.Rect, window.Window.Rect, GetDpiForWindow(target.H), thread,
            (window.ExStyle & ExTopmost) != 0, framed);
        return true;
    }

    bool NativeItem(IntPtr hwnd, Rect box) => Native.IsWindowVisible(hwnd) && Native.Owns(target, hwnd) &&
        GetWindowRect(hwnd, out Box live) && live.Rect == box;

    static bool IsChildOrSelf(IntPtr ancestor, IntPtr hwnd) => ancestor == hwnd || IsChild(ancestor, hwnd);

    IntPtr Receiver(Point point)
    {
        if (!Contains(placement.Client, point) || !OnScreen(point))
            return IntPtr.Zero;
        var hwnd = WindowFromPoint(new Pixel(point));
        return hwnd != IntPtr.Zero && Native.Owns(target, hwnd) ? hwnd : IntPtr.Zero;
    }

    bool OnScreen(Point point) => screens.Any(s => Contains(s.Clip, point));

    Screen ScreenAt(Point point) => screens.Find(s => Contains(s.Clip, point));

    bool SameScreen(Point a, Point b)
    {
        var screen = ScreenAt(a);
        return screen != null && Contains(screen.Clip, b);
    }

    double ScaleFor(Screen screen) => screen.Surface?.Scale ?? placement.Dpi / 96.0;

    static bool SameReceiverBox(IntPtr hwnd, Box baseline) => GetWindowRect(hwnd, out Box live) && live.Rect == baseline.Rect;

    bool Render()
    {
        if (!StillPlaced())
            return false;
        if (aim != null && aim.Presented != null && !AimValid(aim))
        {
            Clear();
            return false;
        }
        bool operationVisible = aim?.Presented != null && aim.Start.Preview;
        if (!operationVisible)
            RemoveWindowCorner();
        var marks = new List<Mark>(ink);
        if (aim != null && aim.Presented != null)
        {
            if (aim.Route != null)
                marks.Add(aim.Route);
            if (aim.End != null)
                marks.Add(aim.End);
            marks.Add(aim.Start);
            var landingScreen = ScreenAt(aim.Start.Point);
            if (aim.Travelling || !aim.Start.HasEditOutline(landingScreen.Clip, ScaleFor(landingScreen)))
                marks.Add(aim.Presented);
        }
        var layout = new List<Surface>();
        double pixels = 0;
        foreach (var screen in screens)
        {
            var surface = screen.Surface;
            if (surface == null && !Usable(Extent(marks, screen.Clip, 5)))
                continue;
            if (surface == null)
            {
                try
                {
                    surface = screen.Surface = new Surface(screen, () => displayChanged = true);
                }
                catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
                {
                    Clear();
                    return false;
                }
            }
            var extent = Extent(marks, screen.Clip, surface.Scale);
            var operation = operationVisible ? aim : null;
            if (operation?.Receipt != null && surface.NeedsStageBounds(operation))
                extent.Union(operation.StageBounds(screen.Clip, surface.Scale));
            if (operation != null && operation.From != operation.Start.Point && Contains(screen.Clip, operation.Start.Point))
            {
                var path = GuideMotion.FlightExtent(operation.From, operation.Start.Point, operation.Bend, surface.Scale);
                extent.Union(Rect.Intersect(path, screen.Clip));
            }
            if (!Usable(extent))
            {
                surface.Hide();
                continue;
            }
            surface.Plan(Rect.Intersect(screen.Clip, RoundOut(extent)), operation);
            pixels += surface.Next.Width * surface.Next.Height;
            layout.Add(surface);
        }
        if (pixels > 16000000 || !CheckZ(layout, false, out IntPtr above))
        {
            Clear();
            return false;
        }
        var palette = CaptionPalettes[captionTone];
        bool changeColors = SystemColorsChanged;
        renderedHighContrast = SystemParameters.HighContrast;
        if (renderedHighContrast)
        {
            renderedWindow = SystemColors.WindowColor;
            renderedWindowText = SystemColors.WindowTextColor;
        }
        foreach (var surface in layout)
        {
            surface.Draw(marks, palette, renderedHighContrast);
            if (!surface.Place(above, placement.Topmost))
            {
                Clear();
                return false;
            }
        }
        visible = layout;
        if ((layout.Count == 0 && marks.Count > 0) || !StillPlaced() || !CheckZ(visible, true, out _))
        {
            Clear();
            return false;
        }
        if (operationVisible)
        {
            if (windowCorner != null && changeColors)
                windowCorner.DrawCorner(cornerLeft, cornerTop, renderedHighContrast);
            QueueWindowCorner();
        }
        return true;
    }

    void QueueWindowCorner()
    {
        if (!placement.Framed || windowCorner != null || cornerAttempt == aim || cornerQueued)
            return;
        cornerQueued = true;
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            cornerQueued = false;
            var current = aim;
            if (current?.Presented == null || !current.Start.Preview || current == cornerAttempt ||
                placement == null || !placement.Framed || !StillPlaced() || !AimValid(current))
                return;
            cornerAttempt = current;
            TryShowWindowCorner();
        }));
    }

    void TryShowWindowCorner()
    {
        var frame = placement.Frame;
        var client = placement.Client;
        double scale = placement.Dpi / 96.0;
        double inset = Math.Ceiling(13 * scale);
        double width = Math.Floor(30 * scale);
        if (frame.Width < 2 * inset + 2 * width)
            return;
        var budget = Stopwatch.StartNew();
        // Prefer the bottom resize border, away from the title and caption buttons.
        foreach (bool top in new[] { false, true })
            foreach (bool left in new[] { true, false })
            {
                double x = left ? frame.Left + inset : frame.Right - inset - width;
                double edge = top ? frame.Top + Math.Ceiling(scale) : frame.Bottom;
                double available = top ? client.Top - edge : edge - client.Bottom;
                double height = Math.Min(Math.Ceiling(2 * scale), available);
                if (height < 1)
                    continue;
                var rect = new Rect(x, top ? edge : edge - height, width, height);
                var screen = screens.Find(s => s.Bounds.Contains(rect));
                if (screen == null)
                    continue;
                if (!CheckZ(visible, true, out _, rect, out bool safe) || !safe || !IsResizeCorner(rect, top, budget))
                {
                    if (height == 1)
                        continue;
                    rect = new Rect(x, top ? edge : edge - 1, width, 1);
                    if (!CheckZ(visible, true, out _, rect, out safe) || !safe || !IsResizeCorner(rect, top, budget))
                        continue;
                }
                try
                {
                    var markerScreen = new Screen(screen.Handle, screen.Bounds, rect);
                    windowCorner = new Surface(markerScreen, () => displayChanged = true, "桌面引导窗口角");
                    windowCorner.Plan(rect, null);
                    windowCorner.DrawCorner(left, top, SystemParameters.HighContrast);
                    cornerLeft = left;
                    cornerTop = top;
                    if (!StillPlaced() || !CheckZ(visible, true, out IntPtr above, rect, out safe) || !safe ||
                        !windowCorner.Place(above, placement.Topmost) || !windowCorner.IsPlaced() || !StillPlaced() ||
                        !CheckZ(visible, true, out _, rect, out safe) || !safe)
                        RemoveWindowCorner();
                }
                catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
                {
                    RemoveWindowCorner();
                }
                return;
            }
    }

    bool IsResizeCorner(Rect box, bool top, Stopwatch budget)
    {
        // A custom caption or a client-drawn frame may occupy this strip. Require native sizing hits.
        foreach (var point in new[] { box.TopLeft, new Point(box.Right - 1, box.Top),
            new Point(box.Left, box.Bottom - 1), new Point(box.Right - 1, box.Bottom - 1),
            new Point(box.Left + box.Width / 2, box.Top + box.Height / 2) })
        {
            int timeout = 16 - (int)budget.ElapsedMilliseconds;
            var px = new Pixel(point);
            if (timeout <= 0 || px.X < short.MinValue || px.X > short.MaxValue ||
                px.Y < short.MinValue || px.Y > short.MaxValue || WindowFromPoint(px) != target.H)
                return false;
            var packed = new IntPtr(unchecked((px.Y << 16) | (px.X & 0xFFFF)));
            if (SendMessageTimeoutW(target.H, 0x0084, IntPtr.Zero, packed, 0x23, (uint)timeout, out IntPtr hit) == IntPtr.Zero)
                return false;
            long edge = hit.ToInt64();
            if (top ? edge < 12 || edge > 14 : edge < 15 || edge > 17)
                return false;
        }
        return true;
    }

    void RemoveWindowCorner()
    {
        windowCorner?.Dispose();
        windowCorner = null;
    }

    bool CheckZ(List<Surface> layout, bool placed, out IntPtr insertAfter)
    {
        var marker = windowCorner;
        bool ok = CheckZ(layout, placed, out insertAfter, marker?.Next ?? Rect.Empty, out bool cornerSafe);
        if (marker != null && (!cornerSafe || !marker.IsPlaced()))
            RemoveWindowCorner();
        return ok;
    }

    bool CheckZ(List<Surface> layout, bool placed, out IntPtr insertAfter, Rect corner, out bool cornerSafe)
    {
        insertAfter = IntPtr.Zero;
        cornerSafe = false;
        if (layout.Count == 0)
            return true;
        bool cornerClear = !corner.IsEmpty, cornerInZ = false;
        IntPtr above = IntPtr.Zero;
        int count = 0, hosts = 0;
        var covered = layout.Select(s => s.Next).ToList();
        if (aim?.Presented != null && aim.Travelling)
        {
            foreach (var screen in screens)
            {
                var destination = aim.Start.Extent(screen.Clip, screen.Surface?.Scale ?? 5);
                if (Usable(destination))
                    covered.Add(destination);
            }
        }
        for (var hwnd = GetWindow(target.H, PreviousWindow); hwnd != IntPtr.Zero; hwnd = GetWindow(hwnd, PreviousWindow))
        {
            if (++count > 512)
                return false;
            if (windowCorner?.Handle == hwnd)
            {
                cornerInZ = true;
                continue;
            }
            if (screens.Any(s => s.Surface?.Handle == hwnd))
            {
                if (layout.Any(s => s.Handle == hwnd))
                    hosts++;
                continue;
            }
            if (above == IntPtr.Zero)
                above = hwnd;
            if (Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) && !Native.Cloaked(hwnd))
            {
                if (!TryWindowBox(hwnd, out Rect box) || covered.Any(r => Overlaps(r, box)))
                    return false;
                if (cornerClear && Overlaps(corner, box))
                    cornerClear = false;
            }
        }
        if (placed && hosts != layout.Count)
            return false;
        bool aboveTopmost = above != IntPtr.Zero && (GetWindowLongW(above, ExStyle) & ExTopmost) != 0;
        insertAfter = placement.Topmost ? (aboveTopmost ? above : new IntPtr(-1)) :
            (aboveTopmost ? IntPtr.Zero : above);
        // A foreign child can be embedded below the root in Z order.
        foreignChild = false;
        checkingCorner = corner;
        cornerChild = false;
        childChecks = 0;
        checking = covered;
        if (GetWindow(target.H, 5) != IntPtr.Zero)
            EnumChildWindows(target.H, childFilter, IntPtr.Zero);
        checking = null;
        cornerSafe = cornerClear && !cornerChild && (cornerInZ || windowCorner == null ||
            !Native.IsWindowVisible(windowCorner.Handle));
        return !foreignChild;
    }

    List<Rect> checking;
    Rect checkingCorner;
    bool cornerChild;
    int childChecks;
    bool CheckChild(IntPtr hwnd, IntPtr unused)
    {
        if (++childChecks > Desktop.MaxRawNodes)
            foreignChild = true;
        else if (Native.IsWindowVisible(hwnd) &&
            (Native.GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid != target.Pid))
        {
            foreignChild = !TryWindowBox(hwnd, out Rect box) || checking.Any(r => Overlaps(r, box));
            if (!checkingCorner.IsEmpty && Overlaps(checkingCorner, box))
                cornerChild = true;
        }
        return !foreignChild;
    }

    static bool TryWindowBox(IntPtr hwnd, out Rect box)
    {
        if (DwmGetWindowAttribute(hwnd, 9, out Box visible, 16) == 0 && Usable(visible.Rect))
        {
            box = visible.Rect;
            return true;
        }
        box = Rect.Empty;
        if (!GetWindowRect(hwnd, out Box outer) || outer.Right < outer.Left || outer.Bottom < outer.Top)
            return false;
        // A zero-size helper window may still carry WS_VISIBLE.
        box = outer.Rect;
        return true;
    }

    static Rect Extent(List<Mark> marks, Rect clip, double scale)
    {
        Rect extent = Rect.Empty;
        foreach (var mark in marks)
            extent.Union(mark.Extent(clip, scale));
        return extent;
    }

    static Rect RoundOut(Rect r) => new Rect(new Point(Math.Floor(r.Left), Math.Floor(r.Top)),
        new Point(Math.Ceiling(r.Right), Math.Ceiling(r.Bottom)));

    static bool Overlaps(Rect a, Rect b) => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
    static bool Contains(Rect r, Point p) => p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
    static bool Finite(double d) => !double.IsInfinity(d) && !double.IsNaN(d);
    static bool Usable(Rect r) => !r.IsEmpty && r.Width > 0 && r.Height > 0 &&
        Finite(r.Left) && Finite(r.Right) && Finite(r.Top) && Finite(r.Bottom);

    static SolidColorBrush Paint(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    static Pen StrokePen(Brush brush, double width)
    {
        var pen = new Pen(brush, width)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    sealed class Aim
    {
        public readonly Mark Start;
        public readonly Mark End;
        public Mark Route;
        public readonly IntPtr Receiver, EndReceiver;
        public readonly Box ReceiverBounds, EndReceiverBounds;
        public readonly DateTime Created;
        public readonly int Clicks;
        public readonly TaskCompletionSource<bool> Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public IntPtr ItemWindow;
        public Rect ItemBounds;
        public string RuntimeId, Receipt;
        public string ReadBackCaption => Receipt.Replace("已发出", "结果已回读");
        public AutomationElement Node;
        public Point From;
        public Vector Bend;
        public int MoveDuration = MoveMs;
        public bool Travelling;
        public Mark Presented;
        public long Began, NextSample, LocatedAt = -1, ReceiptAt = -1;

        public Aim(Mark start, Mark end, IntPtr receiver, IntPtr endReceiver, DateTime created, int clicks)
        {
            Start = start;
            End = end;
            Receiver = receiver;
            EndReceiver = endReceiver;
            Created = created;
            Clicks = clicks;
            GetWindowRect(receiver, out ReceiverBounds);
            if (endReceiver != IntPtr.Zero)
                GetWindowRect(endReceiver, out EndReceiverBounds);
        }

        public Rect StageBounds(Rect clip, double scale)
        {
            string initial = Start.Caption;
            try
            {
                Start.SetCaption(Receipt);
                Rect reserve = Start.CaptionExtent(clip, scale);
                if (End != null)
                    reserve.Union(End.CaptionExtent(clip, scale));
                Start.SetCaption(ReadBackCaption);
                reserve.Union(Start.CaptionExtent(clip, scale));
                if (End != null)
                    reserve.Union(End.CaptionExtent(clip, scale));
                return reserve;
            }
            finally { Start.SetCaption(initial); }
        }
    }

    sealed class Placement
    {
        public readonly Rect Client, VisibleClient, Frame, Outer;
        public readonly uint Dpi, Thread;
        public readonly bool Topmost, Framed;

        public Placement(Rect client, Rect visibleClient, Rect frame, Rect outer, uint dpi, uint thread, bool topmost, bool framed)
        {
            Client = client;
            VisibleClient = visibleClient;
            Frame = frame;
            Outer = outer;
            Dpi = dpi;
            Thread = thread;
            Topmost = topmost;
            Framed = framed;
        }

        public bool Same(Placement other) => Client == other.Client && Frame == other.Frame && Outer == other.Outer &&
            Dpi == other.Dpi && Thread == other.Thread && Topmost == other.Topmost && Framed == other.Framed;
    }

    sealed class Screen
    {
        public readonly IntPtr Handle;
        public readonly Rect Bounds, Clip;
        public Surface Surface;

        public Screen(IntPtr handle, Rect bounds, Rect clip)
        {
            Handle = handle;
            Bounds = bounds;
            Clip = clip;
        }
    }

    enum Kind
    {
        Pointer, Cursor, Endpoint, Stroke, Arrow, Box, Note, Route
    }

    readonly struct CaptionPalette
    {
        public readonly Brush Background, Foreground, Edge;

        public CaptionPalette(Brush background, Brush foreground, Brush edge)
        {
            Background = background;
            Foreground = foreground;
            Edge = edge;
        }
    }

    sealed class Mark
    {
        const double CaptionWidth = 248, LabelRadius = 16;
        readonly Kind kind;
        readonly Point[] points;
        readonly Rect bounds;
        readonly StreamGeometry stroke;
        readonly bool preview;
        readonly Point? otherPoint;
        readonly Mark otherCaption;
        readonly GuideMotion.Gesture gesture;
        readonly Rect control;
        FormattedText labelText;
        Size labelLimit;
        double labelScale;
        string caption;
        public double Pulse = -1;
        public bool Clicked, ReadBack;
        public bool Preview => preview;
        public string Caption => caption;
        public Point Point => points[0];
        Point LabelAnchor => kind == Kind.Arrow ? points[1] : Point;
        double FontSize => preview ? 14 : 15;
        double IconWidth => preview ? 16 : 0;
        double SidePadding => preview ? 10 : 12;

        public Mark(Kind kind, Point[] points, string caption, bool preview = false, Point? otherPoint = null,
            Mark otherCaption = null, GuideMotion.Gesture gesture = GuideMotion.Gesture.Locate, Rect control = default(Rect))
        {
            this.kind = kind;
            this.points = points;
            this.caption = caption;
            this.preview = preview;
            this.otherPoint = otherPoint;
            this.otherCaption = otherCaption;
            this.gesture = gesture;
            this.control = control;
            bounds = new Rect(points[0], points[0]);
            foreach (Point point in points)
                bounds.Union(point);
            if (kind == Kind.Stroke)
            {
                stroke = new StreamGeometry();
                using (var path = stroke.Open())
                {
                    path.BeginFigure(Point, false, false);
                    for (int i = 1; i < points.Length; i++)
                        path.LineTo(points[i], true, false);
                }
                stroke.Freeze();
            }
        }

        public static Mark Pointer(Point p, string caption, bool preview, Point? otherPoint = null,
            GuideMotion.Gesture gesture = GuideMotion.Gesture.Locate, Rect control = default(Rect)) =>
            new Mark(Kind.Pointer, new[] { p }, caption, preview, otherPoint, gesture: gesture, control: control);
        public static Mark Cursor(Point p, bool preview) => new Mark(Kind.Cursor, new[] { p }, null, preview);

        public void SetCaption(string value)
        {
            caption = value;
            labelText = null;
        }

        bool HasLabel(Rect clip) => caption != null && Contains(clip, LabelAnchor);

        public Rect CaptionExtent(Rect clip, double scale) => HasLabel(clip) ? Label(clip, scale) : Rect.Empty;

        Rect TargetOutline(Rect clip, double scale)
        {
            if (!preview || !Usable(control) || control.Width < 14 * scale || control.Height < 12 * scale ||
                (gesture != GuideMotion.Gesture.Type && (control.Width > 280 * scale || control.Height > 92 * scale)) ||
                !clip.Contains(control))
                return Rect.Empty;
            var area = control;
            area.Inflate(-2 * scale, -2 * scale);
            return area;
        }

        public bool HasEditOutline(Rect clip, double scale) =>
            gesture == GuideMotion.Gesture.Type && !TargetOutline(clip, scale).IsEmpty;

        Rect Label(Rect clip, double scale)
        {
            Point anchor = LabelAnchor;
            var space = clip;
            if (clip.Width > 32 * scale && clip.Height > 40 * scale)
                space.Inflate(-6 * scale, -6 * scale);
            var limit = new Size(Math.Min(CaptionWidth * scale, space.Width), space.Height);
            double padX = Math.Min(SidePadding * scale, limit.Width / 4);
            double padY = Math.Min((preview ? 5 : 7) * scale, limit.Height / 8);
            double icon = IconWidth * scale;
            double lineHeight = (preview ? 17 : 20) * scale;
            if (limit.Width - 2 * padX - icon < FontSize * scale || limit.Height - 2 * padY < lineHeight)
                return Rect.Empty;
            if (labelText == null || labelScale != scale || labelLimit != limit)
            {
                labelScale = scale;
                labelLimit = limit;
                labelText = new FormattedText(caption, LabelLanguage, FlowDirection.LeftToRight, kind == Kind.Note ? NoteFont : LabelFont,
                    FontSize * scale, Brushes.White, 1)
                {
                    LineHeight = lineHeight,
                    MaxTextWidth = limit.Width - 2 * padX - icon,
                    MaxTextHeight = limit.Height - 2 * padY,
                    Trimming = TextTrimming.CharacterEllipsis
                };
            }
            double width = Math.Min(limit.Width, Math.Ceiling(labelText.WidthIncludingTrailingWhitespace + 2 * padX + icon));
            double height = Math.Min(limit.Height, Math.Ceiling(labelText.Height + 2 * padY));
            double gap = (kind == Kind.Pointer ? 29 : 16) * scale;
            double x = anchor.X + gap, y = anchor.Y - height / 2;
            if (!preview && x + width > space.Right)
                x = anchor.X - width - gap;
            if (x < space.Left)
            {
                x = anchor.X - width / 2;
                y = anchor.Y + gap;
                if (y + height > space.Bottom)
                    y = anchor.Y - height - gap;
            }
            Rect Place(double left, double top) => new Rect(
                Math.Max(space.Left, Math.Min(left, space.Right - width)),
                Math.Max(space.Top, Math.Min(top, space.Bottom - height)), width, height);
            var preferred = Place(x, y);
            bool hasOther = otherPoint.HasValue && Contains(clip, otherPoint.Value);
            if (!preview && !hasOther)
                return preferred;
            var ownPoint = TargetOutline(clip, scale);
            if (ownPoint.IsEmpty)
                ownPoint = new Rect(anchor, new Size(0, 0));
            ownPoint.Inflate(11 * scale, 11 * scale);
            var avoidPoint = Rect.Empty;
            if (hasOther)
            {
                avoidPoint = new Rect(otherPoint.Value, new Size(0, 0));
                avoidPoint.Inflate(11 * scale, 11 * scale);
            }
            Rect avoidCaption = otherCaption != null && otherCaption.HasLabel(clip) ? otherCaption.Label(clip, scale) : Rect.Empty;
            if (!avoidCaption.IsEmpty)
                avoidCaption.Inflate(5 * scale, 5 * scale);
            bool ClearOfTargets(Rect box) => !Overlaps(box, ownPoint) && (avoidPoint.IsEmpty || !Overlaps(box, avoidPoint)) &&
                (avoidCaption.IsEmpty || !Overlaps(box, avoidCaption));
            if (ClearOfTargets(preferred))
                return preferred;
            foreach (var alternative in new[]
            {
                Place(Math.Max(anchor.X + gap, ownPoint.Right), anchor.Y - height / 2),
                Place(Math.Min(anchor.X - width - gap, ownPoint.Left - width), anchor.Y - height / 2),
                Place(anchor.X - width / 2, Math.Max(anchor.Y + gap, ownPoint.Bottom)),
                Place(anchor.X - width / 2, Math.Min(anchor.Y - height - gap, ownPoint.Top - height))
            })
                if (ClearOfTargets(alternative))
                    return alternative;
            return preview ? Rect.Empty : preferred;
        }

        Vector CursorDirection(Rect clip, double scale)
        {
            double left = Point.X - clip.Left, right = clip.Right - Point.X;
            double above = Point.Y - clip.Top, below = clip.Bottom - Point.Y;
            double size = GuideMotion.CursorSize;
            return new Vector(right < size * scale && left > right ? -1 : 1,
                below < size * scale && above > below ? -1 : 1);
        }

        public Rect Extent(Rect clip, double scale)
        {
            if ((kind == Kind.Pointer || kind == Kind.Cursor || kind == Kind.Endpoint || kind == Kind.Note) &&
                !Contains(clip, Point))
                return Rect.Empty;
            if (kind == Kind.Route && (!Contains(clip, Point) || !Contains(clip, points[1])))
                return Rect.Empty;
            var extent = Rect.Empty;
            if (kind == Kind.Cursor)
            {
                double size = GuideMotion.CursorSize;
                extent = new Rect(Point, Point + CursorDirection(clip, scale) * (size * scale));
            }
            else if (kind != Kind.Note)
            {
                extent = bounds;
                double margin = (kind == Kind.Route ? GuideMotion.RouteMargin :
                    preview ? GuideMotion.TargetMargin : Pulse >= 0 ? 23 : 10) * scale;
                extent.Inflate(margin, margin);
            }
            var controlOutline = TargetOutline(clip, scale);
            if (!controlOutline.IsEmpty)
            {
                controlOutline.Inflate(2 * scale, 2 * scale);
                extent.Union(controlOutline);
            }
            if (HasLabel(clip))
                extent.Union(Label(clip, scale));
            return Rect.Intersect(extent, clip);
        }

        public void Draw(DrawingContext dc, Rect clip, double scale, Pen outline, Pen signal, Pen rim,
            CaptionPalette palette, bool highContrast)
        {
            if (!Usable(Extent(clip, scale)))
                return;
            if (kind == Kind.Cursor)
            {
                var direction = CursorDirection(clip, scale);
                dc.PushTransform(new MatrixTransform(direction.X * scale, 0, 0, direction.Y * scale, Point.X, Point.Y));
                GuideMotion.DrawCursor(dc, Clicked, highContrast);
                dc.Pop();
            }
            else if (kind == Kind.Route)
            {
                GuideMotion.DrawRoute(dc, Point, points[1], scale, Clicked, Pulse, highContrast);
            }
            else if (preview)
            {
                var controlOutline = TargetOutline(clip, scale);
                bool edit = gesture == GuideMotion.Gesture.Type;
                if (!controlOutline.IsEmpty)
                    GuideMotion.DrawBrackets(dc, controlOutline, scale, edit, Clicked, Pulse, highContrast);
                double phase = Clicked && kind == Kind.Pointer && otherPoint.HasValue ? -1 : Pulse;
                if (!edit || controlOutline.IsEmpty)
                    GuideMotion.DrawTarget(dc, Point, scale, gesture, kind == Kind.Endpoint, Clicked, phase, highContrast);
            }
            else if (kind == Kind.Pointer || kind == Kind.Endpoint)
            {
                if (Pulse >= 0)
                {
                    double radius = (8 + (Clicked ? 12 : 9) * (1 - Math.Pow(1 - Pulse, 2))) * scale;
                    dc.PushOpacity((Clicked ? 0.9 : 0.65) * (1 - Pulse));
                    dc.DrawEllipse(null, outline, Point, radius, radius);
                    dc.DrawEllipse(null, rim, Point, radius, radius);
                    dc.Pop();
                }
                double size = (kind == Kind.Endpoint ? 7 : 5.5) * scale;
                dc.DrawEllipse(null, outline, Point, size, size);
                dc.DrawEllipse(null, rim, Point, size, size);
                dc.DrawEllipse(signal.Brush, null, Point, 2.5 * scale, 2.5 * scale);
            }
            else if (kind == Kind.Box)
            {
                dc.DrawRectangle(null, outline, bounds);
                dc.DrawRectangle(null, signal, bounds);
            }
            else if (kind == Kind.Stroke)
            {
                dc.DrawGeometry(null, outline, stroke);
                dc.DrawGeometry(null, signal, stroke);
            }
            else if (kind == Kind.Arrow)
            {
                var line = new StreamGeometry();
                using (var path = line.Open())
                {
                    Point end = points[1];
                    Vector direction = end - Point;
                    direction.Normalize();
                    var basePoint = end - direction * Math.Min(11 * scale, (end - Point).Length);
                    var span = new Vector(-direction.Y, direction.X) * (5 * scale);
                    path.BeginFigure(Point, false, false);
                    path.LineTo(end, true, false);
                    path.BeginFigure(basePoint + span, false, false);
                    path.LineTo(end, true, false);
                    path.LineTo(basePoint - span, true, false);
                }
                dc.DrawGeometry(null, outline, line);
                dc.DrawGeometry(null, signal, line);
            }
            if (!HasLabel(clip))
                return;
            Rect label = Label(clip, scale);
            if (!Usable(label))
                return;
            double inset = (highContrast ? 1 : 0.5) * scale;
            var edge = label;
            edge.Inflate(-inset, -inset);
            if (preview)
            {
                if (!highContrast)
                    palette = new CaptionPalette(GuideMotion.Plate, GuideMotion.Paper, Clicked ? GuideMotion.Lime : GuideMotion.Mint);
                dc.DrawGeometry(palette.Background, StrokePen(palette.Edge, 2 * inset), GuideMotion.CutPlate(edge, 4 * scale));
            }
            else
                dc.DrawRoundedRectangle(palette.Background, StrokePen(palette.Edge, 2 * inset), edge,
                    LabelRadius * scale, LabelRadius * scale);
            labelText.SetForegroundBrush(palette.Foreground);
            dc.PushClip(new RectangleGeometry(label));
            if (preview)
                GuideMotion.DrawCaption(dc, edge, scale, gesture, Clicked, ReadBack, highContrast);
            dc.DrawText(labelText, new Point(label.Left + Math.Min(SidePadding * scale, labelLimit.Width / 4) + IconWidth * scale,
                label.Top + (label.Height - labelText.Height) / 2));
            dc.Pop();
        }
    }

    sealed class Surface : IDisposable
    {
        readonly HwndSource source;
        readonly DrawingVisual visual = new DrawingVisual();
        readonly Screen screen;
        readonly Action changed;
        readonly Pen outline, signal, rim;
        Rect placed = Rect.Empty;
        IntPtr placedAfter;
        Aim plannedAim;
        public readonly uint Dpi;
        public double Scale => Dpi / 96.0;
        public Rect Next { get; private set; }
        public IntPtr Handle => source.Handle;

        public Surface(Screen screen, Action changed, string windowName = "桌面引导")
        {
            this.screen = screen;
            this.changed = changed;
            var parameters = new HwndSourceParameters(windowName)
            {
                PositionX = (int)screen.Clip.Left,
                PositionY = (int)screen.Clip.Top,
                Width = 1,
                Height = 1,
                WindowStyle = unchecked((int)0x80000000),
                ExtendedWindowStyle = ExTransparent | ExToolWindow | ExNoActivate,
                UsesPerPixelOpacity = true
            };
            source = new HwndSource(parameters);
            Dpi = GetDpiForWindow(Handle);
            var style = GetWindowLongW(Handle, ExStyle);
            const int required = ExLayered | ExTransparent | ExToolWindow | ExNoActivate;
            if (Dpi == 0 || (style & required) != required)
            {
                source.Dispose();
                throw new InvalidOperationException("无法创建可穿透的引导窗口。");
            }
            source.AddHook(WindowMessage);
            source.RootVisual = visual;
            outline = StrokePen(Ink, 4.5 * Scale);
            signal = StrokePen(Signal, 2.3 * Scale);
            rim = StrokePen(Rim, 1.5 * Scale);
        }

        public void Draw(List<Mark> marks, CaptionPalette palette, bool highContrast)
        {
            var backing = highContrast ? StrokePen(SystemColors.WindowBrush, 5 * Scale) : outline;
            var front = highContrast ? StrokePen(SystemColors.WindowTextBrush, 2.5 * Scale) : signal;
            if (highContrast)
                palette = new CaptionPalette(SystemColors.WindowBrush, SystemColors.WindowTextBrush, SystemColors.WindowTextBrush);
            using (var dc = visual.RenderOpen())
            {
                // The drawing uses physical screen coordinates. WPF receives DIPs local to this HWND.
                double dip = 1 / Scale;
                dc.PushTransform(new MatrixTransform(dip, 0, 0, dip, -Next.X * dip, -Next.Y * dip));
                dc.PushClip(new RectangleGeometry(Next));
                foreach (var mark in marks)
                    mark.Draw(dc, screen.Clip, Scale, backing, front, highContrast ? front : rim, palette, highContrast);
                dc.Pop();
                dc.Pop();
            }
        }

        public void Plan(Rect next, Aim operation)
        {
            // Updating pixels on an existing layered HWND avoids a synchronous native resize per frame.
            if (operation != null && operation == plannedAim && !placed.IsEmpty)
                next.Union(placed);
            Next = next;
            plannedAim = operation;
        }

        public void DrawCorner(bool left, bool top, bool highContrast)
        {
            using (var dc = visual.RenderOpen())
                GuideMotion.DrawWindowCorner(dc, new Size(Next.Width / Scale, Next.Height / Scale), left, top, highContrast);
        }

        public bool NeedsStageBounds(Aim operation) => operation != plannedAim;

        public bool Place(IntPtr after, bool topmost)
        {
            if (placed == Next && placedAfter == after &&
                ((GetWindowLongW(Handle, ExStyle) & ExTopmost) != 0) == topmost)
                return true;
            if (!SetWindowPos(Handle, after, (int)Next.Left, (int)Next.Top, (int)Next.Width, (int)Next.Height,
                ShowWithoutActivation) || !GetWindowRect(Handle, out Box now) || now.Rect != Next)
                return false;
            placed = Next;
            placedAfter = after;
            return true;
        }

        public bool IsPlaced() => Native.IsWindowVisible(Handle) && GetDpiForWindow(Handle) == Dpi &&
            GetWindowRect(Handle, out Box now) && now.Rect == placed;

        IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (message == 0x0084 || message == 0x0021)
            {
                handled = true;
                return new IntPtr(message == 0x0084 ? -1 : 3);
            }
            if (message == 0x007E || message == 0x02E0)
                changed();
            return IntPtr.Zero;
        }

        public void Hide()
        {
            if (!placed.IsEmpty)
                Native.ShowWindow(Handle, 0);
            placed = Rect.Empty;
            plannedAim = null;
        }

        public void Dispose()
        {
            // HwndSource destroys its HWND. A separate synchronous hide can stall on a pending WPF frame.
            source.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Pixel
    {
        public int X, Y;
        public Pixel(Point point)
        {
            X = (int)Math.Floor(point.X);
            Y = (int)Math.Floor(point.Y);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;
        public Rect Rect => Right > Left && Bottom > Top ? new Rect(Left, Top, Right - Left, Bottom - Top) : Rect.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public Box Monitor, Work;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowInfo
    {
        public int Size;
        public Box Window, Client;
        public int Style, ExStyle, Status, BorderX, BorderY;
        public ushort Type, Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Box CaretRect;
    }

    delegate bool MonitorFilter(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    delegate bool EnumChildFilter(IntPtr hwnd, IntPtr unused);
    [DllImport("user32")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorFilter visit, IntPtr data);
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32")] static extern bool EnumChildWindows(IntPtr root, EnumChildFilter visit, IntPtr data);
    [DllImport("user32")] static extern bool IsChild(IntPtr root, IntPtr child);
    [DllImport("user32")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32")] static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr hwnd, out Box rect);
    [DllImport("user32")] static extern int GetWindowRgnBox(IntPtr hwnd, out Box rect);
    [DllImport("user32")] static extern bool GetWindowInfo(IntPtr hwnd, ref WindowInfo info);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("user32")] static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32", SetLastError = true)] static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint message,
        IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(Pixel point);
    [DllImport("user32")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32")] static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32")] static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Box value, int length);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int length);
    [DllImport("kernel32")] static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32")] static extern bool GetProcessTimes(SafeWaitHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
}
