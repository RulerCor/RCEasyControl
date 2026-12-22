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
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Map = System.Collections.Generic.Dictionary<string, object>;

// 测试入口使用同一份 Runbook、Session 和 Planner。前台资格来自内存采样。
sealed partial class Session
{
    internal Func<CancellationToken, ControlLease> AdaptiveFlowLease;

    partial void FixtureLease(CancellationToken operation, ref bool? claimed, ref ControlLease lease)
    {
        if (AdaptiveFlowLease == null)
            throw new InvalidOperationException("此路径不得申请前台资格。");
        lease = AdaptiveFlowLease(operation);
        claimed = true;
    }
}

static class AdaptiveFlowChecks
{
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    const string Search = "查询";
    const string SearchResult = "查询样本已更新";
    const string Preview = "展开预览";
    const string PreviewResult = "预览样本已展开";
    const string ViewAction = "{\"op\":\"view\",\"id\":0,\"text\":\"\"}";
    const string PointAction = "{\"op\":\"point\",\"id\":0,\"text\":\"click @1,1\"}";
    const string Done = "{\"op\":\"done\",\"id\":0,\"text\":\"已核对样本。\"}";
    static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    static Func<IntPtr, Func<int>, int> capture;

    [MTAThread]
    static int Main()
    {
        Console.OutputEncoding = Utf8;
        try
        {
            RequirePrivateDesktop();
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            Check(!File.Exists(Path.Combine(directory, "RCEasyControl.Capture.dll")) &&
                  !File.Exists(Path.Combine(directory, "RCEasyControl.Graphics.dll")), "测试目录不得包含采集组件。");
            Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", null, EnvironmentVariableTarget.Process);
            GraphicsBridge.InstallLifetimeFixture(
                (window, emit) => (capture ?? throw new InvalidOperationException("发生未请求的画面采集。"))(window, emit),
                (_, __, ___) => throw new InvalidOperationException("任务不得启动持续采集。"),
                _ => { });
            Run().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static async Task Run()
    {
        using var fixture = new Fixture();
        await ControlsFirst(fixture);
        await RoutineKeepsControlsOnly(fixture);
        Console.WriteLine("通过 控件优先、后台点击、结果回读，常规授权后仍仅读取控件。");

        await VisualCapture(fixture.NativeTarget, startVisual: false);
        await VisualCapture(fixture.NativeTarget, startVisual: true);
        await VisualDelivery(fixture.NativeTarget);
        Console.WriteLine("通过 模型请求新画面、首轮直接申请画面、采集时取消，以及仅读取画面的发送。");

        await RouteFallback(fixture);
        Console.WriteLine("通过 自动模式辅助功能、前台确认拒绝、确认后投递及仅后台模式拦截。");

        await Rejections(fixture);
        Console.WriteLine("通过 模型访问拒绝、未授权坐标、过期观察、模型响应前取消和密码控件拦截。");
    }

    static async Task ControlsFirst(Fixture fixture)
    {
        using var run = new Attempt(fixture.NativeTarget);
        string firstToken = null;
        run.Model.Respond = turn =>
        {
            turn.ControlsOnly(canView: true);
            if (turn.Number == 1)
            {
                firstToken = turn.Token;
                return turn.Press(Search, direct: true);
            }
            Check(turn.Number == 2 && turn.Token != firstToken && turn.Has(SearchResult) &&
                  turn.History.Length == 1, "完成点击后应发送新令牌、结果控件和一步历史。");
            return Done;
        };
        await run.Start();
        run.Model.CheckCount(2);
        Check(run.Job.Steps == 1 && run.Scope.CompletedActions == 1 && fixture.NativeClicks == 1 &&
              run.Reviews.Count == 2 && run.Reviews[1].Control?.direct == true &&
              !run.Reviews[1].Title.Contains("前台") && run.Frames.Count == 2 &&
              run.Frames.All(f => f.View.image == null && f.Text.Length == 0 && !f.PointGrant) && run.Job.ModelTurnCompleted,
              "后台路径应逐步确认并核实一次点击，全程只有控件。");
    }

    static async Task RoutineKeepsControlsOnly(Fixture fixture)
    {
        using var run = new Attempt(fixture.NativeTarget);
        int initialClicks = fixture.NativeClicks;
        run.Job.TaskText = run.Job.OriginalRequest = "点击查询";
        run.AllowRoutine = true;
        run.Model.Respond = turn =>
        {
            turn.ControlsOnly(canView: turn.Number == 1);
            if (turn.Number == 1)
                return turn.Press(Search, direct: true);
            Check(turn.Number == 2 && turn.History.Length == 1, "常规点击后应先回读结果。");
            return turn.Action("view", 0, "");
        };
        await Rejected(run.Start(), "回复无效");
        run.Model.CheckCount(2);
        Check(run.Reviews.Count == 1 && run.Job.Steps == 1 && run.Scope.CompletedActions == 1 &&
              fixture.NativeClicks == initialClicks + 1 && run.Frames.All(f => f.View.image == null),
              "常规授权应只覆盖明确要求的后台点击，随后追加的画面请求须拒绝。");
    }

    static async Task VisualCapture(Target target, bool startVisual)
    {
        using var run = new Attempt(target);
        run.Job.StartVisual = startVisual;
        run.Model.Respond = turn =>
        {
            Check(!startVisual && turn.Number == 1, "采集完成前不得发送视觉轮。");
            turn.ControlsOnly(canView: true);
            return turn.Action("view", 0, "");
        };
        int captures = 0;
        capture = (window, emit) =>
        {
            Check(window == target.H && ++captures == 1, "只允许新读一次本次选定窗口。");
            Check(run.Reviews.Count == 1 && run.Reviews[0].ModelAccess &&
                  run.Model.Requests == (startVisual ? 0 : 1) &&
                  run.Frames.Count == (startVisual ? 0 : 1) && run.Scope.Last == null,
                  "画面读取得在访问许可后进行，并在发布前作废上一份观察。");
            Check(emit() == 0, "内存画面应通过正式图像回调。");
            // 让完整自动权限走到采集回调，在正式坐标绑定可能打开输入桌面之前取消。
            run.Stop.Cancel();
            return 0;
        };
        try { await Cancelled(run.Start()); }
        finally { capture = null; }
        run.Model.CheckCount(startVisual ? 0 : 1);
        Check(captures == 1 && run.Scope.Last == null && run.Job.Steps == 0 && !run.Job.ModelTurnCompleted,
              "取消后不得发布画面、操作窗口或记为已完成。");
    }

    static async Task VisualDelivery(Target target)
    {
        // 画面读取可单独授权。关闭坐标能力后可以在隔离桌面观察完整的发送回合。
        using var run = new Attempt(target, visualOnly: true);
        run.Job.StartVisual = true;
        int captures = 0;
        capture = (window, emit) =>
        {
            Check(window == target.H && ++captures == 1, "仅发送本次目标的一张合成画面。");
            return emit();
        };
        run.Model.Respond = turn =>
        {
            Check(turn.Number == 1 && turn.Parts.Length == 2 &&
                  turn.Parts[1]["type"].Equals("image_url") &&
                  ((string)((Map)turn.Parts[1]["image_url"])["url"]).StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal) &&
                  turn.Window["picture"] is Map picture && Equals(picture["width"], 2) &&
                  Equals(picture["height"], 2) && Equals(picture["point_allowed"], false) &&
                  Equals(turn.Window["ocr"], "") && !turn.Policy.Contains(ViewAction),
                  "明确开启的图像轮应包含合成图像且无坐标权限。");
            return Done;
        };
        try { await run.Start(); }
        finally { capture = null; }
        run.Model.CheckCount(1);
        Check(captures == 1 && run.Frames.Single().View.image?.IsFrozen == true &&
              run.Job.ModelTurnCompleted && run.Job.Steps == 0, "画面轮应完成一次只读回答。");
    }

    static async Task RouteFallback(Fixture fixture)
    {
        foreach (bool allow in new[] { false, true })
        {
            using var run = new Attempt(fixture.UiaTarget);
            int leases = 0;
            run.Confirm = review =>
            {
                Check(review.Control?.direct == false && review.Title.Contains("前台") &&
                      review.Warning.Contains("松开") && leases == 0 && fixture.UiaClicks == 0,
                      "辅助功能投递前必须单独确认前台并等待。");
                return allow;
            };
            run.Scope.AdaptiveFlowLease = operation =>
            {
                Check(allow && run.Reviews.Count == 2 && leases++ == 0 && fixture.UiaClicks == 0,
                      "只可在本次独立确认后申请前台资格。");
                return BeginLease(run.Scope, operation);
            };
            run.Model.Respond = turn =>
            {
                turn.ControlsOnly(canView: true);
                if (turn.Number == 1)
                    return turn.Press(Preview, direct: false);
                Check(turn.Number == 2 && turn.Has(PreviewResult) && turn.History.Length == 1,
                      "辅助功能操作后必须回读新结果。");
                return Done;
            };
            if (allow) await run.Start();
            else await Cancelled(run.Start());
            run.Model.CheckCount(allow ? 2 : 1);
            int expected = allow ? 1 : 0;
            Check(run.Reviews.Count == 2 && leases == expected && fixture.UiaClicks == expected &&
                  run.Job.Steps == expected && run.Scope.CompletedActions == expected,
                  "拒绝应零投递，同意后应只有一次辅助功能回执。");
        }
        using var strict = new Attempt(fixture.UiaTarget, strict: true);
        strict.Model.Respond = turn =>
        {
            turn.ControlsOnly(canView: true, strict: true);
            return turn.Press(Preview, direct: false);
        };
        await Rejected(strict.Start(), "不支持后台操作");
        strict.Model.CheckCount(1);
        Check(strict.Reviews.Count == 1 && fixture.UiaClicks == 1 && strict.Job.Steps == 0,
              "仅后台模式应在动作确认和投递之前拦截辅助功能。");
    }

    static ControlLease BeginLease(Session scope, CancellationToken operation)
    {
        var samples = new LeaseSamples();
        string reservation = @"Local\RCEasyControl.AdaptiveFlowChecks." + Guid.NewGuid().ToString("N");
        Check(ControlLease.TryBegin(scope.Target, scope.Token, operation, reservation, _ => samples, false, out var lease),
              "无法建立测试专用前台资格。");
        try
        {
            samples.Switched = true;
            samples.Time += 100;
            lease.Refresh();
            for (int elapsed = 0; elapsed < ControlLease.CountdownMilliseconds; elapsed += 200)
            {
                samples.Time += 200;
                lease.Refresh();
            }
            Check(lease.Ready.Status == TaskStatus.RanToCompletion && lease.Ready.Result, "内存采样应通过切换及静止计时。");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    sealed class LeaseSamples : IControlLeaseSource
    {
        internal ulong Time = 1000;
        internal bool Switched;
        public ControlLeaseObservation Read() => Switched
            ? new ControlLeaseObservation(Time, ControlLeaseWindow.TargetActive, 1100)
            : new ControlLeaseObservation(Time, ControlLeaseWindow.OtherWindow, 900);
        public void Dispose() { }
    }

    static async Task Rejections(Fixture fixture)
    {
        int initialClicks = fixture.NativeClicks;
        using (var denied = new Attempt(fixture.NativeTarget))
        {
            denied.Job.StartVisual = true;
            denied.AllowModel = false;
            await Cancelled(denied.Start());
            denied.Model.CheckCount(0);
            Check(denied.Frames.Count == 0 && denied.Scope.Last == null, "拒绝模型访问不能开始观察。");
        }
        using (var point = new Attempt(fixture.NativeTarget))
        {
            point.Model.Respond = turn => { turn.ControlsOnly(canView: true); return PointAction; };
            await Rejected(point.Start(), "未授权画面操作");
            point.Model.CheckCount(1);
            Check(point.Reviews.Count == 1 && point.Job.Steps == 0, "不得确认或投递未授权坐标动作。");
        }
        using (var stale = new Attempt(fixture.NativeTarget))
        {
            stale.Model.Respond = turn =>
            {
                turn.ControlsOnly(canView: true);
                stale.Scope.Invalidate();
                return turn.Action("view", 0, "");
            };
            await Rejected(stale.Start(), "观察已失效");
            stale.Model.CheckCount(1);
            Check(stale.Frames.Count == 1 && stale.Scope.Last == null && stale.Job.Steps == 0,
                  "已作废的观察令牌不能授权重读画面。");
        }
        using (var late = new Attempt(fixture.NativeTarget))
        {
            var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            late.Model.Respond = turn =>
            {
                turn.ControlsOnly(canView: true);
                return turn.Action("view", 0, "");
            };
            late.Model.BeforeReply = () =>
            {
                arrived.SetResult(true);
                return release.Task;
            };
            late.Model.ReplyMayDisconnect = () => late.Stop.IsCancellationRequested;
            var running = late.Start();
            try
            {
                Check(await Task.WhenAny(arrived.Task, running) == arrived.Task,
                      "取消前应先收到真实模型请求。");
                late.Stop.Cancel();
            }
            finally { release.TrySetResult(true); }
            await Cancelled(running);
            late.Model.CheckCount(1);
            Check(late.Frames.Count == 1 && late.Reviews.Count == 1 && !late.Job.ModelTurnCompleted,
                  "已经取消的模型响应不得触发重新观察。");
        }
        fixture.AddPasswordControl();
        using (var password = new Attempt(fixture.NativeTarget))
        {
            password.Job.StartVisual = true;
            await Rejected(password.Start(), "发现密码控件");
            password.Model.CheckCount(0);
            Check(password.Frames.Count == 0 && password.Reviews.Count == 1 && fixture.NativeClicks == initialClicks,
                  "发现模拟密码控件时应在采集、发送和投递前停止。");
        }
    }

    sealed class Attempt : IDisposable
    {
        internal readonly Session Scope;
        internal readonly FakeModel Model = new FakeModel();
        internal readonly Runbook Job;
        internal readonly CancellationTokenSource Stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        internal readonly List<Review> Reviews = new List<Review>();
        internal readonly List<Frame> Frames = new List<Frame>();
        internal bool AllowModel = true;
        internal bool AllowRoutine;
        internal Func<Review, bool> Confirm = _ => true;

        internal Attempt(Target target, bool strict = false, bool visualOnly = false)
        {
            Scope = new Session(target, strict, picture: true, ocr: !visualOnly, points: !visualOnly, mode: InputPolicy.Automatic);
            Job = new Runbook
            {
                Scope = Scope, Consumer = true,
                TaskText = "请操作当前练习窗口，然后核对窗口状态。",
                OriginalRequest = "请操作当前练习窗口，然后核对窗口状态。",
                Model = new ModelOptions { Url = Model.Url, Model = "adaptive-fixture" },
                ModelLimit = 4,
                Ask = review =>
                {
                    Reviews.Add(review);
                    if (!review.ModelAccess)
                        return Task.FromResult(Confirm(review));
                    Check(Reviews.Count == 1 && Frames.Count == 0 && Model.Requests == 0,
                          "必须在观察和第一轮模型调用前请求访问许可。");
                    if (AllowRoutine)
                    {
                        Check(review.CanOfferRoutine && review.Reusable, "自动模式应允许明确的常规后台操作许可。");
                        review.AllowRoutine = true;
                    }
                    return Task.FromResult(AllowModel);
                },
                Note = _ => { }, Phase = _ => { }, Highlight = (_, __, ___) => { },
                Show = Frames.Add
            };
        }

        internal Task Start() => Job.Start(Stop.Token);

        public void Dispose()
        {
            Scope.End();
            Model.Dispose();
            Stop.Dispose();
        }
    }

    sealed class Turn
    {
        internal readonly int Number;
        internal readonly string Policy;
        internal readonly Map Window;
        internal readonly Map[] Parts;
        internal readonly object[] History;
        internal string Token => (string)Window["token"];
        Map[] Items => ((object[])Window["items"]).Cast<Map>().ToArray();

        internal Turn(int number, string json)
        {
            Number = number;
            var body = (Map)Json.Codec().DeserializeObject(json);
            Check(Equals(body["model"], "adaptive-fixture"), "请求只能使用本地模拟模型。");
            var messages = ((object[])body["messages"]).Cast<Map>().ToArray();
            Policy = (string)messages[0]["content"];
            Parts = ((object[])messages[1]["content"]).Cast<Map>().ToArray();
            var payload = (Map)Json.Codec().DeserializeObject((string)Parts[0]["text"]);
            Window = (Map)payload["window"];
            History = (object[])payload["history"];
        }

        internal void ControlsOnly(bool canView, bool strict = false)
        {
            Check(Parts.Length == 1 && Window["picture"] == null && Equals(Window["ocr"], "") &&
                  Policy.Contains(ViewAction) == canView && Equals(Window["background_only"], strict) &&
                  !string.IsNullOrEmpty(Token), "控件轮的画面、文字识别、读取权限或后台状态有误。");
        }

        internal string Action(string op, int id, string text) => Json.Dump(new { op, id, text, token = Token });

        internal bool Has(string name) => Items.Any(item => Equals(item["name"], name));

        internal string Press(string name, bool direct)
        {
            var item = Items.Single(i => Equals(i["name"], name) && Equals(i["op"], "press"));
            Check(Equals(item["background"], direct), "模型收到错误的控件投递途径。");
            return Action("press", (int)item["id"], "");
        }
    }

    sealed class FakeModel : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Task server;
        int requests;
        volatile bool disposing;
        Exception error;
        internal Func<Turn, string> Respond = _ => throw new InvalidOperationException("发生未计划的模型调用。");
        internal Func<Task> BeforeReply;
        internal Func<bool> ReplyMayDisconnect;
        internal int Requests => Volatile.Read(ref requests);
        internal string Url { get; }

        internal FakeModel()
        {
            listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture) +
                  "/v1/chat/completions";
            server = Serve();
        }

        async Task Serve()
        {
            try
            {
                while (!disposing)
                {
                    using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    var number = Interlocked.Increment(ref requests);
                    client.ReceiveTimeout = client.SendTimeout = 2500;
                    using var stream = client.GetStream();
                    Check(ReadLine(stream) == "POST /v1/chat/completions HTTP/1.1", "模型回环路由错误。");
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (string line = ReadLine(stream); line.Length != 0; line = ReadLine(stream))
                    {
                        int split = line.IndexOf(':');
                        Check(split > 0 && headers.Count < 32, "HTTP 请求头不完整。");
                        headers.Add(line.Substring(0, split), line.Substring(split + 1).Trim());
                    }
                    Check(!headers.ContainsKey("Authorization") && !headers.ContainsKey("Cookie"), "回环不应携带凭据。");
                    int size = int.Parse(headers["Content-Length"], CultureInfo.InvariantCulture);
                    Check(size > 0 && size <= 128 * 1024, "回环请求体超出测试范围。");
                    if (headers.ContainsKey("Expect"))
                        Write(stream, "HTTP/1.1 100 Continue\r\n\r\n");
                    var bytes = new byte[size];
                    for (int offset = 0; offset < size;)
                    {
                        int count = stream.Read(bytes, offset, size - offset);
                        Check(count > 0, "回环请求体已截断。");
                        offset += count;
                    }
                    string content = Respond(new Turn(number, Utf8.GetString(bytes)));
                    byte[] reply = Utf8.GetBytes(Json.Dump(new { choices = new[] { new { message = new { content } } } }));
                    if (BeforeReply != null)
                        await BeforeReply().ConfigureAwait(false);
                    try
                    {
                        Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " +
                              reply.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
                        stream.Write(reply, 0, reply.Length);
                    }
                    catch (IOException) when (ReplyMayDisconnect?.Invoke() == true) { /* 客户端可能先关闭连接。 */ }
                }
            }
            catch (Exception failure) when (!disposing) { Volatile.Write(ref error, failure); }
            catch (SocketException) when (disposing) { }
            catch (ObjectDisposedException) when (disposing) { }
        }

        static string ReadLine(Stream stream)
        {
            var line = new StringBuilder();
            while (line.Length < 8192)
            {
                int value = stream.ReadByte();
                Check(value >= 0 && value <= 127, "回环请求头提前结束。");
                if (value == '\r')
                {
                    Check(stream.ReadByte() == '\n', "回环请求行换行无效。");
                    return line.ToString();
                }
                line.Append((char)value);
            }
            throw new InvalidDataException("回环请求行超长。");
        }

        static void Write(Stream stream, string value)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
        }

        internal void CheckCount(int count)
        {
            var failure = Volatile.Read(ref error);
            if (failure != null)
                throw new InvalidOperationException("本地模拟模型拒绝了请求。", failure);
            Check(Requests == count, "模型实际请求数与预期不符。");
        }

        public void Dispose()
        {
            disposing = true;
            listener.Stop();
            Check(server.Wait(3500), "本地模拟模型未退出。");
        }
    }

    sealed class Fixture : IDisposable
    {
        sealed class NativeForm : Forms.Form
        {
            protected override bool ShowWithoutActivation => true;
        }

        readonly Thread thread;
        readonly TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher dispatcher;
        Forms.Form nativeForm;
        int nativeClicks, uiaClicks;
        internal int NativeClicks => Volatile.Read(ref nativeClicks);
        internal int UiaClicks => Volatile.Read(ref uiaClicks);
        internal Target NativeTarget { get; private set; }
        internal Target UiaTarget { get; private set; }

        internal Fixture()
        {
            thread = new Thread(Show) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Check(ready.Task.Wait(6000), "模拟窗口未启动。");
            ready.Task.GetAwaiter().GetResult();
        }

        void Show()
        {
            try
            {
                RequirePrivateDesktop();
                dispatcher = Dispatcher.CurrentDispatcher;
                using var native = new NativeForm { Text = "后台操作练习", ShowInTaskbar = false,
                    StartPosition = Forms.FormStartPosition.Manual, Bounds = new Rectangle(16, 24, 310, 160) };
                nativeForm = native;
                var search = new Forms.Button { Text = Search, Left = 16, Top = 12, Width = 110 };
                var nativeStatus = new Forms.Label { Text = "等待查询", Left = 16, Top = 56, Width = 220 };
                search.Click += (_, __) => { nativeStatus.Text = SearchResult; Interlocked.Increment(ref nativeClicks); };
                native.Controls.Add(search);
                native.Controls.Add(nativeStatus);

                using var uia = new HwndSource(new HwndSourceParameters("辅助功能练习", 310, 160)
                {
                    PositionX = 350, PositionY = 24, WindowStyle = unchecked((int)0x80C80000), ExtendedWindowStyle = 0x08000080
                });
                var preview = new Button { Content = Preview, Height = 32 };
                var uiaStatus = new TextBlock { Text = "等待展开" };
                preview.Click += (_, __) => { uiaStatus.Text = PreviewResult; Interlocked.Increment(ref uiaClicks); };
                var panel = new StackPanel { Margin = new System.Windows.Thickness(12) };
                panel.Children.Add(preview);
                panel.Children.Add(uiaStatus);
                uia.RootVisual = panel;

                native.Show();
                Native.ShowWindow(uia.Handle, 4);
                NativeTarget = Identify(native.Handle, native.Text);
                UiaTarget = Identify(uia.Handle, "辅助功能练习");
                dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => ready.SetResult(true)));
                Dispatcher.Run();
            }
            catch (Exception failure) { ready.TrySetException(failure); }
        }

        static Target Identify(IntPtr window, string title)
        {
            using var process = Process.GetCurrentProcess();
            return new Target { H = window, Pid = process.Id, Start = Native.Start(process.Id), Title = title, Exe = "窗口夹具" };
        }

        internal void AddPasswordControl() => dispatcher.Invoke(() =>
            nativeForm.Controls.Add(new Forms.TextBox { UseSystemPasswordChar = true, Left = 16, Top = 82, Width = 110 }));

        public void Dispose()
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            Check(thread.Join(4000), "模拟窗口线程未退出。");
        }
    }

    static async Task Cancelled(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("此任务本应取消。");
    }

    static async Task Rejected(Task task, string message)
    {
        try { await task; }
        catch (Exception error) when (error.Message.Contains(message)) { return; }
        throw new InvalidOperationException("此任务本应拒绝。");
    }

    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static void RequirePrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Check(desktop != IntPtr.Zero &&
              QueryDesktopInput(desktop, 6, out int receivesInput, sizeof(int), out _) && receivesInput == 0 &&
              QueryDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
              name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
              Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _),
              "须通过 PrivateRun 在隔离桌面运行。");
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    static extern bool QueryDesktopInput(IntPtr desktop, int index, out int receivesInput, int size, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool QueryDesktopName(IntPtr desktop, int index, StringBuilder name, int size, out int needed);
}
