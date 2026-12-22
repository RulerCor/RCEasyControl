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
    // Keep an optional grant and conversation only in this panel. Neither is persisted,
    // inherited by parallel tasks, nor available to MCP or live audio sessions.
    sealed class WindowTurn
    {
        readonly Target target;
        readonly IntPtr handle;
        readonly int pid;
        readonly long start;
        readonly ModelOptions model;
        readonly int route;
        internal readonly long Until;
        internal bool Routine;
        internal readonly List<string> Previous = new List<string>();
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
            model.Directions == options.Directions;
    }
    WindowTurn grant, priorTurn, pointerTurn;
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
                CheckGrantScope();
                if (grant != null)
                {
                    long remaining = Math.Max(0, grant.Until - stopwatch.ElapsedMilliseconds);
                    T("GrantHint").Text = IndicatorTarget(picker.SelectedItem as Target) + "    " + TimeSpan.FromMilliseconds(remaining).ToString(@"m\:ss");
                }
                if (grant == null && priorTurn == null && pointerTurn == null) scopeTick.Stop();
            };
        }
        scopeTick.Start();
    }
    void CheckGrantScope()
    {
        if (!ConsumerMode) return;
        if (pointerTurn != null && !Fits(pointerTurn)) ClearPointerTurn();
        if (grant != null && !Fits(grant)) ForgetRunGrant();
        if (priorTurn != null && !Fits(priorTurn)) ClearFollowup();
    }
    void ForgetRunGrant()
    {
        grant = null;
        Visible("ActiveGrant", false);
        if (priorTurn == null && pointerTurn == null) scopeTick?.Stop();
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
        if (grant == null) scopeTick?.Stop();
        if (ConsumerMode && !closingPanel) UpdateModelFace();
    }
    void ArmFollowup()
    {
        if (!Fits(priorTurn) || priorTurn.Previous.Count == 0)
        {
            ClearFollowup();
            return;
        }
        followArmed = true;
        T("ThreadHint").Text = "将带上刚才的要求   " + priorTurn.Previous.Last();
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
        ForgetRunGrant();
        HideResult();
        ResetSurface();
        Status("就绪");
        input.Focus();
    }
    void HideResult()
    {
        hasAnswer = false;
        bubble?.Hide();
        T("AnswerHeadline").Text = "";
        Get<TextBox>("AnswerText").Clear();
        if (!closingPanel && !initializing)
        {
            Adapt();
            if (!working && voiceCancel == null) SetMoment(Pulse.Stage.Idle);
        }
    }
    void CopyReply()
    {
        if (!hasAnswer) return;
        try
        {
            Clipboard.SetText(Get<TextBox>("AnswerText").Text);
            Status("已复制回复。");
        }
        catch { Status("剪贴板忙，请再试一次。", true); }
    }
    void EndReplySession()
    {
        runningModel = false;
        bubble?.Hide();
        if (closingPanel) scopeTick?.Stop();
    }
    void NotifyReply(string title, string text, bool progress, bool canReply)
    {
        if (room != null)
        {
            if (!progress) RoomMessage(room,title,text);
            return;
        }
        if (closingPanel || !ConsumerMode || prefs.HideBubbles || InSheet && !reviewPending || !W.IsLoaded ||
            progress && taskBar != null)
            return;
        if (progress && W.IsActive && W.WindowState != WindowState.Minimized && companion?.IsVisible != true) return;
        // Never put target captions, model URLs, speech, input values or screenshots in progress notices.
        string label = desks.Count > 1 ? "任务 " + deskId + "   " + title : title;
        string copy = prefs.PrivateBubbles && !progress ? "打开任务查看内容。" : text;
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
            bubble.Present(label, copy, progress, canReply, !motion);
        }
        catch (Exception)
        {
            // Notification failure cannot change the outcome of a completed task.
            try { bubble?.Dispose(); } catch { }
            bubble = null;
        }
    }
    void Answer(string title, string result, bool canReply, bool paused = false, bool failed = false)
    {
        if (!ConsumerMode || closingPanel) return;
        runningModel = false;
        hasAnswer = true;
        T("AnswerHeadline").Text = title;
        T("AnswerHeadline").Foreground = ColorOf(failed ? "Error" : paused ? "Ink" : "Success");
        var answer = Get<TextBox>("AnswerText");
        answer.Text = result ?? "";
        answer.ScrollToHome();
        Visible("FollowReply", canReply);
        SetMoment(failed ? Pulse.Stage.Fault : paused ? Pulse.Stage.Paused : Pulse.Stage.Success);
        Adapt();
        Settle(Get<Border>("AnswerCard"), 8, 230);
        NotifyReply(title, answer.Text, false, canReply);
        Get<ScrollViewer>("TaskScroll").ScrollToHome();
    }
    void PublishReply(Runbook job, string original, bool fromMain, bool retained, Target target)
    {
        bool demo = job.Demo;
        if (demo)
        {
            Answer("后台练习完成", "已在练习窗口填入上海、点击查询，并读回“已查询 上海”。没有连接模型。", false);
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
            KeepScopeClock();
        }
        else ClearFollowup();
        followArmed = false;
        Visible("ThreadBanner", false);
        string title = job.FollowUp ? "想再确认一下" : job.Paused || job.Final == "已暂停" ? "已暂停" :
            job.Indicated || job.Guide != null ? "位置提示" : job.Dry ? "下一步建议" : job.Steps == 0 ? "模型回复" : "任务回复";
        string body = job.Reply ?? (job.Final == "已到规划上限" ? "已经达到本次任务的步数上限。请查看记录，核对进度后再继续。" :
            job.Final == "已暂停" ? "窗口切换到了前台，请先检查目标应用。" : job.Final);
        if (job.Dry && job.Guide == null) body += "\n只预览了下一步，没有执行操作。";
        if (job.Indicated && job.Suggested != null && target == picker.SelectedItem)
        {
            pointerTurn = new WindowTurn(target, job.Model, TurnRoute, stopwatch.ElapsedMilliseconds);
            rememberedPointer = job.Suggested;
            KeepScopeClock();
        }
        if (job.FollowUp && Fits(priorTurn)) ArmFollowup();
        Answer(title, body, Fits(priorTurn), job.Paused || job.Final == "已暂停");
    }
    bool ContinueGranted(Session scope, Review review)
    {
        if (RoomGrant(scope,review)) return true;
        if (handsFreeTurn && room != null) return false;
        if (!ConsumerMode || !review.ModelAccess || !review.Reusable || !Fits(grant) ||
            scope.Target != picker.SelectedItem || !scope.BackgroundFirst || scope.Picture && !(scope.Ocr && scope.Points) || !scope.IsValid()) return false;
        long remaining = grant.Until - stopwatch.ElapsedMilliseconds;
        if (remaining <= 0 || current == null) return false;
        review.AllowRoutine = grant.Routine && review.CanOfferRoutine;
        current.CancelAfter((int)Math.Min(180000, remaining));
        Note("在本窗口的连续操作授权内开始。");
        return true;
    }
    Action AccessOptions(Session scope, Review review)
    {
        if (!ConsumerMode || !review.ModelAccess) return null;
        if (handsFreeTurn && room is VoiceRoom currentRoom && currentRoom.Automatic)
        {
            Line("持续对话期间只在这个应用内继续。换应用会再询问。常规查询可在后台完成，其他改动要单独确认。");
            return () =>
            {
                if (RoomMatches(currentRoom) && currentRoom.Target == scope.Target && scope.IsValid())
                {
                    currentRoom.WindowApproved = true;
                    review.AllowRoutine = currentRoom.Routine && review.CanOfferRoutine;
                }
            };
        }
        if (review.Reusable)
            Line("同窗授权 3 分钟。换应用、停止或点「结束授权」即可撤回。");
        if (review.Reusable || review.CanOfferRoutine)
            Line("常规查询可直接完成。覆盖文字或其他改动会再问你。");
        return () =>
        {
            review.AllowRoutine = review.CanOfferRoutine;
            if (review.Reusable && scope.Target == picker.SelectedItem && scope.IsValid() && current != null)
            {
                grant = new WindowTurn(scope.Target, prefs.Options(), TurnRoute, stopwatch.ElapsedMilliseconds) { Routine = true };
                T("GrantHint").Text = "此窗口连续操作  3:00";
                Visible("ActiveGrant", true);
                KeepScopeClock();
                current.CancelAfter(180000);
            }
        };
    }
}
