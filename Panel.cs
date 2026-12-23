using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shell;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.IO;
using G = System.Windows.GridLength;

sealed partial class PanelUI
{
    public readonly Window W;
    public volatile Session Shared;
    public bool AllowClose;
    readonly bool mcp;
    internal readonly bool ConsumerMode;
    public T Get<T>(string key) where T : class => (T)W.FindName(key);
    Button B(string name) => Get<Button>(name);
    CheckBox C(string name) => Get<CheckBox>(name);
    TextBlock T(string name) => Get<TextBlock>(name);
    RadioButton R(string name) => Get<RadioButton>(name);
    bool Is(string name) => C(name).IsChecked == true;
    void Visible(string name, bool on) => Get<UIElement>(name).Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    void Click(string key, Action handler) => B(key).Click += (s, e) => handler();
    Brush ColorOf(string name) => (Brush)W.FindResource(name);
    readonly TextBox input, log, filter;
    readonly ComboBox picker;
    readonly ListBox list;
    readonly Image preview;
    readonly Canvas overlay;
    readonly LocalStore store;
    Preferences prefs;
    bool compact, working, initializing = true;
    long revision;
    int listVersion;
    Process fixture;
    Session task;
    CancellationTokenSource current;
    TaskCompletionSource<Session> pending;
    Frame displayed;
    readonly DispatcherTimer poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
    readonly Stopwatch stopwatch = Stopwatch.StartNew();
    long lastEscape = -2000, activity, lastWindowCheck;
    CancellationToken grantToken;
    readonly Func<List<Target>> enumerate;
    readonly bool practiceOnly;
    bool statusProblem;
    string statusSource;
    object[] statusValues;
    bool escHeld;
    PilotVoice voice;
    CancellationTokenSource voiceCancel;
    double savedWidth = 1120, savedHeight = 772;
    public PanelUI(bool remote, LocalStore storage = null, bool deferEnumeration = false, Func<List<Target>> windows = null, bool? useModelWorkspace = null)
    {
        mcp = remote;
        ConsumerMode = !remote && (useModelWorkspace ?? !deferEnumeration);
        enumerate = windows ?? Native.List;
        practiceOnly = deferEnumeration;
        if (ConsumerMode && !practiceOnly)
        {
            AppPlatform = new ApplicationPlatform();
            RequestForeground = ForegroundTurn.AcquireAsync;
        }
        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Panel.xaml"))
            W = (Window)XamlReader.Load(xaml);
        if (!ConsumerMode) { W.Width = 1016; W.Height = 748; }
        store = storage ?? new LocalStore();
        bool failed = false;
        prefs = mcp ? new Preferences() : store.Load(out failed);
        if (!mcp) UiText.Select(prefs.InterfaceLanguage);
        ApplyInterfaceLanguage(W);
        picker = Get<ComboBox>("Picker");
        input = Get<TextBox>("Input");
        log = Get<TextBox>("Log");
        filter = Get<TextBox>("Filter");
        list = Get<ListBox>("Controls");
        preview = Get<Image>("Preview");
        overlay = Get<Canvas>("Overlay");
        Click("Min", () => W.WindowState = WindowState.Minimized);
        Click("Max", () => W.WindowState = W.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        Click("Pin", () => { W.Topmost = !W.Topmost; B("Pin").Background = W.Topmost ? ColorOf("Signal") : Brushes.Transparent; B("Pin").Foreground = ColorOf(W.Topmost ? "OnSignal" : "Ink"); B("Pin").ToolTip = W.Topmost ? UiText.Text("取消置顶") : UiText.Text("窗口置顶"); });
        Click("CloseButton", () => W.Close());
        Click("Compact", () => SetCompact(!compact));
        Click("Refresh", async () => await Refresh());
        Click("Watch", async () => await Watch());
        Click("Lesson", OpenLesson);
        Click("Read", async () => await Local(true, false));
        Click("DemoButton", async () => await Local(false, true));
        Click("Run", async () => { if (mcp) Share(); else await Local(false, false); });
        Click("Stop", () =>
        {
            if (room != null && handsFreeTurn)
            {
                // This button belongs to the primary row. Leave other windows,
                // any newly dictated request, and the microphone alone.
                current?.Cancel();
                task?.End();
                if (room != null && !room.Holding && room.Deciding == null)
                    RoomMessage(room,"正在停止这项任务",MoreWork ? "其他任务继续。" : "可以继续说。");
            }
            else Stop(mcp ? "已停止共享" : "已停止，已发送的操作无法撤销。");
        });
        Click("MiniQuick", () => QuickFind());
        Click("Quick", () => QuickFind());
        Click("Settings", Settings);
        Click("Syntax", () => { if (R("Model").IsChecked == true) Settings(); else Syntax(); });
        Click("Connect", ConnectionPanel);
        Click("Library", Library);
        Click("SaveRecipe", SaveRecipe);
        Click("Mic", async () => await Dictate());
        Click("AddAction", Insert);
        Click("CopyText", CopyResult);
        Click("Decline", BackSheet);
        Click("Dismiss", BackSheet);
        Click("Accept", () => submit?.Invoke());
        InstallSurface();
        InstallTargetPicker();
        InstallWorkspace();
        InstallUpdates();
        InstallDictation();
        InstallCollaboration();
        picker.SelectionChanged += (s, e) =>
        {
            CancelGuideWork("目标已切换，请重新指定位置。");
            ForgetTarget();
            if (ConsumerMode)
            {
                ClearFollowup();
                HideResult();
                UpdateModelFace();
            }
            picker.ToolTip = picker.SelectedItem?.ToString();
            Visible("Prompt", picker.SelectedItem == null);
            if (!working && !initializing)
                ResetSurface();
        };
        input.TextChanged += (s, e) =>
        {
            Visible("Placeholder", !ConsumerMode && input.Text.Length == 0 && voiceCancel == null);
            if (ConsumerMode && !initializing) { FitEditor(); TaskNotice(""); }
            if (ConsumerMode && !initializing)
                UpdateModelFace();
        };
        foreach (string name in new[] { "Dry", "Strict", "Picture", "Ocr", "Points" })
        {
            C(name).Checked += (s, e) => PolicyChanged();
            C(name).Unchecked += (s, e) => PolicyChanged();
        }
        foreach (string name in new[] { "Local", "Model" })
            R(name).Checked += (s, e) => { PolicyChanged(); RefreshCompanion(); };
        foreach (string name in new[] { "ItemsTab", "OcrTab", "LogTab" })
            R(name).Checked += (s, e) => Browse();
        filter.TextChanged += (s, e) => { Visible("SearchHint", filter.Text.Length == 0); Populate(); };
        list.SelectionChanged += (s, e) => SelectRow();
        list.MouseDoubleClick += (s, e) => Insert();
        list.KeyDown += (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; Insert(); } };
        overlay.SizeChanged += (s, e) => DrawMarker();
        preview.MouseLeftButtonUp += PickPoint;
        W.PreviewKeyDown += KeyPressed;
        W.Deactivated += (s, e) => PromptReview();
        W.Closing += (s, e) =>
        {
            CancelWindowTasks();
            Stop("已停止");
            CancelVoice();
            if (mcp && !AllowClose)
            {
                e.Cancel = true;
                W.Hide();
                return;
            }
            Demo.Close(fixture);
        };
        W.SizeChanged += (s, e) => Adapt();
        W.StateChanged += (s, e) => { if (ConsumerMode) RefreshPulseMotion(); B("Max").Content = W.WindowState == WindowState.Maximized ? "\uE923" : "\uE922"; };
        W.Loaded += (s, e) =>
        {
            Adapt();
            if (!mcp && !ConsumerMode && !deferEnumeration && picker.SelectedItem == null) _ = Refresh();
            if (ConsumerMode)
            {
                if (!ModelReady && !failed && !InSheet) ConfigureModel(true);
                else if (!InSheet) input.Focus();
            }
        };
        poll.Tick += (s, e) => Tick();
        if (mcp)
        {
            foreach (var elem in new[] { "TaskHead", "Editor", "Foot", "Read", "DemoButton", "Watch", "Lesson", "Tools", "AddAction", "Compact", "Modes", "Diagnostics", "Actions" })
                Visible(elem, false);
            C("Picture").IsChecked = C("Ocr").IsChecked = C("Points").IsChecked = true;
            Visible("Strict", false);
            Visible("Access", false);
            W.Width = 656; W.Height = 528;
            foreach (var part in new[] { "Greeting", "More", "Mic", "PracticeLine", "Route" })
                Visible(part, false);
            Visible("RemoteHint", true);
            B("Run").IsEnabled = false;
            T("Mode").Text = "MCP";
            B("Run").Content = UiText.Text("允许共享此窗口");
            T("EmptyTitle").Text = UiText.Text("只共享你选中的窗口");
            T("EmptyBody").Text = UiText.Text("客户端请求访问。授权前不会采集画面或读取目标控件。");
            W.Title = "RCEasyControl  ·  MCP";
            W.ShowActivated = false;
        }
        var area = SystemParameters.WorkArea;
        W.MinWidth = Math.Min(440, Math.Max(360, area.Width - 16));
        W.MinHeight = Math.Min(W.MinHeight, Math.Max(360, area.Height - 24));
        W.Width = Math.Max(W.MinWidth, Math.Min(W.Width, area.Width - 36));
        W.Height = Math.Max(W.MinHeight, Math.Min(W.Height, area.Height - 36));
        initializing = false;
        PolicyChanged();
        if (failed)
            Status("本地设置无法解密，本次使用默认设置。", true);
    }
    void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) ContextHint.Dismiss(W);
        if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control && ConsumerMode && !InSheet && !isComposing && !composingNext)
        {
            e.Handled = true;
            if (!e.IsRepeat) OpenTaskList(true);
            return;
        }
        if (composingNext || isComposing) return;
        if (room != null && !InSheet && !isComposing && Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.D)
        {
            e.Handled = true;
            if (!e.IsRepeat) { if (room.Muted) _ = ResumeRoom(room); else MuteRoom(room); }
            return;
        }
        if (room != null && !InSheet && (e.Key == Key.F8 || e.Key == Key.F9 || Keyboard.Modifiers == ModifierKeys.Control && e.Key != Key.Enter && e.Key != Key.N))
        {
            if (e.Key == Key.F8 || e.Key == Key.F9)
            {
                e.Handled = true;
                if (e.IsRepeat || isComposing) return;
                if (e.Key == Key.F9) room.Bar?.ToggleInput();
                else if (room.Muted) RoomMessage(room,"已静音","点击浮窗上的「恢复收音」。");
                else RoomMessage(room,"正在听","直接说就好，无需按住按键。");
            }
            if (e.Key != Key.Escape) return;
        }
        if (!mcp && !InSheet && e.Key == Key.F9 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                ToggleCompanion();
            return;
        }
        if (InSheet && !isComposing && !selecting && HandleSheetKey(e))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && (barOpen || showApplications) && !InSheet && !isComposing)
        {
            e.Handled = true;
            CloseComposerTools();
            input.Focus();
            return;
        }
        if (!mcp && e.Key == Key.Escape && tool != BrushTool.None)
        {
            e.Handled = true;
            EndRegion();
            Status("已退出画面工具。");
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (selecting)
            {
                CancelTargetPicker();
                e.Handled = true;
            }
            else if (!InSheet && voiceCancel != null)
            {
                CancelVoice();
                e.Handled = true;
            }
            return;
        }
        if (!mcp && !InSheet && e.Key == Key.F8 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat && voice == null)
                _ = Dictate(F8Key);
            return;
        }
        if (!mcp && !ConsumerMode && !InSheet && e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (!e.IsRepeat && NewPanel(false) == null) Status("最多可同时打开六个任务窗口。");
            return;
        }
        if (InSheet || working || voiceCancel != null || Keyboard.Modifiers != ModifierKeys.Control)
            return;
        if (!mcp && e.Key == Key.K)
        {
            e.Handled = true;
            QuickFind();
            return;
        }
        if (e.Key == Key.L)
        {
            e.Handled = true;
            picker.Focus();
            picker.IsDropDownOpen = true;
        }
        if (e.Key == Key.F && displayed != null && !compact)
        {
            e.Handled = true;
            if (R("LogTab").IsChecked == true)
                R("ItemsTab").IsChecked = true;
            filter.Focus();
            filter.SelectAll();
        }
        if (mcp)
            return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = Local(false, false);
        }
        if (e.Key == Key.R)
        {
            e.Handled = true;
            _ = Local(true, false);
        }
        if (e.Key == Key.S)
        {
            e.Handled = true;
            SaveRecipe();
        }
        if (!ConsumerMode && e.Key == Key.J)
        {
            e.Handled = true;
            ArrangeDraft();
        }
    }
    void Tick()
    {
        long now = stopwatch.ElapsedMilliseconds;
        bool down = Native.GetAsyncKeyState(27) < 0;
        if (InSheet && !working && !MoreWork && !mcp && room == null && W.IsActive) lastEscape = -2000;
        else if (down && !escHeld)
        {
            if (now - lastEscape <= 1000)
            {
                if (mcp)
                    Stop("已停止共享。");
                else
                    StopAll();
                lastEscape = -2000;
            }
            else
                lastEscape = now;
        }
        escHeld = down;
        if (mcp && Shared != null)
        {
            if (now - activity > 300000)
                Stop("闲置超过五分钟，共享已关闭。");
            else if (now - lastWindowCheck > 750)
            {
                lastWindowCheck = now;
                if (!Shared.IsValid())
                    Stop("窗口已关闭、最小化或改变，共享已停止。");
            }
        }
    }
    void PolicyChanged()
    {
        if (initializing)
            return;
        var picture = Is("Picture");
        if (ConsumerMode) CheckConversationScope();
        C("Ocr").IsEnabled = C("Points").IsEnabled = picture;
        if (!picture)
        {
            C("Ocr").IsChecked = C("Points").IsChecked = false;
        }
        T("ModeHint").Text = Is("Strict") ? "不移动鼠标，遇到不支持的控件时暂停。" : UiText.Text("辅助功能可能抢焦点，操作前逐步确认。");
        preview.Cursor = Is("Points") && !mcp ? Cursors.Cross : Cursors.Arrow;
        if (!mcp)
        {
            var ai = ConsumerMode || R("Model").IsChecked == true;
            B("Run").Content = Is("Dry") ? (ai ? UiText.Text("规划下一步") : UiText.Text("演练任务")) : (ai ? UiText.Text("开始模型任务") : Is("Strict") ? UiText.Text("后台执行") : UiText.Text("执行任务"));
            T("Placeholder").Text = ai ? UiText.Text("描述想在这个窗口完成的任务") : Demo.Script;
            Visible("Arrange", !ai);
            B("Syntax").Content = ai ? UiText.Text("配置模型") : UiText.Text("查看语法");
            ApplyRouteText(ai);
            if (ConsumerMode) UpdateModelFace();
        }
        if (displayed != null && !working)
        {
            if (displayed.View.image != null && !picture)
                ResetSurface();
            else if (!Is("Ocr") && displayed.Text.Length > 0)
            {
                displayed.Text = new OcrLine[0];
                word = null;
                filter.Clear();
                R("OcrTab").Content = UiText.Text("识别文字");
                R("OcrTab").IsEnabled = false;
                if (ocrMode)
                    R("ItemsTab").IsChecked = true;
                Browse();
                DrawMarker();
            }
        }
        if (companionContext.IsBound)
            RefreshCompanion();
    }
    public async Task Refresh(Target choose = null)
    {
        int id = ++listVersion;
        var keep = choose ?? picker.SelectedItem as Target;
        try
        {
            var items = choose != null && practiceOnly ? new List<Target> { choose } : await Task.Run(enumerate);
            if (id != listVersion || working && choose == null)
                return;
            bool wasAutomatic = keep != null && keep == automaticTarget;
            picker.ItemsSource = items;
            if (keep != null)
                picker.SelectedItem = items.FirstOrDefault(x => x.Pid == keep.Pid && x.H == keep.H && x.Start == keep.Start);
            if (wasAutomatic) automaticTarget = picker.SelectedItem as Target;
            Visible("Prompt", picker.SelectedItem == null);
            if (ConsumerMode) UpdateModelFace();
        }
        catch { Status("无法获取窗口列表。", true); }
    }
    void Busy(bool on)
    {
        if (on) CloseComposerTools();
        working = on;
        if (!on)
        {
            B("AddAction").IsEnabled = list.SelectedIndex >= 0;
            Get<Border>("SignalLight").Background = statusProblem ? ColorOf("Error") : ColorOf("Success");
        }
        Get<Grid>("Options").IsEnabled = !on;
        Visible("ActionRow", !on);
        Visible("ProgressLine", on);
        if (!ConsumerMode) { Visible("ActiveStrip",on); Visible("PulseSpot",false); }
        Visible("Stop", on);
        foreach (var key in new[] { "ModelChoice", "Companion", "More", "PreviewPlan" })
            B(key).IsEnabled = !on;
        if (ConsumerMode && !on) UpdateModelFace();
        foreach (string key in new[] { "Quick", "MiniQuick", "Library", "Connect", "Settings", "DemoButton", "Diagnostics", "Actions" })
            B(key).IsEnabled = !on;
        RefreshCompanion();
        Adapt();
        if (on)
        {
            if (selecting)
                CancelTargetPicker();
            activity = stopwatch.ElapsedMilliseconds;
            lastEscape = -2000;
            escHeld = Native.GetAsyncKeyState(27) < 0;
            poll.Start();
        }
        else
            if (drawing == null && liveCancel == null && flow == null && room == null && !MoreWork)
                poll.Stop();
        if (room != null) UpdateRoomControls();
        else if (ConsumerMode) B("HandsFree").IsEnabled = !on;
        if (ConsumerMode)
        {
            RefreshTaskArea();
            if (on && CanAddWhileRunning && W.IsActive && !InSheet && room == null) nextInput.Focus();
        }
    }
    void Status(string text, bool problem = false, params object[] values)
    {
        statusProblem = problem;
        statusSource = text;
        statusValues = values;
        RefreshStatusText();
        RefreshCompanion();
        Get<Border>("SignalLight").Background = ColorOf(problem ? "Error" : working || voice != null ? "Signal" : "Success");
        if (ConsumerMode) ReflectStatus(text, problem);
        if (ConsumerMode && working && !problem) RefreshIndicator(text);
    }

    void RefreshStatusText()
    {
        if (statusSource == null) return;
        string display = statusValues.Length == 0 ? UiText.Text(statusSource) : UiText.Format(statusSource, statusValues);
        T("State").Text = display;
        T("State").ToolTip = display;
        T("ProgressLabel").Text = display;
    }
    public void Recover(string msg)
    {
        Stop(msg);
        Status(msg, true);
    }
    public void Report(Frame f, string message)
    {
        activity = stopwatch.ElapsedMilliseconds;
        Present(f);
        Note(message + "   ·   " + f.Elapsed + " ms");
        Status(f.FocusChanged ? "应用切换到了前台。" : "正在共享选中窗口");
    }
    void Note(string s)
    {
        log.AppendText((log.Text.Length > 0 ? "\r\n" : "") + s);
        if (log.Text.Length > 24000)
            log.Text = log.Text.Substring(log.Text.Length - 16000);
        log.ScrollToEnd();
    }
    void ClearGrant()
    {
        var prev = Shared;
        Shared = null;
        prev?.End();
        task?.End();
        task = null;
        var c = current;
        current = null;
        c?.Cancel();
        pending?.TrySetResult(null);
        pending = null;
    }
    public void Stop(string message)
    {
        if (ConsumerMode)
        {
            EndReplySession();
            ForgetQuestion();
            ClearFollowup();
        }
        ClearCompanionContext();
        RevokeSpeechChoice();
        if (voiceCancel != null)
            CancelVoice();
        routingText = false;
        EndRoom();
        if (observing) { inspectRequested = false; Visible("StopWatch", false); }
        RemoveIndicator();
        EndExtras();
        ResetGuideBindings();
        var stopping = mcp ? Shared : task;
        ++revision;
        if (selecting)
            CancelTargetPicker();
        ClearGrant();
        Dismiss();
        Busy(false);
        string receipt = stopping?.StopWarning;
        if (ConsumerMode && receipt == null && stopping?.CompletedActions > 0)
            receipt = "已停止。前 " + stopping.CompletedActions + " 步已送达，无法撤回。";
        if (receipt != null && !mcp)
            Note(receipt);
        if (mcp)
        {
            ++listVersion;
            B("Run").IsEnabled = false;
            ResetSurface();
            picker.SelectedIndex = -1;
            picker.ItemsSource = null;
        }
        Status(receipt ?? message, receipt != null);
        if (!mcp && W.IsActive && !InSheet && !detailsOpen && !closingPanel) input.Focus();
    }
    public async Task<Session> Request(CancellationToken ct, int timeoutMs = 40000)
    {
        ct.ThrowIfCancellationRequested();
        if (Shared != null)
        {
            if (Shared.IsValid())
                return Shared;
            Stop("原窗口不可用，请重新选择。");
        }
        if (!mcp || pending != null)
            return null;
        if (!W.IsVisible)
            W.Show();
        if (W.WindowState == WindowState.Minimized)
            W.WindowState = WindowState.Normal;
        var reply = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(timeoutMs);
            pending = reply;
            grantToken = deadline.Token;
            B("Run").IsEnabled = false;
            using (deadline.Token.Register(() => reply.TrySetResult(null)))
            {
                try
                {
                    Status("请核对应用，确认后才会共享");
                    await Refresh(SafeFocus());
                    if (pending == reply && !reply.Task.IsCompleted && !deadline.IsCancellationRequested)
                        B("Run").IsEnabled = true;
                    var grant = await reply.Task;
                    if (ct.IsCancellationRequested)
                    {
                        if (pending == reply || grant != null && Shared == grant)
                            Stop("请求已取消");
                        ct.ThrowIfCancellationRequested();
                    }
                    if (grant == null && pending == reply)
                        Stop("请求已失效。等待客户端重新请求共享。");
                    return grant != null && Shared == grant && grant.IsValid() ? grant : null;
                }
                finally
                {
                    if (pending == reply)
                    {
                        pending = null;
                        B("Run").IsEnabled = false;
                    }
                }
            }
        }
    }
    void Share()
    {
        var request = pending;
        if (!mcp || request == null || request.Task.IsCompleted || grantToken.IsCancellationRequested || working || Shared != null)
        {
            if (Shared == null)
                Status("没有有效的共享请求。请在客户端重新发起。", true);
            return;
        }
        var target = picker.SelectedItem as Target;
        if (target == null)
        {
            Status("请先选择窗口。", true);
            return;
        }
        try
        {
            target.Check();
        }
        catch (Exception e) { Status(e.Message, true); return; }
        var scope = new Session(target, false, true, true, true, prefs.Language, InputPolicy.Automatic);
        if (grantToken.IsCancellationRequested || !request.TrySetResult(scope))
        {
            scope.End();
            Stop("请求已失效，没有共享窗口。");
            return;
        }
        Shared = scope;
        pending = null;
        B("Run").IsEnabled = false;
        Busy(true);
        B("Stop").Content = UiText.Text("停止共享");
        Status("正在共享 {0}", false, target);
        T("EmptyTitle").Text = UiText.Text("正在共享选定窗口");
        T("EmptyBody").Text = UiText.Text("等待客户端读取。单步和整批操作都需要确认。");
    }
    Session CreateScope(Target t, bool demo, bool adaptiveInput = false, bool backgroundOnly = false)
    {
        bool assist = ConsumerMode && !mcp && !demo && adaptiveInput && !backgroundOnly &&
            (RequestForeground != null || Is("Picture") && Is("Ocr") && Is("Points"));
        bool directForeground = assist && RequestForeground != null;
        return new Session(t, backgroundOnly || !assist && (demo || Is("Strict")), demo || Is("Picture"), !demo && Is("Ocr"),
            !demo && Is("Points"), prefs.Language, directForeground ? InputPolicy.Foreground : assist ? InputPolicy.Automatic : demo || mcp ? (InputPolicy?)null : SelectedRoute)
        {
            OptionalPicture = ConsumerMode && !mcp && !demo,
            Pace = demo || mcp ? ActionPace.Balanced : (ActionPace)prefs.Pace
        };
    }
    void Post(long id, Action change)
    {
        W.Dispatcher.BeginInvoke((Action)(() => { if (revision == id) change(); }), DispatcherPriority.Normal);
    }
    public async Task Local(bool read, bool demo, string overrideText = null, bool? companionGuide = null,
        CompanionContext.Turn dialog = null, TextBox overrideEditor = null, bool? previewOnly = null, bool fromRoom = false, bool routed = false, bool startVisual = false, string clarification = null)
    {
        if (working || mcp || voiceCancel != null || flow != null || liveCancel != null || InSheet)
            return;
        if (ConsumerMode && !read && !demo && !fromRoom && overrideText == null && Emergency(input.Text.Trim()).Length > 0 && MoreWork)
        {
            input.Clear();
            StopEverythingHere();
            return;
        }
        if (ConsumerMode) TaskNotice("");
        if (ConsumerMode && MoreWork && RunningCount >= Limit)
        {
            TaskNotice("最多同时处理 6 项任务。请先停下一项，或等它完成。");
            return;
        }
        if (room != null && !fromRoom)
        {
            if (!demo && !read && overrideText == null && !string.IsNullOrWhiteSpace(input.Text))
            {
                string submitted = input.Text;
                if (HandleRoomPhrase(room, submitted, true) && input.Text == submitted) input.Clear();
            }
            return;
        }
        if (fromRoom && (!handsFreeTurn || !RoomMatches(room))) return;
        if (ConsumerMode && !read && !demo && !fromRoom && dialog == null && overrideText == null &&
            !companionGuide.HasValue && previewOnly != true && LocalFeatureCommand(input.Text, ModelReady) is string feature)
        {
            if (!CanSubmitSpeech(input)) return;
            input.Clear();
            await OpenFeature(feature);
            return;
        }
        if (!routed && !fromRoom && ConsumerMode && !demo && dialog == null && overrideText == null && AutomaticContext)
        {
            await DirectRequest(input, read, previewOnly);
            return;
        }
        if (!read && !demo && overrideText == null && !CanSubmitSpeech(input))
            return;
        var target = picker.SelectedItem as Target;
        string text = demo ? Demo.Script : (overrideText ?? input.Text).Trim();
        bool guidance = !demo && !read && (companionGuide ?? Guided);
        if (ConsumerMode && !demo && !read && prefs.ContainsSavedKey(text))
        {
            Status("要求中含有已配置的密钥，请删去后再发送。", true);
            return;
        }
        if (ConsumerMode && !demo && !read && !ModelReady)
        {
            OpenModelSetup();
            return;
        }
        bool retained = ConsumerMode && !read && !demo && dialog == null && overrideText == null && followArmed;
        if (retained && !Fits(priorTurn))
        {
            ClearFollowup();
            Status("上次对话已经结束，请重新说一遍完整要求。", true);
            return;
        }
        string[] context = fromRoom ? room.Follow : clarification != null ?
            new[] { "Earlier unfinished request for reference only.\n" + clarification } :
            retained ? PriorWindowContext(priorTurn).Select(s =>
                "Earlier context for reference only. Do not repeat completed actions.\n" + s).ToArray() : null;
        if (!demo && target == null)
        {
            Status("请选择目标窗口。", true);
            picker.Focus();
            if (ConsumerMode) picker.IsDropDownOpen = true;
            return;
        }
        if (!read && text == "")
        {
            Status("先输入一个任务。", true);
            input.Focus();
            return;
        }
        if (!ConsumerMode && guidance && R("Local").IsChecked == true && await TryLocalGuide(target, text))
            return;
        var reference = ConsumerMode && !guidance && !demo && !read && previewOnly != true ?
            FollowPoint.Parse(text) : FollowPoint.Request.None;
        var referent = reference != FollowPoint.Request.None && Fits(pointerTurn) ? rememberedPointer : null;
        if (reference == FollowPoint.Request.Unclear && referent == null) reference = FollowPoint.Request.None;
        ClearPointerTurn();
        var sourceEditor = overrideText == null ? input : overrideEditor;
        var priorSpeech = reviewOnRelease && !read && !demo && !guidance && !companionGuide.HasValue &&
            dialog == null && overrideText == null && Is("Dry") && Is("Strict") && R("Local").IsChecked == true
            ? SpeechContext() : null;
        var draftReview = !demo && !read && !guidance && dialog == null && R("Local").IsChecked == true && sourceEditor != null
            ? new DraftReview(sourceEditor, text) : null;
        if (dialog == null && !read)
            ClearCompanionContext();
        ClearDrawing();
        long id = ++revision;
        var cancel = current = new CancellationTokenSource();
        var ct = cancel.Token;
        if (dialog?.UntilExpiry > 0)
            cancel.CancelAfter(dialog.UntilExpiry);
        if (retained) cancel.CancelAfter((int)Math.Max(1,priorTurn.Until - stopwatch.ElapsedMilliseconds));
        long until = retained ? priorTurn.Until : dialog?.UntilExpiry > 0 ? stopwatch.ElapsedMilliseconds + dialog.UntilExpiry : long.MaxValue;
        var owner = fromRoom ? room : null;
        int roomTurn = owner?.Turn ?? 0;
        bool dialogSuccess = false;
        if (ConsumerMode)
        {
            HideResult();
            runningModel = !read && !demo;
            inspectRequested = read;
            if (demo || read) ClearFollowup();
        }
        var total = Stopwatch.StartNew();
        B("Stop").Content = UiText.Text("停止任务");
        Busy(true);
        ResetSurface();
        Status(demo ? "正在打开练习窗口" : "准备操作");
        try
        {
            if (demo)
            {
                Demo.Close(fixture);
                fixture = Demo.Spawn();
                var child = fixture;
                target = await Task.Run(() => Demo.Wait(child, ct), ct);
                ct.ThrowIfCancellationRequested();
                await Refresh(target);
                if (ConsumerMode) automaticTarget = picker.SelectedItem as Target;
                ct.ThrowIfCancellationRequested();
                if (!ConsumerMode && string.IsNullOrWhiteSpace(input.Text))
                {
                    R("Local").IsChecked = true;
                    input.Text = Demo.Script;
                }
                Note("离线演示只操作独立练习窗口。");
            }
            bool background = ConsumerMode && !demo && (BackgroundRequested(text) ||
                context != null && context.Any(BackgroundRequested));
            bool interactive = !guidance && !read && previewOnly != true && !demo && ConsumerMode;
            var scope = task = CreateScope(target, demo, interactive, background);
            PreferForeground(scope, interactive && !background);
            bool Allowed() => !ct.IsCancellationRequested && stopwatch.ElapsedMilliseconds < Interlocked.Read(ref until) &&
                (owner == null || room == owner && !owner.Locked && owner.Online);
            if (ConsumerMode)
            {
                if (owner != null) scope.WaitForDirection = owner.WaitForDirection;
                scope.MayDispatch = () => Allowed() && (owner == null || !owner.Holding);
                scope.OperationFeedback = (frame, item, point, sent) =>
                {
                    int step = scope.CompletedActions + 1;
                    Post(id, () => TraceOperation(scope, frame, item, point, sent, step));
                };
                scope.OperationReadBack = (frame, item, point) =>
                    Post(id, () => ReadBackIndicator(scope, frame, item, point));
            }
            using var revoked = dialog == null ? default(CancellationTokenRegistration) : scope.Token.Register(cancel.Cancel);
            if (guidance)
                guideTask = scope;
            Announce(NarrationStage.Running);
            // Only a local submission creates this binding. Sharing clients, live
            // sessions and the script editor use their own review paths.
            var chosen = dialog?.Model ?? (!demo && !read && (ConsumerMode || R("Model").IsChecked == true) ? prefs.Options() : null);
            int submittedRoute = TurnRoute;
            Task<bool> BoundRequest(Review action) => W.Dispatcher.InvokeAsync(() =>
            {
                if (!Allowed() || !ConsumerMode || mcp || closingPanel || !working || InSheet ||
                    id != revision || current != cancel || task != scope || picker.SelectedItem != target ||
                    submittedRoute != TurnRoute || !scope.Active || scope.Target != target ||
                    (owner != null && (!handsFreeTurn || !RoomMatches(owner) || owner.Target != target)))
                    return false;
                var now = prefs.Options();
                if (chosen == null || chosen.Model != now.Model || chosen.Key != now.Key ||
                    chosen.Url != now.Url || chosen.Responses != now.Responses || chosen.UseSystemProxy != now.UseSystemProxy ||
                    chosen.Mode != now.Mode || chosen.Directions != now.Directions) return false;
                if (action != null && (!scope.IsActingOn(action.Snapshot) ||
                    action.Snapshot.View.target != target || (action.Control == null) == (action.Pointer == null)))
                    return false;
                if (action == null && !fromRoom) OpenTaskBar(scope);
                return Allowed() && scope.Active;
            }).Task;
            var job = new Runbook
            {
                Scope = scope,
                ReadOnly = read,
                Consumer = ConsumerMode,
                StartVisual = startVisual,
                Dry = guidance || !demo && !read && !companionGuide.HasValue && (ConsumerMode ? previewOnly == true : Is("Dry")),
                Guide = guidance ? new Func<Frame, Item, PointAction, string, CancellationToken, Task>((f, i, p, caption, token) =>
                    W.Dispatcher.InvokeAsync(() => ShowGuide(id, f, i, p, caption, token)).Task.Unwrap()) : null,
                TaskText = dialog?.TaskText ?? (retained || context?.Length > 0 ? "Prioritize the current request. Use history only to resolve references. Check the current window state and do not repeat completed steps.\n" + text : text),
                OriginalRequest = text,
                Referent = referent,
                ReferenceRequest = reference,
                PointOut = ConsumerMode && !read && !demo && previewOnly != true ?
                    new Func<Frame, Item, PointAction, string, CancellationToken, Task>((f, i, p, caption, token) =>
                        W.Dispatcher.InvokeAsync(() => ShowGuide(id, f, i, p, caption, token)).Task.Unwrap()) : null,
                StillAllowed = ConsumerMode ? new Func<bool>(Allowed) : null,
                Demo = demo,
                Model = chosen,
                CheckSubmission = ConsumerMode && chosen != null ? new Func<Review, Task<bool>>(BoundRequest) : null,
                ModelTextReview = dialog?.ReviewText ?? (ConsumerMode ? "\n\n" + text +
                    (context == null ? "" : "\n\n" + string.Join("\n",context)) : null),
                PriorUserRequests = dialog?.Prior ?? context,
                ModelLimit = prefs.Rounds,
                ReserveRequest = owner == null ? null : new Action(owner.ReserveRequest),
                CanBatch = prefs.OneReview,
                Ask = r => W.Dispatcher.InvokeAsync(() => Confirm(scope, r, ct, draftReview)).Task.Unwrap(),
                Show = f => Post(id, () =>
                {
                    Present(f);
                    if (read && !demo)
                        AuthorizeSpeechChoice(f);
                }),
                Note = s => Post(id, () => Note(s)),
                Phase = s => Post(id, () =>
                {
                    Status(s);
                    if (ConsumerMode && runningModel && s.StartsWith("等待模型", StringComparison.Ordinal))
                        NotifyReply("正在处理", "正在等待模型回复。", true, false);
                }),
                Highlight = (f, i, p) => Post(id, () => Mark(f, i, p))
            };
            await Task.Run(() => job.Start(ct), ct);
            ct.ThrowIfCancellationRequested();
            if (demo && !job.Verified)
                throw new Exception("未核对到练习结果。");
            Status("{0}    {1} 步   ·   {2} ms", false, UiText.Text(demo ? "后台演示已核对" : job.Final),
                job.Steps, total.ElapsedMilliseconds);
            if (owner != null && Allowed() && RoomMatches(owner) && owner.Turn == roomTurn &&
                !owner.NewSpeech && !InSheet && ReferenceEquals(owner.Target, target) && job.ModelTurnCompleted)
            {
                if (job.FollowUp) RememberRoomQuestion(owner, text, job.Reply);
                else if (!job.Dry || job.Guide != null)
                {
                    owner.Clarifying = false;
                    owner.Question = null;
                    RememberRoomText(owner, text);
                }
            }
            if (ConsumerMode && !read)
                PublishReply(job, text, overrideText == null, retained, target);
            if (ConsumerMode && read) SetMoment(Pulse.Stage.Success);
            if (!job.Paused && job.Final != "已暂停") Announce(NarrationStage.Completed);
            if ((job.Dry || job.Model != null) && !job.Indicated)
                R("LogTab").IsChecked = true;
            if (revision == id && priorSpeech != null && job.Dry && job.Model == null)
                KeepRehearsalContext(priorSpeech);
            dialogSuccess = job.ModelTurnCompleted && scope.Active;
        }
        catch (OperationCanceledException)
        {
            if (revision == id)
            {
                string receipt = ConsumerMode || dialog != null ? task?.StopWarning : null;
                if (ConsumerMode && receipt == null && task?.CompletedActions > 0)
                    receipt = UiText.Format("后续操作已取消。前 {0} 步已送达，无法撤回。", task.CompletedActions);
                if (ConsumerMode)
                {
                    EndReplySession();
                    ClearFollowup();
                    if (receipt != null) Answer("操作尚未核实", receipt, false, true, true);
                }
                Status(receipt ?? "任务已取消。", receipt != null);
            }
        }
        catch (Exception e)
        {
            if (revision == id)
            {
                Status(e.Message, true);
                Note(e.Message);
                Announce(NarrationStage.Failed);
                if (ConsumerMode)
                {
                    ClearFollowup();
                    Answer("任务已停止", e.Message, false, true, true);
                }
                ShowDetails(displayed?.View.image != null);
                R("LogTab").IsChecked = true;
                if (InSheet)
                    Dismiss();
            }
        }
        finally
        {
            if (dialog != null)
                CompleteCompanionTurn(dialog, dialogSuccess && revision == id && !ct.IsCancellationRequested);
            if (revision == id)
            {
                RemoveIndicator();
                if (guideTask == task)
                    guideTask = null;
                task?.End();
                task = null;
                current = null;
                Busy(false);
                if (ConsumerMode)
                {
                    runningModel = false;
                    if (read && displayed != null) SetDetails(true,true);
                    inspectRequested = false;
                    Adapt();
                }
                if (!fromRoom && !InSheet && W.IsActive && W.IsVisible && !read && !closingPanel && (!ConsumerMode || !detailsOpen) && companion?.IsActive != true)
                    input.Focus();
                if (draftReview?.Selected != null && picker.SelectedItem == target)
                    ReturnToDraft(draftReview);
            }
            cancel.Dispose();
        }
    }
}
