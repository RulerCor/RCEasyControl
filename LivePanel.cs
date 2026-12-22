using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

sealed partial class PanelUI
{
    LiveSession live;
    LiveSession.ActionSuggestion liveSuggestion;
    CancellationTokenSource liveCancel, liveMicPreparation;
    bool liveMicReserved, realtimeMicAllowed, liveReviewing, liveAuthorizing;
    bool liveReady => live != null && liveCancel != null && !liveCancel.IsCancellationRequested;
    long liveGeneration;
    string liveEndpoint = "wss://api.openai.com/v1/realtime", liveModel = "gpt-realtime";
    internal Func<RealtimeLink.Options, Session, bool, CancellationToken, bool, Task<LiveSession>> ConnectLive =
        (options, scope, pictures, token, guided) => LiveSession.ConnectAsync(options, scope, true, pictures, token, guided);

    bool RealtimeWindowVisible(Target target, Window window) => picker.SelectedItem == target && companion == window &&
        window.IsVisible && W.IsVisible && W.WindowState != WindowState.Minimized;

    // wss://host/deployment/v1/realtime and https://host/deployment/v1/responses
    // share a provider. Another port or deployment at that host remains independent.
    bool UseRealtimeSystemProxy(Uri endpoint) => prefs.UsesRealtimeSystemProxy(endpoint);

    Action WatchRealtimeWindow(Target target, Window window, Action revoke)
    {
        void Validate()
        {
            if (!RealtimeWindowVisible(target, window))
                revoke();
        }
        void SelectionChanged(object sender, SelectionChangedEventArgs e) => Validate();
        void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => Validate();
        void StateChanged(object sender, EventArgs e) => Validate();
        void Closed(object sender, EventArgs e) => revoke();

        picker.SelectionChanged += SelectionChanged;
        window.IsVisibleChanged += VisibilityChanged;
        window.Closed += Closed;
        W.IsVisibleChanged += VisibilityChanged;
        W.StateChanged += StateChanged;
        return () =>
        {
            picker.SelectionChanged -= SelectionChanged;
            window.IsVisibleChanged -= VisibilityChanged;
            window.Closed -= Closed;
            W.IsVisibleChanged -= VisibilityChanged;
            W.StateChanged -= StateChanged;
        };
    }

    void OpenRealtime()
    {
        var window = companion;
        if (!CanvasReady || window?.IsVisible != true || picker.SelectedItem is not Target target)
            return;
        RefreshPreferences();
        var id = revision;
        bool guided = Guided;
        bool authorizing = liveAuthorizing = true;
        Action unwatch = null;
        TextBox server = null, model = null, budget = null;
        CheckBox share = null, enableAudio = null, audioPicture = null, follow = null, accept = null;
        TextBlock warning = null;
        PasswordBox password = null;
        BeginSheet("实时协作", "仅本次连接", () =>
        {
            if (!authorizing)
                return;
            try
            {
                Desktop.Require(revision == id && guided == Guided && !working && flow == null && voiceCancel == null &&
                    RealtimeWindowVisible(target, window), "窗口或会话已改变，请重新打开实时协作。");
                Desktop.Require(accept.IsChecked == true, "请先核对授权范围。");
                Desktop.Require(int.TryParse(budget.Text, out var n) && n >= 512 && n <= 1000000, "用量阈值应在 512 到 1000000 之间。");
                bool useImage = share.IsChecked == true;
                Desktop.Require(!useImage || Is("Picture"), "请重新核对画面共享选项。");
                bool micPicture = audioPicture.IsChecked == true;
                bool followChanges = follow.IsChecked == true;
                Desktop.Require(!micPicture || useImage && enableAudio.IsChecked == true, "请核对语音与画面两项授权。");
                Desktop.Require(!followChanges || useImage, "请先授权选定窗口的画面。");
                var options = new RealtimeLink.Options
                {
                    Endpoint = server.Text.Trim(),
                    Model = model.Text.Trim(),
                    BearerKey = password.Password,
                    SessionTokenBudget = n,
                    EnablePcm16Input = enableAudio.IsChecked == true
                };
                var uri = RealtimeLink.ResolveEndpoint(options.Endpoint, options.Model, options.BearerKey);
                Desktop.Require(uri.IsLoopback || options.BearerKey.Length > 0, "请填写此服务的专用密钥。");
                options.UseSystemProxy = UseRealtimeSystemProxy(uri);
                target.Check();
                liveEndpoint = options.Endpoint;
                liveModel = options.Model;
                Dismiss();
                _ = RunLive(target, window, options, useImage, micPicture, followChanges, guided);
            }
            catch (Exception e) { warning.Text = e.Message; }
        }, () =>
        {
            authorizing = liveAuthorizing = false;
            unwatch?.Invoke();
            password?.Clear();
        });
        Line("仅共享    " + target, true);
        Line("每次提交会读取当前控件，发送指令与最多 48 个可用控件的名称和能力。仅共享本次指定的窗口，结束后停止采集。");
        Line(guided ? "本次仅引导。收到控件建议后，可点「指给我看」，由你自行操作。" :
            "收到控件建议后，可点「指给我看」查看位置。要执行，请另行核对并确认操作。");
        Line("兼容 Realtime WebSocket 的服务可能按用量收费，资料保留由服务商决定。不要发送敏感内容。请仔细核对服务地址。");
        server = Field("服务地址", liveEndpoint, 384);
        model = Field("实时模型", liveModel, 120);
        Line("本次连接的专用密钥，不保存", true);
        password = new PasswordBox { Height = 40, MaxLength = 2048, Padding = new Thickness(8) };
        AutomationPropertiesShim(password, "实时服务密钥");
        Body.Children.Add(password);
        budget = Field("本次用量阈值，单位 token", "32000", 7);
        Line("以服务端报告或保守估算累计。过半暂停收音和新请求，确认后可以继续。达到阈值后不再启动新一轮。最后一次请求可超出阈值。");
        share = Flag("文字轮次附带选定窗口的 JPEG 画面", false);
        share.IsEnabled = Is("Picture");
        if (!share.IsEnabled)
            Line("要分享画面，请先在主面板开启「附带画面」。");
        enableAudio = Flag("允许在本次连接中手动开启实时语音直传", false);
        Line("实时语音会把音频送到上面的服务。单击浮窗的「语音直传」才开始收音。失焦、静音或停止会结束采集。");
        audioPicture = Flag("语音直传时也附上选定窗口的画面", false);
        follow = Flag("画面跟随，允许在同一轮补发一张变化图", false);
        audioPicture.IsEnabled = follow.IsEnabled = false;
        Line("跟随只在本轮仍可补图时检查同一个窗口。至少间隔 0.8 秒，每次连接最多检查 24 次，补图最多 8 张。每张都可能增加费用。");
        Line("会话最多两分钟。每轮语音最多 15 秒，累计最多传 90 秒。浮窗收起或主面板最小化即断开。");
        accept = Flag("我已核对服务、共享窗口、费用和选项", false);
        warning = Line("");
        B("Accept").IsEnabled = false;
        accept.Checked += (s, e) => { if (authorizing) B("Accept").IsEnabled = true; };
        accept.Unchecked += (s, e) => { if (authorizing) B("Accept").IsEnabled = false; };
        void Reset() => accept.IsChecked = false;
        server.TextChanged += (s, e) => { password.Clear(); Reset(); };
        model.TextChanged += (s, e) => Reset();
        budget.TextChanged += (s, e) => Reset();
        password.PasswordChanged += (s, e) => Reset();
        void ScopeChanged(object sender, RoutedEventArgs args)
        {
            follow.IsEnabled = share.IsChecked == true && share.IsEnabled;
            audioPicture.IsEnabled = follow.IsEnabled && enableAudio.IsChecked == true;
            if (!follow.IsEnabled)
                follow.IsChecked = false;
            if (!audioPicture.IsEnabled)
                audioPicture.IsChecked = false;
            Reset();
        }
        share.Checked += ScopeChanged;
        share.Unchecked += ScopeChanged;
        enableAudio.Checked += ScopeChanged;
        enableAudio.Unchecked += ScopeChanged;
        follow.Checked += (s, e) => Reset();
        follow.Unchecked += (s, e) => Reset();
        audioPicture.Checked += (s, e) => Reset();
        audioPicture.Unchecked += (s, e) => Reset();
        RevealReview();
        if (!authorizing)
            return;
        if (!RealtimeWindowVisible(target, window))
        {
            Dismiss();
            return;
        }
        unwatch = WatchRealtimeWindow(target, window, () => { if (authorizing) Dismiss(); });
        RefreshCompanion();
    }
    async Task RunLive(Target target, Window window, RealtimeLink.Options options, bool pictures, bool micPicture, bool followChanges, bool guided)
    {
        if (!CanvasReady || !RealtimeWindowVisible(target, window))
        {
            options.BearerKey = null;
            return;
        }
        var id = ++revision;
        ClearDrawing();
        EndRegion();
        _ = speaker.StopAsync();
        liveGeneration++;
        using var c = liveCancel = new CancellationTokenSource();
        var scope = task = new Session(target, Is("Strict"), pictures, false, false, prefs.Language, SelectedRoute) { Pace = (ActionPace)prefs.Pace };
        var unwatch = WatchRealtimeWindow(target, window, () =>
        {
            // 切窗时 ForgetTarget 先撤销实时授权，此处完成 Stop 的界面清理。
            if (revision == id && task == scope)
                Stop("窗口已改变或关闭，实时协作已断开。");
        });
        ResetLiveControls();
        realtimeMicAllowed = options.EnablePcm16Input;
        liveThreshold = options.SessionTokenBudget;
        liveAudioPicture = micPicture;
        livePictureAllowed = pictures;
        liveFollowAllowed = followChanges;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        long nextTargetCheck = stopwatch.ElapsedMilliseconds + 750;
        timer.Tick += (s, e) =>
        {
            if (liveCancel != c || id != revision)
            {
                timer.Stop();
                return;
            }
            if (!RealtimeWindowVisible(target, window))
            {
                Stop("已断开实时协作。");
                return;
            }
            long now = stopwatch.ElapsedMilliseconds;
            if (now < nextTargetCheck)
                return;
            nextTargetCheck = now + 750;
            if (!scope.IsValid())
                Stop("选定窗口已关闭、最小化或改变，实时协作已断开。");
        };
        LiveSession channel = null;
        string finished = "实时会话已结束。";
        bool failed = false;
        Busy(true);
        B("Stop").Content = "停止实时协作";
        reply.Clear();
        talkUsage.Text = "等待服务响应";
        Status("正在连接 " + new Uri(options.Endpoint).Host);
        timer.Start();
        try
        {
            channel = await ConnectLive(options, scope, pictures, c.Token, guided);
            options.BearerKey = null;
            c.Token.ThrowIfCancellationRequested();
            if (revision != id || liveCancel != c)
                return;
            if (!RealtimeWindowVisible(target, window))
            {
                Stop("已断开实时协作。");
                return;
            }
            live = channel;
            if (followChanges)
                channel.StartPictureFollow(true);
            window.Topmost = true;
            if (!practiceOnly)
                window.Activate();
            Status("已连接。输入文字或按你授权的方式开始说话。");
            long lastTurn = -1;
            string lastStatus = "";
            timer.Tick += (s, e) =>
            {
                if (id != revision || live != channel || c.IsCancellationRequested)
                    return;
                var v = channel.Read();
                ShowLiveCost(v);
                if (liveMicReserved && !channel.MicrophoneBusy)
                {
                    if (recording == this)
                        recording = null;
                    liveMicReserved = false;
                }
                if (lastTurn != v.Turn)
                {
                    lastTurn = v.Turn;
                    liveSuggestion = null;
                    reply.Clear();
                }
                liveSuggestion = guided || liveReviewing || !v.CanReview ? null : v.Suggestion;
                SyncLiveCallout(liveReviewing || InSheet ? null : v.Callout);
                string hint = v.Notice;
                if (string.IsNullOrEmpty(hint))
                    hint = v.Status switch
                    {
                        LiveSession.State.Observing => "正在读取选中的窗口。",
                        LiveSession.State.Listening => "正在收音。",
                        LiveSession.State.Waiting => "正在等待服务回应。",
                        LiveSession.State.Responding => "正在接收回复。",
                        LiveSession.State.Applied => "已执行并读回。",
                        LiveSession.State.Declined => "已拒绝此建议。",
                        LiveSession.State.Ready => "实时连接已就绪。",
                        _ => "实时协作中。"
                    };
                var suggestion = v.Suggestion;
                string next = v.Text;
                if (suggestion != null)
                    next += (next.Length > 0 ? "\n" : "") + "待核对    #" + suggestion.ControlId + "   " + suggestion.Label;
                else if (v.Callout != null)
                    next += (next.Length > 0 ? "\n" : "") + "建议位置    #" + v.Callout.ControlId + "   " + v.Callout.Label;
                if (!string.Equals(reply.Text, next, StringComparison.Ordinal))
                    reply.Text = next;
                if (lastStatus != hint && !InSheet && !livePaused && !locatingLiveCallout)
                {
                    lastStatus = hint;
                    Status(hint, v.Status == LiveSession.State.Failed);
                }
                var audio = v.MicActive ? "   录音 " + v.MicLevelPercent + "%" : "";
                var alert = v.ChargedTokens >= options.SessionTokenBudget ? "已达到用量阈值    " :
                    2 * v.ChargedTokens >= options.SessionTokenBudget ? "已过半    " : "";
                talkUsage.Text = alert + "余 " + v.Remaining.ToString(@"mm\:ss") + "    " + v.Requests + " 轮    " +
                    v.ChargedTokens + " / " + options.SessionTokenBudget + " token" + audio + (pictures ? "    附画面" : "") +
                    (v.MicSharesPicture ? "    语音带图" : "") + (liveFollowAllowed ? "\n" + FollowLabel(v.PictureFollow) : "");
                RefreshCompanion();
            };
            await channel.Completion;
            if (id == revision)
            {
                var state = channel.Read();
                if (!string.IsNullOrWhiteSpace(state.Notice))
                    finished = state.Notice;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            failed = true;
            finished = "实时连接未完成。请检查网络、模型、地址和本次密钥。";
        }
        finally
        {
            options.BearerKey = null;
            unwatch();
            timer.Stop();
            channel?.Dispose();
            scope.End();
            if (channel != null)
                try
                {
                    await channel.Completion;
                }
                catch { }
            if (id == revision && liveCancel == c)
            {
                string delivery = scope.StopWarning;
                EndRealtime();
                task = null;
                if (InSheet)
                    Dismiss();
                Busy(false);
                Status(delivery ?? finished, failed || delivery != null);
            }
        }
    }
    async Task SendLive(string text, bool supplement, bool pictureOnly = false)
    {
        if (!liveReady)
            return;
        if (pictureOnly && (!supplement || !livePictureAllowed || liveMicReserved || !string.IsNullOrEmpty(text)))
            return;
        if (!pictureOnly && string.IsNullOrWhiteSpace(text))
        {
            Status(supplement ? "请先填写补充说明。单独补图请用「补充画面」。" : "请先填写新的指令。");
            return;
        }
        if (supplement && live.TextDirection == null)
        {
            Status("当前没有可补充的文字指令。请用「发送指令」开始新一轮。");
            return;
        }
        ShowLiveCost(live.Read());
        if (livePaused)
            return;
        if (liveReviewing || InSheet)
        {
            if (!InSheet)
                Status("正在结束核对，请稍后发送。");
            return;
        }
        var channel = live;
        var generation = ++liveGeneration;
        var token = liveCancel.Token;
        liveSuggestion = null;
        SyncLiveCallout(null);
        reply.Clear();
        try
        {
            if (pictureOnly)
                await channel.RefreshPictureAsync(token);
            else if (supplement)
                await channel.SupplementAsync(text, token);
            else
                await channel.SendAsync(text, token);
            if (!pictureOnly && channel == live && generation == liveGeneration && phrase.Text.Trim() == text)
                phrase.Clear();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (channel == live && generation == liveGeneration) Status(e.Message, true); }
    }
    async Task ReviewLive()
    {
        if (!liveReady || liveReviewing || liveSuggestion == null || Guided || live.GuidanceOnly || InSheet)
            return;
        var channel = live;
        var scope = task;
        var proposal = liveSuggestion;
        var ct = liveCancel.Token;
        liveSuggestion = null;
        liveReviewing = true;
        SyncLiveCallout(null);
        RefreshCompanion();
        try
        {
            bool applied = await channel.ReviewAsync(proposal, (review, token) => W.Dispatcher.InvokeAsync(() =>
            {
                bool Ready() => live == channel && liveReady && !ct.IsCancellationRequested && !token.IsCancellationRequested;
                if (!Ready() || InSheet)
                    return Task.FromResult(false);
                var confirmation = Confirm(scope, review, token);
                if (InSheet)
                {
                    var approve = submit;
                    void Approve()
                    {
                        if (submit == (Action)Approve && Ready())
                            approve();
                    }
                    submit = Approve;
                    B("Decline").Content = "拒绝本次操作";
                }
                return confirmation;
            }, DispatcherPriority.Normal, token).Task.Unwrap(), ct);
            if (live != channel || ct.IsCancellationRequested)
                return;
            if (applied && scope.Last != null)
                Present(scope.Last);
            Status(applied ? "操作已送达并读回。" : "已取消本次操作。");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (live == channel) Status(e.Message, true); }
        finally
        {
            if (live == channel)
            {
                liveReviewing = false;
                RefreshCompanion();
            }
        }
    }
    async void ToggleRealtimeMic()
    {
        if (!liveReady)
            return;
        if (liveMicReserved || liveMicPreparation != null)
        {
            MuteRealtime();
            return;
        }
        ShowLiveCost(live.Read());
        if (livePaused)
            return;
        if (!realtimeMicAllowed || Muted || recording != null || liveReviewing || InSheet || companion?.IsActive != true)
        {
            Status("请检查麦克风授权、静音开关和其他任务。", true);
            return;
        }
        var channel = live;
        using var preparing = new CancellationTokenSource();
        liveMicPreparation = preparing;
        recording = this;
        RefreshCompanion();
        try
        {
            await QuietForInputAsync();
            if (preparing.IsCancellationRequested || live != channel || !NewLiveTurn || !realtimeMicAllowed ||
                Muted || companion?.IsActive != true)
                return;
            channel.StartMic(true, liveAudioPicture);
            liveMicReserved = true;
            Status("正在向实时服务发送语音。");
        }
        catch (Exception)
        {
            if (!preparing.IsCancellationRequested && live == channel)
                Status("麦克风不可用，请先检查系统权限。", true);
        }
        finally
        {
            liveMicPreparation = null;
            if (!liveMicReserved && recording == this)
                recording = null;
            RefreshCompanion();
        }
    }
    void MuteRealtime()
    {
        liveMicPreparation?.Cancel();
        if (live != null && liveMicReserved && !liveReviewing)
            live.StopMic(liveCalloutLife != null);
    }
    async void ReleaseLiveMic(LiveSession owner)
    {
        try
        {
            if (owner != null)
                await owner.Completion;
        }
        catch { }
        if (recording == this && room == null && releasingRoom != this && voiceCancel == null && flow == null && !liveMicReserved)
            recording = null;
    }
    void EndRealtime()
    {
        liveMicPreparation?.Cancel();
        var c = liveCancel;
        if (c == null)
            return;
        liveCancel = null;
        var channel = live;
        live = null;
        SyncLiveCallout(null);
        liveGeneration++;
        ResetLiveControls();
        realtimeMicAllowed = false;
        liveReviewing = false;
        liveSuggestion = null;
        c.Cancel();
        task?.End();
        channel?.Dispose();
        if (liveMicReserved)
        {
            liveMicReserved = false;
            ReleaseLiveMic(channel);
        }
        reply?.Clear();
        if (talkUsage != null)
            talkUsage.Text = "";
    }
}
