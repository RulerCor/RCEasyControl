using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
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
using System.Windows.Media;
using System.Windows.Threading;
using static OffscreenPanelChecks;
using Forms = System.Windows.Forms;

internal static class VoiceEndToEndChecks
{
    private const string Culture = "zh-CN", Result = "已查询 上海";
    private const string ProbeVariable = "RCEASYCONTROL_TEST_VOICE_PROBE";
    private const int BytesPerMs = PilotVoice.HoldAudioInput.BytesPerSecond / 1000;
    private const int Ready = 0, Clicks = 4, CorrectResult = 8, Activations = 12, QueuedInput = 16, Edits = 20;
    private static readonly SpeechAudioFormatInfo Format = new SpeechAudioFormatInfo(
        PilotVoice.HoldAudioInput.SampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono);

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder value, int size, out int needed);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();

    private enum Scenario
    {
        Draft, Decline, Accept, WrongWord, Cancel, Silence
    }
    private static readonly Scenario[] Trials = { Scenario.Draft, Scenario.Decline, Scenario.Accept,
        Scenario.WrongWord, Scenario.Cancel, Scenario.Silence, Scenario.Accept, Scenario.Accept };

    private sealed class CheckFailure : Exception
    {
        internal CheckFailure(string code) : base(code) { }
    }

    private static void Check(bool condition, string code)
    {
        if (!condition)
            throw new CheckFailure(code);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var desktop = new StringBuilder(256);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop, 512, out _) ||
            !desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("须由 PrivateRun 在隔离桌面启动。");
            return 2;
        }
        if (args.SequenceEqual(new[] { "--practice" }))
            return Practice();
        if (args.Length != 0)
            return 2;

        foreach (string name in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + name, null, EnvironmentVariableTarget.Process);
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            Console.Error.WriteLine("隔离面板异常（{0}）。", e.Exception.GetType().Name);
            app.Shutdown(1);
        };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            int code;
            try
            {
                code = await Run();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e is CheckFailure ? e.Message : "基准异常（" + e.GetType().Name + "）。");
                code = 1;
            }
            app.Shutdown(code);
        }));
        return app.Run();
    }

    private static Dictionary<Scenario, byte[]> GenerateAudio()
    {
        Check(PilotVoice.Languages().Contains(Culture), "缺少普通话 Windows 桌面识别器。");
        using var synth = new SpeechSynthesizer();
        var voice = synth.GetInstalledVoices(CultureInfo.GetCultureInfo(Culture)).FirstOrDefault(x => x.Enabled);
        Check(voice != null, "缺少普通话 Windows 桌面合成语音。");
        synth.SelectVoice(voice.VoiceInfo.Name);
        synth.Rate = 0;
        var correct = Speak("点击查询");
        var wrong = Speak("选择年刊目录");
        return Trials.Distinct().ToDictionary(x => x, x => x switch
        {
            Scenario.WrongWord => wrong,
            Scenario.Silence => new byte[1000 * BytesPerMs],
            _ => correct
        });

        byte[] Speak(string words)
        {
            using var pcm = new MemoryStream();
            synth.SetOutputToAudioStream(pcm, Format);
            try
            {
                synth.Speak(words);
            }
            finally { synth.SetOutputToNull(); }
            var audio = pcm.ToArray();
            Check(audio.Length >= BytesPerMs * 350 && audio.Any(x => x != 0), "合成音频为空或太短。");
            return new byte[350 * BytesPerMs].Concat(audio).ToArray();
        }
    }

    private static async Task<int> Run()
    {
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        using var csv = new StreamWriter(Path.Combine(directory, "voice-e2e.csv"), false, new UTF8Encoding(true));
        csv.AutoFlush = true;
        csv.WriteLine("轮次,场景,结论,失败环节,操作核对入口,音频时长毫秒,交付音频字节,松键后草稿,采用后草稿,按下到输入毫秒,松键到草稿毫秒," +
            "松键到可采用候选毫秒,采用到后台草稿毫秒,松键到操作核对毫秒,手动开启到操作核对毫秒,允许到回读毫秒," +
            "取消到草稿恢复毫秒,查询次数,控件结果正确,练习窗激活次数,练习窗键鼠消息,面板失活次数");
        var clips = GenerateAudio();
        var store = new LocalStore(Path.Combine(directory, "fixture-store"));
        int failures = 0;
        for (int i = 0; i < Trials.Length; i++)
        {
            var row = new Row(i + 1, Trials[i], clips[Trials[i]]);
            try
            {
                await Measure(store, row);
            }
            catch (Exception e)
            {
                row.Error = row.Stage + "／" + (e is CheckFailure || e is TimeoutException ? e.Message : e.GetType().Name);
                failures++;
            }
            row.Write(csv);
            Console.WriteLine("{0} {1} {2}", row.Index, row.Label, row.Error ?? "通过");
        }
        return failures == 0 ? 0 : 1;
    }

    private static async Task Measure(LocalStore store, Row row)
    {
        string id = "RCVoiceBench-" + Guid.NewGuid().ToString("N");
        using var mapping = MemoryMappedFile.CreateNew(id, 24);
        using var probe = mapping.CreateViewAccessor();
        var start = new ProcessStartInfo(typeof(VoiceEndToEndChecks).Assembly.Location, "--practice") { UseShellExecute = false };
        start.EnvironmentVariables[ProbeVariable] = id;
        using var practice = Process.Start(start);
        using var pcm = new PacedPcm(row.Pcm);
        PanelUI panel = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var target = await Task.Run(() => Demo.Wait(practice, timeout.Token));
            await WaitUntil(() => probe.ReadInt32(Ready) == 1, "练习窗探针");
            panel = Create(store);
            panel.W.ShowActivated = true;
            panel.W.Left = 100;
            panel.W.Top = 70;
            panel.W.Width = 900;
            panel.W.Height = 660;
            Field<Preferences>(panel, "prefs").Voice = Culture;
            typeof(PanelUI).GetField("reviewOnRelease", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).SetValue(panel, row.Kind != Scenario.Draft);
            panel.VoiceFactory = () => new PilotVoice(language => PilotVoice.WindowsRecognition.Open(language,
                _ => throw new CheckFailure("只允许内存音频"), () => pcm), TimeSpan.FromSeconds(12));
            panel.W.Show();
            panel.W.Activate();
            Check(panel.Get<CheckBox>("Strict").IsChecked == true && panel.Get<CheckBox>("Picture").IsChecked != true &&
                panel.Get<RadioButton>("Local").IsChecked == true, "面板未处于仅控件后台模式");
            panel.Get<CheckBox>("Dry").IsChecked = false;
            await panel.Refresh(target);
            await panel.Local(true, false);
            var query = Frame(panel)?.View.items.SingleOrDefault(x => x.name == "查询" && x.op == "press" && x.direct);
            Check(Frame(panel)?.Has("等待查询") == true && query != null, "缺少后台查询控件");

            var input = Input(panel);
            if (row.Kind == Scenario.Cancel)
                input.Text = "待保留的练习草稿";
            var state = panel.Get<TextBlock>("State");
            var controls = panel.Get<ListBox>("Controls");
            var card = Field<SpeechChoice>(panel, "f8Choice");
            var content = (StackPanel)card.Child;
            var adopt = content.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Single(x => x.Name == "AdoptSpeechChoice");
            using var candidateWatch = new PropertyWatch(card, UIElement.VisibilityProperty, () =>
            {
                if (card.Showing && adopt.Visibility == Visibility.Visible && row.CandidateAt == 0)
                    row.CandidateAt = Now();
            });
            using var reviewWatch = new PropertyWatch(state, TextBlock.TextProperty, () =>
            {
                if (state.Text == "等待你确认操作。" && row.ReviewAt == 0)
                    row.ReviewAt = Now();
            });
            using var readWatch = new PropertyWatch(controls, ItemsControl.ItemsSourceProperty, () =>
            {
                if (row.AllowedAt != 0 && row.ReadAt == 0 && Frame(panel)?.Has(Result) == true)
                    row.ReadAt = Now();
            });
            input.TextChanged += (_, __) =>
            {
                if (row.ReleasedAt != 0 && row.DraftAt == 0)
                    row.DraftAt = Now();
                if (row.AdoptAt != 0 && row.AdoptedAt == 0 && IsQuery(input.Text))
                    row.AdoptedAt = Now();
            };
            panel.W.Deactivated += (_, __) => row.PanelDeactivated++;

            row.Stage = "按住 F8";
            row.PressedAt = Now();
            Check(KeyEvent(panel, Key.F8), "F8 未处理");
            var holdPoll = Field<DispatcherTimer>(panel, "heldPoll");
            Check(holdPoll != null, "未进入按住听写");
            // 路由事件没有实体按键状态。停掉查实体按键的回退轮询，松键仍走原事件。
            holdPoll.Stop();
            await WaitUntil(() => pcm.StartedAt != 0 || Field<PilotVoice>(panel, "voice") == null, "启动内存音频");
            Check(pcm.StartedAt != 0 && input.IsReadOnly, "识别器未开始接收音频");
            row.StartedAt = pcm.StartedAt;
            int required = row.Kind == Scenario.Cancel ? 600 * BytesPerMs : row.Pcm.Length;
            await WaitUntil(() => pcm.SourceRead >= required, "送入合成 PCM");
            Check(input.IsReadOnly && probe.ReadInt32(Clicks) == 0, "松键前提前结束或投递");

            row.Stage = "松键或取消";
            if (row.Kind == Scenario.Cancel)
            {
                row.CancelAt = Now();
                Check(KeyEvent(panel, Key.Escape), "Esc 未处理");
            }
            else
            {
                row.ReleasedAt = Now();
                Check(KeyEvent(panel, Key.F8, up: true), "F8 松键未处理");
            }
            await WaitUntil(() => Field<PilotVoice>(panel, "voice") == null, "听写收尾");
            row.EditableAt = Now();
            string draft = input.Text;
            row.Draft = row.Kind == Scenario.Cancel && draft == "待保留的练习草稿" ? "原草稿保留" :
                draft.Length == 0 ? "空" : IsQuery(draft) ? "目标指令" : IsExpectedWords(draft) ? "正确原话" : "其他原话";

            row.Stage = "核对草稿";
            switch (row.Kind)
            {
                case Scenario.Cancel:
                    Check(!pcm.Finished && input.Text == "待保留的练习草稿" && state.Text.Contains("已取消听写"), "取消后草稿发生变化");
                    break;
                case Scenario.Silence:
                    Check(pcm.Finished && row.Draft == "空" && state.Text.Contains("没有听清"), "静音产生了草稿");
                    break;
                case Scenario.WrongWord:
                    Check(pcm.Finished && row.Draft == "其他原话" && row.CandidateAt == 0, "错误词未被保留为不可采用的原话");
                    if (!Visible(panel, "Shade") && !Field<bool>(panel, "working"))
                        Click(panel, "Run");
                    await WaitUntil(() => Visible(panel, "Shade") || !Field<bool>(panel, "working"), "错误词处理");
                    Check(row.ReviewAt == 0 && !Visible(panel, "Shade"), "错误词进入操作核对");
                    break;
                default:
                    Check(pcm.Finished, "没有正常收尾");
                    string original = Field<string>(panel, "beforeArrange");
                    if (!IsQuery(draft))
                    {
                        string label = content.Children.OfType<TextBlock>().Single(x => x.Name == "SpeechChoiceDetail").Text;
                        Check(row.CandidateAt != 0 && card.Showing && IsExpectedWords(draft) &&
                            label.StartsWith("按下  查询（#" + query.id + "）\n", StringComparison.Ordinal), "无可核对的准确查询候选");
                        Check(!Field<bool>(panel, "working") && probe.ReadInt32(Clicks) == 0, "采用候选前发生投递");
                        original = draft;
                        row.AdoptAt = Now();
                        Click(adopt);
                        await WaitUntil(() => row.AdoptedAt != 0 || adopt.IsEnabled, "生成后台草稿");
                        Check(row.AdoptedAt != 0 && !Field<bool>(panel, "working") && probe.ReadInt32(Clicks) == 0, "采用候选未生成草稿或提前投递");
                        row.Adopted = "目标指令";
                    }
                    if (row.Kind == Scenario.Draft)
                    {
                        Check(!Visible(panel, "Shade") && !Field<bool>(panel, "working"), "草稿提前进入核对");
                        Click(panel, "Arrange");
                        Check(input.Text == original && IsExpectedWords(input.Text), "还原原话不一致");
                        break;
                    }
                    row.Stage = "等待显式核对";
                    if (row.ReviewAt == 0 && !Field<bool>(panel, "working"))
                    {
                        row.ManualAt = Now();
                        Click(panel, "Run");
                    }
                    await WaitUntil(() => row.ReviewAt != 0 || !Field<bool>(panel, "working"), "显示执行核对");
                    Check(row.ReviewAt != 0 && Visible(panel, "Shade") && Text(panel, "SheetTitle") == "确认控件操作" &&
                        panel.Get<StackPanel>("SheetBody").Children.OfType<TextBlock>().Any(x =>
                            x.Text.Contains("执行 #" + query.id + "  点击  查询")), "核对页未列出预期的后台查询");
                    Check(probe.ReadInt32(Clicks) == 0 && Frame(panel)?.Has("等待查询") == true, "核对前发生投递");
                    if (row.Kind == Scenario.Decline)
                    {
                        Click(panel, "Decline");
                        await WaitUntil(() => !Field<bool>(panel, "working"), "拒绝后退出");
                        Check(state.Text.Contains("已取消"), "拒绝未取消任务");
                    }
                    else
                    {
                        row.Stage = "允许并回读";
                        row.AllowedAt = Now();
                        Click(panel, "Accept");
                        await WaitUntil(() => !Field<bool>(panel, "working"), "允许后退出");
                        Check(row.ReadAt != 0 && Frame(panel)?.Has(Result) == true && !Frame(panel).FocusChanged,
                            "应用未回读到正确练习结果");
                    }
                    break;
            }
            row.Stage = "独立控件与后台验证";
            row.ReadProbe(probe);
            Check(!Visible(panel, "Shade") && !Field<bool>(panel, "working"), "仍有待处理任务");
            Check(row.QueryCount == (row.Kind == Scenario.Accept ? 1 : 0) && row.ResultCorrect == (row.Kind == Scenario.Accept) &&
                probe.ReadInt32(Edits) == 0, "练习窗真实控件状态不符");
            Check(row.ActivationCount == 0 && row.InputCount == 0 && row.PanelDeactivated == 0, "检测到焦点或键鼠干扰");
        }
        finally
        {
            row.SourceRead = pcm.SourceRead;
            row.ReadProbe(probe);
            try
            {
                panel?.W.Close();
                pcm.Abort();
                if (panel != null)
                    await WaitUntil(() => Field<PilotVoice>(panel, "voice") == null, "释放识别器");
            }
            finally
            {
                Demo.Close(practice);
                if (!await Task.Run(() => practice.WaitForExit(1800)))
                    practice.Kill();
            }
        }
    }

    private static Frame Frame(PanelUI panel) => Field<Frame>(panel, "displayed");
    private static long Now() => Stopwatch.GetTimestamp();
    private static bool IsExpectedWords(string text) => text.Trim().TrimEnd('。') == "点击查询";
    private static bool IsQuery(string text) => new[] { "点击 查询", "按下 查询", "点击 「查询」", "按下 「查询」" }.Contains(text.Trim());

    private sealed class PropertyWatch : IDisposable
    {
        private readonly DependencyObject element;
        private readonly DependencyPropertyDescriptor descriptor;
        private readonly EventHandler handler;

        internal PropertyWatch(DependencyObject element, DependencyProperty property, Action observe)
        {
            this.element = element;
            descriptor = DependencyPropertyDescriptor.FromProperty(property, element.GetType());
            handler = (_, __) => observe();
            descriptor.AddValueChanged(element, handler);
        }

        public void Dispose() => descriptor.RemoveValueChanged(element, handler);
    }

    private static int Practice()
    {
        string id = Environment.GetEnvironmentVariable(ProbeVariable);
        if (id == null || !id.StartsWith("RCVoiceBench-", StringComparison.Ordinal))
            return 2;
        using var mapping = MemoryMappedFile.OpenExisting(id);
        using var probe = mapping.CreateViewAccessor();
        EventHandler attach = null;
        attach = (_, __) =>
        {
            var form = Forms.Application.OpenForms.Cast<Forms.Form>().SingleOrDefault();
            if (form == null)
                return;
            Forms.Application.Idle -= attach;
            var field = form.Controls.OfType<Forms.TextBox>().Single(x => x.AccessibleName == "目的地");
            var query = form.Controls.OfType<Forms.Button>().Single(x => x.Text == "查询");
            var result = form.Controls.OfType<Forms.Label>().Single(x => x.Text == "等待查询");
            field.Text = "上海";
            field.TextChanged += (_, __2) => Increment(Edits);
            query.Click += (_, __2) => Increment(Clicks);
            result.TextChanged += (_, __2) => probe.Write(CorrectResult, result.Text == Result ? 1 : 0);
            if (GetActiveWindow() == form.Handle)
                Increment(Activations);
            form.Activated += (_, __2) => Increment(Activations);
            var filter = new PracticeInputFilter(form, () => Increment(QueuedInput));
            Forms.Application.AddMessageFilter(filter);
            form.FormClosed += (_, __2) => Forms.Application.RemoveMessageFilter(filter);
            probe.Write(Ready, 1);
        };
        Forms.Application.Idle += attach;
        try
        {
            return Entry.Main(new[] { "--practice" });
        }
        finally { Forms.Application.Idle -= attach; }

        void Increment(int offset) => probe.Write(offset, probe.ReadInt32(offset) + 1);
    }

    private sealed class PracticeInputFilter : Forms.IMessageFilter
    {
        private readonly Forms.Form form;
        private readonly Action observe;

        internal PracticeInputFilter(Forms.Form form, Action observe)
        {
            this.form = form;
            this.observe = observe;
        }

        public bool PreFilterMessage(ref Forms.Message message)
        {
            int code = message.Msg;
            if ((code >= 0x100 && code <= 0x109 || code >= 0x200 && code <= 0x20e) &&
                Forms.Control.FromHandle(message.HWnd)?.FindForm() == form)
                observe();
            return false;
        }
    }

    private sealed class PacedPcm : PilotVoice.HoldAudioInput
    {
        private readonly object gate = new object();
        private readonly byte[] source;
        private long startedAt;
        private int sourceRead;
        private bool stopped, finished;
        internal PacedPcm(byte[] source) => this.source = source;
        internal long StartedAt => Interlocked.Read(ref startedAt);
        internal int SourceRead => Volatile.Read(ref sourceRead);
        internal bool Finished
        {
            get
            {
                lock (gate)
                    return finished;
            }
        }

        internal override void Start()
        {
            lock (gate)
            {
                Interlocked.Exchange(ref startedAt, Now());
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
                stopped = true;
                Monitor.PulseAll(gate);
            }
        }

        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            lock (gate)
            {
                int position = checked((int)Position);
                while (!stopped && !finished)
                {
                    if (startedAt == 0)
                    {
                        Monitor.Wait(gate);
                        continue;
                    }
                    long elapsed = (Now() - startedAt) * 1000 / Stopwatch.Frequency;
                    int wait = (position + count + BytesPerMs - 1) / BytesPerMs - (int)elapsed;
                    if (wait <= 0)
                        break;
                    Monitor.Wait(gate, wait);
                }
                if (stopped)
                    return 0;
                int written = finished ? Math.Min(count, Math.Max(0, source.Length + TrailingSilenceBytes - position)) : count;
                int copied = Math.Min(written, Math.Max(0, source.Length - position));
                if (copied != 0)
                {
                    Array.Copy(source, position, buffer, offset, copied);
                    Volatile.Write(ref sourceRead, position + copied);
                }
                Array.Clear(buffer, offset + copied, written - copied);
                if (finished)
                    MarkPadding(written - copied);
                return written;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Abort();
            base.Dispose(disposing);
        }
    }

    private sealed class Row
    {
        internal readonly int Index;
        internal readonly Scenario Kind;
        internal readonly byte[] Pcm;
        internal string Stage = "打开练习窗", Error, Draft, Adopted;
        internal long PressedAt, StartedAt, ReleasedAt, DraftAt, CandidateAt, AdoptAt, AdoptedAt, ReviewAt, ManualAt, AllowedAt, ReadAt, CancelAt, EditableAt;
        internal int SourceRead, QueryCount, ActivationCount, InputCount, PanelDeactivated;
        internal bool ResultCorrect;

        internal Row(int index, Scenario kind, byte[] pcm)
        {
            Index = index;
            Kind = kind;
            Pcm = pcm;
        }
        internal string Label => Kind switch
        {
            Scenario.Draft => "草稿还原",
            Scenario.Decline => "拒绝",
            Scenario.Accept => "允许并回读",
            Scenario.WrongWord => "不存在的控件",
            Scenario.Cancel => "按住时取消",
            _ => "静音"
        };

        internal void ReadProbe(MemoryMappedViewAccessor probe)
        {
            QueryCount = probe.ReadInt32(Clicks);
            ResultCorrect = probe.ReadInt32(CorrectResult) != 0;
            ActivationCount = probe.ReadInt32(Activations);
            InputCount = probe.ReadInt32(QueuedInput);
        }

        internal void Write(TextWriter csv)
        {
            object[] values = { Index, Label, Error == null ? "通过" : "失败", Error,
                ReviewAt == 0 ? "" : ManualAt == 0 ? "松键" : "手动开启", Pcm.Length / BytesPerMs, SourceRead, Draft, Adopted,
                Delta(PressedAt, StartedAt), Delta(ReleasedAt, DraftAt), Delta(ReleasedAt, CandidateAt), Delta(AdoptAt, AdoptedAt),
                Delta(ReleasedAt, ReviewAt), Delta(ManualAt, ReviewAt),
                Delta(AllowedAt, ReadAt), Delta(CancelAt, EditableAt), QueryCount, ResultCorrect ? "是" : "否",
                ActivationCount, InputCount, PanelDeactivated };
            csv.WriteLine(string.Join(",", values.Select(value => "\"" + (value?.ToString() ?? "").Replace("\"", "\"\"") + "\"")));
        }

        private static string Delta(long start, long end) => start != 0 && end >= start
            ? ((end - start) * 1000d / Stopwatch.Frequency).ToString("0.00", CultureInfo.InvariantCulture) : "";
    }
}
