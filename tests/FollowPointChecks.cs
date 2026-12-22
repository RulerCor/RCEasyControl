using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

internal static class FollowPointChecks
{
    const string Locate = "查询按钮在哪？";
    const string Follow = "帮我点刚才那个";
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        const string prefix = "RCEasyControl-RangeChecks-";
        var name = new StringBuilder(120);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _))
        {
            Console.Error.WriteLine("请用 PrivateRun 创建隔离桌面。");
            return 2;
        }
        foreach (var key in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + key, null, EnvironmentVariableTarget.Process);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            Console.Error.WriteLine(e.Exception);
            app.Shutdown(1);
        };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            var cases = new (string Name, Func<Rig, Task> Run)[]
            {
                ("文字引导、只读指示和逐次确认", TextAndGuide),
                ("合成语音草稿经保留和明确提交", VoiceDraft),
                ("合成语音歧义保留原话并拦截", AmbiguousVoice),
                ("拒绝并停止、单次核对", DeclineAndStop),
                ("否定、疑问和复合指令", NegativeAndCompound),
                ("重名未选择与新增重名", Ambiguous),
                ("复核打开后同址重建控件", Recreated),
                ("确认后位置移动", MovedAfterAccept),
                ("切换目标后切回", TargetSwitch),
                ("切换路线和引擎后切回", ModeSwitch),
                ("收起重开与等待确认时收起", HideAndReopen),
                ("读取前和确认后过期", Expired),
                ("高风险与语义不明按钮", Risk),
                ("后台拒绝 UIA、允许定向消息", Background),
                ("先定位再开关、同状态、批准时变化与实际回读", LinkedSwitch),
                ("两块面板各自核对", ParallelPanels)
            };
            int passed = 0;
            foreach (var check in cases)
            {
                try
                {
                    using (var rig = new Rig())
                        await check.Run(rig);
                    passed++;
                    Console.WriteLine("通过  " + check.Name);
                }
                catch (Exception error) { Console.Error.WriteLine("失败  " + check.Name + "\n" + error); }
            }
            Console.WriteLine("FollowPointChecks {0}/{1}", passed, cases.Length);
            app.Shutdown(passed == cases.Length ? 0 : 1);
        }));
        return app.Run();
    }

    static async Task TextAndGuide(Rig rig)
    {
        await rig.Refuse("帮我点它", "请先选中");
        await rig.Locate();
        Require(rig.Panel.FollowText.Text == "", "位置请求完成后可直接输入下一句。");
        await rig.Submit("帮 我 点 它", true);
        Require(!rig.Panel.FollowSheet && rig.Primary.Clicks == 0 && rig.State.Contains("控件列表"), "只指示位置。");
        await rig.Review(Follow);
        Require(rig.Primary.Clicks == 0 && rig.Secondary.Clicks == 0, "未经确认不得投递。");
        await rig.Accept();
        Require(rig.Primary.Clicks == 1 && rig.Secondary.Clicks == 0 && rig.State.Contains("重新读取窗口"),
            "只点击原练习按钮一次并回读。");
    }

    static async Task VoiceDraft(Rig rig)
    {
        await rig.Locate();
        await Speech(rig, null);
        await rig.Review(rig.Panel.FollowText.Text);
        Require(rig.Primary.Clicks == 0, "已保留的草稿仍须独立核对。");
        await rig.Accept();
        Require(rig.Primary.Clicks == 1, "语音经审核后才执行一次。");
    }

    static async Task AmbiguousVoice(Rig rig)
    {
        await rig.Locate();
        await Speech(rig, "不要点它");
        Require(rig.Panel.FollowText.Text == Follow, "歧义备选不得替换原话。");
        await rig.Refuse(Follow, "听写需要核实");
    }

    static async Task Speech(Rig rig, string alternative, string transcript = Follow)
    {
        rig.Panel.FollowVoicePreview = true;
        var capture = new SpokenFixture();
        rig.Panel.FlowFactory = () => new VoiceFlow(_ => capture,
            (delay, tick) => new Timer(_ => tick(), null, delay, Timeout.InfiniteTimeSpan));
        Click(rig.Panel.FollowButton("TalkMic"));
        await Within(capture.Started.Task);
        await Task.Run(() => capture.Feed(transcript, alternative));
        await Until(() => rig.Panel.FollowDraft == transcript, "等待语音草稿");
        Require(rig.Primary.Clicks == 0 && !rig.Panel.FollowSheet && !rig.Panel.FollowButton("TalkAction").IsEnabled,
            "连续语音先保留草稿。");
        Click(rig.Panel.FollowButton("KeepDraft"));
        Require(capture.Disposed, "模拟识别器已释放。");
    }

    static async Task DeclineAndStop(Rig rig)
    {
        await rig.Locate();
        await rig.Review(Follow);
        Click(rig.Panel.Get<Button>("Decline"));
        await rig.Idle();
        await rig.Refuse(Follow, "已用于一次核对");
        await rig.Locate();
        await rig.Review("帮我点它");
        Click(rig.Panel.Get<Button>("Accept"));
        Click(rig.Panel.Get<Button>("Stop"));
        await rig.Idle();
        Require(rig.Primary.Clicks == 0 && rig.State.Contains("已停止"), "确认回调与停止同一调度回合不得送达。");
    }

    static async Task NegativeAndCompound(Rig rig)
    {
        Require(FollowPoint.Parse("点击其他查询") == FollowPoint.Request.None, "明确的普通控件名称应走原提交路径。");
        await rig.Locate();
        foreach (var text in new[] { "不要帮我点它", "帮我点刚才那个吗？", "帮我点它？", "帮我点它或者另一个",
            "帮我点它\n点击 查询", "帮我点\u2028它", "别点刚才那个，点搜索", "不要点它。", "帮我点他", "don't click it" })
            await rig.Refuse(text, "可能包含否定");
        await rig.Refuse(Follow, "重新指定");
    }

    static async Task Ambiguous(Rig rig)
    {
        await rig.Locate();
        var twin = rig.Primary.Add("查询", "副按钮", 126);
        await rig.Refuse(Follow, "同名控件");
        rig.Start(Locate, true);
        await Until(() => rig.Panel.FollowSheet, "等待重名候选");
        Require(rig.SheetTitle == "选择要标记的位置" && !rig.Panel.Get<Button>("Accept").IsEnabled,
            "重名必须先选位置。");
        Click(rig.Panel.Get<Button>("Decline"));
        await rig.Idle();
        await rig.Refuse(Follow, "重新指定");
        Require(rig.Primary.Clicks == 0 && twin.IsEnabled, "未选择重名控件就返回。");
    }

    static async Task Recreated(Rig rig)
    {
        await rig.Locate();
        await rig.Review(Follow);
        rig.Primary.ReplaceQuery();
        await rig.Accept();
        rig.Rejected("位置已变化");
    }

    static async Task MovedAfterAccept(Rig rig)
    {
        await rig.Locate();
        await rig.Review(Follow);
        Click(rig.Panel.Get<Button>("Accept"));
        Canvas.SetLeft(rig.Primary.Query, 64);
        rig.Primary.Window.UpdateLayout();
        await rig.Idle();
        rig.Rejected("位置已变化");

        await rig.Locate();
        await rig.Review(Follow);
        Click(rig.Panel.Get<Button>("Accept"));
        rig.Primary.Add("查询", "后来加入", 148);
        await rig.Idle();
        rig.Rejected("同名控件");
    }

    static async Task TargetSwitch(Rig rig)
    {
        await rig.Locate();
        rig.Picker.SelectedItem = rig.Secondary.Target;
        await rig.Refuse(Follow, "目标或会话已变化");
        rig.Picker.SelectedItem = rig.Primary.Target;
        await rig.Refuse(Follow, "目标或会话已变化");
    }

    static async Task ModeSwitch(Rig rig)
    {
        await rig.Locate();
        rig.Mode("Automatic");
        rig.Compatible();
        await rig.Refuse(Follow, "模式或授权已变化");
        await rig.Locate();
        rig.Mode("Model");
        await rig.Refuse(Follow, "当前模式");
        rig.Mode("Local");
        await rig.Refuse(Follow, "模式或授权已变化");
        await rig.Locate();
        await rig.Review(Follow);
        rig.Mode("Automatic");
        await rig.Idle();
        rig.Rejected("模式或授权已变化");
    }

    static async Task HideAndReopen(Rig rig)
    {
        await rig.Locate();
        Click(rig.Panel.FollowButton("HideCompanion"));
        Click(rig.Panel.Get<Button>("Companion"));
        await rig.Refuse(Follow, "浮窗已收起");
        await rig.Locate();
        await rig.Review(Follow);
        Click(rig.Panel.FollowButton("HideCompanion"));
        await rig.Idle();
        rig.Rejected("浮窗已收起");
        Click(rig.Panel.Get<Button>("Companion"));
        await rig.Refuse(Follow, "浮窗已收起");
    }

    static async Task Expired(Rig rig)
    {
        await rig.Locate();
        rig.Panel.FollowClock = () => DateTime.UtcNow.AddMinutes(2);
        await rig.Refuse(Follow, "已过期");
        rig.Panel.FollowClock = () => DateTime.UtcNow;
        await rig.Locate();
        await rig.Review(Follow);
        rig.Panel.FollowClock = () => DateTime.UtcNow.AddMinutes(2);
        await rig.Accept();
        rig.Rejected("已过期");
    }

    static async Task Risk(Rig rig)
    {
        foreach (var label in new[] { "删除", "刷新" })
        {
            rig.Primary.Add(label, label, 139);
            await rig.Submit(label + "按钮在哪", true);
            Require(rig.State.Contains("控件列表"), "风险标签仍可用于只读引导。");
            await rig.Refuse(Follow, "无法确认该按钮只用于查询或查看");
        }
    }

    static async Task Background(Rig rig)
    {
        rig.Mode("Guide");
        await rig.Locate();
        await rig.Refuse(Follow, "后台模式已停止");

        using var form = new Forms.Form { Text = "定向消息练习", Width = 290, Height = 210, ShowInTaskbar = false };
        Forms.Button NewButton() => new Forms.Button { Text = "查询", FlatStyle = Forms.FlatStyle.System, Width = 100, Top = 38, Left = 24 };
        using var button = NewButton();
        int presses = 0;
        button.Click += (_, __) => presses++;
        form.Controls.Add(button);
        form.Show();
        var target = NewTarget(form.Handle, form.Text);
        rig.Picker.ItemsSource = new[] { target };
        rig.Picker.SelectedItem = target;
        await rig.Locate();
        await rig.Review(Follow);
        Require(presses == 0 && rig.Panel.FollowScope.Strict &&
            rig.Panel.FollowScope.Target == target && rig.Panel.FollowFrame.View.items.Any(i => i.op == "press" && i.direct),
            "后台模式中的练习按钮支持定向消息。");
        await rig.Accept();
        Require(presses == 1 && rig.State.Contains("重新读取窗口"), "允许后只投递一次定向点击。");
        await rig.Locate();
        await rig.Review(Follow);
        button.Dispose();
        using var replacement = NewButton();
        replacement.Click += (_, __) => presses++;
        form.Controls.Add(replacement);
        await rig.Accept();
        rig.Rejected("位置已变化");
        Require(presses == 1, "同址重建的定向按钮没有收到旧指令。");
    }

    static async Task LinkedSwitch(Rig rig)
    {
        foreach (var bad in new[] { "不要打开它", "别帮我关闭它", "打开它然后关掉它", "打开它？", "turn it on again", "don't turn it off" })
            Require(FollowPoint.Parse(bad) == FollowPoint.Request.Unclear, "错误的开关指代 " + bad);
        Require(FollowPoint.Parse("请 帮 我 把 它 打 开") == FollowPoint.Request.TurnOn &&
            FollowPoint.Parse("取消勾选它") == FollowPoint.Request.TurnOff &&
            FollowPoint.Parse("turn it off") == FollowPoint.Request.TurnOff, "开关文字解析错误");

        using var form = new Forms.Form { Text = "设置练习", Width = 290, Height = 230, ShowInTaskbar = false };
        using var box = new Forms.CheckBox { Text = "只看直达", Top = 42, Left = 24, AutoSize = true };
        form.Controls.Add(box);
        int presses = 0;
        bool revert = false;
        box.Click += (_, __) => { presses++; if (revert) box.Checked = false; };
        form.Show();
        var target = NewTarget(form.Handle, form.Text);
        rig.Picker.ItemsSource = new[] { target };
        rig.Picker.SelectedItem = target;
        rig.Mode("Guide");
        async Task LocateBox()
        {
            await rig.Submit(box.Text + "在哪", true);
            Require(rig.State.Contains("控件列表"), "没有标出复选框 " + rig.State);
        }
        async Task ReviewBox(string text, bool desired)
        {
            rig.Start(text, false);
            await Until(() => rig.Panel.FollowSheet || !rig.Panel.FollowBusy, "等待开关核对");
            string expected = desired ? "目标为勾选" : "目标为取消勾选";
            Require(rig.Panel.FollowSheet && rig.Panel.FollowScope.Strict &&
                rig.Panel.Get<StackPanel>("SheetBody").Children.OfType<TextBlock>().Any(b =>
                    b.Text.Contains(box.Text) && b.Text.Contains(expected)), "未显示目标状态 " + text + " / " + rig.State);
        }

        await LocateBox();
        await rig.Submit("关闭它", false);
        Require(rig.State.Contains("无需操作") && presses == 0 && !box.Checked, "同状态重复执行 " + rig.State);
        await LocateBox();
        await rig.Refuse("帮我点它", "请明确说");
        rig.Panel.FollowText.Clear();
        await Speech(rig, null, "请帮我把它打开");
        await ReviewBox(rig.Panel.FollowText.Text, true);
        Require(presses == 0 && !box.Checked, "批准前不得操作");
        await rig.Accept();
        Require(presses == 1 && box.Checked && rig.State.Contains("当前已勾选"), "开关动作没有回执 " + rig.State);

        await LocateBox();
        await rig.Submit("打开它", false);
        Require(presses == 1 && box.Checked && rig.State.Contains("无需操作"), "重复打开改变了状态");
        await LocateBox();
        await ReviewBox("取消勾选它", false);
        box.Checked = false;
        await rig.Accept();
        Require(presses == 1 && !box.Checked && rig.State.Contains("变化"), "确认中变化时发生投递 " + rig.State);

        box.Checked = true;
        await LocateBox();
        await ReviewBox("turn it off", false);
        await rig.Accept();
        Require(presses == 2 && !box.Checked && rig.State.Contains("当前未勾选"), "关闭状态未核对 " + rig.State);
        revert = true;
        await LocateBox();
        await ReviewBox("帮我打开它", true);
        await rig.Accept();
        Require(!box.Checked && presses == 3 && rig.State.Contains("无法核实"), "应用拒绝切换时没有保持不确定性 " + rig.State);
        await rig.Refuse("打开它", "一次核对");
        Require(presses == 3, "不确定后自动重试");
        box.Text = "删除历史";
        await LocateBox();
        await rig.Refuse("打开它", "仅支持状态明确");
        box.Text = "夜间模式";
        box.ThreeState = true;
        box.CheckState = Forms.CheckState.Indeterminate;
        await LocateBox();
        await rig.Refuse("关闭它", "仅支持状态明确");
        Require(presses == 3, "风险或不明确状态仍切换");
        box.ThreeState = false;
        box.Checked = false;
        box.Text = "深色模式";
        await LocateBox();
        await ReviewBox("打开它", true);
        using var sibling = new Forms.CheckBox { Text = "深色模式", Top = 78, Left = 24, AutoSize = true };
        form.Controls.Add(sibling);
        await rig.Accept();
        Require(presses == 3 && !sibling.Checked && !box.Checked && rig.State.Contains("同名"),
            "出现同名开关后仍切换 " + rig.State);
        form.Controls.Remove(sibling);
        box.Text = "深色模式 [On]";
        await LocateBox();
        await rig.Refuse("打开它", "仅支持状态明确");
        Require(presses == 3, "标签伪造的状态触发切换");
    }

    static async Task ParallelPanels(Rig first)
    {
        using var second = new Rig();
        await Task.WhenAll(first.Locate(), second.Locate());
        first.Start(Follow, false);
        second.Start(Follow, false);
        await Until(() => first.Panel.FollowSheet && second.Panel.FollowSheet, "并发复核");
        Click(first.Panel.Get<Button>("Decline"));
        await second.Accept();
        await first.Idle();
        Require(first.Primary.Clicks == 0 && second.Primary.Clicks == 1, "两面板的指代和确认相互独立。");
    }

    static void Click(Button button)
    {
        Require(button != null && button.IsEnabled && button.IsVisible, "测试按钮不可用 " + button?.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    static async Task Until(Func<bool> condition, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Require(watch.Elapsed < Limit, message);
            await Task.Delay(12);
        }
    }

    static async Task Within(Task task)
    {
        Require(await Task.WhenAny(task, Task.Delay(Limit)) == task, "等待测试事件超时。");
        await task;
    }

    static Target NewTarget(IntPtr handle, string title)
    {
        int pid = Process.GetCurrentProcess().Id;
        return new Target { H = handle, Pid = pid, Start = Native.Start(pid), Title = title, Exe = "自建练习" };
    }

    sealed class Practice : IDisposable
    {
        readonly Canvas content = new Canvas();
        internal readonly Window Window;
        internal readonly Target Target;
        internal Button Query;
        internal int Clicks;

        internal Practice(string title, int left)
        {
            Window = new Window
            {
                Title = title,
                Width = 320,
                Height = 270,
                ShowActivated = false,
                ShowInTaskbar = false,
                Left = left,
                Top = 50,
                Content = content,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            Query = Add("查询", "主按钮", 48);
            Window.Show();
            Window.UpdateLayout();
            Target = NewTarget(new WindowInteropHelper(Window).Handle, title);
        }

        internal Button Add(string label, string id, int top)
        {
            var button = new Button { Content = label, Width = 100, Height = 30 };
            AutomationProperties.SetAutomationId(button, id);
            Canvas.SetLeft(button, 32);
            Canvas.SetTop(button, top);
            button.Click += (_, __) => Clicks++;
            content.Children.Add(button);
            Window.UpdateLayout();
            return button;
        }

        internal void ReplaceQuery()
        {
            content.Children.Remove(Query);
            Query = Add("查询", "主按钮", 48);
        }

        public void Dispose() => Window.Close();
    }

    sealed class Rig : IDisposable
    {
        internal readonly Practice Primary = new Practice("位置练习甲", 40), Secondary = new Practice("位置练习乙", 380);
        internal readonly PanelUI Panel;
        internal ComboBox Picker => Panel.Get<ComboBox>("Picker");
        internal string State => Panel.Get<TextBlock>("State").Text;
        internal string SheetTitle => Panel.Get<TextBlock>("SheetTitle").Text;

        internal Rig()
        {
            string store = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "follow-fixture-" + Guid.NewGuid().ToString("N"));
            Panel = new PanelUI(false, new LocalStore(store), deferEnumeration: true,
                windows: () => new System.Collections.Generic.List<Target> { Primary.Target, Secondary.Target });
            Panel.FollowTestSetup();
            Panel.W.ShowActivated = Panel.W.ShowInTaskbar = false;
            Panel.W.Left = -12000;
            Panel.W.Top = -12000;
            Panel.W.Show();
            Picker.ItemsSource = new[] { Primary.Target, Secondary.Target };
            Picker.SelectedItem = Primary.Target;
            Compatible();
            Click(Panel.Get<Button>("Companion"));
        }

        internal void Mode(string name) => Panel.Get<RadioButton>(name).IsChecked = true;
        internal void Compatible()
        {
            Mode("Silent");
            Panel.Get<CheckBox>("Strict").IsChecked = false;
        }

        internal void Start(string text, bool guide)
        {
            Panel.FollowText.Text = text;
            Click(Panel.FollowButton(guide ? "TalkGuide" : "TalkAction"));
        }

        internal Task Idle() => Until(() => !Panel.FollowBusy && !Panel.FollowSheet, "等待结束 " + State);

        internal async Task Submit(string text, bool guide)
        {
            Start(text, guide);
            await Idle();
        }

        internal async Task Locate()
        {
            await Submit(FollowPointChecks.Locate, true);
            Require(State.Contains("控件列表") && Panel.FollowFrame?.View.image == null, "应标记练习按钮。" + State);
        }

        internal async Task Review(string text)
        {
            Start(text, false);
            await Until(() => Panel.FollowSheet || !Panel.FollowBusy, "等待操作核对");
            Require(Panel.FollowSheet && SheetTitle.StartsWith("确认控件操作", StringComparison.Ordinal) &&
                Panel.Get<StackPanel>("SheetBody").Children.OfType<TextBlock>().Any(b => b.Text.Contains("查询")),
                "操作核对必须指向查询控件。当前状态 " + State);
        }

        internal async Task Accept()
        {
            Click(Panel.Get<Button>("Accept"));
            await Idle();
        }

        internal async Task Refuse(string text, string status)
        {
            Start(text, false);
            await Until(() => Panel.FollowSheet || !Panel.FollowBusy, "等待拒绝");
            Rejected(status);
        }

        internal void Rejected(string status) => Require(!Panel.FollowSheet && Primary.Clicks == 0 &&
            Secondary.Clicks == 0 && State.Contains(status), "应回退 " + status + "。当前状态 " + State);

        public void Dispose()
        {
            Panel.W.Close();
            Secondary.Dispose();
            Primary.Dispose();
        }
    }

    sealed class SpokenFixture : PilotVoice.IContinuousRecognitionSession, PilotVoice.IFinalEvidenceSource
    {
        internal readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed;
        Action<string> segment;
        Action<Exception> completed;
        public PilotVoice.InputMeter Meter
        {
            get; set;
        }
        public PilotVoice.FinalEvidence Evidence
        {
            private get; set;
        }

        public bool StartContinuous(Action<string> receive, Func<bool> canStart, Action<Exception> finish)
        {
            if (!canStart())
                return false;
            segment = receive;
            completed = finish;
            Started.TrySetResult(true);
            return true;
        }
        internal void Feed(string text, string alternative)
        {
            Evidence.Record(text, 0.9f, () => alternative == null ? Array.Empty<(string, float)>() : new[] { (alternative, 0.88f) });
            segment(text);
            completed(null);
        }
        public void Finish() => completed(null);
        public Task StopContinuousAsync() => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
}

sealed partial class PanelUI
{
    internal void FollowTestSetup()
    {
        prefs.ReadStages = false;
        prefs.ReduceMotion = true;
        prefs.VoicePreview = false;
        C("Picture").IsChecked = false;
        FlowFactory = () => throw new InvalidOperationException("测试禁止访问话筒。");
        VoiceFactory = () => throw new InvalidOperationException("测试禁止访问话筒。");
    }
    internal bool FollowBusy => working;
    internal bool FollowSheet => InSheet;
    internal TextBox FollowText => phrase;
    internal string FollowDraft => draftSpeech;
    internal Frame FollowFrame => displayed;
    internal Session FollowScope => task;
    internal Func<DateTime> FollowClock
    {
        set => followNow = value;
    }
    internal bool FollowVoicePreview
    {
        set => prefs.VoicePreview = value;
    }
    internal Button FollowButton(string name)
    {
        if (name == "TalkGuide")
            return talkHintButton;
        if (name == "TalkAction")
            return talkAct;
        if (name == "TalkMic")
            return talkMic;
        if (name == "KeepDraft")
            return (Button)draftActions.Children[0];
        var dock = (DockPanel)((Border)companion.Content).Child;
        return ((DockPanel)dock.Children[0]).Children.OfType<Button>().Single(button => button.Name == name);
    }
}
