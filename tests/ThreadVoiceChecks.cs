using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

internal static class ThreadVoiceChecks
{
    private const string PackVariable = "RCEASYCONTROL_THREAD_VOICE_PACK";
    private const string MappingVariable = "RCEASYCONTROL_THREAD_VOICE_MAPPING";
    private const string ThreadsVariable = "RCEASYCONTROL_THREAD_VOICE_THREADS";
    private const double MiB = 1024 * 1024;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly (string Id, string Text)[] Corpus =
    {
        ("query", "点击查询"),
        ("destination", "在目的地输入上海"),
        ("help", "点击帮助"),
        ("compound", "在目的地输入上海，然后点击查询")
    };
    private static readonly int[][] ThreeOrders =
    {
        new[] { 1, 2, 3 }, new[] { 2, 3, 1 }, new[] { 3, 1, 2 },
        new[] { 3, 2, 1 }, new[] { 2, 1, 3 }, new[] { 1, 3, 2 }
    };

    [DllImport("kernel32.dll")]
    private static extern bool SetDefaultDllDirectories(uint flags);

    [STAThread]
    public static int Main(string[] args)
    {
        if (!SetDefaultDllDirectories(0x00000800 | 0x00000200))
            return 2;
        try
        {
            if (args.Length == 1 && args[0] == "--streaming-worker")
                return RunWorker();
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length != 4 || !Directory.Exists(args[0]) || !Directory.Exists(args[1]) ||
                !int.TryParse(args[2], NumberStyles.None, Invariant, out int pairs) || pairs < 1 || pairs > 6 ||
                (args[3] != "1,2" && args[3] != "1,2,3"))
            {
                Console.Error.WriteLine("用法：ThreadVoiceChecks 已解包语音包目录 已有输出目录 配对轮数 1,2或1,2,3");
                return 2;
            }

            Run(Path.GetFullPath(args[0]), Path.GetFullPath(args[1]), pairs, args[3] == "1,2,3")
                .GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("线程测试未完成（{0}，{1:X8}）。", error.GetType().Name, error.HResult);
            return 1;
        }
    }

    private static int RunWorker()
    {
        using (var self = Process.GetCurrentProcess())
        using (var map = MemoryMappedFile.OpenExisting(Environment.GetEnvironmentVariable(MappingVariable)))
        using (var view = map.CreateViewAccessor(0, 2 * sizeof(int)))
        {
            if (self.PriorityClass != ProcessPriorityClass.BelowNormal ||
                !int.TryParse(Environment.GetEnvironmentVariable(ThreadsVariable), out int threads))
                return 2;
            view.Write(0, self.Id);
            view.Write(sizeof(int), threads);
            return StreamingWorker.Run(Environment.GetEnvironmentVariable(PackVariable), threads);
        }
    }

    private static async Task Run(string pack, string output, int pairs, bool includeThree)
    {
        using (var parent = Process.GetCurrentProcess())
        using (var csv = CreateCsv(Path.Combine(output, "trials.csv")))
        using (var idle = CreateCsv(Path.Combine(output, "idle.csv")))
        {
            parent.PriorityClass = ProcessPriorityClass.BelowNormal;
            Environment.SetEnvironmentVariable(PackVariable, pack);
            var clips = CreateFixtures();
            Row(csv, "pair", "epoch", "threads", "position", "case_id", "gap_ms", "pcm_sha256", "speech_ms",
                "pcm_ms", "source_bytes_read", "padding_bytes_read", "expected", "transcript", "text_match", "script_match",
                "onset_to_first_preview_ms", "preview_before_release", "release_lag_ms", "release_to_input_finish_ms",
                "release_to_final_ms", "release_to_script_ms", "active_wall_ms", "group_cpu_ms", "parent_cpu_ms",
                "worker_cpu_ms", "cooldown_wall_ms", "cooldown_group_cpu_ms", "cooldown_parent_cpu_ms",
                "cooldown_worker_cpu_ms", "group_working_mib_before", "group_working_mib_after",
                "group_private_mib_before", "group_private_mib_after");
            Row(idle, "pair", "epoch", "threads", "phase", "wall_ms", "group_cpu_ms", "parent_cpu_ms", "worker_cpu_ms",
                "group_cpu_one_core_pct", "group_working_mib", "group_private_mib");

            int epoch = 0;
            for (int pair = 1; pair <= pairs; pair++)
            {
                int[] order = includeThree ? ThreeOrders[pair - 1] : pair % 2 == 1 ? new[] { 1, 2 } : new[] { 2, 1 };
                Fixture[] trials = Shuffle(clips, pair);
                foreach (int threads in order)
                    await RunEpoch(parent, csv, idle, pair, ++epoch, threads, trials).ConfigureAwait(false);
            }
        }
    }

    private sealed class Fixture
    {
        internal string Id, Expected, Script, Hash;
        internal byte[] Pcm;
        internal int Gap, Onset;
        internal double SpeechMs;
    }

    private static Fixture[] CreateFixtures()
    {
        var fixtures = new List<Fixture>();
        using (var sha = SHA256.Create())
        {
            foreach (var entry in Corpus)
            {
                byte[] source = VoiceChecks.SynthesizePcm("zh-CN", entry.Text);
                if (source == null)
                {
                    Console.Error.WriteLine("缺少启用的 zh-CN 桌面合成语音。");
                    throw new InvalidDataException();
                }
                if (!Spoken.TryConvert(entry.Text, out string script))
                {
                    Console.Error.WriteLine("固定用例 {0} 无法转换成草稿。", entry.Id);
                    throw new InvalidDataException();
                }
                foreach (int gap in new[] { 100, 850 })
                {
                    var (pcm, onset, duration) = VoiceLatency.Prepare(source, gap);
                    fixtures.Add(new Fixture
                    {
                        Id = entry.Id,
                        Expected = entry.Text,
                        Script = script,
                        Gap = gap,
                        Pcm = pcm,
                        Onset = onset,
                        SpeechMs = duration,
                        Hash = BitConverter.ToString(sha.ComputeHash(pcm)).Replace("-", "")
                    });
                }
            }
        }
        return fixtures.ToArray();
    }

    private static Fixture[] Shuffle(Fixture[] source, int pair)
    {
        var order = (Fixture[])source.Clone();
        var random = new Random(12027 + pair);
        for (int i = order.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }
        return order;
    }

    private static async Task RunEpoch(Process parent, TextWriter csv, TextWriter idle, int pair, int epoch,
        int threads, Fixture[] trials)
    {
        string name = @"Local\RCEasyControlVoiceBench-" + Guid.NewGuid().ToString("N");
        using (var map = MemoryMappedFile.CreateNew(name, 2 * sizeof(int)))
        using (var view = map.CreateViewAccessor(0, 2 * sizeof(int)))
        {
            Environment.SetEnvironmentVariable(MappingVariable, name);
            Environment.SetEnvironmentVariable(ThreadsVariable, threads.ToString(Invariant));
            try
            {
                await StreamingVoice.WarmAsync().ConfigureAwait(false);
                if (!StreamingVoice.Ready || view.ReadInt32(sizeof(int)) != threads)
                    throw new InvalidOperationException("工作进程没有按指定线程数就绪。");
                using (var worker = Process.GetProcessById(view.ReadInt32(0)))
                {
                    await MeasureVoice(trials.First(f => f.Id == "compound" && f.Gap == 100)).ConfigureAwait(false);
                    // 先在真实语流上跑一次，避免首次解码影响暖态样本。
                    await Task.Delay(500).ConfigureAwait(false);
                    Snapshot after = default;
                    var rows = new List<object[]>(trials.Length);
                    int matches = 0;
                    for (int i = 0; i < trials.Length; i++)
                    {
                        if (!StreamingVoice.Ready || worker.HasExited)
                            throw new InvalidOperationException("暖态测试中途丢失工作进程。");
                        Fixture f = trials[i];
                        Snapshot before = new Snapshot(parent, worker);
                        var result = await MeasureVoice(f).ConfigureAwait(false);
                        after = new Snapshot(parent, worker);
                        await Task.Delay(250).ConfigureAwait(false);
                        Snapshot cooldown = new Snapshot(parent, worker);
                        bool text = TextKey(result.Transcript) == TextKey(f.Expected);
                        bool script = result.Script == f.Script;
                        if (text && script)
                            matches++;
                        double parentCpu = after.ParentCpu - before.ParentCpu;
                        double workerCpu = after.WorkerCpu - before.WorkerCpu;
                        double cooldownParent = cooldown.ParentCpu - after.ParentCpu;
                        double cooldownWorker = cooldown.WorkerCpu - after.WorkerCpu;
                        rows.Add(new object[] { pair, epoch, threads, i + 1, f.Id, f.Gap, f.Hash, f.SpeechMs, f.Pcm.Length / 32.0,
                            result.SourceRead, result.PaddingRead, f.Expected, result.Transcript, text, script,
                            result.FirstPreview, result.PreviewBeforeRelease, result.ReleaseLag, result.ReleaseToFinish,
                            result.ReleaseToText, result.ReleaseToScript, Ms(after.Time - before.Time),
                            parentCpu + workerCpu, parentCpu, workerCpu, Ms(cooldown.Time - after.Time),
                            cooldownParent + cooldownWorker, cooldownParent, cooldownWorker,
                            before.GroupWorking, after.GroupWorking, before.GroupPrivate, after.GroupPrivate });
                    }

                    await Task.Delay(750).ConfigureAwait(false);
                    Snapshot settled = new Snapshot(parent, worker);
                    await Task.Delay(8000).ConfigureAwait(false);
                    Snapshot end = new Snapshot(parent, worker);
                    WriteIdle(idle, pair, epoch, threads, "post_release", after, settled);
                    WriteIdle(idle, pair, epoch, threads, "warm_idle", settled, end);
                    if (!StreamingVoice.Ready || worker.HasExited || view.ReadInt32(0) != worker.Id)
                        throw new InvalidOperationException("测量间的语音工作进程发生变化。");
                    foreach (object[] row in rows)
                        Row(csv, row);
                    Console.WriteLine("配对 {0}，{1} 线程，文字与草稿均符合预期 {2}/{3}。",
                        pair, threads, matches, trials.Length);
                }
            }
            finally
            {
                // 退出完上一组的独立工作进程后才允许下一组加载模型。
                await StreamingVoice.ReleaseAsync().ConfigureAwait(false);
                Environment.SetEnvironmentVariable(MappingVariable, null);
                Environment.SetEnvironmentVariable(ThreadsVariable, null);
            }
        }
    }

    private static async Task<VoiceLatency.Observation> MeasureVoice(Fixture fixture)
    {
        var result = new VoiceLatency.Observation();
        await VoiceLatency.Measure(result, true, fixture.Pcm, fixture.Onset, true, useMeter: true)
            .ConfigureAwait(false);
        if (result.SourceRead != fixture.Pcm.Length || !(result.ReleaseToFinish >= 0) ||
            !(result.ReleaseToText >= result.ReleaseToFinish) || !(result.ReleaseLag >= 0))
        {
            Console.Error.WriteLine("用例 {0}/{1} ms 的松键顺序或 PCM 读取量异常。", fixture.Id, fixture.Gap);
            throw new InvalidDataException();
        }
        return result;
    }

    private readonly struct Snapshot
    {
        internal readonly long Time;
        internal readonly double ParentCpu, WorkerCpu, GroupWorking, GroupPrivate;

        internal Snapshot(Process parent, Process worker)
        {
            Time = Stopwatch.GetTimestamp();
            ParentCpu = parent.TotalProcessorTime.TotalMilliseconds;
            WorkerCpu = worker.TotalProcessorTime.TotalMilliseconds;
            parent.Refresh();
            worker.Refresh();
            GroupWorking = (parent.WorkingSet64 + worker.WorkingSet64) / MiB;
            GroupPrivate = (parent.PrivateMemorySize64 + worker.PrivateMemorySize64) / MiB;
        }
    }

    private static void WriteIdle(TextWriter writer, int pair, int epoch, int threads, string phase,
        Snapshot before, Snapshot after)
    {
        double parent = after.ParentCpu - before.ParentCpu, worker = after.WorkerCpu - before.WorkerCpu;
        double wall = Ms(after.Time - before.Time);
        Row(writer, pair, epoch, threads, phase, wall, parent + worker, parent, worker, 100 * (parent + worker) / wall,
            after.GroupWorking, after.GroupPrivate);
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static string TextKey(string text) =>
        string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)));

    private static StreamWriter CreateCsv(string path) =>
        new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true))
        {
            AutoFlush = true
        };

    private static void Row(TextWriter writer, params object[] fields) => writer.WriteLine(string.Join(",", fields.Select(
        field => "\"" + (field is double number ? number.ToString("F3", Invariant) :
            Convert.ToString(field, Invariant) ?? "").Replace("\"", "\"\"") + "\"")));
}
