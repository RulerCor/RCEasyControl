using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Forms = System.Windows.Forms;

internal static class DirectRequestChecks
{
    const string Model = "direct-request-fixture";
    const string ReadCurrent = "请读出当前应用的校验文字。";
    const string UnknownApp = "未打开的星图工具";
    const string UnknownRequest = "请在「" + UnknownApp + "」里读出校验文字。";
    const string AccessTitle = "允许查看窗口并开始任务？";
    const string EditorApp = "DirectFixtureEditor";
    const string ReaderApp = "DirectFixtureReader";
    const int WaitMs = 4500;
    static readonly string[] Titles = { "试验文档甲号", "试验文档乙号", "试验文档丙号" };
    static readonly string[] Marks = { "甲窗校验橙色四一", "乙窗校验蓝色五二", "丙窗校验绿色六三" };

    [STAThread]
    static int Main(string[] args)
    {
        var desktop = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop,
                desktop.Capacity * sizeof(char), out _) ||
            !desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("DirectRequestChecks 必须由 PrivateRun 在隔离桌面运行。");
            return 2;
        }

        if (args.Length == 2 && args[0] == "--fixture" &&
            int.TryParse(args[1], out int index) && index >= 0 && index < Titles.Length)
        {
            using var form = new FixtureForm
            {
                Text = Titles[index], Width = 350, Height = 150, ShowInTaskbar = false
            };
            form.Controls.Add(new Forms.Label
            {
                Text = Marks[index], AccessibleName = Marks[index], AutoSize = true, Left = 15, Top = 18
            });
            form.Shown += (_, __) => Console.WriteLine(form.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
            Forms.Application.Run(form);
            return 0;
        }
        if (args.Length != 0) return 2;

        foreach (string suffix in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            SetModelEnvironment(suffix, null);
        SetModelEnvironment("MODEL", Model);
        Console.OutputEncoding = Encoding.UTF8;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, __) =>
        {
            int exit = 1;
            try { exit = await Run(); }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { app.Shutdown(exit); }
        };
        return app.Run();
    }

    static async Task<int> Run()
    {
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "direct-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string executable = typeof(DirectRequestChecks).Assembly.Location;
            string editor = Path.Combine(root, EditorApp + ".exe");
            string reader = Path.Combine(root, ReaderApp + ".exe");
            File.Copy(executable, editor);
            File.Copy(executable, reader);
            using var a = await Fixture.Open(editor, 0);
            using var b = await Fixture.Open(reader, 1);
            using var c = await Fixture.Open(reader, 2);
            var checks = new (string Name, Func<Rig, Task> Run)[]
            {
                ("未选窗时使用提交瞬间的当前应用，确认前只发送文字", ActiveAtSubmit),
                ("拒绝首个应用授权后没有新增模型请求", DenyFirstAccess),
                ("指定应用优先，切换应用需要重新授权", SwitchApp),
                ("找不到模型提取的应用名时拒绝回退", UnknownModelName),
                ("未提取的显式未知应用名仍须拒绝回退", UnknownWithoutHint),
                ("没有目标时可打字问答并打开任务库", AnswerAndFeature),
                ("保留澄清前的要求，完成后不再发送", Clarification),
                ("停止或修改草稿后丢弃迟到的判断", CancelAndEdit),
                ("自动绑定后开启持续对话时重新取得窗口授权", EnterAutomaticRoom),
                ("同名应用先选择具体窗口，再确认访问", AmbiguousApps),
                ("同名应用可用文字澄清，选择本身不等于确认", TypedChoice),
                ("选择已关闭的候选不会开始任务", StaleChoice)
            };
            int passed = 0;
            foreach (var check in checks)
            {
                try
                {
                    using (var rig = new Rig(root, a, b, c))
                        await check.Run(rig);
                    passed++;
                    Console.WriteLine("通过 " + check.Name);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("失败 " + check.Name + Environment.NewLine + error);
                }
            }
            using var self = Process.GetCurrentProcess();
            bool nativeCapture = self.Modules.Cast<ProcessModule>().Any(m =>
                m.ModuleName.Equals("RCEasyControl.Capture.dll", StringComparison.OrdinalIgnoreCase) ||
                m.ModuleName.Equals("RCEasyControl.Graphics.dll", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine("DirectRequestChecks {0}/{1}，加载原生采集模块 {2}", passed, checks.Length, nativeCapture ? "是" : "否");
            return passed == checks.Length && !nativeCapture ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task ActiveAtSubmit(Rig rig)
    {
        rig.Submit(ReadCurrent);
        var route = await rig.ModelServer.Next();
        route.CheckRoute(ReadCurrent);
        Must(rig.Target == null && !rig.InSheet && rig.Panel.DirectCheckFrame == null,
            "判断文字时提前绑定、读取或要求授权");
        // 注入枚举的第一项模拟活动窗口。模型等待期间切换活动窗口。
        rig.Candidates(rig.B, rig.A);
        route.Reply(new { op = "act", text = "" });
        await rig.Access(rig.A, 1);
        await rig.AllowAndRead(rig.A, ReadCurrent);
    }

    static async Task DenyFirstAccess(Rig rig)
    {
        await rig.Route(ReadCurrent, "act");
        await rig.Access(rig.A, 1);
        rig.Click("Decline");
        await Until(() => !rig.Working && !rig.InSheet, "拒绝后仍在等待任务结束");
        await rig.Quiet(1);
        Must(rig.Panel.DirectCheckFrame == null && !rig.Panel.DirectCheckGrant,
            "拒绝后仍读取了目标窗口或保留授权");
    }

    static async Task SwitchApp(Rig rig)
    {
        await rig.Route(ReadCurrent, "act");
        await rig.Access(rig.A, 1);
        Must(rig.SheetText.Contains("3 分钟"),"未说明同一应用的持续授权范围");
        await rig.AllowAndRead(rig.A, ReadCurrent);
        Must(rig.Panel.DirectCheckGrant, "第一应用的连续授权未生效");

        string name = rig.B.Target.Exe;
        string words = "请在「" + name + "」里读出校验文字。";
        await rig.Route(words, "act", app: name);
        await rig.Access(rig.B, 3);
        Must(!rig.Panel.DirectCheckGrant, "切换后仍持有上一应用的连续授权");
        await rig.AllowAndRead(rig.B, words);

        string localHint = "请在「" + rig.B.Target.Exe + "」里读出校验文字。";
        await rig.Route(localHint, "act");
        var next = await rig.ModelServer.Next();
        Must(!rig.InSheet && PanelUI.SameAppWindow(rig.Target,rig.B.Target), "同窗续问不应要求重新选择或申请授权");
        next.CompletePlan(localHint,rig.B.Mark);
        await Until(() => !rig.Working && rig.Answer == rig.B.Mark, "自动匹配续问没有完成");
    }

    static Task UnknownModelName(Rig rig) => RefuseUnknown(rig, UnknownApp);
    static Task UnknownWithoutHint(Rig rig) => RefuseUnknown(rig, "");

    static async Task RefuseUnknown(Rig rig, string app)
    {
        await rig.Route(UnknownRequest, "act", app: app);
        await Until(() => rig.InSheet || !rig.Working, "未知应用判断未结束");
        Must(!rig.InSheet && rig.Target == null &&
            (app.Length == 0 ? rig.Answer.Length > 0 : rig.Answer.Contains(UnknownApp)),
            "未找到显式指定的应用时应请用户确认，实际面板为「" +
            (rig.InSheet ? rig.SheetTitle : rig.Answer) + "」");
        Must(rig.Panel.DirectCheckFrame == null, "未知应用判断读取了当前窗口");
        await rig.Quiet(1);
    }

    static async Task Clarification(Rig rig)
    {
        const string start = "我想看一下那个", detail = "是当前应用的提示";
        await rig.Route(start,"ask","想看什么？");
        await Until(() => !rig.Working && rig.Answer == "想看什么？","澄清问题");
        rig.Submit(detail);
        var reply = await rig.ModelServer.Next();
        reply.CheckRoute(detail,start);
        reply.Reply(new { op = "follow", text = "" });
        await rig.Access(rig.A,2);
        Must(rig.SheetText.Contains(start) && rig.SheetText.Contains(detail), "澄清未提交原问题供核对");
        rig.Click("Decline");
        await Until(() => !rig.InSheet && !rig.Working,"取消后续");
        await rig.Route("两加三是多少？","answer","五");
        await Until(() => rig.Answer == "五","取消后新答复");
        await rig.Quiet(3);
    }

    static async Task AnswerAndFeature(Rig rig)
    {
        rig.Candidates();
        const string answer = "春分过后白昼还会变长。";
        await rig.Route("春分过后，白昼还会变长吗？", "answer", answer);
        await Until(() => !rig.Working && rig.Answer == answer, "未显示无窗口问答");
        Must(rig.Editor.Text.Length == 0 && !rig.InSheet, "直接回复后草稿未清空或出现了授权页");
        await rig.Route("打开任务库。", "feature", "library");
        await Until(() => rig.InSheet && rig.SheetTitle == "任务库", "未打开助手的任务库");
        Must(rig.Editor.Text.Length == 0 && rig.Target == null && rig.Panel.DirectCheckFrame == null,
            "文字问答或打开内置功能时绑定、读取了目标窗口或保留草稿");
        await rig.Quiet(2);
    }

    static async Task CancelAndEdit(Rig rig)
    {
        async Task LateRoute(Action change, bool mustCancel)
        {
            var decision = new TaskCompletionSource<ListeningIntent>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observed = default;
            rig.Panel.TextDecision = (_, words, prior, busy, token) =>
            {
                Must(words == ReadCurrent && prior.Length == 0 && !busy, "迟到判断的测试输入不正确");
                observed = token;
                return decision.Task;
            };
            rig.Editor.Text = ReadCurrent;
            var pending = rig.Panel.Local(false, false);
            Must(observed.CanBeCanceled && rig.Working, "未进入可取消的文字判断");
            change();
            Must(!mustCancel || observed.IsCancellationRequested, "停止后未取消文字判断");
            decision.SetResult(new ListeningIntent("act"));
            await Until(() => pending.IsCompleted, "迟到的模型判断未退出");
            await pending;
            Must(!rig.Working && !rig.InSheet && rig.Target == null && rig.Panel.DirectCheckFrame == null,
                "迟到判断绑定了目标、显示了授权或读取了窗口");
            await rig.Quiet(0);
        }

        await LateRoute(() => rig.Click("Stop"), true);
        const string replacement = "这是一段新的草稿。";
        await LateRoute(() => rig.Editor.Text = replacement, false);
        Must(rig.Editor.Text == replacement, "迟到判断清空了新草稿");
    }

    static async Task EnterAutomaticRoom(Rig rig)
    {
        await rig.Route(ReadCurrent, "act");
        await rig.Access(rig.A, 1);
        Must(rig.SheetText.Contains("3 分钟"),"未说明同一应用的持续授权范围");
        await rig.AllowAndRead(rig.A, ReadCurrent);

        var input = new FakeInput();
        rig.Panel.OpenRoomInput = _ => input;
        rig.Click("HandsFree");
        Must(rig.InSheet && rig.SheetTitle == "开始持续对话？" &&
            !rig.SheetText.Contains(rig.A.Target.Title), "自动绑定的窗口被当成手动选择写入收音授权");
        await rig.Quiet(2);
        rig.Click("Accept");
        await Until(() => rig.Panel.DirectCheckRoomListening, "模拟收音未进入持续对话");
        Must(rig.Target == null && !rig.Panel.DirectCheckGrant, "持续对话继承了自动绑定窗口的授权");

        await rig.Route(ReadCurrent, "act");
        await rig.Access(rig.A, 3);
        rig.Click("Decline");
        await Until(() => !rig.Working && !rig.InSheet, "持续对话拒绝授权后没有返回");
        await rig.Quiet(3);
        rig.Click("HandsFree");
        await Until(() => input.Disposed, "模拟收音未释放");
    }

    static async Task AmbiguousApps(Rig rig)
    {
        string words = await ShowChoices(rig);
        Click(rig.SheetItem<Button>("UseApp2"));
        await rig.Access(rig.C, 1);
        await rig.AllowAndRead(rig.C, words);
    }

    static async Task TypedChoice(Rig rig)
    {
        var words = await ShowChoices(rig);
        var edit = rig.SheetItem<TextBox>("ChooseByName");
        edit.Text = "第八个";
        rig.Click("Accept");
        Must(rig.InSheet && rig.Target == null,"无效序号不得绑定应用");
        edit.Text = "第二个";
        rig.Click("Accept");
        await rig.Access(rig.C, 1);
        await rig.AllowAndRead(rig.C, words);
    }

    static async Task StaleChoice(Rig rig)
    {
        string words = await ShowChoices(rig);
        var stale = rig.SheetItem<Button>("UseApp2");
        rig.C.Dispose();
        Click(stale);
        Must(rig.Target == null && !rig.InSheet && rig.State.Contains("已关闭"),
            "选择已关闭的候选仍启动了窗口任务");
        await rig.Quiet(1);

        await rig.Route(words, "act", app: rig.B.Target.Exe);
        await rig.Access(rig.B, 2);
        await rig.AllowAndRead(rig.B, words);
    }

    static async Task<string> ShowChoices(Rig rig)
    {
        rig.Candidates(rig.A, rig.B, rig.C);
        string name = rig.B.Target.Exe;
        string words = "请在「" + name + "」里读出校验文字。";
        await rig.Route(words, "act", app: name);
        await Until(() => rig.InSheet && rig.SheetTitle == "在哪个应用里做？", "同名应用未提示选择");
        var first = rig.SheetItem<Button>("UseApp1");
        var second = rig.SheetItem<Button>("UseApp2");
        Must(rig.Target == null && Equals(first.ToolTip, rig.B.Target.ToString()) &&
            Equals(second.ToolTip, rig.C.Target.ToString()), "同名选择项不正确或选择前已绑定窗口");
        await rig.Quiet(1);
        return words;
    }

    static void SetModelEnvironment(string suffix, string value) =>
        Environment.SetEnvironmentVariable("RCEASYCONTROL_" + suffix, value, EnvironmentVariableTarget.Process);

    static async Task Until(Func<bool> condition, string message)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.ElapsedMilliseconds >= WaitMs) throw new TimeoutException(message);
            await Task.Delay(15);
        }
    }

    static void Must(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    static void Click(Button button)
    {
        Must(button.IsVisible && button.IsEnabled, "按钮不可用 " + button.Name + " " + AutomationProperties.GetAutomationId(button));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);

    sealed class FixtureForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    sealed class Fixture : IDisposable
    {
        Process process;
        internal Target Target { get; private set; }
        internal string Mark { get; private set; }

        internal static async Task<Fixture> Open(string executable, int index)
        {
            var fixture = new Fixture();
            try
            {
                fixture.process = Process.Start(new ProcessStartInfo(executable, "--fixture " + index)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
                });
                var line = fixture.process.StandardOutput.ReadLineAsync();
                await Until(() => line.IsCompleted, "自造窗没有回报句柄");
                Must(long.TryParse(await line, NumberStyles.Integer, CultureInfo.InvariantCulture, out long handle) &&
                    handle != 0, "自造窗没有有效句柄");
                int pid = fixture.process.Id;
                fixture.Target = new Target
                {
                    H = new IntPtr(handle), Pid = pid, Start = Native.Start(pid),
                    Exe = Path.GetFileNameWithoutExtension(executable), Title = Titles[index]
                };
                fixture.Target.Check();
                fixture.Mark = Marks[index];
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (process == null) return;
            using var child = process;
            process = null;
            if (!child.HasExited) child.Kill();
            Must(child.WaitForExit(1500), "自造窗进程没有退出");
        }
    }

    sealed class FakeInput : PilotVoice.IContinuousRecognitionSession
    {
        internal volatile bool Disposed;
        public PilotVoice.InputMeter Meter { private get; set; }
        public bool StartContinuous(Action<string> segment, Func<bool> canStart, Action<Exception> completed) => canStart();
        public void Finish() { }
        public Task StopContinuousAsync() => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    sealed class Rig : IDisposable
    {
        internal readonly PanelUI Panel;
        internal readonly Loopback ModelServer;
        internal readonly Fixture A, B, C;
        Target[] windows;
        internal bool Working => Panel.DirectCheckWorking;
        internal bool InSheet => Panel.Get<Grid>("Shade").Visibility == Visibility.Visible;
        internal string SheetTitle => Panel.Get<TextBlock>("SheetTitle").Text;
        internal string SheetText => string.Join("\n", Panel.Get<StackPanel>("SheetBody").Children.OfType<TextBlock>().Select(t => t.Text));
        internal string Answer => Panel.Get<TextBox>("AnswerText").Text;
        internal string State => Panel.Get<TextBlock>("State").Text;
        internal TextBox Editor => Panel.Get<TextBox>("Input");
        internal Target Target => Panel.Get<ComboBox>("Picker").SelectedItem as Target;

        internal Rig(string root, Fixture a, Fixture b, Fixture c)
        {
            A = a;
            B = b;
            C = c;
            Candidates(a, b);
            ModelServer = new Loopback();
            try
            {
                // 未创建的测试设置目录使连接只从当前进程读取，无需保存或解密设置。
                SetModelEnvironment("URL", ModelServer.Url);
                var store = new LocalStore(Path.Combine(root, Guid.NewGuid().ToString("N")));
                Panel = new PanelUI(false, store, true, () => Volatile.Read(ref windows).ToList(), true);
                Panel.DirectCheckPreferences();
                Panel.OpenRoomInput = _ => throw new InvalidOperationException("用例未注入模拟收音。");
                string[] capabilities = { "Picture", "Ocr", "Points" };
                Must(capabilities.All(key => Panel.Get<CheckBox>(key).IsChecked == true),
                    "消费者模式应默认开启画面、文字识别和画面操作");
                // 私有桌面上的回归只检查后台控件，不调用窗口采集。
                foreach (var key in capabilities.Reverse())
                    Panel.Get<CheckBox>(key).IsChecked = false;
                Panel.Get<RadioButton>("Silent").IsChecked = true;
                Must(Panel.Get<CheckBox>("Strict").IsChecked == true, "必须使用后台控件路线");
                Panel.W.ShowInTaskbar = false;
                Panel.W.ShowActivated = false;
                Panel.W.Show();
                Must(Target == null, "用例必须从没有手选窗口开始");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Candidates(params Fixture[] fixtures) =>
            Volatile.Write(ref windows, fixtures.Select(f => f.Target).ToArray());

        internal void Click(string name) => DirectRequestChecks.Click(Panel.Get<Button>(name));

        internal T SheetItem<T>(string id) where T : FrameworkElement =>
            Panel.Get<StackPanel>("SheetBody").Children.OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

        internal void Submit(string text)
        {
            Editor.Text = text;
            Click("Run");
        }

        internal async Task Route(string words, string kind, string text = "", string app = "")
        {
            Submit(words);
            var exchange = await ModelServer.Next();
            exchange.CheckRoute(words);
            exchange.Reply(app.Length == 0 ? (object)new { op = kind, text } : new { op = kind, text, app });
        }

        internal async Task Access(Fixture expected, int calls)
        {
            await Until(() => InSheet && SheetTitle == AccessTitle, "未显示应用授权，当前状态为 " + State);
            Must(PanelUI.SameAppWindow(Target, expected.Target) && SheetText.Contains(expected.Target.Title),
                "授权的应用与预期不符，应为 " + expected.Target.Title);
            Must(Panel.DirectCheckFrame == null && !Marks.Any(SheetText.Contains),
                "同意前已读取窗口内容");
            await Quiet(calls);
        }

        internal async Task AllowAndRead(Fixture expected, string words)
        {
            Click("Accept");
            var exchange = await ModelServer.Next();
            exchange.CompletePlan(words, expected.Mark);
            await Until(() => !Working && Answer == expected.Mark, "未回显获授权窗口的校验文字，当前状态为 " + State);
        }

        internal async Task Quiet(int calls)
        {
            await Task.Delay(120);
            ModelServer.CheckErrors();
            Must(ModelServer.Count == calls, "回环收到意外请求，预期 " + calls + " 次，实际 " + ModelServer.Count + " 次");
        }

        public void Dispose()
        {
            try { Panel?.W.Close(); }
            finally
            {
                SetModelEnvironment("URL", null);
                ModelServer.Dispose();
            }
        }
    }

    sealed class Loopback : IDisposable
    {
        const string RoutePath = "/v1/chat/completions";
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly ConcurrentQueue<Exchange> unread = new ConcurrentQueue<Exchange>();
        readonly ConcurrentBag<Exchange> exchanges = new ConcurrentBag<Exchange>();
        readonly ConcurrentBag<Task> handlers = new ConcurrentBag<Task>();
        readonly ConcurrentQueue<Exception> errors = new ConcurrentQueue<Exception>();
        readonly Task accepting;
        volatile bool closed;
        int count;
        internal readonly string Url;
        internal int Count => Volatile.Read(ref count);

        internal Loopback()
        {
            listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture) + RoutePath;
            accepting = Accept();
        }

        async Task Accept()
        {
            while (!closed)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (SocketException) when (closed) { break; }
                catch (ObjectDisposedException) when (closed) { break; }
                Interlocked.Increment(ref count);
                handlers.Add(Task.Run(() => Serve(client)));
            }
        }

        async Task Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = client.SendTimeout = 2000;
                    using var stream = client.GetStream();
                    using var input = new BufferedStream(stream, 4096);
                    var exchange = new Exchange(ReadRequest(input, stream));
                    exchanges.Add(exchange);
                    if (closed) exchange.Response.TrySetCanceled();
                    unread.Enqueue(exchange);
                    var bytes = Encoding.UTF8.GetBytes(await exchange.Response.Task.ConfigureAwait(false));
                    WriteAscii(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\n" +
                        "Content-Length: " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n");
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
            catch (OperationCanceledException) when (closed) { }
            catch (IOException) when (closed) { }
            catch (Exception error) { errors.Enqueue(error); }
        }

        internal async Task<Exchange> Next()
        {
            await Until(() => !unread.IsEmpty || !errors.IsEmpty, "回环模型没有收到预期请求");
            CheckErrors();
            Must(unread.TryDequeue(out var exchange), "回环请求缺失");
            return exchange;
        }

        internal void CheckErrors()
        {
            if (errors.TryDequeue(out var error)) throw new InvalidOperationException("本机回环收到了无效请求", error);
        }

        static string ReadRequest(Stream input, Stream output)
        {
            Must(ReadLine(input) == "POST " + RoutePath + " HTTP/1.1", "回环请求方法或路径错误");
            int size = -1;
            bool expectContinue = false;
            for (int i = 0; ; i++)
            {
                Must(i < 32, "回环请求头过多");
                var line = ReadLine(input);
                if (line.Length == 0) break;
                int split = line.IndexOf(':');
                Must(split > 0, "回环请求头格式错误");
                string name = line.Substring(0, split).ToLowerInvariant();
                string value = line.Substring(split + 1).Trim();
                Must(name != "authorization" && name != "proxy-authorization" && name != "transfer-encoding",
                    "假模型只接受无凭据的固定长度请求");
                if (name == "content-length")
                    Must(size == -1 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size),
                        "回环请求长度无效");
                if (name == "expect") expectContinue = value.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
            }
            Must(size > 0 && size <= 65536, "回环请求体长度超出范围");
            if (expectContinue) WriteAscii(output, "HTTP/1.1 100 Continue\r\n\r\n");
            var bytes = new byte[size];
            for (int offset = 0; offset < size;)
            {
                int read = input.Read(bytes, offset, size - offset);
                Must(read > 0, "回环请求体不完整");
                offset += read;
            }
            return Encoding.UTF8.GetString(bytes);
        }

        static string ReadLine(Stream input)
        {
            var line = new StringBuilder();
            while (line.Length < 2048)
            {
                int next = input.ReadByte();
                Must(next >= 0, "回环请求头不完整");
                if (next == '\r')
                {
                    Must(input.ReadByte() == '\n', "回环请求头换行错误");
                    return line.ToString();
                }
                line.Append((char)next);
            }
            throw new InvalidOperationException("回环请求头行过长");
        }

        static void WriteAscii(Stream output, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            output.Write(bytes, 0, bytes.Length);
        }

        public void Dispose()
        {
            closed = true;
            listener.Stop();
            Must(accepting.Wait(1000), "回环监听没有退出");
            foreach (var exchange in exchanges) exchange.Response.TrySetCanceled();
            Must(Task.WaitAll(handlers.ToArray(), 2500), "回环连接没有退出");
            CheckErrors();
        }
    }

    sealed class Exchange
    {
        internal readonly TaskCompletionSource<string> Response =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Map body;
        readonly object content;
        readonly string policy;

        internal Exchange(string json)
        {
            body = Json.Codec().Deserialize<Map>(json);
            var messages = ((IList)body["messages"]).Cast<Map>().ToArray();
            Must(Equals(body["model"], Model) && Equals(body["stream"], false) && messages.Length == 2 &&
                Equals(messages[0]["role"], "system") && Equals(messages[1]["role"], "user"),
                "回环模型标识或消息结构不正确");
            policy = (string)messages[0]["content"];
            content = messages[1]["content"];
        }

        internal void CheckRoute(string words, string prior = null)
        {
            Must(content is string && body.Count == 3, "文字路由提交了额外字段或多媒体");
            var payload = Json.Codec().Deserialize<Map>((string)content);
            Must(payload.Count == 3 && Equals(payload["request"], words) && Equals(payload["operating"], false) &&
                ((IList)payload["prior_requests"]).Count == (prior == null ? 0 : 1) &&
                (prior == null || Equals(((IList)payload["prior_requests"])[0], prior)), "文字路由的原话或历史不匹配");
            string wire = Json.Dump(body);
            Must(!Titles.Concat(Marks).Any(wire.Contains) &&
                !policy.Contains(EditorApp) && !policy.Contains(ReaderApp),
                "文字路由泄漏了应用列表、窗口标题或控件文字");
        }

        internal void CompletePlan(string words, string mark)
        {
            var part = ((IList)content).Cast<Map>().Single();
            Must(Equals(part["type"], "text"), "控件规划提交了非文本内容");
            var payload = Json.Codec().Deserialize<Map>((string)part["text"]);
            var window = (Map)payload["window"];
            var rows = ((IList)window["items"]).Cast<Map>().ToArray();
            Must(Equals(payload["task"], words) && ((IList)payload["history"]).Count == 0,
                "窗口任务的原话或历史不正确");
            Must(window["picture"] == null && Equals(window["ocr"], "") && Equals(window["background_only"], true) &&
                Guid.TryParseExact((string)window["token"], "N", out _), "没有收到获授权窗口的后台控件快照");
            Must(rows.Any(row => Equals(row["name"], mark)) &&
                !Marks.Where(other => other != mark).Any(other => rows.Any(row => Equals(row["name"], other))),
                "快照未包含预期校验文字，或包含其他窗口的内容。实际 " + string.Join("、", rows.Select(row => row["name"])));
            Reply(new { op = "done", id = 0, text = mark, token = (string)window["token"] });
        }

        internal void Reply(object intent)
        {
            var message = new { content = Json.Dump(intent) };
            Must(Response.TrySetResult(Json.Dump(new { choices = new[] { new { message } } })), "重复回复模型请求");
        }
    }
}

sealed partial class PanelUI
{
    internal bool DirectCheckWorking => working;
    internal Frame DirectCheckFrame => displayed;
    internal bool DirectCheckGrant => grant != null;
    internal bool DirectCheckRoomListening => room?.Listening == true;
    internal void DirectCheckPreferences()
    {
        prefs.HideBubbles = true;
        prefs.ReduceMotion = true;
    }
}
