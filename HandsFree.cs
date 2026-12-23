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
        internal bool Muted, Starting, Listening, Automatic, Clarifying;
        internal bool Listened, TriedBackup, LimitNotified;
        internal bool LoggedPcm, LoggedSignal, WarnedQuiet, HeardOnset, DetailIsContent, Reviewing;
        internal long SignalUntil;
        internal int PeakSinceReady;
        internal VoiceProgress Progress;
        internal Pulse.Stage? Activity;
        internal int Restarts;
        internal long LastReady;
        internal string BackupLanguage;
        internal Target RequestedFocus, EarlyFocus, Hint;
        internal string HintName = "", Hypothesis = "";
        internal Task<Target[]> EarlyCandidates;
        internal SpeechIntake Intake;
        internal SpeechRoute AudioProvider;
        internal SpeechAudioState? DisplayedAudio;
        internal int AudioEpoch;
        int speechBlock;
        internal bool NewSpeech => Volatile.Read(ref speechBlock) != 0;
        // A shell query can still be resolving an icon or launcher when the
        // microphone detects new speech. Cover every window sharing this room.
        readonly HashSet<CancellationTokenSource> surfaces = new HashSet<CancellationTokenSource>();
        internal void TrackSurface(CancellationTokenSource pending)
        {
            lock (surfaces) surfaces.Add(pending);
            if (Holding) pending.Cancel();
        }
        internal void ForgetSurface(CancellationTokenSource pending)
        {
            lock (surfaces) surfaces.Remove(pending);
        }
        internal void BlockSpeech(int id)
        {
            Interlocked.Exchange(ref speechBlock, id);
            Hold();
            CancellationTokenSource[] pending;
            lock (surfaces)
            {
                if (surfaces.Count == 0) return;
                pending = surfaces.ToArray();
            }
            // Callbacks can dispose a completed request. Never run them under the lock.
            foreach (var item in pending)
                try { item.Cancel(); }
                catch (ObjectDisposedException) { }
        }
        internal void EndSpeech(int id) => Interlocked.CompareExchange(ref speechBlock, 0, id);
        internal void ResetSpeech()
        {
            Interlocked.Exchange(ref speechBlock, 0);
            EarlyFocus = Hint = null;
            EarlyCandidates = null;
            Hypothesis = HintName = "";
        }
        internal volatile bool Locked, Online;
        TaskCompletionSource<bool> direction;
        internal bool Holding => NewSpeech || Volatile.Read(ref direction) != null;
        internal void Hold()
        {
            if (Volatile.Read(ref direction) == null)
                Interlocked.CompareExchange(ref direction,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously), null);
        }
        internal void Release(bool proceed)
        {
            if (proceed && NewSpeech) return;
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
        internal int Generation, Turn;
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
        internal string Question, RecentReply;
        internal long ContextUntil;
        internal void ClearContext()
        {
            Requests.Clear();
            Question = RecentReply = null;
            Clarifying = false;
        }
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
            p.UseSystemProxy == r.Model.UseSystemProxy && p.Model == r.Model.Model && p.Key == r.Model.Key && p.Directions == r.Model.Directions;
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
        // Pressing the microphone starts one visible conversation. A Windows device
        // denial is handled by ResumeRoom with text input still available.
        if (automatic && selected != null) picker.SelectedItem = null;
        StartRoom(target, options, prefs.ListeningBudget);
    }
    void StartRoom(Target target, ModelOptions options, int requestLimit)
    {
        if (room != null || OtherRecording || closingPanel) return;
        if (companion?.IsVisible == true) HideCompanion();
        ClearFollowup();
        HideResult();
        R("Silent").IsChecked = true;
        Visible("Access", false);
        var r = room = new VoiceRoom
        {
            Target = target, Automatic = target == null,
            Model = options, Scope = TurnRoute, Online = true, Releasing = previousRelease,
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
        B("HandsFree").Content = active ? "ConversationActive" : "ConversationIdle";
        B("HandsFree").SetResourceReference(Control.ForegroundProperty, active ? "Error" : "Link");
        B("HandsFree").SetResourceReference(Control.BackgroundProperty, "Muted");
        B("HandsFree").IsEnabled = active || !working;
        SpeakFace();
        foreach (string key in new[] { "ModelChoice","Companion","Mic","Settings","Quick","MiniQuick","More","Connect","Read","Library","TargetDrag","Route" })
            B(key).IsEnabled = !active && !working && !InSheet;
        B("Parallel").IsEnabled = !InSheet;
        picker.IsEnabled = !active && !working;
        if (active) Visible("Access", false);
        Adapt();
    }
    void RoomMessage(VoiceRoom r, string state, string detail, bool review = false, bool content = false,
        Pulse.Stage? activity = null, bool replay = false)
    {
        if (room != r || r == null || !r.Online) return;
        if (r.Muted && !working && !review) state = "已静音";
        if (r.LimitNotified && r.AtLimit && working && !review && state != "已停止操作")
        {
            state = "已到请求上限";
            detail = "正在完成最后一轮。";
        }
        r.State = state;
        r.Detail = detail ?? "";
        r.DetailIsContent = content;
        r.Reviewing = review;
        r.Activity = activity;
        try
        {
            bool interruptible = r.Tail.Length > 0 && (r.Deciding != null || state == "还在听");
            r.Bar.Update(state, (prefs.PrivateBubbles || prefs.HideBubbles) && !review && !r.Starting && r.Detail.Length > 0 ?
                UiText.Text(working ? "正在处理任务" : "打开主面板查看详情") : content ? r.Detail : UiText.Text(r.Detail), r.Muted || !r.Listening, working || MoreWork, review, interruptible, activity, replay);
        }
        catch { Stop("浮窗显示异常，已停止对话。"); }
    }
    void RefreshConversationLanguage()
    {
        if (room is not VoiceRoom r || !r.Online) return;
        r.Bar?.RefreshLanguage();
        r.DisplayedAudio = null;
        RefreshRoomAudio(r);
        ShowConversationProgress(r.Progress);
        RoomMessage(r, r.State, r.Detail, r.Reviewing, r.DetailIsContent, r.Activity);
    }

    void MonitorRoom(VoiceRoom r)
    {
        if (room != r || !r.Online) return;
        long now = stopwatch.ElapsedMilliseconds;
        if (r.Automatic && r.Target != null && !working && !InSheet && r.Active == null &&
            r.Deciding == null && now - r.LastTargetCheck >= 650 && !TargetStillAvailable(r.Target))
        {
            r.ClearContext();
            r.Follow = null;
            r.Target = null;
            picker.SelectedItem = null;
            r.Bar.Retarget("当前应用");
            RoomMessage(r,"正在听","上一个应用已关闭或最小化。可以继续说话。");
        }
        if (!RoomMatches(r) || r.Target != null && now - r.LastTargetCheck >= 650 && !TargetStillAvailable(r.Target))
        {
            Stop("应用或模型已变更，对话已结束。");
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
        if (r.Listening && !r.Muted)
        {
            r.Intake?.Poll();
            RefreshRoomAudio(r);
        }
        if (r.Microphone != null && !r.Muted && r.Listening)
        {
            var meter = r.Microphone.Meter;
            var level = meter.TakePeak();
            r.PeakSinceReady = Math.Max(r.PeakSinceReady, level);
            if (!r.LoggedPcm && meter.HasPcm)
            {
                r.LoggedPcm = true;
                TraceBook.Mark(TraceEvent.VoicePcm, ms: now - r.LastReady);
            }
            if (!r.LoggedSignal && level > 0)
            {
                r.LoggedSignal = true;
                TraceBook.Mark(TraceEvent.VoiceSignal, level, ms: now - r.LastReady);
            }
            if (!r.HeardOnset && !r.WarnedQuiet && now - r.LastReady >= 8000 &&
                !working && !MoreWork && !InSheet && r.State == "正在听" && r.Detail.Length == 0)
            {
                r.WarnedQuiet = true;
                TraceBook.Mark(TraceEvent.VoiceQuiet, meter.HasPcm ? 1 : 0, ms: now - r.LastReady);
                TraceBook.Mark(TraceEvent.VoiceQuietPeak, r.PeakSinceReady);
                RoomMessage(r, meter.HasPcm ? "还没听到讲话" : "未收到麦克风数据",
                    r.PeakSinceReady <= 8 ? "请检查 Windows 的默认输入设备及输入音量，然后再说一次。" :
                    "麦克风正在收音。请靠近麦克风再说一次。");
            }
            if (level > 12) r.LastVoiceLevel = now;
            if (level > 0) r.SignalUntil = now + 360;
            var progress = r.Intake?.Progress ?? VoiceProgress.Idle;
            if (progress == VoiceProgress.Idle)
                progress = r.Progress == VoiceProgress.Interpreting ? VoiceProgress.Interpreting :
                    now < r.SignalUntil && (!r.WarnedQuiet || r.HeardOnset) ? VoiceProgress.Signal : VoiceProgress.Idle;
            SetRoomVoiceProgress(r, progress);
            try { r.Bar.Level(level); }
            catch { Stop("浮窗显示异常，持续对话已结束。"); return; }
            conversationPulse?.Level(level);
            if (!working && !InSheet) pulse?.Level(level);
        }
        if (!r.NewSpeech && r.Tail.Length > 0 && r.Deciding == null && now - r.LastSegment > 9000)
        {
            r.Tail = "";
            if (r.Holding && working && handsFreeTurn) current?.Cancel();
            r.Release(false);
            RoomMessage(r,"正在听","刚才没听完整，可以重新说。");
        }
    }
    static readonly int[] ReopenDelay = { 240, 850, 2200 };

    async Task<bool> RecoverInput(VoiceRoom r, Exception problem)
    {
        if (!RoomMatches(r) || r.Muted || Muted) return false;
        long now = stopwatch.ElapsedMilliseconds;
        if (r.Listening && now - r.LastReady >= 30000) r.Restarts = 0;
        if (!r.TriedBackup && (!r.Listened || r.Restarts >= 1 || problem is StreamingVoice.DecoderFailure) &&
            OpenRoomInput == (Func<string, PilotVoice.IContinuousRecognitionSession>)PilotVoice.OpenContinuous)
        {
            r.TriedBackup = true;
            r.BackupLanguage = PilotVoice.BackupLanguage(prefs.Voice);
        }
        if (!r.Listened && r.BackupLanguage == null || r.Restarts >= ReopenDelay.Length) return false;

        // Stop taking instructions from the old device before opening the next
        // one. An interrupted task never resumes on the strength of stale audio.
        if (working && handsFreeTurn) current?.Cancel();
        CancelHearing(r);
        int generation = r.Generation;
        int wait = ReopenDelay[r.Restarts++];
        TraceBook.Mark(TraceEvent.VoiceRetry, r.Restarts);
        r.Muted = false;
        r.Starting = true;
        r.Bar?.AudioRoute("正在恢复收音", false);
        RoomMessage(r, "正在恢复收音", "可以继续打字。", activity: Pulse.Stage.Connecting);
        await Task.Delay(wait);
        if (generation != r.Generation || !RoomMatches(r) || r.Muted) return true;
        r.Starting = false;
        if (Muted) { MuteRoom(r); return true; }
        _ = ResumeRoom(r, retry: true);
        return true;
    }

    async Task ResumeRoom(VoiceRoom r, bool retry = false)
    {
        if (!RoomMatches(r) || r.Starting || r.Microphone != null) return;
        if (Muted || recording != null && recording != this)
        {
            r.Muted = true;
            RoomMessage(r,"已静音",Muted ? "请先取消托盘静音。" : "有其他任务在收音。");
            return;
        }
        recording = this;
        if (!retry)
        {
            r.Restarts = 0;
            r.TriedBackup = false;
            r.BackupLanguage = null;
        }
        r.Starting = true;
        r.Muted = false;
        RefreshVoiceInputAvailability();
        var sequence = ++r.Generation;
        bool Current() => RoomMatches(r) && sequence == r.Generation && !r.Muted && !Muted;
        void Report(Action action)
        {
            if (!W.Dispatcher.HasShutdownStarted)
                W.Dispatcher.BeginInvoke((Action)(() => { if (Current()) action(); }), DispatcherPriority.Send);
        }
        try
        {
            TraceBook.Mark(TraceEvent.VoiceStart, r.BackupLanguage == null ? 1 : 2);
            r.Bar.AudioRoute("语音已暂停", false);
            RoomMessage(r,"准备收音","正在启动本机语音识别。", activity: Pulse.Stage.Connecting);
            if (!working && !hasAnswer) SetMoment(Pulse.Stage.Connecting);
            await r.Releasing;
            if (!Current()) return;
            await QuietForInputAsync();
            if (!Current()) return;
            var intake = r.Intake = MakeIntake(r, sequence);
            var microphone = r.Microphone = new OpenListening(r.BackupLanguage ?? prefs.Voice, OpenRoomInput, () => Report(() =>
            {
                TraceBook.Mark(TraceEvent.VoiceReady);
                r.Listened = r.Listening = true;
                r.LoggedPcm = r.LoggedSignal = r.WarnedQuiet = false;
                r.LastVoiceLevel = r.PeakSinceReady = 0;
                r.LastReady = stopwatch.ElapsedMilliseconds;
                r.Starting = false;
                intake.Warm();
                RefreshRoomAudio(r);
                Status("持续对话已开启。说“结束对话”或连按两次 Esc 退出。");
                if (!working) SetMoment(Pulse.Stage.Listening, "持续对话已开启。可以随时说话。");
                RoomMessage(r,"正在听","");
                if (!practiceOnly && W.IsActive && !working && !InSheet && !r.Muted && W.IsVisible)
                    W.WindowState = WindowState.Minimized;
            }), intake.Recognized, intake);
            await microphone.Completion;
            if (Current()) throw new InvalidOperationException();
        }
        catch (Exception problem)
        {
            if (Current()) TraceBook.Mark(TraceEvent.VoiceLost, failure: problem);
            if (!Current() || await RecoverInput(r, problem) || !Current()) return;
            MuteRoom(r);
            RoomMessage(r, "已静音", UiText.Text(r.Listened ? "收音中断。" : "暂时无法收音。") + " " +
                UiText.Text("点麦克风重试，也可以直接打字。"));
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
        r.Intake?.Dispose();
        r.Intake = null;
        r.ResetSpeech();
        SetRoomVoiceProgress(r, VoiceProgress.Idle);
        r.SignalUntil = 0;
        r.Bar?.AudioRoute("已静音",false);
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
        TraceBook.Mark(TraceEvent.VoicePaused);
        CancelHearing(r);
        RefreshVoiceInputAvailability();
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
        CancelWindowTasks(r);
        TraceBook.Mark(TraceEvent.VoiceStop);
        room = null;
        r.Online = false;
        r.Timer?.Stop();
        CancelHearing(r);
        r.Lifetime.Cancel();
        r.Lifetime.Dispose();
        r.ClearContext();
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
    static string Emergency(string words) => SpeechPriority.Control(words);
    void RoomCommand(VoiceRoom r, string command)
    {
        if (command == "end")
        {
            Stop("已结束持续对话。");
            return;
        }
        if (command == "mute") { MuteRoom(r); return; }
        CancelWindowTasks();
        r.Intake?.Interrupt();
        r.ResetSpeech();
        r.SignalUntil = 0;
        SetRoomVoiceProgress(r, VoiceProgress.Idle);
        r.Bar?.Retarget(r.Target == null ? "当前应用" : IndicatorTarget(r.Target));
        ++r.Turn;
        r.Deciding?.Cancel();
        r.Deciding = null;
        r.Tail = "";
        r.ClearContext();
        r.Follow = null;
        if (working)
        {
            current?.Cancel();
            task?.End();
        }
        if (!working && InSheet) Dismiss();
        r.Release(false);
        RoomMessage(r,"已停止操作",r.Muted ? "已停止操作。可以继续打字。" : "仍在听。说“结束对话”可退出。", activity: Pulse.Stage.Paused);
    }
    string SeparateFieldEdit(VoiceRoom r, string words)
    {
        if (!(working && handsFreeTurn || MoreWork)) return "";
        var name = SpeechPriority.FieldEditWindow(words);
        if (name.Length == 0) return "";
        var candidates = Candidates();
        var matches = TargetResolver.Match(candidates, name);
        if (matches.Length == 0 && name.EndsWith("窗口", StringComparison.Ordinal))
        {
            name = name.Substring(0, name.Length - "窗口".Length).TrimEnd('的', ' ');
            matches = TargetResolver.Match(candidates, name);
        }
        if (matches.Length != 1) return "";
        var target = matches[0];
        bool same = working && handsFreeTurn ? SameAppWindow(r.Target, target) :
            windowTasks.Any(job => job.Running && job.Conversation == r && SameAppWindow(job.Target, target));
        return same ? "" : name;
    }

    bool HandleRoomPhrase(VoiceRoom r, string segment, bool typed = false, ListeningIntent liveIntent = null,
        bool spokenCorrection = false, string separateEdit = "")
    {
        if (!RoomMatches(r) || !typed && (r.Muted || !r.Listening || Muted) || string.IsNullOrWhiteSpace(segment)) return false;
        string emergency = Emergency(segment);
        if (emergency.Length != 0) { RoomCommand(r,emergency); return true; }
        string words = segment.Trim();
        bool SafeRequest(string text) => text.Length <= (typed ? 8000 : 1600) &&
            !prefs.ContainsSavedKey(text) && CompanionContext.PlainText(text, r.Model.Key);
        // A rejected draft has not interrupted the conversation or its dispatch gate.
        if (typed && !SafeRequest(words)) return false;
        if (r.AtLimit)
        {
            r.LimitNotified = true;
            TraceBook.Mark(TraceEvent.VoiceLimit, r.Limit);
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
        if (typed)
        {
            separateEdit = SeparateFieldEdit(r, words);
            r.Intake?.Interrupt();
            r.ResetSpeech();
            r.SignalUntil = 0;
            SetRoomVoiceProgress(r, VoiceProgress.Idle);
        }
        if (working && handsFreeTurn || MoreWork) r.Hold();
        long now = stopwatch.ElapsedMilliseconds;
        if (!typed && r.Tail.Length > 0 && now - r.LastSegment < 9000)
        {
            words = r.Tail + " " + words;
            // A fresh audio session only knows the last chunk. Judge the complete
            // utterance once with the selected text model when joining segments.
            liveIntent = null;
            separateEdit = SeparateFieldEdit(r, words);
        }
        r.LastSegment = now;
        ++r.Turn;
        r.Deciding?.Cancel();
        r.Deciding = null;
        r.Tail = "";
        if (!typed && !SafeRequest(words))
        {
            if (r.Holding && working) current?.Cancel();
            r.Release(false);
            RoomMessage(r,"未发送","这段话太长或含有敏感内容，请换一种说法。");
            return false;
        }
        if (r.Automatic) r.RequestedFocus = !typed && r.EarlyFocus != null ? r.EarlyFocus : SafeFocus();
        r.EarlyFocus = null;
        if (now >= r.ContextUntil) r.ClearContext();
        if (typed && !r.Automatic && separateEdit.Length == 0 && !r.Clarifying)
        {
            _ = RunRoomTask(r, r.Turn, words, false, false);
            return true;
        }
        r.Tail = words;
        bool correction = spokenCorrection || separateEdit.Length == 0 && SpeechPriority.Redirect(words);
        _ = JudgeRoom(r, r.Turn, words, typed, liveIntent, correction, correction ? "" : separateEdit);
        return true;
    }
    async Task JudgeRoom(VoiceRoom r, int turn, string words, bool typed, ListeningIntent liveIntent,
        bool correction, string separateEdit)
    {
        using var query = r.Deciding = CancellationTokenSource.CreateLinkedTokenSource(r.Lifetime.Token);
        bool Valid() => room == r && !r.NewSpeech && turn == r.Turn && RoomMatches(r) && !query.IsCancellationRequested && (typed || !r.Muted && !Muted);
        try
        {
            if (!typed) SetRoomVoiceProgress(r, VoiceProgress.Interpreting);
            RoomMessage(r,"听到了",words, content: true);
            // Merge closely spaced final ASR segments, never send unstable partial text.
            if (!typed && liveIntent == null) await Task.Delay(150, query.Token);
            if (!Valid() || InSheet) return;
            var prior = r.Requests.ToList();
            if (r.ActiveText != null && r.ActiveText.Length <= 320) prior.Add(r.ActiveText);
            if (r.Question != null) prior.Add("Assistant asked: " + r.Question);
            else if (r.RecentReply != null) prior.Add("Assistant replied: " + r.RecentReply);
            var namedApp = AppRequest.WindowName(words, liveIntent?.App ?? "");
            bool sameScope = r.Target == null || namedApp.Length == 0 ||
                TargetResolver.Match(new[] { r.Target }, namedApp).Length != 0;
            bool contextNeeded = sameScope && prior.Count != 0 && (r.Clarifying || correction ||
                liveIntent?.Kind != "follow" && RefersToEarlierRequest(words));
            var decision = liveIntent;
            r.ReserveRequest();
            if (liveIntent == null || contextNeeded && !liveIntent.RecognitionConflict &&
                liveIntent.Kind != "stop" && liveIntent.Kind != "mute" && liveIntent.Kind != "end")
            {
                if (liveIntent != null) TraceBook.Mark(TraceEvent.VoiceContextRoute, r.Clarifying ? 1 : 2);
                decision = await (typed ? TextDecision : ListenDecision)(r.Model, words,
                    sameScope ? prior.Skip(Math.Max(0, prior.Count - 3)).ToArray() : Array.Empty<string>(), working, query.Token);
            }
            if (!Valid()) return;
            SetRoomVoiceProgress(r, VoiceProgress.Idle);
            decision = DirectIntent(decision, words);
            r.Tail = "";
            if (decision.Kind == "end" || decision.Kind == "stop" || decision.Kind == "mute")
            {
                RoomCommand(r,decision.Kind);
                return;
            }
            if (InSheet) { RoomMessage(r,"等你确认","请在主面板核对。",true); return; }
            if (!typed && correction && working && handsFreeTurn &&
                decision.Kind != "act" && decision.Kind != "guide" && decision.Kind != "follow")
            {
                if (r.ActiveText != null) RememberRoomText(r, r.ActiveText);
                current?.Cancel();
                r.Release(false);
            }
            if (decision.Kind == "feature")
            {
                if (working) { r.Release(true); RoomMessage(r, "正在处理", "这一步完成后再打开设置。"); return; }
                r.Deciding = null;
                if (decision.Text == "clear" || decision.Text == "tasks") r.Release(true);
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
                if (decision.Kind == "ask") RememberRoomQuestion(r, words, decision.Text);
                else
                {
                    r.Clarifying = false;
                    r.Question = null;
                    RememberRoomText(r, words);
                    r.RecentReply = SafeContextExcerpt(decision.Text);
                }
                string title = decision.Kind == "ask" ? "想再确认一下" : "模型回复";
                var activity = decision.Kind == "ask" ? Pulse.Stage.Waiting : Pulse.Stage.Reply;
                if (!working) Answer(title, decision.Text, false, content: !decision.RecognitionConflict, activity: activity);
                else RoomMessage(r, title, decision.Text, content: !decision.RecognitionConflict, activity: activity);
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
            if (separateEdit.Length != 0)
                decision = new ListeningIntent(decision.Kind == "follow" ? "act" : decision.Kind, decision.Text, separateEdit);
            correction |= decision.Kind == "follow";
            if (correction) CancelWindowTasks(r);
            if (!correction && r.Automatic && decision.Kind == "act" &&
                ParallelRequest.Split(words,out bool allInBackground) is string[] clauses)
            {
                r.Release(true);
                QueueWindowTasks(clauses,r.RequestedFocus,r,background:allInBackground);
                return;
            }
            bool different = working && handsFreeTurn && r.Target != null && !string.IsNullOrWhiteSpace(decision.App) &&
                TargetResolver.Mentioned(words, decision.App) && !SameAppWindow(r.Target,
                    TargetResolver.Match(new[] { r.Target },decision.App).FirstOrDefault());
            if (!correction && (working && handsFreeTurn || MoreWork) &&
                (separateEdit.Length != 0 || ParallelRequest.Also(words) || different || typed || !working))
            {
                r.Release(true);
                QueueWindowTasks(new[] { words },r.RequestedFocus,r,decision);
                return;
            }
            await RunRoomTask(r,turn,words,decision.Kind == "guide",decision.Kind == "follow", decision.App, decision.NeedsImage);
        }
        catch (OperationCanceledException) when (!Valid()) { }
        catch (Exception failure)
        {
            if (!Valid()) return;
            SetRoomVoiceProgress(r, VoiceProgress.Idle);
            TraceBook.Mark(TraceEvent.TurnFailure, failure is Planner.RouteReplyException rejected ? rejected.Reason : 0, failure);
            r.Tail = "";
            if (r.Holding && working) current?.Cancel();
            r.Release(false);
            r.Deciding = null;
            RoomMessage(r, "这句没处理", "模型暂时没有给出可用回复。可以继续说或打字。", activity: Pulse.Stage.Fault);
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
    static bool RefersToEarlierRequest(string words) =>
        System.Text.RegularExpressions.Regex.IsMatch(words,
            @"继续|接着|刚才|上一步|那个|这个|上一个|上一条|\b(?:continue|resume|previous|same|it|that|instead)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    void RememberRoomText(VoiceRoom r, string text)
    {
        if (text.Length > 320 || !CompanionContext.PlainText(text,r.Model.Key) || prefs.ContainsSavedKey(text)) return;
        if (r.Requests.LastOrDefault() != text)
        {
            if (r.Requests.Count == 3) r.Requests.RemoveAt(0);
            r.Requests.Add(text);
        }
        r.ContextUntil = stopwatch.ElapsedMilliseconds + 180000;
    }

    void RememberRoomQuestion(VoiceRoom r, string request, string question)
    {
        if (request.Length > 320 || !CompanionContext.PlainText(request, r.Model.Key) || prefs.ContainsSavedKey(request)) return;
        RememberRoomText(r, request);
        r.Clarifying = true;
        r.Question = SafeContextExcerpt(question);
    }

    string SafeContextExcerpt(string text) => text != null && text.Length <= 300 &&
        CompanionContext.PlainText(text, prefs.Options().Key) && !prefs.ContainsSavedKey(text) ? text : null;
    async Task RunRoomTask(VoiceRoom r, int turn, string text, bool guide, bool follow, string app = "", bool needsImage = false)
    {
        bool Valid() => turn == r.Turn && !r.NewSpeech && RoomMatches(r) && !InSheet;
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
                    r.ClearContext();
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
                var prepared = r.Hint;
                var literal = r.HintName;
                r.Hint = null;
                r.HintName = "";
                Resolution choice;
                using (var pending = CancellationTokenSource.CreateLinkedTokenSource(r.Lifetime.Token))
                {
                    r.Deciding = pending;
                    r.TrackSurface(pending);
                    try
                    {
                        if (!Valid()) return;
                        var reply = await ApplicationAction(text, app, guide,
                            action => RoomMessage(r,"正在处理",action), Valid, pending.Token);
                        if (!Valid() || pending.IsCancellationRequested) return;
                        if (reply != null)
                        {
                            r.ClearContext();
                            r.Clarifying = false;
                            r.Follow = null;
                            if (reply.Sent && r.Target != null)
                            {
                                r.Target = null;
                                picker.SelectedItem = null;
                            }
                            r.Bar?.Retarget(r.Target == null ? "当前应用" : IndicatorTarget(r.Target));
                            Answer(reply.Title,reply.Text,false,!reply.Sent);
                            return;
                        }
                        choice = await Task.Run(() => ResolveRequest(text, app, focus, keep),pending.Token);
                        if (Valid() && !guide && prepared == null)
                            await RestoreNamedWindow(choice, text, Valid, pending.Token);
                        if (!Valid() || pending.IsCancellationRequested) return;
                    }
                    catch (OperationCanceledException) when (pending.IsCancellationRequested || !Valid()) { return; }
                    finally
                    {
                        r.ForgetSurface(pending);
                        if (r.Deciding == pending) r.Deciding = null;
                    }
                }
                if (prepared != null && choice.Match != null && literal.Length != 0 &&
                    (choice.Name == null || TargetResolver.SameSpelling(choice.Name, literal)) &&
                    TargetResolver.Mentioned(text, literal) && !SameAppWindow(prepared, choice.Match))
                {
                    r.Bar.Retarget("当前应用");
                    RoomMessage(r, "应用已变化", "请重新说出目标窗口。");
                    return;
                }
                r.Bar.Retarget(choice.Match == null ? "当前应用" : IndicatorTarget(choice.Match));
                if (choice.Match == null)
                {
                    r.ClearContext();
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
                    if (!(r.Target == null && r.Clarifying && follow))
                    {
                        r.ClearContext();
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
            if (!follow) r.ClearContext();
            r.RecentReply = null;
            if (follow && r.Requests.Count == 0)
            {
                RoomMessage(r,"请再说一遍","没有可接续的任务，请说出完整要求。");
                return;
            }
            var context = r.Requests.Select(x => "Earlier request for reference only. Do not repeat completed actions.\n" + x);
            if (r.Question != null) context = context.Concat(new[] { "Assistant asked: " + r.Question });
            r.Follow = context.ToArray();
            r.ActiveText = text;
            handsFreeTurn = true;
            RoomMessage(r,guide ? "正在找位置" : "准备操作",text, content: true, activity: Pulse.Stage.Reading);
            var pendingTask = r.Active = Local(false,false,text,guide,fromRoom:true,startVisual:needsImage);
            try
            {
                await pendingTask;
            }
            finally
            {
                if (room == r && r.Active == pendingTask)
                {
                    r.Active = null;
                    r.ActiveText = null;
                    r.Follow = null;
                    handsFreeTurn = false;
                    if (!working && hasAnswer && turn == r.Turn && r.Deciding == null)
                        RoomMessage(r, r.State, r.Detail, r.Reviewing, r.DetailIsContent, r.Activity);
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
}
