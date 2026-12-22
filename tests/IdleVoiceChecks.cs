using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

internal static class IdleVoiceChecks
{
    private const string DirectoryVariable = "RCEASYCONTROL_IDLE_VOICE_FIXTURE_DIR";
    private const string ModeVariable = "RCEASYCONTROL_IDLE_VOICE_FIXTURE_MODE";
    private static readonly byte[] Pcm = Enumerable.Range(0, StreamingWorker.FrameBytes)
        .Select(i => (byte)(i % 251)).ToArray();
    private static string root;

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--streaming-worker")
            return RunWorker();
        root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "idle-voice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable(DirectoryVariable, root);
        try
        {
            Exercise().GetAwaiter().GetResult();
            Console.WriteLine("PASS all idle-voice checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { StreamingVoice.Shutdown(); }
    }

    private static async Task Exercise()
    {
        await BackgroundFailureAndRetry();
        await ReleaseDuringWarmup();
        await ExpireAndReenter();
        await KeepReservedWorker();
        await IdleChildExit();
        await ActiveChildExit();
        await ActiveLoadFailure();
        await FrameTimeout();
        await ReleaseDuringCapture();
    }

    private static async Task BackgroundFailureAndRetry()
    {
        int count = ChildCount;
        await WithTimeout(Warm("bad-signature"));
        Require(StreamingVoice.ModelState == VoiceModelState.Cold && ChildCount == count + 1,
            "A speculative startup failure must return to Cold.");
        await WithTimeout(Warm("exit-before-handshake"));
        Require(StreamingVoice.ModelState == VoiceModelState.Cold && ChildCount == count + 2,
            "EOF during speculative startup must return to Cold.");
        await WithTimeout(Warm("normal"));
        Require(StreamingVoice.Ready && ChildCount == count + 3, "A later warmup must retry.");
        await StreamingVoice.ReleaseAsync();
        Console.WriteLine("PASS invalid handshake, startup EOF and quiet retry");
    }

    private static async Task ReleaseDuringWarmup()
    {
        int count = ChildCount;
        Task warm = Warm("stall");
        Require(ReferenceEquals(warm, StreamingVoice.WarmAsync()), "Concurrent warmup must share one task.");
        await Until(() => ChildCount == count + 1);
        using var child = LatestChild();
        await WithTimeout(StreamingVoice.ReleaseAsync());
        try
        {
            await WithTimeout(warm);
            throw new InvalidOperationException("An invalidated warmup completed normally.");
        }
        catch (OperationCanceledException) { }
        Require(child.HasExited && StreamingVoice.ModelState == VoiceModelState.Cold, "Release left a warm worker.");
        await WithTimeout(Warm("normal"));
        Require(StreamingVoice.Ready && ChildCount == count + 2, "Release blocked warm reentry.");
        Task release = StreamingVoice.ReleaseAsync();
        Task replacement = Warm("stall");
        await WithTimeout(release);
        await Until(() => ChildCount == count + 3);
        Require(!replacement.IsCompleted, "The prior release affected the replacement.");
        await StreamingVoice.ReleaseAsync();
        try { await WithTimeout(replacement); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS merged warmup, interrupted handshake and immediate reentry");
    }

    private static async Task ExpireAndReenter()
    {
        StreamingVoice.SetRetention(15);
        await WithTimeout(Warm("normal"));
        using var child = LatestChild();
        var clock = Stopwatch.StartNew();
        await Task.Delay(1000);
        await StreamingVoice.WarmAsync();
        await Until(() => child.HasExited, 18000);
        Require(StreamingVoice.ModelState == VoiceModelState.Cold &&
            clock.ElapsedMilliseconds >= 14000 && clock.ElapsedMilliseconds < 18500,
            "The warm probe changed the original idle deadline.");
        Console.WriteLine("PASS idle expiry after {0} ms, including child exit", clock.ElapsedMilliseconds);
        int count = ChildCount;
        StreamingVoice.SetRetention(0);
        await StreamingVoice.WarmAsync();
        Require(ChildCount == count, "On-demand mode launched speculative warmup.");
        await Dictate();
        Require(ChildCount == count + 1 && StreamingVoice.ModelState == VoiceModelState.Cold,
            "On-demand dictation did not release its worker.");
        StreamingVoice.SetRetention(60);
        Console.WriteLine("PASS on-demand PCM after idle expiry");
    }

    private static async Task KeepReservedWorker()
    {
        await WithTimeout(Warm("normal"));
        using var child = LatestChild();
        int count = ChildCount;
        var opening = Signal();
        var continueOpening = Signal();
        using var input = new PcmInput();
        using var capture = new StreamingVoice(() =>
        {
            opening.TrySetResult(true);
            continueOpening.Task.GetAwaiter().GetResult();
            return input;
        });
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = Task.Run(() => StartSingle(capture, completion));
        try
        {
            await WithTimeout(opening.Task);
            StreamingVoice.SetRetention(0);
            await Task.Delay(350);
            Require(!child.HasExited && StreamingVoice.Ready, "Expiry evicted a reserved worker.");
        }
        finally { continueOpening.TrySetResult(true); }
        Require(await WithTimeout(start), "Reentry did not start.");
        input.WriteFrame();
        capture.Finish();
        Require(await WithTimeout(completion.Task) == "final", "Reentry lost the last result.");
        Require(child.HasExited && ChildCount == count, "Reserved worker was replaced or retained.");
        StreamingVoice.SetRetention(60);
        Console.WriteLine("PASS reservation defeats expiry and reuses the same child");
    }

    private static async Task IdleChildExit()
    {
        int count = ChildCount;
        var cold = Signal();
        var ready = Signal();
        void Changed()
        {
            var state = StreamingVoice.ModelState;
            if (state == VoiceModelState.Cold) cold.TrySetResult(true);
            if (state == VoiceModelState.Ready) ready.TrySetResult(true);
        }
        StreamingVoice.ModelStateChanged += Changed;
        try
        {
            await WithTimeout(Warm("normal"));
            await WithTimeout(ready.Task);
            using var child = LatestChild();
            await Task.Delay(100);
            Require(!cold.Task.IsCompleted, "Unexpected cold notification while the worker is live.");
            child.Kill();
            // Observe the notification before querying ModelState from the test thread.
            await WithTimeout(cold.Task);
            Require(StreamingVoice.ModelState == VoiceModelState.Cold, "Idle exit must be quiet.");
            await WithTimeout(Warm("normal"));
            Require(StreamingVoice.Ready && ChildCount == count + 2,
                "An exited idle child prevented a fresh warmup.");
        }
        finally
        {
            StreamingVoice.ModelStateChanged -= Changed;
            await StreamingVoice.ReleaseAsync();
        }
        Console.WriteLine("PASS cold notification and quiet rewarm after idle child exit");
    }

    private static async Task ActiveChildExit()
    {
        await WithTimeout(Warm("normal"));
        using var child = LatestChild();
        using var input = new PcmInput();
        using var capture = new StreamingVoice(() => input);
        var preview = Signal();
        var cleared = Signal();
        var captured = new ConcurrentQueue<byte>();
        capture.Meter = new PilotVoice.InputMeter
        {
            Pcm = (bytes, offset, count) =>
            {
                for (int i = offset; i < offset + count; i++)
                    captured.Enqueue(bytes[i]);
            },
            Hypothesis = text =>
            {
                if (text == "partial") preview.TrySetResult(true);
                if (text == "") cleared.TrySetResult(true);
            }
        };
        var completed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(capture.StartContinuous(_ => { }, () => true, error => completed.TrySetResult(error)),
            "Continuous fixture failed to start.");
        input.WriteFrame();
        await WithTimeout(preview.Task);
        child.Kill();
        Require(await WithTimeout(completed.Task) is InvalidOperationException && input.Closed,
            "The active error did not arrive while the PCM read was waiting.");
        Require(cleared.Task.IsCompleted && captured.SequenceEqual(Pcm), "PCM tap or preview cleanup changed.");
        Require(StreamingVoice.ModelState == VoiceModelState.Cold, "Active runtime exit left a sticky load failure.");
        await Dictate();
        await StreamingVoice.ReleaseAsync();
        Console.WriteLine("PASS active child exit without more PCM, preview clear and next-session retry");
    }

    private static async Task ActiveLoadFailure()
    {
        Environment.SetEnvironmentVariable(ModeVariable, "bad-signature");
        using var input = new PcmInput();
        using var capture = new StreamingVoice(() => input);
        var completed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(capture.Start(true, null, null, () => true, (_, error) => completed.TrySetResult(error)),
            "Demand fixture failed to start.");
        Require(await WithTimeout(completed.Task) is InvalidOperationException &&
            StreamingVoice.ModelState == VoiceModelState.Failed, "Demand load failure was lost.");
        Environment.SetEnvironmentVariable(ModeVariable, "normal");
        await Dictate();
        Require(StreamingVoice.Ready, "A new demand did not recover from the load failure.");
        await StreamingVoice.ReleaseAsync();
        Console.WriteLine("PASS demand load diagnostic and successful next capture");
    }

    private static async Task FrameTimeout()
    {
        await WithTimeout(Warm("stall-frame"));
        using var child = LatestChild();
        using var input = new PcmInput();
        using var capture = new StreamingVoice(() => input);
        var completed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(capture.StartContinuous(_ => { }, () => true, error => completed.TrySetResult(error)),
            "Frame timeout fixture failed to start.");
        input.WriteFrame();
        await Until(() => File.Exists(Path.Combine(root, "frame-" + child.Id)));
        var clock = Stopwatch.StartNew();
        Require(await WithTimeout(completed.Task, 12000) is InvalidOperationException &&
            child.HasExited && StreamingVoice.ModelState == VoiceModelState.Cold,
            "A blocked pipe did not time out and release the worker.");
        Console.WriteLine("PASS blocked frame timeout after {0} ms", clock.ElapsedMilliseconds);
        Environment.SetEnvironmentVariable(ModeVariable, "normal");
        await Dictate();
        await StreamingVoice.ReleaseAsync();
    }

    private static async Task ReleaseDuringCapture()
    {
        var disposing = Signal();
        var allowDispose = Signal();
        using var input = new PcmInput(() =>
        {
            disposing.TrySetResult(true);
            allowDispose.Task.GetAwaiter().GetResult();
        });
        using var capture = new StreamingVoice(() => input);
        var completed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithTimeout(Warm("normal"));
        Require(capture.StartContinuous(_ => { }, () => true, error => completed.TrySetResult(error)),
            "Release fixture failed to start.");
        Task release = StreamingVoice.ReleaseAsync();
        try
        {
            await WithTimeout(disposing.Task);
            await Task.Delay(200);
            Require(!release.IsCompleted, "Release completed before the capture slot was returned.");
        }
        finally { allowDispose.TrySetResult(true); }
        await WithTimeout(release);
        Require(await WithTimeout(completed.Task) == null && input.Closed, "Intentional release reported an error.");
        await Dictate();
        await StreamingVoice.ReleaseAsync();
        Console.WriteLine("PASS release waits for capture cleanup and permits immediate reentry");
    }

    private static async Task Dictate()
    {
        using var input = new PcmInput();
        using var capture = new StreamingVoice(() => input);
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(StartSingle(capture, completion), "Dictation fixture failed to start.");
        input.WriteFrame();
        capture.Finish();
        Require(await WithTimeout(completion.Task) == "final" && input.Closed, "Final PCM result or cleanup changed.");
    }

    private static bool StartSingle(StreamingVoice capture, TaskCompletionSource<string> completion) =>
        capture.Start(true, null, null, () => true, (text, error) =>
        {
            if (error == null) completion.TrySetResult(text);
            else completion.TrySetException(error);
        });

    private static Task Warm(string mode)
    {
        Environment.SetEnvironmentVariable(ModeVariable, mode);
        return StreamingVoice.WarmAsync();
    }

    private static int ChildCount => Directory.GetFiles(root, "child-*").Length;
    private static Process LatestChild()
    {
        string marker = Directory.GetFiles(root, "child-*").OrderBy(File.GetLastWriteTimeUtc).Last();
        var child = Process.GetProcessById(int.Parse(Path.GetFileName(marker).Substring(6)));
        using var own = Process.GetCurrentProcess();
        Require(string.Equals(child.MainModule.FileName, own.MainModule.FileName, StringComparison.OrdinalIgnoreCase),
            "The recorded PID does not belong to the fixture executable.");
        return child;
    }

    private static int RunWorker()
    {
        string folder = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (!Directory.Exists(folder))
            return 2;
        using var current = Process.GetCurrentProcess();
        File.WriteAllText(Path.Combine(folder, "child-" + current.Id), "");
        using var input = new BinaryReader(Console.OpenStandardInput());
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        if (input.ReadInt32() != StreamingWorker.Signature)
            return 2;
        string mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (mode == "exit-before-handshake")
            return 3;
        if (mode == "stall")
            Thread.Sleep(Timeout.Infinite);
        output.Write(mode == "bad-signature" ? -1 : StreamingVoice.HypothesesSignature);
        output.Flush();
        bool sawPcm = false;
        try
        {
            while (true)
            {
                int command = input.ReadInt32();
                if (command == StreamingWorker.Begin || command == StreamingWorker.BeginContinuous ||
                    command == StreamingVoice.BeginContinuousWithHypotheses || command == StreamingWorker.Discard)
                {
                    sawPcm = false;
                    continue;
                }
                bool final = command == StreamingWorker.End;
                if (!final)
                {
                    if (command != Pcm.Length || !input.ReadBytes(command).SequenceEqual(Pcm))
                        return 2;
                    if (mode == "stall-frame")
                    {
                        File.WriteAllText(Path.Combine(folder, "frame-" + current.Id), "");
                        Thread.Sleep(Timeout.Infinite);
                    }
                    sawPcm = true;
                }
                output.Write(false);
                output.Write(sawPcm ? (final ? "final" : "partial") : "");
                output.Flush();
            }
        }
        catch (EndOfStreamException) { return 0; }
    }

    private sealed class PcmInput : PilotVoice.HoldAudioInput
    {
        private readonly object gate = new object();
        private readonly Action onDispose;
        private bool frame, finished, aborted;
        internal bool Closed { get; private set; }

        internal PcmInput(Action onDispose = null) => this.onDispose = onDispose;
        internal override void Start() { }
        internal void WriteFrame()
        {
            lock (gate)
            {
                frame = true;
                Monitor.PulseAll(gate);
            }
        }
        internal override void Finish()
        {
            lock (gate)
            {
                finished = true;
                Monitor.PulseAll(gate);
            }
        }
        internal override void Abort()
        {
            lock (gate)
            {
                aborted = true;
                Monitor.PulseAll(gate);
            }
        }
        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            lock (gate)
            {
                while (!frame && !finished && !aborted)
                    Monitor.Wait(gate);
                if (!frame || aborted)
                    return 0;
                frame = false;
                Buffer.BlockCopy(Pcm, 0, buffer, offset, Pcm.Length);
                return Pcm.Length;
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !Closed)
            {
                onDispose?.Invoke();
                Abort();
                Closed = true;
            }
            base.Dispose(disposing);
        }
    }

    private static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Until(Func<bool> condition, int timeout = 5000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.ElapsedMilliseconds < timeout)
            await Task.Delay(20);
        Require(condition(), "Timed out waiting for a worker transition.");
    }

    private static async Task WithTimeout(Task task, int timeout = 6000)
    {
        if (await Task.WhenAny(task, Task.Delay(timeout)) != task)
            throw new TimeoutException("The worker operation did not complete.");
        await task;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, int timeout = 6000)
    {
        await WithTimeout((Task)task, timeout);
        return await task;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
