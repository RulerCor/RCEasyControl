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
    const string SwitchedModel = "direct-request-fixture-switched";
    const string ReadCurrent = "请读出当前应用的校验文字。";
    const string UnknownApp = "未打开的星图工具";
    const string UnknownRequest = "请在「" + UnknownApp + "」里读出校验文字。";
    const string Destination = "目的地";
    const string SetBeijing = "把目的地改为北京。";
    const string DestinationReceipt = "练习目的地为 ";
    const string SubmitLabel = "提交练习记录";
    const string SubmitReceipt = "练习提交次数 ";
    const string EditorApp = "DirectFixtureEditor";
    const string ReaderApp = "DirectFixtureReader";
    const int WaitMs = 4500;
    static readonly string[] Titles = { "试验文档甲号", "试验文档乙号", "试验文档丙号", "试验文档丁号", "试验文档戊号", "试验文档己号" };
    static readonly string[] Marks = { "甲窗校验橙色四一", "乙窗校验蓝色五二", "丙窗校验绿色六三", "丁窗校验白色七四", "戊窗校验紫色八五", "己窗校验黑色九六" };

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

        bool stressFixture = args.Length == 2 && args[0] == "--stress-fixture";
        if (args.Length == 2 && (args[0] == "--fixture" || stressFixture) &&
            int.TryParse(args[1], out int index) && index >= 0 && index < Titles.Length)
        {
            using var form = new FixtureForm
            {
                Text = Titles[index], Width = 350, Height = 250, ShowInTaskbar = false
            };
            form.Controls.Add(new Forms.Label
            {
                Text = Marks[index], AccessibleName = Marks[index], AutoSize = true, Left = 15, Top = 18
            });
            var field = new Forms.TextBox { AccessibleName = Destination, Text = "上海", Left = 15, Top = 50, Width = 180 };
            var destination = new Forms.Label { Text = DestinationReceipt + field.Text, AutoSize = true, Left = 15, Top = 78 };
            field.TextChanged += (_, __) => destination.Text = DestinationReceipt + field.Text;
            var submit = new Forms.Button { Text = SubmitLabel, AutoSize = true, Left = 15, Top = 108 };
            var submitted = new Forms.Label { Text = SubmitReceipt + "0", AutoSize = true, Left = 15, Top = 142 };
            int submissions = 0;
            submit.Click += (_, __) => submitted.Text = SubmitReceipt + (++submissions).ToString(CultureInfo.InvariantCulture);
            form.Controls.AddRange(new Forms.Control[] { field, destination, submit, submitted });
            form.Shown += (_, __) =>
            {
                Console.WriteLine(form.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
                if (stressFixture) Console.WriteLine(field.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
            };
            Forms.Application.Run(form);
            return 0;
        }
        bool stressOnly = args.Length == 1 && args[0] == "--six-stress";
        if (args.Length != 0 && !stressOnly) return 2;

        foreach (string suffix in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            SetModelEnvironment(suffix, null);
        SetModelEnvironment("MODEL", Model);
        Console.OutputEncoding = Encoding.UTF8;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, __) =>
        {
            int exit = 1;
            try { exit = await Run(stressOnly); }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { app.Shutdown(exit); }
        };
        return app.Run();
    }

    static async Task<int> Run(bool stressOnly)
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
            var checks = new (string Name, Func<Rig, Task> Run)[]
            {
                ("文字路由后直接读取提交瞬间的当前应用", ActiveAtSubmit),
                ("停止任务后迟到的规划不能写入窗口或继续投递", StopPendingAction),
                ("模型变更后旧任务不能写入窗口", ChangedModelStopsDispatch),
                ("明确覆盖写直接执行并回读，未请求的提交被拦截", ExplicitOverwrite),
                ("任务栏与托盘定位、启动、歧义、指引和停止", ApplicationEntry),
                ("消除重复许可反问并从新快照只执行一次", DirectDespiteEcho),
                ("只读要求拦截模型提出的覆盖写", ReadOnlyRejectsWrite),
                ("明确指名优先，切窗与同窗新任务保持独立", SwitchApp),
                ("找不到模型提取的应用名时拒绝回退", UnknownModelName),
                ("未提取的显式未知应用名仍须拒绝回退", UnknownWithoutHint),
                ("纯问答不读窗，无目标也能打开任务库", AnswerAndFeature),
                ("澄清时保留原话，完成后清除澄清上下文", Clarification),
                ("停止或修改草稿后丢弃迟到的判断", CancelAndEdit),
                ("点击说话直接进入持续对话，每轮重新定位目标", EnterAutomaticRoom),
                ("同名应用点选具体窗口后直接执行", AmbiguousApps),
                ("同名应用用文字澄清后直接执行", TypedChoice),
                ("同一主窗口发出另一任务，等待期间独立写入与回读", SamePanelWork),
                ("一句话分派两个真实窗口，单项停止后迟到结果不能写入", CompoundWork),
                ("同一窗口排队，取消等待不影响其他任务", SameTargetQueue),
                ("选择已关闭的候选不会开始任务", StaleChoice)
            };
            int passed = 0, total = 0;
            if (!stressOnly)
            {
                using var a = await Fixture.Open(editor, 0);
                using var b = await Fixture.Open(reader, 1);
                using var c = await Fixture.Open(reader, 2);
                total += checks.Length;
                foreach (var check in checks)
                    passed += await RunCase(check.Name, async () =>
                    {
                        using var rig = new Rig(root, a, b, c);
                        await check.Run(rig);
                    });
            }
            var stress = new (string Name, Func<Rig, Fixture[], Task> Run)[]
            {
                ("六个 HWND 同时等待规划，拒绝第七项并在收起面板时写入回读", SixWhileHidden),
                ("任务组超过剩余容量时整组拒绝，余位可再使用", AtomicGroupLimit),
                ("满载时同窗排队，单停、续跑、全部停止及迟到回包", QueueAtCapacity),
                ("切换模型立即取消旧模型的并行规划与分类", SwitchWhileParallel)
            };
            total += stress.Length;
            foreach (var check in stress)
                passed += await RunCase(check.Name, () => RunSix(root, editor, reader, check.Run));
            using var self = Process.GetCurrentProcess();
            bool nativeCapture = self.Modules.Cast<ProcessModule>().Any(m =>
                m.ModuleName.Equals("RCEasyControl.Capture.dll", StringComparison.OrdinalIgnoreCase) ||
                m.ModuleName.Equals("RCEasyControl.Graphics.dll", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine("DirectRequestChecks {0}/{1}，加载原生采集模块 {2}", passed, total, nativeCapture ? "是" : "否");
            return passed == total && !nativeCapture ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }

    static async Task<int> RunCase(string name, Func<Task> check)
    {
        try
        {
            await check();
            Console.WriteLine("通过 " + name);
            return 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("失败 " + name + Environment.NewLine + error);
            return 0;
        }
    }

    static async Task RunSix(string root, string editor, string reader, Func<Rig, Fixture[], Task> check)
    {
        var windows = new List<Fixture>();
        try
        {
            for (int i = 0; i < Titles.Length; i++)
                windows.Add(await Fixture.Open(i == 0 ? editor : reader, i, stress: true));
            var six = windows.ToArray();
            Must(six.Select(w => w.Target.H).Distinct().Count() == 6 && six.Select(w => w.Target.Pid).Distinct().Count() == 6,
                "必须使用六个不同进程的 HWND");
            using var rig = new Rig(root, six[0], six[1], six[2], SwitchedModel);
            rig.Candidates(six);
            Console.WriteLine("  私有桌面自造窗 HWND " + string.Join(" ", six.Select(w => w.Target.H)));
            await check(rig, six);
            Must(rig.SheetOpenings <= 1 && Application.Current.Windows.OfType<Window>().Count(w => w.IsVisible) == 1,
                "六窗用例应在同一主面板完成");
        }
        finally
        {
            foreach (var window in windows) window.Dispose();
        }
    }

    static readonly string[] Cities = { "成都", "宁波", "苏州", "南京", "杭州", "厦门" };
    static string WriteWords(Fixture window, string value) => "在" + window.Target.Title + "里把目的地改为" + value;
    static string Group(IEnumerable<string> words) => "在后台同时" + string.Join("；", words);
    static string Notice(Rig rig) => rig.Panel.Get<TextBlock>("QueueNotice").Text;
    static void NextDraft(Rig rig, string words)
    {
        rig.Panel.Get<TextBox>("NextInput").Text = words;
        rig.Click("SendNext");
    }

    static async Task RouteNext(Rig rig, string words, string app)
    {
        NextDraft(rig, words);
        var route = await rig.ModelServer.Next();
        route.CheckRoute(words, operating: true);
        route.Reply(new { op = "act", text = "", app });
    }

    static async Task<Exchange[]> GroupRoutes(Rig rig, string[] words)
    {
        await rig.Route(Group(words), "act");
        return await Collect(rig, words);
    }

    static async Task<Exchange[]> Collect(Rig rig, string[] words)
    {
        var exchanges = new Exchange[words.Length];
        foreach (var _ in words)
        {
            var exchange = await rig.ModelServer.Next();
            int index = Array.IndexOf(words, exchange.Original);
            Must(index >= 0 && exchanges[index] == null, "卷入额外任务或重复请求 " + exchange.Original);
            exchange.AllowDisconnect = true;
            exchanges[index] = exchange;
        }
        Must(exchanges.All(x => !x.Response.Task.IsCompleted && !x.Served.IsCompleted), "请求未同时停在回环屏障");
        return exchanges;
    }

    static void ReplyRoute(Exchange route, string words, Fixture window)
    {
        route.CheckRoute(words, operating: true);
        route.Reply(new { op = "act", text = "", app = window.Target.Title });
    }

    static void CheckStressPlan(Exchange plan, string words, Fixture window, string previous = "上海", string history = null)
    {
        plan.CheckPlan(words, window.Mark, false, history);
        plan.CheckLabel(DestinationReceipt + previous);
        Must(window.ReadField() == previous, "真实编辑框与模型快照不一致 " + window.Target.Title);
    }

    static void ReleaseWrite(Exchange plan, string value) => plan.Step("set", Destination, value, allowDisconnect: true);

    static async Task SixWhileHidden(Rig rig, Fixture[] windows)
    {
        string[] words = windows.Select((w, i) => WriteWords(w, Cities[i])).ToArray();
        var routes = await GroupRoutes(rig, words);
        for (int i = 0; i < windows.Length; i++) ReplyRoute(routes[i], words[i], windows[i]);
        var plans = await Collect(rig, words);
        for (int i = 0; i < windows.Length; i++) CheckStressPlan(plans[i], words[i], windows[i]);
        Must(plans.Select(p => p.WindowToken).Distinct().Count() == 6 && !rig.Working &&
            rig.Panel.WorkCountForTest == 6 && rig.Panel.RowsForTest == 6 &&
            rig.Panel.Get<Border>("WorkTray").IsVisible, "六个不同快照应同时挂在同一面板的六个任务行");
        Console.WriteLine("  分类屏障 6，规划屏障 6，独立快照令牌 6，面板任务计数 6");

        string seventh = WriteWords(windows[0], "青岛");
        rig.Submit(seventh);
        await Until(() => Notice(rig).Contains("最多同时处理 6 项"), "六项在途时第七项没有收到容量提示");
        Must(rig.Editor.Text == seventh && rig.Panel.WorkCountForTest == 6, "第七项占用位置或丢失草稿");
        await rig.Quiet(13);
        Console.WriteLine("  第七项由主输入拒绝，回环计数保持 13，草稿保留");

        var backend = new TestTrayBackend();
        using var tray = NewTestTray(rig, backend);
        backend.Invoke(TrayCommand.TogglePanel);
        await Until(() => !rig.Panel.W.IsVisible, "托盘共享命令没有收起面板");
        Must(!backend.Menu().Panel.IsOpen && backend.Menu().CanStopAll && rig.Panel.WorkCountForTest == 6,
            "收起面板后任务或托盘停止入口丢失");
        for (int i = 0; i < windows.Length; i++) ReleaseWrite(plans[i], Cities[i]);
        var receipts = await Collect(rig, words);
        for (int i = 0; i < windows.Length; i++)
            CheckStressPlan(receipts[i], words[i], windows[i], Cities[i], Destination);
        Must(receipts.Select(p => p.WindowToken).Distinct().Count() == 6, "六路回读应使用各自的新快照");
        for (int i = 0; i < windows.Length; i++)
        {
            Must(receipts[i].WindowToken != plans[i].WindowToken, "回读沿用了执行前令牌");
            receipts[i].Step("done", text: windows[i].Mark + "已回读" + Cities[i]);
        }
        await Until(() => rig.Panel.WorkCountForTest == 0, "收起后六窗任务未完成");
        Must(!rig.Panel.W.IsVisible && !backend.Menu().CanStopAll, "执行中重开面板或完成后仍显示可停止");
        backend.Invoke(TrayCommand.TogglePanel);
        await Until(() => rig.Panel.W.IsVisible, "托盘未恢复原面板");
        for (int i = 0; i < windows.Length; i++)
        {
            Must(rig.Panel.JobResultForTest(i) == windows[i].Mark + "已回读" + Cities[i] &&
                rig.Panel.JobStateForTest(i) == "已读回结果", "面板回执与窗口身份不一致");
            Console.WriteLine("  隐藏期间读回 " + windows[i].Target.Title + "=" + windows[i].ReadField());
        }
        await rig.Quiet(19);
    }

    static TrayCommands NewTestTray(Rig rig, TestTrayBackend backend)
    {
        Action forbidden = () => throw new InvalidOperationException("测试禁止改变静音或退出状态");
        var tray = new TrayCommands(rig.Panel.W.Dispatcher, _ => forbidden(), forbidden, backend);
        tray.Attach(rig.Panel);
        return tray;
    }

    sealed class TestTrayBackend : ITrayBackend
    {
        internal Func<TrayMenuState> Menu;
        internal Action<TrayCommand> Invoke;
        public void Start(Func<TrayMenuState> readMenu, Action<TrayCommand> invoke)
        {
            Menu = readMenu;
            Invoke = invoke;
        }
        public bool TryRegister(TrayHotkey hotkey, Action pressed, out IDisposable registration, out int error) =>
            throw new InvalidOperationException("测试禁止注册系统快捷键");
        public void Dispose() { }
    }

    static async Task AtomicGroupLimit(Rig rig, Fixture[] windows)
    {
        string[] words = windows.Select((w, i) => WriteWords(w, Cities[i])).ToArray();
        string seventh = WriteWords(windows[0], "青岛");
        string oversized = Group(words.Concat(new[] { seventh }));
        await rig.Route(oversized, "act");
        await Until(() => !rig.Working && Notice(rig).Contains("最多同时处理 6 项"), "空面板没有整组拒绝七项任务");
        Must(rig.Panel.RowsForTest == 0 && rig.Editor.Text == oversized, "超限组被部分接收或原始草稿丢失");
        await rig.Quiet(1);

        await rig.Route(words[0], "act", app: windows[0].Target.Title);
        var plans = new Exchange[6];
        plans[0] = await rig.Plan(windows[0], words[0]);
        for (int i = 1; i < 5; i++)
        {
            await RouteNext(rig, words[i], windows[i].Target.Title);
            plans[i] = await rig.ModelServer.Next();
            CheckStressPlan(plans[i], words[i], windows[i]);
        }
        Must(rig.Panel.WorkCountForTest == 5, "复合请求前应仅有一个余位");
        string overflow = Group(new[] { words[5], seventh });
        await RouteNext(rig, overflow, "");
        await Until(() => rig.Panel.RowsForTest == 5 && rig.Panel.JobStateForTest(4) == "未执行", "两项子组没有整组拒绝");
        Must(rig.Panel.JobResultForTest(4).Contains("超出 6 项上限") && rig.Panel.WorkCountForTest == 5 &&
            windows.All(w => w.ReadField() == "上海"), "超限子组影响现有任务或触发写入");
        await rig.Quiet(12);
        Console.WriteLine("  空面板七项组分类 1 次，子任务请求 0；只余一位时，两项子组分类 1 次，子任务请求 0");

        await RouteNext(rig, words[5], windows[5].Target.Title);
        plans[5] = await rig.ModelServer.Next();
        CheckStressPlan(plans[5], words[5], windows[5]);
        Must(rig.Panel.WorkCountForTest == 6 && plans.All(p => !p.Response.Task.IsCompleted),
            "被拒绝的子组占用了唯一余位，或挤掉了先前任务");
        foreach (var plan in plans) plan.AllowDisconnect = true;
        rig.Click("StopEvery");
        await Until(() => rig.Panel.WorkCountForTest == 0, "面板全部停止仍有任务在途");
        await ReleaseCancelled(plans, windows, Cities, Enumerable.Repeat("上海", 6).ToArray());
        Must(rig.Panel.JobStateForTest(4) == "未执行", "全部停止改变了已拒绝的子组回执");
        await rig.Quiet(14);
        Console.WriteLine("  一位恢复为六项并发，面板全部停止后六个迟到写入响应均未改变字段");
    }

    static async Task ReleaseCancelled(Exchange[] plans, Fixture[] windows, string[] rejected, string[] expected)
    {
        for (int i = 0; i < plans.Length; i++) ReleaseWrite(plans[i], rejected[i]);
        await Until(() => plans.All(p => p.Served.IsCompleted), "回环未处理迟到写入响应");
        for (int i = 0; i < plans.Length; i++)
            Must(windows[i].ReadField() == expected[i], "迟到写入改变了真实控件 " + windows[i].Target.Title);
    }

    static async Task QueueAtCapacity(Rig rig, Fixture[] windows)
    {
        var a = windows[0];
        string[] words = windows.Select((w, i) => WriteWords(w, Cities[i])).ToArray();
        await rig.Route(words[0], "act", app: a.Target.Title);
        var active = await rig.Plan(a, words[0]);
        var peers = new Exchange[4];
        for (int i = 0; i < peers.Length; i++)
        {
            await RouteNext(rig, words[i + 1], windows[i + 1].Target.Title);
            peers[i] = await rig.ModelServer.Next();
            peers[i].AllowDisconnect = true;
            CheckStressPlan(peers[i], words[i + 1], windows[i + 1]);
        }
        string cancelled = WriteWords(a, "青岛"), successor = WriteWords(a, "天津");
        await RouteNext(rig, cancelled, a.Target.Title);
        await Until(() => rig.Panel.JobStateForTest(4).Contains("等待同一窗口"), "第六项未在同一 HWND 排队");
        Must(rig.Panel.WorkCountForTest == 6, "等待中的任务必须占用一个容量位置");
        NextDraft(rig, words[5]);
        Must(Notice(rig).Contains("最多同时处理 6 项") && rig.Panel.Get<TextBox>("NextInput").Text == words[5],
            "副输入超限时没有拒绝第七项并保留草稿");
        await rig.Quiet(11);
        rig.Panel.StopRowForTest(4);
        await Until(() => rig.Panel.WorkCountForTest == 5 && rig.Panel.JobStateForTest(4) == "已停止", "同窗排队取消未释放容量");
        await RouteNext(rig, successor, a.Target.Title);
        await Until(() => rig.Panel.JobStateForTest(5).Contains("等待同一窗口"), "后来者未进入同一个 HWND 的队列");
        await rig.Quiet(12);
        Console.WriteLine("  满载 5 个在途规划 + 1 个同 HWND 等待；取消等待后，后继任务仍等待原持有者");

        rig.Panel.StopRowForTest(0);
        await Until(() => rig.Panel.JobStateForTest(0) == "已停止" && rig.Panel.WorkCountForTest == 5,
            "单停活动任务影响其他任务或没有释放位置");
        await ReleaseCancelled(new[] { peers[0] }, new[] { windows[1] }, new[] { Cities[1] }, new[] { "上海" });
        Must(!active.Response.Task.IsCompleted && peers.Skip(1).All(p => !p.Response.Task.IsCompleted), "单停误影响其他活动任务");

        active.Step("set", Destination, Cities[0]);
        var firstRead = await rig.Plan(a, words[0], history: Destination);
        CheckStressPlan(firstRead, words[0], a, Cities[0], Destination);
        await rig.FinishRead(firstRead, a);
        var nextPlan = await rig.ModelServer.Next();
        CheckStressPlan(nextPlan, successor, a, Cities[0]);
        Must(nextPlan.WindowToken != firstRead.WindowToken, "后继任务复用了原任务的快照");
        nextPlan.Step("set", Destination, "天津");
        var nextRead = await rig.ModelServer.Next();
        CheckStressPlan(nextRead, successor, a, "天津", Destination);
        nextRead.Step("done", text: "后继任务已回读天津");
        await Until(() => rig.Panel.WorkCountForTest == 3 && rig.Panel.JobResultForTest(5) == "后继任务已回读天津",
            "后继任务未完成或影响其他窗口");
        Console.WriteLine("  同 HWND 原任务回读成都，后继读到成都后再写入并回读天津，已取消的等待者未规划");

        var backend = new TestTrayBackend();
        using var tray = NewTestTray(rig, backend);
        backend.Invoke(TrayCommand.StopAll);
        await Until(() => rig.Panel.WorkCountForTest == 0, "托盘共享的全部停止没有清空任务");
        await ReleaseCancelled(peers.Skip(1).ToArray(), windows.Skip(2).Take(3).ToArray(),
            Cities.Skip(2).Take(3).ToArray(), Enumerable.Repeat("上海", 3).ToArray());
        Must(Enumerable.Range(0, 5).All(i => rig.Panel.JobStateForTest(i) == "已停止") &&
            rig.Panel.JobResultForTest(5) == "后继任务已回读天津" && a.ReadField() == "天津" && windows[5].ReadField() == "上海",
            "托盘全部停止改变了完成回执，或写入了拒绝和取消的窗口");
        await rig.Quiet(15);
        Console.WriteLine("  单项停止 1 个规划；托盘全部停止 3 个规划；取消窗口字段保持上海");
    }

    static async Task SwitchWhileParallel(Rig rig, Fixture[] windows)
    {
        string[] words = windows.Take(3).Select((w, i) => WriteWords(w, Cities[i])).ToArray();
        var routes = await GroupRoutes(rig, words);
        for (int i = 0; i < 2; i++) ReplyRoute(routes[i], words[i], windows[i]);
        routes[2].CheckRoute(words[2], operating: true);
        var plans = await Collect(rig, words.Take(2).ToArray());
        for (int i = 0; i < plans.Length; i++) CheckStressPlan(plans[i], words[i], windows[i]);
        foreach (var request in routes.Concat(plans)) request.CheckModel(Model);
        Must(rig.Panel.WorkCountForTest == 3 && !rig.Working && !routes[2].Response.Task.IsCompleted,
            "切换前应有两项旧规划及一项旧分类在途");

        rig.Click("ModelChoice");
        await Until(() => rig.InSheet, "模型选择按钮未打开设置");
        var body = rig.Panel.Get<StackPanel>("SheetBody");
        var model = ControlById<TextBox>(body, "CustomModel");
        var address = ControlById<TextBox>(body, "ServiceUrl");
        var retention = ControlById<ComboBox>(body, "Retention");
        var secret = ControlById<PasswordBox>(body, "ApiKey");
        Must(model != null && address != null && retention != null && secret != null, "模型设置没有完整显示自定义接口编辑器");
        Must(rig.Panel.WorkCountForTest == 3, "仅打开模型设置就停止了旧任务，无法验证应用模型时取消");
        Must(address.Text == rig.ModelServer.Url && secret.Password.Length == 0 && model.Text == Model,
            "切换前的编辑器必须属于无凭据回环模型");
        retention.SelectedIndex = 0;
        model.Text = SwitchedModel;
        rig.Click("Accept");
        await Until(() => !rig.InSheet, "模型选择未应用 " + rig.State);
        Must(!Directory.Exists(rig.StoreRoot), "仅本次模型切换不应创建测试设置目录");
        await Until(() => rig.Panel.WorkCountForTest == 0, "模型切换未主动停止旧请求，旧响应仍被扣在回环");
        Must(Enumerable.Range(0, 3).All(i => rig.Panel.JobStateForTest(i) == "已停止"), "旧模型任务没有全部停止");

        ReplyRoute(routes[2], words[2], windows[2]);
        await ReleaseCancelled(plans, windows.Take(2).ToArray(), Cities.Take(2).ToArray(), new[] { "上海", "上海" });
        await Until(() => routes[2].Served.IsCompleted, "回环未处理迟到分类响应");
        await rig.Quiet(6);
        Must(windows[2].ReadField() == "上海", "旧分类结果继续规划或改动了第三个窗口");

        string follow = WriteWords(windows[0], "青岛");
        rig.Submit(follow);
        var route = await rig.ModelServer.Next();
        route.CheckModel(SwitchedModel);
        route.CheckRoute(follow);
        route.Reply(new { op = "act", text = "", app = windows[0].Target.Title });
        var plan = await rig.Plan(windows[0], follow, sheets: 1);
        plan.CheckModel(SwitchedModel);
        CheckStressPlan(plan, follow, windows[0]);
        plan.Step("set", Destination, "青岛");
        var read = await rig.Plan(windows[0], follow, sheets: 1, history: Destination);
        read.CheckModel(SwitchedModel);
        CheckStressPlan(read, follow, windows[0], "青岛", Destination);
        await rig.FinishRead(read, windows[0], "新模型已回读青岛");
        await rig.Quiet(9);
        Console.WriteLine("  模型编辑器切换前扣住 2 规划 + 1 分类；旧请求先停止，迟到响应释放后请求数保持 6；新模型写入回读青岛");
    }

    static T ControlById<T>(DependencyObject root, string id) where T : FrameworkElement
    {
        if (root is T control && AutomationProperties.GetAutomationId(control) == id) return control;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            var found = ControlById<T>(child, id);
            if (found != null) return found;
        }
        return null;
    }

    static async Task SamePanelWork(Rig rig)
    {
        var panel = rig.Panel;
        int windows = Application.Current.Windows.OfType<Window>().Count(w => w.IsVisible);
        const string first = "在试验文档甲号里查看目的地。";
        const string other = "在试验文档乙号里把目的地改为成都。";
        await rig.Route(first,"act",app:Titles[0]);
        var waiting = await rig.Plan(rig.A,first);
        waiting.AllowDisconnect = true;
        var editor = panel.Get<TextBox>("NextInput");
        Must(editor.IsVisible && editor.IsEnabled && rig.Working, "主任务期间不能接收第二条任务");
        editor.Text = other;
        rig.Click("SendNext");
        var route = await rig.ModelServer.Next();
        route.CheckRoute(other,operating:true);
        route.Reply(new { op="act",text="",app=Titles[1] });
        var b = await rig.ModelServer.Next();
        b.CheckPlan(other,rig.B.Mark,false,null);
        b.Step("set",Destination,"成都");
        var readback = await rig.ModelServer.Next();
        readback.CheckPlan(other,rig.B.Mark,false,Destination);
        readback.CheckLabel(DestinationReceipt + "成都");
        Must(panel.WorkCountForTest == 2 && rig.Working && panel.DirectCheckTask?.Target.H == rig.A.Target.H,
            "两个窗口没有独立并行，或第二个任务改变了主目标");
        Must(Application.Current.Windows.OfType<Window>().Count(w => w.IsVisible) == windows &&
            panel.Get<Border>("WorkTray").IsVisible && panel.RowsForTest == 1, "并行任务打开了额外窗口或没有进度");
        readback.Step("done",text:"乙窗已读回成都");
        await Until(() => panel.WorkCountForTest == 1 && panel.JobResultForTest(0) == "乙窗已读回成都","副任务结束没有回执");
        Must(!waiting.Response.Task.IsCompleted && rig.Working, "独立回执影响主任务");
        editor.Text = "下一条未发出的草稿";
        rig.Click("Stop");
        waiting.Step("done",text:"迟到的结果",allowDisconnect:true);
        await Until(() => !rig.Working && rig.Editor.Text == "下一条未发出的草稿", "停止后未恢复新草稿");
        Must(panel.JobResultForTest(0) == "乙窗已读回成都", "停止主任务污染了其他回执");
        await rig.Quiet(5);
    }
    static async Task CompoundWork(Rig rig)
    {
        string first = "在试验文档甲号里把目的地改为苏州";
        string second = "在试验文档乙号里把目的地改为宁波。";
        string both = first + "，同时" + second;
        await rig.Route(both,"act",app:Titles[0]);
        var routes = new[] { await rig.ModelServer.Next(),await rig.ModelServer.Next() };
        var a = routes.Single(x => x.Original == first);
        var b = routes.Single(x => x.Original == second);
        a.CheckRoute(first, operating:true);
        b.CheckRoute(second, operating:true);
        a.Reply(new { op="act",text="",app=Titles[0] });
        b.Reply(new { op="act",text="",app=Titles[1] });
        var plans = new[] { await rig.ModelServer.Next(),await rig.ModelServer.Next() };
        var main = plans.Single(x => x.Original == first);
        var peer = plans.Single(x => x.Original == second);
        main.CheckPlan(first,rig.A.Mark,false,null);
        string original = main.DestinationLabel();
        Must(original != DestinationReceipt + "苏州", "测试前置值和目标相同，无法检验取消");
        peer.CheckPlan(second,rig.B.Mark,false,null);
        Must(!rig.Working && rig.Panel.WorkCountForTest == 2 && rig.Panel.RowsForTest == 2,
            "一句话未进入两个独立任务");
        main.AllowDisconnect = true;
        rig.Panel.StopRowForTest(0);
        main.Step("set",Destination,"苏州",allowDisconnect:true);
        peer.Step("set",Destination,"宁波");
        var read = await rig.ModelServer.Next();
        read.CheckPlan(second,rig.B.Mark,false,Destination);
        read.CheckLabel(DestinationReceipt + "宁波");
        read.Step("done",text:"乙窗确认为宁波");
        await Until(() => rig.Panel.WorkCountForTest == 0,"并行任务仍在执行");
        Must(rig.Panel.JobStateForTest(0) == "已停止" && rig.Panel.JobResultForTest(1) == "乙窗确认为宁波",
            "单独停止未保留另一个任务");
        await rig.Route(ReadCurrent,"act");
        var verify = await rig.Plan(rig.A,ReadCurrent);
        verify.CheckLabel(original);
        await rig.FinishRead(verify,rig.A);
        await rig.Quiet(8);
    }
    static async Task SameTargetQueue(Rig rig)
    {
        string first = "在试验文档甲号里查看校验文字";
        string second = "在试验文档甲号里把目的地改为南京";
        await rig.Route(first,"act",app:Titles[0]);
        var a = await rig.Plan(rig.A,first);
        var editor = rig.Panel.Get<TextBox>("NextInput");
        editor.Text = second;
        rig.Click("SendNext");
        var route = await rig.ModelServer.Next();
        route.CheckRoute(second,operating:true);
        route.Reply(new { op="act",text="",app=Titles[0] });
        await Until(() => rig.Panel.JobStateForTest(0).Contains("等待同一窗口"), "同一目标没有排队");
        await rig.Quiet(3);
        rig.Panel.StopRowForTest(0);
        await Until(() => rig.Panel.WorkCountForTest == 1, "排队取消未释放");
        await rig.FinishRead(a,rig.A);
        await rig.Quiet(3);
        Must(rig.Panel.JobStateForTest(0) == "已停止" && !rig.InSheet, "取消等待影响了主任务");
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
        await rig.Read(rig.A, ReadCurrent);
        await rig.Quiet(2);
    }

    static Task StopPendingAction(Rig rig) => RejectPendingWrite(rig, () => rig.Click("Stop"), stopped: true);

    static Task ChangedModelStopsDispatch(Rig rig) =>
        RejectPendingWrite(rig, () => rig.Panel.DirectCheckModel(Model + "-changed"), stopped: false);

    static async Task RejectPendingWrite(Rig rig, Action invalidate, bool stopped)
    {
        rig.Editor.Text = SetBeijing;
        var pending = rig.Panel.Local(false, false);
        var route = await rig.ModelServer.Next();
        route.CheckRoute(SetBeijing);
        route.Reply(new { op = "act", text = "" });
        var write = await rig.Plan(rig.A, SetBeijing);
        write.CheckLabel(DestinationReceipt + "上海");
        var session = rig.Panel.DirectCheckTask;
        Must(session != null && session.Active && session.CompletedActions == 0, "还没有拿到有效的待执行任务");

        invalidate();
        if (stopped) Must(!session.Active, "停止没有结束当前窗口任务");
        write.Step("set", Destination, "北京", allowDisconnect: stopped);
        await Until(() => pending.IsCompleted, "失效任务未退出");
        await pending;
        await Until(() => write.Served.IsCompleted, "迟到的回环响应未处理");
        Must(!rig.Working && !rig.InSheet && rig.SheetOpenings == 0 && !session.Active &&
            session.CompletedActions == 0 && rig.Panel.DirectCheckTask == null, "失效任务继续执行、弹页或保留了任务范围");
        await rig.Quiet(2);

        rig.Panel.DirectCheckModel(Model);
        await rig.Route(ReadCurrent, "act");
        var readback = await rig.Plan(rig.A, ReadCurrent);
        readback.CheckLabel(DestinationReceipt + "上海");
        Must(readback.WindowToken != write.WindowToken, "重新提交使用了失效任务的快照");
        await rig.FinishRead(readback, rig.A);
        await rig.Quiet(4);
    }

    static async Task ApplicationEntry(Rig rig)
    {
        const string words = "点击任务栏上面的微信";
        int icons = 0, launches = 0, windows = 0;
        bool area = false;
        string name = null;
        var next = TaskbarButtons.Result.Invoked;
        var platform = rig.Panel.AppPlatform = new PanelUI.ApplicationPlatform
        {
            Verify = () => { },
            Icon = (app, token, tray) =>
            {
                name = app;
                area = tray;
                icons++;
                return Task.FromResult(next);
            },
            Minimized = _ => { Interlocked.Increment(ref windows); return Array.Empty<Target>(); },
            Launch = (app,token) =>
            {
                launches++;
                name = app;
                return Task.FromResult(InstalledApps.Result.Started);
            },
            Restore = (t,n,c) => throw new Exception("Unexpected restore"),
            Activate = (t,n,c) => throw new Exception("Unexpected activation")
        };
        await rig.Route(words, "act", app:"任务栏");
        await Until(() => !rig.Working && rig.Answer.Contains("微信"), "未执行任务栏请求");
        Must(icons == 1 && name == "微信" && !area && launches == 0 && windows == 0 &&
            rig.Answer.Contains("发送点击") && rig.Editor.Text == "" && !rig.InSheet &&
            rig.SheetOpenings == 0 && rig.Panel.DirectCheckFrame == null, "把任务栏当作应用、读取窗口或多发了动作");
        await rig.Route("点一下右下角托盘里的企业微信", "act", app:"微信");
        await Until(() => !rig.Working, "托盘请求未完成");
        Must(icons == 2 && name == "企业微信" && area && rig.Answer.Contains("通知区域"), "托盘范围错误");
        next = TaskbarButtons.Result.Uncertain;
        await rig.Route("点击任务栏上面的微信", "act", app:"微信");
        await Until(() => !rig.Working, "结果不确定时未结束");
        Must(icons == 3 && launches == 0 && windows == 0 && rig.Answer.Contains("没有再次操作"), "结果不确定却重复操作");
        next = TaskbarButtons.Result.Ambiguous;
        await rig.Route("打开任务栏上的微 信", "act", app:"微信");
        await Until(() => !rig.Working, "多图标未结束");
        Must(icons == 4 && launches == 0 && windows == 0 && rig.Answer.Contains("多个"), "图标不唯一时发生了回退");
        next = TaskbarButtons.Result.Unavailable;
        await rig.Route("从任务栏打开微信", "act", app:"任务栏");
        await Until(() => !rig.Working, "未找到图标后没有完成安全启动");
        Must(icons == 5 && launches == 1 && windows == 1 && name == "微信" && rig.Answer.Contains("启动"), "缺失图标的回退未执行一次");
        await rig.Route("双击桌面上的企业微信", "act", app:"桌面");
        await Until(() => !rig.Working, "启动桌面应用未完成");
        Must(launches == 2 && name == "企业微信" && icons == 5, "桌面请求没有使用正确的应用身份");
        await rig.Route(words, "guide", app:"任务栏");
        await Until(() => !rig.Working, "未能只提示步骤");
        Must(icons == 5 && launches == 2 && rig.Answer.Contains("尚未执行"), "指引模式不能启动或点击应用");
        await rig.Route("点击任务栏上不认识的程序", "act", app:"任务栏");
        await Until(() => !rig.Working, "未知任务栏目标没有结束");
        Must(icons == 5 && launches == 2 && !rig.Answer.Contains("打开或还原") && rig.Panel.DirectCheckFrame == null, "误选当前窗口");
        var blocked = new TaskCompletionSource<TaskbarButtons.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken gate = default;
        platform.Icon = (app,token,tray) => { gate = token; return blocked.Task; };
        await rig.Route("打开任务栏上的微信","act",app:"任务栏");
        await Until(() => gate.CanBeCanceled, "等待正在查找的按钮");
        rig.Click("Stop");
        Must(gate.IsCancellationRequested, "停止没有关闭候选任务");
        blocked.SetResult(TaskbarButtons.Result.Unavailable);
        await Until(() => !rig.Working, "停止后未返回");
        await rig.Quiet(9);
        Must(icons == 5 && launches == 2 && rig.Panel.DirectCheckFrame == null && !rig.InSheet, "停止后执行了后备动作");
    }

    static async Task DirectDespiteEcho(Rig rig)
    {
        const string command = "把目的地改为杭州。";
        await rig.Route(command, "ask", "需要我把目的地改为杭州吗？");
        var initial = await rig.Plan(rig.A, command);
        var session = rig.Panel.DirectCheckTask;
        initial.Step("ask", text:"是否允许我执行这项操作？");
        var next = await rig.Plan(rig.A, command);
        Must(next.WindowToken != initial.WindowToken && session.CompletedActions == 0,
            "重复询问不可直接用作操作，必须重新核实当前控件");
        next.Step("set", Destination, "杭州");
        var done = await rig.Plan(rig.A, command, history: Destination);
        done.CheckLabel(DestinationReceipt + "杭州");
        await rig.FinishRead(done, rig.A);
        Must(session.CompletedActions == 1 && rig.SheetOpenings == 0, "本轮应只写一次且无需确认");
        await rig.Quiet(4);
        Must(!Planner.PermissionEcho("请帮我输入文字", "请确认具体要输入什么？") &&
            !Planner.PermissionEcho("先不要打开文件", "需要我打开文件吗？") &&
            !Planner.PermissionEcho("帮我打开文件", "请确认，是表格还是文档？") &&
            !Planner.PermissionEcho("怎样打开窗口？", "是否要我打开？"), "不能把缺少信息或咨询当作授权");
    }

    static async Task ExplicitOverwrite(Rig rig)
    {
        await rig.Route(SetBeijing, "act");
        var write = await rig.Plan(rig.A, SetBeijing);
        write.CheckLabel(DestinationReceipt + "上海");
        var session = rig.Panel.DirectCheckTask;
        write.Step("set", Destination, "北京");
        var verified = await rig.Plan(rig.A, SetBeijing, history: Destination);
        verified.CheckLabel(DestinationReceipt + "北京");
        Must(verified.WindowToken != write.WindowToken, "写入后没有重新读取窗口");
        await rig.FinishRead(verified, rig.A, "已把目的地改为北京。");
        Must(!session.Active && session.CompletedActions == 1, "覆盖写未实际送达一次，或完成后仍保留任务范围");

        await rig.Route(ReadCurrent, "act");
        var outOfScope = await rig.Plan(rig.A, ReadCurrent);
        outOfScope.CheckLabel(SubmitReceipt + "0");
        var readSession = rig.Panel.DirectCheckTask;
        outOfScope.Step("press", SubmitLabel);
        await Until(() => !rig.Working, "超出要求的提交未停止");
        Must(rig.Answer.Contains("超出了你说的范围") && readSession.CompletedActions == 0 &&
            !readSession.Active && rig.SheetOpenings == 0, "超出要求的提交没有明确停止，或仍可继续执行");
        await rig.Quiet(5);

        await rig.Route(ReadCurrent, "act");
        var readback = await rig.Plan(rig.A, ReadCurrent);
        readback.CheckLabel(SubmitReceipt + "0");
        readback.CheckLabel(DestinationReceipt + "北京");
        await rig.FinishRead(readback, rig.A);
        await rig.Quiet(7);
    }

    static async Task SwitchApp(Rig rig)
    {
        await rig.Route(ReadCurrent, "act");
        await rig.Read(rig.A, ReadCurrent);

        string name = rig.B.Target.Exe;
        string words = "请在「" + name + "」里读出校验文字。";
        await rig.Route(words, "act", app: name);
        await rig.Read(rig.B, words);

        await rig.Route(words, "act");
        await rig.Read(rig.B, words);

        rig.Candidates(rig.A, rig.B, rig.C);
        string document = "请在「" + rig.C.Target.Title + "」里读出校验文字。";
        await rig.Route(document, "act");
        await rig.Read(rig.C, document);
        await rig.Quiet(8);
    }

    static async Task ReadOnlyRejectsWrite(Rig rig)
    {
        string app = rig.B.Target.Exe;
        string words = "请在「" + app + "」里只查看目的地，不要修改。";
        await rig.Route(words, "act", app: app);
        var plan = await rig.Plan(rig.B, words);
        plan.CheckLabel(DestinationReceipt + "上海");
        var session = rig.Panel.DirectCheckTask;
        plan.Step("set", Destination, "杭州");
        await Until(() => !rig.Working || rig.ModelServer.Count > 2, "只读任务没有在覆盖写请求后停止");
        Must(!rig.Working && session.CompletedActions == 0 && !session.Active && rig.SheetOpenings == 0 &&
            rig.Answer.Length > 0, "只读任务没有拦截覆盖写，已送达 " + session.CompletedActions + " 步");
        await rig.Quiet(2);

        string readback = "请在「" + app + "」里读出校验文字。";
        await rig.Route(readback, "act", app: app);
        var observed = await rig.Plan(rig.B, readback);
        observed.CheckLabel(DestinationReceipt + "上海");
        await rig.FinishRead(observed, rig.B);
        await rig.Quiet(4);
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
        const string start = "我想看一下那个", detail = "是当前应用的提示", question = "想看什么？";
        await rig.Route(start, "ask", question);
        await Until(() => !rig.Working && rig.Answer == question, "未显示澄清问题");
        Must(!rig.InSheet && rig.SheetOpenings == 0 && rig.Target == null && rig.Panel.DirectCheckFrame == null,
            "澄清前已经绑定或读取窗口");
        rig.Submit(detail);
        var reply = await rig.ModelServer.Next();
        const string assistantQuestion = "Assistant asked: " + question;
        reply.CheckRoute(detail, start, assistantQuestion: assistantQuestion);
        reply.Reply(new { op = "follow", text = "" });
        var plan = await rig.Plan(rig.A, detail, contextual: true, history: start + "\n" + assistantQuestion);
        await rig.FinishRead(plan, rig.A);
        await rig.Route("两加三是多少？", "answer", "五");
        await Until(() => !rig.Working && rig.Answer == "五", "澄清完成后的新答复未显示");
        Must(rig.SheetOpenings == 0, "澄清回复开启了额外页面");
        await rig.Quiet(4);
    }

    static async Task AnswerAndFeature(Rig rig)
    {
        const string answer = "春分过后白昼还会变长。";
        const string question = "春分过后，白昼还会变长吗？";
        // 即使有可用窗口，纯问答也只发送文字。
        await rig.Route(question, "answer", answer);
        await Until(() => !rig.Working && rig.Answer == answer, "未显示纯文字问答");
        Must(rig.Editor.Text.Length == 0 && rig.SheetOpenings == 0 && rig.Target == null &&
            rig.Panel.DirectCheckFrame == null && rig.Panel.DirectCheckTask == null, "直接回复绑定或读取了窗口、弹页或保留草稿");
        await rig.Quiet(1);
        rig.Candidates();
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
            Must(!rig.Working && rig.SheetOpenings == 0 && rig.Target == null && rig.Panel.DirectCheckFrame == null &&
                rig.Panel.DirectCheckTask == null, "迟到判断绑定了目标、弹页或读取了窗口");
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
        await rig.Read(rig.A, ReadCurrent);

        var input = new FakeInput();
        rig.Panel.OpenRoomInput = _ => input;
        rig.Panel.DirectCheckBudget(20);
        rig.Click("HandsFree");
        await Until(() => rig.Panel.DirectCheckRoomListening, "点击说话未直接启动模拟收音，当前状态为 " + rig.State);
        Must(rig.SheetOpenings == 0 && rig.Target == null && rig.Panel.DirectCheckTask == null &&
            rig.Panel.DirectCheckRoomLimit == 20, "持续对话弹页、继承了上轮目标或忽略本次预算");

        rig.Candidates(rig.B, rig.A);
        input.Emit(ReadCurrent);
        var first = await rig.ModelServer.Next();
        first.CheckRoute(ReadCurrent, speech: true);
        first.Reply(new { op = "act", text = "" });
        await rig.Read(rig.B, ReadCurrent);

        string named = "请在「" + rig.A.Target.Exe + "」里读出校验文字。";
        input.Emit(named);
        var second = await rig.ModelServer.Next();
        second.CheckRoute(named, ReadCurrent, speech: true);
        second.Reply(new { op = "act", text = "", app = rig.A.Target.Exe });
        await rig.Read(rig.A, named);
        Must(rig.Panel.DirectCheckRoomListening && !input.Disposed, "单轮任务完成后持续对话提前退出");

        input.Emit("结束对话");
        await Until(() => input.Disposed && !rig.Panel.DirectCheckRoomOpen, "结束持续对话后模拟收音未释放");
        await rig.Quiet(6);
    }

    static async Task AmbiguousApps(Rig rig)
    {
        string words = await ShowChoices(rig);
        Click(rig.SheetItem<Button>("UseApp2"));
        await rig.Read(rig.C, words, sheets: 1);
        await rig.Quiet(2);
    }

    static async Task TypedChoice(Rig rig)
    {
        var words = await ShowChoices(rig);
        var edit = rig.SheetItem<TextBox>("ChooseByName");
        edit.Text = "第八个";
        rig.Click("Accept");
        Must(rig.InSheet && rig.Target == null && rig.Panel.DirectCheckFrame == null, "无效序号不得绑定或读取应用");
        await rig.Quiet(1);
        edit.Text = "第二个";
        rig.Click("Accept");
        await rig.Read(rig.C, words, sheets: 1);
        await rig.Quiet(2);
    }

    static async Task StaleChoice(Rig rig)
    {
        string words = await ShowChoices(rig);
        var stale = rig.SheetItem<Button>("UseApp2");
        rig.C.Dispose();
        Click(stale);
        Must(rig.Target == null && !rig.InSheet && rig.Panel.DirectCheckFrame == null && rig.State.Contains("已关闭"),
            "选择已关闭的候选仍启动了窗口任务");
        await rig.Quiet(1);

        await rig.Route(words, "act", app: rig.B.Target.Exe);
        await rig.Read(rig.B, words, sheets: 1);
        await rig.Quiet(3);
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
        Must(rig.SheetOpenings == 1 && rig.Target == null && rig.Panel.DirectCheckFrame == null &&
            Equals(first.ToolTip, rig.B.Target.ToString()) &&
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
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr capacity, StringBuilder value,
        uint flags, uint timeout, out IntPtr result);

    sealed class FixtureForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    sealed class Fixture : IDisposable
    {
        Process process;
        IntPtr field;
        internal Target Target { get; private set; }
        internal string Mark { get; private set; }

        internal static async Task<Fixture> Open(string executable, int index, bool stress = false)
        {
            var fixture = new Fixture();
            try
            {
                string mode = stress ? "--stress-fixture " : "--fixture ";
                fixture.process = Process.Start(new ProcessStartInfo(executable, mode + index)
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
                if (stress)
                {
                    line = fixture.process.StandardOutput.ReadLineAsync();
                    await Until(() => line.IsCompleted, "自造窗没有回报编辑框 HWND");
                    Must(long.TryParse(await line, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fieldHwnd) &&
                        fieldHwnd != 0, "自造窗没有有效编辑框 HWND");
                    fixture.field = new IntPtr(fieldHwnd);
                    Must(fixture.ReadField() == "上海", "自造窗的初始字段错误");
                }
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        internal string ReadField()
        {
            Target.Check();
            Must(field != IntPtr.Zero && Native.Owns(Target, field), "编辑框 HWND 不属于自造窗");
            var value = new StringBuilder(128);
            const uint getText = 0x000D, abortIfHung = 0x0002;
            Must(SendMessageTimeout(field, getText, new IntPtr(value.Capacity), value, abortIfHung, 500, out _) != IntPtr.Zero,
                "无法独立读回自造编辑框 " + Target.Title);
            return value.ToString();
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
        Action<string> onSegment;
        internal volatile bool Disposed;
        public PilotVoice.InputMeter Meter { private get; set; }
        public bool StartContinuous(Action<string> segment, Func<bool> canStart, Action<Exception> completed)
        {
            if (!canStart()) return false;
            onSegment = segment;
            return true;
        }
        internal void Emit(string words)
        {
            Must(onSegment != null && !Disposed, "模拟收音未启动或已释放");
            onSegment(words);
        }
        public void Finish() { }
        public Task StopContinuousAsync() => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    sealed class Rig : IDisposable
    {
        internal readonly PanelUI Panel;
        internal readonly Loopback ModelServer;
        internal readonly Fixture A, B, C;
        internal readonly string StoreRoot;
        Target[] windows;
        internal bool Working => Panel.DirectCheckWorking;
        Grid Shade => Panel.Get<Grid>("Shade");
        internal bool InSheet => Shade.Visibility == Visibility.Visible;
        internal int SheetOpenings { get; private set; }
        internal string SheetTitle => Panel.Get<TextBlock>("SheetTitle").Text;
        internal string Answer => Panel.Get<TextBox>("AnswerText").Text;
        internal string State => Panel.Get<TextBlock>("State").Text;
        internal TextBox Editor => Panel.Get<TextBox>("Input");
        internal Target Target => Panel.Get<ComboBox>("Picker").SelectedItem as Target;

        internal Rig(string root, Fixture a, Fixture b, Fixture c, string alternateModel = null)
        {
            A = a;
            B = b;
            C = c;
            Candidates(a, b);
            ModelServer = new Loopback(alternateModel);
            try
            {
                // 未创建的测试设置目录使连接只从当前进程读取，无需保存或解密设置。
                SetModelEnvironment("URL", ModelServer.Url);
                StoreRoot = Path.Combine(root, Guid.NewGuid().ToString("N"));
                var store = new LocalStore(StoreRoot);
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
                Shade.IsVisibleChanged += (_, e) => { if (Equals(e.NewValue, true)) SheetOpenings++; };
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

        internal async Task<Exchange> Plan(Fixture expected, string words, int sheets = 0,
            bool contextual = false, string history = null)
        {
            var exchange = await ModelServer.Next();
            exchange.CheckPlan(words, expected.Mark, contextual, history);
            await Until(() => Panel.DirectCheckFrame?.View.token == exchange.WindowToken, "未显示发送给模型的窗口快照");
            var observed = Panel.DirectCheckFrame.View.target;
            Must(!InSheet && SheetOpenings == sheets && PanelUI.SameAppWindow(Target, expected.Target) &&
                PanelUI.SameAppWindow(observed, expected.Target) && PanelUI.SameAppWindow(Panel.DirectCheckTask?.Target, expected.Target),
                "窗口路由、快照、任务身份不一致，或出现了额外页面，应为 " + expected.Target.Title);
            observed.Check();
            return exchange;
        }

        internal async Task Read(Fixture expected, string words, int sheets = 0) =>
            await FinishRead(await Plan(expected, words, sheets), expected);

        internal async Task FinishRead(Exchange exchange, Fixture expected, string answer = null)
        {
            int sheets = SheetOpenings;
            var session = Panel.DirectCheckTask;
            string reply = answer ?? expected.Mark;
            exchange.Step("done", text: reply);
            await Until(() => !Working && Answer == reply, "未显示窗口回读结果，当前状态为 " + State);
            Must(!InSheet && SheetOpenings == sheets && !session.Active && Panel.DirectCheckTask == null,
                "任务完成后弹页或仍持有窗口任务范围");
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
        readonly string alternateModel;
        volatile bool closed;
        int count;
        internal readonly string Url;
        internal int Count => Volatile.Read(ref count);

        internal Loopback(string alternateModel)
        {
            this.alternateModel = alternateModel;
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
            Exchange exchange = null;
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = client.SendTimeout = 2000;
                    using var stream = client.GetStream();
                    using var input = new BufferedStream(stream, 4096);
                    exchange = new Exchange(ReadRequest(input, stream), alternateModel);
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
            catch (IOException) when (closed || exchange?.AllowDisconnect == true) { }
            catch (Exception error) { errors.Enqueue(error); }
            finally { exchange?.MarkServed(); }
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
        readonly TaskCompletionSource<bool> served = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Map plan;
        Map Window => (Map)plan["window"];
        IEnumerable<Map> Rows => ((IList)Window["items"]).Cast<Map>();
        internal string WindowToken => (string)Window["token"];
        internal Task Served => served.Task;
        internal volatile bool AllowDisconnect;

        internal Exchange(string json, string alternateModel)
        {
            body = Json.Codec().Deserialize<Map>(json);
            var messages = ((IList)body["messages"]).Cast<Map>().ToArray();
            Must((Equals(body["model"], Model) || alternateModel != null && Equals(body["model"], alternateModel)) &&
                Equals(body["stream"], false) && messages.Length == 2 &&
                messages.All(message => message.Count == 2) &&
                Equals(messages[0]["role"], "system") && Equals(messages[1]["role"], "user"),
                "回环模型标识或消息结构不正确");
            policy = (string)messages[0]["content"];
            content = messages[1]["content"];
        }

        internal void MarkServed() => served.TrySetResult(true);

        internal void CheckModel(string expected) => Must(Equals(body["model"], expected), "请求未使用预期模型 " + expected);

        internal string Original => content is string s ? (string)Json.Codec().Deserialize<Map>(s)["request"] :
            (string)Json.Codec().Deserialize<Map>((string)((IList)content).Cast<Map>().Single()["text"])["task"];
        internal void CheckRoute(string words, string prior = null, bool speech = false, bool operating = false,
            string assistantQuestion = null)
        {
            Must(content is string && body.Count == 3, "文字路由提交了额外字段或多媒体");
            var payload = Json.Codec().Deserialize<Map>((string)content);
            var expected = new[] { prior, assistantQuestion }.Where(value => value != null);
            Must(payload.Count == 3 && Equals(payload[speech ? "speech" : "request"], words) && Equals(payload["operating"], operating) &&
                ((IList)payload["prior_requests"]).Cast<string>().SequenceEqual(expected), "文字路由的原话或历史不匹配");
            // Local app metadata must also stay out of the system message.
            Must(!Titles.Concat(Marks).Any(policy.Contains) &&
                !policy.Contains(EditorApp) && !policy.Contains(ReaderApp),
                "文字路由泄漏了应用列表、窗口标题或控件文字");
        }

        internal void CheckPlan(string words, string mark, bool contextual, string history)
        {
            var part = ((IList)content).Cast<Map>().Single();
            Must(Equals(part["type"], "text"), "控件规划提交了非文本内容");
            plan = Json.Codec().Deserialize<Map>((string)part["text"]);
            var request = (string)plan["task"];
            var previous = ((IList)plan["history"]).Cast<string>().ToArray();
            Must((contextual ? request.EndsWith("\n" + words, StringComparison.Ordinal) : request == words) &&
                previous.Length == (history == null ? 0 : 1) && (history == null || previous[0].Contains(history)),
                "窗口任务的原话或历史不正确");
            Must(Window["picture"] == null && Equals(Window["ocr"], "") && Equals(Window["background_only"], true) &&
                Equals(Window["truncated"], false) && Guid.TryParseExact(WindowToken, "N", out _), "未收到该任务的后台控件快照");
            CheckLabel(mark);
            Must(!Rows.Any(row => Marks.Any(other => other != mark && Equals(row["name"], other))), "快照混入其他练习窗口的校验文字");
        }

        internal string DestinationLabel() => Rows.Where(row => Equals(row["op"], ""))
            .Select(row => row["name"] as string).Single(s => s != null && s.StartsWith(DestinationReceipt, StringComparison.Ordinal));

        internal void CheckLabel(string name)
        {
            Must(Rows.Any(row => Equals(row["name"], name) && Equals(row["op"], "")),
                "未读到窗口校验文字「" + name + "」。实际 " + string.Join("、", Rows.Select(row => row["name"])));
        }

        internal void Step(string op, string name = null, string text = "", bool allowDisconnect = false)
        {
            int id = name == null ? 0 : (int)Rows.Single(row => Equals(row["name"], name) &&
                Equals(row["op"], op) && Equals(row["background"], true))["id"];
            AllowDisconnect = allowDisconnect;
            Reply(new { op, id, text, token = WindowToken });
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
    internal int WorkCountForTest => RunningCount;
    internal int RowsForTest => windowTasks.Count;
    internal string JobResultForTest(int row) => windowTasks[row].Result;
    internal string JobStateForTest(int row) => windowTasks[row].State;
    internal void StopRowForTest(int row) => taskRows[windowTasks[row]].End.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    internal bool DirectCheckWorking => working;
    internal Frame DirectCheckFrame => displayed;
    internal Session DirectCheckTask => task;
    internal bool DirectCheckRoomOpen => room != null;
    internal bool DirectCheckRoomListening => room?.Listening == true;
    internal int? DirectCheckRoomLimit => room?.Limit;
    internal void DirectCheckModel(string model) => prefs.Model = model;
    internal void DirectCheckBudget(int budget) => prefs.ListeningBudget = budget;
    internal void DirectCheckPreferences()
    {
        prefs.HideBubbles = true;
        prefs.ReduceMotion = true;
    }
}
