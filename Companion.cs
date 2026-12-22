using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

sealed partial class PanelUI
{
    Window companion;
    TextBlock talkTitle, talkStatus, talkHint, talkSpeech, talkUsage, talkRunNotice;
    TextBox phrase, reply;
    TextBlock talkPlaceholder;
    Button talkMic, talkMute, talkStop, talkHintButton, talkAct, talkRehearse, talkLink, talkReview, talkDiscard;
    UniformGrid draftActions;
    VoiceFlow flow;
    internal Func<VoiceFlow> FlowFactory = () => new VoiceFlow();
    VoiceFlowEnd? talkInterruption;
    Task<NarrationResult> talkReplay;
    bool talkPreparing;
    string draftSpeech = "";
    bool talkDraftNeedsReview;
    void ForgetConversation()
    {
        ClearCompanionContext();
        draftSpeech = "";
        talkDraftNeedsReview = false;
        phrase?.Clear();
        reply?.Clear();
        if (talkSpeech != null)
            talkSpeech.Text = "";
    }
    void ToggleCompanion()
    {
        if (mcp || voiceCancel != null || selecting || InSheet)
            return;
        if (companion?.IsVisible == true)
        {
            HideCompanion();
            return;
        }
        if (companion == null)
            BuildCompanion();
        companion.Topmost = true;
        companion.Show();
        PrepareVoice();
        if (!practiceOnly)
        {
            companion.Activate();
            phrase.Focus();
        }
        RefreshCompanion();
    }
    void HideCompanion()
    {
        if (liveCancel != null || flow != null)
            Stop("已结束语音和实时协作。");
        StopTalkReplay();
        companion?.Hide();
        ReleaseHiddenVoice();
    }
    void InterruptTalk(VoiceFlowEnd reason)
    {
        if (flow == null)
            return;
        talkInterruption ??= reason;
        flow.Interrupt(reason);
    }
    void StopTalkReplay()
    {
        if (talkReplay != null)
            _ = speaker.StopAsync();
    }
    void BuildCompanion()
    {
        var area = SystemParameters.WorkArea;
        var win = companion = new Window
        {
            Title = "RCEasyControl   ·   协作",
            Topmost = true,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Width = Math.Min(area.Width, 436),
            SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(300, area.Height - 24),
            WindowStartupLocation = WindowStartupLocation.Manual,
            FontFamily = W.FontFamily,
            FontSize = 15,
            UseLayoutRounding = true,
            Background = ColorOf("Paper"),
            Left = practiceOnly ? -14000 : Math.Max(area.Left, area.Right - 460),
            Top = practiceOnly ? -13000 : area.Top + Math.Min(90, area.Height * .08),
            ShowActivated = !practiceOnly
        };
        win.Resources.MergedDictionaries.Add(W.Resources);
        var root = new DockPanel();
        win.Content = new Border { Background = ColorOf("Paper"), BorderThickness = new Thickness(1), BorderBrush = ColorOf("Ink"), Child = root };
        var bar = new DockPanel { Background = ColorOf("Ink"), Height = 44 };
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        Button Btn(string id, string title, Action fire)
        {
            var b = new Button { Name = id, Content = title, MinHeight = 38, Padding = new Thickness(6, 6, 6, 6), Margin = new Thickness(2), FontSize = 14 };
            b.Click += (s, e) => fire();
            return b;
        }
        TextBlock Txt(string text = "", bool bold = false) => new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 23,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = ColorOf("Ink"),
            Margin = new Thickness(3, 2, 3, 5)
        };
        var hide = Btn("HideCompanion", "收起", HideCompanion);
        hide.Foreground = ColorOf("Surface");
        hide.Background = Brushes.Transparent;
        DockPanel.SetDock(hide, Dock.Right);
        bar.Children.Add(hide);
        var open = Btn("TaskWindow", "主面板", () => { RevealPanel(); if (InSheet) RevealReview(); });
        open.Foreground = ColorOf("Surface");
        open.Background = Brushes.Transparent;
        DockPanel.SetDock(open, Dock.Right);
        bar.Children.Add(open);
        var brand = Txt("RCEasyControl    /    协作", true);
        brand.Foreground = ColorOf("Surface");
        brand.Margin = new Thickness(15, 0, 0, 0);
        brand.VerticalAlignment = VerticalAlignment.Center;
        brand.Cursor = Cursors.SizeAll;
        brand.MouseLeftButtonDown += (s, e) => { if (e.LeftButton == MouseButtonState.Pressed) try { win.DragMove(); } catch (InvalidOperationException) { } };
        bar.Children.Add(brand);
        var body = new StackPanel { Margin = new Thickness(13, 12, 13, 10) };
        var footer = new StackPanel { Margin = new Thickness(13, 4, 13, 13) };
        var actions = new UniformGrid { Columns = win.Width < 334 ? 2 : 4 };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        talkTitle = Txt("", true);
        talkTitle.TextWrapping = TextWrapping.NoWrap;
        talkTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        body.Children.Add(talkTitle);
        talkStatus = Txt();
        body.Children.Add(talkStatus);
        reply = new TextBox
        {
            Name = "AssistantReply",
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 155,
            MinHeight = 45,
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(10),
            Margin = new Thickness(2, 0, 2, 7)
        };
        AutomationPropertiesShim(reply, "协作回复");
        body.Children.Add(reply);
        reply.TextChanged += (s, e) => { reply.Visibility = reply.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed; reply.ScrollToEnd(); };
        phrase = new TextBox
        {
            Name = "Say",
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalContentAlignment = VerticalAlignment.Top,
            Height = 86,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10),
            Margin = new Thickness(2, 0, 2, 6),
            MaxLength = 8000,
            ToolTip = "可以随时修改任务。Ctrl + Enter 提交，Shift + Enter 换行。"
        };
        AutomationPropertiesShim(phrase, "新指令或补充说明");
        var prompt = new Grid();
        prompt.Children.Add(phrase);
        talkPlaceholder = Txt();
        talkPlaceholder.Margin = new Thickness(16, 10, 14, 10);
        talkPlaceholder.Foreground = SystemParameters.HighContrast ? SystemColors.GrayTextBrush : new SolidColorBrush(Color.FromRgb(91, 96, 96));
        talkPlaceholder.IsHitTestVisible = false;
        prompt.Children.Add(talkPlaceholder);
        phrase.TextChanged += (s, e) =>
        {
            talkPlaceholder.Visibility = phrase.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            RefreshSupplementControls();
        };
        BuildCompanionContext(body, Btn);
        body.Children.Add(prompt);
        talkSpeech = Txt();
        body.Children.Add(talkSpeech);
        InsertTalkChoice(body);
        phrase.TextChanged += (s, e) => RefreshTalkRehearsal();
        draftActions = new UniformGrid { Rows = 1, Columns = 2 };
        draftActions.Children.Add(Btn("KeepDraft", "加入输入框", KeepSpeech));
        talkDiscard = Btn("DiscardDraft", "丢弃这段", () =>
        {
            ClearSpeechChoices();
            draftSpeech = "";
            talkDraftNeedsReview = false;
            RefreshCompanion();
        });
        draftActions.Children.Add(talkDiscard);
        body.Children.Add(draftActions);
        talkHint = Txt();
        talkHint.FontSize = 13;
        body.Children.Add(talkHint);
        var row = new UniformGrid { Rows = 1, Columns = 3 };
        talkMic = Btn("TalkMic", "连续说话", () => _ = TalkOrListen());
        talkMute = Btn("TalkMute", "静音", () => tray?.ToggleMute());
        talkLink = Btn("Live", "实时连接", () =>
        {
            if (liveCancel != null)
            {
                Stop("已断开实时协作。");
                return;
            }
            if (!practiceOnly && (!W.IsVisible || W.WindowState == WindowState.Minimized))
                RevealPanel();
            OpenRealtime();
        });
        row.Children.Add(talkMic);
        row.Children.Add(talkMute);
        row.Children.Add(talkLink);
        body.Children.Add(row);
        talkUsage = Txt();
        talkUsage.FontSize = 13;
        body.Children.Add(talkUsage);
        BuildLiveControls(body, Btn);
        talkHintButton = Btn("TalkGuide", "指给我看", () => _ = SubmitTalk(true));
        talkAct = Btn("TalkAction", "帮我做", () => _ = SubmitTalk(false));
        talkAct.Background = ColorOf("Signal");
        talkAct.FontWeight = FontWeights.Bold;
        talkRunNotice = Txt("「帮我做」和 Ctrl + Enter 会请求确认实际操作，即使主面板已勾选「仅演练」。");
        talkRunNotice.Name = "TalkRunNotice";
        talkRunNotice.FontSize = 13;
        talkRunNotice.LineHeight = 19;
        footer.Children.Add(talkRunNotice);
        talkRehearse = Btn("TalkRehearse", "演练这份草稿", () => _ = RehearseTalk());
        ToolTipService.SetShowOnDisabled(talkRehearse, true);
        footer.Children.Add(talkRehearse);
        footer.Children.Add(actions);
        var dry = C("Dry");
        RoutedEventHandler updateDry = (s, e) => RefreshTalkRehearsal();
        dry.Checked += updateDry;
        dry.Unchecked += updateDry;
        talkReview = Btn("TalkReview", "回到主窗", () => { if (liveCancel != null) _ = ReviewLive(); else if (InSheet) RevealReview(); else { RevealPanel(); input.Focus(); } });
        talkStop = Btn("TalkStop", "停止", () =>
        {
            string message = flow != null ? "已停止听写。本轮语音已丢弃，仍可继续输入或重新听写。" :
                "已停止，请核对已送达的动作。";
            CancelVoice();
            Stop(message);
        });
        talkStop.Background = new SolidColorBrush(Color.FromRgb(164, 47, 27));
        talkStop.Foreground = Brushes.White;
        actions.Children.Add(talkHintButton);
        actions.Children.Add(talkAct);
        actions.Children.Add(talkReview);
        actions.Children.Add(talkStop);
        win.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape && (flow != null || talkReplay != null))
            {
                e.Handled = true;
                InterruptTalk(VoiceFlowEnd.Cancelled);
                StopTalkReplay();
            }
            else if (e.Key == Key.F9 && !e.IsRepeat)
            {
                e.Handled = true;
                HideCompanion();
            }
            else if (e.Key == Key.F8 && !e.IsRepeat)
            {
                e.Handled = true;
                _ = TalkOrListen();
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && !e.IsRepeat)
            {
                e.Handled = true;
                if (talkAct.IsEnabled)
                    _ = SubmitTalk(false);
            }
        };
        win.Deactivated += (s, e) =>
        {
            InterruptTalk(VoiceFlowEnd.Deactivated);
            StopTalkReplay();
            if (liveCancel != null)
                MuteRealtime();
        };
        win.IsVisibleChanged += (s, e) =>
        {
            if (!win.IsVisible)
                InvalidateFollowPoint("协作浮窗已收起。" + FollowPoint.AskAgain);
        };
        win.StateChanged += (s, e) =>
        {
            if (win.WindowState == WindowState.Minimized)
                InvalidateFollowPoint("协作浮窗已最小化。" + FollowPoint.AskAgain);
        };
        win.Closed += (s, e) =>
        {
            dry.Checked -= updateDry;
            dry.Unchecked -= updateDry;
            if (liveCancel != null || flow != null)
                Stop("已结束协作。");
            InvalidateFollowPoint("协作浮窗已关闭。" + FollowPoint.AskAgain);
            StopTalkReplay();
            companion = null;
            ReleaseHiddenVoice();
            ForgetConversation();
        };
        win.SizeChanged += (s, e) =>
        {
            if (e.WidthChanged)
                actions.Columns = e.NewSize.Width < 334 ? 2 : 4;
            if (!practiceOnly && win.Top >= area.Top && win.Top < area.Bottom && win.Left >= area.Left && win.Left < area.Right && win.Top + win.ActualHeight > area.Bottom)
                win.Top = Math.Max(area.Top, area.Bottom - win.ActualHeight - 6);
        };
    }
    void RefreshCompanion()
    {
        if (companion == null || talkStatus == null || talkStop == null)
            return;
        var target = picker.SelectedItem as Target;
        bool live = liveCancel != null, listening = flow != null, hasDraft = draftSpeech.Length > 0;
        bool liveGuideOnly = live && (Guided || this.live?.GuidanceOnly == true);
        string engine = live ? "实时" : R("Model").IsChecked == true ? "模型" : "本地";
        talkTitle.Text = engine + "    /    " + (target?.ToString() ?? "请在主面板选择窗口");
        talkTitle.ToolTip = talkTitle.Text;
        talkStatus.Text = T("State").Text;
        talkStatus.ToolTip = talkStatus.Text;
        talkStatus.Foreground = statusProblem && !SystemParameters.HighContrast ? new SolidColorBrush(Color.FromRgb(147, 44, 23)) : ColorOf("Ink");
        talkPlaceholder.Text = target == null ? "在主面板选择一个窗口，再回来输入任务。" :
            live ? "继续补充要求，或发送一条新指令" :
            listening ? "正在听写，结束后可在这里修改文字。" :
            engine == "本地" ? "例如，查询按钮在哪里？\n按 F8 连续说话" : "描述想完成的任务，或询问下一步怎么做。";
        talkSpeech.Visibility = listening || hasDraft && talkChoice?.Showing != true ? Visibility.Visible : Visibility.Collapsed;
        if (!listening)
            talkSpeech.Text = draftSpeech;
        draftActions.Visibility = !listening && hasDraft ? Visibility.Visible : Visibility.Collapsed;
        talkHint.Text = live ? (livePaused ? "已停止收音与跟随，文字草稿仍保留。" :
            liveGuideOnly ? "先发送指令，收到控件建议后点「指给我看」。请自行操作。" :
            "「指给我看」标位置。要执行，请另行核对建议。") :
            listening ? "可说「撤回上一句」「结束语音协作」。离开浮窗将丢弃本次听写。" :
            working ? "可输入新要求并点「改方向」打断。已送达的动作不会自动撤销。" :
            followPoint != null && followRevision == revision
                ? followPoint.Hint :
            Is("Dry") ? "「指给我看」只做引导。" : "「指给我看」只做引导。实际操作会先请求确认。";
        talkMic.Content = live ? (liveMicReserved || liveMicPreparation != null ? "停止收音" : "语音直传") : listening ? "结束说话" : working ? "改口说话" : "连续说话";
        talkMic.ToolTip = !live && prefs.Voice == StreamingVoice.Language ? VoiceWarmthText(StreamingVoice.ModelState) : null;
        talkMute.Content = Muted ? "恢复收音" : "静音";
        talkMute.IsEnabled = tray != null && !practiceOnly;
        talkMic.IsEnabled = !liveReviewing && (listening || liveMicReserved || liveMicPreparation != null || target != null && !Muted && !hasDraft && voiceCancel == null &&
            !selecting && !installingVoice && (!InSheet || working) && (!live || realtimeMicAllowed && NewLiveTurn));
        talkLink.Content = live ? "断开连接" : "实时连接";
        talkLink.IsEnabled = live || !listening && !working && !InSheet && !hasDraft && target != null && voiceCancel == null;
        talkHintButton.Content = live ? "补充说明" : "指给我看";
        if (!live)
            talkHintButton.ToolTip = null;
        talkAct.Content = live ? "发送指令" : working ? "改方向" : "帮我做";
        talkReview.Content = live ? "核对建议" : InSheet ? "去确认" : "主面板";
        talkReview.Visibility = liveGuideOnly ? Visibility.Collapsed : Visibility.Visible;
        talkHintButton.IsEnabled = talkAct.IsEnabled = target != null && !listening && !hasDraft && voiceCancel == null &&
            (live ? NewLiveTurn : !InSheet || working);
        talkReview.IsEnabled = live ? !liveGuideOnly && liveSuggestion != null && !InSheet : !listening;
        talkStop.IsEnabled = working || live || liveAuthorizing || listening || drawing != null || voiceCancel != null || talkReplay != null || talkChoice?.Showing == true;
        talkUsage.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        RefreshLiveControls();
        phrase.IsReadOnly = listening || voiceCancel != null;
        RefreshTalkRehearsal();
        RefreshCompanionContext();
    }
    void RefreshTalkRehearsal()
    {
        if (companion == null || talkRehearse == null)
            return;
        bool live = liveCancel != null;
        talkRunNotice.Visibility = !live && Is("Dry") && !working ? Visibility.Visible : Visibility.Collapsed;
        talkRehearse.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        string problem = TalkRehearsalProblem(phrase.Text.Trim());
        talkRehearse.IsEnabled = problem == null;
        talkRehearse.ToolTip = problem ?? "检查草稿中的步骤，保留输入文字。";
    }
    string TalkRehearsalProblem(string text)
    {
        if (liveCancel != null || liveAuthorizing)
            return "实时协作中无法演练草稿。";
        if (R("Local").IsChecked != true || Guided)
            return "请在主面板选择「本地指令」及后台、自动或前台模式。";
        if (!Is("Dry"))
            return "请在主面板勾选「仅演练」。";
        if (working || InSheet || selecting || flow != null || voiceCancel != null || talkReplay != null)
            return "请先结束当前任务、确认或听写。";
        if (picker.SelectedItem is not Target)
            return "请先在主面板选择目标窗口。";
        if (draftSpeech.Length != 0 || PendingSpeech(phrase).Count != 0)
            return "请先核对听写草稿，写明准确的控件名称或编号。";
        if (text.Length == 0)
            return "请先输入要演练的指令。";
        if (FollowPoint.Parse(text) != FollowPoint.Request.None)
            return "演练时请直接写明控件名称或编号。";
        return null;
    }
    async Task RehearseTalk()
    {
        if (companion?.IsVisible != true)
            return;
        var text = phrase.Text.Trim();
        if (TalkRehearsalProblem(text) != null || picker.SelectedItem is not Target target)
            return;
        if (Spoken.TryConvert(text, out var script))
            text = script;
        // With no explicit companion guidance choice, Local uses the main panel's Dry setting.
        await RunTalkTask(target, text, null, local: true);
    }
    void KeepSpeech()
    {
        if (flow != null || draftSpeech.Length == 0)
            return;
        string next = (phrase.Text.Length == 0 ? "" : phrase.Text.TrimEnd() + Environment.NewLine) + draftSpeech;
        if (next.Length > phrase.MaxLength)
        {
            Status("输入过长，请先缩短现有文字。", true);
            return;
        }
        phrase.Text = next;
        if (talkDraftNeedsReview)
            HoldSpeech(phrase, draftSpeech);
        phrase.CaretIndex = next.Length;
        draftSpeech = "";
        talkDraftNeedsReview = false;
        RefreshCompanion();
        phrase.Focus();
    }
    async Task TalkOrListen()
    {
        if (flow != null)
        {
            if (talkPreparing)
            {
                InterruptTalk(VoiceFlowEnd.Cancelled);
                Status("已取消启动听写。释放后可重试，也可直接输入。");
            }
            else if (flow.IsListening)
            {
                flow.Finish();
                Status("正在结束听写，等待最后一句转写。");
            }
            return;
        }
        if (liveCancel != null)
        {
            ToggleRealtimeMic();
            return;
        }
        if (recording != null || Muted || voiceCancel != null || installingVoice || (!working && InSheet) || selecting || draftSpeech.Length != 0)
        {
            Status("请结束其他听写、取消静音或处理当前草稿。", true);
            return;
        }
        if (picker.SelectedItem is not Target target || companion?.IsVisible != true)
            return;
        if (working)
            Stop("已停止旧任务。请说出新的要求。");
        ClearSpeechChoices();
        VoiceFlow recognizer;
        try { recognizer = FlowFactory(); }
        catch (Exception)
        {
            Status(TalkEndMessage(VoiceFlowEnd.Failed), true);
            return;
        }
        using var currentFlow = flow = recognizer;
        talkInterruption = null;
        talkPreparing = true;
        recording = this;
        bool keepFollow = followPoint != null && followRevision == revision;
        var id = ++revision;
        if (keepFollow)
            followRevision = id;
        var speechScope = SpeechContext();
        bool localMode = R("Local").IsChecked == true;
        var evidence = localMode ? new PilotVoice.FinalEvidence() : null;
        IReadOnlyList<string> alternatives = null;
        long speechVersion = speechChoiceVersion;
        ContextSpeech.Assessment speechAssessment = null;
        bool Current() => id == revision && flow == currentFlow && picker.SelectedItem == target && !Muted && companion?.IsVisible == true;
        ClearDrawing();
        EndRegion();
        Busy(true);
        B("Stop").Content = "取消语音协作";
        using var entry = Ledger.Shared.BeginTask(ActivityJournal.TaskKind.VoiceCommand);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var meter = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
        string heard = "", hint = "";
        using var lead = prefs.VoicePreview && SpeechPolicy()
            ? new SpeechPreview(this, () => Current() && talkInterruption == null && currentFlow.IsListening, value => hint = value)
            : null;
        meter.Tick += (s, e) =>
        {
            if (id != revision || currentFlow != flow)
                return;
            var level = currentFlow.Meter.TakePeak();
            talkSpeech.Text = "本机听写    " + watch.Elapsed.ToString(@"mm\:ss") + " / 00:45     " + level + "%\n" + heard +
                (currentFlow.IsListening && hint.Length > 0 ? "\n" + hint : "");
        };
        meter.Start();
        Status("正在本机听写，语音只进入待确认草稿。");
        string replayText = null;
        try
        {
            await QuietForInputAsync();
            if (!Current())
                return;
            talkPreparing = false;
            var result = talkInterruption.HasValue ? null : await currentFlow.StartAsync(prefs.Voice, draft =>
            {
                if (W.Dispatcher.HasShutdownStarted)
                    return;
                W.Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (!Current() || talkInterruption.HasValue || !currentFlow.IsCurrent(draft))
                        return;
                    heard = string.Join("  ", draft.Segments);
                    if (heard.Length > 152)
                        heard = "…" + heard.Substring(heard.Length - 151);
                    hint = "";
                    lead?.Feed(draft, () => currentFlow.IsCurrent(draft));
                }));
            }, evidence);
            if (!Current())
                return;
            var end = talkInterruption ?? result.End;
            var segments = talkInterruption.HasValue ? Array.Empty<string>() : result.Segments;
            bool ok = end != VoiceFlowEnd.Failed && end != VoiceFlowEnd.FinishTimedOut && segments.Count > 0;
            Ledger.Record(entry, ActivityJournal.PhaseKind.Voice, watch, ok);
            entry.Complete(ok);
            string raw = string.Join(Environment.NewLine, segments);
            bool final = end == VoiceFlowEnd.Finished || end == VoiceFlowEnd.EndOfInput;
            if (localMode && final && segments.Count == 1 && speechScope == null && lead != null)
                speechScope = CreateSpeechScope(await lead.ForFinal(), true, id);
            if (!Current() || talkInterruption.HasValue && segments.Count > 0)
                return;
            draftSpeech = raw;
            if (localMode && draftSpeech.Length > 0)
            {
                evidence.TryGetSingle(draftSpeech, out alternatives);
                var follow = FollowPoint.Parse(draftSpeech);
                if (follow != FollowPoint.Request.None)
                {
                    // 指代词沿用引导时的身份，听写候选不把它改写成别的控件名称。
                    if (follow == FollowPoint.Request.Unclear || !final || segments.Count != 1 ||
                        evidence.Unusable || alternatives.Count != 0)
                        speechAssessment = new ContextSpeech.Assessment(ContextSpeech.Outcome.Ambiguous);
                }
                else if (final && segments.Count == 1 && !evidence.Unusable &&
                    CanShowSpeechChoice(companion, speechScope, speechVersion, id) && speechScope != null)
                    speechAssessment = speechScope.Context.Assess(draftSpeech, alternatives, speechScope.Preview);
                else if ((evidence.Unusable || !final || segments.Count > 1 || lead != null || speechScope != null) &&
                    SpeechHasChanges(draftSpeech) || ContextSpeech.UnverifiedOriginal(draftSpeech, alternatives) && segments.Count == 1)
                    speechAssessment = new ContextSpeech.Assessment(ContextSpeech.Outcome.Ambiguous);
            }
            talkDraftNeedsReview = speechAssessment?.KeepsOriginal == true;
            if (end == VoiceFlowEnd.Replay)
                replayText = result.ReplayText;
            Status(TalkEndMessage(end, result == null), end == VoiceFlowEnd.Failed || end == VoiceFlowEnd.FinishTimedOut);
        }
        catch (Exception) { if (id == revision) Status(TalkEndMessage(VoiceFlowEnd.Failed), true); }
        finally
        {
            meter.Stop();
            lead?.Dispose();
            talkPreparing = false;
            talkInterruption = null;
            if (flow == currentFlow)
                flow = null;
            if (recording == this)
                recording = null;
            if (id == revision)
                Busy(false);
            if (!working && drawing == null)
                poll.Stop();
            RefreshCompanion();
        }
        ShowTalkSpeechChoice(speechScope, speechAssessment, draftSpeech, alternatives, speechVersion, id);
        if (id == revision && recording == null && companion?.IsVisible == true && !string.IsNullOrWhiteSpace(replayText))
        {
            var replay = talkReplay = speaker.ReadSelectionAsync(replayText, NarrationSelectionSource.LocalReadAction,
                NarrationPrivacy.ReviewedNonSensitive, SpeechOutput);
            RefreshCompanion();
            try
            {
                await replay;
            }
            finally
            {
                if (talkReplay == replay)
                    talkReplay = null;
                RefreshCompanion();
            }
        }
    }
    string TalkEndMessage(VoiceFlowEnd end, bool cancelledBeforeStart = false)
    {
        bool hasDraft = draftSpeech.Length > 0;
        string recover = hasDraft ? "请核对已转写的片段，可加入输入框或丢弃后重说。" : "可重新听写或直接输入。";
        switch (end)
        {
            case VoiceFlowEnd.Deactivated: return "已离开浮窗，本轮听写已丢弃。可返回浮窗重新听写。";
            case VoiceFlowEnd.Cancelled:
                return (cancelledBeforeStart ? "已取消启动听写。" : "已取消本轮听写。") + "可重新听写或直接输入。";
            case VoiceFlowEnd.Stopped: return "已停止听写。" + recover;
            case VoiceFlowEnd.FinishTimedOut: return "最后一句转写超时。" + recover;
            case VoiceFlowEnd.Failed:
                string check = prefs.Voice == StreamingVoice.Language ? "请检查增强语音包，或在设置中改用 Windows 听写。" :
                    "请检查本机听写语言、麦克风权限和占用情况。";
                return "语音识别失败。" + recover + "\n" + check;
            default:
                return talkDraftNeedsReview ? UnclearSpeech :
                    hasDraft ? "已听完。核对后点击「加入输入框」。" : "没有听到可用的文字。" + recover;
        }
    }
    async Task SubmitTalk(bool guide)
    {
        if (companion?.IsVisible != true || flow != null || draftSpeech.Length > 0 || mcp || voiceCancel != null || selecting)
            return;
        var text = phrase.Text.Trim();
        var follow = FollowPoint.Parse(text);
        if (liveCancel != null)
        {
            if (follow == FollowPoint.Request.None || guide && liveReady && live.TextDirection != null)
                await SendLive(text, guide);
            else
                Status("实时指令请写明控件名称。可用「补充说明」续接本轮文字，或用「核对建议」查看可执行的建议。", true);
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            phrase.Focus();
            Status("请先输入或说出指令。");
            return;
        }
        if (!CanSubmitSpeech(phrase))
        {
            if (follow != FollowPoint.Request.None)
                ForgetFollowPoint(FollowPoint.AskAgain);
            return;
        }
        if (working)
        {
            Stop("旧任务已停止。请先核对是否已有操作送达。");
            Status("已打断，保留新要求。请先确认现状，再点「帮我做」或「指给我看」。");
            return;
        }
        if (InSheet)
            return;
        // A reviewed model continuation refers to prior user text, never to a stored local control.
        // BeginCompanionTurn rechecks scope, provenance and expiry before requesting read consent.
        bool modelContinuation = CanChooseContinuation && companionContext.Armed;
        if (follow != FollowPoint.Request.None && !modelContinuation)
        {
            if (follow == FollowPoint.Request.Unclear)
            {
                ForgetFollowPoint(FollowPoint.AskAgain);
                Status("这句话可能包含否定、多个动作或不明确的位置。请用完整按钮名称重新指定。", true);
            }
            else if (R("Local").IsChecked != true)
                Status("当前模式无法沿用本机标记。请明确指定控件，或在模型模式中先选「继续上次」。", true);
            else
                await FollowControl(picker.SelectedItem as Target, text, guide);
            return;
        }
        if (picker.SelectedItem is not Target target)
            return;
        if (ToneCommand(text))
        {
            phrase.Clear();
            return;
        }
        if (LocalGuide.Parse(text).Intent == LocalGuide.Intent.ClearMarks)
        {
            ClearMarks();
            phrase.Clear();
            return;
        }
        bool local = R("Local").IsChecked == true;
        if (local && !guide && Spoken.TryConvert(text, out var script))
            text = script;
        await RunTalkTask(target, text, guide, local);
    }
    async Task RunTalkTask(Target target, string text, bool? guide, bool local)
    {
        if (text.Length > input.MaxLength)
        {
            Status("指令过长。", true);
            return;
        }
        reply.Clear();
        var window = companion;
        var turn = local ? null : BeginCompanionTurn(target, text);
        if (!local && turn == null)
            return;
        var run = Local(false, false, text, guide, turn, local && guide == false ? phrase : null);
        var id = revision;
        await run;
        if (companion == window && revision == id && picker.SelectedItem == target && liveCancel == null && !working && !statusProblem)
        {
            if (local && guide == true && followPoint != null && followRevision == id && phrase.Text.Trim() == text)
                phrase.Clear();
            if (log.Text.Length > 0)
                reply.Text = log.Text.Length > 1000 ? "…" + log.Text.Substring(log.Text.Length - 999) : log.Text;
        }
    }
    async Task FollowControl(Target target, string text, bool guide)
    {
        var point = followPoint;
        if (target == null || point == null || followRevision != revision)
        {
            Status(point == null ? followProblem : "刚才的引导已结束。" + FollowPoint.AskAgain, true);
            return;
        }
        bool? desired = FollowPoint.Desired(FollowPoint.Parse(text));
        if (point.IsSwitch != desired.HasValue)
        {
            Status(point.IsSwitch ? "请明确说打开它或关闭它。不会按猜测切换。" : "刚才指示的是按钮。请明确指定要切换的控件。", true);
            return;
        }
        if (!guide)
            ForgetFollowPoint("刚才的位置已用于一次核对。" + FollowPoint.AskAgain);
        activeFollow = point;
        try
        {
            await ReadTool(target, "正在核对刚才的位置", async (scope, id, ct) =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(point.Remaining(followNow()));
                var token = deadline.Token;
                try
                {
                    // A follow-up action reserves this window through review and readback.
                    // Keep the original deadline active while waiting for another run.
                    using var turn = guide ? null : await WindowQueue.Enter(target, note => Status(note), token);
                    CheckGuide(id, target, token);
                    var frame = await scope.Read(false, false, token, false);
                    CheckGuide(id, target, token);
                    var item = point.Revalidate(frame.View, followNow());
                    Present(frame);
                    if (guide)
                    {
                        await ShowGuide(id, frame, item, null, "#" + item.id + "   " + item.name, token);
                        CheckGuide(id, target, token);
                        followRevision = id;
                        if (phrase.Text.Trim() == text)
                            phrase.Clear();
                        return;
                    }
                    Mark(frame, item, null);
                    if (desired.HasValue && item.checkState == desired)
                    {
                        if (phrase.Text.Trim() == text)
                            phrase.Clear();
                        Status(desired.Value ? "当前已勾选，无需操作。" : "当前未勾选，无需操作。");
                        return;
                    }
                    var result = await scope.Act(frame, new Step { id = item.id, op = point.IsSwitch ? "toggle" : "press" }, null, false,
                        review =>
                        {
                            review.Message += "\n\n刚才指示的位置    左 " + Math.Round(item.bounds.Left) + "    上 " + Math.Round(item.bounds.Top);
                            return W.Dispatcher.InvokeAsync(() => Confirm(scope, review, token)).Task.Unwrap();
                        },
                        token, false, false, view => point.RevalidateForDispatch(view, followNow()), desired);
                    CheckGuide(id, target, ct);
                    Present(result);
                    ResetGuideBindings();
                    if (phrase.Text.Trim() == text)
                        phrase.Clear();
                    Status(desired.HasValue ? (desired.Value ? "已读回复选框，当前已勾选。" : "已读回复选框，当前未勾选。") : "已完成所选操作并重新读取窗口。");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
                {
                    throw new InvalidOperationException(scope.StopWarning ?? FollowPoint.Expired);
                }
            }, guide ? ActivityJournal.TaskKind.Read : ActivityJournal.TaskKind.Control);
        }
        finally
        {
            if (activeFollow == point)
                activeFollow = null;
        }
    }
}
