using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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
            if (panel.room != null || panel.grant != null || panel.priorTurn != null || panel.working || panel.flow != null || panel.liveCancel != null || panel.liveAuthorizing || panel.drawing != null || panel.selecting)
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
            T("ModeHint").Text = "只指出位置和做法，由你操作。";
            B("Run").Content = "指给我看";
            T("Placeholder").Text = model ? "例如，图表的类型在哪里改？" : "例如，帮我指一下查询按钮在哪";
        }
        else if (SelectedRoute == InputPolicy.Automatic || SelectedRoute == InputPolicy.Foreground)
        {
            bool automatic = SelectedRoute == InputPolicy.Automatic;
            T("ModeHint").Text = automatic ? "先走后台，需要前台时等你确认。" : "切回目标再执行，动键鼠即可接管。";
            if (!Is("Dry"))
                B("Run").Content = automatic ? "自动执行" : "前台协作";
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
        bool free = room == null && !working && voiceCancel == null && flow == null && liveCancel == null && !InSheet && !selecting;
        return new TrayPanelState(open, !InSheet && !selecting, !free || drawing != null || grant != null || priorTurn != null, free, free);
    }
    void ITrayPanel.SetTrayOpen(bool open)
    {
        if (open)
            RevealPanel();
        else
        {
            if (observing || liveCancel != null || working || room != null || grant != null)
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
        CancelVoice();
        Stop("已停止，已送达的动作请先核对。");
    }
    void ITrayPanel.OpenTraySettings() => Settings();
    void ITrayPanel.OpenTrayFeedback()
    {
        BeginSheet("反馈问题", "知道了", Dismiss);
        Visible("Decline", false);
        Line("RCEasyControl    1.1.0", true);
        Line("请附 Windows 版本、目标应用、复现步骤和错误提示。提交前去掉账号、密钥和敏感窗口内容。");
        Field("问题反馈地址", "https://github.com/RulerCor/RCEasyControl/issues").IsReadOnly = true;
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
        open.ToolTip = "例如 Ctrl+Alt+R";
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
        var names = new ComboBox { Height = 40, Padding = new Thickness(8), VerticalContentAlignment = VerticalAlignment.Center };
        Line("本机朗读声音", true);
        AutomationPropertiesShim(names, "朗读声音");
        names.Items.Add("自动选择，优先中文");
        if (!string.IsNullOrEmpty(prefs.Speaker))
            names.Items.Add(prefs.Speaker);
        names.SelectedIndex = names.Items.Count - 1;
        Body.Children.Add(names);
        _ = FillVoices(names);
        var rate = Field("语速，−10 至 10", prefs.SpeechRate.ToString(CultureInfo.InvariantCulture), 3);
        var volume = Field("朗读音量，0 至 100", prefs.SpeechVolume.ToString(CultureInfo.InvariantCulture), 3);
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
    async Task FillVoices(ComboBox names)
    {
        try
        {
            foreach (var voiceName in await Narrator.GetInstalledVoicesAsync())
                if (!names.Items.Contains(voiceName.Name))
                    names.Items.Add(voiceName.Name);
        }
        catch { names.ToolTip = "无法列出本机声音。"; }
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
        Line("声音会从本机扬声器或耳机播放，请先检查周围环境与文字内容。");
        Line(text, true);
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
        BeginSheet("耗时与任务记录", "完成", Dismiss);
        Visible("Decline", false);
        var snapshot = Ledger.Shared.GetSnapshot();
        Line(GraphicsBridge.Name, true);
        if (displayed?.View.image != null)
        {
            var v = displayed.View;
            Line(GraphicsBridge.Route(v.frameRoute) + "    " + v.sourceWidth + " × " + v.sourceHeight + "    →    " + v.image.PixelWidth + " × " + v.image.PixelHeight, true);
            if (v.frameRoute != 0)
            {
                if (v.token != null)
                    Line(string.Format("准备 {0:F2} ms    取帧 {1:F2} ms    回读 {2:F2} ms", v.setupUs / 1000d, v.frameUs / 1000d, v.copyUs / 1000d));
                else
                    Line(string.Format("实时预览    回读 {0:F2} ms", v.copyUs / 1000d));
            }
        }
        Line("P50 是一半记录能在这个时间内完成，P95 是 95% 的记录能在这个时间内完成。分别满 5、20、100 次才显示 P50、P95、P99。");
        Line("任务总时长包含等待你确认的时间。图形项单独记录回读像素所用的时间。同一任务的多个阶段可能重叠。");
        if (!snapshot.Tasks.Any())
            Line("还没有记录。试跑一次离线示例，再打开这里。", true);
        string Ms(TimeSpan? d) => d.HasValue ? d.Value.TotalMilliseconds.ToString("0.##") + " ms" : "—";
        foreach (var group in snapshot.Groups)
        {
            Line(ActivityJournal.TaskLabel(group.Kind) + "    " + group.Total.Count + " 次    " + group.Total.Succeeded + " 次完成", true);
            Line("P50   " + Ms(group.Total.P50) + "      P95   " + Ms(group.Total.P95) + "      P99   " + Ms(group.Total.P99));
            foreach (var p in group.Phases)
                Line(ActivityJournal.PhaseLabel(p.Kind) + "    " + p.Latency.Count + " 次    P50  " + Ms(p.Latency.P50) + "    P95  " + Ms(p.Latency.P95));
        }
        if (snapshot.Tasks.Count > 0)
        {
            Line("最近任务", true);
            foreach (var t in snapshot.Tasks.OrderByDescending(t => t.Id).Take(16))
            {
                var details = new Expander { Header = "#" + t.Id + "    " + ActivityJournal.TaskLabel(t.Kind) + "    " + (t.Succeeded ? "完成" : "中止") + "    " + Ms(t.Elapsed), Padding = new Thickness(0, 7, 0, 7) };
                details.Content = new TextBlock
                {
                    Text = string.Join("\n", t.Phases.Select(p => ActivityJournal.PhaseLabel(p.Kind) + "    " + p.Count + " 次    " + Ms(p.Total))),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(21, 8, 0, 5)
                };
                Body.Children.Add(details);
            }
            var copy = new Button { Content = "复制匿名耗时摘要", Margin = new Thickness(0, 14, 0, 0) };
            copy.Click += (s, e) => { try { Clipboard.SetText(snapshot.ToSummaryText()); copy.Content = "已复制"; } catch { copy.Content = "剪贴板被占用，再试一次"; } };
            Body.Children.Add(copy);
        }
        Line("记录只保存在当前进程，关闭后清除。不记录任务原文、窗口名称、音频或截图。");
    }
}
