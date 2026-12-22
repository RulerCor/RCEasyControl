using System;
using System.Collections;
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
using Forms = System.Windows.Forms;
using Map = System.Collections.Generic.Dictionary<string, object>;

static class ModelTurnChecks
{
    const string Title = "规划耗时查询夹具", ButtonName = "查询样本", ResultPrefix = "样本结果 ";
    const string LocalTask = "点击「" + ButtonName + "」";
    const string ModelName = "deterministic-fixture", ApiPath = "/v1/chat/completions";
    const int GetCount = 0x8120, GetClickStamp = 0x8121, GetActivation = 0x8122;
    const int Warmups = 3;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly int[][] Orders =
    {
        new[] { 0, 1, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 },
        new[] { 2, 1, 0 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }
    };
    static readonly string[] Modes = { "local", "stub_zero", "stub_delay" };

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            string desktop = RequirePrivateDesktop();
            if (args.Length == 1 && args[0] == "--fixture")
            {
                Require(Console.IsInputRedirected && Console.IsOutputRedirected && Console.ReadLine() == desktop,
                    "夹具必须由同一隔离桌面的台架启动。");
                ServeWindow();
                return 0;
            }
            Require(args.Length == 2, "参数为测量轮数和模拟延迟毫秒。");
            int rounds = int.Parse(args[0], Invariant), delay = int.Parse(args[1], Invariant);
            Require(rounds >= 1 && rounds + Warmups <= 50 && delay >= 1 && delay <= 250, "参数超出测量上限。");
            using (var total = new CancellationTokenSource(TimeSpan.FromSeconds(55)))
            using (var model = new Loopback())
            using (var window = new Fixture(desktop))
            using (var csv = new StreamWriter("samples.csv", false, new UTF8Encoding(false)) { AutoFlush = true })
            {
                csv.WriteLine("phase,round,position,mode,configured_wait_ms,initial_ms,click_ms,readback_ms,finish_ms," +
                    "click_to_readback_ms,readback_to_finish_ms,queue_ms,scan_total_ms,control_ms,session_readback_ms," +
                    "planner_total_ms,consent_total_ms,planner_minus_stub_wait_ms,requests,stub_wait_1_ms,stub_wait_2_ms," +
                    "data_consents,action_consents,steps,clicks,before,expected,observed,stop_warning,final,readback_ok,view_route");
                int sequence = 0;
                for (int round = -Warmups; round < rounds; round++)
                {
                    var order = Orders[(round + Orders.Length) % Orders.Length];
                    for (int position = 0; position < order.Length; position++)
                    {
                        total.Token.ThrowIfCancellationRequested();
                        Require(RequirePrivateDesktop() == desktop, "台架已离开隔离桌面。");
                        using (var trial = CancellationTokenSource.CreateLinkedTokenSource(total.Token))
                        {
                            trial.CancelAfter(TimeSpan.FromSeconds(4));
                            try
                            {
                                int mode = order[position];
                                var turn = new Turn(++sequence, mode == 2 ? delay : 0);
                                Measure(window, model, turn, mode, round, position, csv, trial.Token).GetAwaiter().GetResult();
                            }
                            catch (Exception error)
                            {
                                throw new CheckFailure("第 " + (round + 1) + " 轮，第 " + (position + 1) + " 组，" + Explain(error));
                            }
                        }
                    }
                }
                window.Finish();
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(Explain(error));
            return 1;
        }
    }

    static async Task Measure(Fixture window, Loopback model, Turn turn, int mode, int round, int position,
        StreamWriter csv, CancellationToken ct)
    {
        bool ai = mode != 0;
        model.SetTurn(turn);
        var session = new Session(window.Target, strict: true, picture: false, ocr: false, points: false);
        try
        {
            int dataConsents = 0, actionConsents = 0;
            long start = 0, seen = 0, returned = 0;
            Frame initial = null, readback = null;
            var job = new Runbook
            {
                Scope = session,
                TaskText = ai ? turn.Task : LocalTask,
                Model = ai ? new ModelOptions { Url = model.Url, Model = ModelName } : null,
                ModelLimit = 2,
                Phase = _ => { },
                Note = _ => { },
                Highlight = (frame, item, point) =>
                {
                    Require(frame == initial && point == null && IsButton(item), "解析后的动作超出夹具按钮。");
                },
                Ask = review =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (ai && review.Title == "允许模型读取此窗口？")
                    {
                        Require(dataConsents++ == 0 && initial == null, "模型读取确认次数或时序异常。");
                    }
                    else
                    {
                        Require(review.Title == "确认控件操作" && actionConsents++ == 0 &&
                            review.Snapshot == initial && IsButton(review.Control), "单步确认不匹配。");
                    }
                    return Task.FromResult(true);
                }
            };
            job.Show = frame =>
            {
                long stamp = Stopwatch.GetTimestamp();
                if (initial == null)
                {
                    initial = frame;
                    seen = stamp;
                    CheckFrame(initial, session, turn.Sequence - 1);
                }
                else
                {
                    Require(readback == null && job.Steps == 1, "产品发布了额外观察。");
                    readback = frame;
                    returned = stamp;
                }
            };

            start = Stopwatch.GetTimestamp();
            await job.Start(ct).ConfigureAwait(false);
            long finished = Stopwatch.GetTimestamp();

            // Validate receipts after the measured interval.
            Require(turn.Error == null, turn.Error ?? "回环处理失败。");
            Require(initial != null && readback != null && readback != initial &&
                readback.View.token != initial.View.token && session.Last == readback, "未发布新的回读帧。");
            string observed = CheckFrame(readback, session, turn.Sequence);
            Require(session.StopWarning == null && job.Steps == 1 && job.Final == (ai ? "模型报告完成" : "步骤已执行") &&
                job.ModelTurnCompleted == ai && dataConsents == (ai ? 1 : 0) && actionConsents == 1,
                "任务状态或确认回执异常。");
            int count = checked((int)window.ReadReceipt(GetCount));
            long click = window.ReadReceipt(GetClickStamp);
            Require(count == turn.Sequence && window.ReadReceipt(GetActivation) == 0 &&
                start <= seen && seen <= click && click <= returned && returned <= finished, "按钮或时间戳回执异常。");
            Require(turn.Replies == (ai ? 2 : 0) && turn.Requests == (ai ? 2 : 0), "模型请求数异常。");

            var entry = Ledger.Shared.GetSnapshot().Tasks[0];
            Require(entry.Id == session.Activity.Id && entry.Succeeded, "缺少成功的产品阶段账本。");
            double queue = Phase(entry, ActivityJournal.PhaseKind.QueueWait, 1);
            double readbackMs = Phase(entry, ActivityJournal.PhaseKind.ReadBack, 1);
            double scanMs = Phase(entry, ActivityJournal.PhaseKind.Read, 2);
            double controlMs = Phase(entry, ActivityJournal.PhaseKind.Control, 1);
            double plannerMs = Phase(entry, ActivityJournal.PhaseKind.Model, turn.Requests);
            double consentMs = Phase(entry, ActivityJournal.PhaseKind.Consent, ai ? 2 : 1);
            double wait1 = turn.WaitMs[0], wait2 = turn.WaitMs[1];

            csv.WriteLine(string.Join(",", new[]
            {
                round < 0 ? "warmup" : "sample", (round + 1).ToString(Invariant), (position + 1).ToString(Invariant),
                Modes[mode], turn.Delay.ToString(Invariant), F(Ms(seen - start)), F(Ms(click - start)), F(Ms(returned - start)),
                F(Ms(finished - start)), F(Ms(returned - click)), F(Ms(finished - returned)), F(queue),
                F(scanMs), F(controlMs), F(readbackMs), F(plannerMs), F(consentMs),
                F(plannerMs - wait1 - wait2), turn.Requests.ToString(Invariant), ai ? F(wait1) : "", ai ? F(wait2) : "",
                dataConsents.ToString(Invariant), actionConsents.ToString(Invariant), job.Steps.ToString(Invariant), "1",
                Result(turn.Sequence - 1), Result(turn.Sequence), observed, "0", job.Final, "1",
                readback.View.classic ? "classic" : "uia"
            }));
        }
        finally { session.End(); }
    }

    static double Phase(ActivityJournal.TaskSummary entry, ActivityJournal.PhaseKind kind, int count)
    {
        var phase = entry.Phases.SingleOrDefault(p => p.Kind == kind);
        Require(phase.Succeeded == count && phase.Failed == 0, "阶段次数不符。");
        return phase.Total.TotalMilliseconds;
    }

    static string CheckFrame(Frame frame, Session session, int expected)
    {
        Require(frame.View.target == session.Target && frame.View.image == null && !frame.PointGrant &&
            !frame.FocusChanged && !frame.View.truncated && frame.View.items.Count(IsButton) == 1,
            "观察范围异常或缺少后台按钮。");
        string result = Result(expected);
        Require(frame.View.items.Count(i => i.name == result && string.IsNullOrEmpty(i.op)) == 1, "结果文字回执不匹配。");
        return result;
    }

    static bool IsButton(Item item) => item != null && item.name == ButtonName &&
        item.op == "press" && item.IsDirect("press");
    static string Result(int n) => ResultPrefix + n.ToString("D4", Invariant);
    static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;
    static string F(double value) => value.ToString("F6", Invariant);

    sealed class Turn
    {
        internal readonly int Sequence, Delay;
        internal readonly double[] WaitMs = new double[2];
        internal volatile int Requests, Replies;
        internal volatile string Error;
        internal string Task => "请查询一次样本，核对结果显示「" + Result(Sequence) + "」，然后报告结果。";

        internal Turn(int sequence, int delay) { Sequence = sequence; Delay = delay; }

        internal byte[] Reply(string request, int index)
        {
            Require(index < 2, "收到额外模型请求。");
            var body = ReadMap(request);
            var messages = ((IList)body["messages"]).Cast<Map>().ToArray();
            var parts = ((IList)messages.Last()["content"]).Cast<Map>().ToArray();
            Require(Equals(body["model"], ModelName) && Equals(body["stream"], false) && messages.Length == 2 &&
                Equals(messages.Last()["role"], "user") && parts.Length == 1 && Equals(parts[0]["type"], "text"),
                "回环请求结构不匹配。");

            var data = ReadMap((string)parts[0]["text"]);
            var window = (Map)data["window"];
            var rows = ((IList)window["items"]).Cast<Map>().ToArray();
            var buttons = rows.Where(i => Equals(i["name"], ButtonName) && Equals(i["op"], "press") &&
                Equals(i["background"], true)).ToArray();
            var history = (IList)data["history"];
            Require(Equals(data["task"], Task) && Equals(window["background_only"], true) &&
                Equals(window["truncated"], false) && window["picture"] == null && Equals(window["ocr"], "") &&
                history.Count == index && buttons.Length == 1, "回环请求缺少本轮无画面的后台观察。");
            Require(rows.Count(row => Equals(row["name"], Result(Sequence - 1 + index))) == 1,
                "回环响应缺少相应的按钮前后证据。");

            var token = (string)window["token"];
            Require(Guid.TryParseExact(token, "N", out _), "观察令牌格式异常。");
            string step = Json.Dump(new
            {
                op = index == 0 ? "press" : "done",
                id = index == 0 ? (int)buttons[0]["id"] : 0,
                text = index == 0 ? "" : Result(Sequence),
                token
            });
            return Encoding.UTF8.GetBytes(Json.Dump(new { choices = new[] { new { message = new { content = step } } } }));
        }
    }

    static Map ReadMap(string json) => Json.Codec().Deserialize<Map>(json);

    // Runbook owns the real Planner client. Only this loopback listener supplies model replies.
    sealed class Loopback : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Thread worker;
        volatile bool stopping;
        volatile Turn current;
        internal readonly string Url;

        internal Loopback()
        {
            listener.Start(2);
            Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(Invariant) + ApiPath;
            worker = new Thread(Serve) { IsBackground = true };
            worker.Start();
        }

        internal void SetTurn(Turn turn) { current = turn; }

        void Serve()
        {
            while (!stopping)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) when (stopping) { return; }
                catch (ObjectDisposedException) when (stopping) { return; }
                using (client)
                {
                    var turn = current;
                    try
                    {
                        Require(turn != null, "本地指令期间出现模型请求。");
                        int index = turn.Requests++;
                        client.ReceiveTimeout = client.SendTimeout = 2200;
                        client.NoDelay = true;
                        using (var stream = client.GetStream())
                        using (var input = new BufferedStream(stream, 4096))
                        {
                            string request = ReadRequest(input, stream);
                            byte[] reply = turn.Reply(request, index);
                            if (turn.Delay > 0)
                            {
                                long before = Stopwatch.GetTimestamp();
                                Thread.Sleep(turn.Delay);
                                turn.WaitMs[index] = Ms(Stopwatch.GetTimestamp() - before);
                            }
                            turn.Replies = index + 1;
                            WriteAscii(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\n" +
                                "Content-Length: " + reply.Length.ToString(Invariant) + "\r\nConnection: close\r\n\r\n");
                            stream.Write(reply, 0, reply.Length);
                        }
                    }
                    catch (Exception error)
                    {
                        if (turn != null)
                            turn.Error = Explain(error);
                    }
                }
            }
        }

        static string ReadRequest(Stream input, Stream output)
        {
            Require(ReadLine(input) == "POST " + ApiPath + " HTTP/1.1", "回环请求路径或方法不匹配。");
            int length = -1;
            bool expectContinue = false, ended = false;
            for (int i = 0; i < 40; i++)
            {
                string line = ReadLine(input);
                if (line.Length == 0) { ended = true; break; }
                int split = line.IndexOf(':');
                Require(split > 0, "请求头格式异常。");
                string field = line.Substring(0, split).ToLowerInvariant();
                string value = line.Substring(split + 1).Trim();
                Require(field != "authorization" && field != "proxy-authorization" && field != "transfer-encoding",
                    "只接受无认证的固定长度回环请求。");
                if (field == "content-length")
                {
                    Require(length < 0 && int.TryParse(value, NumberStyles.None, Invariant, out length), "请求长度无效。");
                }
                if (field == "expect")
                    expectContinue = value.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
            }
            Require(ended && length > 0 && length < 65536, "回环请求头或请求长度超限。");
            if (expectContinue)
                WriteAscii(output, "HTTP/1.1 100 Continue\r\n\r\n");
            var bytes = new byte[length];
            for (int offset = 0; offset < length;)
            {
                int obtained = input.Read(bytes, offset, length - offset);
                Require(obtained > 0, "模型请求体不完整。");
                offset += obtained;
            }
            return Encoding.UTF8.GetString(bytes);
        }

        static string ReadLine(Stream input)
        {
            var line = new StringBuilder();
            for (int i = 0; i < 2048; i++)
            {
                int next = input.ReadByte();
                Require(next >= 0, "回环请求过早结束。");
                if (next == '\r')
                {
                    Require(input.ReadByte() == '\n', "回环请求换行无效。");
                    return line.ToString();
                }
                line.Append((char)next);
            }
            throw new CheckFailure("回环请求头过长。");
        }

        static void WriteAscii(Stream output, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            output.Write(bytes, 0, bytes.Length);
        }

        public void Dispose()
        {
            stopping = true;
            listener.Stop();
            worker.Join(3000);
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly Target Target;

        internal Fixture(string desktop)
        {
            child = Process.Start(new ProcessStartInfo(typeof(ModelTurnChecks).Assembly.Location, "--fixture")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            });
            try
            {
                child.StandardInput.WriteLine(desktop);
                var ready = child.StandardOutput.ReadLineAsync();
                Require(ready.Wait(5000) && long.TryParse(ready.Result, NumberStyles.None, Invariant, out _),
                    "隔离窗体没有就绪。");
                Target = new Target
                {
                    H = new IntPtr(long.Parse(ready.Result, Invariant)), Pid = child.Id,
                    Start = child.StartTime.ToUniversalTime().Ticks, Title = Title, Exe = "ModelTurnChecks"
                };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }

        internal long ReadReceipt(int message)
        {
            Target.Check();
            Require(SendMessageTimeout(Target.H, message, IntPtr.Zero, IntPtr.Zero, 0x23, 1000, out IntPtr value) != IntPtr.Zero,
                "夹具未返回计数或时间戳。");
            return value.ToInt64();
        }

        internal void Finish()
        {
            child.StandardInput.Close();
            Require(child.WaitForExit(2500) && child.ExitCode == 0, "夹具未正常关闭。");
        }

        public void Dispose()
        {
            using (child)
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(1500) && !child.HasExited)
                {
                    child.Kill();
                    child.WaitForExit(1500);
                }
            }
        }
    }

    static void ServeWindow()
    {
        Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException);
        using (var window = new QueryWindow())
        {
            window.Shown += (_, __) =>
            {
                IntPtr handle = window.Handle;
                Console.WriteLine(handle.ToInt64().ToString(Invariant));
                new Thread(() =>
                {
                    Console.ReadLine();
                    PostMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
                }) { IsBackground = true }.Start();
            };
            Forms.Application.Run(window);
            Require(!window.ActivatedUnexpectedly, "隔离夹具曾被激活。");
        }
    }

    sealed class QueryWindow : Forms.Form
    {
        int clicks;
        long lastClick;
        internal bool ActivatedUnexpectedly;

        internal QueryWindow()
        {
            Text = Title;
            ClientSize = new Size(270, 120);
            StartPosition = Forms.FormStartPosition.Manual;
            Location = new Point(24, 24);
            ShowInTaskbar = false;
            var button = new Forms.Button { Left = 14, Top = 14, Width = 110, Text = ButtonName, TabStop = false };
            var result = new Forms.Label { Left = 14, Top = 62, Width = 210, Text = Result(0) };
            Controls.AddRange(new Forms.Control[] { button, result });
            button.Click += (_, __) =>
            {
                lastClick = Stopwatch.GetTimestamp();
                result.Text = Result(++clicks);
            };
        }

        protected override bool ShowWithoutActivation => true;

        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return parameters;
            }
        }

        protected override void WndProc(ref Forms.Message message)
        {
            switch (message.Msg)
            {
                case GetCount: message.Result = new IntPtr(clicks); return;
                case GetClickStamp: message.Result = new IntPtr(lastClick); return;
                case GetActivation: message.Result = new IntPtr(ActivatedUnexpectedly ? 1 : 0); return;
                case 0x0006: ActivatedUnexpectedly |= (message.WParam.ToInt64() & 0xffff) != 0; break; // WM_ACTIVATE
            }
            base.WndProc(ref message);
        }
    }

    static string RequirePrivateDesktop()
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Require(desktop != IntPtr.Zero &&
            GetDesktopInput(desktop, 6, out int receivesInput, sizeof(int), out _) && receivesInput == 0 &&
            GetDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _),
            "须通过 PrivateRun 在不接收输入的隔离桌面运行。");
        return name.ToString();
    }

    static void Require(bool good, string message)
    {
        if (!good) throw new CheckFailure(message);
    }

    static string Explain(Exception error) =>
        error is CheckFailure ? error.Message : error.GetType().Name;

    sealed class CheckFailure : Exception { internal CheckFailure(string message) : base(message) { } }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetDesktopInput(IntPtr h, int index, out int input, int length, out int required);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool GetDesktopName(IntPtr h, int index, StringBuilder name, int length, out int required);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, int message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool PostMessage(IntPtr h, int message, IntPtr wParam, IntPtr lParam);
}
