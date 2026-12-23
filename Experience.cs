using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

sealed partial class PanelUI : ITrayPanel
{
    static TrayCommands tray;
    static bool quickCompanion;
    static bool Muted => tray?.MicrophoneMuted == true;
    readonly Narrator speaker = new Narrator();
    bool Guided => !mcp && R("Guide").IsChecked == true;
    InputPolicy SelectedRoute => Is("Strict") ? InputPolicy.Background :
        R("Together").IsChecked == true ? InputPolicy.Foreground :
        R("Automatic").IsChecked == true ? InputPolicy.Automatic : InputPolicy.Compatible;
    static readonly string[] Paces = { "均衡", "放慢，便于跟看", "快速" };
    static readonly string[] Tones = { "深色底 · 白字", "浅色底 · 黑字", "黑底 · 黄字", "深蓝底 · 白字" };
    bool observing, routeChange;
    internal static TrayCommands InstallTray(Application application)
    {
        try
        {
            tray = new TrayCommands(application.Dispatcher, muted =>
            {
                if (muted)
                    foreach (var panel in desks.ToArray())
                        panel.MuteInputs();
                RefreshVoiceInputAvailability();
                foreach (var panel in desks.ToArray())
                    panel.RefreshCompanion();
            }, () => { StopAll(); StreamingVoice.Shutdown(); application.Shutdown(); });
            tray.ShortcutOverride = panel =>
            {
                if (!quickCompanion || !(panel is PanelUI active))
                    return false;
                active.Summon();
                return true;
            };
            return tray;
        }
        catch { return null; }
    }
    void MuteInputs()
    {
        if (room != null) MuteRoom(room);
        CancelVoice();
        InterruptTalk(VoiceFlowEnd.Cancelled);
        StopTalkReplay();
        MuteRealtime();
        lesson?.Mute();
        Status("麦克风已静音。");
    }
    static void StopAll()
    {
        foreach (var panel in desks.ToArray())
        {
            panel.CancelVoice();
            panel.CancelWindowTasks();
            if (panel.room != null || panel.priorTurn != null || panel.working || panel.flow != null || panel.liveCancel != null || panel.liveAuthorizing || panel.drawing != null || panel.selecting)
                panel.Stop("已停止后续操作，已送达的动作请先核对。");
            else
                _ = panel.speaker.StopAsync();
        }
    }
    void InstallCollaboration()
    {
        if (mcp)
            return;
        foreach (var name in new[] { "Silent", "Automatic", "Together", "Guide" })
        {
            R(name).Checked += (s, e) =>
            {
                if (initializing || routeChange)
                    return;
                routeChange = true;
                try
                {
                    C("Strict").IsChecked = R("Silent").IsChecked == true || Guided;
                    C("Dry").IsChecked = !ConsumerMode;
                    ClearDrawing();
                    PolicyChanged();
                    RefreshCompanion();
                }
                finally { routeChange = false; }
            };
        }
        Click("Companion", ToggleCompanion);
        Click("Diagnostics", Diagnostics);
        Click("Actions", SurfaceTools);
        InstallCanvasTools();
        W.Loaded += (s, e) =>
        {
            if (tray == null || practiceOnly)
                return;
            bool first = tray.Primary == null;
            if (first)
                quickCompanion = prefs.QuickCompanion;
            tray.Attach(this);
            if (!first || string.IsNullOrWhiteSpace(prefs.PanelKey))
                return;
            try
            {
                if (!tray.TrySetHotkey(ParseKey(prefs.PanelKey), out var error))
                    Status(error, true);
            }
            catch { Status("无法启用已保存的快捷键，请打开设置重新选择。", true); }
        };
        W.Activated += (s, e) => { if (!practiceOnly && W.IsLoaded) tray?.MakePrimary(this); };
        W.Closed += (s, e) =>
        {
            if (!practiceOnly)
                tray?.Detach(this);
            companion?.Close();
            speaker.Dispose();
            ForgetTarget();
        };
        W.StateChanged += (s, e) =>
        {
            if (W.WindowState == WindowState.Minimized && (observing || liveCancel != null || flow != null))
                Stop("已结束观察或协作。恢复后可重新开启。");
        };
    }
    void ApplyRouteText(bool model)
    {
        if (mcp)
            return;
        Visible("Dry", !ConsumerMode && !Guided);
        if (Guided)
        {
            T("ModeHint").Text = UiText.Text("只指出位置和做法，由你操作。");
            B("Run").Content = UiText.Text("指给我看");
            T("Placeholder").Text = model ? UiText.Text("例如，图表的类型在哪里改？") : UiText.Text("例如，帮我指一下查询按钮在哪");
        }
        else if (SelectedRoute == InputPolicy.Automatic || SelectedRoute == InputPolicy.Foreground)
        {
            bool automatic = SelectedRoute == InputPolicy.Automatic;
            T("ModeHint").Text = automatic ? UiText.Text("先走后台，需要前台时等你确认。") : UiText.Text("切回目标再执行，动键鼠即可接管。");
            if (!Is("Dry"))
                B("Run").Content = automatic ? UiText.Text("自动执行") : UiText.Text("前台协作");
        }
    }
    void EndExtras()
    {
        lesson?.End();
        InterruptTalk(VoiceFlowEnd.Cancelled);
        EndRealtime();
        ClearDrawing();
        EndRegion();
        _ = speaker.StopAsync();
        observing = false;
    }
    void ForgetTarget()
    {
        if (mcp)
            return;
        InterruptTalk(VoiceFlowEnd.SessionChanged);
        StopTalkReplay();
        EndRealtime();
        ClearDrawing();
        EndRegion();
        ResetGuideBindings();
        ForgetConversation();
        RefreshCompanion();
    }
    TrayPanelState ITrayPanel.ReadTrayState()
    {
        bool open = W.IsVisible && W.WindowState != WindowState.Minimized;
        bool free = room == null && !working && !MoreWork && voiceCancel == null && flow == null && liveCancel == null && !InSheet && !selecting;
        return new TrayPanelState(open, !InSheet && !selecting, !free || drawing != null || priorTurn != null, free, free);
    }
    void ITrayPanel.SetTrayOpen(bool open)
    {
        if (open)
            RevealPanel();
        else
        {
            // Hiding the regular panel is a presentation choice. Keep its task
            // rows and visible microphone bar alive. A screen-sharing session
            // with no persistent indicator must still end when hidden.
            if (ConsumerMode && liveCancel == null && !observing && (room == null || room.Bar != null))
            {
                companion?.Hide();
                W.Hide();
                return;
            }
            CancelWindowTasks();
            if (observing || liveCancel != null || working || room != null)
                Stop("已暂停任务，重新打开后请核对。");
            InterruptTalk(VoiceFlowEnd.Cancelled);
            StopTalkReplay();
            CancelVoice();
            companion?.Hide();
            W.Hide();
        }
    }
    void ITrayPanel.StopFromTray()
    {
        CancelWindowTasks();
        CancelVoice();
        Stop("已停止，已送达的动作请先核对。");
    }
    void ITrayPanel.OpenTraySettings() => Settings();
    void ITrayPanel.OpenTrayFeedback()
    {
        FeedbackPage();
    }
    void FeedbackPage()
    {
        BeginSheet("反馈问题", "知道了", BackSheet);
        Visible("Decline", false);
        var version = PreferenceText("RCEasyControl " + AppVersion, 16, true);
        AutomationProperties.SetAutomationId(version, "FeedbackVersion");
        Body.Children.Add(PreferenceGroup(version));
        Line("请附 Windows 版本、出问题的应用、复现步骤和错误提示。");
        DetailLogRow("FeedbackLogs", "查看本机记录，按需复制或导出", FeedbackPage);
        Line("发送前请去掉账号、密钥和敏感窗口内容。");
        var address = Field("问题反馈地址", "https://github.com/RulerCor/RCEasyControl/issues");
        address.IsReadOnly = true;
        address.ClearValue(FrameworkElement.HeightProperty);
        address.MinHeight = 44;
        address.FontSize = 15;
        address.TextWrapping = TextWrapping.Wrap;
        PreferenceBrush(address, Control.BackgroundProperty, "Field", "Paper");
    }
    void RevealPanel()
    {
        if (!W.IsVisible)
            W.Show();
        if (W.WindowState == WindowState.Minimized)
            W.WindowState = WindowState.Normal;
        W.Activate();
    }
    void RevealReview()
    {
        if (companion != null)
            companion.Topmost = false;
        RevealPanel();
        B("Decline").Focus();
    }
    static TrayHotkey? ParseKey(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;
        KeyGesture gesture;
        try
        {
            gesture = (KeyGesture)new KeyGestureConverter().ConvertFromInvariantString(input.Trim());
        }
        catch { throw new InvalidOperationException("组合键格式示例为 Ctrl+Alt+R。"); }
        Desktop.Require(gesture != null && gesture.Key != Key.None, "请指定完整组合键。");
        var key = new TrayHotkey(gesture.Modifiers, gesture.Key);
        var error = key.Validate();
        Desktop.Require(error == null, error ?? "");
        return key;
    }
    void SaveAndBind(Preferences edited)
    {
        var key = ParseKey(edited.PanelKey);
        if (tray == null || practiceOnly)
            store.Save(edited);
        else if (!tray.TrySetHotkey(key, out var error, () => store.Save(edited)))
            throw new InvalidOperationException(error);
        if (tray != null && !practiceOnly)
            quickCompanion = edited.QuickCompanion;
    }
    ComboBox SelectOption(string label, string[] entries, int index)
    {
        Line(label, true);
        var box = new ComboBox
        {
            ItemsSource = entries,
            SelectedIndex = Math.Max(0, Math.Min(entries.Length - 1, index)),
            Height = 40,
            Padding = new Thickness(8),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationPropertiesShim(box, label);
        Body.Children.Add(box);
        return box;
    }
    Action<Preferences> CollaborationSettings()
    {
        Line("协作与快捷键", true);
        var open = Field("全局打开或收起面板，留空关闭", prefs.PanelKey, 80);
        open.ToolTip = UiText.Text("例如 Ctrl+Alt+R");
        var summon = Flag("用此快捷键在当前应用旁打开协作浮窗", prefs.QuickCompanion);
        Line("启用后只预选当前窗口。麦克风和画面保持关闭，除非你另行开启。再次按键可停止当前任务并收起浮窗。");
        var pace = SelectOption("动作速度", Paces, prefs.Pace);
        Line("影响跟看间隔、拖动速度和动作后的等待。不会自动更换模型。");
        var secondary = Field("快速模型名称，可选", prefs.FastModel, 180);
        var quick = Flag("使用同一接口下的快速模型", prefs.ChooseFastModel);
        Line("模型由服务商提供，费用和响应时间随所选模型而变。");
        var custom = Field("自定义偏好，仅在同意模型任务时发送", prefs.Directions, 1600);
        custom.AcceptsReturn = true;
        custom.TextWrapping = TextWrapping.Wrap;
        custom.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        custom.Height = 104;
        Line("例如，优先选择不改动原文档的做法。请勿填写密钥。设置保存在当前 Windows 账户。");
        var tone = SelectOption("桌面标注配色", Tones, prefs.CaptionTone);
        var early = Flag("听写时在选定窗口预查控件，仅读取，不上传", prefs.VoicePreview);
        var read = Flag("朗读任务阶段和确认提醒", prefs.ReadStages);
        read.FontSize = 15;
        var narration = new StackPanel();
        Body.Children.Add(DetailDisclosure("朗读声音与音量", narration));
        narration.Children.Add(PreferenceText("本机朗读声音", 15, true));
        var names = new ComboBox
        {
            MinHeight = 44, FontSize = 15, Padding = new Thickness(8),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationPropertiesShim(names, "朗读声音");
        names.Items.Add("自动选择，优先中文");
        if (!string.IsNullOrEmpty(prefs.Speaker))
            names.Items.Add(prefs.Speaker);
        names.SelectedIndex = names.Items.Count - 1;
        narration.Children.Add(names);
        var voiceIssue = PreferenceText("");
        AutomationProperties.SetLiveSetting(voiceIssue, AutomationLiveSetting.Polite);
        voiceIssue.Visibility = Visibility.Collapsed;
        narration.Children.Add(voiceIssue);
        _ = FillVoices(names, voiceIssue);
        var rate = NarrationNumber(narration, "语速，−10 至 10", prefs.SpeechRate);
        var volume = NarrationNumber(narration, "朗读音量，0 至 100", prefs.SpeechVolume);
        return result =>
        {
            result.PanelKey = open.Text.Trim();
            result.QuickCompanion = summon.IsChecked == true;
            Desktop.Require(!result.QuickCompanion || result.PanelKey.Length > 0, "请填写面板快捷键，或关闭快捷键唤起浮窗。");
            result.Pace = pace.SelectedIndex;
            result.CaptionTone = tone.SelectedIndex;
            result.Directions = custom.Text.Trim();
            result.FastModel = secondary.Text.Trim();
            result.ChooseFastModel = quick.IsChecked == true;
            Desktop.Require(!result.ChooseFastModel || result.FastModel.Length != 0, "请填写快速模型名称或关闭快速模型。");
            result.VoicePreview = early.IsChecked == true;
            result.ReadStages = read.IsChecked == true;
            result.Speaker = names.SelectedIndex > 0 ? names.SelectedItem.ToString() : "";
            Desktop.Require(int.TryParse(rate.Text, out result.SpeechRate) && result.SpeechRate >= -10 && result.SpeechRate <= 10, "请填写 −10 至 10 的语速。");
            Desktop.Require(int.TryParse(volume.Text, out result.SpeechVolume) && result.SpeechVolume >= 0 && result.SpeechVolume <= 100, "请填写 0 至 100 的音量。");
        };
    }
    TextBox NarrationNumber(Panel parent, string label, int current)
    {
        var title = PreferenceText(label, 15, true);
        title.Margin = new Thickness(0, 8, 0, 3);
        parent.Children.Add(title);
        var field = new TextBox
        {
            Text = current.ToString(CultureInfo.InvariantCulture),
            MaxLength = 3, MinHeight = 44, FontSize = 15
        };
        AutomationPropertiesShim(field, label);
        AutomationProperties.SetLabeledBy(field, title);
        PreferenceBrush(field, Control.BackgroundProperty, "Field", "Paper");
        parent.Children.Add(field);
        return field;
    }
    async Task FillVoices(ComboBox names, TextBlock issue)
    {
        try
        {
            foreach (var voiceName in await Narrator.GetInstalledVoicesAsync())
                if (!names.Items.Contains(voiceName.Name))
                    names.Items.Add(voiceName.Name);
        }
        catch
        {
            const string message = "无法列出本机声音。";
            names.ToolTip = message;
            PreferenceStatus(issue, message, true);
        }
    }
    NarrationSettings SpeechOutput => new NarrationSettings(prefs.Speaker, prefs.SpeechRate, prefs.SpeechVolume);
    void Announce(NarrationStage phase)
    {
        if (!mcp && prefs.ReadStages && flow == null && recording == null && liveCancel == null && W.IsActive)
            _ = speaker.AnnounceStageAsync(phase, SpeechOutput);
    }
    async Task SpeakSelection()
    {
        if (working || InSheet || voiceCancel != null || liveCancel != null || flow != null)
            return;
        if (recording != null)
        {
            Status("请先结束收音，再朗读选区。", true);
            return;
        }
        string text = input.SelectedText;
        if (string.IsNullOrWhiteSpace(text))
            text = log.SelectedText;
        if (string.IsNullOrWhiteSpace(text))
        {
            Status("请先选择要朗读的文字。", true);
            return;
        }
        if (text.Length > 2000)
        {
            Status("一次最多朗读 2000 字符。", true);
            return;
        }
        bool accepted = false;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginSheet("朗读以下文字？", "仅在本机朗读", () => { accepted = true; Dismiss(); }, () => tcs.TrySetResult(accepted));
        Line("会通过本机扬声器或耳机读出这段文字。请先确认周围环境适合播放。");
        var selection = PreferenceText(text, 16);
        AutomationProperties.SetAutomationId(selection, "NarrationSelectionPreview");
        Body.Children.Add(PreferenceGroup(selection));
        if (!await tcs.Task || !VoiceSurfaceOpen || recording != null)
            return;
        var result = await speaker.ReadSelectionAsync(text, NarrationSelectionSource.LocalReadAction, NarrationPrivacy.ReviewedNonSensitive, SpeechOutput);
        if (result == NarrationResult.NoVoice || result == NarrationResult.Failed || result == NarrationResult.Rejected)
            Status("朗读未完成，请检查选区与 Windows 语音设置。", true);
    }
    void Diagnostics()
    {
        if (working || mcp || InSheet || voiceCancel != null || flow != null || liveCancel != null)
            return;
        BeginSheet("耗时与任务记录", "完成", BackSheet);
        Visible("Decline", false);
        var snapshot = Ledger.Shared.GetSnapshot();
        DetailLogRow("DiagnosticLogs", "查看或导出本机故障记录", Diagnostics);
        if (snapshot.Tasks.Count == 0)
            Line(snapshot.ActiveTasks > 0 ? "任务正在运行，结束后会显示用时。" : "还没有任务记录。完成一次任务或离线练习后可在这里查看。", true);
        else
        {
            Line("最近任务", true);
            foreach (var task in snapshot.Tasks.OrderByDescending(task => task.Id).Take(16))
            {
                var phases = new StackPanel();
                phases.Children.Add(PreferenceText(UiText.Format("记录编号 {0}", task.Id), 14));
                if (task.Phases.Count == 0)
                    phases.Children.Add(PreferenceText("没有单独记录阶段用时。"));
                foreach (var phase in task.Phases)
                    phases.Children.Add(PreferenceText(UiText.Format("{0}，{1} 次，合计 {2}",
                        ActivityJournal.PhaseLabel(phase.Kind), phase.Count, DiagnosticDuration(phase.Total))));
                string category = ActivityJournal.TaskLabel(task.Kind);
                string result = UiText.Choose(task.Succeeded ? "Completed" : "Stopped", task.Succeeded ? "完成" : "中止");
                string elapsed = DiagnosticDuration(task.Elapsed);
                var taskDetails = DetailDisclosure(category + "  ·  " + result + "  ·  " + elapsed,
                    phases, task.Succeeded ? "Ink" : "Error");
                AutomationPropertiesShim(taskDetails, "#" + task.Id + "    " + category + "    " + result + "    " + elapsed);
                Body.Children.Add(taskDetails);
            }
            const string copyLabel = "复制匿名耗时摘要";
            var copy = new Button { Content = UiText.Text(copyLabel), FontSize = 15, MinHeight = 44, Margin = new Thickness(0, 8, 0, 0) };
            copy.SetResourceReference(FrameworkElement.StyleProperty, "Ghost");
            AutomationProperties.SetLiveSetting(copy, AutomationLiveSetting.Polite);
            copy.Click += (s, e) =>
            {
                try { Clipboard.SetText(snapshot.ToSummaryText()); copy.Content = UiText.Text("已复制"); }
                catch { copy.Content = UiText.Text("剪贴板被占用，再试一次"); }
            };
            Body.Children.Add(copy);
        }
        var stats = new StackPanel();
        stats.Children.Add(PreferenceText(GraphicsBridge.Name, 16, true));
        if (displayed?.View.image != null)
        {
            var v = displayed.View;
            stats.Children.Add(PreferenceText(UiText.Text(GraphicsBridge.Route(v.frameRoute)) + "  ·  " + v.sourceWidth + " × " + v.sourceHeight +
                " → " + v.image.PixelWidth + " × " + v.image.PixelHeight, 15, true));
            if (v.frameRoute != 0)
            {
                string capture = v.token != null
                    ? UiText.Format("准备 {0:F2} ms，取帧 {1:F2} ms，回读 {2:F2} ms", v.setupUs / 1000d, v.frameUs / 1000d, v.copyUs / 1000d)
                    : UiText.Format("实时预览回读 {0:F2} ms", v.copyUs / 1000d);
                stats.Children.Add(PreferenceText(capture));
            }
        }
        foreach (var group in snapshot.Groups)
        {
            var heading = PreferenceText(UiText.Format("{0}，{1} 条记录，{2} 次完成",
                ActivityJournal.TaskLabel(group.Kind), group.Total.Count, group.Total.Succeeded), 16, true);
            heading.Margin = new Thickness(0, 10, 0, 3);
            stats.Children.Add(heading);
            stats.Children.Add(PreferenceText(UiText.Format("总耗时  {0}", DiagnosticPercentiles(group.Total, true))));
            foreach (var phase in group.Phases)
                stats.Children.Add(PreferenceText(UiText.Format("{0}，{1} 次  {2}", ActivityJournal.PhaseLabel(phase.Kind),
                    phase.Latency.Count, DiagnosticPercentiles(phase.Latency, false))));
        }
        if (snapshot.Groups.Count > 0)
        {
            var legend = PreferenceText(UiText.Format("P50 表示一半样本在该时间内结束，P95 和 P99 分别对应 95% 和 99%。显示这些数值分别需要至少 {0}、{1}、{2} 个样本。",
                ActivityJournal.MinP50Samples, ActivityJournal.MinP95Samples, ActivityJournal.MinP99Samples));
            legend.Margin = new Thickness(0, 8, 0, 0);
            stats.Children.Add(legend);
            stats.Children.Add(PreferenceText("任务总耗时包含等待确认的时间。图形回读单独计时，各阶段可能重叠。"));
        }
        var metrics = DetailDisclosure("统计与图形明细", stats);
        AutomationProperties.SetAutomationId(metrics, "DiagnosticStatistics");
        Body.Children.Add(metrics);
        Line("耗时记录仅在本次运行中保留。不记录任务原文、窗口名称、音频或截图。");
    }
    Expander DetailDisclosure(string label, FrameworkElement content, string ink = "Ink")
    {
        var header = PreferenceText(label, 15, true);
        header.SetResourceReference(TextBlock.ForegroundProperty, ink);
        content.Margin = new Thickness(12, 0, 10, 6);
        var section = new Expander { Header = header, Content = content, Margin = new Thickness(0, 3, 0, 2) };
        AutomationPropertiesShim(section, label);
        return section;
    }
    void DetailLogRow(string id, string help, Action back)
    {
        var link = LinkRow("详细日志", help, OpenLogPanel, id, back);
        link.ClearValue(Control.BackgroundProperty);
        if (link.Content is DockPanel face && face.Children[0] is TextBlock arrow)
            arrow.SetResourceReference(TextBlock.ForegroundProperty, "Secondary");
    }
    static string DiagnosticDuration(TimeSpan? duration) => duration.HasValue
        ? duration.Value.TotalMilliseconds.ToString("0.##", UiText.Culture) + " ms" : UiText.Text("样本不足");

    static string DiagnosticPercentiles(ActivityJournal.LatencyStatistics stats, bool includeP99)
    {
        if (!stats.P50.HasValue)
            return UiText.Text("样本不足");
        var separator = UiText.Choose(", ", "，");
        string summary = "P50 " + DiagnosticDuration(stats.P50) + separator + "P95 " + DiagnosticDuration(stats.P95);
        return includeP99 ? summary + separator + "P99 " + DiagnosticDuration(stats.P99) : summary;
    }
}
