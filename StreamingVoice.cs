using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal enum VoiceModelState
{
    Cold, Warming, Ready, Failed, Installing
}

internal enum VoiceMemoryPressure { Normal, Constrained, Critical }

internal static class VoiceMemory
{
    private const ulong MiB = 1024 * 1024;
    internal const int CheckIntervalMs = 10000;

    internal static VoiceMemoryPressure Pressure(ulong availablePhysical, ulong availableCommit, uint load)
    {
        if (availablePhysical < 512 * MiB || availableCommit < 512 * MiB)
            return VoiceMemoryPressure.Critical;
        if (availablePhysical < 2048 * MiB || availableCommit < 1024 * MiB || load >= 90)
            return VoiceMemoryPressure.Constrained;
        return VoiceMemoryPressure.Normal;
    }

    internal static int IdleSeconds(bool foreground, bool conversation, bool frequent, VoiceMemoryPressure pressure)
    {
        if (conversation)
            return Timeout.Infinite;
        if (!foreground || pressure == VoiceMemoryPressure.Critical)
            return 0;
        if (pressure == VoiceMemoryPressure.Constrained)
            return 12;
        return frequent ? 180 : 45;
    }

    internal static bool Frequent(long previous, long latest, long idleStarted) => previous != 0 &&
        latest - previous <= 120L * Stopwatch.Frequency && idleStarted - latest <= 120L * Stopwatch.Frequency;

    internal static VoiceMemoryPressure Read()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status)
            ? Pressure(status.AvailablePhysical, status.AvailableCommit, status.Load)
            : VoiceMemoryPressure.Constrained;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length, Load;
        internal ulong TotalPhysical, AvailablePhysical, CommitLimit, AvailableCommit;
        internal ulong TotalVirtual, AvailableVirtual, Reserved;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}

// Shared by local task panels. One live dictation uses the recognizer at a time.
// Collect PCM independently of model loading, so cold starts do not trim the first words.
internal sealed class StreamingVoice : PilotVoice.IRecognitionSession, PilotVoice.IContinuousRecognitionSession
{
    internal PilotVoice.InputMeter Meter
    {
        get; set;
    }
    PilotVoice.InputMeter PilotVoice.IContinuousRecognitionSession.Meter
    {
        set => Meter = value;
    }
    internal const string Language = "中英混合 · 本机增强";
    internal const int DefaultRetentionSeconds = 60;
    // Opt-in handshake keeps the existing worker protocol usable for final-only dictation.
    internal const string HypothesesProtocol = "RCEASYCONTROL_STREAMING_HYPOTHESES_PROTOCOL";
    internal const int HypothesesSignature = 0x52435632;
    internal const int BeginContinuousWithHypotheses = -4;
    private const string EngineError = "增强语音未能正常运行。请检查语音包，或在设置中改用 Windows 听写。";
    internal sealed class DecoderFailure : InvalidOperationException
    {
        internal DecoderFailure(Exception cause) : base(EngineError, cause) { }
    }
    private readonly object gate = new object();
    private readonly Func<PilotVoice.HoldAudioInput> open;
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private PilotVoice.HoldAudioInput input;
    private Task run;
    private bool started, finished, disposed;

    internal StreamingVoice(Func<PilotVoice.HoldAudioInput> openInput)
    {
        open = openInput;
    }
    internal static bool ValidRetention(int seconds) => seconds == 0 || seconds == 15 || seconds == 60 || seconds == 300;
    internal static VoiceModelState ModelState => Pool.State;
    internal static bool Ready => ModelState == VoiceModelState.Ready;
    internal static event Action ModelStateChanged;
    internal static Task WarmAsync() => Pool.WarmAsync();
    internal static void SetAutomaticWarmth(bool foreground, bool conversation) => Pool.SetAutomaticWarmth(foreground, conversation);
    // Kept for diagnostic and regression callers. Saved preferences no longer select this policy.
    internal static void SetRetention(int seconds) => Pool.SetRetention(seconds);
    internal static Task<IDisposable> HoldForInstallAsync(CancellationToken token) => Pool.HoldForInstallAsync(token);
    internal static void Release() => _ = Pool.ReleaseAsync();
    internal static Task ReleaseAsync() => Pool.ReleaseAsync();
    internal static void Shutdown() => Pool.Shutdown();

    public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart,
        Action<string, Exception> completed) => StartCore(hold, partial, null, canStart, completed);

    public bool StartContinuous(Action<string> segment, Func<bool> canStart, Action<Exception> completed) =>
        StartCore(true, null, segment, canStart, (_, error) => completed(error));

    private bool StartCore(bool hold, Action<string> partial, Action<string> segment, Func<bool> canStart,
        Action<string, Exception> completed)
    {
        if (!canStart())
            return false;
        lock (gate)
        {
            if (started || disposed)
                throw new InvalidOperationException(EngineError);
            if (stop.IsCancellationRequested || !canStart())
                return false;
            int generation = Pool.Reserve(this);
            try
            {
                input = open();
                input.Meter = Meter;
                input.TapPcm = segment != null;
                if (!canStart() || !Pool.IsCurrent(generation))
                    return false;
                input.Start();
                started = true;
                run = RunAsync(hold, partial, segment, completed, generation);
                return true;
            }
            catch (Exception e)
            {
                throw PilotVoice.AudioError(e);
            }
            finally
            {
                if (!started)
                {
                    try
                    {
                        input?.Dispose();
                    }
                    finally { input = null; Pool.Unreserve(this); }
                }
            }
        }
    }

    // Feed at least one second of quiet context after the last audible sample.
    // Only reduce the artificial tail when there is already a pause before release.
    internal sealed class ReleaseTail
    {
        private int quiet;
        internal int Keep(byte[] block, int count, int synthesized)
        {
            if (synthesized < 0 || synthesized > count || ((count | synthesized) & 1) != 0)
                throw new InvalidDataException();
            const int minimum = PilotVoice.HoldAudioInput.TrailingSilenceBytes;
            int source = count - synthesized;
            int k = source;
            while (k >= 2)
            {
                int sample = (short)(block[k - 2] | block[k - 1] << 8);
                if (sample < -32 || sample > 32)
                    break;
                k -= 2;
            }
            quiet = Math.Min(minimum, source - k + (k == 0 ? quiet : 0));
            int padding = Math.Min(synthesized, minimum - quiet);
            quiet += padding;
            return source + padding;
        }
    }

    // Bound the backlog to 128 s of PCM. A healthy continuous session can run longer.
    private async Task RunAsync(bool hold, Action<string> partial, Action<string> segment,
        Action<string, Exception> completed, int generation)
    {
        Exception failure = null;
        string final = "";
        var token = stop.Token;
        var preview = segment != null && Meter?.Hypothesis != null
            ? new PilotVoice.HypothesisPreview(Meter) : null;
        using (var queue = new BlockingCollection<byte[]>(800))
        {
            var producer = Task.Factory.StartNew(() =>
            {
                try
                {
                    var tail = new ReleaseTail();
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var block = new byte[StreamingWorker.FrameBytes];
                        int count = input.Read(block, 0, block.Length);
                        if (count == 0)
                            break;
                        count = tail.Keep(block, count, input.PaddingInLastRead);
                        if (count == 0)
                            break;
                        if (count != block.Length)
                            Array.Resize(ref block, count);
                        if (!queue.TryAdd(block))
                            throw new InvalidDataException();
                    }
                }
                finally { queue.CompleteAdding(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                await Task.Run(() => Pool.Use(generation, (worker, readToken) =>
                {
                    worker.Begin(segment != null, preview != null);
                    string last = "";
                    foreach (var block in queue.GetConsumingEnumerable(readToken))
                    {
                        token.ThrowIfCancellationRequested();
                        bool endpoint;
                        string next = worker.Push(block, out endpoint);
                        token.ThrowIfCancellationRequested();
                        if (!Pool.IsCurrent(generation))
                            throw new OperationCanceledException();
                        if (segment != null)
                        {
                            if (endpoint)
                            {
                                preview?.Reset();
                                if (next.Length != 0)
                                    segment(next);
                            }
                            else
                                preview?.Publish(next);
                            continue;
                        }
                        if (next != last)
                        {
                            last = next;
                            partial?.Invoke(next);
                        }
                        if (!hold && endpoint)
                            break;
                    }
                    token.ThrowIfCancellationRequested();
                    bool ignored;
                    final = worker.Push(Array.Empty<byte>(), out ignored);
                    token.ThrowIfCancellationRequested();
                    if (!Pool.IsCurrent(generation))
                        throw new OperationCanceledException();
                    if (segment != null)
                    {
                        preview?.Reset();
                        if (final.Length != 0)
                            segment(final);
                    }
                }, token, segment != null)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { failure = new DecoderFailure(error); }
            finally
            {
                lock (gate)
                {
                    finished = true;
                    try
                    {
                        AbortInput();
                    }
                    catch (Exception error) { failure = PilotVoice.AudioError(error); }
                }
                try
                {
                    await producer.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    TraceBook.Mark(TraceEvent.VoiceInputFailure, failure: error);
                    failure = PilotVoice.AudioError(error);
                }
                preview?.Reset();
                lock (gate)
                {
                    try
                    {
                        input?.Dispose();
                    }
                    catch (Exception error) { failure = PilotVoice.AudioError(error); }
                    input = null;
                    stop.Dispose();
                    Pool.Unreserve(this);
                }
            }
        }
        bool cancelled = token.IsCancellationRequested || !Pool.IsCurrent(generation);
        completed(cancelled ? "" : final, cancelled ? null : failure);
    }

    private void AbortInput()
    {
        if (input == null)
            return;
        input.TapPcm = false;
        input.Abort();
    }

    public void Finish()
    {
        lock (gate)
        {
            if (finished || input == null)
                return;
            finished = true;
            input.Finish();
        }
    }
    public void Cancel() => Cancel(null);

    private void Cancel(Task reservationReleased)
    {
        lock (gate)
        {
            if (reservationReleased?.IsCompleted == true)
                return;
            if (started && input == null)
                return;
            if (disposed && !started)
                return;
            try
            {
                stop.Cancel();
            }
            finally { AbortInput(); }
        }
    }

    public Task StopContinuousAsync()
    {
        Cancel();
        lock (gate)
            return run ?? Task.CompletedTask;
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            if (!started)
                stop.Dispose();
            else if (input != null)
            {
                try
                {
                    stop.Cancel();
                }
                finally { AbortInput(); }
            }
        }
    }

    private static class Pool
    {
        private static readonly object sync = new object();
        private static readonly SemaphoreSlim serial = new SemaphoreSlim(1, 1);
        private static Worker shared;
        private static StreamingVoice listener;
        private static TaskCompletionSource<bool> listenerReleased;
        private static Task warm;
        private static int generation, workerGeneration, warmGeneration;
        private static int fixedRetentionSeconds = DefaultRetentionSeconds;
        private static bool automatic, foreground, conversation;
        private static bool installing, shuttingDown;
        private static long idleSince, previousCapture, latestCapture, lastPreloadFailure;
        private static VoiceModelState state;
        private static readonly Timer idle = new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);

        static Pool() => AppDomain.CurrentDomain.ProcessExit += (s, e) => Shutdown();

        internal static VoiceModelState State
        {
            get
            {
                lock (sync)
                    return state == VoiceModelState.Ready && shared?.Alive != true ? VoiceModelState.Cold : state;
            }
        }

        internal static int Reserve(StreamingVoice owner)
        {
            lock (sync)
            {
                if (installing || shuttingDown)
                    throw new InvalidOperationException("增强语音正在更新或退出，请稍后再试。");
                if (listener != null)
                    throw new InvalidOperationException("另一个会话正在听写或释放麦克风。");
                listener = owner;
                listenerReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                idle.Change(Timeout.Infinite, Timeout.Infinite);
                return generation;
            }
        }

        internal static void Unreserve(StreamingVoice owner)
        {
            lock (sync)
                if (listener == owner)
                {
                    listener = null;
                    listenerReleased.SetResult(true);
                    listenerReleased = null;
                    if (idleSince != 0)
                        ScheduleExpiry();
                }
        }

        internal static bool IsCurrent(int expected)
        {
            lock (sync)
                return Available(expected);
        }

        private static bool Available(int expected) => expected == generation && !installing && !shuttingDown;

        private static void SetState(VoiceModelState next)
        {
            if (state == next)
                return;
            state = next;
            var notify = ModelStateChanged;
            if (notify != null)
                ThreadPool.QueueUserWorkItem(_ => notify());
        }

        internal static Task WarmAsync()
        {
            lock (sync)
            {
                if (installing || shuttingDown || !CanPreload() || (state == VoiceModelState.Ready && shared?.Alive == true))
                    return Task.CompletedTask;
                if (warmGeneration == generation && warm?.IsCompleted == false)
                    return warm;
                if (listener != null)
                    return Task.CompletedTask;
                int expected = warmGeneration = generation;
                return warm = Task.Run(() => Use(expected, null, CancellationToken.None));
            }
        }

        private static bool CanPreload() => automatic
            ? foreground && state != VoiceModelState.Failed &&
                (lastPreloadFailure == 0 || Stopwatch.GetTimestamp() - lastPreloadFailure >= 30L * Stopwatch.Frequency)
            : fixedRetentionSeconds != 0;

        internal static void SetAutomaticWarmth(bool onScreen, bool activeConversation)
        {
            lock (sync)
            {
                if (shuttingDown || automatic && foreground == onScreen && conversation == activeConversation)
                    return;
                automatic = true;
                foreground = onScreen;
                conversation = activeConversation;
                UpdateExpiry();
            }
        }

        internal static void SetRetention(int seconds)
        {
            if (!ValidRetention(seconds))
                throw new ArgumentOutOfRangeException(nameof(seconds));
            lock (sync)
            {
                if (shuttingDown || !automatic && fixedRetentionSeconds == seconds)
                    return;
                automatic = false;
                fixedRetentionSeconds = seconds;
                UpdateExpiry();
            }
        }

        private static void UpdateExpiry()
        {
            if (listener != null)
                return;
            if (idleSince != 0)
                ScheduleExpiry();
            else if (!CanPreload() && (!automatic || !conversation) &&
                warmGeneration == generation && warm?.IsCompleted == false)
            {
                Invalidate(VoiceModelState.Cold);
                _ = DrainAsync();
            }
        }

        internal static async Task<IDisposable> HoldForInstallAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (sync)
            {
                if (installing || shuttingDown || listener != null)
                    throw new InvalidOperationException("请结束听写，再导入语音包。");
                installing = true;
                lastPreloadFailure = 0;
                Invalidate(VoiceModelState.Installing);
            }
            var lease = new InstallLease();
            try
            {
                await DrainAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return lease;
            }
            catch
            {
                _ = DrainAsync();
                lease.Dispose();
                throw;
            }
        }

        private sealed class InstallLease : IDisposable
        {
            private bool disposed;
            public void Dispose()
            {
                lock (sync)
                {
                    if (disposed)
                        return;
                    disposed = true;
                    installing = false;
                    SetState(VoiceModelState.Cold);
                }
            }
        }

        internal static Task ReleaseAsync()
        {
            StreamingVoice stop;
            Task drain, released;
            lock (sync)
            {
                Invalidate(installing ? VoiceModelState.Installing : VoiceModelState.Cold);
                stop = listener;
                released = listenerReleased?.Task;
                drain = DrainAsync();
            }
            return stop == null ? drain : Task.WhenAll(drain, Task.Run(() => stop.Cancel(released)), released);
        }

        internal static void Shutdown()
        {
            lock (sync)
            {
                shuttingDown = true;
                Invalidate(VoiceModelState.Cold);
            }
        }

        // The serial holder owns pipe I/O and process disposal. Invalidation only interrupts
        // the subprocess and changes its generation, so a late completion cannot rearm it.
        private static void Invalidate(VoiceModelState next)
        {
            generation++;
            StopExpiry();
            shared?.Interrupt();
            SetState(next);
        }

        private static Task DrainAsync(CancellationToken token = default)
        {
            // Join the pipe queue before a new generation can start using it.
            Task entered = serial.WaitAsync(token);
            return Task.Run(async () =>
            {
                await entered.ConfigureAwait(false);
                try
                {
                    RemoveStaleWorker();
                }
                finally { serial.Release(); }
            });
        }

        private static void RemoveStaleWorker()
        {
            Worker old;
            lock (sync)
            {
                if (shared == null || (Available(workerGeneration) && shared.Alive))
                    return;
                old = shared;
                shared = null;
                if (Available(workerGeneration) && state == VoiceModelState.Ready)
                {
                    StopExpiry();
                    SetState(VoiceModelState.Cold);
                }
            }
            old.Dispose();
        }

        private static void StopExpiry()
        {
            idleSince = 0;
            idle.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private static int RetentionSeconds()
        {
            if (!automatic)
                return fixedRetentionSeconds;
            if (conversation)
                return Timeout.Infinite;
            if (!foreground)
                return 0;
            return VoiceMemory.IdleSeconds(foreground, conversation,
                VoiceMemory.Frequent(previousCapture, latestCapture, idleSince), VoiceMemory.Read());
        }

        private static int RemainingMs()
        {
            int seconds = RetentionSeconds();
            if (seconds == Timeout.Infinite)
                return Timeout.Infinite;
            double elapsed = (Stopwatch.GetTimestamp() - idleSince) * 1000.0 / Stopwatch.Frequency;
            return (int)Math.Max(0, Math.Ceiling(seconds * 1000 - elapsed));
        }

        private static void ScheduleExpiry(int retryDelay = 0)
        {
            if (listener != null)
                return;
            int remaining = RemainingMs();
            if (automatic && remaining > VoiceMemory.CheckIntervalMs)
                remaining = VoiceMemory.CheckIntervalMs;
            idle.Change(remaining == Timeout.Infinite ? remaining : Math.Max(remaining, retryDelay), Timeout.Infinite);
        }

        private static void WorkerExited(Worker worker)
        {
            lock (sync)
            {
                if (shared != worker || idleSince == 0)
                    return;
                StopExpiry();
                SetState(VoiceModelState.Cold);
                _ = DrainAsync();
            }
        }

        private static void Expire()
        {
            if (!serial.Wait(0))
            {
                lock (sync)
                    if (idleSince != 0 && listener == null)
                        ScheduleExpiry(100);
                return;
            }
            try
            {
                Worker old;
                lock (sync)
                {
                    if (idleSince == 0 || listener != null)
                        return;
                    if (RemainingMs() != 0)
                    {
                        ScheduleExpiry();
                        return;
                    }
                    StopExpiry();
                    old = shared;
                    shared = null;
                    SetState(VoiceModelState.Cold);
                }
                old?.Dispose();
                if (old != null)
                    TraceBook.Mark(TraceEvent.VoiceCold);
            }
            finally { serial.Release(); }
        }

        internal static void Use(int expected, Action<Worker, CancellationToken> callback, CancellationToken token,
            bool interruptOnCancel = false)
        {
            serial.Wait(token);
            Worker worker = null;
            bool usingWorker = false, reusable = false, failed = false;
            try
            {
                RemoveStaleWorker();
                lock (sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Available(expected))
                        throw new OperationCanceledException();
                    if (callback == null && (listener != null || !CanPreload() || shared?.Ready == true ||
                        automatic && VoiceMemory.Read() == VoiceMemoryPressure.Critical))
                        return;
                    StopExpiry();
                    usingWorker = true;
                    if (shared == null)
                    {
                        if (callback == null)
                            TraceBook.Mark(TraceEvent.VoiceWarmup);
                        SetState(VoiceModelState.Warming);
                        shared = new Worker(WorkerExited);
                        workerGeneration = expected;
                    }
                    worker = shared;
                }
                using (interruptOnCancel ? token.Register(worker.Interrupt) : default)
                {
                    if (!worker.Ready)
                        using (interruptOnCancel ? default : token.Register(worker.Interrupt))
                            worker.Connect();
                    lock (sync)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Available(expected))
                            throw new OperationCanceledException();
                        if (!worker.Alive)
                            throw new EndOfStreamException();
                        if (callback != null)
                        {
                            previousCapture = latestCapture;
                            latestCapture = Stopwatch.GetTimestamp();
                            lastPreloadFailure = 0;
                        }
                        SetState(VoiceModelState.Ready);
                    }
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (callback != null)
                        {
                            using var readStop = CancellationTokenSource.CreateLinkedTokenSource(token, worker.ExitToken);
                            callback(worker, readStop.Token);
                        }
                    }
                    catch (OperationCanceledException) when (!interruptOnCancel && token.IsCancellationRequested)
                    {
                        // 在帧之间取消时，清掉旧语句并复用已加载的模型。
                        worker.Discard();
                    }
                    if (interruptOnCancel)
                        token.ThrowIfCancellationRequested();
                }
                reusable = true;
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested || !IsCurrent(expected))
                    throw new OperationCanceledException();
                TraceBook.Mark(TraceEvent.VoiceFailure, callback == null ? 1 : 2, error);
                // Background preloading has no recognition result to report.
                if (callback == null)
                {
                    lock (sync)
                        if (Available(expected))
                            lastPreloadFailure = Stopwatch.GetTimestamp();
                    return;
                }
                failed = worker?.Ready != true;
                if (error is OperationCanceledException && worker?.ExitToken.IsCancellationRequested == true)
                    throw new EndOfStreamException();
                throw;
            }
            finally
            {
                try
                {
                    lock (sync)
                    {
                        if (Available(expected) && usingWorker)
                        {
                            idleSince = Stopwatch.GetTimestamp();
                            if (reusable && worker.Alive && (RetentionSeconds() != 0 || (callback == null && listener != null)))
                            {
                                ScheduleExpiry();
                                worker = null;
                            }
                            else
                            {
                                StopExpiry();
                                SetState(failed ? VoiceModelState.Failed : VoiceModelState.Cold);
                            }
                        }
                        if (worker != null)
                            shared = null;
                    }
                    worker?.Dispose();
                }
                finally { serial.Release(); }
            }
        }
    }

    private sealed class Worker : IDisposable
    {
        private readonly Process child;
        private readonly BinaryReader reader;
        private readonly BinaryWriter writer;
        private readonly Timer deadline;
        private readonly object processGate = new object();
        private readonly CancellationTokenSource exited = new CancellationTokenSource();
        private bool closed;
        private long deadlineAt;
        private int deadlineStage;
        private bool supportsHypotheses;
        internal bool Ready
        {
            get; private set;
        }
        internal bool Alive
        {
            get
            {
                lock (processGate)
                    return !closed && !child.HasExited;
            }
        }
        internal CancellationToken ExitToken => exited.Token;

        internal Worker(Action<Worker> onExit)
        {
            string exe;
            using (var own = Process.GetCurrentProcess())
                exe = own.MainModule.FileName;
            var options = new ProcessStartInfo(exe, "--streaming-worker")
            {
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            options.EnvironmentVariables[HypothesesProtocol] = "1";
            child = Process.Start(options);
            try
            {
                child.BeginErrorReadLine();
                writer = new BinaryWriter(child.StandardInput.BaseStream);
                reader = new BinaryReader(child.StandardOutput.BaseStream);
                deadline = new Timer(_ =>
                {
                    lock (processGate)
                    {
                        if (deadlineAt == 0)
                            return;
                        long remaining = deadlineAt - Stopwatch.GetTimestamp();
                        if (remaining <= 0)
                        {
                            TraceBook.Mark(TraceEvent.VoiceWorkerTimeout, deadlineStage);
                            Interrupt();
                        }
                        else
                            deadline.Change((int)Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency), Timeout.Infinite);
                    }
                }, null, Timeout.Infinite, Timeout.Infinite);
                // HasExited can raise Exited synchronously. Dispatch before acquiring pool locks.
                child.Exited += (_, __) => ThreadPool.QueueUserWorkItem(state =>
                {
                    lock (processGate)
                    {
                        if (closed)
                            return;
                        exited.Cancel();
                    }
                    onExit(this);
                });
                child.EnableRaisingEvents = true;
            }
            catch
            {
                Interrupt();
                deadline?.Dispose();
                CloseProcess();
                throw;
            }
        }
        internal void Connect()
        {
            SetDeadline(25000, 1);
            try
            {
                writer.Write(StreamingWorker.Signature);
                writer.Flush();
                int signature = reader.ReadInt32();
                supportsHypotheses = signature == HypothesesSignature;
                if (signature != StreamingWorker.Signature && !supportsHypotheses)
                    throw new InvalidDataException();
                Ready = true;
            }
            finally { SetDeadline(Timeout.Infinite); }
        }
        internal void Discard()
        {
            writer.Write(StreamingWorker.Discard);
            writer.Flush();
        }
        internal void Begin(bool continuous, bool hypotheses)
        {
            int command = continuous ? StreamingWorker.BeginContinuous : StreamingWorker.Begin;
            if (continuous && hypotheses && supportsHypotheses)
                command = BeginContinuousWithHypotheses;
            writer.Write(command);
            writer.Flush();
        }
        internal string Push(byte[] bytes, out bool endpoint)
        {
            SetDeadline(8000, 2);
            try
            {
                writer.Write(bytes.Length);
                writer.Write(bytes);
                writer.Flush();
                endpoint = reader.ReadBoolean();
                string text = reader.ReadString();
                if (text.Length > 8000)
                    throw new InvalidDataException();
                return text;
            }
            finally { SetDeadline(Timeout.Infinite); }
        }
        private void SetDeadline(int milliseconds, int stage = 0)
        {
            lock (processGate)
            {
                deadlineStage = stage;
                deadlineAt = milliseconds == Timeout.Infinite
                    ? 0 : Stopwatch.GetTimestamp() + Stopwatch.Frequency * milliseconds / 1000;
                deadline.Change(milliseconds, Timeout.Infinite);
            }
        }
        internal void Interrupt()
        {
            lock (processGate)
            {
                try
                {
                    if (!closed && !child.HasExited)
                        child.Kill();
                }
                catch (Exception) { }
            }
        }
        public void Dispose()
        {
            SetDeadline(Timeout.Infinite);
            deadline.Dispose();
            try
            {
                writer.Dispose();
            }
            catch (Exception) { }
            try
            {
                reader.Dispose();
            }
            catch (Exception) { }
            try
            {
                if (!child.WaitForExit(750))
                {
                    Interrupt();
                    child.WaitForExit(1500);
                }
            }
            catch (Exception) { }
            CloseProcess();
        }

        private void CloseProcess()
        {
            lock (processGate)
            {
                closed = true;
                exited.Dispose();
                child.Dispose();
            }
        }
    }
}
