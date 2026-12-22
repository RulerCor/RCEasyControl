using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;
using BranchState = System.Windows.Automation.ExpandCollapseState;

sealed partial class Session
{
    partial void FixtureLease(CancellationToken operation, ref bool? claimed, ref ControlLease lease)
    {
        claimed = BranchPairChecks.BeginLease(this, operation, out lease);
    }
}

static class BranchPairChecks
{
    const string Title = "树节点联合回归夹具", Initial = "目录 [已选]", Pending = "待核对分支";
    const string Spare = "备用分支", Reverting = "回弹分支", Leaf = "待核对子项";
    static readonly CancellationToken None = CancellationToken.None;
    static bool takeOver;
    static int leases;

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            RequirePrivateDesktop();
            if (args.Length == 1 && args[0] == "--fixture")
                return ServeFixture();
            if (args.Length == 1 && (args[0] == "--mcp" || args[0] == "--mcp-strict"))
                return ServeMcp(args[0] == "--mcp-strict");
            Check(args.Length == 0, "测试参数无效。");
            int failures = 0;
            void Run(string name, Action check)
            {
                try
                {
                    check();
                    Console.WriteLine("通过 " + name);
                }
                catch (Exception e) { failures++; Console.Error.WriteLine("失败 " + name + " · " + e.Message); }
            }
            Run("种子数据的动作和名称绑定", CheckBindings);
            Run("语音转写草稿的引号和编号", CheckSpeech);
            Run("模型单编号多动作与后台门槛", () => CheckPlanner().GetAwaiter().GetResult());
            using (var fixture = new Fixture())
            {
                Run("选择确认期间出现同名节点", () => CheckRename(fixture, "select"));
                Run("展开确认期间出现同名节点", () => CheckRename(fixture, "expand"));
                Run("隔离树窗的双动作、状态和回读", () => CheckTree(fixture));
                Run("模拟前台授权、抢占和确认并发", () => CheckLease(fixture));
            }
            Run("MCP 辅助功能选择及展开边界", () => CheckMcp(false));
            Run("MCP 后台限制和令牌", () => CheckMcp(true));
            return failures == 0 ? 0 : 1;
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }

    static void Check(bool condition, string why)
    {
        if (!condition)
            throw new Exception(why);
    }

    static void Reject(Action action, string message)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e.Message.Contains(message)) { return; }
        throw new Exception("预期拒绝未发生 · " + message);
    }

    static Item Branch(int id, string name, bool selected = false) => new Item
    {
        id = id,
        kind = "TreeItem",
        op = "select",
        rid = "夹具-" + id,
        nativeName = name,
        name = name + (selected ? " [已选]" : ""),
        selected = selected,
        expansion = BranchState.Collapsed
    };

    static void CheckBindings()
    {
        var branch = Branch(2, Initial, true);
        var view = new View { items = { branch } };
        Check(branch.name == "目录 [已选] [已选]", "缺少原名与投影标记重叠的测试数据。");
        Match(view, "选择 「目录 [已选]」", 2, "select");
        Match(view, "展开 「目录 [已选]」", 2, "expand");
        Match(view, "收起 #2", 2, "collapse");
        view.items.Add(Branch(5, "「" + Initial));
        Match(view, Instruction.Compile("展开 「「目录 [已选]」").Single().source, 5, "expand");
        view.items.Add(Branch(6, "「"));
        Match(view, Instruction.Compile("收起 「「」").Single().source, 6, "collapse");
        Reject(() => Desktop.Parse(view, "展开 「目录 [已选] [已选]」"), "没找到");
        var duplicate = Branch(4, Initial);
        view.items.Add(duplicate);
        Reject(() => Desktop.Parse(view, "展开 「目录 [已选]」"), "多个控件");
        Reject(() => Desktop.Parse(view, "选择 「目录 [已选]」"), "多个控件");
        Match(view, "选择 #4", 4, "select");
        Match(view, "展开 #4", 4, "expand");
        duplicate.expansion = null;
        Match(view, "展开 「目录 [已选]」", 2, "expand");
        Reject(() => Desktop.Parse(view, "展开 #4"), "没找到");
        view.truncated = true;
        Match(view, "选择 #2", 2, "select");
        Reject(() => Desktop.Parse(view, "展开 #2"), "不完整");
    }

    static void Match(View view, string line, int id, string op)
    {
        var step = Desktop.Parse(view, line);
        Check(step.id == id && step.op == op, "名称或编号绑定到了错误动作。");
    }

    static void CheckSpeech()
    {
        var view = new View { items = { Branch(2, Initial, true), Branch(3, "#2") } };
        Check(Spoken.TryConvert("展开编号二，然后选择「目录 [已选]」，再收起编号二", out var script),
            "口语双动作无法整理成草稿。");
        var commands = Instruction.Compile(script);
        Check(commands.Length == 3, "口语应生成三条指令。");
        Match(view, commands[0].source, 2, "expand");
        Match(view, commands[1].source, 2, "select");
        Match(view, commands[2].source, 2, "collapse");
        Check(Spoken.TryConvert("展开「#2」，然后选择「#2」", out script), "引用的字面编号标签被拒绝。");
        commands = Instruction.Compile(script);
        Match(view, commands[0].source, 3, "expand");
        Match(view, commands[1].source, 3, "select");
        Check(!Spoken.TryConvert("先别展开编号二", out _), "否定句不应生成操作草稿。");
        var direct = new Item { id = 1, name = "直达", op = "select", kind = "ListItem", direct = true };
        var speechView = new View { target = new Target(), items = { direct } };
        var context = ContextSpeech.Capture(speechView, new[] { direct.id });
        Check(context?.Assess("选择「直达」").Status == ContextSpeech.Outcome.Exact,
            "保留引号后，上下文未能识别原本可选的后台控件。");
    }

    static Map Object(string json) => Json.Codec().Deserialize<Map>(json);
    static IEnumerable<Map> Rows(Map parent, string field) => ((IList)parent[field]).Cast<Map>();

    sealed class ModelStub : HttpMessageHandler
    {
        internal string Op, Text = "";
        internal Map Observation;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = Object(await req.Content.ReadAsStringAsync());
            var user = Rows(body, "messages").Last();
            Observation = (Map)Object((string)Rows(user, "content").Single()["text"])["window"];
            var reply = Json.Dump(new
            {
                op = Op,
                id = 2,
                text = Text,
                token = Observation["token"]
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json.Dump(new
                {
                    choices = new[] { new { message = new { content = reply } } }
                }),
                    Encoding.UTF8, "application/json")
            };
        }
    }

    static async Task CheckPlanner()
    {
        var branch = Branch(2, Initial, true);
        var view = new View { items = { branch, Branch(3, Initial) } };
        var stub = new ModelStub();
        using var http = new HttpClient(stub);
        var options = new ModelOptions { Url = "http://127.0.0.1/v1/chat/completions", Model = "夹具" };
        Task<Step> Plan(string op, List<string> history = null)
        {
            stub.Op = op;
            return Planner.Next("展开分支并选择该项", view, history, None, options, "", http, TimeSpan.FromSeconds(3));
        }
        var open = await Plan("expand");
        var projected = Rows(stub.Observation, "items").First();
        Check(open.id == 2 && open.op == "expand" && Equals(projected["op"], "select") &&
            Equals(projected["expand_collapse"], "Collapsed") && Equals(projected["background"], false),
            "模型投影未在同一编号保留两种能力。");
        var history = new List<string> { open.Summary(branch) };
        var select = await Plan("select", history);
        Check(select.id == 2 && select.op == "select", "模型不能在同一编号从展开转到选择。");
        Check((await Plan("collapse", history)).op == "collapse", "收起被误识别为重复展开。");
        Reject(() => Plan("expand", history).GetAwaiter().GetResult(), "重复请求");
        options.BackgroundOnly = true;
        Reject(() => Plan("expand").GetAwaiter().GetResult(), "后台操作");
        Check(Rows(stub.Observation, "items").All(row => row["expand_collapse"] == null), "后台模式仍投影展开能力。");
        Reject(() => Plan("select").GetAwaiter().GetResult(), "后台操作");
        options.BackgroundOnly = false;
        view.truncated = true;
        Reject(() => Plan("collapse").GetAwaiter().GetResult(), "不完整");
        view.truncated = false;
        stub.Text = "不应发送";
        Reject(() => Plan("expand").GetAwaiter().GetResult(), "模型回复无效");
    }

    static Frame Read(Session session) => session.Read(false, false, None).GetAwaiter().GetResult();
    static Frame Act(Session session, Frame frame, Step step, Func<Review, Task<bool>> ask) =>
        session.Act(frame, step, null, false, ask, None).GetAwaiter().GetResult();
    static Item Row(Frame frame, string name) => frame.View.items.Single(i => i.SelectionRow && i.SelectionName == name);
    static Task<bool> Allow(Review _) => Task.FromResult(true);

    static void CheckRename(Fixture fixture, string op)
    {
        fixture.Send("reset");
        var session = new Session(fixture.Target, false, false, false, false);
        try
        {
            var frame = Read(session);
            var before = fixture.Send("state");
            var step = Desktop.Parse(frame.View, (op == "select" ? "选择" : "展开") + " 「" + Pending + "」");
            Reject(() => Act(session, frame, step, _ =>
            {
                fixture.Send("duplicate");
                return Task.FromResult(true);
            }), "界面有变动");
            Check(fixture.Send("state") == before && session.StopWarning == null, "取消后仍投递了动作。");
            if (op == "expand")
                fixture.Send("select-pending");
            frame = Read(session);
            var duplicates = frame.View.items.Where(item => item.SelectionName == Pending && item.expansion.HasValue).ToArray();
            Check(duplicates.Length == 2, "夹具未读到两个同名可展开节点。");
            var after = Act(session, frame, new Step { id = duplicates[0].id, op = op }, Allow);
            var changed = after.View.items.Single(i => i.rid == duplicates[0].rid);
            Check(op == "select" ? changed.selected == true : changed.expansion == BranchState.Expanded,
                "编号未能消除同名歧义。");
        }
        finally { session.End(); fixture.Send("reset"); }
    }

    static void CheckTree(Fixture fixture)
    {
        fixture.Send("reset");
        var session = new Session(fixture.Target, false, false, false, false);
        try
        {
            var frame = Read(session);
            var initial = Row(frame, Initial);
            var branch = Row(frame, Pending);
            Check(initial.selected == true && initial.name == Initial + " [已选]" &&
                branch.expansion == BranchState.Collapsed && branch.op == "select" && !branch.direct, "真实树分支投影不符。");
            var selected = Act(session, frame, Desktop.Parse(frame.View, "选择 #" + branch.id), review =>
            {
                Check(review.Message.Contains("选择") && review.Warning.Contains("唯一选中项"), "选择确认错用了展开文案。");
                return Task.FromResult(true);
            });
            Check(Row(selected, Pending).selected == true && selected.View.token != frame.View.token, "选择回读或令牌不符。");
            var target = Row(selected, Pending);
            var expanded = Act(session, selected, Desktop.Parse(selected.View, "展开 #" + target.id), review =>
            {
                Check(review.Message.Contains("展开 #" + target.id) && review.Message.Contains("当前已收起"),
                    "展开确认未显示动作和此前状态。");
                return Task.FromResult(true);
            });
            Check(Row(expanded, Pending).expansion == BranchState.Expanded && Row(expanded, Leaf).expansion == null &&
                expanded.Changed.Any(change => change.Contains("已展开")), "展开回读缺少分支状态或子项。");
            var after = Act(session, expanded, Desktop.Parse(expanded.View, "收起 「" + Pending + "」"), Allow);
            Check(Row(after, Pending).expansion == BranchState.Collapsed &&
                !after.View.items.Any(i => i.SelectionName == Leaf), "收起回读仍显示展开状态。");
            Reject(() => Act(session, after, Desktop.Parse(after.View, "展开 「" + Pending + "」"), _ =>
            {
                fixture.Send("open");
                return Task.FromResult(true);
            }), "界面有变动");
            Check(session.StopWarning == null, "确认时已改变状态却报告了投递。");
            frame = Read(session);
            int dispatched = 0;
            Desktop.Apply(frame.View, Desktop.Parse(frame.View, "展开 「" + Pending + "」"), None,
                beforeDispatch: () => dispatched++);
            Check(dispatched == 0, "已达到目标状态仍重复投递。");
            Reject(() => Act(session, frame, Desktop.Parse(frame.View, "展开 「" + Reverting + "」"), Allow), "未能核对");
            Check(session.Last == null && session.StopWarning?.Contains("展开") == true, "回弹后发布了成功回执。");
        }
        finally { session.End(); fixture.Send("reset"); }
    }

    static void CheckLease(Fixture fixture)
    {
        fixture.Send("reset");
        fixture.Send("select-pending");
        var session = new Session(fixture.Target, false, false, false, false, mode: InputPolicy.Automatic);
        try
        {
            var frame = Read(session);
            var step = Desktop.Parse(frame.View, "展开 「" + Pending + "」");
            var before = fixture.Send("state");
            var count = leases;
            try
            {
                Act(session, frame, step, review =>
                {
                    Check(review.Title.Contains("前台") && review.Warning.Contains("15 秒"), "自动模式缺少前台确认。");
                    Check(leases == count, "同意前已经申请了前台租约。");
                    Reject(() => Read(session), "已有操作");
                    return Task.FromResult(false);
                });
                throw new Exception("拒绝确认后未中止。");
            }
            catch (OperationCanceledException) { }
            Check(leases == count && fixture.Send("state") == before, "拒绝确认改变了目标状态。");
            frame = Read(session);
            takeOver = true;
            Reject(() => Act(session, frame, step, Allow), "手动接管");
            Check(leases == count + 1 && session.StopWarning == null && fixture.Send("state") == before,
                "投递前模拟接管未阻断动作。");
            takeOver = false;
            frame = Read(session);
            var after = Act(session, frame, step, Allow);
            Check(leases == count + 2 && Row(after, Pending).expansion == BranchState.Expanded,
                "模拟前台授权后展开未完成。");
        }
        finally { takeOver = false; session.End(); fixture.Send("reset"); }
    }

    internal static bool BeginLease(Session scope, CancellationToken ct, out ControlLease lease)
    {
        Interlocked.Increment(ref leases);
        var sample = new LeaseSample();
        if (!ControlLease.TryBegin(scope.Target, scope.Token, ct, @"Local\RCEasyControl.BranchPair." + Guid.NewGuid().ToString("N"),
            _ => sample, false, out lease))
            return false;
        sample.Window = ControlLeaseWindow.TargetActive;
        sample.Now += 100;
        sample.Input = (uint)sample.Now;
        lease.Refresh();
        for (int ms = 0; ms < ControlLease.CountdownMilliseconds; ms += 200)
        {
            sample.Now += 200;
            lease.Refresh();
        }
        if (takeOver)
            sample.Input++;
        return true;
    }

    sealed class LeaseSample : IControlLeaseSource
    {
        internal ulong Now = 1000;
        internal uint Input = 900;
        internal ControlLeaseWindow Window = ControlLeaseWindow.OtherWindow;
        public ControlLeaseObservation Read() => new ControlLeaseObservation(Now, Window, Input);
        public void Dispose()
        {
        }
    }

    static void CheckMcp(bool strict)
    {
        using var child = Start(strict ? "--mcp-strict" : "--mcp");
        try
        {
            int request = 0;
            string Call(string name, Map args, bool error = false)
            {
                child.StandardInput.WriteLine(Json.Dump(new
                {
                    jsonrpc = "2.0",
                    id = ++request,
                    method = "tools/call",
                    @params = new
                    {
                        name,
                        arguments = args
                    }
                }));
                var reply = Object(Line(child));
                Check(Equals(reply["id"], request), "MCP 请求编号与回执不符。");
                var result = (Map)reply["result"];
                var message = (string)Rows(result, "content").First()["text"];
                Check(Equals(result["isError"], error), "MCP 回执状态错误。");
                return message;
            }
            var observation = Object(Call("window_observe", new Map()));
            var branch = Rows(observation, "items").Single(row => Equals(row["kind"], "TreeItem") && Equals(row["name"], Pending));
            Check(!branch.ContainsKey("expand_collapse") && Equals(branch["op"], "select") &&
                Equals(branch["route"], strict ? "unavailable" : "accessibility"), "MCP 错误发布了树分支能力。");
            var args = new Map { ["token"] = observation["token"], ["id"] = branch["id"], ["op"] = "expand" };
            Check(Call("window_act", args, true).Contains("仅支持"), "MCP 单步错误接受了展开。");
            var batch = new Map
            {
                ["token"] = observation["token"],
                ["steps"] = new[] {
                new Map { ["op"] = "select", ["id"] = branch["id"] },
                new Map { ["op"] = "collapse", ["id"] = branch["id"] }
            }
            };
            Check(Call("window_batch", batch, true).Contains("仅支持"), "MCP 批量错误接受了收起。");
            args["op"] = "select";
            var selected = Call("window_act", args, strict);
            if (strict)
                Check(selected.Contains("已按仅后台要求暂停"), "MCP 后台模式未拒绝树节点选择。");
            else
            {
                var after = Object(selected);
                Check(!Equals(after["token"], observation["token"]) &&
                    Rows(after, "items").Any(row => Equals(row["name"], Pending + " [已选]") && Equals(row["id"], branch["id"])),
                    "MCP 缺少选择回读或新令牌。");
                Check(Call("window_act", args, true).Contains("重新读取"), "MCP 接受了已消费令牌。");
            }
        }
        finally { Stop(child); }
        Check(child.ExitCode == 0, "MCP 夹具未正常退出。");
    }

    static int ServeMcp(bool strict)
    {
        using var fixture = new Fixture();
        var host = new Host(fixture.Target, strict);
        try
        {
            new Mcp(host).Serve();
            Check(host.Approvals == (strict ? 0 : 1), "MCP 进入确认的次数不符。");
            return 0;
        }
        finally { host.Stop(); }
    }

    sealed class Host : IWindowHost
    {
        public Session Current
        {
            get;
        }
        internal int Approvals;
        internal Host(Target target, bool strict) => Current = new Session(target, strict, false, false, false);
        public Task<Session> Grant(CancellationToken ct) => Task.FromResult(Current);
        public Task<bool> Review(Session scope, Review action, CancellationToken ct)
        {
            Check(scope == Current && action.Control?.SelectionName == Pending &&
                action.Warning.Contains("唯一选中项"), "MCP 确认未绑定到预期选择。");
            Interlocked.Increment(ref Approvals);
            return Allow(action);
        }
        public void Report(Session scope, Frame frame, string message)
        {
        }
        public void Stop() => Current.End();
    }

    static Process Start(string args)
    {
        var child = Process.Start(new ProcessStartInfo(typeof(BranchPairChecks).Assembly.Location, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        });
        child.StandardInput.AutoFlush = true;
        return child;
    }

    static string Line(Process child)
    {
        var line = child.StandardOutput.ReadLineAsync();
        Check(line.Wait(8000) && line.Result != null, "夹具未及时回执。");
        return line.Result;
    }

    static void Stop(Process child)
    {
        child.StandardInput.Close();
        if (!child.WaitForExit(2500))
        {
            child.Kill();
            child.WaitForExit(2000);
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child = Start("--fixture");
        internal readonly Target Target;
        internal Fixture()
        {
            try
            {
                Target = new Target
                {
                    H = new IntPtr(long.Parse(Line(child), CultureInfo.InvariantCulture)),
                    Pid = child.Id,
                    Start = Native.Start(child.Id),
                    Title = Title,
                    Exe = "夹具"
                };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }
        internal string Send(string command)
        {
            child.StandardInput.WriteLine(command);
            return Line(child);
        }
        public void Dispose()
        {
            using (child)
                Stop(child);
        }
    }

    static int ServeFixture()
    {
        int result = 0;
        var ui = new Thread(() =>
        {
            try
            {
                RequirePrivateDesktop();
                var tree = new TreeView();
                TreeViewItem Add(string name, string childName)
                {
                    var branch = new TreeViewItem { Header = name };
                    AutomationProperties.SetName(branch, name);
                    branch.Items.Add(new TreeViewItem { Header = childName });
                    tree.Items.Add(branch);
                    return branch;
                }
                var initial = Add(Initial, "目录子项");
                var pending = Add(Pending, Leaf);
                var spare = Add(Spare, "备用子项");
                var reverting = Add(Reverting, "回弹子项");
                initial.IsSelected = true;
                var window = new Window
                {
                    Title = Title,
                    Content = tree,
                    Width = 360,
                    Height = 360,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                var dispatcher = window.Dispatcher;
                reverting.Expanded += (_, e) =>
                {
                    if (e.OriginalSource == reverting)
                        dispatcher.BeginInvoke(new Action(() => reverting.IsExpanded = false), DispatcherPriority.Normal);
                };
                window.Show();
                window.UpdateLayout();
                string Receive(string command)
                {
                    switch (command)
                    {
                        case "duplicate":
                            spare.Header = Pending;
                            AutomationProperties.SetName(spare, Pending);
                            break;
                        case "open":
                            pending.IsExpanded = true;
                            break;
                        case "select-pending":
                            pending.IsSelected = true;
                            break;
                        case "reset":
                            spare.Header = Spare;
                            AutomationProperties.SetName(spare, Spare);
                            pending.IsExpanded = spare.IsExpanded = reverting.IsExpanded = false;
                            initial.IsSelected = true;
                            break;
                        case "state":
                            return pending.IsSelected + "/" + pending.IsExpanded + "/" + spare.IsSelected + "/" + spare.IsExpanded;
                        default:
                            throw new Exception("夹具指令无效。");
                    }
                    window.UpdateLayout();
                    return "ok";
                }
                var pipe = new Thread(() =>
                {
                    try
                    {
                        string line;
                        while ((line = Console.ReadLine()) != null)
                        {
                            string request = line;
                            Console.WriteLine(dispatcher.Invoke(() => Receive(request), DispatcherPriority.Background));
                        }
                    }
                    catch (Exception e) { Console.Error.WriteLine(e.Message); result = 1; }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                })
                {
                    IsBackground = true
                };
                Console.WriteLine(new WindowInteropHelper(window).Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
                pipe.Start();
                Dispatcher.Run();
            }
            catch (Exception e) { Console.Error.WriteLine(e.Message); result = 1; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        return result;
    }

    static void RequirePrivateDesktop()
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Check(GetDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _) &&
            GetDesktopFlag(desktop, 6, out int input, sizeof(int), out _) && input == 0,
            "请通过 PrivateRun 在不接收输入的隔离桌面运行。");
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool GetDesktopName(IntPtr desktop, int index, StringBuilder value, int bytes, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetDesktopFlag(IntPtr desktop, int index, out int value, int bytes, out int needed);
}
