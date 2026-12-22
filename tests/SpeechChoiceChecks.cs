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
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using static OffscreenPanelChecks;

internal static class SpeechChoiceChecks
{
    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var name = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("请使用 PrivateRun 在隔离桌面运行。");
            return 2;
        }
        Func<LocalStore, Task>[] fixtures = { F8Candidate, NoAuthorityAndAmbiguity, ExpiredAndEdited, ChangedAndProtected,
            FloatingCandidate, FloatingInvalidation, FirstUsePreview, RiskyNumberGuard, FloatingEvidenceConflict };
        return args.Length == 2 && args[0] == "--fixture-only"
            ? Run(new[] { args[1] }, nameof(SpeechChoiceChecks), fixtures)
            : Run(args, nameof(SpeechChoiceChecks), fixtures.Concat(new Func<LocalStore, Task>[] { WindowsFinalEvidence }).ToArray());
    }

    static async Task F8Candidate(LocalStore store)
    {
        using var target = new Fixture("直达", "方案");
        var panel = Open(store, target);
        await Read(panel);
        typeof(PanelUI).GetField("reviewOnRelease", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance).SetValue(panel, true);
        panel.Get<CheckBox>("Dry").IsChecked = false;
        long version = Field<long>(panel, "revision");
        const string raw = "点击直答";
        await Dictate(panel, raw, ("点击直达", .79f), ("点击方案", .65f), (raw, .81f));
        var card = Card(panel);
        Require(card.Showing && Label(card, "SpeechChoiceOriginal").Contains(raw), "F8 没有同时显示原话及待选候选");
        Require(Label(card, "SpeechChoiceDetail").Contains("识别器的备选") &&
            Label(card, "SpeechChoiceDetail").Contains("按下  直达（#"), "候选缺少动作、名称、编号或备选依据");
        Require(Input(panel).Text == raw && version == Field<long>(panel, "revision"), "候选替换了 F8 首选原话或进入预查");
        Click(Adopt(card));
        await WaitUntil(() => Input(panel).Text == "按下 「直达」", "候选应写入可编辑草稿");
        Click(panel, "Arrange");
        Require(Input(panel).Text == raw && !card.Showing && !Input(panel).IsReadOnly, "还原原话失败");
        Require(panel.Get<CheckBox>("Dry").IsChecked == false && panel.Get<RadioButton>("Local").IsChecked == true &&
            Field<long>(panel, "revision") == version && target.Clicks == 0 && panel.Shared == null,
            "采用候选改变了模式或执行了操作");

        target.Buttons[1].Text = "Query";
        Input(panel).Clear();
        await Read(panel);
        await Dictate(panel, "click Querry");
        Require(card.Showing && Label(card, "SpeechChoiceDetail").Contains("英文拼写"), "英文拼写纠错没有显示");
        Click(Adopt(card));
        await WaitUntil(() => Input(panel).Text == "按下 「Query」", "英文候选未写入");
        Require(target.Clicks == 0, "英文候选触发了目标控件");
    }

    static async Task NoAuthorityAndAmbiguity(LocalStore store)
    {
        using var target = new Fixture("直达", "直答");
        var panel = Open(store, target);
        var view = await Task.Run(() => Desktop.Scan(target.Target, false, CancellationToken.None));
        panel.Report(new Frame { View = view }, "夹具观察");
        await Dictate(panel, "点击直答", ("点击直达", .79f));
        Require(Field<object>(panel, "speechAuthority") == null && !Adopt(Card(panel)).IsVisible &&
            Input(panel).Text == "点击直答", "其他读取流程只能提示核对原话");
        Input(panel).Clear();
        await Read(panel);
        await Dictate(panel, "点击直答", ("点击直达", .79f));
        var card = Card(panel);
        Require(card.Showing && Adopt(card).Visibility == Visibility.Collapsed && Input(panel).Text == "点击直答" &&
            Label(card, "SpeechChoiceDetail").Contains("歧义"), "歧义应保留原话并禁用采用");
        Click(Find<Button>(card, "KeepSpeechOriginal"));
        Require(!card.Showing && Input(panel).Text == "点击直答", "保留原话改变了输入框");
        await EditAndUndo(panel, target, Input(panel), panel.Get<Button>("Run"), "点击直答", "直达");
        Input(panel).Clear();
        await Read(panel);
        await Dictate(panel, "点击 #1");
        Require(!Card(panel).Showing && Input(panel).Text == "点击 #1", "显式编号应经过既有语法");
    }

    static async Task ExpiredAndEdited(LocalStore store)
    {
        using var target = new Fixture("直达");
        var panel = Open(store, target);
        await Read(panel);
        var card = Card(panel);
        await Dictate(panel, "点击直答");
        Require(card.Showing, "测试需要可用候选");
        Input(panel).AppendText(" 自己修改");
        Require(!card.Showing, "手动编辑后仍显示旧候选");
        Input(panel).Clear();
        await Dictate(panel, "点击直答");
        var frame = Field<Frame>(panel, "displayed");
        frame.View.created = DateTime.UtcNow.AddMinutes(-3);
        await WaitUntil(() => !card.Showing, "过期候选未撤下");
        Require(Input(panel).Text == "点击直答", "过期丢失了原话");

        Input(panel).Clear();
        await Read(panel);
        await Dictate(panel, "点击直答");
        Require(card.Showing, "重新读取后应可提议");
        panel.Stop("已停止");
        Require(!card.Showing && Input(panel).Text == "点击直答", "停止应撤销候选并保留原话");
        Input(panel).Clear();
        await Dictate(panel, "点击直答");
        Require(!card.Showing, "停止后重用已撤销的快照");

        Input(panel).Clear();
        await Read(panel);
        await Dictate(panel, "点击直答");
        Require(card.Showing, "关闭目标前应已有候选");
        target.Close();
        await WaitUntil(() => !card.Showing, "目标关闭后候选仍可点击");
        Require(Input(panel).Text == "点击直答", "目标关闭丢失原话");
    }

    static async Task ChangedAndProtected(LocalStore store)
    {
        using var target = new Fixture("直达", "方案");
        var panel = Open(store, target);
        var card = Card(panel);
        await Read(panel);
        Input(panel).Text = "等待出现 就绪\r\n旧片段\r\n点击 方案";
        Input(panel).Select(Input(panel).Text.IndexOf("旧片段", StringComparison.Ordinal), "旧片段".Length);
        await Dictate(panel, "点击直答");
        Require(card.Showing && Input(panel).Text.Contains("点击直答"), "需要绑定到选区的语音候选");
        Click(Adopt(card));
        await WaitUntil(() => Input(panel).Text.Contains("按下 「直达」"), "采用后应更新选区");
        Require(Input(panel).Text.Contains("等待出现 就绪") && Input(panel).Text.EndsWith("点击 方案") && target.Clicks == 0,
            "采用时覆盖了选区外的编辑内容");
        Input(panel).Clear();
        await Dictate(panel, "点击直答");
        target.Buttons[1].Text = "直答";
        Click(Adopt(card));
        await WaitUntil(() => !card.Showing, "重新读取时应拦截新增的近音控件");
        Require(Input(panel).Text == "点击直答" && target.Clicks == 0, "控件变动时仍采用了候选");

        target.Buttons[1].Text = "方案";
        Input(panel).Clear();
        await Read(panel);
        await Dictate(panel, "点击直答");
        target.Protect();
        Click(Adopt(card));
        await WaitUntil(() => !card.Showing, "隐私检查失败时应撤下候选");
        Require(Input(panel).Text == "点击直答" && target.Clicks == 0, "目标出现受保护字段后仍采用了候选");

        Input(panel).Clear();
        await Read(panel, authorized: false);
        await Dictate(panel, "点击直答");
        Require(!card.Showing, "含受保护字段的读取不应授权语音候选");
    }

    static async Task FloatingCandidate(LocalStore store)
    {
        using var target = new Fixture("直达");
        var panel = Open(store, target);
        await Read(panel);
        Click(panel, "Companion");
        var win = Field<Window>(panel, "companion");
        var card = Card(panel, floating: true);
        var editor = Field<TextBox>(panel, "phrase");
        editor.Text = "等待出现 就绪";
        var flow = await StartFlow(panel, win);
        flow.Segment("点击直答");
        await Drain();
        Require(!card.Showing && editor.IsReadOnly, "识别时出现了可用候选");
        Click(Find<Button>(win, "TalkMic"));
        await Within(flow.Finishing.Task, "浮窗没有结束收音");
        flow.End();
        await WaitUntil(() => card.Showing && !editor.IsReadOnly, "浮窗结束后没有显示原话和候选");
        Require(Field<string>(panel, "draftSpeech") == "点击直答" && editor.Text == "等待出现 就绪" &&
            Label(card, "SpeechChoiceDetail").Contains("普通话"), "候选改写了稳定片段");
        long version = Field<long>(panel, "revision");
        Click(Adopt(card));
        await WaitUntil(() => editor.Text.EndsWith("按下 「直达」") && card.Showing, "浮窗采用未填入编辑框");
        Require(editor.Text.StartsWith("等待出现 就绪") && Field<string>(panel, "draftSpeech") == "" &&
            Label(card, "SpeechChoiceOriginal").Contains("点击直答"), "采用后未保留原话或编辑内容");
        Click(Adopt(card));
        Require(editor.Text.EndsWith("点击直答") && Field<long>(panel, "revision") == version &&
            Field<VoiceFlow>(panel, "flow") == null && target.Clicks == 0, "浮窗还原原话失败或触发了实际操作");
    }

    static async Task FloatingInvalidation(LocalStore store)
    {
        using var target = new Fixture("直达");
        using var other = new Fixture("直达");
        var panel = Open(store, target, other);
        await Read(panel);
        Click(panel, "Companion");
        var win = Field<Window>(panel, "companion");
        var card = Card(panel, floating: true);
        var flow = await StartFlow(panel, win);
        flow.Segment("点击直答");
        flow.Segment("另一句");
        Click(Find<Button>(win, "TalkMic"));
        await Within(flow.Finishing.Task, "浮窗未收到结束");
        flow.End();
        await WaitUntil(() => Field<VoiceFlow>(panel, "flow") == null, "未释放连续会话");
        Require(!card.Showing && Field<string>(panel, "draftSpeech").Contains("另一句"), "多句不应获得候选");
        Click(Find<Button>(win, "DiscardDraft"));

        flow = await StartFlow(panel, win);
        flow.Segment("点击直答");
        flow.Segment("撤回上一句");
        Click(Find<Button>(win, "TalkMic"));
        await Within(flow.Finishing.Task, "浮窗未结束撤回后的会话");
        flow.End();
        await WaitUntil(() => Field<VoiceFlow>(panel, "flow") == null, "撤回后的会话未释放");
        Require(!card.Showing && Field<string>(panel, "draftSpeech") == "", "撤回结果重新出现");

        flow = await StartFlow(panel, win);
        flow.Segment("点击直答");
        Click(Find<Button>(win, "TalkMic"));
        await Within(flow.Finishing.Task, "浮窗未结束单句");
        flow.End();
        await WaitUntil(() => card.Showing, "单句未产生候选");
        typeof(Window).GetMethod("OnDeactivated", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic).Invoke(win, new object[] { EventArgs.Empty });
        Require(!card.Showing && Field<string>(panel, "draftSpeech") == "点击直答", "失焦应收起候选并保留已交付的原话");
        Click(Find<Button>(win, "DiscardDraft"));

        flow = await StartFlow(panel, win);
        flow.Segment("点击直答");
        Click(Find<Button>(win, "TalkMic"));
        await Within(flow.Finishing.Task, "浮窗未结束切窗前的单句");
        flow.End();
        await WaitUntil(() => card.Showing, "切窗前应已有候选");
        panel.Get<ComboBox>("Picker").SelectedItem = other.Target;
        Require(!card.Showing && Field<string>(panel, "draftSpeech") == "", "换窗仍可采用旧目标的候选");
    }

    static async Task FirstUsePreview(LocalStore store)
    {
        using var target = new Fixture("索引画板", "词汇查阅");
        var panel = Open(store, target);
        var prefs = Field<Preferences>(panel, "prefs");
        prefs.VoicePreview = true;
        var card = Card(panel);
        const string raw = "点击索引画板";
        await Dictate(panel, raw, ("点击索影画板", .78f), ("点击页签区域", .77f));
        Require(card.Showing && Adopt(card).IsVisible && Input(panel).Text == raw, "首次启用预查应提供保留原话的手选");
        Require(Field<Frame>(panel, "displayed") == null && Field<object>(panel, "speechAuthority") == null,
            "听写预查不能创建面板读取授权");
        Click(Adopt(card));
        await WaitUntil(() => Input(panel).Text == "按下 「索引画板」", "首次采用应生成具名草稿");
        Require(target.Clicks == 0 && panel.Shared == null, "采用调用了执行或共享");
        Click(panel, "Arrange");
        Require(Input(panel).Text == raw, "首次候选还原应保持原话");

        Input(panel).Clear();
        await Dictate(panel, raw);
        Require(card.Showing && Adopt(card).IsVisible && Input(panel).Text == raw, "仅预查的准确首选也须手选");
        panel.Stop("已停止");
        Require(!card.Showing && Input(panel).Text == raw, "停止后必须撤下预查候选");
        prefs.VoicePreview = false;
        Input(panel).Clear();
        await Dictate(panel, raw);
        Require(!card.Showing && Field<object>(panel, "speechAuthority") == null, "关闭选项后不得复用会话快照");
        prefs.VoicePreview = true;
        target.Protect();
        Input(panel).Clear();
        await Dictate(panel, raw);
        Require(Input(panel).Text == raw && !Adopt(card).IsVisible, "受保护窗口应仅保留原话");
    }

    static async Task RiskyNumberGuard(LocalStore store)
    {
        using var target = new Fixture("导航页", "提交申请");
        var panel = Open(store, target);
        await Read(panel);
        int risk = Field<Frame>(panel, "displayed").View.items.Single(item => item.name == "提交申请").id;
        string raw = "按下 #" + risk;
        await Dictate(panel, raw);
        var card = Card(panel);
        Require(Input(panel).Text == raw && card.Showing && !Adopt(card).IsVisible, "高风险编号应保留原话并警示");
        long version = Field<long>(panel, "revision");
        Click(panel, "Run");
        Click(panel, "Arrange");
        Input(panel).AppendText(Environment.NewLine + "等待出现 导航页");
        Click(panel, "Run");
        await Drain();
        Require(Input(panel).Text.StartsWith(raw) && Field<long>(panel, "revision") == version && target.Clicks == 0,
            "原话含高风险编号时，按运行或整理不得把它当成可执行指令");
    }

    static async Task FloatingEvidenceConflict(LocalStore store)
    {
        using var target = new Fixture("索引画板", "词汇查阅");
        var panel = Open(store, target);
        await Read(panel);
        Click(panel, "Companion");
        var win = Field<Window>(panel, "companion");
        var flow = await StartFlow(panel, win);
        flow.Segment("点击索引画板", ("点击词汇查阅", .79f));
        Click(Find<Button>(win, "TalkMic"));
        await Within(flow.Finishing.Task, "浮窗没有结束收音");
        flow.End();
        var card = Card(panel, floating: true);
        await WaitUntil(() => card.Showing, "浮窗应显示冲突备选警示");
        Require(!Adopt(card).IsVisible, "与其他可见控件冲突时不能采用");
        Click(Find<Button>(win, "KeepDraft"));
        await EditAndUndo(panel, target, Field<TextBox>(panel, "phrase"), Find<Button>(win, "TalkAction"),
            "点击索引画板", "词汇查阅");
    }

    static async Task EditAndUndo(PanelUI panel, Fixture target, TextBox editor, Button run, string raw, string correctedName)
    {
        panel.Get<CheckBox>("Dry").IsChecked = false;
        long version = Field<long>(panel, "revision");
        void RequireBlocked(string message)
        {
            Click(run);
            Require(editor.Text == raw && Field<long>(panel, "revision") == version && target.Clicks == 0 &&
                !Visible(panel, "Shade") && Text(panel, "State").Contains("这段听写需要核实"), message);
        }

        RequireBlocked("加入输入框的歧义原话必须先核实");
        editor.Select(2, raw.Length - 2);
        editor.SelectedText = correctedName;
        string corrected = "点击" + correctedName;
        Require(editor.Text == corrected && editor.CanUndo, "需要一条可撤销的控件名改写");
        editor.Undo();
        Require(editor.Text == raw && editor.CanRedo, "WPF 撤销应恢复听写原话");
        RequireBlocked("WPF 撤销恢复的歧义原话必须继续要求核实");

        editor.Redo();
        Require(editor.Text == corrected, "WPF 重做应恢复已改写的指令");
        Click(run);
        await WaitUntil(() => Visible(panel, "Shade"), "改用准确的控件名后应进入操作确认");
        Require(Field<long>(panel, "revision") > version && target.Clicks == 0 &&
            (string)panel.Get<Button>("Accept").Content == "允许本次操作", "改写后仍须先确认操作");
        Click(panel, "Decline");
        await WaitUntil(() => !Field<bool>(panel, "working"), "拒绝后应结束这次操作");
        Require(target.Clicks == 0, "拒绝后不得操作夹具控件");
    }

    static async Task WindowsFinalEvidence(LocalStore store)
    {
        using var synth = new SpeechSynthesizer();
        using var wave = new MemoryStream();
        var culture = CultureInfo.GetCultureInfo("zh-CN");
        var voice = synth.GetInstalledVoices(culture).FirstOrDefault(v => v.Enabled);
        if (voice == null || !PilotVoice.Languages().Contains(culture.Name))
        {
            Console.WriteLine("本机没有配对的中文合成与识别语言，跳过合成音频。");
            return;
        }
        synth.SelectVoice(voice.VoiceInfo.Name);
        var format = new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        synth.SetOutputToAudioStream(wave, format);
        var phrase = new PromptBuilder(culture);
        phrase.AppendText("北京欢迎你。");
        phrase.AppendBreak(TimeSpan.FromSeconds(1));
        synth.Speak(phrase);
        synth.SetOutputToNull();
        wave.Position = 0;
        var evidence = new PilotVoice.FinalEvidence();
        using var pilot = new PilotVoice(language => PilotVoice.WindowsRecognition.Open(language,
            engine => engine.SetInputToAudioStream(wave, format)), TimeSpan.FromSeconds(10));
        var result = await pilot.ListenAsync(culture.Name, CancellationToken.None, true, null, new[] { "点击直达" }, evidence);
        await pilot.WaitForReleaseAsync();
        Require(result.Contains("北京") && evidence.TryGetSingle(result, out var alternatives) && alternatives.Count <= 5 &&
            alternatives.All(text => text != result), "真实 Windows 合成音频缺少独立的最终首选及备选记录");
        evidence.Record(result, .8f, () => Array.Empty<(string Text, float Confidence)>());
        Require(!evidence.TryGetSingle(result, out _), "不同最终语段的备选不能合用");
    }

    static PanelUI Open(LocalStore store, Fixture target, Fixture other = null)
    {
        var panel = Create(store);
        Require(panel.Get<RadioButton>("Local").IsChecked == true && panel.Get<CheckBox>("Picture").IsChecked == false &&
            panel.Get<CheckBox>("Ocr").IsChecked == false, "语音夹具只能在本地控件模式运行");
        panel.W.Show();
        var picker = panel.Get<ComboBox>("Picker");
        picker.ItemsSource = other == null ? new[] { target.Target } : new[] { target.Target, other.Target };
        picker.SelectedItem = target.Target;
        return panel;
    }

    static async Task Read(PanelUI panel, bool authorized = true)
    {
        await panel.Local(true, false);
        await Drain();
        Require((Field<object>(panel, "speechAuthority") != null) == authorized,
            "实际读取的授权范围与预期不符：" + Text(panel, "State"));
    }

    static async Task Dictate(PanelUI panel, string raw, params (string Text, float Confidence)[] alternatives)
    {
        var mic = new OneShot();
        panel.VoiceFactory = () => new PilotVoice(_ => mic, TimeSpan.FromSeconds(10));
        Require(KeyEvent(panel, Key.F8), "主面板未响应 F8");
        Field<DispatcherTimer>(panel, "heldPoll").Stop();
        await Within(mic.Started.Task, "合成 F8 会话未打开");
        Require(KeyEvent(panel, Key.F8, up: true), "主面板未收到 F8 松开");
        await Within(mic.Finishing.Task, "合成 F8 会话未收尾");
        mic.End(raw, alternatives);
        await WaitUntil(() => Field<PilotVoice>(panel, "voice") == null, "F8 会话未释放");
    }

    static async Task<Continuous> StartFlow(PanelUI panel, Window win)
    {
        var mic = new Continuous();
        panel.FlowFactory = () => new VoiceFlow(_ => mic, (delay, fire) => new Timer(_ => fire(), null, delay, Timeout.InfiniteTimeSpan));
        Click(Find<Button>(win, "TalkMic"));
        await Within(mic.Started.Task, "模拟连续语音未打开");
        return mic;
    }

    static SpeechChoice Card(PanelUI panel, bool floating = false) => Field<SpeechChoice>(panel, floating ? "talkChoice" : "f8Choice");
    static Button Adopt(SpeechChoice card) => Find<Button>(card, "AdoptSpeechChoice");
    static string Label(SpeechChoice card, string name) => Find<TextBlock>(card, name).Text;

    static T Find<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Descendants(root).OfType<T>().Single(item => item.Name == name);

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var item in Descendants(child))
                yield return item;
    }

    sealed class OneShot : PilotVoice.IRecognitionSession, PilotVoice.IFinalEvidenceSource
    {
        internal readonly TaskCompletionSource<bool> Started = Signal(), Finishing = Signal();
        Action<string, Exception> complete;
        public PilotVoice.FinalEvidence Evidence
        {
            private get; set;
        }
        public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart, Action<string, Exception> completed)
        {
            Require(hold && hints.Length == 0, "F8 应请求开放听写");
            complete = completed;
            Started.TrySetResult(true);
            return true;
        }
        internal void End(string raw, (string Text, float Confidence)[] alternatives)
        {
            Evidence?.Record(raw, .82f, () => alternatives);
            complete(raw, null);
        }
        public void Finish() => Finishing.TrySetResult(true);
        public void Cancel() => complete("", null);
        public void Dispose()
        {
        }
    }

    sealed class Continuous : PilotVoice.IContinuousRecognitionSession, PilotVoice.IFinalEvidenceSource
    {
        internal readonly TaskCompletionSource<bool> Started = Signal(), Finishing = Signal();
        Action<string> segment;
        Action<Exception> complete;
        public PilotVoice.InputMeter Meter
        {
            private get; set;
        }
        public PilotVoice.FinalEvidence Evidence
        {
            private get; set;
        }
        public bool StartContinuous(Action<string> heard, Func<bool> canStart, Action<Exception> completed)
        {
            segment = heard;
            complete = completed;
            Started.TrySetResult(true);
            return true;
        }
        internal void Segment(string words, params (string Text, float Confidence)[] alternatives)
        {
            Evidence?.Record(words, .82f, () => alternatives);
            segment(words);
        }
        internal void End() => complete(null);
        public void Finish() => Finishing.TrySetResult(true);
        public Task StopContinuousAsync() => Task.CompletedTask;
        public void Dispose()
        {
        }
    }

    sealed class Fixture : Forms.Form
    {
        internal readonly Target Target;
        internal readonly Forms.Button[] Buttons;
        internal int Clicks
        {
            get; private set;
        }
        protected override bool ShowWithoutActivation => true;
        internal Fixture(params string[] labels)
        {
            Text = "语音草稿测试";
            ShowInTaskbar = false;
            Buttons = labels.Select((label, index) =>
            {
                var button = new Forms.Button { Text = label, FlatStyle = Forms.FlatStyle.System, Top = 32 * index, Width = 126 };
                button.Click += (s, e) => Clicks++;
                Controls.Add(button);
                return button;
            }).ToArray();
            Show();
            int pid = Process.GetCurrentProcess().Id;
            Target = new Target { H = Handle, Pid = pid, Start = Native.Start(pid), Title = Text };
        }
        internal void Protect() => Controls.Add(new Forms.TextBox { PasswordChar = '*', Text = "夹具内容", Top = 90 });
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
}
