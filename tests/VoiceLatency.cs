using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class VoiceLatency
{
    private const string Culture = "zh-CN", PackVariable = "RCEASYCONTROL_VOICE_LATENCY_PACK";
    private const int BytesPerMs = PilotVoice.HoldAudioInput.BytesPerSecond / 1000;
    private const int MaxPcmBytes = 12 * 1000 * BytesPerMs;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly Encoding CsvEncoding = new UTF8Encoding(true);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static readonly View Fixture = new View
    {
        items = new List<Item>
        {
            new Item { id = 1, name = "查询", op = "press" },
            new Item { id = 2, name = "目的地", op = "set" },
            new Item { id = 3, name = "直达", op = "select" }
        }
    };
    private static readonly (string Id, string Words, string Script, int Target, string Operation, string Value)[] Cases =
    {
        ("query", "点击查询", "点击 查询", 1, "press", ""),
        ("destination", "在目的地输入上海", "在 「目的地」 输入 上海", 2, "set", "上海"),
        ("direct", "选择直达", "选择 直达", 3, "select", "")
    };

    [DllImport("kernel32.dll")]
    private static extern bool SetDefaultDllDirectories(uint flags);

    [STAThread]
    public static int Main(string[] args)
    {
        if (!SetDefaultDllDirectories(0x00000800 | 0x00000200))
            return 2;
        if (args.Length == 1 && args[0] == "--streaming-worker")
            return StreamingWorker.Run(Environment.GetEnvironmentVariable(PackVariable));
        if (args.Length == 3 && args[0] == "--probe")
            return Probe(args[1] == "enhanced", args[2] == "warm");

        Console.OutputEncoding = Utf8;
        if (args.Length == 0 || args.SequenceEqual(new[] { "--help" }))
        {
            Console.WriteLine("VoiceLatency --csv 输出.csv [--pack 已解包目录] [--backend windows|enhanced|both]");
            Console.WriteLine("             [--gaps 100,850] [--rates 0] [--repeat 1]");
            return 0;
        }
        try
        {
            return Run(args);
        }
        catch (ArgumentException)
        {
            Console.Error.WriteLine("参数无效。请用 --help 查看格式，并提供已有的输出目录和新的 CSV 文件名。");
            return 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("测试未完成（{0}）。", ErrorCode(error));
            return 2;
        }
    }

    private static int Run(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        if (args.Length % 2 != 0)
            throw new ArgumentException();
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!new[] { "--csv", "--pack", "--backend", "--gaps", "--rates", "--repeat" }.Contains(args[i]))
                throw new ArgumentException();
            options.Add(args[i], args[i + 1]);
        }
        if (!options.TryGetValue("--csv", out string csv) ||
            !string.Equals(Path.GetExtension(csv), ".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException();
        csv = Path.GetFullPath(csv);
        string summary = Path.ChangeExtension(csv, ".summary.csv");
        if (!Directory.Exists(Path.GetDirectoryName(csv)) || File.Exists(csv) || File.Exists(summary))
            throw new ArgumentException();
        string pack = options.ContainsKey("--pack") ? Path.GetFullPath(options["--pack"]) : null;
        string backend = options.ContainsKey("--backend") ? options["--backend"] : pack == null ? "windows" : "both";
        if (backend != "windows" && backend != "enhanced" && backend != "both")
            throw new ArgumentException();
        var backends = new List<string>();
        if (backend != "enhanced")
            backends.Add("windows");
        if (backend != "windows")
            backends.Add("enhanced");
        if (backends.Contains("enhanced") && !Directory.Exists(pack))
            throw new ArgumentException();
        bool windowsMissing = backends.Contains("windows") && !PilotVoice.Languages().Contains(Culture);
        if (windowsMissing)
        {
            Console.Error.WriteLine("缺少 zh-CN Windows 桌面识别器，跳过 Windows 组。");
            backends.Remove("windows");
        }
        if (backends.Count == 0)
            return 2;
        int[] gaps = Numbers(options, "--gaps", "100,850", 40, 3000);
        int[] rates = Numbers(options, "--rates", "0", -4, 4);
        int repeat = Numbers(options, "--repeat", "1", 1, 30).Single();

        var waveforms = Synthesize(rates);
        if (waveforms == null)
        {
            Console.Error.WriteLine("缺少启用的 zh-CN 桌面合成语音。");
            return 2;
        }
        foreach (var scenario in Cases)
            if (!Spoken.TryConvert(scenario.Words, out string script) ||
                !Matches(script, scenario.Target, scenario.Operation, scenario.Value))
                throw new InvalidOperationException("固定用例与草稿解析器不一致。");

        var trials = new List<Trial>();
        using (var detail = CreateCsv(csv))
        {
            Row(detail, "backend", "start_mode", "gap_ms", "repeat", "case_id", "synth_rate", "expected_words",
                "expected_script", "expected_target_id", "expected_operation", "expected_value", "transcript", "script",
                "outcome", "transcript_matches", "first_hypothesis", "first_preview", "prewarm_ms",
                "press_to_input_ms", "onset_to_first_hypothesis_ms", "hypothesis_before_release",
                "onset_to_first_preview_ms", "preview_before_release", "release_to_input_finish_ms",
                "release_to_transcript_ms", "release_to_editable_ms", "release_to_script_ms",
                "release_lag_ms", "speech_ms", "source_bytes", "source_bytes_read", "padding_bytes_read", "error");
            for (int n = 1; n <= repeat; n++)
                foreach (int rate in rates)
                    foreach (var scenario in Cases)
                        foreach (int gap in gaps)
                        {
                            var clip = Prepare(waveforms[(rate, scenario.Id)], gap);
                            foreach (string engine in backends)
                                foreach (string mode in new[] { "cold", "warm" })
                                {
                                    Observation o = RunProbe(engine, mode, pack, clip.Bytes, clip.Onset);
                                    string outcome = o.Error != null ? "error" : string.IsNullOrWhiteSpace(o.Transcript) ? "no_transcript" :
                                        o.Script == null ? "raw_only" : Matches(o.Script, scenario.Target, scenario.Operation, scenario.Value)
                                            ? "matched" : "wrong_intent";
                                    bool? literal = o.Error == null ? TextKey(o.Transcript) == TextKey(scenario.Words) : (bool?)null;
                                    trials.Add(new Trial(engine, mode, gap, outcome, literal, o));
                                    Row(detail, engine, mode, gap, n, scenario.Id, rate, scenario.Words, scenario.Script, scenario.Target,
                                        scenario.Operation, scenario.Value, o.Transcript, o.Script, outcome, literal, o.Hypothesis,
                                        o.Preview, o.Prewarm, o.PressToInput, o.FirstHypothesis, o.HypothesisBeforeRelease, o.FirstPreview,
                                        o.PreviewBeforeRelease, o.ReleaseToFinish, o.ReleaseToText, o.ReleaseToEditable, o.ReleaseToScript,
                                        o.ReleaseLag, clip.SpeechDuration, clip.Bytes.Length, o.SourceRead, o.PaddingRead, o.Error);
                                    Console.WriteLine("{0} {1} {2} ms {3} {4}", engine, mode, gap, scenario.Id, o.Error ?? outcome);
                                }
                        }
        }
        WriteSummary(summary, trials);
        return windowsMissing || trials.Any(row => row.Outcome == "error") ? 1 : 0;
    }

    private static int[] Numbers(Dictionary<string, string> options, string name, string fallback, int min, int max)
    {
        string value = options.TryGetValue(name, out string option) ? option : fallback;
        return value.Split(',').Select(token =>
        {
            if (!int.TryParse(token, NumberStyles.Integer, Invariant, out int number) || number < min || number > max)
                throw new ArgumentException();
            return number;
        }).Distinct().ToArray();
    }

    private static Dictionary<(int, string), byte[]> Synthesize(int[] rates)
    {
        using (var synth = new SpeechSynthesizer())
        {
            var voice = synth.GetInstalledVoices(CultureInfo.GetCultureInfo(Culture))
                .FirstOrDefault(candidate => candidate.Enabled);
            if (voice == null)
                return null;
            synth.SelectVoice(voice.VoiceInfo.Name);
            var format = new SpeechAudioFormatInfo(PilotVoice.HoldAudioInput.SampleRate,
                AudioBitsPerSample.Sixteen, AudioChannel.Mono);
            var clips = new Dictionary<(int, string), byte[]>();
            foreach (int rate in rates)
            {
                synth.Rate = rate;
                foreach (var scenario in Cases)
                    using (var audio = new MemoryStream())
                    {
                        synth.SetOutputToAudioStream(audio, format);
                        try
                        {
                            synth.Speak(scenario.Words);
                        }
                        finally { synth.SetOutputToNull(); }
                        clips.Add((rate, scenario.Id), audio.ToArray());
                    }
            }
            return clips;
        }
    }

    internal static (byte[] Bytes, int Onset, double SpeechDuration) Prepare(byte[] source, int gap)
    {
        const int frame = 10 * BytesPerMs, guard = 20 * BytesPerMs, lead = 200 * BytesPerMs;
        const int rmsThreshold = 96;
        if (source.Length == 0 || source.Length > MaxPcmBytes || (source.Length & 1) != 0)
            throw new InvalidDataException("要求 16 kHz 单声道 PCM16。");
        int first = -1, last = -1;
        for (int offset = 0; offset < source.Length; offset += frame)
        {
            int end = Math.Min(offset + frame, source.Length);
            long energy = 0;
            for (int i = offset; i < end; i += 2)
            {
                int sample = (short)(source[i] | (source[i + 1] << 8));
                energy += sample * sample;
            }
            if (energy < (long)rmsThreshold * rmsThreshold * ((end - offset) / 2))
                continue;
            if (first < 0)
                first = offset;
            last = end;
        }
        if (first < 0)
            throw new InvalidDataException("合成 PCM 没有语音。");
        int start = Math.Max(first - guard, 0), stop = Math.Min(last + guard, source.Length);
        int onset = lead + first - start;
        byte[] bytes = new byte[lead + last - start + gap * BytesPerMs];
        Buffer.BlockCopy(source, start, bytes, lead, stop - start);
        return (bytes, onset, (last - first) / (double)BytesPerMs);
    }

    // 每个测量样本使用新进程。SAPI 合成和 CSV 写入都在父进程。
    private static Observation RunProbe(string backend, string mode, string pack, byte[] pcm, int onset)
    {
        try
        {
            var options = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--probe " + backend + " " + mode)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8
            };
            if (backend == "enhanced")
                options.EnvironmentVariables[PackVariable] = pack;
            else
                options.EnvironmentVariables.Remove(PackVariable);
            using (Process child = Process.Start(options))
            {
                try
                {
                    Task<string> output = child.StandardOutput.ReadToEndAsync();
                    Task<string> diagnostics = child.StandardError.ReadToEndAsync();
                    using (var input = new BinaryWriter(child.StandardInput.BaseStream))
                    {
                        input.Write(onset);
                        input.Write(pcm.Length);
                        input.Write(pcm);
                    }
                    if (!child.WaitForExit(80000))
                        throw new TimeoutException();
                    if (child.ExitCode != 0)
                        throw new InvalidDataException();
                    diagnostics.GetAwaiter().GetResult();
                    return Json.Deserialize<Observation>(output.GetAwaiter().GetResult()) ?? throw new InvalidDataException();
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        try
                        {
                            child.Kill();
                        }
                        catch (InvalidOperationException) when (child.HasExited) { }
                        child.WaitForExit(2000);
                    }
                }
            }
        }
        catch (Exception error) { return new Observation { Error = "probe/" + ErrorCode(error) }; }
    }

    private static int Probe(bool enhanced, bool warm)
    {
        var result = new Observation();
        string stage = "pcm";
        try
        {
            int onset;
            byte[] pcm;
            using (var reader = new BinaryReader(Console.OpenStandardInput()))
            {
                onset = reader.ReadInt32();
                int length = reader.ReadInt32();
                if (length <= 0 || length > MaxPcmBytes || (length & 1) != 0 || onset < 0 || onset >= length)
                    throw new InvalidDataException();
                pcm = reader.ReadBytes(length);
                if (pcm.Length != length)
                    throw new EndOfStreamException();
            }
            if (warm)
            {
                stage = "prewarm";
                long start = Stopwatch.GetTimestamp();
                if (enhanced)
                    StreamingVoice.WarmAsync().GetAwaiter().GetResult();
                else
                    Measure(new Observation(), false, new byte[200 * BytesPerMs], 0, false).GetAwaiter().GetResult();
                result.Prewarm = Milliseconds(Stopwatch.GetTimestamp() - start);
            }
            stage = "listen";
            if (enhanced && StreamingVoice.Ready != warm)
                throw new InvalidOperationException();
            Measure(result, enhanced, pcm, onset, true).GetAwaiter().GetResult();
        }
        catch (Exception error) { result.Error = stage + "/" + ErrorCode(error); }
        finally { if (enhanced) StreamingVoice.Release(); }

        using (var output = new StreamWriter(Console.OpenStandardOutput(), Utf8))
            output.Write(Json.Serialize(result));
        return 0;
    }

    internal static async Task Measure(Observation o, bool enhanced, byte[] pcm, int onset, bool observe,
        bool useMeter = false)
    {
        using (var input = new PacedInput(pcm))
        using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(40)))
        {
            var hypothesis = new FirstText();
            var preview = new FirstText();
            var hints = SapiCommands.Hints(Fixture.items).Concat(Spoken.Examples).ToArray();
            PilotVoice.IRecognitionSession Open(string language)
            {
                if (enhanced)
                    return new StreamingVoice(() => input);
                var windows = PilotVoice.WindowsRecognition.Open(language,
                    _ => throw new InvalidOperationException("测试只允许使用 PCM 输入。"), () => input);
                if (!observe)
                    return windows;
                try
                {
                    // 只订阅原始事件。应用的预览回调还会收到已确认的短句。
                    var field = typeof(PilotVoice.WindowsRecognition).GetField("engine", BindingFlags.Instance | BindingFlags.NonPublic);
                    var engine = field?.GetValue(windows) as SpeechRecognitionEngine ?? throw new MissingFieldException();
                    engine.SpeechHypothesized += (_, e) => hypothesis.Observe(e.Result.Text);
                    return windows;
                }
                catch { windows.Dispose(); throw; }
            }

            using (var voice = new PilotVoice(Open, TimeSpan.FromSeconds(45)))
            {
                if (useMeter)
                    voice.Meter = new PilotVoice.InputMeter();
                long press = Stopwatch.GetTimestamp();
                Task<string> listen = voice.ListenAsync(enhanced ? StreamingVoice.Language : Culture, cancel.Token,
                    true, observe ? (Action<string>)preview.Observe : null, hints);
                try
                {
                    Task first = await Task.WhenAny(input.Started.Task, listen, Task.Delay(8000)).ConfigureAwait(false);
                    if (first == listen)
                        await listen.ConfigureAwait(false);
                    if (!input.Started.Task.IsCompleted)
                        throw new TimeoutException();
                    long start = await input.Started.Task.ConfigureAwait(false);
                    o.PressToInput = Milliseconds(start - press);
                    long deadline = start + PcmTicks(pcm.Length);
                    await Task.WhenAny(DelayUntil(deadline, cancel.Token), listen).ConfigureAwait(false);
                    if (listen.IsCompleted)
                    {
                        await listen.ConfigureAwait(false);
                        throw new InvalidDataException("模拟松键前识别已结束。");
                    }
                    long release = Stopwatch.GetTimestamp();
                    voice.Finish();
                    o.ReleaseLag = Milliseconds(release - deadline);
                    o.Transcript = await listen.ConfigureAwait(false);
                    o.ReleaseToText = Milliseconds(Stopwatch.GetTimestamp() - release);
                    if (input.Finished == 0 || input.Position < pcm.Length ||
                        input.Position > pcm.Length + PilotVoice.HoldAudioInput.TrailingSilenceBytes)
                        throw new InvalidDataException("识别未完整读取本次音频。");
                    o.ReleaseToFinish = Milliseconds(input.Finished - release);
                    if (o.Transcript.Length != 0)
                    {
                        if (Spoken.TryConvert(o.Transcript, out string script))
                            o.Script = script;
                        o.ReleaseToEditable = Milliseconds(Stopwatch.GetTimestamp() - release);
                        if (o.Script != null)
                            o.ReleaseToScript = o.ReleaseToEditable;
                    }
                    long begins = start + PcmTicks(onset);
                    FirstText actual = enhanced ? preview : hypothesis;
                    o.Hypothesis = actual.Text;
                    o.FirstHypothesis = actual.Time == 0 ? (double?)null : Milliseconds(actual.Time - begins);
                    o.HypothesisBeforeRelease = actual.Time == 0 ? (bool?)null : actual.Time <= release;
                    o.Preview = preview.Text;
                    o.FirstPreview = preview.Time == 0 ? (double?)null : Milliseconds(preview.Time - begins);
                    o.PreviewBeforeRelease = preview.Time == 0 ? (bool?)null : preview.Time <= release;
                }
                finally
                {
                    if (!listen.IsCompleted)
                        cancel.Cancel();
                    o.SourceRead = Math.Min(input.Position, pcm.Length);
                    o.PaddingRead = Math.Max(0, input.Position - pcm.Length);
                }
            }
        }
    }

    private static async Task DelayUntil(long ticks, CancellationToken cancel)
    {
        double left;
        while ((left = Milliseconds(ticks - Stopwatch.GetTimestamp())) > 0)
            await Task.Delay(Math.Max(1, (int)Math.Ceiling(left)), cancel).ConfigureAwait(false);
    }

    private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    private static long PcmTicks(int bytes) => bytes * Stopwatch.Frequency / (1000L * BytesPerMs);

    private sealed class PacedInput : PilotVoice.HoldAudioInput
    {
        private readonly byte[] pcm;
        private readonly object gate = new object();
        private long start, finish;
        private bool aborted;
        internal TaskCompletionSource<long> Started
        {
            get;
        } =
            new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long Finished => Interlocked.Read(ref finish);
        internal PacedInput(byte[] pcm)
        {
            this.pcm = pcm;
        }

        internal override void Start()
        {
            lock (gate)
            {
                start = Stopwatch.GetTimestamp();
                Started.SetResult(start);
                Monitor.PulseAll(gate);
            }
        }

        internal override void Finish()
        {
            lock (gate)
            {
                Interlocked.Exchange(ref finish, Stopwatch.GetTimestamp());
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
            if (count == 0)
                return 0;
            lock (gate)
            {
                int index = checked((int)Position);
                while (!aborted && finish == 0)
                {
                    if (start == 0 || (long)index + count > pcm.Length)
                    {
                        Monitor.Wait(gate);
                        continue;
                    }
                    double wait = Milliseconds(start + PcmTicks(index + count) - Stopwatch.GetTimestamp());
                    if (wait <= 0)
                        break;
                    Monitor.Wait(gate, (int)Math.Ceiling(wait));
                }
                if (aborted)
                    return 0;
                int length = Math.Min(count, pcm.Length + TrailingSilenceBytes - index);
                int source = Math.Min(length, Math.Max(0, pcm.Length - index));
                if (source > 0)
                    Buffer.BlockCopy(pcm, index, buffer, offset, source);
                int padding = length - source;
                Array.Clear(buffer, offset + source, padding);
                MarkPadding(padding);
                return length;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Abort();
            base.Dispose(disposing);
        }
    }

    private sealed class FirstText
    {
        private readonly object gate = new object();
        internal long Time
        {
            get; private set;
        }
        internal string Text
        {
            get; private set;
        }

        internal void Observe(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            long now = Stopwatch.GetTimestamp();
            lock (gate)
            {
                if (Time != 0 && Time <= now)
                    return;
                Time = now;
                Text = text;
            }
        }
    }

    public sealed class Observation
    {
        public string Transcript, Script, Hypothesis, Preview, Error;
        public double? Prewarm, PressToInput, FirstHypothesis, FirstPreview, ReleaseToFinish, ReleaseToText,
            ReleaseToEditable, ReleaseToScript, ReleaseLag;
        public bool? HypothesisBeforeRelease, PreviewBeforeRelease;
        public long SourceRead, PaddingRead;
    }

    private sealed class Trial
    {
        internal readonly string Backend, Mode, Outcome;
        internal readonly int Gap;
        internal readonly bool? TranscriptMatches;
        internal readonly Observation Metrics;

        internal Trial(string backend, string mode, int gap, string outcome, bool? transcriptMatches, Observation metrics)
        {
            Backend = backend;
            Mode = mode;
            Gap = gap;
            Outcome = outcome;
            TranscriptMatches = transcriptMatches;
            Metrics = metrics;
        }
    }

    private static bool Matches(string script, int target, string operation, string value)
    {
        var instructions = Instruction.Compile(script);
        if (instructions.Length != 1 || instructions[0].kind != "control")
            return false;
        try
        {
            Step action = Desktop.Parse(Fixture, instructions[0].source);
            return action.id == target && action.op == operation && action.text == value;
        }
        catch (Exception) { return false; }
    }

    private static string TextKey(string text) => string.Concat((text ?? "").Trim().TrimEnd('。', '！', '!', '.')
        .Where(c => !char.IsWhiteSpace(c)));

    private static string ErrorCode(Exception error) => error.GetType().Name + "/" + error.HResult.ToString("X8", Invariant);

    private static StreamWriter CreateCsv(string path) =>
        new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), CsvEncoding)
        {
            AutoFlush = true
        };

    private static void Row(TextWriter writer, params object[] fields) => writer.WriteLine(string.Join(",", fields.Select(field =>
        "\"" + (field is double number ? number.ToString("F3", Invariant) : Convert.ToString(field, Invariant) ?? "")
            .Replace("\"", "\"\"") + "\"")));

    private static void WriteSummary(string path, List<Trial> trials)
    {
        var metrics = new (string Name, Func<Observation, double?> Value)[]
        {
            ("first_hypothesis", row => row.FirstHypothesis),
            ("first_preview", row => row.FirstPreview),
            ("release_to_script", row => row.ReleaseToScript),
            ("press_to_input", row => row.PressToInput),
            ("prewarm", row => row.Prewarm)
        };
        using (var writer = CreateCsv(path))
        {
            var header = new object[] { "backend", "start_mode", "gap_ms", "attempted", "completed", "matched",
                "wrong_intent", "raw_only", "no_transcript", "errors", "literal_matches", "semantic_success_pct",
                "semantic_success_per_attempt_pct", "hypotheses_before_release", "previews_before_release" };
            var stats = new[] { "_n", "_min_ms", "_p50_ms", "_p90_ms", "_p95_ms", "_max_ms" };
            Row(writer, header.Concat(metrics.SelectMany(metric => stats.Select(suffix => metric.Name + suffix))).ToArray());
            foreach (var group in trials.GroupBy(row => (row.Backend, row.Mode, row.Gap)))
            {
                Trial[] matched = group.Where(row => row.Outcome == "matched").ToArray();
                int errors = group.Count(row => row.Outcome == "error"), completed = group.Count() - errors;
                var fields = new object[] { group.Key.Backend, group.Key.Mode, group.Key.Gap, group.Count(), completed,
                    matched.Length, group.Count(row => row.Outcome == "wrong_intent"), group.Count(row => row.Outcome == "raw_only"),
                    group.Count(row => row.Outcome == "no_transcript"), errors, group.Count(row => row.TranscriptMatches == true),
                    completed == 0 ? (double?)null : 100.0 * matched.Length / completed, 100.0 * matched.Length / group.Count(),
                    group.Count(row => row.Outcome != "error" && row.Metrics.HypothesisBeforeRelease == true),
                    group.Count(row => row.Outcome != "error" && row.Metrics.PreviewBeforeRelease == true) };
                Row(writer, fields.Concat(metrics.SelectMany(metric => Distribution(matched.Select(row => metric.Value(row.Metrics))))).ToArray());
            }
        }
    }

    private static object[] Distribution(IEnumerable<double?> samples)
    {
        double[] values = samples.Where(value => value.HasValue).Select(value => value.Value).OrderBy(value => value).ToArray();
        if (values.Length == 0)
            return new object[] { 0, null, null, null, null, null };
        double Percentile(double p)
        {
            return values[Math.Max(0, (int)Math.Ceiling(values.Length * p) - 1)];
        }
        return new object[] { values.Length, values[0], Percentile(.50), Percentile(.90), Percentile(.95), values.Last() };
    }
}
