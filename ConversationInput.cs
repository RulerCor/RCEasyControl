using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Threading;

sealed partial class PanelUI
{
    internal Func<ModelOptions, bool, SpeechRoute> ChooseSpeechRoute = SpeechRoute.Select;
    internal Func<SpeechRoute, Func<CancellationToken, Task>, Action<string>, ISpeechTurn> OpenSpeechTurn =
        (route, announce, preview) => new SpeechTurn(route, announce, preview);

    static string AudioCaption(SpeechRoute route) =>
        route == null ? "本机转写" : UiText.Format("音频 → {0}", route.Provider);

    static void RefreshRoomAudio(VoiceRoom r)
    {
        if (!r.Listening || r.Muted || r.Intake == null || r.Bar == null) return;
        var state = r.Intake.AudioState(out int epoch);
        if (state == SpeechAudioState.Ready && epoch != 0 && r.AudioEpoch == epoch)
            state = SpeechAudioState.Sending;
        if (r.DisplayedAudio == state) return;
        r.DisplayedAudio = state;
        string caption = state switch
        {
            SpeechAudioState.Connecting => UiText.Format("正在连接 {0} 实时语音", r.AudioProvider.Provider),
            SpeechAudioState.Ready => UiText.Format("{0} 实时语音已就绪", r.AudioProvider.Provider),
            SpeechAudioState.Sending => AudioCaption(r.AudioProvider),
            SpeechAudioState.Fallback => "本机转写 · 实时不可用",
            _ => "本机转写"
        };
        r.Bar.AudioRoute(caption, state == SpeechAudioState.Sending);
    }

    void SpeakFace()
    {
        if (!ConsumerMode || initializing) return;
        var button = B("HandsFree");
        var route = SpeechRoute.Select(prefs.Options(), prefs.LocalSpeechOnly);
        bool running = room != null;
        if (!running) ShowConversationProgress(VoiceProgress.Idle);
        string help = running ? UiText.Text("结束对话和收音") : route == null ?
            UiText.Text("说话。在本机转写，文字由所选模型理解。按住 F8 只说一句。") :
            UiText.Format("说话。音频会发送至 {0}，可能计费。连接失败时在本机转写。可在语音设置中选择仅本机转写。", route.Label);
        button.ToolTip = running ? UiText.Text("结束对话和收音") : UiText.Text(AudioCaption(route));
        AutomationProperties.SetName(button, UiText.Text(running ? "结束对话" : "说话"));
        AutomationProperties.SetHelpText(button, help);
    }

    void ShowConversationProgress(VoiceProgress progress)
    {
        if (!ConsumerMode) return;
        UpdateConversationFeedback(progress);
        var label = T("ConversationProgress");
        var text = UiText.Text(VoiceProgressCaption(progress));
        if (label.Text == text) return;
        label.Text = text;
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void UpdateConversationFeedback(VoiceProgress progress)
    {
        // Review remains the foreground status, even if audio is still arriving.
        bool show = !InSheet && progress != VoiceProgress.Idle;
        Visible("ConversationFeedback", show);
        conversationPulse?.Set(show ? Pulse.VoiceStage(progress) : Pulse.Stage.Idle, !MayAnimatePulse);
    }

    internal static string VoiceProgressCaption(VoiceProgress progress) => progress switch
    {
        VoiceProgress.Signal => "有麦克风信号",
        VoiceProgress.Receiving => "正在接收语音",
        VoiceProgress.Transcribing => "正在转写",
        VoiceProgress.Interpreting => "正在理解语音",
        _ => ""
    };

    void SetRoomVoiceProgress(VoiceRoom r, VoiceProgress progress)
    {
        if (room != r || r.Progress == progress) return;
        r.Progress = progress;
        r.Bar?.SpeechProgress(progress);
        ShowConversationProgress(progress);
        ShowActivity();
    }

    SpeechIntake MakeIntake(VoiceRoom r, int generation)
    {
        var route = ChooseSpeechRoute(r.Model, prefs.LocalSpeechOnly);
        r.AudioProvider = route;
        r.AudioEpoch = 0;
        r.DisplayedAudio = null;
        r.HeardOnset = false;
        int correctionPreview = 0;
        bool Current() => room == r && generation == Volatile.Read(ref r.Generation) &&
            !r.Locked && r.Online && !r.Muted && !Muted;
        void Queue(Action action)
        {
            if (!W.Dispatcher.HasShutdownStarted)
                W.Dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)(() =>
                {
                    if (Current() && RoomMatches(r)) action();
                }));
        }
        bool Same(int id) => Current() && r.Intake != null && r.Intake.Epoch == id;
        void Pause(int id)
        {
            if (!Current()) return;
            // Close the last check in Session before posting ANY work to WPF.
            if (!r.AtLimit) r.BlockSpeech(id);
            Queue(() =>
            {
                if (!Same(id) || r.AtLimit || InSheet) return;
                r.HeardOnset = true;
                SetRoomVoiceProgress(r, VoiceProgress.Receiving);
                ++r.Turn;
                r.Deciding?.Cancel();
                r.Deciding = null;
                r.Hint = null;
                r.HintName = "";
                r.EarlyFocus = r.Automatic ? SafeFocus() : r.Target;
                r.EarlyCandidates = null;
                r.Hypothesis = "";
                if (working && handsFreeTurn || MoreWork) RoomMessage(r,"已暂停下一步","正在听你说。");
                else RoomMessage(r,"正在听","");
            });
        }
        Task Announce(int id, CancellationToken ct) =>
            W.Dispatcher.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!Same(id) || !RoomMatches(r) || r.AtLimit || !r.Listening || InSheet ||
                    r.Bar == null || prefs.LocalSpeechOnly || route == null)
                    throw new OperationCanceledException();
                if (r.Intake.AudioState(out int utterance) != SpeechAudioState.Ready || utterance != id)
                    throw new OperationCanceledException();
                r.AudioEpoch = id;
                RefreshRoomAudio(r);
            }, DispatcherPriority.Normal, ct).Task;
        void RouteLocal(bool failed) => Queue(() =>
        {
            if (failed) TraceBook.Mark(TraceEvent.LiveDown);
            RefreshRoomAudio(r);
        });
        void Preview(int id, string words)
        {
            // Speech onset already holds dispatch. Retain an explicit correction
            // even if the final transcript arrives before the preview is displayed.
            if (Current() && words.Length <= 320 && SpeechPriority.ExplicitCorrection(words))
                Volatile.Write(ref correctionPreview, id);
            Queue(() =>
            {
                if (!Same(id) || !r.Intake.Active || !r.Listening || InSheet || r.AtLimit ||
                    words.Length > 320 || !CompanionContext.PlainText(words, r.Model.Key) ||
                    prefs.ContainsSavedKey(words)) return;
                r.Hypothesis = words;
                bool change = Volatile.Read(ref correctionPreview) == id ||
                    SpeechPriority.Redirect(words) || Emergency(words).Length != 0;
                if (change)
                {
                    r.Hint = null;
                    r.HintName = "";
                    r.Bar?.Retarget(r.Target == null ? "当前应用" : IndicatorTarget(r.Target));
                }
                // Never attach a label, field value or speculative control to a model request.
                RoomMessage(r, working || MoreWork || change ? "已暂停下一步" : "正在听", words, content: true);
                if (!change && r.Automatic) _ = PrepareSpeechTarget(r, id, words);
            });
        }
        void Finish(SpokenPhrase phrase) => Queue(() =>
        {
            if (!Same(phrase.Id)) return;
            r.EndSpeech(phrase.Id);
            r.SignalUntil = 0;
            SetRoomVoiceProgress(r, VoiceProgress.Idle);
            r.Hypothesis = "";
            r.EarlyCandidates = null;
            var stop = Emergency(phrase.Local);
            if (stop.Length != 0) { TraceBook.Mark(TraceEvent.StopLocal); RoomCommand(r,stop); return; }
            if (phrase.Declined)
            {
                AbandonSpeech(r, "没有听清，已暂停操作。");
                return;
            }
            var heard = phrase.Live;
            TraceBook.Mark(heard == null ? TraceEvent.LocalText : TraceEvent.LiveResult);
            var words = heard?.Words ?? phrase.Local;
            if (heard != null && (prefs.ContainsSavedKey(words) || prefs.ContainsSavedKey(heard.Intent.Text) ||
                prefs.ContainsSavedKey(heard.Intent.App)))
            {
                AbandonSpeech(r, "语音结果包含敏感信息，请换一种说法。");
                return;
            }
            bool explicitCorrection = SpeechPriority.ExplicitCorrection(phrase.Local) || SpeechPriority.ExplicitCorrection(words);
            if (Volatile.Read(ref correctionPreview) == phrase.Id && !explicitCorrection &&
                heard?.Intent.Kind != "stop" && heard?.Intent.Kind != "mute" && heard?.Intent.Kind != "end")
            {
                AbandonSpeech(r, "改口的内容没有听完整，已暂停操作。请再说一次。");
                return;
            }
            if (string.IsNullOrWhiteSpace(words))
            {
                if (heard?.Intent.Kind == "ignore")
                {
                    r.Release(true);
                    RoomMessage(r, working ? "正在处理" : "正在听", "");
                }
                else AbandonSpeech(r, "请再说一遍。");
                return;
            }
            var separateEdit = SeparateFieldEdit(r, words);
            var localEdit = words == phrase.Local ? separateEdit : SeparateFieldEdit(r, phrase.Local);
            bool correction = explicitCorrection ||
                localEdit.Length == 0 && SpeechPriority.Redirect(phrase.Local) ||
                separateEdit.Length == 0 && SpeechPriority.Redirect(words);
            if (correction)
            {
                TraceBook.Mark(TraceEvent.Correction);
                CancelWindowTasks(r);
                // Keep the dispatch gate closed while judging the correction.
                // The active text remains available to resolve “改为...” and “换成...”.
                if (r.Tail.Length != 0) RememberRoomText(r, r.Tail);
                r.Tail = "";
            }
            if (InSheet || r.AtLimit) r.Release(false);
            if (!HandleRoomPhrase(r, words, false, heard?.Intent, correction, separateEdit) && !InSheet && !r.AtLimit)
                AbandonSpeech(r, "这句话未提交。");
        });
        Func<Func<CancellationToken,Task>, Action<string>, ISpeechTurn> factory = null;
        if (route != null) factory = (announce, preview) => OpenSpeechTurn(route, announce, preview);
        return new SpeechIntake(factory, Announce, Pause, Preview, Finish, RouteLocal, Current);
    }

    void AbandonSpeech(VoiceRoom r, string detail)
    {
        if (room != r) return;
        ++r.Turn;
        r.Deciding?.Cancel();
        r.Deciding = null;
        r.Tail = "";
        if (working && handsFreeTurn) current?.Cancel();
        CancelWindowTasks(r);
        r.Release(false);
        r.Hint = null;
        r.HintName = "";
        r.Bar?.Retarget(r.Target == null ? "当前应用" : IndicatorTarget(r.Target));
        if (!InSheet) RoomMessage(r, "正在听", detail);
    }

    async Task PrepareSpeechTarget(VoiceRoom r, int id, string words)
    {
        // Enumerate eligible top-level windows at most once for this utterance,
        // never controls or pixels. This provisional candidate is display-only.
        if (words.Length < 2) return;
        try
        {
            var all = await (r.EarlyCandidates ??= Task.Run(Candidates));
            if (r != room || r.Muted || !r.Listening || r.Intake?.Epoch != id || !r.Intake.Active ||
                !r.Automatic || r.Hypothesis != words || InSheet || !RoomMatches(r)) return;
            // Even a taskbar request can preselect a running app, never an icon invocation.
            var gesture = AppRequest.Parse(words);
            string literal = gesture?.Name ?? AppRequest.WindowName(words, "");
            if (literal.Length == 0) literal = TargetResolver.Hint(words, all);
            if (literal.Length == 0) literal = TargetResolver.NamedLocation(words);
            var matches = literal.Length == 0 ? Array.Empty<Target>() : TargetResolver.Match(all, literal);
            var match = matches.Length == 1 && TargetStillAvailable(matches[0]) ? matches[0] : null;
            if (match == null && r.Hint == null) return;
            if (match != null && !SameAppWindow(match,r.Hint)) TraceBook.Mark(TraceEvent.LivePreview);
            r.Hint = match;
            r.HintName = match == null ? "" : literal;
            var target = match ?? r.Target;
            r.Bar?.Retarget(target == null ? "当前应用" : IndicatorTarget(target));
        }
        catch { /* Final routing independently resolves the complete request. */ }
    }
}
