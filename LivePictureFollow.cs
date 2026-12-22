using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

sealed partial class LiveSession
{
    public enum PictureFollowState
    {
        Off, Waiting, Sampling, Unchanged, Staged, Unavailable, LimitReached
    }

    public sealed class PictureFollowSnapshot
    {
        public readonly bool Available, Enabled;
        public readonly PictureFollowState Status;
        public readonly int Samples, SentPictures, SentBytes;
        public readonly long Turn;

        internal PictureFollowSnapshot(bool available, bool enabled, PictureFollowState status,
            int samples, int sentPictures, int sentBytes, long turn)
        {
            Available = available;
            Enabled = enabled;
            Status = status;
            Samples = samples;
            SentPictures = sentPictures;
            SentBytes = sentBytes;
            Turn = turn;
        }
    }

    // 补图只读取像素和用于遮罩的控件，不占用或更新原观察的审批令牌。
    internal interface IFollowWindow
    {
        Task<Frame> ObserveFollow(CancellationToken ct);
    }

    const int MaxFollowSamples = 24;
    static readonly VisualDelta.Options FollowDifference = new VisualDelta.Options(
        brightnessTolerance: 16, colorTolerance: 24, minimumChangedPixels: 12, minimumChangedFraction: .005);

    bool followEnabled;
    int followSamples;
    long nextFollowRead;
    Task followWorker;
    CancellationTokenSource followCapture;
    PictureFollowState followStatus;

    bool PictureAuthorized => pictures && window.Picture;
    bool PictureFollowAvailable => !closed && clock.Elapsed < duration && !window.Token.IsCancellationRequested &&
        MatchesTarget(window.Target, target, handle, process, processStart) && PictureAuthorized && window is IFollowWindow;

    public void StartPictureFollow(bool explicitlyApproved)
    {
        if (!explicitlyApproved)
            throw new UnauthorizedAccessException("画面跟随需要单独明确授权。");
        lock (gate)
        {
            RequireOpen();
            if (!PictureFollowAvailable)
                throw new UnauthorizedAccessException("选定窗口尚未授权画面跟随。");
            if (!window.IsValid())
                throw new InvalidOperationException("选定窗口已失效，请重新授权。");
            if (followEnabled)
                return;
            followEnabled = true;
            followStatus = PictureFollowState.Waiting;
            StartFollowWorker();
        }
    }

    public void StopPictureFollow()
    {
        lock (gate)
            StopPictureFollowLocked();
    }

    // Keep the completed response and its original one-use proposal reviewable.
    // Never keep accepting new audio after the user reaches the pause threshold.
    internal void StopInputsAtBudget()
    {
        lock (gate)
        {
            if (closed)
                return;
            StopPictureFollowLocked();
            Mute();
            if (speech != null && running?.Approved != true)
                Interrupt(State.Interrupted, "用量暂停，当前收音已中止。");
        }
    }

    void StopPictureFollowLocked()
    {
        followEnabled = false;
        CancelFollowSample();
        if (binding != null)
        {
            link.DropStagedPicture(binding.Turn);
            binding.FollowLatest = null;
        }
    }

    void CancelFollowSample() => followCapture?.Cancel();

    // 发送前的复核由传输线程调用。这里不取得实时会话锁或撤销窗口授权。
    bool CanSharePicture(Frame frame) => PictureAuthorized && !window.Token.IsCancellationRequested &&
        !lifetime.IsCancellationRequested && clock.Elapsed < duration && IsTarget(frame) &&
        ReferenceEquals(window.Last, frame) && (!(window is WindowScope actual) || actual.PictureAvailable());

    bool CanSamplePicture(Binding current) => followSamples < MaxFollowSamples && CanFinishSample(current, CancellationToken.None);

    bool CanFinishSample(Binding current, CancellationToken ct) => !ct.IsCancellationRequested &&
        ReferenceEquals(binding, current) && followEnabled && PictureFollowAvailable &&
        current != null && !current.Taken && ReviewSlotFree &&
        link.CanFollowPicture(current.Turn) && HasFrame(current);

    PictureFollowSnapshot ReadPictureFollow(RealtimeLink.Snapshot remote)
    {
        bool available = PictureFollowAvailable && remote.Status != RealtimeLink.Phase.Closed;
        bool enabled = available && followEnabled;
        bool mutable = enabled && binding != null && CanSamplePicture(binding);
        var status = !enabled ? PictureFollowState.Off :
            followSamples >= MaxFollowSamples || !remote.FollowBudgetAvailable ? PictureFollowState.LimitReached :
            mutable ? followStatus :
            binding?.PictureUnavailable == true && (remote.Status == RealtimeLink.Phase.Queued ||
                remote.Status == RealtimeLink.Phase.AudioBuffering) ? PictureFollowState.Unavailable : PictureFollowState.Waiting;
        return new PictureFollowSnapshot(available, enabled, status, followSamples,
            remote.SentFollowPictures, remote.SentFollowBytes, mutable ? binding.Turn : 0);
    }

    void StartFollowWorker()
    {
        if (followWorker == null && CanSamplePicture(binding))
        {
            nextFollowRead = Math.Max(nextFollowRead, clock.ElapsedMilliseconds + RealtimeLink.FollowIntervalMs);
            followWorker = Task.Run(FollowPictures);
        }
    }

    async Task FollowPictures()
    {
        while (true)
        {
            Binding current;
            CancellationTokenSource stop;
            int delay;
            lock (gate)
            {
                current = binding;
                if (!CanSamplePicture(current))
                {
                    followWorker = null;
                    return;
                }
                stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, window.Token);
                followCapture = stop;
                delay = (int)Math.Max(0, nextFollowRead - clock.ElapsedMilliseconds);
            }
            try
            {
                await Task.Delay(delay, stop.Token).ConfigureAwait(false);
                BitmapSource baseline, previous;
                lock (gate)
                {
                    if (!CanFinishSample(current, stop.Token))
                        continue;
                    followSamples++;
                    nextFollowRead = clock.ElapsedMilliseconds + RealtimeLink.FollowIntervalMs;
                    followStatus = PictureFollowState.Sampling;
                    baseline = current.FollowBaseline;
                    previous = current.FollowLatest;
                }
                await SamplePicture(current, baseline, previous, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception)
            {
                lock (gate)
                    if (CanFinishSample(current, stop.Token))
                        DropPicture(current, PictureFollowState.Unavailable);
            }
            finally
            {
                lock (gate)
                {
                    followCapture = null;
                    stop.Dispose();
                }
            }
        }
    }

    async Task SamplePicture(Binding current, BitmapSource baseline, BitmapSource previous, CancellationToken ct)
    {
        var frame = await ((IFollowWindow)window).ObserveFollow(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (frame?.View == null || !IsTarget(frame) || frame.View.items == null ||
            frame.View.items.Count > Desktop.MaxItems || frame.View.truncated ||
            frame.View.created <= current.Observation.CapturedUtc || !Fresh(frame.View.created))
            throw new InvalidOperationException(NeedObservation);
        baseline = baseline ?? MaskPicture(current.Frame, current.Observation.Controls, RealtimeLink.MaxFollowSide);
        var picture = MaskPicture(frame, Project(frame.View), RealtimeLink.MaxFollowSide);
        bool shareable = picture != null && baseline != null;
        bool changed = shareable && PictureChanged(baseline, picture, ct);
        bool duplicate = changed && previous != null && !PictureChanged(previous, picture, ct);
        var jpeg = changed && !duplicate ? EncodeJpeg(picture, 58, RealtimeLink.MaxFollowJpegBytes) : null;

        lock (gate)
        {
            if (!CanFinishSample(current, ct))
                return;
            current.FollowBaseline = baseline;
            if (!shareable || (changed && !duplicate && jpeg == null))
                DropPicture(current, PictureFollowState.Unavailable);
            else if (!changed)
                DropPicture(current, PictureFollowState.Unchanged);
            else if (duplicate)
                followStatus = link.ConfirmStagedPicture(current.Turn, frame.View.created) ?
                    PictureFollowState.Staged : PictureFollowState.Waiting;
            else if (link.TryStagePicture(current.Turn, jpeg, frame.View.created))
            {
                current.FollowLatest = picture;
                followStatus = PictureFollowState.Staged;
            }
            else
                followStatus = current.FollowLatest == null ? PictureFollowState.Waiting : PictureFollowState.Staged;
        }
    }

    void DropPicture(Binding current, PictureFollowState status)
    {
        link.DropStagedPicture(current.Turn);
        current.FollowLatest = null;
        followStatus = status;
    }

    static bool PictureChanged(BitmapSource before, BitmapSource after, CancellationToken ct) =>
        before.PixelWidth != after.PixelWidth || before.PixelHeight != after.PixelHeight ||
        VisualDelta.Compare(before, after, options: FollowDifference, cancel: ct).Changed;
}
