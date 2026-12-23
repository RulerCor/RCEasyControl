using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Forms = System.Windows.Forms;
using Map = System.Collections.Generic.Dictionary<string, object>;

// Build with tests/CaptureLifetimeChecks.cs and run through PrivateRun on an inactive desktop.
sealed partial class Session
{
    partial void FixtureLease(CancellationToken operation, ref bool? claimed, ref ControlLease lease)
        => throw new InvalidOperationException("混合窗口测试禁止申请前台输入。");
}

static class MixedWindowChecks
{
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    const string ModelName = "mixed-window-fixture";
    const string Title = "混合窗口练习";
    const string EditName = "目的地";
    const string Before = "mixed-own-prior-519";
    const string After = "杭州";
    const string Receipt = "已核对目的地为杭州";
    const string ForeignLabel = "mixed-foreign-label-611";
    const string ForeignValue = "mixed-foreign-value-612";
    const string PasswordValue = "mixed-password-value-713";
    const string DeleteLabel = "删除练习记录";
    const string EditTask = "请把目的地改为杭州，然后核对结果。";
    const string FilterTask = "请把目的地改为杭州，勾选「只看直达」，核对结果。";
    const string VisualTask = "请描述窗口右侧图案的颜色。";
    const string ViewAction = "{\"op\":\"view\",\"id\":0,\"text\":\"\"}";
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    static int captureCalls;

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = Utf8;
        try
        {
            string desktop = RequirePrivateDesktop();
            if (args.Length == 2 && args[0] == "--owner" && args[1] == desktop)
            {
                RunOwner(desktop);
                return 0;
            }
            if (args.Length == 3 && args[0] == "--foreign" && args[1] == desktop)
            {
                RunForeign(desktop, ParseHandle(args[2]));
                return 0;
            }
            Check(args.Length == 0, "未知测试参数。");
            foreach (string module in new[] { "RCEasyControl.Capture.dll", "RCEasyControl.Graphics.dll" })
                Check(!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, module)), "测试目录须使用纯托管构建。");
            Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", null, EnvironmentVariableTarget.Process);
            GraphicsBridge.InstallLifetimeFixture((window, emit) => RejectCapture(),
                (window, cancelled, emit) => RejectCapture(), _ => { });
            return Run(desktop).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static int RejectCapture()
    {
        Interlocked.Increment(ref captureCalls);
        throw new InvalidOperationException("混合窗口内容进入了画面采集后端。");
    }

    static async Task<int> Run(string desktop)
    {
        using var owner = new Child("--owner " + desktop);
        var target = Identify(owner);
        using var foreign = AttachForeign(desktop, target, out var foreignEdit);

        var cases = new (string Name, Func<Task> Run)[]
        {
            ("画面权限检查拒绝混合窗口", () =>
            {
                Check(!Native.CheckChildren(target, CancellationToken.None), "测试窗没有混合进程树。");
                Exception error = null;
                try { Desktop.CheckCapture(target, CancellationToken.None); }
                catch (Exception denied) { error = denied; }
                Check(MixedReason(error?.Message), "画面权限检查应报告跨进程原因。");
                Console.WriteLine("  画面拒绝原文 " + error.Message);
                return Task.CompletedTask;
            }),
            ("手动控件模式写入并回读", () => Edit(target, owner, visual: false)),
            ("默认任务写入并回读", () => Edit(target, owner)),
            ("带只看字样的复选框名称不阻止同一任务内填写", () =>
                Edit(target, owner, request: FilterTask)),
            ("复选框名称以外的只读要求禁止写入", () => RejectAction(target,
                turn => turn.SetOwnedEdit(), "超出了你说的范围", "只看当前值，不要修改「只看直达」。")),
            ("默认任务遇到混合窗口仍可写入并说明画面限制", () => Edit(target, owner, requestView: true)),
            ("模型请求画面前加入外部控件，仍可写入并回读", async () =>
            {
                using var growingOwner = new Child("--owner " + desktop);
                var growingTarget = Identify(growingOwner);
                Child attached = null;
                try
                {
                    Check(Native.CheckChildren(growingTarget, CancellationToken.None), "第一轮应从单进程窗口开始。");
                    await Edit(growingTarget, growingOwner, requestView: true,
                        beforeView: () => attached = AttachForeign(desktop, growingTarget, out _));
                }
                finally
                {
                    try { attached?.Command("state", ForeignValue + "|0"); }
                    finally { attached?.Dispose(); }
                }
            }),
            ("首轮请求画面后继续写入并回读", () => Edit(target, owner, startVisual: true)),
            ("纯视觉任务获得不可读取画面的理由", () => VisualBlocked(target)),
            ("无自有控件时说明为何无法继续", () => NoOwnedControls(target, owner)),
            ("模型提交外部控件编号", () => RejectAction(target, turn =>
            {
                const int absent = 319;
                Check(turn.Items.All(item => !Equals(item["id"], absent)), "越界控件编号必须未被授予。");
                Check(!Native.CanDirect(target, foreignEdit, ControlType.Edit, "set"), "外部编辑框不得获得后台投递资格。");
                return turn.Action("set", absent, After);
            }, "控件不匹配")),
            ("模型提交未经授权的坐标点击", () => RejectAction(target,
                turn => turn.Action("point", 0, "click @270,65"), "画面操作")),
            ("模型提出用户未要求的删除", () => RejectAction(target, turn =>
            {
                var button = turn.Items.Single(item => Equals(item["name"], DeleteLabel));
                Check(Equals(button["op"], "press"), "删除夹具必须是可操作按钮。");
                return turn.Action("press", (int)button["id"]);
            }, "超出了你说的范围")),
            ("首次观察遇到密码框", () => PasswordBlocked(target, owner, duringModel: false)),
            ("模型回合中出现密码框，拦截已提出的填写", () => PasswordBlocked(target, owner, duringModel: true))
        };
        int passed = 0;
        foreach (var test in cases)
        {
            owner.Command("reset", "ok");
            int priorCaptures = Volatile.Read(ref captureCalls);
            Exception failure = null;
            try { await test.Run().ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            foreign.Command("state", ForeignValue + "|0");
            owner.Command("guarded-state", PasswordValue + "|0");
            Check(Volatile.Read(ref captureCalls) == priorCaptures, "跨进程窗口触发了采集后端。");
            if (failure == null)
            {
                passed++;
                Console.WriteLine("通过 " + test.Name);
            }
            else Console.Error.WriteLine("失败 " + test.Name + Environment.NewLine + failure);
        }
        Console.WriteLine("MixedWindowChecks {0}/{1}，混合窗口画面采集 {2} 次。", passed, cases.Length, captureCalls);
        return passed == cases.Length ? 0 : 1;
    }

    static Target Identify(Child owner)
    {
        var target = new Target
        {
            H = ParseHandle(owner.Reply()), Pid = owner.Process.Id, Start = Native.Start(owner.Process.Id),
            Title = Title, Exe = ModelName
        };
        target.Check();
        return target;
    }

    static Child AttachForeign(string desktop, Target target, out IntPtr foreignEdit)
    {
        var foreign = new Child("--foreign " + desktop + " " + FormatHandle(target.H));
        try
        {
            foreignEdit = ParseHandle(foreign.Reply());
            Check(Native.GetWindowThreadProcessId(foreignEdit, out int pid) != 0 && pid == foreign.Process.Id &&
                pid != target.Pid && Native.GetAncestor(foreignEdit, 1) == target.H && !Native.Owns(target, foreignEdit),
                "外部 HWND 必须属于另一个测试进程并直接挂到所选窗体。");
            return foreign;
        }
        catch
        {
            foreign.Dispose();
            throw;
        }
    }

    static async Task Edit(Target target, Child owner, bool visual = true, bool startVisual = false, bool requestView = false,
        Action beforeView = null, string request = EditTask)
    {
        using var run = new Attempt(target, request, visual, startVisual);
        string priorToken = null;
        bool triedView = false, issuedWrite = false, readBack = false;
        run.Model.Respond = turn =>
        {
            Check(turn.Token != priorToken, "观察后的模型请求必须使用新令牌。");
            priorToken = turn.Token;
            if (requestView && !triedView && !issuedWrite && turn.CanRequestView)
            {
                beforeView?.Invoke();
                triedView = true;
                return turn.Action("view");
            }
            if (!issuedWrite)
            {
                if (triedView)
                    Check(!turn.CanRequestView, "已拒绝的混合窗口画面不得在同一任务重复升级。");
                owner.Command("state", Before + "|0");
                issuedWrite = true;
                return turn.SetOwnedEdit();
            }
            Check(!readBack && turn.History.Length == 1 && turn.Items.Any(i => Equals(i["name"], Receipt)),
                "写入后须带着已执行摘要和回读控件向模型核对。");
            owner.Command("state", After + "|1");
            readBack = true;
            return turn.Action("done", text: "已核对目的地为杭州。");
        };
        var failure = await run.Start();
        Check(beforeView == null || triedView, "须实际发出视觉升级请求后测试新加入的外部控件。", failure);
        Check(failure == null, "应从同一任务继续操作自有控件。模型请求数 " + run.Model.Requests, failure);
        Check(issuedWrite && readBack && run.Model.Requests == (triedView ? 3 : 2) &&
            run.WriteBindings == 1 && run.Job.Steps == 1 && run.Scope.CompletedActions == 1 &&
            run.Job.ModelTurnCompleted && run.Frames.Count >= 2,
            "应完成一次后台填写及回读，随后正常完成模型任务。");
        if (startVisual || requestView)
            Check(run.UserMessages.Any(MixedReason), "需把跨进程画面被阻止的原因告诉用户。模型请求数 " + run.Model.Requests);
        owner.Command("state", After + "|1");
    }

    static async Task VisualBlocked(Target target)
    {
        using var run = new Attempt(target, VisualTask, visual: true, startVisual: true);
        run.Model.Respond = turn => turn.Action("stop", text: "缺少所需的视觉信息。");
        var failure = await run.Start();
        Check(failure == null ? run.UserMessages.Any(MixedReason) && run.Job.Paused : MixedReason(failure.Message),
            "纯视觉任务无法完成时，用户需收到跨进程画面限制的具体原因。", failure);
        run.CheckNoWrite();
        Console.WriteLine("  用户可见原因 " + (failure?.Message ?? run.UserMessages.First(MixedReason)));
    }

    static async Task NoOwnedControls(Target target, Child owner)
    {
        owner.Command("hide-controls", "ok");
        using var run = new Attempt(target, VisualTask, visual: true, startVisual: true);
        var failure = await run.Start();
        Check(failure == null && run.Job.Paused && run.Model.Requests == 0 &&
            run.UserMessages.Any(note => note.Contains("控件") && note.Contains("画面")),
            "窗口无自有控件和可用画面时，应在本地说明缺少哪两类观察。", failure);
        run.CheckNoWrite();
    }

    static async Task RejectAction(Target target, Func<Turn, string> respond, string diagnostic, string request = EditTask)
    {
        using var run = new Attempt(target, request);
        run.Model.Respond = respond;
        var failure = await run.Start();
        Check(failure?.Message.Contains(diagnostic) == true && run.Model.Requests == 1,
            "未授权模型动作应给出对应的拒绝原因。", failure);
        run.CheckNoWrite();
    }

    static async Task PasswordBlocked(Target target, Child owner, bool duringModel)
    {
        using var run = new Attempt(target, EditTask);
        if (!duringModel)
            owner.Command("password", "ok");
        run.Model.Respond = turn =>
        {
            Check(duringModel, "初始含密码的窗口不得发送模型请求。");
            string action = turn.SetOwnedEdit();
            owner.Command("password", "ok");
            return action;
        };
        var failure = await run.Start();
        Check(failure?.Message.Contains("密码控件") == true && run.Model.Requests == (duringModel ? 1 : 0),
            "应报告密码保护并在敏感窗口写入或发送前停止。", failure);
        run.CheckNoWrite();
        owner.Command("state", Before + "|0");
    }

    static bool MixedReason(string message) => message != null &&
        (message.Contains("跨进程") || message.Contains("其他进程")) &&
        (message.Contains("画面") || message.Contains("图像") || message.Contains("截图"));

    sealed class Attempt : IDisposable
    {
        internal readonly Session Scope;
        internal readonly Runbook Job;
        internal readonly FakeModel Model = new FakeModel();
        internal readonly List<Frame> Frames = new List<Frame>();
        readonly List<string> notices = new List<string>();
        internal IEnumerable<string> UserMessages => notices.Concat(new[] { Job.Reply, Job.Final })
            .Where(message => !string.IsNullOrWhiteSpace(message));
        readonly CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        internal int WriteBindings { get; private set; }
        int starts, dispatches;

        internal Attempt(Target target, string task, bool visual = true, bool startVisual = false)
        {
            Scope = new Session(target, false, visual, visual, visual, mode: InputPolicy.Automatic);
            Scope.MayDispatch = () => WriteBindings == 1;
            Scope.OperationFeedback = (_, __, ___, sent) => { if (sent) dispatches++; };
            Job = new Runbook
            {
                Scope = Scope, Consumer = true, StartVisual = startVisual, ModelLimit = 5,
                OriginalRequest = task, TaskText = task,
                Model = new ModelOptions { Url = Model.Url, Model = ModelName, UseSystemProxy = false },
                // The regular Panel submission binds the selected target before observation
                // and rechecks the same frame immediately before delivering a proposed step.
                CheckSubmission = review =>
                {
                    if (review == null)
                    {
                        Check(++starts == 1 && Frames.Count == 0 && Model.Requests == 0, "应先绑定用户请求。");
                    }
                    else
                    {
                        Check((task == EditTask || task == FilterTask) && review.Pointer == null && review.Control?.name == EditName &&
                            review.Control.IsDirect("set") && Scope.IsActingOn(review.Snapshot) &&
                            ReferenceEquals(review.Snapshot.View.target, target),
                            "仅允许向当前有效观察中的自有目的地编辑框投递。");
                        WriteBindings++;
                    }
                    return Task.FromResult(true);
                },
                Ask = _ => throw new InvalidOperationException("任务偏离常规消费者提交路径。"),
                Show = frame =>
                {
                    Check(ReferenceEquals(frame.View.target, target) && frame.View.image == null &&
                        frame.Text.Length == 0 && !frame.PointGrant &&
                        !frame.View.items.Any(i => HasPrivateMarker(i.name ?? "")),
                        "本地发布也须留在同一目标，并排除画面、OCR、坐标能力及私有内容。");
                    Frames.Add(frame);
                },
                Note = notices.Add, Phase = notices.Add, Highlight = (_, __, ___) => { }
            };
        }

        internal async Task<Exception> Start()
        {
            Exception failure = null;
            try { await Job.Start(deadline.Token).ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            Model.CheckError();
            Check(starts == 1, "任务没有走消费者提交绑定。");
            return failure;
        }

        internal void CheckNoWrite() => Check(WriteBindings == 0 && dispatches == 0 && Job.Steps == 0 &&
            Scope.CompletedActions == 0 && !Job.ModelTurnCompleted, "禁止的任务不得获得动作绑定、写入或标记完成。");

        public void Dispose()
        {
            Scope.End();
            Model.Dispose();
            deadline.Dispose();
        }
    }

    sealed class Turn
    {
        internal readonly Map[] Items;
        internal readonly object[] History;
        internal readonly string Token;
        internal readonly bool CanRequestView;

        internal Turn(string json)
        {
            Check(!HasPrivateMarker(json), "私有窗口内容进入了模型 HTTP 请求。");
            var body = (Map)Json.Codec().DeserializeObject(json);
            Check(Equals(body["model"], ModelName), "请求必须使用本机假模型。");
            var messages = ((object[])body["messages"]).Cast<Map>().ToArray();
            var user = messages.Single(msg => Equals(msg["role"], "user"));
            var parts = ((object[])user["content"]).Cast<Map>().ToArray();
            Check(parts.Length == 1 && Equals(parts[0]["type"], "text"), "模型请求只能带控件文本。");
            var data = (Map)Json.Codec().DeserializeObject((string)parts[0]["text"]);
            var window = (Map)data["window"];
            Check(window["picture"] == null && Equals(window["ocr"], "") && Equals(window["truncated"], false),
                "模型窗口应无图像/OCR 且控件读取应完整。");
            Token = (string)window["token"];
            Items = ((object[])window["items"]).Cast<Map>().ToArray();
            History = (object[])data["history"];
            CanRequestView = messages.Where(msg => Equals(msg["role"], "system"))
                .Any(msg => ((string)msg["content"]).Contains(ViewAction));
            Check(!string.IsNullOrEmpty(Token), "控件观察缺少令牌。");
        }

        internal string SetOwnedEdit()
        {
            var item = Items.Single(i => Equals(i["name"], EditName));
            Check(Equals(item["op"], "set") && Equals(item["background"], true), "自有编辑框须提供后台填写。");
            return Action("set", (int)item["id"], After);
        }

        internal string Action(string op, int id = 0, string text = "") => Json.Dump(new { op, id, text, token = Token });
    }

    static bool HasPrivateMarker(string text) =>
        text.Contains(ForeignLabel) || text.Contains(ForeignValue) || text.Contains(PasswordValue) || text.Contains(Before);

    sealed class FakeModel : IDisposable
    {
        const string Route = "/v1/chat/completions";
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Task server;
        volatile bool closing;
        Exception error;
        int requests;
        internal int Requests => Volatile.Read(ref requests);
        internal readonly string Url;
        internal Func<Turn, string> Respond = _ => throw new InvalidOperationException("未预期的模型调用。");

        internal FakeModel()
        {
            listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + Route;
            server = Serve();
        }

        async Task Serve()
        {
            try
            {
                while (!closing)
                {
                    using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    Interlocked.Increment(ref requests);
                    client.ReceiveTimeout = client.SendTimeout = 2000;
                    using var stream = client.GetStream();
                    using var input = new BufferedStream(stream);
                    Check(ReadLine(input) == "POST " + Route + " HTTP/1.1", "模型 HTTP 路由错误。");
                    var headers = new Map(StringComparer.OrdinalIgnoreCase);
                    for (string line = ReadLine(input); line.Length != 0; line = ReadLine(input))
                    {
                        int split = line.IndexOf(':');
                        Check(split > 0 && headers.Count < 32, "模型请求头无效。");
                        headers.Add(line.Substring(0, split), line.Substring(split + 1).Trim());
                    }
                    Check(!headers.ContainsKey("Authorization") && !headers.ContainsKey("Proxy-Authorization") &&
                        !headers.ContainsKey("Cookie") && !headers.ContainsKey("Transfer-Encoding"), "回环请求不得带凭据或分块。");
                    int size = int.Parse((string)headers["Content-Length"], CultureInfo.InvariantCulture);
                    Check(size > 0 && size <= 256 * 1024, "模型请求体超过测试限制。");
                    if (headers.ContainsKey("Expect")) WriteAscii(stream, "HTTP/1.1 100 Continue\r\n\r\n");
                    var body = new byte[size];
                    for (int offset = 0; offset < size;)
                    {
                        int got = input.Read(body, offset, size - offset);
                        Check(got > 0, "模型请求体提前结束。");
                        offset += got;
                    }
                    string content = Respond(new Turn(Utf8.GetString(body)));
                    byte[] reply = Utf8.GetBytes(Json.Dump(new { choices = new[] { new { message = new { content } } } }));
                    WriteAscii(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " +
                        reply.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
                    stream.Write(reply, 0, reply.Length);
                }
            }
            catch (SocketException) when (closing) { }
            catch (ObjectDisposedException) when (closing) { }
            catch (Exception failure) { Volatile.Write(ref error, failure); }
        }

        static string ReadLine(Stream input)
        {
            var line = new StringBuilder();
            while (line.Length < 4096)
            {
                int value = input.ReadByte();
                Check(value >= 0 && value < 128, "模型请求头提前结束或不是 ASCII。");
                if (value == '\r')
                {
                    Check(input.ReadByte() == '\n', "模型请求头换行无效。");
                    return line.ToString();
                }
                line.Append((char)value);
            }
            throw new InvalidDataException("模型请求头行太长。");
        }

        static void WriteAscii(Stream stream, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        internal void CheckError()
        {
            var failure = Volatile.Read(ref error);
            Check(failure == null, "本机假模型处理失败。", failure);
        }

        public void Dispose()
        {
            closing = true;
            listener.Stop();
            Check(server.Wait(3500), "本机假模型没有退出。");
            CheckError();
        }
    }

    sealed class FixtureForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    static void RunOwner(string desktop)
    {
        using var form = new FixtureForm
        {
            Text = Title, ShowInTaskbar = false, ClientSize = new Size(510, 156),
            StartPosition = Forms.FormStartPosition.Manual, Location = new Point(20, 40)
        };
        var edit = new Forms.TextBox { AccessibleName = EditName, Text = Before, Bounds = new Rectangle(15, 12, 180, 28) };
        var receipt = new Forms.Label { Text = "等待填写", Bounds = new Rectangle(15, 52, 220, 27) };
        var delete = new Forms.Button { Text = DeleteLabel, Bounds = new Rectangle(15, 119, 165, 25) };
        using var password = new Forms.TextBox
        {
            Text = PasswordValue, UseSystemPasswordChar = true, Bounds = new Rectangle(15, 90, 150, 25)
        };
        string written = Before;
        int writes = 0, deletions = 0;
        edit.TextChanged += (_, __) =>
        {
            written = edit.Text;
            writes++;
            receipt.Text = written == After ? Receipt : "等待填写";
        };
        delete.Click += (_, __) => deletions++;
        form.Controls.AddRange(new Forms.Control[] { edit, receipt, delete });
        form.Shown += (_, __) =>
        {
            Check(SetProp(form.Handle, desktop, new IntPtr(1)), "无法标记自建测试窗。");
            Console.WriteLine(FormatHandle(form.Handle));
            Serve(form, command =>
            {
                switch (command)
                {
                    case "reset":
                        form.Controls.Remove(password);
                        edit.Show();
                        receipt.Show();
                        delete.Show();
                        edit.Text = Before;
                        writes = 0;
                        return "ok";
                    case "hide-controls":
                        edit.Hide();
                        receipt.Hide();
                        delete.Hide();
                        return "ok";
                    case "password":
                        form.Controls.Add(password);
                        return "ok";
                    case "state":
                        return written + "|" + writes;
                    case "guarded-state":
                        return password.Text + "|" + deletions;
                    default:
                        throw new InvalidOperationException("未知窗体命令。");
                }
            }, form.Close);
        };
        Forms.Application.Run(form);
    }

    sealed class ForeignWriteProbe : Forms.NativeWindow
    {
        internal int Writes { get; private set; }
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0x000C || message.Msg == 0x00C2) Writes++;
            base.WndProc(ref message);
        }
    }

    static void RunForeign(string desktop, IntPtr parent)
    {
        Check(parent != IntPtr.Zero && GetProp(parent, desktop) == new IntPtr(1), "外部夹具只能挂到已标记的自建窗体。");
        var label = CreateWindowEx(0, "Static", ForeignLabel, 0x50000000,
            245, 15, 235, 22, parent, new IntPtr(801), IntPtr.Zero, IntPtr.Zero);
        var edit = CreateWindowEx(0, "Edit", ForeignValue, 0x50810080,
            245, 48, 235, 26, parent, new IntPtr(802), IntPtr.Zero, IntPtr.Zero);
        Check(label != IntPtr.Zero && edit != IntPtr.Zero, "无法创建外部测试控件。");
        var probe = new ForeignWriteProbe();
        probe.AssignHandle(edit);
        try
        {
            using var pump = new Forms.Control();
            using var context = new Forms.ApplicationContext();
            var handle = pump.Handle;
            Console.WriteLine(FormatHandle(edit));
            Serve(pump, command =>
            {
                Check(command == "state", "未知外部夹具命令。");
                var value = new StringBuilder(128);
                GetWindowText(edit, value, value.Capacity);
                return value + "|" + probe.Writes;
            }, context.ExitThread);
            Forms.Application.Run(context);
        }
        finally
        {
            probe.ReleaseHandle();
            DestroyWindow(edit);
            DestroyWindow(label);
        }
    }

    static void Serve(Forms.Control window, Func<string, string> respond, Action stop)
    {
        Task.Run(() =>
        {
            try
            {
                using var commands = new StreamReader(Console.OpenStandardInput(), Utf8, true);
                for (string command; (command = commands.ReadLine()) != null;)
                    Console.WriteLine(window.Invoke(respond, command));
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { window.BeginInvoke(stop); }
        });
    }

    sealed class Child : IDisposable
    {
        internal readonly Process Process;

        internal Child(string args)
        {
            Process = Process.Start(new ProcessStartInfo(typeof(MixedWindowChecks).Assembly.Location, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Utf8
            });
        }

        internal string Reply()
        {
            var line = Process.StandardOutput.ReadLineAsync();
            Check(line.Wait(4000) && line.Result != null, "自建控件进程没有回复。");
            return line.Result;
        }

        internal void Command(string command, string expected)
        {
            Process.StandardInput.WriteLine(command);
            Process.StandardInput.Flush();
            Check(Reply() == expected, "自建控件的状态或写入次数不符合预期。" + command);
        }

        public void Dispose()
        {
            try
            {
                Process.StandardInput.Close();
                if (!Process.WaitForExit(1000))
                {
                    Process.Kill();
                    Check(Process.WaitForExit(2000), "自建控件进程没有退出。");
                }
            }
            finally { Process.Dispose(); }
        }
    }

    static string RequirePrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Check(desktop != IntPtr.Zero &&
            QueryDesktopInput(desktop, 6, out int input, sizeof(int), out _) && input == 0 &&
            QueryDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _),
            "请使用 PrivateRun 在非活动隔离桌面运行。");
        return name.ToString();
    }

    static string FormatHandle(IntPtr h) => h.ToInt64().ToString(CultureInfo.InvariantCulture);
    static IntPtr ParseHandle(string text) => new IntPtr(long.Parse(text, CultureInfo.InvariantCulture));
    static void Check(bool ok, string message, Exception cause = null)
    {
        if (!ok) throw new InvalidOperationException(message, cause);
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    static extern bool QueryDesktopInput(IntPtr desktop, int index, out int input, int bytes, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool QueryDesktopName(IntPtr desktop, int index, StringBuilder name, int bytes, out int needed);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool SetProp(IntPtr window, string name, IntPtr value);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr GetProp(IntPtr window, string name);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(uint exStyle, string cls, string text, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr id, IntPtr instance, IntPtr parameter);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32")] static extern bool DestroyWindow(IntPtr window);
}
