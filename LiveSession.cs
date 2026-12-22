using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

sealed partial class LiveSession : IDisposable
{
    public enum State
    {
        Ready, Observing, Listening, Waiting, Responding, NeedsReview, Reviewing, Applying, Applied, Declined, Interrupted, Failed, Closed
    }

    public sealed class ActionSuggestion
    {
        public readonly long Turn;
        public readonly int ControlId;
        public readonly string Token, Operation, Label, Text;
        public readonly DateTime CapturedUtc;

        internal ActionSuggestion(RealtimeLink.Suggestion proposal, string label, DateTime capturedUtc)
        {
            Turn = proposal.Turn;
            ControlId = proposal.Id;
            Token = proposal.Token;
            Operation = proposal.Op;
            Label = label;
            Text = proposal.Text;
            CapturedUtc = capturedUtc;
        }
    }

    public sealed class Snapshot
    {
        public readonly State Status;
        public readonly RealtimeLink.Phase LinkStatus;
        public readonly string Text, Notice;
        public readonly long Turn, InputTokens, OutputTokens, ChargedTokens;
        public readonly int Requests, SentAudioBytes, MicLevelPercent;
        public readonly bool MicActive, CanReview;
        public readonly TimeSpan Remaining, RetryAfter;
        public readonly DateTime ConnectedUtc;
        public readonly ActionSuggestion Suggestion;
        public readonly ControlCallout Callout;
        public readonly PictureFollowSnapshot PictureFollow;
        public readonly bool MicSharesPicture;

        internal Snapshot(State status, string text, string notice, RealtimeLink.Snapshot link, ActionSuggestion suggestion,
            bool canReview, bool micActive, int micLevel, TimeSpan remaining, DateTime connectedUtc,
            PictureFollowSnapshot pictureFollow, bool micSharesPicture, ControlCallout callout)
        {
            Status = status;
            Text = text;
            Notice = notice;
            LinkStatus = link.Status;
            Turn = link.Turn;
            InputTokens = link.ReportedInputTokens;
            OutputTokens = link.ReportedOutputTokens;
            ChargedTokens = link.ChargedTokens;
            Requests = link.Requests;
            SentAudioBytes = link.SentAudioBytes;
            RetryAfter = link.RetryAfter;
            Suggestion = suggestion;
            Callout = callout;
            CanReview = canReview;
            MicActive = micActive;
            MicLevelPercent = micLevel;
            Remaining = remaining;
            ConnectedUtc = connectedUtc;
            PictureFollow = pictureFollow;
            MicSharesPicture = micSharesPicture;
        }
    }

    // The production adapter uses the caller's actual grant, including its single-use frame reservation.
    internal interface IWindow
    {
        Target Target
        {
            get;
        }
        bool Strict
        {
            get;
        }
        bool Picture
        {
            get;
        }
        CancellationToken Token
        {
            get;
        }
        Frame Last
        {
            get;
        }
        string StopWarning
        {
            get;
        }
        bool IsValid();
        Task<Frame> Observe(bool picture, CancellationToken ct);
        Task<Frame> Act(Frame expected, Step step, Func<Review, Task<bool>> ask, CancellationToken ct);
    }

    sealed partial class WindowScope : IWindow, IFollowWindow, ICalloutWindow
    {
        readonly Session scope;
        readonly Target captureTarget;
        internal WindowScope(Session scope)
        {
            this.scope = scope;
            captureTarget = new Target { H = scope.Target.H, Pid = scope.Target.Pid, Start = scope.Target.Start };
        }
        public Target Target => scope.Target;
        public bool Strict => scope.Strict;
        public bool Picture => scope.Picture;
        public CancellationToken Token => scope.Token;
        public Frame Last => scope.Last;
        public string StopWarning => scope.StopWarning;
        public bool IsValid() => scope.IsValid();
        public Task<Frame> Observe(bool picture, CancellationToken ct) => scope.Read(picture, false, ct, false);
        public Task<Frame> Act(Frame expected, Step step, Func<Review, Task<bool>> ask, CancellationToken ct) =>
            scope.Act(expected, step, null, false, ask, ct, false, false);

        public Task<Frame> ObserveFollow(CancellationToken ct) => Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!SamePictureTarget())
                throw new UnauthorizedAccessException();
            var frame = new Frame { View = Desktop.Scan(captureTarget, true, ct, false, false, RealtimeLink.MaxFollowSide) };
            frame.MarkPosition();
            ct.ThrowIfCancellationRequested();
            if (!SamePictureTarget())
                throw new UnauthorizedAccessException();
            frame.View.target = scope.Target;
            return frame;
        }, ct);

        bool SamePictureTarget() => scope.Active && scope.Picture && scope.Target.H == captureTarget.H &&
            scope.Target.Pid == captureTarget.Pid && scope.Target.Start == captureTarget.Start;

        internal bool PictureAvailable()
        {
            try
            {
                if (!SamePictureTarget())
                    return false;
                captureTarget.Check();
                Native.RequireVisibleFrame(captureTarget.H);
                return SamePictureTarget();
            }
            catch (Exception) { return false; }
        }
    }

    sealed class Binding
    {
        internal Frame Frame;
        internal View View;
        internal RealtimeLink.Observation Observation;
        internal Dictionary<int, ControlIdentity> Controls;
        internal long Turn;
        internal bool Audio, Taken, PictureUnavailable;
        internal BitmapSource FollowBaseline, FollowLatest;
        internal ControlCallout Callout;
        internal bool CalloutRejected;
    }

    sealed class ControlIdentity
    {
        readonly Item item;
        readonly string op, name, nativeName, kind, runtimeId, richClass;
        readonly double? minimum, maximum, position;
        readonly bool? selected, checkState;
        readonly bool direct;
        readonly IntPtr handle;
        readonly Rect bounds;
        readonly object node, radio;

        internal ControlIdentity(Item item)
        {
            this.item = item;
            op = item.op;
            name = item.name;
            nativeName = item.nativeName;
            kind = item.kind;
            runtimeId = item.rid;
            richClass = item.richClass;
            minimum = item.minimum;
            maximum = item.maximum;
            position = item.position;
            selected = item.selected;
            checkState = item.checkState;
            direct = item.direct;
            handle = item.hwnd;
            bounds = item.bounds;
            node = item.node;
            radio = item.radio;
        }

        internal bool Matches(Item current) => ReferenceEquals(item, current) &&
            current.op == op && current.name == name && current.nativeName == nativeName && current.kind == kind &&
            current.rid == runtimeId && current.richClass == richClass && current.minimum == minimum &&
            current.maximum == maximum && current.position == position && current.direct == direct &&
            current.selected == selected && current.checkState == checkState &&
            current.hwnd == handle && current.bounds == bounds &&
            ReferenceEquals(current.node, node) && ReferenceEquals(current.radio, radio);

        internal bool CanLocate => !string.IsNullOrWhiteSpace(runtimeId) && Usable(bounds) &&
            (handle != IntPtr.Zero || node != null);

        internal bool MatchesLocation(Item fresh) => CanLocate && item.bounds == bounds &&
            fresh != null && fresh.bounds == bounds && fresh.hwnd == handle &&
            fresh.selected == selected && fresh.checkState == checkState && Desktop.SameItem(item, fresh);
    }

    enum WorkKind
    {
        Text, Audio, Review
    }

    sealed class Work : IDisposable
    {
        internal readonly WorkKind Kind;
        internal readonly CancellationTokenSource Stop;
        internal readonly CancellationToken Token;
        internal readonly TaskCompletionSource<long> Result = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Direction, Transcript;
        internal bool NeedsImage, IncludePicture, Approved, Declined;
        internal Binding Binding;
        internal RealtimeLink.Suggestion Proposal;
        internal Func<Review, CancellationToken, Task<bool>> Ask;
        internal Speech Speech;

        internal Work(WorkKind kind, CancellationToken session, CancellationToken caller)
        {
            Kind = kind;
            Stop = CancellationTokenSource.CreateLinkedTokenSource(session, caller);
            Token = Stop.Token;
        }

        internal void Cancel() => Stop.Cancel();
        public void Dispose() => Stop.Dispose();
    }

    sealed class Mic
    {
        internal LiveMicrophone Source;
        internal Task Released;
        internal bool Listening = true;
        internal bool IncludePicture;
    }

    sealed class Speech
    {
        internal readonly byte[] Buffer = new byte[48000];
        internal int Buffered, Total;
        internal bool Ended;
        internal long Turn;
    }

    const int PcmPacketBytes = 4800, MaximumSpeechBytes = 720000;
    const string NeedObservation = "实时观察已失效，请重新发送文字或语音。";
    const string BusyApplying = "本次窗口操作正在处理，请等待读取结果。";
    const string NoShareableImage = "本次观察没有可分享的画面。可补充文字或重新读取。";
    const string AudioDirection = "根据本轮用户语音和可用控件，简短回应或提出一个待确认建议。";
    static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(2);
    static readonly Regex SensitiveField = new Regex(
        @"密码|口令|验证码|动态码|密钥|私钥|令牌|银行卡|信用卡|身份证|护照号|安全码|\b(password|passcode|passwd|pin|otp|credential|api[ _-]?key|secret|access[ _-]?token|credit card|card number|cvv|passport)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    readonly object gate = new object();
    readonly IWindow window;
    readonly Target target;
    readonly IntPtr handle;
    readonly int process;
    readonly long processStart;
    readonly RealtimeLink link;
    readonly bool pictures;
    readonly Func<WaitHandle, LiveMicrophone.IInput> microphoneInput;
    readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    readonly SemaphoreSlim signal = new SemaphoreSlim(0, 1);
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly TimeSpan duration;
    readonly DateTime connectedUtc = DateTime.UtcNow;
    readonly Task worker;
    readonly Timer expiry;
    readonly CancellationTokenRegistration scopeRevoked;
    Work waiting, running;
    Binding binding;
    Mic mic;
    Speech speech;
    Task<bool> outstandingPrompt;
    string direction, transcript, notice = "";
    State localState = State.Ready;
    bool closed;

    public Task Completion
    {
        get;
    }

    internal bool MicrophoneBusy
    {
        get
        {
            lock (gate)
                return mic != null;
        }
    }

    public static Task<LiveSession> ConnectAsync(RealtimeLink.Options settings, Session scope, bool approved,
        bool imageApproved, CancellationToken ct, bool guidanceOnly = false)
    {
        if (!approved)
            throw new UnauthorizedAccessException("实时单窗协作需要明确授权。");
        if (scope == null)
            throw new ArgumentNullException(nameof(scope));
        return ConnectAsync(settings, new WindowScope(scope), approved, imageApproved, ct, null, MaximumDuration, guidanceOnly);
    }

    internal static async Task<LiveSession> ConnectAsync(RealtimeLink.Options settings, IWindow window, bool approved,
        bool imageApproved, CancellationToken ct, Func<WaitHandle, LiveMicrophone.IInput> microphoneInput, TimeSpan duration,
        bool guidanceOnly = false)
    {
        if (!approved)
            throw new UnauthorizedAccessException("实时单窗协作需要明确授权。");
        ct.ThrowIfCancellationRequested();
        if (window == null || window.Target == null || window.Token.IsCancellationRequested || !window.IsValid())
            throw new InvalidOperationException("请选择有效的单窗授权。");
        if (imageApproved && !window.Picture)
            throw new UnauthorizedAccessException("选定窗口的画面尚未授权。");
        if (duration <= TimeSpan.Zero || duration > MaximumDuration)
            throw new ArgumentOutOfRangeException(nameof(duration));
        var target = window.Target;
        var handle = target.H;
        var process = target.Pid;
        var processStart = target.Start;
        using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(ct, window.Token))
        {
            var link = await RealtimeLink.ConnectAsync(settings, connecting.Token).ConfigureAwait(false);
            try
            {
                connecting.Token.ThrowIfCancellationRequested();
                if (!MatchesTarget(window.Target, target, handle, process, processStart) || !window.IsValid())
                    throw new InvalidOperationException("选定窗口已变化，请重新授权。");
                return new LiveSession(window, link, target, handle, process, processStart, imageApproved, microphoneInput, duration,
                    guidanceOnly);
            }
            catch
            {
                link.Dispose();
                await link.Completion.ConfigureAwait(false);
                throw;
            }
        }
    }

    LiveSession(IWindow window, RealtimeLink link, Target target, IntPtr handle, int process, long processStart,
        bool pictures, Func<WaitHandle, LiveMicrophone.IInput> microphoneInput, TimeSpan duration, bool guidanceOnly)
    {
        this.window = window;
        this.link = link;
        this.target = target;
        this.handle = handle;
        this.process = process;
        this.processStart = processStart;
        this.pictures = pictures;
        this.microphoneInput = microphoneInput;
        this.duration = duration;
        GuidanceOnly = guidanceOnly;
        worker = Task.Run(Process);
        expiry = new Timer(_ => Close("实时协作已到时限。"), null, duration, Timeout.InfiniteTimeSpan);
        scopeRevoked = window.Token.Register(() => Close("单窗授权已撤销。"));
        Completion = Finish();
    }

    enum TextIntent { New, AddText, RefreshImage }

    internal string TextDirection
    {
        get { lock (gate) return closed ? null : direction; }
    }

    public Task<long> SendAsync(string text, CancellationToken ct) => QueueText(text, TextIntent.New, ct);

    public Task<long> SupplementAsync(string text, CancellationToken ct) => QueueText(text, TextIntent.AddText, ct);

    public Task<long> RefreshPictureAsync(CancellationToken ct) => QueueText("", TextIntent.RefreshImage, ct);

    Task<long> QueueText(string text, TextIntent intent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool supplement = intent != TextIntent.New;
        bool pictureOnly = intent == TextIntent.RefreshImage;
        if ((!pictureOnly && string.IsNullOrWhiteSpace(text)) ||
            !link.CanShareText(text, supplement ? 6000 : 2000 - (GuidanceOnly ? GuideDirection.Length : 0)))
            throw new ArgumentException("请输入有效且不含敏感信息的实时文字。");
        lock (gate)
        {
            RequireOpen();
            if (running?.Approved == true)
                throw new InvalidOperationException(BusyApplying);
            if (supplement && (direction == null || (pictureOnly && !PictureAuthorized)))
                throw new InvalidOperationException("请先发送新的文字指令，再补充文字或已授权画面。");
            string nextDirection = supplement ? direction : text;
            string nextTranscript = !supplement ? "" : JoinTranscript(transcript, text);
            if (!link.CanShareText(nextTranscript, 6000))
                throw new ArgumentException("补充文字过长或含敏感信息。请发送新的指令。");
            Interrupt(State.Observing, "");
            direction = nextDirection;
            transcript = nextTranscript;
            var work = new Work(WorkKind.Text, lifetime.Token, ct)
            {
                Direction = direction,
                Transcript = transcript,
                NeedsImage = pictureOnly
            };
            Enqueue(work);
            return UntilCancelled(work.Result.Task, ct);
        }
    }

    static string JoinTranscript(string previous, string next)
    {
        if (string.IsNullOrEmpty(previous))
            return next;
        return next.Length == 0 ? previous : previous + "\n" + next;
    }

    public void StartMic(bool explicitlyApproved) => StartMic(explicitlyApproved, false);

    public void StartMic(bool explicitlyApproved, bool includePicture)
    {
        if (!explicitlyApproved)
            throw new UnauthorizedAccessException("开启实时麦克风需要明确授权。");
        lock (gate)
        {
            RequireOpen();
            if (!link.PcmInputEnabled)
                throw new InvalidOperationException("连接时尚未启用 PCM16 实时输入。");
            if (includePicture && !PictureAuthorized)
                throw new UnauthorizedAccessException("语音随附画面需要选定窗口的画面授权。");
            if (mic != null)
                throw new InvalidOperationException("实时麦克风已开启或正在释放。");
            if (!window.IsValid())
                throw new InvalidOperationException("选定窗口已失效，请重新授权。");
            TimeSpan remaining = duration - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new InvalidOperationException("实时协作已到时限。");
            var current = new Mic { IncludePicture = includePicture };
            mic = current;
            try
            {
                Func<LiveMicrophone.Packet, CancellationToken, Task> deliver = (packet, ct) => Deliver(current, packet, ct);
                current.Source = microphoneInput == null
                    ? LiveMicrophone.Start(true, deliver, lifetime.Token, remaining)
                    : LiveMicrophone.Start(true, deliver, lifetime.Token, remaining, microphoneInput);
                current.Released = TrackMic(current);
            }
            catch
            {
                mic = null;
                throw;
            }
        }
    }

    public void StopMic(bool keepCompletedSuggestion = false)
    {
        lock (gate)
        {
            if (closed)
                return;
            Mute();
            // A previously approved window operation remains pinned to its own explicit approval.
            if (running?.Approved != true && (speech != null ||
                (binding?.Audio == true && !binding.Taken &&
                    !(keepCompletedSuggestion && link.Read().Status == RealtimeLink.Phase.Completed))))
            {
                Interrupt(State.Interrupted, "实时麦克风已静音。");
                direction = transcript = null;
            }
        }
    }

    public void Cancel()
    {
        lock (gate)
        {
            if (closed)
                return;
            StopPictureFollowLocked();
            Interrupt(State.Interrupted, "本轮实时协作已停止。");
            direction = transcript = null;
        }
    }

    public Snapshot Read()
    {
        lock (gate)
        {
            var remote = link.Read();
            var latest = binding;
            bool sameTurn = !closed && latest != null && latest.Turn == remote.Turn;
            bool ownsFrame = sameTurn && HasFrame(latest);
            string text = sameTurn ? remote.Text : "";
            if (!link.CanShareText(text, 8192))
                text = "已隐藏可能敏感的实时文字。";
            State status = localState;
            string message = notice;
            ActionSuggestion suggestion = null;
            ControlCallout callout = null;
            if (!closed && remote.Status == RealtimeLink.Phase.Closed)
            {
                status = State.Closed;
                text = "";
                message = remote.Notice;
            }
            else if (sameTurn && !latest.Taken)
            {
                message = remote.Notice.Length == 0 ? notice : remote.Notice;
                switch (remote.Status)
                {
                    case RealtimeLink.Phase.Queued:
                        status = State.Waiting;
                        break;
                    case RealtimeLink.Phase.AudioBuffering:
                        status = State.Listening;
                        break;
                    case RealtimeLink.Phase.Streaming:
                        status = State.Responding;
                        break;
                    case RealtimeLink.Phase.Completed:
                        status = State.Ready;
                        var step = remote.Proposal;
                        if (ownsFrame && IsCurrent(latest, step))
                        {
                            if (step.Id == 0)
                            {
                                if (text.Length == 0)
                                    text = step.Text;
                            }
                            else
                            {
                                var control = latest.Observation.Controls.FirstOrDefault(c => c.Id == step.Id);
                                if (control != null)
                                {
                                    if (latest.CalloutRejected)
                                        message = CalloutChanged;
                                    else
                                    {
                                        callout = FindCallout(latest, step, control.Label);
                                        if (GuidanceOnly)
                                            message = callout == null ? "请查看实时回复。需要新位置时请重新提交。" :
                                                "可点「指给我看」核对并标出位置。";
                                        else
                                        {
                                            suggestion = new ActionSuggestion(step, control.Label, latest.Observation.CapturedUtc);
                                            status = State.NeedsReview;
                                            message = callout != null ? "可点「指给我看」查看建议位置。执行需单独确认。" :
                                                "请核对建议后单独确认。";
                                        }
                                    }
                                }
                            }
                        }
                        else if (step != null || !ownsFrame)
                            message = NeedObservation;
                        break;
                    case RealtimeLink.Phase.Expired:
                    case RealtimeLink.Phase.Cancelled:
                        status = State.Interrupted;
                        break;
                    case RealtimeLink.Phase.Rejected:
                    case RealtimeLink.Phase.RateLimited:
                    case RealtimeLink.Phase.BudgetExceeded:
                        status = State.Failed;
                        break;
                }
            }
            bool listening = !closed && mic?.Listening == true;
            if (running?.Approved == true && (closed || running.Token.IsCancellationRequested) && window.StopWarning != null)
                message = window.StopWarning;
            var elapsed = clock.Elapsed;
            var remaining = closed || elapsed >= duration ? TimeSpan.Zero : duration - elapsed;
            bool canReview = suggestion != null && ReviewSlotFree;
            return new Snapshot(status, text, message, remote, suggestion, canReview, listening,
                listening ? mic.Source.LevelPercent : 0, remaining, connectedUtc, ReadPictureFollow(remote),
                listening && mic.IncludePicture && PictureAuthorized, callout);
        }
    }

    public Task<bool> ReviewAsync(Func<Review, Task<bool>> ask, CancellationToken ct)
    {
        if (ask == null)
            throw new ArgumentNullException(nameof(ask));
        return ReviewAsync((review, _) => ask(review), ct);
    }

    public Task<bool> ReviewAsync(Func<Review, CancellationToken, Task<bool>> ask, CancellationToken ct) =>
        ReviewLatest(null, ask, ct);

    public Task<bool> ReviewAsync(ActionSuggestion expected, Func<Review, CancellationToken, Task<bool>> ask, CancellationToken ct)
    {
        if (expected == null)
            throw new ArgumentNullException(nameof(expected));
        return ReviewLatest(expected, ask, ct);
    }

    async Task<bool> ReviewLatest(ActionSuggestion expected, Func<Review, CancellationToken, Task<bool>> ask, CancellationToken ct)
    {
        if (ask == null)
            throw new ArgumentNullException(nameof(ask));
        ct.ThrowIfCancellationRequested();
        Work work;
        lock (gate)
        {
            RequireOpen();
            if (GuidanceOnly)
                throw new UnauthorizedAccessException("本次实时连接仅用于引导。");
            if (!ReviewSlotFree)
                throw new InvalidOperationException("正在读取窗口或处理上一条确认。");
            var latest = binding;
            var proposal = link.Read().Proposal;
            if (latest == null || latest.Taken || latest.CalloutRejected || proposal == null || proposal.Id <= 0 || !HasFrame(latest) ||
                !IsCurrent(latest, proposal) || (expected != null && !MatchesSuggestion(expected, proposal)))
                throw new InvalidOperationException(NeedObservation);
            TimeSpan remaining = latest.Observation.CapturedUtc + RealtimeLink.ObservationLifetime - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new InvalidOperationException(NeedObservation);
            latest.Taken = true;
            CancelFollowSample();
            Mute();
            direction = transcript = null;
            work = new Work(WorkKind.Review, lifetime.Token, ct) { Binding = latest, Proposal = proposal, Ask = ask };
            work.Stop.CancelAfter(remaining);
            Present(State.Reviewing, "");
            Enqueue(work);
        }
        return await work.Result.Task.ConfigureAwait(false) != 0;
    }

    static bool MatchesSuggestion(ActionSuggestion expected, RealtimeLink.Suggestion proposal) =>
        expected.Token == proposal.Token && expected.Turn == proposal.Turn && expected.ControlId == proposal.Id &&
        expected.Operation == proposal.Op && expected.Text == proposal.Text;

    bool ReviewSlotFree => waiting == null && running == null && (outstandingPrompt == null || outstandingPrompt.IsCompleted);

    async Task Process()
    {
        var stop = lifetime.Token;
        try
        {
            while (true)
            {
                await signal.WaitAsync(stop).ConfigureAwait(false);
                Work work;
                Task finishingFollow;
                lock (gate)
                {
                    stop.ThrowIfCancellationRequested();
                    work = waiting;
                    waiting = null;
                    running = work;
                    finishingFollow = followWorker;
                }
                if (work == null)
                    continue;
                long result = 0;
                bool cancelled = false;
                Exception failure = null;
                try
                {
                    if (finishingFollow != null)
                        await finishingFollow.ConfigureAwait(false);
                    lock (gate)
                    {
                        work.Token.ThrowIfCancellationRequested();
                        RequireOpen();
                    }
                    result = work.Kind == WorkKind.Review
                        ? await Apply(work).ConfigureAwait(false)
                        : await Observe(work).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = !work.Declined;
                    FinishFailure(work, cancelled, null);
                }
                catch (Exception error)
                {
                    failure = FinishFailure(work, false, error);
                }
                finally
                {
                    lock (gate)
                    {
                        running = null;
                        work.Dispose();
                        StartFollowWorker();
                        if (failure != null && work.Kind != WorkKind.Audio)
                            work.Result.TrySetException(failure);
                        else if (cancelled || failure != null)
                            work.Result.TrySetCanceled();
                        else
                            work.Result.TrySetResult(result);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    async Task<long> Observe(Work work)
    {
        bool audio = work.Kind == WorkKind.Audio;
        bool wantImage = (work.Kind == WorkKind.Text || work.IncludePicture) && PictureAuthorized;
        Frame frame;
        try
        {
            frame = await window.Observe(wantImage, work.Token).ConfigureAwait(false);
        }
        catch (CaptureUnavailable) when (wantImage && !work.NeedsImage)
        {
            frame = await window.Observe(false, work.Token).ConfigureAwait(false);
        }
        work.Token.ThrowIfCancellationRequested();
        if (frame?.View == null || !IsTarget(frame) || !Fresh(frame.View.created) || frame.View.items == null ||
            frame.View.items.Count > Desktop.MaxItems || frame.View.truncated)
            throw new InvalidOperationException(NeedObservation);
        var controls = Project(frame.View);
        var observation = new RealtimeLink.Observation(frame.View.token, frame.View.created, controls);
        var ids = new HashSet<int>(controls.Select(c => c.Id));
        var identities = frame.View.items.Where(i => ids.Contains(i.id))
            .ToDictionary(i => i.id, i => new ControlIdentity(i));
        byte[] jpeg = wantImage
            ? EncodeJpeg(MaskPicture(frame, controls, audio ? 640 : 1280), audio ? 62 : 68, (audio ? 160 : 512) * 1024)
            : null;
        if (work.NeedsImage && jpeg == null)
            throw new InvalidOperationException(NoShareableImage);
        lock (gate)
        {
            work.Token.ThrowIfCancellationRequested();
            RequireOpen();
            if (!ReferenceEquals(window.Last, frame) || !IsTarget(frame))
                throw new InvalidOperationException(NeedObservation);
            string request = GuidanceOnly ? GuideDirection + work.Direction : work.Direction;
            long turn = link.StartScoped(request, work.Transcript, observation, audio, jpeg, work.NeedsImage,
                jpeg == null ? (Func<bool>)null : () => CanSharePicture(frame), window.Token);
            binding = new Binding
            {
                Frame = frame,
                View = frame.View,
                Observation = observation,
                Controls = identities,
                Turn = turn,
                Audio = audio,
                PictureUnavailable = wantImage && jpeg == null
            };
            followStatus = PictureFollowState.Waiting;
            Present(audio ? State.Listening : State.Waiting, "");
            if (audio)
            {
                work.Speech.Turn = turn;
                FlushSpeech(work.Speech, work.Speech.Ended);
            }
            return turn;
        }
    }

    async Task<long> Apply(Work work)
    {
        bool waited = false;
        // Only action reviews take the queue. Reading, listening and model replies
        // can continue independently until the user asks to review a specific step.
        using var lease = await WindowQueue.Enter(handle, message =>
        {
            waited = true;
            lock (gate)
                if (!closed && !work.Token.IsCancellationRequested && ReferenceEquals(running, work))
                    Present(State.Reviewing, message);
        }, work.Token).ConfigureAwait(false);
        var candidate = work.Proposal;
        var step = new Step { id = candidate.Id, op = candidate.Op, text = candidate.Text };
        var controls = waited ? window as ICalloutWindow : null;
        Frame fresh = null;
        if (controls != null)
        {
            // A predecessor may have changed this window. Compare against a new
            // controls-only read without replacing the frame the suggestion names.
            lock (gate)
                VerifyReview(work, true);
            fresh = await controls.ReadGuideControls(work.Token).ConfigureAwait(false);
        }
        lock (gate)
        {
            VerifyReview(work, true);
            var original = work.Binding;
            if (controls != null && (!original.Controls.TryGetValue(step.id, out var identity) ||
                MatchCallout(original, step.id, identity, fresh) == null))
                throw new InvalidOperationException(NeedObservation);
            Present(State.Reviewing, "");
        }
        await window.Act(work.Binding.Frame, step, review => Confirm(work, review), work.Token).ConfigureAwait(false);
        lock (gate)
        {
            if (!work.Approved)
                throw new InvalidOperationException("本次操作未取得明确确认。");
            // The baseline has returned a fresh read after dispatching this exact step.
            if (!closed && ReferenceEquals(binding, work.Binding))
            {
                Retire();
                Present(State.Applied, "已发出本次操作并重新读取了窗口。");
            }
        }
        return 1;
    }

    async Task<bool> Confirm(Work work, Review review)
    {
        Task<bool> prompt;
        var promptStop = new CancellationTokenSource();
        lock (gate)
        {
            try
            {
                VerifyReview(work, false);
            }
            catch { promptStop.Dispose(); throw; }
            var control = work.Binding.Observation.Controls.Single(c => c.Id == work.Proposal.Id);
            var preview = new Review
            {
                Title = "确认实时控件操作",
                Message = new Step { id = control.Id, op = control.Op, text = work.Proposal.Text }
                    .Describe(new Item { id = control.Id, op = control.Op, name = control.Label }),
                Warning = review?.Warning ?? "请核对操作和选定窗口。"
            };
            prompt = Task.Run(async () =>
            {
                work.Token.ThrowIfCancellationRequested();
                var answer = work.Ask(preview, promptStop.Token);
                return answer != null && await answer.ConfigureAwait(false);
            });
            outstandingPrompt = prompt;
        }
        bool approved;
        try
        {
            approved = await UntilCancelled(prompt, work.Token).ConfigureAwait(false);
        }
        finally
        {
            if (work.Token.IsCancellationRequested)
                CancelPrompt(promptStop);
            _ = prompt.ContinueWith(_ => promptStop.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        lock (gate)
        {
            VerifyReview(work, false);
            if (!approved)
            {
                work.Declined = true;
                return false;
            }
            work.Approved = true;
            Present(State.Applying, "");
            return true;
        }
    }

    static void CancelPrompt(CancellationTokenSource promptStop)
    {
        _ = Task.Run(() =>
        {
            try
            {
                promptStop.Cancel();
            }
            catch (AggregateException) { }
            catch (ObjectDisposedException) { }
        });
    }

    void VerifyReview(Work work, bool requireFrame)
    {
        work.Token.ThrowIfCancellationRequested();
        RequireOpen();
        var expected = work.Binding;
        if (!ReferenceEquals(binding, expected) || !ReferenceEquals(running, work) ||
            !IsCurrent(expected, work.Proposal) || (requireFrame && !HasFrame(expected)))
            throw new InvalidOperationException(NeedObservation);
    }

    Exception FinishFailure(Work work, bool cancelled, Exception error)
    {
        string message = error?.Message == Desktop.Password ? Desktop.Password :
            error?.Message == NeedObservation ? NeedObservation :
            error?.Message == NoShareableImage ? NoShareableImage :
            work.Kind == WorkKind.Review ? "本次实时操作未完成，请重新读取后核对。" : "本轮实时观察或发送未完成。";
        lock (gate)
        {
            if (work.Approved && window.StopWarning != null)
                message = window.StopWarning;
            if (!closed && (work.Approved || !work.Token.IsCancellationRequested ||
                (waiting == null && localState != State.Interrupted)))
            {
                Retire();
                direction = transcript = null;
                if (work.Kind == WorkKind.Audio)
                    Mute();
                if (work.Declined)
                    Present(State.Declined, "本次操作已拒绝。");
                else if (cancelled && !work.Approved)
                    Present(State.Interrupted, work.Kind == WorkKind.Review &&
                        DateTime.UtcNow - work.Binding.Observation.CapturedUtc >= RealtimeLink.ObservationLifetime
                        ? NeedObservation : "本轮实时协作已取消。");
                else
                    Present(State.Failed, message);
            }
        }
        return new InvalidOperationException(message);
    }

    List<RealtimeLink.Control> Project(View view)
    {
        var controls = new List<RealtimeLink.Control>();
        var ids = new HashSet<int>();
        foreach (var item in view.items)
        {
            if (item == null || item.id <= 0 || !ids.Add(item.id))
                throw new InvalidOperationException(NeedObservation);
            if (controls.Count == 48 || (window.Strict && !item.direct) || PrivateItem(item))
                continue;
            switch (item.op)
            {
                case "press":
                    if (item.kind == "Hyperlink" || item.kind == "MenuItem")
                        continue;
                    break;
                case "set":
                case "select":
                case "toggle":
                    break;
                case "range":
                case "scroll":
                    if (!FitsDecimal(item.minimum) || !FitsDecimal(item.maximum) || item.minimum > item.maximum)
                        continue;
                    break;
                default:
                    continue;
            }
            string label = Editable(item) ? (item.richClass == null ? "编辑框" : "富文本编辑框") : item.name;
            if (string.IsNullOrWhiteSpace(label) || !link.CanShareText(label, 120))
                continue;
            var minimum = item.Numeric ? (decimal?)item.minimum.Value : null;
            var maximum = item.Numeric ? (decimal?)item.maximum.Value : null;
            controls.Add(new RealtimeLink.Control(item.id, item.op, label, minimum, maximum));
        }
        return controls;
    }

    static bool FitsDecimal(double? value) =>
        value.HasValue && !double.IsNaN(value.Value) && Math.Abs(value.Value) < (double)decimal.MaxValue;
    static bool Editable(Item item) => item.op == "set" || item.kind == "Edit" || item.richClass != null;

    bool PrivateItem(Item item)
    {
        try
        {
            return !link.CanShareText(item.name ?? "", 512) || !link.CanShareText(item.nativeName ?? "", 512) ||
                SensitiveField.IsMatch(item.name ?? "") || SensitiveField.IsMatch(item.nativeName ?? "");
        }
        catch (RegexMatchTimeoutException) { return true; }
    }

    BitmapSource MaskPicture(Frame frame, IEnumerable<RealtimeLink.Control> controls, int maximum)
    {
        var view = frame.View;
        var image = view.image;
        if (image == null || !image.IsFrozen || view.crop != Int32Rect.Empty || frame.Bounds.IsEmpty ||
            frame.Bounds.Width <= 0 || frame.Bounds.Height <= 0 || view.items.Any(PrivateItem))
            return null;
        var allowed = new HashSet<int>(controls.Select(c => c.Id));
        double scale = Math.Min(1, (double)maximum / Math.Max(image.PixelWidth, image.PixelHeight));
        int width = Math.Max(1, (int)(image.PixelWidth * scale)), height = Math.Max(1, (int)(image.PixelHeight * scale));
        var canvas = new Rect(0, 0, width, height);
        var projected = new DrawingVisual();
        bool visible = false;
        using (var drawing = projected.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Black, null, canvas);
            foreach (var item in view.items)
            {
                if (!allowed.Contains(item.id) || Editable(item) || !PictureControl(item.kind))
                    continue;
                var bounds = PictureBounds(frame, item, scale, canvas);
                if (bounds.IsEmpty)
                    continue;
                drawing.PushClip(new RectangleGeometry(bounds));
                drawing.DrawImage(image, canvas);
                drawing.Pop();
                visible = true;
            }
            foreach (var item in view.items)
            {
                if (!Editable(item))
                    continue;
                var bounds = PictureBounds(frame, item, scale, canvas);
                if (bounds.IsEmpty)
                    return null;
                bounds.Inflate(4, 4);
                drawing.DrawRectangle(Brushes.Black, null, bounds);
            }
        }
        if (!visible)
            return null;
        var masked = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        masked.Render(projected);
        masked.Freeze();
        return masked;
    }

    static byte[] EncodeJpeg(BitmapSource picture, int quality, int maxBytes)
    {
        if (picture == null)
            return null;
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(picture));
        using (var stream = new MemoryStream())
        {
            encoder.Save(stream);
            return stream.Length <= maxBytes ? stream.ToArray() : null;
        }
    }

    static bool PictureControl(string kind) => kind == "Button" || kind == "CheckBox" || kind == "RadioButton" ||
        kind == "TabItem" || kind == "Slider";

    static Rect PictureBounds(Frame frame, Item item, double scale, Rect canvas)
    {
        var px = frame.PixelRect(item);
        if (px.IsEmpty)
            return Rect.Empty;
        var rect = new Rect(px.X * scale, px.Y * scale, px.Width * scale, px.Height * scale);
        return Rect.Intersect(canvas, rect);
    }

    Task Deliver(Mic source, LiveMicrophone.Packet packet, CancellationToken ct)
    {
        lock (gate)
        {
            if (closed || !ReferenceEquals(mic, source) || !source.Listening || ct.IsCancellationRequested)
                return Task.CompletedTask;
            try
            {
                RequireOpen();
                switch (packet.Kind)
                {
                    case LiveMicrophone.PacketKind.SpeechStarted:
                        if (running?.Approved == true)
                            return Task.CompletedTask;
                        // A spoken turn supersedes text. Never replay an older instruction as the
                        // direction for a new utterance or as the anchor of a later supplement.
                        direction = transcript = null;
                        string nextDirection = GuidanceOnly ? GuideAudioDirection : AudioDirection;
                        Interrupt(State.Observing, "");
                        speech = new Speech();
                        Enqueue(new Work(WorkKind.Audio, lifetime.Token, CancellationToken.None)
                        {
                            Direction = nextDirection,
                            Transcript = "",
                            Speech = speech,
                            IncludePicture = source.IncludePicture
                        });
                        break;
                    case LiveMicrophone.PacketKind.Pcm:
                        if (speech == null || speech.Ended)
                            return Task.CompletedTask;
                        if (packet.Pcm.Count != LiveMicrophone.FrameBytes ||
                            speech.Buffered + packet.Pcm.Count > speech.Buffer.Length ||
                            speech.Total + packet.Pcm.Count > MaximumSpeechBytes)
                            throw new InvalidOperationException("实时音频超出缓冲或单轮时长。");
                        Buffer.BlockCopy(packet.Pcm.Array, packet.Pcm.Offset, speech.Buffer, speech.Buffered, packet.Pcm.Count);
                        speech.Buffered += packet.Pcm.Count;
                        speech.Total += packet.Pcm.Count;
                        if (speech.Turn != 0)
                        {
                            if (binding?.Turn != speech.Turn || !HasFrame(binding))
                                throw new InvalidOperationException(NeedObservation);
                            FlushSpeech(speech, false);
                        }
                        break;
                    case LiveMicrophone.PacketKind.SpeechEnded:
                        if (speech != null && !speech.Ended)
                        {
                            speech.Ended = true;
                            CancelFollowSample();
                            if (speech.Turn != 0)
                            {
                                if (binding?.Turn != speech.Turn || !HasFrame(binding))
                                    throw new InvalidOperationException(NeedObservation);
                                FlushSpeech(speech, true);
                            }
                        }
                        break;
                }
            }
            catch (Exception)
            {
                Interrupt(State.Failed, "实时音频未能继续，麦克风已静音。");
                Mute();
            }
        }
        return Task.CompletedTask;
    }

    void FlushSpeech(Speech current, bool end)
    {
        int sent = 0;
        while (current.Buffered - sent >= PcmPacketBytes || (end && current.Buffered > sent))
        {
            var pcm = new byte[Math.Min(PcmPacketBytes, current.Buffered - sent)];
            try
            {
                Buffer.BlockCopy(current.Buffer, sent, pcm, 0, pcm.Length);
                link.AppendAudio(current.Turn, pcm, true);
                sent += pcm.Length;
            }
            finally { Array.Clear(pcm, 0, pcm.Length); }
        }
        Buffer.BlockCopy(current.Buffer, sent, current.Buffer, 0, current.Buffered - sent);
        Array.Clear(current.Buffer, current.Buffered - sent, sent);
        current.Buffered -= sent;
        if (end)
        {
            link.CommitAudio(current.Turn, true);
            speech = null;
            Present(State.Waiting, "");
        }
    }

    async Task TrackMic(Mic source)
    {
        bool failed = false;
        try
        {
            await source.Source.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { failed = true; }
        lock (gate)
        {
            if (ReferenceEquals(mic, source))
            {
                mic = null;
                if (source.Listening && !closed)
                {
                    if (speech != null || (binding?.Audio == true && running?.Approved != true))
                        Interrupt(failed ? State.Failed : State.Interrupted, "实时麦克风已停止。");
                    else if (failed)
                        notice = "实时麦克风不可用。";
                }
            }
        }
    }

    void Mute()
    {
        if (mic?.Listening != true)
            return;
        mic.Listening = false;
        mic.Source.Mute();
    }

    void Enqueue(Work work)
    {
        waiting = work;
        if (signal.CurrentCount == 0)
            signal.Release();
    }

    void Interrupt(State state, string message)
    {
        if (waiting != null)
        {
            waiting.Cancel();
            waiting.Result.TrySetCanceled();
            waiting.Dispose();
            waiting = null;
        }
        running?.Cancel();
        Retire();
        Present(state, message);
    }

    void Retire()
    {
        CancelFollowSample();
        if (speech != null)
        {
            Array.Clear(speech.Buffer, 0, speech.Buffer.Length);
            speech = null;
        }
        binding = null;
        link.Cancel();
    }

    void Present(State state, string message)
    {
        localState = state;
        notice = message;
    }

    bool HasFrame(Binding latest) => ReferenceEquals(window.Last, latest.Frame) && HasObservation(latest);

    bool HasObservation(Binding latest) => ReferenceEquals(latest.Frame.View, latest.View) && IsTarget(latest.Frame) &&
        latest.View.token == latest.Observation.Token && latest.View.created == latest.Observation.CapturedUtc &&
        Fresh(latest.View.created);

    bool IsCurrent(Binding latest, RealtimeLink.Suggestion proposal) => proposal != null &&
        latest.Turn == proposal.Turn && HasObservation(latest) && !window.Token.IsCancellationRequested &&
        clock.Elapsed < duration && link.IsCurrent(proposal, latest.Observation.Token) &&
        (proposal.Id == 0 || HasControl(latest, proposal.Id));

    static bool HasControl(Binding latest, int id)
    {
        if (latest.View.items == null || latest.View.items.Count > Desktop.MaxItems ||
            !latest.Controls.TryGetValue(id, out var identity))
            return false;
        Item matching = null;
        foreach (var item in latest.View.items)
        {
            if (item == null || item.id != id)
                continue;
            if (matching != null)
                return false;
            matching = item;
        }
        return matching != null && identity.Matches(matching);
    }

    static bool Fresh(DateTime captured)
    {
        var age = DateTime.UtcNow - captured;
        return captured.Kind == DateTimeKind.Utc && age >= TimeSpan.Zero && age < MaximumDuration;
    }

    static bool MatchesTarget(Target current, Target expected, IntPtr handle, int process, long processStart) =>
        ReferenceEquals(current, expected) && current.H == handle && current.Pid == process && current.Start == processStart;

    bool IsTarget(Frame frame) => ReferenceEquals(frame.View.target, target) &&
        MatchesTarget(window.Target, target, handle, process, processStart);

    void RequireOpen()
    {
        if (closed || clock.Elapsed >= duration || window.Token.IsCancellationRequested ||
            !MatchesTarget(window.Target, target, handle, process, processStart))
            throw new InvalidOperationException("实时单窗授权已失效。");
    }

    public void Dispose() => Close("实时单窗授权已撤销。");

    void Close(string message)
    {
        lock (gate)
        {
            if (closed)
                return;
            closed = true;
            StopPictureFollowLocked();
            Mute();
            Interrupt(State.Closed, message);
            direction = transcript = null;
            lifetime.Cancel();
            link.Dispose();
        }
    }

    async Task Finish()
    {
        try
        {
            await link.Completion.ConfigureAwait(false);
            Close(link.Read().Notice);
            await worker.ConfigureAwait(false);
            Task released, finishedFollow;
            lock (gate)
            {
                released = mic?.Released;
                finishedFollow = followWorker;
            }
            if (finishedFollow != null)
                await finishedFollow.ConfigureAwait(false);
            if (released != null)
                await released.ConfigureAwait(false);
        }
        finally
        {
            expiry.Dispose();
            scopeRevoked.Dispose();
            lifetime.Dispose();
            signal.Dispose();
        }
    }

    static async Task<T> UntilCancelled<T>(Task<T> task, CancellationToken ct)
    {
        if (!ct.CanBeCanceled || task.IsCompleted)
            return await task.ConfigureAwait(false);
        var cancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(() => cancel.TrySetResult(true)))
        {
            if (await Task.WhenAny(task, cancel.Task).ConfigureAwait(false) != task)
            {
                _ = task.ContinueWith(t => { var ignored = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                ct.ThrowIfCancellationRequested();
            }
            return await task.ConfigureAwait(false);
        }
    }
}
