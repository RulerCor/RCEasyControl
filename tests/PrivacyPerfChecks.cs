using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

static class PrivacyPerfChecks
{
    internal static int Workers = 1;
    const string Title = "确认前复查夹具", EditName = "测试输入", ButtonName = "更新结果";
    static readonly string[] Choices = { "蓝色", "绿色", "黄色", "紫色" };
    static readonly CultureInfo Format = CultureInfo.InvariantCulture;
    static readonly CancellationToken None = CancellationToken.None;

    [MTAThread]
    static int Main(string[] args)
    {
        Encoding initialInput = Console.InputEncoding;
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            RequirePrivateDesktop();
            if (args.Length == 3 && args[0] == "--fixture")
            {
                Check(Console.IsInputRedirected && Console.IsOutputRedirected && Console.ReadLine() == "启动", "缺少夹具启动回执。");
                Exception failure = null;
                var ui = new Thread(() =>
                {
                    try
                    {
                        RequirePrivateDesktop();
                        Forms.Application.Run(new FixtureForm(Number(args[1]), args[2] == "click"));
                    }
                    catch (Exception error) { failure = error; }
                });
                ui.SetApartmentState(ApartmentState.STA);
                ui.Start();
                ui.Join();
                if (failure != null)
                    throw failure;
                return 0;
            }

            Check(args.Length == 2, "用法：通过 PrivateRun 提供测试场景与配对次数。");
            string name = args[0];
            int pairs = Number(args[1]);
            Check(pairs >= 100 && pairs <= 250, "每个 A/B 对照须采样 100 至 250 对。");
            if (name == "safety" || name == "production")
                Safety(name == "production" ? new[] { 2 } : new[] { 1, 2, 3 });
            else
            {
                bool click = name.StartsWith("click", StringComparison.Ordinal);
                bool batch = name == "batch16";
                int controls = name == "fill4" || name == "click4" ? 4 : name == "click24" ? 24 : 16;
                Check(click && (name == "click4" || name == "click16" || name == "click24") || batch || name == "fill4", "未知测试场景。");
                Run(name, controls, click, batch, pairs);
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("确认前复查测试失败。" + error.GetBaseException().Message);
            return 1;
        }
        finally
        {
            // The test parent and later programs can share a Windows console.
            Console.InputEncoding = initialInput;
        }
    }

    static void Run(string name, int controls, bool click, bool batch, int pairs)
    {
        using (var fixture = new Fixture(controls, click))
        using (var client = Process.GetCurrentProcess())
        using (var csv = new StreamWriter(name + ".csv", false, new UTF8Encoding(true)) { AutoFlush = true })
        {
            var session = CreateSession(fixture);
            try
            {
                csv.WriteLine("对照路数,配对,组内顺序,实际路数,总轮次,总耗时毫秒,定位毫秒,确认前毫秒,确认到回读毫秒,动作回执毫秒,客户端CPU毫秒,夹具CPU毫秒,客户端周期,夹具周期,确认次数,写消息数,点击消息数,写事件数,点击事件数,写回读,点击回读,预期选项,匹配选项,实际选项,写入值轮次");
                var rows = new List<Sample>();
                int round = 0;
                for (int pair = -6; pair < pairs; pair++)
                {
                    for (int comparison = 0; comparison < 2; comparison++)
                    {
                        int other = 2 + ((pair + comparison) & 1);
                        for (int order = 0; order < 2; order++)
                        {
                            Workers = ((pair + order) & 1) == 0 ? 1 : other;
                            var row = Measure(fixture, session, client, controls, click, batch, ++round, (pair + other) & 3);
                            if (pair >= 0)
                            {
                                row.Comparison = other;
                                row.Pair = pair + 1;
                                row.Order = order + 1;
                                csv.WriteLine(row.Csv());
                                rows.Add(row);
                            }
                        }
                    }
                }
                foreach (var group in rows.GroupBy(s => new { s.Comparison, s.Workers }).OrderBy(g => g.Key.Comparison).ThenBy(g => g.Key.Workers))
                {
                    Console.WriteLine("{0} 对照 1/{1}，{2} 路，{3} 样本，确认、消息、事件和回读全部通过。",
                        name, group.Key.Comparison, group.Key.Workers, group.Count());
                    Summary("总耗时", group.Select(s => s.Total));
                    Summary("确认前", group.Select(s => s.Confirmation));
                    Summary("确认到回读", group.Select(s => s.AfterConfirm));
                    Summary("动作回执", group.Select(s => s.ReceiptTime));
                    Console.WriteLine("  CPU 合计 {0:F2} / {1:F2} ms（客户端 / 夹具），周期合计 {2} / {3}。",
                        group.Sum(s => s.ClientCpu), group.Sum(s => s.FixtureCpu), group.Sum(s => (decimal)s.ClientCycles), group.Sum(s => (decimal)s.FixtureCycles));
                }
                foreach (int other in new[] { 2, 3 })
                {
                    var paired = rows.Where(s => s.Comparison == other).GroupBy(s => s.Pair);
                    Summary("配对总耗时差（候选减基线）", paired.Select(g => g.Single(s => s.Workers == other).Total - g.Single(s => s.Workers == 1).Total));
                }
            }
            finally { session.End(); }
        }
    }

    static Sample Measure(Fixture fixture, Session session, Process client, int controls, bool click, bool batch, int round, int choice)
    {
        fixture.Command("准备 " + round + " " + choice);
        Frame frame = click ? null : Observe(session, controls);
        var clientBefore = Cpu.Read(client);
        var fixtureBefore = Cpu.Read(fixture.Process);
        long began = Stopwatch.GetTimestamp();
        if (click)
            frame = Observe(session, controls);
        var item = frame.View.items.Single(i => click ? i.name.StartsWith(Marker(round), StringComparison.Ordinal) : i.name == EditName);
        Check(item.direct && item.op == (click ? "press" : "set"), "观察缺少可定向的夹具控件。");
        int chosen = click ? Array.IndexOf(Choices, item.name.Substring(Marker(round).Length)) : batch ? 0 : -1;
        int expectedChoice = click ? choice : chosen;
        var step = new Step { id = item.id, op = item.op, text = click ? null : EditValue(round) };
        var button = batch ? Press(frame) : null;
        long located = Stopwatch.GetTimestamp(), approved = 0;
        int approvals = 0;
        Task<bool> Approve(Review review)
        {
            approved = Stopwatch.GetTimestamp();
            Check(++approvals == 1 && (batch ? review.Title == "确认 2 步后台操作" :
                review.Snapshot == frame && review.Control == item && review.Pointer == null), "确认内容或次数不符。");
            return Task.FromResult(true);
        }
        var result = batch ? Batch(session, frame, step, button, Approve, None).GetAwaiter().GetResult() :
            Act(session, frame, step, Approve, None).GetAwaiter().GetResult();
        long done = Stopwatch.GetTimestamp();
        var clientAfter = Cpu.Read(client);
        var fixtureAfter = Cpu.Read(fixture.Process);
        var audit = fixture.Audit();
        bool writeBack = !click && result.View.items.Any(i => i.name == Written(round));
        bool clickBack = (click || batch) && result.View.items.Any(i => i.name == Clicked(round));
        Check(approvals == 1 && !result.FocusChanged && result == session.Last && result.PreviousToken == frame.View.token &&
            result.View.target == fixture.Target && result.View.classic && result.View.items.Count == controls && !result.View.truncated,
            "回读观察没有绑定到同一窗体和原观察。");
        bool writes = !click, presses = click || batch;
        Check(audit.WriteMessages == (writes ? 1 : 0) && audit.Writes == (writes ? 1 : 0) && writeBack == writes &&
            audit.ClickMessages == (presses ? 1 : 0) && audit.Clicks == (presses ? 1 : 0) && clickBack == presses &&
            (!writes || audit.ValueRound == round) && audit.Chosen == chosen && chosen == expectedChoice && (!batch || audit.WriteTime < audit.ReceiptTime) &&
            audit.ReceiptTime >= approved && audit.ReceiptTime <= done,
            $"动作回执不匹配。{round} 轮，写入 {audit.WriteMessages}/{audit.Writes}/{writeBack}，点击 {audit.ClickMessages}/{audit.Clicks}/{clickBack}，选项 {audit.Chosen}/{chosen}，写入轮次 {audit.ValueRound}。");
        return new Sample
        {
            Workers = Workers,
            Round = round,
            ExpectedChoice = expectedChoice,
            SelectedChoice = chosen,
            Total = Ms(done - began),
            Locate = Ms(located - began),
            Confirmation = Ms(approved - located),
            AfterConfirm = Ms(done - approved),
            ReceiptTime = Ms(audit.ReceiptTime - began),
            ClientCpu = (clientAfter.Ticks - clientBefore.Ticks) / 10000.0,
            FixtureCpu = (fixtureAfter.Ticks - fixtureBefore.Ticks) / 10000.0,
            ClientCycles = clientAfter.Cycles - clientBefore.Cycles,
            FixtureCycles = fixtureAfter.Cycles - fixtureBefore.Cycles,
            Approvals = approvals,
            Audit = audit,
            WriteBack = writeBack,
            ClickBack = clickBack
        };
    }

    static void Safety(int[] modes)
    {
        foreach (int workers in modes)
            using (var fixture = new Fixture(16, false))
            {
                Workers = workers;
                var session = CreateSession(fixture);
                int prompts = 0;
                Task<bool> Prompt(Review _)
                {
                    prompts++;
                    return Task.FromResult(true);
                }
                var known = fixture.Target;
                var wrong = new Target { H = known.H, Pid = known.Pid, Start = known.Start - 1 };
                Reject(() => Desktop.CheckPrivacy(wrong, None, forConfirmation: true), "身份改变");
                try
                {
                    fixture.Command("准备 1 0");
                    foreach (string protection in new[] { "样式", "掩码", "状态", "隐藏状态", "根状态", "嵌套掩码" })
                        foreach (bool batch in new[] { false, true })
                        {
                            var initial = Observe(session, 16);
                            fixture.Command(protection);
                            Reject(() => StartAction(session, initial, batch, Prompt, None).GetAwaiter().GetResult(), Desktop.Password);
                            Check(prompts == 0 && session.Last == null, "确认前发现保护时仍请求批准或保留旧观察。");
                            NoDispatch(fixture, protection);
                            fixture.Command("清除");
                        }

                    var frame = Observe(session, 16);
                    fixture.Command("插入");
                    Reject(() => Act(session, frame, Press(frame), Prompt, None).GetAwaiter().GetResult(), "控件发生变化");
                    Check(prompts == 0, "复查中插入控件后仍请求确认。");
                    NoDispatch(fixture);
                    Reject(() => Observe(session, 16), Desktop.Password);
                    fixture.Command("清除");

                    foreach (bool batch in new[] { false, true })
                    {
                        frame = Observe(session, 16);
                        Reject(() => StartAction(session, frame, batch, _ =>
                        {
                            prompts++;
                            fixture.Command("掩码");
                            return Task.FromResult(true);
                        }, None).GetAwaiter().GetResult(), Desktop.Password);
                        Check(prompts == 1, "投递前拒绝测试没有获得恰好一次批准。");
                        prompts = 0;
                        NoDispatch(fixture);
                        fixture.Command("清除");

                        frame = Observe(session, 16);
                        Cancelled(() => StartAction(session, frame, batch, _ => Task.FromResult(false), None).GetAwaiter().GetResult());
                        NoDispatch(fixture);
                        frame = Observe(session, 16);
                        Cancelled(() => StartAction(session, frame, batch, _ =>
                        {
                            session.Invalidate();
                            return Task.FromResult(true);
                        }, None).GetAwaiter().GetResult());
                        NoDispatch(fixture);

                        frame = Observe(session, 16);
                        using (var stop = new CancellationTokenSource())
                        {
                            stop.Cancel();
                            Cancelled(() => StartAction(session, frame, batch, Prompt, stop.Token).GetAwaiter().GetResult());
                        }
                        Check(prompts == 0, "预先取消仍请求确认。");
                        NoDispatch(fixture);
                        frame = Observe(session, 16);
                        using (var stop = new CancellationTokenSource())
                        {
                            fixture.Command("阻塞");
                            var pending = StartAction(session, frame, batch, Prompt, stop.Token);
                            Check(fixture.Reply() == "正在读取状态", "取消时尚未进入 MSAA 状态读取。");
                            stop.Cancel();
                            Cancelled(() => pending.GetAwaiter().GetResult());
                            Check(fixture.Reply() == "恢复状态读取", "状态读取没有恢复。");
                        }
                        Check(prompts == 0, "读取中取消仍请求确认。");
                        NoDispatch(fixture);
                        Recover(session);
                    }

                    frame = Observe(session, 16);
                    Reject(() => session.Act(frame, Press(frame), null, true, Prompt, None).GetAwaiter().GetResult(), "画面尚未授权");
                    frame = Observe(session, 16);
                    Reject(() => session.Batch(frame, new[] { Fill(frame), Press(frame) }, true, false, false, Prompt, None).GetAwaiter().GetResult(), "画面尚未授权");
                    Check(prompts == 0, "无画面授权仍请求确认。");
                    NoDispatch(fixture);

                    frame = Observe(session, 16);
                    Reject(() => Act(session, frame, Press(frame), _ =>
                    {
                        fixture.Command("改名");
                        return Task.FromResult(true);
                    }, None).GetAwaiter().GetResult(), "界面有变动");
                    NoDispatch(fixture);
                    fixture.Command("清除");

                    frame = Observe(session, 16);
                    fixture.Command("点击后保护");
                    Reject(() => Act(session, frame, Press(frame), Prompt, None).GetAwaiter().GetResult(), "操作已发出，无法核实结果");
                    Check(prompts == 1 && session.Last == null && session.StopWarning != null, "回读失败缺少不确定结果提示。");
                    var audit = fixture.Audit();
                    Check(audit.ClickMessages == 1 && audit.Clicks == 1 && audit.WriteMessages == 0, "回读失败后发生遗漏或重复投递。");
                    fixture.Command("清除");
                    Observe(session, 16);
                    Console.WriteLine("{0} 路通过单次与批量的确认前和投递前保护、身份、授权、预取消、读取中取消、拒绝确认、撤销、控件变更及不确定回执。", workers);
                }
                finally { session.End(); }
            }
    }

    static void Recover(Session session)
    {
        var deadline = Stopwatch.StartNew();
        for (; ; )
        {
            try
            {
                Observe(session, 16);
                return;
            }
            catch (Exception error) when (error.Message.Contains("仍在等待") && deadline.ElapsedMilliseconds < 2000)
            {
                Thread.Sleep(15);
            }
        }
    }

    static void NoDispatch(Fixture fixture, string condition = "")
    {
        var audit = fixture.Audit();
        Check(audit.WriteMessages == 0 && audit.ClickMessages == 0 && audit.Writes == 0 && audit.Clicks == 0,
            $"被拒绝的操作已影响夹具。{condition} 写入 {audit.WriteMessages}/{audit.Writes}，点击 {audit.ClickMessages}/{audit.Clicks}。");
    }

    static string Marker(int round) => "当前 " + round.ToString(Format) + " · ";
    static string EditValue(int round) => "自建测试值 " + round.ToString(Format);
    static string Written(int round) => "填入回执 " + round.ToString(Format);
    static string Clicked(int round) => "点按回执 " + round.ToString(Format);
    static int Number(string value) => int.Parse(value, Format);
    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    static Session CreateSession(Fixture fixture) => new Session(fixture.Target, strict: true, picture: false, ocr: false, points: false);

    static Frame Observe(Session session, int controls)
    {
        var frame = session.Read(false, false, None, allowPoint: false).GetAwaiter().GetResult();
        Check(frame.View.classic && frame.View.items.Count == controls && !frame.View.truncated, "夹具观察未完整走 WinForms 经典投影。");
        return frame;
    }

    static Step Press(Frame frame) => new Step { id = frame.View.items.Single(i => i.name == ButtonName).id, op = "press" };
    static Step Fill(Frame frame) => new Step { id = frame.View.items.Single(i => i.name == EditName).id, op = "set", text = EditValue(1) };
    static Task<Frame> Act(Session session, Frame frame, Step step, Func<Review, Task<bool>> ask, CancellationToken token) =>
        session.Act(frame, step, null, false, ask, token, readOcr: false, allowPoint: false);
    static Task<Frame> Batch(Session session, Frame frame, Step fill, Step press, Func<Review, Task<bool>> ask, CancellationToken token) =>
        session.Batch(frame, new[] { fill, press }, false, false, false, ask, token);
    static Task<Frame> StartAction(Session session, Frame frame, bool batch, Func<Review, Task<bool>> ask, CancellationToken token) =>
        batch ? Batch(session, frame, Fill(frame), Press(frame), ask, token) : Act(session, frame, Press(frame), ask, token);

    static void Summary(string label, IEnumerable<double> values)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        double At(double p) => sorted[(int)Math.Ceiling(sorted.Length * p) - 1];
        Console.WriteLine("  {0} p50 {1:F3}，p90 {2:F3}，p95 {3:F3}，p99 {4:F3} ms。", label, At(.50), At(.90), At(.95), At(.99));
    }

    struct Cpu
    {
        internal long Ticks;
        internal ulong Cycles;
        internal static Cpu Read(Process process)
        {
            var handle = process.Handle;
            Check(GetProcessTimes(handle, out _, out _, out long kernel, out long user), "读取自建进程的处理器用时失败。");
            Check(QueryProcessCycleTime(handle, out ulong cycles), "读取自建进程周期失败。");
            return new Cpu { Ticks = kernel + user, Cycles = cycles };
        }
    }

    sealed class Sample
    {
        internal int Workers, Comparison, Pair, Order, Round, Approvals, ExpectedChoice, SelectedChoice;
        internal double Total, Locate, Confirmation, AfterConfirm, ReceiptTime, ClientCpu, FixtureCpu;
        internal ulong ClientCycles, FixtureCycles;
        internal Receipt Audit;
        internal bool WriteBack, ClickBack;
        internal string Csv() => string.Join(",", new object[] { Comparison, Pair, Order, Workers, Round, Total, Locate, Confirmation,
            AfterConfirm, ReceiptTime, ClientCpu, FixtureCpu, ClientCycles, FixtureCycles, Approvals, Audit.WriteMessages,
            Audit.ClickMessages, Audit.Writes, Audit.Clicks, WriteBack ? 1 : 0, ClickBack ? 1 : 0, ExpectedChoice,
            SelectedChoice, Audit.Chosen, Audit.ValueRound }.Select(x => Convert.ToString(x, Format)));
    }

    struct Receipt
    {
        internal int WriteMessages, ClickMessages, Writes, Clicks, Chosen, ValueRound;
        internal long ReceiptTime, WriteTime;
    }

    sealed class Fixture : IDisposable
    {
        internal readonly Process Process;
        internal readonly Target Target;

        internal Fixture(int count, bool click)
        {
            Process = Process.Start(new ProcessStartInfo(typeof(PrivacyPerfChecks).Assembly.Location, "--fixture " + count + (click ? " click" : " edit"))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            });
            try
            {
                Send("启动");
                Target = new Target
                {
                    H = new IntPtr(long.Parse(Reply(), Format)),
                    Pid = Process.Id,
                    Start = Process.StartTime.ToUniversalTime().Ticks,
                    Title = Title
                };
                Target.Check();
                Check(Native.GetForegroundWindow() != Target.H, "夹具不应成为前台窗口。");
            }
            catch { Dispose(); throw; }
        }

        void Send(string command)
        {
            Process.StandardInput.WriteLine(command);
            Process.StandardInput.Flush();
        }
        internal string Reply()
        {
            var read = Process.StandardOutput.ReadLineAsync();
            Check(read.Wait(6000) && read.Result != null, "自建夹具没有按期回执。");
            return read.Result;
        }
        internal void Command(string command)
        {
            Send(command);
            Check(Reply() == "已处理", "夹具命令失败。" + command);
        }
        internal Receipt Audit()
        {
            Send("回执");
            var data = Reply().Split(' ');
            Check(data.Length == 8, "夹具回执字段不完整。");
            return new Receipt
            {
                WriteMessages = Number(data[0]),
                ClickMessages = Number(data[1]),
                Writes = Number(data[2]),
                Clicks = Number(data[3]),
                Chosen = Number(data[4]),
                ValueRound = Number(data[5]),
                ReceiptTime = long.Parse(data[6], Format),
                WriteTime = long.Parse(data[7], Format)
            };
        }
        public void Dispose()
        {
            using (Process)
            {
                Process.StandardInput.Close();
                if (!Process.WaitForExit(1500))
                {
                    Process.Kill();
                    Process.WaitForExit(1500);
                }
            }
        }
    }

    sealed class FixtureForm : Forms.Form
    {
        readonly ProbeButton[] buttons;
        readonly Forms.Label editReceipt, clickReceipt;
        readonly ProbeEdit edit;
        Forms.Panel panel;
        ProbeButton inserted;
        int round, chosen, writes, clicks, valueRound;
        long receipt, writeTime;
        bool ready, protectedRoot, protectOnClick;

        internal FixtureForm(int count, bool click)
        {
            Text = Title;
            ClientSize = new Size(520, 320);
            ShowInTaskbar = false;
            buttons = new ProbeButton[click ? 4 : 1];
            for (int n = 0; n < buttons.Length; n++)
            {
                int choice = n;
                var button = buttons[n] = new ProbeButton { Text = click ? Choices[n] : ButtonName, TabStop = false };
                Place(button);
                button.Click += (_, __) =>
                {
                    receipt = Stopwatch.GetTimestamp();
                    clicks++;
                    chosen = choice;
                    if (click)
                        button.Text = Clicked(round);
                    else
                        clickReceipt.Text = Clicked(round);
                    if (protectOnClick)
                        edit.Masked = true;
                };
            }
            if (!click)
            {
                edit = new ProbeEdit { Text = "初始值", AccessibleName = EditName, TabStop = false };
                editReceipt = new Forms.Label { Text = "尚未填入" };
                clickReceipt = new Forms.Label { Text = "尚未点按" };
                Place(edit);
                Place(editReceipt);
                Place(clickReceipt);
                edit.TextChanged += (_, __) =>
                {
                    receipt = writeTime = Stopwatch.GetTimestamp();
                    writes++;
                    valueRound = edit.Text == EditValue(round) ? round : -1;
                    editReceipt.Text = Written(valueRound);
                };
            }
            while (Controls.Count < count)
                Place(new Forms.Label { Text = "夹具标签 " + Controls.Count });
        }

        void Place(Forms.Control control)
        {
            int n = Controls.Count;
            control.Bounds = new Rectangle(8 + n % 3 * 168, 8 + n / 3 * 29, 160, 24);
            Controls.Add(control);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ready = true;
            Console.WriteLine(Handle.ToInt64().ToString(Format));
            Task.Run(() =>
            {
                try
                {
                    string command;
                    while ((command = Console.ReadLine()) != null)
                        Console.WriteLine(Invoke(new Func<string, string>(Request), command));
                }
                finally { BeginInvoke((Action)Close); }
            });
        }

        string Request(string command)
        {
            Check(ready, "夹具尚未初始化。");
            if (command.StartsWith("准备 ", StringComparison.Ordinal))
            {
                var fields = command.Split(' ');
                round = Number(fields[1]);
                int choice = Number(fields[2]);
                writes = clicks = valueRound = 0;
                chosen = -1;
                receipt = writeTime = 0;
                if (edit != null)
                    edit.Messages = 0;
                for (int i = 0; i < buttons.Length; i++)
                {
                    buttons[i].Messages = 0;
                    if (buttons.Length == 4)
                        buttons[i].Text = (i == choice ? Marker(round) : "") + Choices[i];
                }
                return "已处理";
            }
            var button = buttons[0];
            switch (command)
            {
                case "回执":
                    return string.Join(" ", edit?.Messages ?? 0, buttons.Sum(b => b.Messages), writes, clicks, chosen, valueRound, receipt, writeTime);
                case "样式":
                    int priorMessages = edit.Messages;
                    edit.UseSystemPasswordChar = true;
                    edit.Messages = priorMessages;
                    break;
                case "掩码":
                    edit.Masked = true;
                    break;
                case "状态":
                    button.Protected = true;
                    break;
                case "隐藏状态":
                    button.Protected = true;
                    button.Hide();
                    break;
                case "根状态":
                    protectedRoot = true;
                    break;
                case "嵌套掩码":
                    panel = new Forms.Panel();
                    panel.Controls.Add(new ProbeEdit { Masked = true });
                    Place(panel);
                    break;
                case "阻塞":
                    button.Stall = true;
                    break;
                case "改名":
                    button.Text = "夹具已改名";
                    break;
                case "插入":
                    button.DuringState = () => Place(inserted = new ProbeButton { Text = "临时保护", Protected = true });
                    break;
                case "点击后保护":
                    protectOnClick = true;
                    break;
                case "清除":
                    edit.UseSystemPasswordChar = edit.Masked = button.Protected = protectedRoot = protectOnClick = false;
                    button.Text = ButtonName;
                    button.Show();
                    panel?.Dispose();
                    inserted?.Dispose();
                    panel = null;
                    inserted = null;
                    writes = clicks = edit.Messages = button.Messages = 0;
                    break;
                default:
                    throw new InvalidOperationException("未知夹具命令。");
            }
            return "已处理";
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000080;
                return parameters;
            }
        }
        protected override Forms.AccessibleObject CreateAccessibilityInstance() => new RootProvider(this);
        sealed class RootProvider : Forms.Control.ControlAccessibleObject
        {
            readonly FixtureForm root;
            internal RootProvider(FixtureForm owner) : base(owner) { root = owner; }
            public override Forms.AccessibleStates State => root.protectedRoot ? Forms.AccessibleStates.Protected : base.State;
        }
    }

    sealed class ProbeEdit : Forms.TextBox
    {
        internal bool Masked;
        internal int Messages;
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0xD2 && Masked)
            {
                message.Result = new IntPtr('*');
                return;
            }
            if (message.Msg == 0xC)
                Messages++;
            base.WndProc(ref message);
        }
    }

    sealed class ProbeButton : Forms.Button
    {
        internal bool Protected, Stall;
        internal int Messages;
        internal Action DuringState;
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0xF5)
                Messages++;
            base.WndProc(ref message);
        }
        protected override Forms.AccessibleObject CreateAccessibilityInstance() => new ButtonProvider(this);
        sealed class ButtonProvider : Forms.Control.ControlAccessibleObject
        {
            readonly ProbeButton button;
            internal ButtonProvider(ProbeButton owner) : base(owner) { button = owner; }
            public override Forms.AccessibleRole Role => Forms.AccessibleRole.PushButton;
            public override Forms.AccessibleStates State
            {
                get
                {
                    var during = button.DuringState;
                    button.DuringState = null;
                    during?.Invoke();
                    if (button.Stall)
                    {
                        button.Stall = false;
                        Console.WriteLine("正在读取状态");
                        Thread.Sleep(350);
                        Console.WriteLine("恢复状态读取");
                    }
                    return button.Protected ? Forms.AccessibleStates.Protected : Forms.AccessibleStates.None;
                }
            }
        }
    }

    static void RequirePrivateDesktop()
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        var buffer = new StringBuilder(128);
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        Check(desktop != IntPtr.Zero && GetDesktopInput(desktop, 6, out int input, sizeof(int), out _) && input == 0 &&
            GetDesktopName(desktop, 2, buffer, buffer.Capacity * sizeof(char), out _) &&
            buffer.ToString().StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(buffer.ToString().Substring(prefix.Length), "N", out _),
            "必须通过 PrivateRun 在隔离桌面运行。");
    }

    static void Reject(Action action, string detail)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error.Message.Contains(detail)) { return; }
        throw new InvalidOperationException("未收到预期拒绝信息。" + detail);
    }
    static void Cancelled(Action action)
    {
        try
        {
            action();
        }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("操作没有取消。");
    }
    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool GetDesktopName(IntPtr desktop, int index, StringBuilder data, int bytes, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetDesktopInput(IntPtr desktop, int index, out int data, int bytes, out int needed);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32")] static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);
}
