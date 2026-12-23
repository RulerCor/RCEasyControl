using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

sealed partial class PanelUI
{
    Button pauseLink, refreshLink, followLink;
    UniformGrid liveCommands;
    bool liveAudioPicture, livePictureAllowed, liveFollowAllowed, liveFollowing;
    bool livePaused, liveHalfPending, liveHalfAsked, liveLimitReached;
    int liveThreshold;
    bool NewLiveTurn => liveReady && !livePaused && !liveLimitReached && !liveReviewing && !InSheet;
    void BuildLiveControls(Panel parent, Func<string, string, Action, Button> create)
    {
        liveCommands = new UniformGrid { Rows = 1, Visibility = Visibility.Collapsed };
        BuildLiveCallout(liveCommands, create);
        pauseLink = create("HoldLive", "暂停本轮", HoldLive);
        refreshLink = create("RefreshLive", "补充画面", () => _ = SendLive("", true, pictureOnly: true));
        followLink = create("FollowLive", "停止跟随", ToggleFollow);
        followLink.ToolTip = UiText.Text("为当前指令补发变化图。关闭后仍会按本次授权发送首次画面。");
        liveCommands.Children.Add(pauseLink);
        liveCommands.Children.Add(refreshLink);
        liveCommands.Children.Add(followLink);
        parent.Children.Add(liveCommands);
    }
    void RefreshLiveControls()
    {
        if (liveCommands == null)
            return;
        liveCommands.Visibility = liveReady ? Visibility.Visible : Visibility.Collapsed;
        if (!liveReady)
            return;
        liveCalloutLink.IsEnabled = liveCallout != null && !locatingLiveCallout && !liveReviewing && !InSheet;
        pauseLink.IsEnabled = !InSheet && !liveReviewing && !liveLimitReached;
        pauseLink.Content = liveLimitReached ? UiText.Text("用量已满") : liveHalfPending ? UiText.Text("过半，继续") : livePaused ? UiText.Text("继续协作") : UiText.Text("暂停本轮");
        pauseLink.ToolTip = UiText.Text(liveLimitReached ? "本次连接已达到用量阈值。" :
            livePaused ? "继续后可发送下一条指令，收音需手动开启。" :
            "暂停回复、收音和画面跟随，保留连接与草稿。");
        refreshLink.Visibility = livePictureAllowed ? Visibility.Visible : Visibility.Collapsed;
        followLink.Visibility = liveFollowAllowed ? Visibility.Visible : Visibility.Collapsed;
        RefreshSupplementControls();
        followLink.IsEnabled = NewLiveTurn && liveFollowAllowed;
        followLink.Content = liveFollowing ? UiText.Text("停止跟随") : UiText.Text("恢复跟随");
    }
    void RefreshSupplementControls()
    {
        if (!liveReady || talkHintButton == null || refreshLink == null)
            return;
        string anchor = live.TextDirection;
        bool ready = NewLiveTurn && anchor != null;
        refreshLink.IsEnabled = ready && livePictureAllowed && !liveMicReserved;
        talkHintButton.IsEnabled = ready && !string.IsNullOrWhiteSpace(phrase.Text);
        string caption = anchor == null ? UiText.Text("请先发送新的文字指令。") :
            UiText.Format("沿用本轮文字指令　{0}", anchor.Length <= 44 ? anchor : anchor.Substring(0, 44) + "…");
        talkHintButton.ToolTip = caption + (livePictureAllowed ? "\n" + UiText.Text("会按授权重新读窗，附上可分享的画面。") : "");
        refreshLink.ToolTip = caption + "\n" + UiText.Text("补发获准的窗口画面会计入用量。草稿保留在输入框。");
    }
    void HoldLive()
    {
        if (!liveReady || InSheet || liveReviewing || liveLimitReached)
            return;
        if (livePaused)
        {
            livePaused = liveHalfPending = false;
            Status("可以继续输入。收音和画面跟随需手动恢复。");
            phrase.Focus();
            return;
        }
        ++liveGeneration;
        livePaused = true;
        liveSuggestion = null;
        SyncLiveCallout(null);
        liveMicPreparation?.Cancel();
        live.StopMic();
        live.Cancel();
        liveFollowing = false;
        reply?.Clear();
        Status("已暂停本轮，保留连接和输入草稿。");
    }
    void ToggleFollow()
    {
        if (!NewLiveTurn || !liveFollowAllowed)
            return;
        try
        {
            if (liveFollowing)
                live.StopPictureFollow();
            else
                live.StartPictureFollow(true);
            liveFollowing = live.Read().PictureFollow.Enabled;
            RefreshCompanion();
        }
        catch (Exception) { Status("无法切换画面跟随，请检查本次窗口授权。", true); }
    }
    void ShowLiveCost(LiveSession.Snapshot state)
    {
        if (!liveReady || liveThreshold <= 0)
            return;
        liveFollowing = state.PictureFollow.Enabled;
        bool over = state.ChargedTokens >= liveThreshold;
        if (liveLimitReached || (!over && (liveHalfAsked || state.ChargedTokens * 2 < liveThreshold)))
            return;
        liveLimitReached = over;
        liveHalfAsked = livePaused = true;
        liveHalfPending = !over;
        liveMicPreparation?.Cancel();
        live.StopInputsAtBudget();
        liveFollowing = false;
        Status(over ? "已达到用量阈值。本次连接不再发起新请求。" : "用量已过半。核对本轮后，可点「过半，继续」。");
    }
    static string FollowLabel(LiveSession.PictureFollowSnapshot state)
    {
        string stage = state.Status switch
        {
            LiveSession.PictureFollowState.Sampling => "读取变化",
            LiveSession.PictureFollowState.Unchanged => "无明显变化",
            LiveSession.PictureFollowState.Staged => "补图待发",
            LiveSession.PictureFollowState.Unavailable => "画面不可用",
            LiveSession.PictureFollowState.LimitReached => "跟随已达上限",
            LiveSession.PictureFollowState.Waiting => "等待补图",
            _ => "跟随已关"
        };
        return stage + " · 已补 " + state.SentPictures + " 张";
    }
    void ResetLiveControls()
    {
        livePaused = liveHalfPending = liveHalfAsked = liveLimitReached = false;
        liveFollowAllowed = liveFollowing = livePictureAllowed = liveAudioPicture = false;
        liveThreshold = 0;
        RefreshLiveControls();
    }
}
