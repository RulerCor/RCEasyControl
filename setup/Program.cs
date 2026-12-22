using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Setup
{
    sealed class Options
    {
        internal ActionKind Action = Installer.FromUninstallImage ? ActionKind.Uninstall : ActionKind.Install;
        internal bool Quiet, ApplyUpdate;
        internal bool? Desktop;
        internal string TestRoot, Fault;

        internal static Options Read(string[] args)
        {
            var options = new Options();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool actionSelected = false;
            for (int index = 0; index < args.Length; index++)
            {
                string option = args[index];
                if (!seen.Add(option))
                    throw Usage();
                switch (option)
                {
                    case "--install":
                    case "--uninstall":
                    case "--rollback":
                        if (actionSelected)
                            throw Usage();
                        actionSelected = true;
                        options.Action = option == "--install" ? ActionKind.Install :
                            option == "--uninstall" ? ActionKind.Uninstall : ActionKind.Rollback;
                        break;
                    case "--apply-update":
                        if (actionSelected) throw Usage();
                        options.ApplyUpdate = true;
                        options.Action = ActionKind.Install;
                        actionSelected = true;
                        break;
                    case "--quiet":
                        options.Quiet = true;
                        break;
                    case "--desktop":
                    case "--no-desktop":
                        if (options.Desktop.HasValue)
                            throw Usage();
                        options.Desktop = option == "--desktop";
                        break;
                    case "--test-root":
                    case "--test-fault":
                        if (++index >= args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
                            throw Usage();
                        if (option == "--test-root")
                            options.TestRoot = args[index];
                        else
                            options.Fault = args[index];
                        break;
                    default:
                        throw Usage();
                }
            }
            if ((options.ApplyUpdate && (Installer.FromUninstallImage || options.Desktop.HasValue || options.Fault != null ||
                    options.Quiet && options.TestRoot == null)) ||
                (options.Desktop.HasValue && options.Action != ActionKind.Install) ||
                (options.Fault != null && (options.TestRoot == null || !options.Quiet ||
                    (options.Fault != "after-files" && options.Fault != "interrupt"))))
                throw Usage();
            return options;
        }

        static SetupProblem Usage()
        {
            return new SetupProblem("RCEasyControl-Setup.exe [--install | --uninstall | --rollback] [--quiet]\n" +
                "    [--desktop | --no-desktop] [--test-root <directory>]", 2);
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // Set the .NET Framework switches before the first System.IO call.
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            try
            {
                Options options = Options.Read(args);
                var locations = new Locations(options.TestRoot);
                if (Installer.FromUninstallImage &&
                    !SafeFiles.Same(Assembly.GetExecutingAssembly().Location, locations.Uninstaller))
                    throw new SetupProblem("请使用安装时登记的卸载命令。隔离卸载需要相同的 --test-root。");
                var setup = new Installer(locations);
                if (options.ApplyUpdate)
                {
                    setup.Upgrade();
                    if (locations.TestRoot == null)
                    {
                        try
                        {
                            using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = locations.App, WorkingDirectory = locations.Root, UseShellExecute = false
                            })) { }
                        }
                        catch
                        {
                            throw new SetupProblem("已更新。请从开始菜单重新打开 RCEasyControl。", 1);
                        }
                    }
                    return 0;
                }
                if (options.Quiet)
                {
                    setup.Run(options.Action, options.Desktop, options.Fault);
                    return 0;
                }
                var application = new Application();
                Window window = View.Load(setup, locations, options);
                return application.Run(window);
            }
            catch (Exception error)
            {
                string message = Friendly(error);
                if (args.Contains("--quiet"))
                    Console.Error.WriteLine(message);
                else
                    MessageBox.Show(message, "RCEasyControl", MessageBoxButton.OK, MessageBoxImage.Warning);
                var problem = error as SetupProblem;
                if (problem != null)
                    return problem.ExitCode;
                return error is PathTooLongException ? 4 : 1;
            }
        }

        internal static string Quote(string argument)
        {
            // All callers supply normalized filesystem paths, with no quotes or trailing separator.
            return "\"" + argument + "\"";
        }

        internal static string Friendly(Exception error)
        {
            if (error is SetupProblem)
                return error.Message;
            if (error is PathTooLongException)
                return "安装所需的文件路径过长。请缩短安装包或目标目录的路径。\n" + error.Message;
            if (error is UnauthorizedAccessException)
                return "无法访问安装所需的文件。请检查当前用户对安装目录的权限。\n" + error.Message;
            return "RCEasyControl 安装操作未完成。\n" + error.Message;
        }
    }

    static class View
    {
        internal static Window Load(Installer installer, Locations locations, Options options)
        {
            Window window;
            using (Stream markup = Assembly.GetExecutingAssembly().GetManifestResourceStream("Setup.xaml"))
                window = (Window)XamlReader.Load(markup);
            window.Title = "RCEasyControl";
            try
            {
                window.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    IconHandle(), Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            }
            catch (System.ComponentModel.Win32Exception) { }

            SetupStatus status = installer.Status();
            var title = (TextBlock)window.FindName("Heading");
            var release = (TextBlock)window.FindName("Release");
            var path = (TextBlock)window.FindName("InstallPath");
            var consequence = (TextBlock)window.FindName("Consequence");
            var feedback = (TextBlock)window.FindName("Feedback");
            var primary = (Button)window.FindName("Primary");
            var close = (Button)window.FindName("CloseButton");
            var rollback = (Button)window.FindName("RollbackButton");
            var uninstall = (Button)window.FindName("UninstallButton");
            var details = (Expander)window.FindName("Details");
            var maintenance = (StackPanel)window.FindName("Maintenance");
            var desktop = (CheckBox)window.FindName("DesktopShortcut");
            var choices = (Border)window.FindName("Choices");
            var actions = (Grid)window.FindName("Actions");
            var reading = (ScrollViewer)window.FindName("ReadingArea");
            var pathLabel = (TextBlock)window.FindName("PathLabel");
            var emblem = (Viewbox)window.FindName("Emblem");
            var column = (StackPanel)window.FindName("ReadingColumn");
            var presentation = new SetupPresentation(window, primary, close, details, column);
            Rect available = SystemParameters.WorkArea;
            window.MaxWidth = Math.Max(280, available.Width - 16);
            window.MaxHeight = Math.Min(window.MaxHeight, Math.Max(220, available.Height - 16));
            path.Text = locations.Root;
            desktop.IsChecked = options.Desktop ?? status.Desktop;
            rollback.Content = "回滚至 " + status.Previous;
            ActionKind action = options.Action;
            Button maintenanceEntry = null;
            bool busy = false, completed = false, failed = false;

            void ShortcutSummary()
            {
                bool narrow = Math.Min(window.Width, window.MaxWidth) < 490;
                details.Tag = action != ActionKind.Install || details.IsExpanded || narrow ? "" :
                    desktop.IsChecked == true ? "开始菜单和桌面" : "仅开始菜单";
                AutomationProperties.SetHelpText(details, (string)details.Tag);
            }

            void FitLayout()
            {
                bool compact = Math.Min(window.Width, window.MaxWidth) < 490 || window.MaxHeight < 480;
                bool shortScreen = window.MaxHeight < 360;
                column.Margin = compact ? new Thickness(18, 14, 18, 0) : new Thickness(36, 32, 36, 0);
                actions.Margin = compact ? new Thickness(18, 14, 18, 16) : new Thickness(36, 24, 36, 30);
                title.FontSize = compact ? 25 : 30;
                title.Margin = new Thickness(0, compact ? 6 : 15, 0, 0);
                emblem.Height = shortScreen ? 44 : compact ? 66 : 96;
                emblem.Visibility = shortScreen && !busy && !completed ? Visibility.Collapsed : Visibility.Visible;
                choices.Margin = new Thickness(0, compact ? 10 : 24, 0, 0);
                consequence.Margin = new Thickness(0, compact ? 9 : 15, 0, 0);
                release.Margin = new Thickness(0, compact ? 4 : 7, 0, 0);
                ShortcutSummary();
            }

            void Refresh()
            {
                string verb = OperationLabel(action, status);
                bool ready = !busy && !completed;
                bool install = action == ActionKind.Install;
                bool canRollback = ready && install && status.Previous != null;
                bool canUninstall = ready && install && status.Current != null;

                title.Text = busy ? "RCEasyControl" : completed ? verb + "完成" :
                    failed ? verb + "未完成" : verb + " RCEasyControl";
                release.Text = VersionLabel(action, status);
                release.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
                consequence.Text = Consequence(action, status);
                consequence.Visibility = ready && consequence.Text.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
                details.Header = install ? "快捷方式与安装位置" : "安装位置";
                FitLayout();
                choices.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
                pathLabel.Visibility = desktop.Visibility = install ? Visibility.Visible : Visibility.Collapsed;
                maintenance.Visibility = canRollback || canUninstall ? Visibility.Visible : Visibility.Collapsed;
                rollback.Visibility = canRollback ? Visibility.Visible : Visibility.Collapsed;
                uninstall.Visibility = canUninstall ? Visibility.Visible : Visibility.Collapsed;

                actions.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
                close.Content = maintenanceEntry == null ? "取消" : "返回";
                close.IsCancel = ready;
                AutomationProperties.SetHelpText(close, ready && !install ?
                    title.Text + "。" + release.Text + "。" + consequence.Text : "");
                close.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
                primary.Content = completed ? "完成" : failed ? "重试" : verb;
                primary.IsDefault = !busy && (install || completed);
                primary.IsCancel = completed;
                Grid.SetColumn(primary, completed ? 0 : 2);
                Grid.SetColumnSpan(primary, completed ? 3 : 1);
                presentation.ShowOperation(verb, busy, completed, failed);
                reading.ScrollToTop();
            }

            void Report(string message, string brush)
            {
                feedback.Text = message;
                AutomationProperties.SetName(feedback, completed || failed ? title.Text + "。" + message : message);
                feedback.TextAlignment = failed && (message.Contains("\n") || message.Length > 26) ?
                    TextAlignment.Left : TextAlignment.Center;
                feedback.SetResourceReference(TextBlock.ForegroundProperty, brush);
                feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (message.Length != 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                    UIElementAutomationPeer.CreatePeerForElement(feedback)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }

            void SelectMaintenance(ActionKind selected, Button entry)
            {
                if (busy || completed || action != ActionKind.Install || !entry.IsVisible)
                    return;
                action = selected;
                maintenanceEntry = entry;
                failed = false;
                Report("", "Ink");
                Refresh();
                close.Focus();
            }

            Refresh();
            window.SizeChanged += (sender, args) => FitLayout();
            details.Expanded += (sender, args) => ShortcutSummary();
            details.Collapsed += (sender, args) => ShortcutSummary();
            desktop.Checked += (sender, args) => ShortcutSummary();
            desktop.Unchecked += (sender, args) => ShortcutSummary();
            window.PreviewKeyDown += (sender, args) =>
            {
                if (reading.ScrollableHeight <= 0 || Keyboard.Modifiers != ModifierKeys.None)
                    return;
                switch (args.Key)
                {
                    case Key.PageDown: reading.PageDown(); break;
                    case Key.PageUp: reading.PageUp(); break;
                    case Key.Home: reading.ScrollToHome(); break;
                    case Key.End: reading.ScrollToEnd(); break;
                    default: return;
                }
                args.Handled = true;
            };
            window.Loaded += (sender, args) =>
            {
                if (action == ActionKind.Install)
                    primary.Focus();
                else
                    close.Focus();
            };
            rollback.Click += (sender, args) => SelectMaintenance(ActionKind.Rollback, rollback);
            uninstall.Click += (sender, args) => SelectMaintenance(ActionKind.Uninstall, uninstall);
            close.Click += (sender, args) =>
            {
                if (busy)
                    return;
                if (maintenanceEntry == null)
                {
                    window.Close();
                    return;
                }
                Button entry = maintenanceEntry;
                maintenanceEntry = null;
                action = options.Action;
                failed = false;
                Report("", "Ink");
                Refresh();
                entry.Focus();
            };
            window.Closing += (sender, args) => { if (busy) args.Cancel = true; };
            primary.Click += async (sender, args) =>
            {
                if (busy)
                    return;
                if (completed)
                {
                    window.Close();
                    return;
                }

                ActionKind operation = action;
                bool? createDesktop = operation == ActionKind.Install ? desktop.IsChecked : null;
                // Keep the window frame stable while its contents change.
                double anchor = presentation.ColumnTop;
                double height = window.ActualHeight;
                window.SizeToContent = SizeToContent.Manual;
                window.Height = height;
                busy = true;
                failed = false;
                Refresh();
                Report("正在" + OperationLabel(operation, status) + "，完成后即可关闭窗口。", "Ink");
                presentation.SettleColumn(anchor);

                string message;
                try
                {
                    message = await Task.Run(() =>
                    {
                        installer.Run(operation, createDesktop, null);
                        if (operation == ActionKind.Uninstall)
                            return "用户设置、已保存的任务和已安装的增强语音包已保留。";
                        if (operation == ActionKind.Rollback)
                        {
                            // The transaction resolves the available snapshot under its lock.
                            // Read the resulting version for display without turning a read error into an operation failure.
                            try
                            {
                                string current = installer.Status().Current;
                                if (current != null)
                                    return "已恢复到 " + current + "。";
                            }
                            catch (Exception) { }
                            return "已恢复保留的程序文件。";
                        }
                        return "可以从开始菜单打开 RCEasyControl " + Installer.Version + "。";
                    });
                    completed = true;
                }
                catch (Exception error)
                {
                    failed = true;
                    message = Program.Friendly(error);
                }
                anchor = presentation.ColumnTop;
                busy = false;
                if (failed)
                    window.SizeToContent = SizeToContent.Height;
                Refresh();
                Report(message, completed ? "Success" : "Warning");
                if (completed)
                    presentation.SettleColumn(anchor);
                if (completed || operation == ActionKind.Install)
                    primary.Focus();
                else
                    close.Focus();
                if (failed)
                {
                    // Keep the first line of a long error in view, even on a short screen.
                    window.UpdateLayout();
                    double top = feedback.TranslatePoint(new Point(), reading).Y + reading.VerticalOffset;
                    if (top + feedback.ActualHeight > reading.ViewportHeight)
                        reading.ScrollToVerticalOffset(Math.Max(0, top - 8));
                }
            };
            return window;
        }

        static string OperationLabel(ActionKind action, SetupStatus status)
        {
            if (action == ActionKind.Uninstall)
                return "卸载";
            if (action == ActionKind.Rollback)
                return "回滚";
            return status.Current == null ? "安装" : status.Current == Installer.Version ? "修复" : "更新";
        }

        static string VersionLabel(ActionKind action, SetupStatus status)
        {
            if (action == ActionKind.Uninstall)
                return status.Current == null ? "当前用户尚未安装" : "版本 " + status.Current + "  ·  仅当前用户";
            if (action == ActionKind.Rollback)
                return status.Previous == null ? "未找到可回滚的版本" :
                    (status.Current == null ? "恢复版本 " : status.Current + "  →  ") + status.Previous + "  ·  仅当前用户";
            if (status.Current == null || status.Current == Installer.Version)
                return "版本 " + Installer.Version + "  ·  仅当前用户";
            if (new Version(status.Current) > new Version(Installer.Version))
                return "已安装 " + status.Current + "  ·  安装包 " + Installer.Version;
            return status.Current + "  →  " + Installer.Version + "  ·  仅当前用户";
        }

        static string Consequence(ActionKind action, SetupStatus status)
        {
            const string retained = "用户设置、已保存的任务和已安装的增强语音包会保留。";
            if (action == ActionKind.Uninstall)
                return status.Current == null ? retained :
                    "请先退出应用。卸载会移除程序、快捷方式和回滚副本。\n" + retained;
            if (action == ActionKind.Rollback)
            {
                if (status.Previous == null)
                    return "回滚时会再次检查可用的副本。";
                return status.Current == null ? "将从回滚副本恢复程序文件。\n" + retained :
                    "请先退出应用。回滚会替换程序文件，保留当前版本。\n" + retained;
            }
            if (status.Current == null)
                return "";
            if (new Version(status.Current) > new Version(Installer.Version))
                return status.Previous == null ? "已安装较新版本。请使用同版本或更新的安装包。" :
                    "已安装较新版本。可回滚到保留的版本。";
            if (status.Current == Installer.Version)
                return "修复会重装程序文件，请先退出应用。";
            return status.Previous == null ? "请先退出应用。更新后可回滚到当前版本。" :
                "请先退出应用。更新会用当前版本替换现有回滚副本。";
        }

        static IntPtr IconHandle()
        {
            // The first executable icon group contains the pane artwork at multiple resolutions.
            IntPtr icon = LoadImage(GetModuleHandle(null), new IntPtr(32512), 1, 32, 32, 0x8000);
            if (icon == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception();
            return icon;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string module);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr LoadImage(IntPtr instance, IntPtr name, uint type, int width, int height, uint flags);
    }

    // Visual feedback observes the window and the operation. It never dispatches installer commands.
    sealed class SetupPresentation
    {
        readonly Window window;
        readonly Button primary, close;
        readonly Expander details;
        readonly StackPanel column;
        readonly TranslateTransform placement = new TranslateTransform();
        readonly System.Windows.Shapes.Ellipse disk;
        readonly System.Windows.Shapes.Path symbol;
        readonly ProgressBar progress;
        readonly ScaleTransform badge = new ScaleTransform();
        readonly RotateTransform spin = new RotateTransform();
        readonly RotateTransform disclosure = new RotateTransform();
        readonly ScaleTransform mainPress = new ScaleTransform();
        readonly ScaleTransform cancelPress = new ScaleTransform();
        readonly DependencyPropertyDescriptor pressed =
            DependencyPropertyDescriptor.FromProperty(ButtonBase.IsPressedProperty, typeof(Button));

        HwndSource source;
        DispatcherOperation pendingAppearance;
        bool animate, busy;
        bool? darkTitleBar;

        internal SetupPresentation(Window window, Button primary, Button close, Expander details, StackPanel column)
        {
            this.window = window;
            this.primary = primary;
            this.close = close;
            this.details = details;
            this.column = column;
            column.RenderTransform = placement;
            disk = (System.Windows.Shapes.Ellipse)window.FindName("Disk");
            symbol = (System.Windows.Shapes.Path)window.FindName("Symbol");
            progress = (ProgressBar)window.FindName("Progress");
            ((Grid)window.FindName("Medallion")).RenderTransform = badge;
            progress.RenderTransform = spin;

            window.SourceInitialized += (sender, args) =>
            {
                source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
                source.AddHook(WindowMessage);
                ApplyAppearance();
            };
            window.Loaded += (sender, args) =>
            {
                ((FrameworkElement)details.Template.FindName("Disclosure", details)).RenderTransform = disclosure;
                ((Border)primary.Template.FindName("Frame", primary)).RenderTransform = mainPress;
                ((Border)close.Template.FindName("Frame", close)).RenderTransform = cancelPress;
                pressed.AddValueChanged(primary, OnPressureChanged);
                pressed.AddValueChanged(close, OnPressureChanged);
                UpdateDisclosure();
            };
            details.Expanded += (sender, args) => UpdateDisclosure();
            details.Collapsed += (sender, args) => UpdateDisclosure();
            window.StateChanged += (sender, args) => UpdateSpin();
            window.IsVisibleChanged += (sender, args) => UpdateSpin();
            window.Closed += (sender, args) =>
            {
                pendingAppearance?.Abort();
                source?.RemoveHook(WindowMessage);
                pressed.RemoveValueChanged(primary, OnPressureChanged);
                pressed.RemoveValueChanged(close, OnPressureChanged);
                StopMotion();
            };
        }

        IntPtr WindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int SettingChange = 0x001A, ThemeChanged = 0x031A, ColorChange = 0x0015;
            if ((message == SettingChange || message == ThemeChanged || message == ColorChange) && pendingAppearance == null)
            {
                // Let WPF refresh its system metrics before reading the new settings.
                pendingAppearance = window.Dispatcher.InvokeAsync(() =>
                {
                    pendingAppearance = null;
                    ApplyAppearance();
                }, DispatcherPriority.Background);
            }
            return IntPtr.Zero;
        }

        static bool UsesDarkTheme()
        {
            try
            {
                const string settings = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
                return Equals(Microsoft.Win32.Registry.GetValue(settings, "AppsUseLightTheme", 1), 0);
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            catch (IOException) { return false; }
        }

        static ResourceDictionary ContrastPalette()
        {
            var colors = new ResourceDictionary();
            foreach (string key in new[] { "Paper", "Surface", "Muted", "Tint" })
                colors[key] = SystemColors.WindowBrush;
            foreach (string key in new[] { "Ink", "Secondary", "Line", "Blue", "Success", "Warning", "Outline" })
                colors[key] = SystemColors.WindowTextBrush;
            foreach (string key in new[] { "Signal", "SignalHover", "SignalPressed" })
                colors[key] = SystemColors.HighlightBrush;
            colors["OnSignal"] = SystemColors.HighlightTextBrush;
            colors["PressCue"] = Visibility.Visible;
            return colors;
        }

        void ApplyAppearance()
        {
            bool contrast = SystemParameters.HighContrast;
            bool dark = !contrast && UsesDarkTheme();
            var palettes = window.Resources.MergedDictionaries;
            if (palettes.Count > 1)
                palettes.RemoveAt(1);
            if (contrast)
                palettes.Add(ContrastPalette());
            else if (dark)
                palettes.Add((ResourceDictionary)window.Resources["Dark"]);

            if (darkTitleBar != dark)
            {
                const int UseImmersiveDarkMode = 20;
                int darkCaption = dark ? 1 : 0;
                DwmSetWindowAttribute(source.Handle, UseImmersiveDarkMode, ref darkCaption, sizeof(int));
                darkTitleBar = dark;
            }
            animate = SystemParameters.ClientAreaAnimation && !contrast;
            if (!animate)
                StopMotion();
            UpdateSpin();
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int length);

        internal void ShowOperation(string verb, bool working, bool completed, bool failed)
        {
            busy = working;
            placement.BeginAnimation(TranslateTransform.YProperty, null);
            disk.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, completed ? "Success" : failed ? "Warning" : "Signal");
            symbol.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, completed || failed ? "Surface" : "OnSignal");
            symbol.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (busy)
                AutomationProperties.SetName(progress, "正在" + verb);
            else
                symbol.Data = Geometry.Parse(completed ? "M3,13 L10,20 23,6" : failed ? "M13,4 V15 M13,21 V21.2" : Mark(verb));
            symbol.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, null);
            symbol.StrokeDashArray = completed ? new DoubleCollection { 13, 13 } : null;
            UpdateSpin();
            if (animate && window.IsVisible && window.WindowState != WindowState.Minimized)
            {
                double start = completed ? 0.76 : 0.88;
                badge.ScaleX = badge.ScaleY = start;
                Scale(badge, 1, completed ? 210 : 150);
                if (completed)
                {
                    var draw = new DoubleAnimation(13, 0, TimeSpan.FromMilliseconds(190))
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop
                    };
                    symbol.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, draw);
                }
            }
        }

        internal double ColumnTop => column.TranslatePoint(new Point(), window).Y;

        internal void SettleColumn(double previousTop)
        {
            // Only move the read-only operation and result. All buttons keep their hit areas.
            if (!animate || !window.IsVisible || window.WindowState == WindowState.Minimized || previousTop < 0)
                return;
            column.UpdateLayout();
            placement.Y = Math.Max(-120, Math.Min(120, previousTop - ColumnTop));
            Move(placement, TranslateTransform.YProperty, 0, 205);
        }

        static string Mark(string verb)
        {
            switch (verb)
            {
                case "回滚": return "M3,4 V12 H11 M3,12 A10,10 0 1 1 6,20";
                case "卸载": return "M3,7 H23 M10,3 H16 M6,8 L7.5,22 H18.5 L20,8 M11,12 V18 M15,12 V18";
                case "修复": return "M21,10 L14,11 15,4 C9,4 7,8 8.5,13 L3,18.5 Q1,21 4,23 Q6,24 8,22 L13,17 C18,18.5 22,15 21,10 Z";
                case "更新": return "M13,22 V4 M5,12 L13,4 21,12";
                default: return "M13,3 V17 M6,10 L13,17 20,10 M4,22 H22";
            }
        }

        void UpdateSpin()
        {
            spin.BeginAnimation(RotateTransform.AngleProperty, null);
            if (busy && animate && window.IsVisible && window.WindowState != WindowState.Minimized)
            {
                var rotation = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                spin.BeginAnimation(RotateTransform.AngleProperty, rotation);
            }
        }

        void UpdateDisclosure()
        {
            Move(disclosure, RotateTransform.AngleProperty, details.IsExpanded ? 90 : 0, 145);
        }

        void OnPressureChanged(object sender, EventArgs args)
        {
            if (!animate)
                return;
            var button = (Button)sender;
            Scale(button == primary ? mainPress : cancelPress, button.IsPressed ? 0.975 : 1, button.IsPressed ? 85 : 125);
        }

        void Scale(ScaleTransform transform, double target, int milliseconds)
        {
            Move(transform, ScaleTransform.ScaleXProperty, target, milliseconds);
            Move(transform, ScaleTransform.ScaleYProperty, target, milliseconds);
        }

        void Move(Animatable target, DependencyProperty property, double value, int milliseconds)
        {
            double current = (double)target.GetValue(property);
            target.BeginAnimation(property, null);
            target.SetValue(property, value);
            if (!animate || current == value || !window.IsVisible)
                return;
            var motion = new DoubleAnimation(current, value, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            target.BeginAnimation(property, motion);
        }

        void StopMotion()
        {
            animate = false;
            placement.BeginAnimation(TranslateTransform.YProperty, null);
            symbol.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, null);
            spin.BeginAnimation(RotateTransform.AngleProperty, null);
            Scale(badge, 1, 0);
            Scale(mainPress, 1, 0);
            Scale(cancelPress, 1, 0);
            UpdateDisclosure();
        }
    }
}
