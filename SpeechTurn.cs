using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

// A socket carries one utterance. Reconnecting for the next one removes any
// ambiguity about late responses or prior context. A new socket may warm up
// while the user is reading a reply. No audio is sent until speech is detected.
internal interface ISpeechSocket : IDisposable
{
    Task Open(SpeechRoute route, CancellationToken token);
    Task Send(string json, CancellationToken token);
    Task<Map> Receive(CancellationToken token);
    void Abort();
}

internal sealed class SpeechSocket : ISpeechSocket
{
    internal const int Limit = 256 * 1024;
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    readonly RealtimeLink.SpeechTransport transport = new RealtimeLink.SpeechTransport();
    readonly byte[] block = new byte[8192];
    WebSocket socket;
    bool allowBinary;

    public async Task Open(SpeechRoute route, CancellationToken token)
    {
        Func<IWebProxy> proxy = route.UseSystemProxy ? (Func<IWebProxy>)WebRequest.GetSystemWebProxy : null;
        await transport.Open(route.Google, route.LiveModel, route.Key, proxy, token).ConfigureAwait(false);
        allowBinary = route.Google;
        socket = transport.Socket ?? throw new OperationCanceledException(token);
    }

    public async Task Send(string json, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = Utf8.GetBytes(json);
        try
        {
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    public Task<Map> Receive(CancellationToken token) => ReadFrame(socket, block, allowBinary, token);

    internal static async Task<Map> ReadFrame(WebSocket socket, byte[] block, bool allowBinary, CancellationToken token)
    {
        using var data = new MemoryStream();
        WebSocketMessageType? type = null;
        try
        {
            for (int piece = 0; piece < 1024; piece++)
            {
                token.ThrowIfCancellationRequested();
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(block), token).ConfigureAwait(false);
                if (result.MessageType != WebSocketMessageType.Text && !(allowBinary && result.MessageType == WebSocketMessageType.Binary) ||
                    type.HasValue && result.MessageType != type.Value || data.Length + result.Count > Limit)
                    throw new InvalidDataException();
                type = result.MessageType;
                data.Write(block, 0, result.Count);
                if (!result.EndOfMessage) continue;
                string json = Utf8.GetString(data.GetBuffer(), 0, (int)data.Length);
                return Json.Codec().DeserializeObject(json) as Map ?? throw new InvalidDataException();
            }
            throw new InvalidDataException();
        }
        finally
        {
            Array.Clear(data.GetBuffer(), 0, (int)data.Length);
            Array.Clear(block, 0, block.Length);
        }
    }

    public void Abort() => transport.Abort();
    public void Dispose() => transport.Dispose();
}

internal interface ISpeechTurn : IDisposable
{
    bool Feed(byte[] pcm);
    void Commit();
    bool Ready { get; }
    Task<SpeechDecision> Completion { get; }
}

// One reader and one serialized writer. All protocol transitions run in
// a single async loop. The microphone thread never performs network I/O.
internal sealed class SpeechTurn : ISpeechTurn
{
    const int QueueBytes = 16000 * 2 * 3;
    const int MaxAudioBytes = 16000 * 2 * 75;
    readonly object gate = new object();
    readonly Queue<byte[]> pending = new Queue<byte[]>();
    readonly CancellationTokenSource stop = new CancellationTokenSource();
    readonly SpeechRoute route;
    readonly Func<CancellationToken, Task> beforeFirstAudio;
    readonly Action<string> preview;
    readonly Func<ISpeechSocket> createSocket;
    readonly ISpeechProtocol codec;
    readonly int setupMs, resultMs;
    TaskCompletionSource<bool> wake;
    int waitingBytes, total;
    bool finishing, ended, aborted;
    volatile bool configured;
    public bool Ready => configured;
    public Task<SpeechDecision> Completion { get; }

    internal SpeechTurn(SpeechRoute route, Func<CancellationToken, Task> beforeFirstAudio, Action<string> preview,
        Func<ISpeechSocket> create = null, ISpeechProtocol protocol = null, int setupMs = 12000, int resultMs = 5000)
    {
        this.route = route;
        this.preview = preview;
        this.beforeFirstAudio = beforeFirstAudio;
        this.setupMs = setupMs;
        this.resultMs = resultMs;
        createSocket = create ?? (() => new SpeechSocket());
        codec = protocol ?? (route.Google ? (ISpeechProtocol)new GeminiSpeechProtocol() : new OpenAiSpeechProtocol());
        Completion = Task.Run(Deliver);
    }

    // Callback input is borrowed. The copy is bounded and cleared even when
    // the server or proxy stops reading. Dropping words mid-turn is unsafe.
    public bool Feed(byte[] pcm)
    {
        lock (gate)
        {
            if (ended || aborted || finishing) return false;
            if (pcm == null || pcm.Length == 0 || pcm.Length % 640 != 0 ||
                pcm.Length > QueueBytes - waitingBytes || pcm.Length > MaxAudioBytes - total)
            {
                CancelLocked();
                return false;
            }
            waitingBytes += pcm.Length;
            total += pcm.Length;
            pending.Enqueue((byte[])pcm.Clone());
            Signal();
            return true;
        }
    }

    public void Commit()
    {
        lock (gate)
        {
            if (ended || aborted || finishing) return;
            finishing = true;
            if (total < 3200) { CancelLocked(); return; }
            Signal();
        }
    }

    void Signal()
    {
        wake?.TrySetResult(true);
        wake = null;
    }

    void CancelLocked()
    {
        if (ended || aborted) return;
        aborted = true;
        // The capture or UI thread may be in this method. Wake the event loop
        // immediately, then interrupt any blocked transport on a worker thread.
        Signal();
        _ = Task.Run(() => { try { stop.Cancel(); } catch (ObjectDisposedException) { } });
    }

    public void Dispose() { lock (gate) CancelLocked(); }

    Task Pending()
    {
        lock (gate)
        {
            if (aborted || finishing || pending.Count > 0) return Task.CompletedTask;
            return (wake ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    byte[] Take(out bool seal)
    {
        lock (gate)
        {
            if (aborted) throw new OperationCanceledException();
            seal = pending.Count == 0 && finishing;
            if (pending.Count == 0) return null;
            // Coalesce startup backlog without sleeping for another audio frame.
            int size = 0;
            foreach (var part in pending)
            {
                if (size > 0 && size + part.Length > 6400) break;
                size += part.Length;
            }
            var bytes = new byte[size];
            int n = 0;
            while (n < size)
            {
                var part = pending.Dequeue();
                Buffer.BlockCopy(part, 0, bytes, n, part.Length);
                n += part.Length;
                Array.Clear(part, 0, part.Length);
            }
            waitingBytes -= n;
            return bytes;
        }
    }

    async Task<SpeechDecision> Deliver()
    {
        var result = await Pump().ConfigureAwait(false);
        lock (gate)
        {
            ended = true;
            return aborted ? SpeechDecision.Withdrawn : result;
        }
    }

    async Task<SpeechDecision> Pump()
    {
        Task<Map> read = null;
        ISpeechSocket socket = null;
        SpeechDecision result = null;
        using var trace = TraceBook.Begin(route.Google ? TraceEvent.GoogleLive : TraceEvent.OpenAiLive);
        var elapsed = Stopwatch.StartNew();
        TraceEvent stage = TraceEvent.LiveConnect;
        void Enter(TraceEvent next) => TraceBook.Mark(stage = next, ms: elapsed.ElapsedMilliseconds);
        var ct = stop.Token;
        try
        {
            socket = createSocket();
            using var abort = ct.Register(() => { try { socket.Abort(); } catch { } });
            void Check()
            {
                ct.ThrowIfCancellationRequested();
                lock (gate) if (aborted) throw new OperationCanceledException();
            }
            async Task Send(string data)
            {
                Check();
                if (data != null) await socket.Send(data, ct).ConfigureAwait(false);
            }
            Check();
            stop.CancelAfter(setupMs);
            TraceBook.Mark(route.UseSystemProxy ? TraceEvent.HttpProxy : TraceEvent.HttpDirect);
            Enter(TraceEvent.LiveConnect);
            await socket.Open(route, ct).ConfigureAwait(false);
            Enter(TraceEvent.LiveSetup);
            var setup = codec.Start(Planner.AudioRoutingPolicy);
            if (setup != null)
            {
                await Send(setup).ConfigureAwait(false);
                Enter(TraceEvent.LiveSetupSent);
            }
            bool ready = false, active = false, committed = false;
            int frames = 0;
            Task settle = null;
            for (;;)
            {
                Check();
                read ??= socket.Receive(ct);
                if (result != null)
                {
                    if (!read.IsCompleted && (settle.IsCompleted ||
                        await Task.WhenAny(read, settle).ConfigureAwait(false) == settle))
                    {
                        Check();
                        return result;
                    }
                }
                else if (ready && !committed && !read.IsCompleted)
                {
                    Task next = Pending();
                    if (!next.IsCompleted) await Task.WhenAny(read, next).ConfigureAwait(false);
                    Check();
                    if (!read.IsCompleted)
                    {
                        var bytes = Take(out var done);
                        if (bytes != null)
                        {
                            try
                            {
                                if (!active)
                                {
                                    stop.CancelAfter(2500);
                                    // The UI must have acknowledged the destination before the
                                    // first audio message, even on a fast or resumed connection.
                                    await beforeFirstAudio(ct).ConfigureAwait(false);
                                    active = true;
                                    TraceBook.Mark(stage = TraceEvent.AudioStart);
                                }
                                stop.CancelAfter(2500);
                                foreach (var message in codec.Audio(bytes))
                                    await Send(message).ConfigureAwait(false);
                                stop.CancelAfter(80000);
                            }
                            finally { Array.Clear(bytes, 0, bytes.Length); }
                        }
                        else if (done)
                        {
                            TraceBook.Mark(stage = TraceEvent.LiveCommit);
                            stop.CancelAfter(resultMs);
                            foreach (var message in codec.Seal())
                                await Send(message).ConfigureAwait(false);
                            committed = true;
                            stage = TraceEvent.LiveRead;
                        }
                        continue;
                    }
                }
                var frame = await read.ConfigureAwait(false);
                read = null;
                Check();
                if (++frames > 4096) throw new InvalidDataException();
                var signal = codec.Read(frame, committed);
                Check();
                if (signal.Withdrawn) return SpeechDecision.Withdrawn;
                if (signal.Reply != null)
                {
                    await Send(signal.Reply).ConfigureAwait(false);
                    if (stage == TraceEvent.LiveSetup) Enter(TraceEvent.LiveSetupSent);
                }
                if (signal.Ready)
                {
                    if (ready) throw new InvalidDataException();
                    ready = true;
                    configured = true;
                    Enter(TraceEvent.LiveReady);
                    stop.CancelAfter(Timeout.Infinite);
                }
                if (ready && active && !committed && signal.Preview?.Length > 0 && signal.Preview.Length <= 320)
                    preview?.Invoke(signal.Preview);
                if (signal.Result == null) continue;
                if (!committed || result != null) throw new InvalidDataException();
                result = Planner.AudioDecision(signal.Result, route.Key);
                if (!route.Google) return result;
                // Drain an immediate tool cancellation before releasing a blocking
                // Gemini intent. A cancelled or ambiguous call can never be replayed.
                settle = Task.Delay(90, ct);
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (!aborted)
                {
                    // Deadline cancellation aborts the socket. The read may then
                    // throw an I/O error before it observes the cancellation token.
                    var failure = ct.IsCancellationRequested
                        ? new TimeoutException("Realtime speech deadline expired.", ex) : ex;
                    TraceBook.Mark(stage, failure: failure, ms: elapsed.ElapsedMilliseconds);
                }
                return aborted || result != null ? SpeechDecision.Withdrawn : null;
            }
        }
        finally
        {
            lock (gate)
            {
                finishing = true;
                while (pending.Count != 0)
                {
                    var data = pending.Dequeue();
                    Array.Clear(data, 0, data.Length);
                }
                Signal();
            }
            try { stop.Cancel(); } catch { }
            try { socket?.Abort(); } catch { }
            try { socket?.Dispose(); } catch { }
            if (read != null)
                _ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            stop.Dispose();
        }
    }
}
