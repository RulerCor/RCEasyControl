using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

internal enum VoiceModelState
{
    Cold, Warming, Ready, Failed, Installing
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
    private const string EngineError = "增强语音未能正常运行。请检查语音包，或在设置中改用 Windows 听写。";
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

    // At most 128 s of PCM, including the release tail. Each block is at most 5120 bytes.
    private async Task RunAsync(bool hold, Action<string> partial, Action<string> segment,
        Action<string, Exception> completed, int generation)
    {
        Exception failure = null;
        string final = "";
        var token = stop.Token;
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
                await Task.Run(() => Pool.Use(generation, worker =>
                {
                    worker.Begin(segment != null);
                    string last = "";
                    foreach (var block in queue.GetConsumingEnumerable(token))
                    {
                        token.ThrowIfCancellationRequested();
                        bool endpoint;
                        string next = worker.Push(block, out endpoint);
                        token.ThrowIfCancellationRequested();
                        if (!Pool.IsCurrent(generation))
                            throw new OperationCanceledException();
                        if (segment != null)
                        {
                            if (endpoint && next.Length != 0)
                                segment(next);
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
                    if (segment != null && final.Length != 0)
                        segment(final);
                }, token, segment != null)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { failure = new InvalidOperationException(EngineError); }
            finally
            {
                lock (gate)
                {
                    finished = true;
                    try
                    {
                        input?.Abort();
                    }
                    catch (Exception error) { failure = PilotVoice.AudioError(error); }
                }
                try
                {
                    await producer.ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { failure = PilotVoice.AudioError(error); }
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
    public void Cancel()
    {
        lock (gate)
        {
            if (started && input == null)
                return;
            if (disposed && !started)
                return;
            try
            {
                input?.Abort();
            }
            finally { stop.Cancel(); }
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
                    input.Abort();
                }
                finally { stop.Cancel(); }
            }
        }
    }

    private static class Pool
    {
        private static readonly object sync = new object();
        private static readonly SemaphoreSlim serial = new SemaphoreSlim(1, 1);
        private static Worker shared;
        private static StreamingVoice listener;
        private static Task warm;
        private static int generation, workerGeneration, warmGeneration;
        private static int retentionSeconds = DefaultRetentionSeconds;
        private static bool installing, shuttingDown;
        private static long idleSince;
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
                return generation;
            }
        }

        internal static void Unreserve(StreamingVoice owner)
        {
            lock (sync)
                if (listener == owner)
                    listener = null;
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
                if (installing || shuttingDown || retentionSeconds == 0 || (state == VoiceModelState.Ready && shared?.Alive == true))
                    return Task.CompletedTask;
                if (warmGeneration == generation && warm?.IsCompleted == false)
                    return warm;
                if (listener != null)
                    return Task.CompletedTask;
                int expected = warmGeneration = generation;
                SetState(VoiceModelState.Warming);
                return warm = Task.Run(() => Use(expected, null, CancellationToken.None));
            }
        }

        internal static void SetRetention(int seconds)
        {
            if (!ValidRetention(seconds))
                throw new ArgumentOutOfRangeException(nameof(seconds));
            lock (sync)
            {
                if (retentionSeconds == seconds)
                    return;
                retentionSeconds = seconds;
                if (seconds == 0 && listener == null && state == VoiceModelState.Warming)
                {
                    Invalidate(VoiceModelState.Cold);
                    _ = DrainAsync();
                }
                else if (idleSince != 0)
                    ScheduleExpiry();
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
            lock (sync)
            {
                Invalidate(installing ? VoiceModelState.Installing : VoiceModelState.Cold);
                stop = listener;
            }
            var drain = DrainAsync();
            return stop == null ? drain : Task.WhenAll(drain, Task.Run(() => stop.Cancel()));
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

        private static Task DrainAsync(CancellationToken token = default) => Task.Run(async () =>
        {
            await serial.WaitAsync(token).ConfigureAwait(false);
            try
            {
                RemoveStaleWorker();
            }
            finally { serial.Release(); }
        });

        private static void RemoveStaleWorker()
        {
            Worker old;
            lock (sync)
            {
                if (shared == null || (Available(workerGeneration) && shared.Alive))
                    return;
                old = shared;
                shared = null;
            }
            old.Dispose();
        }

        private static void StopExpiry()
        {
            idleSince = 0;
            idle.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private static int RemainingMs()
        {
            double elapsed = (Stopwatch.GetTimestamp() - idleSince) * 1000.0 / Stopwatch.Frequency;
            return Math.Max(0, (int)Math.Ceiling(retentionSeconds * 1000 - elapsed));
        }

        private static void ScheduleExpiry() => idle.Change(RemainingMs(), Timeout.Infinite);

        private static void Expire()
        {
            if (!serial.Wait(0))
            {
                lock (sync)
                    if (idleSince != 0)
                        idle.Change(Math.Max(100, RemainingMs()), Timeout.Infinite);
                return;
            }
            try
            {
                Worker old;
                lock (sync)
                {
                    if (idleSince == 0)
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
            }
            finally { serial.Release(); }
        }

        internal static void Use(int expected, Action<Worker> callback, CancellationToken token, bool interruptOnCancel = false)
        {
            serial.Wait(token);
            Worker worker = null;
            bool reusable = false, failed = false;
            try
            {
                RemoveStaleWorker();
                lock (sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Available(expected))
                        throw new OperationCanceledException();
                    StopExpiry();
                    if (shared == null)
                    {
                        SetState(VoiceModelState.Warming);
                        shared = new Worker();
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
                        if (!Available(expected))
                            throw new OperationCanceledException();
                        SetState(VoiceModelState.Ready);
                    }
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        callback?.Invoke(worker);
                    }
                    catch (OperationCanceledException) when (!interruptOnCancel && token.IsCancellationRequested)
                    {
                        // 在帧之间取消时，清掉旧语句并复用已加载的模型。
                        worker.Discard();
                    }
                    if (interruptOnCancel)
                        token.ThrowIfCancellationRequested();
                }
                reusable = worker.Alive;
            }
            catch (Exception)
            {
                if (token.IsCancellationRequested || !IsCurrent(expected))
                    throw new OperationCanceledException();
                failed = true;
                throw;
            }
            finally
            {
                try
                {
                    lock (sync)
                    {
                        if (Available(expected) && (worker != null || failed))
                        {
                            if (reusable && retentionSeconds != 0)
                            {
                                idleSince = Stopwatch.GetTimestamp();
                                ScheduleExpiry();
                                worker = null;
                            }
                            else
                                SetState(failed ? VoiceModelState.Failed : VoiceModelState.Cold);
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
        private long deadlineAt;
        internal bool Ready
        {
            get; private set;
        }
        internal bool Alive
        {
            get
            {
                lock (processGate)
                    return !child.HasExited;
            }
        }

        internal Worker()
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
                            Interrupt();
                        else
                            deadline.Change((int)Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency), Timeout.Infinite);
                    }
                }, null, Timeout.Infinite, Timeout.Infinite);
            }
            catch { Interrupt(); child.Dispose(); throw; }
        }
        internal void Connect()
        {
            SetDeadline(25000);
            try
            {
                writer.Write(StreamingWorker.Signature);
                writer.Flush();
                if (reader.ReadInt32() != StreamingWorker.Signature)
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
        internal void Begin(bool continuous)
        {
            writer.Write(continuous ? StreamingWorker.BeginContinuous : StreamingWorker.Begin);
            writer.Flush();
        }
        internal string Push(byte[] bytes, out bool endpoint)
        {
            SetDeadline(8000);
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
        private void SetDeadline(int milliseconds)
        {
            lock (processGate)
            {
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
                    if (!child.HasExited)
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
            lock (processGate)
                child.Dispose();
        }
    }
}
