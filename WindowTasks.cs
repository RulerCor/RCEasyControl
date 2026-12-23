using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

// One visible workspace, independent task state. All mutable list/row updates
// run on the panel's dispatcher. Only immutable request snapshots, cancellation
// and a session for the chosen HWND cross over to the worker threads.
sealed partial class PanelUI
{
    sealed class WindowTask
    {
        internal int Id;
        internal string Words, State, Result, Application;
        internal Target Target, Focus;
        internal ModelOptions Service;
        internal VoiceRoom Conversation;
        internal CancellationTokenSource Cancellation;
        internal Session Scope;
        internal GuideOverlay Cursor;
        internal Task<bool> Presentation;
        internal Frame Marked;
        internal bool Done, Problem, RequireName, Background, ReadOnlyGuide;
        internal Target[] Choices;
        internal ListeningIntent Decision;
        internal TaskCompletionSource<Target> Selection;
        internal bool Running => !Done;
    }

    readonly List<WindowTask> windowTasks = new List<WindowTask>();
    int nextWindowTask;
    bool routingText, multiOpen;
    bool MoreWork => windowTasks.Any(x => x.Running);
    int RunningCount => windowTasks.Count(x => x.Running) + (working ? 1 : 0);
    bool CanAddWhileRunning => ConsumerMode && working && (routingText || runningModel || handsFreeTurn) &&
        !observing && voiceCancel == null && !closingPanel;
    static bool SameService(ModelOptions a, ModelOptions b) => a != null && b != null &&
        a.Model == b.Model && a.Key == b.Key && a.Url == b.Url && a.Mode == b.Mode &&
        a.UseSystemProxy == b.UseSystemProxy && a.Responses == b.Responses && a.Directions == b.Directions;

    bool CanContinue(WindowTask job) => !closingPanel && job.Running && !job.Cancellation.IsCancellationRequested &&
        windowTasks.Contains(job) && SameService(job.Service, prefs.Options()) &&
        (job.Conversation == null || RoomMatches(job.Conversation));

    void CancelTask(WindowTask job)
    {
        if (job == null || !job.Running || job.Cancellation.IsCancellationRequested) return;
        job.State = "正在停止";
        job.Cancellation.Cancel();
        job.Scope?.End();
        job.Selection?.TrySetCanceled();
        UpdateTaskRow(job);
    }
    void CancelWindowTasks(VoiceRoom owner = null)
    {
        foreach (var job in windowTasks.Where(j => j.Running &&
            (owner == null || j.Conversation == owner)).ToArray()) CancelTask(job);
    }

    bool SubmitGroup(string text, Target focus, VoiceRoom conversation = null, Action accepted = null)
    {
        var clauses = ParallelRequest.Split(text, out bool background);
        if (clauses == null) return false;
        if (!QueueWindowTasks(clauses, focus, conversation, null, true, background))
            return true;
        accepted?.Invoke();
        if (conversation != null)
            RoomMessage(conversation, "正在处理 " + clauses.Length + " 项任务", "在任务列表中查看或单独停止。");
        return true;
    }

    bool QueueWindowTasks(string[] clauses, Target focus, VoiceRoom conversation,
        ListeningIntent routed = null, bool replaceRoute = false, bool background = false, WindowTask replace = null)
    {
        if (!ConsumerMode || mcp || !ModelReady || closingPanel || InSheet || clauses == null || clauses.Length == 0 ||
            conversation != null && (!RoomMatches(conversation) || conversation.NewSpeech)) return false;
        if (replace != null && !CanContinue(replace)) return false;
        if (clauses.Length + RunningCount - (replace != null || replaceRoute && routingText && working ? 1 : 0) > Limit)
        {
            const string message = "最多同时处理 6 项任务。请先停下一项，或等它完成。";
            TaskNotice(message);
            if (conversation != null) RoomMessage(conversation, "任务已满", message);
            return false;
        }
        var service = conversation?.Model ?? prefs.Options();
        if (clauses.Any(part => string.IsNullOrWhiteSpace(part) || part.Length > 8000 ||
            prefs.ContainsSavedKey(part) || !CompanionContext.PlainText(part, service.Key)))
        {
            TaskNotice("请检查任务长度，或移除内容中的密钥。");
            return false;
        }
        if (replace != null)
        {
            replace.Done = true;
            RemoveTaskRow(replace);
        }
        while (windowTasks.Count + clauses.Length > Limit)
        {
            var finished = windowTasks.FirstOrDefault(t => t.Done);
            if (finished == null) return false;
            RemoveTaskRow(finished);
        }

        var batch = clauses.Select(words => new WindowTask {
            Id = ++nextWindowTask, Words = words, Focus = focus,
            State = "正在理解", Service = service, Conversation = conversation,
            ReadOnlyGuide = Guided, Decision = clauses.Length == 1 ? routed : null,
            RequireName = clauses.Length > 1,
            Background = background || BackgroundRequested(words),
            Cancellation = conversation == null ? new CancellationTokenSource() :
                CancellationTokenSource.CreateLinkedTokenSource(conversation.Lifetime.Token)
        }).ToArray();
        multiOpen = true;
        foreach (var job in batch)
        {
            windowTasks.Add(job);
            AddTaskRow(job);
        }
        if (!poll.IsEnabled)
        {
            lastEscape = -2000;
            escHeld = Native.GetAsyncKeyState(27) < 0;
            poll.Start();
        }
        TaskNotice("");
        RefreshTaskArea();
        foreach (var job in batch) _ = ExecuteWindowTask(job);
        return true;
    }

    static string PhaseText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "正在处理";
        if (value == WindowQueue.Waiting) return "等待同一窗口的任务完成";
        if (value.StartsWith("等待模型", StringComparison.Ordinal)) return "正在分析窗口";
        if (value.StartsWith("等待操作", StringComparison.Ordinal)) return "正在核对目标";
        if (value.StartsWith("正在操作", StringComparison.Ordinal)) return "准备操作";
        if (value.StartsWith("读取窗口", StringComparison.Ordinal)) return "正在查看窗口";
        return value;
    }

    void WindowProgress(WindowTask job, string text)
    {
        if (!CanContinue(job)) return;
        job.State = PhaseText(text);
        UpdateTaskRow(job);
        ShowParallelActivity(job);
    }

    async Task ExecuteWindowTask(WindowTask job)
    {
        var cancel = job.Cancellation;
        var token = cancel.Token;
        var owner = job.Conversation;
        bool Allowed() => !token.IsCancellationRequested && (owner == null ||
            owner == room && !owner.Locked && owner.Online);
        async Task<T> AtSurface<T>(Func<CancellationToken, Task<T>> action)
        {
            if (owner == null) return await action(token);
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
            owner.TrackSurface(guard);
            try
            {
                guard.Token.ThrowIfCancellationRequested();
                return await action(guard.Token);
            }
            finally { owner.ForgetSurface(guard); }
        }
        void Verify()
        {
            if (!CanContinue(job) || !Allowed()) throw new OperationCanceledException(token);
        }
        void Commit(string state, string result, bool problem = false)
        {
            job.State = state;
            job.Result = result ?? "";
            job.Problem = problem;
        }
        void PostTask(Action callback)
        {
            if (token.IsCancellationRequested || W.Dispatcher.HasShutdownStarted) return;
            W.Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)(() =>
            {
                if (CanContinue(job)) callback();
            }));
        }
        try
        {
            Verify();
            var decision = job.Decision;
            if (decision == null)
            {
                owner?.ReserveRequest();
                decision = await TextDecision(job.Service, job.Words, Array.Empty<string>(), true, token);
            }
            Verify();
            decision = DirectIntent(decision,job.Words);
            if (decision.Kind != "act" && decision.Kind != "guide" && decision.Kind != "follow")
            {
                bool answer = decision.Kind == "answer";
                Commit(answer ? "回复" : "未执行", answer || decision.Kind == "ask" ? decision.Text :
                    "请说出要操作的应用和任务。", !answer);
                return;
            }
            // A second typed command still goes through the same whole-message
            // classifier. Never execute two fragments of an answer or quotation.
            if (job.Decision == null && !job.RequireName && !job.ReadOnlyGuide && decision.Kind == "act" &&
                ParallelRequest.Split(job.Words, out bool allInBackground) is string[] parts)
            {
                if (!QueueWindowTasks(parts,job.Focus,owner,background:allInBackground,replace:job))
                    Commit("未执行", RunningCount - 1 + parts.Length > Limit ?
                        "这组任务超出 6 项上限。请分批发送。" : "请检查这组任务后重试。",true);
                return;
            }
            bool guide = decision.Kind == "guide" || job.ReadOnlyGuide;
            if (owner != null) await owner.WaitForDirection(token);
            Verify();
            job.Application = decision.App;
            WindowProgress(job, "正在定位窗口");
            bool Ready() => CanContinue(job) && (owner == null || !owner.Holding);
            var reply = await AtSurface(ct => ApplicationAction(job.Words, decision.App, guide || job.Background,
                s => WindowProgress(job, s), Ready, ct));
            Verify();
            if (reply != null)
            {
                Commit(reply.Title, reply.Text, !reply.Sent && !guide);
                return;
            }
            var result = await Task.Run(() => ResolveRequest(job.Words, decision.App, job.Focus, null),token);
            Verify();
            // Never let a missing noun in a split command turn two unrelated
            // operations into writes to whichever application now has focus.
            if (job.RequireName && string.IsNullOrWhiteSpace(result.Name))
            {
                Commit("缺少目标", "请单独说出这项任务的窗口名。", true);
                return;
            }
            if (!guide && !job.Background)
            {
                if (owner != null) await owner.WaitForDirection(token);
                Verify();
                if (result.Match == null && result.Choices == null)
                    await AtSurface(async ct =>
                    {
                        await RestoreNamedWindow(result,job.Words,Ready,ct);
                        ct.ThrowIfCancellationRequested();
                        return true;
                    });
            }
            Verify();
            var chosen = result.Match;
            if (chosen == null && result.Choices?.Length > 1)
            {
                job.Choices = result.Choices;
                job.Selection = new TaskCompletionSource<Target>(TaskCreationOptions.RunContinuationsAsynchronously);
                WindowProgress(job,"有同名窗口，请选择");
                using (token.Register(() => job.Selection.TrySetCanceled()))
                    chosen = await job.Selection.Task;
                job.Choices = null;
                job.Selection = null;
                Verify();
            }
            if (chosen == null || !TargetStillAvailable(chosen))
            {
                Commit("未找到窗口",result.Message ?? "窗口已关闭或变化。",true);
                return;
            }
            job.Target = chosen;
            job.Application = chosen.Exe;
            WindowProgress(job, job.Background ? "后台 · 正在查看窗口" : "正在查看窗口");
            var scope = job.Scope = CreateScope(chosen, false, !guide, job.Background);
            PreferForeground(scope, !guide && !job.Background);
            if (owner != null) scope.WaitForDirection = owner.WaitForDirection;
            scope.MayDispatch = () => Allowed() && !guide && (owner == null || !owner.Holding);
            scope.OperationFeedback = (frame,item,point,sent) =>
                PostTask(() => TaskOperation(job,frame,item,point,sent));
            scope.OperationReadBack = (frame,item,point) =>
                PostTask(() =>
                {
                    if (job.Marked == frame && job.Presentation != null)
                    {
                        try { job.Cursor?.ShowReadBackFeedback(job.Presentation); }
                        catch { /* A visual receipt is optional. */ }
                    }
                    WindowProgress(job,"已读回窗口，正在核对");
                });
            Task<bool> Check(Review action) => W.Dispatcher.InvokeAsync(() =>
                CanContinue(job) && scope.Active && job.Scope == scope && scope.Target == chosen &&
                (action == null || !guide && scope.IsActingOn(action.Snapshot) &&
                    action.Snapshot.View.target == chosen && (action.Control == null) != (action.Pointer == null))).Task;
            var work = new Runbook
            {
                Consumer = true, Scope = scope, Model = job.Service, OriginalRequest = job.Words,
                TaskText = job.Words, StartVisual = decision.NeedsImage, Dry = guide,
                ModelLimit = prefs.Rounds, CheckSubmission = Check, StillAllowed = Allowed,
                ReserveRequest = owner == null ? null : new Action(owner.ReserveRequest),
                Show = frame => { }, Note = text => { }, Highlight = (frame,item,point) => { },
                Ask = _ => Task.FromResult(false),
                Phase = state => PostTask(() => WindowProgress(job,state))
            };
            work.PointOut = (f,i,p,caption,ct) => W.Dispatcher.InvokeAsync(
                () => ShowTaskGuide(job,f,i,p,ct)).Task.Unwrap();
            if (guide) work.Guide = work.PointOut;
            await Task.Run(() => work.Start(token), token);
            Verify();
            bool paused = work.Paused || work.Final == "已暂停" || work.FollowUp;
            Commit(work.FollowUp ? "需要补充" : paused ? "已暂停" :
                work.Indicated || guide ? "位置提示" : work.Steps > 0 ? "已读回结果" : "回复",
                work.Reply ?? work.Final, paused);
        }
        catch (OperationCanceledException)
        {
            Commit("已停止", job.Scope?.StopWarning ??
                (job.Scope?.CompletedActions > 0 ? "已停止后续操作，已送达的步骤无法撤回。" : "没有继续执行。"));
        }
        catch (Exception ex)
        {
            TraceBook.Mark(TraceEvent.TaskFailure, failure:ex);
            Commit("未完成", job.Scope?.StopWarning ?? (ex is InvalidOperationException ?
                ex.Message : "请核对窗口和模型连接。详细日志中有本次记录。"), true);
        }
        finally
        {
            job.Done = true;
            job.Cursor?.Dispose();
            job.Cursor = null;
            job.Marked = null;
            job.Presentation = null;
            job.Scope?.End();
            job.Scope = null;
            job.Service = null;
            job.Conversation = null;
            job.Decision = null;
            job.Choices = null;
            job.Selection = null;
            job.Focus = null;
            job.Cancellation = null;
            cancel.Dispose();
            if (!closingPanel && windowTasks.Contains(job))
            {
                UpdateTaskRow(job);
                RefreshTaskArea();
                if (room == owner && owner != null && !owner.Holding && owner.Deciding == null && !working)
                    RoomMessage(owner, MoreWork ? "正在处理 " + RunningCount + " 项任务" : job.State,
                        owner.Muted ? "可继续打字。" : job.Result);
                if (!MoreWork && !working && room == null && drawing == null && liveCancel == null && flow == null)
                    poll.Stop();
            }
        }
    }

    void TaskOperation(WindowTask job, Frame frame, Item item, PointAction point, bool sent)
    {
        if (job.Scope == null) return;
        string verb = Verb(item,point);
        WindowProgress(job, sent ? UiText.Choose(UiText.Text(verb) + " sent · Reading window", verb + "已发出，正在读取结果") : PrepareVerb(verb));
        try
        {
            if (!sent)
            {
                job.Cursor ??= new GuideOverlay(job.Target,job.Scope.Token,!motion) { OperationPreview = true };
                job.Marked = frame;
                job.Presentation = point == null ? job.Cursor.ShowAsync(frame,item) : job.Cursor.ShowAsync(frame,point);
            }
            else if (job.Marked == frame && job.Presentation != null)
                job.Cursor?.ShowDeliveryFeedback(job.Presentation);
        }
        catch { job.Cursor?.Dispose(); job.Cursor = null; }
    }
    async Task ShowTaskGuide(WindowTask job, Frame frame, Item item, PointAction point, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanContinue(job)) return;
        job.Cursor ??= new GuideOverlay(job.Target, job.Scope.Token, !motion);
        bool seen = point == null ? await job.Cursor.ShowAsync(frame,item) : await job.Cursor.ShowAsync(frame, point);
        if (seen) await Task.Delay(1800, ct);
    }
}
