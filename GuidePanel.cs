using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

sealed partial class PanelUI
{
    GuideOverlay drawing;
    CancellationTokenSource drawLife;
    bool drawFromControls;
    Session guideTask;
    Func<IntPtr> guideForeground = Native.GetForegroundWindow;
    readonly DispatcherTimer drawCheck = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
    object guideContext = new object();
    readonly List<LocalGuide.Binding> guideHistory = new List<LocalGuide.Binding>();
    int guideIndex = -1;
    FollowPoint followPoint, activeFollow;
    long followEpoch, followRevision;
    string followProblem = FollowPoint.AskAgain;
    Func<DateTime> followNow = () => DateTime.UtcNow;
    LocalGuide.Binding RecentGuide => guideIndex >= 0 && guideIndex < guideHistory.Count ? guideHistory[guideIndex] : null;
    void ResetGuideBindings()
    {
        guideContext = new object();
        guideIndex = -1;
        guideHistory.Clear();
        activeFollow = null;
        ForgetFollowPoint("目标或会话已变化。" + FollowPoint.AskAgain);
    }
    void ForgetFollowPoint(string reason)
    {
        followEpoch++;
        followPoint = null;
        followProblem = reason;
    }
    void InvalidateFollowPoint(string reason)
    {
        if (activeFollow != null)
            Stop(reason);
        ForgetFollowPoint(reason);
    }
    void ClearDrawing()
    {
        drawCheck.Stop();
        var c = drawLife;
        drawLife = null;
        drawFromControls = false;
        c?.Cancel();
        drawing?.Dispose();
        drawing = null;
        c?.Dispose();
        if (!InSheet && companion?.IsVisible == true)
            companion.Topmost = true;
        if (!working && !MoreWork && flow == null && liveCancel == null && voiceCancel == null && room == null)
            poll.Stop();
    }
    void ClearMarks()
    {
        ClearDrawing();
        EndRegion();
        strokes.Clear();
        ResetGuideBindings();
        ClearPointerTurn();
        marker = null;
        word = null;
        point = null;
        overlay.Children.Clear();
        Status("已清除标记。");
    }
    void InstallDrawingGuard()
    {
        void PolicyChanged(object sender, RoutedEventArgs args)
        {
            if (!initializing)
                InvalidateFollowPoint("模式或授权已变化。" + FollowPoint.AskAgain);
        }
        foreach (var name in new[] { "Silent", "Automatic", "Together", "Guide", "Local", "Model" })
        {
            R(name).Checked += PolicyChanged;
            R(name).Unchecked += PolicyChanged;
        }
        foreach (var name in new[] { "Strict", "Dry", "Picture", "Ocr", "Points" })
        {
            C(name).Checked += PolicyChanged;
            C(name).Unchecked += PolicyChanged;
        }
        W.IsVisibleChanged += (s, e) =>
        {
            if (!W.IsVisible)
                InvalidateFollowPoint("主面板已隐藏。" + FollowPoint.AskAgain);
        };
        W.StateChanged += (s, e) =>
        {
            if (W.WindowState == WindowState.Minimized)
                InvalidateFollowPoint("主面板已最小化。" + FollowPoint.AskAgain);
        };
        C("Picture").Unchecked += (s, e) =>
        {
            bool projected = !working && drawing != null;
            CancelGuideWork("已撤销画面授权。");
            ClearDrawing();
            ResetGuideBindings();
            ForgetFollowPoint("画面授权已撤销。" + FollowPoint.AskAgain);
            if (projected)
                Status("已撤销画面授权。");
        };
        drawCheck.Tick += (s, e) =>
        {
            if ((!drawFromControls && !Is("Picture")) || drawLife == null || drawLife.IsCancellationRequested ||
                picker.SelectedItem is not Target target || guideForeground() != target.H ||
                !working && drawing?.HasVisibleLayers != true)
                ClearDrawing();
        };
    }
    void CancelGuideWork(string message)
    {
        if (working && (Guided || task != null && task == guideTask))
            Stop(message);
    }
    void CheckGuide(long id, Target target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (id != revision || target == null || picker.SelectedItem != target)
            throw new OperationCanceledException();
    }
    async Task<GuideOverlay> WaitForTarget(long id, Target target, CancellationToken token, bool fromControls = false)
    {
        CheckGuide(id, target, token);
        if (!W.IsVisible || (!fromControls && !Is("Picture")))
            return null;
        Status((fromControls ? "面板已选中建议控件。" : "预览已标出。") + "请在 12 秒内切回目标窗口显示指引，双击 Esc 可停止。");
        if (companion?.IsVisible == true)
            companion.Topmost = false;
        var limit = stopwatch.ElapsedMilliseconds + 12000;
        try
        {
            while (stopwatch.ElapsedMilliseconds < limit)
            {
                CheckGuide(id, target, token);
                if (!W.IsVisible || (!fromControls && !Is("Picture")))
                    return null;
                if (guideForeground() == target.H)
                {
                    target.Check();
                    CheckGuide(id, target, token);
                    ClearDrawing();
                    if (companion?.IsVisible == true)
                        companion.Topmost = false;
                    drawFromControls = fromControls;
                    drawLife = fromControls ? CancellationTokenSource.CreateLinkedTokenSource(token) : new CancellationTokenSource();
                    drawLife.CancelAfter(TimeSpan.FromMinutes(2));
                    drawing = new GuideOverlay(target, drawLife.Token, prefs.ReduceMotion, guideForeground) { CaptionTone = prefs.CaptionTone };
                    drawCheck.Start();
                    poll.Start();
                    return drawing;
                }
                await Task.Delay(65, token);
            }
            return null;
        }
        finally
        {
            if (id == revision && drawing == null && !InSheet && companion?.IsVisible == true)
                companion.Topmost = true;
        }
    }
    async Task ShowGuide(long id, Frame f, Item i, PointAction p, string caption, CancellationToken token)
    {
        var target = f?.View?.target;
        CheckGuide(id, target, token);
        if (f.View.image != null && !Is("Picture"))
            throw new OperationCanceledException();
        Mark(f, i, p);
        if (!string.IsNullOrWhiteSpace(caption))
            Note(caption);
        if (f.View.image == null)
        {
            if (i != null)
            {
                SelectGuideControl(i);
                if (ConsumerMode && guideForeground() == target.H && W.IsVisible)
                {
                    var control = await WaitForTarget(id, target, token, fromControls: true);
                    CheckGuide(id, target, token);
                    if (control != null && control == drawing && await control.ShowAsync(f, i))
                    {
                        CheckGuide(id, target, token);
                        Status("已在目标窗口标出位置。");
                        return;
                    }
                    if (control == drawing) ClearDrawing();
                }
            }
            Status(i != null ? "已在面板控件列表中选中位置。" : "请查看面板中的操作提示。");
            return;
        }
        var projection = i != null || p != null && f.PointGrant ? await WaitForTarget(id, target, token) : null;
        CheckGuide(id, target, token);
        bool ok = projection != null && projection == drawing &&
            (i == null ? await projection.ShowAsync(f, p) : await projection.ShowAsync(f, i));
        CheckGuide(id, target, token);
        ok &= projection == drawing;
        if (!ok)
            ClearDrawing();
        string summary = ok ? "已在目标窗口标出位置。切换窗口或移动目标会清除指引。" :
            "请查看面板里的位置。目标未切到前台或无法安全显示桌面标记。";
        Note(summary);
        Status(summary, !ok);
    }
    void SelectGuideControl(Item item)
    {
        R("ItemsTab").IsChecked = true;
        filter.Clear();
        list.SelectedItem = list.Items.OfType<Row>().FirstOrDefault(row => row.Control == item);
        if (list.SelectedItem != null)
            list.ScrollIntoView(list.SelectedItem);
    }
    async Task ReadTool(Target target, string message, Func<Session, long, CancellationToken, Task> action,
        ActivityJournal.TaskKind kind = ActivityJournal.TaskKind.Read)
    {
        if (working || mcp || InSheet || voiceCancel != null || liveCancel != null || flow != null || selecting)
            return;
        if (target == null || picker.SelectedItem != target)
        {
            Status("请先选择目标窗口。", true);
            return;
        }
        ClearDrawing();
        var id = ++revision;
        using var c = current = new CancellationTokenSource();
        using var entry = Ledger.Shared.BeginTask(kind);
        var scope = guideTask = task = CreateScope(target, false);
        using var authorization = CancellationTokenSource.CreateLinkedTokenSource(c.Token, scope.Token);
        var token = authorization.Token;
        scope.Activity = entry;
        B("Stop").Content = UiText.Text("停止");
        Busy(true);
        Status(message);
        try
        {
            await action(scope, id, token);
            token.ThrowIfCancellationRequested();
            entry.Complete(true);
        }
        catch (Exception e) when (e is OperationCanceledException || token.IsCancellationRequested)
        {
            if (id == revision)
            {
                ClearDrawing();
                Status("已取消。");
            }
        }
        catch (Exception e)
        {
            if (id == revision)
            {
                ClearDrawing();
                Status(e.Message, true);
                Note(e.Message);
            }
        }
        finally
        {
            scope.End();
            if (guideTask == scope)
                guideTask = null;
            if (id == revision)
            {
                if (InSheet)
                    Dismiss();
                current = null;
                task = null;
                Busy(false);
            }
        }
    }
    // 测试入口可提供自建画面，常规构建直接调用授权会话。
    partial void SupplyGuideFrame(Session scope, bool picture, bool ocr, CancellationToken token, bool pointGrant,
        ref Task<Frame> result);
    Task<Frame> ReadGuideFrame(Session scope, bool picture, bool ocr, CancellationToken token, bool pointGrant = false)
    {
        Task<Frame> result = null;
        SupplyGuideFrame(scope, picture, ocr, token, pointGrant, ref result);
        return result ?? scope.Read(picture, ocr, token, pointGrant);
    }
    void RememberGuide(LocalGuide.Binding binding)
    {
        if (binding == null)
            return;
        if (guideIndex + 1 < guideHistory.Count)
            guideHistory.RemoveRange(guideIndex + 1, guideHistory.Count - guideIndex - 1);
        guideHistory.Add(binding);
        if (guideHistory.Count > 12)
            guideHistory.RemoveAt(0);
        guideIndex = guideHistory.Count - 1;
    }
    async Task<LocalGuide.Candidate> ChooseGuide(IReadOnlyList<LocalGuide.Candidate> candidates, CancellationToken ct)
    {
        Desktop.Require(candidates.Count > 0, "无法确定唯一目标。试试选中列表中的控件，再使用画面工具。");
        LocalGuide.Candidate chosen = null;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var choices = new ListBox { MaxHeight = 280, MinHeight = 72 };
        BeginSheet("选择要标记的位置", "指给我看", () =>
        {
            chosen = (choices.SelectedItem as ListBoxItem)?.Tag as LocalGuide.Candidate;
            if (chosen != null)
                Dismiss();
        }, () => tcs.TrySetResult(chosen != null));
        Line("请选择要查看的控件或文字。这里只显示位置。");
        foreach (var option in candidates)
        {
            var b = option.Source == LocalGuide.Source.Control ? option.ScreenBounds : option.ImageBounds;
            var name = (option.ControlId.HasValue ? "#" + option.ControlId + "  " + option.ControlKind : "识别文字") + "   " + option.Label;
            var coord = b.IsEmpty ? "位置不可用" : "左 " + Math.Round(b.Left) + "   上 " + Math.Round(b.Top);
            choices.Items.Add(new ListBoxItem { Content = new TextBlock { Text = name + "\n" + coord, TextWrapping = TextWrapping.Wrap }, Tag = option, IsEnabled = !b.IsEmpty });
        }
        Body.Children.Add(choices);
        B("Accept").IsEnabled = false;
        choices.SelectionChanged += (s, e) => B("Accept").IsEnabled = choices.SelectedIndex >= 0;
        if (companion?.IsVisible == true)
            RevealReview();
        using (ct.Register(() => tcs.TrySetCanceled()))
            if (!await tcs.Task)
                throw new OperationCanceledException();
        ct.ThrowIfCancellationRequested();
        return chosen;
    }
    async Task<string> GetNote(CancellationToken ct)
    {
        string result = null;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TextBox box = null;
        BeginSheet("添加便签", "显示便签", () => { result = box.Text.Trim(); if (result.Length != 0) Dismiss(); }, () => tcs.TrySetResult(result != null && result.Length > 0));
        Line("只显示在选中窗口上。便签不会写入应用，切换窗口后自动清除。");
        box = Field("文字，最多 36 个字符", "", 36);
        B("Accept").IsEnabled = false;
        box.TextChanged += (s, e) => B("Accept").IsEnabled = !string.IsNullOrWhiteSpace(box.Text);
        if (companion?.IsVisible == true)
            RevealReview();
        box.Focus();
        using (ct.Register(() => tcs.TrySetCanceled()))
            if (!await tcs.Task)
                throw new OperationCanceledException();
        ct.ThrowIfCancellationRequested();
        return result;
    }
    static string GuideProblem(LocalGuide.Status s) => s switch
    {
        LocalGuide.Status.ReferenceRequired => "请先选中一个控件，用画面工具里的「在窗口中指示」。",
        LocalGuide.Status.NoPosition => "没有可用位置，请尝试画面和文字识别。",
        LocalGuide.Status.NoMatch => "没有匹配的位置。请换用控件全名或 #编号。",
        LocalGuide.Status.Incompatible => "该位置不支持所说的操作。",
        LocalGuide.Status.IncompleteObservation => "控件列表不完整，无法可靠定位。",
        LocalGuide.Status.TargetChanged => "原位置已变化，请重新指定。",
        _ => "请先更新窗口，再指定一个位置。"
    };
    bool ToneCommand(string text)
    {
        var t = text.Trim().TrimEnd('。', '!', '！').Replace(" ", "");
        var tone = t switch
        {
            "改成黑底黄字" or "黑底黄字" => 2,
            "改成白底黑字" or "白底黑字" => 1,
            "改成黑底白字" or "黑底白字" => 0,
            "改成蓝底白字" or "蓝底白字" => 3,
            _ => -1
        };
        if (tone < 0)
            return false;
        prefs.CaptionTone = tone;
        ClearDrawing();
        Status("本次标注使用" + Tones[tone] + "。可在设置中保存。");
        return true;
    }
    async Task<bool> TryLocalGuide(Target target, string text)
    {
        if (ToneCommand(text))
            return true;
        if (text.IndexOfAny(new[] { '\n', '\r' }) >= 0)
            return false;
        var request = LocalGuide.Parse(text);
        if (request.Status == LocalGuide.Status.Unrecognized)
            return false;
        ForgetFollowPoint(FollowPoint.AskAgain);
        long epoch = followEpoch;
        if (request.Status != LocalGuide.Status.Parsed)
        {
            Status("请一次指定一个位置。例如，查询按钮在哪？", true);
            return true;
        }
        if (request.Intent == LocalGuide.Intent.ClearMarks)
        {
            ClearMarks();
            return true;
        }
        if (request.Intent == LocalGuide.Intent.UndoMark)
        {
            UndoCanvas();
            return true;
        }
        int jump = request.Intent == LocalGuide.Intent.Previous ? -1 : request.Intent == LocalGuide.Intent.Next ? 1 : 0;
        var original = displayed;
        var numbered = original?.View.target == target && original.View.crop == Int32Rect.Empty ? LocalGuide.Capture(original, guideContext) : null;
        await ReadTool(target, "正在核对位置", async (scope, id, ct) =>
        {
            var f = await ReadGuideFrame(scope, scope.Picture, scope.Ocr, ct);
            ct.ThrowIfCancellationRequested();
            var snapshot = LocalGuide.Capture(f, guideContext);
            var match = LocalGuide.Resolve(request, snapshot, DateTime.UtcNow, RecentGuide, numbered);
            var option = match.Suggested;
            Present(f);
            if (jump != 0)
            {
                int n = guideIndex + jump;
                Desktop.Require(n >= 0 && n < guideHistory.Count, "没有更多已选位置。");
                option = LocalGuide.Revalidate(snapshot, guideHistory[n], DateTime.UtcNow);
                Desktop.Require(option != null, "这个位置已变化，请重新选取。");
                guideIndex = n;
            }
            else if (match.Status == LocalGuide.Status.Ambiguous || match.Status == LocalGuide.Status.CandidatesOnly)
                option = await ChooseGuide(match.Candidates, ct);
            Desktop.Require(option != null, GuideProblem(match.Status));
            var confirmed = LocalGuide.Confirm(snapshot, option, DateTime.UtcNow);
            Desktop.Require(confirmed != null, "位置无法复核，请重新读取。");
            if (jump == 0 && request.Operand != LocalGuide.Operand.Recent)
                RememberGuide(confirmed);
            if (option.Source == LocalGuide.Source.Ocr)
            {
                if (epoch == followEpoch)
                    followProblem = "刚才标出的是识别文字。" + FollowPoint.AskAgain;
                word = f.Text.FirstOrDefault(o => o.text == option.Label && new Rect(o.x, o.y, o.width, o.height) == option.ImageBounds);
                marker = null;
                point = null;
                DrawMarker();
                Status("已在本次预览标出识别文字。");
                return;
            }
            var item = f.View.items.Single(i => i.id == option.ControlId);
            if (request.Intent == LocalGuide.Intent.Note || request.Intent == LocalGuide.Intent.Box)
            {
                if (f.View.image == null || !scope.Picture)
                {
                    await ShowGuide(id, f, item, null, null, ct);
                    return;
                }
                Mark(f, item, null);
                var caption = request.Intent == LocalGuide.Intent.Note ? await GetNote(ct) : null;
                await DecorateControl(scope, id, ct, f, item, confirmed, caption);
                return;
            }
            string tip = item.op == "set" ? "在这里输入文字。" : item.op == "press" ? "点击这里。" : item.op == "toggle" ? "在这里切换。" : "查看此处。";
            await ShowGuide(id, f, item, null, "#" + item.id + "   " + item.name + "   " + tip, ct);
            CheckGuide(id, target, ct);
            if (epoch == followEpoch && (request.Intent == LocalGuide.Intent.Locate || request.Intent == LocalGuide.Intent.Mark) &&
                request.Operand != LocalGuide.Operand.Recent)
            {
                followPoint = FollowPoint.Bind(f, item, out followProblem);
                followRevision = id;
            }
        });
        return true;
    }
}
