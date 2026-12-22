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
    const int CheckInterval = 45, AnimationInterval = 16, TransitionMs = 180, ProbeInterval = 150, ProbeDeadline = 450;
    const int MaxMarks = 48, MaxStrokePoints = 512, MaxNoteLength = 36;
    const int ExTransparent = 0x20, ExToolWindow = 0x80, ExLayered = 0x80000, ExNoActivate = 0x08000000;
    const int ExTopmost = 8, ExStyle = -20;
    const uint ShowWithoutActivation = 0x0250;
    const uint PreviousWindow = 3;
    static readonly IntPtr PerMonitorV2 = new IntPtr(-4);
    static readonly Typeface LabelFont = new Typeface("Microsoft YaHei UI");
    static readonly SolidColorBrush Ink = Paint(0x17, 0x1A, 0x1B);
    static readonly SolidColorBrush Signal = Paint(0xFF, 0x6B, 0x39);
    static readonly CaptionPalette[] CaptionPalettes =
    {
        new CaptionPalette(Ink, Brushes.White),
        new CaptionPalette(Paint(0xF5, 0xF5, 0xF1), Brushes.Black),
        new CaptionPalette(Brushes.Black, Paint(0xFF, 0xDE, 0x57)),
        new CaptionPalette(Paint(0x10, 0x27, 0x45), Brushes.White)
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
    Task<bool> sample;
    long sampleDeadline;
    int captionTone;
    bool disposed, displayChanged, foreignChild;
    List<Surface> visible = new List<Surface>();
    static readonly TimeSpan WatchCadence = TimeSpan.FromMilliseconds(CheckInterval);
    static readonly TimeSpan DrawCadence = TimeSpan.FromMilliseconds(AnimationInterval);

    internal bool HasVisibleLayers => visible.Count != 0;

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
        var next = new Aim(Mark.Pointer(point, locationOnly ? "建议位置" : ItemCaption(item.op)),
            null, receiver, IntPtr.Zero, frame.View.created)
        {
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
        string caption;
        switch (action.op)
        {
            case "click":
                caption = "在此点击";
                break;
            case "double":
                caption = "在此双击";
                break;
            case "scroll":
                if (action.delta == 0 || action.delta < -273 || action.delta > 273)
                    return RejectAim();
                caption = action.delta > 0 ? "在此上滚" : "在此下滚";
                break;
            case "drag":
                caption = "拖动起点";
                break;
            default:
                return RejectAim();
        }
        if (!TryMapPoint(frame, action.x, action.y, out Point point))
            return RejectAim();
        var receiver = Receiver(point);
        if (receiver == IntPtr.Zero)
            return RejectAim();
        Mark end = null;
        IntPtr endReceiver = IntPtr.Zero;
        if (action.op == "drag")
        {
            if (!TryMapPoint(frame, action.endX, action.endY, out Point endPoint) || endPoint == point)
                return RejectAim();
            endReceiver = Receiver(endPoint);
            if (endReceiver == IntPtr.Zero)
                return RejectAim();
            end = Mark.Pointer(endPoint, "拖动终点");
        }
        return StartAim(new Aim(Mark.Pointer(point, caption), end, receiver, endReceiver, frame.View.created));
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

    static string ItemCaption(string op)
    {
        switch (op)
        {
            case "press":
                return "在此点击";
            case "set":
                return "在此输入";
            case "toggle":
                return "在此切换";
            case "select":
                return "在此选择";
            case "range":
                return "在此调节";
            case "scroll":
                return "在此滚动";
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
        next.From = previous != null && SameScreen(previous.Point, next.Start.Point) &&
            !reduceMotion && SystemParameters.ClientAreaAnimation ? previous.Point : next.Start.Point;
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
        next.Presented = Mark.Pointer(next.From, next.Start.Caption);
        next.Began = clock.ElapsedMilliseconds;
        next.NextSample = next.Began + ProbeInterval;
        if (next.From != next.Start.Point)
            timer.Interval = DrawCadence;
        if (Render())
            next.Ready.TrySetResult(true);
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
            return;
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
        if (aim != current || current.Presented == null || current.Presented.Point == current.Start.Point)
            return;
        double fraction = Math.Min(1, (double)(now - current.Began) / TransitionMs);
        fraction = 1 - Math.Pow(1 - Math.Max(0, fraction), 3);
        var position = fraction == 1 ? current.Start.Point : current.From + (current.Start.Point - current.From) * fraction;
        current.Presented = Mark.Pointer(position, current.Start.Caption);
        if (fraction == 1)
            timer.Interval = WatchCadence;
        Render();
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
        live = new Placement(window.Client.Rect, client, frame.Rect, window.Window.Rect, GetDpiForWindow(target.H), thread,
            (window.ExStyle & ExTopmost) != 0);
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

    bool SameScreen(Point a, Point b) => screens.Any(s => Contains(s.Clip, a) && Contains(s.Clip, b));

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
        var marks = new List<Mark>(ink);
        if (aim != null && aim.Presented != null)
        {
            marks.Add(aim.Presented);
            if (aim.End != null)
                marks.Add(aim.End);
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
            if (!Usable(extent))
            {
                surface.Hide();
                continue;
            }
            surface.Next = Rect.Intersect(screen.Clip, RoundOut(extent));
            pixels += surface.Next.Width * surface.Next.Height;
            layout.Add(surface);
        }
        if (pixels > 16000000 || !CheckZ(layout, false, out IntPtr above))
        {
            Clear();
            return false;
        }
        var palette = CaptionPalettes[captionTone];
        foreach (var surface in layout)
        {
            surface.Draw(marks, palette);
            if (!surface.Place(above))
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
        return true;
    }

    bool CheckZ(List<Surface> layout, bool placed, out IntPtr insertAfter)
    {
        insertAfter = IntPtr.Zero;
        if (layout.Count == 0)
            return true;
        IntPtr above = IntPtr.Zero;
        int count = 0, hosts = 0;
        var covered = layout.Select(s => s.Next).ToList();
        if (aim?.Presented != null && aim.Presented.Point != aim.Start.Point)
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
            if (screens.Any(s => s.Surface?.Handle == hwnd))
            {
                if (layout.Any(s => s.Handle == hwnd))
                    hosts++;
                continue;
            }
            if (above == IntPtr.Zero)
                above = hwnd;
            if (Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) && !Native.Cloaked(hwnd) &&
                (!TryWindowBox(hwnd, out Rect box) || covered.Any(r => Overlaps(r, box))))
                return false;
        }
        if (placed && hosts != layout.Count)
            return false;
        bool aboveTopmost = above != IntPtr.Zero && (GetWindowLongW(above, ExStyle) & ExTopmost) != 0;
        insertAfter = placement.Topmost ? (aboveTopmost ? above : new IntPtr(-1)) :
            (aboveTopmost ? IntPtr.Zero : above);
        // A foreign child can be embedded below the root in Z order.
        foreignChild = false;
        childChecks = 0;
        checking = covered;
        if (GetWindow(target.H, 5) != IntPtr.Zero)
            EnumChildWindows(target.H, childFilter, IntPtr.Zero);
        checking = null;
        return !foreignChild;
    }

    List<Rect> checking;
    int childChecks;
    bool CheckChild(IntPtr hwnd, IntPtr unused)
    {
        if (++childChecks > Desktop.MaxRawNodes)
            foreignChild = true;
        else if (Native.IsWindowVisible(hwnd) &&
            (Native.GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid != target.Pid))
            foreignChild = !TryWindowBox(hwnd, out Rect box) || checking.Any(r => Overlaps(r, box));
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

    static SolidColorBrush Paint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    sealed class Aim
    {
        public readonly Mark Start, End;
        public readonly IntPtr Receiver, EndReceiver;
        public readonly Box ReceiverBounds, EndReceiverBounds;
        public readonly DateTime Created;
        public readonly TaskCompletionSource<bool> Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public IntPtr ItemWindow;
        public Rect ItemBounds;
        public string RuntimeId;
        public AutomationElement Node;
        public Point From;
        public Mark Presented;
        public long Began, NextSample;

        public Aim(Mark start, Mark end, IntPtr receiver, IntPtr endReceiver, DateTime created)
        {
            Start = start;
            End = end;
            Receiver = receiver;
            EndReceiver = endReceiver;
            Created = created;
            GetWindowRect(receiver, out ReceiverBounds);
            if (endReceiver != IntPtr.Zero)
                GetWindowRect(endReceiver, out EndReceiverBounds);
        }
    }

    sealed class Placement
    {
        public readonly Rect Client, VisibleClient, Frame, Outer;
        public readonly uint Dpi, Thread;
        public readonly bool Topmost;

        public Placement(Rect client, Rect visibleClient, Rect frame, Rect outer, uint dpi, uint thread, bool topmost)
        {
            Client = client;
            VisibleClient = visibleClient;
            Frame = frame;
            Outer = outer;
            Dpi = dpi;
            Thread = thread;
            Topmost = topmost;
        }

        public bool Same(Placement other) => Client == other.Client && Frame == other.Frame && Outer == other.Outer &&
            Dpi == other.Dpi && Thread == other.Thread && Topmost == other.Topmost;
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
        Pointer, Stroke, Arrow, Box, Note
    }

    readonly struct CaptionPalette
    {
        public readonly Brush Background, Foreground;

        public CaptionPalette(Brush background, Brush foreground)
        {
            Background = background;
            Foreground = foreground;
        }
    }

    sealed class Mark
    {
        readonly Kind kind;
        readonly Point[] points;
        readonly Rect bounds;
        readonly StreamGeometry stroke;
        public readonly string Caption;
        public Point Point => points[0];
        Point LabelAnchor => kind == Kind.Arrow ? points[1] : Point;

        public Mark(Kind kind, Point[] points, string caption)
        {
            this.kind = kind;
            this.points = points;
            Caption = caption;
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

        public static Mark Pointer(Point p, string caption) => new Mark(Kind.Pointer, new[] { p }, caption);

        bool HasLabel(Rect clip) => Caption != null && Contains(clip, LabelAnchor);

        Rect Label(Rect clip, double scale)
        {
            Point anchor = LabelAnchor;
            double width = Math.Min(clip.Width, Math.Min(178, 18 + Caption.Length * 13) * scale);
            double height = Math.Min(clip.Height, 26 * scale);
            double x = anchor.X + 17 * scale, y = anchor.Y - height / 2;
            if (x + width > clip.Right)
                x = anchor.X - width - 17 * scale;
            if (x < clip.Left)
            {
                x = Math.Max(clip.Left, Math.Min(anchor.X - width / 2, clip.Right - width));
                y = anchor.Y + 16 * scale;
                if (y + height > clip.Bottom)
                    y = anchor.Y - height - 16 * scale;
            }
            return new Rect(x, Math.Max(clip.Top, Math.Min(y, clip.Bottom - height)), width, height);
        }

        public Rect Extent(Rect clip, double scale)
        {
            if ((kind == Kind.Pointer || kind == Kind.Note) && !Contains(clip, Point))
                return Rect.Empty;
            var extent = Rect.Empty;
            if (kind != Kind.Note)
            {
                extent = bounds;
                extent.Inflate(14 * scale, 14 * scale);
            }
            if (HasLabel(clip))
                extent.Union(Label(clip, scale));
            return Rect.Intersect(extent, clip);
        }

        public void Draw(DrawingContext dc, Rect clip, double scale, Pen outline, Pen signal, CaptionPalette palette)
        {
            if (!Usable(Extent(clip, scale)))
                return;
            if (kind == Kind.Pointer)
            {
                dc.DrawEllipse(null, outline, Point, 10 * scale, 10 * scale);
                dc.DrawEllipse(null, signal, Point, 10 * scale, 10 * scale);
                dc.DrawEllipse(Signal, null, Point, 2 * scale, 2 * scale);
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
            dc.DrawRectangle(palette.Background, null, label);
            dc.DrawRectangle(Signal, null, new Rect(label.Left, label.Top, Math.Min(3 * scale, label.Width), label.Height));
            if (label.Width < 15 * scale || label.Height < 14 * scale)
                return;
            var text = new FormattedText(Caption, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight,
                LabelFont, 13 * scale, palette.Foreground, 1)
            {
                MaxTextWidth = label.Width - 12 * scale,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.PushClip(new RectangleGeometry(label));
            dc.DrawText(text, new Point(label.Left + 7 * scale, label.Top + (label.Height - text.Height) / 2));
            dc.Pop();
        }
    }

    sealed class Surface : IDisposable
    {
        readonly HwndSource source;
        readonly DrawingVisual visual = new DrawingVisual();
        readonly Screen screen;
        readonly Action changed;
        readonly Pen outline, signal;
        Rect placed = Rect.Empty;
        public readonly uint Dpi;
        public double Scale => Dpi / 96.0;
        public Rect Next;
        public IntPtr Handle => source.Handle;

        public Surface(Screen screen, Action changed)
        {
            this.screen = screen;
            this.changed = changed;
            var parameters = new HwndSourceParameters("桌面引导")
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
            outline = StrokePen(Ink, 5 * Scale);
            signal = StrokePen(Signal, 2.5 * Scale);
        }

        static Pen StrokePen(Brush brush, double width)
        {
            var pen = new Pen(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            pen.Freeze();
            return pen;
        }

        public void Draw(List<Mark> marks, CaptionPalette palette)
        {
            using (var dc = visual.RenderOpen())
            {
                // The drawing uses physical screen coordinates. WPF receives DIPs local to this HWND.
                double dip = 1 / Scale;
                dc.PushTransform(new MatrixTransform(dip, 0, 0, dip, -Next.X * dip, -Next.Y * dip));
                dc.PushClip(new RectangleGeometry(Next));
                foreach (var mark in marks)
                    mark.Draw(dc, screen.Clip, Scale, outline, signal, palette);
                dc.Pop();
                dc.Pop();
            }
        }

        public bool Place(IntPtr after)
        {
            if (!SetWindowPos(Handle, after, (int)Next.Left, (int)Next.Top, (int)Next.Width, (int)Next.Height,
                ShowWithoutActivation) || !GetWindowRect(Handle, out Box now) || now.Rect != Next)
                return false;
            placed = Next;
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
        }

        public void Dispose()
        {
            Hide();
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
