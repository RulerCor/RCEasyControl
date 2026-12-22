using System;
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation.Peers;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;
using AutomationProperties = System.Windows.Automation.AutomationProperties;
using Map = System.Collections.Generic.Dictionary<string, object>;

static class SelectionChecks
{
    const string Title = "选择回归夹具";
    const string Initial = "目录 [测试]";
    const string Duplicate = "同名节点";
    const string Moving = "待复核节点";
    const string Reverting = "回退节点";
    const string Unavailable = "只读节点";
    const string Details = "详情 [测试]";
    static readonly CancellationToken None = CancellationToken.None;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            CompatibilityChecks.RequirePrivateDesktop();
            if (args.Length == 2 && args[0] == "--fixture")
                return FixtureMain(args[1]);
            if (args.Length == 2 && args[0] == "--mcp")
            {
                bool strict = args[1] == "strict";
                using (var fixture = new Fixture("tree"))
                using (var host = new TestHost(fixture.Target, strict))
                {
                    new Mcp(host).Serve();
                    Check(host.Approvals == (strict ? 0 : 1), "MCP 选择确认次数不符");
                }
                return 0;
            }

            Check(args.Length == 0, "参数无效");
            using (var tree = new Fixture("tree"))
                CheckTree(tree);
            using (var details = new Fixture("details"))
                CheckDetails(details);
            CheckMcp(true);
            CheckMcp(false);
            Console.WriteLine("树节点、详情数据项和 MCP 选择回归通过。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    static void Check(bool ok, string description)
    {
        if (!ok)
            throw new CheckFailure(description);
    }

    sealed class CheckFailure : Exception
    {
        internal CheckFailure(string description) : base(description) { }
    }

    static void Reject(Action attempt, string reason, bool canceled = false)
    {
        try
        {
            attempt();
        }
        catch (OperationCanceledException) when (canceled) { return; }
        catch (Exception error) when (!canceled && !(error is CheckFailure) && error.Message.Contains(reason)) { return; }
        throw new CheckFailure("预期拒绝未发生：" + reason);
    }

    static Frame Read(Session session) => session.Read(false, false, None).GetAwaiter().GetResult();
    static Frame Act(Session session, Frame frame, Step step, Func<Review, Task<bool>> review) =>
        session.Act(frame, step, null, false, review, None).GetAwaiter().GetResult();
    static Step Choose(View view, string label) => Desktop.Parse(view, "选择 「" + label + "」");
    static Step Numbered(View view, Item item) => Desktop.Parse(view, "选择 #" + item.id);
    static Item Row(View view, string label) => view.items.Single(item => item.SelectionRow && item.SelectionName == label);
    static Task<bool> Approve(Review review)
    {
        Check(review.Warning.Contains("唯一选中项"), "确认缺少单项选择的提示");
        return Task.FromResult(true);
    }

    static void CheckTree(Fixture fixture)
    {
        var session = new Session(fixture.Target, false, false, false, false);
        try
        {
            var observed = Read(session);
            var initial = Row(observed.View, Initial);
            Check(initial.selected == true && initial.name == Initial + " [已选]" && !initial.direct &&
                Desktop.SelectionKey(observed.View, initial) == "「" + Initial + "」", "已选树节点名称或路由错误");
            Reject(() => Desktop.Parse(observed.View, "在 #1 选择 「" + Initial + "」"), "请选择一个项目");
            Reject(() => Desktop.Parse(observed.View, "选择 「" + Initial), "成对");
            var truncated = new View { items = observed.View.items, truncated = true };
            Reject(() => Choose(truncated, Initial), "未完整");
            Check(Numbered(truncated, initial).id == initial.id, "截断观察应允许明确使用当前编号");
            var original = fixture.Ask("read");
            int dispatches = 0;
            Desktop.Apply(observed.View, Choose(observed.View, Initial), None, beforeDispatch: () => dispatches++);
            Check(dispatches == 0, "唯一已选项仍然投递了选择");
            var same = Act(session, observed, Choose(observed.View, Initial), Approve);
            Check(Row(same.View, Initial).selected == true && fixture.Ask("read") == original,
                "重复选择唯一已选项引起了变化");

            var duplicates = same.View.items.Where(item => item.SelectionRow && item.SelectionName == Duplicate).ToArray();
            Check(duplicates.Length == 2 && duplicates.Count(item => item.op == "select") == 1, "缺少同名禁用节点");
            Reject(() => Choose(same.View, Duplicate), "多个控件");
            var disabled = duplicates.Single(item => item.op == "");
            Reject(() => Numbered(same.View, disabled), "已禁用");
            Reject(() => Choose(same.View, Unavailable), "未提供可核实");
            var allowed = duplicates.Single(item => item.op == "select");
            Check(Desktop.SelectionKey(same.View, allowed) == "#" + allowed.id, "同名插入指令必须使用编号");
            var selected = Act(session, same, Numbered(same.View, allowed), Approve);
            Check(selected.View.items.Single(item => item.rid == allowed.rid).selected == true &&
                fixture.Ask("read").StartsWith("1 ", StringComparison.Ordinal), "按编号选择了错误的同名节点");

            var step = Choose(selected.View, Moving);
            var before = fixture.Ask("read");
            Reject(() => Act(session, selected, step, null), "逐步确认");
            selected = Read(session);
            step = Choose(selected.View, Moving);
            Reject(() => Act(session, selected, step, _ => Task.FromResult(false)), "拒绝确认", canceled: true);
            selected = Read(session);
            step = Choose(selected.View, Moving);
            Reject(() => Act(session, selected, step, _ =>
            {
                Check(fixture.Ask("duplicate") == "ok", "添加同名项失败");
                return Task.FromResult(true);
            }), "界面有变动");
            Check(fixture.Ask("read") == before && session.StopWarning == null, "名称歧义后仍然投递");
            fixture.Ask("restore");

            selected = Read(session);
            step = Choose(selected.View, Moving);
            Reject(() => Act(session, selected, step, _ =>
            {
                fixture.Ask("disable");
                return Task.FromResult(true);
            }), "界面有变动");
            Check(fixture.Ask("read") == before && session.StopWarning == null, "状态变化后仍然投递");

            selected = Read(session);
            step = Choose(selected.View, Reverting);
            Reject(() => Act(session, selected, step, Approve), "未核实");
            Check(fixture.Ask("read").StartsWith("0 ", StringComparison.Ordinal) && session.StopWarning != null &&
                session.Last == null, "提供者回退选择后报告了成功");

            selected = Read(session);
            step = Choose(selected.View, Reverting);
            Reject(() => Act(session, selected, step, _ =>
            {
                fixture.Ask("password");
                return Task.FromResult(true);
            }), Desktop.Password);
            Reject(() => Read(session), Desktop.Password);
        }
        finally { session.End(); }
    }

    static void CheckDetails(Fixture fixture)
    {
        var session = new Session(fixture.Target, false, false, false, false);
        try
        {
            var frame = Read(session);
            var item = Row(frame.View, Details);
            Check(item.kind == "DataItem" && item.selected == false && fixture.Ask("read") == "5",
                "详情列表缺少多选初始状态");
            var step = Choose(frame.View, Details);
            Reject(() => Desktop.Apply(frame.View, step, None, true), "不支持定向");
            Check(fixture.Ask("read") == "5", "仅后台操作更改了详情列表的选择");
            var after = Act(session, frame, step, Approve);
            Check(fixture.Ask("read") == "2" && Row(after.View, Details).selected == true &&
                Choose(after.View, Details).id == Row(after.View, Details).id, "多选列表未替换为指定项目");
            Check(fixture.Ask("reset") == "ok" && fixture.Ask("read") == "5", "无法恢复多选基线");
            frame = Read(session);
            Check(Row(frame.View, "甲").selected == true, "缺少多选组内原有的选中项");
            after = Act(session, frame, Choose(frame.View, "甲"), Approve);
            Check(fixture.Ask("read") == "1" && Row(after.View, "甲").selected == true,
                "多选组内选择当前已选项后仍保留了其他项");
        }
        finally { session.End(); }
    }

    static void CheckMcp(bool strict)
    {
        using (var child = Start("--mcp " + (strict ? "strict" : "compatible")))
        {
            try
            {
                var observation = Parse(Tool(child, 1, "window_observe", new Map()));
                var item = McpRow(observation, Moving);
                Check((string)item["route"] == (strict ? "unavailable" : "accessibility") &&
                    (string)item["kind"] == "TreeItem" && (string)item["op"] == "select", "MCP 投影选择路由错误");
                var args = new Map { ["id"] = item["id"], ["token"] = observation["token"], ["op"] = "select" };
                var answer = Tool(child, 2, "window_act", args, strict);
                if (strict)
                {
                    Check(answer.Contains("已按仅后台要求暂停"), "MCP 未拒绝后台选择");
                    var again = Parse(Tool(child, 3, "window_observe", new Map()));
                    Check((string)McpRow(again, Initial + " [已选]")["name"] == Initial + " [已选]", "严格 MCP 更改了选择");
                }
                else
                {
                    var after = Parse(answer);
                    Check(!Equals(after["token"], observation["token"]) && Equals(McpRow(after, Moving + " [已选]")["id"], item["id"]),
                        "MCP 缺少新令牌或选择回执");
                    Check(Tool(child, 3, "window_act", args, true).Contains("重新读取"), "MCP 接受了旧令牌");
                }
            }
            finally { Stop(child); }
            Check(child.ExitCode == 0, "MCP 夹具异常退出");
        }
    }

    static Map McpRow(Map frame, string name) => ((IList)frame["items"]).Cast<Map>()
        .Single(row => (string)row["kind"] == "TreeItem" && (string)row["name"] == name);
    static Map Parse(string json) => Json.Codec().Deserialize<Map>(json);

    static string Tool(Process child, int id, string name, Map args, bool error = false)
    {
        child.StandardInput.WriteLine(Json.Dump(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new
            {
                name,
                arguments = args
            }
        }));
        var response = Parse(Line(child));
        Check(Equals(response["id"], id), "MCP 回执编号不符");
        var result = (Map)response["result"];
        string text = (string)((Map)((IList)result["content"])[0])["text"];
        Check((bool)result["isError"] == error, "MCP 回执状态不符：" + text);
        return text;
    }

    sealed class TestHost : IWindowHost, IDisposable
    {
        public Session Current
        {
            get;
        }
        internal int Approvals;
        internal TestHost(Target target, bool strict)
        {
            Current = new Session(target, strict, false, false, false);
        }
        public Task<Session> Grant(CancellationToken ct) => Task.FromResult(Current);
        public Task<bool> Review(Session scope, Review review, CancellationToken ct)
        {
            Check(!scope.Strict && scope == Current && review.Control?.op == "select", "MCP 确认未绑定选择");
            Interlocked.Increment(ref Approvals);
            return Approve(review);
        }
        public void Report(Session scope, Frame frame, string message)
        {
        }
        public void Stop() => Current.End();
        public void Dispose() => Stop();
    }

    static Process Start(string args)
    {
        var child = Process.Start(new ProcessStartInfo(typeof(SelectionChecks).Assembly.Location, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8
        });
        child.StandardInput.AutoFlush = true;
        return child;
    }

    static string Line(Process child)
    {
        var line = child.StandardOutput.ReadLineAsync();
        Check(line.Wait(8000) && line.Result != null, "夹具未及时回执");
        return line.Result;
    }

    static void Stop(Process child)
    {
        child.StandardInput.Close();
        if (!child.WaitForExit(2000))
        {
            child.Kill();
            child.WaitForExit(2000);
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly Target Target;
        internal Fixture(string kind)
        {
            child = Start("--fixture " + kind);
            try
            {
                var hwnd = new IntPtr(long.Parse(Line(child), Invariant));
                Target = new Target { H = hwnd, Pid = child.Id, Start = Native.Start(child.Id), Title = Title, Exe = "夹具" };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }
        internal string Ask(string command)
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

    static int FixtureMain(string kind)
    {
        int status = 0;
        var ui = new Thread(() =>
        {
            try
            {
                CompatibilityChecks.RequirePrivateDesktop();
                var dispatcher = Dispatcher.CurrentDispatcher;
                var respond = kind == "tree" ? MakeTreeFixture() : MakeDetailsFixture();
                var pipe = new Thread(() =>
                {
                    try
                    {
                        string command;
                        while ((command = Console.ReadLine()) != null)
                        {
                            string request = command;
                            Console.WriteLine(dispatcher.Invoke(() => respond(request), DispatcherPriority.Background));
                        }
                    }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                })
                {
                    IsBackground = true
                };
                pipe.Start();
                Dispatcher.Run();
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); status = 1; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        return status;
    }

    sealed class ReadOnlyNode : Controls.TextBlock
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
        sealed class Peer : TextBlockAutomationPeer
        {
            internal Peer(ReadOnlyNode node) : base(node) { }
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TreeItem;
        }
    }

    static void Label(Controls.TreeViewItem item, string name)
    {
        item.Header = name;
        AutomationProperties.SetName(item, name);
    }

    static Func<string, string> MakeTreeFixture()
    {
        var tree = new Controls.TreeView { Height = 190 };
        var labels = new[] { Initial, Duplicate, Duplicate, Moving, "占位节点", Reverting };
        var nodes = labels.Select((name, index) =>
        {
            var item = new Controls.TreeViewItem { IsEnabled = index != 2 };
            Label(item, name);
            tree.Items.Add(item);
            return item;
        }).ToArray();
        var layout = new Controls.StackPanel();
        layout.Children.Add(tree);
        layout.Children.Add(new ReadOnlyNode { Text = Unavailable });
        var window = new Wpf.Window { Title = Title, Width = 340, Height = 290, Content = layout, ShowActivated = false, ShowInTaskbar = false };
        nodes[5].Selected += (_, __) => window.Dispatcher.BeginInvoke(new Action(() => nodes[0].IsSelected = true));
        nodes[0].IsSelected = true;
        int changes = 0;
        tree.SelectedItemChanged += (_, __) => changes++;
        window.Show();
        window.UpdateLayout();
        Console.WriteLine(new WindowInteropHelper(window).Handle.ToInt64().ToString(Invariant));
        return command =>
        {
            switch (command)
            {
                case "read":
                    return Array.FindIndex(nodes, node => node.IsSelected) + " " + changes;
                case "duplicate":
                    Label(nodes[4], Moving);
                    break;
                case "restore":
                    Label(nodes[4], labels[4]);
                    break;
                case "disable":
                    nodes[3].IsEnabled = false;
                    break;
                case "password":
                    layout.Children.Add(new Controls.PasswordBox { Password = "fixture-dummy" });
                    break;
                default:
                    throw new CheckFailure("未知夹具指令");
            }
            window.UpdateLayout();
            return "ok";
        };
    }

    sealed class DetailForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    static Func<string, string> MakeDetailsFixture()
    {
        Forms.Application.EnableVisualStyles();
        var form = new DetailForm { Text = Title, ClientSize = new Size(325, 160) };
        var list = new Forms.ListView
        {
            View = Forms.View.Details,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = true,
            Dock = Forms.DockStyle.Fill
        };
        list.Columns.Add("数据", 240);
        list.Items.AddRange(new[] { new Forms.ListViewItem("甲"), new Forms.ListViewItem(Details), new Forms.ListViewItem("丙") });
        form.Controls.Add(list);
        form.Show();
        list.Items[0].Selected = true;
        list.Items[2].Selected = true;
        Console.WriteLine(form.Handle.ToInt64().ToString(Invariant));
        return command =>
        {
            if (command == "reset")
            {
                list.Items[1].Selected = false;
                list.Items[0].Selected = true;
                list.Items[2].Selected = true;
                return "ok";
            }
            Check(command == "read", "未知详情夹具指令");
            return list.SelectedIndices.Cast<int>().Sum(i => 1 << i).ToString(Invariant);
        };
    }
}
