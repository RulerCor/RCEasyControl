using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

// Compile with build.ps1 -TestMain Integration -TestSources tests/Integration.cs.
// The public runner is tests/run.cjs. All WPF controls are driven on their own STA.
sealed class Integration
{
    const string DesktopVariable = "RCEASYCONTROL_UITEST_DESKTOP";
    const string DesktopPrefix = "RCEasyControl-UITest-";
    const string Model = "fixture-model";
    const string Key = "fixture-bearer-key";
    const int StepDeadline = 10000;
    readonly PanelUI panel;
    readonly int port;
    readonly bool watch, requireCapture;
    readonly DateTime started = DateTime.UtcNow;
    Target target;
    Process practice;
    string stage;

    Integration(int port, bool watch, bool requireCapture)
    {
        this.port = port;
        this.watch = watch;
        this.requireCapture = requireCapture;
        var settings = Path.Combine(Environment.CurrentDirectory, "settings-" + Guid.NewGuid().ToString("N"));
        panel = new PanelUI(false, new LocalStore(settings), deferEnumeration: true);
        panel.W.WindowStartupLocation = WindowStartupLocation.Manual;
        panel.W.Left = -12000;
        panel.W.Top = -12000;
        panel.W.ShowActivated = false;
        panel.W.ShowInTaskbar = false;
    }

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            if (args.Length == 1 && args[0] == "--practice")
            {
                Check(IsPrivateDesktop() || Environment.GetEnvironmentVariable(DesktopVariable) == "capture", "Invalid test environment.");
                return Entry.Main(args);
            }
            bool worker = args.Length > 0 && args[0] == "--panel";
            var options = worker ? args.Skip(1).ToArray() : args;
            Check(options.Length > 0 &&
                options.Skip(1).All(x => x == "--watch" || x == "--require-capture"),
                "Usage: node tests/run.cjs [Integration.exe] [--watch] [--require-capture]");
            int port;
            Check(int.TryParse(options[0], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port > 0 && port <= 65535, "A loopback mock port is required.");
            if (!worker)
                return Launch(options);
            Check(IsPrivateDesktop() || options.Contains("--require-capture") && Environment.GetEnvironmentVariable(DesktopVariable) == "capture", "Invalid test environment.");
            foreach (string setting in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
                Environment.SetEnvironmentVariable("RCEASYCONTROL_" + setting, null);
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            return RunPanel(port, options.Contains("--watch"), options.Contains("--require-capture"));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static int RunPanel(int port, bool watch, bool requireCapture)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var suite = new Integration(port, watch, requireCapture);
        var window = suite.panel.W;
        int exitCode = 1;
        app.DispatcherUnhandledException += (sender, e) =>
        {
            e.Handled = true;
            Console.Error.WriteLine(e.Exception);
            exitCode = 1;
            app.Shutdown();
        };
        window.Loaded += async (sender, e) =>
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await suite.Run();
                exitCode = 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL " + suite.stage + " | " + suite.State + "\n" + suite.Log + "\n" + error);
            }
            finally
            {
                if (window.IsVisible)
                    window.Close();
                await suite.Cleanup();
                app.Shutdown();
            }
        };
        app.Run(window);
        return exitCode;
    }

    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    T Get<T>(string name) where T : class => panel.Get<T>(name);
    string State => Get<TextBlock>("State").Text;
    string Log => Get<TextBox>("Log").Text;
    bool Busy => Get<Button>("Stop").Visibility == Visibility.Visible;
    bool HasSheet => Get<Grid>("Shade").Visibility == Visibility.Visible;

    void Click(string name)
    {
        var button = Get<Button>(name);
        Check(button.IsVisible && button.IsEnabled, name + " is unavailable.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    void Toggle(string name, bool enabled)
    {
        var box = Get<CheckBox>(name);
        if (box.IsChecked == enabled)
            return;
        Check(box.IsVisible && box.IsEnabled, name + " is unavailable.");
        box.IsChecked = enabled;
        box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    async Task Case(string name, Func<Task> test)
    {
        stage = name;
        var timer = Stopwatch.StartNew();
        await test();
        Console.WriteLine("PASS " + name + " (" + timer.ElapsedMilliseconds + " ms)");
    }

    static async Task Until(Func<bool> ready, string description)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            Check(timer.ElapsedMilliseconds < StepDeadline, "Timed out waiting for " + description + ".");
            await Task.Delay(25);
        }
    }

    async Task Finished(string status)
    {
        await Until(() => !Busy || HasSheet, status);
        Check(!HasSheet, "Unexpected approval: " + Get<TextBlock>("SheetTitle").Text);
        Check(State.StartsWith(status, StringComparison.Ordinal), "Expected status: " + status);
    }

    static string VisibleText(DependencyObject node)
    {
        if (node is UIElement element && !element.IsVisible)
            return "";
        if (node is TextBlock text)
            return text.Text;
        return string.Join("\n", LogicalTreeHelper.GetChildren(node)
            .OfType<DependencyObject>().Select(VisibleText));
    }

    async Task Review(string title, params string[] details)
    {
        await Until(() => HasSheet || !Busy, title);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        Check(HasSheet && Get<TextBlock>("SheetTitle").Text == title, "Expected approval: " + title);
        // Fill values are visible text in nested review cards. A collapsed
        // expander or a hidden field must not satisfy this assertion.
        var body = VisibleText(Get<StackPanel>("SheetBody"));
        foreach (string detail in details)
            Check(body.Contains(detail), "Approval did not display " + detail + ". Received " + body);
    }

    async Task Run()
    {
        await Case("practice button opens a fresh cross-process fixture", LaunchPractice);
        await Case("read selected practice controls", Read);
        await Case("local dry run leaves practice unchanged", DryRun);
        await Case("local batch refusal leaves practice unchanged", () => LocalBatch(false));
        await Case("confirmed local background batch", () => LocalBatch(true));
        await Case("Chat Completions consent refusal", RefuseModelConsent);
        await Case("Chat Completions two approved actions and fresh result", () => ModelLoop(false, "chat-live", "南京"));
        await Case("Responses control approval refusal", RefuseModelAction);
        await Case("Responses two approved actions and fresh result", () => ModelLoop(true, "responses-live", "杭州"));
        await Case("Responses dry run requests one step without acting", ModelDryRun);
        await Case("invalid Chat Completions output stops safely", RejectModelOutput);
        await Case("Stop cancels an in-flight model response", StopModel);
        if (watch)
        {
            await Case("continuous observation detects a change and stops", Observe);
            if (requireCapture) await Case("consumer menu follows the practice app and stops local preview", ObserveFromMenu);
        }
        await Case("close during approval and reap practice process", CloseDuringReview);
    }

    async Task LaunchPractice()
    {
        var picker = Get<ComboBox>("Picker");
        Check(picker.Items.Count == 0 && picker.SelectedItem == null, "Picker should start empty.");
        Click("DemoButton");
        await Until(() => !Busy || HasSheet, "the built-in practice demo");
        Check(!HasSheet, "The offline demo requested approval.");
        target = picker.SelectedItem as Target;
        Check(picker.Items.Count == 1 && target != null && target.H != IntPtr.Zero,
            "Expected exactly one selected practice window.");
        using (var self = Process.GetCurrentProcess())
            Check(target.Pid != self.Id && target.Exe == self.ProcessName && target.Start >= started.Ticks,
                "The selected target is not the freshly launched practice process.");
        practice = Process.GetProcessById(target.Pid);
        if (State.StartsWith("后台演示已核对", StringComparison.Ordinal))
        {
            Check(Log.Contains("已核对   已查询 上海"), "Demo did not verify the displayed result.");
            AssertPractice(("上海", "已查询 上海"));
            bool hasImage = Get<Image>("Preview").Source != null;
            Check(hasImage || !requireCapture, "Demo did not present its window image.");
            Console.WriteLine(hasImage ? "PASS offline demo verified its result with WGC"
                : "PASS offline demo verified its result using controls");
            return;
        }
        throw new InvalidOperationException("Built-in practice did not complete.");
    }

    async Task Read()
    {
        var before = PracticeState();
        Click("Read");
        await Finished("已读取");
        var labels = Get<ListBox>("Controls").Items.Cast<object>().Select(x => x.ToString()).ToArray();
        Check(labels.Any(x => x.Contains("目的地") && x.Contains("后台")) &&
            labels.Any(x => x.Contains("查询") && x.Contains("后台")) &&
            labels.Any(x => x.Contains(before.result)), "Inspector did not show the practice controls and result.");
        AssertPractice(before);
    }

    static string Script(string city) => "在「目的地」输入 " + city + "\n点击 查询\n等待出现 已查询 " + city;

    void StartTask(string text, bool model, bool dry, bool picture = false)
    {
        Check((Get<ComboBox>("Picker").SelectedItem as Target)?.H == target.H, "Practice selection was lost.");
        Get<RadioButton>(model ? "Model" : "Local").IsChecked = true;
        Toggle("Strict", true);
        Toggle("Picture", picture);
        Toggle("Dry", dry);
        Get<TextBox>("Input").Text = text;
        Click("Run");
    }

    async Task DryRun()
    {
        var before = PracticeState();
        StartTask(Script("苏州"), model: false, dry: true);
        await Finished("演练结束");
        Check(Log.Contains("演练   填写") && Log.Contains("演练   等待出现"), "Missing dry-run entries.");
        AssertPractice(before);
    }

    async Task LocalBatch(bool accept)
    {
        var before = PracticeState();
        StartTask(Script("苏州"), model: false, dry: false);
        await Review("确认本次后台操作", "苏州", "查询");
        AssertPractice(before);
        Click(accept ? "Accept" : "Decline");
        await Finished(accept ? "已核对结果" : "任务已取消");
        Check(!Log.Contains("已切到前台"), "The background task activated the target.");
        if (accept)
            Check(Log.Contains("已核对   已查询 苏州"), "The local task did not verify the result.");
        AssertPractice(accept ? ("苏州", "已查询 苏州") : before);
    }

    string ConfigureModel(bool responses)
    {
        string authority = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        Click("Settings");
        Check(HasSheet && Get<TextBlock>("SheetTitle").Text == "设置", "Settings did not open.");
        var fields = Get<StackPanel>("SheetBody").Children.OfType<FrameworkElement>().ToArray();
        TextBox TextField(string name) => fields.OfType<TextBox>().Single(x => AutomationProperties.GetName(x) == name);
        TextField("模型接口地址").Text = authority + (responses ? "/v1/responses" : "/v1/chat/completions");
        TextField("模型名称").Text = Model;
        TextField("最多规划轮数").Text = "4";
        fields.OfType<PasswordBox>().Single().Password = Key;
        fields.OfType<CheckBox>().Single(x => Equals(x.Content, "使用 Responses 格式")).IsChecked = responses;
        Click("Accept");
        Check(!HasSheet && State == "设置已保存。", "Could not save the isolated settings.");
        return authority;
    }

    async Task RefuseModelConsent()
    {
        var before = PracticeState();
        string authority = ConfigureModel(false);
        StartTask("consent-denied", model: true, dry: false);
        await Review("允许模型读取此窗口？", authority, Model, "控件名称");
        AssertPractice(before);
        Click("Decline");
        await Finished("任务已取消");
        AssertPractice(before);
    }

    async Task BeginModel(bool responses, string task, bool dry, bool picture = false)
    {
        string authority = ConfigureModel(responses);
        StartTask(task, model: true, dry: dry, picture: picture);
        await Review("允许模型读取此窗口？", authority, Model, picture ? "单窗口画面" : "控件名称");
        Click("Accept");
    }

    async Task ModelLoop(bool responses, string task, string city)
    {
        var before = PracticeState();
        await BeginModel(responses, task, dry: false, picture: requireCapture);
        await Review("确认控件操作", city, "定向发送");
        AssertPractice(before);
        Click("Accept");
        await Review("确认控件操作", "查询", "定向发送");
        AssertPractice((city, before.result));
        Click("Accept");
        await Finished("模型报告完成");
        Check(Log.Contains("模型反馈   已验证 " + city), "Model did not report the observed result.");
        Check(!Log.Contains("已切到前台"), "A model action activated the target.");
        AssertPractice((city, "已查询 " + city));
    }

    async Task RefuseModelAction()
    {
        var before = PracticeState();
        await BeginModel(true, "action-denied", dry: false);
        await Review("确认控件操作", "成都", "定向发送");
        AssertPractice(before);
        Click("Decline");
        await Finished("任务已取消");
        AssertPractice(before);
    }

    async Task ModelDryRun()
    {
        var before = PracticeState();
        await BeginModel(true, "responses-dry", dry: true);
        await Finished("演练结束");
        Check(Log.Contains("已生成下一步，未执行"), "Missing model dry-run entry.");
        AssertPractice(before);
    }

    async Task RejectModelOutput()
    {
        var before = PracticeState();
        await BeginModel(false, "chat-invalid", dry: false);
        await Finished("模型回复无效或不完整");
        AssertPractice(before);
    }

    async Task StopModel()
    {
        var before = PracticeState();
        await BeginModel(false, "chat-stall", dry: false);
        await Until(() => File.Exists("response-started"), "mock to start the partial response");
        await Until(() => State.StartsWith("等待模型", StringComparison.Ordinal), "model wait state");
        Check(!File.Exists("response-closed"), "The mock connection closed before Stop.");
        Check(!HasSheet, "An incomplete response opened an action approval.");
        Click("Stop");
        await Finished("已停止");
        await Until(() => File.Exists("response-closed"), "model cancellation to close the connection");
        AssertPractice(before);
    }

    async Task Observe()
    {
        Toggle("Picture", false);
        // The control-only harness has no user-facing toolbar. The capture
        // pass below also opens the actual + menu on the consumer surface.
        var monitor = panel.StartControlMonitorForTest();
        await Until(() => State.Contains("次读取") && State.Contains("0 次变化"), "initial observation");
        var children = PracticeChildren();
        var edit = children.Single(x => WindowClass(x).Contains(".EDIT."));
        var query = children.Single(x => WindowClass(x).Contains(".BUTTON.") && ControlText(x) == "查询");
        IntPtr result;
        Check(SendMessageTimeout(edit, 0x000C, IntPtr.Zero, "无锡", 0x22, 1000, out result) != IntPtr.Zero &&
            result != IntPtr.Zero, "Could not update the practice input for the observer.");
        Check(SendMessageTimeout(query, 0x00F5, IntPtr.Zero, "", 0x22, 1000, out result) != IntPtr.Zero,
            "Could not invoke the practice query for the observer.");
        AssertPractice(("无锡", "已查询 无锡"));
        await Until(() => State.Contains("1 次变化") &&
            Get<ListBox>("Controls").Items.Cast<object>().Any(x => x.ToString().Contains("已查询 无锡")),
            "the changed practice result in the inspector");
        Click("Stop");
        await Finished("已停止");
        await monitor;
        await Task.Delay(550);
        Check(!Busy && State.StartsWith("已停止", StringComparison.Ordinal), "Observation updated after Stop.");
    }

    async Task ObserveFromMenu()
    {
        // Only enumerate this run's own identity-checked practice child.
        target.Check();
        var settings = Path.Combine(Environment.CurrentDirectory, "monitor-" + Guid.NewGuid().ToString("N"));
        var ui = new PanelUI(false, new LocalStore(settings), true, () => new System.Collections.Generic.List<Target> { target }, true);
        ui.W.WindowStartupLocation = WindowStartupLocation.Manual;
        ui.W.Left = ui.W.Top = -12000;
        ui.W.ShowActivated = ui.W.ShowInTaskbar = false;
        void Press(Button b)
        {
            Check(b.IsVisible && b.IsEnabled, "Unavailable observation button: " + b.Name);
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        string Progress() => ui.Get<TextBlock>("State").Text;
        try
        {
            ui.W.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (ui.Get<Grid>("Shade").IsVisible) Press(ui.Get<Button>("Decline"));
            Check(ui.Get<ComboBox>("Picker").SelectedItem == null && !ui.Get<StackPanel>("Access").IsVisible,
                "Observation must start without picking a window or configuring permissions.");
            Press(ui.Get<Button>("More"));
            Press(ui.Get<Button>("AllTools"));
            var body = ui.Get<StackPanel>("SheetBody");
            var menu = body.Children.OfType<System.Windows.Controls.Primitives.UniformGrid>().Single();
            var watchItem = menu.Children.OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Observe");
            Press(watchItem);
            var stop = ui.Get<Button>("StopWatch");
            await Until(() => stop.IsVisible && ui.Get<Image>("Preview").Source != null, "visible watch preview");
            Check(PanelUI.SameAppWindow(ui.Get<ComboBox>("Picker").SelectedItem as Target, target), "Wrong preview owner.");
            var initial = (System.Windows.Media.Imaging.BitmapSource)ui.Get<Image>("Preview").Source;
            var edit = PracticeChildren().Single(x => WindowClass(x).Contains(".EDIT."));
            Check(SendMessageTimeout(edit, 0x000C, IntPtr.Zero, "太湖", 0x22, 1000, out var result) != IntPtr.Zero &&
                  result != IntPtr.Zero, "Could not update the menu observation fixture.");
            // A live visual stream does not expose input values as control labels.
            // Compare the actual local pixels, and separately check the practice input.
            await Until(() => ui.Get<Image>("Preview").Source is System.Windows.Media.Imaging.BitmapSource next &&
                next != initial && VisualDelta.Compare(initial, next, cancel: default).Changed, "fresh visual observation");
            AssertPractice(("太湖","已查询 无锡"));
            Press(stop);
            await Until(() => !stop.IsVisible && Progress().StartsWith("已停止观察", StringComparison.Ordinal), "stop in preview");
            await Task.Delay(550);
            Check(!stop.IsVisible && Progress().StartsWith("已停止观察", StringComparison.Ordinal), "Observation resumed after stop.");
            AssertPractice(("太湖","已查询 无锡"));
        }
        catch
        {
            Console.Error.WriteLine("Watch menu status: " + Progress());
            throw;
        }
        finally { ui.W.Close(); }
    }

    async Task CloseDuringReview()
    {
        StartTask(Script("成都"), model: false, dry: false);
        await Review("确认本次后台操作", "成都");
        Click("CloseButton");
        Check(!panel.W.IsVisible, "Panel still visible after Close.");
        await Until(() => practice.HasExited, "practice process to close");
    }

    async Task Cleanup()
    {
        if (practice == null)
            return;
        using (practice)
        {
            var timer = Stopwatch.StartNew();
            while (!practice.HasExited && timer.ElapsedMilliseconds < 2000)
                await Task.Delay(25);
            // The launcher's job reaps any hung child, including one created before target selection.
        }
    }

    // Read the fixture directly as an independent oracle, after checking process and HWND ownership.
    IntPtr[] PracticeChildren()
    {
        Check(practice != null && !practice.HasExited && practice.StartTime.ToUniversalTime().Ticks == target.Start,
            "Practice process is gone or its identity changed.");
        Check(GetWindowThreadProcessId(target.H, out int owner) != 0 && owner == practice.Id,
            "Practice window ownership changed.");
        var children = new System.Collections.Generic.List<IntPtr>();
        for (IntPtr child = FindWindowEx(target.H, IntPtr.Zero, null, null); child != IntPtr.Zero;
            child = FindWindowEx(target.H, child, null, null))
        {
            Check(GetWindowThreadProcessId(child, out owner) != 0 && owner == practice.Id,
                "Practice child ownership changed.");
            children.Add(child);
        }
        return children.ToArray();
    }

    (string field, string result) PracticeState()
    {
        var children = PracticeChildren();
        var edit = children.Single(x => WindowClass(x).Contains(".EDIT."));
        var result = children.Where(x => WindowClass(x).Contains(".STATIC.")).Select(ControlText)
            .Single(x => x == "等待查询" || x == "请填写目的地" || x.StartsWith("已查询 ", StringComparison.Ordinal));
        return (ControlText(edit), result);
    }

    void AssertPractice((string field, string result) expected)
    {
        var actual = PracticeState();
        Check(actual.Equals(expected), "Practice expected " + expected + ", got " + actual + ".");
    }

    static string WindowClass(IntPtr window)
    {
        var value = new StringBuilder(256);
        Check(GetClassName(window, value, value.Capacity) != 0, "Reading practice control class failed.");
        return value.ToString();
    }

    static string ControlText(IntPtr window)
    {
        var value = new StringBuilder(256);
        Check(SendMessageTimeout(window, 0x000D, new IntPtr(value.Capacity), value, 0x22, 1000, out _) != IntPtr.Zero,
            "Reading practice control text failed.");
        return value.ToString();
    }

    static bool IsPrivateDesktop()
    {
        var expected = Environment.GetEnvironmentVariable(DesktopVariable);
        if (expected == null || !expected.StartsWith(DesktopPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(expected.Substring(DesktopPrefix.Length), "N", out _))
            return false;
        var name = new StringBuilder(256);
        return GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, 512, out _) &&
            expected == name.ToString();
    }

    static int Launch(string[] options)
    {
        // WGC requires the interactive desktop. Capture runs are still restricted to the job's own
        // fresh practice child and use a dedicated store with no system window enumeration.
        bool capture = options.Contains("--require-capture");
        string name = capture ? null : DesktopPrefix + Guid.NewGuid().ToString("N");
        IntPtr desktop = capture ? IntPtr.Zero : CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        if (!capture && desktop == IntPtr.Zero)
            throw new Win32Exception();
        IntPtr job = IntPtr.Zero;
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                throw new Win32Exception();
            var limits = new JobLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JobLimits))))
                throw new Win32Exception();
            Environment.SetEnvironmentVariable(DesktopVariable, name ?? "capture");
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf(typeof(StartupInfo)),
                Desktop = name,
                Flags = 0x100,
                Input = GetStdHandle(-10),
                Output = GetStdHandle(-11),
                Error = GetStdHandle(-12)
            };
            string exe;
            using (var self = Process.GetCurrentProcess())
                exe = self.MainModule.FileName;
            var command = new StringBuilder("\"" + exe + "\" --panel " + string.Join(" ", options));
            if (!CreateProcess(exe, command, IntPtr.Zero, IntPtr.Zero, true, 4, IntPtr.Zero, null, ref startup, out var child))
                throw new Win32Exception();
            try
            {
                if (!AssignProcessToJobObject(job, child.Process))
                {
                    var problem = new Win32Exception();
                    TerminateProcess(child.Process, 1);
                    throw problem;
                }
                if (ResumeThread(child.Thread) == uint.MaxValue)
                    throw new Win32Exception();
                Check(WaitForSingleObject(child.Process, 100000) == 0, "Panel exceeded its process deadline.");
                if (!GetExitCodeProcess(child.Process, out int exit))
                    throw new Win32Exception();
                return exit;
            }
            finally
            {
                CloseHandle(child.Thread);
                CloseHandle(child.Process);
            }
        }
        finally
        {
            if (job != IntPtr.Zero)
                CloseHandle(job);
            if (desktop != IntPtr.Zero)
                CloseDesktop(desktop);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharWidth, CharHeight, Fill, Flags;
        public short Show, Count;
        public IntPtr Bytes, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr WorkingSetMin, WorkingSetMax;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int max, out int size);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr window, StringBuilder value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, StringBuilder text, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string text, uint flags, uint ms, out IntPtr result);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateJobObject(IntPtr security, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string app, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process, uint exit);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr process, out int exit);
}

sealed partial class PanelUI
{
    internal Task StartControlMonitorForTest() => Watch();
}
