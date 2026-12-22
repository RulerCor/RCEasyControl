using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

static class SpeechAimChecks
{
    static int captures;
    static readonly List<double> latency = new List<double>();
    const string Locate = "查询按钮在哪";
    const string Fill = "在目的地输入上海";

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var name = new StringBuilder(128);
        const string prefix = "RCEasyControl-RangeChecks-";
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _))
        {
            Console.Error.WriteLine("请使用 PrivateRun 在隔离桌面启动。");
            return 2;
        }
        GraphicsBridge.InstallLifetimeFixture((_, emit) =>
        {
            Interlocked.Increment(ref captures);
            return emit();
        }, (_, __, ___) => 1, _ => { });
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            var cases = new (string name, Func<Task> run)[]
            {
                ("F8 手动读取后的真实控件行、画面、无干扰和松键清理", F8),
                ("否定、改口、重复、过期和同步取消", Withdrawals),
                ("重名、近音、相似名称、错误类型和过期坐标", Ambiguity),
                ("必须有手动读取和开启选项，过期画面只保留控件行", Authority),
                ("窗口身份、换窗、隐藏和迟到识别", Identity),
                ("画面与目标移动校验，筛选后不复用旧行", Geometry),
                ("现有 F9 文字预查及完整分句接入口的撤回", F9),
                ("另一面板隔离及重复定位用时", Performance)
            };
            int failed = 0;
            foreach (var item in cases)
            {
                try
                {
                    await item.run();
                    Console.WriteLine("通过 " + item.name);
                }
                catch (Exception e)
                {
                    failed++;
                    Console.Error.WriteLine("失败 " + item.name + " | " + e.GetType().Name + " | " + e.Message);
                }
            }
            if (latency.Count != 0)
            {
                var sorted = latency.OrderBy(x => x).ToArray();
                double Percentile(double q) => sorted[(int)Math.Ceiling(q * sorted.Length) - 1];
                Console.WriteLine("自建局部转写回调到 WPF 描边绘制，n={0}，p50={1:F1} ms，p95={2:F1} ms，max={3:F1} ms",
                    sorted.Length, Percentile(.5), Percentile(.95), sorted.Last());
            }
            Console.WriteLine("SpeechAimChecks {0}/{1}，手动读取调用内存画面后端 {2} 次", cases.Length - failed, cases.Length, captures);
            app.Shutdown(failed == 0 ? 0 : 1);
        }));
        return app.Run();
    }

    static async Task F8()
    {
        using var rig = new Rig();
        await rig.Read(picture: true);
        var panel = rig.Panel;
        panel.AimTestSelect("目的地");
        panel.AimTestAddInk();
        using var speech = await rig.Listen();
        var before = panel.AimTestSurface();
        var ink = panel.Get<Canvas>("Overlay").Children.Cast<UIElement>().ToArray();
        int reads = captures;
        speech.Partial(Locate);
        await Until(() => panel.AimTestDrawn("查询", true), "未绘出查询行及预览描边");
        Require(!panel.AimTestOutline("目的地", false), "听写定位盖在原选中项");
        Require(panel.AimTestSurface().Equals(before) &&
            ink.SequenceEqual(panel.Get<Canvas>("Overlay").Children.Cast<UIElement>()),
            "定位更改了原标注、预览、草稿、状态、选择或焦点");
        Require(captures == reads && rig.Form.Clicks == 0 && rig.Form.Destination.Text == "起始值", "定位触发了采集或目标操作");
        Evidence(panel.W);
        Require(panel.AimTestReleaseF8(), "F8 松键事件未由面板接收");
        Require(!panel.AimTestOutline("查询", true) && !panel.AimTestOutline("查询", false), "松键后仍留有描边");
        await Until(() => speech.Finishing.Task.IsCompleted, "没有进入尾句整理");
        speech.End("");
        await Until(() => !panel.AimTestListening, "听写未结束");
        Require(panel.Get<TextBox>("Input").Text == "保留的草稿" && rig.Form.Clicks == 0, "未定语音进入了草稿或执行");
        Console.WriteLine("证据 SpeechAimPanel.png，现有选中行和画布标注保留");
    }

    static async Task Withdrawals()
    {
        using var rig = new Rig();
        await rig.Read(picture: true);
        var panel = rig.Panel;
        using var speech = await rig.Listen();
        speech.Partial(Locate);
        await Until(() => panel.AimTestDrawn("查询", true), "初始查询定位");
        speech.Partial("不要查询按钮在哪");
        await Until(() => !panel.AimTestOutline("查询", true), "否定未撤回");
        await Quiet();
        Require(!panel.AimTestOutline("查询", false), "否定后重现");
        speech.Partial(Fill);
        await Until(() => panel.AimTestDrawn("目的地", true), "改口后未定位输入框");
        speech.Partial(Fill);
        await Until(() => !panel.AimTestOutline("目的地", true), "重复未撤回");
        await Quiet();
        Require(!panel.AimTestOutline("目的地", false), "重复快照重新出现");
        speech.Partial(Locate);
        speech.Partial("撤回");
        await Quiet();
        Require(!panel.AimTestOutline("查询", false), "撤回后消费了已排队的局部转写");
        speech.Partial(Locate);
        await Until(() => panel.AimTestDrawn("查询", false), "再次稳定定位");
        await Until(() => !panel.AimTestOutline("查询", false), "静默期限后仍可见", 1450);
        speech.Partial(Fill);
        await Until(() => panel.AimTestDrawn("目的地", false), "取消前定位");
        panel.AimTestCancel();
        Require(!panel.AimTestOutline("目的地", true) && !panel.AimTestOutline("目的地", false), "取消回调未同步清理");
        speech.Partial(Locate);
        await Until(() => !panel.AimTestListening, "取消后没有释放听写");
        Require(!panel.AimTestOutline("查询", false) && rig.Form.Destination.Text == "起始值", "迟到转写留下成品");
    }

    static async Task Ambiguity()
    {
        using var rig = new Rig();
        var panel = rig.Panel;
        foreach (string competitor in new[] { "查询", "查寻", "高级查询" })
        {
            rig.Form.Other.Text = competitor;
            await rig.Read();
            using var speech = await rig.Listen();
            speech.Partial(Locate);
            await Quiet();
            Require(!panel.AimTestOutline("查询", false), "重名、近音或相似名称产生描边：" + competitor);
            panel.AimTestCancel();
            await Until(() => !panel.AimTestListening, "歧义场景的听写没有释放");
        }
        rig.Form.Other.Text = "筛选";
        await rig.Read();
        using (var speech = await rig.Listen())
        {
            foreach (string words in new[] { "查寻按钮在哪", "在查询输入上海", "目的地按钮在哪",
                "在目的地输入上海还是北京", "在目的地输入上海然后点击查询" })
            {
                speech.Partial(words);
                await Quiet();
                Require(!panel.AimTestOutline("查询", false) && !panel.AimTestOutline("目的地", false),
                    "同音误识、错误角色或多意图未拦截：" + words);
            }
            rig.Form.Query.Left += 45;
            speech.Partial(Locate);
            await Quiet();
            Require(!panel.AimTestOutline("查询", false), "实时控件坐标变化仍定位旧行");
            panel.AimTestCancel();
            await Until(() => !panel.AimTestListening, "坐标变更场景的听写没有释放");
        }
    }

    static async Task Geometry()
    {
        using var rig = new Rig();
        var panel = rig.Panel;
        await rig.Read(picture: true);
        using var speech = await rig.Listen();
        speech.Partial(Locate);
        await Until(() => panel.AimTestDrawn("查询", false) && panel.AimTestDrawn("查询", true), "移动前没有描边");
        var filter = panel.Get<TextBox>("Filter");
        filter.Text = "目的地";
        await Until(() => !panel.AimTestOutline("查询", false), "筛选后描边仍在旧行");
        Require(panel.AimTestDrawn("查询", true) && filter.Text == "目的地", "筛选被覆盖或预览提前撤回");
        filter.Clear();
        await Until(() => panel.Get<ListBox>("Controls").Items.Count == 3, "没有恢复控件列表");
        Require(!panel.AimTestOutline("查询", false), "旧快照把新容器重新标记");
        rig.Form.Left += 65;
        await Until(() => !panel.AimTestOutline("查询", true), "窗口移位后画面仍保留旧描边");
        panel.AimTestCancel();
        await Until(() => !panel.AimTestListening, "几何场景的听写没有释放");
    }

    static async Task Authority()
    {
        using var rig = new Rig();
        var panel = rig.Panel;
        await rig.Read(picture: true);
        panel.AimTestDropAuthority();
        await NoAim(rig, "没有手动读取凭据");
        await rig.Read(picture: true);
        panel.AimTestEnable(false);
        await NoAim(rig, "选项已关闭");
        panel.AimTestEnable(true);
        panel.AimTestAge(TimeSpan.FromSeconds(9));
        using (var speech = await rig.Listen())
        {
            speech.Partial(Locate);
            await Until(() => panel.AimTestDrawn("查询", false), "旧画面场景应能用新核对的控件行");
            Require(!panel.AimTestOutline("查询", true), "使用了超期画面");
            panel.AimTestCancel();
            await Until(() => !panel.AimTestListening, "过期画面场景的听写没有释放");
        }
        panel.AimTestAge(TimeSpan.FromSeconds(31));
        await NoAim(rig, "手动读取已过期");
    }

    static async Task NoAim(Rig rig, string message)
    {
        using var speech = await rig.Listen();
        speech.Partial(Locate);
        await Quiet();
        Require(!rig.Panel.AimTestOutline("查询", false) && !rig.Panel.AimTestOutline("查询", true), message + "仍有描边");
        rig.Panel.AimTestCancel();
        await Until(() => !rig.Panel.AimTestListening, "听写没有释放");
    }

    static async Task Identity()
    {
        using var rig = new Rig();
        var panel = rig.Panel;
        await rig.Read(picture: true);
        using (var speech = await rig.Listen())
        {
            speech.Partial(Locate);
            await Until(() => panel.AimTestDrawn("查询", true), "身份失配前定位");
            rig.Form.Identity.Start++;
            await Until(() => !panel.AimTestOutline("查询", false) && !panel.AimTestOutline("查询", true), "进程身份变更未撤回");
            rig.Form.Identity.Start--;
            panel.AimTestCancel();
            await Until(() => !panel.AimTestListening, "身份变更场景的听写没有释放");
        }
        using (var speech = await rig.Listen())
        {
            speech.Partial(Locate);
            await Until(() => panel.AimTestDrawn("查询", true), "隐藏前定位");
            panel.W.Hide();
            Require(!panel.AimTestOutline("查询", true) && !panel.AimTestOutline("查询", false), "主面板隐藏未同步清理");
            panel.W.Show();
            speech.Partial(Fill);
            await Until(() => panel.AimTestDrawn("目的地", false), "换窗之前定位");
            var picker = panel.Get<ComboBox>("Picker");
            picker.SelectedIndex = -1;
            Require(!panel.AimTestOutline("目的地", true), "换窗之后旧图残留");
            picker.SelectedIndex = 0;
            speech.Partial(Locate);
            await Quiet();
            Require(!panel.AimTestOutline("查询", false), "切回窗口后迟到结果恢复描边");
            panel.AimTestCancel();
            await Until(() => !panel.AimTestListening, "换窗场景的听写没有释放");
        }
    }

    static async Task F9()
    {
        using var rig = new Rig();
        await rig.Read();
        var panel = rig.Panel;
        var source = new Continuous();
        var talk = panel.AimTestStartTalk(source);
        await Until(() => source.Started.Task.IsCompleted, "F9 没有开始模拟分句");
        source.Segment(Locate);
        await Until(() => panel.AimTestTalkWords.Contains("候选"), "F9 原有文字预查未显示候选");
        await Until(() => panel.AimTestDrawn("查询", false), "完整分句在 F9 中未定位");
        source.Segment("撤回上一句");
        await Until(() => !panel.AimTestTalkWords.Contains("候选") && !panel.AimTestOutline("查询", false), "F9 撤回后仍留有候选或描边");
        await Quiet();
        Require(!panel.AimTestOutline("查询", false) && rig.Form.Clicks == 0, "撤回后旧描边复活或应用收到点击");
        source.Segment("点击查询");
        await Until(() => panel.AimTestTalkWords.Contains("候选"), "F9 未保留普通候选文字");
        Require(!panel.AimTestOutline("查询", false), "单纯的点击候选不应出现定位描边");
        panel.AimTestStopTalk();
        await talk;

        await panel.AimTestFullDraftFeed(async (send, undo, discard) =>
        {
            send();
            await Until(() => panel.AimTestDrawn("查询", false), "完整分句未描边");
            undo();
            Require(!panel.AimTestOutline("查询", false), "撤回把之前的分句重新定位");
            await Quiet();
            Require(!panel.AimTestOutline("查询", false), "撤回复活旧描边");
            send();
            await Until(() => panel.AimTestDrawn("查询", false), "撤回之后未能处理新分句");
            discard();
            Require(!panel.AimTestOutline("查询", false), "结束完整分句预查后残留");
        });
    }

    static async Task Performance()
    {
        using var rig = new Rig();
        using var other = new Rig();
        await rig.Read();
        int initial = captures;
        using var speech = await rig.Listen();
        for (int sample = 0; sample < 12; sample++)
        {
            var watch = Stopwatch.StartNew();
            var label = sample % 2 == 0 ? "查询" : "目的地";
            speech.Partial(sample % 2 == 0 ? Locate : Fill);
            Task competingRead = sample == 0 ? other.Read() : Task.CompletedTask;
            await Until(() => rig.Panel.AimTestDrawn(label, false), "性能样本没有绘制");
            latency.Add(watch.Elapsed.TotalMilliseconds);
            await competingRead;
            Require(!other.Panel.AimTestOutline(label, false), "另一面板收到非本次会话描边");
        }
        Require(captures == initial, "仅控件定位产生额外截图");
        rig.Panel.AimTestCancel();
        await Until(() => !rig.Panel.AimTestListening, "性能场景的听写没有释放");
    }

    static Task Quiet() => Task.Delay(350);
    static async Task Until(Func<bool> condition, string failure, int limit = 2500)
    {
        var time = Stopwatch.StartNew();
        while (!condition() && time.ElapsedMilliseconds < limit)
            await Task.Delay(10);
        Require(condition(), failure);
    }

    internal static void Require(bool ok, string detail)
    {
        if (!ok)
            throw new InvalidOperationException(detail);
    }

    static void Evidence(Window window)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SpeechAimPanel.png"));
        png.Save(stream);
    }

    sealed class Rig : IDisposable
    {
        internal readonly FormFixture Form = new FormFixture();
        internal readonly PanelUI Panel;

        internal Rig()
        {
            Form.Show();
            using var process = Process.GetCurrentProcess();
            Form.Identity = new Target { H = Form.Handle, Pid = process.Id, Start = Native.Start(process.Id), Title = Form.Text, Exe = "夹具" };
            var store = new LocalStore(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "仅测试设置"));
            Panel = new PanelUI(false, store, true, () => new List<Target> { Form.Identity });
            Panel.AimTestSetup(Form.Identity);
        }

        internal async Task Read(bool picture = false)
        {
            await Panel.AimTestRead(picture);
            await Until(() => Panel.AimTestHasRead && Panel.AimTestImage == picture, "手动读取未产生预期授权或画面", 5000);
        }

        internal async Task<OneShot> Listen()
        {
            var speech = new OneShot();
            Panel.AimTestStart(speech);
            await Until(() => speech.Started.Task.IsCompleted, "模拟听写未开始");
            return speech;
        }

        public void Dispose()
        {
            Panel.AimTestCancel();
            Panel.W.Close();
            Form.Dispose();
        }
    }

    sealed class FormFixture : Forms.Form
    {
        internal readonly Forms.Button Query = new Forms.Button { Text = "查询", Left = 20, Top = 64, Width = 100 };
        internal readonly Forms.Button Other = new Forms.Button { Text = "筛选", Left = 132, Top = 64, Width = 100 };
        internal readonly Forms.TextBox Destination = new Forms.TextBox { Text = "起始值", AccessibleName = "目的地", Left = 20, Top = 20, Width = 212 };
        internal Target Identity;
        internal int Clicks;
        protected override bool ShowWithoutActivation => true;

        internal FormFixture()
        {
            Text = "语音定位夹具";
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            // Keep the button row inside the client area even when DPI enlarges the title bar.
            Location = new System.Drawing.Point(30, 36);
            ClientSize = new System.Drawing.Size(282, 132);
            Controls.AddRange(new Forms.Control[] { Destination, Query, Other });
            Query.Click += (_, __) => Clicks++;
            Other.Click += (_, __) => Clicks++;
        }
    }

    sealed class OneShot : PilotVoice.IRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>();
        internal readonly TaskCompletionSource<bool> Finishing = new TaskCompletionSource<bool>();
        Action<string> partial;
        Action<string, Exception> end;
        public bool Start(bool hold, Action<string> update, string[] hints, Func<bool> allow, Action<string, Exception> complete)
        {
            if (!allow())
                return false;
            partial = update;
            end = complete;
            Started.TrySetResult(hold);
            return true;
        }
        internal void Partial(string text) => partial(text);
        internal void End(string text) => end(text, null);
        public void Finish() => Finishing.TrySetResult(true);
        public void Cancel() => End("");
        public void Dispose()
        {
        }
    }

    sealed class Continuous : PilotVoice.IContinuousRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>();
        internal Action<string> Segment;
        public PilotVoice.InputMeter Meter
        {
            get; set;
        }
        public bool StartContinuous(Action<string> segment, Func<bool> allow, Action<Exception> ended)
        {
            if (!allow())
                return false;
            Segment = segment;
            Started.TrySetResult(true);
            return true;
        }
        public void Finish()
        {
        }
        public Task StopContinuousAsync() => Task.CompletedTask;
        public void Dispose()
        {
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
}

sealed partial class PanelUI
{
    internal void AimTestSetup(Target identity)
    {
        prefs.ReadStages = false;
        prefs.ReduceMotion = true;
        prefs.Voice = "";
        prefs.VoicePreview = true;
        W.ShowActivated = W.ShowInTaskbar = false;
        W.WindowStartupLocation = WindowStartupLocation.Manual;
        W.Left = -12000;
        W.Top = -9000;
        W.Show();
        SetCompact(false);
        picker.ItemsSource = new[] { identity };
        picker.SelectedIndex = 0;
        input.Text = "保留的草稿";
    }
    internal Task AimTestRead(bool picture)
    {
        C("Picture").IsChecked = picture;
        C("Ocr").IsChecked = C("Points").IsChecked = false;
        var read = Local(true, false);
        poll.Stop();
        return read;
    }
    internal bool AimTestHasRead => displayed != null && speechAuthority?.View == displayed.View;
    internal bool AimTestImage => displayed?.View.image != null;
    internal void AimTestDropAuthority() => RevokeSpeechChoice();
    internal void AimTestAge(TimeSpan age)
    {
        displayed.View.created = DateTime.UtcNow - age;
        AuthorizeSpeechChoice(displayed);
    }
    internal void AimTestEnable(bool enable) => prefs.VoicePreview = enable;
    internal void AimTestStart(PilotVoice.IRecognitionSession source)
    {
        VoiceFactory = () => new PilotVoice(_ => source, TimeSpan.FromSeconds(8));
        _ = Dictate(F8Key);
        // 用已隔离 WPF 面板的路由事件松键，停用测试中的物理按键轮询。
        heldPoll?.Stop();
    }
    internal bool AimTestListening => voiceCancel != null;
    internal bool AimTestReleaseF8()
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(W), 0, Key.F8)
        {
            RoutedEvent = Keyboard.PreviewKeyUpEvent,
            Source = W
        };
        W.RaiseEvent(args);
        return args.Handled;
    }
    internal void AimTestCancel() => CancelVoice();
    internal Task AimTestStartTalk(PilotVoice.IContinuousRecognitionSession source)
    {
        ToggleCompanion();
        FlowFactory = () => new VoiceFlow(_ => source, (delay, tick) => new Timer(_ => tick(), null, delay, Timeout.InfiniteTimeSpan));
        var listening = TalkOrListen();
        poll.Stop();
        return listening;
    }
    internal void AimTestStopTalk() => InterruptTalk(VoiceFlowEnd.Cancelled);
    internal string AimTestTalkWords => talkSpeech.Text;
    internal async Task AimTestFullDraftFeed(Func<Action, Action, Action, Task> run)
    {
        using var probe = new SpeechPreview(this, () => true, _ => { });
        VoiceFlowDraft current = null;
        void Send(VoiceFlowCommand command)
        {
            var draft = current = new VoiceFlowDraft(new List<string> { "查询按钮在哪" }, command);
            probe.Feed(draft, () => ReferenceEquals(current, draft));
        }
        await run(() => Send(VoiceFlowCommand.None), () => Send(VoiceFlowCommand.Undo), probe.Dispose);
    }
    internal void AimTestSelect(string name) => list.SelectedItem = list.Items.OfType<Row>().First(row => row.Control?.name == name);
    internal void AimTestAddInk()
    {
        strokes.Add(new Ink { Tool = BrushTool.Box, Points = new[] { new Point(.1, .1), new Point(1.4, 1.4) } });
        DrawMarker();
    }
    internal object AimTestSurface() => (list.SelectedItem, marker, word, point, input.Text, T("State").Text, strokes.Count,
        Part: Keyboard.FocusedElement, IsActive: W.IsActive, Image: preview.Source, Ink: overlay.Children.Count);

    SpeechAim.Outline AimTestFind(string name, bool picture)
    {
        var item = list.Items.OfType<Row>().FirstOrDefault(row => row.Control?.name == name);
        UIElement element = picture ? overlay : item == null ? null : list.ItemContainerGenerator.ContainerFromItem(item) as UIElement;
        if (element == null)
            return null;
        return AdornerLayer.GetAdornerLayer(element)?.GetAdorners(element)?.OfType<SpeechAim.Outline>().SingleOrDefault();
    }
    internal bool AimTestOutline(string name, bool picture) => AimTestFind(name, picture) != null;
    internal bool AimTestDrawn(string name, bool picture)
    {
        var outline = AimTestFind(name, picture);
        if (outline == null || outline.Area().IsEmpty || VisualTreeHelper.GetDrawing(outline)?.Bounds.IsEmpty != false)
            return false;
        SpeechAimChecks.Require(!outline.IsHitTestVisible && !outline.Focusable, "描边可以拦截输入");
        return true;
    }
}
