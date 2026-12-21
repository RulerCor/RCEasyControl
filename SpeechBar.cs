using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;

// A transient, click-through indicator for the optional system-wide push-to-talk key.
// It never activates the application or includes the transcript on the user's desktop.
sealed class SpeechBar
{
    const int ExStyle = -20, NoActivate = 0x08000000, ToolWindow = 0x80, Transparent = 0x20;
    [DllImport("user32", EntryPoint = "GetWindowLongW")] static extern int GetStyle(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongW")] static extern int SetStyle(IntPtr window, int index, int value);
    readonly Window surface;
    readonly TextBlock state, detail;
    readonly Border signal, meter;
    readonly DispatcherTimer timer;
    bool closed;

    internal SpeechBar()
    {
        var work = SystemParameters.WorkArea;
        var ink = new SolidColorBrush(Color.FromRgb(23, 26, 27));
        var orange = new SolidColorBrush(Color.FromRgb(255, 107, 57));
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0) };
        signal = new Border { Width = 6, Background = orange };
        DockPanel.SetDock(signal, Dock.Left);
        dock.Children.Add(signal);
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 6, 16, 6) };
        state = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
        detail = new TextBlock { FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(218, 221, 217)), Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        var head = new DockPanel();
        var track = new Border { Width = 56, Height = 5, Background = new SolidColorBrush(Color.FromRgb(67, 72, 71)), VerticalAlignment = VerticalAlignment.Center };
        meter = new Border { Width = 0, Background = orange, HorizontalAlignment = HorizontalAlignment.Left };
        track.Child = meter;
        DockPanel.SetDock(track, Dock.Right);
        head.Children.Add(track);
        head.Children.Add(state);
        stack.Children.Add(head);
        stack.Children.Add(detail);
        dock.Children.Add(stack);
        double width = Math.Min(work.Width, 360);
        surface = new Window
        {
            Width = width,
            Height = 80,
            Background = ink,
            Content = dock,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            ShowInTaskbar = false,
            Focusable = false,
            AllowsTransparency = true,
            IsHitTestVisible = false,
            Topmost = true,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Left = work.Left + (work.Width - width) / 2,
            Top = Math.Max(work.Top, work.Bottom - 112),
            Title = "RCEasyControl · 语音"
        };
        surface.SourceInitialized += (s, e) =>
        {
            var handle = new WindowInteropHelper(surface).Handle;
            SetStyle(handle, ExStyle, GetStyle(handle, ExStyle) | NoActivate | ToolWindow | Transparent);
        };
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (s, e) => Close();
        surface.Closed += (s, e) => { closed = true; timer.Stop(); };
    }
    internal void Show(int desk)
    {
        state.Text = "RCEasyControl    /    正在听写";
        detail.Text = "任务 " + desk + "    ·    松开转写    ·    Esc 取消";
        surface.Show();
    }
    internal void SetLevel(double width)
    {
        if (!closed)
            meter.Width = width;
    }
    internal void Finish()
    {
        if (closed)
            return;
        meter.Width = 0;
        state.Text = "正在本机转写";
        detail.Text = "任务将保留在编辑器中";
    }
    internal void Result(string status, bool success)
    {
        if (closed)
            return;
        meter.Width = 0;
        state.Text = success ? "草稿已就绪" : "听写已结束";
        if (success)
            signal.Background = new SolidColorBrush(Color.FromRgb(160, 227, 191));
        detail.Text = status;
        timer.Start();
    }
    internal void Close()
    {
        timer.Stop();
        if (!closed)
            surface.Close();
    }
}
