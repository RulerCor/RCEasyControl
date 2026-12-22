using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

// Run with PrivateRun.exe GlassBackdropChecks.exe [--require-dwm]. No screen capture or input injection.
static class GlassBackdropChecks
{
    const int SettingChange = 0x001A, NcHitTest = 0x0084, DwmCompositionChanged = 0x031E;
    const int DarkMode = 20, BackdropType = 38, None = 1, Transient = 3;

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            var desktop = new StringBuilder(128);
            Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop, desktop.Capacity * 2, out _) &&
                desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
                "Run on a separate PrivateRun desktop.");
            Check(args.Length == 0 || (args.Length == 1 && args[0] == "--require-dwm"), "Unexpected arguments.");
            Console.WriteLine("Windows build {0}, independent PrivateRun desktop.", Environment.OSVersion.Version.Build);
            Fallback();
            LayeredWindow();
            bool native = Acrylic();
            Check(native || args.Length == 0, "Native Acrylic was required but is unavailable in PrivateRun.");
            if (native)
            {
                CompanionFloat();
                LessonFloat();
            }
            Console.WriteLine(native ? "PASS GlassBackdropChecks (native Acrylic verified)" :
                "PASS GlassBackdropChecks (fallback verified, native Acrylic skipped)");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Fallback()
    {
        var window = MakeWindow();
        var notifications = new List<bool>();
        int attempts = 0;
        using (var glass = new GlassBackdrop(window, value =>
        {
            Check(window.Dispatcher.CheckAccess(), "Callback must run on the Window dispatcher.");
            notifications.Add(value);
        }, () => false, (h, attr, value) => { attempts++; return false; }))
        {
            glass.Refresh(true, false);
            Check(notifications.Count == 0 && new WindowInteropHelper(window).Handle == IntPtr.Zero,
                "Refresh before SourceInitialized must leave the HWND uncreated.");
            try
            {
                window.Show();
                RefreshThroughMessage(window, SettingChange);
                Check(notifications.SequenceEqual(new[] { false }) && attempts == 0,
                    "Ineligible windows should report solid once without setting DWM attributes.");
                var first = window.Resources["Paper"];
                Check(ReferenceEquals(window.Background, first), "Initial Window background must use Paper.");
                window.Resources["Paper"] = Brushes.Bisque;
                Check(ReferenceEquals(window.Background, Brushes.Bisque), "Changing Paper must update fallback.");
                CheckCaption(window);
            }
            finally { window.Close(); }
            glass.Refresh(false, false);
            Check(notifications.Count == 1, "Closed window should stop reporting.");
        }
        Console.WriteLine("PASS initial fallback, UI-thread callback, live Paper resource, chrome hit testing");
    }

    static void LayeredWindow()
    {
        var window = MakeWindow();
        window.AllowsTransparency = true;
        bool? reported = null;
        using (var glass = new GlassBackdrop(window, enabled => reported = enabled,
            () => throw new InvalidOperationException("Layered windows must stop before policy evaluation.")))
        {
            try
            {
                new WindowInteropHelper(window).EnsureHandle();
                Check(reported == false && ReferenceEquals(window.Background, window.Resources["Paper"]),
                    "A layered HWND must keep the solid WPF background.");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS layered WPF window rejection");
    }

    static bool Acrylic()
    {
        var window = MakeWindow();
        var shell = (Grid)window.Content;
        var chrome = WindowChrome.GetWindowChrome(window);
        var notifications = new List<bool>();
        bool allow = true, windowReady = false, rejectBackdrop = false;
        int lastBackdropResult = int.MinValue;
        using (var glass = new GlassBackdrop(window, enabled =>
        {
            Check(window.Dispatcher.CheckAccess(), "Wrong callback thread.");
            notifications.Add(enabled);
            shell.Background = enabled ? new SolidColorBrush(Color.FromArgb(112, 183, 216, 249)) : Brushes.Transparent;
        }, () => allow, (handle, attribute, value) =>
        {
            if (rejectBackdrop && attribute == BackdropType && value == Transient) return false;
            int hr = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
            if (attribute == BackdropType && value == Transient) lastBackdropResult = hr;
            return hr >= 0;
        }, windowAllowsGlass: () => windowReady))
        {
            try
            {
                glass.Refresh(true, true);
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                var target = HwndSource.FromHwnd(handle).CompositionTarget;
                Check(notifications.SequenceEqual(new[] { false }), "High contrast must veto initialization.");
                glass.Refresh(true, false);
                Check(notifications.SequenceEqual(new[] { false }) && lastBackdropResult == int.MinValue,
                    "A float that cannot establish its own frame or protection must stay solid.");
                windowReady = true;
                glass.Refresh(true, false);
                if (notifications.Last() != true)
                {
                    int query = DwmIsCompositionEnabled(out bool composing);
                    Console.WriteLine("SKIP native Acrylic. Build {0}, DWM query 0x{1:X8}, composing {2}, last transient set {3}.",
                        Environment.OSVersion.Version.Build, query, composing,
                        lastBackdropResult == int.MinValue ? "unattempted" : $"0x{lastBackdropResult:X8}");
                    Check(ReferenceEquals(window.Background, window.Resources["Paper"]) &&
                        chrome.GlassFrameThickness == new Thickness(0), "DWM failure must leave the opaque configuration.");
                    return false;
                }

                CheckGlass(window, target, chrome, handle, true);
                CheckCaption(window);
                window.Left += 36;
                window.Top += 24;
                window.Width += 48;
                Drain();
                CheckCaption(window);
                CheckGlass(window, target, chrome, handle, true);
                window.WindowState = WindowState.Maximized;
                Drain();
                CheckGlass(window, target, chrome, handle, true);
                window.WindowState = WindowState.Minimized;
                Drain();
                window.WindowState = WindowState.Normal;
                Drain();
                CheckCaption(window);
                CheckGlass(window, target, chrome, handle, true);

                window.Resources["Paper"] = Brushes.MidnightBlue;
                glass.Refresh(false, false);
                CheckGlass(window, target, chrome, handle, false);
                Check(notifications.SequenceEqual(new[] { false, true }), "Retinting should keep the same callback state.");

                allow = false;
                RefreshThroughMessage(window, SettingChange);
                CheckSolid(window, target, chrome, handle, notifications);
                window.Resources["Paper"] = Brushes.AliceBlue;
                Check(ReferenceEquals(window.Background, Brushes.AliceBlue), "Fallback reattaches dynamic Paper.");
                CheckCaption(window);
                allow = true;
                RefreshThroughMessage(window, SettingChange);
                CheckGlass(window, target, chrome, handle, false);

                glass.Refresh(true, true);
                CheckSolid(window, target, chrome, handle, notifications);
                rejectBackdrop = true;
                glass.Refresh(true, false);
                CheckSolid(window, target, chrome, handle, notifications);
                Check(ReadDwm(handle, DarkMode) == 0, "Partial failure must roll back immersive dark mode.");
                rejectBackdrop = false;
                RefreshThroughMessage(window, DwmCompositionChanged);
                CheckGlass(window, target, chrome, handle, true);
                rejectBackdrop = true;
                glass.Refresh(false, false);
                CheckSolid(window, target, chrome, handle, notifications);
                rejectBackdrop = false;
                glass.Refresh(true, false);
                CheckGlass(window, target, chrome, handle, true);

                SendMessage(handle, SettingChange, IntPtr.Zero, IntPtr.Zero);
                glass.Dispose();
                Drain();
                CheckSolid(window, target, chrome, handle, notifications);
                Check(notifications.SequenceEqual(new[] { false, true, false, true, false, true, false, true, false }),
                    "State transitions must report exactly once and stop after disposal.");
                Check(ReferenceEquals(WindowChrome.GetWindowChrome(window), chrome) && ReferenceEquals(window.Content, shell),
                    "WindowChrome and content identity must survive toggles.");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS DWM backdrop/dark readback, transparent HWND and WPF, move/resize/maximize/minimize/restore");
        Console.WriteLine("PASS policy messages, contrast, initial and active native failure, recovery and disposal");
        return true;
    }

    static void CompanionFloat()
    {
        // Match BuildCompanion's topmost, non-resizable, height-to-content shape. The migration
        // uses a normal HWND and the same Paper resource instead of WPF per-pixel layering.
        var body = new DockPanel();
        var bar = new TextBlock { Text = "协作", Height = 35, Background = Brushes.Transparent };
        var editor = new TextBox { Text = "PrivateRun", Height = 44 };
        DockPanel.SetDock(bar, Dock.Top);
        body.Children.Add(bar);
        body.Children.Add(editor);
        var shell = new Border { CornerRadius = new CornerRadius(25), BorderThickness = new Thickness(1.5), Child = body };
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
            ShowInTaskbar = false, ShowActivated = false, Width = 472, SizeToContent = SizeToContent.Height,
            Left = 120, Top = 80, Content = shell
        };
        window.Resources["Paper"] = Brushes.AliceBlue;
        window.SetResourceReference(Window.BackgroundProperty, "Paper");
        shell.SetResourceReference(Border.BackgroundProperty, "Paper");
        var notifications = new List<bool>();
        using (var glass = new GlassBackdrop(window, enabled =>
        {
            notifications.Add(enabled);
            if (enabled) shell.Background = new SolidColorBrush(Color.FromArgb(112, 183, 216, 249));
            else shell.SetResourceReference(Border.BackgroundProperty, "Paper");
        }, () => true))
        {
            try
            {
                glass.Refresh(true, false);
                window.Show();
                Drain();
                var handle = new WindowInteropHelper(window).Handle;
                var target = HwndSource.FromHwnd(handle).CompositionTarget;
                Check(WindowChrome.GetWindowChrome(window) == null, "Plain float must keep its existing client chrome.");
                CheckGlass(window, target, null, handle, true);
                Check(HitTest(handle, bar.PointToScreen(new Point(12, 12))) == 1 &&
                    HitTest(handle, editor.PointToScreen(new Point(24, 12))) == 1,
                    "Plain float must preserve the client input paths used by DragMove and the editor.");
                double before = window.ActualHeight;
                editor.Height += 44;
                window.Left += 30;
                window.Top += 24;
                Drain();
                Check(window.ActualHeight > before, "Height-to-content must update after growing the input.");
                window.Hide();
                window.Show();
                Drain();
                Check(new WindowInteropHelper(window).Handle == handle && window.IsVisible && window.Topmost,
                    "Hide/show must preserve the floating HWND and topmost state.");
                CheckGlass(window, target, null, handle, true);
                glass.Refresh(false, true);
                CheckSolid(window, target, null, handle, notifications);
                Check(ReferenceEquals(shell.Background, window.Resources["Paper"]), "Caller can restore its shell resource.");
                glass.Refresh(false, false);
                CheckGlass(window, target, null, handle, false);
            }
            finally { window.Close(); }
        }
        Check(notifications.SequenceEqual(new[] { true, false, true }), "Float close must detach without redundant callbacks.");
        Console.WriteLine("PASS Companion-shaped plain float: topmost, client hit testing, height-to-content, hide/show, fallback");
    }

    static void LessonFloat()
    {
        Window window;
        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Lesson.xaml"))
            window = (Window)XamlReader.Load(xaml);
        var owner = new Window { Width = 120, Height = 100, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            Check(window.WindowStyle != WindowStyle.None && !window.AllowsTransparency,
                "The shipped Lesson template should currently have standard native chrome.");
            // Exercise the migration on the real XAML in memory without constructing its presenter.
            window.WindowStyle = WindowStyle.None;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            owner.Show();
            window.Owner = owner;
            window.Resources["Paper"] = window.Resources["LessonPaper"] = Brushes.AliceBlue;
            window.SetResourceReference(Window.BackgroundProperty, "Paper");
            var chrome = new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), UseAeroCaptionButtons = false };
            chrome.GlassFrameThickness = new Thickness(0);
            WindowChrome.SetWindowChrome(window, chrome);
            var root = (Grid)window.Content;
            var picture = (Image)window.FindName("Shot");
            var notifications = new List<bool>();
            using (var glass = new GlassBackdrop(window, enabled =>
            {
                notifications.Add(enabled);
                if (enabled) root.Background = new SolidColorBrush(Color.FromArgb(120, 183, 216, 249));
                else root.SetResourceReference(Panel.BackgroundProperty, "LessonPaper");
            }, () => true))
            {
                glass.Refresh(false, false);
                var handle = new WindowInteropHelper(window).EnsureHandle();
                Check(SetWindowDisplayAffinity(handle, 0x11), "Lesson's own HWND should accept display-affinity protection.");
                ExceptionDispatchInfo failure = null;
                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    try
                    {
                        Check(window.IsVisible, "Lesson must be visible before checking the modal HWND.");
                        var target = HwndSource.FromHwnd(handle).CompositionTarget;
                        CheckGlass(window, target, chrome, handle, false);
                        Check(GetWindowDisplayAffinity(handle, out uint affinity) && affinity == 0x11,
                            "The protected Lesson HWND must retain its display-affinity setting with Acrylic active.");
                        glass.Refresh(true, true);
                        CheckSolid(window, target, chrome, handle, notifications);
                        Check(ReferenceEquals(root.Background, window.Resources["LessonPaper"]) &&
                            GetWindowDisplayAffinity(handle, out affinity) && affinity == 0x11,
                            "Fallback must restore the Lesson root and preserve display affinity.");
                        Check(picture.Source == null, "The Lesson fixture must never obtain a preview frame.");
                    }
                    catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
                    finally { window.Close(); }
                }));
                window.ShowDialog();
                failure?.Throw();
            }
        }
        finally { window.Close(); owner.Close(); }
        Console.WriteLine("PASS real Lesson.xaml as a borderless modal fixture: DWM readback, fallback, display affinity 0x11 retained");
    }

    static Window MakeWindow() => (Window)XamlReader.Parse(@"
<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
        xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
        Width='420' Height='280' Left='80' Top='80' WindowStyle='None' ResizeMode='CanResize'
        ShowActivated='False' ShowInTaskbar='False' Background='{DynamicResource Paper}'>
    <Window.Resources><SolidColorBrush x:Key='Paper' Color='White'/></Window.Resources>
    <WindowChrome.WindowChrome>
        <WindowChrome GlassFrameThickness='0' CaptionHeight='54' CornerRadius='0'
                      ResizeBorderThickness='6' UseAeroCaptionButtons='False'/>
    </WindowChrome.WindowChrome>
    <Grid Background='Transparent'>
        <Button Content='Chrome control' Width='100' Height='24' Margin='0,16,12,0'
                HorizontalAlignment='Right' VerticalAlignment='Top' WindowChrome.IsHitTestVisibleInChrome='True'/>
    </Grid>
</Window>");

    static void CheckGlass(Window window, HwndTarget target, WindowChrome chrome, IntPtr hwnd, bool dark)
    {
        Check(ReadDwm(hwnd, BackdropType) == Transient && ReadDwm(hwnd, DarkMode) == (dark ? 1 : 0),
            "DWM must report transient Acrylic and the requested immersive theme flag.");
        Check(target.BackgroundColor.A == 0 && window.Background is SolidColorBrush brush && brush.Color.A == 0 &&
            (chrome == null || chrome.GlassFrameThickness == new Thickness(-1)) && !window.AllowsTransparency &&
            (GetWindowLong(hwnd, -20) & 0x80000) == 0,
            "Per-pixel layering stays off and the DWM backdrop remains exposed by WPF.");
    }

    static void CheckSolid(Window window, HwndTarget target, WindowChrome chrome, IntPtr hwnd, List<bool> notifications)
    {
        Check(notifications.Last() == false && ReferenceEquals(window.Background, window.Resources["Paper"]) &&
            target.BackgroundColor.A == 255 && (chrome == null || chrome.GlassFrameThickness == new Thickness(0)) &&
            ReadDwm(hwnd, BackdropType) == None, "Solid fallback should restore both native and WPF state.");
    }

    static int ReadDwm(IntPtr hwnd, int attribute)
    {
        int hr = DwmGetWindowAttribute(hwnd, attribute, out int value, sizeof(int));
        Check(hr >= 0, $"DwmGetWindowAttribute({attribute}) returned 0x{hr:X8}.");
        return value;
    }

    static void CheckCaption(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var chrome = WindowChrome.GetWindowChrome(window);
        Check(chrome.CaptionHeight == 54 && chrome.ResizeBorderThickness == new Thickness(6) &&
            !chrome.UseAeroCaptionButtons, "Custom caption metrics must be preserved.");
        var shell = (Grid)window.Content;
        var button = (Button)shell.Children[0];
        Check(HitTest(handle, shell.PointToScreen(new Point(44, 29))) == 2, "Caption must return HTCAPTION.");
        Check(HitTest(handle, shell.PointToScreen(new Point(1, 90))) == 10, "Resize edge must return HTLEFT.");
        Check(HitTest(handle, button.PointToScreen(new Point(36, 10))) == 1, "Caption control must return HTCLIENT.");
    }

    static int HitTest(IntPtr hwnd, Point p)
    {
        int packed = ((int)p.X & 0xffff) | (((int)p.Y & 0xffff) << 16);
        return SendMessage(hwnd, NcHitTest, IntPtr.Zero, new IntPtr(packed)).ToInt32();
    }

    static void RefreshThroughMessage(Window window, int message)
    {
        SendMessage(new WindowInteropHelper(window).Handle, message, IntPtr.Zero, IntPtr.Zero);
        Drain();
    }

    static void Drain() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));

    static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder data, int length, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint mask);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint mask);
    [DllImport("dwmapi.dll")] static extern int DwmIsCompositionEnabled(out bool enabled);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
