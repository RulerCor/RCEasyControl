using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

internal static class VoiceSettingsChoiceChecks
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 0 || !VoiceChoiceDesktop.IsPrivate())
        {
            Console.Error.WriteLine("Run VoiceSettingsChoiceChecks through PrivateRun on its non-input desktop.");
            return 2;
        }

        // A modal fixture could otherwise prevent the dispatcher from reporting a failure.
        using var timeout = new Timer(_ =>
        {
            Console.Error.WriteLine("FAIL VoiceSettingsChoiceChecks timed out.");
            Environment.Exit(1);
        }, null, TimeSpan.FromSeconds(25), Timeout.InfiniteTimeSpan);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int result = 1;
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            try
            {
                PanelUI.CheckSimpleVoiceRecovery();
                Console.WriteLine("PASS automatic Chinese dictation and explicit recovery with advanced settings collapsed.");
                await PanelUI.CheckReopenWhileCancelling();
                Console.WriteLine("PASS dismissal, reopen before cancellation completes, and retention selection.");
                await PanelUI.CheckCancelFileChoice();
                Console.WriteLine("PASS cancelled picker result, repair controls restored, no source started.");
                await PanelUI.CheckDeclineRepair();
                Console.WriteLine("PASS confirmation No, repair controls restored, no source started.");
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { app.Shutdown(); }
        }));
        app.Run();
        return result;
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

// The focused build links the actual VoiceSettings.cs against this detached sheet
// and in-memory services. It intentionally omits Panel.cs and the application entry point.
sealed partial class PanelUI
{
    private bool ConsumerMode => false;
    private bool KeepsVoiceRunning => false;
    private bool IsDictating => false;
    private TextBlock T(string name) => throw new InvalidOperationException(name);

    internal static void CheckSimpleVoiceRecovery()
    {
        foreach (var scenario in new[]
        {
            (Windows: Array.Empty<string>(), Installed: false, CanInstall: true, Status: "当前无法听写"),
            (Windows: new[] { "en-US" }, Installed: false, CanInstall: true, Status: "缺少中文听写"),
            (Windows: new[] { "en-US", "zh-TW" }, Installed: true, CanInstall: false, Status: "Windows 本机中文"),
            (Windows: Array.Empty<string>(), Installed: true, CanInstall: false, Status: "可使用增强语音"),
            (Windows: new[] { "en-US" }, Installed: true, CanInstall: false, Status: "可使用增强语音")
        })
        {
            var panel = new PanelUI { InSheet = true };
            var speech = new ComboBox();
            speech.Items.Add("自动选择，优先中文");
            foreach (var language in scenario.Windows)
                speech.Items.Add(language);
            if (scenario.Installed)
                speech.Items.Add(StreamingVoice.Language);
            speech.SelectedIndex = 0;
            var details = new StackPanel();
            details.Children.Add(speech);
            var advanced = new Expander { Content = details };
            panel.VoiceOptions(speech, scenario.Installed, advanced);
            panel.Body.Children.Add(advanced);

            var message = panel.Body.Children.OfType<TextBlock>().First();
            var actions = panel.Body.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
            var online = actions.Single(button => Equals(button.Content, "在线安装增强语音"));
            Require(!advanced.IsExpanded && ReferenceEquals(speech.Parent, details) &&
                details.Children.OfType<ComboBox>().Count() == 2 && speech.SelectedIndex == 0,
                "The default view must keep automatic selection and group language and retention under advanced settings.");
            Require(message.Text.Contains(scenario.Status) && (online.Visibility == Visibility.Visible) == scenario.CanInstall,
                "The setup status and online recovery must reflect available Chinese dictation.");
            Require(panel.voiceInstallJob == null && VoicePack.Inspections == 0, "Opening setup must not start installation.");

            if (scenario.Windows.Length == 0 && !scenario.Installed)
            {
                VoicePack.NextInspection = VoicePack.State.Busy;
                Click(online);
                Require(VoicePack.Inspections == 1 && !advanced.IsExpanded &&
                    actions.Single(button => Equals(button.Content, "重新检查语音包")).Visibility == Visibility.Visible,
                    "Inspection must start only after an explicit click and offer a simple retry when the package is busy.");
                VoicePack.Inspections = 0;
            }
            panel.DismissVoiceSheet();
        }
        RequireNoSources();
    }

    internal static async Task CheckReopenWhileCancelling()
    {
        var panel = new PanelUI();
        var old = panel.OpenVoiceSheet();
        var pending = panel.StartRepair(old, old.Reinstall);
        CancellationToken token = VoicePack.RepairToken;
        Require(!token.IsCancellationRequested, "Repair must still be pending before the sheet is dismissed.");

        panel.DismissVoiceSheet();
        Require(token.IsCancellationRequested, "Dismissing the sheet must cancel the real pending job.");
        var reopened = panel.OpenVoiceSheet();
        Require(panel.voiceInstallJob != null && !pending.Task.IsCompleted && !old.Retention.IsEnabled,
            "The original job must still own its old, disabled controls.");
        CheckRetention(reopened);
        Require(panel.accept.IsEnabled, "A newly opened sheet must have its own usable Save button.");
        // A stale finally must also leave a Save button disabled by the new sheet alone.
        panel.accept.IsEnabled = false;

        pending.SetResult(new VoicePack.RepairPlan());
        await panel.WaitForRepair();
        Require(old.Message.Text == "操作已取消。", "The old job must exit through the cancellation handler.");
        Require(!panel.accept.IsEnabled && !old.Retention.IsEnabled && !old.Speech.IsEnabled,
            "Old cleanup must not enable the new sheet's Save button or the old detached choices.");
        Require(ReferenceEquals(panel.voiceModelLine, reopened.ModelLine) &&
            ReferenceEquals(panel.voiceLanguageChoice, reopened.Speech), "Old cleanup lost the reopened controls.");
        CheckRetention(reopened);
        RequireNoSources();
        panel.DismissVoiceSheet();
    }

    internal static async Task CheckCancelFileChoice()
    {
        var panel = new PanelUI { ownerWindow = new Window() };
        try
        {
            VoiceChoiceDialogs.ExpectedOwner = panel.ownerWindow;
            var sheet = panel.OpenVoiceSheet();
            var pending = panel.StartRepair(sheet, sheet.Replace);
            pending.SetResult(new VoicePack.RepairPlan());
            await panel.WaitForRepair();
            Require(OpenFileDialog.Cancellations == 1 && MessageBox.Attempts == 0 &&
                sheet.Message.Text == VoicePack.RepairDetail + "。",
                "Cancelling file selection must exit directly, before reading selections or requesting confirmation.");
            panel.CheckRestoredControls(sheet);
            RequireNoSources();
            panel.DismissVoiceSheet();
        }
        finally
        {
            VoiceChoiceDialogs.ExpectedOwner = null;
            panel.ownerWindow.Close();
        }
    }

    internal static async Task CheckDeclineRepair()
    {
        var panel = new PanelUI { ownerWindow = new Window { ShowInTaskbar = false, ShowActivated = false } };
        try
        {
            VoiceChoiceDialogs.ExpectedOwner = panel.ownerWindow;
            var sheet = panel.OpenVoiceSheet();
            var pending = panel.StartRepair(sheet, sheet.Reinstall);
            pending.SetResult(new VoicePack.RepairPlan());
            await panel.WaitForRepair();
            Require(MessageBox.Declines == 1 && sheet.Message.Text == "已取消替换。",
                "The confirmation must close through the No button and cancel replacement.");
            panel.CheckRestoredControls(sheet);
            RequireNoSources();
            panel.DismissVoiceSheet();
        }
        finally
        {
            VoiceChoiceDialogs.ExpectedOwner = null;
            panel.ownerWindow.Close();
        }
    }

    private TaskCompletionSource<VoicePack.RepairPlan> StartRepair(VoiceSheet sheet, Button repair)
    {
        Click(sheet.Verify);
        Require(voiceInstallJob == null && repair.Visibility == Visibility.Visible && repair.IsEnabled,
            "Verification must reveal a repair action for the synthetic damaged pack.");
        var pending = VoicePack.PauseNextRepair();
        Click(repair);
        Require(voiceInstallJob != null && installingVoice && VoicePack.WaitingForRepair &&
            !accept.IsEnabled && !sheet.Speech.IsEnabled && !sheet.Retention.IsEnabled &&
            sheet.Cancel.Visibility == Visibility.Visible, "A pending repair must lock its sheet controls.");
        return pending;
    }

    private async Task WaitForRepair()
    {
        var elapsed = Stopwatch.StartNew();
        while (voiceInstallJob != null && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);
        Require(voiceInstallJob == null && !installingVoice, "Repair state did not clear after cancellation.");
    }

    private void CheckRestoredControls(VoiceSheet sheet)
    {
        Require(accept.IsEnabled && sheet.Speech.IsEnabled && sheet.Verify.IsEnabled &&
            sheet.Reinstall.IsEnabled && sheet.Replace.IsEnabled && sheet.Manual.IsEnabled &&
            !sheet.Online.IsEnabled && !sheet.Local.IsEnabled && sheet.Cancel.Visibility == Visibility.Collapsed,
            "Cancelling repair must restore the controls for an existing damaged pack.");
        CheckRetention(sheet);
    }

    private static void CheckRetention(VoiceSheet sheet)
    {
        Require(sheet.Retention.IsEnabled && sheet.Retention.SelectedIndex == 2,
            "The enhanced language must allow editing the saved 60-second choice.");
        sheet.Speech.SelectedIndex = 0;
        Require(!sheet.Retention.IsEnabled, "System language must disable retention.");
        sheet.Speech.IsEnabled = false;
        sheet.Speech.SelectedItem = StreamingVoice.Language;
        Require(!sheet.Retention.IsEnabled, "A disabled speech control must keep retention disabled.");
        sheet.Speech.IsEnabled = true;
        sheet.Speech.SelectedIndex = 0;
        sheet.Speech.SelectedItem = StreamingVoice.Language;
        Require(sheet.Retention.IsEnabled, "Selecting enhanced language again must restore retention.");
        sheet.Retention.SelectedIndex = 3;
        var updated = new Preferences();
        sheet.Apply(updated);
        Require(updated.VoiceWarmSeconds == 300, "The reopened retention choice must apply to in-memory settings.");
        sheet.Retention.SelectedIndex = 2;
    }

    private static void RequireNoSources()
    {
        Require(StreamingVoice.InstallAttempts == 0 && VoiceSources.Attempts == 0,
            "Cancellation must precede model drain, download, import, and replacement.");
        Require(OpenFileDialog.Attempts == OpenFileDialog.Cancellations && OpenFileDialog.SelectionReads == 0,
            "The file selector was unexpected or cancellation attempted to read its selection.");
        Require(MessageBox.Attempts == MessageBox.Declines, "An unexpected confirmation was requested.");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    private static void Require(bool condition, string message) => VoiceSettingsChoiceChecks.Require(condition, message);

    private VoiceSheet OpenVoiceSheet()
    {
        Require(!InSheet, "Expected a closed sheet.");
        InSheet = true;
        accept.IsEnabled = true;
        var speech = new ComboBox();
        speech.Items.Add("跟随系统");
        speech.Items.Add(StreamingVoice.Language);
        speech.SelectedItem = StreamingVoice.Language;
        Body.Children.Add(speech);
        var apply = VoiceOptions(speech, true);
        return new VoiceSheet(Body, speech, voiceModelLine, apply);
    }

    private void DismissVoiceSheet()
    {
        // Match the production sheet's ordering when it clears the body and invokes the dismissal action.
        var dismiss = afterDismiss;
        afterDismiss = null;
        InSheet = false;
        Body.Children.Clear();
        dismiss();
    }

    private sealed class VoiceSheet
    {
        internal readonly ComboBox Speech, Retention;
        internal readonly TextBlock Message, ModelLine;
        internal readonly Button Verify, Online, Local, Reinstall, Replace, Manual, Cancel;
        internal readonly Action<Preferences> Apply;

        internal VoiceSheet(StackPanel body, ComboBox speech, TextBlock modelLine, Action<Preferences> apply)
        {
            Speech = speech;
            Retention = body.Children.OfType<ComboBox>().Single(combo => combo != speech);
            Message = body.Children.OfType<TextBlock>().First();
            ModelLine = modelLine;
            var buttons = body.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
            Button Find(string label) => buttons.Single(button => Equals(button.Content, label));
            Verify = Find("核验 SHA-256");
            Online = Find("在线安装");
            Local = Find("离线导入");
            Reinstall = Find("备份并在线重装");
            Replace = Find("备份并离线替换");
            Manual = Find("手动修复说明");
            Cancel = Find("取消操作");
            Apply = apply;
        }
    }

    private static readonly PanelUI[] desks = Array.Empty<PanelUI>();
    private readonly Preferences prefs = new Preferences { Voice = StreamingVoice.Language, VoiceWarmSeconds = 60 };
    private readonly object voice = new object();
    private readonly AudioStub speaker = new AudioStub();
    private readonly Button accept = new Button();
    private Action afterDismiss;
    private Window ownerWindow;
    private StackPanel Body { get; } = new StackPanel();
    private Window W => ownerWindow ?? throw new InvalidOperationException("The detached sheet must not use a window.");
    private Window companion => null;
    private object recording => null;
    private object liveCancel => null;
    private Button talkMic => null;
    private bool InSheet { get; set; }
    private bool Muted => false;
    private bool practiceOnly => true;
    private bool mcp => false;

    private Button B(string name) => name == "Accept" ? accept : throw new InvalidOperationException(name);
    private void CancelVoice() => throw new InvalidOperationException("Unexpected voice cancellation.");
    private void InterruptTalk(VoiceFlowEnd cause) => throw new InvalidOperationException("Unexpected talk interruption.");

    private TextBlock Line(string text)
    {
        var line = new TextBlock { Text = text };
        Body.Children.Add(line);
        return line;
    }

    private ComboBox SelectOption(string label, string[] entries, int index)
    {
        var combo = new ComboBox { ItemsSource = entries, SelectedIndex = index };
        Body.Children.Add(combo);
        return combo;
    }

    private sealed class AudioStub
    {
        internal Task StopAsync() => throw new InvalidOperationException("Unexpected playback stop.");
    }
}

internal sealed class Preferences
{
    internal string Voice;
    internal int VoiceWarmSeconds;
    internal int ListeningBudget;
}

internal enum VoiceFlowEnd { Cancelled, SessionChanged }
internal enum VoiceModelState { Cold, Warming, Ready, Installing, Failed }

internal static class PilotVoice
{
    internal static bool IsChineseLanguage(string language) =>
        language.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
        language.StartsWith("zh-", StringComparison.OrdinalIgnoreCase);
}

internal static class StreamingVoice
{
    internal const string Language = "Synthetic enhanced voice";
    internal static int InstallAttempts { get; private set; }
    internal static VoiceModelState ModelState => VoiceModelState.Cold;
    internal static event Action ModelStateChanged { add { } remove { } }
    internal static void SetRetention(int seconds) => throw new InvalidOperationException("Unexpected retention change.");
    internal static void Release() => throw new InvalidOperationException("Unexpected voice release.");
    internal static Task WarmAsync() => throw new InvalidOperationException("Unexpected voice warmup.");

    internal static Task<IDisposable> HoldForInstallAsync(CancellationToken cancel)
    {
        InstallAttempts++;
        throw new InvalidOperationException("Unexpected model drain.");
    }
}

internal static class VoicePack
{
    internal const string DirectoryPath = "synthetic-voice-pack";
    internal const string RepairDetail = "合成语音包损坏";
    internal static bool Present => throw new InvalidOperationException("Unexpected pack lookup.");
    internal static int Inspections { get; set; }
    internal static State NextInspection { get; set; } = State.Damaged;
    internal static CancellationToken RepairToken { get; private set; }
    internal static bool WaitingForRepair => nextRepair == null && RepairToken.CanBeCanceled;
    private static TaskCompletionSource<RepairPlan> nextRepair;

    internal static TaskCompletionSource<RepairPlan> PauseNextRepair()
    {
        VoiceSettingsChoiceChecks.Require(nextRepair == null, "A repair gate is already armed.");
        RepairToken = default;
        return nextRepair = new TaskCompletionSource<RepairPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static Task<Inspection> InspectAsync(string root, CancellationToken cancel)
    {
        VoiceSettingsChoiceChecks.Require(root == DirectoryPath, "Unexpected pack destination.");
        cancel.ThrowIfCancellationRequested();
        Inspections++;
        var status = NextInspection;
        NextInspection = State.Damaged;
        return Task.FromResult(new Inspection(status, RepairDetail));
    }

    internal static Task<string[]> FindBackupsAsync(string root, CancellationToken cancel)
    {
        VoiceSettingsChoiceChecks.Require(root == DirectoryPath, "Unexpected backup destination.");
        cancel.ThrowIfCancellationRequested();
        return Task.FromResult(Array.Empty<string>());
    }

    internal static Task<RepairPlan> PrepareRepairAsync(CancellationToken cancel)
    {
        var pending = nextRepair ?? throw new InvalidOperationException("Repair was not gated by the test.");
        RepairToken = cancel;
        nextRepair = null;
        return pending.Task;
    }

    internal enum State { Missing, Verified, Damaged, Unsafe, Busy, Unavailable }

    internal sealed class Inspection
    {
        internal readonly State Status;
        internal readonly string Detail;

        internal Inspection(State status, string detail = null)
        {
            Status = status;
            Detail = detail;
        }
    }

    internal sealed class RepairPlan
    {
        internal string Destination => DirectoryPath;
        internal string Detail => RepairDetail;
    }

    internal sealed class RepairFailure : IOException
    {
        internal string OriginalPath => throw new InvalidOperationException("Unexpected repair failure.");
        internal string StagedPath => throw new InvalidOperationException("Unexpected repair failure.");
    }

    internal sealed class UnsafePathException : IOException { }
    internal static bool IsBusy(IOException error) => false;
}

internal static class VoiceSources
{
    internal sealed class DownloadUnavailableException : IOException
    {
        internal DownloadUnavailableException(string message = "无法从 GitHub 完整下载语音归档。") : base(message) { }
    }

    internal static int Attempts { get; private set; }

    internal static Task InstallAsync(string[] files, string destination, IProgress<int> progress, CancellationToken cancel)
    {
        Attempts++;
        throw new InvalidOperationException("Unexpected source installation.");
    }

    internal static Task<string> RepairAsync(string[] files, VoicePack.RepairPlan plan, IProgress<int> progress,
        CancellationToken cancel)
    {
        Attempts++;
        throw new InvalidOperationException("Unexpected source replacement.");
    }
}
