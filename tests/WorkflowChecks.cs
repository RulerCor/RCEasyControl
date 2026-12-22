using System;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static OffscreenPanelChecks;
using Forms = System.Windows.Forms;

static class WorkflowChecks
{
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder text, int size, out int needed);
    [STAThread]
    static int Main(string[] args)
    {
        var name = new StringBuilder(256);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, 512, out _) ||
            !name.ToString().StartsWith("RCEasyControl-", StringComparison.Ordinal))
            return 2;
        if (args.Length == 1 && args[0] == "--practice")
            return Entry.Main(args);
        if (args.Length == 2 && args[0] == "--blocked")
            return BlockingTarget(args[1]);
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        return Run(new[] { AppDomain.CurrentDomain.BaseDirectory }, nameof(WorkflowChecks),
            Lookup, SavedTask, Review, Receipt);
    }

    private static T Sheet<T>(PanelUI panel) where T : UIElement =>
        panel.Get<StackPanel>("SheetBody").Children.OfType<T>().First();

    private sealed class Phrase : PilotVoice.IRecognitionSession, PilotVoice.IFinalEvidenceSource
    {
        private PilotVoice.FinalEvidence evidence;
        PilotVoice.FinalEvidence PilotVoice.IFinalEvidenceSource.Evidence
        {
            set => evidence = value;
        }
        private readonly string words;
        private Action<string, Exception> complete;
        internal readonly TaskCompletionSource<bool> Started = Signal();
        internal Phrase(string text)
        {
            words = text;
        }
        public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> start, Action<string, Exception> completed)
        {
            if (!start())
                return false;
            complete = completed;
            partial?.Invoke(words);
            Started.TrySetResult(true);
            return true;
        }
        public void Finish()
        {
            evidence?.Record(words, .94f, () => Array.Empty<(string, float)>());
            complete(words, null);
        }
        public void Cancel() => complete?.Invoke(null, new OperationCanceledException());
        public void Dispose()
        {
        }
    }

    private static async Task Say(PanelUI panel, string words)
    {
        var phrase = new Phrase(words);
        panel.VoiceFactory = () => new PilotVoice(_ => phrase, TimeSpan.FromSeconds(12));
        Require(KeyEvent(panel, Key.F8), "F8 was ignored");
        Field<DispatcherTimer>(panel, "heldPoll").Stop();
        await Within(phrase.Started.Task, "recognizer start");
        Require(KeyEvent(panel, Key.F8, up: true), "F8 release was ignored");
        await WaitUntil(() => !Input(panel).IsReadOnly, "finish transcription");
        await Drain();
    }

    private static async Task Lookup(LocalStore store)
    {
        var panel = Create(store);
        panel.W.Show();
        var one = new Target { Title = "出发清单", Exe = "travel" };
        var two = new Target { Title = "到达清单", Exe = "travel" };
        var picker = panel.Get<ComboBox>("Picker");
        picker.ItemsSource = new[] { one, two };
        Input(panel).Text = "原草稿";
        await Say(panel, "查找窗口 清单。");
        Require(Text(panel, "SheetTitle") == "查找窗口" && Visible(panel, "Shade") &&
            Sheet<ListBox>(panel).Items.Count == 2 && picker.SelectedItem == null, "Spoken lookup selected an ambiguous target");
        Sheet<ListBox>(panel).SelectedIndex = 1;
        Click(panel, "Accept");
        Require(picker.SelectedItem == two && Input(panel).Text == "原草稿" &&
            Field<Frame>(panel, "displayed") == null && panel.Shared == null && !Field<bool>(panel, "working"),
            "Selecting from search must not read, share, or edit a draft");
        Require(KeyEvent(panel, Key.K, control: true), "Quick Find shortcut was ignored");
        var text = Sheet<TextBox>(panel);
        text.Text = "never match this";
        Require(!panel.Get<Button>("Accept").IsEnabled && Sheet<ListBox>(panel).Items.Count == 0, "Empty lookup accepted");
        text.Text = "出发 travel";
        Require(Sheet<ListBox>(panel).Items.Count == 1 && panel.Get<Button>("Accept").IsEnabled, "Multiword match failed");
        Click(panel, "Accept");
        Require(picker.SelectedItem == one, "Chose a different row");
        await Say(panel, "不要查找窗口到达清单");
        Require(!Visible(panel, "Shade") && picker.SelectedItem == one, "Negated search was translated to navigation");
    }

    private static async Task SavedTask(LocalStore store)
    {
        var writer = Create(store);
        var reader = Create(store);
        writer.W.Show();
        reader.W.Show();
        Input(writer).Text = "点击 查询";
        Click(writer, "SaveRecipe");
        Sheet<TextBox>(writer).Text = "车次查询";
        Click(writer, "Accept");
        Require(!Visible(writer, "Shade"), "Recipe save failed");
        Input(reader).Text = "先前草稿";
        reader.Get<CheckBox>("Dry").IsChecked = false;
        await Say(reader, "找任务 车次");
        Require(Sheet<ListBox>(reader).Items.Count == 1, "Other panel failed to refresh a recipe");
        Click(reader, "Accept");
        Require(Text(reader, "SheetTitle") == "任务库" && Input(reader).Text == "先前草稿",
            "The preview must not overwrite the draft");
        Click(reader, "Accept");
        Require(reader.Get<CheckBox>("Dry").IsChecked == true && Input(reader).Text == "点击 查询" &&
            !Field<bool>(reader, "working"), "Loading did not restore dry run");
        Input(reader).Text = "点击 返回";
        Click(reader, "SaveRecipe");
        Sheet<TextBox>(reader).Text = "返回首页";
        Click(reader, "Accept");
        Click(writer, "Library");
        Require(Sheet<ListBox>(writer).Items.Count == 2, "Concurrent panels lost a saved recipe");
        Click(writer, "Dismiss");
    }

    private static async Task Review(LocalStore store)
    {
        var panel = Create(store);
        panel.W.ShowActivated = true;
        panel.W.Show();
        panel.W.Activate();
        using (var own = Demo.Spawn())
        {
            try
            {
                var target = await Task.Run(() => Demo.Wait(own, CancellationToken.None));
                await panel.Refresh(target);
                await panel.Local(true, false);
                panel.W.Activate();
                Require(panel.W.IsActive && Field<Frame>(panel, "displayed") != null, "Private panel did not obtain a practice snapshot");
                const string command = "把目的地填成杭州，点一下查询，等待出现已查询杭州";
                await Say(panel, command);
                Require(!Field<bool>(panel, "working") && !Visible(panel, "Shade"), "Automatic preparation should be off by default");
                Input(panel).Clear();
                Click(panel, "Settings");
                panel.Get<StackPanel>("SheetBody").Children.OfType<CheckBox>()
                    .Single(x => x.Content.ToString().StartsWith("按住 F8")).IsChecked = true;
                Click(panel, "Accept");
                Require(!Visible(panel, "Shade"), "Could not enable voice review");
                await Say(panel, command);
                await WaitUntil(() => !Field<bool>(panel, "working"), "dry run");
                Require(panel.Get<TextBox>("Log").Text.Contains("演练") && !Visible(panel, "Shade"),
                    "Expected a dry run only. " + Text(panel, "State") + " · " + Input(panel).Text);
                panel.Get<CheckBox>("Dry").IsChecked = false;
                Input(panel).Clear();
                await Say(panel, command);
                await WaitUntil(() => Visible(panel, "Shade"), "real operation review");
                Require(Text(panel, "SheetTitle").Contains("确认"), "Missing confirmation");
                Click(panel, "Decline");
                await WaitUntil(() => !Field<bool>(panel, "working"), "decline");
                await panel.Local(true, false);
                Require(Field<Frame>(panel, "displayed").Has("等待查询"), "Decline changed the fixture");
                Input(panel).Clear();
                await Say(panel, "不要点击查询");
                Require(!Visible(panel, "Shade") && !Field<bool>(panel, "working"), "Negation reached review");
                Input(panel).Clear();
                await Say(panel, command);
                await WaitUntil(() => Visible(panel, "Shade"), "second review");
                Click(panel, "Accept");
                await WaitUntil(() => !Field<bool>(panel, "working"), "approved action");
                Require(Field<Frame>(panel, "displayed").Has("已查询 杭州"), "Result mismatch");
                panel.Get<RadioButton>("Model").IsChecked = true;
                Input(panel).Clear();
                await Say(panel, command);
                Require(!Visible(panel, "Shade") && !Field<bool>(panel, "working") && Input(panel).Text == command,
                    "Model text entered the preparation or sending path");
            }
            finally { Demo.Close(own); }
        }
    }

    private static int BlockingTarget(string id)
    {
        Forms.Application.EnableVisualStyles();
        using (var delivered = EventWaitHandle.OpenExisting(id))
        using (var form = new Forms.Form { Text = "Receipt fixture", Width = 430, Height = 195 })
        {
            var button = new Forms.Button { Text = "查询", Width = 140, Top = 25, Left = 30 };
            var label = new Forms.Label { Text = "等待查询", Top = 86, Left = 30, Width = 290 };
            button.Click += (sender, e) =>
            {
                delivered.Set();
                Thread.Sleep(1550);
                label.Text = "完成查询";
            };
            form.Controls.Add(button);
            form.Controls.Add(label);
            Forms.Application.Run(form);
        }
        return 0;
    }

    private static async Task Receipt(LocalStore store)
    {
        var panel = Create(store);
        panel.W.Show();
        string id = "rc-receipt-" + Guid.NewGuid().ToString("N");
        using (var sent = new EventWaitHandle(false, EventResetMode.ManualReset, id))
        using (var own = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--blocked " + id) { UseShellExecute = false }))
        {
            try
            {
                var target = await Task.Run(() => Demo.Wait(own, CancellationToken.None));
                await panel.Refresh(target);
                panel.Get<CheckBox>("Dry").IsChecked = false;
                Input(panel).Text = "点击 查询";
                var action = panel.Local(false, false);
                await WaitUntil(() => Visible(panel, "Shade"), "receipt confirmation");
                Require(Field<Session>(panel, "task").StopWarning == null && !sent.WaitOne(0), "Premature delivery");
                Click(panel, "Accept");
                await WaitUntil(() => sent.WaitOne(0), "delivered, slow handler");
                Click(panel, "Stop");
                Require(Text(panel, "State").Contains("未核实") && panel.Get<TextBox>("Log").Text.Contains("未核实"),
                    "Stop lost the delivery warning");
                await Within(action, "stop");
                Require(Text(panel, "State").Contains("未核实"), "Late callback removed the warning");
                await Task.Delay(1720);
                await panel.Local(true, false);
                Require(Field<Frame>(panel, "displayed").Has("完成查询"), "Could not verify late result on a fresh read");
            }
            finally { Demo.Close(own); }
        }
    }
}
