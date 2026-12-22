using System;
using System.IO;
using System.Linq;
using System.Net.Http;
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
            ? "检测到增强语音包，尚未核验 SHA-256。"
            : "可核验本机语音包状态。在线安装从 GitHub 下载两个官方原包，共约 142 MB。");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var retention = SelectOption("增强语音保温时间",
            new[] { "按需释放", "节能 · 15 秒", "均衡 · 60 秒", "常用 · 300 秒" },
            Array.IndexOf(VoiceRetention, prefs.VoiceWarmSeconds));
        retention.ToolTip = "听写结束后，模型在内存中保留的时长。选择按需释放时，开始听写才会加载。";
        var modelLine = voiceModelLine = Line("");
        AutomationProperties.SetLiveSetting(modelLine, AutomationLiveSetting.Polite);
        voiceLanguageChoice = speech;
        void UpdateSelection()
        {
            retention.IsEnabled = Equals(speech.SelectedItem, StreamingVoice.Language) && speech.IsEnabled;
            RefreshVoiceWarmth();
        }
        speech.SelectionChanged += (s, e) => UpdateSelection();
        UpdateSelection();
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 5) };
        var verify = new Button { Content = "核验 SHA-256", Margin = new Thickness(0, 0, 10, 0) };
        var online = new Button { Content = "在线安装", Margin = new Thickness(0, 0, 10, 0) };
        var local = new Button { Content = "离线导入", Margin = new Thickness(0, 0, 10, 0),
            ToolTip = "同时选择两个官方 .tar.bz2 原包，或一个已打包的语音 ZIP。" };
        var reinstall = new Button { Content = "备份并在线重装", Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed };
        var replace = new Button { Content = "备份并离线替换", Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed };
        var repair = new Button { Content = "手动修复说明", Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed };
        var cancel = new Button { Content = "取消操作", Visibility = Visibility.Collapsed };
        row.Children.Add(verify);
        row.Children.Add(online);
        row.Children.Add(local);
        row.Children.Add(reinstall);
        row.Children.Add(replace);
        row.Children.Add(repair);
        row.Children.Add(cancel);
        Body.Children.Add(row);
        const string manual = "先退出 RCEasyControl，再在文件资源管理器打开下方的父目录。" +
            "把 zh-en-1 改名为一个未使用的名字，例如 zh-en-1.backup，保留整个目录。" +
            "重新打开设置，先核验状态，再在线安装或离线导入。若改名时提示占用，先关闭使用语音包的程序。" +
            "需要恢复时，退出程序，把新目录另行改名留存（如果存在），再把原备份改回 zh-en-1。";
        const string recovery = "已保留以下备份。需要恢复时，先退出 RCEasyControl。若 zh-en-1 已存在，先将其另行改名留存，再把所选备份改回 zh-en-1。";
        var guide = Line("");
        guide.Visibility = Visibility.Collapsed;
        var guidePath = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(guidePath, "语音包恢复路径");
        Body.Children.Add(guidePath);
        void ShowPaths(string instructions, params string[] paths)
        {
            guide.Text = instructions;
            guidePath.Text = string.Join(Environment.NewLine, paths);
            guide.Visibility = guidePath.Visibility = Visibility.Visible;
        }
        repair.Click += (sender, args) => ShowPaths(manual, Path.GetDirectoryName(VoicePack.DirectoryPath));
        bool canInstall = !installed;
        online.IsEnabled = local.IsEnabled = canInstall;
        void ShowInspection(VoicePack.Inspection result)
        {
            canInstall = result.Status == VoicePack.State.Missing;
            reinstall.Visibility = replace.Visibility = repair.Visibility =
                result.Status == VoicePack.State.Damaged ? Visibility.Visible : Visibility.Collapsed;
            guide.Visibility = guidePath.Visibility = Visibility.Collapsed;
            message.Text = result.Status switch
            {
                VoicePack.State.Missing => "未找到增强语音包。可以在线安装或离线导入。",
                VoicePack.State.Verified => "SHA-256 核验通过。增强语音支持本机中英混合听写。",
                VoicePack.State.Damaged => result.Detail + "。可备份旧包后重装，或查看手动修复说明。",
                VoicePack.State.Unsafe => "核验已停止。" + result.Detail + " 请保留目录，先核对其中的内容和路径。",
                VoicePack.State.Busy => "语音包正在被占用。关闭正在使用它的程序后再核验。",
                _ => "暂时无法读取语音包。请检查磁盘和访问权限，再核验。"
            };
            if (result.Status == VoicePack.State.Verified && !speech.Items.Contains(StreamingVoice.Language))
                speech.Items.Add(StreamingVoice.Language);
        }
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
        async Task Run(bool verifyOnly, bool download = false, bool repairExisting = false)
        {
            if (voiceInstallJob != null)
                return;
            if (!verifyOnly && (installingVoice || recording != null))
            {
                message.Text = "另一个任务正在听写或安装语音包，请稍后再试。";
                return;
            }
            if (!verifyOnly)
                installingVoice = true;
            var active = voiceInstallJob = new CancellationTokenSource();
            cancel.Visibility = Visibility.Visible;
            cancel.Content = "取消核验";
            verify.IsEnabled = local.IsEnabled = online.IsEnabled = repair.IsEnabled = reinstall.IsEnabled = replace.IsEnabled = false;
            B("Accept").IsEnabled = speech.IsEnabled = retention.IsEnabled = false;
            string destination = VoicePack.DirectoryPath;
            bool sourceStarted = false;
            try
            {
                message.Text = "正在核验本机语音包 SHA-256…";
                var inspection = await VoicePack.InspectAsync(destination, active.Token);
                active.Token.ThrowIfCancellationRequested();
                ShowInspection(inspection);
                string[] backups = await VoicePack.FindBackupsAsync(destination, active.Token);
                if (backups.Length != 0)
                    ShowPaths(recovery, backups);
                var required = repairExisting ? VoicePack.State.Damaged : VoicePack.State.Missing;
                if (verifyOnly || inspection.Status != required)
                    return;

                VoicePack.RepairPlan plan = null;
                if (repairExisting)
                {
                    message.Text = "正在检查语音包能否安全备份…";
                    plan = await VoicePack.PrepareRepairAsync(active.Token);
                    message.Text = plan.Detail + "。";
                }
                active.Token.ThrowIfCancellationRequested();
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
                active.Token.ThrowIfCancellationRequested();
                if (plan != null && MessageBox.Show(W,
                    (download ? "将从 GitHub 下载并校验两个官方原包（约 142 MB）。" : "将校验所选文件。") +
                    "新包完整校验通过后，才会把以下目录改名备份并安装新包。备份会保留。\n\n" +
                    plan.Destination + "\n\n确认继续？", download ? "备份并在线重装" : "备份并离线替换",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    message.Text = "已取消替换。";
                    return;
                }
                active.Token.ThrowIfCancellationRequested();

                message.Text = download ? "正在连接 GitHub…" : "正在校验本地文件…";
                cancel.Content = download ? "取消下载" : "取消导入";
                var progress = new Progress<int>(value =>
                {
                    if (active != voiceInstallJob)
                        return;
                    bool fetching = download && value < 52;
                    cancel.Content = fetching ? "取消下载" : "取消导入";
                    message.Text = plan != null && value >= 97 ? "正在复核并切换语音包…" :
                        (fetching ? "正在下载和校验语音组件    " : "正在校验和导入语音组件    ") + value + "%";
                });
                using var drainDeadline = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
                drainDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                using var engine = await StreamingVoice.HoldForInstallAsync(drainDeadline.Token);
                drainDeadline.CancelAfter(Timeout.Infinite);
                sourceStarted = true;
                string backupPath = null;
                if (plan == null)
                    await VoiceSources.InstallAsync(files, destination, progress, active.Token);
                else
                    backupPath = await VoiceSources.RepairAsync(files, plan, progress, active.Token);
                ShowInspection(new VoicePack.Inspection(VoicePack.State.Verified));
                speech.SelectedItem = StreamingVoice.Language;
                message.Text = (plan == null ? "语音包已安装" : "语音包已替换，原包已备份") +
                    "，SHA-256 核验通过。保存设置即可启用中英混合听写。";
                if (backupPath != null)
                    ShowPaths(recovery, backupPath);
            }
            catch (VoicePack.RepairFailure error)
            {
                message.Text = error.Message;
                if (error.StagedPath == null)
                    ShowPaths("原语音包目录", error.OriginalPath);
                else
                    ShowPaths("第一行为原包备份，第二行为新包暂存目录。保留两处并退出应用后，按手动修复说明操作。",
                        error.OriginalPath, error.StagedPath);
            }
            catch (OperationCanceledException) when (active.IsCancellationRequested)
            {
                message.Text = "操作已取消。";
            }
            catch (OperationCanceledException)
            {
                message.Text = "等待语音组件释放超时。请结束听写后重试。";
            }
            catch (TimeoutException error)
            {
                message.Text = error.Message;
            }
            catch (InvalidOperationException error)
            {
                message.Text = error.Message;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                message.Text = "另一个版本正在安装语音包，请稍后重试。";
            }
            catch (VoicePack.UnsafePathException error)
            {
                ShowInspection(new VoicePack.Inspection(VoicePack.State.Unsafe, error.Message));
            }
            catch (InvalidDataException error)
            {
                if (repairExisting && !sourceStarted)
                    ShowInspection(new VoicePack.Inspection(VoicePack.State.Unsafe, error.Message));
                else
                    message.Text = "语音包校验失败。请核验本机包，或重新选择完整的官方原包或语音 ZIP。";
            }
            catch (IOException error) when (VoicePack.IsBusy(error))
            {
                message.Text = "文件正在被占用。关闭正在使用它的程序后再试。";
            }
            catch (HttpRequestException)
            {
                message.Text = "无法从 GitHub 下载语音包。可重试或离线导入。";
            }
            catch (IOException error) when (repairExisting)
            {
                message.Text = error.Message + " 请重新核验或查看手动修复说明。";
                ShowPaths("当前语音包目录", destination);
            }
            catch (Exception)
            {
                message.Text = "操作未完成。请检查路径、访问权限和磁盘空间，再核验或重试。";
            }
            finally
            {
                if (Body.Children.Contains(row))
                    B("Accept").IsEnabled = speech.IsEnabled = true;
                cancel.Visibility = Visibility.Collapsed;
                verify.IsEnabled = repair.IsEnabled = reinstall.IsEnabled = replace.IsEnabled = true;
                local.IsEnabled = online.IsEnabled = canInstall;
                if (!verifyOnly)
                    installingVoice = false;
                voiceInstallJob = null;
                UpdateSelection();
                active.Dispose();
            }
        }
        verify.Click += async (sender, args) => await Run(true);
        online.Click += async (sender, args) => await Run(false, true);
        local.Click += async (sender, args) => await Run(false);
        reinstall.Click += async (sender, args) => await Run(false, true, true);
        replace.Click += async (sender, args) => await Run(false, false, true);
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
