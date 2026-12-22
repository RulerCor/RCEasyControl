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
        T("PickerPrompt").Text = "跟随当前应用";
        T("Reason").SetResourceReference(TextBlock.ForegroundProperty, "Error");
        T("Reason").FontSize = 16;
        T("Reason").MaxHeight = 84;
        Get<Border>("Composer").Padding = new Thickness(13, 10, 13, 11);
        Get<Grid>("Editor").Margin = new Thickness(7,4,5,5);
        input.VerticalContentAlignment = VerticalAlignment.Top;
        input.MinHeight = 39;
        input.FontSize = 19;
        input.Padding = new Thickness(1,3,3,3);
        input.ToolTip = "输入任务，按 Enter 发送。按住 F8 说一句。";
        AutomationProperties.SetName(input, "输入任务");
        var spot = Get<Grid>("PulseSpot");
        spot.Cursor = Cursors.Hand;
        spot.ToolTip = "开始或结束持续对话";
        spot.MouseLeftButtonUp += (s,e) =>
        {
            if (B("HandsFree").IsEnabled && !InSheet && voiceCancel == null) OfferListening();
        };
        Click("VoicePrefs", () =>
        {
            if (recording != null) { Status("请先结束正在使用的语音。", true); return; }
            OpenVoiceChoices();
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
        Click("AllTools", TaskOptions);
        Click("UseCurrent", () =>
        {
            picker.SelectedItem = null;
            SetBar(false);
            input.Focus();
        });
        W.PreviewMouseDown += (s,e) =>
        {
            if (!barOpen || InSheet || picker.IsDropDownOpen) return;
            if (!Get<DockPanel>("Foot").IsMouseOver && !Get<Border>("Composer").IsMouseOver)
                SetBar(false);
        };
        input.GotKeyboardFocus += (s,e) => { if (barOpen && !InSheet) SetBar(false); };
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
        key.ToolTip = open ? "收起工具栏" : "展开工具栏";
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
    void SetSendFace()
    {
        if (!ConsumerMode) return;
        var send = B("Run");
        send.ContentTemplate = (DataTemplate)W.FindResource("SubmitMark");
        send.Width = send.MinWidth = 44;
        send.Padding = new Thickness(0);
        send.Height = 44;
        send.Margin = new Thickness(0);
        bool ready = ModelReady;
        string name = !ready ? "连接模型" : Guided ? "指给我看" : "发送";
        AutomationProperties.SetName(send, name);
        send.ToolTip = name + "   Enter";
        bool hasText = input.Text.Trim().Length > 0;
        send.SetResourceReference(Control.BackgroundProperty, hasText ? "Signal" : "Muted");
        send.SetResourceReference(Control.ForegroundProperty, hasText ? "OnSignal" : "Ink");
        var voiceButton = B("HandsFree");
        if (room == null)
        {
            voiceButton.SetResourceReference(Control.BackgroundProperty, hasText ? "Muted" : "Signal");
            voiceButton.SetResourceReference(Control.ForegroundProperty, hasText ? "Ink" : "OnSignal");
        }
    }
    void AdaptComposer(bool tight, bool minimal, bool shortPage, double width)
    {
        Visible("Tools", true);
        Visible("Parallel", false);
        Visible("Library", false);
        Visible("Quick", false);
        Visible("ToolRule", false);
        Visible("Compact", false);
        Visible("Pin", false);
        Visible("MiniQuick", false);
        Visible("Read", false);
        Visible("TargetRow", barOpen && showApplications);
        Visible("UseCurrent", true);
        Visible("Mic", voiceCancel != null);
        Visible("PracticeLine", false);
        Visible("ModelChoice", true);
        Visible("Foot", barOpen);
        Visible("Placeholder", false);
        Visible("Detail", false);
        Visible("Diagnostics", false);
        Visible("SignalLight", false);
        Visible("State", false);
        bool expanded = barOpen && showApplications;
        var heading = T("Heading");
        heading.FontSize = tight ? 27 : shortPage ? 32 : 35;
        Get<StackPanel>("Greeting").Margin = new Thickness(0,0,0,barOpen ? 18 : 29);
        Get<Grid>("PulseSpot").Height = expanded ? 0 : barOpen || tight ? 80 : shortPage ? 102 : 124;
        T("Reason").Visibility = moment == Pulse.Stage.Fault ? Visibility.Visible : Visibility.Collapsed;
        Get<Grid>("Editor").Height = voiceCancel != null ? 86 : (input.LineCount > 1 || input.Text.Contains("\n")) ? 84 : 46;
        B("Companion").Content = "浮窗";
        B("HandsFree").Padding = new Thickness(15,6,15,6);
        B("HandsFree").Margin = new Thickness(0,0,9,0);
        Visible("Route", false);
        Visible("Access", false);
        B("Mic").Visibility = !working && voiceCancel != null ? Visibility.Visible : Visibility.Collapsed;
        B("More").Visibility = voiceCancel != null || room != null ? Visibility.Collapsed : Visibility.Visible;
        B("TargetPrefs").SetResourceReference(Control.BackgroundProperty, showApplications ? "Tint" : "Surface");
        Get<Border>("Rail").MaxWidth = 692;
        SetSendFace();
    }
}
