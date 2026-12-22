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
    bool escHeld;
    PilotVoice voice;
    CancellationTokenSource voiceCancel;
    double savedWidth = 1120, savedHeight = 772;
    public PanelUI(bool remote, LocalStore storage = null, bool deferEnumeration = false, Func<List<Target>> windows = null)
    {
        mcp = remote;
        enumerate = windows ?? Native.List;
        practiceOnly = deferEnumeration;
        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Panel.xaml"))
            W = (Window)XamlReader.Load(xaml);
        store = storage ?? new LocalStore();
        bool failed = false;
        prefs = mcp ? new Preferences() : store.Load(out failed);
        picker = Get<ComboBox>("Picker");
        input = Get<TextBox>("Input");
        log = Get<TextBox>("Log");
        filter = Get<TextBox>("Filter");
        list = Get<ListBox>("Controls");
        preview = Get<Image>("Preview");
        overlay = Get<Canvas>("Overlay");
        Click("Min", () => W.WindowState = WindowState.Minimized);
        Click("Max", () => W.WindowState = W.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        Click("Pin", () => { W.Topmost = !W.Topmost; B("Pin").Background = W.Topmost ? ColorOf("Signal") : Brushes.Transparent; B("Pin").ToolTip = W.Topmost ? "取消置顶" : "窗口置顶"; });
        Click("CloseButton", () => W.Close());
        Click("Compact", () => SetCompact(!compact));
        Click("Refresh", async () => await Refresh());
        Click("Watch", async () => await Watch());
        Click("Lesson", OpenLesson);
        Click("Read", async () => await Local(true, false));
        Click("DemoButton", async () => await Local(false, true));
        Click("Run", async () => { if (mcp) Share(); else await Local(false, false); });
        Click("Stop", () => Stop(mcp ? "已停止共享" : "已停止，已发送的操作无法撤销。"));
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
        Click("Decline", Dismiss);
        Click("Dismiss", Dismiss);
        Click("Accept", () => submit?.Invoke());
        InstallTargetPicker();
        InstallWorkspace();
        InstallDictation();
        InstallCollaboration();
        picker.SelectionChanged += (s, e) =>
        {
            CancelGuideWork("目标已切换，请重新指定位置。");
            ForgetTarget();
            picker.ToolTip = picker.SelectedItem?.ToString();
            Visible("Prompt", picker.SelectedItem == null);
            if (!working && !initializing)
                ResetSurface();
        };
        input.TextChanged += (s, e) => Visible("Placeholder", input.Text.Length == 0);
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
        W.Closing += (s, e) =>
        {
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
        W.StateChanged += (s, e) => { B("Max").Content = W.WindowState == WindowState.Maximized ? "\uE923" : "\uE922"; };
        W.Loaded += (s, e) => { Adapt(); if (!mcp && !deferEnumeration && picker.SelectedItem == null) _ = Refresh(); };
        poll.Tick += (s, e) => Tick();
        if (mcp)
        {
            foreach (var elem in new[] { "TaskHead", "Editor", "Foot", "Read", "DemoButton", "Watch", "Lesson", "Tools", "AddAction", "Compact", "Modes", "Diagnostics", "Actions" })
                Visible(elem, false);
            Visible("Strict", true);
            Visible("RemoteHint", true);
            B("Run").IsEnabled = false;
            T("Mode").Text = "MCP";
            B("Run").Content = "允许共享此窗口";
            T("EmptyTitle").Text = "只共享你选中的窗口";
            T("EmptyBody").Text = "客户端请求访问。授权前不会采集画面或读取目标控件。";
            W.Title = "RCEasyControl  ·  MCP";
            W.ShowActivated = false;
        }
        if (SystemParameters.HighContrast)
        {
            W.Resources["Ink"] = SystemColors.WindowTextBrush;
            W.Resources["Surface"] = SystemColors.WindowBrush;
            W.Resources["Paper"] = SystemColors.WindowBrush;
            W.Resources["Muted"] = SystemColors.ControlBrush;
            W.Resources["Signal"] = SystemColors.HighlightBrush;
            B("Run").Foreground = SystemColors.HighlightTextBrush;
        }
        var area = SystemParameters.WorkArea;
        W.MinHeight = Math.Min(W.MinHeight, Math.Max(390, area.Height - 26));
        if (area.Width < 926)
        {
            W.MinWidth = 420;
            if (!mcp)
                W.Loaded += (s, e) => SetCompact(true);
            else
            {
                Visible("Inspector", false);
                Get<ColumnDefinition>("LeftCol").Width = new G(1, GridUnitType.Star);
                Get<ColumnDefinition>("RightCol").Width = new G(0);
            }
        }
        W.Width = Math.Max(W.MinWidth, Math.Min(W.Width, area.Width - 36));
        W.Height = Math.Max(W.MinHeight, Math.Min(W.Height, area.Height - 36));
        initializing = false;
        PolicyChanged();
        if (failed)
            Status("本地设置无法解密，本次使用默认设置。", true);
    }
    void Adapt()
    {
        if (initializing)
            return;
        Get<Border>("Drawer").Width = Math.Min(576, Math.Max(360, W.ActualWidth - 2));
        if (!mcp)
        {
            bool shortWindow = W.ActualHeight < 660;
            Get<DockPanel>("RailDock").Margin = shortWindow ? new Thickness(19, 7, 19, 10) : new Thickness(24, 20, 24, 22);
            Get<StackPanel>("TaskHead").Margin = shortWindow ? new Thickness(0, 5, 0, 5) : new Thickness(0, 16, 0, 8);
            Get<StackPanel>("RunArea").Margin = shortWindow ? new Thickness(0, 5, 0, 0) : new Thickness(0, 14, 0, 0);
            Get<DockPanel>("Foot").Margin = shortWindow ? new Thickness(0, 2, 0, 0) : new Thickness(0, 8, 0, 0);
            C("Strict").Margin = shortWindow ? new Thickness(0, 5, 0, 0) : new Thickness(0, 12, 0, 0);
            Get<Grid>("Editor").Height = Math.Min(520, Math.Max(92, W.ActualHeight - 584));
            Get<ColumnDefinition>("LeftCol").Width = compact ? new G(1, GridUnitType.Star) : new G(Math.Min(474, Math.Max(397, W.ActualWidth * .365)));
        }
    }
    void SetCompact(bool enabled)
    {
        if (mcp || compact == enabled || InSheet)
            return;
        compact = enabled;
        if (enabled)
        {
            W.WindowState = WindowState.Normal;
            savedWidth = W.ActualWidth;
            savedHeight = W.ActualHeight;
            W.MinWidth = 420;
            W.Width = 448;
            W.Height = Math.Min(716, SystemParameters.WorkArea.Height - 32);
        }
        else
        {
            W.MinWidth = Math.Min(900, Math.Max(420, SystemParameters.WorkArea.Width - 28));
            W.Width = savedWidth;
            W.Height = savedHeight;
        }
        Visible("MiniQuick", enabled);
        Visible("Inspector", !enabled);
        Visible("Tools", !enabled);
        Visible("Max", !enabled);
        T("Wordmark").FontSize = enabled ? 18 : 22;
        T("Mode").Text = enabled || desks.Count == 1 ? "" : "任务 " + deskId;
        Get<ColumnDefinition>("RightCol").Width = enabled ? new G(0) : new G(1, GridUnitType.Star);
        B("Compact").ToolTip = enabled ? "展开工作区" : "紧凑模式";
        Adapt();
        var area = SystemParameters.WorkArea;
        if (W.Left < area.Right && W.Left + W.Width > area.Right)
            W.Left = Math.Max(area.Left, area.Right - W.Width);
    }
    void KeyPressed(object sender, KeyEventArgs e)
    {
        if (!mcp && !InSheet && e.Key == Key.F9 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                ToggleCompanion();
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
            else if (InSheet)
            {
                Dismiss();
                e.Handled = true;
            }
            else if (voiceCancel != null)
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
        if (!mcp && !InSheet && e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            NewPanel(false);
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
        if (e.Key == Key.J)
        {
            e.Handled = true;
            ArrangeDraft();
        }
    }
    void Tick()
    {
        long now = stopwatch.ElapsedMilliseconds;
        bool down = Native.GetAsyncKeyState(27) < 0;
        if (down && !escHeld)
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
        C("Ocr").IsEnabled = C("Points").IsEnabled = picture;
        if (!picture)
        {
            C("Ocr").IsChecked = C("Points").IsChecked = false;
        }
        T("ModeHint").Text = Is("Strict") ? "不移动鼠标，遇到不支持的控件时暂停。" : "辅助功能可能抢焦点，操作前逐步确认。";
        preview.Cursor = Is("Points") && !mcp ? Cursors.Cross : Cursors.Arrow;
        if (!mcp)
        {
            var ai = R("Model").IsChecked == true;
            B("Run").Content = Is("Dry") ? (ai ? "规划下一步" : "演练任务") : (ai ? "开始模型任务" : Is("Strict") ? "后台执行" : "执行任务");
            T("Placeholder").Text = ai ? "描述想在这个窗口完成的任务" : "输入 上海\n点击 查询\n等待出现 已查询 上海";
            Visible("Arrange", !ai);
            B("Syntax").Content = ai ? "配置模型" : "查看语法";
            ApplyRouteText(ai);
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
                R("OcrTab").Content = "识别文字";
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
            picker.ItemsSource = items;
            if (keep != null)
                picker.SelectedItem = items.FirstOrDefault(x => x.Pid == keep.Pid && x.H == keep.H && x.Start == keep.Start);
            Visible("Prompt", picker.SelectedItem == null);
        }
        catch { Status("无法获取窗口列表。", true); }
    }
    void Busy(bool on)
    {
        working = on;
        if (!on)
        {
            B("AddAction").IsEnabled = list.SelectedIndex >= 0;
            Get<Border>("SignalLight").Background = statusProblem ? ColorOf("Signal") : Brushes.LightGreen;
        }
        Get<Grid>("Options").IsEnabled = !on;
        Visible("ActionRow", !on);
        Visible("Stop", on);
        foreach (string key in new[] { "Quick", "MiniQuick", "Library", "Connect", "Settings", "DemoButton", "Diagnostics", "Actions" })
            B(key).IsEnabled = !on;
        RefreshCompanion();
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
            if (drawing == null && liveCancel == null && flow == null)
            poll.Stop();
    }
    void Status(string text, bool problem = false)
    {
        statusProblem = problem;
        T("State").Text = text;
        T("State").ToolTip = text;
        RefreshCompanion();
        Get<Border>("SignalLight").Background = problem ? ColorOf("Signal") : working ? Brushes.Gold : Brushes.LightGreen;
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
        ClearCompanionContext();
        RevokeSpeechChoice();
        if (voiceCancel != null)
            CancelVoice();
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
                    Status("请选择窗口并允许共享");
                    await Refresh();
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
        var scope = CreateScope(target, false);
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
        B("Stop").Content = "停止共享";
        Status("正在共享  " + target);
        T("EmptyTitle").Text = "正在共享选定窗口";
        T("EmptyBody").Text = "等待客户端读取。单步和整批操作都需要确认。";
    }
    Session CreateScope(Target t, bool demo) => new Session(t, demo || Is("Strict"), demo || Is("Picture"), !demo && Is("Ocr"),
        !demo && Is("Points"), prefs.Language, demo || mcp ? (InputPolicy?)null : SelectedRoute)
    {
        Pace = demo || mcp ? ActionPace.Balanced : (ActionPace)prefs.Pace
    };
    void Post(long id, Action change)
    {
        W.Dispatcher.BeginInvoke((Action)(() => { if (revision == id) change(); }), DispatcherPriority.Normal);
    }
    public async Task Local(bool read, bool demo, string overrideText = null, bool? companionGuide = null,
        CompanionContext.Turn dialog = null, TextBox overrideEditor = null)
    {
        if (working || mcp || voiceCancel != null || flow != null || liveCancel != null || InSheet)
            return;
        if (!read && !demo && overrideText == null && !CanSubmitSpeech(input))
            return;
        var target = picker.SelectedItem as Target;
        string text = demo ? Demo.Script : (overrideText ?? input.Text).Trim();
        bool guidance = !demo && !read && (companionGuide ?? Guided);
        if (!demo && target == null)
        {
            Status("请选择目标窗口。", true);
            picker.Focus();
            return;
        }
        if (!read && text == "")
        {
            Status("先输入一个任务。", true);
            input.Focus();
            return;
        }
        if (guidance && R("Local").IsChecked == true && await TryLocalGuide(target, text))
            return;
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
        bool dialogSuccess = false;
        var total = Stopwatch.StartNew();
        B("Stop").Content = "停止任务";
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
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(input.Text))
                {
                    R("Local").IsChecked = true;
                    input.Text = Demo.Script;
                }
                Note("离线演示只操作独立练习窗口。");
            }
            var scope = task = CreateScope(target, demo);
            using var revoked = dialog == null ? default(CancellationTokenRegistration) : scope.Token.Register(cancel.Cancel);
            if (guidance)
                guideTask = scope;
            Announce(NarrationStage.Running);
            var job = new Runbook
            {
                Scope = scope,
                ReadOnly = read,
                Dry = guidance || !demo && !read && !companionGuide.HasValue && Is("Dry"),
                Guide = guidance ? new Func<Frame, Item, PointAction, string, CancellationToken, Task>((f, i, p, caption, token) =>
                    W.Dispatcher.InvokeAsync(() => ShowGuide(id, f, i, p, caption, token)).Task.Unwrap()) : null,
                TaskText = dialog?.TaskText ?? text,
                Demo = demo,
                Model = dialog?.Model ?? (!demo && !read && R("Model").IsChecked == true ? prefs.Options() : null),
                ModelTextReview = dialog?.ReviewText,
                PriorUserRequests = dialog?.Prior,
                ModelLimit = prefs.Rounds,
                CanBatch = prefs.OneReview,
                Ask = r => W.Dispatcher.InvokeAsync(() => Confirm(scope, r, ct, draftReview)).Task.Unwrap(),
                Show = f => Post(id, () =>
                {
                    Present(f);
                    if (read && !demo)
                        AuthorizeSpeechChoice(f);
                }),
                Note = s => Post(id, () => Note(s)),
                Phase = s => Post(id, () => Status(s)),
                Highlight = (f, i, p) => Post(id, () => Mark(f, i, p))
            };
            await Task.Run(() => job.Start(ct), ct);
            ct.ThrowIfCancellationRequested();
            if (demo && !job.Verified)
                throw new Exception("未核对到练习结果。");
            Status((demo ? "后台演示已核对" : job.Final) + "    " + job.Steps + " 步   ·   " + total.ElapsedMilliseconds + " ms");
            Announce(NarrationStage.Completed);
            if (job.Dry || job.Model != null)
                R("LogTab").IsChecked = true;
            if (revision == id && priorSpeech != null && job.Dry && job.Model == null)
                KeepRehearsalContext(priorSpeech);
            dialogSuccess = job.ModelTurnCompleted && scope.Active;
        }
        catch (OperationCanceledException)
        {
            if (revision == id)
            {
                string receipt = dialog == null ? null : task?.StopWarning;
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
                if (guideTask == task)
                    guideTask = null;
                task?.End();
                task = null;
                current = null;
                Busy(false);
                if (draftReview?.Selected != null && picker.SelectedItem == target)
                    ReturnToDraft(draftReview);
            }
            cancel.Dispose();
        }
    }
}
