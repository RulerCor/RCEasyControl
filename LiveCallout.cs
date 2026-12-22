using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

sealed partial class LiveSession
{
    const string GuideDirection = "本轮仅引导，请说明用户可以自行进行的步骤。若能确定一个已共享控件，可用 propose_step 关联其编号。\n\n";
    const string GuideAudioDirection = "请根据本轮用户语音说明下一步。";
    const string CalloutChanged = "实时建议指向的位置已失效，请重新提交指令。";
    internal bool GuidanceOnly
    {
        get;
    }

    public sealed class ControlCallout
    {
        internal readonly RealtimeLink.Suggestion Proposal;
        public readonly string Label;
        public int ControlId => Proposal.Id;

        internal ControlCallout(RealtimeLink.Suggestion proposal, string label)
        {
            Proposal = proposal;
            Label = label;
        }
    }

    internal interface ICalloutWindow
    {
        Task<Frame> ReadGuideControls(CancellationToken ct);
    }

    sealed partial class WindowScope
    {
        public Task<Frame> ReadGuideControls(CancellationToken ct) => scope.ReadGuideControls(ct);
    }

    static bool Usable(Rect bounds) => !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 &&
        bounds.Left > double.NegativeInfinity && bounds.Top > double.NegativeInfinity &&
        bounds.Right < double.PositiveInfinity && bounds.Bottom < double.PositiveInfinity;

    ControlCallout FindCallout(Binding latest, RealtimeLink.Suggestion step, string label) =>
        ReviewSlotFree && window is ICalloutWindow &&
        latest.Controls.TryGetValue(step.Id, out var identity) && identity.CanLocate ?
            (latest.Callout ??= new ControlCallout(step, label)) : null;

    bool CalloutCurrent(Binding latest, ControlCallout expected) =>
        !closed && expected != null && ReferenceEquals(binding, latest) && latest != null &&
        !latest.Taken && !latest.CalloutRejected && ReviewSlotFree && HasFrame(latest) &&
        IsCurrent(latest, expected.Proposal);

    internal async Task<(Frame Frame, Item Item)> ReadCalloutAsync(ControlCallout expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Binding original;
        ControlIdentity identity;
        CancellationTokenSource read;
        lock (gate)
        {
            RequireOpen();
            original = binding;
            if (window is not ICalloutWindow || !CalloutCurrent(original, expected) ||
                !original.Controls.TryGetValue(expected.ControlId, out identity) || !identity.CanLocate)
                throw new InvalidOperationException(CalloutChanged);
            var remaining = original.Observation.CapturedUtc + RealtimeLink.ObservationLifetime - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new InvalidOperationException(CalloutChanged);
            read = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token, window.Token);
            read.CancelAfter(remaining);
        }

        using (read)
        {
            try
            {
                var fresh = await ((ICalloutWindow)window).ReadGuideControls(read.Token).ConfigureAwait(false);
                lock (gate)
                {
                    read.Token.ThrowIfCancellationRequested();
                    if (!CalloutCurrent(original, expected))
                        throw new InvalidOperationException(CalloutChanged);
                    var item = MatchCallout(original, expected.ControlId, identity, fresh);
                    if (item == null)
                    {
                        original.CalloutRejected = true;
                        throw new InvalidOperationException(CalloutChanged);
                    }
                    return (fresh, item);
                }
            }
            catch (Exception) when (!read.IsCancellationRequested)
            {
                lock (gate)
                    if (ReferenceEquals(binding, original) && !original.Taken)
                        original.CalloutRejected = true;
                throw new InvalidOperationException(CalloutChanged);
            }
        }
    }

    Item MatchCallout(Binding original, int id, ControlIdentity identity, Frame fresh)
    {
        var view = fresh?.View;
        if (view?.items == null || view.truncated || view.items.Count > Desktop.MaxItems ||
            view.items.Any(i => i == null) || !IsTarget(fresh) || !Fresh(view.created) ||
            view.created < original.Observation.CapturedUtc || string.IsNullOrEmpty(view.token) ||
            view.token == original.Observation.Token || view.classic != original.View.classic ||
            view.image != null || fresh.PointGrant)
            return null;
        var candidates = view.items.Where(i => i.id == id).Take(2).ToArray();
        if (candidates.Length != 1 || !identity.MatchesLocation(candidates[0]))
            return null;
        var item = candidates[0];
        return view.items.Count(i => i.rid == item.rid) == 1 &&
            original.View.items.Count(i => i?.rid == item.rid) == 1 && !PrivateItem(item) ? item : null;
    }
}
