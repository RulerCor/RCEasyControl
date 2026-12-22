using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Shell;
using System.Windows.Threading;

internal sealed class ContextHint
{
    const double Inset = 8, Gap = 6, MaxWidth = 312;
    static readonly DependencyProperty OwnerProperty =
        DependencyProperty.RegisterAttached("HintOwner", typeof(ContextHint), typeof(ContextHint));
    static readonly DependencyPropertyDescriptor ToolTipProperty =
        DependencyPropertyDescriptor.FromProperty(FrameworkElement.ToolTipProperty, typeof(Button));

    readonly Window window;
    readonly Canvas layer;
    readonly Func<bool> motion;
    readonly DispatcherTimer dwell, leave;
    readonly HintBorder card;
    readonly TextBlock label;
    Button hovered, anchor;
    WeakReference<Button> returnFocus;
    Point? dismissedOverCard;
    bool reading, keyboard, pressing;

    static ContextHint()
    {
        // These are direct events. Class handlers also cover buttons created after Install.
        EventManager.RegisterClassHandler(typeof(Button), Mouse.MouseEnterEvent, new MouseEventHandler(EnterButton));
        EventManager.RegisterClassHandler(typeof(Button), Mouse.MouseLeaveEvent, new MouseEventHandler(LeaveButton));
        EventManager.RegisterClassHandler(typeof(Button), ToolTipService.ToolTipOpeningEvent,
            new ToolTipEventHandler(SuppressNative));
    }

    internal static void Install(Window window, Func<bool> motion)
    {
        if (window.GetValue(OwnerProperty) != null || !(window.FindName("HintLayer") is Canvas layer)) return;
        window.SetValue(OwnerProperty, new ContextHint(window, layer, motion));
    }

    // The host retains ownership of Escape and any safety or navigation action it runs.
    internal static bool Dismiss(Window window) =>
        (window.GetValue(OwnerProperty) as ContextHint)?.Dismiss() ?? false;

    ContextHint(Window window, Canvas layer, Func<bool> motion)
    {
        this.window = window;
        this.layer = layer;
        this.motion = motion;
        layer.Background = null;
        layer.ClipToBounds = true;
        layer.Focusable = false;
        label = new TextBlock { FontSize = 16, TextWrapping = TextWrapping.Wrap };
        card = new HintBorder { Padding = new Thickness(12, 8, 12, 8), Child = label, Focusable = false };
        WindowChrome.SetIsHitTestVisibleInChrome(card, true);
        card.MouseEnter += (s, e) => { reading = true; leave.Stop(); };
        card.MouseLeave += (s, e) => { reading = false; CheckResidence(); };

        dwell = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(360) };
        dwell.Tick += (s, e) =>
        {
            dwell.Stop();
            if (Mouse.Captured == null && Mouse.LeftButton == MouseButtonState.Released &&
                Mouse.RightButton == MouseButtonState.Released)
                Show(hovered, false);
        };
        leave = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(200) };
        leave.Tick += (s, e) =>
        {
            leave.Stop();
            if (!HasReader) Hide();
        };

        window.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(FocusGained), true);
        window.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(FocusLost), true);
        window.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(PointerPressed), true);
        window.AddHandler(UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>(PointerPressed), true);
        window.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
        {
            if (e.OriginalSource == anchor || e.OriginalSource == hovered) Dismiss();
        }), true);
        window.Deactivated += (s, e) =>
        {
            // WPF restores logical focus on activation, sometimes after Activated.
            // Do not reopen a hint or keep a removed page alive across that switch.
            var previous = ButtonAt(FocusManager.GetFocusedElement(window));
            returnFocus = previous == null ? null : new WeakReference<Button>(previous);
            Reset();
        };
        window.IsVisibleChanged += (s, e) => { if (!window.IsVisible) Reset(); };
        window.StateChanged += (s, e) => { if (window.WindowState == WindowState.Minimized) Reset(); };
        window.Closed += (s, e) => { Reset(); window.ClearValue(OwnerProperty); };
    }

    static string TextFor(Button button) =>
        button != null && button.IsEnabled && ToolTipService.GetIsEnabled(button) &&
        button.ToolTip is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

    static ContextHint GetOwner(Button button)
    {
        var hint = Window.GetWindow(button)?.GetValue(OwnerProperty) as ContextHint;
        return hint != null && hint.layer.IsVisible && hint.SharesSurface(button) ? hint : null;
    }

    bool SharesSurface(Button button)
    {
        var source = PresentationSource.FromVisual(layer);
        return source != null && source == PresentationSource.FromVisual(button);
    }

    static void SuppressNative(object sender, ToolTipEventArgs e)
    {
        var button = (Button)sender;
        if (TextFor(button) != null && GetOwner(button) != null) e.Handled = true;
    }

    static void EnterButton(object sender, MouseEventArgs e)
    {
        var button = (Button)sender;
        if (TextFor(button) == null || e.StylusDevice?.TabletDevice.Type == TabletDeviceType.Touch) return;
        var hint = GetOwner(button);
        if (hint == null || !hint.window.IsActive || hint.hovered == button) return;
        hint.SetHovered(button);
        hint.dwell.Stop();
        hint.CheckResidence();
        if (hint.dismissedOverCard == Mouse.GetPosition(hint.layer)) return;
        hint.dismissedOverCard = null;
        if (hint.anchor != button && Mouse.Captured == null && !hint.pressing)
            hint.dwell.Start();
    }

    static void LeaveButton(object sender, MouseEventArgs e)
    {
        var button = (Button)sender;
        var hint = GetOwner(button);
        if (hint == null || hint.hovered != button) return;
        hint.ClearHovered();
    }

    void SetHovered(Button button)
    {
        if (hovered != null)
        {
            hovered.Unloaded -= HoveredUnloaded;
            hovered.IsVisibleChanged -= HoveredVisibilityChanged;
        }
        hovered = button;
        if (hovered != null)
        {
            hovered.Unloaded += HoveredUnloaded;
            hovered.IsVisibleChanged += HoveredVisibilityChanged;
        }
    }

    void HoveredUnloaded(object sender, RoutedEventArgs e) => ClearHovered();
    void HoveredVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue) ClearHovered();
    }

    void ClearHovered()
    {
        SetHovered(null);
        dwell.Stop();
        CheckResidence();
    }

    static Button ButtonAt(IInputElement element)
    {
        var node = element as DependencyObject;
        while (node != null)
        {
            if (node is Button button) return button;
            if (node is ContentElement content)
                node = ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent;
            else
                node = node is Visual || node is Visual3D ? VisualTreeHelper.GetParent(node) : null;
        }
        return null;
    }

    void FocusGained(object sender, KeyboardFocusChangedEventArgs e)
    {
        var button = ButtonAt(e.NewFocus);
        if (returnFocus != null && e.NewFocus != window)
        {
            bool restored = returnFocus.TryGetTarget(out var previous) && previous == button;
            returnFocus = null;
            if (restored) return;
        }
        if (button == null || button == ButtonAt(e.OldFocus) || pressing ||
            InputManager.Current.MostRecentInputDevice is MouseDevice ||
            InputManager.Current.MostRecentInputDevice is StylusDevice) return;
        if (TextFor(button) == null) return;
        dwell.Stop();
        Show(button, true);
    }

    void FocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (anchor == null || anchor != ButtonAt(e.OldFocus) || anchor == ButtonAt(e.NewFocus)) return;
        keyboard = false;
        if (!HasReader) Hide();
    }

    void PointerPressed(object sender, RoutedEventArgs e)
    {
        if (!pressing)
        {
            pressing = true;
            window.Dispatcher.InvokeAsync(() => pressing = false, DispatcherPriority.Input);
        }
        Dismiss();
    }

    bool HasReader => anchor != null && (keyboard || hovered == anchor || reading);

    void CheckResidence()
    {
        if (anchor == null || HasReader) leave.Stop();
        else if (!leave.IsEnabled) leave.Start();
    }

    bool Dismiss()
    {
        bool hadHint = anchor != null || dwell.IsEnabled;
        if (reading) dismissedOverCard = Mouse.GetPosition(layer);
        dwell.Stop();
        Hide();
        return hadHint;
    }

    void Reset()
    {
        Dismiss();
        SetHovered(null);
        dismissedOverCard = null;
    }

    void Show(Button button, bool fromKeyboard)
    {
        string text = TextFor(button);
        if (text == null || !window.IsActive || !button.IsVisible || !SharesSurface(button)) return;
        if (anchor == button)
        {
            keyboard |= fromKeyboard;
            leave.Stop();
            return;
        }
        Hide();
        anchor = button;
        keyboard = fromKeyboard || button.IsKeyboardFocusWithin &&
            InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        bool arranged = button.IsArrangeValid && layer.IsArrangeValid;
        label.Text = text;
        SetAppearance();
        card.Visibility = Visibility.Hidden;
        layer.Children.Add(card);
        anchor.Unloaded += SourceUnloaded;
        anchor.IsVisibleChanged += SourceChanged;
        anchor.IsEnabledChanged += SourceChanged;
        ToolTipProperty.AddValueChanged(anchor, ContentChanged);
        window.LayoutUpdated += LayoutChanged;
        SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
        if (arranged) UpdatePlacement();
    }

    bool MayAnimate => motion?.Invoke() == true && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    void SetAppearance()
    {
        bool contrast = SystemParameters.HighContrast;
        card.CornerCut = contrast ? 0 : 5;
        card.InvalidateVisual();
        card.SetResourceReference(Border.BackgroundProperty, contrast ? (object)SystemColors.WindowBrushKey : "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, contrast ? (object)SystemColors.WindowTextBrushKey : "Link");
        label.SetResourceReference(TextBlock.ForegroundProperty, contrast ? (object)SystemColors.WindowTextBrushKey : "Ink");
        if (!MayAnimate) card.BeginAnimation(UIElement.OpacityProperty, null);
    }

    void SystemAppearanceChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast) &&
            e.PropertyName != nameof(SystemParameters.ClientAreaAnimation)) return;
        if (window.Dispatcher.CheckAccess())
        {
            if (anchor != null) SetAppearance();
        }
        else
            window.Dispatcher.InvokeAsync(() => { if (anchor != null) SetAppearance(); });
    }

    void SourceChanged(object sender, DependencyPropertyChangedEventArgs e) { if (!(bool)e.NewValue) Hide(); }
    void SourceUnloaded(object sender, RoutedEventArgs e) => Hide();
    void ContentChanged(object sender, EventArgs e)
    {
        var text = TextFor(anchor);
        if (text == null) Hide();
        else
        {
            label.Text = text;
            if (card.Visibility == Visibility.Visible) UpdatePlacement();
        }
    }

    void LayoutChanged(object sender, EventArgs e) { if (anchor != null) UpdatePlacement(); }

    void UpdatePlacement()
    {
        if (!Place()) { Hide(); return; }
        if (card.Visibility == Visibility.Visible) return;
        card.Visibility = Visibility.Visible;
        if (MayAnimate)
            card.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(.74, 1, TimeSpan.FromMilliseconds(125)) { FillBehavior = FillBehavior.Stop });
    }

    void Hide()
    {
        leave.Stop();
        if (anchor == null) return;
        var previous = anchor;
        anchor = null;
        keyboard = reading = false;
        previous.Unloaded -= SourceUnloaded;
        previous.IsVisibleChanged -= SourceChanged;
        previous.IsEnabledChanged -= SourceChanged;
        ToolTipProperty.RemoveValueChanged(previous, ContentChanged);
        window.LayoutUpdated -= LayoutChanged;
        SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
        card.BeginAnimation(UIElement.OpacityProperty, null);
        layer.Children.Remove(card);
    }

    bool Place()
    {
        if (!anchor.IsVisible || !SharesSurface(anchor)) return false;
        var bounds = new Rect(layer.RenderSize);
        Rect source = anchor.TransformToVisual(layer).TransformBounds(new Rect(anchor.RenderSize));
        source.Intersect(bounds);
        bool inScrollViewport = false;
        for (var parent = VisualTreeHelper.GetParent(anchor) as FrameworkElement; parent != null && !source.IsEmpty;
            parent = VisualTreeHelper.GetParent(parent) as FrameworkElement)
        {
            bool viewport = parent is ScrollContentPresenter;
            inScrollViewport |= viewport;
            if (parent.ClipToBounds || viewport)
                source.Intersect(parent.TransformToVisual(layer).TransformBounds(new Rect(parent.RenderSize)));
        }
        if (source.IsEmpty || source.Width <= 0 || source.Height <= 0 || bounds.Width < Inset * 2 + 40) return false;

        // Wide settings rows can put the hint beside the list, leaving the next row reachable.
        double leftSpace = source.Left - Gap - Inset;
        double rightSpace = bounds.Right - Inset - Gap - source.Right;
        double sideSpace = Math.Max(leftSpace, rightSpace);
        bool beside = inScrollViewport && source.Width >= MaxWidth && sideSpace >= 192;
        Size size = MeasureCard(beside ? sideSpace : bounds.Width - Inset * 2);
        double right = bounds.Right - Inset - size.Width;
        double bottom = bounds.Bottom - Inset - size.Height;
        if (right < Inset || bottom < Inset) return false;
        if (beside)
        {
            SetPosition(leftSpace >= rightSpace ? source.Left - Gap - size.Width : source.Right + Gap,
                Math.Max(Inset, Math.Min(source.Top, bottom)));
            return true;
        }
        double x = Math.Max(Inset, Math.Min(source.Left, right));
        double y = source.Bottom + Gap;
        if (y > bottom)
        {
            y = source.Top - Gap - size.Height;
            if (y < Inset)
            {
                y = Math.Max(Inset, Math.Min(source.Top, bottom));
                x = source.Right + Gap;
                if (x > right) x = source.Left - Gap - size.Width;
                if (x < Inset) return false;
            }
        }
        SetPosition(x, y);
        return true;
    }

    Size MeasureCard(double width)
    {
        card.MaxWidth = Math.Min(MaxWidth, width);
        // Match Canvas's constraint so stable layout passes reuse the measured size.
        card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return card.DesiredSize;
    }

    void SetPosition(double x, double y)
    {
        if (Canvas.GetLeft(card) != x) Canvas.SetLeft(card, x);
        if (Canvas.GetTop(card) != y) Canvas.SetTop(card, y);
    }

    sealed class HintBorder : Border
    {
        internal double CornerCut { get; set; }

        protected override void OnRender(DrawingContext drawing)
        {
            double right = RenderSize.Width - .5;
            double bottom = RenderSize.Height - .5;
            if (right <= .5 || bottom <= .5) return;
            double cut = Math.Min(CornerCut, Math.Min(right, bottom) - .5);
            var outline = new StreamGeometry();
            using (var path = outline.Open())
            {
                path.BeginFigure(new Point(.5, .5), true, true);
                path.LineTo(new Point(right - cut, .5), true, false);
                path.LineTo(new Point(right, .5 + cut), true, false);
                path.LineTo(new Point(right, bottom), true, false);
                path.LineTo(new Point(.5, bottom), true, false);
            }
            outline.Freeze();
            var edge = BorderBrush == null ? null : new Pen(BorderBrush, 1);
            drawing.DrawGeometry(Background, edge, outline);
        }
    }
}
