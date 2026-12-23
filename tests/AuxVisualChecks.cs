using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

internal static class AuxVisualChecks
{
    static readonly string Output = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aux-visual");

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var name = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("请用 PrivateRun 启动 AuxVisualChecks。");
            return 2;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            int exit = 0;
            try
            {
                Directory.CreateDirectory(Output);
                var panel = new PanelUI(false, new LocalStore(Path.Combine(Output, "fixture")), deferEnumeration: true,
                    windows: () => throw new InvalidOperationException("测试禁止读取真实桌面。"));
                panel.AllowClose = true;
                panel.VoiceFactory = () => throw new InvalidOperationException("测试禁止打开麦克风。");
                panel.FlowFactory = () => throw new InvalidOperationException("测试禁止打开麦克风。");
                panel.W.ShowActivated = panel.W.ShowInTaskbar = false;
                panel.W.WindowStartupLocation = WindowStartupLocation.Manual;
                panel.W.Left = 16;
                panel.W.Top = 16;
                panel.W.Show();
                try
                {
                    await Speech(panel);
                    await CanvasAndInspect(panel);
                }
                finally { panel.W.Close(); }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                exit = 1;
            }
            finally { app.Shutdown(exit); }
        }));
        return app.Run();
    }

    static async Task Speech(PanelUI panel)
    {
        var bar = new SpeechBar();
        try
        {
            bar.Show(37);
            var window = Field<Window>(bar, "surface");
            var shell = (Border)window.Content;
            var track = Field<Border>(bar, "track");
            var meter = (FrameworkElement)track.Child;
            var fill = Field<RectangleGeometry>(meter, "Shape");
            var state = Field<TextBlock>(bar, "state");
            var detail = Field<TextBlock>(bar, "detail");
            var handle = new WindowInteropHelper(window).Handle;
            const int styles = 0x080800A0; // NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT
            Require((GetWindowLong(handle, -20) & styles) == styles && !window.IsActive && !window.IsHitTestVisible &&
                !window.Focusable && !window.ShowActivated && !window.ShowInTaskbar,
                "听写浮条的隔离窗口须穿透且不激活。");
            Require(state.FontSize >= 16 && detail.FontSize >= 16 && !detail.Text.Contains("37"), "状态与操作提示字号或编号错误。");
            Invoke(bar, "ApplyPalette", false);
            var (quiet, loud, silence) = await panel.AuxAudioLevels(bar, () => fill.Rect.Width);
            Require(quiet == SnapLevel(14) && loud == SnapLevel(42) && silence == 0,
                $"合成 PCM 的听写电平不匹配: {quiet} / {loud} / {silence}");
            await Layout(window);
            var trackSize = track.RenderSize;
            var statePosition = state.TranslatePoint(new Point(), shell);
            bar.SetLevel(double.PositiveInfinity);
            bar.SetLevel(double.NaN);
            Require(fill.Rect.Width == SnapLevel(56), "最大电平应限制在轨道内并忽略 NaN。");
            bar.SetLevel(-1);
            Require(fill.Rect.Width == 0, "负电平应清空填充。");
            bar.SetLevel(41);
            Require(meter.IsMeasureValid && meter.IsArrangeValid && track.IsMeasureValid && track.IsArrangeValid &&
                window.IsMeasureValid && window.IsArrangeValid && track.RenderSize == trackSize &&
                state.TranslatePoint(new Point(), shell) == statePosition,
                "只更新电平填充不能触发布局或移动状态文字。");
            Require(fill.Rect == new Rect(0, 0, SnapLevel(41), meter.ActualHeight) && fill.RadiusX == 2 && fill.RadiusY == 2,
                "听写填充的宽度或圆角错误。");
            await Layout(window);
            var listen = Save(shell, "01-dictation-listening.png", backdrop: true);
            double min = Math.Min(Contrast(((SolidColorBrush)detail.Foreground).Color, Pixel(listen, 50, 44)),
                Contrast(((SolidColorBrush)detail.Foreground).Color, Pixel(listen, listen.PixelWidth - 48, 44)));
            Require(min >= 4.5, "合成的浅底与深底上，听写文字对比不足。");
            double stateHeight = state.ActualHeight;
            window.Width = 220;
            await Layout(window);
            Require(state.ActualHeight <= stateHeight + 1 && Grid.GetRow(track) == 1,
                "窄浮条应把电平放到独立一行，给状态文字让出宽度。");
            Save(shell, "11-dictation-listening-220dip-200pct.png", scale: 2, backdrop: true);
            Invoke(bar, "ApplyPalette", true);
            await Layout(window);
            Require(fill.Rect.Width == SnapLevel(41) && fill.RadiusX == 0 && fill.RadiusY == 0 &&
                Same(Field<GeometryDrawing>(meter, "drawing").Brush, SystemColors.HighlightBrush),
                "听写电平高对比填充应使用系统颜色和直角。");
            Invoke(bar, "ApplyPalette", false);
            window.Width = 368;
            Console.WriteLine($"PASS 听写真窗口标志、合成 PCM 到电平、正文对比 ≥ {min:F2}:1");

            bar.Finish();
            bar.SetLevel(56);
            Require(fill.Rect.Width == 0 && track.Visibility == Visibility.Collapsed &&
                state.Text == "正在本机转写", "转写阶段不能继续显示录音电平。");
            await Layout(window);
            Save(shell, "02-dictation-transcribing.png", backdrop: true);
            const string privateText = "Fixture transcript must never appear";
            bar.Result(privateText, false);
            Require(!Text(shell).Contains(privateText) && state.Text == "听写已结束", "失败状态泄露了调用方文本。");
            bar.Result(privateText, true);
            Require(!Text(shell).Contains(privateText) && state.Text == "草稿已就绪", "成功状态泄露了调用方文本。");
            window.Width = 220;
            Invoke(bar, "ApplyPalette", true);
            await Layout(window);
            Require(shell.CornerRadius.TopLeft == 0 && Same(shell.Background, SystemColors.WindowBrush) &&
                Same(detail.Foreground, SystemColors.WindowTextBrush) && state.ActualHeight <= stateHeight + 1,
                "窄浮条应以无透光系统表面完整显示高对比状态。");
            var accessible = Save(shell, "03-dictation-high-contrast-220dip-200pct.png", scale: 2);
            Require(Pixel(accessible, accessible.PixelWidth - 20, accessible.PixelHeight / 2) == SystemColors.WindowColor,
                "高对比背景应铺满浮条。");
            Invoke(bar, "ApplyPalette", false);
            Require(shell.CornerRadius.TopLeft > 0 && !Same(shell.Background, SystemColors.WindowBrush), "退出高对比后没有恢复玻璃面。");
            await Task.Delay(2200);
            Require(!window.IsVisible, "结果提示应自动收起。");
            Console.WriteLine("PASS 处理、结束以及成功状态隔离正文，220 DIP／200% 高对比回切，自动关闭");

            double SnapLevel(double width)
            {
                var dpi = VisualTreeHelper.GetDpi(meter).DpiScaleX;
                return Math.Round(width * dpi) / dpi;
            }
        }
        finally { bar.Close(); }
    }

    static async Task CanvasAndInspect(PanelUI panel)
    {
        var target = new Target { Title = "合成练习窗口", Exe = "练习" };
        var picture = new RenderTargetBitmap(640, 320, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
        {
            dc.DrawRectangle(Brushes.WhiteSmoke, null, new Rect(0, 0, 640, 320));
            dc.DrawRectangle(Brushes.DarkSlateGray, null, new Rect(320, 0, 320, 320));
            dc.DrawRectangle(Brushes.White, new Pen(Brushes.Gray, 1), new Rect(40, 85, 160, 72));
            dc.DrawRectangle(Brushes.White, new Pen(Brushes.Gray, 1), new Rect(430, 180, 160, 72));
        }
        picture.Render(background);
        var expansion = new Item { id = 2, name = "确认选项", kind = "TreeItem", op = "press", expansion = ExpandCollapseState.Collapsed };
        var frame = new Frame { View = new View { target = target, image = picture } };
        frame.View.items.Add(new Item { id = 1, name = "保存草稿", kind = "Button", op = "press", direct = true });
        frame.View.items.Add(expansion);
        panel.SetPalette(true, false);
        panel.AuxPrepare(frame);
        await Layout(panel.W);
        panel.AuxMarkDrag(frame);
        await Layout(panel.W);
        var layer = panel.Get<Canvas>("Overlay");
        var guide = layer.Children.OfType<VisualPointer>().Single();
        var label = (TextBlock)guide.Children.OfType<Border>().Single().Child;
        var line = layer.Children.OfType<Line>().Single();
        var rows = panel.AuxRoutes();
        Require(label.FontSize == 16 && !guide.IsHitTestVisible && line.X2 > line.X1 && rows.Length == 2 &&
            rows[0].Route == "后台" && rows[1].Route == "辅助功能" && !Same(rows[0].Indicator, rows[1].Indicator),
            "图上拖动关系或识别途径的语义错误。");
        Save(panel.Get<Grid>("Display"), "04-canvas-action.png");

        for (int tone = 0; tone < 4; tone++)
        {
            panel.AuxNote(tone);
            await Layout(panel.W);
            var note = layer.Children.OfType<TextBlock>().Single();
            var backgrounds = new[] { (Brush)panel.W.FindResource("Paper"), Brushes.White, Brushes.Black, Brushes.MidnightBlue };
            var inks = new[] { (Brush)panel.W.FindResource("Ink"), Brushes.Black, Brushes.Yellow, Brushes.White };
            Require(note.FontSize >= 16 && Same(note.Background, backgrounds[tone]) && Same(note.Foreground, inks[tone]),
                "便签用户配色与默认配色错误。");
            if (tone == 0)
                Save(panel.Get<Grid>("Display"), "05-canvas-note.png");
        }
        panel.AuxNote(0);
        await Layout(panel.W);
        line = layer.Children.OfType<Line>().Single();
        var liveLabel = layer.Children.OfType<VisualPointer>().Single().Children.OfType<Border>().Single();
        var liveNote = layer.Children.OfType<TextBlock>().Single();

        panel.AuxOpenCanvasMenu();
        var menu = await OpenMenu(panel);
        try
        {
            var pointer = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, VisualPointer.OptionLabel));
            var submenu = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "删除指定标注"));
            pointer.ApplyTemplate();
            submenu.ApplyTemplate();
            Require(pointer.IsCheckable && pointer.IsChecked && ((UIElement)pointer.Template.FindName("Check", pointer)).IsVisible &&
                ((UIElement)submenu.Template.FindName("Arrow", submenu)).IsVisible, "工具菜单勾选或子菜单入口不可见。");
            Save(menu, "06-canvas-menu.png");
            submenu.IsSubmenuOpen = true;
            await Layout(panel.W);
            var sub = (System.Windows.Controls.Primitives.Popup)submenu.Template.FindName("PART_Popup", submenu);
            Require(sub.IsOpen && submenu.Items.Count == 1 && sub.Child is Border popup && popup.ActualHeight > 0,
                "删除指定标注的菜单未使用真实子弹层。");
            Save((FrameworkElement)sub.Child, "07-canvas-delete-submenu.png");
            submenu.IsSubmenuOpen = false;
            panel.SetPalette(true, true);
            await Layout(panel.W);
            var currentRows = panel.AuxRoutes();
            Require(Same(menu.Foreground, SystemColors.WindowTextBrush) && Same(line.Stroke, SystemColors.HighlightBrush) &&
                Same(liveLabel.Background, SystemColors.WindowBrush) && Same(liveNote.Foreground, SystemColors.WindowTextBrush) &&
                Same(currentRows[0].Indicator, SystemColors.HighlightBrush) &&
                Same(currentRows[1].Indicator, SystemColors.WindowTextBrush),
                "开启高对比后，已存在的菜单、预览标记、默认便签与识别方式应同步换色。");
            Save(menu, "08-canvas-menu-high-contrast.png");
            Save(panel.Get<Grid>("Display"), "09-canvas-high-contrast.png");
            panel.SetPalette(true, false);
            await Layout(panel.W);
            Require(!Same(line.Stroke, SystemColors.HighlightBrush) && !Same(menu.Foreground, SystemColors.WindowTextBrush),
                "退出高对比后既有标记和菜单应恢复主程序色板。");
        }
        finally { menu.IsOpen = false; }
        await Layout(panel.W);

        panel.AuxOpenInspectMenu(expansion);
        menu = await OpenMenu(panel);
        try
        {
            Require(menu.Items.OfType<MenuItem>().Select(item => (string)item.Header).SequenceEqual(new[] { "点击", "展开", "收起" }),
                "识别菜单原动作入口应齐全。");
            Save(menu, "10-inspect-actions-menu.png");
            menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "展开"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Require(panel.Get<TextBox>("Input").Text.Contains("展开 「确认选项」"), "识别菜单未进入原指令编辑路由。");
        }
        finally { menu.IsOpen = false; }
        Console.WriteLine("PASS 原工具菜单与子菜单、动作指引、四种便签配色、动态高对比以及识别动作入口");
    }

    static async Task<ContextMenu> OpenMenu(PanelUI panel)
    {
        await Layout(panel.W);
        return PresentationSource.CurrentSources.Cast<PresentationSource>()
            .SelectMany(source => Descendants(source.RootVisual)).OfType<ContextMenu>().Single(menu => menu.IsOpen);
    }

    static async Task Layout(Window window)
    {
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        if (root == null)
            yield break;
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    static string Text(UIElement element) => string.Join(" ", Descendants(element).OfType<TextBlock>().Select(t => t.Text));

    static BitmapSource Save(FrameworkElement element, string file, int scale = 1, bool backdrop = false)
    {
        int width = (int)Math.Ceiling(element.ActualWidth), height = (int)Math.Ceiling(element.ActualHeight);
        Require(width > 0 && height > 0, "截图对象没有布局。");
        var raster = new RenderTargetBitmap(width * scale, height * scale, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        if (backdrop)
        {
            var canvas = new DrawingVisual();
            using (var dc = canvas.RenderOpen())
            {
                dc.DrawRectangle(Brushes.WhiteSmoke, null, new Rect(0, 0, width, height));
                dc.DrawRectangle(Brushes.Black, null, new Rect(width / 2.0, 0, width / 2.0, height));
                dc.DrawLine(new Pen(Brushes.CornflowerBlue, 11), new Point(0, height), new Point(width, 0));
                dc.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, width, height));
            }
            raster.Render(canvas);
        }
        else
            raster.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(raster));
        using (var stream = File.Create(Path.Combine(Output, file)))
            encoder.Save(stream);
        return raster;
    }

    static Color Pixel(BitmapSource bitmap, int x, int y)
    {
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    static double Contrast(Color a, Color b)
    {
        double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        double Luminance(Color color) => .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
        double first = Luminance(a), second = Luminance(b);
        return (Math.Max(first, second) + .05) / (Math.Min(first, second) + .05);
    }

    static bool Same(Brush a, Brush b) => a is SolidColorBrush left && b is SolidColorBrush right && left.Color == right.Color;
    static T Field<T>(object obj, string name) => (T)obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(obj);
    static void Invoke(object obj, string name, bool value) =>
        obj.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(obj, new object[] { value });
    static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder value, int size, out int needed);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr window, int index);
}

sealed partial class PanelUI
{
    internal async Task<(double Quiet, double Loud, double Silence)> AuxAudioLevels(SpeechBar bar, Func<double> read)
    {
        using var fixtureVoice = new PilotVoice(_ => throw new InvalidOperationException("测试禁止打开识别器。"), TimeSpan.FromSeconds(1));
        using var cancel = new CancellationTokenSource();
        voice = fixtureVoice;
        voiceCancel = cancel;
        voiceBar = bar;
        prefs.ReduceMotion = true;
        var meterTimer = DisplayInputLevel(fixtureVoice);
        try
        {
            double quiet = await Sample(new byte[] { 0, 8 });  // 2048 PCM gives a 25% peak.
            double loud = await Sample(new byte[] { 0, 72 });  // 18432 PCM gives a 75% peak.
            double silence = await Sample(new byte[] { 0, 0 });
            return (quiet, loud, silence);
        }
        finally
        {
            meterTimer.Stop();
            voice = null;
            voiceCancel = null;
            voiceBar = null;
        }

        async Task<double> Sample(byte[] pcm)
        {
            var tick = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Next(object sender, EventArgs e) => tick.TrySetResult(read());
            meterTimer.Tick += Next;
            try
            {
                fixtureVoice.Meter.Sample(pcm, 0, pcm.Length);
                if (await Task.WhenAny(tick.Task, Task.Delay(2000)) != tick.Task)
                    throw new TimeoutException("没有收到听写电平计时器信号。");
                return await tick.Task;
            }
            finally { meterTimer.Tick -= Next; }
        }
    }

    internal void AuxPrepare(Frame frame)
    {
        picker.ItemsSource = new[] { frame.View.target };
        picker.SelectedItem = frame.View.target;
        C("Picture").IsChecked = true;
        prefs.ReduceMotion = true;
        Present(frame);
    }

    internal void AuxMarkDrag(Frame frame)
    {
        showVisualPointer = true;
        Mark(frame, null, new PointAction { op = "drag", x = 120, y = 120, endX = 510, endY = 210 });
    }

    internal void AuxNote(int tone)
    {
        prefs.CaptionTone = tone;
        strokes.Clear();
        strokes.Add(new Ink { Tool = BrushTool.Note, Points = new[] { new Point(110, 235) }, Caption = "核对这处位置" });
        DrawMarker();
    }

    internal (string Route, Brush Indicator)[] AuxRoutes() => list.Items.OfType<Row>()
        .Select(row => (row.Route, row.Indicator)).ToArray();
    internal void AuxOpenCanvasMenu() => SurfaceTools();
    internal void AuxOpenInspectMenu(Item item)
    {
        list.SelectedItem = list.Items.OfType<Row>().Single(row => row.Control == item);
        Insert();
    }
}
