using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;

static class AcrylicCompanionChecks
{
    const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    const int SettingChange = 0x1A, NcHitTest = 0x84;
    static int assertions;

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var name = new StringBuilder(128);
            Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
                name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
                "只在 PrivateRun 桌面运行。");
            foreach (string key in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
                Environment.SetEnvironmentVariable("RCEASYCONTROL_" + key, null, EnvironmentVariableTarget.Process);
            string proof = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "f9-proof");
            Directory.CreateDirectory(proof);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try { Run(proof); }
            finally { app.Shutdown(); }
            Console.WriteLine("AcrylicCompanionChecks 通过，{0} 项断言。", assertions);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Run(string proof)
    {
        bool allow = true;
        var store = new LocalStore(Path.Combine(proof, "isolated-profile-" + Guid.NewGuid().ToString("N")));
        var panel = new PanelUI(false, store, true, () => new List<Target>(), useModelWorkspace: true);
        panel.CompanionGlassPolicyForTest = () => allow;
        panel.FlowFactory = () => throw new InvalidOperationException("禁止打开麦克风。");
        panel.VoiceFactory = () => throw new InvalidOperationException("禁止打开麦克风。");
        var prefs = Field<Preferences>(panel, "prefs");
        prefs.Url = "http://127.0.0.1:1/v1/chat/completions";
        prefs.Model = "isolated-test-model";
        prefs.AskForKey = false;
        prefs.LocalSpeechOnly = true;
        prefs.ReduceMotion = true;
        panel.W.ShowActivated = panel.W.ShowInTaskbar = false;
        panel.W.Show();
        try
        {
            var mainPaper = panel.W.Resources["Paper"];
            var mainInk = panel.W.Resources["Ink"];
            Check(KeyAt(panel.W, Key.F9), "主窗的 F9 必须打开实际协作浮窗。");
            var win = Field<Window>(panel, "companion");
            win.Left = 40;
            win.Top = 32;
            Drain();
            var hwnd = new WindowInteropHelper(win).Handle;
            var shell = (Border)win.Content;
            var chrome = WindowChrome.GetWindowChrome(win);
            var editor = Field<TextBox>(panel, "phrase");
            var mic = Field<Button>(panel, "talkMic");
            var send = Field<Button>(panel, "talkAct");
            var tools = Field<Expander>(panel, "talkTools");
            var more = Field<Button>(panel, "talkMore");
            var reply = Field<TextBox>(panel, "reply");
            var receipt = Field<Border>(panel, "talkVoiceSurface");
            var originalState = panel.Get<TextBlock>("State").Text;
            int dark = Dwm(hwnd, 20);
            Console.WriteLine("F9 HWND: Windows {0}, DPI {1}, DWM 38={2}, 33={3}, nc={4}, affinity=0x{5:X}, 20={6}.",
                Environment.OSVersion.Version.Build, GetDpiForWindow(hwnd), Dwm(hwnd, 38), Dwm(hwnd, 33), Dwm(hwnd, 1), Affinity(hwnd), dark);
            Check(win.IsVisible && win.Topmost && !win.AllowsTransparency && !win.ShowInTaskbar &&
                win.SizeToContent == SizeToContent.Height && win.ResizeMode == ResizeMode.NoResize,
                "F9 应使用可交互的顶置普通窗口，并保留原动态布局。");
            Check(Dwm(hwnd, 38) == 3 && Dwm(hwnd, 33) == 2 && Dwm(hwnd, 1) != 0 && Affinity(hwnd) == 0x11 &&
                shell.CornerRadius.TopLeft > 0 && chrome.GlassFrameThickness.Left == -1,
                "Acrylic、系统圆角、非客户区合成或保护未生效。");
            Check(HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor.A == 0 &&
                ((SolidColorBrush)win.Background).Color.A == 0 && shell.Background is LinearGradientBrush glass &&
                glass.GradientStops[0].Color.A < 255 && ((SolidColorBrush)editor.Background).Color.A == 255,
                "透明度只能落在 Shell，编辑面需保持实底。");
            Check(dark == 1, "蓝黑 Acrylic 应请求 DWM 暗色材质。");
            CheckPalette(win, shell, editor, true);
            Check(ReferenceEquals(panel.W.Resources["Paper"], mainPaper) && ReferenceEquals(panel.W.Resources["Ink"], mainInk),
                "F9 资源应仅在浮窗内解析。");
            Check(ReferenceEquals(mic.Background, FloatingGlass.Action) && ReferenceEquals(mic.Foreground, FloatingGlass.OnAction),
                "空稿时说话应沿用浮条的蓝色主操作。");
            var sendLabel = (ContentPresenter)send.Template.FindName("Label", send);
            var disabledInk = System.Windows.Documents.TextElement.GetForeground(sendLabel);
            Check(!send.IsEnabled && ReferenceEquals(disabledInk, win.Resources["TalkDisabledInk"]) &&
                Contrast(BrushColor(disabledInk), FloatingGlass.Rail.Color) >= 4.5,
                "空稿的执行键应弱化且保留足够的文字对比度。");
            var tint = (Border)mic.Template.FindName("Tint", mic);
            mic.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
            Check(!tint.HasAnimatedProperties, "减动时悬停不得触发渐隐。");
            SaveVisual(shell, proof, "f9-acrylic-wpf-200");
            Check(win.ActualHeight <= 155 && !tools.IsExpanded,
                $"空闲 F9 应只占一行标题、一行输入和一行操作。实测 {win.ActualHeight} DIP，状态为「{originalState}」。");
            CheckBounds(editor, win);
            CheckBounds(send, win);
            Check(ClientHit(hwnd, editor.PointToScreen(new Point(24, 20))), "编辑区必须保留客户区命中。");
            Check(ClientHit(hwnd, shell.PointToScreen(new Point(26, 23))), "标题条必须仍能接收原 DragMove 鼠标事件。");

            AssertHelp(mic, "持续对话", "本机转写");
            Call(panel, "RefreshVoiceWarmth");
            AssertHelp(mic, "持续对话", "本机转写");
            prefs.LocalSpeechOnly = false;
            prefs.Url = "https://api.openai.com/v1/chat/completions";
            prefs.Key = "sk-fixture-only-1234567890";
            Call(panel, "RefreshCompanion");
            AssertHelp(mic, SpeechRoute.OpenAiModel, "可能计费");
            typeof(PanelUI).GetField("working", PrivateInstance).SetValue(panel, true);
            Call(panel, "RefreshCompanion");
            AssertHelp(mic, "本机转写为草稿");
            typeof(PanelUI).GetField("working", PrivateInstance).SetValue(panel, false);
            prefs.LocalSpeechOnly = true;
            Call(panel, "RefreshCompanion");

            TryPrintOwnWindow(hwnd, proof);
            var start = Position(send, shell);
            editor.Text = "查看明天日程，保留草稿。";
            editor.Select(2, 4);
            FocusManager.SetFocusedElement(win, editor);
            Drain();
            SaveVisual(shell, proof, "f9-edit-wpf-200");
            Check(Position(send, shell) == start && send.IsEnabled,
                $"单行草稿后执行键应保持位置。开始 {start}，现在 {Position(send, shell)}。");
            Check(ReferenceEquals(send.Background, FloatingGlass.Action) && ReferenceEquals(mic.Background, Brushes.Transparent),
                "编辑态应让执行键接替说话成为蓝色主操作。");
            Check(ReferenceEquals(System.Windows.Documents.TextElement.GetForeground(sendLabel), FloatingGlass.OnAction),
                "执行键启用后应恢复白色文字。");
            var choice = Field<SpeechChoice>(panel, "talkChoice");
            choice.Show("查看明天的日程", "请核对听写内容。", () => true, _ => System.Threading.Tasks.Task.CompletedTask);
            Drain();
            Check(choice.IsVisible && ReferenceEquals(choice.Background, win.Resources["TalkCard"]) &&
                ReferenceEquals(choice.BorderBrush, win.Resources["TalkFieldLine"]), "F9 语音候选应使用深色卡片。");
            SaveVisual(shell, proof, "f9-choice-wpf-200");
            choice.Clear();
            tools.IsExpanded = true;
            panel.Get<TextBlock>("State").Text = "已找到明天的日程。";
            reply.Text = "上午 9:30 设计评审，下午 2:00 项目例会。";
            Call(panel, "RefreshCompanion");
            Drain();
            var replyFace = (Border)reply.Template.FindName("Field", reply);
            Check(reply.IsVisible && receipt.IsVisible && ReferenceEquals(replyFace.Background, win.Resources["TalkCard"]) &&
                ReferenceEquals(receipt.Background, Brushes.Transparent), "进度回执应复用外层玻璃，回复编辑面维持实底。");
            Check(Contrast(BrushColor(reply.Foreground), BrushColor(replyFace.Background)) >= 4.5,
                "只读回复与卡片对比度不足。");
            SaveVisual(shell, proof, "f9-tools-reply-wpf-200");
            reply.Clear();
            panel.Get<TextBlock>("State").Text = originalState;
            tools.IsExpanded = false;
            Call(panel, "RefreshCompanion");
            Drain();
            allow = false;
            Recheck(hwnd);
            Check(Dwm(hwnd, 38) == 1 && Dwm(hwnd, 33) == 2 && Dwm(hwnd, 1) != 0 && Affinity(hwnd) == 0x11 &&
                ReferenceEquals(shell.Background, win.Resources["Paper"]) && chrome.GlassFrameThickness.Left == 1,
                "透明关闭必须退回石墨实底和普通 DWM 边框，保留圆角及保护。");
            CheckPalette(win, shell, editor, false);
            Check(editor.SelectionStart == 2 && editor.SelectionLength == 4 && editor.Text.Contains("草稿") &&
                ReferenceEquals(FocusManager.GetFocusedElement(win), editor), "退回时必须保留编辑器、逻辑焦点和选区。");
            SaveVisual(shell, proof, "f9-fallback-wpf-200");
            allow = true;
            Recheck(hwnd);
            Check(Dwm(hwnd, 38) == 3 && new WindowInteropHelper(win).Handle == hwnd, "恢复透明需要复用原 HWND。");

            WinHighContrast(() =>
            {
                Check(Dwm(hwnd, 38) == 1 && ReferenceEquals(shell.Background, SystemColors.WindowBrush) &&
                    ReferenceEquals(shell.BorderBrush, SystemColors.WindowTextBrush) && Affinity(hwnd) == 0x11, "高对比度应使用系统底色及保留保护。");
                Check(ReferenceEquals(editor.Background, SystemColors.WindowBrush) &&
                    ReferenceEquals(editor.Foreground, SystemColors.WindowTextBrush) &&
                    ReferenceEquals(editor.SelectionBrush, SystemColors.HighlightBrush) &&
                    ReferenceEquals(editor.SelectionTextBrush, SystemColors.HighlightTextBrush),
                    "高对比度的编辑面、正文和选择必须使用系统色。");
                SaveVisual(shell, proof, "f9-high-contrast-wpf-200");
            });
            Check(Dwm(hwnd, 38) == 3 && ReferenceEquals(shell.BorderBrush, FloatingGlass.Rim), "退出高对比度应恢复 Acrylic 和边光。");
            CheckPalette(win, shell, editor, true);

            win.Width = 286;
            prefs.ReduceMotion = false;
            tools.IsExpanded = true;
            if (SystemParameters.ClientAreaAnimation)
            {
                mic.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
                Check(tint.HasAnimatedProperties, "允许动效时，悬停离开应只渐隐按钮的底色。");
                mic.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
                Check(!tint.HasAnimatedProperties, "指针快速返回应取消之前的渐隐。");
            }
            prefs.ReduceMotion = true;
            Call(panel, "RefreshCompanion");
            Check(!tint.HasAnimatedProperties, "减弱动效时工具栏切换保持即时。");
            tools.IsExpanded = false;
            tools.IsExpanded = true;
            tools.IsExpanded = false;
            Drain();
            CheckBounds(editor, win);
            CheckBounds(send, win);
            Check(Dwm(hwnd, 38) == 3 && AutomationProperties.GetName(more) == "展开工具", "窄窗收起工具后应保持材质与按钮名称。");
            SaveVisual(shell, proof, "f9-acrylic-narrow-wpf-200");
            Check(KeyAt(win, Key.F9) && !win.IsVisible, "F9 应立即收起。");
            Check(KeyAt(panel.W, Key.F9) && win.IsVisible && editor.Text.Contains("草稿") &&
                new WindowInteropHelper(win).Handle == hwnd && Affinity(hwnd) == 0x11, "重开应保持草稿、保护和 HWND。");
            win.Close();

            panel.CompanionGlassPolicyForTest = null;
            Check(KeyAt(panel.W, Key.F9), "旧 practiceOnly 浮窗应继续可用。");
            var legacy = Field<Window>(panel, "companion");
            Check(legacy.AllowsTransparency && ((Border)legacy.Content).CornerRadius.TopLeft > 0 &&
                WindowChrome.GetWindowChrome(legacy) == null, "旧 practiceOnly 应保留逐像素窗口和圆角。");
            CheckPalette(legacy, (Border)legacy.Content, Field<TextBox>(panel, "phrase"), false);
            OtherFloats(panel.W, proof);
            SaveVisual((Border)legacy.Content, proof, "f9-legacy-wpf-200");
        }
        finally { panel.W.Close(); }
    }

    static Color BrushColor(Brush brush) => ((SolidColorBrush)brush).Color;

    static void OtherFloats(Window owner, string proof)
    {
        bool allow = true;
        using var bar = new ResidentBar(owner, () => { }, () => { }, () => { }, _ => true,
            interrupt: () => { }, glassPolicyForTest: () => allow);
        using var popup = new ReplyBubble(owner, () => { }, () => { }, () => { }, () => allow);
        bar.Show("练习窗口", true);
        bar.AudioRoute("本机转写", false);
        bar.Update("正在听", "", false, false, false);
        popup.Present("日程已找到", "上午 9:30 设计评审。下午 2:00 项目例会。", false, true, true);
        Drain();
        var resident = Field<Window>(bar, "window");
        var replyWindow = Field<Window>(popup, "window");
        var windows = new[] { resident, replyWindow };
        foreach (var window in windows)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            Check(window.IsVisible && window.Topmost && !window.IsActive && !window.AllowsTransparency &&
                Dwm(handle, 38) == 3 && Affinity(handle) == 0x11 &&
                HwndSource.FromHwnd(handle).CompositionTarget.BackgroundColor.A == 0 &&
                ReferenceEquals(((Border)window.Content).Background, FloatingGlass.AcrylicTint),
                "常驻浮条和回信需在非激活窗口上请求系统 Acrylic 与捕获保护。");
        }
        Check(resident.ActualHeight <= 58 && !Field<TextBlock>(bar, "statusText").IsVisible,
            "语音空闲时仅显示一行音频去向和操作。");
        SaveVisual((Border)resident.Content, proof, "resident-listening-wpf-200");
        SaveVisual((Border)replyWindow.Content, proof, "reply-wpf-200");
        bar.AudioRoute("音频 → OpenAI", true);
        bar.Update("正在核对结果", "已读取练习窗口。", false, true, false);
        Drain();
        Check(Field<TextBlock>(bar, "statusText").IsVisible, "活动状态和实时音频去向必须可以同时读到。");
        SaveVisual((Border)resident.Content, proof, "resident-working-wpf-200");

        allow = false;
        foreach (var window in windows)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            Recheck(handle);
            Check(Dwm(handle, 38) == 1 && ReferenceEquals(((Border)window.Content).Background, FloatingGlass.Paper) &&
                Affinity(handle) == 0x11, "浮条和回信的系统材质退回必须保持捕获保护。");
        }
        Console.WriteLine("PASS 常驻与回信 Acrylic、非激活、音频去向和实底回退");
    }

    static double Contrast(Color foreground, Color background)
    {
        double Channel(byte channel)
        {
            double value = channel / 255.0;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        double Light(Color color) => .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
        double first = Light(foreground), second = Light(background);
        return (Math.Max(first, second) + .05) / (Math.Min(first, second) + .05);
    }

    static void CheckPalette(Window win, Border shell, TextBox editor, bool acrylic)
    {
        Check(ReferenceEquals(shell.BorderBrush, FloatingGlass.Rim) && ReferenceEquals(win.Foreground, FloatingGlass.BrightInk),
            "F9 应与常驻条共用描边和正文色。");
        var stops = acrylic ? ((LinearGradientBrush)shell.Background).GradientStops :
            new GradientStopCollection { new GradientStop(BrushColor(shell.Background), 0) };
        var ink = BrushColor(win.Foreground);
        var secondary = BrushColor((Brush)win.Resources["Secondary"]);
        double lowest = double.MaxValue;
        foreach (var stop in stops)
        {
            Color color = stop.Color;
            Check(Math.Max(color.R, Math.Max(color.G, color.B)) < 64 && (acrylic ? color.A < 255 : color.A == 255),
                "F9 背景必须为石墨色，实底和 Acrylic 的透明度必须有区别。");
            // With light text the worst case is compositing over pure white.
            byte OverWhite(byte channel) => (byte)Math.Ceiling(255 - (255 - channel) * color.A / 255.0);
            var lightest = Color.FromRgb(OverWhite(color.R), OverWhite(color.G), OverWhite(color.B));
            lowest = Math.Min(lowest, Math.Min(Contrast(ink, lightest), Contrast(secondary, lightest)));
        }
        var field = BrushColor(editor.Background);
        Check(Math.Max(field.R, Math.Max(field.G, field.B)) < 64 && field.A == 255 && Contrast(BrushColor(editor.Foreground), field) >= 4.5 &&
            Contrast(secondary, field) >= 4.5 && Contrast(BrushColor(editor.CaretBrush), field) >= 3,
            "编辑框、占位文字和插入点需要有足够的对比度。");
        Check(Contrast(BrushColor(editor.SelectionTextBrush), BrushColor(editor.SelectionBrush)) >= 4.5 && editor.SelectionOpacity == 1,
            "选择态应保留高对比度文字和不透明的选区。");
        Check(lowest >= 4.5, "在最亮后景上必须能看清正文和辅助文字。");
        Console.WriteLine("{0}：纯白后景上文字最低计算对比度 {1:F2}∶1。", acrylic ? "Acrylic" : "石墨实底", lowest);
    }

    static void WinHighContrast(Action verify)
    {
        _ = SystemParameters.HighContrast;
        var cache = typeof(SystemParameters).GetField("_highContrast", PrivateStatic);
        var changed = (PropertyChangedEventHandler)typeof(SystemParameters).GetField("StaticPropertyChanged", PrivateStatic).GetValue(null);
        var original = cache.GetValue(null);
        var args = new PropertyChangedEventArgs(nameof(SystemParameters.HighContrast));
        try
        {
            cache.SetValue(null, true);
            changed(null, args);
            Drain();
            verify();
        }
        finally
        {
            cache.SetValue(null, original);
            changed(null, args);
            Drain();
        }
    }

    static void AssertHelp(Button mic, params string[] parts)
    {
        var help = (string)mic.ToolTip;
        Check(!help.Contains("按住") && help.Contains("F8") && AutomationProperties.GetHelpText(mic) == help &&
            Array.TrueForAll(parts, part => help.Contains(part)), "话筒入口提示、快捷键和动作路径必须一致。");
    }

    static bool KeyAt(Window window, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        window.RaiseEvent(args);
        Drain();
        return args.Handled;
    }

    static void CheckBounds(FrameworkElement element, Window window)
    {
        var p = Position(element, (Visual)window.Content);
        Check(element.IsVisible && p.X >= 0 && element.ActualWidth > 0 && p.X + element.ActualWidth <= window.ActualWidth + .5,
            "控件在浮窗宽度内应可见且完整。" + element.Name);
    }

    static Point Position(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).Transform(new Point());
    static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, PrivateInstance).GetValue(owner);
    static void Call(PanelUI panel, string name) => typeof(PanelUI).GetMethod(name, PrivateInstance).Invoke(panel, null);
    static void Drain() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
    static bool ClientHit(IntPtr hwnd, Point p) => SendMessage(hwnd, NcHitTest, IntPtr.Zero,
        new IntPtr(((int)p.X & 0xffff) | (((int)p.Y & 0xffff) << 16))).ToInt32() == 1;
    static void Recheck(IntPtr hwnd) { SendMessage(hwnd, SettingChange, IntPtr.Zero, IntPtr.Zero); Drain(); }

    static int Dwm(IntPtr hwnd, int attribute)
    {
        int result = DwmGetWindowAttribute(hwnd, attribute, out int value, sizeof(int));
        Check(result >= 0, $"DWM {attribute} 查询返回 0x{result:X8}。");
        return value;
    }

    static uint Affinity(IntPtr hwnd)
    {
        Check(GetWindowDisplayAffinity(hwnd, out uint mask), "捕获保护回读失败。");
        return mask;
    }

    static void SaveVisual(FrameworkElement content, string proof, string file)
    {
        // Render only this WPF visual. The backdrop is a synthetic gradient for inspecting the tint at 200%.
        var drawing = new DrawingVisual();
        var bounds = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(164, 184, 219), Color.FromRgb(226, 231, 246), 42), null, bounds);
            dc.DrawRectangle(new VisualBrush(content), null, bounds);
        }
        var image = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width * 2), (int)Math.Ceiling(bounds.Height * 2),
            192, 192, PixelFormats.Pbgra32);
        image.Render(drawing);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var fileStream = File.Create(Path.Combine(proof, file + ".png"));
        encoder.Save(fileStream);
    }

    static void TryPrintOwnWindow(IntPtr hwnd, string proof)
    {
        GetWindowThreadProcessId(hwnd, out uint process);
        using var current = Process.GetCurrentProcess();
        Check(process == current.Id, "截图只能请求当前测试窗口。");
        Check(GetWindowRect(hwnd, out NativeRect bounds), "测试窗口必须有原生界限。");
        if (Print(hwnd, bounds, proof))
        {
            Console.WriteLine("F9 PrintWindow {0} × {1}，捕获保护保持开启。", bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
            return;
        }

        // Inactive PrivateRun desktops can stop presenting hardware-rendered WPF frames.
        // Try an HWND frame rendered in software without resetting its capture protection.
        var source = HwndSource.FromHwnd(hwnd);
        var target = source.CompositionTarget;
        var original = target.RenderMode;
        try
        {
            target.RenderMode = RenderMode.SoftwareOnly;
            ((UIElement)source.RootVisual).InvalidateVisual();
            Drain();
            DwmFlush();
            bool captured = Print(hwnd, bounds, proof);
            Console.WriteLine(captured ? "F9 软件渲染 HWND 的 PrintWindow 图已保存，捕获保护保持开启。" :
                "PrivateRun 不提供有效 PrintWindow 图，已保存 WPF 视觉树取证。");
        }
        finally { target.RenderMode = original; }
    }

    static bool Print(IntPtr hwnd, NativeRect bounds, string proof)
    {
        using var bitmap = new Bitmap(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
        using var graphics = Graphics.FromImage(bitmap);
        var dc = graphics.GetHdc();
        bool printed;
        try { printed = PrintWindow(hwnd, dc, 2); }
        finally { graphics.ReleaseHdc(dc); }
        var values = new HashSet<int>();
        for (int y = 4; y < bitmap.Height; y += 7)
            for (int x = 4; x < bitmap.Width; x += 7) values.Add(bitmap.GetPixel(x, y).ToArgb());
        if (!printed || values.Count <= 24) return false;
        bitmap.Save(Path.Combine(proof, "f9-acrylic-hwnd.png"), System.Drawing.Imaging.ImageFormat.Png);
        return true;
    }

    static void Check(bool condition, string message)
    {
        assertions++;
        if (!condition) throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int bytes, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr wnd, int msg, IntPtr wp, IntPtr lp);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr wnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint mask);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
}
