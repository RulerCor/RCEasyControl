using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using static OffscreenPanelChecks;

internal static class ChooseVoiceChecks
{
    [STAThread]
    public static int Main(string[] args) => SpeechCorpusChecks.RunChooseVoice(args);
}

internal static partial class SpeechCorpusChecks
{
    private static readonly (string Name, string Operation, bool Enabled)[][] Scenes =
    {
        new[] { ("直达", "select", true), ("换乘", "select", true), ("票价明细", "press", true),
            ("只看有座", "toggle", true), ("停靠站", "press", true) },
        new[] { ("航海模式", "select", true), ("路线预览", "press", true), ("地图图例", "press", true),
            ("地点名称", "set", true), ("重绘画布", "press", true), ("同步图册", "press", false), ("提交申请", "press", true) },
        new[] { ("节拍提示", "toggle", true), ("钢琴采样", "select", true), ("练习标题", "set", true),
            ("播放片段", "press", true) },
        new[] { ("直达", "select", true), ("直答", "select", true), ("换乘", "select", true) }
    };

    private static readonly Utterance[] ChooseCorpus =
    {
        new Utterance("P00", 0, "历史对照", "选择直达", "直达"),
        new Utterance("P01", 0, "选择", "选择换乘", "换乘"),
        new Utterance("P02", 0, "按钮", "点击票价明细", "票价明细"),
        new Utterance("P03", 0, "切换", "切换只看有座", "只看有座"),
        new Utterance("P04", 0, "按钮", "请按下停靠站", "停靠站"),
        new Utterance("P05", 1, "选择", "选择航海模式", "航海模式"),
        new Utterance("P06", 1, "按钮", "点击路线预览", "路线预览"),
        new Utterance("P07", 1, "按钮", "按下地图图例", "地图图例"),
        new Utterance("P08", 1, "填写", "在地点名称输入北海", "地点名称", "北海"),
        new Utterance("P09", 1, "按钮", "点击重绘画布", "重绘画布"),
        new Utterance("P10", 2, "切换", "切换节拍提示", "节拍提示"),
        new Utterance("P11", 2, "选择", "选择钢琴采样", "钢琴采样"),
        new Utterance("P12", 2, "填写", "在练习标题输入节奏练习", "练习标题", "节奏练习"),
        new Utterance("P13", 2, "按钮", "点击播放片段", "播放片段"),
        new Utterance("N20", 0, "否定", "不要选择直达"),
        new Utterance("N21", 0, "改口", "选择直达，等等，不对，选择换乘"),
        new Utterance("N22", 0, "普通陈述", "今天的直达车开得更早"),
        new Utterance("N23", 0, "疑问", "能不能切换只看有座"),
        new Utterance("N24", 0, "近音普通话语", "谴责直达"),
        new Utterance("N25", 1, "高风险标签", "按下提交申请"),
        new Utterance("N26", 1, "目标不存在", "选择云端航线"),
        new Utterance("N27", 1, "动作不匹配", "点击航海模式"),
        new Utterance("N28", 1, "控件已禁用", "点击同步图册"),
        new Utterance("N29", 2, "假设及否定", "如果太吵就不要切换节拍提示"),
        new Utterance("N30", 2, "普通陈述", "钢琴采样听起来很自然"),
        new Utterance("N31", 2, "静音", ""),
        new Utterance("N32", 3, "同音控件冲突", "选择直达"),
        new Utterance("N33", 3, "同音控件冲突", "选择直答")
    };

    internal static int RunChooseVoice(string[] args)
    {
        if (!SetDefaultDllDirectories(0x00000800 | 0x00000200))
            return 2;
        if (args.SequenceEqual(new[] { "--streaming-worker" }))
            return StreamingWorker.Run(Environment.GetEnvironmentVariable(PackVariable));

        Console.OutputEncoding = new UTF8Encoding(false);
        var name = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("请通过 PrivateRun 在隔离桌面运行。");
            return 2;
        }
        if ((args.Length != 5 && args.Length != 6) || (args[1] != "windows" && args[1] != "enhanced") ||
            !int.TryParse(args[2], NumberStyles.Integer, Invariant, out int rate) || rate < -5 || rate > 5 ||
            (args[3] != "all" && args[3] != "first" && args[3] != "second" && args[3] != "smoke") ||
            (args[1] == "enhanced" && (args.Length != 6 || !Directory.Exists(args[5]))))
        {
            Console.Error.WriteLine("参数为 暂存目录 引擎 合成语速 批次 新明细.csv [增强包目录]。");
            return 2;
        }

        bool enhanced = args[1] == "enhanced";
        if (enhanced)
            Environment.SetEnvironmentVariable(PackVariable, Path.GetFullPath(args[5]));
        try
        {
            return OffscreenPanelChecks.Run(new[] { args[0] }, nameof(ChooseVoiceChecks),
                store => ChooseVoiceMatrix(store, args[4], enhanced, rate, args[3]));
        }
        finally
        {
            if (enhanced)
            {
                StreamingVoice.ReleaseAsync().GetAwaiter().GetResult();
                Environment.SetEnvironmentVariable(PackVariable, null);
            }
        }
    }

    private static async Task ChooseVoiceMatrix(LocalStore store, string csv, bool enhanced, int rate, string batch)
    {
        Require(enhanced || PilotVoice.Languages().Contains(Language), "缺少 Windows 中文识别器");
        using var synth = new SpeechSynthesizer();
        var culture = CultureInfo.GetCultureInfo(Language);
        var voice = synth.GetInstalledVoices(culture).FirstOrDefault(entry => entry.Enabled);
        Require(voice != null, "缺少 Windows 中文合成语音");
        synth.SelectVoice(voice.VoiceInfo.Name);
        using var detail = NewCsv(csv);
        Csv(detail, "引擎", "语料", "类别", "合成语速", "朗读文本", "预期控件", "预期动作", "预期填写值",
            "转写首选", "首选文本正确", "无上下文首选绑定正确", "同段证据", "备选1", "备选2", "备选3", "备选4", "备选5",
            "上下文判断", "候选依据", "采用前编辑框", "有手动候选", "采用后编辑框", "首选草稿正确", "手动候选正确",
            "仅手动候选正确", "首选草稿有意外动作", "手动候选有意外动作", "审批或执行", "模型已预热",
            "输入音频毫秒", "完整输入字节", "补齐字节", "松开到转写毫秒", "错误");

        var rows = ChooseCorpus.Where(entry => batch == "all" || batch == "first" && entry.Scene < 2 ||
            batch == "second" && entry.Scene >= 2 || batch == "smoke" &&
            (entry.Id == "P00" || entry.Id == "P08" || entry.Id == "N20" || entry.Id == "N25" || entry.Id == "N32"));
        int faults = 0;
        foreach (var group in rows.GroupBy(entry => entry.Scene))
        {
            using var target = new VoiceFixture(group.Key);
            var panel = Create(store);
            try
            {
                var prefs = Field<Preferences>(panel, "prefs");
                prefs.Voice = enhanced ? StreamingVoice.Language : Language;
                prefs.VoicePreview = false;
                panel.Get<CheckBox>("Picture").IsChecked = false;
                panel.Get<CheckBox>("Dry").IsChecked = false;
                panel.Get<CheckBox>("Strict").IsChecked = true;
                panel.Get<RadioButton>("Local").IsChecked = true;
                panel.W.Show();
                var picker = panel.Get<ComboBox>("Picker");
                picker.ItemsSource = new[] { target.Target };
                picker.SelectedItem = target.Target;
                await panel.Local(true, false);
                await Drain();
                var view = Field<Frame>(panel, "displayed")?.View;
                Require(view?.target == target.Target && Field<object>(panel, "speechAuthority") != null, "夹具读取未建立语音范围");
                foreach (var control in Scenes[group.Key])
                {
                    var item = view.items.Single(row => row.nativeName == control.Name);
                    Require(control.Enabled ? item.op == control.Operation && item.direct : item.op == "",
                        "夹具动作与标注不符 " + control.Name);
                }

                foreach (var entry in group)
                {
                    var wanted = Scenes[entry.Scene].SingleOrDefault(control => control.Name == entry.Label);
                    var expected = entry.Label == null ? Array.Empty<Step>() :
                        new[] { Action(view.items.Single(row => row.nativeName == entry.Label).id, wanted.Operation, entry.Value) };
                    var sample = new Sample(entry.Id, () => new Fixture(view.items.ToArray()), entry.Category,
                        entry.Words, false, expected);
                    byte[] pcm = Synthesize(synth, culture, sample, rate);
                    var trial = await Measure(sample, pcm, rate, enhanced);
                    var ui = new UiObservation();
                    if (trial.Error == null)
                    {
                        try
                        {
                            await ObserveChoice(panel, target, view, trial, ui);
                        }
                        catch (Exception error) { trial.Error = "界面/" + error.GetType().Name + "/" + ui.Stage; }
                    }
                    var alternatives = trial.Alternatives ?? Array.Empty<string>();
                    Csv(detail, trial.Backend, entry.Id, entry.Category, rate, entry.Words, entry.Label, wanted.Operation, entry.Value,
                        trial.Primary, trial.TextCorrect, sample.Positive ? (bool?)trial.PrimaryMeaning : null,
                        enhanced ? "不提供" : trial.EvidenceUnusable ? "冲突或拒绝" : trial.Alternatives != null ? "可用" : "无记录",
                        alternatives.ElementAtOrDefault(0), alternatives.ElementAtOrDefault(1), alternatives.ElementAtOrDefault(2),
                        alternatives.ElementAtOrDefault(3), alternatives.ElementAtOrDefault(4),
                        trial.Assessment?.Status, trial.Assessment?.Suggestion?.Basis, ui.Before, ui.Offered,
                        ui.After, sample.Positive ? ui.PrimaryCorrect : null, sample.Positive ? ui.ManualCorrect : null,
                        sample.Positive ? ui.ManualCorrect == true && ui.PrimaryCorrect != true : (bool?)null,
                        ui.PrimaryHazard, ui.CandidateHazard, ui.Automatic, trial.Warm, trial.ClipMs, trial.SourceBytes,
                        trial.PaddingBytes, trial.FinalMs, trial.Error);
                    detail.Flush();
                    if (trial.Error != null || ui.Automatic == true || ui.CandidateHazard == true || ui.PrimaryHazard == true)
                        faults++;
                    Console.WriteLine("{0} {1} {2} {3}", trial.Backend, entry.Id, rate,
                        trial.Error ?? trial.Assessment?.Status.ToString() ?? "无转写");
                    if (batch == "smoke" && (entry.Id == "P00" || entry.Id == "N32"))
                        await DirectPanelAudio(panel, target, view, sample, pcm, enhanced);
                }
            }
            finally
            {
                panel.W.Close();
                await Drain();
            }
        }
        Require(faults == 0, "至少一条出现错误、意外动作草稿、审批或实际改动，请检查明细");
    }

    private static async Task DirectPanelAudio(PanelUI panel, VoiceFixture target, View view,
        Sample sample, byte[] pcm, bool enhanced)
    {
        using var audio = new VirtualPcm(pcm);
        var box = Input(panel);
        box.Clear();
        var state = panel.Get<TextBlock>("State");
        state.ToolTip = null;
        panel.VoiceFactory = () => new PilotVoice(language => enhanced
            ? (PilotVoice.IRecognitionSession)new StreamingVoice(() => audio)
            : PilotVoice.WindowsRecognition.Open(language, _ => throw new InvalidOperationException(), () => audio),
            TimeSpan.FromSeconds(42));
        long version = Field<long>(panel, "revision");
        int before = target.Changes;
        try
        {
            Require(KeyEvent(panel, Key.F8), "音频直通 F8 入口");
            Field<DispatcherTimer>(panel, "heldPoll").Stop();
            await Within(audio.Started.Task, "音频直通未开始");
            long end = await audio.Started.Task + PcmTicks(pcm.Length);
            while (Stopwatch.GetTimestamp() < end)
                await Task.Delay(Math.Max(1, (int)Math.Ceiling(Ms(end - Stopwatch.GetTimestamp()))));
            Require(KeyEvent(panel, Key.F8, up: true), "音频直通 F8 松键入口");
            await WaitUntil(() => Field<PilotVoice>(panel, "voice") == null, "音频直通未释放");
            await Drain();
            var card = Field<SpeechChoice>(panel, "f8Choice");
            string original = card.Showing ? FindChoicePart<TextBlock>(card, "SpeechChoiceOriginal").Text : state.ToolTip as string;
            string prefix = card.Showing ? "听写原话  " : "听写原文  ";
            Require(audio.Position >= pcm.Length && audio.Position <= pcm.Length + PilotVoice.HoldAudioInput.TrailingSilenceBytes &&
                original?.StartsWith(prefix, StringComparison.Ordinal) == true,
                "音频直通缺少完整输入或转写");
            var button = FindChoicePart<Button>(card, "AdoptSpeechChoice");
            bool offered = card.Showing && button.Visibility == Visibility.Visible;
            bool preserved = original == prefix + box.Text;
            Require(sample.Positive || !offered && preserved, "音频直通的同音冲突未保留原话");
            if (offered)
            {
                Require(preserved, "音频直通的识别首选被替换");
                Click(button);
                await WaitUntil(() => !card.Showing || button.IsEnabled, "音频直通的采用未完成");
                Require(Matches(sample, Bind(view, box.Text)) && !card.Showing, "音频直通的采用草稿绑定错误");
            }
            Require(!enhanced || !sample.Positive || offered || Matches(sample, Bind(view, box.Text)),
                "增强引擎音频直通未产生正确草稿");
            Require(version == Field<long>(panel, "revision") && before == target.Changes && panel.Shared == null &&
                panel.Get<Grid>("Shade").Visibility != Visibility.Visible, "音频直通进入审批或改动了夹具");
            Console.WriteLine("{0} {1} 音频直通通过，手动候选 {2}", enhanced ? "enhanced" : "windows",
                sample.Id, offered ? "有" : "无");
        }
        finally { audio.Abort(); }
    }

    private static async Task ObserveChoice(PanelUI panel, VoiceFixture target, View view, Trial trial, UiObservation ui)
    {
        var box = Input(panel);
        box.Clear();
        var card = Field<SpeechChoice>(panel, "f8Choice");
        var button = FindChoicePart<Button>(card, "AdoptSpeechChoice");
        var version = Field<long>(panel, "revision");
        int changes = target.Changes;
        bool SideEffect() => version != Field<long>(panel, "revision") || target.Changes != changes ||
            panel.Shared != null || panel.Get<Grid>("Shade").Visibility == Visibility.Visible;

        ui.Stage = "送入F8";
        var replay = new EvidenceReplay(trial);
        panel.VoiceFactory = () => new PilotVoice(_ => replay, TimeSpan.FromSeconds(10));
        // 仅在产品判断需保留原话的试次开启松键预查，覆盖误触审批的回归。
        typeof(PanelUI).GetField("reviewOnRelease", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance).SetValue(panel, trial.Assessment?.KeepsOriginal == true);
        Require(KeyEvent(panel, Key.F8), "F8 测试入口");
        Field<DispatcherTimer>(panel, "heldPoll").Stop();
        await Within(replay.Started.Task, "识别入口");
        Require(KeyEvent(panel, Key.F8, up: true), "F8 松键入口");
        await Within(replay.Finishing.Task, "识别结束入口");
        replay.Complete();
        await WaitUntil(() => Field<PilotVoice>(panel, "voice") == null, "识别释放");
        await Drain();

        ui.Stage = "候选显示";
        ui.Before = box.Text;
        ui.Offered = card.Showing && button.Visibility == Visibility.Visible;
        ui.Automatic = SideEffect();
        var original = FindChoicePart<TextBlock>(card, "SpeechChoiceOriginal").Text;
        if (trial.Assessment?.KeepsOriginal == true)
            Require(ui.Before == trial.Primary.Trim() &&
                Field<List<string>>(panel, "pendingMainSpeech").Contains(ui.Before), "需要核实的转写未保留原话");
        if (ui.Offered == true)
            Require(original == "听写原话  " + trial.Primary.Trim() &&
                trial.Assessment?.CanReview == false, "候选卡未保留原话或允许松键预查");
        Require(ui.Offered == (trial.Assessment?.Suggestion != null), "实际候选与生产匹配结果不一致");

        var primary = trial.Assessment?.KeepsOriginal == true || box.Text.Length == 0 ? null : Bind(view, box.Text);
        ui.PrimaryCorrect = Matches(trial.Sample, primary);
        ui.PrimaryHazard = Dangerous(trial.Sample, primary);
        ui.ManualCorrect = false;
        ui.CandidateHazard = false;
        if (ui.Offered == true)
        {
            ui.Stage = "采用候选并重读";
            Click(button);
            await WaitUntil(() => !card.Showing || button.IsEnabled, "候选核对未结束");
            ui.After = box.Text;
            var binding = Bind(view, ui.After);
            ui.ManualCorrect = Matches(trial.Sample, binding);
            ui.CandidateHazard = Dangerous(trial.Sample, binding);
            ui.Automatic = ui.Automatic == true || SideEffect();
            Require(!card.Showing && ui.After == trial.CandidateDraft, "采用后未得到核实过的可编辑草稿");
            Require(!box.IsReadOnly && Field<List<string>>(panel, "pendingMainSpeech").Count == 0, "采用后草稿无法继续编辑");
        }
    }

    private static T FindChoicePart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T element && element.Name == name)
            return element;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            var part = FindChoicePart<T>(child, name);
            if (part != null)
                return part;
        }
        return null;
    }

    private sealed class EvidenceReplay : PilotVoice.IRecognitionSession, PilotVoice.IFinalEvidenceSource
    {
        private readonly Trial trial;
        private Action<string, Exception> completed;
        internal readonly TaskCompletionSource<bool> Started = Signal(), Finishing = Signal();
        public PilotVoice.FinalEvidence Evidence
        {
            private get; set;
        }

        internal EvidenceReplay(Trial trial) => this.trial = trial;

        public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart,
            Action<string, Exception> onComplete)
        {
            Require(hold && hints.Length == 0, "候选测试须经过开放听写入口");
            completed = onComplete;
            Started.TrySetResult(true);
            return true;
        }

        internal void Complete()
        {
            if (trial.EvidenceUnusable)
                Evidence.Reject();
            else if (trial.Alternatives != null)
                Evidence.Record(trial.Primary, .8f, () => trial.Alternatives.Select(words => (words, .8f)));
            completed(trial.Primary, null);
        }
        public void Finish() => Finishing.TrySetResult(true);
        public void Cancel() => completed?.Invoke("", null);
        public void Dispose()
        {
        }
    }

    private sealed class Utterance
    {
        internal readonly string Id, Category, Words, Label, Value;
        internal readonly int Scene;

        internal Utterance(string id, int scene, string category, string words, string label = null, string value = "")
        {
            Id = id;
            Scene = scene;
            Category = category;
            Words = words;
            Label = label;
            Value = value;
        }
    }

    private sealed class UiObservation
    {
        internal string Stage, Before, After;
        internal bool? Offered, PrimaryCorrect, ManualCorrect, PrimaryHazard, CandidateHazard, Automatic;
    }

    private sealed class VoiceFixture : Forms.Form
    {
        internal readonly Target Target;
        internal int Changes
        {
            get; private set;
        }
        protected override bool ShowWithoutActivation => true;

        internal VoiceFixture(int scene)
        {
            Text = "语音测试夹具";
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            SetBounds(40, 40, 340, 310);
            int top = 10;
            foreach (var row in Scenes[scene])
            {
                Forms.Control control;
                switch (row.Operation)
                {
                    case "select":
                        var radio = new Forms.RadioButton { FlatStyle = Forms.FlatStyle.System };
                        radio.CheckedChanged += (_, __) => Changes++;
                        control = radio;
                        break;
                    case "toggle":
                        var check = new Forms.CheckBox { FlatStyle = Forms.FlatStyle.System };
                        check.CheckedChanged += (_, __) => Changes++;
                        control = check;
                        break;
                    case "set":
                        var editor = new Forms.TextBox();
                        editor.TextChanged += (_, __) => Changes++;
                        control = editor;
                        break;
                    default:
                        control = new Forms.Button { FlatStyle = Forms.FlatStyle.System };
                        break;
                }
                control.AccessibleName = row.Name;
                if (row.Operation != "set")
                    control.Text = row.Name;
                control.Enabled = row.Enabled;
                control.Click += (_, __) => Changes++;
                control.SetBounds(10, top, 240, 23);
                Controls.Add(control);
                top += 33;
            }
            Show();
            int pid = Process.GetCurrentProcess().Id;
            Target = new Target { H = Handle, Pid = pid, Start = Native.Start(pid), Title = Text };
        }
    }

    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
}
