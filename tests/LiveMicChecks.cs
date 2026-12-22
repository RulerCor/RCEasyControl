using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal static class LiveMicChecks
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SessionTime = TimeSpan.FromSeconds(15);

    private sealed class Frame
    {
        internal byte[] Bytes;
        internal Exception Error;
        internal readonly TaskCompletionSource<bool> Consumed = Signal();
    }

    private sealed class Input : LiveMicrophone.IInput
    {
        private readonly object gate = new object();
        private readonly Queue<Frame> frames = new Queue<Frame>();
        private readonly AutoResetEvent ready = new AutoResetEvent(false);
        private readonly WaitHandle[] signals;
        private readonly int owner = Thread.CurrentThread.ManagedThreadId;
        private Frame previous;
        private bool disposed;
        internal readonly TaskCompletionSource<bool> Started = Signal();
        internal readonly TaskCompletionSource<bool> Released = Signal();
        internal Exception StartError, ReleaseError;

        internal Input(WaitHandle stop) => signals = new[] { stop, ready };

        public void Start()
        {
            CheckOwner();
            Started.TrySetResult(true);
            if (StartError != null)
                throw StartError;
        }

        internal Task Feed(byte[] bytes, Exception error = null)
        {
            var frame = new Frame { Bytes = bytes, Error = error };
            lock (gate)
            {
                Assert(!disposed, "模拟输入已释放");
                frames.Enqueue(frame);
                ready.Set();
            }
            return Within(frame.Consumed.Task);
        }

        public int Read(byte[] destination)
        {
            CheckOwner();
            previous?.Consumed.TrySetResult(true);
            previous = null;
            while (!signals[0].WaitOne(0))
            {
                lock (gate)
                {
                    if (frames.Count != 0)
                    {
                        previous = frames.Dequeue();
                        if (previous.Error != null)
                            throw previous.Error;
                        Array.Copy(previous.Bytes, destination, previous.Bytes.Length);
                        return previous.Bytes.Length;
                    }
                }
                if (WaitHandle.WaitAny(signals) == 0)
                    break;
            }
            return 0;
        }

        public void Dispose()
        {
            CheckOwner();
            lock (gate)
            {
                Assert(!disposed, "模拟输入重复释放");
                disposed = true;
                previous?.Consumed.TrySetResult(true);
                foreach (Frame frame in frames)
                    frame.Consumed.TrySetResult(true);
                frames.Clear();
                ready.Dispose();
            }
            Released.TrySetResult(true);
            if (ReleaseError != null)
                throw ReleaseError;
        }

        private void CheckOwner() =>
            Assert(Thread.CurrentThread.ManagedThreadId == owner, "输入启动、读取与释放必须由同一线程执行");
    }

    private sealed class Recording
    {
        private readonly object gate = new object();
        private readonly List<LiveMicrophone.PacketKind> kinds = new List<LiveMicrophone.PacketKind>();
        private readonly List<byte[]> frames = new List<byte[]>();

        internal Task Send(LiveMicrophone.Packet packet, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                kinds.Add(packet.Kind);
                if (packet.Kind == LiveMicrophone.PacketKind.Pcm)
                {
                    Assert(packet.Pcm.Count == 960, "传输帧未保持 20 毫秒");
                    frames.Add(packet.Pcm.ToArray());
                }
                else
                    Assert(packet.Pcm.Count == 0, "起止事件携带了 PCM");
            }
            return Task.CompletedTask;
        }

        internal int Count
        {
            get
            {
                lock (gate)
                    return kinds.Count;
            }
        }
        internal LiveMicrophone.PacketKind[] Kinds
        {
            get
            {
                lock (gate)
                    return kinds.ToArray();
            }
        }
        internal byte[][] Frames
        {
            get
            {
                lock (gate)
                    return frames.ToArray();
            }
        }
    }

    private static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Assert(bool correct, string message)
    {
        if (!correct)
            throw new Exception(message);
    }

    private static async Task Within(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(TestTimeout)).ConfigureAwait(false) != task)
            throw new TimeoutException("测试等待超时。");
        await task.ConfigureAwait(false);
    }

    private static async Task Until(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed >= TestTimeout)
                throw new TimeoutException("测试状态未及时更新。");
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    private static void Reject<T>(Action act) where T : Exception
    {
        try
        {
            act();
        }
        catch (T) { return; }
        throw new Exception("未拒绝无效调用，预期 " + typeof(T).Name);
    }

    private static async Task<T> Fault<T>(Task task) where T : Exception
    {
        if (await Task.WhenAny(task, Task.Delay(TestTimeout)).ConfigureAwait(false) != task)
            throw new Exception("故障时会话未及时结束。");
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (T error) { return error; }
        throw new Exception("未报告预期故障 " + typeof(T).Name);
    }

    private static byte[] Sample(int amplitude)
    {
        byte[] frame = new byte[960];
        for (int offset = 0; offset < frame.Length; offset += 2)
        {
            int sample = offset % 4 == 0 ? -amplitude : amplitude;
            frame[offset] = (byte)sample;
            frame[offset + 1] = (byte)(sample >> 8);
        }
        return frame;
    }

    private static LiveMicrophone Start(Func<LiveMicrophone.Packet, CancellationToken, Task> send,
        out Task<Input> input, CancellationToken token = default(CancellationToken), TimeSpan? limit = null,
        Action<Input> configure = null)
    {
        var opened = new TaskCompletionSource<Input>(TaskCreationOptions.RunContinuationsAsynchronously);
        input = opened.Task;
        return LiveMicrophone.Start(true, send, token, limit ?? SessionTime, stop =>
        {
            var fixture = new Input(stop);
            configure?.Invoke(fixture);
            opened.SetResult(fixture);
            return fixture;
        });
    }

    private static async Task<Input> Started(Task<Input> fixture)
    {
        await Within(fixture);
        Input input = await fixture;
        await Within(input.Started.Task);
        return input;
    }

    private static async Task Speak(Input input)
    {
        await input.Feed(Sample(900));
        await input.Feed(Sample(1100));
    }

    private static Task FormatAndAuthorization()
    {
        Assert(LiveMicrophone.FrameMilliseconds == 20 && LiveMicrophone.FrameBytes == 960, "错误的 PCM 帧格式");
        Assert(Marshal.SizeOf<LiveMicrophone.WaveFormat>() == 18, "错误的 WAVEFORMATEX 尺寸");
        var formatBytes = new byte[18];
        IntPtr format = Marshal.AllocHGlobal(formatBytes.Length);
        try
        {
            Marshal.StructureToPtr(LiveMicrophone.PcmFormat, format, false);
            Marshal.Copy(format, formatBytes, 0, formatBytes.Length);
        }
        finally { Marshal.FreeHGlobal(format); }
        Assert(formatBytes.SequenceEqual(new byte[] { 1, 0, 1, 0, 192, 93, 0, 0, 128, 187, 0, 0, 2, 0, 16, 0, 0, 0 }),
            "WinMM 格式须为 24 kHz 单声道 16 位 PCM");
        Assert(IntPtr.Size == 8 && Marshal.SizeOf<LiveMicrophone.WaveHeader>() == 48 &&
            Marshal.OffsetOf<LiveMicrophone.WaveHeader>("Recorded").ToInt32() == 12 &&
            Marshal.OffsetOf<LiveMicrophone.WaveHeader>("Flags").ToInt32() == 24 &&
            Marshal.OffsetOf<LiveMicrophone.WaveHeader>("Next").ToInt32() == 32, "错误的 x64 WAVEHDR 布局");

        Func<WaitHandle, LiveMicrophone.IInput> forbidden = _ => throw new Exception("发生了未经授权的打开");
        Func<LiveMicrophone.Packet, CancellationToken, Task> discard = (_, __) => Task.CompletedTask;
        Reject<UnauthorizedAccessException>(() => LiveMicrophone.Start(false, discard, CancellationToken.None));
        Reject<UnauthorizedAccessException>(() => LiveMicrophone.Start(false, discard, CancellationToken.None, null, forbidden));
        Reject<OperationCanceledException>(() => LiveMicrophone.Start(true, discard, new CancellationToken(true), null, forbidden));
        Reject<ArgumentOutOfRangeException>(() => LiveMicrophone.Start(true, discard, CancellationToken.None, TimeSpan.Zero, forbidden));
        Reject<ArgumentOutOfRangeException>(() => LiveMicrophone.Start(true, discard, CancellationToken.None,
            LiveMicrophone.MaximumDuration + TimeSpan.FromMilliseconds(1), forbidden));
        return Task.CompletedTask;
    }

    private static async Task PhraseBoundaries()
    {
        var recording = new Recording();
        var expected = new List<byte[]>();
        using (var mic = Start(recording.Send, out Task<Input> fixture))
        {
            Input input = await Started(fixture);
            for (int i = 1; i <= 10; i++)
            {
                byte[] soft = Sample(20 + i);
                await input.Feed(soft);
                if (i >= 4)
                    expected.Add(soft);
            }
            byte[] first = Sample(1200);
            byte[] second = Sample(1600);
            await input.Feed(first);
            Assert(recording.Count == 0 && mic.LevelPercent > 0, "静音和单帧触发不应传输 PCM");
            await input.Feed(second);
            expected.Add(first);
            expected.Add(second);
            await Until(() => recording.Count == expected.Count + 1);

            async Task Add(int amplitude, int markers)
            {
                var frame = Sample(amplitude);
                expected.Add(frame);
                await input.Feed(frame);
                await Until(() => recording.Count == expected.Count + markers);
            }

            for (int i = 0; i < LiveMicrophone.TailFrames - 1; i++)
                await Add(25, 1);
            await Add(250, 1);
            for (int i = 0; i < LiveMicrophone.TailFrames; i++)
                await Add(0, i == LiveMicrophone.TailFrames - 1 ? 2 : 1);
            Assert(mic.LevelPercent == 0, "静音帧的音量应归零");
            int end = recording.Count - 1;

            byte[] pause = Sample(17);
            byte[] next = Sample(900);
            byte[] fullNegative = Sample(32767);
            fullNegative[0] = 0;
            fullNegative[1] = 128;
            await input.Feed(pause);
            await input.Feed(next);
            Assert(recording.Count == end + 1, "空闲静音不应被重复交付");
            await input.Feed(fullNegative);
            expected.AddRange(new[] { pause, next, fullNegative });
            await Until(() => recording.Count == expected.Count + 3);
            Assert(mic.LevelPercent == 100, "峰值应正确读取负满幅小端样本");

            LiveMicrophone.PacketKind[] kinds = recording.Kinds;
            Assert(kinds[0] == LiveMicrophone.PacketKind.SpeechStarted &&
                kinds[end] == LiveMicrophone.PacketKind.SpeechEnded &&
                kinds[end + 1] == LiveMicrophone.PacketKind.SpeechStarted, "语音起止顺序有误");
            Assert(recording.Frames.Zip(expected, (actual, wanted) => actual.SequenceEqual(wanted)).All(ok => ok) &&
                recording.Frames.Length == expected.Count, "预录、短暂停顿或尾部 PCM 被裁切、重排或重复");
            mic.Dispose();
            await Within(mic.Completion);
            Assert(await mic.Completion == LiveMicrophone.StopReason.Stopped && input.Released.Task.IsCompleted &&
                mic.LevelPercent == 0, "主动停止后应释放输入和音量状态");
        }
    }

    private static async Task InterruptInFlight(bool mute)
    {
        var entered = Signal();
        var cancelled = Signal();
        var finish = Signal();
        ArraySegment<byte> borrowed = default(ArraySegment<byte>);
        int calls = 0;
        using (var external = new CancellationTokenSource())
        using (var mic = Start(async (packet, token) =>
        {
            Interlocked.Increment(ref calls);
            if (packet.Kind != LiveMicrophone.PacketKind.Pcm)
                return;
            borrowed = packet.Pcm;
            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                entered.TrySetResult(true);
                await finish.Task;
            }
        }, out Task<Input> fixture, external.Token))
        {
            try
            {
                Input input = await Started(fixture);
                await Speak(input);
                await Within(entered.Task);
                await input.Feed(Sample(1300));
                if (mute)
                {
                    mic.Mute();
                    external.Cancel();
                    await Within(mic.Completion);
                    Assert(await mic.Completion == LiveMicrophone.StopReason.Muted, "静音应保留首个停止原因");
                }
                else
                {
                    external.Cancel();
                    var error = await Fault<OperationCanceledException>(mic.Completion);
                    Assert(error.CancellationToken == external.Token && mic.Completion.IsCanceled, "取消任务应携带主控令牌");
                }
                await Within(cancelled.Task);
                Assert(input.Released.Task.IsCompleted && Volatile.Read(ref calls) == 2 && mic.LevelPercent == 0,
                    "打断必须释放采集并丢弃排队帧");
                Assert(borrowed.Any(b => b != 0), "在途回调结束前不得擦除正在借用的 PCM");
                finish.TrySetResult(true);
                await Until(() => borrowed.All(b => b == 0));
                Assert(Volatile.Read(ref calls) == 2, "打断后不得重新分派音频");
            }
            finally { finish.TrySetResult(true); }
        }
    }

    private static async Task RejectBacklog()
    {
        var entered = Signal();
        var finish = Signal();
        int calls = 0;
        using (var mic = Start((packet, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult(true);
            return finish.Task;
        }, out Task<Input> fixture))
        {
            try
            {
                Input input = await Started(fixture);
                await Speak(input);
                await Within(entered.Task);
                // 两个 PCM 帧已经排队，随后再注入容量减一帧，触发溢出。
                for (int i = 0; i < LiveMicrophone.QueueCapacity - 1; i++)
                    await input.Feed(Sample(1000 + i));
                var error = await Fault<InvalidOperationException>(mic.Completion);
                Assert(error.Message.Contains("积压") && Volatile.Read(ref calls) == 1 && input.Released.Task.IsCompleted,
                    "积压须停止采集并拒绝剩余分派");
            }
            finally { finish.TrySetResult(true); }
        }
    }

    private static async Task StalledTransport()
    {
        var entered = Signal();
        var cancelling = Signal();
        var unblockSend = Signal();
        var unblockCancel = Signal();
        using (var mic = Start((packet, token) =>
        {
            // 故意让回调在返回 Task 前阻塞，且取消处理程序也阻塞。
            using (token.Register(() =>
            {
                cancelling.TrySetResult(true);
                unblockCancel.Task.GetAwaiter().GetResult();
            }))
            {
                entered.TrySetResult(true);
                unblockSend.Task.GetAwaiter().GetResult();
            }
            return Task.CompletedTask;
        }, out Task<Input> fixture))
        {
            try
            {
                Input input = await Started(fixture);
                await Speak(input);
                await Within(entered.Task);
                var error = await Fault<TimeoutException>(mic.Completion);
                Assert(error.Message.Contains("传输") && input.Released.Task.IsCompleted, "传输超时不能推迟设备释放");
                await Within(cancelling.Task);
            }
            finally
            {
                unblockCancel.TrySetResult(true);
                unblockSend.TrySetResult(true);
            }
        }
    }

    private static async Task DurationAndConcurrentDispose()
    {
        var recording = new Recording();
        using (var mic = Start(recording.Send, out Task<Input> fixture, limit: TimeSpan.FromMilliseconds(600)))
        {
            Input input = await Started(fixture);
            await Within(mic.Completion);
            Assert(await mic.Completion == LiveMicrophone.StopReason.TimeLimit &&
                input.Released.Task.IsCompleted && recording.Count == 0, "静音且无采集事件时仍须按时结束");
        }

        using (var left = Start(recording.Send, out Task<Input> leftFixture))
        using (var right = Start(recording.Send, out Task<Input> rightFixture))
        {
            Input leftInput = await Started(leftFixture);
            Input rightInput = await Started(rightFixture);
            await Task.WhenAll(Task.Run(left.Mute), Task.Run(left.Dispose), Task.Run(left.Dispose));
            await Within(left.Completion);
            Assert(leftInput.Released.Task.IsCompleted && !rightInput.Released.Task.IsCompleted,
                "并发打断只能释放对应会话");
            await Speak(rightInput);
            await Until(() => recording.Count == 3);
            right.Dispose();
            await Within(right.Completion);
            Assert(rightInput.Released.Task.IsCompleted, "未释放剩余会话");
        }
    }

    private static async Task FaultsAndCleanup()
    {
        var recording = new Recording();
        var deviceError = new InvalidOperationException("模拟设备异常");
        var cleanupError = new InvalidOperationException("模拟设备清理异常");
        using (var mic = LiveMicrophone.Start(true, recording.Send, CancellationToken.None, SessionTime, _ => throw deviceError))
            Assert(await Fault<InvalidOperationException>(mic.Completion) == deviceError, "打开错误未传递");
        using (var mic = Start(recording.Send, out Task<Input> fixture, configure: input => input.StartError = deviceError))
        {
            Input input = await Started(fixture);
            Assert(await Fault<InvalidOperationException>(mic.Completion) == deviceError &&
                input.Released.Task.IsCompleted, "启动错误后须释放输入");
        }
        using (var mic = Start(recording.Send, out Task<Input> fixture, configure: input => input.ReleaseError = cleanupError))
        {
            Input input = await Started(fixture);
            await input.Feed(null, deviceError);
            AggregateException error = await Fault<AggregateException>(mic.Completion);
            Assert(error.InnerExceptions.SequenceEqual(new[] { deviceError, cleanupError }), "采集和清理错误须同时保留");
        }
        using (var mic = Start(recording.Send, out Task<Input> fixture))
        {
            Input input = await Started(fixture);
            await input.Feed(new byte[3]);
            Assert((await Fault<InvalidOperationException>(mic.Completion)).Message.Contains("PCM") &&
                input.Released.Task.IsCompleted && recording.Count == 0, "无效 PCM 须故障停止");
        }
        using (var mic = Start(recording.Send, out Task<Input> fixture))
        {
            Input input = await Started(fixture);
            var unexpected = new OperationCanceledException("模拟输入意外中断");
            await input.Feed(null, unexpected);
            Assert((await Fault<InvalidOperationException>(mic.Completion)).InnerException == unexpected &&
                mic.Completion.IsFaulted && input.Released.Task.IsCompleted, "设备侧意外取消须报告为故障");
        }

        var transportError = new InvalidOperationException("模拟传输异常");
        using (var mic = Start(async (_, __) =>
        {
            await Task.Yield();
            throw transportError;
        }, out Task<Input> fixture))
        {
            Input input = await Started(fixture);
            await Speak(input);
            Assert(await Fault<InvalidOperationException>(mic.Completion) == transportError &&
                input.Released.Task.IsCompleted, "异步传输错误后须释放输入");
        }
        using (var mic = Start((_, __) => Task.FromCanceled(new CancellationToken(true)), out Task<Input> fixture))
        {
            Input input = await Started(fixture);
            await Speak(input);
            Assert((await Fault<InvalidOperationException>(mic.Completion)).InnerException is OperationCanceledException &&
                mic.Completion.IsFaulted && input.Released.Task.IsCompleted, "传输侧意外取消须报告为故障");
        }
    }

    private static async Task CancelDuringOpen()
    {
        var opening = Signal();
        var allowOpen = Signal();
        Input fixture = null;
        using (var external = new CancellationTokenSource())
        using (var mic = LiveMicrophone.Start(true, (_, __) => Task.CompletedTask, external.Token, SessionTime, stop =>
        {
            fixture = new Input(stop);
            opening.TrySetResult(true);
            allowOpen.Task.GetAwaiter().GetResult();
            return fixture;
        }))
        {
            try
            {
                await Within(opening.Task);
                external.Cancel();
                Assert(!mic.Completion.IsCompleted, "完成任务必须等待输入释放");
            }
            finally { allowOpen.TrySetResult(true); }
            await Fault<OperationCanceledException>(mic.Completion);
            Assert(fixture.Released.Task.IsCompleted && !fixture.Started.Task.IsCompleted, "打开期间取消后不得启动采集");
        }
    }

    private static async Task Run(string name, Func<Task> check)
    {
        await check();
        Console.WriteLine("通过  " + name);
    }

    private static async Task RunAll()
    {
        await Run("明确授权与 WinMM 结构格式", FormatAndAuthorization);
        await Run("PCM 字节、音量、前后沿和语音事件", PhraseBoundaries);
        await Run("静音打断与在途帧所有权", () => InterruptInFlight(true));
        await Run("外部取消与队列清理", () => InterruptInFlight(false));
        await Run("有界队列拒绝积压", RejectBacklog);
        await Run("阻塞传输与阻塞取消时仍释放采集", StalledTransport);
        await Run("会话时限与并发释放隔离", DurationAndConcurrentDispose);
        await Run("采集、清理和异步传输故障", FaultsAndCleanup);
        await Run("打开期间取消", CancelDuringOpen);
    }

    private static int Main()
    {
        try
        {
            RunAll().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
