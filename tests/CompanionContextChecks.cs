using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

static class CompanionContextChecks
{
    const string First = "请指出夹具中的查看按钮。";
    const string Next = "改为点击刚才提到的按钮一次。";
    const string PrivateOutput = "夹具模型回复样本丙";
    const string ButtonName = "查看样本";
    const string Done = "done", Pause = "stop";
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(6);

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var name = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("请用 PrivateRun 启动隔离测试。");
            return 2;
        }
        Forms.WindowsFormsSynchronizationContext.AutoInstall = false;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            int failed = 0;
            var cases = new (string Name, Func<Task> Run)[]
            {
                ("绑定、最近三轮、短文字、到期和迟到完成", ContextState),
                ("指代只在明确沿用后进入模型授权，不能沿用听写或粘贴", ExplicitContinuation),
                ("引导后修改要求，完整预览与逐步确认", GuideThenAction),
                ("批准后只投递一次后台动作，动作摘要不续接", ApproveBackgroundAction),
                ("逐次选择沿用，取消后从新要求开始", SingleUse),
                ("切换窗口、模式、模型、服务与共享范围", ScopeChanges),
                ("停止、收起、关闭目标和窗口", Lifecycle),
                ("授权拒绝、授权撤回和模型失败", DenialsAndFailure),
                ("听写和粘贴来源不进入后续请求", DraftSources)
            };
            foreach (var test in cases)
            {
                try
                {
                    await test.Run();
                    Console.WriteLine("通过 " + test.Name);
                }
                catch (Exception error) { failed++; Console.Error.WriteLine("失败 " + test.Name + "\n" + error); }
            }
            Console.WriteLine("CompanionContextChecks {0}/{1}", cases.Length - failed, cases.Length);
            app.Shutdown(failed == 0 ? 0 : 1);
        }));
        return app.Run();
    }

    static Task ContextState()
    {
        var context = new CompanionContext();
        var target = new Target { H = new IntPtr(42), Pid = 3, Start = 5 };
        var model = new ModelOptions { Url = "http://127.0.0.1:1234/test", Model = "夹具模型", Key = "fixture-key" };
        var first = context.Begin(target, model, 0, First, true, 0);
        Must(!context.HasHistory && first.Prior.Count == 0, "请求完成前已有历史");
        context.Complete(first, true, 1);
        var another = new CompanionContext();
        another.Toggle();
        Must(!another.HasHistory && !another.Armed, "另一个浮窗取到了同一目标的历史");
        for (int i = 2; i <= 5; i++)
        {
            context.Toggle();
            var continuation = context.Begin(target, model, 0, "改用设置项 " + i, true, i);
            Must(continuation.Prior.Count == Math.Min(i - 1, 3) && !context.Armed, "轮数错误或沿用未消费");
            context.Complete(continuation, true, i);
        }
        context.Toggle();
        Must(!context.Preview.Contains(First) && context.Preview.Contains("设置项 3") && context.Preview.Contains("设置项 5"), "最近三轮保留或顺序错误");
        Must(context.Begin(target, model, 0, "改用设置项 5", true, 8) == null, "旧要求可原样作为新要求");
        Must(context.Begin(target, model, 0, Next, true, 180001) == null, "会话到期后仍可续接");
        Must(!context.Matches(new Target { H = target.H, Pid = target.Pid, Start = target.Start }, model, 0, 6), "更换目标对象仍通过");
        var changed = new ModelOptions { Url = model.Url, Model = model.Model, Key = model.Key, Responses = true };
        Must(!context.Matches(target, changed, 0, 6) && !context.Matches(target, model, 1, 6), "协议或权限改变仍通过");
        changed.Responses = false;
        changed.Key = "second-fixture-key";
        Must(!context.Matches(target, changed, 0, 6), "更换凭据仍通过");
        context.Clear();
        context.Complete(first, true, 7);
        Must(!context.HasHistory && !context.IsBound, "已清除的任务重新写入");
        foreach (string text in new[] { new string('甲', 321), "模拟邮箱 demo@example.invalid", "密码：示例", "值 " + model.Key, "甲\u202e乙", "甲\ud800" })
        {
            var turn = context.Begin(target, model, 0, text, true, 1);
            context.Complete(turn, true, 2);
            Must(!context.HasHistory, "未经校验的短文本进入历史");
        }
        return Task.CompletedTask;
    }

    static async Task ExplicitContinuation()
    {
        using var rig = new Rig();
        const string reference = "请帮我点它。";
        await rig.Seed();
        rig.Editor.Text = reference;
        Click(rig.Action);
        Must(!rig.InSheet && rig.Server.Received.Length == 1 && rig.Clicks == 0, "未主动沿用时接受了指代");
        Click(rig.Continue);
        await rig.Review(reference);
        Must(rig.ReviewText.Contains(First) && rig.ReviewText.Contains(reference) &&
            rig.Server.Received.Length == 1 && rig.Clicks == 0, "确认前缺少沿用内容或已外发");
        Click(rig.Button("Decline"));
        await rig.Idle();
        Must(rig.Server.Received.Length == 1 && !rig.Continue.IsVisible && rig.Clicks == 0, "拒绝指代后仍外发、执行或保留上下文");

        await rig.Seed();
        Click(rig.Continue);
        rig.Editor.RaiseEvent(new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, Next), false, DataFormats.UnicodeText));
        rig.Editor.Text = Next;
        Click(rig.Action);
        Must(!rig.InSheet && rig.Server.Received.Length == 2 && rig.Clicks == 0, "粘贴指代绕过沿用来源检查");
        rig.Reopen();
        await rig.Seed();
        Click(rig.Continue);
        rig.Panel.AdoptFixtureSpeech(reference);
        Click(rig.Action);
        Must(!rig.InSheet && rig.Server.Received.Length == 3 && rig.Clicks == 0, "听写指代绕过沿用来源检查");
    }

    static async Task GuideThenAction()
    {
        using var rig = new Rig();
        rig.Server.Propose("guide");
        await rig.Review(First, true);
        Must(rig.ReviewText.Contains(First) && rig.Server.Received.Length == 0, "授权前缺少完整本轮要求或已调用服务");
        Click(rig.Button("Accept"));
        await rig.Idle();
        Must(rig.Server.Received.Length == 1 && rig.Server.Received[0].History.Length == 0 && rig.Clicks == 0, "首次引导携带历史或执行了操作");
        Must(rig.Editor.Text == "" && rig.Continue.IsVisible, "提交完成后未清空已发编辑框或未提供沿用入口");
        Click(rig.Continue);
        Must(rig.Previous.IsVisible && rig.Previous.Text.Contains(First) && !rig.Previous.Text.Contains(PrivateOutput), "预览来源错误");
        Click(rig.Action);
        Must(!rig.InSheet && rig.Server.Received.Length == 1, "没有新输入仍开始续接");
        rig.Server.Propose("press");
        await rig.Review(Next);
        string preview = rig.ReviewText;
        Must(preview.Contains(First) && preview.Contains(Next) && !preview.Contains(PrivateOutput) && rig.Server.Received.Length == 1,
            "同意前缺少完整续接文字或已经发送");
        Click(rig.Button("Accept"));
        await Until(() => rig.InSheet && rig.SheetTitle.Contains("确认控件操作"), "续接后的单独操作确认");
        var wire = rig.Server.Received[1];
        Must(wire.History.Length == 1 && wire.History[0].EndsWith(First) && preview.Contains(wire.History[0]) && preview.Contains(wire.Task),
            "实际请求和预览不符");
        Must(wire.Task.Contains(Next) && !wire.Task.Contains(First) && !wire.Raw.Contains(PrivateOutput) && rig.Clicks == 0,
            "旧任务被当成本轮指令，或读窗批准代替了操作批准");
        Click(rig.Button("Decline"));
        await rig.Idle();
        Must(!rig.Continue.IsVisible && rig.Clicks == 0, "拒绝操作后仍保留上下文或发送了动作");
    }

    static async Task SingleUse()
    {
        using var rig = new Rig();
        await rig.Seed();
        Click(rig.Continue);
        rig.Server.Reply(Done);
        await rig.Review(Next);
        Click(rig.Button("Accept"));
        await rig.Idle();
        Must(rig.Continue.IsVisible && !rig.Previous.IsVisible && rig.Server.Received[1].History.Length == 1, "续接授权未按次消费");
        Click(rig.Continue);
        Must(rig.Previous.Text.Contains(First) && rig.Previous.Text.Contains(Next), "没有显示两轮已发送的短文字");
        Click(rig.Continue);
        await rig.Seed("从这里开始新的查找。");
        Must(rig.Server.Received[2].History.Length == 0, "取消沿用后仍发送历史");
        Click(rig.Continue);
        Must(!rig.Previous.Text.Contains(First) && !rig.Previous.Text.Contains(Next), "独立任务混入上一次会话");
    }

    static async Task ApproveBackgroundAction()
    {
        using var rig = new Rig();
        using var fixture = new BackgroundFixture { Text = "定向操作夹具", Width = 280, Height = 160, ShowInTaskbar = false };
        using var button = new Forms.Button { Text = ButtonName, Width = 145, Height = 38 };
        int clicks = 0;
        button.Click += (s, e) => clicks++;
        fixture.Controls.Add(button);
        fixture.Show();
        int pid = Process.GetCurrentProcess().Id;
        var target = new Target { H = fixture.Handle, Pid = pid, Start = Native.Start(pid), Exe = "自建夹具", Title = fixture.Text };
        rig.Picker.ItemsSource = new[] { target };
        rig.Picker.SelectedIndex = 0;
        rig.Panel.Get<RadioButton>("Silent").IsChecked = true;
        rig.Server.Propose("guide");
        await rig.Review(First, true);
        Click(rig.Button("Accept"));
        await rig.Idle();
        Click(rig.Continue);
        rig.Server.Propose("press");
        rig.Server.Reply(Done);
        await rig.Review(Next);
        Click(rig.Button("Accept"));
        await Until(() => rig.InSheet && rig.SheetTitle == "确认控件操作", "定向操作的单独批准");
        Must(clicks == 0, "未批准已投递动作");
        Click(rig.Button("Accept"));
        await rig.Idle();
        Must(clicks == 1 && rig.Continue.IsVisible && rig.Server.Received.Length == 3, "未完成一次定向操作和核对");
        Must(rig.Server.Received[2].History.Length == 2, "本次操作摘要未进入当前 Runbook");
        Click(rig.Continue);
        rig.Server.Reply(Done);
        await rig.Review("只告诉我下一步做什么。");
        Click(rig.Button("Accept"));
        await rig.Idle();
        var history = rig.Server.Received[3].History;
        Must(clicks == 1 && history.Length == 2 && history[0].EndsWith(First) && history[1].EndsWith(Next),
            "动作摘要进入了下一次 Runbook，或旧动作被再次投递");
    }

    sealed class BackgroundFixture : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    static async Task ScopeChanges()
    {
        using var rig = new Rig();
        await rig.Seed();
        rig.Picker.SelectedIndex = 1;
        rig.Picker.SelectedIndex = 0;
        Must(!rig.Continue.IsVisible && rig.Previous.Text.Length == 0, "切回目标带回旧上下文");
        await rig.Seed();
        rig.Panel.Get<RadioButton>("Local").IsChecked = true;
        rig.Panel.Get<RadioButton>("Model").IsChecked = true;
        Must(!rig.Continue.IsVisible, "切回模型带回旧上下文");
        await rig.Seed();
        rig.Panel.ChangeDialogModel(rig.Server.Url, "另一个夹具模型");
        rig.Panel.ChangeDialogModel(rig.Server.Url, rig.Model);
        Must(!rig.Continue.IsVisible, "切回原模型带回旧上下文");
        await rig.Seed();
        rig.Panel.ChangeDialogModel(rig.Server.Url + "/other", rig.Model);
        rig.Panel.ChangeDialogModel(rig.Server.Url, rig.Model);
        Must(!rig.Continue.IsVisible, "同一主机的不同服务路径共享上下文");
        await rig.Seed();
        var picture = rig.Panel.Get<CheckBox>("Picture");
        picture.IsChecked = true;
        picture.IsChecked = false;
        Must(!rig.Continue.IsVisible && !rig.Panel.DialogStop.IsEnabled, "撤销后仍保留原共享范围的上下文");
        await rig.Seed();
        Click(rig.Panel.DialogLive);
        Must(rig.InSheet && rig.SheetTitle == "实时协作" && !rig.Continue.IsVisible, "进入实时授权仍可沿用");
        Click(rig.Button("Decline"));
        Must(!rig.Continue.IsVisible && rig.Server.Received.All(request => request.History.Length == 0), "独立会话发生串线");
    }

    static async Task Lifecycle()
    {
        using var rig = new Rig();
        await rig.Seed();
        Click(rig.Panel.DialogStop);
        Must(!rig.Continue.IsVisible, "空闲时停止未清掉历史");
        await rig.Seed();
        Click(rig.Continue);
        await rig.Review(Next);
        rig.Panel.DialogWindow.Hide();
        Click(rig.Button("Accept"));
        await rig.Idle();
        Click(rig.Button("Companion"));
        Must(rig.Server.Received.Length == 2 && !rig.Continue.IsVisible, "收起后待确认请求仍能发送或历史复活");
        await rig.Seed();
        rig.Panel.DialogWindow.Close();
        Click(rig.Button("Companion"));
        Must(!rig.Continue.IsVisible, "关闭浮窗后还有历史");
        await rig.Seed();
        rig.Primary.Close();
        await Until(() => !rig.Continue.IsVisible, "目标关闭后清除历史");
    }

    static async Task DenialsAndFailure()
    {
        using var rig = new Rig();
        await rig.Seed();
        Click(rig.Continue);
        await rig.Review(Next);
        Click(rig.Button("Decline"));
        await rig.Idle();
        Must(rig.Server.Received.Length == 1 && !rig.Continue.IsVisible, "拒绝后发送了文字或保留历史");

        await rig.Seed();
        Click(rig.Continue);
        rig.Server.Reply(Pause);
        await rig.Review(Next);
        Click(rig.Button("Accept"));
        await rig.Idle();
        Must(!rig.Continue.IsVisible, "模型暂停后仍可沿用");

        await rig.Seed();
        Click(rig.Continue);
        rig.Server.Respond(_ => Task.FromResult("{"));
        await rig.Review(Next);
        Click(rig.Button("Accept"));
        await rig.Idle();
        Must(!rig.Continue.IsVisible, "无效响应后仍可沿用");

        await rig.Seed();
        Click(rig.Continue);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Server.Respond(_ => release.Task);
        int sent = rig.Server.Received.Length;
        try
        {
            await rig.Review(Next);
            Click(rig.Button("Accept"));
            await Until(() => rig.Server.Received.Length > sent, "等候模拟模型请求");
            rig.Panel.RevokeDialogGrant();
            await rig.Idle();
        }
        finally { release.TrySetResult(Loopback.Result(Done)); }
        Must(!rig.Continue.IsVisible && !rig.InSheet && rig.Clicks == 0, "授权撤回后保留了历史或操作");
    }

    static async Task DraftSources()
    {
        using var rig = new Rig();
        rig.Panel.AdoptFixtureSpeech("夹具听写示例。");
        await rig.Seed(rig.Editor.Text);
        Must(!rig.Continue.IsVisible, "已批准的听写草稿被保留");
        rig.Reopen();
        const string sample = "粘贴的夹具聊天样本。";
        rig.Editor.RaiseEvent(new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, sample), false, DataFormats.UnicodeText));
        await rig.Seed(sample);
        Must(!rig.Continue.IsVisible, "粘贴文字被保留");
        rig.Reopen();
        await rig.Seed(new string('甲', 321));
        Must(!rig.Continue.IsVisible && rig.Server.Received.All(request => request.History.Length == 0), "长文字或其它来源进入历史");
    }

    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    static void Must(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
    static async Task Until(Func<bool> condition, string message)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < Deadline)
            await Task.Delay(15);
        Must(condition(), message);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Loopback Server = new Loopback();
        internal readonly PanelUI Panel;
        internal readonly Window Primary, Secondary;
        internal readonly string Model = "夹具模型甲";
        internal int Clicks;
        internal ComboBox Picker => Panel.Get<ComboBox>("Picker");
        internal Button Continue => Panel.DialogContinue;
        internal Button Action => Panel.DialogAction;
        internal TextBox Previous => Panel.DialogPrevious;
        internal TextBox Editor => Panel.DialogEditor;
        internal bool InSheet => Panel.Get<Grid>("Shade").Visibility == Visibility.Visible;
        internal string SheetTitle => Panel.Get<TextBlock>("SheetTitle").Text;
        internal string ReviewText => string.Join("\n", Panel.Get<StackPanel>("SheetBody").Children.OfType<TextBlock>().Select(block => block.Text));
        internal Button Button(string name) => Panel.Get<Button>(name);

        internal Rig()
        {
            Primary = Fixture("自建窗口甲");
            Secondary = Fixture("自建窗口乙");
            var targets = new[] { Describe(Primary), Describe(Secondary) };
            var store = new LocalStore(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture-" + Guid.NewGuid().ToString("N")));
            Panel = new PanelUI(false, store, true, () => targets.ToList());
            Panel.W.ShowActivated = Panel.W.ShowInTaskbar = false;
            Panel.W.WindowStartupLocation = WindowStartupLocation.Manual;
            Panel.W.Left = -15000;
            Panel.W.Top = -12000;
            Panel.W.Show();
            Panel.ChangeDialogModel(Server.Url, Model);
            Panel.Get<CheckBox>("Picture").IsChecked = false;
            Panel.Get<RadioButton>("Automatic").IsChecked = true;
            Panel.Get<RadioButton>("Model").IsChecked = true;
            Picker.ItemsSource = targets;
            Picker.SelectedIndex = 0;
            Click(Button("Companion"));
        }

        Window Fixture(string title)
        {
            var button = new Button { Content = ButtonName, Margin = new Thickness(12) };
            button.Click += (s, e) => Clicks++;
            var window = new Window
            {
                Title = title,
                Width = 280,
                Height = 160,
                Left = 30,
                Top = 80,
                Content = button,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Show();
            return window;
        }

        static Target Describe(Window window)
        {
            int pid = Process.GetCurrentProcess().Id;
            return new Target { H = new WindowInteropHelper(window).Handle, Pid = pid, Start = Native.Start(pid), Exe = "自建夹具", Title = window.Title };
        }

        internal void Reopen()
        {
            Panel.DialogWindow.Close();
            Click(Button("Companion"));
        }

        internal async Task Review(string text, bool guide = false)
        {
            Editor.Text = text;
            Click(guide ? Panel.DialogGuide : Action);
            await Until(() => InSheet && SheetTitle == "允许模型读取此窗口？", "等待读取授权，状态为 " + Panel.Get<TextBlock>("State").Text);
        }

        internal Task Idle() => Until(() => !InSheet && !Panel.DialogWorking, "浮窗未返回空闲状态");

        internal async Task Seed(string text = First)
        {
            Server.Reply(Done);
            await Review(text);
            Click(Button("Accept"));
            await Idle();
        }

        public void Dispose()
        {
            Panel.W.Close();
            if (Primary.IsLoaded)
                Primary.Close();
            if (Secondary.IsLoaded)
                Secondary.Close();
            Server.Dispose();
        }
    }

    sealed class Wire
    {
        internal readonly string Raw, Task;
        internal readonly string[] History;
        internal readonly int ButtonId;

        internal Wire(string raw)
        {
            Raw = raw;
            var body = Obj(Json.Codec().DeserializeObject(raw));
            var message = Obj(((object[])body["messages"])[1]);
            var content = Obj(((object[])message["content"])[0]);
            var data = Obj(Json.Codec().DeserializeObject((string)content["text"]));
            Task = (string)data["task"];
            History = ((object[])data["history"]).Cast<string>().ToArray();
            var button = ((object[])Obj(data["window"])["items"]).Select(Obj)
                .SingleOrDefault(item => Equals(item["name"], ButtonName) && Equals(item["op"], "press"));
            ButtonId = button == null ? 0 : (int)button["id"];
        }

        static Dictionary<string, object> Obj(object value) => (Dictionary<string, object>)value;
    }

    sealed class Loopback : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly ConcurrentQueue<Wire> received = new ConcurrentQueue<Wire>();
        readonly ConcurrentQueue<Func<Wire, Task<string>>> responses = new ConcurrentQueue<Func<Wire, Task<string>>>();
        readonly Task worker;
        volatile bool disposed;
        internal Wire[] Received => received.ToArray();
        internal readonly string Url;

        internal Loopback()
        {
            listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/model";
            worker = Task.Run(Serve);
        }

        internal static string Result(string op, int id = 0) => Json.Dump(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = Json.Dump(new
            { op, id, text = op == "press" ? "" : PrivateOutput }) } } }
        });

        internal void Reply(string op) => Respond(_ => Task.FromResult(Result(op)));
        internal void Propose(string op) => Respond(wire =>
        {
            Must(wire.ButtonId > 0, "模型请求未附自建按钮控件");
            return Task.FromResult(Result(op, wire.ButtonId));
        });
        internal void Respond(Func<Wire, Task<string>> response) => responses.Enqueue(response);

        async Task Serve()
        {
            try
            {
                while (!disposed)
                {
                    using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    using var pipe = client.GetStream();
                    pipe.ReadTimeout = 5000;
                    string header = Header(pipe);
                    var lines = header.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                    const string length = "Content-Length:";
                    int size = int.Parse(lines.Single(line => line.StartsWith(length, StringComparison.OrdinalIgnoreCase)).Substring(length.Length));
                    Must(size > 0 && size <= 64000, "模拟请求正文大小异常");
                    if (header.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                        Write(pipe, "HTTP/1.1 100 Continue\r\n\r\n");
                    var body = new byte[size];
                    for (int read = 0; read < size;)
                    {
                        int count = pipe.Read(body, read, size - read);
                        if (count == 0)
                            throw new EndOfStreamException();
                        read += count;
                    }
                    var wire = new Wire(Encoding.UTF8.GetString(body));
                    Must(responses.TryDequeue(out var response), "收到未经安排的模拟请求");
                    received.Enqueue(wire);
                    byte[] result = Encoding.UTF8.GetBytes(await response(wire).ConfigureAwait(false));
                    try
                    {
                        Write(pipe, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: " + result.Length + "\r\n\r\n");
                        pipe.Write(result, 0, result.Length);
                    }
                    catch (IOException) { } // A revoked test request may have closed its connection.
                }
            }
            catch (SocketException) when (disposed) { }
            catch (ObjectDisposedException) when (disposed) { }
        }

        static string Header(Stream pipe)
        {
            var text = new StringBuilder();
            for (int value; text.Length < 8192 && (value = pipe.ReadByte()) >= 0;)
            {
                text.Append((char)value);
                int end = text.Length - 1;
                if (end >= 3 && text[end - 3] == '\r' && text[end - 2] == '\n' && text[end - 1] == '\r' && text[end] == '\n')
                    return text.ToString();
            }
            throw new InvalidDataException("模拟请求头无效");
        }

        static void Write(Stream pipe, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            pipe.Write(bytes, 0, bytes.Length);
        }

        public void Dispose()
        {
            disposed = true;
            listener.Stop();
            Must(worker.Wait(1500), "模拟服务未结束");
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int bytes, out int needed);
}

sealed partial class PanelUI
{
    internal Button DialogContinue => continueTalk;
    internal Button DialogGuide => talkHintButton;
    internal Button DialogAction => talkAct;
    internal Button DialogStop => talkStop;
    internal Button DialogLive => talkLink;
    internal TextBox DialogPrevious => previousTalk;
    internal TextBox DialogEditor => phrase;
    internal Window DialogWindow => companion;
    internal bool DialogWorking => working;
    internal void RevokeDialogGrant() => task.End();

    internal void ChangeDialogModel(string url, string model)
    {
        prefs.Url = url;
        prefs.Model = model;
        prefs.ReadStages = false;
        prefs.ReduceMotion = true;
        FlowFactory = () => throw new InvalidOperationException("隔离测试不打开麦克风");
        RefreshCompanion();
    }

    internal void AdoptFixtureSpeech(string text)
    {
        draftSpeech = text;
        KeepSpeech();
    }
}
