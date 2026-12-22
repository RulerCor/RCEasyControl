using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using static OffscreenPanelChecks;

internal static class WordReviewChecks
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
        return Run(args, nameof(WordReviewChecks), F8SingleReview, CompactBatchReview, AfterEarlierWrite,
            CompanionDraft, StaleDraft, StopAcrossPanels, ProtectedTarget);
    }

    static async Task F8SingleReview(LocalStore store)
    {
        using var target = new Fixture("关键词");
        var panel = Open(store, target);
        var editor = Input(panel);
        await Within(panel.Local(true, false), "未读取夹具编辑框");
        Require(Field<object>(panel, "speechAuthority") != null, "需要实际读取授权");

        const string heard = "植物图件";
        const string corrected = "植物图鉴";
        var fake = new Recognition();
        panel.VoiceFactory = () => new PilotVoice(_ => fake, TimeSpan.FromSeconds(8));
        Require(KeyEvent(panel, Key.F8), "未收到 F8 按下");
        Field<DispatcherTimer>(panel, "heldPoll").Stop();
        await Within(fake.Started.Task, "未启动合成识别");
        Require(KeyEvent(panel, Key.F8, up: true), "未收到 F8 松开");
        await Within(fake.Finishing.Task, "未收尾合成识别");
        fake.End("在关键词输入" + heard);
        await WaitUntil(() => Field<PilotVoice>(panel, "voice") == null, "听写结果未释放");
        Require(editor.Text.EndsWith(heard, StringComparison.Ordinal) && target.Writes == 0, "首选听写应原样留在草稿");

        string initial = editor.Text;
        var run = panel.Local(false, false);
        await Review(panel, heard);
        var labels = InReview(panel).OfType<TextBlock>().Select(block => block.Text);
        Require(labels.Any(s => s.Contains("关键词")) && labels.Any(s => s.Contains("同音字")) &&
            labels.Any(s => s.Contains("4 个字符")), "核对缺少控件、长度或听写提醒");
        Require(target.Writes == 0, "核对前发生投递");
        Click(Edits(panel).Single());
        Click(panel, "Accept");
        await Within(run, "修改后任务应结束");
        Require(editor.Text == initial && editor.SelectedText == heard && !editor.IsReadOnly && target.Writes == 0 &&
            !Visible(panel, "Shade"), "修改应拒绝原操作并选中值");

        editor.SelectedText = corrected;
        run = panel.Local(false, false);
        await Review(panel, corrected);
        Require(target.Writes == 0, "修改后需要再确认");
        Click(panel, "Accept");
        await Within(run, "已确认的修改没有完成");
        Require(target.Writes == 1 && target.Edits[0].Text == corrected, "只应写入确认后的修改");
        var log = panel.Get<TextBox>("Log").Text;
        Require(!log.Contains(heard) && !log.Contains(corrected), "任务记录不得包含填写值");
    }

    static async Task CompactBatchReview(LocalStore store)
    {
        using var target = new Fixture("编号", "短语", "混合", "金额", "长串", "重复");
        var panel = Open(store, target);
        if (!Field<bool>(panel, "compact"))
            Click(panel, "Compact");
        var editor = Input(panel);
        const string mixed = "lI0O ０混A";
        const string amount = "￥1,234.50元";
        string longValue = new string('X', 1995) + "Á😀末";
        editor.Text = "  在 「编号」 输入 0007  \r\n\r\n" +
            "在 「短语」 输入 零零零七\n在 「混合」 输入 " + mixed +
            "\r在 「金额」 输入 " + amount + "\r\n在 「长串」 输入 " + longValue +
            "\nTyPe 「重复」 0007 \r\n点击 检索  ";
        string original = editor.Text;
        var run = panel.Local(false, false);
        await Review(panel, "0007", "零零零七", mixed, amount, longValue, "0007");

        var labels = InReview(panel).OfType<TextBlock>().Select(block => block.Text).ToArray();
        Require(labels.Any(s => s.Contains("数字 4 位")) && labels.Any(s => s.Contains("中文数码字 4 个")) &&
            labels.Any(s => s.Contains("数字 6 位")) && labels.Any(s => s.Contains("1998 个字符")) &&
            labels.Any(s => s.Contains("执行") && s.Contains("检索")), "批量缺少位数、字符数或非填写动作");
        var guides = InReview(panel).OfType<Expander>().ToArray();
        guides[0].IsExpanded = guides[1].IsExpanded = guides[2].IsExpanded = guides[3].IsExpanded = true;
        var details = InReview(panel).OfType<TextBlock>().Where(block => block.Name == "ReviewCharacters").ToArray();
        Require(details[0].Text == "1 0　2 0　3 0　4 7" && details[1].Text == "1 零　2 零　3 零　4 七" &&
            details[2].Text == "1 小写 l　2 大写 I　3 0　4 大写 O　5 空格　6 全角 ０　7 混　8 大写 A" &&
            details[3].Text.Contains("7 .　8 5　9 0"), "逐字提示改变了数字、中文、大小写或标点");

        var scroll = panel.Get<ScrollViewer>("SheetScroll");
        panel.W.UpdateLayout();
        scroll.ScrollToEnd();
        await Drain();
        var longBlock = InReview(panel).OfType<TextBlock>().Single(block => block.Name == "ReviewValue" && block.Text == longValue);
        Require(longBlock.ActualHeight > 300 && longBlock.ActualWidth <= scroll.ViewportWidth &&
            scroll.ScrollableHeight > 0 && scroll.VerticalOffset > 0, "紧凑核对中长串没有完整换行或滚动");
        Require(target.Writes == 0 && target.Clicks == 0, "批量核对前不得投递");
        Click(Edits(panel).Last());
        await Within(run, "修改批量值应结束整个待核对任务");
        Require(editor.Text == original && editor.SelectedText == "0007" &&
            editor.SelectionStart == original.LastIndexOf("0007", StringComparison.Ordinal) &&
            target.Writes == 0 && target.Clicks == 0, "重复值应定位到所点行，整批保持未执行");
    }

    static async Task AfterEarlierWrite(LocalStore store)
    {
        using var target = new Fixture("编号");
        var panel = Open(store, target);
        Field<Preferences>(panel, "prefs").OneReview = false;
        var editor = Input(panel);
        editor.Text = "输入 008\n输入 009\n点击 检索";
        var run = panel.Local(false, false);
        await Review(panel, "008");
        Click(panel, "Accept");
        await Review(panel, "009");
        Require(target.Writes == 1 && target.Edits[0].Text == "008", "前序写入未完成");
        Require(InReview(panel).OfType<TextBlock>().Any(b => b.Text.Contains("前面的操作已执行")), "缺少已执行提示");
        Click(Edits(panel).Single());
        await Within(run, "拒绝下一步未结束任务");
        Require(target.Writes == 1 && target.Clicks == 0 && editor.SelectedText == "009" &&
            Text(panel, "State").Contains("已执行的步骤"), "回编辑时应保留已写入值，取消后续操作");
    }

    static async Task CompanionDraft(LocalStore store)
    {
        using var target = new Fixture("关键词", "单据号");
        var panel = Open(store, target);
        Input(panel).Text = "主面板独立草稿";
        const string original = "在关键词输入植物图件，然后在单据号输入零零零七";
        Click(panel, "Companion");
        var companion = Field<Window>(panel, "companion");
        var editor = Field<TextBox>(panel, "phrase");
        editor.Text = original;
        var action = Descendants(companion).OfType<Button>().Single(b => b.Name == "TalkAction");
        Click(action);
        await Review(panel, "植物图件", "0007");
        Require(editor.Text == original && Edits(panel).Last().Content.ToString().Contains("整理为指令"), "改写须等待明确选择");
        Click(Edits(panel).Last());
        await WaitUntil(() => !Field<bool>(panel, "working"), "协作草稿未释放");
        Require(editor.SelectedText == "0007" && editor.Text.Contains("植物图件") &&
            Input(panel).Text == "主面板独立草稿" && target.Writes == 0, "应在协作浮窗里选中更正值");
        editor.Undo();
        Require(editor.Text == original, "应能撤销整理并找回原话");
    }

    static async Task StaleDraft(LocalStore store)
    {
        using var target = new Fixture("编号");
        var panel = Open(store, target);
        var editor = Input(panel);
        editor.Text = "输入 0007";
        var run = panel.Local(false, false);
        await Review(panel, "0007");
        var edit = Edits(panel).Single();
        editor.Text = "输入 新草稿";
        Click(edit);
        await Within(run, "拒绝旧核对后未结束任务");
        Require(editor.Text == "输入 新草稿" && editor.SelectedText == "" && target.Writes == 0,
            "旧核对不能改动新草稿、重设选区或投递");
    }

    static async Task StopAcrossPanels(LocalStore store)
    {
        using var first = new Fixture("编号");
        using var second = new Fixture("编号");
        var a = Open(store, first);
        var b = Open(store, second);
        Input(a).Text = "输入 0007";
        Input(b).Text = "输入 ￥0.01";
        var ra = a.Local(false, false);
        var rb = b.Local(false, false);
        await Review(a, "0007");
        await Review(b, "￥0.01");
        var old = Edits(a).Single();
        a.Stop("夹具已停止");
        Click(old);
        await Within(ra, "停止未取消第一个任务");
        Require(Input(a).SelectedText == "" && first.Writes == 0 && Visible(b, "Shade"),
            "迟到的编辑跨越了停止或任务范围");
        Click(b, "Decline");
        await Within(rb, "拒绝未取消第二个任务");
        Require(second.Writes == 0 && !Visible(b, "Shade"), "第二个任务应独立拒绝");
    }

    static async Task ProtectedTarget(LocalStore store)
    {
        using var target = new Fixture("编号");
        target.Edits[0].PasswordChar = '*';
        var panel = Open(store, target);
        Input(panel).Text = "在 「编号」 输入 演示值";
        await Within(panel.Local(false, false), "受保护控件的检查没有结束");
        Require(!Visible(panel, "Shade") && !Edits(panel).Any() && target.Writes == 0 &&
            !panel.Get<TextBox>("Log").Text.Contains("演示值"), "受保护控件进入核对、投递或记录");
    }

    static PanelUI Open(LocalStore store, Fixture target)
    {
        var panel = Create(store);
        Field<Preferences>(panel, "prefs").ReduceMotion = true;
        panel.W.Show();
        var picker = panel.Get<ComboBox>("Picker");
        picker.ItemsSource = new[] { target.Target };
        picker.SelectedItem = target.Target;
        panel.Get<CheckBox>("Dry").IsChecked = false;
        return panel;
    }

    static IEnumerable<DependencyObject> InReview(PanelUI panel) => Descendants(panel.Get<StackPanel>("SheetBody"));
    static Button[] Edits(PanelUI panel) => InReview(panel).OfType<Button>().Where(b => b.Name == "EditReviewValue").ToArray();
    static Task Review(PanelUI panel, params string[] values) => WaitUntil(() => Visible(panel, "Shade") &&
        InReview(panel).OfType<TextBlock>().Where(x => x.Name == "ReviewValue").Select(x => x.Text).SequenceEqual(values),
        "核对面板没有按顺序完整展示填写值");

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var item in Descendants(child))
                yield return item;
    }

    sealed class Fixture : Forms.Form
    {
        internal readonly Target Target;
        internal readonly Forms.TextBox[] Edits;
        internal int Writes
        {
            get; private set;
        }
        internal int Clicks
        {
            get; private set;
        }
        protected override bool ShowWithoutActivation => true;

        internal Fixture(params string[] labels)
        {
            Text = "填写核对夹具";
            ShowInTaskbar = false;
            Edits = labels.Select((label, index) =>
            {
                var field = new Forms.TextBox { AccessibleName = label, Top = 30 * index, Width = 220 };
                field.TextChanged += (s, e) => Writes++;
                Controls.Add(field);
                return field;
            }).ToArray();
            var button = new Forms.Button { Text = "检索", FlatStyle = Forms.FlatStyle.System, Top = 30 * labels.Length };
            button.Click += (s, e) => Clicks++;
            Controls.Add(button);
            Show();
            int pid = Process.GetCurrentProcess().Id;
            Target = new Target { H = Handle, Pid = pid, Start = Native.Start(pid), Title = Text };
        }
    }

    sealed class Recognition : PilotVoice.IRecognitionSession, PilotVoice.IFinalEvidenceSource
    {
        internal readonly TaskCompletionSource<bool> Started = Signal(), Finishing = Signal();
        Action<string, Exception> complete;
        public PilotVoice.FinalEvidence Evidence
        {
            private get; set;
        }

        public bool Start(bool hold, Action<string> preview, string[] hints, Func<bool> canStart, Action<string, Exception> completed)
        {
            complete = completed;
            Started.TrySetResult(true);
            return true;
        }
        internal void End(string words)
        {
            Evidence?.Record(words, .8f, () => Array.Empty<(string, float)>());
            complete(words, null);
        }
        public void Finish() => Finishing.TrySetResult(true);
        public void Cancel() => complete?.Invoke("", null);
        public void Dispose()
        {
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
}
