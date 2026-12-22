using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

// The optional global shortcut can show status without activating a window.
sealed class SpeechBar
{
    const int ExStyle = -20, NoActivate = 0x08000000, ToolWindow = 0x80, Transparent = 0x20;
    const double MaxLevelWidth = 56;
    [DllImport("user32", EntryPoint = "GetWindowLongW")] static extern int GetStyle(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongW")] static extern int SetStyle(IntPtr window, int index, int value);

    static readonly Brush AudioInk = FloatingGlass.Solid(0xCFF5FF);
    static readonly Geometry Microphone = Icon("M 9,2 A 3,3 0 0 1 12,5 L 12,9 A 3,3 0 0 1 6,9 L 6,5 A 3,3 0 0 1 9,2 M 3,8 L 3,9 A 6,6 0 0 0 15,9 L 15,8 M 9,15 L 9,18 M 6,18 L 12,18");
    static readonly Geometry Transcribing = Icon("M 2,5 L 16,5 M 2,10 L 16,10 M 2,15 L 11,15");
    static readonly Geometry Succeeded = Icon("M 2,10 L 7,15 L 16,5");
    static readonly Geometry Ended = Icon("M 4,5 L 14,15 M 4,15 L 14,5");

    readonly Window surface;
    readonly Border shell, lens, track, meter;
    readonly Path glyph;
    readonly TextBlock state, detail;
    readonly DispatcherTimer timer;
    bool closed, listening;

    internal SpeechBar()
    {
        var work = SystemParameters.WorkArea;
        var face = new Grid();
        shell = new Border { Child = face, BorderThickness = new Thickness(1) };
        face.Children.Add(FloatingGlass.CreateBevel());

        var content = new Grid { Margin = new Thickness(17, 12, 17, 12) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition());
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        face.Children.Add(content);
        glyph = new Path
        {
            Width = 18, Height = 20, StrokeThickness = 1.7, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        lens = new Border
        {
            Width = 42, Height = 42, CornerRadius = new CornerRadius(21),
            Child = glyph, Margin = new Thickness(0, 0, 11, 0), VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRowSpan(lens, 2);
        face.UseLayoutRounding = true;
        content.Children.Add(lens);

        state = new TextBlock { FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        detail = new TextBlock { FontSize = 16, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(state);
        stack.Children.Add(detail);
        Grid.SetColumn(stack, 1);
        content.Children.Add(stack);

        meter = new Border { Width = 0, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2) };
        track = new Border
        {
            Width = MaxLevelWidth + 2, Height = 8, VerticalAlignment = VerticalAlignment.Center,
            Child = meter, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left
        };
        content.Children.Add(track);

        double width = Math.Min(work.Width, 368);
        PlaceMeter(width);
        surface = new Window
        {
            Width = width,
            MinHeight = 76,
            SizeToContent = SizeToContent.Height,
            Background = Brushes.Transparent,
            Content = shell,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            ShowInTaskbar = false,
            Focusable = false,
            AllowsTransparency = true,
            IsHitTestVisible = false,
            Topmost = true,
            FontFamily = FloatingGlass.Typeface,
            Left = work.Left + (work.Width - width) / 2,
            Top = Math.Max(work.Top, work.Bottom - 112),
            Title = "RCEasyControl · 语音"
        };
        surface.SizeChanged += (s, e) =>
        {
            if (e.WidthChanged)
                PlaceMeter(e.NewSize.Width);
            if (e.HeightChanged)
                surface.Top = Math.Max(work.Top, work.Bottom - surface.ActualHeight - 32);
        };
        surface.SourceInitialized += (s, e) =>
        {
            var handle = new WindowInteropHelper(surface).Handle;
            SetStyle(handle, ExStyle, GetStyle(handle, ExStyle) | NoActivate | ToolWindow | Transparent);
        };
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (s, e) => Close();
        surface.Closed += (s, e) =>
        {
            closed = true;
            timer.Stop();
            SystemParameters.StaticPropertyChanged -= AppearanceChanged;
        };
        ApplyPalette(SystemParameters.HighContrast);
        SystemParameters.StaticPropertyChanged += AppearanceChanged;

        void PlaceMeter(double availableWidth)
        {
            bool compact = availableWidth < 280;
            content.Margin = new Thickness(compact ? 13 : 17, 12, compact ? 13 : 17, 12);
            lens.Width = lens.Height = compact ? 36 : 42;
            Grid.SetColumn(track, compact ? 1 : 2);
            Grid.SetRow(track, compact ? 1 : 0);
            track.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(13, 0, 0, 0);
        }
    }

    internal void Show(int desk)
    {
        listening = true;
        glyph.Data = Microphone;
        state.Text = "正在听写";
        detail.Text = "松开转写 · Esc 取消";
        track.Visibility = Visibility.Visible;
        surface.Show();
    }

    internal void SetLevel(double width)
    {
        if (!closed && listening && !double.IsNaN(width))
            meter.Width = Math.Max(0, Math.Min(MaxLevelWidth, width));
    }

    internal void Finish()
    {
        if (closed)
            return;
        EndMeter();
        glyph.Data = Transcribing;
        state.Text = "正在本机转写";
        detail.Text = "草稿会保留在编辑器";
    }

    // The panel can pass error details (or a task-specific status). Keep only fixed UI text here.
    internal void Result(string status, bool success)
    {
        if (closed)
            return;
        EndMeter();
        glyph.Data = success ? Succeeded : Ended;
        state.Text = success ? "草稿已就绪" : "听写已结束";
        detail.Text = success ? "返回任务核对草稿" : "返回任务查看状态";
        timer.Start();
    }

    void EndMeter()
    {
        listening = false;
        meter.Width = 0;
        track.Visibility = Visibility.Collapsed;
    }

    void AppearanceChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast))
            return;
        surface.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!closed)
                ApplyPalette(SystemParameters.HighContrast);
        }));
    }

    void ApplyPalette(bool contrast)
    {
        shell.CornerRadius = new CornerRadius(contrast ? 0 : 24);
        surface.Resources["FloatingBevel"] = contrast ? Brushes.Transparent : FloatingGlass.Bevel;
        lens.Background = contrast ? Brushes.Transparent : FloatingGlass.Lens;
        meter.CornerRadius = new CornerRadius(contrast ? 0 : 2);
        track.CornerRadius = new CornerRadius(contrast ? 0 : 4);
        Use(shell, Border.BackgroundProperty, FloatingGlass.Navy, SystemColors.WindowBrushKey);
        Use(shell, Border.BorderBrushProperty, FloatingGlass.Rim, SystemColors.WindowTextBrushKey);
        Use(state, TextBlock.ForegroundProperty, FloatingGlass.BrightInk, SystemColors.WindowTextBrushKey);
        Use(detail, TextBlock.ForegroundProperty, FloatingGlass.SecondaryInk, SystemColors.WindowTextBrushKey);
        Use(glyph, Shape.StrokeProperty, AudioInk, SystemColors.WindowTextBrushKey);
        Use(track, Border.BackgroundProperty, FloatingGlass.Rail, SystemColors.WindowBrushKey);
        Use(track, Border.BorderBrushProperty, AudioInk, SystemColors.WindowTextBrushKey);
        Use(meter, Border.BackgroundProperty, AudioInk, SystemColors.HighlightBrushKey);

        void Use(FrameworkElement element, DependencyProperty property, Brush brush, ResourceKey systemBrush)
        {
            if (contrast)
                element.SetResourceReference(property, systemBrush);
            else
                element.SetValue(property, brush);
        }
    }

    static Geometry Icon(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    internal void Close()
    {
        timer.Stop();
        if (!closed)
            surface.Close();
    }
}
