using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

sealed partial class PanelUI
{
    internal sealed partial class LessonPresenter
    {
        const int LessonBudget = 32000;
        CancellationTokenSource connection;
        LessonChannel channel;
        bool sending;
        int lastCount;
        string previous;
        bool finalized;
        CheckBox Flag(string n) => At<CheckBox>(n);
        PasswordBox Secret => At<PasswordBox>("KeyBox");

        void InstallOnline()
        {
            Btn("Ask").Click += (s, e) => Review();
            Btn("Connect").Click += async (s, e) => await Connect();
            Btn("Leave").Click += (s, e) => LeaveOnline();
            Btn("Resume").Click += (s, e) =>
            {
                if (channel == null || connection == null)
                    return;
                try
                {
                    channel.Resume(true);
                    Show("Resume", false);
                    Note("已继续本次讲解。");
                }
                catch { LeaveOnline("用量已到上限或讲解已结束。"); }
            };
            Flag("Follow").Checked += (s, e) => ScopeChanged();
            Flag("Follow").Unchecked += (s, e) => ScopeChanged();
            Flag("Agree").Checked += (s, e) => Btn("Connect").IsEnabled = review != null && connection == null;
            Flag("Agree").Unchecked += (s, e) => Btn("Connect").IsEnabled = false;
            Box("Address").TextChanged += (s, e) => { Secret.Clear(); Flag("Agree").IsChecked = false; };
            Box("ModelName").TextChanged += (s, e) => Flag("Agree").IsChecked = false;
            Secret.PasswordChanged += (s, e) => Flag("Agree").IsChecked = false;
        }

        void ScopeChanged()
        {
            Flag("Agree").IsChecked = false;
            bool more = Flag("Follow").IsChecked == true;
            Btn("Connect").Content = UiText.Text(more ? "允许跟随并提问" : "只发这一张");
            Label("Cost").Text = UiText.Text(more
                ? "首次发送左侧这一张，之后同一范围变化才补发。通知和切换后的内容也可能入图。间隔至少 1.5 秒，合计最多 20 张、3 MiB。"
                : "只把问题和左侧画面发给这项服务。") +
                UiText.Text("画面长边最多 960 像素，不会自动遮挡私密内容。服务可能收费及留存内容。用量阈值 32000 token，过半暂停跟随。");
            AlignScopeCopy();
        }

        void Review()
        {
            if (!Editable || !guarded || string.IsNullOrWhiteSpace(question.Text))
                return;
            try
            {
                var sample = LessonChannel.Crop(shown, selected);
                review = shown;
                shot.Source = sample;
                marks.Children.Clear();
                ShowResult("", "");
                Label("Mode").Text = UiText.Text("核对范围   /   尚未发送");
                Label("AreaHint").Text = UiText.Text("画面已定格。请先隐藏不想分享的内容。返回预览可重新框选。");
                Label("ScopeHint").Text = UiText.Choose("Question    ", "问题    ") + question.Text.Trim() + "\n\n" +
                    UiText.Text(selected == Int32Rect.Empty ? "已选来源的完整画面。" : "只取选区，框外内容不会发送。");
                Flag("Follow").IsChecked = false;
                ScopeChanged();
                Show("Local", false);
                Show("Ask", false);
                Show("Approval", true);
                Show("Connect", true);
                Btn("Connect").IsEnabled = false;
                Show("Leave", true);
                Btn("Leave").Content = UiText.Text("返回本机预览");
                Note("请确认截图内没有隐私信息。讲解只接收图片和问题，不接收音频。");
                At<ScrollViewer>("Rail").ScrollToTop();
                Refresh();
            }
            catch { LeaveOnline("无法核对所选范围，请调整选区。"); }
        }

        bool Permission(CancellationToken grant)
        {
            return !grant.IsCancellationRequested && Usable && guarded && IsWindowVisible(owner) && !IsIconic(owner) &&
                GetWindowDisplayAffinity(owner, out var mask) && mask == 0x11;
        }

        async Task Connect()
        {
            if (!Usable || review == null || !guarded || connection != null || Flag("Agree").IsChecked != true)
                return;
            bool changes = Flag("Follow").IsChecked == true;
            string prompt = question.Text.Trim();
            var options = new RealtimeLink.Options
            {
                Endpoint = Box("Address").Text.Trim(),
                Model = Box("ModelName").Text.Trim(),
                BearerKey = Secret.Password,
                SessionTokenBudget = LessonBudget
            };
            Uri service;
            try
            {
                service = RealtimeLink.ResolveEndpoint(options.Endpoint, options.Model, options.BearerKey);
                if (!service.IsLoopback && string.IsNullOrWhiteSpace(options.BearerKey))
                    throw new InvalidOperationException();
                options.UseSystemProxy = panel.UseRealtimeSystemProxy(service);
            }
            catch
            {
                Note("请核对服务地址、模型与密钥。远端服务须使用安全 WebSocket。");
                Secret.Clear();
                return;
            }
            var c = connection = CancellationTokenSource.CreateLinkedTokenSource(exit.Token);
            var grant = c.Token;
            try
            {
                Host.Topmost = true;
                Secret.Clear();
                Show("Approval", false);
                Show("Connect", false);
                Show("Online", true);
                Btn("Leave").Content = UiText.Text("断开讲解，继续本机预览");
                Label("Remote").Text = service.Authority + "  /  " + options.Model + "\n\n" + prompt;
                Label("Mode").Text = UiText.Text(changes ? "变化跟随已授权" : "单次提问已授权");
                Label("Mode").Foreground = Brushes.Orange;
                Label("Usage").Text = UiText.Text("正在连接…");
                Label("AreaHint").Text = UiText.Text("画面停在本次提问使用的帧。讲解只供参考。");
                Note("正在连接。可随时断开，已发出的内容无法收回。");
                var remote = await LessonChannel.Open(options, true, changes, prompt, review, selected, () => Permission(grant), grant);
                if (!Permission(grant) || c != connection)
                {
                    remote.Dispose();
                    return;
                }
                channel = remote;
                previous = null;
                lastCount = 0;
                PresentSent(review);
                Note(changes ? "仅在选区发生变化后继续提问。请留意通知或切换应用可能带入的内容。" : "已提交单张画面。后续变化不会发出。");
            }
            catch (OperationCanceledException)
            {
                if (connection == c)
                    LeaveOnline("讲解已取消。");
            }
            catch
            {
                if (connection == c)
                    LeaveOnline("讲解连接或提问未完成，请核对服务、授权范围和问题。");
            }
            finally { options.BearerKey = null; }
        }

        void PresentSent(BitmapSource frame)
        {
            review = frame;
            shown = frame;
            shot.Source = LessonChannel.Crop(frame, selected);
            marker = null;
            previous = null;
            ShowResult("", "");
            finalized = false;
            lastCount = channel.Submitted;
            Draw();
        }

        void OnlineTick(BitmapSource current)
        {
            if (!Permission(connection.Token))
            {
                LeaveOnline("来源已停止或讲解窗口无法保护，已断开。");
                return;
            }
            var remote = channel;
            if (remote == null)
                return;
            if (!remote.CanSend)
            {
                LeaveOnline("讲解时限已到。");
                return;
            }
            var state = remote.Read();
            double kib = Math.Ceiling(remote.Payload / 1024d);
            Label("Usage").Text = UiText.Choose(
                $"Images sent: {remote.Submitted}   ·   {kib} KiB\nUsage: {state.ChargedTokens} / {remote.Budget} tokens",
                $"提交 {remote.Submitted} 张   ·   {kib} KiB\n用量 {state.ChargedTokens} / {remote.Budget} token");
            if (state.Status == RealtimeLink.Phase.Closed || state.Status == RealtimeLink.Phase.Rejected ||
                state.Status == RealtimeLink.Phase.BudgetExceeded ||
                state.Status == RealtimeLink.Phase.Cancelled)
            {
                LeaveOnline("本次讲解已停止。请检查网络、服务响应或可用额度。");
                return;
            }

            // Never attach a late position to a different picture.
            if (lastCount != remote.Submitted || sending)
                return;
            if (state.Status == RealtimeLink.Phase.Expired)
            {
                LeaveOnline("这轮讲解已过期。可重新核对当前画面。");
                return;
            }
            if ((state.Text != previous || !finalized && state.Status == RealtimeLink.Phase.Completed) && !string.IsNullOrEmpty(state.Text))
            {
                previous = state.Text;
                finalized = state.Status == RealtimeLink.Phase.Completed && remote.IsLatest(review);
                string words = finalized
                    ? LessonChannel.ReadCaption(state.Text, out marker) : state.Text;
                ShowResult("画面说明", words);
                Draw();
            }
            if (state.Status == RealtimeLink.Phase.RateLimited)
            {
                if (!remote.Following)
                {
                    Note("服务已限速。没有自动重试，可断开后再次提问。");
                    return;
                }
                Note(state.RetryAfter > TimeSpan.Zero ? "服务限速中。暂停补图，已发过的帧不会重发。" : "服务限速已解除。等待选区出现新变化。");
            }
            else if (state.Status != RealtimeLink.Phase.Completed)
                return;
            if (state.ChargedTokens >= remote.Budget || remote.Full || !remote.Following)
            {
                Note(!remote.Following ? "单次回答已收到。此连接不会再发送画面。" : "已达到本次限制，已停止补充画面。");
                Show("Resume", false);
                return;
            }
            if (remote.RequiresResume)
            {
                Show("Resume", true);
                Note("已使用一半以上的 token 阈值，画面跟随已暂停。");
                return;
            }
            if (state.RetryAfter > TimeSpan.Zero || current == null || remote.IsLatest(current))
                return;
            _ = Consider(remote, current);
        }

        async Task Consider(LessonChannel remote, BitmapSource frame)
        {
            sending = true;
            try
            {
                if (await remote.Consider(frame) && remote == channel && Usable)
                    PresentSent(frame);
            }
            catch (OperationCanceledException) { }
            catch { if (remote == channel) LeaveOnline("无法继续补充画面，已断开。"); }
            finally { if (remote == channel) sending = false; }
        }

        void LeaveOnline(string notice = "已返回本机预览。")
        {
            var c = connection;
            connection = null;
            c?.Cancel();
            var previousChannel = channel;
            channel = null;
            previousChannel?.Dispose();
            c?.Dispose();
            sending = false;
            marker = null;
            review = null;
            previous = null;
            Secret.Clear();
            Flag("Agree").IsChecked = false;
            Flag("Follow").IsChecked = false;
            Label("Remote").Text = Label("Usage").Text = Label("ScopeHint").Text = "";
            ShowResult("", "");
            if (ended)
                return;
            Host.Topmost = false;
            Label("Mode").Foreground = new SolidColorBrush(Color.FromRgb(175, 234, 205));
            Label("Mode").Text = UiText.Text("本机预览");
            Show("Ask", true);
            Show("Local", true);
            Show("Approval", false);
            Show("Online", false);
            Show("Connect", false);
            Show("Leave", false);
            Show("Resume", false);
            Label("AreaHint").Text = UiText.Text("拖动调整范围。框选后只识别或讲解框内内容。");
            Display(Volatile.Read(ref latest));
            Note(notice);
            Refresh();
            At<ScrollViewer>("Rail").ScrollToTop();
        }
    }
}
