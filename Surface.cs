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
    Pulse pulse;
    Pulse.Stage moment = Pulse.Stage.Idle;
    bool inspectRequested, detailsOpen, closingPanel, isComposing;
    bool runtimeDark;
    void InstallSurface()
    {
        ApplyPalette();
        if (ConsumerMode)
        {
            R("Model").IsChecked = true;
            C("Dry").IsChecked = false;
            pulse = new Pulse(Get<Grid>("PulseSpot"));
            B("Run").ToolTip = "Enter 开始，Shift + Enter 换行";
            W.Loaded += (s, e) => SetMoment(Pulse.Stage.Idle);
            input.PreviewKeyDown += (s, e) =>
            {
                // Leave IME candidate confirmation and Shift+Enter to the editor.
                if (e.Key != Key.Return || isComposing || Keyboard.Modifiers != ModifierKeys.None ||
                    InSheet || working || voiceCancel != null) return;
                e.Handled = true;
                if (!e.IsRepeat) _ = Local(false, false);
            };
            TextCompositionManager.AddPreviewTextInputStartHandler(input, (s, e) => isComposing = true);
            TextCompositionManager.AddPreviewTextInputHandler(input, (s, e) => isComposing = false);
            input.LostKeyboardFocus += (s, e) => isComposing = false;
            input.GotKeyboardFocus += (s, e) => Get<Border>("Composer").SetResourceReference(Border.BorderBrushProperty, "Link");
            input.LostKeyboardFocus += (s, e) => Get<Border>("Composer").SetResourceReference(Border.BorderBrushProperty, "Line");
            InstallAccessoryBar();
            Click("ModelChoice", OpenModelSetup);
            Click("HandsFree", OfferListening);
            Visible("HandsFree", true);
            Click("CopyAnswer", CopyReply);
            Click("FollowReply", ContinueReply);
            Click("AnswerDismiss", HideResult);
            Click("NewThread", FreshTask);
            Click("ForgetThread", () => { ClearFollowup(); input.Focus(); });
            Click("EndGrant", () =>
            {
                if (working) Stop("已结束连续操作。已发出的动作无法撤回。");
                else { ForgetRunGrant(); ClearFollowup(); Status("已结束连续操作。"); }
            });
            Click("PreviewPlan", async () => await Local(false, false, previewOnly: true));
            W.Closing += (s, e) => { closingPanel = true; EndReplySession(); };
            W.Closed += (s, e) => { bubble?.Dispose(); bubble = null; };
            W.IsVisibleChanged += (s, e) => { if (!W.IsVisible) ForgetRunGrant(); };
        }
        else if (!mcp)
        {
            Visible("ScriptTools", true);
            Visible("Foot", true);
            foreach (var tool in new[] { "NewWorkspace", "DictateOnce", "VoicePrefs", "TargetPrefs", "AllTools" })
                Visible(tool, false);
            Visible("Access", true);
            Visible("ModelChoice", false);
            Visible("Greeting", false);
            Visible("SurfaceShadow", false);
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
        W.PreviewMouseDown += (s, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || !motion) return;
            var child = e.OriginalSource as DependencyObject;
            while (child is Visual && !(child is Button))
                child = VisualTreeHelper.GetParent(child);
            if (child is Button button && button.IsEnabled)
            {
                var transform = new ScaleTransform(1, 1);
                button.RenderTransformOrigin = new Point(.5,.5);
                button.RenderTransform = transform;
                var down = new DoubleAnimation(1, .972, TimeSpan.FromMilliseconds(72))
                { AutoReverse = true, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop };
                transform.BeginAnimation(ScaleTransform.ScaleXProperty, down);
                transform.BeginAnimation(ScaleTransform.ScaleYProperty, down);
            }
        };
    }
    void ApplyPalette()
    {
        bool dark = false;
        if (!practiceOnly && !SystemParameters.HighContrast)
        {
            try
            {
                dark = Equals(0, Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1));
            }
            catch { /* Default to the light palette if the system preference is unavailable. */ }
        }
        SetPalette(dark, SystemParameters.HighContrast);
    }
    internal void SetPalette(bool dark, bool contrast)
    {
        runtimeDark = dark;
        string[] names = { "Paper", "Surface", "Ink", "Secondary", "Muted", "Line", "Link", "Hint", "Success", "Error", "Tint", "Hover", "Signal", "OnSignal" };
        string[] colors = dark
            ? new[] { "#17181C", "#24252B", "#F5F5F7", "#BBC0CE", "#32343A", "#41434C", "#81BCFF", "#B0B6C5", "#60D7A0", "#FF9B96", "#173357", "#20A6C5FF", "#0066CC", "#FFFFFF" }
            : new[] { "#F6F7FA", "#FFFFFF", "#1D1D1F", "#555D6F", "#ECEEF3", "#DDE1E8", "#005FC0", "#656B7D", "#147348", "#B52B28", "#E6F1FF", "#10003872", "#0066CC", "#FFFFFF" };
        for (int i = 0; i < names.Length; i++)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
            brush.Freeze();
            W.Resources[names[i]] = brush;
        }
        if (contrast)
        {
            foreach (var key in new[] { "Surface", "Paper", "Muted", "Tint", "Hover" }) W.Resources[key] = SystemColors.WindowBrush;
            foreach (var key in new[] { "Ink", "Secondary", "Link", "Line", "Success", "Hint" }) W.Resources[key] = SystemColors.WindowTextBrush;
            W.Resources["Signal"] = W.Resources["Error"] = SystemColors.HighlightBrush;
            W.Resources["OnSignal"] = SystemColors.HighlightTextBrush;
            B("Stop").Foreground = SystemColors.HighlightTextBrush;
        }
        Get<Border>("SurfaceShadow").Visibility = contrast || !ConsumerMode ? Visibility.Collapsed : Visibility.Visible;
    }
    void Settle(FrameworkElement item, double y, double ms = 195)
    {
        if (!motion || !item.IsVisible) return;
        var movement = new TranslateTransform();
        item.RenderTransform = movement;
        movement.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, 0, TimeSpan.FromMilliseconds(ms))
        { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        item.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.78, 1, TimeSpan.FromMilliseconds(ms * .68))
        { FillBehavior = FillBehavior.Stop });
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
        drawer.Width = Math.Min(570, width - 32);
        drawer.MaxHeight = Math.Max(228, height - 92);
        drawer.Padding = width < 520 || height < 660 ? new Thickness(19,14,15,17) : new Thickness(28,22,24,24);
        bool shortPage = height < 650, narrow = width < 825, small = width < 540;
        bool show = detailsOpen && !(width < 844 && working && !observing) && (ConsumerMode || mcp || width >= 844);
        bool solo = show && width < 844 && ConsumerMode;
        Visible("Rail", !solo);
        Visible("Inspector", show);
        var railWidth = show && !solo ? Math.Min(498, Math.Max(397, width * .46)) : Math.Min(width, 762);
        Get<ColumnDefinition>("LeftCol").Width = solo ? new GridLength(0) : show ? new GridLength(railWidth) : new GridLength(1, GridUnitType.Star);
        Get<ColumnDefinition>("RightCol").Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Visible("Tools", !narrow && !mcp && !compact);
        Visible("MiniQuick", !mcp && (narrow || compact));
        Visible("Pin", !small);
        Visible("Max", !compact && !small);
        Visible("Mode", !small);
        T("Wordmark").FontSize = small ? 16 : 18;
        if (mcp) return;
        bool tight = railWidth < 550;
        bool minimal = railWidth < 463;
        Get<Border>("Rail").Padding = new Thickness(tight ? 10 : 36,0,tight ? 10 : 36,0);
        Get<Grid>("Inspector").Margin = solo ? new Thickness(14,5,14,0) : new Thickness(6,12,22,9);
        Get<Grid>("Editor").Height = shortPage || hasAnswer || !ConsumerMode ? 86 : 113;
        var spot = Get<Grid>("PulseSpot");
        bool minimalHeight = height < 588;
        bool expanded = Get<StackPanel>("Access").Visibility == Visibility.Visible;
        spot.Height = minimalHeight ? (voice != null || working ? 52 : 0) : shortPage || tight || expanded ? 76 : 114;
        T("Reason").Visibility = minimalHeight || expanded ? Visibility.Collapsed : Visibility.Visible;
        Get<Grid>("Editor").Height = minimalHeight ? 69 : shortPage || hasAnswer || !ConsumerMode || expanded ? 82 : 113;
        if (!ConsumerMode)
        {
            Visible("PracticeLine", !minimalHeight);
            Visible("Access", !minimalHeight);
            Visible("More", false);
        }
        Get<StackPanel>("Greeting").Margin = new Thickness(0,0,0,shortPage ? 18 : 28);
        T("Heading").FontSize = tight || shortPage ? 27 : 35;
        T("Reason").FontSize = tight ? 15 : 16;
        T("ModelLabel").MaxWidth = Math.Max(95, Math.Min(396, railWidth - (tight ? 262 : 337)));
        if (ConsumerMode)
        {
            B("Companion").Content = tight ? "F9" : "浮窗  F9";
            B("HandsFree").Padding = new Thickness(tight ? 6 : 12,6,tight ? 6 : 12,6);
        }
        T("Detail").MaxWidth = Math.Min(415, width * .43);
        Visible("Detail", !narrow && !show || working && !small);
        Visible("Read", !ConsumerMode || !minimal);
        B("Read").Content = tight ? "查看" : "查看窗口";
        B("Read").Padding = new Thickness(tight ? 6 : 12,6,tight ? 6 : 12,6);
        B("Run").MinWidth = tight ? 82 : 105;
        B("Run").Padding = new Thickness(tight ? 12 : 22,7,tight ? 12 : 22,7);
        B("InspectToggle").Content = detailsOpen ? "返回任务" : "查看记录";
        Visible("InspectToggle", detailsOpen || log.Text.Length > 0 || displayed != null);
        B("InspectToggle").IsEnabled = !working || width >= 844;
        Visible("Greeting", ConsumerMode && !hasAnswer);
        Visible("AnswerCard", ConsumerMode && hasAnswer);
        Visible("PracticeLine", !ConsumerMode ? !minimalHeight : !ModelReady && !working && !hasAnswer && !expanded);
        if (!ConsumerMode) Visible("Inspector", !compact && !narrow);
        else AdaptComposer(tight, minimalHeight, shortPage, railWidth);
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
        T("Mode").Text = enabled || desks.Count == 1 ? "" : "任务 " + deskId;
        B("Compact").ToolTip = enabled ? "展开工作区" : "紧凑模式";
        detailsOpen = !ConsumerMode && !enabled;
        Adapt();
        if (W.Left < area.Right && W.Left + W.Width > area.Right) W.Left = Math.Max(area.Left, area.Right - W.Width);
        if (W.Top < area.Bottom && W.Top + W.Height > area.Bottom) W.Top = Math.Max(area.Top, area.Bottom - W.Height);
    }
    void UpdateRoute()
    {
        T("RouteName").Text = (Guided ? "指引" : SelectedRoute == InputPolicy.Background ? "后台" :
            SelectedRoute == InputPolicy.Automatic ? "自动" : "前台") + (Is("Picture") ? " · 画面" : "");
        B("Route").Background = Is("Picture") || Get<StackPanel>("Access").Visibility == Visibility.Visible ? ColorOf("Tint") : Brushes.Transparent;
    }
    void UpdateModelFace()
    {
        if (!ConsumerMode || initializing) return;
        bool ready = ModelReady;
        var options = prefs.Options();
        string suffix = string.IsNullOrEmpty(options.Mode) ? "" : " · " + ModelCatalog.ModeName(options.Mode);
        T("ModelLabel").Text = ready ? ModelCatalog.ModelName(options.Model) + suffix : "连接模型";
        B("ModelChoice").ToolTip = ready ? options.Model + suffix + "   更换模型或速度" : "选择服务和模型";
        T("Placeholder").Text = "";
        B("Run").Content = !ready ? "连接模型" : Guided ? "指给我看" : "开始";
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
    void SetMoment(Pulse.Stage next, string hint = null)
    {
        if (!ConsumerMode || closingPanel) return;
        string title, copy;
        switch (next)
        {
            case Pulse.Stage.Listening: title = "我在听"; copy = heldKey == F8Key && string.IsNullOrWhiteSpace(input.Text) && picker.SelectedItem != null && ModelReady ? "松开 F8 开始，按 Esc 取消。" : "说完后可以修改文字。"; break;
            case Pulse.Stage.Composing: title = "正在转写"; copy = "正在本机把语音转成文字。"; break;
            case Pulse.Stage.Thinking: title = "正在理解你的要求"; copy = "正在等待模型回复。"; break;
            case Pulse.Stage.Waiting: title = "需要你确认"; copy = "先检查本次操作的范围。"; break;
            case Pulse.Stage.Reading: title = "正在查看窗口"; copy = "只读取你选择的窗口。"; break;
            case Pulse.Stage.Acting: title = Guided ? "正在找位置" : "正在操作"; copy = "连按两次 Esc 可以随时停止。"; break;
            case Pulse.Stage.Success: title = "已完成"; copy = "可以继续说，也可以开始新任务。"; break;
            case Pulse.Stage.Paused: title = "已暂停"; copy = "可以修改要求再继续。"; break;
            case Pulse.Stage.Fault: title = "需要你看一下"; copy = T("State").Text; break;
            default:
                title = followArmed ? "接下来呢？" : "想让我做什么？";
                copy = !string.IsNullOrWhiteSpace(input.Text) ? "按 Enter 开始，按住 F8 补充文字。" :
                    picker.SelectedItem == null ? "选一个窗口，按住 F8 说话，或直接打字。" :
                    Guided ? "只告诉你怎么做，操作由你完成。" : "按住 F8 说话，或输入要求后按 Enter。";
                break;
        }
        bool changed = moment != next;
        moment = next;
        pulse?.Set(next, !motion || W.WindowState == WindowState.Minimized || !W.IsVisible || InSheet);
        T("Heading").Text = title;
        T("Reason").Text = hint ?? copy;
        T("Reason").Visibility = next == Pulse.Stage.Fault && !string.IsNullOrWhiteSpace(T("Reason").Text)
            ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(T("Heading"), next == Pulse.Stage.Idle ? "" : hint ?? copy);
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
            SetMoment(Pulse.Stage.Thinking);
        else if (text.StartsWith("读取", StringComparison.Ordinal) || text.StartsWith("准备", StringComparison.Ordinal))
            SetMoment(Pulse.Stage.Reading);
        else if (text.StartsWith("等待操作", StringComparison.Ordinal) || text.StartsWith("正在操作", StringComparison.Ordinal))
            SetMoment(Pulse.Stage.Acting);
    }
    Button LinkRow(string label, string detail, Action action, string id)
    {
        var row = new Button
        {
            MinHeight = 46, Padding = new Thickness(15,5,14,5), Margin = new Thickness(0,2,0,2),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = ColorOf("Paper"),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        row.Style = (Style)W.FindResource("RowButton");
        var group = new DockPanel { LastChildFill = true };
        var arrow = new TextBlock { Text = "›", Foreground = ColorOf("Secondary"), FontSize = 22,
            Margin = new Thickness(12,0,0,0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(arrow, Dock.Right);
        group.Children.Add(arrow);
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(detail))
        {
            row.ToolTip = detail;
            AutomationProperties.SetHelpText(row, detail);
        }
        group.Children.Add(lines);
        row.Content = group;
        AutomationProperties.SetName(row, label);
        AutomationProperties.SetAutomationId(row, id);
        row.Click += (s, e) =>
        {
            if (recording != null && (id == "VoiceOptions" || id == "ControlOptions" || id == "OutputOptions" || id == "UpdateSettings"))
            {
                T("SheetTitle").Text = "正在收音，请先结束对话";
                return;
            }
            Dismiss();
            action();
        };
        Body.Children.Add(row);
        return row;
    }
    void OpenOptions()
    {
        BeginSheet("设置", "完成", Dismiss);
        Visible("Decline", false);
        LinkRow("模型与速度", ModelReady ? T("ModelLabel").Text : "选择服务，连接模型", OpenModelSetup, "Models");
        LinkRow("语音输入", "听写语言、语音包和全局听写", OpenVoiceChoices, "VoiceOptions");
        LinkRow("操作偏好", "快捷键、动作速度和模型偏好", OpenControlChoices, "ControlOptions");
        LinkRow("回复与显示", "弹窗、朗读、标注和减少动态效果", OpenOutputChoices, "OutputOptions");
        LinkRow("连接 Codex 与其他客户端", "通过 MCP 使用窗口工具", ConnectionPanel, "McpOptions");
        LinkRow("离线练习", "只操作随程序打开的练习窗口", () => _ = Local(false, true), "TryPractice");
        LinkRow("软件更新", UpdateLabel, OpenUpdates, "UpdateSettings");
    }
    void TaskOptions()
    {
        if (mcp || working || InSheet || voiceCancel != null || room != null) return;
        if (!ConsumerMode) { QuickFind(); return; }
        BeginSheet("更多操作", "完成", Dismiss);
        Visible("Decline", false);
        if (!Guided) LinkRow("指给我看", "让模型标出位置，由你操作", () => { R("Guide").IsChecked = true; input.Focus(); }, "GuideOnce");
        else LinkRow("帮我操作", "回到后台操作", () => { R("Silent").IsChecked = true; input.Focus(); }, "ReturnToWork");
        LinkRow("只看下一步", "会请求模型，不执行动作", () => _ = Local(false, false, previewOnly: true), "ShowPlan");
        LinkRow("保存任务", "Ctrl + S", SaveRecipe, "SaveText");
        LinkRow("查看窗口", "只在本机查看，Ctrl + R", () => _ = Local(true, false), "InspectHere");
        LinkRow("持续观察", "留在本机，随时停止", () => _ = Watch(), "Observe");
        LinkRow("桌面讲解", "选择一个窗口或显示器", OpenLesson, "PresentDesktop");
        LinkRow("离线练习", "只操作程序自带的练习窗口", () => _ = Local(false, true), "PracticeMore");
        LinkRow("查找功能", "Ctrl + K", () => QuickFind(), "FindMore");
        LinkRow("任务库", null, Library, "MyTasks");
        LinkRow("紧凑模式", null, () => SetCompact(!compact), "ToggleSize");
        LinkRow(W.Topmost ? "取消置顶" : "窗口置顶", null, () => ClickControl("Pin"), "AlwaysOnTop");
        LinkRow("查看耗时", null, Diagnostics, "ViewLatency");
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
