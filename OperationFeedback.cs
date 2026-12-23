using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

sealed partial class PanelUI
{
    GuideOverlay operationCursor;
    Frame operationSource;
    Task<bool> operationPresentation;
    ResidentBar taskBar;
    int indicatorSlot = -1;
    long lastReadBackAt = -1;
    bool RecentReadBack => lastReadBackAt >= 0 && stopwatch.ElapsedMilliseconds - lastReadBackAt < 3000;
    bool reviewPending;
    int displayedOperationStep;

    int ReserveIndicator()
    {
        if (indicatorSlot >= 0) return indicatorSlot;
        return indicatorSlot = Enumerable.Range(0, Limit).FirstOrDefault(n => !desks.Any(d => d != this && d.indicatorSlot == n));
    }
    string IndicatorTarget(Target target)
    {
        string window = UiText.Text("所选窗口");
        string name = prefs.PrivateBubbles ? window : target.Exe ?? window;
        return desks.Count == 1 ? name : UiText.Choose("Task ", "任务 ") + deskId + "   ·   " + name;
    }
    void RemoveIndicator()
    {
        reviewPending = false;
        try { operationCursor?.Dispose(); } catch { }
        operationCursor = null;
        operationPresentation = null;
        operationSource = null;
        try { taskBar?.Dispose(); } catch { }
        taskBar = null;
        if (room == null) indicatorSlot = -1;
        lastReadBackAt = -1;
        displayedOperationStep = 0;
        Visible("OperationTarget", false);
    }
    void OpenTaskBar(Session scope)
    {
        if (!ConsumerMode || taskBar != null || room != null || prefs.HideBubbles || scope != task ||
            !scope.Active || closingPanel || !W.IsLoaded || companion?.IsVisible == true) return;
        try
        {
            groupBar?.Dispose();
            groupBar = null;
            taskBar = new ResidentBar(W, () => { }, () =>
            {
                if (scope == task && working) StopEverythingHere();
            }, () =>
            {
                if (task != scope || practiceOnly) return;
                if (InSheet) RevealReview(); else RevealPanel();
            }, text => false, taskOnly: true, slot: ReserveIndicator());
            taskBar.Update("正在处理", "", false, true, false);
            taskBar.Show(IndicatorTarget(scope.Target), !motion);
            bubble?.Hide();
        }
        catch
        {
            try { taskBar?.Dispose(); } catch { }
            taskBar = null;
            indicatorSlot = -1;
        }
    }
    void ProgressIndicator(string label, string detail = "", bool review = false, Pulse.Stage? activity = null, bool replay = false)
    {
        if (!working || closingPanel || !ConsumerMode) return;
        if (room != null && handsFreeTurn)
        {
            if (review || !room.Holding) RoomMessage(room, label, detail, review, activity: activity, replay: replay);
            return;
        }
        try { taskBar?.Update(label, UiText.Text(detail), false, true, review, activity: activity, replay: replay); } catch { }
    }
    void RefreshIndicator(string text)
    {
        if (InSheet && reviewPending)
            ProgressIndicator("需要确认", "请在主面板核对这一步。", true);
        else if (text.StartsWith("等待模型", StringComparison.Ordinal))
        {
            if (RecentReadBack)
                ProgressIndicator("已读回窗口", "正在核对结果。", activity: Pulse.Stage.Checking);
            else ProgressIndicator("正在理解", room == null ? "" : "随时可以打断。", activity: Pulse.Stage.Thinking);
        }
        else if (text.StartsWith("读取窗口", StringComparison.Ordinal))
            ProgressIndicator("正在查看", "只查看所选窗口。", activity: Pulse.Stage.Reading);
        else if (text.StartsWith("等待操作", StringComparison.Ordinal))
            ProgressIndicator("正在核对", "正在核对目标位置。", activity: Pulse.Stage.Checking);
        else if (text.StartsWith("前台", StringComparison.Ordinal) || text.StartsWith("后台", StringComparison.Ordinal))
            ProgressIndicator(text);
        else if (text == WindowQueue.Waiting || text.StartsWith("等待同一", StringComparison.Ordinal))
            ProgressIndicator("正在等待", "同一窗口的任务会依次进行。", activity: Pulse.Stage.Queued);
    }
    static string PrepareVerb(string verb) => UiText.Choose("About to " + UiText.Text(verb).ToLowerInvariant(), "准备" + verb);

    static string Verb(Item item, PointAction point)
    {
        switch (point?.op ?? item?.op)
        {
            case "double": return "双击";
            case "click": case "press": return "点击";
            case "set": return "填写";
            case "drag": return "拖动";
            case "select": return "选择";
            case "toggle": return "切换";
            case "scroll": return "滚动";
            case "expand": return "展开";
            case "collapse": return "收起";
            case "range": return "调节";
            default: return "操作";
        }
    }

    void OperationTitle(Session scope, string label, Pulse.Stage activity, int? stepNumber = null)
    {
        if (!ConsumerMode || !working || InSheet || scope != task || closingPanel) return;
        string target = scope.Target?.Title;
        if (string.IsNullOrWhiteSpace(target)) target = scope.Target?.Exe;
        SetMoment(activity, label, replay: stepNumber.HasValue);
        var phase = T("Heading");
        var window = T("OperationTarget");
        if (stepNumber.HasValue) displayedOperationStep = stepNumber.Value;
        window.Text = UiText.Choose("Step ", "第 ") + Math.Max(1, displayedOperationStep) +
            UiText.Choose("  ·  ", " 步  ·  ") + target;
        window.ToolTip = target;
        Visible("OperationTarget", !string.IsNullOrWhiteSpace(target));
        phase.Text = label;
        Settle(phase, 4, 175);
        ShowActivity();
    }
    void TraceOperation(Session scope, Frame frame, Item item, PointAction point, bool sent, int step)
    {
        if (task != scope || !scope.Active || !working || closingPanel || (liveCancel ?? current)?.IsCancellationRequested != false) return;
        string verb = Verb(item, point);
        lastReadBackAt = -1;
        var action = sent ? Pulse.Stage.Sent : Pulse.Stage.Acting;
        var label = sent ? UiText.Choose(UiText.Text(verb) + " sent", verb + "已发出") : PrepareVerb(verb);
        ProgressIndicator(label, sent ? "正在读取应用返回的结果。" : UiText.Choose("Step " + step, "第 " + step + " 步"),
            activity: action, replay: true);
        OperationTitle(scope, label, action, step);
        // Never move the user's pointer. Placement and hit-testing are checked on each frame.
        try
        {
            if (!sent)
            {
                operationCursor ??= new GuideOverlay(scope.Target, scope.Token, !motion) { OperationPreview = true };
                operationSource = frame;
                operationPresentation = point == null ? operationCursor.ShowAsync(frame, item) : operationCursor.ShowAsync(frame, point);
            }
            else if (operationSource == frame && operationPresentation != null)
                operationCursor?.ShowDeliveryFeedback(operationPresentation);
        }
        catch
        {
            try { operationCursor?.Dispose(); } catch { }
            operationCursor = null;
            operationPresentation = null;
            operationSource = null;
        }
    }
    void ReadBackIndicator(Session scope, Frame frame, Item item, PointAction point)
    {
        if (task != scope || !working || closingPanel || (liveCancel ?? current)?.IsCancellationRequested != false) return;
        try
        {
            if (operationSource == frame && operationPresentation != null)
                operationCursor?.ShowReadBackFeedback(operationPresentation);
        }
        catch { /* A disappearing hint cannot change the dispatch result. */ }
        lastReadBackAt = stopwatch.ElapsedMilliseconds;
        ProgressIndicator("已读回窗口", UiText.Choose("Checking the outcome.", "正在核对" + Verb(item, point) + "结果。"), activity: Pulse.Stage.Checking);
        OperationTitle(scope, UiText.Choose("Window read back · Checking outcome", "已读回窗口，正在核对" + Verb(item, point) + "结果"), Pulse.Stage.Checking);
    }
    void PromptReview()
    {
        if (!ConsumerMode || !working || !reviewPending || !InSheet || closingPanel || room != null || taskBar != null) return;
        NotifyReply("需要确认", "打开任务，核对这一步。", true, false);
    }
}
