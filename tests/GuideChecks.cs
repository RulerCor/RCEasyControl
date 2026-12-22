using System;
using System.Collections.Generic;
using System.Diagnostics;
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

static class GuideChecks
{
    const uint ShowWithoutActivation = 0x0250, MoveWithoutActivation = 0x0214;
    const int ExTransparent = 0x20, ExToolWindow = 0x80, ExLayered = 0x80000, ExNoActivate = 0x08000000;
    static int passed;

    [STAThread]
    public static int Main()
    {
        try
        {
            var name = new StringBuilder(128);
            Require(GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), 2, name,
                name.Capacity * 2, out _) && name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
                "仅能通过 PrivateRun 在自建隔离桌面执行");
            Group("原图和缩放像素映射", CheckPixels);
            Group("前台授权及原生穿透", CheckActivation);
            Group("指针、笔迹、箭头、框、便笺和撤回", CheckAnnotations);
            Group("便笺、定位标注和箭头的四色像素", CheckCaptionTones);
            Group("图层配色隔离和即时更新", CheckCaptionInstances);
            Group("原生控件、过渡与减动效", CheckControl);
            Group("无障碍控件的坐标复检", CheckAutomation);
            Group("DPI 不感知目标的物理坐标", CheckUnaware);
            Group("窗口移动、缩放、关闭及旧帧", CheckPlacement);
            Group("目标身份、图层漂移和重绘时失效", CheckLivePlacement);
            Group("遮挡、失焦和最小化", CheckVisibility);
            Group("置顶目标的图层顺序", CheckTopmost);
            Group("跨线程取消、清除和释放", CheckCancellation);
            CheckSpanningDisplays();
            Console.WriteLine("通过 {0} 组引导检查。", passed);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Group(string title, Action run)
    {
        run();
        passed++;
        Console.WriteLine("通过  " + title);
    }

    static void CheckPixels()
    {
        var image = Bitmap(1811, 913);
        var frame = new Frame { View = new View { image = image }, Bounds = new Rect(-1920, -75, 1811, 913) };
        Require(GuideOverlay.TryMapPoint(frame, 0, 0, out Point point) && point == frame.Bounds.TopLeft, "原始图起点");
        Require(GuideOverlay.TryMapPoint(frame, 1810, 912, out point) && point == new Point(-110, 837), "原始图终点");
        double scale = 1440.0 / image.PixelWidth;
        var scaled = new TransformedBitmap(image, new ScaleTransform(scale, scale));
        scaled.Freeze();
        frame.View.image = scaled;
        Require(GuideOverlay.TryMapPoint(frame, 400, 221, out point) &&
            point == new Point(-1920 + Math.Floor(400.5 / scale), -75 + Math.Floor(221.5 / scale)), "缩放图的像素中心");
        Require(!GuideOverlay.TryMapPoint(frame, scaled.PixelWidth, 20, out _) &&
            !GuideOverlay.TryMapPoint(frame, 0, -1, out _), "截图越界");
        frame.Bounds = new Rect(-1920, -75, 1812, 913);
        Require(!GuideOverlay.TryMapPoint(frame, 30, 40, out _), "原图尺寸不符");
    }

    static void CheckActivation()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        {
            fixture.Activate();
            var p = new Point(90, 160);
            var screen = fixture.Client.TopLeft + (Vector)p;
            var original = WindowFromPoint(new Pixel(screen));
            Require(original == fixture.Handle, "标记落在练习窗");
            using (var ordinary = new GuideOverlay(fixture.Target, stop.Token, true))
                Require(!ordinary.AddPointer(p) && Surfaces().Length == 0, "隔离桌面无系统前台，正式判定拒绝显示");

            using (var guide = Open(fixture, stop))
            {
                var focus = GetFocus();
                Require(guide.AddPointer(p), "授权后显示指针");
                var surface = Surfaces().Single();
                var style = GetWindowLongW(surface.Handle, -20);
                int required = ExLayered | ExTransparent | ExToolWindow | ExNoActivate;
                Require((style & required) == required, "分层、穿透、工具窗和非激活样式");
                Require(GetActiveWindow() == fixture.Handle && GetFocus() == focus &&
                    !IsWindowEnabledForActivation(surface.Handle, fixture.Handle), "显示和原生鼠标激活查询保留焦点");
                Require(DotAt(screen), "目标像素存在可见标记");
                IntPtr hit = Task.Run(() => WindowFromPoint(new Pixel(screen))).GetAwaiter().GetResult();
                Require(hit == original, "另一线程的系统命中测试穿透实色标记");
                Require(SendMessageW(surface.Handle, 0x0084, IntPtr.Zero, IntPtr.Zero).ToInt64() == -1, "窗口命中查询穿透");
                guide.Clear();
                Require(Surfaces().Length == 0, "清除后无窗口");
            }
        }
    }

    static bool IsWindowEnabledForActivation(IntPtr window, IntPtr fixture)
    {
        var response = SendMessageW(window, 0x0021, fixture, new IntPtr(1 | (0x0201 << 16)));
        return response.ToInt64() != 3;
    }

    static void CheckAnnotations()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            Require(guide.TryGetClientSize(out Size size) && size == fixture.Client.Size, "客户区大小");
            Point a = new Point(36, 85), b = new Point(110, 120), c = new Point(200, 160);
            Require(!guide.Undo() && !guide.AddPointer(new Point(-1, 0)) &&
                !guide.AddArrow(a, a) && !guide.AddBox(Rect.Empty) && !guide.AddStroke(new[] { a }) &&
                !guide.AddStroke(new[] { a, a }) && !guide.AddNote(a, "首行\n次行") &&
                !guide.AddNote(a, new string('字', 37)) && Surfaces().Length == 0, "拒绝无效的笔迹和便笺");
            Require(guide.AddPointer(a), "新增指针");
            Require(guide.AddStroke(new[] { new Point(42, 154), new Point(82, 166), new Point(102, 196) }), "新增笔迹");
            Require(guide.AddArrow(b, c), "新增箭头");
            Require(guide.AddBox(new Rect(192, 31, 86, 58)), "新增框");
            Require(guide.AddNote(new Point(275, 198), "练习便笺"), "新增便笺");
            Require(VisibleText().Contains("练习便笺"), "用 WPF 绘制了短便笺");
            Require(guide.Undo() && !VisibleText().Contains("练习便笺"), "撤回移除最后一笔");
            Require(DotAt(fixture.Client.TopLeft + (Vector)a), "撤回保留先前指针");
            Require(guide.Undo() && guide.Undo() && guide.Undo() && guide.Undo() && !guide.Undo() &&
                Surfaces().Length == 0, "撤回至空后释放图层");
            Require(guide.AddBox(new Rect(new Point(0, 0), fixture.Client.Size)), "框可贴合客户区边线");
            foreach (var h in Surfaces())
            {
                Require(GetWindowRect(h.Handle, out Box bounds), "图层边界");
                Require(bounds.Rect == fixture.Client, "图层裁剪到客户区");
            }
            guide.Clear();
        }
    }

    static readonly Color[] CaptionBackgrounds =
    {
        Color.FromRgb(0x17, 0x1A, 0x1B), Color.FromRgb(0xF5, 0xF5, 0xF1), Colors.Black, Color.FromRgb(0x10, 0x27, 0x45)
    };
    static readonly Color[] CaptionForegrounds = { Colors.White, Colors.Black, Color.FromRgb(0xFF, 0xDE, 0x57), Colors.White };

    static void CheckCaptionTones()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            Require(guide.CaptionTone == 0, "默认深色底白字");
            var note = new Point(fixture.Client.Width - 4, fixture.Client.Height - 4);
            var from = new Point(46, 137);
            var tip = new Point(145, 175);
            var frame = fixture.Observe(true);
            var click = Click(frame, fixture.Client.TopLeft + new Vector(72, 156));
            for (int tone = 0; tone < CaptionBackgrounds.Length; tone++)
            {
                guide.CaptionTone = tone;
                Require(guide.AddNote(note, "角落便笺"), "在客户区边缘添加便笺");
                CheckCaptionPixels(Surfaces().Single(), tone, "角落便笺");
                Require(guide.Undo() && Surfaces().Length == 0, "撤回便笺与底板");

                Require(Complete(guide.ShowAsync(frame, click)), "显示带文字的定位标注");
                CheckCaptionPixels(Surfaces().Single(), tone, "在此点击");
                guide.Clear();

                Require(guide.AddArrow(from, tip), "显示带文字的箭头");
                CheckCaptionPixels(Surfaces().Single(), tone, "指向此处");
                Require(DotAt(fixture.Client.TopLeft + (Vector)(from + (tip - from) * 0.5)), "各配色保留橙色箭身");
                Require(guide.Undo() && Surfaces().Length == 0, "撤回箭头与底板");
            }
            guide.CaptionTone = int.MaxValue;
            Require(guide.CaptionTone == 0, "非法配色回退为默认值");
        }
    }

    static void CheckCaptionInstances()
    {
        using (var fixture = new Fixture())
        using (var firstStop = new CancellationTokenSource())
        using (var secondStop = new CancellationTokenSource())
        using (var first = Open(fixture, firstStop))
        using (var second = Open(fixture, secondStop))
        {
            fixture.Activate();
            first.CaptionTone = 1;
            second.CaptionTone = 3;
            Require(first.AddNote(new Point(35, 80), "第一便笺"), "第一个实例显示");
            var firstSurface = Surfaces().Single();
            Require(!second.AddNote(new Point(35, 80), "重叠便笺") && Surfaces().Single() == firstSurface,
                "仅文字底板重叠时也拒绝覆盖已有图层");
            Require(second.AddNote(new Point(35, 210), "第二便笺"), "第二个实例显示不相交的便笺");
            var secondSurface = Surfaces().Single(surface => surface != firstSurface);
            CheckCaptionPixels(firstSurface, 1, "第一便笺");
            CheckCaptionPixels(secondSurface, 3, "第二便笺");

            first.CaptionTone = 2;
            Require(Surfaces().Contains(firstSurface), "即时重绘复用原图层窗口");
            CheckCaptionPixels(firstSurface, 2, "第一便笺");
            CheckCaptionPixels(secondSurface, 3, "第二便笺");
            firstStop.Cancel();
            Require(Surfaces().Single() == secondSurface, "撤销一个实例只关闭自己的图层");
            first.CaptionTone = 0;
            Require(Surfaces().Single() == secondSurface, "撤销后更换配色也无法重新显示");
        }
    }

    static void CheckControl()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        {
            fixture.Activate();
            var frame = fixture.Observe(false);
            var first = fixture.NativeItem(fixture.Button);
            var next = fixture.NativeItem(fixture.OtherButton);
            frame.View.items.Add(first);
            frame.View.items.Add(next);
            using (var guide = Open(fixture, stop, false))
            {
                Require(Complete(guide.ShowAsync(frame, first)), "首个原生控件");
                Require(DotAt(Center(first.bounds)), "标记对准控件");
                Require(VisibleText().Contains("在此点击") && !VisibleText().Contains("练习值"), "标注使用固定文案");
                Require(Complete(guide.ShowAsync(frame, next)), "第二个原生控件");
                if (SystemParameters.ClientAreaAnimation)
                    Require(DotAt(Center(first.bounds)), "动画从上一标记出发");
                WaitFor(() => DotAt(Center(next.bounds)), "动画最终对准下一控件");
                Move(fixture.OtherButton, 164, 70);
                WaitFor(() => Surfaces().Length == 0, "控件坐标变化后清除");
                Require(!Complete(guide.ShowAsync(frame, next)), "拒绝旧的控件几何");
            }
            using (var guide = Open(fixture, stop))
            {
                frame.View.items.Remove(next);
                next = fixture.NativeItem(fixture.OtherButton);
                frame.View.items.Add(next);
                Require(Complete(guide.ShowAsync(frame, first)) && Complete(guide.ShowAsync(frame, next)) &&
                    DotAt(Center(next.bounds)), "减动效直接定位");
                var unobserved = fixture.NativeItem(fixture.Button);
                Require(!Complete(guide.ShowAsync(frame, unobserved)) && Surfaces().Length == 0, "拒绝观察之外的控件");
            }
        }
    }

    static void CheckAutomation()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            var frame = fixture.Observe(false);
            var read = Task.Run(() =>
            {
                var element = AutomationElement.FromHandle(fixture.Button);
                return new Item
                {
                    node = element,
                    rid = string.Join(".", element.GetRuntimeId()),
                    bounds = element.Current.BoundingRectangle,
                    op = "press",
                    name = "练习值"
                };
            });
            WaitFor(() => read.IsCompleted, "读取自建 UIA 夹具");
            var item = read.GetAwaiter().GetResult();
            frame.View.items.Add(item);
            Require(Complete(guide.ShowAsync(frame, item)) && DotAt(Center(item.bounds)), "用实时 UIA 矩形定位");
            Move(fixture.Button, 41, 36);
            WaitFor(() => Surfaces().Length == 0, "UIA 复检发现坐标已变化");
            Require(!Complete(guide.ShowAsync(frame, item)), "UIA 拒绝旧矩形");
            Move(fixture.Button, 34, 32);
            var pending = guide.ShowAsync(frame, item);
            var replacement = fixture.NativeItem(fixture.OtherButton);
            frame.View.items.Add(replacement);
            Require(Complete(guide.ShowAsync(frame, replacement)) && !Complete(pending), "新标记替换待验证的 UIA 标记");
            Pump(240);
            Require(DotAt(Center(replacement.bounds)), "之前的 UIA 结果不会恢复已替换的标记");
        }
    }

    static void CheckUnaware()
    {
        using (var fixture = new Fixture(true))
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            Require(GetDpiForWindow(fixture.Handle) == 96, "目标为 DPI 不感知窗口");
            var frame = fixture.Observe(true);
            var point = fixture.Client.TopLeft + new Vector(95, 135);
            Require(Complete(guide.ShowAsync(frame, Click(frame, point))) && DotAt(point),
                "DPI 不感知的目标与每显示器感知的叠加层按物理像素对齐");
            var drag = Click(frame, point);
            var end = point + new Vector(120, 31);
            drag.op = "drag";
            drag.endX = (int)(end.X - frame.Bounds.X);
            drag.endY = (int)(end.Y - frame.Bounds.Y);
            Require(Complete(guide.ShowAsync(frame, drag)) && DotAt(point) && DotAt(end), "拖动的起止坐标");
            drag.endX = frame.View.image.PixelWidth;
            Require(!Complete(guide.ShowAsync(frame, drag)) && Surfaces().Length == 0, "拖动终点越界后清除");
        }
    }

    static void CheckPlacement()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            var frame = fixture.Observe(true);
            var point = fixture.Client.TopLeft + new Vector(78, 146);
            var click = Click(frame, point);
            frame.PointGrant = false;
            Require(!Complete(guide.ShowAsync(frame, click)), "拒绝未授权的图片坐标");
            frame.PointGrant = true;
            Require(Complete(guide.ShowAsync(frame, click)) && DotAt(point), "图片坐标投影");
            Require(guide.AddNote(new Point(90, 200), "窗口移动"), "先有便笺");
            var outer = fixture.Outer;
            Move(fixture.Handle, (int)outer.X + 19, (int)outer.Y + 13);
            WaitFor(() => Surfaces().Length == 0, "窗口移动清除标记与便笺", 450);
            Require(!guide.Undo() && !Complete(guide.ShowAsync(frame, click)), "移动后无法恢复旧帧或笔迹");
            frame = fixture.Observe(true);
            point = fixture.Client.TopLeft + new Vector(78, 146);
            Require(Complete(guide.ShowAsync(frame, Click(frame, point))) && DotAt(point), "新帧恢复精确定位");
            outer = fixture.Outer;
            Require(SetWindowPos(fixture.Handle, IntPtr.Zero, 0, 0,
                (int)outer.Width + 8, (int)outer.Height + 8, 0x0216), "调整自建窗口大小");
            WaitFor(() => Surfaces().Length == 0, "窗口缩放后清除", 450);
            frame = fixture.Observe(true);
            frame.View.created = DateTime.UtcNow.AddMinutes(-2);
            Require(!Complete(guide.ShowAsync(frame, Click(frame, point))), "拒绝过期帧");
            Require(guide.AddPointer(new Point(60, 130)), "关闭前显示指针");
            fixture.Dispose();
            WaitFor(() => Surfaces().Length == 0, "窗口销毁后清除", 450);
        }
    }

    static void CheckLivePlacement()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            var stale = new Target { H = fixture.Handle, Pid = fixture.Target.Pid, Start = fixture.Target.Start - 1 };
            using (var unauthorized = new GuideOverlay(stale, stop.Token, true, GetActiveWindow))
                Require(!unauthorized.TryGetClientSize(out Size size) && size.IsEmpty &&
                    !unauthorized.AddPointer(new Point(90, 140)), "进程创建时间不符，拒绝返回尺寸或绘图");

            Require(guide.AddNote(new Point(75, 165), "观察图层"), "显示待复检的图层");
            var handle = Surfaces().Single().Handle;
            Require(GetWindowRect(handle, out Box before), "读取自建图层的位置");
            Move(handle, before.Left + 9, before.Top + 5);
            WaitFor(() => Surfaces().Length == 0, "图层被移出其像素边界后清除", 450);
            Require(!guide.Undo(), "失效图层的内容已清除");

            var frame = fixture.Observe(false);
            var item = fixture.NativeItem(fixture.Button);
            frame.View.items.Add(item);
            Require(Complete(guide.ShowAsync(frame, item)), "重绘前显示控件标注");
            Move(fixture.Button, 48, 37);
            guide.CaptionTone = 3;
            Require(Surfaces().Length == 0, "改色前立即复检定位标注，不重绘已移动的控件");
        }
    }

    static void CheckVisibility()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            var p = new Point(86, 148);
            var screen = fixture.Client.TopLeft + (Vector)p;
            Require(guide.AddPointer(p), "遮挡前显示标记");
            var cover = CreateWindowExW(ExTransparent | ExLayered | ExNoActivate | ExToolWindow, "STATIC",
                "隔离遮挡夹具", unchecked((int)0x80000000), (int)screen.X + 150, (int)screen.Y, 35, 35,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Require(cover != IntPtr.Zero, "创建自建遮挡窗");
            try
            {
                Require(SetLayeredWindowAttributes(cover, 0, 210, 2) && SetWindowPos(cover, new IntPtr(-1),
                    (int)screen.X, (int)screen.Y, 0, 0, ShowWithoutActivation), "创建零面积的可见辅助窗");
                Pump(90);
                Require(DotAt(screen), "零面积的辅助窗没有遮挡");
                Require(SetWindowPos(cover, new IntPtr(-1),
                    (int)screen.X + 150, (int)screen.Y, 35, 35, ShowWithoutActivation), "创建非激活置顶遮挡");
                Pump(90);
                Require(DotAt(screen), "不相交的窗保留标记");
                Move(cover, (int)screen.X - 5, (int)screen.Y - 5);
                Require(GetActiveWindow() == fixture.Handle && WindowFromPoint(new Pixel(screen)) == fixture.Handle,
                    "遮挡窗不夺焦且跳过系统命中");
                WaitFor(() => Surfaces().Length == 0, "仍有焦点但被遮挡时及时清除", 450);
                DestroyWindow(cover);
                cover = IntPtr.Zero;
                Pump(65);
                Require(Surfaces().Length == 0, "遮挡解除后需重新请求");
            }
            finally { if (cover != IntPtr.Zero) DestroyWindow(cover); }

            Require(guide.AddPointer(p), "失焦前显示标记");
            using (var other = new Fixture())
            {
                other.Activate();
                WaitFor(() => Surfaces().Length == 0, "失焦后清除", 450);
            }
            fixture.Activate();
            Require(guide.AddPointer(p), "最小化前显示标记");
            ShowWindow(fixture.Handle, 6);
            WaitFor(() => Surfaces().Length == 0, "最小化后清除", 450);
        }
    }

    static void CheckCancellation()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        {
            fixture.Activate();
            using (var guide = Open(fixture, stop))
            {
                var frame = fixture.Observe(true);
                var point = fixture.Client.TopLeft + new Vector(70, 127);
                Require(Complete(guide.ShowAsync(frame, Click(frame, point))) &&
                    guide.AddNote(new Point(120, 176), "取消测试"), "取消前显示标记和便笺");
                Task.Run(() => stop.Cancel()).GetAwaiter().GetResult();
                WaitFor(() => Surfaces().Length == 0, "工作线程撤销授权后清除", 450);
                Require(!guide.AddPointer(new Point(70, 127)) && !Complete(guide.ShowAsync(frame, Click(frame, point))),
                    "取消后无法再次显示");
            }
            using (var next = new CancellationTokenSource())
            {
                var guide = Open(fixture, next);
                Require(guide.AddPointer(new Point(70, 127)), "独立授权与上次取消隔离");
                guide.Dispose();
                Require(Surfaces().Length == 0 && !guide.AddPointer(new Point(70, 127)), "释放即清除且不可再用");
            }
        }
    }

    static void CheckTopmost()
    {
        using (var fixture = new Fixture())
        using (var stop = new CancellationTokenSource())
        using (var guide = Open(fixture, stop))
        {
            fixture.Activate();
            var topmost = new IntPtr(-1);
            Require(SetWindowPos(fixture.Handle, topmost, 0, 0, 0, 0, 0x0213), "置顶练习窗");
            var client = fixture.Client;
            var cover = CreateWindowExW(ExNoActivate | ExToolWindow, "STATIC", "隔离置顶夹具",
                unchecked((int)0x80000100), (int)client.Right - 55, (int)client.Top + 5, 35, 35,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Require(cover != IntPtr.Zero, "创建另一置顶练习窗");
            try
            {
                Require(SetWindowPos(cover, topmost, (int)client.Right - 55, (int)client.Top + 5, 35, 35,
                    ShowWithoutActivation), "显示另一置顶练习窗");
                Require(guide.AddPointer(new Point(78, 126)), "置顶目标显示指针");
                var surface = Surfaces().Single();
                Require((GetWindowLongW(surface.Handle, -20) & 8) != 0 &&
                    IsAbove(surface.Handle, fixture.Handle) && IsAbove(cover, surface.Handle),
                    "图层位于目标上方及原有置顶窗下方");
                Require(SetWindowPos(fixture.Handle, new IntPtr(-2), 0, 0, 0, 0, 0x0213), "练习窗退出置顶");
                WaitFor(() => Surfaces().Length == 0, "目标图层改变后清除");
            }
            finally { DestroyWindow(cover); }
        }
    }

    static bool IsAbove(IntPtr above, IntPtr window)
    {
        for (int i = 0; window != IntPtr.Zero && i < 512; i++)
        {
            window = GetWindow(window, 3);
            if (window == above)
                return true;
        }
        return false;
    }

    static void CheckSpanningDisplays()
    {
        var displays = System.Windows.Forms.Screen.AllScreens.Select(s => new Rect(s.Bounds.X, s.Bounds.Y,
            s.Bounds.Width, s.Bounds.Height)).ToArray();
        foreach (var left in displays)
            foreach (var right in displays)
            {
                double top = Math.Max(left.Top, right.Top), bottom = Math.Min(left.Bottom, right.Bottom);
                double near = Math.Max(left.Left, right.Left), far = Math.Min(left.Right, right.Right);
                bool horizontal = left.Right == right.Left && bottom - top >= 350 && left.Width >= 250 && right.Width >= 250;
                bool vertical = left.Bottom == right.Top && far - near >= 440 && left.Height >= 200 && right.Height >= 200;
                if (!horizontal && !vertical)
                    continue;
                Group("跨相邻显示器分层和裁剪", () =>
                {
                    using (var fixture = new Fixture())
                    using (var stop = new CancellationTokenSource())
                    using (var guide = Open(fixture, stop))
                    {
                        Move(fixture.Handle, horizontal ? (int)left.Right - 200 : (int)near + 15,
                            horizontal ? (int)top + 15 : (int)left.Bottom - 150);
                        fixture.Activate();
                        Rect client = fixture.Client;
                        double edge = horizontal ? left.Right - client.Left : left.Bottom - client.Top;
                        Require(edge > 15 && edge + 15 < (horizontal ? client.Width : client.Height), "练习窗跨屏");
                        var from = horizontal ? new Point(edge - 15, 100) : new Point(100, edge - 15);
                        var to = horizontal ? new Point(edge + 15, 115) : new Point(115, edge + 15);
                        Require(guide.AddArrow(from, to), "跨屏箭头");
                        var surfaces = Surfaces();
                        Require(surfaces.Length == 2 && surfaces.All(s => GetWindowRect(s.Handle, out Box box) &&
                            (left.Contains(box.Rect) || right.Contains(box.Rect))), "每个图层限制在自己的显示器内");
                        Vector span = to - from;
                        Point start = client.TopLeft + (Vector)from;
                        Point tip = start + span;
                        Require(DotAt(start + span * 0.25) && DotAt(start + span * 0.75), "箭身在接缝两侧均有绘图像素");
                        var tipSurface = surfaces.Single(s => GetWindowRect(s.Handle, out Box box) && box.Rect.Contains(tip));
                        CheckCaptionPixels(tipSurface, 0, "指向此处");
                        Require(VisibleText() == "指向此处", "箭头文字仅显示在尖端所在的显示器上");
                    }
                });
                return;
            }
        Console.WriteLine("跳过  跨相邻显示器实测，隔离桌面无满足夹具尺寸的相邻显示器。");
    }

    static GuideOverlay Open(Fixture fixture, CancellationTokenSource stop, bool reduced = true) =>
        new GuideOverlay(fixture.Target, stop.Token, reduced, GetActiveWindow);

    static PointAction Click(Frame frame, Point screen) => new PointAction
    {
        op = "click",
        x = (int)(screen.X - frame.Bounds.X),
        y = (int)(screen.Y - frame.Bounds.Y)
    };

    static Point Center(Rect r) => new Point(Math.Floor(r.Left + r.Width / 2), Math.Floor(r.Top + r.Height / 2));

    static BitmapSource Bitmap(int w, int h)
    {
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, new byte[checked(w * h * 4)], w * 4);
        bmp.Freeze();
        return bmp;
    }

    static bool Complete(Task<bool> task)
    {
        WaitFor(() => task.IsCompleted, "等待显示结果");
        return task.GetAwaiter().GetResult();
    }

    static void Require(bool value, string check)
    {
        if (!value)
            throw new InvalidOperationException(check);
    }

    static void WaitFor(Func<bool> ready, string check, int timeoutMs = 1600)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready() && elapsed.ElapsedMilliseconds < timeoutMs)
            Pump(15);
        Require(ready(), check);
    }

    static void Pump(int delay)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(delay) };
        timer.Tick += (sender, args) => frame.Continue = false;
        timer.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally { timer.Stop(); }
    }

    static HwndSource[] Surfaces()
    {
        var result = new List<HwndSource>();
        EnumThreadWindows(GetCurrentThreadId(), (h, _) =>
        {
            var source = HwndSource.FromHwnd(h);
            if (Native.IsWindowVisible(h) && source?.RootVisual is DrawingVisual)
                result.Add(source);
            return true;
        }, IntPtr.Zero);
        return result.ToArray();
    }

    static bool DotAt(Point point)
    {
        foreach (var source in Surfaces())
        {
            if (!GetWindowRect(source.Handle, out Box box) || !box.Rect.Contains(point))
                continue;
            int x = (int)point.X - box.Left, y = (int)point.Y - box.Top;
            if (x < 0 || x >= box.Right - box.Left || y < 0 || y >= box.Bottom - box.Top)
                continue;
            var bitmap = Rasterize(source, box);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            if (pixel[3] > 200 && pixel[2] > 220 && pixel[1] >= 75 && pixel[1] <= 145 && pixel[0] < 95)
                return true;
        }
        return false;
    }

    static void CheckCaptionPixels(HwndSource source, int tone, string caption)
    {
        Require(ReadDrawing(((DrawingVisual)source.RootVisual).Drawing) == caption, "图层文字为" + caption);
        Require(GetWindowRect(source.Handle, out Box box), "读取文字图层边界");
        var bitmap = Rasterize(source, box);
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        Require(CountColor(pixels, CaptionBackgrounds[tone], 0) > 100, "底板实色像素，配色 " + tone);
        Require(CountColor(pixels, CaptionForegrounds[tone], 24) > 8, "字形像素，配色 " + tone);
    }

    static int CountColor(byte[] pixels, Color color, int tolerance)
    {
        int count = 0;
        for (int i = 0; i < pixels.Length; i += 4)
            if (pixels[i + 3] == 255 && Math.Abs(pixels[i] - color.B) <= tolerance &&
                Math.Abs(pixels[i + 1] - color.G) <= tolerance && Math.Abs(pixels[i + 2] - color.R) <= tolerance)
                count++;
        return count;
    }

    static RenderTargetBitmap Rasterize(HwndSource source, Box box)
    {
        double dpi = GetDpiForWindow(source.Handle);
        var bitmap = new RenderTargetBitmap(box.Right - box.Left, box.Bottom - box.Top, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(source.RootVisual);
        return bitmap;
    }

    static string VisibleText() => string.Concat(Surfaces().Select(s => ReadDrawing(((DrawingVisual)s.RootVisual).Drawing)));

    static string ReadDrawing(Drawing drawing)
    {
        if (drawing is DrawingGroup group)
            return string.Concat(group.Children.Select(ReadDrawing));
        if (drawing is GlyphRunDrawing glyphs && glyphs.GlyphRun.Characters != null)
            return new string(glyphs.GlyphRun.Characters.ToArray());
        return "";
    }

    static void Move(IntPtr hwnd, int x, int y) =>
        Require(SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, MoveWithoutActivation | 1), "移动自建窗口");

    sealed class Fixture : IDisposable
    {
        public IntPtr Handle;
        public readonly IntPtr Button, OtherButton;
        public readonly Target Target;
        public Rect Client
        {
            get
            {
                var info = new WindowInfo { Size = Marshal.SizeOf(typeof(WindowInfo)) };
                Require(GetWindowInfo(Handle, ref info), "读取练习窗客户区");
                return info.Client.Rect;
            }
        }

        public Rect Outer
        {
            get
            {
                Require(GetWindowRect(Handle, out Box box), "读取练习窗外框");
                return box.Rect;
            }
        }

        public Fixture(bool unaware = false)
        {
            var before = unaware ? SetThreadDpiAwarenessContext(new IntPtr(-1)) : IntPtr.Zero;
            Require(!unaware || before != IntPtr.Zero, "设置夹具的线程 DPI 上下文");
            try
            {
                Handle = CreateWindowExW(0, "STATIC", "隔离引导练习窗", 0x10CF0100,
                    44, 52, 410, 325, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                Require(Handle != IntPtr.Zero, "创建练习窗");
                Button = CreateWindowExW(0, "BUTTON", "练习值一", 0x50010000,
                    34, 32, 87, 34, Handle, new IntPtr(1), IntPtr.Zero, IntPtr.Zero);
                OtherButton = CreateWindowExW(0, "BUTTON", "练习值二", 0x50010000,
                    201, 36, 89, 37, Handle, new IntPtr(2), IntPtr.Zero, IntPtr.Zero);
                Require(Button != IntPtr.Zero && OtherButton != IntPtr.Zero, "创建练习控件");
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                if (unaware)
                    SetThreadDpiAwarenessContext(before);
            }
            int pid = Process.GetCurrentProcess().Id;
            Target = new Target { H = Handle, Pid = pid, Start = Native.Start(pid) };
        }

        public void Activate()
        {
            SetActiveWindow(Handle);
            SetFocus(Button);
            Require(GetActiveWindow() == Handle, "激活隔离桌面的练习窗");
        }

        public Frame Observe(bool image)
        {
            var frame = new Frame { View = new View { target = Target }, PointGrant = image };
            if (image)
            {
                Require(DwmGetWindowAttribute(Handle, 9, out Box box, 16) == 0, "取得夹具 DWM 边界");
                frame.Bounds = box.Rect;
                frame.View.image = Bitmap((int)box.Rect.Width, (int)box.Rect.Height);
            }
            return frame;
        }

        public Item NativeItem(IntPtr hwnd)
        {
            Require(GetWindowRect(hwnd, out Box box), "读取自建控件边界");
            return new Item { hwnd = hwnd, bounds = box.Rect, op = "press", name = "练习值" };
        }

        public void Dispose()
        {
            if (Handle == IntPtr.Zero)
                return;
            DestroyWindow(Handle);
            Handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Pixel
    {
        public int X, Y;
        public Pixel(Point point)
        {
            X = (int)point.X;
            Y = (int)point.Y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;
        public Rect Rect => new Rect(Left, Top, Right - Left, Bottom - Top);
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
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformationW(IntPtr h, int index, StringBuilder info, int length, out int needed);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr arg);
    [DllImport("user32")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool EnumThreadWindows(uint thread, Visit visit, IntPtr data);
    [DllImport("user32")] static extern IntPtr GetActiveWindow();
    [DllImport("user32")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32")] static extern IntPtr GetFocus();
    [DllImport("user32")] static extern IntPtr SetActiveWindow(IntPtr hwnd);
    [DllImport("user32")] static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32")] static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(Pixel point);
    [DllImport("user32")] static extern IntPtr SendMessageW(IntPtr hwnd, int message, IntPtr wp, IntPtr lp);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr hwnd, out Box box);
    [DllImport("user32")] static extern bool GetWindowInfo(IntPtr hwnd, ref WindowInfo info);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Box value, int length);
}
