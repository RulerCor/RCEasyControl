using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// Shared by local task panels. One live dictation uses the recognizer at a time.
// Collect PCM independently of model loading, so cold starts do not trim the first words.
internal sealed class StreamingVoice : PilotVoice.IRecognitionSession
{
    internal PilotVoice.InputMeter Meter
    {
        get; set;
    }
    internal const string Language = "中英混合 · 本机增强";
    private const string EngineError = "增强语音未能正常运行。请检查语音包，或在设置中改用 Windows 听写。";
    private readonly object gate = new object();
    private readonly Func<PilotVoice.HoldAudioInput> open;
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private PilotVoice.HoldAudioInput input;
    private bool started, finished;

    internal StreamingVoice(Func<PilotVoice.HoldAudioInput> openInput)
    {
        open = openInput;
    }
    private static readonly object warmGate = new object();
    private static Task warm;
    internal static bool Ready => Pool.Ready;
    internal static Task WarmAsync()
    {
        lock (warmGate)
        {
            if (warm == null || warm.IsCompleted)
                warm = Task.Run(() => Pool.Use(worker => { }, CancellationToken.None));
            return warm;
        }
    }
    internal static Task ReleaseForInstallAsync(CancellationToken token) =>
        Task.Run(() => Pool.Drain(token), token);
    internal static void Release() => Pool.Release();

    public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart, Action<string, Exception> completed)
    {
        if (!canStart())
            return false;
        lock (gate)
        {
            if (started)
                throw new InvalidOperationException(EngineError);
            try
            {
                input = open();
                input.Meter = Meter;
                if (!canStart())
                {
                    input.Dispose();
                    input = null;
                    return false;
                }
                input.Start();
                started = true;
            }
            catch (Exception e)
            {
                input?.Dispose();
                input = null;
                throw PilotVoice.AudioError(e);
            }
        }
        _ = RunAsync(hold, partial, completed);
        return true;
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
    private async Task RunAsync(bool hold, Action<string> partial, Action<string, Exception> completed)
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
                await Task.Run(() => Pool.Use(worker =>
                {
                    worker.Begin();
                    string last = "";
                    foreach (var block in queue.GetConsumingEnumerable(token))
                    {
                        token.ThrowIfCancellationRequested();
                        bool endpoint;
                        string next = worker.Push(block, out endpoint);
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
                }, token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { failure = new InvalidOperationException(EngineError); }
            finally
            {
                lock (gate)
                {
                    finished = true;
                    input?.Abort();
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
                }
            }
        }
        completed(token.IsCancellationRequested ? "" : final, failure);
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
            input?.Abort();
        }
        stop.Cancel();
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (input != null)
            {
                input.Abort();
                stop.Cancel();
            }
        }
    }

    private static class Pool
    {
        private static readonly object sync = new object();
        private static Worker shared;
        private static readonly Timer idle = new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);
        private static long expires;
        private const int RetentionMs = 60000;
        internal static volatile bool Ready;
        internal static void Drain(CancellationToken token)
        {
            while (!Monitor.TryEnter(sync, 125))
                token.ThrowIfCancellationRequested();
            try
            {
                token.ThrowIfCancellationRequested();
                Clear();
            }
            finally { Monitor.Exit(sync); }
        }

        private static void Expire()
        {
            lock (sync)
            {
                if (shared != null && Stopwatch.GetTimestamp() >= expires)
                    Clear();
            }
        }
        private static void Clear()
        {
            idle.Change(Timeout.Infinite, Timeout.Infinite);
            Ready = false;
            shared?.Dispose();
            shared = null;
        }
        internal static void Release()
        {
            if (!Monitor.TryEnter(sync))
                return;
            try
            {
                Clear();
            }
            finally { Monitor.Exit(sync); }
        }
        internal static void Use(Action<Worker> callback, CancellationToken token)
        {
            lock (sync)
            {
                token.ThrowIfCancellationRequested();
                idle.Change(Timeout.Infinite, Timeout.Infinite);
                try
                {
                    if (shared == null || !shared.Alive)
                    {
                        Clear();
                        shared = new Worker();
                    }
                    if (!shared.Ready)
                        shared.Connect();
                    Ready = true;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        callback(shared);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // The audio source is already stopped. Clear this stream while
                        // keeping the verified model resident for an immediate retry.
                        shared.Discard();
                    }
                    expires = Stopwatch.GetTimestamp() + Stopwatch.Frequency * RetentionMs / 1000;
                    idle.Change(RetentionMs, Timeout.Infinite);
                }
                catch
                {
                    Clear();
                    token.ThrowIfCancellationRequested();
                    throw;
                }
            }
        }
    }

    private sealed class Worker : IDisposable
    {
        private readonly Process child;
        private readonly BinaryReader reader;
        private readonly BinaryWriter writer;
        private readonly Timer deadline;
        internal bool Ready
        {
            get; private set;
        }
        internal bool Alive => !child.HasExited;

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
                deadline = new Timer(_ => Interrupt(), null, Timeout.Infinite, Timeout.Infinite);
            }
            catch { Interrupt(); child.Dispose(); throw; }
        }
        internal void Connect()
        {
            deadline.Change(25000, Timeout.Infinite);
            writer.Write(StreamingWorker.Signature);
            writer.Flush();
            if (reader.ReadInt32() != StreamingWorker.Signature)
                throw new InvalidDataException();
            deadline.Change(Timeout.Infinite, Timeout.Infinite);
            Ready = true;
        }
        internal void Discard()
        {
            writer.Write(StreamingWorker.Discard);
            writer.Flush();
        }
        internal void Begin()
        {
            writer.Write(StreamingWorker.Begin);
            writer.Flush();
        }
        internal string Push(byte[] bytes, out bool endpoint)
        {
            deadline.Change(8000, Timeout.Infinite);
            writer.Write(bytes.Length);
            writer.Write(bytes);
            writer.Flush();
            endpoint = reader.ReadBoolean();
            string text = reader.ReadString();
            if (text.Length > 8000)
                throw new InvalidDataException();
            deadline.Change(Timeout.Infinite, Timeout.Infinite);
            return text;
        }
        internal void Interrupt()
        {
            try
            {
                if (!child.HasExited)
                    child.Kill();
            }
            catch (Exception) { }
        }
        public void Dispose()
        {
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
                    Interrupt();
            }
            catch (Exception) { }
            child.Dispose();
        }
    }
}
