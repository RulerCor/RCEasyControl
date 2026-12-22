using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

internal enum VoiceFlowCommand
{
    None, Finish, Undo, Replay, Stop, Cancel
}

internal enum VoiceFlowEnd
{
    EndOfInput, Finished, Stopped, Replay, Cancelled, Deactivated, Reading, SessionChanged,
    DurationLimit, DraftLimit, FinishTimedOut, Failed
}

internal sealed class VoiceFlowDraft
{
    internal IReadOnlyList<string> Segments
    {
        get;
    }
    internal VoiceFlowCommand Command
    {
        get;
    }

    internal VoiceFlowDraft(List<string> segments, VoiceFlowCommand command)
    {
        Segments = Array.AsReadOnly(segments.ToArray());
        Command = command;
    }
}

internal sealed class VoiceFlowResult
{
    internal VoiceFlowEnd End
    {
        get;
    }
    internal IReadOnlyList<string> Segments
    {
        get;
    }
    internal string ReplayText
    {
        get;
    }

    internal VoiceFlowResult(VoiceFlowEnd end, List<string> segments, string replay)
    {
        End = end;
        Segments = Array.AsReadOnly(segments.ToArray());
        ReplayText = replay;
    }
}

// 一次显式启动对应一个实例。输入及识别在工作线程，宿主负责窗口与会话生命周期。
internal sealed class VoiceFlow : IDisposable
{
    private enum Phase
    {
        Ready, Listening, Finishing, Stopping, Ended
    }
    internal static readonly TimeSpan ListenLimit = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan FinishLimit = TimeSpan.FromSeconds(3);
    internal const int SegmentLimit = 32, DraftCharacterLimit = 4096;

    private readonly object gate = new object();
    private readonly Func<string, PilotVoice.IContinuousRecognitionSession> open;
    private readonly Func<TimeSpan, Action, IDisposable> schedule;
    private readonly List<string> segments = new List<string>();
    private readonly TaskCompletionSource<bool> finish = Signal();
    private readonly TaskCompletionSource<bool> stop = Signal();
    private readonly TaskCompletionSource<VoiceFlowResult> completion =
        new TaskCompletionSource<VoiceFlowResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    private Phase phase;
    private VoiceFlowEnd end;
    private int draftLength;
    private bool backendEnded, publishing;
    private Action<VoiceFlowDraft> observer;
    private VoiceFlowDraft current, pending;
    private string replay;

    internal PilotVoice.InputMeter Meter { get; } = new PilotVoice.InputMeter();
    internal bool IsListening
    {
        get
        {
            lock (gate)
                return phase == Phase.Listening;
        }
    }

    internal VoiceFlow() : this(PilotVoice.OpenContinuous, (delay, tick) =>
        new Timer(_ => tick(), null, delay, Timeout.InfiniteTimeSpan))
    {
    }

    internal VoiceFlow(Func<string, PilotVoice.IContinuousRecognitionSession> open,
        Func<TimeSpan, Action, IDisposable> schedule)
    {
        this.open = open;
        this.schedule = schedule;
    }

    // 草稿通知在工作线程串行交付。慢订阅者收到最新快照，录音不会等待订阅者。
    // 返回的任务只在识别与音频资源清理完毕后完成。
    internal Task<VoiceFlowResult> StartAsync(string language, Action<VoiceFlowDraft> onDraft = null,
        PilotVoice.FinalEvidence evidence = null)
    {
        lock (gate)
        {
            if (phase != Phase.Ready)
                throw new InvalidOperationException("语音协作需要为每次开始创建新会话。");
            var deadline = schedule(ListenLimit, () => StopWith(VoiceFlowEnd.DurationLimit));
            observer = onDraft;
            phase = Phase.Listening;
            _ = Task.Run(() => RunAsync(language, deadline, evidence));
            return completion.Task;
        }
    }

    // 宿主执行只读预查前，以及应用异步预查结果前，都检查快照是否仍然有效。
    internal bool IsCurrent(VoiceFlowDraft draft)
    {
        lock (gate)
            return draft != null && phase == Phase.Listening && ReferenceEquals(current, draft);
    }

    internal void Finish()
    {
        lock (gate)
        {
            if (phase != Phase.Listening)
                return;
            phase = Phase.Finishing;
            InvalidateDraft();
            finish.TrySetResult(true);
        }
    }

    internal void Stop() => StopWith(VoiceFlowEnd.Stopped);
    internal void Cancel() => Interrupt(VoiceFlowEnd.Cancelled);

    internal void Interrupt(VoiceFlowEnd reason)
    {
        if (!DiscardsDraft(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));
        lock (gate)
            StopLocked(reason);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (phase == Phase.Ready)
                phase = Phase.Ended;
            else
                StopLocked(VoiceFlowEnd.Cancelled);
        }
    }

    private static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool CanStart()
    {
        lock (gate)
            return phase == Phase.Listening;
    }

    private async Task RunAsync(string language, IDisposable deadline, PilotVoice.FinalEvidence evidence)
    {
        PilotVoice.IContinuousRecognitionSession recognition = null;
        bool started = false;
        try
        {
            if (CanStart())
            {
                recognition = open(language);
                recognition.Meter = Meter;
                if (recognition is PilotVoice.IFinalEvidenceSource detailed)
                    detailed.Evidence = evidence;
                started = CanStart() && recognition.StartContinuous(AcceptSegment, CanStart, RecognizerEnded);
            }
            if (started)
            {
                await Task.WhenAny(finish.Task, stop.Task).ConfigureAwait(false);
                bool flush;
                lock (gate)
                    flush = phase == Phase.Finishing;
                if (flush)
                {
                    using (schedule(FinishLimit, () => StopWith(VoiceFlowEnd.FinishTimedOut)))
                    {
                        recognition.Finish();
                        await stop.Task.ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception) { StopWith(VoiceFlowEnd.Failed); }
        finally
        {
            try
            {
                bool abort;
                lock (gate)
                    abort = started && !backendEnded;
                if (abort)
                    await recognition.StopContinuousAsync().ConfigureAwait(false);
            }
            catch (Exception) { ReleaseFailed(); }
            finally
            {
                try
                {
                    recognition?.Dispose();
                }
                catch (Exception) { ReleaseFailed(); }
                deadline.Dispose();
                Complete();
            }
        }
    }

    private void RecognizerEnded(Exception error)
    {
        lock (gate)
        {
            if (backendEnded)
                return;
            backendEnded = true;
            StopLocked(error != null ? VoiceFlowEnd.Failed :
                phase == Phase.Finishing ? VoiceFlowEnd.Finished : VoiceFlowEnd.EndOfInput);
        }
    }

    private void StopWith(VoiceFlowEnd reason)
    {
        lock (gate)
            StopLocked(reason);
    }

    private void StopLocked(VoiceFlowEnd reason)
    {
        if (phase == Phase.Ready || phase == Phase.Ended)
            return;
        bool discard = DiscardsDraft(reason);
        if (phase == Phase.Stopping && (!discard || DiscardsDraft(end)))
            return;
        end = reason;
        phase = Phase.Stopping;
        InvalidateDraft();
        if (discard)
        {
            segments.Clear();
            draftLength = 0;
            replay = null;
        }
        stop.TrySetResult(true);
    }

    private static bool DiscardsDraft(VoiceFlowEnd reason) =>
        reason == VoiceFlowEnd.Cancelled || reason == VoiceFlowEnd.Deactivated ||
        reason == VoiceFlowEnd.Reading || reason == VoiceFlowEnd.SessionChanged;

    private void ReleaseFailed()
    {
        lock (gate)
        {
            if (phase != Phase.Stopping || !DiscardsDraft(end))
            {
                end = VoiceFlowEnd.Failed;
                phase = Phase.Stopping;
                replay = null;
            }
        }
    }

    private void Complete()
    {
        lock (gate)
        {
            if (phase != Phase.Stopping)
                end = phase == Phase.Finishing ? VoiceFlowEnd.Finished : VoiceFlowEnd.EndOfInput;
            phase = Phase.Ended;
            InvalidateDraft();
            observer = null;
            completion.TrySetResult(new VoiceFlowResult(end, segments, replay));
            segments.Clear();
            replay = null;
        }
    }

    private void AcceptSegment(string recognized)
    {
        string text = recognized?.Trim();
        if (string.IsNullOrEmpty(text))
            return;
        var command = Classify(text);
        lock (gate)
        {
            if (phase != Phase.Listening && phase != Phase.Finishing)
                return;
            switch (command)
            {
                case VoiceFlowCommand.Finish:
                    // 口令本身已分句。忽略口令后已经排队的音频。
                    StopLocked(VoiceFlowEnd.Finished);
                    return;
                case VoiceFlowCommand.Stop:
                    StopLocked(VoiceFlowEnd.Stopped);
                    return;
                case VoiceFlowCommand.Cancel:
                    StopLocked(VoiceFlowEnd.Cancelled);
                    return;
                case VoiceFlowCommand.Replay:
                    replay = segments.Count == 0 ? null : segments[segments.Count - 1];
                    StopLocked(VoiceFlowEnd.Replay);
                    return;
                case VoiceFlowCommand.Undo:
                    if (segments.Count > 0)
                    {
                        int last = segments.Count - 1;
                        draftLength -= segments[last].Length;
                        segments.RemoveAt(last);
                        PublishDraft(command);
                    }
                    return;
            }

            if (segments.Count == SegmentLimit || text.Length > DraftCharacterLimit - draftLength)
            {
                StopLocked(VoiceFlowEnd.DraftLimit);
                return;
            }
            segments.Add(text);
            draftLength += text.Length;
            PublishDraft(command);
        }
    }

    private void InvalidateDraft()
    {
        current = pending = null;
    }

    private void PublishDraft(VoiceFlowCommand command)
    {
        if (observer == null || phase != Phase.Listening)
            return;
        current = pending = new VoiceFlowDraft(segments, command);
        if (!publishing)
        {
            publishing = true;
            _ = Task.Run(PublishAsync);
        }
    }

    private void PublishAsync()
    {
        while (true)
        {
            VoiceFlowDraft draft;
            Action<VoiceFlowDraft> report;
            lock (gate)
            {
                draft = pending;
                if (draft == null)
                {
                    publishing = false;
                    return;
                }
                pending = null;
                report = observer;
            }
            try
            {
                if (IsCurrent(draft))
                    report(draft);
            }
            catch (Exception) { }
        }
    }

    internal static VoiceFlowCommand Classify(string utterance)
    {
        string phrase = utterance?.Trim().TrimEnd('。', '！', '!', '.').TrimEnd();
        switch (phrase?.ToLowerInvariant())
        {
            case "结束听写":
            case "结束语音协作":
            case "finish listening":
                return VoiceFlowCommand.Finish;
            case "撤回上一句":
            case "undo last sentence":
                return VoiceFlowCommand.Undo;
            case "重听上一句":
            case "replay last sentence":
                return VoiceFlowCommand.Replay;
            case "停止听写":
            case "停止语音协作":
            case "stop listening":
                return VoiceFlowCommand.Stop;
            case "取消听写":
            case "取消语音协作":
            case "cancel listening":
                return VoiceFlowCommand.Cancel;
            default:
                return VoiceFlowCommand.None;
        }
    }
}
