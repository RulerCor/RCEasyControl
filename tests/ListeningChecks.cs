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
using System.Windows.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

internal static class ListeningChecks
{
    const string Model = "listening-fixture";
    const int WaitMs = 3600;
    const int NoFrames = 0;
    static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(64);
    static int typingFallbacks;

    [STAThread]
    static int Main(string[] args)
    {
        var desktop = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop,
                desktop.Capacity * sizeof(char), out _) ||
            !desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("ListeningChecks 必须由 PrivateRun 在隔离桌面启动。");
            return 2;
        }

        foreach (string suffix in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + suffix, null, EnvironmentVariableTarget.Process);

        if (args.Length == 1 && args[0] == "--practice")
        {
            Demo.Fixture();
            return 0;
        }
        if (args.Length != 0)
            return 2;

        Console.OutputEncoding = Encoding.UTF8;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        using var timeout = new Timer(_ =>
        {
            Console.Error.WriteLine("ListeningChecks 超过总时限。PrivateRun 会回收隔离练习子进程。");
            Environment.Exit(3);
        }, null, ProcessLimit, Timeout.InfiniteTimeSpan);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Console.Error.WriteLine(e.Exception);
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            var checks = new (string Name, Func<Rig, Task> Run)[]
            {
                ("点击说话直接进入、浮窗及主窗最小化", OpenAndMinimize),
                ("收音不可用时就地恢复或继续打字", NoMicrophone),
                ("被拒草稿保留、长文字完整提交", ResidentDraft),
                ("连续听写、合句、忽略、澄清与回复", SpeechTurns),
                ("待判断语句被新片段取代", SupersededJudgement),
                ("静音、恢复与两种迟到回调", MuteAndLateCallbacks),
                ("快速重新开启时等待旧识别器释放", RestartWaitsForRelease),
                ("解绑、目标最小化、模型切换与关窗释放", ScopeAndClose),
                ("自动定位、同窗续说、找不到目标、静音打字和跨应用隔离", AutomaticRoom),
                ("多个匹配窗口先澄清，再只读取选中的窗口", AmbiguousWindow),
                ("真实回环判断、明确覆盖写、任务隔离与结果回读", LoopbackActions),
                ("改口判断中暂缓旧动作，忽略旁白后继续", PendingInterruption),
                ("模型指引后用文字点它，位置只能沿用一次", GuideThenClick),
                ("持续对话请求计数、上限与释放", SessionBudget),
                ("语音收回、迟到动作作废、重新请求只投递一次", WithdrawThenRetry),
                ("文字改口和语音接续取消上一轮", Revisions),
                ("浮窗停止判断与在途任务而不退出，迟到动作失效", StopKeepsRoom),
                ("本地停止词优先于挂起的判断和任务", EmergencyFirst)
            };
            int passed = 0;
            foreach (var check in checks)
            {
                var time = Stopwatch.StartNew();
                try
                {
                    using (var rig = new Rig())
                        await check.Run(rig);
                    passed++;
                    Console.WriteLine("通过 {0} ({1} ms)", check.Name, time.ElapsedMilliseconds);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("失败 " + check.Name + Environment.NewLine + error);
                }
            }
            using var self = Process.GetCurrentProcess();
            bool loadedCapture = self.Modules.Cast<ProcessModule>().Any(module =>
                module.ModuleName.Equals("RCEasyControl.Capture.dll", StringComparison.OrdinalIgnoreCase) ||
                module.ModuleName.Equals("RCEasyControl.Graphics.dll", StringComparison.OrdinalIgnoreCase));
            if (loadedCapture)
                Console.Error.WriteLine("控件回归意外加载了原生采集 DLL。");
            Console.WriteLine("ListeningChecks {0}/{1}，隔离桌面浮窗打字回退 {2} 次，原生采集加载 {3}",
                passed, checks.Length, typingFallbacks, loadedCapture);
            app.Shutdown(passed == checks.Length && !loadedCapture ? 0 : 1);
        }));
        return app.Run();
    }

    static async Task OpenAndMinimize(Rig rig)
    {
        Must(rig.Panel.ConsumerMode, "必须使用 ConsumerMode");
        rig.Picker.SelectedItem = null;
        var input = await rig.Start();
        Must(rig.Picker.SelectedItem == null && !rig.Picker.IsDropDownOpen &&
            rig.Reviews == 0 && rig.OpenCount == 1 && rig.Panel.TestRoomBudget == 0 && rig.Server.Count == 0,
            "点击说话应直接开始不限次数的对话；没有语音时不选择窗口、不弹页、不发请求");
        var bar = rig.Bar;
        Must(bar != null && bar.IsVisible && bar.Topmost && !bar.ShowActivated && !bar.ShowInTaskbar,
            "浮窗应常驻置顶且不抢激活或出现在任务栏");
        foreach (string id in new[] { "ResidentStatus", "ResidentMute", "ResidentEnd" })
            Must(Find<FrameworkElement>(bar, id).IsVisible, "浮窗缺少可见入口 " + id);

        var details = Find<Button>(bar,"ResidentDetails");
        if (details.IsVisible)
        {
            Click(details);
            Must(Find<FrameworkElement>(bar,"ResidentTarget").IsVisible, "详情应显示当前应用");
            Click(details);
        }
        else Must(Find<TextBlock>(bar,"ResidentTarget").Text == "仅显示基本状态", "保护失效时不能泄露应用标题");
        Click(rig.Get<Button>("Min"));
        await Drain();
        Must(rig.Panel.W.WindowState == WindowState.Minimized && bar.IsVisible && rig.Panel.TestRoomListening &&
            input.Disposals == 0 && rig.OpenCount == 1, "最小化主面板打断了常驻收音");
        Click(Find<Button>(bar, "ResidentEnd"));
        await rig.Ended(input);
        Must(rig.Server.Count == 0, "浮窗生命周期触发了模型请求");

        rig.Panel.W.WindowState = WindowState.Normal;
        rig.Select(rig.Target);
        input = await rig.Start();
        input.Emit("结束对话。");
        await rig.Ended(input);
        Must(rig.OpenCount == 2 && rig.Get<Button>("HandsFree").IsEnabled && rig.Server.Count == 0,
            "语音结束后没有恢复说话入口，或把本地结束词发给模型");
    }

    static async Task SpeechTurns(Rig rig)
    {
        var requests = new List<(string Words, string[] Prior)>();
        rig.Panel.ListenDecision = (_, words, prior, busy, token) =>
        {
            Must(!busy && !token.IsCancellationRequested, "普通对话被当成控制任务");
            requests.Add((words, prior));
            return Task.FromResult(words == "如果我想" ? new ListeningIntent("wait") :
                words == "如果我想 明天出门" ? new ListeningIntent("ignore") :
                words == "能帮我看一下吗" ? new ListeningIntent("ask", "想看哪项？") :
                new ListeningIntent("answer", "可以先看查询结果。"));
        };
        var input = await rig.Start();
        input.Emit("如果我想");
        await Until(() => rig.RoomState == "还在听", "模型要求继续说");
        Must(!rig.Working && rig.Answer == "", "半句开始了任务或生成了回复");

        input.Emit("明天出门");
        await Until(() => requests.Count == 2 && rig.RoomState == "正在听", "合句后忽略");
        Must(requests[1].Words == "如果我想 明天出门" && requests[1].Prior.Length == 0 &&
            rig.Answer == "" && !rig.Working, "漏掉 wait 片段或忽略后启动了任务");

        input.Emit("能帮我看一下吗");
        await Until(() => rig.Answer == "想看哪项？", "询问澄清");
        input.Emit("只想知道怎么开始");
        await Until(() => rig.Answer == "可以先看查询结果。", "显示终端回复");
        Must(requests.Count == 4 && requests[2].Words == "能帮我看一下吗" &&
            requests[3].Prior.SequenceEqual(new[] { "能帮我看一下吗" }) &&
            rig.Panel.TestRoomListening && rig.OpenCount == 1 && !rig.Working && rig.Server.Count == 0,
            "终端回复关掉收音、发起窗口任务，或把环境话语纳入上下文");
    }

    static async Task SupersededJudgement(Rig rig)
    {
        var retired = Signal<ListeningIntent>();
        CancellationToken retiredToken = default;
        var launched = new List<string>();
        rig.Panel.ListenDecision = (_, words, __, ___, token) =>
        {
            launched.Add(words);
            if (launched.Count != 1)
                return Task.FromResult(new ListeningIntent("answer", "以新片段里的要求为准。"));
            retiredToken = token;
            return retired.Task;
        };

        var input = await rig.Start();
        input.Emit("我想看");
        await Until(() => retiredToken.CanBeCanceled, "等第一段进入在途判断");
        input.Emit("更正，先看地点栏");
        await Until(() => rig.Answer == "以新片段里的要求为准。", "后续片段已经生成回答");
        Must(retiredToken.IsCancellationRequested &&
            launched.SequenceEqual(new[] { "我想看", "我想看 更正，先看地点栏" }), "新片段没有取代并接续原判断");
        retired.SetResult(new ListeningIntent("act"));
        await Task.Delay(100);
        await Drain();
        Must(rig.Answer == "以新片段里的要求为准。" && !rig.Working && rig.Server.Count == 0,
            "已被取代的判断恢复了旧动作");
    }

    static async Task MuteAndLateCallbacks(Rig rig)
    {
        var oldJudgement = Signal<ListeningIntent>();
        var requests = new List<string>();
        CancellationToken first = default;
        rig.Panel.ListenDecision = (_, words, __, ___, token) =>
        {
            requests.Add(words);
            if (requests.Count == 1)
            {
                first = token;
                return oldJudgement.Task;
            }
            return Task.FromResult(new ListeningIntent("answer", "恢复后的新回复。"));
        };
        var input = await rig.Start();
        input.HoldRelease();
        try
        {
            input.Emit("等待迟到判断");
            await Until(() => requests.Count == 1, "首次意图正在判断");
            var mute = Find<Button>(rig.Bar, "ResidentMute");
            input.Emit("已排队但尚未处理");
            Click(mute);
            await Until(() => first.IsCancellationRequested && input.Stops == 1, "静音取消判断并停收音");
            Must(MatchText(mute, "恢复收音") && !rig.Panel.TestRoomListening, "静音按钮或收音状态未更新");

            input.Emit("静音后迟到的语音");
            oldJudgement.SetResult(new ListeningIntent("act"));
            Click(mute);
            await Task.Delay(220);
            Must(rig.OpenCount == 1 && requests.Count == 1 && !rig.Working && rig.Server.Count == 0,
                "恢复早于旧识别器释放、迟到语音被接收，或迟到判断启动了任务");
            input.Release();
            var newer = await rig.WaitForInput(2);
            input.Emit("换代后又迟到");
            input.Complete(new InvalidOperationException("旧识别器故障"));
            newer.Emit("恢复后一句");
            await Until(() => rig.Answer == "恢复后的新回复。", "恢复后的新回复");
            Must(requests.SequenceEqual(new[] { "等待迟到判断", "恢复后一句" }) &&
                rig.Panel.TestRoomListening && input.Disposals == 1 && !rig.Overlap,
                "旧识别器回调污染了新会话或释放次数异常");
        }
        finally { input.Release(); }
    }

    static async Task RestartWaitsForRelease(Rig rig)
    {
        var input = await rig.Start();
        input.HoldRelease();
        bool duplicated;
        try
        {
            Click(Find<Button>(rig.Bar, "ResidentEnd"));
            await Until(() => input.Stops == 1 && rig.Bar == null, "首个会话正在释放");
            rig.ClickTalk();
            await Task.Delay(250);
            duplicated = rig.Overlap || rig.OpenCount != 1;
        }
        finally { input.Release(); }

        if (!rig.Panel.TestRoomOpen)
            rig.ClickTalk();
        await rig.WaitForInput(2);
        Must(input.Disposals == 1 && !duplicated && !rig.Overlap,
            "停止后立即重开，新识别器在旧识别器完成停止和释放之前就打开了");
    }

    static async Task ScopeAndClose(Rig rig)
    {
        await rig.SelectPractice();
        const string query = "点击 查询";
        rig.Panel.ListenDecision = (_, __, ___, ____, _____) => Task.FromResult(new ListeningIntent("act"));
        var input = await rig.Start();
        input.Emit(query);
        var pending = await rig.Server.Next();
        pending.CheckWindow(query, 0, "等待查询");
        var original = rig.Panel.TestRoomTask;
        rig.Picker.SelectedItem = null;
        await rig.Ended(input);
        Must(rig.MainState.Contains("应用") && rig.MainState.Contains("变更"), "解绑后缺少对话停止原因");
        await pending.LateStep("press", "查询");
        Must(!original.Active && !rig.Working && rig.Server.Count == 1, "解绑后仍保留旧任务或继续规划");
        MustNotDispatched(original, "解绑后在途动作仍投递到了旧窗口");
        rig.Select(rig.Target);

        input = await rig.Start();
        rig.TargetWindow.WindowState = WindowState.Minimized;
        await rig.Ended(input);
        rig.TargetWindow.WindowState = WindowState.Normal;
        await Drain();
        rig.Target.Check();

        var late = Signal<ListeningIntent>();
        CancellationToken old = default;
        rig.Panel.ListenDecision = (_, __, ___, ____, token) =>
        {
            old = token;
            return late.Task;
        };
        input = await rig.Start();
        input.Emit("模型变化前的判断");
        await Until(() => old.CanBeCanceled, "模型变化前开始判断");
        rig.Panel.TestChangeModel("另一个合成模型");
        await rig.Ended(input);
        Must(old.IsCancellationRequested && rig.MainState.Contains("模型"), "切换模型后没有取消旧判断或提示原因");
        late.SetResult(new ListeningIntent("act"));
        rig.Panel.TestChangeModel(Model);

        input = await rig.Start();
        var window = rig.Bar;
        int closed = 0;
        window.Closed += (_, __) => closed++;
        Click(rig.Get<Button>("CloseButton"));
        await rig.Ended(input);
        Must(closed == 1 && !window.IsVisible && rig.Panel.TestRoomResourcesReleased &&
            !rig.Working && rig.Server.Count == 1, "关闭主面板后还有未释放的资源或发出了迟到请求");
    }

    static async Task NoMicrophone(Rig rig)
    {
        rig.Picker.SelectedItem = null;
        rig.Panel.OpenRoomInput = _ => throw new InvalidOperationException("模拟无可用识别器");
        rig.ClickTalk();
        await Until(() => rig.InSheet && rig.Get<TextBlock>("SheetTitle").Text == "暂时无法收音", "缺少输入设备的就地恢复");
        Must(rig.Server.Count == 0 && rig.Panel.TestRoomOpen && !rig.Panel.TestRoomListening, "麦克风启动失败应静音且不提交数据");
        Must(Find<Button>(rig.Get<StackPanel>("SheetBody"), "RepairInput").IsVisible, "没有检查语音入口");
        Click(rig.Get<Button>("Accept"));
        rig.SubmitResidentText("能继续打字吗");
        var query = await rig.Server.Next();
        query.Answer("可以。");
        await Until(() => rig.Answer == "可以。" && !rig.Working, "收音失败后仍可文字对话");
        Click(Find<Button>(rig.Bar,"ResidentEnd"));
        await Until(() => rig.Panel.TestRoomResourcesReleased, "收音失败后的会话未释放");
    }
    static async Task ResidentDraft(Rig rig)
    {
        rig.Picker.SelectedItem = null;
        var input = await rig.Start();
        var toggle = Find<Button>(rig.Bar, "ResidentInput");
        if (!MatchText(toggle, "主面板"))
        {
            Click(toggle);
            var editor = Find<TextBox>(rig.Bar, "ResidentEditor");
            editor.Text = "不合规\u200b文本";
            Click(Find<Button>(rig.Bar, "ResidentSubmit"));
            Must(editor.IsVisible && editor.Text.Length != 0 && rig.Server.Count == 0, "未被接受的浮窗草稿丢失或已提交");
            editor.Clear();
            Click(toggle);
        }
        string words = new string('字', 1700);
        rig.SubmitResidentText(words);
        var text = await rig.Server.Next();
        Must(Equals(text.Data["request"],words), "浮窗文本被截成语音片段");
        text.Answer("已收到整段。");
        await Until(() => rig.Answer == "已收到整段。", "长段文字的回环回复");
        input.Emit("请结束对话");
        await rig.Ended(input);
    }

    static async Task AutomaticRoom(Rig rig)
    {
        await rig.SelectPractice();
        var sample = (Target)rig.Picker.SelectedItem;
        rig.Candidates.Add(new Target { H=sample.H, Pid=sample.Pid, Start=sample.Start, Exe="行程查询", Title="行程查询" });
        rig.Candidates.Add(new Target { H=rig.Target.H, Pid=rig.Target.Pid, Start=rig.Target.Start, Exe="练习助手", Title="练习助手" });
        rig.Candidates.Add(new Target { H=sample.H, Pid=sample.Pid, Start=sample.Start + 1, Exe="失效练习窗", Title="失效练习窗" });
        rig.Picker.SelectedItem = null;
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        var input = await rig.Start();
        Must(rig.Picker.SelectedItem == null && !rig.Picker.IsDropDownOpen && !rig.InSheet && rig.Server.Count == 0,
            "自动对话必须允许不指定窗口开始");
        const string words = "在行程查询里查看目的地";
        input.Emit(words);
        var speech = await rig.Server.Next();
        Must(Equals(speech.Data["speech"], words) && !speech.Data.ContainsKey("window") &&
            !Json.Dump(speech.Data).Contains("练习助手"), "判断意图前不应泄露窗口");
        speech.Intent("act", "行程查询");
        var request = await rig.Server.Next();
        request.CheckWindow(words, 0, "等待查询");
        await rig.CheckTarget(sample, request);
        request.Step("done",text:"这里还没有查询。");
        await Until(() => !rig.Working && rig.Answer == "这里还没有查询。", "首次自动定位后回复");
        const string again = "再看看行程查询的状态";
        input.Emit(again);
        (await rig.Server.Next()).Intent("act","行程查询");
        request = await rig.Server.Next();
        request.CheckWindow(again, 0, "等待查询");
        await rig.CheckTarget(sample, request);
        request.Step("done",text:"还是等待查询。");
        await Until(() => !rig.Working && rig.Answer == "还是等待查询。", "同范围续说");
        Must(rig.Reviews == 0 && rig.OpenCount == 1 && rig.Server.Count == 4, "明确目标的对话弹页、重复请求或重开收音");
        foreach (string unavailable in new[] { "不存在的应用", "失效练习窗" })
        {
            int expectedRequests = rig.Server.Count + 1;
            input.Emit("请看一下" + unavailable);
            (await rig.Server.Next()).Intent("act", unavailable);
            await Until(() => rig.RoomState == "需要确认应用" && rig.Panel.TestRoomDetail.Contains(unavailable),
                "点名的窗口不存在或身份已失效时应提示对应的名称");
            Must(!rig.Working && !rig.InSheet && rig.Server.Count == expectedRequests && rig.Panel.TestRoomListening,
                "不存在或身份失效的窗口触发了读取或回退到原窗口");
        }
        Click(Find<Button>(rig.Bar, "ResidentMute"));
        await Until(() => input.Disposals == 1, "静音后释放");
        const string typed = "帮我看看练习助手";
        rig.SubmitResidentText(typed);
        var text = await rig.Server.Next();
        Must(Equals(text.Data["request"],typed) && !text.Data.ContainsKey("window") &&
            !Json.Dump(text.Data).Contains("等待查询"), "静音打字判断意图时泄露了旧窗口快照");
        text.Intent("act","练习助手");
        request = await rig.Server.Next();
        request.CheckWindow(typed, 0, "本地练习窗口");
        Must(!Json.Dump(request.Data).Contains("等待查询"), "新窗口请求夹带旧窗口快照");
        await rig.CheckTarget(rig.Target, request);
        request.Step("done", text: "已读取练习助手。");
        await Until(() => !rig.Working && rig.Answer == "已读取练习助手。", "静音时直接切换到点名的窗口");
        Must(rig.Reviews == 0 && rig.Server.Count == 8 && rig.OpenCount == 1 &&
            rig.Panel.TestRoomOpen && !rig.Panel.TestRoomListening, "切换窗口弹页、重复请求或重启收音");
        Click(Find<Button>(rig.Bar,"ResidentEnd"));
        await rig.Ended(input);
    }

    static async Task AmbiguousWindow(Rig rig)
    {
        var first = await rig.SpawnPractice();
        var second = await rig.SpawnPractice();
        const string app = "路线练习";
        rig.Candidates.Add(rig.Target);
        foreach (var candidate in new[] { first, second })
            rig.Candidates.Add(new Target { H = candidate.H, Pid = candidate.Pid, Start = candidate.Start,
                Exe = app, Title = app });
        rig.Picker.SelectedItem = null;
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        var input = await rig.Start();
        const string words = "查看路线练习里的查询状态";
        input.Emit(words);
        (await rig.Server.Next()).Intent("act", app);
        await Until(() => rig.InSheet, "两个候选窗口需要澄清");
        Must(rig.RoomState == "需要确认应用" && rig.Picker.SelectedItem == null &&
            rig.Panel.TestRoomFrame == null && rig.Server.Count == 1, "澄清前已猜测、读取或提交窗口");
        input.Emit("第二个");
        var request = await rig.Server.Next();
        request.CheckWindow(words, 0, "等待查询");
        await rig.CheckTarget(second, request);
        request.Step("done", text: "第二个窗口等待查询。");
        await Until(() => !rig.Working && rig.Answer == "第二个窗口等待查询。", "读取澄清选中的窗口");
        Must(!rig.InSheet && rig.Reviews == 1 && rig.Server.Count == 2 && rig.Panel.TestRoomListening,
            "澄清后再次弹页、重复提交或停止收音");
    }

    static async Task LoopbackActions(Rig rig)
    {
        await rig.SelectPractice();
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        const string words = "在「目的地」输入 上海，点击 查询";
        var input = await rig.Start();
        input.Emit(words);

        var speech = await rig.Server.Next();
        var utterance = speech.Data;
        Must(Equals(utterance["speech"], words) && Equals(utterance["operating"], false) &&
            ((IList)utterance["prior_requests"]).Count == 0 && !utterance.ContainsKey("window"),
            "意图 HTTP 请求应只携带本句和有限上下文");
        speech.Intent("act");

        var set = await rig.Server.Next();
        set.CheckWindow(words, history: 0, visibleResult: "等待查询");
        set.Step("set", "目的地", "上海");
        var press = await rig.Server.Next();
        press.CheckWindow(words, history: 1, visibleResult: "等待查询");
        press.Step("press", "查询");
        var complete = await rig.Server.Next();
        complete.CheckWindow(words, history: 2, visibleResult: "已查询 上海");
        complete.Step("done", text: "练习已查询上海。");

        await Until(() => !rig.Working && rig.Answer == "练习已查询上海。", "真实任务回复");
        Must(rig.Reviews == 0 && rig.OpenCount == 1 && rig.Panel.TestRoomListening &&
            rig.Server.Count == 4, "明确操作弹页、重复执行或任务完成后停止收音");
        var frame = rig.Panel.TestRoomFrame;
        Must(frame != null && frame.View.image == null && frame.View.frameRoute == NoFrames &&
            frame.View.items.Any(item => item.name == "已查询 上海"), "界面没有发布无画面的真实回读结果");

        const string overwrite = "把目的地改为北京，再点击查询";
        input.Emit(overwrite);
        var nextSpeech = await rig.Server.Next();
        Must(Equals(nextSpeech.Data["speech"], overwrite) &&
            ((IList)nextSpeech.Data["prior_requests"]).Cast<string>().SequenceEqual(new[] { words }),
            "完成一轮任务后缺少下轮判断需要的本次对话上下文");
        nextSpeech.Intent("act");
        var nextTask = await rig.Server.Next();
        nextTask.CheckWindow(overwrite, 0, "已查询 上海");
        nextTask.Step("set", "目的地", "北京");
        var query = await rig.Server.Next();
        query.CheckWindow(overwrite, 1, "已查询 上海");
        query.Step("press", "查询");
        var overwritten = await rig.Server.Next();
        overwritten.CheckWindow(overwrite, 2, "已查询 北京");
        overwritten.Step("done", text: "已改为北京并核对查询结果。");
        await Until(() => !rig.Working && rig.Answer == "已改为北京并核对查询结果。", "明确覆盖写直接执行并回读");

        const string readOnly = "只查看目的地，不要修改";
        input.Emit(readOnly);
        (await rig.Server.Next()).Intent("act");
        var outOfScope = await rig.Server.Next();
        outOfScope.CheckWindow(readOnly, 0, "已查询 北京");
        var readScope = rig.Panel.TestRoomTask;
        outOfScope.Step("set", "目的地", "杭州");
        await Until(() => !rig.Working || rig.InSheet || rig.Server.Count > 10, "等待处理只读任务中的越权覆盖写");
        MustNotDispatched(readScope, "当前只读请求投递了模型提出的覆盖写");
        Must(!readScope.Active && rig.Reviews == 0 &&
            !rig.InSheet && rig.Server.Count == 10 && rig.Panel.TestRoomListening,
            "只读任务沿用了上一任务的写入范围、弹页或继续规划");
    }

    static async Task StopKeepsRoom(Rig rig)
    {
        await rig.SelectPractice();
        CancellationToken original = default;
        var late = Signal<ListeningIntent>();
        rig.Panel.ListenDecision = (_, __, ___, ____, token) =>
        {
            original = token;
            return late.Task;
        };
        var input = await rig.Start();
        input.Emit("点击 查询");
        await Until(() => original.CanBeCanceled, "等待模型判断");
        var stop = Find<Button>(rig.Bar, "ResidentStop");
        Must(stop.IsVisible && Find<Button>(rig.Bar, "ResidentEnd").IsVisible, "任务和会话需要两个独立的停止入口");
        Click(stop);
        await Until(() => original.IsCancellationRequested, "停止挂起的判断");
        late.SetResult(new ListeningIntent("act"));
        await Drain();
        Must(!rig.Working && rig.Server.Count == 0 && rig.Panel.TestRoomListening && input.Stops == 0,
            "迟到的判断开始了任务或停止了收音");
        rig.Panel.ListenDecision = (_, __, ___, ____, token) => Task.FromResult(new ListeningIntent("act"));
        input.Emit("点击 查询");
        var next = await rig.Server.Next();
        next.CheckWindow("点击 查询", 0, "等待查询");
        var pending = rig.Panel.TestRoomTask;
        Must(rig.Working && !rig.InSheet && stop.IsVisible, "等待模型动作时应可从浮窗停止");
        Click(stop);
        await Until(() => !rig.Working && !pending.Active, "停止在途任务");
        await next.LateStep("press", "查询");
        MustNotDispatched(pending, "浮窗停止后投递了迟到动作");
        Must(rig.Reviews == 0 && rig.Server.Count == 1 &&
            rig.Panel.TestRoomListening && input.Stops == 0 && rig.OpenCount == 1,
            "停止后弹页、重复规划或重启收音");
        Click(Find<Button>(rig.Bar, "ResidentEnd"));
        await rig.Ended(input);
    }

    static async Task WithdrawThenRetry(Rig rig)
    {
        await rig.SelectPractice();
        int judged = 0;
        rig.Panel.ListenDecision = (_, __, ___, ____, _____) =>
        {
            judged++;
            return Task.FromResult(new ListeningIntent("act"));
        };
        const string words = "点击 查询";
        var input = await rig.Start();
        input.Emit(words);
        var request = await rig.Server.Next();
        request.CheckWindow(words, 0, "等待查询");
        var withdrawn = rig.Panel.TestRoomTask;
        input.Emit("请取消操作！");
        await Until(() => !rig.Working && !withdrawn.Active, "模型尚未返回动作时收回任务");
        Must(judged == 1 && rig.Panel.TestRoomListening && rig.Server.Count == 1,
            "收回应立即取消任务并继续听，无需模型判断");
        await request.LateStep("press", "查询");

        input.Emit(words);
        var retry = await rig.Server.Next();
        retry.CheckWindow(words, 0, "等待查询");
        var active = rig.Panel.TestRoomTask;
        Must(active != withdrawn, "重新请求复用了已收回的任务");
        MustNotDispatched(active, "模型返回动作前重试已经投递");
        retry.Step("press", "查询");
        var done = await rig.Server.Next();
        done.CheckWindow(words, 1, "请填写目的地");
        done.Step("done", text: "查询已送达，请填写目的地。");
        await Until(() => !rig.Working && rig.Answer == "查询已送达，请填写目的地。", "重新请求并回读真实结果");
        MustNotDispatched(withdrawn, "被收回的点击重新投递");
        Must(active.CompletedActions == 1 && active.StopWarning == null && rig.Reviews == 0 &&
            judged == 2 && rig.Server.Count == 3 && rig.Panel.TestRoomListening && rig.OpenCount == 1,
            "重试应只投递一次，收回的动作不应恢复");
    }

    static async Task Revisions(Rig rig)
    {
        await rig.SelectPractice();
        const string first = "读取最早的练习状态", typed = "读一下练习窗口现在的状态";
        const string later = "查看筛选选项", follow = "改口，查看目的地栏";
        rig.Panel.ListenDecision = (_, words, prior, working, token) =>
        {
            if (words == follow)
                Must(working && prior.LastOrDefault() == later, "语音改口缺少正在处理的上一条");
            return Task.FromResult(new ListeningIntent(words == follow ? "follow" : "act"));
        };
        var input = await rig.Start();
        input.Emit(first);
        var pending = await rig.Server.Next();
        pending.CheckWindow(first, 0, "等待查询");
        var retired = rig.Panel.TestRoomTask;

        rig.SubmitResidentText(typed);
        var changed = await rig.Server.Next();
        changed.CheckWindow(typed, 0, "等待查询");
        Must(!retired.Active && retired.CompletedActions == 0, "文字改口未取消前一个在途任务");
        changed.Step("done", text: "采用文字里的新任务。");
        await Until(() => !rig.Working && rig.Answer == "采用文字里的新任务。", "文字改口的终端回复");
        await pending.LateDone("上一条已取消的回复。");
        Must(rig.Answer == "采用文字里的新任务。" && rig.Panel.TestRoomListening, "旧请求覆盖了文字改口");

        input.Emit(later);
        pending = await rig.Server.Next();
        pending.CheckWindow(later, 0, "等待查询");
        retired = rig.Panel.TestRoomTask;

        input.Emit(follow);
        changed = await rig.Server.Next();
        changed.CheckWindow(follow, 1, "等待查询", allowContext: true);
        Must(!retired.Active && retired.CompletedActions == 0, "语音改口未取消前一个在途任务");
        Must(((IList)changed.Data["history"]).Cast<string>().Single().Contains(later), "语音改口没有附带上一条要求");
        changed.Step("done", text: "采用语音里的新任务。");
        await Until(() => !rig.Working && rig.Answer == "采用语音里的新任务。", "语音改口的终端回复");
        await pending.LateDone("已经过期的语音回复。");
        Must(rig.Answer == "采用语音里的新任务。" && rig.Panel.TestRoomListening &&
            rig.Server.Count == 4 && rig.Reviews == 0, "改口后出现额外请求、弹页或回写了旧回复");
    }

    static async Task GuideThenClick(Rig rig)
    {
        await rig.SelectPractice();
        rig.Panel.ListenDecision = (model, text, before, working, token) =>
            Task.FromResult(new ListeningIntent(text == "查询在哪里" ? "guide" : "act"));
        var input = await rig.Start();
        input.Emit("查询在哪里");
        var suggestion = await rig.Server.Next();
        suggestion.CheckWindow("查询在哪里",0,"等待查询");
        suggestion.Step("guide","查询","这是查询按钮。");
        await Until(() => !rig.Working && rig.Answer == "这是查询按钮。", "等候指引完成");
        rig.SubmitResidentText("点它");
        var click = await rig.Server.Next();
        click.CheckWindow("点它",0,"等待查询");
        var task = rig.Panel.TestRoomTask;
        click.Step("press","查询");
        await Until(() => !rig.Working && rig.Answer.Contains("发出点击"), "点击未回读");
        Must(rig.Panel.TestRoomFrame.View.items.Any(t => t.name == "请填写目的地") && task.CompletedActions == 1 &&
            rig.Server.Count == 2 && rig.Reviews == 0, "对已指明控件的点击弹页、重复投递或缺少真实回读");
        input.Emit("点它");
        await Until(() => !rig.Working && rig.Answer.Contains("先让我指出"), "已消费的位置不可复用");
        Must(rig.Server.Count == 2 && rig.Reviews == 0 && task.CompletedActions == 1, "重复指代导致额外执行");
    }

    static async Task SessionBudget(Rig rig)
    {
        Click(rig.Get<Button>("Settings"));
        await Drain();
        Click(Find<Button>(rig.Get<StackPanel>("SheetBody"), "VoiceOptions"));
        var advanced = Find<Expander>(rig.Get<StackPanel>("SheetBody"), "PreferenceVoiceDetails");
        var budget = Find<ComboBox>(advanced, "ListeningBudget");
        Must(!advanced.IsExpanded && budget.SelectedIndex == 0 && budget.Items.Cast<string>().SequenceEqual(
            new[] { "不限次数", "20 次", "50 次", "100 次", "200 次" }),
            "语音高级设置应提供默认不限及 20/50/100/200 次的模型请求上限");
        advanced.IsExpanded = true;
        budget.SelectedIndex = 1;
        Click(rig.Get<Button>("Accept"));
        var saved = rig.Store.Load(out bool failed);
        Must(!failed && saved.ListeningBudget == 20 && !rig.InSheet, "请求上限未保存在当前语音设置中");
        int settingsSheets = rig.Reviews;

        await rig.SelectPractice();
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        var input = await rig.Start();
        Must(rig.Panel.TestRoomBudget == 20, "新对话没有采用已保存的请求上限");
        rig.Panel.TestCountBeforeLimit(2);
        input.Emit("看看这个窗口");
        var speech = await rig.Server.Next();
        Must(Equals(speech.Data["speech"], "看看这个窗口") && rig.Panel.TestRoomRequests == 19,
            "语音判断应计为第 19 次模型请求");
        speech.Intent("act");
        var next = await rig.Server.Next();
        next.CheckWindow("看看这个窗口",0,"等待查询");
        Must(rig.Panel.TestRoomRequests == 20 && rig.Panel.TestRoomListening && rig.Working,
            "第 20 次模型请求应计入规划且允许完成");
        input.Emit("再看一眼");
        await Until(() => rig.RoomState == "已到请求上限", "已有第 20 次请求在途时拦截下一句");
        Must(rig.Server.Count == 2 && rig.Working && rig.Panel.TestRoomRequests == 20,
            "达到上限后发出了额外请求或取消了最后一轮");
        next.Step("done", text: "现在处于等待查询状态。");
        await rig.Ended(input);
        Must(rig.MainState.Contains("请求上限") && rig.Answer == "现在处于等待查询状态。" &&
            rig.Server.Count == 2 && rig.Reviews == settingsSheets,
            "达到模型请求上限后应保留最后回答并结束收音");
    }

    static async Task PendingInterruption(Rig rig)
    {
        await rig.SelectPractice();
        var input = await rig.Start();
        const string words = "点击 查询";
        var answer = Signal<ListeningIntent>();
        bool judging = false;
        rig.Panel.ListenDecision = (_, text, __, busy, token) =>
        {
            if (text == words) return Task.FromResult(new ListeningIntent("act"));
            Must(busy, "变化应在上一个动作进行中判断");
            judging = true;
            return answer.Task;
        };
        for (int attempt = 0; attempt < 2; ++attempt)
        {
            input.Emit(words);
            var first = await rig.Server.Next();
            first.CheckWindow(words, 0, "等待查询");
            var task = rig.Panel.TestRoomTask;
            input.Emit(attempt == 0 ? "这一句先别执行" : "窗外有人说话");
            await Until(() => judging, "改口进入判断");
            first.Step("press", "查询");
            await Until(() => first.Finished.Task.IsCompleted, "等旧动作的 HTTP 响应发出");
            await Task.Delay(320);
            MustNotDispatched(task, "改口判断尚未结束就投递了旧动作");
            Must(rig.Working && !rig.InSheet && rig.Server.Count == attempt + 1 &&
                rig.Panel.TestRoomFrame.View.items.Any(x => x.name == "等待查询"), "改口判断尚未结束就执行了旧动作");
            if (attempt == 0)
            {
                answer.SetResult(new ListeningIntent("stop"));
                await Until(() => !rig.Working && !task.Active, "旧操作应停止");
                MustNotDispatched(task, "用户改口取消后仍投递了旧动作");
                answer = Signal<ListeningIntent>();
                judging = false;
            }
            else
            {
                answer.SetResult(new ListeningIntent("ignore"));
                var follow = await rig.Server.Next();
                follow.CheckWindow(words, 1, "请填写目的地");
                follow.Step("done", text: "查询已送达。");
                await Until(() => !rig.Working && rig.Answer == "查询已送达。", "忽略旁白后继续");
                Must(task.CompletedActions == 1, "忽略旁白后旧任务应只投递一次");
            }
        }
        Must(rig.Reviews == 0 && rig.Panel.TestRoomListening && rig.Server.Count == 3, "改口后多了一次请求或弹页");
    }

    static async Task EmergencyFirst(Rig rig)
    {
        await rig.SelectPractice();
        var stalled = Signal<ListeningIntent>();
        const string words = "查看练习窗口";
        int judged = 0;
        CancellationToken pendingJudgement = default;
        rig.Panel.ListenDecision = (_, wordsSeen, __, ___, token) =>
        {
            judged++;
            if (wordsSeen == words)
                return Task.FromResult(new ListeningIntent("act"));
            Must(wordsSeen == "还没判断完", "停止词被发给了模型");
            pendingJudgement = token;
            return stalled.Task;
        };

        var input = await rig.Start();
        input.Emit(words);
        var active = await rig.Server.Next();
        active.CheckWindow(words, 0, "等待查询");
        input.Emit("还没判断完");
        await Until(() => pendingJudgement.CanBeCanceled, "等到意图和任务同时在途");
        input.Emit("停止！");
        await Until(() => !rig.Working && pendingJudgement.IsCancellationRequested, "急停应在在途判断或任务回应前生效");
        Must(rig.Panel.TestRoomListening && judged == 2 && rig.Server.Count == 1, "停止动作应保留收音且无需模型");
        stalled.SetResult(new ListeningIntent("act"));
        await active.LateDone("迟到的任务回复。");
        Must(!rig.Working && rig.Server.Count == 1 && !rig.Answer.Contains("迟到"), "急停后旧判断或结果重新生效");

        input.Emit("暂停收音。");
        await Until(() => input.Disposals == 1 && !rig.Panel.TestRoomListening, "本地静音词");
        Must(rig.Bar != null && judged == 2, "静音词被送给模型或结束了浮窗");
        Click(Find<Button>(rig.Bar, "ResidentMute"));
        input = await rig.WaitForInput(2);
        input.Emit("结束对话。");
        await rig.Ended(input);
        Must(judged == 2 && rig.Server.Count == 1, "结束词被送给模型");
    }

    static TaskCompletionSource<T> Signal<T>() =>
        new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task Until(Func<bool> condition, string purpose, int timeout = WaitMs)
    {
        var time = Stopwatch.StartNew();
        while (!condition())
        {
            if (time.ElapsedMilliseconds >= timeout)
                throw new TimeoutException(purpose);
            await Task.Delay(15);
        }
    }

    static Task Drain() => Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    static bool MatchText(Button button, string text) => Equals(button.Content, text);

    static void Click(Button button)
    {
        Must(button.IsVisible && button.IsEnabled, "不可用的按钮 " + button.Name + " " + AutomationProperties.GetAutomationId(button));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static void Must(bool pass, string reason)
    {
        if (!pass)
            throw new InvalidOperationException(reason);
    }

    static void MustNotDispatched(Session task, string reason) =>
        Must(task.CompletedActions == 0 && task.StopWarning == null, reason);

    static T Find<T>(DependencyObject root, string id) where T : FrameworkElement
    {
        Must(root != null, "缺少包含控件的窗口 " + id);
        return Elements(root).OfType<T>().Single(element => AutomationProperties.GetAutomationId(element) == id);
    }

    static IEnumerable<DependencyObject> Elements(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var element in Elements(child))
                yield return element;
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);



    sealed class Rig : IDisposable
    {
        readonly string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "listening-" + Guid.NewGuid().ToString("N"));
        readonly object inputGate = new object();
        readonly List<Recognition> inputs = new List<Recognition>();
        bool overlap;
        bool panelClosed;
        readonly List<Process> practices = new List<Process>();

        internal readonly List<Target> Candidates = new List<Target>();
        internal readonly PanelUI Panel;
        internal readonly Window TargetWindow;
        internal readonly Target Target;
        internal readonly Loopback Server;
        internal readonly LocalStore Store;
        internal int Reviews { get; private set; }
        internal bool Overlap { get { lock (inputGate) return overlap; } }
        internal int OpenCount { get { lock (inputGate) return inputs.Count; } }
        internal ComboBox Picker => Get<ComboBox>("Picker");
        internal Window Bar => Application.Current.Windows.OfType<Window>()
            .SingleOrDefault(window => AutomationProperties.GetAutomationId(window) == "ResidentBar");
        internal bool InSheet => Get<Grid>("Shade").Visibility == Visibility.Visible;
        internal bool Working => Panel.TestRoomWorking;
        internal string Answer => Get<TextBox>("AnswerText").Text;
        internal string MainState => Get<TextBlock>("State").Text;
        internal string RoomState => Panel.TestRoomState;

        internal Rig()
        {
            Server = new Loopback();
            try
            {
                Store = new LocalStore(root);
                Store.Save(new Preferences
                {
                    Url = Server.Url.AbsoluteUri,
                    Model = Model,
                    SaveModel = true,
                    ReduceMotion = true,
                    HideBubbles = true,
                    Rounds = 5
                });
                Panel = new PanelUI(false, Store, true, () => Candidates.ToList(), true);
                Panel.VoiceFactory = () => throw new InvalidOperationException("说话按钮走了单句听写入口；本测试禁用真实听写。");
                Panel.OpenRoomInput = _ =>
                {
                    lock (inputGate)
                    {
                        overlap |= inputs.Any(input => input.Disposals == 0);
                        var input = new Recognition();
                        inputs.Add(input);
                        return input;
                    }
                };
                Panel.ListenDecision = (_, __, ___, ____, _____) =>
                    Task.FromException<ListeningIntent>(new InvalidOperationException("意图判断必须由用例注入。"));
                Panel.W.Closed += (_, __) => panelClosed = true;
                Get<Grid>("Shade").IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) Reviews++; };
                Panel.W.ShowInTaskbar = false;
                Panel.W.ShowActivated = false;
                Panel.W.Show();
                Get<CheckBox>("Picture").IsChecked = false;
                Get<CheckBox>("Ocr").IsChecked = false;
                Get<CheckBox>("Points").IsChecked = false;
                Get<RadioButton>("Silent").IsChecked = true;
                Get<CheckBox>("Strict").IsChecked = true;

                TargetWindow = new Window
                {
                    Title = "持续对话生命周期练习窗",
                    Width = 310,
                    Height = 150,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Content = new TextBlock { Text = "本地练习窗口" }
                };
                TargetWindow.Show();
                int pid = Process.GetCurrentProcess().Id;
                Target = new Target
                {
                    H = new WindowInteropHelper(TargetWindow).Handle, Pid = pid, Start = Native.Start(pid),
                    Title = TargetWindow.Title, Exe = "ListeningChecks"
                };
                Select(Target);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal T Get<T>(string name) where T : FrameworkElement => Panel.Get<T>(name);

        internal void Select(Target target)
        {
            target.Check();
            Must(target == Target || practices.Any(practice => target.Pid == practice.Id &&
                target.Start == practice.StartTime.ToUniversalTime().Ticks), "拒绝选择不属于本测试的窗口");
            Picker.ItemsSource = new[] { target };
            Picker.SelectedItem = target;
        }

        internal async Task SelectPractice() => Select(await SpawnPractice());

        internal async Task<Target> SpawnPractice()
        {
            var practice = Demo.Spawn();
            practices.Add(practice);
            using var until = new CancellationTokenSource(WaitMs);
            return await Task.Run(() => Demo.Wait(practice, until.Token), until.Token);
        }

        internal async Task CheckTarget(Target expected, Exchange request)
        {
            await Until(() => Panel.TestRoomFrame?.View.token == request.WindowToken, "回环快照未显示在界面");
            var observed = Panel.TestRoomFrame.View.target;
            Must(observed != null && observed.H == expected.H && observed.Pid == expected.Pid && observed.Start == expected.Start,
                "模型请求的快照来自另一窗口或窗口身份已变化");
            observed.Check();
        }

        internal void ClickTalk()
        {
            Must(Get<CheckBox>("Strict").IsChecked == true && Get<CheckBox>("Picture").IsChecked == false &&
                Get<CheckBox>("Ocr").IsChecked == false && Get<CheckBox>("Points").IsChecked == false,
                "本套检查只允许后台控件路线，不采集帧");
            Click(Get<Button>("HandsFree"));
        }

        internal async Task<Recognition> Start()
        {
            int next = OpenCount + 1;
            int sheets = Reviews;
            ClickTalk();
            var input = await WaitForInput(next);
            Must(!InSheet && Reviews == sheets, "点击说话时出现了额外确认页");
            return input;
        }

        internal async Task<Recognition> WaitForInput(int count)
        {
            await Until(() => OpenCount >= count && Panel.TestRoomListening,
                "模拟识别器启动，界面状态为 " + MainState);
            lock (inputGate)
            {
                Must(inputs.Count == count, "重复打开识别器");
                return inputs[count - 1];
            }
        }

        internal async Task Ended(Recognition input)
        {
            await Until(() => !Panel.TestRoomOpen && Bar == null && input.Disposals >= 1 && Panel.TestRoomResourcesReleased, "会话退出及识别器释放");
            Must(!InSheet && Panel.TestRoomResourcesReleased && input.Stops == 1 && input.Disposals == 1,
                "会话未释放收音、确认页或计时器");
        }

        internal void SubmitResidentText(string text)
        {
            var bar = Bar;
            var toggle = Find<Button>(bar, "ResidentInput");
            if (MatchText(toggle, "主面板"))
            {
                // An inactive desktop may not support WDA_EXCLUDEFROMCAPTURE.
                // Keep the real privacy fallback intact and enter at the typed dispatch boundary.
                Must(!Find<TextBox>(bar, "ResidentEditor").IsVisible &&
                    Find<TextBlock>(bar, "ResidentTarget").Text == "仅显示基本状态",
                    "浮窗无法排除采集时仍显示私密内容");
                typingFallbacks++;
                Panel.TestDispatchRoomText(text);
                return;
            }

            Click(toggle);
            var editor = Find<TextBox>(bar, "ResidentEditor");
            Must(editor.IsVisible && editor.Focusable, "浮窗编辑器不可用");
            editor.Text = text;
            Click(Find<Button>(bar, "ResidentSubmit"));
            Must(!editor.IsVisible && editor.Text.Length == 0, "发送后未收起编辑器或清除草稿");
        }

        public void Dispose()
        {
            Recognition[] captured;
            lock (inputGate)
            {
                captured = inputs.ToArray();
                foreach (var input in captured)
                    input.Release();
            }
            try
            {
                if (Panel != null && !panelClosed)
                    Panel.W.Close();
                TargetWindow?.Close();
                foreach (var practice in practices)
                {
                    if (!practice.HasExited) practice.Kill();
                    practice.WaitForExit(1200);
                    practice.Dispose();
                }

                if (captured.Length > 0 && captured.Any(input => input.Disposals == 0))
                {
                    var frame = new DispatcherFrame();
                    var time = Stopwatch.StartNew();
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
                    timer.Tick += (_, __) =>
                    {
                        if (captured.All(input => input.Disposals != 0) || time.ElapsedMilliseconds >= 1200)
                            frame.Continue = false;
                    };
                    timer.Start();
                    try { Dispatcher.PushFrame(frame); }
                    finally { timer.Stop(); }
                }
                Must(captured.All(input => input.Disposals == 1), "用例退出后模拟识别器泄漏");
            }
            finally
            {
                Server.Dispose();
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }

    sealed class Recognition : PilotVoice.IContinuousRecognitionSession
    {
        TaskCompletionSource<bool> release;
        Action<string> segment;
        Action<Exception> complete;
        int stops, disposals;

        internal int Stops => Volatile.Read(ref stops);
        internal int Disposals => Volatile.Read(ref disposals);
        public PilotVoice.InputMeter Meter { private get; set; }

        public bool StartContinuous(Action<string> onSegment, Func<bool> canStart, Action<Exception> completed)
        {
            if (!canStart())
                return false;
            segment = onSegment;
            complete = completed;
            return true;
        }

        internal void Emit(string text) => segment(text);
        internal void Complete(Exception error) => complete(error);
        internal void HoldRelease() => Volatile.Write(ref release, Signal<bool>());
        internal void Release() => Volatile.Read(ref release)?.TrySetResult(true);
        public void Finish() => complete(null);

        public Task StopContinuousAsync()
        {
            Interlocked.Increment(ref stops);
            return Volatile.Read(ref release)?.Task ?? Task.CompletedTask;
        }

        public void Dispose() => Interlocked.Increment(ref disposals);
    }

    sealed class Loopback : IDisposable
    {
        const string Path = "/v1/chat/completions";
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly ConcurrentQueue<Exchange> unread = new ConcurrentQueue<Exchange>();
        readonly ConcurrentBag<Exchange> requests = new ConcurrentBag<Exchange>();
        readonly ConcurrentQueue<Exception> errors = new ConcurrentQueue<Exception>();
        readonly Task accepting;
        volatile bool closed;
        int count;

        internal Uri Url { get; }
        internal int Count => Volatile.Read(ref count);

        internal Loopback()
        {
            listener.Start();
            Url = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture) + Path);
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
                _ = Task.Run(() => Serve(client));
            }
        }

        async Task Serve(TcpClient client)
        {
            Exchange exchange = null;
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = client.SendTimeout = 2200;
                    using var stream = client.GetStream();
                    using var buffered = new BufferedStream(stream, 4096);
                    exchange = new Exchange(ReadRequest(buffered, stream));
                    requests.Add(exchange);
                    if (closed)
                        exchange.Cancel();
                    Interlocked.Increment(ref count);
                    unread.Enqueue(exchange);
                    string answer = await exchange.Reply.Task.ConfigureAwait(false);
                    byte[] bytes = Encoding.UTF8.GetBytes(Json.Dump(new { choices = new[] { new { message = new { content = answer } } } }));
                    WriteAscii(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\n" +
                        "Content-Length: " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n");
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
            catch (OperationCanceledException) when (closed) { }
            catch (IOException) when (closed || exchange?.Late == true) { }
            catch (Exception e) { errors.Enqueue(e); }
            finally { exchange?.Finished.TrySetResult(true); }
        }

        internal async Task<Exchange> Next()
        {
            await Until(() => !unread.IsEmpty || !errors.IsEmpty, "回环模型没有收到预期请求");
            if (errors.TryDequeue(out var error))
                throw new InvalidOperationException("回环服务器收到无效请求", error);
            Must(unread.TryDequeue(out var exchange), "没有可读取的回环请求");
            return exchange;
        }

        static string ReadRequest(Stream input, Stream output)
        {
            Must(ReadLine(input) == "POST " + Path + " HTTP/1.1", "模型请求路径或方法错误");
            int size = -1;
            bool expectContinue = false;
            for (int index = 0; ; index++)
            {
                Must(index < 40, "请求头行数超限");
                string header = ReadLine(input);
                if (header.Length == 0) break;
                int split = header.IndexOf(':');
                Must(split > 0, "回环请求头无效");
                string name = header.Substring(0, split);
                string value = header.Substring(split + 1).Trim();
                Must(!string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase),
                    "回环只允许无凭据的固定长度请求");
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    Must(size < 0 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size),
                        "回环请求体长度无效");
                if (string.Equals(name, "Expect", StringComparison.OrdinalIgnoreCase))
                    expectContinue = string.Equals(value, "100-continue", StringComparison.OrdinalIgnoreCase);
            }
            Must(size > 0 && size <= 65536, "回环请求体超过测试范围");
            if (expectContinue)
                WriteAscii(output, "HTTP/1.1 100 Continue\r\n\r\n");
            var bytes = new byte[size];
            for (int read = 0; read < size;)
            {
                int next = input.Read(bytes, read, size - read);
                Must(next > 0, "回环请求体过早结束");
                read += next;
            }
            return Encoding.UTF8.GetString(bytes);
        }

        static string ReadLine(Stream input)
        {
            var line = new StringBuilder();
            for (int i = 0; i < 2048; i++)
            {
                int next = input.ReadByte();
                Must(next >= 0, "回环请求头过早结束");
                if (next == '\r')
                {
                    Must(input.ReadByte() == '\n', "回环请求换行不完整");
                    return line.ToString();
                }
                line.Append((char)next);
            }
            throw new InvalidOperationException("回环请求头长度超限");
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
            foreach (var request in requests)
                request.Cancel();
            Must(accepting.Wait(500), "本机回环监听没有关闭");
            if (errors.TryDequeue(out var error))
                throw new InvalidOperationException("回环服务器出错", error);
        }
    }

    sealed class Exchange
    {
        internal readonly TaskCompletionSource<string> Reply = Signal<string>();
        internal readonly TaskCompletionSource<bool> Finished = Signal<bool>();
        internal readonly Map Data;
        internal volatile bool Late;

        internal Exchange(string json)
        {
            var body = Json.Codec().Deserialize<Map>(json);
            var messages = ((IList)body["messages"]).Cast<Map>().ToArray();
            Must(Equals(body["model"], Model) && Equals(body["stream"], false) &&
                messages.Length == 2 && Equals(messages[0]["role"], "system") && Equals(messages[1]["role"], "user"),
                "模型标识或消息结构不是本测试的预期值");
            if (messages[1]["content"] is string text)
                Data = Json.Codec().Deserialize<Map>(text);
            else
            {
                var part = ((IList)messages[1]["content"]).Cast<Map>().Single();
                Must(Equals(part["type"], "text"), "窗口任务提交了非文本输入或画面");
                Data = Json.Codec().Deserialize<Map>((string)part["text"]);
            }
        }

        Map Window => (Map)Data["window"];
        IEnumerable<Map> Rows => ((IList)Window["items"]).Cast<Map>();
        internal string WindowToken => (string)Window["token"];

        internal void CheckWindow(string task, int history, string visibleResult, bool allowContext = false)
        {
            var sent = (string)Data["task"];
            Must((allowContext ? sent.EndsWith("\n" + task, StringComparison.Ordinal) : sent == task) &&
                ((IList)Data["history"]).Count == history, "模型任务上下文或历史条数不匹配");
            Must(Window["picture"] == null && Equals(Window["ocr"], "") && Equals(Window["background_only"], true) &&
                Equals(Window["truncated"], false) && Guid.TryParseExact((string)Window["token"], "N", out _),
                "模型收到了画面、OCR、非后台观测或不完整的控件快照");
            Must(Rows.Count(item => Equals(item["name"], visibleResult) && Equals(item["op"], "")) == 1,
                "控件快照缺少自造窗回读结果 " + visibleResult + "，实际包含 " +
                string.Join("、", Rows.Select(item => item["name"])));
        }

        internal void Answer(string text) => SetReply(new { op="answer", text });
        internal void Intent(string op, string app = null)
        {
            if (app == null) SetReply(new { op, text = "" });
            else SetReply(new { op, text = "", app });
        }

        internal void Step(string op, string name = null, string text = "")
        {
            int id = name == null ? 0 : (int)Rows.Single(row =>
                Equals(row["name"], name) && Equals(row["op"], op == "guide" ? "press" : op) && Equals(row["background"], true))["id"];
            SetReply(new { op, id, text, token = (string)Window["token"] });
        }

        internal Task LateDone(string text) => LateStep("done", text: text);

        internal async Task LateStep(string op, string name = null, string text = "")
        {
            Late = true;
            Step(op, name, text);
            await Until(() => Finished.Task.IsCompleted, "迟到 HTTP 响应未回送");
            await Task.Delay(80);
        }

        void SetReply(object payload) => Must(Reply.TrySetResult(Json.Dump(payload)), "回环请求被重复回复");
        internal void Cancel() => Reply.TrySetCanceled();
    }
}

sealed partial class PanelUI
{
    // 从状态机读取断言所需的状态。正常动作由 WPF 控件和注入的听写回调触发。
    internal void TestCountBeforeLimit(int left)
    {
        if (room == null || room.Limit != 20 || room.RequestsStarted != 0) throw new InvalidOperationException();
        room.RequestsStarted = room.Limit - left;
    }
    internal void TestChangeModel(string model) => prefs.Model = model;
    internal bool TestRoomOpen => room != null;
    internal bool TestRoomListening => room?.Listening == true;
    internal bool TestRoomWorking => working;
    internal string TestRoomState => room?.State ?? "";
    internal string TestRoomDetail => room?.Detail ?? "";
    internal int TestRoomBudget => room?.Limit ?? -1;
    internal int TestRoomRequests => room == null ? -1 : Volatile.Read(ref room.RequestsStarted);
    internal Session TestRoomTask => task ?? throw new InvalidOperationException("模型请求缺少对应的在途窗口任务。");
    internal Frame TestRoomFrame => displayed;
    internal bool TestRoomResourcesReleased => room == null && recording != this && !poll.IsEnabled;
    internal void TestDispatchRoomText(string text) => HandleRoomPhrase(room, text, typed: true);
}
