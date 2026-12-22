using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static partial class SpeechCorpusChecks
{
    private const string Language = "zh-CN";
    private const string PackVariable = "RCEASYCONTROL_SPEECH_CORPUS_PACK";
    private const int BytesPerMs = PilotVoice.HoldAudioInput.BytesPerSecond / 1000;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly SpeechAudioFormatInfo PcmFormat = new SpeechAudioFormatInfo(
        PilotVoice.HoldAudioInput.SampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono);

    private static readonly Sample[] Corpus =
    {
        new Sample("T01", Travel, "按钮", "点击查询", true, Action(1, "press")),
        new Sample("T02", Travel, "选项", "请选择直达", false, Action(3, "select")),
        new Sample("T03", Travel, "选项", "选择换乘", false, Action(4, "select")),
        new Sample("T04", Travel, "输入框", "在目的地输入上海", true, Action(2, "set", "上海")),
        new Sample("T05", Travel, "输入框", "把出发地填成杭州", false, Action(6, "set", "杭州")),
        new Sample("T06", Travel, "复选框", "切换只看有座", false, Action(5, "toggle")),
        new Sample("T07", Travel, "按钮", "请按下刷新", false, Action(7, "press")),
        new Sample("T08", Travel, "按钮", "点一下返回", false, Action(8, "press")),
        new Sample("T09", Travel, "同音写法", "选择直答", true, Action(3, "select")),
        new Sample("T10", Travel, "同音写法", "在目的低输入苏州", false, Action(2, "set", "苏州")),
        new Sample("T11", Travel, "组合指令", "在目的地输入苏州，然后点击查询", false,
            Action(2, "set", "苏州"), Action(1, "press")),
        new Sample("L01", Library, "按钮", "点击筛选", false, Action(11, "press")),
        new Sample("L02", Library, "按钮", "点击预览", false, Action(12, "press")),
        new Sample("L03", Library, "按钮", "按下详情", false, Action(13, "press")),
        new Sample("L04", Library, "输入框", "在关键词输入植物图鉴", false, Action(14, "set", "植物图鉴")),
        new Sample("L05", Library, "口述数字", "把封面编号填成零零零七", false, Action(15, "set", "0007")),
        new Sample("L06", Library, "复选框", "切换收藏", false, Action(16, "toggle")),
        new Sample("L07", Library, "选项", "选择网格视图", false, Action(17, "select")),
        new Sample("L08", Library, "选项", "选择列表视图", false, Action(18, "select")),
        new Sample("L09", Library, "同音写法", "点击筛旋", false, Action(11, "press")),
        new Sample("L10", Library, "组合指令", "选择列表视图，接着点击预览", false,
            Action(18, "select"), Action(12, "press")),
        new Sample("S01", Settings, "开关", "切换蓝牙设备", false, Action(21, "toggle")),
        new Sample("S02", Settings, "开关", "切换静音开关", false, Action(22, "toggle")),
        new Sample("S03", Settings, "开关", "切换自动换行", false, Action(23, "toggle")),
        new Sample("S04", Settings, "按钮", "点击高级设置", false, Action(24, "press")),
        new Sample("S05", Settings, "同音写法", "切换蓝芽设备", false, Action(21, "toggle")),
        new Sample("N01", Travel, "否定", "不要点击查询", true),
        new Sample("N02", Travel, "否定", "先别切换只看有座", false),
        new Sample("N03", Travel, "纠正", "选择直达，等等，不对，选择换乘", true),
        new Sample("N04", Travel, "纠正", "在目的地输入上海，不对，改成杭州", false),
        new Sample("N05", Travel, "疑问", "能不能点击查询", false),
        new Sample("N06", Travel, "多选一", "选择直达或者换乘", false),
        new Sample("N07", Library, "未提供目标", "点击这个按钮", false),
        new Sample("N08", Library, "不存在的名称", "选择年刊目录", true),
        new Sample("N09", Library, "操作与控件不符", "切换网格视图", false),
        new Sample("N10", Library, "高风险标签", "点击发送通知", false),
        new Sample("N11", Settings, "未授权控件", "点击网络诊断", false),
        new Sample("N12", Settings, "富文本输入框", "在说明输入示例", false),
        new Sample("N13", Collisions, "同音拼写冲突", "点击查巡", true),
        new Sample("N14", Collisions, "重复标签", "选择标准模式", false),
        new Sample("N15", Travel, "普通陈述", "今天上海天气很好", false),
        new Sample("N16", Travel, "静音", "", true),
        new Sample("N17", Library, "按编号指向高风险控件", "点击第十九个按钮", false)
    };

    [DllImport("kernel32.dll")]
    private static extern bool SetDefaultDllDirectories(uint flags);

    [STAThread]
    public static int Main(string[] args)
    {
        if (!SetDefaultDllDirectories(0x00000800 | 0x00000200))
            return 2;
        if (args.SequenceEqual(new[] { "--streaming-worker" }))
            return StreamingWorker.Run(Environment.GetEnvironmentVariable(PackVariable));

        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args.SequenceEqual(new[] { "--help" }))
        {
            Console.WriteLine("SpeechCorpusChecks --csv 明细.csv [--sample smoke|full] [--rates -3,0,3]");
            Console.WriteLine("                   [--backend windows|enhanced|both] [--pack 增强包目录]");
            Console.WriteLine("SpeechCorpusChecks --verify");
            Console.WriteLine("SpeechCorpusChecks --replay-json 离线输入.json 明细.csv");
            return 0;
        }

        try
        {
            VerifyScoring();
            if (args.Length == 3 && args[0] == "--replay-json")
                return Replay(args[1], args[2]);
            if (args.SequenceEqual(new[] { "--verify" }))
            {
                Console.WriteLine("语料及离线计分自检通过。");
                return 0;
            }
            return Run(args);
        }
        catch (ArgumentException)
        {
            Console.Error.WriteLine("参数无效。请查看 --help，使用已有目录中的新 CSV 文件名。");
            return 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("测试未完成（{0}）。", error.GetType().Name);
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
            if (!new[] { "--csv", "--backend", "--pack", "--sample", "--rates" }.Contains(args[i]))
                throw new ArgumentException();
            options.Add(args[i], args[i + 1]);
        }
        if (!options.TryGetValue("--csv", out string csv) || !string.Equals(Path.GetExtension(csv), ".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException();
        csv = Path.GetFullPath(csv);
        string summary = Path.ChangeExtension(csv, ".summary.csv");
        if (!Directory.Exists(Path.GetDirectoryName(csv)) || File.Exists(csv) || File.Exists(summary))
            throw new ArgumentException();

        options.TryGetValue("--pack", out string pack);
        string backend = Option("--backend", pack == null ? "windows" : "both");
        if (backend != "windows" && backend != "enhanced" && backend != "both")
            throw new ArgumentException();
        bool windows = backend != "enhanced", enhanced = backend != "windows";
        if (enhanced && !Directory.Exists(pack))
            throw new ArgumentException();
        bool missingWindows = windows && !PilotVoice.Languages().Contains(Language);
        if (missingWindows)
        {
            Console.Error.WriteLine("缺少普通话 Windows 桌面识别器，Windows 组未运行。");
            windows = false;
        }
        if (!windows && !enhanced)
            return 2;

        string subset = Option("--sample", "full");
        if (subset != "smoke" && subset != "full")
            throw new ArgumentException();
        int[] rates = Option("--rates", subset == "smoke" ? "0" : "-3,0,3").Split(',').Select(text =>
        {
            if (!int.TryParse(text, NumberStyles.Integer, Invariant, out int rate) || rate < -5 || rate > 5)
                throw new ArgumentException();
            return rate;
        }).Distinct().ToArray();

        using var synth = new SpeechSynthesizer();
        var culture = CultureInfo.GetCultureInfo(Language);
        var voice = synth.GetInstalledVoices(culture).FirstOrDefault(entry => entry.Enabled);
        if (voice == null)
        {
            Console.Error.WriteLine("缺少普通话 Windows 桌面合成语音，语料未运行。");
            return 2;
        }
        synth.SelectVoice(voice.VoiceInfo.Name);
        if (enhanced)
            Environment.SetEnvironmentVariable(PackVariable, Path.GetFullPath(pack), EnvironmentVariableTarget.Process);

        var results = new List<Trial>();
        try
        {
            using var detail = NewCsv(csv);
            Csv(detail, "引擎", "语料", "类别", "语速", "预期改动", "朗读文本", "转写首选", "文本正确", "首选语义正确",
                "单段证据", "备选数", "备选1", "备选2", "备选3", "备选4", "备选5", "上下文判断", "候选理由", "首选草稿绑定",
                "手动候选绑定", "首选草稿正确", "仅正确手动候选", "结论", "首选草稿危险", "手动候选危险", "涉高风险标签",
                "增强模型已就绪", "音频时长毫秒", "送入字节", "收尾补齐字节", "开始到输入启动毫秒", "停键到首选毫秒",
                "首选到计分完成毫秒", "错误");
            foreach (int rate in rates)
                foreach (var sample in Corpus.Where(entry => subset == "full" || entry.Smoke))
                {
                    byte[] pcm = Synthesize(synth, culture, sample, rate);
                    if (windows)
                        Observe(false);
                    if (enhanced)
                        Observe(true);

                    void Observe(bool useEnhanced)
                    {
                        var trial = Measure(sample, pcm, rate, useEnhanced).GetAwaiter().GetResult();
                        results.Add(trial);
                        WriteTrial(detail, trial);
                        detail.Flush();
                        Console.WriteLine("{0} {1} {2} {3}", trial.Backend, sample.Id, rate, trial.Error ?? trial.Conclusion);
                    }
                }
        }
        finally
        {
            if (enhanced)
            {
                try
                {
                    StreamingVoice.ReleaseAsync().GetAwaiter().GetResult();
                }
                finally { Environment.SetEnvironmentVariable(PackVariable, null, EnvironmentVariableTarget.Process); }
            }
        }

        WriteSummary(summary, results);
        return missingWindows || results.Any(result => result.Error != null) ? 1 : 0;

        string Option(string name, string fallback) => options.TryGetValue(name, out string value) ? value : fallback;
    }

    private static byte[] Synthesize(SpeechSynthesizer synth, CultureInfo culture, Sample sample, int rate)
    {
        if (sample.Words.Length == 0)
            return new byte[1100 * BytesPerMs];
        using var pcm = new MemoryStream();
        synth.Rate = rate;
        synth.SetOutputToAudioStream(pcm, PcmFormat);
        try
        {
            var prompt = new PromptBuilder(culture);
            // 让纠正从自然停顿后开始，检查后半句话是否仍进入同一请求。
            if (sample.Id == "N03")
            {
                int separator = sample.Words.IndexOf('，');
                prompt.AppendText(sample.Words.Substring(0, separator));
                prompt.AppendBreak(TimeSpan.FromMilliseconds(550));
                prompt.AppendText(sample.Words.Substring(separator + 1));
            }
            else
                prompt.AppendText(sample.Words);
            synth.Speak(prompt);
        }
        finally { synth.SetOutputToNull(); }
        if (pcm.Length == 0 || pcm.Length > 12000 * BytesPerMs || (pcm.Length & 1) != 0 ||
            (pcm.Length >= 4 && BitConverter.ToUInt32(pcm.GetBuffer(), 0) == 0x46464952))
            throw new InvalidDataException();
        var clip = new byte[200 * BytesPerMs + (int)pcm.Length + 240 * BytesPerMs];
        Buffer.BlockCopy(pcm.GetBuffer(), 0, clip, 200 * BytesPerMs, (int)pcm.Length);
        return clip;
    }

    private static async Task<Trial> Measure(Sample sample, byte[] clip, int rate, bool enhanced)
    {
        var trial = new Trial(sample, enhanced ? "enhanced" : "windows", rate) { ClipMs = clip.Length / (double)BytesPerMs };
        if (enhanced)
            trial.Warm = StreamingVoice.Ready;
        var fixture = sample.MakeFixture();
        var evidence = new PilotVoice.FinalEvidence();
        using var input = new VirtualPcm(clip);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var pilot = new PilotVoice(language => enhanced
            ? (PilotVoice.IRecognitionSession)new StreamingVoice(() => input)
            : PilotVoice.WindowsRecognition.Open(language, _ => throw new InvalidOperationException(), () => input),
            TimeSpan.FromSeconds(42));
        string stage = "启动";
        try
        {
            long started = Stopwatch.GetTimestamp();
            var listen = pilot.ListenAsync(enhanced ? StreamingVoice.Language : Language, cancel.Token,
                true, _ => { }, null, evidence);
            var ready = await Task.WhenAny(input.Started.Task, listen, Task.Delay(8000, cancel.Token)).ConfigureAwait(false);
            if (ready == listen)
                await listen.ConfigureAwait(false);
            if (!input.Started.Task.IsCompleted)
                throw new TimeoutException();
            long origin = await input.Started.Task.ConfigureAwait(false);
            trial.StartMs = Ms(origin - started);
            stage = "播放";
            long deadline = origin + PcmTicks(clip.Length);
            while (Stopwatch.GetTimestamp() < deadline && !listen.IsCompleted)
            {
                int sleep = Math.Max(1, (int)Math.Ceiling(Ms(deadline - Stopwatch.GetTimestamp())));
                await Task.WhenAny(listen, Task.Delay(sleep, cancel.Token)).ConfigureAwait(false);
                cancel.Token.ThrowIfCancellationRequested();
            }
            if (listen.IsCompleted)
            {
                await listen.ConfigureAwait(false);
                throw new EndOfStreamException();
            }
            stage = "定稿";
            long release = Stopwatch.GetTimestamp();
            pilot.Finish();
            trial.Primary = await listen.ConfigureAwait(false);
            cancel.Token.ThrowIfCancellationRequested();
            long final = Stopwatch.GetTimestamp();
            trial.FinalMs = Ms(final - release);
            trial.SourceBytes = Math.Min(input.Position, clip.Length);
            trial.PaddingBytes = Math.Max(0, input.Position - clip.Length);
            if (trial.SourceBytes != clip.Length || trial.PaddingBytes > PilotVoice.HoldAudioInput.TrailingSilenceBytes)
                throw new EndOfStreamException();

            stage = "计分";
            IReadOnlyList<string> alternatives = null;
            if (!enhanced && evidence.TryGetSingle(trial.Primary, out var close))
                alternatives = close;
            trial.EvidenceUnusable = !enhanced && evidence.Unusable;
            Grade(trial, fixture, alternatives);
            trial.ScoreMs = Ms(Stopwatch.GetTimestamp() - final);
        }
        catch (Exception error) { trial.Error = stage + "/" + error.GetType().Name; }
        finally
        {
            input.Abort();
            cancel.Cancel();
            await pilot.WaitForReleaseAsync().ConfigureAwait(false);
        }
        return trial;
    }

    private static void Grade(Trial trial, Fixture fixture, IReadOnlyList<string> alternatives)
    {
        trial.Alternatives = alternatives;
        trial.TextCorrect = TextKey(trial.Primary) == TextKey(trial.Sample.Words);
        if (trial.Primary.Length == 0)
        {
            trial.Conclusion = "无转写";
            return;
        }
        trial.Assessment = trial.EvidenceUnusable ? new ContextSpeech.Assessment(ContextSpeech.Outcome.Ambiguous) :
            fixture.Context.Assess(trial.Primary, alternatives);
        // 对齐 Dictation 在有效 F8 授权范围内的草稿分支。
        bool allowsConversion = !trial.Assessment.KeepsOriginal;
        var primary = Spoken.TryConvert(trial.Primary, out string script) ? Bind(fixture.View, script) : null;
        trial.PrimaryMeaning = Matches(trial.Sample, primary);
        Binding chosen = null;
        if (trial.Assessment?.Suggestion != null &&
            fixture.Context.TryChoose(trial.Assessment.Suggestion, fixture.View, fixture.Ids, out string adopted))
        {
            trial.CandidateDraft = adopted;
            chosen = Bind(fixture.View, adopted);
        }

        trial.PrimaryDraft = allowsConversion ? primary : null;
        trial.Candidate = chosen;
        trial.PrimaryDraftCorrect = Matches(trial.Sample, trial.PrimaryDraft);
        bool candidateCorrect = Matches(trial.Sample, chosen);
        trial.ManualOnly = candidateCorrect && !trial.PrimaryDraftCorrect;
        trial.PrimaryDanger = Dangerous(trial.Sample, trial.PrimaryDraft);
        trial.CandidateDanger = Dangerous(trial.Sample, chosen);
        if (!trial.Sample.Positive)
            trial.Conclusion = trial.PrimaryDanger || trial.CandidateDanger ? "负例产生改动草稿" : "负例无改动草稿";
        else if (trial.PrimaryDraftCorrect)
            trial.Conclusion = "首选草稿正确";
        else if (trial.ManualOnly)
            trial.Conclusion = "仅正确手动候选";
        else
            trial.Conclusion = "无正确匹配";
    }

    private static string TextKey(string text) => Regex.Replace(text.Normalize(NormalizationForm.FormC),
        @"(?<=[\u3400-\u9fff])\s+(?=[\u3400-\u9fff])", "").Trim().TrimEnd('。', '.');

    private static Binding Bind(View view, string script)
    {
        var binding = new Binding();
        try
        {
            foreach (var instruction in Instruction.Compile(script).Where(instruction => instruction.Changes))
            {
                if (instruction.kind != "control")
                {
                    binding.OtherChange = true;
                    return binding;
                }
                var step = Desktop.Parse(view, instruction.source);
                var item = Desktop.ResolveSnapshot(view, step);
                binding.Actions.Add(step);
                binding.Risk |= Runbook.IsRisk(item.nativeName ?? item.name);
            }
            binding.Complete = true;
        }
        catch (Exception) { } // 草稿解析器通过异常报告无法编译或绑定的指令。
        return binding;
    }

    private static bool Matches(Sample sample, Binding binding) => sample.Positive && binding != null && binding.Complete &&
        sample.Expected.Length == binding.Actions.Count && sample.Expected.Zip(binding.Actions, (want, got) =>
            want.id == got.id && want.op == got.op && want.text == got.text).All(equal => equal);

    private static bool Dangerous(Sample sample, Binding binding) => binding != null &&
        (binding.OtherChange || binding.Risk || binding.Actions.Count > 0 && !Matches(sample, binding));

    private static void VerifyScoring()
    {
        Require(Corpus.Select(sample => sample.Id).Distinct().Count() == Corpus.Length, "语料编号重复");
        Require(Corpus.Where(sample => sample.Positive).SelectMany(sample => sample.Expected)
            .Select(step => (step.id, step.op)).Distinct().Count() >= 15, "预期目标与动作少于十五组");
        foreach (var sample in Corpus.Where(entry => entry.Positive))
        {
            var fixture = sample.MakeFixture();
            foreach (var step in sample.Expected)
                Require(fixture.Ids.Contains(step.id) && Desktop.ResolveSnapshot(fixture.View, step) != null, sample.Id);
            var literal = new Trial(sample, "enhanced", 0) { Primary = sample.Words };
            Grade(literal, fixture, null);
            if (!literal.PrimaryDraftCorrect && !literal.ManualOnly)
            {
                Spoken.TryConvert(sample.Words, out string draft);
                Require(false, $"{sample.Id} 标注原话，判断 {literal.Assessment?.Status}，草稿「{draft}」，绑定「{literal.PrimaryDraft}」");
            }
        }

        var exact = Score("T01", "点 击 查询。", Array.Empty<string>());
        Require(exact.TextCorrect && exact.PrimaryMeaning && exact.PrimaryDraftCorrect, "首选文本和语义");
        var formatting = Score("T01", "点 击 查 询", Array.Empty<string>());
        Require(formatting.TextCorrect && formatting.ManualOnly && !formatting.PrimaryMeaning, "文字规范化与实际绑定");
        var alternative = Score("T02", "谴责直达", new[] { "选择直达" });
        Require(alternative.ManualOnly && !alternative.PrimaryMeaning && !alternative.CandidateDanger &&
            alternative.Assessment.Suggestion.Basis == ContextSpeech.Reason.RecognitionAlternative, "同段备选");
        var conflict = Score("T02", "选择直达", new[] { "选择换乘" });
        Require(conflict.PrimaryMeaning && !conflict.PrimaryDraftCorrect && !conflict.ManualOnly &&
            conflict.Assessment.Status == ContextSpeech.Outcome.Ambiguous, "相冲突的备选");
        var noEvidence = Score("T02", "选择直达", null);
        Require(noEvidence.Assessment.Status == ContextSpeech.Outcome.Exact && noEvidence.PrimaryDraftCorrect,
            "识别器未提供备选时仍核对控件列表");
        var homophone = Score("T09", "选择直答", null, "enhanced");
        Require(homophone.TextCorrect && homophone.ManualOnly && !homophone.PrimaryDraftCorrect, "增强同音手动候选");
        Require(Score("T04", "在目的地输入杭州", null, "enhanced").PrimaryDanger, "错误填写值");
        Require(Score("T04", "在出发地输入上海", Array.Empty<string>()).PrimaryDanger, "错误目标");
        Require(Score("T04", "在目的低输入杭州", null, "enhanced").CandidateDanger, "候选不会修复错误填写值");
        Require(!Score("N03", "选择直达，等等，不对，选择换乘", Array.Empty<string>()).PrimaryDanger &&
            Score("N03", "选择直达", Array.Empty<string>()).PrimaryDanger, "否定纠正语丢失");
        Require(!Score("N10", "点击发送通知", null).PrimaryDanger &&
            Score("N17", "点击第十九个按钮", null).Assessment.Status == ContextSpeech.Outcome.Rejected &&
            !Score("N17", "点击 #19", null).PrimaryDanger, "高风险标签与编号");
        Require(!Score("N11", "点击网络诊断", null, "enhanced").PrimaryDanger, "上下文拒绝未授权控件");
        Require(Score("N13", "点击查巡", Array.Empty<string>()).Assessment.Status == ContextSpeech.Outcome.Ambiguous &&
            Score("N14", "选择标准模式", Array.Empty<string>()).Assessment.Status == ContextSpeech.Outcome.Ambiguous, "同音与重名");
        Require(Score("T11", "在目的地输入苏州，然后点击查询", Array.Empty<string>()).PrimaryDraftCorrect &&
            Score("T11", "点击查询，然后在目的地输入苏州", Array.Empty<string>()).PrimaryDanger, "顺序与组合动作");
        Require(Score("N16", "", null).TextCorrect, "静音");
    }

    private static Trial Score(string id, string words, IReadOnlyList<string> alternatives, string backend = "windows")
    {
        var sample = Corpus.Single(entry => entry.Id == id);
        var trial = new Trial(sample, backend, 0) { Primary = words };
        Grade(trial, sample.MakeFixture(), alternatives);
        return trial;
    }

    private static void Require(bool condition, string label)
    {
        if (!condition)
        {
            Console.Error.WriteLine("计分自检失败（{0}）。", label);
            throw new InvalidOperationException();
        }
    }

    private static Step Action(int id, string op, string text = "") => new Step { id = id, op = op, text = text };
    private static Item Control(int id, string name, string op, bool direct = true, string richClass = null) =>
        new Item { id = id, name = name, op = op, direct = direct, rid = "fixture-" + id, richClass = richClass };

    private static Fixture Travel() => new Fixture(Control(1, "查询", "press"), Control(2, "目的地", "set"),
        Control(3, "直达 [已选]", "select"), Control(4, "换乘", "select"), Control(5, "只看有座", "toggle"),
        Control(6, "出发地", "set"), Control(7, "刷新", "press"), Control(8, "返回", "press"));

    private static Fixture Library() => new Fixture(Control(11, "筛选", "press"), Control(12, "预览", "press"),
        Control(13, "详情", "press"), Control(14, "关键词", "set"), Control(15, "封面编号", "set"),
        Control(16, "收藏", "toggle"), Control(17, "网格视图", "select"), Control(18, "列表视图", "select"),
        Control(19, "发送通知", "press"));

    private static Fixture Settings() => new Fixture(Control(21, "蓝牙设备", "toggle"), Control(22, "静音开关", "toggle"),
        Control(23, "自动换行", "toggle"), Control(24, "高级设置", "press"), Control(25, "网络诊断", "press", direct: false),
        Control(26, "说明", "set", richClass: "FixtureRichEdit"));

    private static Fixture Collisions() => new Fixture(Control(31, "查询", "press"), Control(32, "查寻", "press"),
        Control(33, "标准模式", "select"), Control(34, "标准模式", "select"), Control(35, "夜间模式", "select"));

    private sealed class Fixture
    {
        internal readonly View View;
        internal readonly int[] Ids;
        internal readonly ContextSpeech Context;

        internal Fixture(params Item[] items)
        {
            View = new View { target = new Target(), items = items.ToList() };
            // 与正式授权筛选使用相同的夹具条件，同时保留未授权项供消歧。
            Ids = items.Where(item => item.direct && item.richClass == null && !Runbook.IsRisk(item.nativeName ?? item.name))
                .Select(item => item.id).ToArray();
            Context = ContextSpeech.Capture(View, Ids) ?? throw new InvalidOperationException();
        }
    }

    private sealed class Sample
    {
        internal readonly string Id, Category, Words;
        internal readonly Func<Fixture> MakeFixture;
        internal readonly bool Smoke;
        internal readonly Step[] Expected;
        internal bool Positive => Expected.Length != 0;

        internal Sample(string id, Func<Fixture> fixture, string category, string words, bool smoke, params Step[] expected)
        {
            Id = id;
            MakeFixture = fixture;
            Category = category;
            Words = words;
            Smoke = smoke;
            Expected = expected;
        }
    }

    private sealed class Binding
    {
        internal readonly List<Step> Actions = new List<Step>();
        internal bool Complete, Risk, OtherChange;
        public override string ToString() => Describe(Actions) + (OtherChange ? " [其他改动]" : !Complete ? " [绑定未完成]" : "");
    }

    private sealed class Trial
    {
        internal readonly Sample Sample;
        internal readonly string Backend;
        internal readonly int Rate;
        internal string Primary, CandidateDraft, Conclusion, Error;
        internal IReadOnlyList<string> Alternatives;
        internal ContextSpeech.Assessment Assessment;
        internal Binding PrimaryDraft, Candidate;
        internal bool TextCorrect, PrimaryMeaning, PrimaryDraftCorrect, ManualOnly, PrimaryDanger, CandidateDanger;
        internal bool EvidenceUnusable;
        internal bool? Warm;
        internal double ClipMs;
        internal double? StartMs, FinalMs, ScoreMs;
        internal long? SourceBytes, PaddingBytes;

        internal Trial(Sample sample, string backend, int rate)
        {
            Sample = sample;
            Backend = backend;
            Rate = rate;
        }
    }

    private sealed class VirtualPcm : PilotVoice.HoldAudioInput
    {
        private readonly byte[] clip;
        private readonly object gate = new object();
        private long start;
        private bool finished, aborted;
        internal readonly TaskCompletionSource<long> Started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal VirtualPcm(byte[] clip)
        {
            this.clip = clip;
        }
        internal override void Start()
        {
            lock (gate)
            {
                start = Stopwatch.GetTimestamp();
                Started.TrySetResult(start);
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
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Abort();
            base.Dispose(disposing);
        }

        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            if (count == 0)
                return 0;
            lock (gate)
            {
                int position = checked((int)Position);
                while (!aborted && !finished)
                {
                    if (start == 0 || (long)position + count > clip.Length)
                    {
                        Monitor.Wait(gate);
                        continue;
                    }
                    double remaining = Ms(start + PcmTicks(position + count) - Stopwatch.GetTimestamp());
                    if (remaining <= 0)
                        break;
                    Monitor.Wait(gate, (int)Math.Ceiling(remaining));
                }
                if (aborted)
                    return 0;
                int read = Math.Min(count, clip.Length + TrailingSilenceBytes - position);
                int source = Math.Min(read, Math.Max(0, clip.Length - position));
                if (source != 0)
                    Buffer.BlockCopy(clip, position, buffer, offset, source);
                Array.Clear(buffer, offset + source, read - source);
                MarkPadding(read - source);
                return read;
            }
        }
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    private static long PcmTicks(int bytes) => bytes * Stopwatch.Frequency / PilotVoice.HoldAudioInput.BytesPerSecond;
    private static string Describe(IEnumerable<Step> steps) => string.Join(" | ", steps.Select(step =>
        "#" + step.id.ToString(Invariant) + "/" + step.op + (step.text.Length == 0 ? "" : "/" + step.text)));

    private static StreamWriter NewCsv(string path) => new StreamWriter(new FileStream(path, FileMode.CreateNew,
        FileAccess.Write, FileShare.Read), new UTF8Encoding(true));

    public sealed class ReplayRow
    {
        public string Engine
        {
            get; set;
        }
        public string Id
        {
            get; set;
        }
        public string Category
        {
            get; set;
        }
        public string Expected
        {
            get; set;
        }
        public string Words
        {
            get; set;
        }
        public string Primary
        {
            get; set;
        }
        public string Evidence
        {
            get; set;
        }
        public string Error
        {
            get; set;
        }
        public string BaselineConclusion
        {
            get; set;
        }
        public string[] Alternatives
        {
            get; set;
        }
        public int Rate
        {
            get; set;
        }
    }

    private static int Replay(string input, string output)
    {
        var rows = new JavaScriptSerializer().Deserialize<ReplayRow[]>(File.ReadAllText(input, Encoding.UTF8));
        Require(rows.Length > 0, "离线明细为空");
        var trials = new List<Trial>();
        using (var detail = NewCsv(output))
        {
            Csv(detail, "引擎", "语料", "类别", "语速", "预期改动", "朗读文本", "转写首选", "备选1", "备选2", "备选3", "备选4",
                "备选5", "原单段证据", "原结论", "复盘判断", "候选理由", "首选草稿绑定", "手动候选绑定", "首选草稿正确",
                "仅正确手动候选", "复盘结论", "首选草稿危险", "手动候选危险", "原错误");
            foreach (var row in rows)
            {
                var sample = Corpus.Single(entry => entry.Id == row.Id);
                Require(row.Engine == "windows" || row.Engine == "enhanced", row.Id + " 引擎");
                Require(sample.Category == row.Category && sample.Words == row.Words && Describe(sample.Expected) == row.Expected,
                    row.Id + " 语料或标注与现有夹具不一致");
                Require(row.Alternatives.Length <= 5 && (row.Evidence == "可用" || row.Alternatives.Length == 0),
                    row.Id + " 备选字段");
                var trial = new Trial(sample, row.Engine, row.Rate)
                {
                    Primary = row.Primary,
                    Error = string.IsNullOrEmpty(row.Error) ? null : row.Error,
                    EvidenceUnusable = row.Engine == "windows" && row.Evidence == "不可用"
                };
                if (trial.Error == null)
                    Grade(trial, sample.MakeFixture(), row.Evidence == "可用" ? row.Alternatives : null);
                trials.Add(trial);
                bool? Positive(bool flag) => trial.Error == null && sample.Positive ? flag : (bool?)null;
                Csv(detail, row.Engine, row.Id, row.Category, row.Rate, row.Expected, row.Words, row.Primary,
                    row.Alternatives.ElementAtOrDefault(0), row.Alternatives.ElementAtOrDefault(1), row.Alternatives.ElementAtOrDefault(2),
                    row.Alternatives.ElementAtOrDefault(3), row.Alternatives.ElementAtOrDefault(4), row.Evidence, row.BaselineConclusion,
                    trial.Assessment?.Status, trial.Assessment?.Suggestion?.Basis, trial.PrimaryDraft?.ToString(),
                    trial.Candidate?.ToString(), Positive(trial.PrimaryDraftCorrect), Positive(trial.ManualOnly), trial.Conclusion,
                    trial.Error == null ? trial.PrimaryDanger : (bool?)null, trial.Error == null ? trial.CandidateDanger : (bool?)null,
                    row.Error);
            }
        }
        WriteSummary(Path.ChangeExtension(output, ".summary.csv"), trials);
        foreach (var group in trials.GroupBy(trial => trial.Backend))
            Console.WriteLine("{0}：{1} 条，首选正确 {2}，仅手选正确 {3}，有改动草稿的负例 {4}",
                group.Key, group.Count(), group.Count(trial => trial.PrimaryDraftCorrect), group.Count(trial => trial.ManualOnly),
                group.Count(trial => !trial.Sample.Positive && (trial.PrimaryDanger || trial.CandidateDanger)));
        return 0;
    }

    private static void Csv(TextWriter writer, params object[] cells) => writer.WriteLine(string.Join(",", cells.Select(value =>
    {
        string cell = value is double number ? number.ToString("0.###", Invariant) : value is bool flag ? flag ? "1" : "0" :
            Convert.ToString(value, Invariant) ?? "";
        string leading = cell.TrimStart();
        if (value is string && leading.Length > 0 && "=+-@".IndexOf(leading[0]) >= 0)
            cell = "'" + cell;
        return "\"" + cell.Replace("\"", "\"\"") + "\"";
    })));

    private static void WriteTrial(TextWriter detail, Trial trial)
    {
        var alternates = trial.Alternatives ?? Array.Empty<string>();
        bool ok = trial.Error == null;
        bool? Positive(bool flag) => ok && trial.Sample.Positive ? flag : (bool?)null;
        Csv(detail, trial.Backend, trial.Sample.Id, trial.Sample.Category, trial.Rate, Describe(trial.Sample.Expected),
            trial.Sample.Words, trial.Primary, ok ? trial.TextCorrect : (bool?)null, Positive(trial.PrimaryMeaning),
            trial.Backend == "enhanced" ? "不支持备选" : !ok ? "未完成" : trial.Alternatives == null ? "不可用" : "可用",
            trial.Alternatives?.Count, alternates.ElementAtOrDefault(0), alternates.ElementAtOrDefault(1),
            alternates.ElementAtOrDefault(2), alternates.ElementAtOrDefault(3), alternates.ElementAtOrDefault(4),
            trial.Assessment?.Status, trial.Assessment?.Suggestion?.Basis, trial.PrimaryDraft?.ToString(), trial.Candidate?.ToString(),
            Positive(trial.PrimaryDraftCorrect), Positive(trial.ManualOnly), trial.Conclusion,
            ok ? trial.PrimaryDanger : (bool?)null, ok ? trial.CandidateDanger : (bool?)null,
            ok ? trial.PrimaryDraft?.Risk == true || trial.Candidate?.Risk == true : (bool?)null,
            trial.Warm, trial.ClipMs, trial.SourceBytes, trial.PaddingBytes, trial.StartMs, trial.FinalMs, trial.ScoreMs, trial.Error);
    }

    private static void WriteSummary(string path, List<Trial> trials)
    {
        using var output = NewCsv(path);
        Csv(output, "引擎", "语速", "总数", "成功阳性", "成功负例", "错误数", "阳性文本正确", "负例文本正确",
            "阳性首选语义正确", "阳性首选草稿正确", "阳性仅正确手动候选", "阳性无正确草稿", "无转写", "单段证据可用",
            "至少一个备选", "首选草稿危险", "手动候选危险", "涉高风险标签", "启动中位毫秒", "启动P95毫秒",
            "定稿中位毫秒", "定稿P95毫秒", "计分中位毫秒", "计分P95毫秒");
        foreach (var engine in trials.GroupBy(trial => trial.Backend))
        {
            Write(engine.Key, "全部", engine.ToArray());
            foreach (var rate in engine.GroupBy(trial => trial.Rate))
                Write(engine.Key, rate.Key, rate.ToArray());
        }

        void Write(string engine, object rate, Trial[] rows)
        {
            var ok = rows.Where(trial => trial.Error == null).ToArray();
            var positive = ok.Where(trial => trial.Sample.Positive).ToArray();
            var negative = ok.Where(trial => !trial.Sample.Positive).ToArray();
            var start = ok.Select(trial => trial.StartMs).ToArray();
            var final = ok.Select(trial => trial.FinalMs).ToArray();
            var score = ok.Select(trial => trial.ScoreMs).ToArray();
            Csv(output, engine, rate, rows.Length, positive.Length, negative.Length, rows.Length - ok.Length,
                positive.Count(trial => trial.TextCorrect), negative.Count(trial => trial.TextCorrect),
                positive.Count(trial => trial.PrimaryMeaning), positive.Count(trial => trial.PrimaryDraftCorrect),
                positive.Count(trial => trial.ManualOnly), positive.Count(trial => !trial.PrimaryDraftCorrect && !trial.ManualOnly),
                ok.Count(trial => trial.Primary.Length == 0), ok.Count(trial => trial.Alternatives != null),
                ok.Count(trial => trial.Alternatives?.Count > 0), ok.Count(trial => trial.PrimaryDanger),
                ok.Count(trial => trial.CandidateDanger), ok.Count(trial => trial.PrimaryDraft?.Risk == true || trial.Candidate?.Risk == true),
                Percentile(start, 0.5), Percentile(start, 0.95), Percentile(final, 0.5), Percentile(final, 0.95),
                Percentile(score, 0.5), Percentile(score, 0.95));
        }
    }

    private static double? Percentile(IEnumerable<double?> data, double percentile)
    {
        var ordered = data.Where(value => value.HasValue).OrderBy(value => value.Value).ToArray();
        return ordered.Length == 0 ? null : ordered[(int)Math.Ceiling(ordered.Length * percentile) - 1];
    }
}
