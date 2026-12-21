using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

sealed partial class PanelUI
{
    private static bool installingVoice;
    private bool warmingVoice;
    private void VoiceOptions(ComboBox speech, bool installed)
    {
        var message = Line(installed
            ? "增强语音包已安装。中英文可以混合说，声音只在本机处理，空闲一分钟后释放模型。"
            : "在线安装从 GitHub 下载两个官方原包，共约 142 MB。首次加载需几秒，之后在本机边说边转写。");
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 5) };
        var online = new Button { Content = installed ? "重新下载" : "在线安装", Margin = new Thickness(0, 0, 10, 0) };
        var local = new Button { Content = "离线导入", ToolTip = "同时选择两个官方 .tar.bz2 原包，或一个已打包的语音 ZIP。" };
        var cancel = new Button { Content = "取消下载", Visibility = Visibility.Collapsed };
        row.Children.Add(online);
        row.Children.Add(local);
        row.Children.Add(cancel);
        Body.Children.Add(row);
        CancellationTokenSource job = null;
        var previous = afterDismiss;
        afterDismiss = () => { job?.Cancel(); previous?.Invoke(); };
        cancel.Click += (sender, args) => job?.Cancel();
        async Task Install(bool download)
        {
            if (job != null)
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
            var active = job = new CancellationTokenSource();
            cancel.Visibility = Visibility.Visible;
            cancel.Content = download ? "取消下载" : "取消导入";
            local.Visibility = online.Visibility = Visibility.Collapsed;
            B("Accept").IsEnabled = speech.IsEnabled = false;
            try
            {
                message.Text = download ? "正在连接 GitHub…" : "正在校验本地文件…";
                var progress = new Progress<int>(value =>
                {
                    if (active != job)
                        return;
                    bool fetching = download && value < 52;
                    cancel.Content = fetching ? "取消下载" : "取消导入";
                    message.Text = (fetching ? "正在下载和校验语音组件    " : "正在校验和导入语音组件    ") + value + "%";
                });
                await StreamingVoice.ReleaseForInstallAsync(active.Token);
                await VoiceSources.InstallAsync(files, VoicePack.DirectoryPath, progress, active.Token);
                active.Token.ThrowIfCancellationRequested();
                if (!speech.Items.Contains(StreamingVoice.Language))
                    speech.Items.Add(StreamingVoice.Language);
                speech.SelectedItem = StreamingVoice.Language;
                message.Text = "语音包已就绪。点击保存设置后启用中英混合听写。";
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
                job = null;
                active.Dispose();
            }
        }
        online.Click += async (sender, args) => await Install(true);
        local.Click += async (sender, args) => await Install(false);
    }

    private async void PrepareVoice()
    {
        if (mcp || practiceOnly || warmingVoice || installingVoice || recording != null ||
            prefs.Voice != StreamingVoice.Language || !VoicePack.Present)
            return;
        warmingVoice = true;
        if (!StreamingVoice.Ready)
            B("Mic").Content = "加载中  F8";
        try
        {
            await StreamingVoice.WarmAsync();
        }
        catch (Exception)
        {
            if (W.IsVisible && !working && voice == null && prefs.Voice == StreamingVoice.Language)
                Status("增强语音未就绪，请检查安装包或改用 Windows 听写。", true);
        }
        finally
        {
            warmingVoice = false;
            if (voice == null && W.IsVisible)
                B("Mic").Content = "听写  F8";
        }
    }
}
