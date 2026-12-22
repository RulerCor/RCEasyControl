using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

sealed partial class PanelUI
{
    private static bool installingVoice;
    private static readonly int[] VoiceRetention = { 0, 15, 60, 300 };
    private Func<bool> voicePackCheck;
    private TextBlock voiceModelLine;
    private ComboBox voiceLanguageChoice;
    private CancellationTokenSource voiceInstallJob;

    private Action<Preferences> VoiceOptions(ComboBox speech, bool installed)
    {
        var message = Line(installed
            ? "增强语音包已安装。可中英文混合听写，声音在本机处理。"
            : "在线安装从 GitHub 下载两个官方原包，共约 142 MB。安装后可在本机边说边转写。");
        var retention = SelectOption("增强语音保温时间",
            new[] { "按需释放", "节能 · 15 秒", "均衡 · 60 秒", "常用 · 300 秒" },
            Array.IndexOf(VoiceRetention, prefs.VoiceWarmSeconds));
        retention.ToolTip = "听写结束后，模型在内存中保留的时长。选择按需释放时，开始听写才会加载。";
        var modelLine = voiceModelLine = Line("");
        AutomationProperties.SetLiveSetting(modelLine, AutomationLiveSetting.Polite);
        voiceLanguageChoice = speech;
        void UpdateSelection()
        {
            retention.IsEnabled = Equals(speech.SelectedItem, StreamingVoice.Language) && voiceInstallJob == null;
            RefreshVoiceWarmth();
        }
        speech.SelectionChanged += (s, e) => UpdateSelection();
        UpdateSelection();
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 5) };
        var online = new Button { Content = installed ? "重新下载" : "在线安装", Margin = new Thickness(0, 0, 10, 0) };
        var local = new Button { Content = "离线导入", ToolTip = "同时选择两个官方 .tar.bz2 原包，或一个已打包的语音 ZIP。" };
        var cancel = new Button { Content = "取消下载", Visibility = Visibility.Collapsed };
        row.Children.Add(online);
        row.Children.Add(local);
        row.Children.Add(cancel);
        Body.Children.Add(row);
        var previous = afterDismiss;
        afterDismiss = () =>
        {
            voiceInstallJob?.Cancel();
            if (voiceModelLine == modelLine)
            {
                voiceModelLine = null;
                voiceLanguageChoice = null;
            }
            previous?.Invoke();
        };
        cancel.Click += (sender, args) => voiceInstallJob?.Cancel();
        async Task Install(bool download)
        {
            if (voiceInstallJob != null)
                return;
            string[] files = null;
            if (!download)
            {
                var dialog = new OpenFileDialog
                {
                    Title = "同时选择引擎和模型两个 .tar.bz2 原包，或一个语音 ZIP",
                    Filter = "语音组件 (*.tar.bz2;*.zip)|*.tar.bz2;*.zip",
                    CheckFileExists = true,
                    Multiselect = true
                };
                if (dialog.ShowDialog(W) != true || !InSheet)
                    return;
                files = dialog.FileNames;
                if (files.Length != 2 && !(files.Length == 1 && files[0].EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                {
                    message.Text = "请按住 Ctrl 同时选中引擎和模型两个 .tar.bz2 原包。也可以选择一个合规的 ZIP。";
                    return;
                }
            }
            if (installingVoice || recording != null)
            {
                message.Text = "另一个任务正在听写或安装语音包，请稍后再试。";
                return;
            }
            installingVoice = true;
            var active = voiceInstallJob = new CancellationTokenSource();
            cancel.Visibility = Visibility.Visible;
            cancel.Content = download ? "取消下载" : "取消导入";
            local.Visibility = online.Visibility = Visibility.Collapsed;
            B("Accept").IsEnabled = speech.IsEnabled = retention.IsEnabled = false;
            try
            {
                message.Text = download ? "正在连接 GitHub…" : "正在校验本地文件…";
                var progress = new Progress<int>(value =>
                {
                    if (active != voiceInstallJob)
                        return;
                    bool fetching = download && value < 52;
                    cancel.Content = fetching ? "取消下载" : "取消导入";
                    message.Text = (fetching ? "正在下载和校验语音组件    " : "正在校验和导入语音组件    ") + value + "%";
                });
                using var engine = await StreamingVoice.HoldForInstallAsync(active.Token);
                await VoiceSources.InstallAsync(files, VoicePack.DirectoryPath, progress, active.Token);
                active.Token.ThrowIfCancellationRequested();
                if (!speech.Items.Contains(StreamingVoice.Language))
                    speech.Items.Add(StreamingVoice.Language);
                speech.SelectedItem = StreamingVoice.Language;
                message.Text = "语音包已导入。保存设置即可启用中英混合听写。";
                online.Content = "重新下载";
            }
            catch (Exception)
            {
                message.Text = active.IsCancellationRequested ? "操作已取消。" : download
                    ? "在线安装未完成。请检查 GitHub 连接和磁盘空间，也可离线导入两个官方原包。"
                    : "导入未完成。请核对原包版本、完整性和磁盘空间，关闭正在使用语音包的程序后再试。";
            }
            finally
            {
                if (Body.Children.Contains(row))
                    B("Accept").IsEnabled = speech.IsEnabled = true;
                cancel.Visibility = Visibility.Collapsed;
                local.Visibility = online.Visibility = Visibility.Visible;
                installingVoice = false;
                voiceInstallJob = null;
                UpdateSelection();
                active.Dispose();
            }
        }
        online.Click += async (sender, args) => await Install(true);
        local.Click += async (sender, args) => await Install(false);
        return edited => edited.VoiceWarmSeconds = VoiceRetention[retention.SelectedIndex];
    }

    private bool VoiceSurfaceOpen => (W.IsVisible && W.WindowState != WindowState.Minimized) || companion?.IsVisible == true;

    private static void ReleaseHiddenVoice()
    {
        if (!desks.Any(panel => panel.voicePackCheck != null && panel.VoiceSurfaceOpen))
            StreamingVoice.Release();
    }

    private void InstallVoiceWarmth(Func<bool> packPresent = null)
    {
        if (voicePackCheck != null || mcp || (practiceOnly && packPresent == null))
            return;
        voicePackCheck = packPresent ?? (() => VoicePack.Present);
        StreamingVoice.SetRetention(prefs.VoiceWarmSeconds);
        bool open = VoiceSurfaceOpen;
        var dispatcher = W.Dispatcher;
        void ModelChanged()
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                dispatcher.BeginInvoke((Action)(() =>
                {
                    if (voicePackCheck != null && VoiceSurfaceOpen)
                        RefreshVoiceWarmth();
                }));
        }
        void VisibilityChanged()
        {
            if (open == VoiceSurfaceOpen)
                return;
            open = VoiceSurfaceOpen;
            if (open)
            {
                RefreshVoiceWarmth();
                PrepareVoice();
                return;
            }
            voiceInstallJob?.Cancel();
            CancelVoice();
            InterruptTalk(VoiceFlowEnd.Cancelled);
            _ = speaker.StopAsync();
            ReleaseHiddenVoice();
        }
        StreamingVoice.ModelStateChanged += ModelChanged;
        W.IsVisibleChanged += (s, e) => VisibilityChanged();
        W.StateChanged += (s, e) => VisibilityChanged();
        W.Closed += (s, e) =>
        {
            StreamingVoice.ModelStateChanged -= ModelChanged;
            voicePackCheck = null;
            voiceInstallJob?.Cancel();
            ReleaseHiddenVoice();
        };
        RefreshVoiceWarmth();
    }

    private void ApplyVoicePreferences(Preferences updated)
    {
        if (voicePackCheck == null)
            return;
        var panels = desks.Where(panel => panel.voicePackCheck != null).ToArray();
        if (panels.Any(panel => panel.prefs.Voice != updated.Voice))
            StreamingVoice.Release();
        StreamingVoice.SetRetention(updated.VoiceWarmSeconds);
        foreach (var panel in panels)
        {
            if (panel.prefs.Voice != updated.Voice)
            {
                panel.CancelVoice();
                panel.InterruptTalk(VoiceFlowEnd.SessionChanged);
            }
            panel.prefs.Voice = updated.Voice;
            panel.prefs.VoiceWarmSeconds = updated.VoiceWarmSeconds;
            panel.RefreshVoiceWarmth();
        }
    }

    // 输入槽先由发起窗口占用。等待每个窗口的播放管道关闭后再开启收音。
    private static Task QuietForInputAsync() => Task.WhenAll(desks.Select(panel => panel.speaker.StopAsync()));

    private static string VoiceWarmthText(VoiceModelState state) => state switch
    {
        VoiceModelState.Warming => "增强语音正在预热",
        VoiceModelState.Ready => "增强语音已就绪",
        VoiceModelState.Installing => "正在更新增强语音包",
        VoiceModelState.Failed => "增强语音加载失败，可重试或切换听写语言",
        _ => "增强语音会在开始听写时加载"
    };

    private void RefreshVoiceWarmth()
    {
        var state = StreamingVoice.ModelState;
        bool enhanced = prefs.Voice == StreamingVoice.Language;
        if (voiceModelLine != null)
        {
            voiceModelLine.Text = enhanced ? VoiceWarmthText(state) : "保存后应用所选听写语言。";
            voiceModelLine.Visibility = enhanced || Equals(voiceLanguageChoice.SelectedItem, StreamingVoice.Language)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        if (voice == null)
        {
            var mic = B("Mic");
            mic.Content = !enhanced ? "听写  F8" : state switch
            {
                VoiceModelState.Warming => "预热中  F8",
                VoiceModelState.Ready => "听写就绪  F8",
                _ => "听写  F8"
            };
            const string help = "单击说一句，或按住 F8 连续说话。松开转写，Esc 取消。";
            mic.ToolTip = enhanced ? VoiceWarmthText(state) + "。\n" + help : help + " 可在设置中安装中英增强语音。";
            AutomationProperties.SetItemStatus(mic, enhanced ? VoiceWarmthText(state) : "");
        }
        if (talkMic != null && liveCancel == null)
            talkMic.ToolTip = enhanced ? VoiceWarmthText(state) : null;
    }

    private async void PrepareVoice()
    {
        InstallVoiceWarmth();
        if (voicePackCheck == null || !VoiceSurfaceOpen || Muted || installingVoice || recording != null ||
            prefs.VoiceWarmSeconds == 0 || prefs.Voice != StreamingVoice.Language)
            return;
        var state = StreamingVoice.ModelState;
        if (state == VoiceModelState.Ready || state == VoiceModelState.Warming || !voicePackCheck())
            return;
        try
        {
            await StreamingVoice.WarmAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { RefreshVoiceWarmth(); }
    }
}
