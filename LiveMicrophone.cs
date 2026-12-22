using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>按会话采集实时语音。主控负责取得授权和提供传输回调。</summary>
public sealed class LiveMicrophone : IDisposable
{
    public const int SampleRate = 24000;
    public const int Channels = 1;
    public const int BitsPerSample = 16;
    public const int FrameMilliseconds = 20;
    public const int FrameBytes = SampleRate * Channels * (BitsPerSample / 8) * FrameMilliseconds / 1000;
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(2);

    internal const int PreRollFrames = 8;
    internal const int TailFrames = 16;
    internal const int QueueCapacity = 12;
    private const int OnsetRms = 420;
    private const int SustainRms = 240;
    private const int WatchdogMilliseconds = 25;
    private static readonly long DeliveryTicks = Stopwatch.Frequency * 300 / 1000;

    public enum PacketKind
    {
        SpeechStarted, Pcm, SpeechEnded
    }
    public enum StopReason
    {
        Stopped, Muted, TimeLimit
    }

    public readonly struct Packet
    {
        public PacketKind Kind
        {
            get;
        }
        /// <summary>仅在传输回调返回的任务完成前有效，供回调只读使用。</summary>
        public ArraySegment<byte> Pcm
        {
            get;
        }
        internal long QueuedAt
        {
            get;
        }

        internal Packet(PacketKind kind, byte[] frame, long now)
        {
            Kind = kind;
            Pcm = frame == null ? default(ArraySegment<byte>) : new ArraySegment<byte>((byte[])frame.Clone());
            QueuedAt = now;
        }

        internal void Clear()
        {
            if (Pcm.Array != null)
                Array.Clear(Pcm.Array, Pcm.Offset, Pcm.Count);
        }
    }

    private readonly object gate = new object();
    private readonly Queue<Packet> pending = new Queue<Packet>(QueueCapacity);
    private readonly SemaphoreSlim available = new SemaphoreSlim(0);
    private readonly ManualResetEvent captureStop = new ManualResetEvent(false);
    private readonly CancellationTokenSource transportStop = new CancellationTokenSource();
    private readonly CancellationToken callerToken;
    private readonly long deadline;
    private volatile bool stopped;
    private StopReason reason;
    private Exception failure;
    private Task cancelTransport;
    private bool sending;
    private long inFlightQueuedAt;
    private int level;

    /// <summary>采集已释放后结束。外部取消产生取消任务，采集或传输故障产生失败任务。</summary>
    public Task<StopReason> Completion
    {
        get;
    }

    /// <summary>当前帧的峰值音量，范围 0 到 100。会话停止后为 0。</summary>
    public int LevelPercent => Volatile.Read(ref level);

    /// <summary>取得明确授权后开启默认输入。传输回调在后台串行调用，须使用传入的取消令牌。</summary>
    public static LiveMicrophone Start(bool explicitlyAuthorized, Func<Packet, CancellationToken, Task> sendAsync,
        CancellationToken cancellationToken, TimeSpan? duration = null)
    {
        return Start(explicitlyAuthorized, sendAsync, cancellationToken, duration, stop => new WaveInInput(stop));
    }

    internal static LiveMicrophone Start(bool explicitlyAuthorized, Func<Packet, CancellationToken, Task> sendAsync,
        CancellationToken cancellationToken, TimeSpan? duration, Func<WaitHandle, IInput> open)
    {
        if (!explicitlyAuthorized)
            throw new UnauthorizedAccessException("开启实时语音前需要明确授权。");
        cancellationToken.ThrowIfCancellationRequested();
        if (sendAsync == null)
            throw new ArgumentNullException(nameof(sendAsync));
        if (open == null)
            throw new ArgumentNullException(nameof(open));
        TimeSpan limit = duration ?? MaximumDuration;
        if (limit <= TimeSpan.Zero || limit > MaximumDuration)
            throw new ArgumentOutOfRangeException(nameof(duration), "实时语音须设置为不超过两分钟的正时长。");
        return new LiveMicrophone(sendAsync, cancellationToken, limit, open);
    }

    private LiveMicrophone(Func<Packet, CancellationToken, Task> sendAsync, CancellationToken cancellationToken,
        TimeSpan duration, Func<WaitHandle, IInput> open)
    {
        callerToken = cancellationToken;
        deadline = Stopwatch.GetTimestamp() + (long)Math.Ceiling(duration.TotalSeconds * Stopwatch.Frequency);
        Completion = RunAsync(sendAsync, open);
    }

    /// <summary>结束此次采集并清除排队音频。恢复时由主控开启新会话。</summary>
    public void Mute() => Stop(StopReason.Muted);

    /// <summary>发出停止请求。可等待 Completion 确认设备释放。</summary>
    public void Dispose() => Stop(StopReason.Stopped);

    private async Task<StopReason> RunAsync(Func<Packet, CancellationToken, Task> sendAsync, Func<WaitHandle, IInput> open)
    {
        Exception cleanupFailure = null;
        using (callerToken.Register(() => Stop(StopReason.Stopped), false))
        using (var timer = new Timer(_ => Watchdog(), null, WatchdogMilliseconds, WatchdogMilliseconds))
        {
            Task sender = Task.Run(() => SendAsync(sendAsync));
            try
            {
                await Task.Factory.StartNew(() => Capture(open), CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                cleanupFailure = error;
            }
            finally
            {
                Stop(StopReason.Stopped);
                captureStop.Dispose();
                _ = ReleaseTransportAsync(sender);
            }
        }

        if (cleanupFailure != null && failure != null && !(failure is OperationCanceledException))
            throw new AggregateException(failure, cleanupFailure);
        if (cleanupFailure != null)
            ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        if (failure != null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        return reason;
    }

    private void Stop(StopReason result, Exception error = null)
    {
        lock (gate)
            StopLocked(result, error);
    }

    private void StopLocked(StopReason result, Exception error = null)
    {
        if (stopped)
            return;
        stopped = true;
        reason = result;
        failure = callerToken.IsCancellationRequested ? new OperationCanceledException(callerToken) : error;
        Volatile.Write(ref level, 0);
        while (pending.Count != 0)
            pending.Dequeue().Clear();
        captureStop.Set();
        available.Release();
        // 传输回调注册的取消处理程序可能阻塞，由独立任务执行。
        cancelTransport = Task.Run(() =>
        {
            try
            {
                transportStop.Cancel();
            }
            catch (AggregateException) { }
        });
    }

    private void Watchdog()
    {
        lock (gate)
            CheckDeadlinesLocked(Stopwatch.GetTimestamp());
    }

    private void CheckDeadlinesLocked(long now)
    {
        if (stopped)
            return;
        if (callerToken.IsCancellationRequested)
            StopLocked(StopReason.Stopped);
        else if (now >= deadline)
            StopLocked(StopReason.TimeLimit);
        else if ((sending && now - inFlightQueuedAt >= DeliveryTicks) ||
            (pending.Count != 0 && now - pending.Peek().QueuedAt >= DeliveryTicks))
            StopLocked(StopReason.Stopped, new TimeoutException("实时语音传输超时，采集已停止。"));
    }

    private async Task SendAsync(Func<Packet, CancellationToken, Task> sendAsync)
    {
        CancellationToken token = transportStop.Token;
        while (true)
        {
            await available.WaitAsync().ConfigureAwait(false);
            Packet packet;
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                CheckDeadlinesLocked(now);
                if (stopped)
                    return;
                packet = pending.Dequeue();
                sending = true;
                inFlightQueuedAt = packet.QueuedAt;
            }
            try
            {
                // 每次至多一条在途。停止会取消此条并清空其后的队列。
                if (!stopped && !callerToken.IsCancellationRequested)
                    await sendAsync(packet, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException)
                    error = new InvalidOperationException("实时语音传输已中断。", error);
                Stop(StopReason.Stopped, error);
            }
            finally
            {
                packet.Clear();
                lock (gate)
                {
                    CheckDeadlinesLocked(Stopwatch.GetTimestamp());
                    sending = false;
                }
            }
        }
    }

    private async Task ReleaseTransportAsync(Task sender)
    {
        await Task.WhenAll(sender, cancelTransport).ConfigureAwait(false);
        available.Dispose();
        transportStop.Dispose();
    }

    private void Capture(Func<WaitHandle, IInput> open)
    {
        IInput input = null;
        var frame = new byte[FrameBytes];
        var history = new byte[PreRollFrames][];
        for (int i = 0; i < history.Length; i++)
            history[i] = new byte[FrameBytes];
        int historyWrite = 0, historyCount = 0, loud = 0, quiet = 0;
        bool speaking = false;
        try
        {
            Watchdog();
            if (stopped)
                return;
            input = open(captureStop);
            if (stopped || callerToken.IsCancellationRequested)
                return;
            input.Start();
            while (!stopped)
            {
                int size = input.Read(frame);
                if (stopped)
                    return;
                if (size != FrameBytes)
                    throw new InvalidOperationException("实时语音输入未返回完整的 PCM 帧。");
                int peak = Measure(frame, out long energy);
                lock (gate)
                {
                    long now = Stopwatch.GetTimestamp();
                    CheckDeadlinesLocked(now);
                    if (stopped)
                        return;
                    Volatile.Write(ref level, (int)Math.Round(100 * Math.Sqrt(peak / 32768.0)));
                    if (speaking)
                    {
                        EnqueueLocked(PacketKind.Pcm, frame, now);
                        quiet = energy >= (long)SustainRms * SustainRms * (FrameBytes / 2) ? 0 : quiet + 1;
                        if (quiet == TailFrames)
                        {
                            EnqueueLocked(PacketKind.SpeechEnded, null, now);
                            loud = 0;
                            speaking = false;
                        }
                    }
                    else
                    {
                        loud = energy >= (long)OnsetRms * OnsetRms * (FrameBytes / 2) ? loud + 1 : 0;
                        if (loud < 2)
                        {
                            Buffer.BlockCopy(frame, 0, history[historyWrite], 0, FrameBytes);
                            historyWrite = (historyWrite + 1) % history.Length;
                            historyCount = Math.Min(historyCount + 1, history.Length);
                            continue;
                        }
                        EnqueueLocked(PacketKind.SpeechStarted, null, now);
                        for (int i = historyCount; i > 0; i--)
                        {
                            int index = (historyWrite + history.Length - i) % history.Length;
                            EnqueueLocked(PacketKind.Pcm, history[index], now);
                            Array.Clear(history[index], 0, FrameBytes);
                        }
                        historyCount = 0;
                        EnqueueLocked(PacketKind.Pcm, frame, now);
                        quiet = 0;
                        speaking = true;
                    }
                }
            }
        }
        catch (Exception error)
        {
            if (error is OperationCanceledException)
                error = new InvalidOperationException("实时语音采集已中断。", error);
            Stop(StopReason.Stopped, error);
        }
        finally
        {
            Array.Clear(frame, 0, frame.Length);
            foreach (byte[] buffered in history)
                Array.Clear(buffered, 0, buffered.Length);
            input?.Dispose();
        }
    }

    private static int Measure(byte[] frame, out long energy)
    {
        int peak = 0;
        energy = 0;
        for (int i = 0; i < frame.Length; i += 2)
        {
            int sample = (short)(frame[i] | (frame[i + 1] << 8));
            peak = Math.Max(peak, Math.Abs(sample));
            energy += (long)sample * sample;
        }
        return peak;
    }

    private void EnqueueLocked(PacketKind kind, byte[] frame, long now)
    {
        if (stopped)
            return;
        if (pending.Count == QueueCapacity)
        {
            StopLocked(StopReason.Stopped, new InvalidOperationException("实时语音传输积压，采集已停止。"));
            return;
        }
        pending.Enqueue(new Packet(kind, frame, now));
        available.Release();
    }

    internal interface IInput : IDisposable
    {
        void Start();
        int Read(byte[] frame);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        internal ushort Tag, ChannelCount;
        internal uint SamplesPerSecond, BytesPerSecond;
        internal ushort BlockAlign, SampleBits, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WaveHeader
    {
        internal IntPtr Data;
        internal uint BufferLength, Recorded;
        internal UIntPtr User;
        internal uint Flags, Loops;
        internal IntPtr Next;
        internal UIntPtr Reserved;
    }

    internal static WaveFormat PcmFormat => new WaveFormat
    {
        Tag = 1,
        ChannelCount = Channels,
        SamplesPerSecond = SampleRate,
        BytesPerSecond = SampleRate * Channels * (BitsPerSample / 8),
        BlockAlign = Channels * (BitsPerSample / 8),
        SampleBits = BitsPerSample
    };

    private sealed class WaveInInput : IInput
    {
        private const int BufferCount = 8;
        private const int HeaderDone = 1;
        private const int HeaderInQueue = 0x10;
        private const uint CallbackEvent = 0x00050000;
        private static readonly int HeaderSize = Marshal.SizeOf<WaveHeader>();
        private static readonly int RecordedOffset = Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Recorded)).ToInt32();
        private static readonly int FlagsOffset = Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags)).ToInt32();
        private static readonly byte[] EmptyFrame = new byte[FrameBytes];

        private readonly AutoResetEvent ready = new AutoResetEvent(false);
        private readonly WaitHandle[] waits;
        private readonly IntPtr[] headers = new IntPtr[BufferCount];
        private readonly bool[] prepared = new bool[BufferCount];
        private IntPtr device;
        private int next;
        private int copied;

        internal WaveInInput(WaitHandle stop) => waits = new[] { stop, ready };

        public void Start()
        {
            if (waits[0].WaitOne(0))
                return;
            WaveFormat format = PcmFormat;
            Check(waveInOpen(out IntPtr opened, uint.MaxValue, ref format, ready.SafeWaitHandle.DangerousGetHandle(),
                UIntPtr.Zero, CallbackEvent), "打开麦克风");
            device = opened;
            for (int i = 0; i < headers.Length; i++)
            {
                if (waits[0].WaitOne(0))
                    return;
                IntPtr header = Marshal.AllocHGlobal(HeaderSize + FrameBytes);
                headers[i] = header;
                Marshal.StructureToPtr(new WaveHeader
                {
                    Data = IntPtr.Add(header, HeaderSize),
                    BufferLength = FrameBytes
                }, header, false);
                Check(waveInPrepareHeader(device, header, HeaderSize), "准备录音缓冲");
                prepared[i] = true;
                Check(waveInAddBuffer(device, header, HeaderSize), "提交录音缓冲");
            }
            if (!waits[0].WaitOne(0))
                Check(waveInStart(device), "启动录音");
        }

        public int Read(byte[] frame)
        {
            int filled = 0;
            while (filled < FrameBytes)
            {
                if (waits[0].WaitOne(0))
                    return 0;
                IntPtr header = headers[next];
                if (!Done(header))
                {
                    int signalled = WaitHandle.WaitAny(waits, 1000);
                    if (signalled == 0)
                        return 0;
                    if (signalled == WaitHandle.WaitTimeout && !Done(header))
                        throw new TimeoutException("麦克风未及时返回 PCM 数据。");
                    continue;
                }
                int last = (next + headers.Length - 1) % headers.Length;
                if (Done(headers[last]))
                    throw new InvalidOperationException("录音缓冲已积压，采集已停止。");
                int recorded = Marshal.ReadInt32(header, RecordedOffset);
                if (recorded <= copied || recorded > FrameBytes || (recorded & 1) != 0)
                    throw new InvalidOperationException("麦克风返回了无效的 PCM 缓冲长度。");
                int count = Math.Min(FrameBytes - filled, recorded - copied);
                Marshal.Copy(IntPtr.Add(header, HeaderSize + copied), frame, filled, count);
                filled += count;
                copied += count;
                if (copied == recorded)
                {
                    Check(waveInAddBuffer(device, header, HeaderSize), "重新提交录音缓冲");
                    copied = 0;
                    next = (next + 1) % headers.Length;
                }
            }
            return filled;
        }

        private static bool Done(IntPtr header) =>
            (Marshal.ReadInt32(header, FlagsOffset) & (HeaderDone | HeaderInQueue)) == HeaderDone;

        public void Dispose()
        {
            // 本工作线程独占设备。先将排队的头部归还，再解除准备并关闭。
            Exception error = null;
            if (device != IntPtr.Zero)
            {
                error = ReleaseDevice();
                if (device != IntPtr.Zero)
                    error = ReleaseDevice();
                if (device != IntPtr.Zero)
                {
                    // 关闭失败时，驱动可能仍持有头部并发出通知。
                    ready.SafeWaitHandle.SetHandleAsInvalid();
                }
            }
            for (int i = 0; i < headers.Length; i++)
            {
                IntPtr header = headers[i];
                if (header == IntPtr.Zero || (device != IntPtr.Zero && prepared[i]))
                    continue;
                Marshal.Copy(EmptyFrame, 0, IntPtr.Add(header, HeaderSize), FrameBytes);
                Marshal.FreeHGlobal(header);
                headers[i] = IntPtr.Zero;
            }
            ready.Dispose();
            if (error != null)
                throw error;
        }

        private Exception ReleaseDevice()
        {
            uint reset = waveInReset(device);
            uint unprepare = 0;
            for (int i = 0; i < headers.Length; i++)
            {
                if (!prepared[i])
                    continue;
                uint result = waveInUnprepareHeader(device, headers[i], HeaderSize);
                if (result == 0)
                    prepared[i] = false;
                else
                    unprepare = result;
            }
            uint close = waveInClose(device);
            if (close == 0)
            {
                device = IntPtr.Zero;
                return null;
            }
            if (unprepare != 0)
                return WaveError(unprepare, "释放录音缓冲");
            return reset != 0 ? WaveError(reset, "停止录音") : WaveError(close, "关闭麦克风");
        }

        private static Exception WaveError(uint code, string action) =>
            new InvalidOperationException(action + "失败，请检查默认输入设备和 Windows 麦克风权限（WinMM " + code + "）。");

        private static void Check(uint code, string action)
        {
            if (code != 0)
                throw WaveError(code, action);
        }

        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInOpen(out IntPtr device, uint deviceId, ref WaveFormat format,
            IntPtr callback, UIntPtr instance, uint flags);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInAddBuffer(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInStart(IntPtr device);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInReset(IntPtr device);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInClose(IntPtr device);
    }
}
