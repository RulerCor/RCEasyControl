using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using PathShape = System.Windows.Shapes.Path;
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
            UiText.Select(!args.Contains("--quiet") && System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh"
                ? UiText.Chinese : UiText.English);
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
            if (error is SetupProblem problem)
                return problem.DisplayMessage;
            if (error is PathTooLongException)
                return UiText.Text("安装所需的文件路径过长。请缩短安装包或目标目录的路径。") + "\n" + error.Message;
            if (error is UnauthorizedAccessException)
                return UiText.Text("无法访问安装所需的文件。请检查当前用户对安装目录的权限。") + "\n" + error.Message;
            return UiText.Text("RCEasyControl 安装操作未完成。") + "\n" + error.Message;
        }
    }

    static class View
    {
        internal static Window Load(Installer installer, Locations locations, Options options)
        {
            Window window;
            using (Stream markup = Assembly.GetExecutingAssembly().GetManifestResourceStream("Setup.xaml"))
                window = (Window)XamlReader.Load(markup);
            ApplyLanguage(window);
            new SetupView(window, installer, locations, options);
            return window;
        }

        internal static void ApplyLanguage(Window window)
        {
            foreach (var pair in UiText.Resources()) window.Resources[pair.Key] = pair.Value;
            window.Language = XmlLanguage.GetLanguage(UiText.Language);
        }
    }

    sealed class SetupView
    {
        enum Phase { Review, Running, Complete, Failed }

        readonly Window window;
        readonly Installer installer;
        readonly Options options;
        readonly FrameworkElement sheet;
        readonly StackPanel headline, brand, column, choices;
        readonly Border receipt, footer, maintenance;
        readonly ScrollViewer reading;
        readonly TextBlock heading, release, consequence, feedback;
        readonly PathShape mark;
        readonly CheckBox desktop;
        readonly Expander details;
        readonly Button primary, close, rollback, uninstall, language;

        ActionKind action;
        SetupStatus status;
        Phase phase;
        Button returnTo;
        bool detailsBeforeReview;
        string report = "", targetAfterRun, operationVerb;
        Exception reportError;
        HwndSource source;
        DispatcherOperation contrastUpdate;
        ResourceDictionary contrastPalette;

        internal SetupView(Window window, Installer installer, Locations locations, Options options)
        {
            this.window = window;
            this.installer = installer;
            this.options = options;
            status = installer.Status();
            action = options.Action;
            sheet = Find<FrameworkElement>("Sheet");
            headline = Find<StackPanel>("Headline");
            brand = Find<StackPanel>("Brand");
            column = Find<StackPanel>("ReadingColumn");
            receipt = Find<Border>("Receipt");
            footer = Find<Border>("Footer");
            maintenance = Find<Border>("Maintenance");
            reading = Find<ScrollViewer>("ReadingArea");
            heading = Find<TextBlock>("Heading");
            release = Find<TextBlock>("Release");
            consequence = Find<TextBlock>("Consequence");
            feedback = Find<TextBlock>("Feedback");
            mark = Find<PathShape>("ReceiptMark");
            choices = Find<StackPanel>("Choices");
            desktop = Find<CheckBox>("DesktopShortcut");
            details = Find<Expander>("Details");
            primary = Find<Button>("Primary");
            close = Find<Button>("CloseButton");
            rollback = Find<Button>("RollbackButton");
            uninstall = Find<Button>("UninstallButton");
            language = Find<Button>("LanguageButton");

            Find<TextBlock>("InstallPath").Text = locations.Root;
            desktop.IsChecked = options.Desktop ?? status.Desktop;
            if (action != ActionKind.Install || status.Current == null && status.Previous == null)
                window.Height = 435;
            var workArea = SystemParameters.WorkArea;
            window.MinWidth = Math.Min(window.MinWidth, Math.Max(1, workArea.Width - 12));
            window.MinHeight = Math.Min(window.MinHeight, Math.Max(1, workArea.Height - 12));
            window.Width = Math.Min(window.Width, Math.Max(window.MinWidth, workArea.Width - 16));
            window.Height = Math.Min(window.Height, Math.Max(window.MinHeight, workArea.Height - 16));

            window.SourceInitialized += (sender, args) =>
            {
                source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
                source.AddHook(WindowMessage);
                ApplyContrast(SystemParameters.HighContrast);
            };
            sheet.SizeChanged += (sender, args) => Fit();
            window.Loaded += (sender, args) => FocusReview();
            window.PreviewKeyDown += OnKeyDown;
            window.Closing += (sender, args) => args.Cancel = phase == Phase.Running;
            window.Closed += (sender, args) =>
            {
                contrastUpdate?.Abort();
                source?.RemoveHook(WindowMessage);
            };
            close.Click += (sender, args) => Back();
            primary.Click += Run;
            language.Click += (sender, args) =>
            {
                UiText.Select(UiText.IsEnglish ? UiText.Chinese : UiText.English);
                View.ApplyLanguage(window);
                Refresh();
            };
            rollback.Click += (sender, args) => Review(ActionKind.Rollback, rollback);
            uninstall.Click += (sender, args) => Review(ActionKind.Uninstall, uninstall);

            Fit();
            Refresh();
        }

        T Find<T>(string name) where T : FrameworkElement
        {
            return (T)window.FindName(name);
        }

        void Fit()
        {
            double width = sheet.ActualWidth > 0 ? sheet.ActualWidth : window.Width;
            double height = sheet.ActualHeight > 0 ? sheet.ActualHeight : window.Height;
            bool compact = width < 565 || height < 340;
            bool shortWindow = height < 240;
            double inset = compact ? 16 : 32;
            double titleInset = shortWindow ? 8 : compact ? 10 : 22;
            brand.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
            headline.Margin = new Thickness(inset, titleInset, inset, titleInset);
            column.Margin = new Thickness(inset, compact ? 12 : 20, inset, compact ? 14 : 24);
            footer.Padding = new Thickness(inset, compact ? 8 : 12, inset, compact ? 8 : 12);
            heading.FontSize = compact ? 26 : 34;
        }

        IntPtr WindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int ColorChange = 0x0015, SettingChange = 0x001A, ThemeChange = 0x031A;
            if ((message == ColorChange || message == SettingChange || message == ThemeChange) && contrastUpdate == null)
            {
                contrastUpdate = window.Dispatcher.InvokeAsync(() =>
                {
                    contrastUpdate = null;
                    ApplyContrast(SystemParameters.HighContrast);
                }, DispatcherPriority.Background);
            }
            return IntPtr.Zero;
        }

        void ApplyContrast(bool enabled)
        {
            var palettes = window.Resources.MergedDictionaries;
            if (contrastPalette != null)
                palettes.Remove(contrastPalette);
            contrastPalette = null;
            if (enabled)
            {
                contrastPalette = new ResourceDictionary();
                foreach (string key in new[] { "CanvasBrush", "HeroBrush", "FooterBrush", "HoverBrush", "DownBrush", "ReceiptBrush" })
                    contrastPalette[key] = SystemColors.WindowBrush;
                foreach (string key in new[] { "InkBrush", "SecondaryInkBrush", "EdgeBrush", "DividerBrush", "ActionBrush",
                    "ReceiptEdgeBrush", "ReceiptInkBrush", "ReceiptMarkBrush", "ReceiptWarningBrush", "FocusBrush" })
                    contrastPalette[key] = SystemColors.WindowTextBrush;
                // Keep filled controls and inline links on distinct system color pairs.
                foreach (string key in new[] { "PrimaryBrush", "ActionHoverBrush", "ActionDownBrush", "DangerBrush", "DangerHoverBrush", "DangerDownBrush" })
                    contrastPalette[key] = SystemColors.HighlightBrush;
                contrastPalette["OnActionBrush"] = SystemColors.HighlightTextBrush;
                palettes.Add(contrastPalette);
            }
            // Window-local DWM preference. Windows still owns the frame and caption controls.
            const int useImmersiveDarkMode = 20;
            int darkFrame = enabled ? 0 : 1;
            if (source != null)
                DwmSetWindowAttribute(source.Handle, useImmersiveDarkMode, ref darkFrame, sizeof(int));
            Fit();
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        bool CanApply
        {
            get
            {
                if (action == ActionKind.Uninstall)
                    return status.Current != null;
                if (action == ActionKind.Rollback)
                    return status.Previous != null;
                return status.Current == null || new Version(status.Current) <= new Version(Installer.Version);
            }
        }

        string Verb
        {
            get
            {
                if (action == ActionKind.Uninstall) return "卸载";
                if (action == ActionKind.Rollback) return "回滚";
                if (status.Current == null) return "安装";
                if (status.Current == Installer.Version) return "修复";
                return "更新";
            }
        }

        string VersionLine()
        {
            if (phase == Phase.Complete)
                return action == ActionKind.Uninstall || targetAfterRun == null ? "" : UiText.Choose("Version ", "版本 ") + targetAfterRun;
            if (action == ActionKind.Uninstall)
                return status.Current == null ? UiText.Text("当前用户尚未安装") : UiText.Choose("Installed version ", "已安装版本 ") + status.Current;
            if (action == ActionKind.Rollback)
            {
                if (status.Previous == null) return UiText.Text("无可用的回滚版本");
                return status.Current == null ? UiText.Choose("Restore version ", "恢复版本 ") + status.Previous : status.Current + "  →  " + status.Previous;
            }
            if (!CanApply)
                return UiText.Choose($"Installed {status.Current} · Setup {Installer.Version}", $"已安装 {status.Current}，安装包 {Installer.Version}");
            return status.Current == null || status.Current == Installer.Version
                ? UiText.Choose("Version ", "版本 ") + Installer.Version : status.Current + "  →  " + Installer.Version;
        }

        string Impact()
        {
            string retained = UiText.Text("设置、已保存的任务和增强语音包会保留。");
            string exit = UiText.Text("请先退出应用。");
            if (action == ActionKind.Uninstall)
                return status.Current == null ? "" :
                    UiText.Text("将移除应用、快捷方式和回滚副本。") + retained + exit;
            if (action == ActionKind.Rollback)
                return status.Previous == null ? "" : status.Current == null ?
                    UiText.Text("将从回滚副本恢复应用。") + retained :
                    UiText.Text("当前版本会保留为回滚副本。") + retained + exit;
            if (!CanApply)
                return "请使用同版本或更新的安装包。";
            if (status.Current == null)
                return "为当前 Windows 用户安装，并添加到开始菜单。";
            if (status.Current == Installer.Version)
                return UiText.Text("修复会重新安装应用文件。") + retained + exit;
            return UiText.Text("当前版本将存为回滚副本。") + retained + exit;
        }

        void Refresh()
        {
            bool running = phase == Phase.Running;
            bool complete = phase == Phase.Complete;
            bool review = !running && !complete;
            bool install = action == ActionKind.Install;
            bool canApply = CanApply;
            string verb = running || complete ? operationVerb : Verb;

            if (running)
                heading.Text = UiText.IsEnglish ? UiText.Text(verb) + " in progress" : "正在" + verb;
            else if (complete)
                heading.Text = UiText.IsEnglish ? UiText.Text(verb) + " complete" : verb + "完成";
            else if (phase == Phase.Failed)
                heading.Text = UiText.IsEnglish ? UiText.Text(verb) + " incomplete" : verb + "未完成";
            else if (!canApply)
                heading.Text = UiText.Text(install ? "已安装较新版本" : action == ActionKind.Uninstall ? "无需卸载" : "无法回滚");
            else
                heading.Text = UiText.IsEnglish ? (install ? UiText.Text(verb) + " RCEasyControl" : "Confirm " + UiText.Text(verb).ToLowerInvariant()) :
                    install ? verb + "应用" : "确认" + verb;
            release.Text = VersionLine();
            release.Visibility = string.IsNullOrEmpty(release.Text) ? Visibility.Collapsed : Visibility.Visible;
            consequence.Text = review ? UiText.Text(Impact()) : "";
            consequence.Visibility = string.IsNullOrEmpty(consequence.Text) ? Visibility.Collapsed : Visibility.Visible;
            choices.Visibility = review ? Visibility.Visible : Visibility.Collapsed;
            desktop.Visibility = install && canApply ? Visibility.Visible : Visibility.Collapsed;
            rollback.Content = UiText.Choose("Roll back to ", "回滚至 ") + status.Previous;
            rollback.Visibility = status.Previous == null ? Visibility.Collapsed : Visibility.Visible;
            uninstall.Visibility = status.Current == null ? Visibility.Collapsed : Visibility.Visible;
            maintenance.Visibility = review && install && (status.Current != null || status.Previous != null)
                ? Visibility.Visible : Visibility.Collapsed;

            close.Content = UiText.Text(!canApply && returnTo == null ? "关闭" : returnTo == null ? "取消" : "返回");
            close.Visibility = review ? Visibility.Visible : Visibility.Collapsed;
            primary.Content = complete ? UiText.Text("完成") : UiText.IsEnglish ?
                (phase == Phase.Failed ? "Retry " + UiText.Text(verb).ToLowerInvariant() : UiText.Text(verb)) :
                install ? (phase == Phase.Failed ? "重试" + verb : verb) : "确认" + verb;
            primary.Visibility = running ? Visibility.Hidden : complete || canApply ? Visibility.Visible : Visibility.Collapsed;
            close.Margin = new Thickness(0, 0, primary.Visibility == Visibility.Collapsed ? 0 : 10, 0);
            primary.IsEnabled = !running;
            primary.IsDefault = complete || review && install && canApply;
            primary.Style = (Style)window.Resources[review && !install ? "Destructive" : "Prominent"];
            AutomationProperties.SetHelpText(primary, review && !install ? release.Text + UiText.Choose(". ", "。") + consequence.Text : "");

            language.Content = UiText.Choose("简体中文", "English");
            AutomationProperties.SetName(language, UiText.Text("界面语言"));
            language.IsEnabled = !running;
            feedback.Text = reportError == null ? UiText.Text(report) : Program.Friendly(reportError);
            receipt.Visibility = string.IsNullOrEmpty(feedback.Text) ? Visibility.Collapsed : Visibility.Visible;
            mark.SetResourceReference(PathShape.StrokeProperty,
                complete || running ? "ReceiptMarkBrush" : "ReceiptWarningBrush");
            mark.Data = Geometry.Parse(complete ? "M2,10 L7,15 17,4" : running ?
                "M10,3 A7,7 0 1 1 9.99,3 M10,6.5 V10 L13,11.5" :
                "M10,2 L18,10 10,18 2,10 Z M10,6.5 V11 M10,13.5 V14.5");
            if (feedback.Text.Length != 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(feedback)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        void FocusReview()
        {
            // Destructive review starts on the safe action. With no default button a
            // global Enter cannot accept it; the user can explicitly focus and activate it.
            Button target = action == ActionKind.Install && CanApply ? primary : close;
            target.Focus();
        }

        void OnKeyDown(object sender, KeyEventArgs args)
        {
            if (Keyboard.Modifiers != ModifierKeys.None)
                return;
            switch (args.Key)
            {
                case Key.Escape:
                    args.Handled = true;
                    if (!args.IsRepeat) Back();
                    break;
                case Key.Enter:
                case Key.Space:
                    args.Handled = args.IsRepeat;
                    break;
                case Key.PageDown:
                    reading.PageDown();
                    args.Handled = true;
                    break;
                case Key.PageUp:
                    reading.PageUp();
                    args.Handled = true;
                    break;
                case Key.Home:
                    reading.ScrollToHome();
                    args.Handled = true;
                    break;
                case Key.End:
                    reading.ScrollToEnd();
                    args.Handled = true;
                    break;
            }
        }

        void Review(ActionKind selected, Button entry)
        {
            if (phase == Phase.Running || phase == Phase.Complete || action != ActionKind.Install || !entry.IsVisible)
                return;
            returnTo = entry;
            detailsBeforeReview = details.IsExpanded;
            details.IsExpanded = false;
            action = selected;
            phase = Phase.Review;
            report = "";
            reportError = null;
            Refresh();
            reading.ScrollToTop();
            close.Focus();
        }

        void Back()
        {
            if (phase == Phase.Running)
                return;
            if (phase == Phase.Complete || returnTo == null)
            {
                window.Close();
                return;
            }
            var entry = returnTo;
            returnTo = null;
            action = options.Action;
            phase = Phase.Review;
            report = "";
            reportError = null;
            details.IsExpanded = detailsBeforeReview;
            Refresh();
            if (entry.IsVisible)
            {
                entry.Focus();
                entry.BringIntoView();
            }
            else
            {
                reading.ScrollToTop();
                FocusReview();
            }
        }

        async void Run(object sender, RoutedEventArgs args)
        {
            if (phase == Phase.Complete)
            {
                window.Close();
                return;
            }
            if (phase == Phase.Running || !CanApply || !primary.IsVisible)
                return;

            ActionKind operation = action;
            SetupStatus reviewed = status;
            bool? createDesktop = operation == ActionKind.Install ? desktop.IsChecked : null;
            operationVerb = Verb;
            phase = Phase.Running;
            reportError = null;
            report = "正在处理应用文件。操作结束后可关闭窗口。";
            Refresh();
            reading.ScrollToTop();
            window.Focus();
            RevealReceipt();

            try
            {
                var result = await Task.Run(() =>
                {
                    var current = installer.Status();
                    // An external setup may have changed the plan since the window opened.
                    if (current.Current != reviewed.Current || current.Previous != reviewed.Previous)
                        return (Changed: current, AppliedVersion: (string)null);

                    installer.Run(operation, createDesktop, null);
                    string version = operation == ActionKind.Install ? Installer.Version : null;
                    if (operation == ActionKind.Rollback)
                    {
                        // The transaction succeeded even if the summary read now fails.
                        try { version = installer.Status().Current; }
                        catch (Exception) { }
                    }
                    return (Changed: (SetupStatus)null, AppliedVersion: version);
                });
                var changed = result.Changed;
                if (changed != null)
                {
                    if (!options.Desktop.HasValue && desktop.IsChecked == reviewed.Desktop)
                        desktop.IsChecked = changed.Desktop;
                    status = changed;
                    phase = Phase.Review;
                    report = "安装状态已变化。请核对版本和操作后再继续。";
                }
                else
                {
                    phase = Phase.Complete;
                    targetAfterRun = result.AppliedVersion;
                    report = operation == ActionKind.Uninstall ? "设置、已保存的任务和增强语音包已保留。" :
                        "可以从开始菜单打开 RCEasyControl。";
                }
            }
            catch (Exception error)
            {
                phase = Phase.Failed;
                reportError = error;
            }

            Refresh();
            if (phase == Phase.Complete)
                primary.Focus();
            else
                close.Focus();
            RevealReceipt();
        }

        void RevealReceipt()
        {
            // Keep the start of long feedback visible in a short window.
            window.UpdateLayout();
            double height = Math.Min(receipt.ActualHeight, reading.ViewportHeight);
            if (height > 0)
                receipt.BringIntoView(new Rect(0, 0, 1, height));
        }
    }
}
