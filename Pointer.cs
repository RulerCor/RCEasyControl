using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

sealed class PointAction
{
    public string op;
    public int x, y, endX, endY, delta;
}

static class PilotPointer
{
    const int MouseMove = 0x0200, ButtonDown = 0x0201, ButtonUp = 0x0202;
    const int DoubleClick = 0x0203, MouseWheel = 0x020A, HitTest = 0x0084, CancelMode = 0x001F;
    const int LeftButton = 1, WheelNotch = 120, MessageTimeoutMs = 180, CleanupTimeoutMs = 100;
    const int CaptureTimeoutMs = 4500, ActionTimeoutMs = 6000;
    const int Layered = 0x80000, AmbiguousStyles = 0x20 | 0x400000 | 0x08000000;
    static readonly IntPtr PhysicalDpi = new IntPtr(-4);
    static readonly ConditionalWeakTable<View, Observation> Observations = new ConditionalWeakTable<View, Observation>();
    static readonly HashSet<IntPtr> applying = new HashSet<IntPtr>(), capturing = new HashSet<IntPtr>();
    static bool Enter(HashSet<IntPtr> slots, IntPtr hwnd)
    {
        lock (slots)
            return hwnd != IntPtr.Zero && slots.Count < 6 && slots.Add(hwnd);
    }
    static void Leave(HashSet<IntPtr> slots, IntPtr hwnd)
    {
        lock (slots)
            slots.Remove(hwnd);
    }

    // Anchor the actual image to its desktop, geometry and DPI before showing it.
    // A view that cannot be safely bound remains useful for reading.
    internal static bool Bind(View v, bool foreground = false)
    {
        try
        {
            RequireWorker();
            using (new DpiScope(PhysicalDpi))
            {
                CheckDesktop();
                CheckProcess(v.target);
                var p = ReadPlacement(v.target, IntPtr.Zero, foreground);
                double x, y;
                Unscaled(v.image, p.Frame, out x, out y);
                var source = v.target;
                var identity = new Target { H = source.H, Pid = source.Pid, Start = source.Start, Title = source.Title, Exe = source.Exe };
                var known = Observations.GetValue(v, _ => new Observation(identity, p, v.image, v.created));
                return known.Image == v.image && known.Position.Same(p) && known.Time == v.created;
            }
        }
        catch (Exception) { return false; }
    }

    public static void Validate(View v, PointAction action, bool foreground = false)
    {
        try
        {
            RequireWorker();
            using (new DpiScope(PhysicalDpi))
            {
                var request = new Request(v, action, foreground);
                var path = RoutePath(request);
                lock (request.Observation)
                {
                    Require(!request.Observation.Used, "此截图已用于操作，请重新观察。");
                    request.Observation.Validated = new Validation(request, path);
                }
            }
        }
        catch (PointerFailure) { throw; }
        catch (Exception e) { throw new PointerFailure("无法验证图片坐标操作。", e); }
    }

    public static void Apply(View v, PointAction action, CancellationToken ct, Action beforeDispatch = null,
        int dragDelay = 12, bool foreground = false)
    {
        RequireWorker();
        Require(dragDelay >= 4 && dragDelay <= 32, "拖动间隔无效。");
        var key = v?.target?.H ?? IntPtr.Zero;
        Require(Enter(applying, key), "该窗口已有画面操作，或并行任务已满。");
        try
        {
            var clock = Stopwatch.StartNew();
            CheckStop(ct, clock);
            using (new DpiScope(PhysicalDpi))
            {
                var request = new Request(v, action, foreground) { BeforeDispatch = beforeDispatch };
                var path = RoutePath(request);
                lock (request.Observation)
                {
                    var validated = request.Observation.Validated;
                    if (validated != null)
                        validated.Check(request, path);
                }
                var area = RecheckArea(request.Picture, request.Pixels);
                var fresh = Recapture(request, area, ct, clock);
                CheckAge(request.ObservedAt);
                MatchPixels(request.Picture, fresh, request.Pixels, area);
                CheckDesktop();
                CheckProcess(request.Target);

                var verified = RoutePath(request);
                for (int i = 0; i < path.Length; i++)
                {
                    Require(path[i].Same(verified[i]), "目标控件位置已改变，请重新观察。");
                    ProbeClient(request, path[i], ct, clock);
                    CheckVisiblePath(request, path[i]);
                }

                CheckAge(request.ObservedAt);
                CheckStop(ct, clock);
                IntPtr receiver = path[0].Window;
                if (request.Op == "scroll")
                {
                    var point = VerifyRoute(request, path, 0, IntPtr.Zero);
                    bool sent = false;
                    SendAction(request, receiver, MouseWheel, (request.Delta * WheelNotch) << 16,
                        point.Screen, ct, clock, ref sent);
                    CheckStop(ct, clock);
                    return;
                }

                var last = path[0].Client;
                bool release = false, upAttempted = false;
                try
                {
                    int clicks = request.Op == "double" ? 2 : 1;
                    var doubleClock = Stopwatch.StartNew();
                    for (int click = 0; click < clicks; click++)
                    {
                        var first = VerifyRoute(request, path, 0, IntPtr.Zero);
                        if (click == 1)
                            Require(doubleClock.ElapsedMilliseconds < GetDoubleClickTime(), "双击间隔已超时。");
                        CheckStop(ct, clock);
                        last = first.Client;
                        upAttempted = false;
                        SendAction(request, receiver, click == 0 ? ButtonDown : DoubleClick, LeftButton, last, ct, clock, ref release);
                        for (int i = 1; i < path.Length; i++)
                        {
                            if (ct.WaitHandle.WaitOne(dragDelay))
                                CheckStop(ct, clock);
                            var move = VerifyRoute(request, path, i, receiver);
                            last = move.Client;
                            SendAction(request, receiver, MouseMove, LeftButton, last, ct, clock, ref release);
                        }
                        var end = VerifyRoute(request, path, path.Length - 1, receiver);
                        CheckStop(ct, clock);
                        last = end.Client;
                        SendAction(request, receiver, ButtonUp, 0, last, ct, clock, ref upAttempted);
                        release = false;
                        CheckStop(ct, clock);
                    }
                }
                finally
                {
                    if (release)
                        Release(request, path[0], last, upAttempted);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException("图片坐标操作已停止。", ct);
        }
        catch (PointerFailure) { throw; }
        catch (Exception e) { throw new PointerFailure("图片坐标操作失败，结果可能不完整。请重新观察。", e); }
        finally { Leave(applying, key); }
    }

    internal sealed class PointerFailure : InvalidOperationException
    {
        public PointerFailure(string message, Exception inner = null) : base(message, inner) { }
    }

    static void Require(bool ok, string message)
    {
        if (!ok)
            throw new PointerFailure(message);
    }

    static void RequireWorker()
    {
        Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA,
            "图片坐标操作须在 MTA 工作线程上运行。");
    }

    static void CheckStop(CancellationToken ct, Stopwatch clock)
    {
        ct.ThrowIfCancellationRequested();
        Require(clock.ElapsedMilliseconds < ActionTimeoutMs, "图片坐标操作超时，请重新观察。");
    }

    static void CheckAge(DateTime created)
    {
        var age = DateTime.UtcNow - created;
        Require(age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(1), "截图已过期，请重新观察。");
    }

    sealed class Observation
    {
        public readonly Target Target;
        public readonly Placement Position;
        public readonly BitmapSource Image;
        public readonly DateTime Time;
        public bool Used;
        public Validation Validated;

        public Observation(Target target, Placement position, BitmapSource image, DateTime time)
        {
            Target = target;
            Position = position;
            Image = image;
            Time = time;
        }
    }

    sealed class Validation
    {
        readonly string op;
        readonly int delta;
        readonly bool foreground;
        readonly Route[] path;

        public Validation(Request request, Route[] path)
        {
            op = request.Op;
            delta = request.Delta;
            foreground = request.Foreground;
            this.path = path;
        }

        public void Check(Request request, Route[] current)
        {
            Require(foreground == request.Foreground && op == request.Op &&
                (op != "scroll" || delta == request.Delta) && current.Length == path.Length,
                "操作参数与已验证请求不同，请重新确认。");
            for (int i = 0; i < path.Length; i++)
                Require(current[i].Same(path[i]), "操作坐标或控件与已验证请求不同，请重新确认。");
        }
    }

    sealed class Request
    {
        public Action BeforeDispatch;
        public readonly Observation Observation;
        public readonly Target Target;
        public readonly Placement Position;
        public readonly DateTime ObservedAt;
        public readonly ExactPixels Picture;
        public readonly string Op;
        public readonly int Delta;
        public readonly bool Foreground;
        public readonly Pixel[] Pixels;

        public Request(View view, PointAction action, bool foreground)
        {
            Require(view != null && view.image != null && view.target != null && !view.truncated,
                "图片坐标操作需要通过隐私检查的完整窗口截图。");
            Require(action != null, "缺少图片坐标操作。");
            Op = action.op;
            Delta = action.delta;
            Foreground = foreground;
            Require(Op == "click" || Op == "double" || Op == "scroll" || Op == "drag", "不支持的图片坐标操作。");
            Require(Op != "scroll" || (Delta != 0 && Delta >= -273 && Delta <= 273), "滚轮格数须为 -273 至 273 的非零整数。");
            ObservedAt = view.created;
            CheckAge(ObservedAt);
            var image = view.image;
            Require(image.IsFrozen, "截图仍可更改，请重新观察。");
            var target = view.target;
            Target = new Target { H = target.H, Pid = target.Pid, Start = target.Start, Title = target.Title, Exe = target.Exe };
            CheckDesktop();
            CheckProcess(Target);
            Position = ReadPlacement(Target, IntPtr.Zero, foreground);
            double scaleX, scaleY;
            Picture = Unscaled(image, Position.Frame, out scaleX, out scaleY);
            var start = ToPixel(image, Picture, scaleX, scaleY, action.x, action.y);
            if (Op == "drag")
            {
                var end = ToPixel(image, Picture, scaleX, scaleY, action.endX, action.endY);
                int distance = Math.Max(Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
                Require(distance != 0, "拖动起点与终点须对应不同的截图像素。");
                int steps = Math.Min(distance, Math.Min(32, Math.Max(2, (distance + 23) / 24)));
                Pixels = new Pixel[steps + 1];
                for (int i = 0; i <= steps; i++)
                    Pixels[i] = new Pixel(start.X + (end.X - start.X) * i / steps, start.Y + (end.Y - start.Y) * i / steps);
            }
            else
            {
                Pixels = new[] { start };
            }
            Observation = Observations.GetValue(view, _ => new Observation(Target, Position, image, ObservedAt));
            Require(!Volatile.Read(ref Observation.Used), "此截图已用于操作，请重新观察。");
            Require(Observation.Image == image && Observation.Time == ObservedAt && Observation.Target.H == Target.H &&
                Observation.Target.Pid == Target.Pid && Observation.Target.Start == Target.Start && Observation.Position.Same(Position),
                "截图或窗口几何已改变，请重新观察。");
        }
    }

    static ExactPixels Unscaled(BitmapSource image, Box frame, out double scaleX, out double scaleY)
    {
        scaleX = scaleY = 1;
        BitmapSource source = image;
        if (GraphicsBridge.TryOriginal(image, out var paired))
        {
            Require(paired.PixelWidth == frame.Width &&
                paired.PixelHeight == frame.Height && image.PixelWidth <= paired.PixelWidth && image.PixelHeight <= paired.PixelHeight,
                "原始画面与窗口边界不一致，请重新观察。");
            scaleX = image.PixelWidth / (double)paired.PixelWidth;
            scaleY = image.PixelHeight / (double)paired.PixelHeight;
            return paired;
        }
        var transformed = image as TransformedBitmap;
        if (transformed != null)
        {
            var scale = transformed.Transform as ScaleTransform;
            Require(scale != null && scale.CenterX == 0 && scale.CenterY == 0 && scale.ScaleX > 0 && scale.ScaleY > 0 &&
                scale.ScaleX == scale.ScaleY && scale.ScaleX <= 1, "无法恢复截图的原始比例。");
            source = transformed.Source;
            scaleX = scale.ScaleX;
            scaleY = scale.ScaleY;
        }
        // WGC captures the visible DWM frame. Never infer its origin from GetWindowRect's invisible resize margins.
        Require(source != null && source.Format == PixelFormats.Bgra32 && source.PixelWidth == frame.Width &&
            source.PixelHeight == frame.Height && Math.Abs(source.PixelWidth * scaleX - image.PixelWidth) <= 1 &&
            Math.Abs(source.PixelHeight * scaleY - image.PixelHeight) <= 1, "WGC 像素尺寸与 DWM 可见边框不一致，请重新观察。");
        return new ExactPixels(source);
    }

    static Pixel ToPixel(BitmapSource shown, ExactPixels source, double sx, double sy, int x, int y)
    {
        Require(x >= 0 && y >= 0 && x < shown.PixelWidth && y < shown.PixelHeight, "坐标超出截图范围。");
        var pixel = new Pixel((int)((x + 0.5) / sx), (int)((y + 0.5) / sy));
        Require(pixel.X < source.PixelWidth && pixel.Y < source.PixelHeight, "坐标无法匹配原始截图边缘。");
        return pixel;
    }

    const int CheckRadius = 12;
    static Int32Rect RecheckArea(ExactPixels source, Pixel[] points)
    {
        int left = source.PixelWidth, top = source.PixelHeight, right = 0, bottom = 0;
        foreach (var p in points)
        {
            left = Math.Min(left, Math.Max(0, p.X - CheckRadius));
            top = Math.Min(top, Math.Max(0, p.Y - CheckRadius));
            right = Math.Max(right, Math.Min(source.PixelWidth, p.X + CheckRadius + 1));
            bottom = Math.Max(bottom, Math.Min(source.PixelHeight, p.Y + CheckRadius + 1));
        }
        Require(right > left && bottom > top, "无法复核操作区域，请重新读取。");
        return new Int32Rect(left, top, right - left, bottom - top);
    }

    static BitmapSource Recapture(Request request, Int32Rect area, CancellationToken ct, Stopwatch clock)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var key = request.Target.H;
        if (!Enter(capturing, key))
        {
            stop.Dispose();
            throw new PointerFailure("上一次窗口复检仍在结束，请稍后重新观察。");
        }
        var worker = Task.Run(() =>
        {
            try
            {
                using (new DpiScope(PhysicalDpi))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    CheckDesktop();
                    CheckProcess(request.Target);
                    RequirePlacement(request, IntPtr.Zero);
                    // Recheck privacy before collecting another frame. The image stays in this process.
                    var fresh = Desktop.Scan(request.Target, true, stop.Token, true, false, 1440,
                        area, request.Picture.PixelWidth, request.Picture.PixelHeight);
                    RequirePlacement(request, IntPtr.Zero);
                    Require(fresh.image.Format == PixelFormats.Bgra32 && fresh.image.PixelWidth == area.Width &&
                        fresh.image.PixelHeight == area.Height && fresh.crop == area, "操作区域尺寸已改变，请重新读取。");
                    return fresh.image;
                }
            }
            finally { Leave(capturing, key); }
        });
        try
        {
            int remaining = Math.Min(CaptureTimeoutMs, Remaining(clock));
            Require(worker.Wait(remaining, ct), "窗口隐私或截图复检超时，操作已停止。");
            return worker.Result;
        }
        catch (AggregateException e)
        {
            ct.ThrowIfCancellationRequested();
            var known = e.InnerException as PointerFailure;
            if (known != null)
                throw known;
            throw new PointerFailure("窗口隐私或截图复检失败，请重新观察。", e.InnerException);
        }
        finally
        {
            stop.Cancel();
            worker.ContinueWith(completed =>
            {
                if (completed.IsFaulted)
                    GC.KeepAlive(completed.Exception);
                stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    static void MatchPixels(ExactPixels original, BitmapSource fresh, Pixel[] points, Int32Rect area)
    {
        const int radius = CheckRadius;
        byte[] before = new byte[(radius * 2 + 1) * (radius * 2 + 1) * 4];
        byte[] after = new byte[before.Length];
        foreach (var point in points)
        {
            int left = Math.Max(0, point.X - radius), top = Math.Max(0, point.Y - radius);
            int width = Math.Min(original.PixelWidth, point.X + radius + 1) - left;
            int height = Math.Min(original.PixelHeight, point.Y + radius + 1) - top;
            var patch = new Int32Rect(left, top, width, height);
            int stride = width * 4;
            original.CopyPixels(patch, before, stride, 0);
            fresh.CopyPixels(new Int32Rect(left - area.X, top - area.Y, width, height), after, stride, 0);
            int center = (point.Y - top) * stride + (point.X - left) * 4;
            Require(before[center + 3] >= 240 && after[center + 3] >= 240, "动作落在透明或受保护的画面区域。");
            bool hasColor = false;
            for (int i = 0; i < stride * height; i++)
            {
                Require(Math.Abs(before[i] - after[i]) <= 3, "动作附近的画面已改变，请重新观察。");
                if ((i & 3) != 3 && before[i] > 3)
                    hasColor = true;
            }
            Require(hasColor, "动作附近的画面不可辨认，请重新观察。");
        }
    }

    static Route[] RoutePath(Request request)
    {
        RequirePlacement(request, IntPtr.Zero);
        var path = new Route[request.Pixels.Length];
        using (new DpiScope(request.Position.Context))
        {
            for (int i = 0; i < path.Length; i++)
            {
                path[i] = FindReceiver(request, request.Pixels[i]);
                Require(path[i].Window == path[0].Window, "拖动路径必须位于同一个客户端控件内。");
            }
        }
        if (request.Op == "double")
            Require((GetClassLongW(path[0].Window, -26) & 8) != 0, "目标控件未声明支持双击消息。");
        return path;
    }

    static Route VerifyRoute(Request request, Route[] path, int i, IntPtr allowCapture)
    {
        RequirePlacement(request, allowCapture);
        using (new DpiScope(request.Position.Context))
        {
            var route = FindReceiver(request, request.Pixels[i]);
            Require(route.Same(path[i]), "目标控件、位置或边界已变化，操作已停止。");
            CheckVisiblePath(request, route);
            return route;
        }
    }

    static void RequirePlacement(Request request, IntPtr allowCapture)
    {
        Require(request.Position.Same(ReadPlacement(request.Target, allowCapture, request.Foreground)),
            "窗口边框、位置或 DPI 已改变，请重新观察。");
    }

    static Placement ReadPlacement(Target target, IntPtr allowCapture, bool foreground)
    {
        uint thread = CheckWindow(target.H, target, 0, foreground, out bool layered);
        Require(GetWindow(target.H, 4) == IntPtr.Zero, "已停止对拥有者弹窗的图片坐标操作。");
        var popup = GetLastActivePopup(target.H);
        Require(popup == target.H || !Native.IsWindowVisible(popup), "目标窗口上有活动弹窗，请先处理弹窗。");
        uint affinity;
        Require(GetWindowDisplayAffinity(target.H, out affinity) && affinity == 0, "目标窗口的截图保护状态不允许图片坐标操作。");
        int cloaked;
        Require(DwmGetWindowAttribute(target.H, 14, out cloaked, sizeof(int)) == 0 && cloaked == 0,
            "目标窗口当前不可见。");
        var gui = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
        Require(GetGUIThreadInfo(thread, ref gui) && (gui.Flags & 0x1E) == 0 &&
            (gui.Capture == IntPtr.Zero || gui.Capture == allowCapture), "目标窗口正在处理菜单、移动或其他鼠标操作。");
        Box frame = default(Box), outer = default(Box), client;
        Pixel origin = default(Pixel);
        var context = GetWindowDpiAwarenessContext(target.H);
        uint dpi = GetDpiForWindow(target.H);
        Require(context != IntPtr.Zero && dpi != 0 && GetWindowRect(target.H, out outer) &&
            DwmGetWindowAttribute(target.H, 9, out frame, Marshal.SizeOf(typeof(Box))) == 0 && frame.Valid,
            "无法验证窗口的 DWM 边框或 DPI。");
        using (new DpiScope(context))
        {
            Require(GetClientRect(target.H, out client) && client.Valid && ClientToScreen(target.H, ref origin),
                "无法验证窗口客户端边界。");
        }
        return new Placement { Frame = frame, Outer = outer, Client = client, Origin = origin,
            Context = context, Dpi = dpi, Thread = thread, Layered = layered };
    }

    static uint CheckWindow(IntPtr hwnd, Target target, uint expectedThread, bool foreground, out bool layered)
    {
        int pid;
        uint thread = Native.GetWindowThreadProcessId(hwnd, out pid);
        Require(thread != 0 && (expectedThread == 0 || thread == expectedThread) && pid == target.Pid &&
            Native.GetAncestor(hwnd, 2) == target.H && Native.IsWindowVisible(hwnd) && IsWindowEnabled(hwnd) && !Native.IsIconic(hwnd),
            "目标窗口或控件已关闭、隐藏、禁用或改变身份。");
        int style = GetWindowLongW(hwnd, -16), ex = GetWindowLongW(hwnd, -20);
        layered = (ex & Layered) != 0;
        int unsupported = ex & (AmbiguousStyles | (foreground ? 0 : Layered));
        if (unsupported != 0)
            TraceBook.Mark(TraceEvent.PointStyle, unsupported);
        Require(unsupported == 0, layered && !foreground && (ex & AmbiguousStyles) == 0
            ? "这个窗口需要切到前台才能核对画面落点。" : "这个窗口的落点无法可靠定位。");
        Require(hwnd != GetDesktopWindow() && hwnd != GetShellWindow(), "系统桌面不支持图片坐标操作。");
        string cls = ClassName(hwnd);
        Require(cls != "#32768" && cls != "Shell_TrayWnd" && cls != "Shell_SecondaryTrayWnd" && cls != "WorkerW" && cls != "Progman",
            "系统菜单或桌面区域不支持图片坐标操作。");
        bool edit = cls.Equals("Edit", StringComparison.OrdinalIgnoreCase) || cls.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) ||
            (cls.StartsWith("WindowsForms", StringComparison.Ordinal) && cls.IndexOf(".EDIT.", StringComparison.OrdinalIgnoreCase) >= 0);
        Require(!edit || (style & 0x20) == 0, "密码控件不支持图片坐标操作。");
        return thread;
    }

    static string ClassName(IntPtr hwnd)
    {
        var name = new StringBuilder(256);
        Require(GetClassName(hwnd, name, name.Capacity) > 0, "无法验证控件类。");
        return name.ToString();
    }

    static Route FindReceiver(Request request, Pixel imagePoint)
    {
        var position = request.Position;
        var physical = new Pixel(position.Frame.Left + imagePoint.X, position.Frame.Top + imagePoint.Y);
        var screen = physical;
        var root = request.Target.H;
        Require(PhysicalToLogicalPointForPerMonitorDPI(root, ref screen), "无法转换目标窗口 DPI 坐标。");
        var roundTrip = screen;
        Require(LogicalToPhysicalPointForPerMonitorDPI(root, ref roundTrip) &&
            Math.Abs((long)roundTrip.X - physical.X) <= 1 && Math.Abs((long)roundTrip.Y - physical.Y) <= 1,
            "目标 DPI 坐标映射不确定。");
        Pack(screen); // WM_NCHITTEST and WM_MOUSEWHEEL use signed screen coordinates.
        var window = root;
        bool layered = false;
        for (int i = 0; i < 32; i++)
        {
            CheckWindow(window, request.Target, position.Thread, request.Foreground, out bool windowLayered);
            layered |= windowLayered;
            Require(AreDpiAwarenessContextsEqual(position.Context, GetWindowDpiAwarenessContext(window)) &&
                GetDpiForWindow(window) == position.Dpi, "子控件 DPI 与目标窗口不一致。");
            var client = screen;
            Box bounds = default(Box);
            Require(ScreenToClient(window, ref client) && GetClientRect(window, out bounds) && bounds.Contains(client),
                "坐标超出客户端，无法操作标题栏、窗口边框或非客户端滚动条。");
            Pack(client);
            // Keep disabled and transparent children in hit testing so they are rejected instead of clicking through.
            var child = ChildWindowFromPointEx(window, client, 1);
            Require(child != IntPtr.Zero, "无法确定坐标对应的子控件。");
            if (child == window)
                return new Route { Window = window, Screen = screen, Physical = physical, Client = client,
                    Bounds = bounds, Class = ClassName(window), Layered = layered };
            window = child;
        }
        throw new PointerFailure("子控件层级过深，无法安全确认落点。");
    }

    static void ProbeClient(Request request, Route route, CancellationToken ct, Stopwatch clock)
    {
        CheckStop(ct, clock);
        var root = request.Target.H;
        using (new DpiScope(request.Position.Context))
        {
            CheckWindow(root, request.Target, request.Position.Thread, request.Foreground, out _);
            Require(Send(root, HitTest, 0, Pack(route.Screen), Math.Min(MessageTimeoutMs, Remaining(clock))) == new IntPtr(1),
                "所选坐标属于窗口的非客户端区域。");
            if (route.Window == root)
                return;
            CheckStop(ct, clock);
            CheckWindow(route.Window, request.Target, request.Position.Thread, request.Foreground, out _);
            Require(Send(route.Window, HitTest, 0, Pack(route.Screen), Math.Min(MessageTimeoutMs, Remaining(clock))) == new IntPtr(1),
                "所选坐标属于控件的非客户端区域。");
        }
    }

    static void CheckVisiblePath(Request request, Route route)
    {
        if (!route.Layered) return;
        Require(Native.GetForegroundWindow() == request.Target.H && WindowFromPhysicalPoint(route.Physical) == route.Window,
            "画面落点被遮挡或目标已离开前台，请重新观察。");
    }

    static void SendAction(Request request, IntPtr receiver, int message, int flags, Pixel point, CancellationToken ct,
        Stopwatch clock, ref bool attempted)
    {
        using (new DpiScope(request.Position.Context))
        {
            CheckDesktop();
            CheckWindow(receiver, request.Target, request.Position.Thread, request.Foreground, out _);
            var parameter = Pack(point);
            CheckStop(ct, clock);
            int timeout = Math.Min(MessageTimeoutMs, Remaining(clock));
            Require(timeout > 0, "图片坐标操作超时，请重新观察。");
            request.BeforeDispatch?.Invoke();
            Volatile.Write(ref request.Observation.Used, true);
            attempted = true;
            Send(receiver, message, flags, parameter, timeout);
        }
    }

    static void Release(Request request, Route receiver, Pixel last, bool upAttempted)
    {
        // A timeout can occur after delivery. Cancel the same recipient, and balance a possible down only once.
        try
        {
            CheckProcess(request.Target);
            using (new DpiScope(request.Position.Context))
            {
                if (!SameReceiver(request, receiver))
                    return;
                try
                {
                    Send(receiver.Window, CancelMode, 0, IntPtr.Zero, CleanupTimeoutMs);
                }
                catch (PointerFailure) { }
                if (upAttempted)
                    return;
                Box client;
                if (SameReceiver(request, receiver) && GetClientRect(receiver.Window, out client) && client.Contains(last))
                    Send(receiver.Window, ButtonUp, 0, Pack(last), CleanupTimeoutMs);
            }
        }
        catch (Exception) { /* Preserve the original failure. A closed or hung recipient may never acknowledge cleanup. */ }
    }

    static bool SameReceiver(Request request, Route receiver)
    {
        int pid;
        return Native.GetWindowThreadProcessId(receiver.Window, out pid) == request.Position.Thread && pid == request.Target.Pid &&
            Native.GetAncestor(receiver.Window, 2) == request.Target.H && ClassName(receiver.Window) == receiver.Class &&
            AreDpiAwarenessContextsEqual(request.Position.Context, GetWindowDpiAwarenessContext(receiver.Window)) &&
            GetDpiForWindow(receiver.Window) == request.Position.Dpi;
    }

    static IntPtr Send(IntPtr window, int message, int flags, IntPtr point, int timeout)
    {
        IntPtr result;
        Require(timeout > 0, "图片坐标操作超时，请重新观察。");
        Require(SendMessageTimeout(window, (uint)message, new IntPtr(flags), point, 0x23, (uint)timeout, out result) != IntPtr.Zero,
            message == HitTest ? "客户端命中检查超时或被拒绝。" : "窗口消息未获确认，结果可能不完整。请重新观察，勿直接重试。");
        return result;
    }

    static int Remaining(Stopwatch clock) => (int)Math.Max(0, ActionTimeoutMs - clock.ElapsedMilliseconds);

    static IntPtr Pack(Pixel point)
    {
        Require(point.X >= short.MinValue && point.X <= short.MaxValue && point.Y >= short.MinValue && point.Y <= short.MaxValue,
            "坐标无法用 Win32 鼠标消息表示。");
        return new IntPtr(((point.Y & 0xFFFF) << 16) | (point.X & 0xFFFF));
    }

    internal static void CheckProcess(Target target)
    {
        int session, ownSession;
        int own;
        using (var current = Process.GetCurrentProcess())
            own = current.Id;
        Require(target.Pid > 0 && target.Pid != own && ProcessIdToSessionId(own, out ownSession) && ownSession > 0 &&
            ProcessIdToSessionId(target.Pid, out session) && session == ownSession,
            "目标进程已退出或不属于当前登录会话，仅允许同一会话的其他普通应用窗口。");
        using (var process = OpenProcess(0x00101000, false, target.Pid))
        {
            long created, exit, kernel, user;
            Require(!process.IsInvalid && WaitForSingleObject(process, 0) == 258 && GetProcessTimes(process, out created, out exit, out kernel, out user) &&
                DateTime.FromFileTimeUtc(created).Ticks == target.Start, "无法验证目标进程身份。");
            SafeAccessTokenHandle token;
            Require(OpenProcessToken(process, 0x0008, out token), "无法验证目标进程权限。");
            using (token)
            using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
            using (var current = WindowsIdentity.GetCurrent())
            {
                Require(owner.User != null && owner.User.Equals(current.User), "目标进程不属于当前用户。");
                Require(TokenFlag(token, 20) == 0 && TokenFlag(token, 26) == 0 && TokenFlag(token, 29) == 0,
                    "提升、UIAccess 或应用容器进程不支持图片坐标操作。");
                int length;
                GetTokenBuffer(token, 25, IntPtr.Zero, 0, out length);
                Require(length > IntPtr.Size && length <= 1024, "无法读取目标进程完整性级别。");
                IntPtr label = Marshal.AllocHGlobal(length);
                try
                {
                    int returned;
                    Require(GetTokenBuffer(token, 25, label, length, out returned) &&
                        new SecurityIdentifier(Marshal.ReadIntPtr(label)).Value == "S-1-16-8192", "仅允许普通中等完整性窗口。");
                }
                finally { Marshal.FreeHGlobal(label); }
            }
        }
    }

    static int TokenFlag(SafeAccessTokenHandle token, int kind)
    {
        int result, length;
        Require(GetTokenInteger(token, kind, out result, sizeof(int), out length) && length == sizeof(int),
            "无法读取目标进程的安全属性。");
        return result;
    }

    internal static void CheckDesktop()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 0x0001);
        Require(desktop != IntPtr.Zero, "无法验证当前输入桌面，操作已停止。");
        try
        {
            Require(IsOrdinaryDesktop(desktop) && IsOrdinaryDesktop(GetThreadDesktop(GetCurrentThreadId())),
                "图片坐标操作仅支持普通交互桌面。");
        }
        finally { CloseDesktop(desktop); }
    }

    static bool IsOrdinaryDesktop(IntPtr desktop)
    {
        var name = new StringBuilder(128);
        int length;
        return desktop != IntPtr.Zero && GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out length) &&
            name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
    }

    sealed class DpiScope : IDisposable
    {
        readonly IntPtr prior;
        public DpiScope(IntPtr context)
        {
            prior = SetThreadDpiAwarenessContext(context);
            Require(prior != IntPtr.Zero, "无法设置线程坐标转换所需的 DPI 上下文。");
        }
        public void Dispose()
        {
            SetThreadDpiAwarenessContext(prior);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Pixel
    {
        public int X, Y;
        public Pixel(int x, int y)
        {
            X = x;
            Y = y;
        }
        public bool Same(Pixel other) => X == other.X && Y == other.Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public bool Valid => Width > 0 && Height > 0;
        public bool Contains(Pixel p) => p.X >= Left && p.X < Right && p.Y >= Top && p.Y < Bottom;
        public bool Same(Box b) => Left == b.Left && Top == b.Top && Right == b.Right && Bottom == b.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Box CaretRect;
    }

    struct Placement
    {
        public Box Frame, Outer, Client;
        public Pixel Origin;
        public IntPtr Context;
        public uint Dpi, Thread;
        public bool Layered;
        public bool Same(Placement other) => Dpi == other.Dpi && Thread == other.Thread && Frame.Same(other.Frame) &&
            Outer.Same(other.Outer) && Client.Same(other.Client) && Origin.Same(other.Origin) &&
            Layered == other.Layered && AreDpiAwarenessContextsEqual(Context, other.Context);
    }

    struct Route
    {
        public IntPtr Window;
        public Pixel Screen, Physical, Client;
        public Box Bounds;
        public string Class;
        public bool Layered;
        public bool Same(Route other) => Window == other.Window && Screen.Same(other.Screen) && Client.Same(other.Client) &&
            Physical.Same(other.Physical) && Bounds.Same(other.Bounds) && Class == other.Class && Layered == other.Layered;
    }

    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
    [DllImport("user32")] static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
    [DllImport("user32")] static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] static extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr window, ref Pixel point);
    [DllImport("user32")] static extern bool LogicalToPhysicalPointForPerMonitorDPI(IntPtr window, ref Pixel point);
    [DllImport("user32")] static extern bool GetClientRect(IntPtr window, out Box rect);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr window, out Box rect);
    [DllImport("user32")] static extern bool ClientToScreen(IntPtr window, ref Pixel point);
    [DllImport("user32")] static extern bool ScreenToClient(IntPtr window, ref Pixel point);
    [DllImport("user32")] static extern IntPtr ChildWindowFromPointEx(IntPtr window, Pixel point, uint flags);
    [DllImport("user32")] static extern IntPtr WindowFromPhysicalPoint(Pixel point);
    [DllImport("user32")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32")] static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32")] static extern IntPtr GetLastActivePopup(IntPtr window);
    [DllImport("user32")] static extern IntPtr GetDesktopWindow();
    [DllImport("user32")] static extern IntPtr GetShellWindow();
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32")] static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32")] static extern uint GetClassLongW(IntPtr window, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32")] static extern uint GetDoubleClickTime();
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr window,
        uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out Box value, int size);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int size);
    [DllImport("user32")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr obj, int index,
        StringBuilder value, int size, out int needed);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("kernel32")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32")] static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("advapi32")] static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32", EntryPoint = "GetTokenInformation")]
    static extern bool GetTokenInteger(SafeAccessTokenHandle token, int kind,
        out int value, int length, out int returned);
    [DllImport("advapi32", EntryPoint = "GetTokenInformation")]
    static extern bool GetTokenBuffer(SafeAccessTokenHandle token, int kind,
        IntPtr buffer, int length, out int returned);
}
