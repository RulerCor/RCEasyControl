using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

sealed partial class PanelUI
{
    Pulse pulse, conversationPulse, answerPulse;
    bool MayAnimatePulse => motion && !contrastMode && W.WindowState != WindowState.Minimized && !InSheet;
    Pulse.Stage moment = Pulse.Stage.Idle;
    bool inspectRequested, detailsOpen, closingPanel, isComposing;

    void InstallSurface()
    {
        ApplyPalette();
        ContextHint.Install(W, () => motion && !contrastMode);
        if (ConsumerMode)
        {
            System.ComponentModel.PropertyChangedEventHandler animationChanged = (s, e) =>
            {
                if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation) && !W.Dispatcher.HasShutdownStarted)
                    W.Dispatcher.BeginInvoke((Action)(() => { if (!closingPanel) RefreshPulseMotion(); }));
            };
            SystemParameters.StaticPropertyChanged += animationChanged;
            W.Closed += (s, e) => SystemParameters.StaticPropertyChanged -= animationChanged;
        }
        W.SourceInitialized += (s,e) =>
        {
            var source = PresentationSource.FromVisual(W) as System.Windows.Interop.HwndSource;
            source?.AddHook(ThemeChange);
        };
        if (!ConsumerMode)
        {
            Grid.SetColumn(Get<Grid>("Editor"), 0);
            Grid.SetColumnSpan(Get<Grid>("Editor"), 3);
            Grid.SetRow(Get<StackPanel>("RunArea"), 2);
            Get<Grid>("RailDock").VerticalAlignment = VerticalAlignment.Center;
            Get<Grid>("RailDock").RowDefinitions[0].Height = GridLength.Auto;
            Visible("More", false);
        }
        if (ConsumerMode)
        {
            R("Model").IsChecked = true;
            C("Dry").IsChecked = false;
            pulse = new Pulse(Get<Grid>("PulseSpot"));
            conversationPulse = new Pulse(Get<Grid>("ConversationPulseSpot"));
            answerPulse = new Pulse(Get<Grid>("AnswerPulseSpot"));
            var composer = Get<Border>("Composer");
            composer.IsKeyboardFocusWithinChanged += (s, e) => AnimateComposerFocus((bool)e.NewValue);
            B("Run").ToolTip = UiText.Text("Enter 开始，Shift + Enter 换行");
            W.Loaded += (s, e) => SetMoment(Pulse.Stage.Idle);
            input.PreviewKeyDown += (s, e) =>
            {
                // Leave IME candidate confirmation and Shift+Enter to the editor.
                if (e.Key != Key.Return || isComposing || Keyboard.Modifiers != ModifierKeys.None ||
                    InSheet || working || voiceCancel != null) return;
                e.Handled = true;
                if (!e.IsRepeat) _ = Local(false, false);
            };
            TextCompositionManager.AddPreviewTextInputStartHandler(input, (s, e) => { isComposing = true; FitEditor(); });
            TextCompositionManager.AddPreviewTextInputHandler(input, (s, e) => { isComposing = false; FitEditor(); });
            input.LostKeyboardFocus += (s, e) => { isComposing = false; FitEditor(); };
            InstallAccessoryBar();
            Click("ModelChoice", () => OpenFromBar(OpenModelSetup, "ModelChoice"));
            Click("HandsFree", OfferListening);
            Visible("HandsFree", true);
            Click("CopyAnswer", CopyReply);
            Click("FollowReply", ContinueReply);
            Click("AnswerDismiss", HideResult);
            Click("NewThread", FreshTask);
            Click("ForgetThread", () => { ClearFollowup(); input.Focus(); });
            Click("PreviewPlan", async () => await Local(false, false, previewOnly: true));
            W.Closing += (s, e) => { closingPanel = true; EndReplySession(); };
            W.Closed += (s, e) => { bubble?.Dispose(); bubble = null; };
        }
        else if (mcp)
        {
            B("StopReviewShare").SetBinding(UIElement.VisibilityProperty,
                new System.Windows.Data.Binding(nameof(UIElement.Visibility)) { Source = B("Stop") });
            Click("StopReviewShare", () => Stop("已停止共享"));
        }
        else
        {
            Visible("ScriptTools", true);
            Visible("Foot", true);
            Visible("Placeholder", true);
            foreach (var tool in new[] { "NewWorkspace", "DictateOnce", "VoicePrefs", "TargetPrefs", "AllTools" })
                Visible(tool, false);
            Visible("Access", true);
            Visible("ModelChoice", false);
            Visible("Greeting", false);
            Visible("Inspector", true);
            detailsOpen = true;
        }
        Click("Route", () =>
        {
            bool open = Get<StackPanel>("Access").Visibility != Visibility.Visible;
            Visible("Access", open);
            if (open) Settle(Get<StackPanel>("Access"), 5, 155);
            UpdateRoute();
            Adapt();
        });
        Click("More", () => { if (ConsumerMode) ToggleBar(); else TaskOptions(); });
        Click("InspectToggle", () => SetDetails(!detailsOpen, true));
        Click("StopWatch", () => Stop("已停止观察。"));
        Click("CloseDetails", () => { if (observing) Stop("已停止观察。"); SetDetails(false); });
    }
    IntPtr ThemeChange(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if ((message == 0x001A || message == 0x031A) && contrastMode != SystemParameters.HighContrast)
            W.Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
            {
                if (!closingPanel) { ApplyPalette(); Adapt(); RefreshPulseMotion(); }
            }));
        return IntPtr.Zero;
    }
    static System.Windows.Media.Imaging.BitmapFrame badge;
    bool contrastMode;
    System.Collections.Generic.Dictionary<string, Brush> panelColors;
    void LoadBrandMark()
    {
        // A fixed illustration from the executable. No desktop sampling,
        // always-on composition loop or file access in the input path.
        if (badge == null)
        {
            using var pack = typeof(PanelUI).Assembly.GetManifestResourceStream("Brand.ico");
            if (pack != null)
            {
                var icons = new System.Windows.Media.Imaging.IconBitmapDecoder(pack,
                    System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                badge = icons.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 80)).First();
                if (badge.CanFreeze) badge.Freeze();
            }
        }
        if (badge != null)
        {
            W.Icon = badge;
            Get<Image>("BrandMark").Source = badge;
        }
    }

    void ApplyPalette()
    {
        try { LoadBrandMark(); }
        catch { Visible("BrandMark", false); }
        SetPalette(true, SystemParameters.HighContrast);
    }
    internal void SetPalette(bool dark, bool contrast)
    {
        // The regular palette comes from XAML. High contrast can change while the window is open.
        contrastMode = contrast;
        if (panelColors == null)
            panelColors = W.Resources.Keys.OfType<string>().Where(key => W.Resources[key] is SolidColorBrush)
                .ToDictionary(key => key, key => (Brush)W.Resources[key]);
        foreach (var color in panelColors)
            W.Resources[color.Key] = color.Value;
        if (contrast)
        {
            foreach (var name in new[] { "Surface", "Deck", "Paper", "Muted", "Tint", "Hover", "Solid", "Veil", "Field", "Nav", "Crystal", "Press" })
                W.Resources[name] = SystemColors.WindowBrush;
            foreach (var name in new[] { "Ink", "WhiteInk", "Secondary", "Line", "Divider", "Success", "Hint", "Link", "Hot", "Pale", "Edge", "Focus", "Error" })
                W.Resources[name] = SystemColors.WindowTextBrush;
            W.Resources["Signal"] = SystemColors.HighlightBrush;
            W.Resources["OnSignal"] = SystemColors.HighlightTextBrush;
            W.Resources["OnError"] = SystemColors.WindowBrush;
        }
        Get<Border>("Drawer").CornerRadius = new CornerRadius(contrast ? 0 : 14);
        Get<Border>("Composer").CornerRadius = Get<Border>("ComposerFocus").CornerRadius = new CornerRadius(contrast ? 0 : 14);
    }
    void AnimateComposerFocus(bool focused)
    {
        var ring = Get<Border>("ComposerFocus");
        double opacity = ring.Opacity;
        double target = focused ? 1 : 0;
        ring.BeginAnimation(UIElement.OpacityProperty, null);
        ring.Opacity = target;
        if (motion && !contrastMode && W.IsVisible)
            ring.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(opacity, target,
                TimeSpan.FromMilliseconds(focused ? 110 : 80)) { FillBehavior = FillBehavior.Stop });
    }

    void Settle(FrameworkElement item, double y, double ms = 195)
    {
        if (!motion || contrastMode || !item.IsVisible) return;
        // Interactive rows stay where the pointer or key navigation found them.
        if (item is TextBlock)
        {
            var movement = new TranslateTransform();
            item.RenderTransform = movement;
            movement.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, 0, TimeSpan.FromMilliseconds(ms))
            { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        item.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.72, 1, TimeSpan.FromMilliseconds(Math.Min(ms,165)))
        { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
    void SetDetails(bool on, bool animate = false)
    {
        if (mcp && W.ActualWidth < 830) return;
        if (working && !observing && W.ActualWidth < 844 && on) return;
        detailsOpen = on;
        Adapt();
        if (on && animate) Settle(Get<Grid>("Inspector"), 9);
        if (!on && !working && W.IsActive && !InSheet) input.Focus();
    }
    void Adapt()
    {
        if (initializing) return;
        double width = Math.Max(W.ActualWidth, W.MinWidth);
        double height = Math.Max(W.ActualHeight, W.MinHeight);
        var drawer = Get<Border>("Drawer");
        bool snug = width < 580 || height < 586;
        double inset = width < 500 ? 8 : 16;
        drawer.Width = Math.Min(624, width - 2 * inset);
        drawer.Padding = snug ? new Thickness(16,10,16,14) : new Thickness(25,16,25,20);
        drawer.Margin = new Thickness(inset,8,inset,inset);
        var group = Get<Grid>("SheetActions");
        group.Margin = new Thickness(0,snug ? 10 : 16,0,0);

        bool shortPage = height < 570, narrow = width < 840, small = width < 540;
        bool classic = !ConsumerMode && !mcp;
        bool show = detailsOpen && !(width < 844 && working && !observing) &&
            (!classic || width >= 844 || !working && displayed != null);
        bool solo = show && width < 844 && !mcp;
        Visible("Rail", !solo);
        Visible("Inspector", show);
        double railWidth = show && !solo ? Math.Min(520, Math.Max(391, width * .46)) : Math.Min(width, 1020);
        Get<ColumnDefinition>("LeftCol").Width = solo ? new GridLength(0) : show ? new GridLength(railWidth) : new GridLength(1, GridUnitType.Star);
        Get<ColumnDefinition>("RightCol").Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Visible("Tools", !narrow && !mcp && !compact);
        Visible("MiniQuick", !mcp && (narrow || compact));
        Visible("Pin", !small);
        Visible("Max", !compact && width >= 480);
        Visible("Mode", !small);
        T("Wordmark").FontSize = small ? 16 : 18;
        Get<Image>("BrandMark").Width = small ? 26 : 29;
        Get<Grid>("TitleBar").Margin = new Thickness(small ? 10 : 19,1,6,1);
        var composerScroll = Get<ScrollViewer>("ComposerScroll");
        composerScroll.MaxHeight = Math.Max(220, height - 112);
        if (mcp) return;
        bool tight = railWidth < 555;
        bool minimal = railWidth < 464;
        var rail = Get<Border>("Rail");
        double gutter = tight ? 14 : 28;
        rail.Padding = new Thickness(gutter,0,gutter,0);
        double bottom = ConsumerMode && !show && !compact ? Math.Min(64, Math.Max(20, (height - 380) * .28)) : 12;
        rail.Margin = new Thickness(0,0,0,bottom);
        if (ConsumerMode) composerScroll.MaxHeight = Math.Max(200, height - bottom - 124);
        Get<Grid>("Inspector").Margin = solo ? new Thickness(14,4,14,0) : new Thickness(6,8,20,7);
        if (!ConsumerMode)
        {
            Visible("PracticeLine", height >= 565);
            Visible("More", false);
            Get<Grid>("Editor").Height = height < 600 ? 66 : 92;
        }
        T("Detail").MaxWidth = Math.Min(415, width * .43);
        Visible("Detail", !narrow && !show || working && !small);
        Visible("Read", !ConsumerMode || !minimal);
        B("Read").Content = UiText.Text(tight ? "查看" : "查看窗口");
        B("Read").Padding = new Thickness(tight ? 6 : 12,6,tight ? 6 : 12,6);
        B("InspectToggle").Content = UiText.Text(detailsOpen ? "返回任务" : "查看记录");
        Visible("InspectToggle", detailsOpen || log.Text.Length > 0 || displayed != null);
        B("InspectToggle").IsEnabled = !working || width >= 844;
        Visible("AnswerCard", ConsumerMode && hasAnswer);
        if (ConsumerMode) AdaptComposer(tight, minimal, shortPage, railWidth);
    }
    void SetCompact(bool enabled)
    {
        if (mcp || compact == enabled || InSheet) return;
        compact = enabled;
        var area = SystemParameters.WorkArea;
        if (enabled)
        {
            W.WindowState = WindowState.Normal;
            savedWidth = W.ActualWidth;
            savedHeight = W.ActualHeight;
            W.Width = Math.Min(486, area.Width - 20);
            W.Height = Math.Min(638, area.Height - 26);
        }
        else
        {
            W.Width = Math.Min(savedWidth, area.Width - 20);
            W.Height = Math.Min(savedHeight, area.Height - 26);
        }
        T("Mode").Text = enabled || desks.Count == 1 ? "" : UiText.Choose("Task ", "任务 ") + deskId;
        B("Compact").ToolTip = UiText.Text(enabled ? "展开工作区" : "紧凑模式");
        detailsOpen = !ConsumerMode && !enabled;
        Adapt();
        if (W.Left < area.Right && W.Left + W.Width > area.Right) W.Left = Math.Max(area.Left, area.Right - W.Width);
        if (W.Top < area.Bottom && W.Top + W.Height > area.Bottom) W.Top = Math.Max(area.Top, area.Bottom - W.Height);
    }
    void UpdateRoute()
    {
        T("RouteName").Text = UiText.Text(Guided ? "指引" : SelectedRoute == InputPolicy.Background ? "后台" :
            SelectedRoute == InputPolicy.Automatic ? "自动" : "前台") +
            (Is("Picture") ? UiText.Choose(" · Screen", " · 画面") : "");
        B("Route").Background = Is("Picture") || Get<StackPanel>("Access").Visibility == Visibility.Visible ? ColorOf("Tint") : Brushes.Transparent;
    }
    void UpdateModelFace()
    {
        if (!ConsumerMode || initializing) return;
        bool ready = ModelReady;
        var options = prefs.Options();
        SpeakFace();
        string suffix = string.IsNullOrEmpty(options.Mode) ? "" : " · " + UiText.Text(ModelCatalog.ModeName(options.Mode));
        if (prefs.SessionSelection) suffix += UiText.Choose(" · Session only", " · 仅本次");
        T("ModelLabel").Text = ready ? ModelCatalog.ModelName(options.Model) + suffix : UiText.Text("连接模型");
        B("ModelChoice").ToolTip = ready ? options.Model + suffix + (options.UseSystemProxy ? UiText.Choose(" · System proxy", " · 系统代理") : "") +
            UiText.Choose("   Change model or speed", "   更换模型或速度") : UiText.Text("选择服务和模型");
        T("CommandPrompt").Text = Guided ? UiText.Choose("What should I point out?", "想找什么位置？") : UiText.Text(followArmed ? "接着说" : "输入任务");
        B("Run").Content = UiText.Text(!ready ? "连接模型" : Guided ? "指给我看" : "开始");
        Visible("ModelChoice", true);
        Visible("PracticeLine", false);
        SetSendFace();
        UpdateRoute();
        if (!working && voiceCancel == null && !hasAnswer && !statusProblem)
        {
            if (room?.Listening == true) SetMoment(Pulse.Stage.Listening,"可以随时说话、补充要求或改口。");
            else SetMoment(Pulse.Stage.Idle);
        }
    }
    void RefreshPulseMotion()
    {
        pulse?.Set(moment, !MayAnimatePulse);
        if (answerPulse != null) answerPulse.Set(answerPulse.Current, !MayAnimatePulse);
        if (conversationPulse != null) UpdateConversationFeedback(room?.Progress ?? VoiceProgress.Idle);
    }

    void SetMoment(Pulse.Stage next, string hint = null, bool replay = false)
    {
        if (!ConsumerMode || closingPanel) return;
        string title, copy;
        switch (next)
        {
            case Pulse.Stage.Listening: title = "我在听"; copy = heldKey == F8Key && string.IsNullOrWhiteSpace(input.Text) && picker.SelectedItem != null && ModelReady ? "松开 F8 开始，按 Esc 取消。" : "说完后可以修改文字。"; break;
            case Pulse.Stage.Connecting: title = "正在连接麦克风"; copy = ""; break;
            case Pulse.Stage.Muted: title = "已静音"; copy = ""; break;
            case Pulse.Stage.Composing: title = "正在转写"; copy = "正在本机把语音转成文字。"; break;
            case Pulse.Stage.Thinking: title = "正在理解你的要求"; copy = "正在等待模型回复。"; break;
            case Pulse.Stage.Waiting: title = "需要你确认"; copy = "先检查本次操作的范围。"; break;
            case Pulse.Stage.Reading: title = "正在查看窗口"; copy = "正在读取目标窗口。"; break;
            case Pulse.Stage.Acting: title = Guided ? "正在找位置" : "正在操作"; copy = "连按两次 Esc 可以随时停止。"; break;
            case Pulse.Stage.Sent: title = "操作已发出"; copy = "正在读取应用返回的结果。"; break;
            case Pulse.Stage.Checking: title = "正在核对"; copy = "正在核对结果。"; break;
            case Pulse.Stage.Queued: title = "正在等待"; copy = "同一窗口的任务会依次进行。"; break;
            case Pulse.Stage.Reply: title = "模型回复"; copy = ""; break;
            case Pulse.Stage.Success: title = "已完成"; copy = "可以继续说，也可以开始新任务。"; break;
            case Pulse.Stage.Paused: title = "已暂停"; copy = "可以修改要求再继续。"; break;
            case Pulse.Stage.Fault: title = "需要你看一下"; copy = T("State").Text; break;
            default:
                title = room == null ? "" : room.Muted ? "已静音" : "正在连接麦克风";
                copy = !string.IsNullOrWhiteSpace(input.Text) ? "按 Enter 开始，按住 F8 补充文字。" :
                    picker.SelectedItem == null ? "说出应用名，或直接在当前应用里开始。" :
                    Guided ? "只告诉你怎么做，操作由你完成。" : "按住 F8 说话，或输入要求后按 Enter。";
                break;
        }
        bool changed = moment != next;
        moment = next;
        pulse?.Set(next, !MayAnimatePulse, replay);
        T("Heading").Text = UiText.Text(title);
        T("Reason").Text = UiText.Text(hint ?? copy);
        T("Reason").Visibility = next == Pulse.Stage.Fault && !string.IsNullOrWhiteSpace(T("Reason").Text)
            ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(T("Heading"), next == Pulse.Stage.Idle ? "" : UiText.Text(hint ?? copy));
        ShowActivity();
        if (changed && !InSheet && !hasAnswer) Settle(T("Heading"), 3, 130);
    }
    void ReflectStatus(string text, bool problem)
    {
        if (closingPanel || initializing || voiceCancel != null) return;
        if (InSheet && working) { SetMoment(Pulse.Stage.Waiting); return; }
        if (problem)
        {
            SetMoment(Pulse.Stage.Fault);
            return;
        }
        if (!working) { if (!hasAnswer) SetMoment(Pulse.Stage.Idle); return; }
        if (text.StartsWith("等待模型", StringComparison.Ordinal))
        {
            if (task != null && RecentReadBack)
                OperationTitle(task, UiText.Choose("Window read back · Checking outcome", "已读回窗口，正在核对结果"), Pulse.Stage.Checking);
            else SetMoment(Pulse.Stage.Thinking);
        }
        else if (text.StartsWith("读取", StringComparison.Ordinal) || text.StartsWith("准备", StringComparison.Ordinal))
            SetMoment(Pulse.Stage.Reading);
        else if (text.StartsWith("等待操作", StringComparison.Ordinal) || text.StartsWith("正在操作", StringComparison.Ordinal))
            SetMoment(Pulse.Stage.Acting);
        else if (text == WindowQueue.Waiting || text.StartsWith("等待同一", StringComparison.Ordinal))
            SetMoment(Pulse.Stage.Queued);
        else if (!string.IsNullOrEmpty(text))
        {
            T("Heading").Text = UiText.Text(text);
            if (moment == Pulse.Stage.Idle) moment = Pulse.Stage.Reading;
            pulse?.Set(moment, !MayAnimatePulse);
            ShowActivity();
        }
    }
    Button LinkRow(string label, string detail, Action action, string id, Action parent = null)
    {
        var row = new Button
        {
            MinHeight = 49, Padding = new Thickness(12,6,12,6), Margin = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center
        };
        row.SetResourceReference(Control.BackgroundProperty, "Surface");
        row.Style = (Style)W.FindResource("RowButton");
        var group = new DockPanel { LastChildFill = true };
        var arrow = new System.Windows.Shapes.Path { Data = Geometry.Parse("M1,1 L6,6 1,11"), StrokeThickness = 1.6,
            Margin = new Thickness(7,0,2,0), VerticalAlignment = VerticalAlignment.Center };
        arrow.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"Secondary");
        DockPanel.SetDock(arrow, Dock.Right);
        group.Children.Add(arrow);
        string drawing = id switch
        {
            "Models" => "M3 6 L12 1 21 6 21 17 12 22 3 17 Z M3 6 L12 11 21 6 M12 11 V22 M8 4 L17 8",
            "ProxyOptions" => "M1 5 H17 M13 1 L17 5 13 9 M22 17 H6 M10 13 L6 17 10 21 M1 16 V11 M22 6 V11",
            "VoiceOptions" => "M8 5 A4 4 0 0 1 16 5 V11 A4 4 0 0 1 8 11 Z M4 10 V11 A8 8 0 0 0 20 11 V10 M12 19 V23",
            "ControlOptions" => "M2 6 H7 M11 6 H22 M2 16 H13 M17 16 H22 M7 2 V10 H11 V2 Z M13 12 V20 H17 V12 Z",
            "OutputOptions" => "M2 3 H22 V17 H11 L6 22 V17 H2 Z M6 8 H18 M6 12 H14",
            "McpOptions" => "M10 6 H7 A5 5 0 1 0 7 16 H10 M14 6 H17 A5 5 0 1 1 17 16 H14 M7 11 H17",
            "TryPractice" => "M2 2 H22 V21 H2 Z M9 7 L16 12 9 16 Z",
            "UpdateSettings" => "M4 10 A8 8 0 0 1 19 6 L21 9 M21 3 V9 H15 M20 14 A8 8 0 0 1 5 18 L3 15 M3 21 V15 H9",
            "OpenLogs" => "M3 1 H15 L21 7 V22 H3 Z M15 1 V7 H21 M7 12 H17 M7 17 H13",
            _ => null
        };
        if (drawing != null)
        {
            var icon = new System.Windows.Shapes.Path { Data = Geometry.Parse(drawing), StrokeThickness = 1.65,
                Stretch = Stretch.Uniform, Width = 21, Height = 21, Margin = new Thickness(0,0,11,0), VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"Link");
            DockPanel.SetDock(icon,Dock.Left);
            group.Children.Add(icon);
        }
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(new TextBlock { Text = UiText.Text(label), FontSize = 16, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(detail))
        {
            row.ToolTip = UiText.Text(detail);
            AutomationProperties.SetHelpText(row, UiText.Text(detail));
        }
        group.Children.Add(lines);
        row.Content = group;
        AutomationProperties.SetName(row, UiText.Text(label));
        AutomationProperties.SetAutomationId(row, id);
        row.Click += (s, e) =>
        {
            if (recording != null && (id == "ProxyOptions" || id == "VoiceOptions" || id == "ControlOptions" || id == "OutputOptions" || id == "UpdateSettings"))
            {
                T("SheetTitle").Text = UiText.Text("正在收音，请先结束对话");
                return;
            }
            if (parent != null) OpenChild(action, parent, id);
            else { Dismiss(); action(); }
        };
        Body.Children.Add(row);
        return row;
    }
    void OpenOptions()
    {
        BeginSheet("设置", "完成", BackSheet);
        Visible("Decline", false);
        LinkRow("模型与速度", ModelReady ? T("ModelLabel").Text : "选择服务，连接模型", OpenModelSetup, "Models", Settings);
        LinkRow("系统代理", "选择跟随 Windows 系统代理的模型服务商", OpenProxyChoices, "ProxyOptions", Settings);
        LinkRow("语音输入", "听写语言、语音包和全局听写", OpenVoiceChoices, "VoiceOptions", Settings);
        LinkRow("操作偏好", "快捷键、动作速度和模型偏好", OpenControlChoices, "ControlOptions", Settings);
        LinkRow("界面语言", "选择菜单和控件的显示语言", OpenLanguageChoices, "InterfaceLanguage", Settings);
        LinkRow("回复与显示", "弹窗、朗读、标注和减少动态效果", OpenOutputChoices, "OutputOptions", Settings);
        LinkRow("连接客户端", "通过 MCP 连接 Codex 或其他客户端", ConnectionPanel, "McpOptions", Settings);
        LinkRow("离线练习", "只操作随程序打开的练习窗口", () => _ = Local(false, true), "TryPractice");
        LinkRow("软件更新", UpdateLabel, OpenUpdates, "UpdateSettings", Settings);
        LinkRow("详细日志", "查看、复制或导出本机诊断记录", OpenLogPanel, "OpenLogs", Settings);
    }
    void TaskOptions()
    {
        if (mcp || working || InSheet || voiceCancel != null || room != null) return;
        if (!ConsumerMode) { QuickFind(); return; }
        BeginSheet("更多操作", "完成", BackSheet);
        Visible("Decline", false);
        if (!Guided) LinkRow("指给我看", "让模型标出位置，由你操作", () => { R("Guide").IsChecked = true; input.Focus(); }, "GuideOnce");
        else LinkRow("帮我操作", "直接执行，明确指定时才用后台", () => { R("Silent").IsChecked = true; input.Focus(); }, "ReturnToWork");
        LinkRow("只看下一步", "会请求模型，不执行动作", () => _ = Local(false, false, previewOnly: true), "ShowPlan");
        LinkRow("保存任务", "Ctrl + S", SaveRecipe, "SaveText", TaskOptions);
        LinkRow("查看窗口", "只在本机查看，Ctrl + R", () => _ = Local(true, false), "InspectHere");
        LinkRow("持续观察", "留在本机，随时停止", () => _ = Watch(), "Observe");
        LinkRow("桌面讲解", "选择一个窗口或显示器", OpenLesson, "PresentDesktop");
        LinkRow("离线练习", "只操作程序自带的练习窗口", () => _ = Local(false, true), "PracticeMore");
        LinkRow("查找功能", "Ctrl + K", () => QuickFind(), "FindMore", TaskOptions);
        LinkRow("任务库", null, Library, "MyTasks", TaskOptions);
        LinkRow("紧凑模式", null, () => SetCompact(!compact), "ToggleSize");
        LinkRow(W.Topmost ? "取消置顶" : "窗口置顶", null, () => ClickControl("Pin"), "AlwaysOnTop");
        LinkRow("查看耗时", null, Diagnostics, "ViewLatency", TaskOptions);
        var choices = Body.Children.OfType<Button>().ToArray();
        var group = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var item in choices)
        {
            Body.Children.Remove(item);
            item.Margin = new Thickness(3,3,3,3);
            group.Children.Add(item);
        }
        Body.Children.Add(group);
    }
}
