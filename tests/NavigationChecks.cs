using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

// Uses an isolated desktop, synthetic preferences and a delayed in-memory catalogue.
static class NavigationChecks
{
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder name, int length, out int needed);
    [STAThread]
    static int Main()
    {
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "navigation-" + Guid.NewGuid().ToString("N"));
        try
        {
            var name = new StringBuilder(140);
            if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
                !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
                throw new InvalidOperationException("Use PrivateRun.");
            foreach (string entry in Environment.GetEnvironmentVariables().Keys)
                if (entry.StartsWith("RCEASYCONTROL_", StringComparison.OrdinalIgnoreCase))
                    Environment.SetEnvironmentVariable(entry, null);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Exception failure = null;
            app.Dispatcher.InvokeAsync(async () =>
            {
                try { await PanelUI.CheckNavigation(root); }
                catch (Exception ex) { failure = ex; }
                finally { app.Shutdown(); }
            });
            app.Run();
            if (failure != null) throw new InvalidOperationException("Navigation failed.", failure);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}

sealed partial class PanelUI
{
    internal static async Task CheckNavigation(string root)
    {
        var store = new LocalStore(root);
        var saved = new Preferences { Url = "https://example.invalid/v1/chat/completions", Model = "test-local",
            SaveModel = true, Remember = true, Key = "fake-navigation-only", ReduceMotion = true };
        saved.RememberChoice(new Preferences());
        store.Save(saved);
        var windows = new List<Target>();
        var panel = new PanelUI(false, store, true, () => windows, true);
        panel.W.ShowInTaskbar = false;
        panel.W.Height = 540;
        panel.W.Show();
        try { await panel.CheckPages(windows); }
        finally { panel.W.Close(); }
    }

    async Task CheckPages(List<Target> windows)
    {
        int checkedCount = 0;
        void Require(bool ok, string why)
        {
            if (!ok) throw new Exception("Check #" + (checkedCount + 1) + " - " + why);
            checkedCount++;
        }
        async Task Flush()
        {
            W.UpdateLayout();
            await W.Dispatcher.InvokeAsync(() => W.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        }
        void Page(string title, string previous = null)
        {
            var button = B("Dismiss");
            Require(InSheet && T("SheetTitle").Text == title && !input.IsEnabled, "Expected " + title + ", saw " + T("SheetTitle").Text);
            Require(DockPanel.GetDock(button) == (previous == null ? Dock.Right : Dock.Left) &&
                AutomationProperties.GetName(button) == (previous == null ? "关闭面板" : "返回" + previous), "Wrong destination on " + title);
        }
        void Click(string id)
        {
            W.UpdateLayout();
            var control = W.FindName(id) as Button ?? SheetItem<Button>(id);
            Require(control != null && control.IsEnabled && control.IsVisible, "Unavailable " + id + " in " + T("SheetTitle").Text);
            control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,control));
            W.UpdateLayout();
        }
        void KeyPress(Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(W), Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            W.RaiseEvent(e);
            Require(e.Handled, "Back key not processed");
            W.UpdateLayout();
        }
        await Flush();
        input.Text = "保留原来的草稿";
        Click("Settings");
        Page("设置");
        var scroll = Get<ScrollViewer>("SheetScroll");
        scroll.ScrollToEnd();
        await Flush();
        double original = scroll.VerticalOffset;
        TraceBook.Mark(TraceEvent.HttpResponse, 401);
        TraceBook.Mark(TraceEvent.RecheckTarget);
        Click("OpenLogs");
        Page("详细日志", "设置");
        var preview = SheetItem<TextBox>("TracePreview");
        Require(preview.Text.Contains("[RecheckTarget]") && preview.TextWrapping == TextWrapping.Wrap, "Log preview should fit in the panel");
        Click("TraceIssues");
        Require(!preview.Text.Contains("[RecheckTarget]") && preview.Text.Contains("401"), "Log filter lost the HTTP failure");
        Click("TraceIssues");
        Require(preview.Text.Contains("[RecheckTarget]"), "Full log view did not return");
        Click("Accept");
        await Flush();
        Page("设置");
        Require(Math.Abs(scroll.VerticalOffset - original) < 1, "Forgot menu scroll position");
        Click("ProxyOptions");
        Page("系统代理", "设置");
        SheetItem<CheckBox>("Proxy_openai").IsChecked = true;
        Click("Decline");
        Page("设置");
        Require(!store.Load(out bool failed).ProxyProviders.Contains("openai") && !failed, "Cancel saved proxy changes");
        Click("VoiceOptions");
        Page("听写与语音", "设置");
        Click("VoiceModelSettings");
        Page("模型与速度", "听写与语音");
        Require(SheetItem<PasswordBox>("ApiKey").Password == "fake-navigation-only", "Voice key setup didn't use the current model");
        Click("Dismiss");
        Page("听写与语音", "设置");
        await Flush();
        var combo = SheetItem<ComboBox>("PreferenceAudioRoute");
        combo.Focus();
        combo.IsDropDownOpen = true;
        Require(combo.IsDropDownOpen, "Test dropdown was not opened");
        KeyPress(Key.Escape);
        Require(!combo.IsDropDownOpen && InSheet, "Esc must close dropdown first");
        Page("听写与语音", "设置");
        KeyPress(Key.Escape);
        Page("设置");
        Click("ControlOptions");
        Page("快捷键与操作", "设置");
        Click("PreferenceRecordShortcut");
        Require(stopShortcutCapture != null, "Shortcut recording did not begin");
        KeyPress(Key.Escape);
        Require(stopShortcutCapture == null, "Esc should end shortcut recording");
        Page("快捷键与操作", "设置");
        KeyPress(Key.BrowserBack);
        Page("设置");
        Click("OutputOptions");
        Page("显示与朗读", "设置");
        Click("Dismiss");
        Page("设置");
        Click("Models");
        Page("切换模型", "设置");
        Click("Accept");
        Page("模型与速度", "切换模型");
        var previous = SheetItem<PasswordBox>("ApiKey");
        previous.Password = "discard-this-test-value";
        var pending = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        DiscoverModels = (o, ct) => { token = ct; return pending.Task; };
        if (!SheetItem<Button>("Discover").IsVisible) Click("SetupOptions");
        Click("Discover");
        Require(!B("Accept").IsEnabled && token.CanBeCanceled, "Model list was not pending");
        Click("Dismiss");
        Require(previous.Password.Length == 0 && token.IsCancellationRequested, "Editor retained key or job");
        Page("切换模型", "设置");
        pending.SetResult(new[] { "obsolete" });
        await Flush();
        Page("切换模型", "设置");
        Require(B("Accept").IsEnabled && SheetItem<Button>("SavedModel0") != null, "Late response changed parent");
        Click("Accept");
        Require(SheetItem<PasswordBox>("ApiKey").Password == "fake-navigation-only", "Reopened unsaved credentials");
        Click("Decline");
        Page("切换模型", "设置");
        KeyPress(Key.Escape);
        Page("设置");
        Click("Dismiss");
        Require(!InSheet && input.IsEnabled && input.Text == "保留原来的草稿", "Root close lost draft");
        Click("More");
        Click("ModelChoice");
        Page("切换模型", "工具栏");
        Click("Dismiss");
        Require(!InSheet && barOpen, "Model picker did not return to toolbar");
        Click("VoicePrefs");
        Page("听写与语音", "工具栏");
        Click("Decline");
        Require(!InSheet && barOpen, "Voice preferences did not return to toolbar");
        KeyPress(Key.Escape);
        OpenModelSetup();
        Page("切换模型");
        Click("Dismiss");
        Require(!InSheet, "Direct entry resurrected settings");

        QuickFind("语音与模型设置");
        Click("Accept");
        Page("设置", "快速查找");
        Click("OpenLogs");
        Page("详细日志", "设置");
        KeyPress(Key.Escape);
        Page("设置", "快速查找");
        Click("Accept");
        Page("快速查找");
        Require(Body.Children.OfType<TextBox>().Single().Text == "语音与模型设置", "Lost search");
        KeyPress(Key.Escape);
        Click("More");
        Click("AllTools");
        Page("更多操作", "工具栏");
        Click("ViewLatency");
        Page("耗时与任务记录", "更多操作");
        Click("DiagnosticLogs");
        Page("详细日志", "耗时与任务记录");
        Click("Accept");
        Page("耗时与任务记录", "更多操作");
        Click("Dismiss");
        Page("更多操作", "工具栏");
        Click("Dismiss");
        Require(!InSheet && barOpen, "Did not restore expanded toolbar");
        KeyPress(Key.Escape);
        Require(!barOpen, "Esc should fold toolbar");
        Click("Settings");
        Click("ProxyOptions");
        SheetItem<CheckBox>("Proxy_openai").IsChecked = true;
        Click("Accept");
        Page("设置");
        Require(store.Load(out failed).ProxyProviders.Contains("openai") && !failed, "Explicit save failed");
        Click("Models");
        Stop("测试停止");
        Require(!InSheet && input.Text == "保留原来的草稿" && sheetParent == null, "Stop restored an old sheet");
        input.Text = "把清单按日期排序";
        Click("More");
        Click("AllTools");
        Click("SaveText");
        Page("保存到任务库","更多操作");
        Click("Accept");
        await Flush();
        Require(!InSheet && T("QueueNotice").IsVisible && T("QueueNotice").Text.Contains("已保存"),"Saved recipe lacks inline receipt");
        input.Text = "未提交的草稿";
        Click("More");
        Click("AllTools");
        Click("MyTasks");
        Page("任务库","更多操作");
        Require((string)B("Accept").Content == "替换草稿", "Draft replacement was not announced");
        Click("Accept");
        await Flush();
        Require(!InSheet && input.Text == "把清单按日期排序" && input.CanUndo && !working, "Library changed or dispatched the draft");
        input.Undo();
        Require(input.Text == "未提交的草稿", "Single undo did not restore the draft");
        Answer("回复","这里有一段文字。",false);
        var message = Get<TextBox>("AnswerText");
        message.Select(1,3);
        CopyReplyText = _ => throw new IOException("clipboard unavailable");
        Click("CopyAnswer");
        Require(T("CopyIssue").IsVisible && message.SelectionStart == 1 && message.SelectionLength == 3,"Clipboard failure lost selection");
        string copied = null;
        CopyReplyText = value => copied = value;
        Click("CopyAnswer");
        Require(!T("CopyIssue").IsVisible && (string)B("CopyAnswer").Content == "已复制" && copied == message.Text, "Missing inline copy feedback");
        Click("AnswerDismiss");
        Require(!hasAnswer && (string)B("CopyAnswer").Content == "复制", "Prior copy state leaked into next answer");
        TextDecision = (_, __, ___, ____, _____) => throw new Exception("On-device navigation contacted the task model");
        input.Text = "查看 RCEasyControl 日志";
        await Local(false, false);
        Page("详细日志");
        Click("Dismiss");
        prefs = new Preferences { ReduceMotion = true };
        input.Text = "打开设置";
        await Local(false, false);
        Page("设置");
        Click("Dismiss");
        Require(!InSheet && input.Text == "", "Local navigation didn't consume the submitted command");

        void SetLanguage(int language)
        {
            Click("Settings");
            Click("InterfaceLanguage");
            SheetItem<ComboBox>("PreferenceInterfaceLanguage").SelectedIndex = language;
            Click("Accept");
            Click("Dismiss");
        }
        SetLanguage(1);
        Require(store.Load(out failed).InterfaceLanguage == UiText.English && !failed, "English was not persisted");
        Click("TargetPrefs");
        Require(T("PinnedTarget").Text == "Follow active app" && T("PickerPrompt").Text == "Choose a window" &&
            T("TargetPickerHelp").Text.Contains("drag the crosshair") && !B("UseCurrent").IsVisible,
            "English target menu should explain the two ways to pin a window");
        await CompleteTargetPick(new IntPtr(71));
        Require(T("Heading").Text == "Needs your attention" &&
            T("Reason").Text == "Drop the crosshair on another app's window.",
            "Invalid target feedback must follow the current language");
        var fixture = new Target { H = new IntPtr(72), Title = "窗口名称", Exe = "fixture-app", Pid = 1, Start = 1 };
        windows.Add(fixture);
        await CompleteTargetPick(fixture.H);
        Require(!AutomaticContext && T("PinnedTarget").Text == fixture.Title &&
            T("State").Text == "Selected fixture-app as the target window." &&
            Equals(B("UseCurrent").Content, "Follow active app"),
            "Pinning must keep the real window title and show an English way to resume following");
        if (!Get<Grid>("TargetRow").IsVisible) Click("TargetPrefs");
        Click("UseCurrent");
        Require(AutomaticContext && T("PinnedTarget").Text == "Follow active app", "Resume following did not clear the pinned target");
        SetLanguage(0);
        Require(store.Load(out failed).InterfaceLanguage == UiText.Chinese && !failed &&
            T("PinnedTarget").Text == "跟随当前应用" && T("PickerPrompt").Text == "选择窗口",
            "Target controls did not update when switching back to Chinese");
        Console.WriteLine("PASS navigation (" + checkedCount + " checks)");
    }
}
