using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

static class ContextHintChecks
{
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder name, int length, out int needed);

    static int count;

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            var name = new StringBuilder(140);
            Require(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
                name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal), "Use PrivateRun.");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Exception failure = null;
            app.Dispatcher.InvokeAsync(async () =>
            {
                try { await Run(Array.IndexOf(args, "--snapshot") >= 0); }
                catch (Exception ex) { failure = ex; }
                finally { app.Shutdown(); }
            });
            app.Run();
            if (failure != null) throw failure;
            Console.WriteLine("ContextHint passed {0} checks.", count);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Check " + (count + 1) + ": " + message);
        count++;
    }

    static Button AddButton(Panel parent, string content, object tip, double x, double y)
    {
        var button = new Button { Content = content, ToolTip = tip, Width = 86, Height = 32, FontSize = 16 };
        Canvas.SetLeft(button, x);
        Canvas.SetTop(button, y);
        parent.Children.Add(button);
        return button;
    }

    static Task Flush(Window window) =>
        window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle).Task;

    static void Pointer(UIElement element, RoutedEvent routedEvent)
    {
        // Route a local mouse transition without moving the machine's cursor or switching desktops.
        element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = routedEvent });
    }

    static bool NativeSuppressed(FrameworkElement element)
    {
        // WPF raises this direct event on the owner immediately before creating the native ToolTip.
        var args = (ToolTipEventArgs)Activator.CreateInstance(typeof(ToolTipEventArgs),
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { true }, null);
        element.RaiseEvent(args);
        return args.Handled;
    }

    static void KeyAt(Window window, Key key)
    {
        window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window),
            Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    static async Task Run(bool snapshot)
    {
        var window = new Window { Title = "Context hint checks", Width = 400, Height = 300, ShowInTaskbar = false };
        window.Resources["Paper"] = Brush("#12181C");
        window.Resources["Surface"] = Brush("#1E2629");
        window.Resources["Ink"] = Brush("#F7F9F5");
        window.Resources["Link"] = Brush("#60F3CA");
        var shell = new Grid { Name = "Shell", Background = (Brush)window.Resources["Paper"] };
        NameScope.SetNameScope(window, new NameScope());
        var workspace = new Canvas();
        var title = AddButton(workspace, "查找", "查找功能、任务和窗口", 264, 8);
        var plain = AddButton(workspace, "普通入口", null, 10, 94);
        var complexTip = new TextBlock { Text = "自定义原生提示" };
        var native = AddButton(workspace, "其他入口", complexTip, 10, 139);
        var input = new TextBox { Width = 175, Height = 30, ToolTip = "输入说明" };
        workspace.Children.Add(input);
        KeyboardNavigation.SetTabIndex(title, 0);
        KeyboardNavigation.SetTabIndex(input, 1);
        KeyboardNavigation.SetTabIndex(plain, 2);
        KeyboardNavigation.SetTabIndex(native, 3);
        Canvas.SetLeft(input, 10);
        Canvas.SetTop(input, 48);
        var dynamicPage = new Canvas();
        shell.Children.Add(workspace);
        shell.Children.Add(dynamicPage);
        var layer = new Canvas { Name = "HintLayer", Background = Brushes.Transparent };
        Panel.SetZIndex(layer, 600);
        shell.Children.Add(layer);
        window.RegisterName("HintLayer", layer);
        window.Content = shell;

        int shortcuts = 0, escapeCount = 0, clicks = 0;
        bool reduceMotion = true;
        Require(!ContextHint.Dismiss(window), "Dismiss before installation must be inert.");
        ContextHint.Install(window, () => !reduceMotion);
        ContextHint.Install(window, () => throw new Exception("An install replaced the existing controller."));
        window.PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) ContextHint.Dismiss(window); };
        window.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape) escapeCount++;
            if (e.Key == Key.F8 || e.Key == Key.F9) shortcuts++;
        };
        plain.Click += (s, e) => clicks++;

        var other = new Window { Width = 240, Height = 140, ShowInTaskbar = false };
        try
        {
            window.Show();
            window.Activate();
            await Flush(window);
            Require(window.IsActive, "Main fixture did not activate on the private desktop.");
            Require(layer.Background == null && layer.InputHitTest(new Point(30, 30)) == null,
                "An empty hint layer must pass hits through.");
            Require(NativeSuppressed(title) && Equals(title.ToolTip, "查找功能、任务和窗口"), "Suppress the native duplicate while keeping ToolTip.");
            Require(!NativeSuppressed(input) && !NativeSuppressed(native) && ReferenceEquals(native.ToolTip, complexTip),
                "A non-Button or non-string tooltip must stay native.");
            Require(new ButtonAutomationPeer(title).GetHelpText() == (string)title.ToolTip,
                "Button UI Automation should retain its tooltip as help text.");

            Require(input.Focus() && input.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)) &&
                Keyboard.FocusedElement == title, "Native focus traversal should enter the title button.");
            Require(Shown(layer) == (string)title.ToolTip && LayerCard(layer).Opacity == 1,
                "Keyboard focus should show an immediate, still hint.");
            await Flush(window);
            var card = LayerCard(layer);
            Require(!card.Focusable && Fit(layer, card) && Canvas.GetTop(card) > 8 + title.ActualHeight,
                "The card must fit and stay adjacent to the title button.");
            Require(layer.InputHitTest(new Point(Canvas.GetLeft(card) + 10, Canvas.GetTop(card) + 10)) != null &&
                layer.InputHitTest(new Point(35, 110)) == null &&
                IsInside(shell.InputHitTest(new Point(35, 110)), plain),
                "Only the card must hit-test, and the lower button remains directly reachable.");
            if (!SystemParameters.HighContrast)
            {
                Require(ReferenceEquals(card.Background, window.Resources["Surface"]) &&
                    ReferenceEquals(((TextBlock)card.Child).Foreground, window.Resources["Ink"]),
                    "The card must inherit app brushes.");
                var swapped = Brush("#263439");
                window.Resources["Surface"] = swapped;
                Require(ReferenceEquals(card.Background, swapped), "An open hint must follow palette resource replacement.");
            }
            if (snapshot) WriteSnapshot(shell);

            KeyAt(window, Key.F8);
            KeyAt(window, Key.F9);
            Require(shortcuts == 2 && Shown(layer) != null, "Safety shortcuts must still reach the host.");
            KeyAt(window, Key.Escape);
            KeyAt(window, Key.Escape);
            await Task.Delay(420);
            Require(escapeCount == 2 && Shown(layer) == null && Keyboard.FocusedElement == title && !ContextHint.Dismiss(window),
                "Both Esc presses must reach the host and a dismissed focus hint must stay closed.");

            input.Focus();
            Pointer(title, Mouse.MouseEnterEvent);
            await Task.Delay(70);
            Require(Shown(layer) == null, "A brief pointer pass must not show a hint.");
            Pointer(title, Mouse.MouseLeaveEvent);
            await Task.Delay(380);
            Require(Shown(layer) == null, "The cancelled dwell must not fire late.");
            Pointer(title, Mouse.MouseEnterEvent);
            Require(ContextHint.Dismiss(window) && !ContextHint.Dismiss(window), "Esc must also cancel a pending dwell.");
            await Task.Delay(400);
            Require(Shown(layer) == null, "The cancelled hover must stay closed on the same source.");
            Pointer(title, Mouse.MouseLeaveEvent);
            Pointer(title, Mouse.MouseEnterEvent);
            await Task.Delay(430);
            Require(Shown(layer) == (string)title.ToolTip && Keyboard.FocusedElement == input, "Hover must show without moving focus.");
            Pointer(title, Mouse.MouseLeaveEvent);
            await Task.Delay(65);
            card = LayerCard(layer);
            Require(card != null, "The gap between source and card needs a reading grace period.");
            Pointer(card, Mouse.MouseEnterEvent);
            await Task.Delay(450);
            Require(card == LayerCard(layer), "Moving into the card must keep it visible for reading.");
            Pointer(card, Mouse.MouseLeaveEvent);
            await Task.Delay(245);
            Require(Shown(layer) == null, "Leaving both source and card should hide the hint.");

            var pageButton = AddButton(dynamicPage, "打开工具", "选择窗口后再查看控件", 275, 208);
            Require(pageButton.Focus(), "A dynamic button can gain focus before its first layout pass.");
            await Flush(window);
            card = LayerCard(layer);
            Require(card != null && Shown(layer) == (string)pageButton.ToolTip && NativeSuppressed(pageButton) &&
                Fit(layer, card) && Canvas.GetTop(card) + card.ActualHeight < 208,
                "A late-added button must suppress the duplicate and flip placement at the bottom edge.");
            pageButton.ToolTip = "窗口名称很长时会换行，说明仍须与对应的按钮保持相邻。";
            await Flush(window);
            Require(Shown(layer) == (string)pageButton.ToolTip && Fit(layer, card),
                "Replacing the source text should update and remeasure the visible hint.");
            pageButton.IsEnabled = false;
            Require(Shown(layer) == null, "Disabling the source must dismiss immediately.");
            pageButton.IsEnabled = true;
            input.Focus();
            pageButton.Focus();
            await Flush(window);
            Require(Shown(layer) != null, "A different focus entry must be allowed after dismissal.");
            dynamicPage.Children.Clear();
            await Flush(window);
            Require(Shown(layer) == null, "Removing the source must dismiss in the same layout update.");

            var longPage = new StackPanel();
            var scrolledButton = AddButton(longPage, "查看窗口", "只查看已允许的画面", 0, 0);
            longPage.Children.Add(new Border { Height = 450 });
            var scroll = new ScrollViewer { Width = 132, Height = 82, Content = longPage };
            Canvas.SetLeft(scroll, 225);
            Canvas.SetTop(scroll, 109);
            dynamicPage.Children.Add(scroll);
            await Flush(window);
            scrolledButton.Focus();
            await Flush(window);
            Require(Shown(layer) == (string)scrolledButton.ToolTip, "Focus inside a visible scroll viewport should show.");
            scroll.ScrollToEnd();
            await Flush(window);
            Require(Shown(layer) == null, "Scrolling the anchor out of view must remove the hint.");
            dynamicPage.Children.Clear();

            title.Focus();
            await Flush(window);
            Require(Shown(layer) != null, "The focus hint must be visible before switching windows.");
            other.Show();
            other.Activate();
            await Flush(other);
            Require(other.IsActive && !window.IsActive && Shown(layer) == null,
                "Switching the active window must dismiss and stop timers.");
            window.Activate();
            // WPF can defer focus restoration on an inactive desktop. Restore the
            // very same logical element before checking whether its hint reopened.
            title.Focus();
            await Flush(window);
            Require(window.IsActive && title.IsKeyboardFocused, "The private desktop must restore the original keyboard focus.");
            Require(Shown(layer) == null, "Window activation alone must not reopen the previous focus hint.");
            Require(input.Focus() && input.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)) &&
                title.IsKeyboardFocused && Shown(layer) == (string)title.ToolTip,
                "A new keyboard traversal after activation must show the button hint again.");
            input.Focus();
            await Flush(window);
            Pointer(title, Mouse.MouseEnterEvent);
            var mouseDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent };
            plain.RaiseEvent(mouseDown);
            Require(!mouseDown.Handled && !ContextHint.Dismiss(window),
                "Pressing another button must cancel the outstanding dwell without consuming the press.");
            Pointer(title, Mouse.MouseLeaveEvent);
            var peer = new ButtonAutomationPeer(plain);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Flush(window);
            Require(clicks == 1 && Keyboard.FocusedElement == input, "Native button activation must execute exactly once.");
        }
        finally
        {
            other.Close();
            window.Close();
        }
    }

    static Brush Brush(string color) => (Brush)new BrushConverter().ConvertFromString(color);
    static Border LayerCard(Canvas layer) => layer.Children.Count == 1 ? layer.Children[0] as Border : null;
    static string Shown(Canvas layer)
    {
        var card = LayerCard(layer);
        return card?.Visibility == Visibility.Visible ? ((TextBlock)card.Child).Text : null;
    }
    static bool Fit(Canvas layer, FrameworkElement card) =>
        Canvas.GetLeft(card) >= 8 && Canvas.GetTop(card) >= 8 &&
        Canvas.GetLeft(card) + card.ActualWidth <= layer.ActualWidth - 8 + .001 &&
        Canvas.GetTop(card) + card.ActualHeight <= layer.ActualHeight - 8 + .001;

    static bool IsInside(IInputElement hit, Button button)
    {
        for (var visual = hit as Visual; visual != null; visual = VisualTreeHelper.GetParent(visual) as Visual)
            if (visual == button) return true;
        return false;
    }

    static void WriteSnapshot(Grid shell)
    {
        var image = new RenderTargetBitmap((int)Math.Ceiling(shell.ActualWidth), (int)Math.Ceiling(shell.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(shell);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "context-hint.png")))
            encoder.Save(stream);
    }
}
