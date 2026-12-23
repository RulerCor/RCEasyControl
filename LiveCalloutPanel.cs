using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

sealed partial class PanelUI
{
    Button liveCalloutLink;
    LiveSession.ControlCallout liveCallout;
    CancellationTokenSource liveCalloutLife;
    Frame liveCalloutFrame;
    bool locatingLiveCallout, liveCalloutProjected;

    void BuildLiveCallout(Panel parent, Func<string, string, Action, Button> create)
    {
        liveCalloutLink = create("ShowLiveCallout", "指给我看", () => _ = ShowLiveCallout());
        liveCalloutLink.ToolTip = UiText.Text("在选定窗口标出建议位置，由你自行操作。");
        System.Windows.Automation.AutomationProperties.SetHelpText(liveCalloutLink, UiText.Text("在本机重新查找并标出建议位置。"));
        liveCalloutLink.IsEnabled = false;
        parent.Children.Add(liveCalloutLink);
    }

    void SyncLiveCallout(LiveSession.ControlCallout next)
    {
        bool projectionCleared = liveCalloutProjected && drawing?.HasVisibleLayers != true;
        if (projectionCleared || !ReferenceEquals(liveCallout?.Proposal, next?.Proposal))
            ClearLiveCallout();
        liveCallout = next;
        if (projectionCleared && next != null)
            Status("桌面指引已收起。可再次点「指给我看」。");
    }

    void ClearLiveCallout()
    {
        var life = liveCalloutLife;
        liveCalloutLife = null;
        locatingLiveCallout = false;
        liveCalloutProjected = false;
        life?.Cancel();
        if (drawFromControls)
            ClearDrawing();
        life?.Dispose();
        if (liveCalloutFrame != null && displayed == liveCalloutFrame)
        {
            list.SelectedItem = null;
            marker = null;
            DrawMarker();
        }
        liveCalloutFrame = null;
    }

    void CheckLiveCallout(LiveSession channel, LiveSession.ControlCallout expected, Target target, Window window,
        long id, CancellationToken ct)
    {
        CheckGuide(id, target, ct);
        if (!liveReady || live != channel || InSheet || !RealtimeWindowVisible(target, window) ||
            !ReferenceEquals(channel.Read().Callout?.Proposal, expected.Proposal))
            throw new OperationCanceledException();
    }

    void SelectLiveCallout(Frame frame, Item item)
    {
        Mark(frame, item, null);
        liveCalloutFrame = frame;
        SelectGuideControl(item);
    }

    async Task ShowLiveCallout()
    {
        if (!liveReady || liveCallout == null || liveReviewing || locatingLiveCallout || InSheet)
            return;
        var channel = live;
        var expected = liveCallout;
        var target = task.Target;
        var window = companion;
        var id = revision;
        ClearLiveCallout();
        var life = liveCalloutLife = CancellationTokenSource.CreateLinkedTokenSource(liveCancel.Token);
        var ct = life.Token;
        locatingLiveCallout = true;
        Status("正在窗口中查找建议位置。");
        try
        {
            var result = await channel.ReadCalloutAsync(expected, ct);
            CheckLiveCallout(channel, expected, target, window, id, ct);
            SelectLiveCallout(result.Frame, result.Item);

            bool waitedForTarget = guideForeground() != target.H;
            var projection = await WaitForTarget(id, target, ct, fromControls: true);
            CheckLiveCallout(channel, expected, target, window, id, ct);
            if (waitedForTarget)
            {
                result = await channel.ReadCalloutAsync(expected, ct);
                CheckLiveCallout(channel, expected, target, window, id, ct);
                SelectLiveCallout(result.Frame, result.Item);
            }

            bool visible = projection != null && projection == drawing &&
                await projection.ShowAsync(result.Frame, result.Item, locationOnly: true);
            CheckLiveCallout(channel, expected, target, window, id, ct);
            liveCalloutProjected = visible && projection == drawing;
            if (liveCalloutProjected)
                Status("已在目标窗口标出建议位置。请自行操作。");
            else
            {
                if (drawFromControls)
                    ClearDrawing();
                if (!practiceOnly)
                    RevealPanel();
                Status("已在主面板选中建议控件。请在目标窗口自行操作。");
            }
        }
        catch (Exception e) when (ct.IsCancellationRequested || e is OperationCanceledException)
        {
            if (liveCalloutLife == life)
                ClearLiveCallout();
        }
        catch (Exception)
        {
            if (liveCalloutLife == life)
            {
                liveSuggestion = null;
                SyncLiveCallout(null);
                Status("建议位置已失效，请重新提交指令。", true);
            }
        }
        finally
        {
            if (liveCalloutLife == life)
                locatingLiveCallout = false;
            RefreshCompanion();
        }
    }
}
