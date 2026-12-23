using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

sealed partial class PanelUI
{
    internal static readonly Version AppVersion = new Version(Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
    const string ReleasePage = "https://github.com/RulerCor/RCEasyControl/releases/latest";
    static UpdateRelease availableUpdate;
    static readonly HashSet<Version> updateDownloads = new HashSet<Version>();
    static long nextUpdateCheck;
    static readonly Stopwatch updateClock = Stopwatch.StartNew();
    DispatcherTimer updateTimer;
    CancellationTokenSource updateCheck;
    internal Func<UpdateFeed> OpenUpdateFeed = () => new UpdateFeed();
    internal Func<string> GetInstalledUpdatePath = InstalledUpdatePath;
    internal Func<string, UpdateInstanceStatus> ProbeUpdateInstances = FindUpdateInstances;
    internal Action<ProcessStartInfo> StartUpdateSetup = start =>
    {
        using var child = Process.Start(start);
        if (child == null) throw new InvalidOperationException();
    };
    internal static bool NewerRelease(Version latest, Version running)
    {
        if (latest == null || running == null || latest.Build < 0 || latest.Revision != -1 || running.Build < 0) return false;
        return latest > new Version(running.Major, running.Minor, running.Build);
    }
    static string InstalledUpdatePath()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs","RCEasyControl");
        string expected = Path.Combine(folder, "RCEasyControl.exe");
        return string.Equals(Assembly.GetExecutingAssembly().Location, expected, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(folder, ".setup", "current.xml")) ? expected : null;
    }

    internal enum UpdateInstanceStatus { Clear, InUse, Unknown }

    internal static UpdateInstanceStatus CheckUpdateInstances(string installedPath, int currentId,
        IEnumerable<int> candidates, Func<int, (bool Exited, string ImagePath)> readImage)
    {
        var status = UpdateInstanceStatus.Clear;
        foreach (int id in candidates)
        {
            if (id == currentId) continue;
            var (exited, imagePath) = readImage(id);
            if (exited) continue;
            if (string.Equals(installedPath, imagePath, StringComparison.OrdinalIgnoreCase))
                return UpdateInstanceStatus.InUse;
            if (imagePath == null) status = UpdateInstanceStatus.Unknown;
        }
        return status;
    }

    static UpdateInstanceStatus FindUpdateInstances(string installedPath)
    {
        Process[] candidates;
        try { candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(installedPath)); }
        catch (Exception error) when (error is Win32Exception || error is InvalidOperationException)
        {
            return UpdateInstanceStatus.Unknown;
        }

        try
        {
            // The GUI and the headless MCP server both use the installed executable.
            using var current = Process.GetCurrentProcess();
            return CheckUpdateInstances(installedPath, current.Id, candidates.Select(process => process.Id), ReadUpdateImage);
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    static (bool Exited, string ImagePath) ReadUpdateImage(int id)
    {
        const uint queryLimitedInformation = 0x1000, stillActive = 259;
        const int invalidParameter = 87;
        using var process = OpenProcess(queryLimitedInformation, false, id);
        if (process.IsInvalid) return (Marshal.GetLastWin32Error() == invalidParameter, null);

        var image = new StringBuilder(32768);
        int length = image.Capacity;
        bool found = QueryFullProcessImageName(process, 0, image, ref length);
        if (!GetExitCodeProcess(process, out uint exitCode)) return (false, null);
        if (exitCode != stillActive) return (true, null);
        return (false, found ? image.ToString() : null);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    static string UpdateLabel => availableUpdate == null ? "版本 " + AppVersion + "   ·   检查新版本" :
        "可更新到 " + availableUpdate.Version;
    bool AutomaticUpdates => !prefs.DisableUpdateCheck && (GetInstalledUpdatePath() != null || prefs.CheckPortable);
    bool CanRestart => desks.Count == 1 && !closingPanel && !working && !MoreWork && room == null && recording == null &&
        !selecting && !installingVoice && !liveAuthorizing && liveCancel == null && flow == null &&
        lesson == null && drawing == null && voiceCancel == null && companion?.IsVisible != true;
    static void SetAvailable(UpdateRelease release)
    {
        availableUpdate = NewerRelease(release?.Version, AppVersion) ? release : null;
        foreach (var panel in desks.ToArray())
            if (panel.ConsumerMode && !panel.closingPanel)
            {
                if (availableUpdate != null)
                    panel.B("UpdateNotice").Content = UiText.Format("更新到 {0}", availableUpdate.Version);
                panel.Visible("UpdateNotice", availableUpdate != null);
            }
    }

    void InstallUpdates()
    {
        if (!ConsumerMode) return;
        Click("UpdateNotice", OpenUpdates);
        W.Closed += (s,e) => { updateTimer?.Stop(); updateCheck?.Cancel(); };
        if (practiceOnly) return;
        W.Loaded += (s,e) =>
        {
            if (availableUpdate != null) SetAvailable(availableUpdate);
            updateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(25) };
            updateTimer.Tick += async (_,__) =>
            {
                updateTimer.Interval = TimeSpan.FromMinutes(5);
                if (closingPanel || updateCheck != null || desks.FirstOrDefault() != this ||
                    nextUpdateCheck > updateClock.ElapsedMilliseconds ||
                    desks.Any(d => d.InSheet || d.working || d.MoreWork || d.room != null || d.liveCancel != null) || recording != null) return;
                if (!AutomaticUpdates) return;
                nextUpdateCheck = updateClock.ElapsedMilliseconds + 3600000;
                using var job = updateCheck = new CancellationTokenSource();
                try
                {
                    using var feed = OpenUpdateFeed();
                    var result = await Task.Run(() => feed.Latest(job.Token));
                    if (job.IsCancellationRequested || closingPanel || !AutomaticUpdates) return;
                    SetAvailable(result);
                    nextUpdateCheck = updateClock.ElapsedMilliseconds + 86400000;
                }
                catch { } // A manual check shows an error. An unavailable feed never interrupts a task.
                finally { if (job == updateCheck) updateCheck = null; }
            };
            updateTimer.Start();
        };
    }

    void OpenUpdates()
    {
        if (!ConsumerMode || working || InSheet || room != null || closingPanel || recording != null) return;
        RefreshPreferences();
        updateCheck?.Cancel();
        string installedPath = GetInstalledUpdatePath();
        bool installed = installedPath != null;
        CancellationTokenSource action = null;
        TextBlock description = null, changes = null, state = null;
        CheckBox automatic = null;
        ProgressBar progress = null;
        bool open = true;
        UpdateRelease candidate = availableUpdate;
        void Report(string text, bool error = false) => PreferenceStatus(state, text, error);
        bool UpdateInstancesClosed()
        {
            var status = ProbeUpdateInstances(installedPath);
            if (status == UpdateInstanceStatus.Clear) return true;
            Report(status == UpdateInstanceStatus.InUse ?
                "此安装仍被其他 RCEasyControl 实例使用。请关闭其他实例，或在客户端停止 MCP 服务后重试。" :
                "无法确认其他 RCEasyControl 实例是否已退出。请关闭其他实例和 MCP 服务后重试。", true);
            return false;
        }
        void RefreshAction()
        {
            if (!open) return;
            description.Text = candidate == null ? "RCEasyControl  " + AppVersion :
                UiText.Format("发现新版本  {0}     {1:0.0} MB", candidate.Version, candidate.Size / 1048576d);
            string mode = UiText.Text(installed ? "更新会重启软件并保留设置。请先保存草稿，临时密钥需重新输入。"
                : "安装会保留便携目录。也可从发布页下载新版便携包。");
            changes.Text = candidate == null ? UiText.Text("当前使用便携版。") :
                UiText.Format("当前版本 {0}。{1}", AppVersion, mode);
            changes.Visibility = candidate != null || !installed ? Visibility.Visible : Visibility.Collapsed;
            B("Accept").Content = candidate == null ? UiText.Text("检查更新") : installed ? UiText.Text("更新并重新打开") : UiText.Text("下载并打开安装包");
            B("Accept").IsEnabled = action == null;
            B("Decline").Content = action == null ? UiText.Text("完成") : UiText.Text("取消");
            automatic.IsEnabled = action == null;
            progress.Visibility = Visibility.Collapsed;
        }
        void Closed()
        {
            open = false;
            action?.Cancel();
        }
        void SaveOption()
        {
            if (!open || action != null) return;
            bool enabled = automatic.IsChecked == true;
            var next = prefs.Copy();
            next.DisableUpdateCheck = !enabled;
            next.CheckPortable = !installed && enabled || installed && next.CheckPortable;
            try
            {
                store.Save(next);
                prefs = next;
                foreach (var d in desks)
                    if (d.store == store)
                    {
                        d.prefs.DisableUpdateCheck = next.DisableUpdateCheck;
                        d.prefs.CheckPortable = next.CheckPortable;
                        d.updateCheck?.Cancel();
                    }
                if (enabled)
                {
                    nextUpdateCheck = 0;
                    if (updateTimer != null) updateTimer.Interval = TimeSpan.FromSeconds(25);
                }
                Report(enabled ? "已开启自动检查。" : "已关闭自动检查。仍可手动检查。");
            }
            catch
            {
                automatic.IsChecked = AutomaticUpdates;
                Report("无法保存。请重新打开设置后再试。", true);
            }
        }
        async Task Proceed()
        {
            if (!open || action != null) return;
            var version = candidate;
            if (version != null && installed && !CanRestart)
            {
                Report("先结束其他任务、讲解和收音，关闭其他任务窗与浮窗。", true);
                return;
            }
            using var job = action = new CancellationTokenSource();
            var token = job.Token;
            string directory = null, path = null;
            Version downloadVersion = null;
            bool launched = false;
            bool Valid() => open && !closingPanel && !job.IsCancellationRequested && action == job;
            try
            {
                RefreshAction();
                if (version == null)
                {
                    using var feed = OpenUpdateFeed();
                    Report("正在检查 GitHub 稳定版…");
                    var result = await Task.Run(() => feed.Latest(token), token);
                    if (!Valid()) return;
                    SetAvailable(result);
                    candidate = availableUpdate;
                    Report(candidate == null ? "已是最新稳定版。" : "已验证发布签名。将核对安装包大小和 SHA-256。");
                    nextUpdateCheck = updateClock.ElapsedMilliseconds + 86400000;
                    return;
                }
                var requestedVersion = version.Version;
                if (!NewerRelease(requestedVersion, AppVersion)) throw new InvalidOperationException();
                if (practiceOnly) { Report("测试窗口不启动安装。", true); return; }
                lock (updateDownloads)
                {
                    if (updateDownloads.Add(requestedVersion)) downloadVersion = requestedVersion;
                }
                if (downloadVersion == null)
                {
                    Report("另一个窗口正在处理此版本的更新，请稍后重试。");
                    return;
                }
                if (installed && !UpdateInstancesClosed()) return;
                using var downloadFeed = OpenUpdateFeed();
                Report("正在下载更新…");
                progress.Value = 0;
                progress.Visibility = Visibility.Visible;
                var meter = new Progress<int>(value =>
                {
                    if (Valid())
                    {
                        progress.Value = value;
                        PreferenceStatus(state, value == 100 ? "正在核对安装包…" : "正在下载更新  " + value + "%",
                            announce: value == 100);
                    }
                });
                directory = Path.Combine(Path.GetTempPath(), "RCEasyControl-update-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                path = await Task.Run(() => downloadFeed.Download(version, directory, meter, token), token);
                if (!Valid()) return;
                using (var held = await Task.Run(() => UpdateFeed.LockVerified(path, version), token))
                {
                    if (!Valid()) return;
                    if (installed && (!CanRestart ||
                        !string.Equals(installedPath, GetInstalledUpdatePath(), StringComparison.OrdinalIgnoreCase)))
                    {
                        Report("任务状态已改变。请结束其他任务后再更新。", true);
                        return;
                    }
                    if (installed && !UpdateInstancesClosed()) return;
                    StartUpdateSetup(new ProcessStartInfo
                    {
                        FileName = path, WorkingDirectory = directory,
                        Arguments = installed ? "--apply-update" : "", UseShellExecute = false
                    });
                    launched = true;
                }
                if (installed) W.Close();
                else Report("已打开经核对的安装包。便携目录保持原样。");
            }
            catch (OperationCanceledException) when (!Valid()) { }
            catch
            {
                if (Valid()) Report(version == null ? "无法验证 GitHub 发布信息。请稍后再试，或打开发布页。" :
                    "下载、校验或启动失败。已保留当前版本，请稍后重试。", true);
            }
            finally
            {
                // A setup process can still use its download after this application closes.
                if (!launched)
                {
                    try { if (path != null) File.Delete(path); } catch { }
                    try { if (directory != null) Directory.Delete(directory, false); } catch { }
                }
                if (downloadVersion != null)
                {
                    lock (updateDownloads) updateDownloads.Remove(downloadVersion);
                }
                action = null;
                RefreshAction();
            }
        }
        BeginSheet("软件更新", "检查更新", () => _ = Proceed(), Closed);
        description = PreferenceText("", 22, true);
        description.Padding = new Thickness(14, 9, 14, 9);
        PreferenceBrush(description, TextBlock.BackgroundProperty, "Crystal", "Surface");
        AutomationProperties.SetAutomationId(description, "UpdateVersion");
        Body.Children.Add(description);
        changes = PreferenceText("", 15);
        changes.Margin = new Thickness(0, 8, 0, 0);
        Body.Children.Add(changes);
        state = PreferenceText("", 15, true);
        state.Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetAutomationId(state, "UpdateStatus");
        AutomationProperties.SetLiveSetting(state, AutomationLiveSetting.Polite);
        PreferenceStatus(state, candidate == null ? "" : "已验证发布签名。");
        Body.Children.Add(state);
        progress = new ProgressBar { Height = 5, Margin = new Thickness(0, 10, 0, 2), Maximum = 100 };
        progress.SetResourceReference(Control.ForegroundProperty, "Signal");
        progress.SetResourceReference(Control.BackgroundProperty, "Muted");
        AutomationProperties.SetName(progress, UiText.Text("安装包下载进度"));
        Body.Children.Add(progress);

        automatic = new CheckBox
        {
            Content = PreferenceText("自动检查稳定版", 16, true), IsChecked = AutomaticUpdates,
            MinHeight = 44, VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(automatic, UiText.Text("自动检查稳定版"));
        AutomationProperties.SetAutomationId(automatic, "AutoUpdateCheck");
        automatic.Click += (s,e) => SaveOption();
        Body.Children.Add(automatic);
        Body.Children.Add(PreferenceText("自动检查只读取 GitHub 的发布信息。安装由你确认。"));
        var page = PreferenceButton("打开发布页", "UpdateReleasePage", (s,e) =>
        {
            if (practiceOnly) return;
            try { using (Process.Start(new ProcessStartInfo(ReleasePage) { UseShellExecute = true })) { } }
            catch { Report("无法打开浏览器。请访问 github.com/RulerCor/RCEasyControl/releases。", true); }
        });
        page.HorizontalAlignment = HorizontalAlignment.Left;
        page.SetResourceReference(Control.ForegroundProperty, "Link");
        Body.Children.Add(page);
        RefreshAction();
    }
}
