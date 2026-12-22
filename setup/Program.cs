using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace Setup
{
    sealed class Options
    {
        internal ActionKind Action = Installer.FromUninstallImage ? ActionKind.Uninstall : ActionKind.Install;
        internal bool Quiet;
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
            if ((options.Desktop.HasValue && options.Action != ActionKind.Install) ||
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
            foreach (var color in new[]
            {
                "Paper", "Ink", "Muted", "Line", "Surface", "Accent", "AccentHover", "AccentText", "Focus"
            })
            {
                if (!SystemParameters.HighContrast)
                    break;
                window.Resources[color] = color == "Paper" || color == "Surface" ? SystemColors.WindowBrush :
                    color == "Accent" || color == "AccentHover" ? SystemColors.HighlightBrush :
                    color == "AccentText" ? SystemColors.HighlightTextBrush : SystemColors.WindowTextBrush;
            }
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
            var feedback = (TextBlock)window.FindName("Feedback");
            var primary = (Button)window.FindName("Primary");
            var close = (Button)window.FindName("CloseButton");
            var rollback = (Button)window.FindName("RollbackButton");
            var desktop = (CheckBox)window.FindName("DesktopShortcut");
            var progress = (ProgressBar)window.FindName("Progress");
            ActionKind action = options.Action;
            bool busy = false, completed = false;
            path.Text = locations.Root;

            Action refresh = () =>
            {
                title.Text = action == ActionKind.Uninstall ? "卸载 RCEasyControl" :
                    action == ActionKind.Rollback ? "回滚 RCEasyControl" :
                    status.Current == null ? "安装 RCEasyControl" :
                    status.Current == Installer.Version ? "修复 RCEasyControl" : "更新 RCEasyControl";
                release.Text = action == ActionKind.Uninstall
                    ? status.Current == null ? "当前用户 · 尚未安装" : "当前用户 · " + status.Current
                    : action == ActionKind.Rollback ? "恢复版本 " + (status.Previous ?? "—")
                    : status.Current == null || status.Current == Installer.Version
                        ? "版本 " + Installer.Version + " · 仅当前用户"
                        : status.Current + " → " + Installer.Version + " · 仅当前用户";
                desktop.Visibility = action == ActionKind.Install ? Visibility.Visible : Visibility.Collapsed;
                desktop.IsChecked = options.Desktop ?? status.Desktop;
                primary.Content = action == ActionKind.Uninstall ? "卸载" : action == ActionKind.Rollback ? "回滚" :
                    status.Current == null ? "安装" : status.Current == Installer.Version ? "修复" : "更新";
                rollback.Visibility = action == ActionKind.Install && status.Previous != null ? Visibility.Visible : Visibility.Collapsed;
                rollback.Content = "回滚至 " + status.Previous;
                feedback.Text = action == ActionKind.Uninstall ? "卸载会保留用户设置、已保存的任务和已安装的增强语音包。" : "";
            };
            refresh();
            rollback.Click += (sender, args) => { action = ActionKind.Rollback; refresh(); };
            close.Click += (sender, args) => window.Close();
            window.Closing += (sender, args) => { if (busy) args.Cancel = true; };
            primary.Click += async (sender, args) =>
            {
                if (completed)
                {
                    window.Close();
                    return;
                }
                busy = true;
                primary.IsEnabled = close.IsEnabled = rollback.IsEnabled = desktop.IsEnabled = false;
                progress.Visibility = Visibility.Visible;
                feedback.Text = "正在处理…";
                ActionKind operation = action;
                bool? createDesktop = operation == ActionKind.Install ? desktop.IsChecked : null;
                string message;
                bool success;
                try
                {
                    await Task.Run(() => installer.Run(operation, createDesktop, null)).ConfigureAwait(false);
                    success = true;
                    message = operation == ActionKind.Uninstall ? "已卸载。用户设置、已保存的任务和已安装的增强语音包已保留。" :
                        operation == ActionKind.Rollback ? "已恢复到 " + status.Previous + "。" :
                        "RCEasyControl " + Installer.Version + " 已就绪。可以从开始菜单打开。";
                }
                catch (Exception error)
                {
                    success = false;
                    message = Program.Friendly(error);
                }
                await window.Dispatcher.InvokeAsync(() =>
                {
                    busy = false;
                    completed = success;
                    feedback.Text = message;
                    primary.Content = success ? "完成" : "重试";
                    if (success)
                        desktop.Visibility = rollback.Visibility = close.Visibility = Visibility.Collapsed;
                    primary.IsEnabled = close.IsEnabled = rollback.IsEnabled = desktop.IsEnabled = true;
                    progress.Visibility = Visibility.Hidden;
                });
            };
            return window;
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
}
