using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;

sealed partial class PanelUI
{
    const int VoiceKeyId = 0x5243, MessageHotkey = 0x0312, SpaceKey = 32, F8Key = 0x77;
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
    static PanelUI recording;
    internal Func<PilotVoice> VoiceFactory = () => new PilotVoice();
    int heldKey;
    HwndSource voiceSource;
    DispatcherTimer heldPoll;
    bool voiceFinishing, reviewOnRelease, voiceLostFocus;

    // Hands-free preparation is an opt-in for a fresh local draft. Runbook still
    // re-reads the target and requests permission for every change or safe batch.
    private bool CanPrepareSpeech(int key)
    {
        if (Guided || !reviewOnRelease || key != F8Key || mcp || !Is("Strict") || R("Local").IsChecked != true ||
           !string.IsNullOrWhiteSpace(input.Text) || displayed == null || displayed.View.truncated ||
           displayed.View.target == null || picker.SelectedItem != displayed.View.target)
            return false;
        return true;
    }
    private bool ReviewableSpeech(string script)
    {
        try
        {
            var commands = Instruction.Compile(script);
            bool changes = false;
            foreach (var cmd in commands)
            {
                if (!cmd.Changes)
                    continue;
                if (cmd.kind != "control")
                    return false;
                var step = Desktop.Parse(displayed.View, cmd.source);
                var item = Desktop.ResolveSnapshot(displayed.View, step);
                if (!item.IsDirect(step.op) || item.richClass != null || Runbook.IsRisk(item.nativeName ?? item.name))
                    return false;
                changes = true;
            }
            return changes;
        }
        catch (Exception) { return false; }
    }
    SpeechBar voiceBar;
    // A partial transcript is provisional. Build only a compact list of verbs,
    // without binding a target, reading another window or mutating the draft.
    internal static string IntentPreview(string preview)
    {
        if (string.IsNullOrWhiteSpace(preview) || preview.Length > 240)
            return "";
        try
        {
            string script;
            if (!Spoken.TryConvert(preview, out script))
                return "";
            string[] lines = script.Split('\n');
            string Verb(string line)
            {
                if (line.StartsWith("在 ") || line.StartsWith("输入 "))
                    return "填写";
                if (line.StartsWith("等待"))
                    return "等待";
                if (line.StartsWith("按下 ") || line.StartsWith("点击 "))
                    return "点击";
                if (line.StartsWith("选择 "))
                    return "选择";
                if (line.StartsWith("切换 "))
                    return "切换";
                if (line.StartsWith("暂停 "))
                    return "暂停";
                if (line.StartsWith("核对 "))
                    return "核对";
                return "操作";
            }
            return "草稿预览    " + string.Join("  →  ", lines.Take(4).Select(Verb)) + (lines.Length > 4 ? "  …" : "");
        }
        catch (Exception) { return ""; }
    }
    DispatcherTimer DisplayInputLevel(PilotVoice session)
    {
        var meter = session.Meter = new PilotVoice.InputMeter();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var clock = T("VoiceClock");
        var level = Get<Border>("VoiceLevel");
        level.Width = 0;
        clock.Text = "00:00";
        double previous = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
        timer.Tick += (s, e) =>
        {
            if (voice != session || voiceFinishing || voiceCancel == null || voiceCancel.IsCancellationRequested)
            {
                level.Width = 0;
                timer.Stop();
                return;
            }
            var time = elapsed.Elapsed;
            clock.Text = time.ToString(@"mm\:ss");
            var peak = meter.TakePeak();
            previous = prefs.ReduceMotion ? peak : Math.Max(peak, previous - 15);
            level.Width = Math.Round(56 * previous / 100.0);
            voiceBar?.SetLevel(level.Width);
            pulse?.Level(previous);
        };
        timer.Start();
        return timer;
    }
    string beforeArrange;
    string beforeArrangeSpeech;
    void ResetArrange()
    {
        beforeArrange = null;
        beforeArrangeSpeech = null;
        B("Arrange").Content = UiText.Text("整理口语");
    }
    void CanRevert(string original, string unresolvedSpeech = null)
    {
        beforeArrange = original;
        beforeArrangeSpeech = unresolvedSpeech;
        B("Arrange").Content = UiText.Text("还原原话");
    }
    void ArrangeDraft()
    {
        if (working || mcp || voiceCancel != null || InSheet || input.IsReadOnly || R("Local").IsChecked != true)
            return;
        if (beforeArrange != null)
        {
            var original = beforeArrange;
            var unresolvedSpeech = beforeArrangeSpeech;
            input.SelectAll();
            input.SelectedText = original;
            input.CaretIndex = input.Text.Length;
            input.ScrollToEnd();
            input.Focus();
            ResetArrange();
            HoldSpeech(input, unresolvedSpeech);
            Status("已还原原话，可编辑后再次整理。");
            return;
        }
        if (!CanSubmitSpeech(input))
            return;
        string prior = input.Text;
        bool all = input.SelectionLength == 0;
        string words = all ? prior : input.SelectedText;
        if (string.IsNullOrWhiteSpace(words))
        {
            Status("试试输入「把目的地填成上海，然后点击查询」。");
            input.Focus();
            return;
        }
        string script;
        if (!Spoken.TryConvert(words, out script))
        {
            Status("无法明确拆分这句话。可改用「在目的地输入上海，然后点击查询」。", true);
            return;
        }
        if (prior.Length - words.Length + script.Length > input.MaxLength)
        {
            Status("内容过长，请先缩短任务。", true);
            return;
        }
        if (all)
            input.SelectAll();
        int start = input.SelectionStart;
        input.SelectedText = script;
        input.CaretIndex = start + script.Length;
        input.ScrollToEnd();
        input.Focus();
        CanRevert(prior);
        Status("已整理口语。请核对指令后执行。");
    }
    bool globalVoice => voiceSource != null;
    bool SetGlobalVoice(bool on)
    {
        if (mcp || on == globalVoice)
            return on == globalVoice;
        if (!on)
        {
            voiceSource.RemoveHook(VoiceMessage);
            UnregisterHotKey(voiceSource.Handle, VoiceKeyId);
            voiceSource = null;
            return true;
        }
        var handle = new WindowInteropHelper(W).Handle;
        var source = HwndSource.FromHwnd(handle);
        if (source == null || !RegisterHotKey(handle, VoiceKeyId, 0x4003, SpaceKey))
            return false;
        voiceSource = source;
        source.AddHook(VoiceMessage);
        return true;
    }
    IntPtr VoiceMessage(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        if (message == MessageHotkey && w.ToInt32() == VoiceKeyId && globalVoice)
        {
            handled = true;
            if (Native.GetAsyncKeyState(SpaceKey) < 0 && voice == null)
                _ = Dictate(SpaceKey);
        }
        return IntPtr.Zero;
    }
    void InstallDictation()
    {
        if (mcp)
            return;
        InstallSpeechChoice();
        Click("Arrange", ArrangeDraft);
        B("Mic").MouseEnter += (s, e) => PrepareVoice();
        W.Loaded += (s, e) => PrepareVoice();
        input.TextChanged += (s, e) => ResetArrange();
        W.PreviewKeyUp += (s, e) =>
        {
            if (e.Key == Key.F8 && heldKey == F8Key)
            {
                e.Handled = true;
                FinishVoice();
            }
        };
        W.Closing += (s, e) => { voiceBar?.Close(); voiceBar = null; if (globalVoice) SetGlobalVoice(false); };
        W.Deactivated += (s, e) =>
        {
            if (voiceCancel != null) voiceLostFocus = true;
            if (heldKey == F8Key) FinishVoice();
        };
        B("Mic").ToolTip = UiText.Text("单击说一句，或按住 F8 连续说话。松开转写，Esc 取消。在设置中可安装中英增强语音。");
    }
    void FinishVoice()
    {
        if (voice == null || voiceFinishing)
            return;
        voiceFinishing = true;
        heldKey = 0;
        heldPoll?.Stop();
        if (ConsumerMode) { T("MicLabel").Text = UiText.Text("转写中"); SetMoment(Pulse.Stage.Composing); }
        else B("Mic").Content = UiText.Text("转写中");
        B("Mic").IsEnabled = false;
        T("VoiceTitle").Text = UiText.Text("正在整理语音");
        voiceBar?.Finish();
        voice.Finish();
    }
    async Task Dictate(int holdKey = 0)
    {
        if (Muted || flow != null || liveCancel != null)
        {
            Status(Muted ? "麦克风已静音，可从托盘恢复。" : "请先结束正在进行的协作。", true);
            return;
        }
        if (voice != null)
        {
            if (holdKey == 0)
                FinishVoice();
            return;
        }
        if (working || mcp || InSheet || selecting || voiceCancel != null)
            return;
        if (installingVoice && EnhancedVoiceSelected)
        {
            Status("正在安装语音包，完成后即可听写。", true);
            return;
        }
        if (recording != null)
        {
            Status("其他任务窗口正在听写。", true);
            return;
        }
        ClearSpeechChoices();
        var target = picker.SelectedItem as Target;
        bool localMode = R("Local").IsChecked == true;
        var scope = holdKey != SpaceKey ? SpeechContext() : null;
        var evidence = localMode ? new PilotVoice.FinalEvidence() : null;
        long listeningVersion = speechChoiceVersion, listeningSession = revision;
        string initialText = input.Text;
        string original = null, inserted = null;
        int originalStart = 0;
        long candidateVersion = 0;
        bool decisionCurrent = false;
        IReadOnlyList<string> alternatives = null;
        ContextSpeech.Assessment assessment = null;
        using var activityLog = Ledger.Shared.BeginTask(ActivityJournal.TaskKind.Dictation);
        var overall = System.Diagnostics.Stopwatch.StartNew();
        ClearDrawing();
        EndRegion();
        var local = voice = VoiceFactory();
        var c = voiceCancel = new CancellationTokenSource();
        voiceLostFocus = false;
        heldKey = holdKey;
        voiceFinishing = false;
        recording = this;
        if (ConsumerMode) { HideResult(); T("MicLabel").Text = UiText.Text("结束"); SetMoment(Pulse.Stage.Listening); }
        else B("Mic").Content = UiText.Text("结束听写");
        B("Run").IsEnabled = B("Read").IsEnabled = false;
        Get<StackPanel>("VoicePreview").Visibility = Visibility.Visible;
        Visible("SpeechSurface", true);
        Visible("Placeholder", false);
        T("VoiceTitle").Text = ConsumerMode && holdKey == F8Key && string.IsNullOrWhiteSpace(initialText) && target != null && ModelReady
            ? "松开 F8 开始" : holdKey == 0 ? "说完后可以修改" : "松开按键，填入草稿";
        T("VoiceWords").Text = EnhancedVoiceSelected && !StreamingVoice.Ready
            ? "正在加载本地语音，开头的声音会保留。"
            : "试试说    在目的地输入上海，然后点击查询";
        T("VoiceWords").Opacity = 1;
        input.IsReadOnly = true;
        var disabled = new[] { "Quick", "MiniQuick", "Arrange", "Local", "Model", "Syntax", "SaveRecipe", "DemoButton", "Watch", "Library", "Connect", "Settings", "Parallel", "Companion", "Actions", "Diagnostics", "Modes", "TargetDrag", "Refresh", "ModelChoice", "More", "Route", "Access", "PreviewPlan", "Lesson", "HandsFree" };
        foreach (var name in disabled)
            Get<UIElement>(name).IsEnabled = false;
        picker.IsEnabled = false;
        B("AddAction").IsEnabled = false;
        Status("正在本机听写。按 Esc 取消。");
        if (holdKey != 0)
        {
            heldPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
            heldPoll.Tick += (s, e) =>
            {
                if (Native.GetAsyncKeyState(27) < 0)
                {
                    CancelVoice();
                    return;
                }
                if (heldKey != 0 && (Native.GetAsyncKeyState(heldKey) >= 0 ||
                    heldKey == SpaceKey && (Native.GetAsyncKeyState(17) >= 0 || Native.GetAsyncKeyState(18) >= 0)))
                    FinishVoice();
            };
            heldPoll.Start();
        }
        var displayMeter = DisplayInputLevel(local);
        var previewVer = 0;
        bool showIntent = localMode && holdKey != SpaceKey;
        using var lead = showIntent && prefs.VoicePreview && target != null && SpeechPolicy() ? new SpeechPreview(this,
            () => voice == local && !c.IsCancellationRequested && !voiceFinishing && W.IsVisible, value =>
        {
            if (voice != local)
                return;
            T("VoiceIntent").Text = value;
            Visible("VoiceIntent", value.Length > 0);
        }, c.Token) : null;
        Visible("VoiceIntent", false);
        bool received = false;
        bool canPrepare = scope != null && CanPrepareSpeech(holdKey), prepare = false;
        string searchKind = null, searchTerm = null;
        if (canPrepare)
            T("VoiceTitle").Text = UiText.Text("正在听写，松开后核对原话");
        if (holdKey == 0)
            T("VoiceTitle").Text = UiText.Text("说完停顿，或再点一次结束听写");
        voiceBar?.Close();
        voiceBar = null;
        try
        {
            if (holdKey == SpaceKey)
            {
                voiceBar = new SpeechBar();
                voiceBar.Show(deskId);
            }
            await QuietForInputAsync();
            c.Token.ThrowIfCancellationRequested();
            if (voiceFinishing)
                return;
            var words = await local.ListenAsync(prefs.Voice, c.Token, holdKey != 0, preview =>
            {
                if (c.IsCancellationRequested)
                    return;
                int ver = Interlocked.Increment(ref previewVer);
                W.Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (local != voice || c.IsCancellationRequested || ver != Volatile.Read(ref previewVer))
                        return;
                    lead?.Feed(preview, () => ver == Volatile.Read(ref previewVer));
                    T("VoiceWords").Text = preview.Length > 0 ? preview : UiText.Text("正在听取声音…");
                    T("VoiceWords").Opacity = 1;
                    Visible("VoiceIntent", false);
                    Get<ScrollViewer>("VoiceScroll").ScrollToEnd();
                }));
                if (showIntent && preview.Length > 0 && preview.Length <= 240)
                {
                    _ = Task.Run(() =>
                    {
                        if (c.IsCancellationRequested || ver != Volatile.Read(ref previewVer))
                            return;
                        string suggestion = IntentPreview(preview);
                        if (suggestion.Length == 0 || c.IsCancellationRequested || W.Dispatcher.HasShutdownStarted)
                            return;
                        W.Dispatcher.BeginInvoke((Action)(() =>
                        {
                            if (local != voice || voiceFinishing || c.IsCancellationRequested || ver != Volatile.Read(ref previewVer))
                                return;
                            T("VoiceIntent").Text = suggestion;
                            Visible("VoiceIntent", true);
                            Get<ScrollViewer>("VoiceScroll").ScrollToEnd();
                        }));
                    });
                }
            }, null, evidence);
            c.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(words))
            {
                Status("没有听清。按住 F8 再说一次。", true);
                return;
            }
            var previewView = scope == null && lead != null ? await lead.ForFinal() : null;
            c.Token.ThrowIfCancellationRequested();
            if (listeningSession != revision || target != picker.SelectedItem || initialText != input.Text)
                return;
            if (scope == null && previewView != null && speechChoiceVersion == listeningVersion)
                scope = CreateSpeechScope(previewView, true, listeningSession);
            bool single = evidence != null && evidence.TryGetSingle(words, out alternatives);
            decisionCurrent = CanShowSpeechChoice(W, scope, listeningVersion, listeningSession);
            bool currentScope = scope != null && decisionCurrent;
            if (localMode)
            {
                if (evidence?.Unusable == true)
                    assessment = new ContextSpeech.Assessment(ContextSpeech.Outcome.Ambiguous);
                else if (currentScope)
                    assessment = scope.Context.Assess(words, alternatives, scope.Preview);
                else if (ContextSpeech.UnverifiedOriginal(words, alternatives) ||
                    (scope != null || lead != null) && SpeechHasChanges(words))
                    assessment = new ContextSpeech.Assessment(ContextSpeech.Outcome.Ambiguous);
            }
            bool rawOnly = assessment?.KeepsOriginal == true;
            if (!rawOnly && holdKey != SpaceKey && R("Local").IsChecked == true && SpokenSearch(words, out string kind, out string term))
            {
                searchKind = kind;
                searchTerm = term;
                Status("请在匹配结果中选择。");
            }
            else
            {
                originalStart = InsertTranscript(words, holdKey != SpaceKey, rawOnly);
                original = words.Trim();
                if (rawOnly)
                {
                    HoldSpeech(input, original);
                    Status(UnclearSpeech, true);
                }
                inserted = input.Text;
                candidateVersion = speechChoiceVersion;
                prepare = canPrepare && assessment?.CanReview == true &&
                    (single || prefs.Voice == StreamingVoice.Language) && beforeArrange != null && ReviewableSpeech(input.Text);
            }
            received = true;
        }
        catch (OperationCanceledException) { Status("已取消听写，原草稿未变。"); }
        catch (Exception ex) { Status(ex.Message, true); }
        finally
        {
            lead?.Dispose();
            Ledger.Record(activityLog, ActivityJournal.PhaseKind.Voice, overall, received);
            activityLog.Complete(received);
            displayMeter.Stop();
            heldPoll?.Stop();
            heldPoll = null;
            Interlocked.Increment(ref previewVer);
            Visible("VoiceIntent", false);
            T("VoiceIntent").Text = "";
            Get<Border>("VoiceLevel").Width = 0;
            voiceBar?.Result(received ? "回到任务 " + deskId + " 核对并执行" : T("State").Text, received);
            await local.WaitForReleaseAsync();
            local.Dispose();
            c.Dispose();
            recording = null;
            voice = null;
            voiceCancel = null;
            heldKey = 0;
            voiceFinishing = false;
            Visible("SpeechSurface", false);
            Visible("Placeholder", input.Text.Length == 0);
            foreach (var name in disabled)
                Get<UIElement>(name).IsEnabled = true;
            input.IsReadOnly = false;
            picker.IsEnabled = true;
            B("AddAction").IsEnabled = list.SelectedIndex >= 0;
            RefreshVoiceWarmth();
            B("Mic").IsEnabled = B("Read").IsEnabled = B("Run").IsEnabled = true;
            RefreshCompanion();
        }
        if (!W.IsVisible)
            return;
        if (decisionCurrent && received && inserted != null && speechChoiceVersion == candidateVersion && !c.IsCancellationRequested)
            ShowSpeechChoice(W, f8Choice, input, scope, assessment, original, alternatives, candidateVersion, listeningSession,
                () => input.Text == inserted, draft => ReplaceF8Speech(inserted, originalStart, original, draft));
        if (ConsumerMode)
        {
            SetMoment(statusProblem ? Pulse.Stage.Fault : Pulse.Stage.Idle);
            // A deliberate push-to-talk on a fresh draft submits on release.
            // Dictation by click and the global draft hotkey never send.
            if (holdKey == F8Key && received && !voiceLostFocus && W.IsActive && listeningSession == revision &&
                target == picker.SelectedItem && inserted != null && input.Text == inserted &&
                string.IsNullOrWhiteSpace(initialText) && !c.IsCancellationRequested && !InSheet)
                await Local(false, false);
            return;
        }
        if (searchKind != null)
            QuickFind(searchTerm, searchKind);
        else if (prepare && W.IsActive && displayed?.View.target == picker.SelectedItem && Is("Strict") &&
                R("Local").IsChecked == true && !InSheet &&
                (scope == null || CanShowSpeechChoice(W, scope, candidateVersion, listeningSession)))
            await Local(false, false);
    }
    internal void AcceptTranscript(string words, bool focus) => InsertTranscript(words, focus, false);

    int InsertTranscript(string words, bool focus, bool rawOnly)
    {
        string script = null;
        bool local = R("Local").IsChecked == true;
        bool parsed = !rawOnly && local && !Guided && Spoken.TryConvert(words, out script);
        string result = parsed ? script : words.Trim();
        if (local && input.Text.Length > 0 && input.SelectionLength == 0)
        {
            if (!input.Text.EndsWith("\n"))
                result = Environment.NewLine + result;
            input.CaretIndex = input.Text.Length;
        }
        Desktop.Require(input.Text.Length - input.SelectionLength + result.Length <= input.MaxLength, "听写内容过长，请先缩短任务。");
        int start = input.SelectionStart;
        string original = parsed ? input.Text.Remove(start, input.SelectionLength).Insert(start,
            (result.StartsWith(Environment.NewLine) ? Environment.NewLine : "") + words.Trim()) : null;
        input.SelectedText = result;
        if (original != null && original.Length <= input.MaxLength)
            CanRevert(original);
        input.CaretIndex = start + result.Length;
        input.Select(input.CaretIndex, 0);
        input.ScrollToEnd();
        if (focus && W.IsActive)
            input.Focus();
        Status(parsed ? "语音已整理成 " + script.Split('\n').Length + " 条指令。请核对后执行。" :
            local ? "已填入原话。请核对指令格式，也可切换到模型任务。" : "已转写到模型任务，尚未发送。");
        T("State").ToolTip = UiText.Format("听写原文  {0}", words);
        return start + (result.StartsWith(Environment.NewLine, StringComparison.Ordinal) ? Environment.NewLine.Length : 0);
    }
    void CancelVoice()
    {
        ClearSpeechChoices();
        heldPoll?.Stop();
        voiceCancel?.Cancel();
    }
}
