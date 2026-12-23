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
using Forms = System.Windows.Forms;

internal static class ListeningChecks
{
    const string Model = "listening-fixture";
    const int WaitMs = 3600;
    const int NoFrames = 0;
    const string VoiceA = "行程甲号", VoiceB = "行程乙号", VoiceC = "旅行中心账本";
    const string Destination = "目的地";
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
        if (args.Length == 1 && (args[0] == "--voice-windows" || args[0] == "--voice-ledger"))
        {
            RunVoiceWindows(args[0] == "--voice-ledger");
            return 0;
        }
        string group = args.Length == 1 ? args[0] : "";
        if (args.Length > 1 || args.Length == 1 && group != "--parallel-input" && group != "--parallel-stop" && group != "--voice-context")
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
                ("实时任务栏指令、浮条打字和新发音取消投递", SpokenTaskbar),
                ("实时听取、预选窗口、结束前不读窗口、只规划一次", LiveVoice),
                ("实时连接失败后本机接续、文字模型只收一份", LiveFallback),
                ("实时语音带上桌面任务追问，同窗续接", LiveClarification),
                ("模型暂时不可用时继续收音，下一句话可以正常处理", ModelFailureKeepsVoice),
                ("原始声音抢停和静音清理", LocalPreemption),
                ("自定义网关只接收本机转写", LocalPrivateGateway),
                ("设备中断后重新连接、旧回调隔离、退出阻止重开", Reconnect),
                ("识别器反复中断后安静停止、保留打字", PersistentLoss),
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
            if (group == "--parallel-input")
                checks = new (string, Func<Rig, Task>)[]
                {
                    ("连续说另外一项，两个同进程窗口独立回读", rig => IndependentVoice(rig, VoiceB, "另外", false)),
                    ("连续说点名的自然命令，同进程两个窗口并行", rig => IndependentVoice(rig, VoiceB, "", false)),
                    ("连续说不同应用的明确命令，主任务仍在途", rig => IndependentVoice(rig, VoiceC, "", false)),
                    ("另外指定乙窗改为新值，即使模型判接续也并行", rig => IndependentVoice(rig, VoiceB, "另外", false, fieldEdit: true)),
                    ("自然点名另一个应用改为新值，保留甲窗任务", rig => IndependentVoice(rig, VoiceC, "", false, fieldEdit: true)),
                    ("浮条打字，引用里的并行词和停止词按原文写入", rig => IndependentVoice(rig, VoiceB, "", true)),
                    ("两窗口等待模型时改口，旧操作作废且新要求执行", ParallelCorrection)
                };
            if (group == "--parallel-stop")
                checks = new (string, Func<Rig, Task>)[]
                {
                    ("单项停止仅撤销对应窗口的迟到写入", StopOneVoiceTask),
                    ("在主面板停止首项，第二窗口继续执行且保留对话", StopPrimaryVoiceTask),
                    ("说停抢占两窗口规划与第三条在途判断，下一句可恢复", StopAllVoiceTasks),
                    ("拒绝另一个任务的窗口快照令牌", RejectOtherWindowToken),
                    ("拒绝敏感草稿，保留在途判断及两窗口任务", RejectVoiceDraft),
                    ("同一窗口的第二句等待，取消后仍可执行首句", StopQueuedVoiceTask),
                    ("实时语音另窗改为新值，合成起音暂缓两个写入且停优先", LiveParallelStop),
                    ("语音起音抢占并行任务栏定位，不触发迟到的打开或备用启动", ParallelSurfaceStop),
                    ("实时明确改口晚于两次写入响应，保留本机完整改口", rig => LiveVoiceCorrection(rig, true)),
                    ("明确改口只出现在实时预览时，拒绝矛盾终稿并阻止全部写入", rig => LiveVoiceCorrection(rig, false)),
                    ("实时预览已听见改口，空终稿也不能恢复旧写入", rig => LiveVoiceCorrection(rig, false, emptyFinal: true)),
                    ("清除指引释放暂停并清空指代，不能点击旧目标", ClearVoiceGuide)
                };
            if (group == "--voice-context")
                checks = new (string, Func<Rig, Task>)[] { ("Realtime clarification and voice feedback", LiveClarification) };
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
            Console.WriteLine("ListeningChecks{4} {0}/{1}，隔离桌面浮窗打字回退 {2} 次，原生采集加载 {3}",
                passed, checks.Length, typingFallbacks, loadedCapture, group.Length == 0 ? "" : " " + group);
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

        Must(AudioLabel(rig) == "收音中 · 本机转写" && !Find<TextBlock>(bar, "ResidentAudioRoute").IsVisible,
            "The idle bar should show only the listening status and controls.");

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
            requests[3].Prior.SequenceEqual(new[] { "能帮我看一下吗", "Assistant asked: 想看哪项？" }) &&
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

    sealed class FakeTurn : ISpeechTurn
    {
        internal readonly Func<CancellationToken, Task> Before;
        internal readonly Action<string> Preview;
        internal bool Committed, Disposed;
        internal int Received;
        internal readonly TaskCompletionSource<SpeechDecision> Answer = Signal<SpeechDecision>();
        internal FakeTurn(Func<CancellationToken, Task> before, Action<string> preview)
        { Before = before; Preview = preview; }
        public Task<SpeechDecision> Completion => Answer.Task;
        public bool Ready { get; set; } = true;
        public bool Feed(byte[] pcm)
        {
            Must(!Committed && !Disposed && pcm.Length == 640, "错误的实时语音帧");
            Received++;
            return true;
        }
        public void Commit() { Must(!Committed && !Disposed, "重复提交语音"); Committed = true; }
        public void Dispose() { Disposed = true; }
    }

    static List<FakeTurn> StubAudio(Rig rig, bool google, bool ready = true)
    {
        var turns = new List<FakeTurn>();
        rig.Panel.ChooseSpeechRoute = (model, localOnly) =>
        {
            Must(!localOnly && model.Model == Model, "应保留原来的文字模型");
            return SpeechRoute.Select(new ModelOptions {
                Url = ModelCatalog.All.First(service => service.Id == (google ? "gemini" : "openai")).Endpoint,
                Model = "offline-test", Key = "non-secret-fixture-value", UseSystemProxy = true
            }, false);
        };
        rig.Panel.OpenSpeechTurn = (route, before, preview) =>
        {
            Must(route.Google == google && route.UseSystemProxy, "实时模型未继承所选服务代理");
            var turn = new FakeTurn(before, preview) { Ready = ready };
            turns.Add(turn);
            return turn;
        };
        return turns;
    }
    static string AudioLabel(Rig rig) => Find<TextBlock>(rig.Bar, "ResidentAudioRoute").Text;

    static async Task SpokenTaskbar(Rig rig)
    {
        const string words = "点击任务栏上面的微信";
        rig.Picker.SelectedItem = null;
        var turns = StubAudio(rig, true);
        bool wrong = false;
        int calls = 0;
        var deferred = new TaskCompletionSource<TaskbarButtons.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pending = default;
        rig.Panel.AppPlatform = new PanelUI.ApplicationPlatform
        {
            Verify = () => { },
            Icon = (name, token, tray) =>
            {
                wrong |= name != "微信" || tray;
                if (++calls == 1) return Task.FromResult(TaskbarButtons.Result.Invoked);
                pending = token;
                return deferred.Task;
            },
            Launch = (name, token) => { wrong = true; throw new Exception(); },
            Minimized = name => { wrong = true; throw new Exception(); }
        };
        var input = await rig.Start();
        var first = turns.Single();
        input.Pcm(true);
        await first.Before(CancellationToken.None);
        first.Preview(words);
        await Drain();
        Must(calls == 0 && rig.Server.Count == 0, "意图未完成时操作了任务栏");
        input.Emit(words);
        input.Pcm(false);
        await Until(() => first.Committed, "语音尚未提交");
        Must(calls == 0, "提交后未等最终意图就点击了图标");
        first.Answer.SetResult(new SpeechDecision(words, new ListeningIntent("act", "", "任务栏")));
        await Until(() => calls == 1 && rig.Answer.Contains("发送点击"), "没有执行实时模型的任务栏指令");
        Must(!wrong && rig.Panel.TestRoomListening && rig.Panel.TestRoomFrame == null && rig.Server.Count == 0 && rig.Reviews == 0,
            "任务栏的明确请求不应获取控件、请求额外判断或确认");
        rig.Panel.TextDecision = (model,text,prior,working,token) => Task.FromResult(new ListeningIntent("act","","任务栏"));
        rig.SubmitResidentText("从任务栏打开微信");
        await Until(() => pending.CanBeCanceled && calls == 2, "浮条任务栏请求未开始");
        input.Pcm(true);
        await Until(() => pending.IsCancellationRequested, "检测到新发音后未立即阻止投递");
        deferred.SetResult(TaskbarButtons.Result.Unavailable);
        input.Emit("停");
        input.Pcm(false);
        await Until(() => rig.RoomState == "已停止操作", "本机停止指令未处理");
        Must(!wrong && calls == 2 && rig.Panel.TestRoomListening && rig.Server.Count == 0, "停下后仍触发启动或重试");
    }

    static async Task LiveVoice(Rig rig)
    {
        var example = await rig.SpawnPractice();
        var chat = new Target { H = example.H, Pid = example.Pid, Start = example.Start, Exe = "Weixin", Title = "微信" };
        rig.Candidates.Add(rig.Target);
        rig.Candidates.Add(chat);
        rig.Picker.SelectedItem = null;
        var turns = StubAudio(rig, true, ready: false);
        var input = await rig.Start();
        var turn = turns.Single();
        Must(turn.Received == 0 && AudioLabel(rig).Contains("正在连接"), "握手期间应显示连接状态");
        turn.Ready = true;
        await Until(() => AudioLabel(rig).Contains("Gemini 实时语音已就绪"), "握手完成后没有显示实时就绪");
        Must(turn.Received == 0 && !AudioLabel(rig).Contains("音频 →"), "连接空闲期不应发音频");
        const string words = "在微 信里查看目的地";
        input.Pcm(true);
        await turn.Before(CancellationToken.None);
        Must(AudioLabel(rig).Contains("Gemini") && AudioLabel(rig).Contains("收音中") && turn.Received > 0,
            "送音频前浮条没有标明服务和收音状态");
        turn.Preview(words);
        await Until(() => PanelUI.SameAppWindow(rig.Panel.TestHint, chat), "临时转写未提前定位微 信");
        Must(rig.Picker.SelectedItem == null && rig.Panel.TestRoomFrame == null && rig.Server.Count == 0 && !rig.Working,
            "语音未结束时应只预选窗口，不读取、不投递");
        input.Emit(words);
        input.Pcm(false);
        await Until(() => turn.Committed, "语音停顿后未提交");
        Must(rig.Server.Count == 0 && !rig.Working, "未得到意图就开始了任务");
        turn.Answer.SetResult(new SpeechDecision(words, new ListeningIntent("act", "", "微信")));
        var read = await rig.Server.Next();
        read.CheckWindow(words, 0, "等待查询");
        await rig.CheckTarget(chat, read);
        Must(turn.Disposed && !AudioLabel(rig).Contains("音频 →"), "意图结束后浮条仍提示音频上传中");
        read.Step("done", text: "在正确的窗口里读取了目的地。");
        await Until(() => !rig.Working && rig.Answer.Contains("正确"), "实时定位的只读任务未完成");
        Must(rig.Server.Count == 1 && rig.OpenCount == 1 && rig.Reviews == 0,
            "重复请求文字判断、重复开麦或多余确认");
    }

    static async Task LiveClarification(Rig rig)
    {
        const string request = "Set the color";
        const string question = "Which color should I use?";
        const string continuation = "Blue";
        var turns = StubAudio(rig, false);
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        var input = await rig.Start();
        var progress = rig.Get<TextBlock>("ConversationProgress");
        var talk = rig.Get<Button>("HandsFree");

        input.Signal(4);
        await Until(() => progress.Text == "有麦克风信号", "Weak mic input should appear before recognition");
        async Task Speak(int index, string text)
        {
            await Until(() => turns.Count > index, "Wait for the realtime session");
            input.Pcm(true, weak: index == 0);
            await Until(() => progress.Text == "正在接收语音", "Speech onset should appear before words");
            if (index != 0) input.Emit(text);
            input.Pcm(false);
            var turn = turns[index];
            await Until(() => turn.Committed && progress.Text == "正在转写", "Sealed audio should show transcription");
            turn.Answer.SetResult(new SpeechDecision(text, new ListeningIntent("act")));
        }

        await Speak(0, request);
        var original = await rig.Server.Next();
        Must(original.Data.ContainsKey("window"), "A self-contained realtime request should go straight to planning");
        original.Step("ask", text: question);
        await Until(() => !rig.Working && rig.Answer == question, "The desktop planner should show its question");

        await Speak(1, continuation);
        var route = await rig.Server.Next();
        var prior = ((IList)route.Data["prior_requests"]).Cast<string>().ToArray();
        Must(Equals(route.Data["speech"], continuation) && prior.Contains(request) && prior.Contains("Assistant asked: " + question),
            "The realtime classifier must receive the earlier request and the actual question");
        Must(progress.Text == "正在理解语音" && Equals(talk.Content, "ConversationActive"), "Voice processing should preserve the end button");
        route.Intent("follow");
        var current = await rig.Server.Next();
        string payload = Json.Dump(current.Data);
        Must(current.Data.ContainsKey("window") && payload.Contains(request) && payload.Contains(question) &&
            ((string)current.Data["task"]).EndsWith(continuation, StringComparison.Ordinal),
            "The planner must receive the answer and scoped context");
        current.Step("done", text: "Fixture finished.");
        await Until(() => !rig.Working && rig.Answer == "Fixture finished." && progress.Text == "", "Voice feedback should clear after the reply");
        Must(rig.Server.Count == 3, "The first realtime turn should avoid a redundant text route");
    }

    static async Task LiveFallback(Rig rig)
    {
        rig.Picker.SelectedItem = null;
        var turns = StubAudio(rig, false);
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        var input = await rig.Start();
        var turn = turns.Single();
        input.Pcm(true);
        await turn.Before(CancellationToken.None);
        Must(AudioLabel(rig).Contains("OpenAI"), "音频路由没有显示 OpenAI");
        input.Partial("测试转写");
        const string words = "测试转写后还有文字通道吗";
        input.Emit(words);
        input.Pcm(false);
        await Until(() => turn.Committed, "未提交本句");
        turn.Answer.SetResult(null);
        var local = await rig.Server.Next();
        Must(Equals(local.Data["speech"], words) && !local.Data.ContainsKey("window") && turn.Disposed &&
            AudioLabel(rig).Contains("本机转写"), "断线后没有将原始文字交给原模型");
        local.Answer("文字通道可用。");
        await Until(() => rig.Answer == "文字通道可用。", "本地回退没有结果");
        input.Pcm(true);
        input.Emit("那我再问一次");
        input.Pcm(false);
        var further = await rig.Server.Next();
        Must(Equals(further.Data["speech"], "那我再问一次") && turns.Count == 1, "断线后在同次会话反复连接");
        further.Answer("收到了。");
        await Until(() => rig.Answer == "收到了。", "连续转写未恢复");
        Must(rig.Server.Count == 2 && rig.OpenCount == 1 && rig.Reviews == 0, "回退重复提问或要求再次启动");
    }

    static async Task LocalPreemption(Rig rig)
    {
        await rig.SelectPractice();
        var turns = StubAudio(rig, true);
        var input = await rig.Start();
        string words = "点击查询";
        input.Pcm(true);
        input.Emit(words);
        input.Pcm(false);
        var first = turns.Single();
        await Until(() => first.Committed, "连续语音未结束");
        first.Answer.SetResult(new SpeechDecision(words, new ListeningIntent("act")));
        var old = await rig.Server.Next();
        var task = rig.Panel.TestRoomTask;
        await Until(() => turns.Count == 2, "没有准备下一句");
        var second = turns[1];
        input.Pcm(true);
        Must(rig.Panel.TestHolding, "原始 PCM 起音后未同步暂停");
        old.Step("press", "查询");
        await Until(() => old.Finished.Task.IsCompleted, "等待动作响应");
        await Task.Delay(140);
        MustNotDispatched(task, "意图未明确就投递旧动作");
        input.Partial("不对");
        input.Emit("停！");
        await Until(() => !rig.Working && !task.Active && second.Disposed, "本地停止命令不应等待云端应答");
        second.Preview("点击查询");
        second.Answer.SetResult(new SpeechDecision(words, new ListeningIntent("act")));
        await Task.Delay(280);
        MustNotDispatched(task, "停止后旧命令被投递");
        Must(rig.Server.Count == 1 && !second.Committed && rig.Panel.TestRoomListening && rig.Reviews == 0,
            "本机停止间接提交语音或把麦克风关了");
        Click(Find<Button>(rig.Bar, "ResidentMute"));
        await Until(() => input.Disposals == 1 && turns.Last().Disposed, "静音后仍存在连接");
        Must(AudioLabel(rig).Contains("已静音"), "静音后浮条仍提示正在收音");
    }

    static async Task LocalPrivateGateway(Rig rig)
    {
        int calls = 0;
        rig.Panel.OpenSpeechTurn = (_,__,___) => { calls++; throw new Exception("自定义网关不能建立官方实时连接"); };
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        rig.Picker.SelectedItem = null;
        var input = await rig.Start();
        input.Pcm(true);
        input.Emit("能听清吗");
        input.Pcm(false);
        var speech = await rig.Server.Next();
        Must(Equals(speech.Data["speech"], "能听清吗") && !speech.Data.ContainsKey("window"),
            "自定义模型应只收到本机转写的文字");
        speech.Answer("可以。");
        await Until(() => rig.Answer == "可以。", "网关仅本机转写没有回复");
        Must(calls == 0 && AudioLabel(rig).Contains("本机转写"), "自建模型向其他服务传了音频");
    }

    static async Task Reconnect(Rig rig)
    {
        rig.Picker.SelectedItem = null;
        int judged = 0;
        rig.Panel.ListenDecision = (_,words,__,___,____) =>
        {
            Interlocked.Increment(ref judged);
            return Task.FromResult(new ListeningIntent("answer", words));
        };
        var first = await rig.Start();
        first.Complete(new IOException("fixture input removed"));
        var second = await rig.WaitForInput(2);
        first.Emit("上一台设备的迟到消息");
        second.Emit("恢复后还能继续说话");
        await Until(() => rig.Answer == "恢复后还能继续说话", "恢复后的回答");
        Must(judged == 1 && !rig.Overlap && first.Disposals == 1 && !rig.InSheet &&
            rig.Reviews == 0 && rig.Server.Count == 0, "重叠收音、旧回调或意外弹窗");
        second.Complete(null);
        await Until(() => rig.RoomState == "正在恢复收音", "恢复状态未显示");
        Click(Find<Button>(rig.Bar, "ResidentEnd"));
        await Task.Delay(1050);
        Must(rig.OpenCount == 2 && !rig.Panel.TestRoomOpen && second.Disposals == 1, "退出后仍在重试收音");
    }
    static async Task PersistentLoss(Rig rig)
    {
        rig.Picker.SelectedItem = null;
        var input = await rig.Start();
        for (int i=1; i <= 4; i++)
        {
            input.Complete(new IOException("test loss"));
            if (i < 4) input = await rig.WaitForInput(i+1);
        }
        await Until(() => rig.RoomState == "已静音" && !rig.Panel.TestRoomListening, "超过上限后应安静暂停");
        Must(!rig.InSheet && rig.Reviews == 0 && rig.OpenCount == 4 && !rig.Overlap, "静音后重复拉起或弹窗");
        rig.SubmitResidentText("还能打字吗");
        (await rig.Server.Next()).Answer("文字通道已保留。");
        await Until(() => rig.Answer == "文字通道已保留。", "重试耗尽后文字通道不可用");
    }

    static async Task NoMicrophone(Rig rig)
    {
        rig.Picker.SelectedItem = null;
        rig.Panel.OpenRoomInput = _ => throw new InvalidOperationException("模拟无可用识别器");
        rig.ClickTalk();
        await Until(() => rig.RoomState == "已静音" && rig.Panel.TestRoomDetail.Contains("暂时无法收音"),
            "缺少输入设备时没有显示收音状态");
        Must(rig.Server.Count == 0 && rig.Panel.TestRoomOpen && !rig.Panel.TestRoomListening, "麦克风启动失败应静音且不提交数据");
        Must(!rig.InSheet && rig.Reviews == 0, "麦克风启动失败不应挡住文字输入");
        rig.SubmitResidentText("能继续打字吗");
        var query = await rig.Server.Next();
        query.Answer("可以。");
        await Until(() => rig.Answer == "可以。" && !rig.Working, "收音失败后仍可文字对话");
        Click(Find<Button>(rig.Bar,"ResidentEnd"));
        await Until(() => rig.Panel.TestRoomResourcesReleased, "收音失败后的会话未释放");
    }
    static async Task ModelFailureKeepsVoice(Rig rig)
    {
        int requests = 0;
        rig.Panel.ListenDecision = (_, words, __, ___, ____) =>
            ++requests <= 2 ? Task.FromException<ListeningIntent>(new IOException("模拟模型连接失败")) :
                Task.FromResult(new ListeningIntent("answer", words));
        var input = await rig.Start();
        for (int i = 1; i <= 2; i++)
        {
            input.Emit("网络出错时的这句要求 " + i);
            await Until(() => requests == i && rig.RoomState == "这句没处理", "模型失败后没有显示本句状态");
            Must(rig.Panel.TestRoomListening && rig.OpenCount == 1 && !rig.InSheet && !rig.Working,
                "单次请求失败不应中断收音或开始任务");
        }
        input.Emit("服务恢复后的回复");
        await Until(() => rig.Answer == "服务恢复后的回复", "服务恢复后同一收音会话没有接收新要求");
        Must(requests == 3 && rig.OpenCount == 1 && input.Disposals == 0, "异常时重开收音或重试了旧语句");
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

    static async Task ClearVoiceGuide(Rig rig)
    {
        await rig.SelectPractice();
        rig.Panel.ListenDecision = (model,text,before,working,token) => Task.FromResult(
            text == "清除指引" ? new ListeningIntent("feature","clear") :
            new ListeningIntent(text == "查询在哪里" ? "guide" : "act"));
        var input = await rig.Start();
        input.Emit("查询在哪里");
        var suggestion = await rig.Server.Next();
        suggestion.Step("guide","查询","查询的位置。");
        await Until(() => !rig.Working && rig.Answer == "查询的位置。","未收到指引");
        input.Emit("清除指引");
        await Until(() => rig.RoomState == "已清除指引" && !rig.Panel.TestHolding,"指引清除后仍暂停");
        input.Emit("点它");
        await Until(() => !rig.Working && rig.Answer.Contains("先让我指出"),"清除后错误复用了旧位置");
        Must(rig.Panel.TestRoomListening && rig.Server.Count == 1 && rig.Reviews == 0, "清除指引后收音中断、请求重复或误操作");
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
        Must(!failed && saved.ListeningBudget == 20 && rig.InSheet &&
            rig.Get<TextBlock>("SheetTitle").Text == "设置", "语音设置保存后未返回上一级");
        Click(rig.Get<Button>("Accept"));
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

    static string InputAt(string title, string value) => "在" + title + "里把目的地填为" + value;
    static string Receipt(string title, int writes) => title + "写入次数 " + writes;

    sealed class VoiceForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;

        internal VoiceForm(string title, int x)
        {
            Text = title;
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            Location = new System.Drawing.Point(x, 84);
            ClientSize = new System.Drawing.Size(300, 130);
            var field = new Forms.TextBox { AccessibleName = Destination, Text = title + "初始值",
                Left = 18, Top = 38, Width = 250 };
            var mark = new Forms.Label { Text = title + "校验", Left = 18, Top = 12, AutoSize = true };
            var result = new Forms.Label { Text = Receipt(title, 0), Left = 18, Top = 78, AutoSize = true };
            int writes = 0;
            field.TextChanged += (_, __) => result.Text = Receipt(title, ++writes);
            Controls.AddRange(new Forms.Control[] { field, mark, result });
        }
    }

    static void RunVoiceWindows(bool ledger)
    {
        Forms.Application.EnableVisualStyles();
        Forms.Application.SetCompatibleTextRenderingDefault(false);
        using var first = new VoiceForm(ledger ? VoiceC : VoiceA, 36);
        using var second = ledger ? null : new VoiceForm(VoiceB, 350);
        second?.Show();
        Forms.Application.Run(first);
    }

    static async Task<Exchange> VoiceRoute(Rig rig, string words, string title,
        bool typed = false, bool busy = true, string prior = null, bool respond = true)
    {
        var route = await rig.Server.Next();
        string field = typed ? "request" : "speech";
        Must(route.Data.TryGetValue(field, out var payload) && Equals(payload, words) &&
            Equals(route.Data["operating"], busy) && !route.Data.ContainsKey("window"),
            "意图请求没有完整保留本句，或携带了窗口数据。期望 " + words + "，实际 " + Json.Dump(route.Data));
        var context = ((IList)route.Data["prior_requests"]).Cast<string>().ToArray();
        Must(context.SequenceEqual(prior == null ? Array.Empty<string>() : new[] { prior }),
            "意图请求借用了其它窗口任务或混入了上次输入，实际 " + string.Join("、", context));
        if (respond) route.Intent("act", title);
        return route;
    }

    static async Task<Exchange> VoicePlan(Rig rig, string words, string title, int writes)
    {
        var plan = await rig.Server.Next();
        plan.CheckWindow(words, writes, Receipt(title, writes));
        string json = Json.Dump(plan.Data);
        foreach (var other in new[] { VoiceA, VoiceB, VoiceC }.Where(name => name != title))
            Must(!json.Contains(other + "校验") && !json.Contains(other + "初始值") && !json.Contains(other + "写入次数"),
                "任务携带了 " + other + " 的控件或历史");
        Must(json.Contains(title + "校验"), "模型未读到 " + title + " 的真实控件");
        return plan;
    }

    static async Task CheckVoiceField(Rig rig, string title, string value, int writes)
    {
        var target = rig.Candidates.Single(x => x.Title == title);
        await Task.Run(() =>
        {
            target.Check();
            var window = AutomationElement.FromHandle(target.H);
            var field = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, Destination));
            var mark = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, Receipt(title, writes)));
            var actual = (field?.GetCurrentPattern(ValuePattern.Pattern) as ValuePattern)?.Current.Value;
            Must(mark != null && actual == value,
                title + " 的真实目的地或写入次数不符。期望“" + value + "”及 " + writes + " 次，实际“" + actual + "”。");
        });
    }

    static async Task<(Recognition Input, string Words, Exchange Plan)> BeginParallelVoice(Rig rig)
    {
        await rig.OpenVoiceWindows();
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        var input = await rig.Start();
        string words = InputAt(VoiceA, "苏州");
        input.Emit(words);
        await VoiceRoute(rig, words, VoiceA, busy: false);
        var plan = await VoicePlan(rig, words, VoiceA, 0);
        return (input, words, plan);
    }

    static async Task<(string Words, Exchange Plan)> AddVoicePeer(Rig rig,
        Recognition input, string prior, string title = VoiceB, string prefix = "另外")
    {
        string words = prefix + InputAt(title, "宁波");
        input.Emit(words);
        await VoiceRoute(rig, words, title, prior: prior);
        var plan = await VoicePlan(rig, words, title, 0);
        await CheckVoiceRow(rig, title, "停止");
        return (words, plan);
    }

    static async Task<Button> CheckVoiceRow(Rig rig, string title, string control, string caption = null)
    {
        var list = rig.Get<StackPanel>("WorkList");
        Button button = null;
        string expected = control + " " + title;
        await Until(() =>
        {
            button = Elements(list).OfType<Button>().SingleOrDefault(b =>
                b.IsVisible && AutomationProperties.GetName(b) == expected);
            return button != null && (caption == null || Elements(list).OfType<Button>().Any(b =>
                b.IsVisible && AutomationProperties.GetName(b).StartsWith(title + "，" + caption, StringComparison.Ordinal)));
        }, "任务列表缺少 " + expected + (caption == null ? "" : "，状态 " + caption));
        return button;
    }

    static async Task QuietVoice(Rig rig, int requests)
    {
        await Task.Delay(300);
        Must(rig.Server.Count == requests && !rig.InSheet && rig.Reviews == 0 && rig.Bar != null && rig.OpenCount == 1,
            "出现了额外的模型请求、确认页或收音会话，实际请求 " + rig.Server.Count + "，期望 " + requests);
    }

    static string ChangeAt(string title, string value) => "在" + title + "里把目的地改为" + value;

    static async Task IndependentVoice(Rig rig, string title, string prefix, bool typed, bool fieldEdit = false)
    {
        var first = await BeginParallelVoice(rig);
        first.Plan.Step("set", Destination, "苏州");
        var held = await VoicePlan(rig, first.Words, VoiceA, 1);
        string value = typed ? "停，同时在" + VoiceC + "里填写青岛" : "宁波";
        string words = prefix + (fieldEdit ? ChangeAt(title, value) : InputAt(title, typed ? "「" + value + "」" : value));
        bool fallback = false;
        if (typed) fallback = SubmitParallelDraft(rig, words);
        else first.Input.Emit(words);
        var route = await VoiceRoute(rig, words, title, typed, prior: fallback ? null : first.Words, respond: !fieldEdit);
        if (fieldEdit) route.Intent("follow");
        var peer = await VoicePlan(rig, words, title, 0);
        Must(held.WindowToken != peer.WindowToken, "两个窗口共用了快照令牌");
        await CheckVoiceRow(rig, title, "停止");
        peer.Step("set", Destination, value);
        var read = await VoicePlan(rig, words, title, 1);
        read.Step("done", text: title + "已核对");
        await CheckVoiceRow(rig, title, "移除", "已读回结果  " + title + "已核对");
        Must(!held.Reply.Task.IsCompleted && rig.Get<TextBlock>("WorkCount").Text == "1 项任务进行中",
            "副任务完成时首任务未保留在任务列表计数里");
        await CheckVoiceField(rig, VoiceA, "苏州", 1);
        await CheckVoiceField(rig, title, value, 1);
        string untouched = title == VoiceB ? VoiceC : VoiceB;
        await CheckVoiceField(rig, untouched, untouched + "初始值", 0);
        held.Step("done", text: "甲窗已核对苏州");
        await Until(() => rig.Answer == "甲窗已核对苏州", "首任务结束后回执未恢复");
        await QuietVoice(rig, 6);
    }

    static bool SubmitParallelDraft(Rig rig, string words)
    {
        var toggle = Find<Button>(rig.Bar, "ResidentInput");
        if (MatchText(toggle, "主面板"))
        {
            Click(toggle);
            Must(!Find<TextBox>(rig.Bar, "ResidentEditor").IsVisible, "保护不可用时暴露了浮条敏感编辑框");
            typingFallbacks++;
            rig.Get<TextBox>("NextInput").Text = words;
            Click(rig.Get<Button>("SendNext"));
            return true;
        }
        rig.SubmitResidentText(words);
        return false;
    }

    static async Task StopOneVoiceTask(Rig rig)
    {
        var first = await BeginParallelVoice(rig);
        var peer = await AddVoicePeer(rig, first.Input, first.Words);
        Click(await CheckVoiceRow(rig, VoiceB, "停止"));
        await CheckVoiceRow(rig, VoiceB, "移除", "已停止");
        await peer.Plan.LateStep("set", Destination, "宁波");

        first.Plan.Step("set", Destination, "苏州");
        var read = await VoicePlan(rig, first.Words, VoiceA, 1);
        read.Step("done", text: "单项停止后甲窗仍完成");
        await Until(() => rig.Answer == "单项停止后甲窗仍完成", "停止乙窗影响了甲窗回执");
        await CheckVoiceField(rig, VoiceA, "苏州", 1);
        await CheckVoiceField(rig, VoiceB, VoiceB + "初始值", 0);
        await QuietVoice(rig, 5);
    }

    static async Task StopPrimaryVoiceTask(Rig rig)
    {
        var first = await BeginParallelVoice(rig);
        var peer = await AddVoicePeer(rig, first.Input, first.Words);
        var stop = rig.Get<Button>("Stop");
        Must(stop.IsVisible && stop.IsEnabled, "主任务没有单独停止按钮");
        Click(stop);
        await Until(() => !stop.IsVisible && rig.Get<TextBlock>("WorkCount").Text == "1 项任务进行中", "主任务停止影响了副任务");
        await first.Plan.LateStep("set", Destination, "苏州");
        await CheckVoiceRow(rig, VoiceB, "停止");
        peer.Plan.Step("set", Destination, "宁波");
        var read = await VoicePlan(rig, peer.Words, VoiceB, 1);
        read.Step("done", text: "乙窗仍完成");
        await CheckVoiceRow(rig, VoiceB, "移除", "已读回结果  乙窗仍完成");
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await CheckVoiceField(rig, VoiceB, "宁波", 1);
        await QuietVoice(rig, 5);
    }

    static async Task StopAllVoiceTasks(Rig rig)
    {
        var first = await BeginParallelVoice(rig);
        var peer = await AddVoicePeer(rig, first.Input, first.Words);
        string lateWords = "另外" + InputAt(VoiceC, "厦门");
        first.Input.Emit(lateWords);
        var late = await VoiceRoute(rig, lateWords, VoiceC, prior: first.Words, respond: false);
        late.Late = true;

        first.Input.Emit("停！");
        await CheckVoiceRow(rig, VoiceB, "移除", "已停止");
        await Until(() => rig.Get<TextBlock>("WorkCount").Text == "最近任务", "停止词未清空在途任务计数");
        late.Intent("act", VoiceC);
        await Task.WhenAll(first.Plan.LateStep("set", Destination, "苏州"), peer.Plan.LateStep("set", Destination, "宁波"));
        await Until(() => late.Finished.Task.IsCompleted, "迟到意图响应未回送");
        await QuietVoice(rig, 5);
        foreach (var title in new[] { VoiceA, VoiceB, VoiceC })
            await CheckVoiceField(rig, title, title + "初始值", 0);

        string recovery = InputAt(VoiceC, "广州");
        first.Input.Emit(recovery);
        await VoiceRoute(rig, recovery, VoiceC, busy: false);
        (await VoicePlan(rig, recovery, VoiceC, 0)).Step("set", Destination, "广州");
        (await VoicePlan(rig, recovery, VoiceC, 1)).Step("done", text: "停止后账本已核对");
        await Until(() => rig.Answer == "停止后账本已核对", "停止词后同一个对话无法执行新任务");
        await CheckVoiceField(rig, VoiceC, "广州", 1);
        await QuietVoice(rig, 8);
    }

    static async Task ParallelCorrection(Rig rig)
    {
        var first = await BeginParallelVoice(rig);
        var peer = await AddVoicePeer(rig, first.Input, first.Words);
        string change = "等等，" + InputAt(VoiceB, "兰州");
        first.Input.Emit(change);
        var correction = await VoiceRoute(rig, change, VoiceB, prior: first.Words, respond: false);
        await CheckVoiceRow(rig, VoiceB, "移除", "已停止");
        await Task.WhenAll(first.Plan.LateStep("set", Destination, "苏州"), peer.Plan.LateStep("set", Destination, "宁波"));
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await CheckVoiceField(rig, VoiceB, VoiceB + "初始值", 0);
        correction.Intent("act", VoiceB);
        (await VoicePlan(rig, change, VoiceB, 0)).Step("set", Destination, "兰州");
        (await VoicePlan(rig, change, VoiceB, 1)).Step("done", text: "改口后乙窗已核对兰州");
        await Until(() => rig.Answer == "改口后乙窗已核对兰州", "改口的要求未执行完");
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await CheckVoiceField(rig, VoiceB, "兰州", 1);
        await QuietVoice(rig, 7);
    }

    static async Task RejectOtherWindowToken(Rig rig)
    {
        var first = await BeginParallelVoice(rig);
        var peer = await AddVoicePeer(rig, first.Input, first.Words);
        peer.Plan.Step("set", Destination, "宁波", token: first.Plan.WindowToken);
        await CheckVoiceRow(rig, VoiceB, "移除");
        await CheckVoiceField(rig, VoiceB, VoiceB + "初始值", 0);
        first.Plan.Step("set", Destination, "苏州");
        (await VoicePlan(rig, first.Words, VoiceA, 1)).Step("done", text: "甲窗令牌仍有效");
        await Until(() => rig.Answer == "甲窗令牌仍有效", "乙窗过期令牌影响了甲窗");
        await CheckVoiceField(rig, VoiceA, "苏州", 1);
        await QuietVoice(rig, 5);
    }

    static async Task RejectVoiceDraft(Rig rig)
    {
        var first = await BeginParallelVoice(rig);
        var peer = await AddVoicePeer(rig, first.Input, first.Words);
        var toggle = Find<Button>(rig.Bar, "ResidentInput");
        bool fallback = MatchText(toggle, "主面板");
        string aside = "窗外有人说话";
        first.Input.Emit(aside);
        var pending = await VoiceRoute(rig, aside, null, prior: first.Words, respond: false);
        Click(toggle);
        var residentEditor = Find<TextBox>(rig.Bar, "ResidentEditor");
        if (fallback)
        {
            Must(!residentEditor.IsVisible, "保护不可用时暴露了浮条编辑框");
            typingFallbacks++;
        }
        var editor = fallback ? rig.Get<TextBox>("NextInput") : residentEditor;
        string draft = InputAt(VoiceC, "password: fixture-only");
        editor.Text = draft;
        Click(fallback ? rig.Get<Button>("SendNext") : Find<Button>(rig.Bar, "ResidentSubmit"));
        Must(editor.IsVisible && editor.Text == draft, "被拒的敏感草稿丢失或编辑器关闭");
        await QuietVoice(rig, 5);
        pending.Intent("ignore");
        peer.Plan.Step("set", Destination, "宁波");
        (await VoicePlan(rig, peer.Words, VoiceB, 1)).Step("done", text: "乙窗继续完成");
        await CheckVoiceRow(rig, VoiceB, "移除", "已读回结果  乙窗继续完成");
        await CheckVoiceField(rig, VoiceB, "宁波", 1);
        await CheckVoiceField(rig, VoiceC, VoiceC + "初始值", 0);
        first.Plan.Step("set", Destination, "苏州");
        (await VoicePlan(rig, first.Words, VoiceA, 1)).Step("done", text: "拒绝草稿后甲窗仍完成");
        await Until(() => rig.Answer == "拒绝草稿后甲窗仍完成", "拒绝草稿后首任务未完成");
        await CheckVoiceField(rig, VoiceA, "苏州", 1);
        await QuietVoice(rig, 7);
    }

    static async Task StopQueuedVoiceTask(Rig rig)
    {
        var first = await BeginParallelVoice(rig);
        string words = "另外" + InputAt(VoiceA, "宁波");
        first.Input.Emit(words);
        await VoiceRoute(rig, words, VoiceA, prior: first.Words);
        var stop = await CheckVoiceRow(rig, VoiceA, "停止", "等待同一窗口");
        await QuietVoice(rig, 3);
        Click(stop);
        await CheckVoiceRow(rig, VoiceA, "移除", "已停止");
        first.Plan.Step("set", Destination, "苏州");
        (await VoicePlan(rig, first.Words, VoiceA, 1)).Step("done", text: "排队取消后首句完成");
        await Until(() => rig.Answer == "排队取消后首句完成", "停止等待项影响了持有窗口的首句");
        await CheckVoiceField(rig, VoiceA, "苏州", 1);
        await QuietVoice(rig, 4);
    }

    static async Task LiveParallelStop(Rig rig)
    {
        await rig.OpenVoiceWindows();
        var turns = StubAudio(rig, false);
        var input = await rig.Start();
        async Task<FakeTurn> Speak(int number, string words)
        {
            await Until(() => turns.Count >= number, "实时语音预备未完成");
            var turn = turns[number - 1];
            input.Pcm(true);
            input.Emit(words);
            input.Pcm(false);
            await Until(() => turn.Committed, "合成语音未提交 " + words);
            return turn;
        }
        string first = InputAt(VoiceA, "苏州");
        (await Speak(1, first)).Answer.SetResult(new SpeechDecision(first, new ListeningIntent("act", "", VoiceA)));
        var a = await VoicePlan(rig, first, VoiceA, 0);
        string second = "另外" + ChangeAt(VoiceB, "宁波");
        (await Speak(2, second)).Answer.SetResult(new SpeechDecision(second, new ListeningIntent("follow")));
        var b = await VoicePlan(rig, second, VoiceB, 0);
        await CheckVoiceRow(rig, VoiceB, "停止");

        string late = InputAt(VoiceC, "广州");
        var pending = await Speak(3, late);
        a.Step("set", Destination, "苏州");
        b.Step("set", Destination, "宁波");
        await Until(() => a.Finished.Task.IsCompleted && b.Finished.Task.IsCompleted, "两个窗口的假模型动作未送达");
        await QuietVoice(rig, 2);
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await CheckVoiceField(rig, VoiceB, VoiceB + "初始值", 0);
        input.Emit("停");
        input.Pcm(false);
        await CheckVoiceRow(rig, VoiceB, "移除", "已停止");
        pending.Answer.SetResult(new SpeechDecision(late, new ListeningIntent("act", "", VoiceC)));
        await QuietVoice(rig, 2);
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await CheckVoiceField(rig, VoiceB, VoiceB + "初始值", 0);
        await CheckVoiceField(rig, VoiceC, VoiceC + "初始值", 0);
    }

    static async Task ParallelSurfaceStop(Rig rig)
    {
        await rig.OpenVoiceWindows();
        var turns = StubAudio(rig, false);
        var input = await rig.Start();
        var first = InputAt(VoiceA, "苏州");
        input.Pcm(true);
        input.Emit(first);
        input.Pcm(false);
        await Until(() => turns[0].Committed, "首项实时语音未提交");
        turns[0].Answer.SetResult(new SpeechDecision(first,new ListeningIntent("act","",VoiceA)));
        var plan = await VoicePlan(rig, first, VoiceA, 0);

        var deferred = new TaskCompletionSource<TaskbarButtons.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pending = default;
        int icons = 0, fallback = 0;
        rig.Panel.AppPlatform = new PanelUI.ApplicationPlatform
        {
            Verify = () => { },
            Icon = (name, token, tray) =>
            {
                ++icons;
                pending = token;
                return deferred.Task;
            },
            Launch = (name, token) => { ++fallback; throw new Exception(); },
            Minimized = name => { ++fallback; throw new Exception(); }
        };
        rig.Panel.TextDecision = (_,__,___,____,_____) => Task.FromResult(new ListeningIntent("act","","任务栏"));
        rig.Get<TextBox>("NextInput").Text = "打开任务栏上的微信";
        Click(rig.Get<Button>("SendNext"));
        try
        {
            await Until(() => icons == 1 && pending.CanBeCanceled, "并行图标定位没有开始");
            input.Pcm(true);
            await Until(() => pending.IsCancellationRequested, "起音尚未封锁并行投递");
            input.Emit("停");
            input.Pcm(false);
            await Until(() => rig.RoomState == "已停止操作", "并行停止未生效");
        }
        finally { deferred.TrySetResult(TaskbarButtons.Result.Unavailable); }
        await plan.LateStep("set",Destination,"苏州");
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await QuietVoice(rig,1);
        Must(icons == 1 && fallback == 0, "改口后走了备用图标路径");
    }

    static async Task LiveVoiceCorrection(Rig rig, bool finalCorrection, bool emptyFinal = false)
    {
        await rig.OpenVoiceWindows();
        var turns = StubAudio(rig, false);
        rig.Panel.ListenDecision = Planner.DecideSpeech;
        var input = await rig.Start();
        async Task<Exchange> StartLive(int number, string title, string words)
        {
            await Until(() => turns.Count >= number, "准备实时语音");
            var turn = turns[number - 1];
            input.Pcm(true);
            input.Emit(words);
            input.Pcm(false);
            await Until(() => turn.Committed, "提交实时语音");
            turn.Answer.SetResult(new SpeechDecision(words, new ListeningIntent("act", "", title)));
            return await VoicePlan(rig, words, title, 0);
        }
        string first = InputAt(VoiceA, "苏州");
        var a = await StartLive(1, VoiceA, first);
        var b = await StartLive(2, VoiceB, "另外" + InputAt(VoiceB, "宁波"));
        await CheckVoiceRow(rig, VoiceB, "停止");
        await Until(() => turns.Count == 3, "准备改口实时会话");
        var live = turns[2];
        string preview = "不是" + VoiceA + "，换到" + VoiceC;
        string change = preview + "把目的地改成兰州";
        string conflicting = "另外" + ChangeAt(VoiceC, "广州");
        input.Pcm(true);
        if (finalCorrection) input.Partial(preview);
        else live.Preview(preview);
        await Until(() => rig.RoomState == "已暂停下一步", "改口预览应暂缓窗口操作");
        a.Step("set", Destination, "苏州");
        b.Step("set", Destination, "宁波");
        await Until(() => a.Finished.Task.IsCompleted && b.Finished.Task.IsCompleted, "预览期间两个旧动作已返回");
        await QuietVoice(rig, 2);
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await CheckVoiceField(rig, VoiceB, VoiceB + "初始值", 0);
        if (!emptyFinal) input.Emit(finalCorrection ? change : conflicting);
        input.Pcm(false);
        await Until(() => live.Committed, "实时改口终稿");
        live.Answer.SetResult(emptyFinal ? new SpeechDecision("", new ListeningIntent("ignore")) :
            new SpeechDecision(conflicting, new ListeningIntent("act", "", VoiceC)));
        await CheckVoiceRow(rig, VoiceB, "移除", "已停止");
        if (finalCorrection)
        {
            await VoiceRoute(rig, change, VoiceC, prior: first);
            (await VoicePlan(rig, change, VoiceC, 0)).Step("set", Destination, "兰州");
            (await VoicePlan(rig, change, VoiceC, 1)).Step("done", text: "改口后账本已核对");
            await Until(() => rig.Answer == "改口后账本已核对", "改口回读");
        }
        else
            await Until(() => rig.Get<TextBlock>("WorkCount").Text == "最近任务", "终稿与改口预览冲突时应停止");
        await CheckVoiceField(rig, VoiceA, VoiceA + "初始值", 0);
        await CheckVoiceField(rig, VoiceB, VoiceB + "初始值", 0);
        await CheckVoiceField(rig, VoiceC, finalCorrection ? "兰州" : VoiceC + "初始值", finalCorrection ? 1 : 0);
        await QuietVoice(rig, finalCorrection ? 5 : 2);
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

        internal async Task OpenVoiceWindows()
        {
            using var self = Process.GetCurrentProcess();
            string executable = self.MainModule.FileName;
            string ledger = Path.Combine(root, "ListeningLedgerFixture.exe");
            File.Copy(executable, ledger);
            async Task<Target[]> Spawn(string path, string mode, params string[] titles)
            {
                var child = Process.Start(new ProcessStartInfo(path, mode) { UseShellExecute = false });
                practices.Add(child);
                Target[] windows = Array.Empty<Target>();
                await Until(() =>
                {
                    windows = Native.List(child.Id).Where(t => titles.Contains(t.Title)).ToArray();
                    return windows.Length == titles.Length;
                }, "隔离桌面未出现预期练习窗口 " + string.Join("、", titles));
                foreach (var window in windows) window.Check();
                return windows;
            }
            var pair = await Spawn(executable, "--voice-windows", VoiceA, VoiceB);
            var separate = (await Spawn(ledger, "--voice-ledger", VoiceC)).Single();
            Must(pair[0].H != pair[1].H && pair[0].Pid == pair[1].Pid && pair[0].Exe == pair[1].Exe &&
                separate.Pid != pair[0].Pid && separate.Exe != pair[0].Exe, "练习窗没有同进程与跨程序的真实窗口身份");
            Candidates.AddRange(pair.Concat(new[] { separate }).OrderBy(t => t.Title == VoiceA ? 0 : 1));
            Picker.SelectedItem = null;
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
        internal void Signal(int level) => Meter.Report(level);
        internal void Partial(string text) => Meter.Hypothesis?.Invoke(text);
        internal void Pcm(bool voice, bool weak = false)
        {
            var samples = new byte[640 * (voice ? 12 : 30)];
            if (voice && weak)
            {
                for (int i = 0; i < samples.Length; i += 2)
                {
                    int sample = (int)Math.Round(40 * Math.Sin(Math.PI * i / 32));
                    samples[i] = unchecked((byte)sample);
                    samples[i + 1] = unchecked((byte)(sample >> 8));
                }
            }
            else if (voice)
            {
                for (int i = 1; i < samples.Length; i += 2) samples[i] = 18;
            }
            Meter.Pcm(samples,0,samples.Length);
        }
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

        internal void Step(string op, string name = null, string text = "", string token = null)
        {
            int id = name == null ? 0 : (int)Rows.Single(row =>
                Equals(row["name"], name) && Equals(row["op"], op == "guide" ? "press" : op) && Equals(row["background"], true))["id"];
            SetReply(new { op, id, text, token = token ?? WindowToken });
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
    internal Target TestHint => room?.Hint;
    internal bool TestHolding => room?.Holding == true;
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
