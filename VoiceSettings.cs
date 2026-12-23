using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

sealed partial class PanelUI
{
    private static bool installingVoice;
    private Func<bool> voicePackCheck;
    private Func<bool> voiceWindowsChineseCheck;
    private bool? voicePackAvailable, voiceHasWindowsChinese;
    private TextBlock voiceModelLine;
    private ComboBox voiceLanguageChoice;
    private Action voiceChoiceRefresh;
    private CancellationTokenSource voiceInstallJob;

    private Action<Preferences> VoiceOptions(ComboBox speech, bool installed, Expander advanced = null)
    {
        bool simple = advanced != null;
        var details = simple ? (StackPanel)advanced.Content : Body;
        var windows = speech.Items.Cast<object>().Skip(1).OfType<string>()
            .Where(language => language != StreamingVoice.Language).ToArray();
        bool windowsAvailable = windows.Length > 0;
        bool windowsChinese = windows.Any(PilotVoice.IsChineseLanguage);
        bool packAvailable = installed;
        bool hasReport = false;
        bool Automatic() => speech.SelectedIndex <= 0;
        bool WantsEnhanced() => Equals(speech.SelectedItem, StreamingVoice.Language) ||
            speech.SelectedItem is ComboBoxItem prior && Equals(prior.Tag, StreamingVoice.Language);
        bool UsesEnhanced() => WantsEnhanced() || Automatic() && !windowsChinese && packAvailable;
        bool FailedEngine() => UsesEnhanced() && EnhancedVoiceSelected && StreamingVoice.ModelState == VoiceModelState.Failed;

        string InitialMessage()
        {
            if (simple)
            {
                if (Muted)
                    return "麦克风已静音。可从托盘恢复。";
                if (UsesEnhanced())
                {
                    if (!packAvailable)
                        return "增强语音包不可用。可在线安装。";
                    if (EnhancedVoiceSelected && StreamingVoice.ModelState != VoiceModelState.Cold)
                        return UiText.Text(VoiceWarmthText(StreamingVoice.ModelState)) + UiText.Choose(".", "。");
                    return "可使用增强语音在本机听写中英文。";
                }
                if (speech.SelectedItem is ComboBoxItem)
                    return "所选听写语言当前不可用。";
                if (!windowsAvailable)
                    return "当前无法听写。在线安装增强语音后即可使用。";
                if (Automatic() && !windowsChinese)
                    return "Windows 缺少中文听写。在线安装增强语音后即可用中文听写。";
                return Automatic() ? "可使用 Windows 本机中文听写。" : "可使用所选语言进行本机听写。";
            }
            if (packAvailable && WantsEnhanced())
                return "检测到增强语音包，尚未核验 SHA-256。";
            return windowsAvailable
                ? "可直接使用 Windows 本机听写。需要中英混说，或听写经常出错时，可尝试增强语音。"
                : "未检测到 Windows 桌面语音识别器。可在 Windows 中安装对应语言的语音组件，或使用增强语音进行中英混合听写。";
        }

        var message = voiceModelLine = Line(UiText.Text(InitialMessage()));
        AutomationProperties.SetAutomationId(message, "PreferenceVoiceStatus");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        void Report(string text, bool success = false)
        {
            hasReport = true;
            text = UiText.Text(text);
            if (message.Text == text)
                return;
            if (success && !SystemParameters.HighContrast)
                message.SetResourceReference(TextBlock.ForegroundProperty, "Success");
            else
                message.ClearValue(TextBlock.ForegroundProperty);
            message.Text = text;
            if (message.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(message)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        void MoveToDetails(UIElement item)
        {
            if (!simple || item == null)
                return;
            Body.Children.Remove(item);
            details.Children.Add(item);
        }

        voiceLanguageChoice = speech;

        CheckBox manage = null;
        if (!simple)
        {
            manage = new CheckBox { Content = UiText.Text("显示增强语音选项"), Margin = new Thickness(0, 8, 0, 4), MinHeight = 34 };
            Body.Children.Add(manage);
        }
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 5) };
        var maintenance = simple ? new WrapPanel { Margin = row.Margin } : row;
        var online = new Button { Content = simple ? UiText.Text("在线安装增强语音") : UiText.Text("在线安装") };
        var optionalOnline = new Button { Content = UiText.Text("在线安装增强语音") };
        var automatic = new Button { Content = UiText.Text("改用自动听写") };
        var retry = new Button { Content = UiText.Text("检查语音包") };
        var reinstall = new Button { Content = UiText.Text("备份并在线重装") };
        var verify = new Button { Content = simple ? UiText.Text("检查语音包") : UiText.Text("核验 SHA-256") };
        var local = new Button { Content = UiText.Text("离线导入"),
            ToolTip = UiText.Text("同时选择两个官方 .tar.bz2 原包，或一个已打包的语音 ZIP。") };
        var replace = new Button { Content = UiText.Text("备份并离线替换") };
        var repair = new Button { Content = UiText.Text("手动修复说明") };
        var cancel = new Button { Content = UiText.Text("取消操作") };
        void AddActions(WrapPanel parent, params Button[] buttons)
        {
            foreach (var button in buttons)
            {
                button.Margin = new Thickness(0, 0, 8, 8);
                button.MinHeight = 40;
                parent.Children.Add(button);
            }
        }
        if (simple)
        {
            AddActions(row, online, automatic, reinstall, retry, cancel);
            AddActions(maintenance, optionalOnline, verify, local, replace, repair);
            details.Children.Add(maintenance);
        }
        else
            AddActions(row, online, reinstall, verify, local, replace, repair, cancel);
        foreach (var button in new[] { online, reinstall })
        {
            button.FontWeight = FontWeights.SemiBold;
            button.SetResourceReference(Control.BackgroundProperty, "Signal");
            button.SetResourceReference(Control.BorderBrushProperty, "Ink");
            button.BorderThickness = new Thickness(1);
            if (SystemParameters.HighContrast)
                button.SetResourceReference(Control.ForegroundProperty, SystemColors.HighlightTextBrushKey);
            else
                button.SetResourceReference(Control.ForegroundProperty, "OnSignal");
        }
        Body.Children.Add(row);

        var progressBar = new ProgressBar { Maximum = 100, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(progressBar, UiText.Text("增强语音包安装进度"));
        var percentage = new TextBlock { Margin = new Thickness(10, 0, 0, 0), MinWidth = 44,
            TextAlignment = TextAlignment.Right };
        DockPanel.SetDock(percentage, Dock.Right);
        var progressRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        progressRow.Children.Add(percentage);
        progressRow.Children.Add(progressBar);
        Body.Children.Add(progressRow);

        const string manual = "先退出 RCEasyControl，再在文件资源管理器打开下方的父目录。" +
            "把 zh-en-1 改名为一个未使用的名字，例如 zh-en-1.backup，保留整个目录。" +
            "重新打开设置，先核验状态，再在线安装或离线导入。若改名时提示占用，先关闭使用语音包的程序。" +
            "需要恢复时，退出程序，把新目录另行改名留存（如果存在），再把原备份改回 zh-en-1。";
        const string recovery = "已保留以下备份。需要恢复时，先退出 RCEasyControl。若 zh-en-1 已存在，先将其另行改名留存，再把所选备份改回 zh-en-1。";
        var guide = Line("");
        MoveToDetails(guide);
        guide.Visibility = Visibility.Collapsed;
        var guidePath = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(guidePath, UiText.Text("语音包恢复路径"));
        details.Children.Add(guidePath);
        void ShowPaths(string instructions, params string[] paths)
        {
            guide.Text = UiText.Text(instructions);
            guidePath.Text = string.Join(Environment.NewLine, paths);
            guide.Visibility = guidePath.Visibility = Visibility.Visible;
        }

        bool dismissed = false;
        CancellationTokenSource sheetJob = null;
        bool canInstall = !installed;
        bool damaged = false;
        bool showRetry = false;
        void UpdateActions()
        {
            bool busy = sheetJob != null;
            bool options = simple || manage.IsChecked == true;
            bool needsInstall = simple
                ? WantsEnhanced() || (Automatic() || speech.SelectedItem is ComboBoxItem) && !windowsChinese
                : options || !windowsAvailable;
            if (manage != null)
                manage.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            verify.IsEnabled = repair.IsEnabled = reinstall.IsEnabled = replace.IsEnabled = retry.IsEnabled = !busy;
            online.IsEnabled = optionalOnline.IsEnabled = local.IsEnabled = !busy && canInstall;
            online.Visibility = online.IsEnabled && needsInstall ? Visibility.Visible : Visibility.Collapsed;
            optionalOnline.Visibility = optionalOnline.IsEnabled && !needsInstall ? Visibility.Visible : Visibility.Collapsed;
            automatic.Visibility = !busy && speech.SelectedItem is ComboBoxItem && (windowsAvailable || packAvailable)
                ? Visibility.Visible : Visibility.Collapsed;
            local.Visibility = local.IsEnabled && options ? Visibility.Visible : Visibility.Collapsed;
            reinstall.Visibility = !busy && damaged ? Visibility.Visible : Visibility.Collapsed;
            retry.Content = showRetry ? UiText.Text("重新检查语音包") : UiText.Text("检查语音包");
            retry.Visibility = !busy && (showRetry || FailedEngine() && !hasReport)
                ? Visibility.Visible : Visibility.Collapsed;
            verify.Visibility = !busy && (options || showRetry) && (!simple || retry.Visibility != Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
            replace.Visibility = repair.Visibility = !busy && damaged && options
                ? Visibility.Visible : Visibility.Collapsed;
            cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            row.Visibility = row.Children.OfType<Button>().Any(button => button.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
            maintenance.Visibility = maintenance.Children.OfType<Button>().Any(button => button.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        voiceChoiceRefresh = () =>
        {
            if (dismissed)
                return;
            string current = hasReport ? message.Text : InitialMessage();
            if (message.Text != current)
            {
                message.Text = UiText.Text(current);
                if (message.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                    UIElementAutomationPeer.CreatePeerForElement(message)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            UpdateActions();
        };

        void UpdateSelection()
        {
            if (dismissed)
                return;
            RefreshVoiceWarmth();
        }

        if (manage != null)
        {
            manage.Checked += (sender, args) => UpdateActions();
            manage.Unchecked += (sender, args) => UpdateActions();
        }
        speech.SelectionChanged += (sender, args) => UpdateSelection();
        speech.IsEnabledChanged += (sender, args) => UpdateSelection();
        automatic.Click += (sender, args) =>
        {
            hasReport = false;
            speech.SelectedIndex = 0;
            B("Accept").Focus();
        };
        repair.Click += (sender, args) => ShowPaths(manual, Path.GetDirectoryName(VoicePack.DirectoryPath));
        UpdateSelection();

        void ShowInspection(VoicePack.Inspection result, bool publish = true)
        {
            canInstall = result.Status == VoicePack.State.Missing;
            damaged = result.Status == VoicePack.State.Damaged;
            showRetry = result.Status is VoicePack.State.Busy or VoicePack.State.Unsafe or VoicePack.State.Unavailable;
            if (!showRetry)
                packAvailable = result.Status == VoicePack.State.Verified;
            if (damaged && manage != null)
                manage.IsChecked = true;
            guide.Visibility = guidePath.Visibility = Visibility.Collapsed;
            if (publish)
                Report(result.Status switch
                {
                    VoicePack.State.Missing => simple ? "未安装增强语音包。" : "未找到增强语音包。可以在线安装或离线导入。",
                    VoicePack.State.Verified => simple ? FailedEngine()
                        ? "语音包完整。增强语音暂时无法启动，可以重试听写。" : "增强语音包完整。" :
                        "SHA-256 核验通过。增强语音支持本机中英混合听写。",
                    VoicePack.State.Damaged => simple ? "增强语音包需要重新安装。重装会保留旧包备份。" :
                        result.Detail + "。可备份旧包后重装，或查看手动修复说明。",
                    VoicePack.State.Unsafe => "核验已停止。" + result.Detail + " 请保留目录，先核对其中的内容和路径。",
                    VoicePack.State.Busy => "语音包正在被占用。关闭正在使用它的程序后再核验。",
                    _ => "暂时无法读取语音包。请检查磁盘和访问权限，再核验。"
                }, result.Status == VoicePack.State.Verified);
            if (packAvailable && !speech.Items.Contains(StreamingVoice.Language))
            {
                var unavailable = speech.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => Equals(item.Tag, StreamingVoice.Language));
                bool wasSelected = unavailable != null && ReferenceEquals(speech.SelectedItem, unavailable);
                speech.Items.Add(StreamingVoice.Language);
                if (unavailable != null)
                    speech.Items.Remove(unavailable);
                if (wasSelected)
                    speech.SelectedItem = StreamingVoice.Language;
            }
            UpdateSelection();
        }

        var previous = afterDismiss;
        afterDismiss = () =>
        {
            dismissed = true;
            sheetJob?.Cancel();
            if (voiceModelLine == message && voiceLanguageChoice == speech)
            {
                voiceModelLine = null;
                voiceLanguageChoice = null;
                voiceChoiceRefresh = null;
            }
            previous?.Invoke();
        };
        cancel.Click += (sender, args) =>
        {
            var active = sheetJob;
            if (active == null || active.IsCancellationRequested)
                return;
            cancel.Content = UiText.Text("正在取消…");
            Report("正在取消语音包操作…");
            active.Cancel();
        };
        async Task Run(Button command, bool verifyOnly, bool download = false, bool repairExisting = false)
        {
            if (dismissed || !InSheet || sheetJob != null)
                return;
            if (voiceInstallJob != null || (!verifyOnly && (installingVoice || recording != null)))
            {
                Report("另一个任务正在听写或安装语音包，请稍后再试。");
                return;
            }
            if (!verifyOnly)
                installingVoice = true;
            var active = sheetJob = voiceInstallJob = new CancellationTokenSource();
            bool moveFocus = command.IsKeyboardFocusWithin;
            cancel.Content = simple ? UiText.Text("取消检查") : UiText.Text("取消核验");
            UpdateActions();
            B("Accept").IsEnabled = speech.IsEnabled = false;
            if (moveFocus)
                cancel.Focus();
            string destination = VoicePack.DirectoryPath;
            bool sourceStarted = false;
            try
            {
                Report(simple ? "正在检查本机语音包…" : "正在核验本机语音包 SHA-256…");
                var inspection = await VoicePack.InspectAsync(destination, active.Token);
                active.Token.ThrowIfCancellationRequested();
                var required = repairExisting ? VoicePack.State.Damaged : VoicePack.State.Missing;
                bool needsSource = !verifyOnly && inspection.Status == required;
                ShowInspection(inspection, !needsSource);
                string[] backups = await VoicePack.FindBackupsAsync(destination, active.Token);
                active.Token.ThrowIfCancellationRequested();
                if (backups.Length != 0)
                    ShowPaths(recovery, backups);
                if (!needsSource)
                    return;

                VoicePack.RepairPlan plan = null;
                if (repairExisting)
                {
                    Report("正在检查语音包能否安全备份…");
                    plan = await VoicePack.PrepareRepairAsync(active.Token);
                    active.Token.ThrowIfCancellationRequested();
                    Report(plan.Detail + "。");
                }
                active.Token.ThrowIfCancellationRequested();
                string[] files = null;
                if (!download)
                {
                    var dialog = new OpenFileDialog
                    {
                        Title = UiText.Text("同时选择引擎和模型两个 .tar.bz2 原包，或一个语音 ZIP"),
                        Filter = UiText.Text("语音组件 (*.tar.bz2;*.zip)|*.tar.bz2;*.zip"),
                        CheckFileExists = true,
                        Multiselect = true
                    };
                    bool picked = dialog.ShowDialog(W) == true;
                    active.Token.ThrowIfCancellationRequested();
                    if (!picked || dismissed || !InSheet)
                    {
                        if (plan == null)
                            Report("已取消导入。");
                        return;
                    }
                    files = dialog.FileNames;
                    if (files.Length != 2 && !(files.Length == 1 && files[0].EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                    {
                        Report("请按住 Ctrl 同时选中引擎和模型两个 .tar.bz2 原包。也可以选择一个合规的 ZIP。");
                        return;
                    }
                }
                active.Token.ThrowIfCancellationRequested();

                const string downloadNotice = "将从 GitHub 下载并校验两个官方原包（约 142 MB）。听写在本机处理。";
                if (download || plan != null)
                {
                    string title = plan == null ? "在线安装" : download ? "备份并在线重装" : "备份并离线替换";
                    string notice = download ? downloadNotice : "将校验所选文件。";
                    if (plan != null)
                        notice += "新包完整校验通过后，才会把以下目录改名备份并安装新包。备份会保留。\n\n" + plan.Destination;
                    bool agreed = MessageBox.Show(W, notice + "\n\n" + UiText.Text("确认继续？"), title,
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
                    active.Token.ThrowIfCancellationRequested();
                    if (!agreed || dismissed || !InSheet)
                    {
                        Report(plan == null ? "已取消下载。" : "已取消替换。");
                        return;
                    }
                }

                Report(download ? "正在连接 GitHub…" : "正在校验本地文件…");
                cancel.Content = download ? UiText.Text("取消下载") : UiText.Text("取消导入");
                progressBar.Value = 0;
                var progress = new Progress<int>(value =>
                {
                    if (dismissed || active != sheetJob || active.IsCancellationRequested)
                        return;
                    progressBar.Value = value;
                    percentage.Text = value + "%";
                    progressRow.Visibility = Visibility.Visible;
                    bool fetching = download && value < 52;
                    cancel.Content = fetching ? UiText.Text("取消下载") : UiText.Text("取消导入");
                    Report(plan != null && value >= 97 ? "正在复核并切换语音包…" :
                        fetching ? "正在下载和校验语音组件…" : "正在校验和导入语音组件…");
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
                ShowInspection(new VoicePack.Inspection(VoicePack.State.Verified), false);
                if (!simple || !Automatic())
                    speech.SelectedItem = StreamingVoice.Language;
                voicePackAvailable = true;
                string installedMessage = plan == null ? "增强语音已安装" : "增强语音已重新安装，原包已备份";
                bool alreadyEnabled = prefs.Voice == StreamingVoice.Language ||
                    string.IsNullOrWhiteSpace(prefs.Voice) && Automatic() && !windowsChinese;
                Report(installedMessage + (simple
                    ? alreadyEnabled ? "。可以开始中英听写。" : Automatic()
                        ? "。选择本机增强后保存即可使用。" : "。保存设置后可用中英听写。"
                    : "，SHA-256 核验通过。保存设置即可启用中英混合听写。"), true);
                if (backupPath != null)
                    ShowPaths(recovery, backupPath);
            }
            catch (VoicePack.RepairFailure error)
            {
                Report(error.Message);
                if (advanced != null)
                    advanced.IsExpanded = true;
                if (error.StagedPath == null)
                    ShowPaths("原语音包目录", error.OriginalPath);
                else
                    ShowPaths("第一行为原包备份，第二行为新包暂存目录。保留两处并退出应用后，按手动修复说明操作。",
                        error.OriginalPath, error.StagedPath);
            }
            catch (OperationCanceledException) when (active.IsCancellationRequested)
            {
                Report("操作已取消。");
            }
            catch (OperationCanceledException)
            {
                Report("等待语音组件释放超时。请结束听写后重试。");
            }
            catch (TimeoutException error)
            {
                Report(error.Message);
            }
            catch (InvalidOperationException error)
            {
                Report(error.Message);
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Report("另一个版本正在安装语音包，请稍后重试。");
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
                    Report("语音包校验失败。请核验本机包，或重新选择完整的官方原包或语音 ZIP。");
            }
            catch (Exception error) when (error is HttpRequestException || error is VoiceSources.DownloadUnavailableException)
            {
                if (advanced != null)
                    advanced.IsExpanded = true;
                Report(repairExisting
                    ? "无法从 GitHub 下载增强语音。请重试，或点「备份并离线替换」。"
                    : "无法从 GitHub 下载增强语音。请重试，或点「离线导入」。");
            }
            catch (IOException error) when (VoicePack.IsBusy(error))
            {
                Report("文件正在被占用。关闭正在使用它的程序后再试。");
            }
            catch (IOException error) when (repairExisting)
            {
                Report(error.Message + " 请重新核验或查看手动修复说明。");
                ShowPaths("当前语音包目录", destination);
            }
            catch (Exception)
            {
                Report("操作未完成。请检查路径、访问权限和磁盘空间，再核验或重试。");
            }
            finally
            {
                bool restoreFocus = cancel.IsKeyboardFocusWithin;
                progressRow.Visibility = Visibility.Collapsed;
                if (!verifyOnly)
                    installingVoice = false;
                voiceInstallJob = sheetJob = null;
                if (!dismissed && InSheet)
                {
                    B("Accept").IsEnabled = speech.IsEnabled = true;
                    UpdateActions();
                    if (sourceStarted && voicePackCheck != null)
                        PrepareVoice();
                    if (restoreFocus)
                        (command.IsVisible ? (Control)command : (Control)advanced ?? manage).Focus();
                }
                active.Dispose();
            }
        }
        verify.Click += async (sender, args) => await Run(verify, true);
        online.Click += async (sender, args) => await Run(online, false, true);
        optionalOnline.Click += async (sender, args) => await Run(optionalOnline, false, true);
        retry.Click += async (sender, args) => await Run(retry, true);
        local.Click += async (sender, args) => await Run(local, false);
        reinstall.Click += async (sender, args) => await Run(reinstall, false, true, true);
        replace.Click += async (sender, args) => await Run(replace, false, false, true);
        // The classic settings sheet still expects an apply callback. Its caller saves the language.
        return _ => { };
    }

    private bool VoiceSurfaceOpen => (W.IsVisible && W.WindowState != WindowState.Minimized) || companion?.IsVisible == true;
    private bool EnhancedVoiceSelected => prefs.Voice == StreamingVoice.Language ||
        string.IsNullOrWhiteSpace(prefs.Voice) && voicePackAvailable == true && voiceHasWindowsChinese == false;

    private static void ReleaseHiddenVoice()
    {
        StreamingVoice.SetAutomaticWarmth(
            !Muted && desks.Any(panel => panel.voicePackCheck != null && panel.room == null && panel.VoiceSurfaceOpen &&
                panel.EnhancedVoiceSelected && panel.voicePackAvailable != false),
            !Muted && desks.Any(panel => panel.KeepsVoiceRunning));
    }

    private void InstallVoiceWarmth(Func<bool> packPresent = null, Func<bool> windowsChinese = null)
    {
        if (voicePackCheck != null || mcp || (practiceOnly && packPresent == null))
            return;
        voicePackCheck = packPresent ?? (() => VoicePack.Present);
        voiceWindowsChineseCheck = windowsChinese ?? (() => PilotVoice.Languages().Any(PilotVoice.IsChineseLanguage));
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
                voicePackAvailable = voiceHasWindowsChinese = null;
                RefreshVoiceWarmth();
                PrepareVoice();
                return;
            }
            voiceInstallJob?.Cancel();
            if (!KeepsVoiceRunning)
            {
                CancelVoice();
                InterruptTalk(VoiceFlowEnd.Cancelled);
                _ = speaker.StopAsync();
            }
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
        ReleaseHiddenVoice();
        RefreshVoiceWarmth();
    }

    // Call on the UI thread after tray and conversation mute/resume state changes.
    private static void RefreshVoiceInputAvailability()
    {
        ReleaseHiddenVoice();
        foreach (var panel in desks.Where(panel => panel.voicePackCheck != null && panel.VoiceSurfaceOpen))
            panel.RefreshVoiceWarmth();
    }

    private void ApplyVoicePreferences(Preferences updated)
    {
        if (voicePackCheck == null)
            return;
        var panels = desks.Where(panel => panel.voicePackCheck != null).ToArray();
        foreach (var panel in panels)
        {
            if (panel.prefs.Voice != updated.Voice)
            {
                panel.CancelVoice();
                panel.InterruptTalk(VoiceFlowEnd.SessionChanged);
            }
            panel.prefs.Voice = updated.Voice;
            panel.prefs.ListeningBudget = updated.ListeningBudget;
            panel.prefs.LocalSpeechOnly = updated.LocalSpeechOnly;
            panel.SpeakFace();
            panel.RefreshVoiceWarmth();
        }
        ReleaseHiddenVoice();
    }

    // 输入槽先由发起窗口占用。等待每个窗口的播放管道关闭后再开启收音。
    private static Task QuietForInputAsync() => Task.WhenAll(desks.Select(panel => panel.speaker.StopAsync()));

    private static string VoiceWarmthText(VoiceModelState state) => state switch
    {
        VoiceModelState.Warming => "正在加载增强语音",
        VoiceModelState.Ready => "本机增强听写已就绪",
        VoiceModelState.Installing => "正在更新增强语音包",
        VoiceModelState.Failed => "增强语音加载失败，可重试或切换听写语言",
        _ => "开始听写时加载增强语音"
    };

    private void RefreshVoiceWarmth()
    {
        var state = StreamingVoice.ModelState;
        bool enhanced = EnhancedVoiceSelected;
        string status = Muted ? "麦克风已静音" : enhanced ? voicePackAvailable == false
            ? "增强语音包不可用，可在设置中安装" : VoiceWarmthText(state) : "";
        voiceChoiceRefresh?.Invoke();
        if (voice == null)
        {
            var mic = B("Mic");
            string label = !enhanced ? "说话  F8" : state switch
            {
                VoiceModelState.Warming => "加载中  F8",
                VoiceModelState.Ready => "听写就绪  F8",
                _ => "听写  F8"
            };
            if (ConsumerMode) T("MicLabel").Text = UiText.Text(IsDictating ? label : "听写");
            else mic.Content = UiText.Text(label);
            string help = ConsumerMode ? "点一下听写。按住 F8 说一句，松开提交。Esc 取消。" : "点一下说一句。按住 F8 说话，松开转写。Esc 取消。";
            mic.ToolTip = status.Length == 0 ? UiText.Text(help) : UiText.Text(status) + UiText.Choose(".\n", "。\n") + UiText.Text(help);
            AutomationProperties.SetItemStatus(mic, UiText.Text(status));
        }
        if (talkMic != null && liveCancel == null)
            talkMic.ToolTip = status.Length != 0 ? status : null;
    }

    private async void PrepareVoice()
    {
        InstallVoiceWarmth();
        if (voicePackCheck == null)
            return;
        if (!VoiceSurfaceOpen || Muted || installingVoice || recording != null)
        {
            ReleaseHiddenVoice();
            return;
        }
        try
        {
            if (string.IsNullOrWhiteSpace(prefs.Voice) && !voiceHasWindowsChinese.HasValue)
                voiceHasWindowsChinese = voiceWindowsChineseCheck();
            if ((prefs.Voice == StreamingVoice.Language ||
                string.IsNullOrWhiteSpace(prefs.Voice) && voiceHasWindowsChinese == false) && !voicePackAvailable.HasValue)
                voicePackAvailable = voicePackCheck();
            ReleaseHiddenVoice();
            RefreshVoiceWarmth();
            var state = StreamingVoice.ModelState;
            if (!EnhancedVoiceSelected || voicePackAvailable != true || state == VoiceModelState.Ready ||
                state == VoiceModelState.Warming || state == VoiceModelState.Failed)
                return;
            await StreamingVoice.WarmAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { RefreshVoiceWarmth(); }
    }
}
