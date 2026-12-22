using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Path = System.Windows.Shapes.Path;

// The host owns the task state. All entry points run on the owner's dispatcher.
internal sealed class ReplyBubble : IDisposable
{
    const uint ExcludeFromCapture = 0x11;
    const uint MoveWithoutActivation = 0x0015; // NOSIZE | NOZORDER | NOACTIVATE
    static readonly TimeSpan ReadTime = TimeSpan.FromSeconds(14);
    static readonly Geometry Wave = Geometry.Parse("M 4,12 H 7 L 9.5,7.4 13,16 15.4,10.2 17,12 H 20");
    static readonly Geometry Pointer = Geometry.Parse("M 6,4 L 19,11 12.5,13.5 10,20 Z");
    static readonly Geometry RestingWave = Geometry.Parse("M 7,7 H 17 Q 19,7 19,9 V 14 Q 19,16 17,16 H 11 L 7,19 V 16 Q 5,16 5,14 V 9 Q 5,7 7,7 Z");

    [ThreadStatic] static List<ReplyBubble> visible;

    readonly Window owner, window;
    readonly Action followUp, reveal, stop;
    readonly Border card, well, lens;
    readonly DockPanel header;
    readonly WrapPanel actions;
    readonly ScrollViewer messageHost;
    readonly TextBlock title;
    readonly TextBox body;
    readonly Path mark, closeIcon;
    readonly TranslateTransform markArrival = new TranslateTransform();
    readonly Button reply, view, stopButton, copy, expand, close;
    readonly DispatcherTimer expiration, copyFeedback;
    readonly Stopwatch elapsed = new Stopwatch();

    HwndSource source;
    DispatcherOperation pendingLayout;
    TimeSpan remaining;
    double previewHeight = 104;
    (int Heading, int Text, int Length, bool FollowUp) finalStamp;
    bool paletteReady;
    bool disposed, hasEpisode, working, needsReply, dismissWorking, dismissFinal;
    bool expanded, overflowing, reduceMotion, highContrast, captureProtected, copied;
    SolidColorBrush ink, secondary, signal, success, muted, line, primaryText;
    ControlTemplate primaryTemplate, secondaryTemplate, closeTemplate;

    internal ReplyBubble(Window owner, Action followUp, Action reveal, Action stop)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        owner.Dispatcher.VerifyAccess();
        this.followUp = followUp;
        this.reveal = reveal;
        this.stop = stop;

        title = new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 27,
            LineStackingStrategy = LineStackingStrategy.MaxHeight,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(title, "ReplyBubbleHeading");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        AutomationProperties.SetLiveSetting(title, AutomationLiveSetting.Polite);
        mark = Icon(Wave, 14);
        mark.RenderTransform = markArrival;
        lens = new Border
        {
            Child = mark, Width = 42, Height = 42, CornerRadius = new CornerRadius(21),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0)
        };

        close = ButtonFor("关闭回信", "Close", 100, Hide);
        closeIcon = Icon(Geometry.Parse("M 3,3 L 15,15 M 15,3 L 3,15"), 11);
        close.Content = closeIcon;
        close.Width = 44;
        close.Height = 44;
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Padding = new Thickness(0);
        close.ToolTip = "关闭回信（Esc）";
        header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(lens, Dock.Left);
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(lens);
        header.Children.Add(close);
        header.Children.Add(title);

        var contentHost = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        body = new TextBox
        {
            Style = null,
            Template = new ControlTemplate(typeof(TextBox)) { VisualTree = contentHost },
            IsReadOnly = true,
            IsUndoEnabled = false,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 16,
            Padding = new Thickness(12, 10, 12, 10),
            Background = Brushes.Transparent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            TabIndex = 0
        };
        TextBlock.SetLineHeight(body, 23);
        TextBlock.SetLineStackingStrategy(body, LineStackingStrategy.BlockLineHeight);
        body.ApplyTemplate();
        messageHost = (ScrollViewer)body.Template.FindName("PART_ContentHost", body);
        messageHost.Style = null;
        AutomationProperties.SetName(body, "回复正文");
        AutomationProperties.SetAutomationId(body, "ReplyBubbleBody");
        ContextMenuService.SetIsEnabled(body, false);
        body.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (s, e) =>
        {
            CopyText();
            e.Handled = true;
        }, (s, e) =>
        {
            e.CanExecute = captureProtected && body.Text.Length != 0;
            e.Handled = true;
        }));
        body.IsKeyboardFocusedChanged += (s, e) => UpdateBodyFocus();
        well = new Border { Child = body, BorderThickness = new Thickness(1.5) };

        reply = ButtonFor("继续说", "FollowUp", 1, () => InvokeAndHide(this.followUp));
        view = ButtonFor("查看任务", "Reveal", 2, () => InvokeAndHide(this.reveal));
        stopButton = ButtonFor("停止", "Stop", 3, () =>
        {
            if (working && window.IsVisible)
                this.stop?.Invoke();
        });
        copy = ButtonFor("复制", "Copy", 4, CopyText);
        copy.MinWidth = 84;
        AutomationProperties.SetLiveSetting(copy, AutomationLiveSetting.Polite);
        expand = ButtonFor("展开", "Expand", 5, ToggleExpanded);
        AutomationProperties.SetName(expand, "展开回复");
        expand.Visibility = Visibility.Collapsed;
        actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var button in new[] { reply, view, stopButton, copy, expand })
        {
            button.Margin = new Thickness(0, 0, 4, 0);
            actions.Children.Add(button);
        }

        var layout = new Grid { Margin = new Thickness(13, 9, 10, 10) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(well, 1);
        Grid.SetRow(actions, 2);
        layout.Children.Add(header);
        layout.Children.Add(well);
        layout.Children.Add(actions);
        var surface = new Grid();
        surface.Children.Add(layout);
        surface.Children.Add(FloatingGlass.CreateBevel());
        card = new Border { Child = surface, BorderThickness = new Thickness(1) };
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);

        window = new Window
        {
            Style = null,
            Title = "RCEasyControl 回信",
            Language = XmlLanguage.GetLanguage("zh-CN"),
            FontFamily = FloatingGlass.Typeface,
            AllowsTransparency = true, Background = Brushes.Transparent,
            Width = 432,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            ShowInTaskbar = false,
            Topmost = true,
            UseLayoutRounding = true,
            Content = card
        };
        AutomationProperties.SetAutomationId(window, "ReplyBubbleWindow");
        AutomationProperties.SetAcceleratorKey(window, "Ctrl+Shift+R");
        window.SourceInitialized += SourceInitialized;
        window.SizeChanged += (s, e) => ScheduleLayout();
        window.Closed += (s, e) => Release();
        window.MouseEnter += (s, e) => UpdateExpiration();
        window.MouseLeave += (s, e) => UpdateExpiration();
        window.Activated += (s, e) => UpdateExpiration();
        window.Deactivated += (s, e) => UpdateExpiration();
        window.PreviewKeyDown += (s, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            e.Handled = true;
            Hide();
        };
        body.LayoutUpdated += BodyLayoutUpdated;

        expiration = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher);
        expiration.Tick += (s, e) =>
        {
            PauseExpiration();
            if (CanExpire && remaining <= TimeSpan.Zero)
                Hide();
            else
                UpdateExpiration();
        };
        copyFeedback = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromSeconds(2) };
        copyFeedback.Tick += (s, e) => ResetCopyFeedback();
        owner.LocationChanged += OwnerMoved;
        owner.SizeChanged += OwnerResized;
        owner.StateChanged += OwnerMoved;
        owner.IsVisibleChanged += OwnerVisibilityChanged;
        owner.PreviewKeyDown += OwnerKeyDown;
        owner.Closed += OwnerClosed;
        SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
        ApplyTheme();
    }

    internal void Present(string heading, string text, bool working, bool needsReply, bool reduceMotion)
    {
        owner.Dispatcher.VerifyAccess();
        if (disposed)
            return;

        bool phaseChanged = !hasEpisode || this.working != working || this.needsReply != needsReply;
        if (!hasEpisode || (working && !this.working))
            dismissWorking = dismissFinal = false;
        if (!working)
        {
            // Preserve duplicate-suppression across Hide without retaining the hidden reply.
            var stamp = (StringComparer.Ordinal.GetHashCode(heading ?? ""),
                StringComparer.Ordinal.GetHashCode(text ?? ""), text?.Length ?? 0, needsReply);
            if (!finalStamp.Equals(stamp))
                dismissFinal = false;
            finalStamp = stamp;
        }
        hasEpisode = true;
        this.working = working;
        this.needsReply = needsReply;
        this.reduceMotion = reduceMotion;
        if (working ? dismissWorking : dismissFinal)
            return;

        bool opening = !window.IsVisible;
        if (opening)
            new WindowInteropHelper(window).EnsureHandle();
        ReadProtection();
        var focused = Keyboard.FocusedElement as UIElement;

        heading = captureProtected && !string.IsNullOrWhiteSpace(heading)
            ? heading : working ? "正在处理" : needsReply ? "需要回复" : "回信";
        text = captureProtected ? (text ?? "") : "打开任务窗口即可查看。";
        bool headingChanged = title.Text != heading;
        bool textChanged = body.Text != text;
        title.Text = heading;
        if (textChanged)
        {
            string selection = body.SelectedText;
            int start = body.SelectionStart;
            body.Text = text;
            if (selection.Length != 0 && start <= text.Length - selection.Length &&
                string.CompareOrdinal(text, start, selection, 0, selection.Length) == 0)
                body.Select(start, selection.Length);
            else
                body.ScrollToHome();
            ResetCopyFeedback();
        }
        well.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        reply.Visibility = needsReply && followUp != null ? Visibility.Visible : Visibility.Collapsed;
        view.Visibility = reveal != null ? Visibility.Visible : Visibility.Collapsed;
        stopButton.Visibility = working && stop != null ? Visibility.Visible : Visibility.Collapsed;
        copy.Visibility = captureProtected && text.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        if (opening || phaseChanged || headingChanged || textChanged)
        {
            PauseExpiration();
            remaining = ReadTime;
        }

        ApplyTheme();
        if (window.IsActive && focused != null && !focused.IsVisible)
            FocusContent();
        if (opening)
        {
            if (visible == null)
                visible = new List<ReplyBubble>();
            visible.Add(this);
            ReflowVisible();
            window.Show();
            window.UpdateLayout();
            ReflowVisible();
        }
        else
            ScheduleLayout();

        if (!MotionAllowed)
            ResetMotion();
        else if (opening || phaseChanged)
            AnimateMark();
        if (opening || phaseChanged || headingChanged)
            Announce(title);
        UpdateExpiration();
    }

    internal void Hide()
    {
        owner.Dispatcher.VerifyAccess();
        if (disposed || !hasEpisode)
            return;
        if (working)
            dismissWorking = true;
        else
            dismissFinal = true;

        PauseExpiration();
        ResetCopyFeedback();
        ResetMotion();
        if (window.IsVisible)
            window.Hide();
        visible?.Remove(this);
        ResetExpansion();
        title.Text = body.Text = "";
        ReflowVisible();
    }

    void ResetExpansion()
    {
        expanded = overflowing = false;
        expand.Visibility = Visibility.Collapsed;
        expand.Content = "展开";
        AutomationProperties.SetName(expand, "展开回复");
        body.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
    }

    public void Dispose()
    {
        owner.Dispatcher.VerifyAccess();
        if (!disposed)
        {
            Release();
            window.Close();
        }
    }

    void Release()
    {
        if (disposed)
            return;
        disposed = true;
        expiration.Stop();
        copyFeedback.Stop();
        elapsed.Reset();
        pendingLayout?.Abort();
        visible?.Remove(this);
        owner.LocationChanged -= OwnerMoved;
        owner.SizeChanged -= OwnerResized;
        owner.StateChanged -= OwnerMoved;
        owner.IsVisibleChanged -= OwnerVisibilityChanged;
        owner.PreviewKeyDown -= OwnerKeyDown;
        owner.Closed -= OwnerClosed;
        SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
        if (source != null && !source.IsDisposed)
            source.RemoveHook(WindowMessage);
        ResetMotion();
        finalStamp = default;
        title.Text = body.Text = "";
        if (!owner.Dispatcher.HasShutdownStarted)
            ReflowVisible();
    }

    void OwnerClosed(object sender, EventArgs e) => Dispose();
    void OwnerMoved(object sender, EventArgs e) => ScheduleLayout();
    void OwnerResized(object sender, SizeChangedEventArgs e) => ScheduleLayout();
    void OwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => ScheduleLayout();

    void OwnerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.R || Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift) ||
            !window.IsVisible)
            return;
        e.Handled = true;
        if (e.IsRepeat)
            return;
        window.Activate();
        FocusContent();
    }

    void FocusContent()
    {
        if (well.IsVisible && body.Focus())
            return;
        if (reply.IsVisible && reply.Focus())
            return;
        if (view.IsVisible && view.Focus())
            return;
        close.Focus();
    }

    void InvokeAndHide(Action action)
    {
        if (!window.IsVisible || action == null)
            return;
        Hide();
        action();
    }

    void ToggleExpanded()
    {
        if (!window.IsVisible || !expand.IsVisible)
            return;
        expanded = !expanded;
        expand.Content = expanded ? "收起" : "展开";
        AutomationProperties.SetName(expand, expanded ? "收起回复" : "展开回复");
        body.VerticalScrollBarVisibility = expanded ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        if (!expanded)
            body.ScrollToHome();
        ScheduleLayout();
        if (MotionAllowed)
            RevealOpacity(well, .9, 120);
        UpdateExpiration();
    }

    void BodyLayoutUpdated(object sender, EventArgs e)
    {
        if (!window.IsVisible || disposed)
            return;
        // Compare the full document with the compact viewport even while expanded.
        bool over = body.IsVisible && messageHost.ExtentHeight > previewHeight - body.Padding.Top - body.Padding.Bottom + 1;
        if (over == overflowing)
            return;
        overflowing = over;
        expand.Visibility = overflowing || expanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateExpiration();
    }

    bool CanExpire => window.IsVisible && !window.IsMouseOver && !window.IsActive &&
        !working && !needsReply && !expanded && !overflowing;

    void PauseExpiration()
    {
        expiration.Stop();
        if (elapsed.IsRunning)
        {
            remaining -= elapsed.Elapsed;
            elapsed.Reset();
        }
    }

    void UpdateExpiration()
    {
        PauseExpiration();
        if (!CanExpire)
            return;
        elapsed.Start();
        expiration.Interval = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
        expiration.Start();
    }

    void CopyText()
    {
        if (!window.IsVisible || !ReadProtection() || body.Text.Length == 0)
            return;
        string text = body.SelectionLength != 0 ? body.SelectedText : body.Text;
        try
        {
            Clipboard.SetDataObject(CopyData(text), false);
            copy.Content = "已复制";
            copied = true;
        }
        catch (ExternalException)
        {
            copied = false;
            copy.Content = "复制失败";
        }
        AutomationProperties.SetName(copy, (string)copy.Content);
        StyleActions();
        Announce(copy);
        if (MotionAllowed)
            RevealOpacity(copy, .86, 110);
        copyFeedback.Stop();
        copyFeedback.Start();
    }

    static DataObject CopyData(string text)
    {
        var data = new DataObject(DataFormats.UnicodeText, text);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]), false);
        return data;
    }

    void ResetCopyFeedback()
    {
        copyFeedback.Stop();
        copied = false;
        copy.BeginAnimation(UIElement.OpacityProperty, null);
        copy.Content = "复制";
        copy.Foreground = ink;
        AutomationProperties.SetName(copy, "复制");
    }

    void SourceInitialized(object sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(window).Handle;
        const int extendedStyle = -20, toolWindow = 0x80, appWindow = 0x40000;
        int style = GetWindowLong(handle, extendedStyle);
        SetWindowLong(handle, extendedStyle, (style | toolWindow) & ~appWindow);
        source = HwndSource.FromHwnd(handle);
        source.AddHook(WindowMessage);
        SetWindowDisplayAffinity(handle, ExcludeFromCapture);
        ReadProtection();
    }

    bool ReadProtection()
    {
        if (source == null || source.IsDisposed)
            return false;
        bool wasProtected = captureProtected;
        captureProtected = GetWindowDisplayAffinity(source.Handle, out uint affinity) && affinity == ExcludeFromCapture;
        if (wasProtected && !captureProtected)
        {
            bool moveFocus = copy.IsKeyboardFocused || expand.IsKeyboardFocused;
            ResetCopyFeedback();
            title.Text = working ? "正在处理" : needsReply ? "需要回复" : "回信";
            body.Text = "打开任务窗口即可查看。";
            copy.Visibility = Visibility.Collapsed;
            ResetExpansion();
            if (moveFocus) FocusContent();
            ScheduleLayout();
        }
        return captureProtected;
    }

    IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0010 && !disposed) // WM_CLOSE
        {
            handled = true;
            Hide();
        }
        else if (message == 0x001A || message == 0x007E || message == 0x02E0 || message == 0x031E)
        {
            ReadProtection();
            ScheduleLayout();
        }
        return IntPtr.Zero;
    }

    void ScheduleLayout()
    {
        if (disposed || !window.IsVisible || pendingLayout?.Status == DispatcherOperationStatus.Pending)
            return;
        pendingLayout = owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            pendingLayout = null;
            if (!disposed && window.IsVisible)
                ReflowVisible();
        }));
    }

    static void ReflowVisible()
    {
        if (visible == null || visible.Count == 0)
            return;
        var placed = new Dictionary<IntPtr, List<PixelRect>>();
        foreach (var bubble in visible)
        {
            if (bubble.source == null || bubble.source.IsDisposed)
                continue;
            IntPtr ownerHandle = new WindowInteropHelper(bubble.owner).Handle;
            IntPtr monitor = ownerHandle != IntPtr.Zero
                ? MonitorFromWindow(ownerHandle, 2)
                : MonitorFromPoint(new PixelPoint(), 1);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
                continue;
            if (!placed.TryGetValue(monitor, out var siblings))
            {
                siblings = new List<PixelRect>();
                placed.Add(monitor, siblings);
            }

            var avoid = new PixelRect();
            if (ownerHandle != IntPtr.Zero && bubble.owner.IsVisible && bubble.owner.WindowState != WindowState.Minimized)
                GetWindowRect(ownerHandle, out avoid);
            siblings.Add(bubble.Place(info.Work, avoid, siblings, ownerHandle));
        }
    }

    PixelRect Place(PixelRect work, PixelRect avoid, List<PixelRect> siblings, IntPtr ownerHandle)
    {
        IntPtr handle = source.Handle;
        uint dpi = GetDpiForWindow(ownerHandle != IntPtr.Zero ? ownerHandle : handle);
        double scale = dpi == 0 ? 1 : dpi / 96.0;
        int gap = Math.Max(0, Math.Min((int)Math.Ceiling(12 * scale), Math.Min(work.Width, work.Height) / 8));
        int maxWidth = Math.Max(1, work.Width - 2 * gap);
        int maxHeight = Math.Max(1, work.Height - 2 * gap);
        double width = Math.Min(432, maxWidth / scale);
        double heightLimit = maxHeight / scale;
        window.Width = width;
        window.MaxHeight = heightLimit;
        title.MaxHeight = Math.Max(title.FontSize * 1.5, Math.Min(title.FontSize * 4, heightLimit * .4));
        // Measure the wrapping header and actual controls before reserving the reading viewport.
        var inner = new Size(Math.Max(1, width - 25), double.PositiveInfinity);
        header.Measure(inner);
        actions.Measure(inner);
        double availableForBody = Math.Max(24, heightLimit - header.DesiredSize.Height - actions.DesiredSize.Height - 25);
        previewHeight = Math.Min(110, availableForBody);
        body.MaxHeight = expanded ? Math.Max(previewHeight, Math.Min(520, availableForBody)) : previewHeight;
        card.Measure(new Size(width, heightLimit));
        int w = Math.Min(maxWidth, (int)Math.Ceiling(width * scale));
        int h = Math.Min(maxHeight, Math.Max(1, (int)Math.Ceiling(card.DesiredSize.Height * scale)));

        var location = FindSpace(work, avoid, siblings, w, h, gap);
        if (GetWindowRect(handle, out var actual) && (location.Left != actual.Left || location.Top != actual.Top))
            SetWindowPos(handle, IntPtr.Zero, location.Left, location.Top, 0, 0, MoveWithoutActivation);

        return location;
    }

    static PixelRect FindSpace(PixelRect work, PixelRect avoid, List<PixelRect> siblings, int w, int h, int gap)
    {
        int left = work.Left + gap, right = Math.Max(left, work.Right - w - gap);
        int top = work.Top + gap, bottom = Math.Max(top, work.Bottom - h - gap);
        var xs = new List<int> { right, left };
        var ys = new List<int> { bottom, top };
        if (avoid.Width > 0)
        {
            xs.Add(avoid.Left - w - gap);
            xs.Add(avoid.Right + gap);
            ys.Add(avoid.Top - h - gap);
            ys.Add(avoid.Bottom + gap);
        }
        foreach (var rect in siblings)
        {
            xs.Add(rect.Left - w - gap);
            xs.Add(rect.Right + gap);
            ys.Add(rect.Top - h - gap);
            ys.Add(rect.Bottom + gap);
        }

        var best = new PixelRect();
        long bestStack = long.MaxValue, bestOwner = long.MaxValue, bestDistance = long.MaxValue;
        foreach (int proposedX in xs)
        foreach (int proposedY in ys)
        {
            int x = Math.Max(left, Math.Min(right, proposedX));
            int y = Math.Max(top, Math.Min(bottom, proposedY));
            var rect = new PixelRect { Left = x, Top = y, Right = x + w, Bottom = y + h };
            long stack = 0;
            foreach (var sibling in siblings)
                stack += rect.Intersection(sibling);
            long cover = rect.Intersection(avoid);
            long distance = (long)(right - x) * (right - x) + (long)(bottom - y) * (bottom - y);
            if (stack > bestStack || (stack == bestStack && cover > bestOwner) ||
                (stack == bestStack && cover == bestOwner && distance >= bestDistance))
                continue;
            best = rect;
            bestStack = stack;
            bestOwner = cover;
            bestDistance = distance;
        }
        return best;
    }

    void SystemAppearanceChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast) &&
            e.PropertyName != nameof(SystemParameters.ClientAreaAnimation))
            return;
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (disposed || !window.IsVisible)
                return;
            ApplyTheme();
            if (!MotionAllowed)
                ResetMotion();
            ScheduleLayout();
        }));
    }

    void ApplyTheme() => ApplyPalette(SystemParameters.HighContrast);

    void ApplyPalette(bool systemContrast)
    {
        if (!paletteReady || highContrast != systemContrast)
        {
            paletteReady = true;
            highContrast = systemContrast;
            ink = highContrast ? SystemColors.WindowTextBrush : FloatingGlass.BrightInk;
            secondary = highContrast ? SystemColors.WindowTextBrush : FloatingGlass.SecondaryInk;
            signal = highContrast ? SystemColors.HighlightBrush : FloatingGlass.Blue;
            muted = highContrast ? SystemColors.WindowBrush : FloatingGlass.Rail;
            line = highContrast ? SystemColors.WindowTextBrush : FloatingGlass.Solid(0x6684AA);
            success = highContrast ? ink : FloatingGlass.Solid(0xAFF3D8);
            primaryText = highContrast ? SystemColors.HighlightTextBrush : Brushes.White;
            card.Background = highContrast ? SystemColors.WindowBrush : FloatingGlass.Navy;
            card.BorderBrush = highContrast ? line : FloatingGlass.Rim;
            card.CornerRadius = new CornerRadius(highContrast ? 0 : 25);
            window.Resources["FloatingBevel"] = highContrast ? Brushes.Transparent : FloatingGlass.Bevel;
            well.Background = highContrast ? SystemColors.WindowBrush : FloatingGlass.Solid(0x13243E);
            well.CornerRadius = new CornerRadius(highContrast ? 0 : 16);
            lens.Background = highContrast ? Brushes.Transparent : FloatingGlass.Lens;
            title.Foreground = body.Foreground = ink;
            body.SelectionBrush = signal;
            body.SelectionTextBrush = primaryText;
            body.SelectionOpacity = 1;
            closeIcon.Stroke = secondary;
            mark.Stroke = ink;
            primaryTemplate = ActionTemplate(true, false);
            secondaryTemplate = ActionTemplate(false, false);
            closeTemplate = ActionTemplate(false, true);
            if (highContrast)
                messageHost.ClearValue(Control.TemplateProperty);
            else
                messageHost.Template = ReadScrollTemplate();
        }
        mark.Data = working ? Pointer : needsReply ? Wave : RestingWave;
        UpdateBodyFocus();
        StyleActions();
    }

    void UpdateBodyFocus() => well.BorderBrush = body.IsKeyboardFocused
        ? (highContrast ? signal : FloatingGlass.Solid(0xBDEBFF))
        : line;

    void StyleActions()
    {
        var primary = needsReply && followUp != null ? reply : (!working ? view : null);
        foreach (var button in new[] { reply, view, stopButton, copy, expand, close })
        {
            bool main = button == primary;
            button.Background = main ? signal : (button == close ? muted : Brushes.Transparent);
            button.BorderBrush = highContrast ? ink : Brushes.Transparent;
            button.Foreground = main ? primaryText : button == copy && copied ? success : ink;
            var template = main ? primaryTemplate : button == close ? closeTemplate : secondaryTemplate;
            if (button.Template != template)
                button.Template = template;
        }
    }

    ControlTemplate ActionTemplate(bool primary, bool isClose)
    {
        var root = new FrameworkElementFactory(typeof(Border), "Face");
        root.SetValue(Border.CornerRadiusProperty, new CornerRadius(highContrast ? 0 : isClose ? 16 : 22));
        root.SetValue(Border.BorderThicknessProperty, new Thickness(2));
        root.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        root.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        root.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        root.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = root };
        var hover = highContrast ? (primary ? signal : muted) : FloatingGlass.Solid(primary ? 0x0059C8 : 0x233B5D);
        template.Triggers.Add(StateTrigger(UIElement.IsMouseOverProperty, Border.BackgroundProperty, hover));
        var press = highContrast ? (primary ? signal : muted) : FloatingGlass.Solid(primary ? 0x004FAB : 0x2D476C);
        template.Triggers.Add(StateTrigger(Button.IsPressedProperty, Border.BackgroundProperty, press));
        template.Triggers.Add(StateTrigger(UIElement.IsKeyboardFocusedProperty, Border.BorderBrushProperty,
            highContrast ? (primary ? primaryText : SystemColors.HighlightBrush) : FloatingGlass.Solid(0xC6F2FF)));
        return template;
    }

    ControlTemplate ReadScrollTemplate()
    {
        var dock = new FrameworkElementFactory(typeof(DockPanel));
        var vertical = new FrameworkElementFactory(typeof(ReplyScrollBar), "PART_VerticalScrollBar");
        vertical.SetValue(DockPanel.DockProperty, Dock.Right);
        vertical.SetValue(ScrollBar.OrientationProperty, Orientation.Vertical);
        vertical.SetValue(FrameworkElement.WidthProperty, 18.0);
        vertical.SetValue(UIElement.FocusableProperty, false);
        vertical.SetValue(Control.ForegroundProperty, secondary);
        vertical.SetValue(AutomationProperties.NameProperty, "回复滚动条");
        vertical.SetValue(UIElement.VisibilityProperty, new TemplateBindingExtension(ScrollViewer.ComputedVerticalScrollBarVisibilityProperty));
        vertical.SetValue(RangeBase.MaximumProperty, new TemplateBindingExtension(ScrollViewer.ScrollableHeightProperty));
        vertical.SetValue(ScrollBar.ViewportSizeProperty, new TemplateBindingExtension(ScrollViewer.ViewportHeightProperty));
        vertical.SetBinding(RangeBase.ValueProperty, new Binding(nameof(ScrollViewer.VerticalOffset))
        {
            RelativeSource = RelativeSource.TemplatedParent,
            Mode = BindingMode.OneWay
        });
        var track = new FrameworkElementFactory(typeof(Track), "PART_Track");
        track.SetValue(Track.OrientationProperty, Orientation.Vertical);
        track.SetValue(Track.IsDirectionReversedProperty, true);
        track.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 8, 0, 8));
        vertical.SetValue(Control.TemplateProperty, new ControlTemplate(typeof(ReplyScrollBar)) { VisualTree = track });
        dock.AppendChild(vertical);
        var presenter = new FrameworkElementFactory(typeof(ScrollContentPresenter), "PART_ScrollContentPresenter");
        presenter.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        presenter.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        presenter.SetValue(ContentPresenter.ContentTemplateProperty, new TemplateBindingExtension(ContentControl.ContentTemplateProperty));
        dock.AppendChild(presenter);
        return new ControlTemplate(typeof(ScrollViewer)) { VisualTree = dock };
    }

    sealed class ReplyScrollBar : ScrollBar
    {
        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            if (!(GetTemplateChild("PART_Track") is Track track))
                return;
            var hitArea = new FrameworkElementFactory(typeof(Border));
            hitArea.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var rail = new FrameworkElementFactory(typeof(Border));
            rail.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            rail.SetValue(FrameworkElement.WidthProperty, 5.0);
            rail.SetValue(Border.BackgroundProperty, Foreground);
            rail.SetValue(Border.CornerRadiusProperty, new CornerRadius(2.5));
            hitArea.AppendChild(rail);
            track.Thumb = new Thumb
            {
                MinHeight = 18,
                Template = new ControlTemplate(typeof(Thumb)) { VisualTree = hitArea }
            };
            track.DecreaseRepeatButton = ScrollPage(PageUpCommand);
            track.IncreaseRepeatButton = ScrollPage(PageDownCommand);
        }

        RepeatButton ScrollPage(RoutedCommand command)
        {
            var hitArea = new FrameworkElementFactory(typeof(Border));
            hitArea.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            return new RepeatButton
            {
                Focusable = false,
                Command = command,
                CommandTarget = this,
                Template = new ControlTemplate(typeof(RepeatButton)) { VisualTree = hitArea }
            };
        }
    }

    static Trigger StateTrigger(DependencyProperty state, DependencyProperty property, object value)
    {
        var trigger = new Trigger { Property = state, Value = true };
        trigger.Setters.Add(new Setter(property, value, "Face"));
        return trigger;
    }

    bool MotionAllowed => !reduceMotion && !highContrast && SystemParameters.ClientAreaAnimation;

    static void RevealOpacity(UIElement element, double from, int duration)
    {
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(duration))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
    }

    void AnimateMark()
    {
        double offset = markArrival.Y;
        markArrival.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(
            Math.Abs(offset) > .1 ? offset : 2, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
    }

    void ResetMotion()
    {
        markArrival.BeginAnimation(TranslateTransform.YProperty, null);
        well.BeginAnimation(UIElement.OpacityProperty, null);
        copy.BeginAnimation(UIElement.OpacityProperty, null);
    }

    static void Announce(UIElement element)
        => UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    static Button ButtonFor(string caption, string id, int tab, Action activate)
    {
        var button = new Button
        {
            Style = null,
            Content = caption,
            MinHeight = 44,
            MinWidth = 44,
            Padding = new Thickness(9, 0, 9, 0),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            TabIndex = tab,
            FocusVisualStyle = null
        };
        AutomationProperties.SetName(button, caption);
        AutomationProperties.SetAutomationId(button, "ReplyBubble" + id);
        button.Click += (s, e) => activate();
        return button;
    }

    static Path Icon(Geometry drawing, double side) => new Path
    {
        Data = drawing,
        Stretch = Stretch.Uniform,
        Width = side,
        Height = side,
        StrokeThickness = 1.7,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    [StructLayout(LayoutKind.Sequential)]
    struct PixelPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct PixelRect
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public long Intersection(PixelRect other) =>
            (long)Math.Max(0, Math.Min(Right, other.Right) - Math.Max(Left, other.Left)) *
                Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public PixelRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")]
    static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(PixelPoint point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hwnd, out PixelRect rect);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
