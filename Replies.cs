using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

sealed partial class PanelUI
{
    // Short-lived conversational references belong to this panel and its current model.
    sealed class WindowTurn
    {
        readonly Target target;
        readonly IntPtr handle;
        readonly int pid;
        readonly long start;
        readonly ModelOptions model;
        readonly int route;
        internal readonly long Until;
        internal readonly List<string> Previous = new List<string>();
        internal string Question;
        internal WindowTurn(Target window, ModelOptions options, int mode, long now)
        {
            target = window;
            handle = window.H;
            pid = window.Pid;
            start = window.Start;
            model = options;
            route = mode;
            Until = now + 180000;
        }
        internal bool Fits(Target window, ModelOptions options, int mode, long now) =>
            target == window && handle == window.H && pid == window.Pid && start == window.Start &&
            now < Until && route == mode && model.Model == options.Model && model.Url == options.Url &&
            model.Mode == options.Mode && model.Key == options.Key && model.Responses == options.Responses &&
            model.UseSystemProxy == options.UseSystemProxy && model.Directions == options.Directions;
    }
    WindowTurn priorTurn, pointerTurn;
    FollowPoint rememberedPointer;
    void ClearPointerTurn()
    {
        pointerTurn = null;
        rememberedPointer = null;
    }
    bool hasAnswer, followArmed;
    bool runningModel;
    DispatcherTimer scopeTick;
    ReplyBubble bubble;
    int TurnRoute => TalkPermissions + (Guided ? 8 : 0) + (int)SelectedRoute * 16;
    bool Fits(WindowTurn turn) => turn != null && turn.Fits(picker.SelectedItem as Target, prefs.Options(), TurnRoute, stopwatch.ElapsedMilliseconds);
    void KeepScopeClock()
    {
        if (scopeTick == null)
        {
            scopeTick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            scopeTick.Tick += (s, e) =>
            {
                if (closingPanel) { scopeTick.Stop(); return; }
                CheckConversationScope();
                if (priorTurn == null && pointerTurn == null) scopeTick.Stop();
            };
        }
        scopeTick.Start();
    }
    void CheckConversationScope()
    {
        if (!ConsumerMode) return;
        if (pointerTurn != null && !Fits(pointerTurn)) ClearPointerTurn();
        if (priorTurn != null && !Fits(priorTurn)) ClearFollowup();
    }
    void ClearFollowup()
    {
        ForgetQuestion();
        priorTurn = null;
        ClearPointerTurn();
        followArmed = false;
        Visible("ThreadBanner", false);
        Visible("FollowReply", false);
        T("ThreadHint").Text = "";
        T("ThreadHint").ToolTip = null;
        scopeTick?.Stop();
        if (ConsumerMode && !closingPanel) UpdateModelFace();
    }
    static string[] PriorWindowContext(WindowTurn turn) => turn.Question == null ? turn.Previous.ToArray() :
        turn.Previous.Skip(Math.Max(0, turn.Previous.Count - 2)).Concat(new[] { "Assistant asked: " + turn.Question }).ToArray();

    void ArmFollowup()
    {
        if (!Fits(priorTurn) || priorTurn.Previous.Count == 0)
        {
            ClearFollowup();
            return;
        }
        followArmed = true;
        T("ThreadHint").Text = UiText.Format("将带上刚才的要求   {0}", priorTurn.Previous.Last());
        T("ThreadHint").ToolTip = string.Join("\n", priorTurn.Previous);
        Visible("ThreadBanner", true);
        UpdateModelFace();
    }
    void ContinueReply()
    {
        if (working || InSheet || voiceCancel != null || closingPanel) return;
        bubble?.Hide();
        if (!practiceOnly) RevealPanel();
        SetDetails(false);
        bool valid = Fits(priorTurn);
        HideResult();
        if (valid)
        {
            ArmFollowup();
            Status("接着说，或输入新的要求。");
        }
        else Status("上次对话已结束，请直接说新的要求。");
        input.Focus();
    }
    void FreshTask()
    {
        if (working || InSheet || closingPanel) return;
        ClearFollowup();
        ClearCompanionContext();
        HideResult();
        ResetSurface();
        Status("就绪");
        input.Focus();
    }
    void HideResult()
    {
        hasAnswer = false;
        ResetCopyFeedback();
        bubble?.Hide();
        T("AnswerHeadline").Text = "";
        Get<TextBox>("AnswerText").Clear();
        if (!closingPanel && !initializing)
        {
            Adapt();
            if (!working && voiceCancel == null) SetMoment(Pulse.Stage.Idle);
        }
    }
    int copyRevision;
    internal Action<string> CopyReplyText = Clipboard.SetText;
    void ResetCopyFeedback()
    {
        ++copyRevision;
        if (!ConsumerMode || closingPanel) return;
        B("CopyAnswer").Content = UiText.Text("复制");
        AutomationProperties.SetName(B("CopyAnswer"), UiText.Text("复制回复"));
        Visible("CopyIssue",false);
    }
    async void CopyReply()
    {
        if (!hasAnswer || closingPanel) return;
        var answer = Get<TextBox>("AnswerText");
        ResetCopyFeedback();
        int expected = copyRevision;
        try
        {
            CopyReplyText(answer.Text);
        }
        catch
        {
            Visible("CopyIssue",true);
            answer.Focus();
            if (answer.SelectionLength == 0) answer.SelectAll();
            return;
        }
        B("CopyAnswer").Content = UiText.Text("已复制");
        AutomationProperties.SetName(B("CopyAnswer"), UiText.Text("已复制回复"));
        await System.Threading.Tasks.Task.Delay(1650);
        if (!closingPanel && expected == copyRevision) ResetCopyFeedback();
    }
    void EndReplySession()
    {
        runningModel = false;
        bubble?.Hide();
        if (closingPanel) scopeTick?.Stop();
    }
    void NotifyReply(string title, string text, bool progress, bool canReply, Pulse.Stage? activity = null)
    {
        if (room != null)
        {
            if (!progress) RoomMessage(room, title, text, content: true, activity: activity);
            return;
        }
        if (closingPanel || !ConsumerMode || prefs.HideBubbles || InSheet && !reviewPending || !W.IsLoaded ||
            progress && taskBar != null)
            return;
        if (progress && W.IsActive && W.WindowState != WindowState.Minimized && companion?.IsVisible != true) return;
        // Never put target captions, model URLs, speech, input values or screenshots in progress notices.
        string label = (desks.Count > 1 ? UiText.Choose("Task ", "任务 ") + deskId + "   " : "") + UiText.Text(title);
        string copy = prefs.PrivateBubbles && !progress ? UiText.Text("打开任务查看内容。") : progress ? UiText.Text(text) : text;
        try
        {
            bubble ??= new ReplyBubble(W, ContinueReply,
                () =>
                {
                    if (closingPanel) return;
                    bubble?.Hide();
                    if (!practiceOnly && reviewPending && InSheet) { RevealReview(); return; }
                    if (!practiceOnly) RevealPanel();
                    SetDetails(false);
                },
                () => { if (working && !closingPanel) Stop("已停止。已发出的动作无法撤回。"); });
            bubble.Present(label, copy, progress, canReply, !motion, activity);
        }
        catch (Exception)
        {
            // Notification failure cannot change the outcome of a completed task.
            try { bubble?.Dispose(); } catch { }
            bubble = null;
        }
    }
    void Answer(string title, string result, bool canReply, bool paused = false, bool failed = false, bool content = false,
        Pulse.Stage? activity = null)
    {
        if (!ConsumerMode || closingPanel) return;
        runningModel = false;
        hasAnswer = true;
        ResetCopyFeedback();
        T("AnswerHeadline").Text = UiText.Text(title);
        var stage = activity ?? (failed ? Pulse.Stage.Fault : paused ? Pulse.Stage.Paused : Pulse.Stage.Reply);
        var color = stage == Pulse.Stage.Fault ? "Error" : stage == Pulse.Stage.Success ? "Success" : "Link";
        T("AnswerHeadline").Foreground = ColorOf(stage is Pulse.Stage.Fault or Pulse.Stage.Success ? color : "Ink");
        answerPulse?.SetResourceReference(Pulse.AccentProperty, color);
        var answer = Get<TextBox>("AnswerText");
        answer.Text = (content ? result : UiText.Text(result)) ?? "";
        answer.ScrollToHome();
        Visible("FollowReply", canReply);
        SetMoment(stage);
        answerPulse?.Set(stage, !MayAnimatePulse, replay: true);
        Adapt();
        Settle(Get<Border>("AnswerCard"), 8, 230);
        NotifyReply(title, answer.Text, false, canReply, stage);
        Get<ScrollViewer>("TaskScroll").ScrollToHome();
    }
    void PublishReply(Runbook job, string original, bool fromMain, bool retained, Target target)
    {
        bool demo = job.Demo;
        if (demo)
        {
            Answer("后台练习完成", "已在练习窗口填入上海、点击查询，并读回“已查询 上海”。没有连接模型。", false, activity: job.Verified ? Pulse.Stage.Success : Pulse.Stage.Reply);
            return;
        }
        bool userTurn = job.ModelTurnCompleted && !job.Dry && fromMain;
        if ((userTurn || job.ModelTurnCompleted && fromMain && job.Guide != null) && input.Text.Trim() == original) input.Clear();
        if (!retained) ClearFollowup();
        if (userTurn && original.Length <= 320 && CompanionContext.PlainText(original, job.Model.Key) &&
            target == picker.SelectedItem && (!retained || Fits(priorTurn)))
        {
            if (priorTurn == null) priorTurn = new WindowTurn(target, job.Model, TurnRoute, stopwatch.ElapsedMilliseconds);
            if (priorTurn.Previous.Count == 3) priorTurn.Previous.RemoveAt(0);
            priorTurn.Previous.Add(original);
            priorTurn.Question = job.FollowUp ? SafeContextExcerpt(job.Reply) : null;
            KeepScopeClock();
        }
        else ClearFollowup();
        followArmed = false;
        Visible("ThreadBanner", false);
        string title = job.FollowUp ? "想再确认一下" : job.Paused || job.Final == "已暂停" ? "已暂停" :
            job.Indicated || job.Guide != null ? "位置提示" : job.Dry ? "下一步建议" : job.Steps == 0 ? "模型回复" : "任务回复";
        string body = job.Reply ?? (job.Final == "已到规划上限" ? "已经达到本次任务的步数上限。请查看记录，核对进度后再继续。" :
            job.Final == "已暂停" ? "窗口切换到了前台，请先检查目标应用。" : job.Final);
        if (job.Reply == null || !job.ModelTurnCompleted) body = UiText.Text(body);
        if (job.Dry && job.Guide == null) body += "\n" + UiText.Text("只预览了下一步，没有执行操作。");
        if (job.Indicated && job.Suggested != null && target == picker.SelectedItem)
        {
            pointerTurn = new WindowTurn(target, job.Model, TurnRoute, stopwatch.ElapsedMilliseconds);
            rememberedPointer = job.Suggested;
            KeepScopeClock();
        }
        if (job.FollowUp && Fits(priorTurn)) ArmFollowup();
        var stage = job.FollowUp ? Pulse.Stage.Waiting :
            job.Paused || job.Final == "已暂停" ? Pulse.Stage.Paused :
            job.Verified ? Pulse.Stage.Success : Pulse.Stage.Reply;
        Answer(title, body, Fits(priorTurn), content: true, activity: stage);
    }
}
