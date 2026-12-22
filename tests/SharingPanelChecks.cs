using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

internal sealed class SharingPanelChecks
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    static string output;
    static int passed, failed;

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var desktop = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop, desktop.Capacity * 2, out _) ||
            !desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("PrivateRun desktop required.");
            return 2;
        }
        output = Directory.CreateDirectory(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sharing-panel")).FullName;
        foreach (var name in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + name, null);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = Chinese;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        Console.WriteLine("PrivateRun desktop verified; managed WPF, software rendering.");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Console.Error.WriteLine(e.Exception);
            e.Handled = true;
            app.Shutdown(2);
        };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            try
            {
                await Run();
                Console.WriteLine("RESULT pass=" + passed + " fail=" + failed);
                app.Shutdown(failed == 0 ? 0 : 1);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                app.Shutdown(2);
            }
        }));
        return app.Run();
    }

    static async Task Run()
    {
        var a = Fixture("周报草稿", out var aText);
        var b = Fixture("另一个测试窗口", out var bText);
        try
        {
            var targets = new List<Target> { Identity(a), Identity(b) };
            foreach (var target in targets) target.Check();
            var store = new LocalStore(Path.Combine(output, "isolated-settings"));
            await Remote(store, targets);
            await Classic(store, targets, aText);
            Check(aText.Text == "仅供离线测试" && bText.Text == "仅供离线测试", "fixtures remained unchanged");
            Check(!Directory.Exists(Path.Combine(output, "isolated-settings")), "no settings created");
        }
        finally { a.Close(); b.Close(); }
    }

    static Window Fixture(string title, out TextBox text)
    {
        text = new TextBox { Text = "仅供离线测试", FontSize = 18, Margin = new Thickness(12) };
        System.Windows.Automation.AutomationProperties.SetName(text, "离线草稿");
        var fixture = new Window
        {
            Title = title, Width = 380, Height = 180, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = 10, Top = 10,
            Content = new StackPanel { Children = { text, new Button { Content = "测试按钮", Margin = new Thickness(12) } } }
        };
        fixture.Show();
        return fixture;
    }

    static Target Identity(Window fixture)
    {
        int pid = Process.GetCurrentProcess().Id;
        return new Target { H = new WindowInteropHelper(fixture).Handle, Pid = pid, Start = Native.Start(pid),
            Exe = "测试程序", Title = fixture.Title };
    }

    sealed class OfflineHost : IWindowHost
    {
        internal readonly PanelUI Panel;
        internal OfflineHost(PanelUI panel) { Panel = panel; }
        public Session Current => Panel.Shared;
        public Task<Session> Grant(CancellationToken ct) =>
            Panel.W.Dispatcher.InvokeAsync(() => Panel.Request(ct)).Task.Unwrap();
        public Task<bool> Review(Session scope, Review action, CancellationToken ct) =>
            throw new InvalidOperationException("The offline MCP test only sends share/status/stop.");
        public void Report(Session scope, Frame frame, string message) =>
            throw new InvalidOperationException("The offline MCP test never requests capture.");
        public void Stop() => Panel.W.Dispatcher.BeginInvoke((Action)(() => Panel.Stop("已停止共享")));
    }

    sealed class OfflineMcp
    {
        readonly Mcp mcp;
        readonly object queue;
        readonly MethodInfo receive, tryTake;
        int id;

        internal OfflineMcp(IWindowHost host)
        {
            mcp = new Mcp(host);
            receive = typeof(Mcp).GetMethod("Receive", Private);
            queue = typeof(Mcp).GetField("replies", Private).GetValue(mcp);
            tryTake = queue.GetType().GetMethods().Single(m => m.Name == "TryTake" && m.GetParameters().Length == 1);
        }

        internal int Send(string name)
        {
            ++id;
            receive.Invoke(mcp, new[] { Json.Dump(new { jsonrpc = "2.0", id, method = "tools/call",
                @params = new { name, arguments = new Map() } }) });
            return id;
        }

        internal async Task<Map> Reply(int expected)
        {
            var args = new object[1];
            await Until(() => (bool)tryTake.Invoke(queue, args), "MCP reply " + expected);
            var reply = args[0];
            var line = (string)reply.GetType().GetField("Payload").GetValue(reply);
            var message = (Map)Json.Codec().DeserializeObject(line);
            if (Convert.ToInt32(message["id"]) != expected) throw new Exception("Unexpected JSON-RPC id.");
            return (Map)message["result"];
        }

        internal static Map Status(Map reply)
        {
            var content = (IList)reply["content"];
            return (Map)Json.Codec().DeserializeObject((string)((Map)content[0])["text"]);
        }
    }

    static async Task Remote(LocalStore store, List<Target> targets)
    {
        int enumerations = 0;
        var dispatcher = Dispatcher.CurrentDispatcher;
        var panel = new PanelUI(true, store, true, () =>
        {
            Interlocked.Increment(ref enumerations);
            // The private desktop has no presumed foreground selection.
            return dispatcher.CheckAccess() ? new List<Target>() : targets;
        });
        panel.W.ShowInTaskbar = false;
        var client = new OfflineMcp(new OfflineHost(panel));
        try
        {
            Check(!panel.ConsumerMode && !panel.W.IsVisible && enumerations == 0, "MCP starts idle, without enumeration");
            Check(!(bool)OfflineMcp.Status(await client.Reply(client.Send("window_status")))["shared"], "MCP idle status unshared");
            int share = client.Send("window_share");
            var picker = Find<ComboBox>(panel, "Picker");
            var run = Find<Button>(panel, "Run");
            var stop = Find<Button>(panel, "Stop");
            await Until(() => panel.W.IsVisible && run.IsEnabled && picker.Items.Count == 2, "MCP consent loads");
            Layout(panel);
            Check(panel.Shared == null && !stop.IsVisible, "MCP calls need explicit grant");
            Check(Action(panel, picker), "MCP picker is visible and hit testable");
            Check(Action(panel, Find<Button>(panel, "TargetDrag")), "MCP drag picker entry is visible and hit testable");
            Check(Action(panel, run) && Label(panel, run, "允许共享此窗口", 4.5), "MCP allow fully visible and readable");
            Check(Scope(panel), "MCP scope and confirmation disclosure are visible");
            await Capture(panel, "mcp-request");
            picker.IsDropDownOpen = true;
            var dropdown = (Popup)picker.Template.FindName("PART_Popup", picker);
            await Until(() => dropdown.IsOpen && picker.ItemContainerGenerator.ContainerFromIndex(1) != null,
                "MCP picker renders both fixture entries");
            var popup = (FrameworkElement)dropdown.Child;
            popup.UpdateLayout();
            Check(popup.ActualHeight > 0 && popup.ActualWidth > 0 &&
                Enumerable.Range(0, 2).Select(i => picker.ItemContainerGenerator.ContainerFromIndex(i))
                    .OfType<ComboBoxItem>().Count(item => item.IsVisible && item.ActualHeight > 0) == 2,
                "MCP dropdown renders both controlled target choices");
            SaveVisual(popup, "mcp-picker-list");
            picker.IsDropDownOpen = false;
            picker.SelectedIndex = -1;
            Click(run);
            Check(panel.Shared == null && State(panel).Contains("请先选择窗口"), "MCP allow without target refuses");
            picker.SelectedIndex = 1;
            Layout(panel);
            Check(picker.SelectedItem == targets[1] && panel.Shared == null, "MCP selecting does not grant");
            await Capture(panel, "mcp-selected");
            Resize(panel, panel.W.MinWidth, panel.W.MinHeight);
            Check(Action(panel, picker) && Action(panel, run) && Label(panel, run, "允许共享此窗口", 4.5) &&
                Scope(panel), "MCP request at minimum size");
            await Capture(panel, "mcp-request-min");
            Click(run);
            var status = OfflineMcp.Status(await client.Reply(share));
            var granted = panel.Shared;
            Check(granted != null && granted.Target == targets[1] && granted.Last == null && granted.IsValid(),
                "MCP grants selected HWND only and does not eagerly observe");
            Check((bool)status["shared"] && (bool)status["image"] && (bool)status["ocr"] && (bool)status["point"] &&
                !(bool)status["background_only"] && granted.Policy == InputPolicy.Automatic, "MCP preserves exact scope and input policy");
            Layout(panel);
            Check(Action(panel, stop) && Label(panel, stop, "停止共享", 4.5) && !picker.IsEnabled && !run.IsVisible,
                "MCP stop visible and readable while sharing, target locked");
            await Capture(panel, "mcp-sharing-min");
            Resize(panel, 656, 528);
            await Capture(panel, "mcp-sharing");

            var reviewData = new Review
            {
                Title = "确认测试操作", Message = "受控窗口的模拟确认。", Warning = "这里只验证确认与撤销的界面。"
            };
            var review = panel.Confirm(granted, reviewData, granted.Token);
            Click(Find<Button>(panel, "Decline"));
            Check(!await review && granted.Active, "MCP deny review keeps grant");
            review = panel.Confirm(granted, reviewData, granted.Token);
            Click(Find<Button>(panel, "Accept"));
            Check(await review && granted.Active, "MCP accept confirms this review and preserves grant");
            review = panel.Confirm(granted, reviewData, granted.Token);
            Layout(panel);
            Check(Action(panel, Find<Button>(panel, "Decline")) && Action(panel, Find<Button>(panel, "Accept")),
                "MCP action review still shows deny and accept");
            var reviewStop = Find<Button>(panel, "StopReviewShare") ?? stop;
            bool canStopInReview = Action(panel, reviewStop) && Label(panel, reviewStop, "停止共享", 4.5);
            Check(canStopInReview, "MCP stop remains hit testable during action review");
            await Capture(panel, "mcp-action-review");
            Resize(panel, panel.W.MinWidth, panel.W.MinHeight);
            Check(Action(panel, reviewStop) && Action(panel, Find<Button>(panel, "Decline")) &&
                Action(panel, Find<Button>(panel, "Accept")), "MCP minimum-size review keeps all three actions accessible");
            await Capture(panel, "mcp-action-review-min");
            if (canStopInReview)
            {
                Click(reviewStop);
                Check(!await review && !granted.Active, "MCP stop during review denies and revokes");
            }
            else
            {
                Click(Find<Button>(panel, "Decline"));
                await review;
                Click(stop);
            }
            Layout(panel);
            Check(panel.Shared == null && !granted.Active && granted.Token.IsCancellationRequested && !stop.IsVisible &&
                !run.IsEnabled && picker.Items.Count == 0, "MCP stop revokes session, clears target, disables reuse");
            Resize(panel, 656, 528);
            await Capture(panel, "mcp-stopped");
            Check(!(bool)OfflineMcp.Status(await client.Reply(client.Send("window_status")))["shared"], "MCP status after local stop");

            share = client.Send("window_share");
            await Until(() => run.IsEnabled && picker.Items.Count == 2, "new MCP request");
            picker.SelectedIndex = 0;
            int stopId = client.Send("window_stop");
            await client.Reply(stopId);
            await client.Reply(share);
            Check(panel.Shared == null && !run.IsEnabled && picker.Items.Count == 0, "MCP client cancel revokes pending consent");
            using (var cancel = new CancellationTokenSource())
            {
                var pending = panel.Request(cancel.Token, 100);
                Check(await pending == null && panel.Shared == null && !run.IsEnabled, "MCP timeout expires unapproved consent");
            }

            share = client.Send("window_share");
            await Until(() => run.IsEnabled && picker.Items.Count == 2, "MCP request in high contrast");
            panel.SetPalette(true, true);
            Layout(panel);
            Console.WriteLine("HC resource allow " + run.Foreground + " on " + run.Background + " contrast=" +
                Contrast(run.Foreground, run.Background).ToString("F2", CultureInfo.InvariantCulture));
            Check(Action(panel, run) && BrushEqual(run.Background, SystemColors.HighlightBrush) &&
                BrushEqual(run.Foreground, SystemColors.HighlightTextBrush), "MCP high contrast applies system button colors");
            await Capture(panel, "mcp-contrast-request");
            picker.SelectedIndex = 0;
            Click(run);
            await client.Reply(share);
            Layout(panel);
            Check(Action(panel, stop) && Label(panel, stop, "停止共享", 4.5), "MCP high contrast stop remains readable");
            await Capture(panel, "mcp-contrast-sharing");
            var secondGrant = panel.Shared;
            Click(stop);
            Check(secondGrant != null && !secondGrant.Active && panel.Shared == null && !run.IsEnabled,
                "MCP main stop button revokes sharing outside the review");
        }
        finally { panel.AllowClose = true; panel.W.Close(); }
    }

    static async Task Classic(LocalStore store, List<Target> targets, TextBox fixture)
    {
        int refreshes = 0;
        var panel = new PanelUI(false, store, true, () =>
        {
            Interlocked.Increment(ref refreshes);
            return targets;
        }, false);
        var picker = Find<ComboBox>(panel, "Picker");
        var input = Find<TextBox>(panel, "Input");
        var run = Find<Button>(panel, "Run");
        var route = Find<Button>(panel, "Route");
        var inspect = Find<Button>(panel, "InspectToggle");
        panel.W.ShowActivated = false;
        panel.W.ShowInTaskbar = false;
        panel.W.Show();
        try
        {
            await panel.Refresh();
            picker.SelectedIndex = 0;
            Layout(panel);
            Check(!panel.ConsumerMode && picker.Items.Count == 2 && Action(panel, picker), "Classic offline picker");
            Check(OnScreen(panel, Find<TextBlock>(panel, "Placeholder")), "Classic empty editor shows its local script prompt");
            Check(new[] { "Input", "Route", "Run", "Read", "Syntax", "Arrange", "Local", "Model", "Dry", "Library",
                "Settings", "Quick", "Parallel", "DemoButton", "Connect", "Compact" }
                .All(name => Action(panel, Find<FrameworkElement>(panel, name))), "Classic main entries are hit testable");
            Check(new[] { "Picture", "Ocr", "Points", "Silent", "Automatic", "Together", "Guide" }
                .All(name => OnScreen(panel, Find<FrameworkElement>(panel, name))), "Classic default permissions and routes visible");
            await Capture(panel, "classic-default");
            Click(Find<Button>(panel, "Syntax"));
            Layout(panel);
            Check(Find<Grid>(panel, "Shade").IsVisible && Action(panel, Find<Button>(panel, "Dismiss")), "Classic local syntax opens");
            Click(Find<Button>(panel, "Dismiss"));
            Click(Find<Button>(panel, "Read"));
            await Until(() => !Find<Button>(panel, "Stop").IsVisible, "classic local read completes");
            Layout(panel);
            Check(Find<ListBox>(panel, "Controls").Items.Count > 0 && Find<DockPanel>(panel, "Details").IsVisible,
                "Classic reads only the controlled WPF target and displays controls");
            await Capture(panel, "classic-read");
            Resize(panel, 842, 680);
            Check(Action(panel, inspect) && OnScreen(panel, Find<Grid>(panel, "Inspector")), "Classic inspector across 842 DIP breakpoint");
            await Capture(panel, "classic-read-842");
            Resize(panel, 680, 635);
            Layout(panel);
            if ((string)inspect.Content == "返回任务") Click(inspect);
            Layout(panel);
            Check(Action(panel, picker) && !OnScreen(panel, Find<Grid>(panel, "Inspector")), "Classic narrow record returns to task");
            if (!OnScreen(panel, Find<Grid>(panel, "Inspector"))) Click(inspect);
            Layout(panel);
            Check(OnScreen(panel, Find<Grid>(panel, "Inspector")) && Action(panel, Find<Button>(panel, "CloseDetails")),
                "Classic narrow window can open and close the recorded controls");
            await Capture(panel, "classic-narrow-record");
            if (Action(panel, Find<Button>(panel, "CloseDetails"))) Click(Find<Button>(panel, "CloseDetails"));
            else if ((string)inspect.Content == "返回任务") Click(inspect);
            Resize(panel, 680, 520);
            var access = Find<StackPanel>(panel, "Access");
            if (access.IsVisible) Click(route);
            Check(!access.IsVisible, "Classic short window can collapse permission controls");
            Click(route);
            Layout(panel);
            Check(OnScreen(panel, access) && Action(panel, Find<CheckBox>(panel, "Picture")),
                "Classic short window can open permission controls");
            await Capture(panel, "classic-short-permissions");
            int priorRefreshes = Volatile.Read(ref refreshes);
            SearchClassic(panel, "刷新窗口", out bool refreshFound);
            Check(refreshFound, "Classic compact tools expose refresh");
            if (refreshFound)
            {
                await Until(() => Volatile.Read(ref refreshes) > priorRefreshes && picker.Items.Count == 2, "refreshed fixture list");
                Check(picker.SelectedItem == targets[0], "Classic refresh preserves the selected window");
            }
            SearchClassic(panel, "持续观察", out bool watchFound);
            Check(watchFound, "Classic compact tools expose local watch");
            if (watchFound)
            {
                await Until(() => State(panel).Contains("本机观察中"), "classic watch reads controlled target");
                var stop = Find<Button>(panel, "Stop");
                Layout(panel);
                Check(Action(panel, stop) && Label(panel, stop, "停止观察", 4.5),
                    "Classic short window can stop local watch");
                await Capture(panel, "classic-short-watch");
                Click(stop);
                Check(!stop.IsVisible && State(panel).StartsWith("已停止"), "Classic stop ends local watch");
            }
            SearchClassic(panel, "离线练习", out bool demoFound, invoke: false);
            Check(demoFound, "Classic compact tools expose the offline demo");
            await Capture(panel, "classic-short-demo-search");
            Click(Find<Button>(panel, "Dismiss"));
            Resize(panel, 1016, 748);
            if (!OnScreen(panel, Find<StackPanel>(panel, "Access"))) Click(route);
            Layout(panel);
            input.Text = "在「离线草稿」输入 不应写入";
            Check(Find<CheckBox>(panel, "Dry").IsChecked == true, "Classic local rehearsal defaults on");
            Click(run);
            await Until(() => !Find<Button>(panel, "Stop").IsVisible, "classic local rehearsal completes");
            Layout(panel);
            Check(fixture.Text == "仅供离线测试" && !State(panel).Contains("失败"), "Classic dry run leaves target unchanged; status=" + State(panel));
            await Capture(panel, "classic-dry-run");
        }
        finally { panel.W.Close(); }
    }

    static string State(PanelUI panel) => Find<TextBlock>(panel, "State").Text;
    static T Find<T>(PanelUI panel, string name) where T : class => (T)panel.W.FindName(name);
    static FrameworkElement Shell(PanelUI panel) => (FrameworkElement)panel.W.Content;
    static void Layout(PanelUI panel) { panel.W.UpdateLayout(); Shell(panel).UpdateLayout(); }
    static void Resize(PanelUI panel, double width, double height)
    {
        panel.W.Width = width;
        panel.W.Height = height;
        Layout(panel);
        Console.WriteLine("SIZE " + Shell(panel).ActualWidth + "x" + Shell(panel).ActualHeight + " DIP");
    }

    static bool Scope(PanelUI panel)
    {
        var hint = Find<StackPanel>(panel, "RemoteHint");
        var disclosure = hint.Children.OfType<TextBlock>().ToArray();
        var text = string.Join("\n", disclosure.Select(x => x.Text));
        return disclosure.All(x => OnScreen(panel, x)) && new[] { "此窗口", "控件", "画面", "识别文字", "模型", "确认", "停止共享" }
            .All(text.Contains);
    }

    static bool OnScreen(PanelUI panel, FrameworkElement element)
    {
        if (element == null || !element.IsVisible || element.ActualWidth < 1 || element.ActualHeight < 1 ||
            PresentationSource.FromVisual(element) == null) return false;
        var shell = Shell(panel);
        var bounds = element.TransformToAncestor(shell).TransformBounds(new Rect(element.RenderSize));
        var allowed = new Rect(new Point(-1, -1), new Size(shell.ActualWidth + 2, shell.ActualHeight + 2));
        for (DependencyObject parent = VisualTreeHelper.GetParent(element); parent != null && parent != shell;
            parent = VisualTreeHelper.GetParent(parent))
        {
            if (!(parent is FrameworkElement ancestor)) continue;
            var clip = VisualTreeHelper.GetClip(ancestor);
            if (clip != null)
            {
                var area = ancestor.TransformToAncestor(shell).TransformBounds(clip.Bounds);
                area.Inflate(1, 1);
                allowed.Intersect(area);
            }
        }
        return allowed.Contains(bounds);
    }

    static bool Action(PanelUI panel, FrameworkElement element)
    {
        if (!OnScreen(panel, element) || !element.IsEnabled) return false;
        var shell = Shell(panel);
        var midpoint = element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), shell);
        for (var hit = shell.InputHitTest(midpoint) as DependencyObject; hit != null; hit = VisualTreeHelper.GetParent(hit))
            if (hit == element) return true;
        return false;
    }

    static bool Label(PanelUI panel, Button button, string label, double minimum)
    {
        if ((string)button.Content != label || !OnScreen(panel, button)) return false;
        var text = new FormattedText(label, Chinese, FlowDirection.LeftToRight,
            new Typeface(button.FontFamily, button.FontStyle, button.FontWeight, button.FontStretch),
            button.FontSize, button.Foreground, 1.5);
        return text.WidthIncludingTrailingWhitespace <= button.ActualWidth - button.Padding.Left - button.Padding.Right + 1 &&
            text.Height <= button.ActualHeight - button.Padding.Top - button.Padding.Bottom + 1 &&
            Contrast(button.Foreground, button.Background) >= minimum;
    }

    static bool BrushEqual(Brush a, Brush b) =>
        a is SolidColorBrush first && b is SolidColorBrush second && first.Color == second.Color;

    static double Contrast(Brush foreground, Brush background)
    {
        if (!(foreground is SolidColorBrush ink) || !(background is SolidColorBrush paper)) return 0;
        double Light(Color color)
        {
            double Channel(byte b) { double s = b / 255.0; return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4); }
            return .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
        }
        double a = Light(ink.Color), b2 = Light(paper.Color);
        return (Math.Max(a, b2) + .05) / (Math.Min(a, b2) + .05);
    }

    static void SearchClassic(PanelUI panel, string term, out bool found, bool invoke = true)
    {
        Click(Find<Button>(panel, "MiniQuick"));
        var query = FindById<TextBox>(Shell(panel), "QuickFindQuery");
        var results = FindById<ListBox>(Shell(panel), "QuickFindResults");
        query.Text = term;
        Layout(panel);
        found = results.Items.Count > 0 && Action(panel, Find<Button>(panel, "Accept"));
        if (!invoke) return;
        Click(Find<Button>(panel, found ? "Accept" : "Dismiss"));
    }

    static T FindById<T>(DependencyObject root, string id) where T : DependencyObject
    {
        if (root is T item && AutomationProperties.GetAutomationId(root) == id) return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
        {
            var found = FindById<T>(VisualTreeHelper.GetChild(root, i), id);
            if (found != null) return found;
        }
        return null;
    }

    static async Task Capture(PanelUI panel, string name)
    {
        await Task.Delay(245);
        Layout(panel);
        SaveVisual(Shell(panel), name);
    }

    static void SaveVisual(FrameworkElement visual, string name)
    {
        const double scale = 1.5;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth * scale),
            (int)Math.Ceiling(visual.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(Path.Combine(output, name + ".png"), FileMode.Create, FileAccess.Write);
        png.Save(stream);
        Console.WriteLine("PNG " + name + " " + bitmap.PixelWidth + "x" + bitmap.PixelHeight);
    }

    static void Click(Button button)
    {
        if (!button.IsEnabled || !button.IsVisible) throw new Exception("Disabled or hidden: " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    static void Check(bool condition, string description)
    {
        if (condition) ++passed;
        else ++failed;
        Console.WriteLine((condition ? "PASS " : "FAIL ") + description);
    }

    static async Task Until(Func<bool> ok, string description)
    {
        var time = Stopwatch.StartNew();
        while (!ok())
        {
            if (time.ElapsedMilliseconds > 5000) throw new TimeoutException(description);
            await Task.Delay(15);
        }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder text, int size, out int needed);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
}
