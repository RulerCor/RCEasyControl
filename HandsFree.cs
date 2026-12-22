using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

sealed partial class PanelUI
{
    sealed class VoiceRoom
    {
        internal Target Target;
        internal ModelOptions Model;
        internal int Scope;
        internal bool Routine, Muted, Starting, Listening, Automatic, WindowApproved, Clarifying;
        internal Target RequestedFocus;
        internal volatile bool Locked, Online;
        TaskCompletionSource<bool> direction;
        internal bool Holding => Volatile.Read(ref direction) != null;
        internal void Hold()
        {
            if (!Holding) Volatile.Write(ref direction,
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        internal void Release(bool proceed)
        {
            Interlocked.Exchange(ref direction, null)?.TrySetResult(proceed);
        }
        internal async Task WaitForDirection(CancellationToken token)
        {
            // No polling or audio on the control thread. The final dispatch also rechecks Holding.
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var pending = Volatile.Read(ref direction);
                if (pending == null) return;
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => cancelled.TrySetResult(false)))
                {
                    var ready = await Task.WhenAny(pending.Task, cancelled.Task).ConfigureAwait(false);
                    if (!await ready.ConfigureAwait(false)) throw new OperationCanceledException(token);
                }
            }
        }
        internal string State, Detail, Tail = "";
        internal long LastSegment, LastTargetCheck, LastVoiceLevel;
        internal int Generation, Turn, Errors;
        internal int Limit, RequestsStarted;
        internal long StartedAt;
        internal bool AtLimit => Limit > 0 && Volatile.Read(ref RequestsStarted) >= Limit;
        internal void ReserveRequest()
        {
            for (;;)
            {
                int count = Volatile.Read(ref RequestsStarted);
                if (Limit > 0 && count >= Limit)
                    throw new InvalidOperationException("已达到本次对话的请求上限。请核对已完成的步骤。");
                if (Interlocked.CompareExchange(ref RequestsStarted,count + 1,count) == count) return;
            }
        }
        internal readonly List<string> Requests = new List<string>();
        internal readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
        internal CancellationTokenSource Deciding;
        internal ResidentBar Bar;
        internal OpenListening Microphone;
        internal DispatcherTimer Timer;
        internal Task Releasing = Task.CompletedTask;
        internal Task Active;
        internal string ActiveText;
        internal string[] Follow;
    }
    volatile VoiceRoom room;
    bool KeepsVoiceRunning => room is VoiceRoom active && active.Online && !active.Muted;
    bool IsDictating => voiceCancel != null;
    bool handsFreeTurn;
    static Task previousRelease = Task.CompletedTask;
    static PanelUI releasingRoom;
    static bool OtherRecording => recording != null && recording != releasingRoom;
    static async Task FinishRelease(PanelUI panel, Task completion)
    {
        previousRelease = completion;
        releasingRoom = panel;
        await completion;
        if (previousRelease != completion || releasingRoom != panel) return;
        if (recording == panel && panel.room == null) recording = null;
        if (!panel.practiceOnly && panel.room == null) ReleaseHiddenVoice();
        releasingRoom = null;
    }
    internal Func<string, PilotVoice.IContinuousRecognitionSession> OpenRoomInput = PilotVoice.OpenContinuous;
    internal Func<ModelOptions, string, string[], bool, CancellationToken, Task<ListeningIntent>> ListenDecision = Planner.DecideSpeech;

    bool RoomMatches(VoiceRoom r)
    {
        if (room != r || closingPanel || r == null || r.Locked || !r.Online || r.Target != picker.SelectedItem ||
            r.Scope != TurnRoute || !Is("Strict") || Guided || r.Lifetime.IsCancellationRequested)
            return false;
        var p = prefs.Options();
        return p.Url == r.Model.Url && p.Responses == r.Model.Responses && p.Mode == r.Model.Mode &&
            p.Model == r.Model.Model && p.Key == r.Model.Key && p.Directions == r.Model.Directions;
    }
    void OfferListening()
    {
        if (room != null) { Stop("已结束持续对话。"); return; }
        if (!ConsumerMode || InSheet || working || voiceCancel != null || selecting || installingVoice) return;
        if (!ModelReady) { OpenModelSetup(); return; }
        bool automatic = AutomaticContext;
        var selected = picker.SelectedItem as Target;
        var target = automatic ? null : selected;
        if (Muted) { Status("麦克风已在托盘静音。请先取消静音。", true); return; }
        if (OtherRecording || liveCancel != null || liveAuthorizing || flow != null || lesson != null)
        {
            Status("请先结束正在使用的语音或讲解。", true);
            return;
        }
        if (target != null && !TargetStillAvailable(target)) { Status("这个应用已关闭或最小化。", true); return; }
        var options = prefs.Options();
        var destination = Planner.Endpoint(options).GetLeftPart(UriPartial.Authority);
        bool picture = Is("Picture");
        int[] limits = { 0, 20, 50, 100, 200 };
        var budget = new ComboBox
        {
            ItemsSource = new[] { "不限次数", "20 次", "50 次", "100 次", "200 次" },
            SelectedIndex = 0, Height = 39, Width = 145
        };
        AutomationProperties.SetAutomationId(budget, "ListeningBudget");
        AutomationProperties.SetName(budget, "本次对话的模型请求上限");
        BeginSheet("开始持续对话？", "开启麦克风并开始", () =>
        {
            if (selected != picker.SelectedItem || target != null && !TargetStillAvailable(target) || OtherRecording || Muted ||
                picture != Is("Picture") || liveCancel != null || !ModelReady)
            {
                Dismiss();
                Status("连接或窗口已变化，请重新开始。", true);
                return;
            }
            Dismiss();
            if (automatic && selected != null) picker.SelectedItem = null;
            StartRoom(target, options, true, limits[Math.Max(0, budget.SelectedIndex)]);
        });
        if (target != null) Line(target.ToString(), true);
        Line("麦克风会保持开启。说“停止”只取消当前任务，说“结束对话”关闭麦克风。连按两次 Esc 停止全部任务。");
        Line("本机转写，原始录音不上传。每段文字和最近三条要求会交给模型判断，可能包括旁人的话。");
        Line(ModelCatalog.ModelName(options.Model) + "  ·  " + destination, true);
        if (automatic) Line("需要查看应用时，会先问你。模型服务可能收费。");
        else Line("仅处理这个应用。需要时会把控件名称" + (picture ? "、画面和识别文字" : "") +
            (string.IsNullOrWhiteSpace(options.Directions) ? "" : "、任务偏好") + "交给模型，可能收费。");
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        DockPanel.SetDock(budget, Dock.Right);
        row.Children.Add(budget);
        row.Children.Add(new TextBlock { Text = "本次请求上限", VerticalAlignment = VerticalAlignment.Center });
        var limitButton = new Button { Content = "限制本次用量", Style = (Style)W.FindResource("Ghost"),
            Foreground = ColorOf("Link"), HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "默认不限次数。语音判断和每轮规划各计一次，达到上限后结束对话。" };
        AutomationProperties.SetAutomationId(limitButton,"ShowBudget");
        limitButton.Click += (s,e) => { limitButton.Visibility = Visibility.Collapsed; row.Visibility = Visibility.Visible; budget.Focus(); };
        row.Visibility = Visibility.Collapsed;
        Body.Children.Add(limitButton);
        Body.Children.Add(row);
        if (!automatic)
            Line("常规查询可直接完成，只填写空白查询栏。覆盖文字和其他改动仍会询问。");
    }
    void StartRoom(Target target, ModelOptions options, bool routine, int requestLimit)
    {
        if (room != null || OtherRecording || closingPanel) return;
        if (companion?.IsVisible == true) HideCompanion();
        ForgetRunGrant();
        ClearFollowup();
        HideResult();
        R("Silent").IsChecked = true;
        Visible("Access", false);
        var r = room = new VoiceRoom
        {
            Target = target, Automatic = target == null, WindowApproved = target != null,
            Model = options, Routine = routine, Scope = TurnRoute, Online = true, Releasing = previousRelease,
            StartedAt = stopwatch.ElapsedMilliseconds, Limit = requestLimit
        };
        releasingRoom = null;
        recording = this;
        try
        {
            int slot = ReserveIndicator();
            r.Bar = new ResidentBar(W, () =>
            {
                if (room != r) return;
                if (r.Muted) _ = ResumeRoom(r); else MuteRoom(r);
            }, () =>
            {
                if (room == r) Stop("持续对话已结束。已发出的操作无法撤回。");
            }, () =>
            {
                if (room != r || practiceOnly) return;
                if (InSheet) RevealReview();
                else RevealPanel();
            }, text =>
            {
                return RoomMatches(r) && !InSheet && HandleRoomPhrase(r, text, typed: true);
            }, slot: slot, interrupt: () =>
            {
                if (room == r && r.Online) RoomCommand(r, "stop");
            });
            r.Bar.Show(target == null ? "当前应用" : IndicatorTarget(target), !motion);
            r.Timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(80) };
            r.Timer.Tick += (s, e) => MonitorRoom(r);
            r.Timer.Start();
            if (!practiceOnly)
            {
                SystemEvents.SessionSwitch += OnRoomSessionChanged;
                SystemEvents.PowerModeChanged += OnRoomPowerChanged;
            }
            poll.Start();
            UpdateRoomControls();
            _ = ResumeRoom(r);
        }
        catch
        {
            EndRoom();
            Status("无法显示持续对话浮窗，已停止收音。",true);
        }
    }
    void OnRoomSessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.SessionLogoff ||
            e.Reason == SessionSwitchReason.ConsoleDisconnect || e.Reason == SessionSwitchReason.RemoteDisconnect)
            InterruptRoom();
    }
    void OnRoomPowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) InterruptRoom();
    }
    void InterruptRoom()
    {
        var r = room;
        if (r == null) return;
        r.Locked = true;
        W.Dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)(() =>
        {
            if (room == r) Stop("Windows 会话已中断，已结束对话。");
        }));
    }
    void UpdateRoomControls()
    {
        if (!ConsumerMode) return;
        bool active = room != null;
        B("HandsFree").Content = active ? "结束对话" : "持续对话";
        B("HandsFree").SetResourceReference(Control.ForegroundProperty, active ? "Error" : "Link");
        B("HandsFree").SetResourceReference(Control.BackgroundProperty, "Muted");
        B("HandsFree").IsEnabled = active || !working;
        AutomationProperties.SetName(B("HandsFree"), active ? "结束持续对话" : "开始持续对话");
        foreach (string key in new[] { "ModelChoice","Companion","Mic","Settings","Quick","MiniQuick","More","Connect","Read","Library","TargetDrag","Route" })
            B(key).IsEnabled = !active && !working && !InSheet;
        B("Parallel").IsEnabled = !InSheet;
        picker.IsEnabled = !active && !working;
        if (active) Visible("Access", false);
        Adapt();
    }
    void RoomMessage(VoiceRoom r, string state, string detail, bool review = false)
    {
        if (room != r || r == null || !r.Online) return;
        if (r.Muted && !working && !review) state = "已静音";
        r.State = state;
        r.Detail = detail ?? "";
        try
        {
            bool interruptible = r.Tail.Length > 0 && (r.Deciding != null || state == "还在听");
            r.Bar.Update(state, (prefs.PrivateBubbles || prefs.HideBubbles) && !review && !r.Starting && r.Detail.Length > 0 ?
                (working ? "正在处理任务" : "打开主面板查看详情") : r.Detail, r.Muted || !r.Listening, working, review, interruptible);
        }
        catch { Stop("浮窗显示异常，已停止对话。"); }
    }
    void MonitorRoom(VoiceRoom r)
    {
        if (room != r || !r.Online) return;
        long now = stopwatch.ElapsedMilliseconds;
        if (r.Automatic && r.Target != null && !working && !InSheet && r.Active == null &&
            r.Deciding == null && now - r.LastTargetCheck >= 650 && !TargetStillAvailable(r.Target))
        {
            r.WindowApproved = false;
            r.Requests.Clear();
            r.Follow = null;
            r.Target = null;
            picker.SelectedItem = null;
            r.Bar.Retarget("当前应用");
            RoomMessage(r,"正在听","上一个应用已关闭或最小化。可以继续说话。");
        }
        if (!RoomMatches(r) || r.Target != null && now - r.LastTargetCheck >= 650 && !TargetStillAvailable(r.Target))
        {
            Stop("目标或权限已变化，持续对话已结束。");
            return;
        }
        if (now - r.LastTargetCheck >= 650) r.LastTargetCheck = now;
        if (r.AtLimit && !working && r.Deciding == null && r.Active == null)
        {
            Stop("已达到本次请求上限，持续对话已结束。");
            return;
        }
        r.Bar?.Usage((now - r.StartedAt) / 1000, Volatile.Read(ref r.RequestsStarted), r.Limit);
        if (Muted && !r.Muted) MuteRoom(r);
        if (r.Microphone != null && !r.Muted && r.Listening)
        {
            var level = r.Microphone.Meter.TakePeak();
            if (level > 12) r.LastVoiceLevel = now;
            try { r.Bar.Level(level); }
            catch { Stop("浮窗显示异常，持续对话已结束。"); return; }
            if (!working && !InSheet && motion) pulse?.Level(level);
        }
        if (r.Tail.Length > 0 && r.Deciding == null && now - r.LastSegment > 9000)
        {
            r.Tail = "";
            if (r.Holding && working && handsFreeTurn) current?.Cancel();
            r.Release(false);
            RoomMessage(r,"正在听","刚才没听完整，可以重新说。");
        }
    }
    async Task ResumeRoom(VoiceRoom r)
    {
        if (!RoomMatches(r) || r.Starting || r.Microphone != null) return;
        if (Muted || recording != null && recording != this)
        {
            r.Muted = true;
            RoomMessage(r,"已静音",Muted ? "请先取消托盘静音。" : "有其他任务在收音。");
            return;
        }
        recording = this;
        r.Starting = true;
        r.Muted = false;
        var sequence = ++r.Generation;
        bool Current() => RoomMatches(r) && sequence == r.Generation && !r.Muted && !Muted;
        void Report(Action action)
        {
            if (!W.Dispatcher.HasShutdownStarted)
                W.Dispatcher.BeginInvoke((Action)(() => { if (Current()) action(); }), DispatcherPriority.Normal);
        }
        try
        {
            RoomMessage(r,"准备收音","正在启动本机语音识别。");
            await r.Releasing;
            if (!Current()) return;
            await QuietForInputAsync();
            if (!Current()) return;
            var microphone = r.Microphone = new OpenListening(prefs.Voice, OpenRoomInput, () => Report(() =>
            {
                r.Listening = true;
                r.Starting = false;
                Status("持续对话已开启。说“结束对话”或连按两次 Esc 退出。");
                if (!working) SetMoment(Pulse.Stage.Listening, "持续对话已开启。可以随时说话。");
                RoomMessage(r,"正在听","");
                if (!practiceOnly && W.IsActive && !working && !InSheet && !r.Muted && W.IsVisible)
                    W.WindowState = WindowState.Minimized;
            }), text => Report(() => HandleRoomPhrase(r,text)));
            await microphone.Completion;
            if (Current()) throw new InvalidOperationException();
        }
        catch
        {
            if (!Current()) return;
            MuteRoom(r);
            if (!practiceOnly && W.WindowState == WindowState.Minimized) RevealPanel();
            const string fallback = "暂时无法收音。可以继续打字，或检查麦克风和本机语音。";
            RoomMessage(r,"已静音",fallback);
            if (!working && !InSheet)
            {
                BeginSheet("暂时无法收音", "继续打字", () => { Dismiss(); input.Focus(); });
                Visible("Decline", false);
                Line(fallback);
                LinkRow("检查语音输入", "结束本次收音并打开语音选项", () => _ = OpenFeature("voice"), "RepairInput");
            }
        }
    }
    static async Task ReleaseRoomInput(OpenListening microphone)
    {
        if (microphone == null) return;
        microphone.Dispose();
        try { await microphone.Completion; } catch { }
    }
    void CancelHearing(VoiceRoom r)
    {
        ++r.Generation;
        r.Muted = true;
        r.Starting = r.Listening = false;
        var mic = r.Microphone;
        r.Microphone = null;
        if (mic != null) r.Releasing = ReleaseRoomInput(mic);
        ++r.Turn;
        r.Tail = "";
        r.Deciding?.Cancel();
        r.Deciding = null;
        if (r.Holding && working && handsFreeTurn) current?.Cancel();
        r.Release(false);
    }
    void MuteRoom(VoiceRoom r)
    {
        if (room != r || r.Muted) return;
        CancelHearing(r);
        RoomMessage(r, "已静音", "可以继续打字。点「恢复收音」继续说。");
        if (!working)
        {
            Status("已暂停收音。");
            SetMoment(Pulse.Stage.Paused,"已静音。点浮窗的「恢复收音」继续说。");
        }
    }
    void EndRoom()
    {
        var r = room;
        if (r == null) return;
        room = null;
        r.Online = false;
        r.Timer?.Stop();
        CancelHearing(r);
        r.Lifetime.Cancel();
        r.Lifetime.Dispose();
        r.Requests.Clear();
        r.Follow = null;
        r.ActiveText = null;
        if (!practiceOnly)
        {
            try { SystemEvents.SessionSwitch -= OnRoomSessionChanged; } catch { }
            try { SystemEvents.PowerModeChanged -= OnRoomPowerChanged; } catch { }
        }
        try { r.Bar?.Dispose(); } catch { }
        indicatorSlot = -1;
        if (recording == this) _ = FinishRelease(this, r.Releasing);
        if (!closingPanel) UpdateRoomControls();
        handsFreeTurn = false;
    }
    // Emergency controls stay local, including when the model or network has stalled.
    static string Emergency(string words)
    {
        string command = words.Trim().TrimEnd('。', '！', '!', '.', '，', ',').ToLowerInvariant();
        foreach (var prefix in new[] { "麻烦你", "麻烦", "请你", "请", "please " })
            if (command.StartsWith(prefix, StringComparison.Ordinal)) { command = command.Substring(prefix.Length).TrimStart(); break; }
        switch (command)
        {
            case "结束对话": case "关闭麦克风": case "停止收音": case "停止聆听":
            case "stop listening": case "end session": return "end";
            case "静音": case "暂停收音": case "mute": return "mute";
            case "停止": case "停一下": case "别动": case "先停一下": case "停下": case "取消操作":
            case "stop": case "stop now": return "stop";
            default: return "";
        }
    }
    void RoomCommand(VoiceRoom r, string command)
    {
        if (command == "end")
        {
            Stop("已结束持续对话。");
            return;
        }
        if (command == "mute") { MuteRoom(r); return; }
        ++r.Turn;
        r.Deciding?.Cancel();
        r.Deciding = null;
        r.Tail = "";
        r.Requests.Clear();
        r.Follow = null;
        if (working && handsFreeTurn) current?.Cancel();
        if (!working && InSheet) Dismiss();
        r.Release(false);
        RoomMessage(r,"已停止操作",r.Muted ? "已停止操作。可以继续打字。" : "仍在听。说“结束对话”可退出。");
    }
    bool HandleRoomPhrase(VoiceRoom r, string segment, bool typed = false)
    {
        if (!RoomMatches(r) || !typed && (r.Muted || !r.Listening || Muted) || string.IsNullOrWhiteSpace(segment)) return false;
        string emergency = Emergency(segment);
        if (emergency.Length != 0) { RoomCommand(r,emergency); return true; }
        if (r.AtLimit)
        {
            RoomMessage(r, "已到请求上限", "本轮完成后自动结束。");
            return false;
        }
        if (InSheet)
        {
            if (chooseByName != null)
            {
                bool resolved = chooseByName(segment);
                if (!resolved) RoomMessage(r, "需要确认应用", "说名称或序号，例如“第二个”。",true);
                return resolved;
            }
            RoomMessage(r,"等你确认","请在主面板核对。语音不会代替你的确认。",true);
            return false;
        }
        if (working && handsFreeTurn) r.Hold();
        string words = segment.Trim();
        long now = stopwatch.ElapsedMilliseconds;
        if (!typed && r.Tail.Length > 0 && now - r.LastSegment < 9000)
            words = r.Tail + " " + words;
        r.LastSegment = now;
        ++r.Turn;
        r.Deciding?.Cancel();
        r.Deciding = null;
        r.Tail = "";
        if (words.Length > (typed ? 8000 : 1600) || prefs.ContainsSavedKey(words) || !CompanionContext.PlainText(words, r.Model.Key))
        {
            if (r.Holding && working) current?.Cancel();
            r.Release(false);
            RoomMessage(r,"未发送","这段话太长或含有敏感内容，请换一种说法。");
            return false;
        }
        if (r.Automatic) r.RequestedFocus = SafeFocus();
        if (typed && !r.Automatic)
        {
            _ = RunRoomTask(r, r.Turn, words, false, false);
            return true;
        }
        r.Tail = words;
        _ = JudgeRoom(r, r.Turn, words, typed);
        return true;
    }
    async Task JudgeRoom(VoiceRoom r, int turn, string words, bool typed)
    {
        using var query = r.Deciding = CancellationTokenSource.CreateLinkedTokenSource(r.Lifetime.Token);
        bool Valid() => room == r && turn == r.Turn && RoomMatches(r) && !query.IsCancellationRequested && (typed || !r.Muted && !Muted);
        try
        {
            RoomMessage(r,"听到了",words);
            // Merge closely spaced final ASR segments, never send unstable partial text.
            if (!typed) await Task.Delay(150, query.Token);
            if (!Valid() || InSheet) return;
            var prior = r.Requests.ToList();
            if (r.ActiveText != null && r.ActiveText.Length <= 320) prior.Add(r.ActiveText);
            if (prior.Count > 3) prior.RemoveAt(0);
            r.ReserveRequest();
            var decision = await (typed ? TextDecision : ListenDecision)(r.Model, words, prior.ToArray(), working, query.Token);
            if (!Valid()) return;
            r.Tail = "";
            r.Errors = 0;
            if (decision.Kind == "end" || decision.Kind == "stop" || decision.Kind == "mute")
            {
                RoomCommand(r,decision.Kind);
                return;
            }
            if (InSheet) { RoomMessage(r,"等你确认","请在主面板核对。",true); return; }
            if (decision.Kind == "feature")
            {
                if (working) { r.Release(true); RoomMessage(r, "正在处理", "这一步完成后再打开设置。"); return; }
                r.Deciding = null;
                await OpenFeature(decision.Text);
                return;
            }
            if (decision.Kind == "wait")
            {
                r.Tail = words;
                r.LastSegment = stopwatch.ElapsedMilliseconds;
                RoomMessage(r,"还在听","可以接着说。");
                return;
            }
            if (decision.Kind == "ignore")
            {
                r.Release(true);
                RoomMessage(r,working ? "正在处理" : "正在听", working ? "可以随时打断。" : "");
                return;
            }
            if (decision.Kind == "ask" || decision.Kind == "answer")
            {
                if (decision.Kind == "ask" && r.Holding && working) current?.Cancel();
                r.Release(decision.Kind != "ask");
                r.Clarifying = decision.Kind == "ask" && words.Length <= 320;
                if (r.Clarifying) RememberRoomText(r,words);
                string title = decision.Kind == "ask" ? "想再确认一下" : "模型回复";
                if (!working) Answer(title, decision.Text, false, decision.Kind == "ask");
                RoomMessage(r,title,decision.Text);
                return;
            }
            if (decision.Kind != "guide" && decision.Kind != "act" && decision.Kind != "follow")
                throw new InvalidOperationException();
            // A second segment can still change the interpretation before work begins.
            long deadline = stopwatch.ElapsedMilliseconds + 950;
            while (!typed && r.LastVoiceLevel > 0 && stopwatch.ElapsedMilliseconds - r.LastVoiceLevel < 180)
            {
                if (stopwatch.ElapsedMilliseconds >= deadline)
                {
                    r.Tail = words;
                    r.LastSegment = stopwatch.ElapsedMilliseconds;
                    RoomMessage(r,"还在听","听完这一句再开始。");
                    return;
                }
                await Task.Delay(45,query.Token);
                if (!Valid() || InSheet) return;
            }
            r.Deciding = null;
            await RunRoomTask(r,turn,words,decision.Kind == "guide",decision.Kind == "follow", decision.App, decision.NeedsImage);
        }
        catch (OperationCanceledException) when (!Valid()) { }
        catch
        {
            if (!Valid()) return;
            r.Tail = "";
            if (r.Holding && working) current?.Cancel();
            r.Release(false);
            r.Deciding = null;
            if (++r.Errors >= 2)
            {
                MuteRoom(r);
                Status("连续两次无法判断语音，已静音。请检查模型连接。",true);
            }
            else RoomMessage(r,"这句没处理","无法得到有效回复，没有开始新任务。");
        }
        finally
        {
            if (r.Deciding == query)
            {
                r.Deciding = null;
                if (r.Holding && (r.Tail.Length == 0 || InSheet))
                {
                    if (working) current?.Cancel();
                    r.Release(false);
                }
            }
        }
    }
    static void RememberRoomText(VoiceRoom r, string text)
    {
        if (text.Length > 320 || !CompanionContext.PlainText(text,r.Model.Key)) return;
        if (r.Requests.Count == 3) r.Requests.RemoveAt(0);
        if (r.Requests.LastOrDefault() != text) r.Requests.Add(text);
    }
    async Task RunRoomTask(VoiceRoom r, int turn, string text, bool guide, bool follow, string app = "", bool needsImage = false)
    {
        bool Valid() => turn == r.Turn && RoomMatches(r) && !InSheet;
        if (!Valid()) return;
        try
        {
            if (follow && r.ActiveText != null) RememberRoomText(r,r.ActiveText);
            if (working || r.Active != null)
            {
                var earlier = r.Active;
                if (earlier == null || !handsFreeTurn) { RoomMessage(r, "请稍候", "当前任务结束后再试。"); return; }
                var interrupted = task;
                current?.Cancel();
                r.Release(false);
                await earlier;
                if (!Valid()) return;
                if (interrupted?.StopWarning != null || statusProblem)
                {
                    r.Requests.Clear();
                    RoomMessage(r,"先核对上一步","动作可能已送达，需要你确认结果后再继续。");
                    return;
                }
                if (working) return;
            }
            r.Release(false);
            if (r.Automatic)
            {
                var focus = r.RequestedFocus;
                var keep = (follow || FollowPoint.Parse(text) != FollowPoint.Request.None) ? r.Target : null;
                var choice = await Task.Run(() => ResolveRequest(text, app, focus, keep));
                if (!Valid()) return;
                if (choice.Match == null)
                {
                    r.Requests.Clear();
                    RoomMessage(r, "需要确认应用", choice.Message);
                    if (choice.Choices?.Length > 1)
                    {
                        OfferAlternatives(choice, candidate =>
                        {
                            if (!Valid()) return;
                            r.RequestedFocus = candidate;
                            _ = RunRoomTask(r,turn,text,guide,false,app,needsImage);
                        });
                        if (InSheet) RoomMessage(r,"需要确认应用","说出名称或序号，例如“第二个”。",true);
                    }
                    return;
                }
                if (!SameAppWindow(r.Target, choice.Match))
                {
                    if (!TargetStillAvailable(choice.Match)) { RoomMessage(r,"应用已关闭","请还原它再试。"); return; }
                    r.WindowApproved = false;
                    if (!(r.Target == null && r.Clarifying && follow))
                    {
                        r.Requests.Clear();
                        follow = false;
                    }
                    r.Follow = null;
                    BindAutomatic(choice.Match);
                    r.Target = picker.SelectedItem as Target;
                    r.Bar.Retarget(IndicatorTarget(r.Target));
                    if (!Valid()) return;
                }
            }
            if (!TargetStillAvailable(r.Target)) { Stop("目标窗口已不可用，已结束持续对话。"); return; }
            r.Clarifying = false;
            if (!follow) r.Requests.Clear();
            else if (r.Requests.Count == 0)
            {
                RoomMessage(r,"请再说一遍","没有可接续的任务，请说出完整要求。");
                return;
            }
            r.Follow = r.Requests.Select(x => "原话，仅供理解指代，不要重复执行\n" + x).ToArray();
            r.ActiveText = text;
            handsFreeTurn = true;
            RoomMessage(r,guide ? "正在找位置" : "准备操作",text);
            var pendingTask = r.Active = Local(false,false,text,guide,fromRoom:true,startVisual:needsImage);
            try
            {
                await pendingTask;
                if (Valid() && !statusProblem && !string.IsNullOrEmpty(Get<TextBox>("AnswerText").Text))
                    RememberRoomText(r,text);
            }
            finally
            {
                if (room == r && r.Active == pendingTask)
                {
                    r.Active = null;
                    r.ActiveText = null;
                    r.Follow = null;
                    handsFreeTurn = false;
                    if (!working && !hasAnswer && r.Listening)
                    {
                        SetMoment(Pulse.Stage.Listening, "持续对话已开启。可以随时说话。");
                        if (turn == r.Turn && r.Deciding == null)
                            RoomMessage(r, "正在听", "上一步已取消。可以继续说。");
                    }
                }
            }
        }
        catch
        {
            if (room == r) Stop("持续对话已停止。请核对窗口中的内容。");
        }
    }
    bool RoomGrant(Session scope, Review request)
    {
        var r = room;
        if (!handsFreeTurn || r == null || !request.ModelAccess) return false;
        if (!RoomMatches(r) || r.Target != scope.Target || !scope.IsValid() || !scope.BackgroundFirst ||
            scope.Picture != Is("Picture") || scope.Ocr != Is("Ocr") || scope.Points != Is("Points"))
            throw new OperationCanceledException();
        if (!r.WindowApproved) return false;
        request.AllowRoutine = r.Routine && request.CanOfferRoutine;
        return true;
    }
}
