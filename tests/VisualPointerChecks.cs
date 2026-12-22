using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

static class VisualPointerChecks
{
    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (!OnPrivateDesktop())
        {
            Console.Error.WriteLine("请用 PrivateRun 在隔离桌面运行测试。");
            return 1;
        }
        foreach (string variable in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + variable, null, EnvironmentVariableTarget.Process);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            int exit = 0;
            try
            {
                using (var f = new Fixture())
                {
                    await Preview(f);
                    Console.WriteLine("通过 可选主预览、旧圆环与路径、边界和落点类型");
                    await Review(f);
                    Console.WriteLine("通过 本地确认、允许与拒绝、减少动态效果、取消和尺寸变化");
                    await Replace(f);
                    Console.WriteLine("通过 新帧、控件框和切换目标清理");
                }
                using (var f = new Fixture(remote: true))
                {
                    await RemoteReview(f);
                    Console.WriteLine("通过 MCP 确认抽屉和面板间独立选择");
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                exit = 1;
            }
            finally { app.Shutdown(exit); }
        }));
        return app.Run();
    }

    static async Task Preview(Fixture f)
    {
        var drag = Drag();
        f.Mark(drag);
        await f.Layout();
        var original = Raster(f.Display);
        Require(f.Layer.Children.Count == 4 && FindGuide(f.Layer) == null, "默认应只保留原有的四个拖动图形。");
        var track = f.Layer.Children.OfType<Line>().Single();
        var status = f.Panel.Get<TextBlock>("State").Text;
        f.Toggle(true);
        await f.Layout();
        var hint = Guide(f.Layer, "预览 · 拖动方向");
        var drawn = Raster(f.Display);
        Require(TrackBounds(f.Layer) == new Rect(new Point(track.X1, track.Y1), new Point(track.X2, track.Y2)),
            "开启提示改变了原路径的坐标。");
        foreach (var marker in f.Layer.Children.OfType<Ellipse>())
        {
            int x = (int)(Canvas.GetLeft(marker) + marker.Width / 2);
            int y = (int)(Canvas.GetTop(marker) + marker.Height / 2);
            Require(Pixel(original, x, y) == Pixel(drawn, x, y), "新指针遮盖了已有落点中心。");
        }
        Require(f.Panel.Get<Image>("Preview").Source == f.Frame.View.image &&
            f.Panel.Get<TextBox>("Input").Text == "拖动 @166,168 到 @536,224" && f.Panel.Get<TextBlock>("State").Text == status,
            "视觉选项更改了图源、指令或任务状态。");
        var arrow = hint.Children.OfType<Polygon>().Single();
        Require(arrow.RenderTransform == Transform.Identity && arrow.Points[0].X > arrow.Points[2].X,
            "主预览应是沿拖动方向的静态指针。");
        Save(f.Shell, "01-主预览拖动.png");

        f.Mark(new PointAction { op = "drag", x = 12, y = 12, endX = 708, endY = 348 });
        Guide(f.Layer, "预览 · 拖动方向");
        f.Mark(new PointAction { op = "click", x = 719, y = 359 });
        await f.Layout();
        hint = Guide(f.Layer, "预览 · 点击落点");
        var clip = ((RectangleGeometry)hint.Clip).Rect;
        arrow = hint.Children.OfType<Polygon>().Single();
        Require(arrow.Points.All(p => clip.Contains(p)) &&
            Math.Abs(Canvas.GetLeft(f.Layer.Children.OfType<Ellipse>().Last()) + 3.5 - (clip.Right - clip.Width / 720)) < 0.01 &&
            Math.Abs(Canvas.GetTop(f.Layer.Children.OfType<Ellipse>().Last()) + 3.5 - (clip.Bottom - clip.Height / 360)) < 0.01,
            "四周留白或边缘定位有偏移。");
        Save(f.Shell, "03-边缘落点.png");

        f.Mark(new PointAction { op = "double", x = 352, y = 160 });
        Guide(f.Layer, "预览 · 双击落点");
        f.Mark(new PointAction { op = "scroll", x = 352, y = 160, delta = 4 });
        Guide(f.Layer, "预览 · 滚轮向上");
        f.Mark(new PointAction { op = "scroll", x = 352, y = 160, delta = -1 });
        Guide(f.Layer, "预览 · 滚轮向下");
        f.Mark(new PointAction { op = "drag", x = 48, y = 32, endX = 720, endY = 0 });
        Require(FindGuide(f.Layer) == null, "超出本帧像素范围的坐标出现了指引。");
        f.FrameOnly(new Frame { View = new View { target = f.Target } });
        Require(FindGuide(f.Layer) == null && f.Layer.Children.Count == 0, "无图帧保留了指引。");

        f.Mark(drag);
        await f.Layout();
        f.Toggle(false);
        Require(FindGuide(f.Layer) == null && f.Layer.Children.Count == 4, "关闭后应保留原有落点图形。");
    }

    static async Task Review(Fixture f)
    {
        f.MotionReduced = true;
        f.Mark(Drag());
        await f.Layout();
        var pending = f.OpenReview();
        await f.Layout();
        Require(!pending.IsCompleted && f.Choice.IsChecked == false &&
            FindGuide(f.ReviewLayer) == null && f.ReviewLayer.Children.Count == 4, "待确认抽屉应沿用关闭状态与旧标记。");
        f.Choice.IsChecked = true;
        await f.Layout();
        var hint = Guide(f.ReviewLayer, "待确认 · 拖动方向");
        Guide(f.Layer, "预览 · 拖动方向");
        Require(hint.Children.OfType<Polygon>().Single().RenderTransform == Transform.Identity &&
            !pending.IsCompleted && f.Panel.Get<TextBlock>("State").Text == "等待你确认操作。",
            "减少动态效果下发生了指针动画，或视觉开关改变了许可状态。");
        Save(f.Shell, "02-确认抽屉拖动.png");
        f.Choice.IsChecked = false;
        Require(FindGuide(f.ReviewLayer) == null && FindGuide(f.Layer) == null && !pending.IsCompleted,
            "关闭动作指引应同步两处预览，许可仍须用户确认。");
        f.Click("Decline");
        Require(!await pending && f.Body.Children.Count == 0, "拒绝后确认预览没有移除。");

        f.Toggle(true);
        f.MotionReduced = false;
        pending = f.OpenReview();
        await f.Layout();
        var polygon = Guide(f.ReviewLayer, "待确认 · 拖动方向").Children.OfType<Polygon>().Single();
        var offset = polygon.RenderTransform as TranslateTransform;
        bool motion = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        Require((offset != null && offset.HasAnimatedProperties) == motion, "系统动态效果策略与拖动指针不一致。");
        if (motion)
        {
            await Task.Delay(420);
            Require(offset.X == 0 && offset.Y == 0 && !pending.IsCompleted, "指针应单次回到静止位置，许可应继续等待。");
            Console.WriteLine("验证 240 ms 一次性位移已归位");
        }
        else
            Console.WriteLine("系统动态效果当前关闭，已验证系统静态策略");

        var marks = f.ReviewLayer;
        var before = TrackBounds(marks);
        var viewport = (Grid)marks.Parent;
        viewport.Width = 276;
        await f.Layout();
        Require(TrackBounds(marks) != before &&
            Guide(marks, "待确认 · 拖动方向").Children.OfType<Polygon>().Single().RenderTransform == Transform.Identity,
            "调整抽屉预览宽度应重算落点且不重播动画。");
        f.Click("Accept");
        Require(await pending && f.Body.Children.Count == 0 &&
            Guide(f.Layer, "预览 · 拖动方向") != null, "允许应拆除待确认提示，主预览仍为原帧。");

        using var cancel = new CancellationTokenSource();
        pending = f.OpenReview(cancel.Token);
        await f.Layout();
        cancel.Cancel();
        Require(!await pending && f.Body.Children.Count == 0 && !f.Panel.Get<Grid>("Shade").IsVisible,
            "取消时应移除确认图层。");
    }

    static async Task Replace(Fixture f)
    {
        f.FrameOnly(f.NewFrame());
        await f.Layout();
        Require(FindGuide(f.Layer) == null && f.Layer.Children.Count == 0, "刷新到另一帧后保留了旧指针或旧标记。");
        f.Panel.PointerCheckMark(f.Frame, new Item { bounds = new Rect(100, 95, 90, 30) }, null);
        Require(FindGuide(f.Layer) == null && f.Layer.Children.OfType<Rectangle>().Count() == 1,
            "普通控件选择不应出现动作指针或丢失原有的控件框。");
        f.Mark(Drag());
        Guide(f.Layer, "预览 · 拖动方向");
        f.Panel.Get<ComboBox>("Picker").SelectedItem = f.Other;
        Require(f.Layer.Children.Count == 0 && f.Panel.Get<Image>("Preview").Source == null,
            "切换目标后预览未清理。");
        Require(!Directory.Exists(f.StoreDirectory), "预览指引写入了设置目录。");
    }

    static async Task RemoteReview(Fixture f)
    {
        var pending = f.OpenReview();
        await f.Layout();
        Require(f.Choice.IsChecked == false && FindGuide(f.ReviewLayer) == null, "面板间共享了临时选项。");
        f.Choice.IsChecked = true;
        await f.Layout();
        Guide(f.ReviewLayer, "待确认 · 拖动方向");
        f.Click("Dismiss");
        Require(!await pending && f.Panel.Shared == f.Scope && f.Scope.Active && f.Body.Children.Count == 0,
            "关闭预览确认影响了模拟 MCP 授权或保留了标记。");
    }

    static PointAction Drag() => new PointAction { op = "drag", x = 166, y = 168, endX = 536, endY = 224 };

    static Rect TrackBounds(Canvas canvas)
    {
        var line = canvas.Children.OfType<Line>().Single();
        return new Rect(new Point(line.X1, line.Y1), new Point(line.X2, line.Y2));
    }

    static VisualPointer FindGuide(Canvas canvas) => canvas.Children.OfType<VisualPointer>().SingleOrDefault();

    static VisualPointer Guide(Canvas canvas, string text)
    {
        var hint = FindGuide(canvas);
        Require(hint != null && !hint.IsHitTestVisible && !hint.Focusable && Panel.GetZIndex(hint) < 0,
            "动作指引应位于原标记下方且不接收输入。");
        Require(hint.Children.OfType<Border>().Select(b => ((TextBlock)b.Child).Text).SingleOrDefault() == text,
            "预览状态说明不匹配 " + text);
        return hint;
    }

    static BitmapSource Raster(FrameworkElement element)
    {
        var result = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        result.Render(element);
        return result;
    }

    static int Pixel(BitmapSource source, int x, int y)
    {
        var result = new int[1];
        source.CopyPixels(new Int32Rect(x, y, 1, 1), result, 4, 0);
        return result[0];
    }

    static void Save(FrameworkElement element, string file)
    {
        var directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "effects");
        Directory.CreateDirectory(directory);
        var image = Raster(element);
        Require(Pixel(image, 8, 8) != 0, "隔离桌面 WPF 渲染为空。");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = File.Create(Path.Combine(directory, file)))
            encoder.Save(stream);
    }

    static BitmapSource Picture()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            Brush ink = Brushes.Black;
            var line = new Pen(Brushes.SlateGray, 1);
            void Box(double x, double y, double w, double h, Brush fill) =>
                dc.DrawRectangle(fill, line, new Rect(x, y, w, h));
            void Label(string text, double x, double y, double size, Brush brush) =>
                dc.DrawText(new FormattedText(text, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei UI"), size, brush, 1), new Point(x, y));
            Box(0, 0, 720, 360, Brushes.WhiteSmoke);
            Box(0, 0, 720, 47, Brushes.DarkSlateGray);
            Label("素材排序", 22, 9, 21, Brushes.White);
            Box(24, 73, 268, 258, Brushes.White);
            Box(308, 73, 388, 258, Brushes.White);
            Label("待整理", 45, 88, 20, ink);
            Label("目标栏", 329, 88, 20, ink);
            Box(45, 132, 223, 68, Brushes.Azure);
            Label("素材 A", 63, 151, 19, ink);
            Box(45, 218, 223, 68, Brushes.WhiteSmoke);
            Label("素材 B", 63, 237, 19, ink);
            Box(329, 133, 348, 157, Brushes.AliceBlue);
            Label("拖放到这里", 450, 175, 19, ink);
        }
        var bitmap = new RenderTargetBitmap(720, 360, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    sealed class Fixture : IDisposable
    {
        internal readonly string StoreDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture-" + Guid.NewGuid().ToString("N"));
        internal readonly PanelUI Panel;
        internal readonly Target Target = new Target { Title = "样例窗口", Exe = "练习" };
        internal readonly Target Other = new Target { Title = "第二个样例窗口", Exe = "练习" };
        internal readonly Session Scope;
        internal readonly Frame Frame;
        readonly bool remote;

        internal Fixture(bool remote = false)
        {
            this.remote = remote;
            Panel = new PanelUI(remote, new LocalStore(StoreDirectory), deferEnumeration: true,
                windows: () => throw new InvalidOperationException("禁止枚举窗口。"));
            Panel.AllowClose = true;
            Panel.VoiceFactory = () => throw new InvalidOperationException("禁止访问话筒。");
            Panel.FlowFactory = () => throw new InvalidOperationException("禁止访问话筒。");
            Panel.Get<ComboBox>("Picker").ItemsSource = new[] { Target, Other };
            Panel.Get<ComboBox>("Picker").SelectedItem = Target;
            Panel.Get<CheckBox>("Picture").IsChecked = true;
            Panel.Get<CheckBox>("Points").IsChecked = true;
            Panel.Get<TextBox>("Input").Text = "拖动 @166,168 到 @536,224";
            Scope = new Session(Target, strict: true, picture: false, ocr: false, points: false);
            Frame = NewFrame();
            var window = Panel.W;
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -12000;
            window.Top = -12000;
            window.Width = 1120;
            window.Height = 760;
            window.Show();
        }

        internal Frame NewFrame() => new Frame
        {
            View = new View { target = Target, image = Picture() },
            Bounds = new Rect(0, 0, 720, 360),
            PointGrant = true
        };
        internal Grid Shell => Panel.Get<Grid>("Shell");
        internal Grid Display => Panel.Get<Grid>("Display");
        internal Canvas Layer => Panel.Get<Canvas>("Overlay");
        internal StackPanel Body => Panel.Get<StackPanel>("SheetBody");
        internal CheckBox Choice => Body.Children.OfType<CheckBox>().Single(c => (string)c.Content == VisualPointer.OptionLabel);
        internal Canvas ReviewLayer => Body.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<Canvas>()).Single();
        internal bool MotionReduced
        {
            set => Panel.PointerCheckReduceMotion(value);
        }
        internal void Mark(PointAction action) => Panel.PointerCheckMark(Frame, null, action);
        internal void FrameOnly(Frame f) => Panel.PointerCheckPresent(f);
        internal void Click(string name) => Panel.Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        internal async Task Layout()
        {
            Panel.W.UpdateLayout();
            await Panel.W.Dispatcher.InvokeAsync(Panel.W.UpdateLayout, DispatcherPriority.ApplicationIdle);
        }
        internal void Toggle(bool on)
        {
            var option = Panel.PointerCheckOption();
            Require(option.IsCheckable && (string)option.Header == VisualPointer.OptionLabel, "画面工具缺少动作指引开关。");
            option.IsChecked = on;
            option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        internal Task<bool> OpenReview(CancellationToken token = default)
        {
            var action = Drag();
            if (remote)
                Panel.Shared = Scope;
            else
                Panel.PointerCheckScope(Scope);
            return Panel.Confirm(Scope, new Review
            {
                Snapshot = Frame,
                Pointer = action,
                Title = "确认画面操作",
                Message = Target + "\n\n" + Instruction.PointSummary(action),
                Warning = "请核对图中标记。操作将投递到目标窗口，应用可能弹出新窗口。"
            }, token);
        }
        public void Dispose() => Panel.W.Close();
    }

    static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }

    static bool OnPrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        return desktop != IntPtr.Zero &&
            GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal);
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder value, int size, out int needed);
}

sealed partial class PanelUI
{
    internal void PointerCheckMark(Frame frame, Item item, PointAction action) => Mark(frame, item, action);
    internal void PointerCheckPresent(Frame frame) => Present(frame);
    internal void PointerCheckReduceMotion(bool reduce) => prefs.ReduceMotion = reduce;
    internal void PointerCheckScope(Session scope) => task = scope;
    internal MenuItem PointerCheckOption() => VisualPointerOption();
}
