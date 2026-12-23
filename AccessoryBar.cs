using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

sealed partial class PanelUI
{
    bool barOpen, showApplications;
    void ClickControl(string name)
    {
        var button = B(name);
        if (button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    void InstallAccessoryBar()
    {
        Visible("TargetRow", false);
        Visible("Route", false);
        // These are capabilities, scoped to a single authorized window. The user
        // doesn't have to predict whether an OCR or pixel step will be needed.
        C("Picture").IsChecked = C("Ocr").IsChecked = C("Points").IsChecked = true;
        Visible("Placeholder", false);
        Visible("Read", false);
        Visible("PracticeLine", false);
        Visible("Mic", false);
        Visible("Foot", false);
        B("UseCurrent").SetResourceReference(ContentControl.ContentProperty, "Ui.FollowCurrentApp");
        B("TargetDrag").SetResourceReference(FrameworkElement.ToolTipProperty, "Ui.PinWindowByDragging");
        Get<TextBlock>("TargetPickerHelp").Visibility = Visibility.Visible;
        T("Reason").SetResourceReference(TextBlock.ForegroundProperty, "Error");
        input.VerticalContentAlignment = VerticalAlignment.Center;
        input.Padding = new Thickness(4,7,3,7);
        input.SetResourceReference(FrameworkElement.ToolTipProperty, "Ui.EnterToSend");
        input.SetResourceReference(AutomationProperties.NameProperty, "Ui.EnterTask");
        Click("UnpinTarget", () =>
        {
            picker.SelectedItem = null;
            automaticTarget = null;
            SetBar(false);
            input.Focus();
        });
        Click("VoicePrefs", () =>
        {
            if (recording != null) { Status("请先结束正在使用的语音。", true); return; }
            OpenFromBar(OpenVoiceChoices, "VoicePrefs");
        });
        Click("DictateOnce", async () => { SetBar(false); await Dictate(); });
        Click("TargetPrefs", () =>
        {
            showApplications = !showApplications;
            Visible("Access", false);
            Adapt();
            if (showApplications)
            {
                _ = Refresh();
                Settle(Get<Grid>("TargetRow"), 4, 150);
                picker.Focus();
            }
        });
        Click("NewWorkspace", () => ClickControl("Parallel"));
        Click("AllTools", () => OpenFromBar(TaskOptions, "AllTools"));
        Click("UseCurrent", () => ClickControl("UnpinTarget"));
        W.PreviewMouseDown += (s,e) =>
        {
            if (InSheet || picker.IsDropDownOpen || Get<DockPanel>("Foot").IsMouseOver ||
                Get<Border>("Composer").IsMouseOver) return;
            CloseComposerTools();
        };
        input.GotKeyboardFocus += (s,e) => { if (!InSheet) CloseComposerTools(); };
    }

    void CloseComposerTools()
    {
        SetBar(false);
        if (!showApplications) return;
        showApplications = false;
        picker.IsDropDownOpen = false;
        Adapt();
    }

    void ToggleBar()
    {
        if (working || voiceCancel != null || room != null || InSheet) return;
        SetBar(!barOpen);
        if (!barOpen) input.Focus();
    }
    void SetBar(bool open)
    {
        if (!ConsumerMode || barOpen == open) return;
        barOpen = open;
        if (!open)
        {
            showApplications = false;
            Visible("Access", false);
            picker.IsDropDownOpen = false;
        }
        Visible("Foot", open);
        var key = B("More");
        key.ToolTip = UiText.Text(open ? "收起工具栏" : "展开工具栏");
        AutomationProperties.SetName(key, (string)key.ToolTip);
        key.SetResourceReference(Control.BackgroundProperty, open ? "Tint" : "Muted");
        var cross = Get<System.Windows.Shapes.Path>("Cross");
        var turn = new RotateTransform(open ? 45 : 0);
        cross.RenderTransform = turn;
        if (motion && key.IsVisible)
            turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(open ? 0 : 45, turn.Angle, TimeSpan.FromMilliseconds(185))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        UpdateRoute();
        Adapt();
        if (open) Settle(Get<DockPanel>("Foot"), -8, 180);
    }
    void ShowActivity()
    {
        if (!ConsumerMode || initializing || closingPanel) return;
        bool voiceShownByComposer = room != null && room.Progress != VoiceProgress.Idle && !InSheet;
        bool present = working && moment != Pulse.Stage.Idle && moment != Pulse.Stage.Success ||
            !hasAnswer && (voiceCancel != null || moment == Pulse.Stage.Fault || room != null && !working && !voiceShownByComposer);
        Visible("ActiveStrip", present || working);
        Visible("PulseSpot",present);
        Visible("Greeting", present);
        var reason = T("Reason");
        reason.Visibility = moment == Pulse.Stage.Fault && !string.IsNullOrEmpty(reason.Text)
            ? Visibility.Visible : Visibility.Collapsed;
        string words = room?.ActiveText ?? input.Text;
        bool showWords = working && !string.IsNullOrWhiteSpace(words) && !prefs.ContainsSavedKey(words);
        T("InFlight").Text = showWords ? words.Replace('\r',' ').Replace('\n',' ') : "";
        Visible("InFlight",showWords);
        string phase = T("ProgressLabel").Text;
        bool duplicate = phase == T("Heading").Text || moment is Pulse.Stage.Thinking or Pulse.Stage.Reading or Pulse.Stage.Queued;
        Visible("ProgressLabel",!present || !duplicate && !showWords);
    }
    void FitEditor()
    {
        if (!ConsumerMode || initializing) return;
        var editor = Get<Grid>("Editor");
        editor.MinHeight = voiceCancel == null ? (W.ActualHeight < 470 ? 52 : 72) : 90;
        editor.MaxHeight = voiceCancel != null ? 130 : W.ActualHeight < 530 || MoreWork ? 114 : 175;
        editor.Height = double.NaN;
        Visible("CommandPrompt", input.Text.Length == 0 && voiceCancel == null && !working && !isComposing);
    }
    void SetSendFace()
    {
        if (!ConsumerMode) return;
        var send = B("Run");
        send.ContentTemplate = (DataTemplate)W.FindResource("SubmitMark");
        send.Width = send.MinWidth = W.ActualWidth >= 550 ? 59 : 50;
        send.Padding = new Thickness(0);
        send.Height = 48;
        send.Margin = new Thickness(6,0,0,0);
        bool ready = ModelReady;
        string name = UiText.Text(!ready ? "连接模型" : Guided ? "指给我看" : "发送任务");
        AutomationProperties.SetName(send, name);
        send.ToolTip = name + "   Enter";
        bool hasText = !string.IsNullOrWhiteSpace(input.Text);
        Visible("Run", hasText && voiceCancel == null);
        send.SetResourceReference(Control.BackgroundProperty, "Signal");
        send.SetResourceReference(Control.ForegroundProperty, "OnSignal");
        var speak = B("HandsFree");
        if (room == null)
        {
            speak.SetResourceReference(Control.BackgroundProperty, hasText ? "Muted" : "Signal");
            speak.SetResourceReference(Control.ForegroundProperty, hasText ? "Ink" : "OnSignal");
        }
        bool pinned = !AutomaticContext && picker.SelectedItem is Target;
        Visible("UnpinTarget", pinned);
        Visible("UseCurrent", pinned);
        var target = pinned ? (Target)picker.SelectedItem : null;
        string label = target == null ? UiText.Text("跟随当前应用") :
            string.IsNullOrWhiteSpace(target.Title) ? target.Exe : target.Title;
        T("PinnedTarget").Text = label;
        string choose = UiText.Text("选择目标窗口");
        B("TargetPrefs").ToolTip = choose;
        AutomationProperties.SetName(B("TargetPrefs"), choose + " · " + label);
        string follow = UiText.Text("取消固定应用，自动跟随");
        B("UnpinTarget").ToolTip = follow;
        AutomationProperties.SetName(B("UnpinTarget"), follow);
        FitEditor();
    }
    void AdaptComposer(bool tight, bool minimal, bool shortPage, double width)
    {
        Visible("Tools", true);
        foreach (var name in new[]{"Parallel","Library","Quick","ToolRule","Compact","Pin","MiniQuick",
            "Read","PracticeLine","Placeholder","Detail","Diagnostics","SignalLight","State","Route","Access"})
            Visible(name,false);
        Visible("TargetRow", showApplications);
        Visible("ModelChoice",true);
        Visible("Foot",barOpen);
        int margin = tight ? 5 : 8;
        Get<Border>("Composer").Padding = new Thickness(margin,margin,margin,margin);
        Get<Grid>("Editor").Margin = new Thickness(tight ? 6 : 10,0,tight ? 6 : 10,4);
        Get<Grid>("TargetRow").Margin = new Thickness(0,0,0,8);
        T("ComposerTitle").FontSize = tight ? 26 : 32;
        T("Heading").FontSize = tight ? 18 : 21;
        T("CommandPrompt").FontSize = minimal ? 18 : 21;
        input.FontSize = tight ? 18 : 21;
        var tools = Get<WrapPanel>("AccessoryBar");
        tools.ItemWidth = width < 635 ? Math.Max(92,Math.Floor((width - (tight ? 55 : 85)) / 3)) : double.NaN;
        Get<ScrollViewer>("WorkScroll").MaxHeight = Math.Max(104,Math.Min(475,
            W.ActualHeight - (working ? 318 : 258) - (hasAnswer ? 140 : 0)));
        Get<TextBox>("AnswerText").MaxHeight = Math.Max(78,Math.Min(330,W.ActualHeight - (MoreWork ? 449 : 360)));
        Get<Border>("Rail").MaxWidth = 820;
        T("ModelLabel").MaxWidth = Math.Min(275, Math.Max(112, (width - 80) * .36));
        B("Companion").Content = UiText.Text("浮窗");
        B("HandsFree").Padding = new Thickness(minimal ? 8 : tight ? 12 : 21,1,minimal ? 8 : tight ? 12 : 21,1);
        B("HandsFree").Margin = new Thickness();
        B("HandsFree").MinWidth = 0;
        T("ConversationProgress").MaxWidth = minimal ? 92 : 148;
        Visible("HandsFree",voiceCancel == null);
        Visible("Mic",!working && voiceCancel != null);
        B("More").Width = minimal ? 40 : 53;
        B("More").Height = 48;
        SetSendFace();
        RefreshTaskArea();
    }
}
