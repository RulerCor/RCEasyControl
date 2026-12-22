using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;

internal static class VoiceFlowChecks
{
    private const string FixturePack = "RCEASYCONTROL_VOICEFLOW_FIXTURE_PACK";
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetDefaultDllDirectories(uint flags);

    public static int Main(string[] args)
    {
        if (!SetDefaultDllDirectories(0x00000800 | 0x00000200))
            return 2;
        if (args.Length == 1 && args[0] == "--streaming-worker")
            return StreamingWorker.Run(Environment.GetEnvironmentVariable(FixturePack));
        try
        {
            Exercise(args).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { StreamingVoice.Release(); }
    }

    private static async Task Exercise(string[] args)
    {
        await StableDraftAndFinish();
        await SpokenControls();
        await Interruptions();
        await DeadlinesAndBounds();
        await CallbackIsolation();
        if (args.SequenceEqual(new[] { "--fixture-only" }))
            return;
        await Sapi();
        if (args.Length == 0)
            Console.WriteLine("跳过增强识别实测。需要传入本地测试语音包路径。");
        else
            await Enhanced(Path.GetFullPath(args[0]));
    }

    private static async Task StableDraftAndFinish()
    {
        var rig = new FakeRecognition();
        var clock = new FakeClock();
        int opens = 0;
        using (var drafts = new DraftInbox())
        using (var flow = new VoiceFlow(_ => { opens++; return rig; }, clock.Schedule))
        {
            flow.Stop();
            flow.Finish();
            Require(opens == 0, "显式开始前不应打开识别器。");
            var session = flow.StartAsync("zh-CN", drafts.Report);
            await Within(rig.Started.Task);
            Require(opens == 1 && ReferenceEquals(flow.Meter, rig.Meter), "协作输入没有绑定。");
            try
            {
                _ = flow.StartAsync("en-US");
                throw new Exception("同一实例重复打开了输入。");
            }
            catch (InvalidOperationException) { }
            rig.Segment("天气不错");
            var first = await drafts.Next();
            Require(flow.IsCurrent(first) && first.Segments.SequenceEqual(new[] { "天气不错" }), "缺少稳定首句。");
            rig.Segment("天气不错");
            var second = await drafts.Next();
            Require(second.Segments.Count == 2 && !flow.IsCurrent(first), "重复句被丢弃或预查版本没有更新。");
            rig.Segment("撤回上一句。");
            var undo = await drafts.Next();
            Require(undo.Command == VoiceFlowCommand.Undo && undo.Segments.Count == 1 &&
                !flow.IsCurrent(second) && second.Segments.Count == 2, "撤回未生成独立的新草稿。");
            flow.Finish();
            await Within(rig.Finishing.Task);
            Require(!flow.IsCurrent(undo) && !session.IsCompleted, "整理阶段应失效预查并等待尾句。");
            rig.Segment("保留尾句");
            rig.Complete();
            var result = await Within(session);
            Require(result.End == VoiceFlowEnd.Finished && result.Segments.SequenceEqual(new[] { "天气不错", "保留尾句" }) &&
                rig.Disposed.Task.IsCompleted && !rig.Stopping.Task.IsCompleted, "结束时没有正确交付尾句并释放。");
        }
        Console.WriteLine("通过 显式开启、连续稳定片段、撤回、预查失效和结束尾句");
    }

    private static async Task SpokenControls()
    {
        foreach (string phrase in new[] { "不要停止听写", "停止听写？", "请把停止听写写下来", "「撤回上一句」",
            "点击发送", "stop listening after this", "结束听写，然后打开网页" })
            Require(VoiceFlow.Classify(phrase) == VoiceFlowCommand.None, "普通口述被误作口令。");
        Require(VoiceFlow.Classify("  UNDO LAST SENTENCE!  ") == VoiceFlowCommand.Undo, "英文口令应忽略大小写。");
        Require(VoiceFlow.Classify("Stop listening.") == VoiceFlowCommand.Stop, "英文停止口令未分类。");

        foreach (var pair in new[] { ("结束听写。", VoiceFlowEnd.Finished), ("停止听写", VoiceFlowEnd.Stopped),
            ("重听上一句", VoiceFlowEnd.Replay), ("取消听写", VoiceFlowEnd.Cancelled) })
        {
            var rig = new FakeRecognition();
            using (var flow = For(rig))
            {
                var session = flow.StartAsync(null);
                await Within(rig.Started.Task);
                rig.Segment("旧草稿");
                rig.Segment("点击发送");
                rig.Segment(pair.Item1);
                rig.Segment("迟到的片段");
                var result = await Within(session);
                bool cancel = pair.Item2 == VoiceFlowEnd.Cancelled;
                Require(result.End == pair.Item2 && result.Segments.SequenceEqual(cancel ? Array.Empty<string>() :
                    new[] { "旧草稿", "点击发送" }) && (result.ReplayText == "点击发送") == (pair.Item2 == VoiceFlowEnd.Replay) &&
                    rig.Stopping.Task.IsCompleted && rig.Disposed.Task.IsCompleted, "口令被写入草稿或未立即停止采集。");
            }
        }
        Console.WriteLine("通过 整句口令、本地重听请求、停止与取消");
    }

    private static async Task Interruptions()
    {
        foreach (var reason in new[] { VoiceFlowEnd.Deactivated, VoiceFlowEnd.Reading, VoiceFlowEnd.SessionChanged })
        {
            var release = Signal();
            var rig = new FakeRecognition { Release = release.Task };
            using (var drafts = new DraftInbox())
            using (var flow = For(rig))
            {
                var session = flow.StartAsync(null, drafts.Report);
                await Within(rig.Started.Task);
                rig.Segment("正在协作");
                var draft = await drafts.Next();
                rig.Segment("重听上一句");
                await Within(rig.Stopping.Task);
                flow.Interrupt(reason);
                rig.Segment("过期片段");
                Require(!flow.IsCurrent(draft) && !session.IsCompleted, "中断未失效草稿或过早报告释放。");
                release.TrySetResult(true);
                var result = await Within(session);
                Require(result.End == reason && result.Segments.Count == 0 && result.ReplayText == null &&
                    rig.Disposed.Task.IsCompleted, "失活、朗读或换会话后保留了待处理工作。");
            }
        }
        Console.WriteLine("通过 失活、朗读和换会话中断，撤销待重听结果");
    }

    private static async Task DeadlinesAndBounds()
    {
        var clock = new FakeClock();
        var rig = new FakeRecognition();
        var opening = Signal();
        using (var allowOpen = new ManualResetEventSlim())
        using (var flow = new VoiceFlow(_ =>
        {
            opening.TrySetResult(true);
            if (!allowOpen.Wait(5000))
                throw new TimeoutException();
            return rig;
        }, clock.Schedule))
        {
            var session = flow.StartAsync(null);
            try
            {
                await Within(opening.Task);
                clock.Advance(VoiceFlow.ListenLimit);
            }
            finally { allowOpen.Set(); }
            Require((await Within(session)).End == VoiceFlowEnd.DurationLimit && !rig.Started.Task.IsCompleted &&
                rig.Disposed.Task.IsCompleted, "加载超时之后开始了采集。");
        }

        foreach (bool finishing in new[] { false, true })
        {
            clock = new FakeClock();
            rig = new FakeRecognition();
            using (var flow = For(rig, clock))
            {
                var session = flow.StartAsync(null);
                await Within(rig.Started.Task);
                rig.Segment("安全草稿");
                if (finishing)
                {
                    flow.Finish();
                    await Within(rig.Finishing.Task);
                }
                var limit = finishing ? VoiceFlow.FinishLimit : VoiceFlow.ListenLimit;
                clock.Advance(limit - TimeSpan.FromMilliseconds(1));
                Require(!rig.Stopping.Task.IsCompleted, "限时提前触发。");
                clock.Advance(TimeSpan.FromMilliseconds(1));
                var result = await Within(session);
                Require(result.End == (finishing ? VoiceFlowEnd.FinishTimedOut : VoiceFlowEnd.DurationLimit) &&
                    result.Segments.SequenceEqual(new[] { "安全草稿" }) && rig.Disposed.Task.IsCompleted, "限时没有保留稳定草稿并释放。");
            }
        }

        foreach (bool segments in new[] { false, true })
        {
            rig = new FakeRecognition();
            using (var flow = For(rig))
            {
                var session = flow.StartAsync(null);
                await Within(rig.Started.Task);
                int count = segments ? VoiceFlow.SegmentLimit : 1;
                string segment = segments ? "短句" : new string('字', VoiceFlow.DraftCharacterLimit);
                for (int i = 0; i < count; i++)
                    rig.Segment(segment);
                rig.Segment("还有一句");
                var result = await Within(session);
                Require(result.End == VoiceFlowEnd.DraftLimit && result.Segments.Count == count, "超长草稿没有正确截断会话。");
            }
        }
        Console.WriteLine("通过 假时钟启动限时、录音限时、整理限时和草稿上限");
    }

    private static async Task CallbackIsolation()
    {
        var rig = new FakeRecognition();
        var entered = new TaskCompletionSource<VoiceFlowDraft>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var blocker = new ManualResetEventSlim())
        using (var flow = For(rig))
        {
            var session = flow.StartAsync(null, draft =>
            {
                entered.TrySetResult(draft);
                blocker.Wait(5000);
                throw new Exception("自建订阅者异常。");
            });
            await Within(rig.Started.Task);
            rig.Segment("一段草稿");
            var stale = await Within(entered.Task);
            try
            {
                rig.Segment("排队中的下一句");
                flow.Cancel();
                var result = await Within(session);
                Require(result.End == VoiceFlowEnd.Cancelled && result.Segments.Count == 0 &&
                    !flow.IsCurrent(stale) && rig.Disposed.Task.IsCompleted, "订阅者阻碍取消或录音清理。");
            }
            finally { blocker.Set(); }
        }
        Console.WriteLine("通过 慢回调、旧快照和后台清理隔离");
    }

    private static async Task Sapi()
    {
        var languages = PilotVoice.Languages();
        bool tested = false;
        foreach (var sample in new[]
        {
            ("zh-CN", "北京欢迎你。", "上海天气很好。", "北京", "上海", "停止语音协作。"),
            ("en-US", "The weather is clear today.", "We are going to the park.", "weather", "park", (string)null)
        })
        {
            if (!languages.Contains(sample.Item1, StringComparer.OrdinalIgnoreCase))
                continue;
            tested |= await SyntheticRun("Windows " + sample.Item1, sample.Item1, sample.Item2, sample.Item3,
                sample.Item4, sample.Item5, sample.Item6, input => PilotVoice.WindowsRecognition.Open(sample.Item1,
                    _ => throw new Exception("测试没有默认音频输入。"), () => input));
        }
        if (!tested)
            Console.WriteLine("跳过 Windows 识别实测。没有可配对的测试合成语音与识别语言。");
    }

    private static async Task Enhanced(string pack)
    {
        Environment.SetEnvironmentVariable(FixturePack, pack);
        bool tested = await SyntheticRun("增强识别", "zh-CN", "北京欢迎你。", "上海天气很好。", "北京", "上海", "停止语音协作。",
            input => new StreamingVoice(() => input));
        if (!tested)
            Console.WriteLine("跳过增强识别实测。没有中文测试合成语音。");
    }

    private static async Task<bool> SyntheticRun(string name, string culture, string firstPhrase, string secondPhrase,
        string firstToken, string secondToken, string stopPhrase,
        Func<FixtureInput, PilotVoice.IContinuousRecognitionSession> create)
    {
        byte[] first = Synthesize(culture, firstPhrase), second = Synthesize(culture, secondPhrase);
        if (first == null || second == null)
            return false;
        using (var signal = new FixtureInput(first, second))
        using (var drafts = new DraftInbox())
        using (var flow = new VoiceFlow(_ => create(signal), new FakeClock().Schedule))
        {
            var session = flow.StartAsync(culture, drafts.Report);
            var one = await Within(drafts.Next(), session, name);
            Require(one.Segments.Count == 1 && one.Segments[0].IndexOf(firstToken, StringComparison.OrdinalIgnoreCase) >= 0,
                name + " 首句识别结果 " + string.Join(" | ", one.Segments));
            signal.AllowSecond();
            var two = await Within(drafts.Next(), session, name);
            Require(two.Segments.Count == 2 && two.Segments[1].IndexOf(secondToken, StringComparison.OrdinalIgnoreCase) >= 0,
                name + " 第二句识别结果 " + string.Join(" | ", two.Segments));
            flow.Finish();
            var result = await Within(session);
            Require(result.End == VoiceFlowEnd.Finished && result.Segments.SequenceEqual(two.Segments) && signal.Released,
                name + " 未正确释放输入或重复交付片段。");
        }
        Console.WriteLine("通过 " + name + " 内存合成音频连续分句及释放");
        if (stopPhrase == null)
            return true;

        byte[] command = Synthesize(culture, stopPhrase);
        using (var signal = new FixtureInput(first, command))
        using (var drafts = new DraftInbox())
        using (var flow = new VoiceFlow(_ => create(signal), new FakeClock().Schedule))
        {
            var secondDraft = new TaskCompletionSource<VoiceFlowDraft>(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = flow.StartAsync(culture, draft =>
            {
                if (draft.Segments.Count == 1)
                    drafts.Report(draft);
                else
                    secondDraft.TrySetResult(draft);
            });
            var one = await Within(drafts.Next(), session, name);
            signal.AllowSecond();
            var changed = await Task.WhenAny(session, secondDraft.Task, Task.Delay(10000));
            if (changed == secondDraft.Task)
                throw new Exception(name + " 停止口令实际转写为 " + string.Join(" | ", (await secondDraft.Task).Segments));
            if (changed != session)
                throw new TimeoutException(name + " 没有收到本地停止口令。");
            var result = await session;
            Require(result.End == VoiceFlowEnd.Stopped && result.Segments.SequenceEqual(one.Segments) && signal.Released,
                name + " 语音停止后保留了口令或未释放输入。");
        }
        Console.WriteLine("通过 " + name + " 本机识别停止口令及中断释放");
        return true;
    }

    private static async Task<VoiceFlowDraft> Within(Task<VoiceFlowDraft> draft, Task<VoiceFlowResult> session, string name)
    {
        if (await Task.WhenAny(draft, session, Task.Delay(20000)) != draft)
            throw new Exception(name + " 等待稳定句失败 " + (session.IsCompleted ? session.Result.End.ToString() : "超时"));
        return await draft;
    }

    private static byte[] Synthesize(string culture, string text)
    {
        using (var synth = new SpeechSynthesizer())
        using (var pcm = new MemoryStream())
        {
            var voice = synth.GetInstalledVoices(CultureInfo.GetCultureInfo(culture)).FirstOrDefault(item => item.Enabled);
            if (voice == null)
                return null;
            synth.SetOutputToAudioStream(pcm, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.SelectVoice(voice.VoiceInfo.Name);
            synth.Speak(text);
            return pcm.ToArray();
        }
    }

    private static VoiceFlow For(FakeRecognition rig, FakeClock clock = null) =>
        new VoiceFlow(_ => rig, (clock ?? new FakeClock()).Schedule);

    private static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<T> Within<T>(Task<T> operation)
    {
        if (await Task.WhenAny(operation, Task.Delay(5000)) != operation)
            throw new TimeoutException("等待自建测试事件超时。");
        return await operation;
    }

    private static void Require(bool value, string description)
    {
        if (!value)
            throw new Exception(description);
    }

    private sealed class DraftInbox : IDisposable
    {
        private readonly ConcurrentQueue<VoiceFlowDraft> queue = new ConcurrentQueue<VoiceFlowDraft>();
        private readonly SemaphoreSlim count = new SemaphoreSlim(0);
        internal void Report(VoiceFlowDraft draft)
        {
            queue.Enqueue(draft);
            count.Release();
        }
        internal async Task<VoiceFlowDraft> Next()
        {
            if (!await count.WaitAsync(TimeSpan.FromSeconds(20)) || !queue.TryDequeue(out var draft))
                throw new TimeoutException("没有收到草稿。");
            return draft;
        }
        public void Dispose() => count.Dispose();
    }

    private sealed class FakeRecognition : PilotVoice.IContinuousRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = Signal(), Finishing = Signal(),
            Stopping = Signal(), Disposed = Signal();
        internal Task Release = Task.CompletedTask;
        private Action<string> onSegment;
        private Action<Exception> onCompleted;
        public PilotVoice.InputMeter Meter
        {
            get; set;
        }

        public bool StartContinuous(Action<string> segment, Func<bool> canStart, Action<Exception> completed)
        {
            if (!canStart())
                return false;
            onSegment = segment;
            onCompleted = completed;
            Started.TrySetResult(true);
            return true;
        }
        public void Finish() => Finishing.TrySetResult(true);
        public Task StopContinuousAsync()
        {
            Stopping.TrySetResult(true);
            return Release;
        }
        public void Dispose() => Disposed.TrySetResult(true);
        internal void Segment(string text) => onSegment(text);
        internal void Complete() => onCompleted(null);
    }

    private sealed class FakeClock
    {
        private readonly List<Alarm> alarms = new List<Alarm>();
        private TimeSpan elapsed;
        internal IDisposable Schedule(TimeSpan duration, Action fire)
        {
            lock (alarms)
            {
                var alarm = new Alarm { At = elapsed + duration, Fire = fire };
                alarms.Add(alarm);
                return alarm;
            }
        }
        internal void Advance(TimeSpan delta)
        {
            Alarm[] due;
            lock (alarms)
            {
                elapsed += delta;
                due = alarms.Where(item => item.At <= elapsed).ToArray();
                alarms.RemoveAll(item => item.At <= elapsed);
            }
            foreach (var alarm in due)
                Interlocked.Exchange(ref alarm.Fire, null)?.Invoke();
        }

        private sealed class Alarm : IDisposable
        {
            internal TimeSpan At;
            internal Action Fire;
            public void Dispose() => Interlocked.Exchange(ref Fire, null);
        }
    }

    // 先供第一句话和停顿。只有收到首句稳定事件才放行第二句话。
    private sealed class FixtureInput : PilotVoice.HoldAudioInput
    {
        private readonly object gate = new object();
        private readonly byte[] pcm;
        private int available;
        private bool sealedInput, aborted;
        internal bool Released
        {
            get; private set;
        }
        internal FixtureInput(byte[] first, byte[] second)
        {
            const int gapBytes = 2 * BytesPerSecond;
            available = first.Length + gapBytes;
            pcm = new byte[available + second.Length + gapBytes];
            Buffer.BlockCopy(first, 0, pcm, 0, first.Length);
            Buffer.BlockCopy(second, 0, pcm, available, second.Length);
        }
        internal void AllowSecond()
        {
            lock (gate)
            {
                available = pcm.Length;
                Monitor.PulseAll(gate);
            }
        }
        internal override void Start()
        {
        }
        internal override void Finish()
        {
            lock (gate)
            {
                sealedInput = true;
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
                int cursor = (int)Position;
                while (!aborted && !sealedInput && cursor + count > available)
                    Monitor.Wait(gate);
                if (aborted || cursor >= available)
                    return 0;
                int size = Math.Min(count, available - cursor);
                Buffer.BlockCopy(pcm, cursor, buffer, offset, size);
                return size;
            }
        }
        protected override void Dispose(bool disposing)
        {
            Abort();
            Released = true;
            base.Dispose(disposing);
        }
    }
}
