using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static OffscreenPanelChecks;

internal static class DictationChecks
{
    private const string SpokenTask = "把目的地填成上海，点一下查询";
    private const string Script = "在 「目的地」 输入 上海\n点击 查询";
    private static readonly string[] LockedControls =
    {
        "Run", "Read", "Local", "Model", "Arrange", "Syntax", "SaveRecipe", "DemoButton", "Watch",
        "Library", "Connect", "Settings", "Parallel", "TargetDrag", "Refresh", "Picker", "AddAction"
    };

    [STAThread]
    private static int Main(string[] args) => Run(args, nameof(DictationChecks),
        ClickPreviewsAndAppendsCommands, ReleasesF8, ClickFinishesIntoModelDraft,
        EscapeDiscardsLateEvents, ClosingReleasesOtherPanels, InspectorCannotEditWhileListening, ArrangeAndRestore,
        PreviewsProvisionalStepsAndLevels);

    private static async Task PreviewsProvisionalStepsAndLevels(LocalStore store)
    {
        var meter = new PilotVoice.InputMeter();
        meter.Sample(new byte[] { 255, 127, 0, 0, 32, 0, 255, 127 }, 2, 4);
        Require(meter.TakePeak() == 0, "Level read outside the indicated silent span");
        meter.Sample(new byte[] { 0, 128, 1, 0 }, 0, 4);
        meter.Report(20);
        Require(meter.TakePeak() == 100 && meter.TakePeak() == 0, "Peak or reset incorrect");
        Require(PanelUI.IntentPreview("不要点击查询") == "" && PanelUI.IntentPreview("点击查询，然后") == "" &&
                PanelUI.IntentPreview(new string('字', 241)) == "", "Preview invented an action");
        var panel = Create(store);
        var speech = Attach(panel);
        var revision = Field<long>(panel, "revision");
        Click(panel, "Mic");
        await Within(speech.Started.Task, "preview session");
        var voice = Field<PilotVoice>(panel, "voice");
        voice.Meter.Report(100);
        speech.Preview(SpokenTask);
        await WaitUntil(() => Visible(panel, "VoiceIntent") && panel.Get<Border>("VoiceLevel").Width > 0, "speech level and preview");
        Require(Text(panel, "VoiceIntent") == "草稿预览    填写  →  点击" && Input(panel).Text == "", "Unexpected live preview");
        speech.Preview(SpokenTask);
        speech.Preview("不要点击查询");
        await WaitUntil(() => !Visible(panel, "VoiceIntent") && Text(panel, "VoiceWords") == "不要点击查询", "superseded partial");
        await Task.Delay(170);
        Require(!Visible(panel, "VoiceIntent") && Input(panel).Text == "", "Stale partial restored a draft");
        Require(KeyEvent(panel, Key.Escape), "Cancellation was not handled");
        await WaitUntil(() => !Input(panel).IsReadOnly, "meter cancellation");
        Require(panel.Get<Border>("VoiceLevel").Width == 0 && Text(panel, "VoiceIntent") == "" && Input(panel).Text == "", "Meter or draft survived cancellation");
        AssertNoRun(panel, revision);
    }

    private static async Task ClickPreviewsAndAppendsCommands(LocalStore store)
    {
        var panel = Create(store);
        var rows = InspectFixture(panel);
        rows.SelectedIndex = 0;
        var input = Input(panel);
        input.Text = "暂停 100";
        input.CaretIndex = 0;
        var baseline = LockedControls.Select(name => panel.Get<UIElement>(name).IsEnabled).ToArray();
        Require(baseline.All(enabled => enabled), "Fixture controls must start enabled");
        var revision = Field<long>(panel, "revision");
        var speech = Attach(panel);

        Click(panel, "Mic");
        await Within(speech.Started.Task, "one-shot recognition start");
        Require(!speech.Hold && speech.Hints.Contains("点击查询"), "One-shot mode or inspector hint was lost");
        Require(input.IsReadOnly && Visible(panel, "SpeechSurface") && !Visible(panel, "Placeholder"),
            "Listening must show the preview and protect the editor");
        foreach (var name in LockedControls)
            Require(!panel.Get<UIElement>(name).IsEnabled, name + " stayed enabled during dictation");

        await Task.Run(() => speech.Preview("把目的地填成"));
        await Drain();
        Require(Text(panel, "VoiceWords") == "把目的地填成" && input.Text == "暂停 100",
            "A partial hypothesis should update only the preview");
        speech.Complete(SpokenTask);
        await WaitUntil(() => !input.IsReadOnly, "one-shot UI recovery");

        Require(LineFeeds(input.Text) == "暂停 100\n" + Script, "Local dictation should append a two-line script");
        Require(Text(panel, "State").Contains("请核对后执行"), "The status must tell the user to review the script");
        Require(!Visible(panel, "SpeechSurface") && !Visible(panel, "Placeholder") &&
            LockedControls.Select(name => panel.Get<UIElement>(name).IsEnabled).SequenceEqual(baseline),
            "The preview and controls did not return to their prior state");
        AssertNoRun(panel, revision);
        Require(speech.Disposed.Task.IsCompleted, "The completed one-shot session was not disposed");
    }

    private static async Task ReleasesF8(LocalStore store)
    {
        var panel = Create(store);
        var speech = Attach(panel);
        Require(KeyEvent(panel, Key.F8, repeat: true) && speech.Opened == 0,
            "A repeated F8 key-down started a recording");
        Require(KeyEvent(panel, Key.F8), "F8 key-down was not handled");
        // Drive the routed key-up ourselves; stop the physical-key timer before yielding the dispatcher.
        var timer = Field<DispatcherTimer>(panel, "heldPoll");
        Require(timer != null, "F8 did not install hold state");
        timer.Stop();
        await Within(speech.Started.Task, "F8 recognition start");
        Require(speech.Hold && !speech.Finished.Task.IsCompleted && Text(panel, "VoiceTitle").Contains("松开"),
            "F8 did not enter sustained listening");
        Require(KeyEvent(panel, Key.F8, repeat: true) && speech.Opened == 1, "F8 repeated an active recording");
        Require(KeyEvent(panel, Key.F8, up: true), "F8 key-up was not handled");
        await Within(speech.Finished.Task, "F8 recognition finish");
        Require(!panel.Get<Button>("Mic").IsEnabled && Input(panel).IsReadOnly && Input(panel).Text == "",
            "The editor unlocked before the held recognition completed");
        speech.Complete("点击查询");
        await WaitUntil(() => !Input(panel).IsReadOnly, "F8 UI recovery");
        Require(Input(panel).Text == "点击 查询" && panel.Get<Button>("Mic").IsEnabled,
            "F8 release did not restore the microphone button and fill the draft");
        Require(!KeyEvent(panel, Key.F8, up: true), "An idle F8 key-up should not be consumed");
    }

    private static async Task ClickFinishesIntoModelDraft(LocalStore store)
    {
        var panel = Create(store);
        InspectFixture(panel);
        panel.Get<RadioButton>("Model").IsChecked = true;
        var input = Input(panel);
        input.Text = "前文 旧描述 后文";
        input.Select(3, 3);
        var revision = Field<long>(panel, "revision");
        var speech = Attach(panel);

        Click(panel, "Mic");
        await Within(speech.Started.Task, "model draft recognition start");
        Click(panel, "Mic");
        await Within(speech.Finished.Task, "second microphone click finishes recognition");
        Require(!panel.Get<Button>("Mic").IsEnabled, "The microphone button stayed enabled while finishing");
        speech.Complete(SpokenTask);
        await WaitUntil(() => !input.IsReadOnly, "model draft UI recovery");

        Require(input.Text == "前文 " + SpokenTask + " 后文" && panel.Get<RadioButton>("Model").IsChecked == true,
            "Model mode should replace the selection with the original words");
        Require(Text(panel, "State").Contains("尚未发送"), "Model draft status did not indicate that it was unsent");
        AssertNoRun(panel, revision);
    }

    private static async Task EscapeDiscardsLateEvents(LocalStore store)
    {
        var panel = Create(store);
        var input = Input(panel);
        input.Text = "原草稿";
        var earlier = Attach(panel);
        Click(panel, "Mic");
        await Within(earlier.Started.Task, "recognition before Esc");
        string initialPreview = Text(panel, "VoiceWords");
        earlier.Preview("取消前已排队的预览");
        Require(KeyEvent(panel, Key.Escape), "Esc did not handle active dictation");
        await Within(earlier.Cancelled.Task, "Esc cancellation reached the recognizer");
        await WaitUntil(() => !input.IsReadOnly, "Esc UI recovery");
        Require(input.Text == "原草稿" && Text(panel, "VoiceWords") == initialPreview &&
            !Visible(panel, "SpeechSurface") && Text(panel, "State").Contains("已取消听写"),
            "Esc allowed a queued preview or modified the draft");

        var next = Attach(panel);
        Click(panel, "Mic");
        await Within(next.Started.Task, "new recognition after Esc");
        next.Preview("当前预览");
        earlier.Preview("上一次的迟到预览");
        earlier.Complete("点击迟到结果");
        await Within(earlier.Disposed.Task, "cancelled recognizer disposal");
        await Drain();
        Require(input.Text == "原草稿" && Text(panel, "VoiceWords") == "当前预览",
            "A cancelled session affected the next listening session");
        next.Complete("点击当前按钮");
        await WaitUntil(() => !input.IsReadOnly, "new recognition UI recovery");
        Require(LineFeeds(input.Text) == "原草稿\n点击 当前按钮", "Only the second result should be committed");
    }

    private static async Task ClosingReleasesOtherPanels(LocalStore store)
    {
        var owner = Create(store);
        var other = Create(store);
        Input(other).Text = "另一份草稿";
        var first = Attach(owner);
        var second = Attach(other);
        Click(owner, "Mic");
        await Within(first.Started.Task, "first panel recognition");
        Click(other, "Mic");
        Require(second.Opened == 0 && Text(other, "State").Contains("其他任务窗口") &&
            Input(other).Text == "另一份草稿" && !Input(other).IsReadOnly && !Visible(other, "SpeechSurface"),
            "A blocked task window started recognition or changed its draft");

        Click(owner, "CloseButton");
        await Within(first.Cancelled.Task, "close cancellation reached the recognizer");
        first.Preview("窗口关闭后的预览");
        first.Complete("点击迟到结果");
        await Within(first.Disposed.Task, "closed panel recognizer disposal");
        await WaitUntil(() => !Input(owner).IsReadOnly, "closed panel released dictation");
        Require(!Panels().Contains(owner) && Input(owner).Text == "" && !Visible(owner, "SpeechSurface") &&
            Visible(owner, "Placeholder"),
            "Closing retained the task window or accepted a late callback");

        Click(other, "Mic");
        await Within(second.Started.Task, "remaining panel recognition");
        second.Complete(" ");
        await WaitUntil(() => !Input(other).IsReadOnly, "silence UI recovery");
        Require(Input(other).Text == "另一份草稿" && Text(other, "State").Contains("没有听清") &&
            !other.Get<Button>("AddAction").IsEnabled, "Silence should restore the UI without editing the draft");
    }

    private static async Task InspectorCannotEditWhileListening(LocalStore store)
    {
        var panel = Create(store);
        var rows = InspectFixture(panel);
        var speech = Attach(panel);
        var input = Input(panel);
        Click(panel, "Mic");
        await Within(speech.Started.Task, "recognition during inspector interaction");

        if (rows.IsEnabled)
            rows.SelectedIndex = 0;
        bool insertEnabled = panel.Get<Button>("AddAction").IsEnabled;
        if (insertEnabled)
            Click(panel, "AddAction");
        string draft = input.Text;
        speech.Complete("");
        await WaitUntil(() => !input.IsReadOnly, "inspector interaction UI recovery");
        Require(!insertEnabled && draft == "", $"Inspector selection during dictation left Insert enabled={insertEnabled} and draft=[{draft}]");
    }

    private static async Task ArrangeAndRestore(LocalStore store)
    {
        var panel = Create(store);
        var input = Input(panel);
        var speech = Attach(panel);
        input.Text = "暂停 100";
        Click(panel, "Mic");
        await Within(speech.Started.Task, "arrange and restore start");
        speech.Complete(SpokenTask);
        await WaitUntil(() => !input.IsReadOnly, "arrange and restore result");
        Require(LineFeeds(input.Text) == "暂停 100\n" + Script, "Voice conversion must be reversible");
        Click(panel, "Arrange");
        Require(LineFeeds(input.Text) == "暂停 100\n" + SpokenTask, "Restoring should preserve the preceding draft");
        input.Select(input.Text.IndexOf(SpokenTask, StringComparison.Ordinal), SpokenTask.Length);
        Click(panel, "Arrange");
        Require(LineFeeds(input.Text) == "暂停 100\n" + Script, "Only the selected phrase should change");
        input.Text = "不要点击查询";
        Click(panel, "Arrange");
        Require(input.Text == "不要点击查询", "A manual edit must discard undo state and preserve negative instructions");
    }

    private static ListBox InspectFixture(PanelUI panel)
    {
        var target = SelectSyntheticTarget(panel);
        panel.Report(new Frame
        {
            View = new View
            {
                target = target,
                items = new List<Item>
        {
            new Item { id = 1, name = "查询", op = "press", direct = true }
        }
            }
        }, "Fixture");
        return panel.Get<ListBox>("Controls");
    }

    private static void AssertNoRun(PanelUI panel, long revision)
    {
        Require(Field<long>(panel, "revision") == revision && !Field<bool>(panel, "working") &&
            Field<Session>(panel, "task") == null && panel.Shared == null,
            "Dictation entered the execution or grant path");
    }

    private static string LineFeeds(string value) => value.Replace("\r\n", "\n");

    private static FakeRecognition Attach(PanelUI panel)
    {
        var speech = new FakeRecognition();
        panel.VoiceFactory = () =>
        {
            speech.Opened++;
            return new PilotVoice(_ => speech, TimeSpan.FromSeconds(20));
        };
        return speech;
    }

    private sealed class FakeRecognition : PilotVoice.IRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = Signal();
        internal readonly TaskCompletionSource<bool> Finished = Signal();
        internal readonly TaskCompletionSource<bool> Cancelled = Signal();
        internal readonly TaskCompletionSource<bool> Disposed = Signal();
        internal int Opened;
        internal bool Hold;
        internal string[] Hints;
        private Action<string> preview;
        private Action<string, Exception> complete;

        public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart,
            Action<string, Exception> completed)
        {
            if (!canStart())
                return false;
            Hold = hold;
            Hints = hints;
            preview = partial;
            complete = completed;
            Started.SetResult(true);
            return true;
        }

        public void Finish() => Finished.SetResult(true);
        public void Cancel() => Cancelled.SetResult(true);
        public void Dispose() => Disposed.SetResult(true);
        internal void Complete(string value) => complete(value, null);
        internal void Preview(string value) => preview(value);
    }
}

internal static class OffscreenPanelChecks
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);
    private static readonly FieldInfo KeyboardField = typeof(InputManager).GetField("_primaryKeyboardDevice", Instance);
    private static readonly MethodInfo SetRepeat = typeof(KeyEventArgs).GetMethod("SetRepeat", Instance);
    private static FixtureKeyboard keyboard;

    internal static int Run(string[] args, string suite, params Func<LocalStore, Task>[] cases)
    {
        if (args.Length != 1 || !Directory.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: " + suite + " <existing test scratch directory>");
            return 2;
        }
        foreach (string setting in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + setting, null, EnvironmentVariableTarget.Process);

        var store = new LocalStore(Path.Combine(args[0], suite + "-" + Guid.NewGuid().ToString("N")));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (sender, error) =>
        {
            error.Handled = true;
            Console.Error.WriteLine(error.Exception);
            app.Shutdown(1);
        };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            int failures = 0;
            foreach (var check in cases)
            {
                var clock = Stopwatch.StartNew();
                bool cleanupFailed = false;
                try
                {
                    await check(store);
                    Console.WriteLine("PASS {0} ({1} ms)", check.Method.Name, clock.ElapsedMilliseconds);
                }
                catch (Exception error)
                {
                    failures++;
                    Console.Error.WriteLine("FAIL " + check.Method.Name + "\n" + error);
                }
                finally
                {
                    try
                    {
                        var panels = Panels();
                        foreach (var panel in panels)
                            panel.W.Close();
                        await WaitUntil(() => panels.All(panel => Field<PilotVoice>(panel, "voice") == null), "panel cleanup");
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("FAIL fixture cleanup\n" + error);
                        cleanupFailed = true;
                    }
                }
                if (cleanupFailed)
                {
                    app.Shutdown(1);
                    return;
                }
            }
            Console.WriteLine("{0} {1}/{2} passed", suite, cases.Length - failures, cases.Length);
            app.Shutdown(failures == 0 ? 0 : 1);
        }));
        return app.Run();
    }

    internal static PanelUI Create(LocalStore store)
    {
        var panel = new PanelUI(false, store, true, () => new List<Target>());
        panel.VoiceFactory = () => throw new InvalidOperationException("The test must attach a simulated recognizer");
        panel.W.ShowInTaskbar = false;
        panel.W.ShowActivated = false;
        panel.W.WindowStartupLocation = WindowStartupLocation.Manual;
        panel.W.Left = -15000;
        panel.W.Top = -10000;
        return panel;
    }

    internal static Target SelectSyntheticTarget(PanelUI panel)
    {
        var target = new Target { Exe = "fixture", Title = "Synthetic target" }; // No HWND or process.
        var picker = panel.Get<ComboBox>("Picker");
        picker.ItemsSource = new[] { target };
        picker.SelectedItem = target;
        return target;
    }

    internal static PanelUI[] Panels() => ((List<PanelUI>)typeof(PanelUI)
        .GetField("desks", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null)).ToArray();

    internal static T Field<T>(PanelUI panel, string name) => (T)typeof(PanelUI).GetField(name, Instance).GetValue(panel);
    internal static TextBox Input(PanelUI panel) => panel.Get<TextBox>("Input");
    internal static string Text(PanelUI panel, string name) => panel.Get<TextBlock>(name).Text;
    internal static bool Visible(PanelUI panel, string name) => panel.Get<UIElement>(name).Visibility == Visibility.Visible;

    internal static void Click(PanelUI panel, string name) => Click(panel.Get<Button>(name));

    internal static void Click(Button button)
    {
        Require(button.IsEnabled, button.Name + " was disabled before the simulated click");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    internal static bool KeyEvent(PanelUI panel, Key key, bool up = false, bool repeat = false, bool control = false)
    {
        var manager = InputManager.Current;
        keyboard = keyboard ?? new FixtureKeyboard(manager);
        var original = manager.PrimaryKeyboardDevice;
        // Keyboard.Modifiers uses the dispatcher's primary device. Replace it only during this routed event.
        keyboard.Control = control;
        KeyboardField.SetValue(manager, keyboard);
        try
        {
            var args = new KeyEventArgs(keyboard, new OffscreenSource(), 0, key)
            {
                RoutedEvent = up ? Keyboard.PreviewKeyUpEvent : Keyboard.PreviewKeyDownEvent
            };
            if (repeat)
                SetRepeat.Invoke(args, new object[] { true });
            panel.W.RaiseEvent(args);
            return args.Handled;
        }
        finally { KeyboardField.SetValue(manager, original); }
    }

    private sealed class FixtureKeyboard : KeyboardDevice
    {
        internal bool Control;
        internal FixtureKeyboard(InputManager input) : base(input) { }
        protected override KeyStates GetKeyStatesFromSystem(Key key) =>
            Control && key == Key.LeftCtrl ? KeyStates.Down : KeyStates.None;
    }

    private sealed class OffscreenSource : PresentationSource
    {
        public override Visual RootVisual
        {
            get; set;
        }
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null;
    }

    internal static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static async Task Within(Task task, string expected)
    {
        if (await Task.WhenAny(task, Task.Delay(Timeout)) != task)
            throw new TimeoutException(expected);
        await task;
    }

    internal static Task Drain() => Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task;

    internal static async Task WaitUntil(Func<bool> ready, string expected)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed >= Timeout)
                throw new TimeoutException(expected);
            await Task.Delay(10);
        }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
