using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class NarratorChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            CheckContentAndSettings();
            CheckLatestAndWindowOwnership();
            CheckCloseDuringPrepare();
            CheckEngineFailureAndRecovery();
            CheckWindowsWave();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("失败：" + error.Message);
            return 1;
        }
    }

    private static void CheckContentAndSettings()
    {
        var selection = new Probe();
        var stage = new Probe();
        var guide = new Probe();
        var fixture = new Fixture(selection, stage, guide);
        using (var narrator = fixture.Open())
        {
            var settings = new NarrationSettings("  测试音色  ", -2, 61);
            var read = Read(narrator, "  选中的合成文本。\n", settings);
            Wait(selection.Started.Task, "选区开始");
            Require(selection.Text == "选中的合成文本。" && selection.Settings == settings &&
                selection.Settings.VoiceName == "测试音色" && settings.Rate == -2 && settings.Volume == 61,
                "选区内容或设置未正确传入引擎");

            var rejected = new[]
            {
                narrator.ReadSelectionAsync("模拟远端指令", NarrationSelectionSource.Remote, NarrationPrivacy.ReviewedNonSensitive),
                narrator.ReadSelectionAsync("模拟未选文本", NarrationSelectionSource.Unselected, NarrationPrivacy.ReviewedNonSensitive),
                narrator.ReadSelectionAsync("未知来源", NarrationSelectionSource.Unknown, NarrationPrivacy.ReviewedNonSensitive),
                narrator.ReadSelectionAsync("模拟私密文本", NarrationSelectionSource.LocalReadAction, NarrationPrivacy.Sensitive),
                narrator.ReadSelectionAsync("未审核文本", NarrationSelectionSource.LocalReadAction, NarrationPrivacy.Unknown),
                narrator.ReadSelectionAsync("未知隐私分类", NarrationSelectionSource.LocalReadAction, (NarrationPrivacy)99),
                Read(narrator, null), Read(narrator, "  \t\r\n"), Read(narrator, "文字\0"), Read(narrator, "\ud83d"),
                Read(narrator, new string('文', Narrator.MaximumSelectionLength + 1)),
                narrator.AnnounceStageAsync((NarrationStage)0), narrator.ReadGuideAsync((NarrationGuide)99)
            };
            Require(rejected.All(task => Wait(task, "拒绝结果") == NarrationResult.Rejected), "无效内容进入队列");
            Require(!read.IsCompleted && selection.Cancels == 0 && fixture.OpenCount == 1, "拒绝请求影响了当前朗读");
            selection.Complete();
            Require(Wait(read, "朗读结果") == NarrationResult.Completed && selection.Disposals == 1, "朗读完成后未释放");

            var announcement = narrator.AnnounceStageAsync(NarrationStage.WaitingForConfirmation);
            Wait(stage.Started.Task, "阶段开始");
            Require(stage.Text == "请检查并确认下一步。" && stage.Settings == NarrationSettings.Default, "阶段文案或默认设置错误");
            stage.Complete();
            Require(Wait(announcement, "阶段结果") == NarrationResult.Completed, "阶段未完成");

            var guidance = narrator.ReadGuideAsync(NarrationGuide.SelectTarget);
            Wait(guide.Started.Task, "引导开始");
            Require(guide.Text == "请先选择要操作的窗口。", "引导文案错误");
            guide.Complete();
            Require(Wait(guidance, "引导结果") == NarrationResult.Completed, "引导未完成");
        }

        var voices = new[]
        {
            new NarrationVoice("英文乙", "en-GB"), new NarrationVoice("中文乙", "zh-TW"),
            new NarrationVoice("其他", "fr-FR"), new NarrationVoice("英文甲", "en-US"), new NarrationVoice("中文甲", "zh-CN")
        };
        Require(VoiceNames(voices, "不可用") == "中文甲,中文乙,英文甲,英文乙", "自动音色顺序错误");
        Require(VoiceNames(voices, "其他") == "其他,中文甲,中文乙,英文甲,英文乙", "指定音色未优先");
        Require(VoiceNames(voices.Where(voice => !voice.CultureName.StartsWith("zh", StringComparison.Ordinal)), null) ==
            "英文甲,英文乙", "英语回退顺序错误");
        Require(VoiceNames(voices.Where(voice => voice.CultureName == "fr-FR"), null) == "", "自动选择了未指定的其他语言");
        ThrowsRange(() => new NarrationSettings(rate: -11));
        ThrowsRange(() => new NarrationSettings(rate: 11));
        ThrowsRange(() => new NarrationSettings(volume: -1));
        ThrowsRange(() => new NarrationSettings(volume: 101));
        Console.WriteLine("通过：来源与隐私门控、固定文案、设置范围、音色排序");
    }

    private static void CheckLatestAndWindowOwnership()
    {
        var disposed = Signal();
        var first = new Probe { BeforeDispose = disposed.Task };
        var newest = new Probe();
        var restarted = new Probe();
        var fixture = new Fixture(first, newest, restarted);
        using (var a = fixture.Open())
        using (var b = fixture.Open())
        using (var c = fixture.Open())
        {
            var active = Read(a, "窗口甲的文字");
            Wait(first.Started.Task, "窗口甲开始");
            try
            {
                var old = Read(b, "窗口乙较早的文字");
                Wait(first.Disposing.Task, "旧引擎开始清理");

                var superseded = new Task<NarrationResult>[32];
                Parallel.For(0, superseded.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
                {
                    superseded[i] = (i % 2 == 0 ? b : c).AnnounceStageAsync(NarrationStage.Running);
                });
                var latest = Read(c, "窗口丙最新的文字");
                var closingA = a.CloseAsync();
                Wait(b.CloseAsync(), "关闭窗口乙");

                Require(Wait(old, "旧待播结果") == NarrationResult.Interrupted &&
                    superseded.All(task => Wait(task, "并发待播结果") == NarrationResult.Interrupted), "过时请求仍在排队");
                Require(!latest.IsCompleted && !closingA.IsCompleted && !active.IsCompleted && fixture.OpenCount == 1 && first.Cancels == 1,
                    "清理前推进了新请求或关闭提前返回");

                disposed.TrySetResult(true);
                Wait(closingA, "窗口甲释放");
                Require(Wait(active, "被打断的朗读") == NarrationResult.Interrupted, "被打断的朗读结果错误");
                Wait(newest.Started.Task, "窗口丙开始");
                first.Complete(); // 旧引擎延迟回调。
                Wait(a.StopAsync(), "已关闭的窗口停止");
                Require(newest.Text == "窗口丙最新的文字" && first.Disposals == 1 && !latest.IsCompleted && newest.Cancels == 0,
                    "窗口间停止串扰或旧回调结束了新朗读");

                Wait(c.StopAsync(), "停止窗口丙");
                Require(Wait(latest, "停止结果") == NarrationResult.Interrupted && newest.Cancels == 1 && newest.Disposals == 1,
                    "停止未取消并释放当前引擎");
                var next = Read(c, "停止后重新朗读");
                Wait(restarted.Started.Task, "重新开始");
                restarted.Complete();
                Require(Wait(next, "重新朗读结果") == NarrationResult.Completed, "停止后无法再次朗读");
            }
            finally { disposed.TrySetResult(true); }
        }
        Console.WriteLine("通过：并发只保留最新请求、窗口互斥、停止和释放、延迟回调隔离");
    }

    private static void CheckCloseDuringPrepare()
    {
        var prepared = Signal();
        var slow = new Probe { BeforePrepared = prepared.Task };
        var other = new Probe();
        var fixture = new Fixture(slow, other);
        using (var a = fixture.Open())
        using (var b = fixture.Open())
        {
            var preparing = Read(a, "还在初始化");
            Wait(slow.Preparing.Task, "初始化开始");
            try
            {
                var old = Read(a, "来不及朗读");
                a.Dispose();
                var closed = a.CloseAsync();
                Require(!closed.IsCompleted && Wait(old, "关闭前的待播") == NarrationResult.Interrupted,
                    "关闭未清空待播请求或未等待引擎释放");
                Require(Wait(Read(a, "关闭后的新请求"), "关闭后的结果") == NarrationResult.Closed, "关闭后接收了新请求");

                var next = Read(b, "另一个窗口");
                prepared.TrySetResult(true);
                Wait(closed, "关闭完成");
                Require(Wait(preparing, "初始化中的请求") == NarrationResult.Interrupted &&
                    !slow.Started.Task.IsCompleted && slow.Disposals == 1, "已经关闭的请求启动了朗读");
                Wait(other.Started.Task, "第二窗口开始");
                other.Complete();
                Require(Wait(next, "第二窗口结果") == NarrationResult.Completed, "关闭妨碍了其他窗口");
            }
            finally { prepared.TrySetResult(true); }
        }
        Console.WriteLine("通过：初始化期间可非阻塞关闭，尚未开始的朗读作废");
    }

    private static void CheckEngineFailureAndRecovery()
    {
        var missing = new Probe { CanSpeak = false };
        var failed = new Probe { FailOnSpeak = true };
        var recovered = new Probe { CompleteSynchronously = true };
        var fixture = new Fixture(missing, failed, recovered);
        using (var narrator = fixture.Open())
        {
            Require(Wait(Read(narrator, "缺少音色"), "缺少音色结果") == NarrationResult.NoVoice && missing.Disposals == 1,
                "缺少音色时结果错误或未释放");
            Require(Wait(Read(narrator, "合成失败"), "合成失败结果") == NarrationResult.Failed && failed.Disposals == 1,
                "引擎失败时结果错误或未释放");
            Require(Wait(Read(narrator, "重新合成"), "恢复结果") == NarrationResult.Completed && recovered.Disposals == 1,
                "失败后未恢复或遗漏同步完成信号");
        }
        Console.WriteLine("通过：音色缺失、引擎异常和同步回调后的恢复");
    }

    private static void CheckWindowsWave()
    {
        var installed = Wait(Narrator.GetInstalledVoicesAsync(), "枚举本机音色");
        var automatic = WindowsNarrationEngine.VoiceOrder(installed, null).FirstOrDefault();
        if (automatic == null)
            throw new InvalidOperationException("本机没有可用的中文或英语合成音色，无法完成真实 WAV 验证。");

        bool chinese = automatic.CultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        const string englishPlain = "<fixture> Read a test sentence as plain text. </fixture>";
        const string chinesePlain = "<fixture> 请朗读这段合成测试文字。 </fixture>";
        var elapsed = Stopwatch.StartNew();
        using (var wave = new MemoryStream())
        using (var narrator = new Narrator(new NarrationCoordinator(() => new WindowsNarrationEngine(wave))))
        {
            var settings = new NarrationSettings("不存在的测试音色", rate: 2, volume: 65);
            var result = Wait(Read(narrator, chinese ? chinesePlain : englishPlain, settings), "本机合成");
            Require(result == NarrationResult.Completed, "本机合成返回 " + result);
            RequireWave(wave.ToArray());
        }
        long firstWaveMs = elapsed.ElapsedMilliseconds;

        var english = WindowsNarrationEngine.VoiceOrder(
            installed.Where(voice => voice.CultureName.StartsWith("en", StringComparison.OrdinalIgnoreCase)), null).FirstOrDefault();
        var specified = english ?? automatic;
        bool specifiedChinese = specified.CultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        using (var interruptedWave = new PausedWave())
        using (var recoveredWave = new MemoryStream())
        {
            int engines = 0;
            var coordinator = new NarrationCoordinator(() => new WindowsNarrationEngine(engines++ == 0 ? interruptedWave : recoveredWave));
            using (var narrator = new Narrator(coordinator))
            {
                var settings = new NarrationSettings(specified.Name, rate: -2, volume: 70);
                string longFixture = string.Concat(Enumerable.Repeat(specifiedChinese ? "这是可中断的合成测试。" : "This speech test can be interrupted. ", 40));
                var playing = Read(narrator, longFixture, settings);
                try
                {
                    Wait(interruptedWave.Writing.Task, "本机引擎写入 WAV");
                    var stopped = narrator.StopAsync();
                    interruptedWave.Resume.TrySetResult(true);
                    Wait(stopped, "本机引擎停止并释放");
                    Require(Wait(playing, "本机中断结果") == NarrationResult.Interrupted, "本机引擎中断结果错误");
                }
                finally { interruptedWave.Resume.TrySetResult(true); }

                Require(Wait(Read(narrator, specifiedChinese ? "再次合成测试。" : "Speech after cancellation.", settings), "恢复本机合成") ==
                    NarrationResult.Completed, "取消后无法再次合成");
                RequireWave(recoveredWave.ToArray());
            }
        }
        Console.WriteLine("通过：System.Speech 内存 WAV、" + (chinese ? "中文自动选择" : "英语自动回退") +
            (specifiedChinese ? "、指定中文音色" : "、指定英语音色") + "、中断与恢复。首段内存合成 " + firstWaveMs + " 毫秒");
    }

    private static void RequireWave(byte[] data)
    {
        using (var reader = new BinaryReader(new MemoryStream(data), Encoding.ASCII))
        {
            Require(data.Length > 44 && new string(reader.ReadChars(4)) == "RIFF" && reader.ReadUInt32() == data.Length - 8 &&
                new string(reader.ReadChars(4)) == "WAVE", "WAV 文件头未正确写入");
            while (reader.BaseStream.Position + 8 <= data.Length)
            {
                string chunk = new string(reader.ReadChars(4));
                int size = reader.ReadInt32();
                long start = reader.BaseStream.Position;
                Require(size >= 0 && start + size <= data.Length, "WAV 数据块不完整");
                if (chunk == "data")
                {
                    Require(size > 0 && reader.ReadBytes(size).Any(value => value != 0), "WAV 音频数据为空或全零");
                    return;
                }
                reader.BaseStream.Position = start + size + (size & 1);
            }
            throw new InvalidOperationException("WAV 缺少音频数据块。");
        }
    }

    private static Task<NarrationResult> Read(Narrator narrator, string text, NarrationSettings settings = null) =>
        narrator.ReadSelectionAsync(text, NarrationSelectionSource.LocalReadAction, NarrationPrivacy.ReviewedNonSensitive, settings);

    private static string VoiceNames(IEnumerable<NarrationVoice> voices, string preferred) =>
        string.Join(",", WindowsNarrationEngine.VoiceOrder(voices, preferred).Select(voice => voice.Name));

    private static void ThrowsRange(Action action)
    {
        try
        {
            action();
        }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException("缺少设置范围校验。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static TaskCompletionSource<bool> Signal() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Wait(Task task, string operation)
    {
        Require(task.Wait(Timeout), operation + "超时");
        task.GetAwaiter().GetResult();
    }

    private static T Wait<T>(Task<T> task, string operation)
    {
        Wait((Task)task, operation);
        return task.GetAwaiter().GetResult();
    }

    private sealed class Fixture
    {
        private readonly NarrationCoordinator coordinator;
        private int opens;
        internal int OpenCount => Volatile.Read(ref opens);

        internal Fixture(params Probe[] probes)
        {
            coordinator = new NarrationCoordinator(() => probes[Interlocked.Increment(ref opens) - 1]);
        }

        internal Narrator Open() => new Narrator(coordinator);
    }

    private sealed class Probe : INarrationEngine
    {
        internal readonly TaskCompletionSource<bool> Preparing = Signal();
        internal readonly TaskCompletionSource<bool> Started = Signal();
        internal readonly TaskCompletionSource<bool> Disposing = Signal();
        internal Task BeforePrepared = Task.CompletedTask;
        internal Task BeforeDispose = Task.CompletedTask;
        internal string Text;
        internal NarrationSettings Settings;
        internal bool CanSpeak = true;
        internal bool FailOnSpeak;
        internal bool CompleteSynchronously;
        private int cancels, disposals;
        internal int Cancels => Volatile.Read(ref cancels);
        internal int Disposals => Volatile.Read(ref disposals);
        private Action<NarrationResult> complete;

        public bool Prepare(NarrationSettings settings)
        {
            Settings = settings;
            Preparing.TrySetResult(true);
            Wait(BeforePrepared, "测试引擎初始化");
            return CanSpeak;
        }

        public void Speak(string text, Action<NarrationResult> completed)
        {
            if (FailOnSpeak)
                throw new InvalidOperationException("模拟引擎异常");
            Text = text;
            complete = completed;
            Started.TrySetResult(true);
            if (CompleteSynchronously)
                Complete();
        }

        internal void Complete() => complete(NarrationResult.Completed);
        public void Cancel() => Interlocked.Increment(ref cancels);

        public void Dispose()
        {
            Disposing.TrySetResult(true);
            Wait(BeforeDispose, "测试引擎清理");
            Interlocked.Increment(ref disposals);
        }
    }

    private sealed class PausedWave : MemoryStream
    {
        internal readonly TaskCompletionSource<bool> Writing = Signal();
        internal readonly TaskCompletionSource<bool> Resume = Signal();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count >= 256 && Writing.TrySetResult(true))
                Wait(Resume.Task, "释放测试 WAV 写入");
            base.Write(buffer, offset, count);
        }
    }
}
