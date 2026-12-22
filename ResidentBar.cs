using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

internal sealed class ResidentBar : IDisposable
{
    const uint ExcludeFromCapture = 0x11;
    const int ExtendedStyle = -20, NoActivate = 0x08000000, ToolWindow = 0x80, AppWindow = 0x40000;
    const uint MoveOnly = 0x0015; // SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSIZE
    const string NoTarget = "当前应用";
    enum Fold { Closed, Input, Detail }

    readonly Window owner, window;
    readonly bool taskOnly;
    readonly int slot;
    readonly Dispatcher dispatcher;
    readonly Action mute, stop, reveal, interrupt;
    readonly Func<string, bool> submit;
    readonly Border statusDot;
    readonly Border controlRail;
    readonly StackPanel expanded;
    readonly Grid inputField;
    readonly TextBlock inputHint;
    readonly ScaleTransform statusScale = new ScaleTransform(1, 1);
    readonly ResourceDictionary templates;
    readonly TextBlock statusText, scopeText, usageText, protectionNotice, previewText;
    readonly TextBox editor, detailText;
    readonly Button muteButton, inputButton, stopButton, endButton, panelButton, reviewButton, sendButton, detailsButton;
    readonly Border previewRow, detailSection;
    readonly Wave wave;
    HwndSource source;
    IntPtr foregroundBeforeEdit;
    DispatcherOperation pendingLayout;
    string target = "", usage = "";
    string state = "";
    bool protectedContent, muteState, working, awaitingReview, reduceMotion;
    bool disposed, programClose, positioned, moved, composing, focusTransition, canInterrupt;
    Fold fold;
    Point dragStart;
    PixelRect dragRect;
    long latestUpdate, appliedUpdate, appliedDetail;
    int targetVersion;
    static readonly bool CanExcludeCapture = SupportsCaptureExclusion();
    static readonly Geometry MicIcon = Icon("M9,10 V6 A3,3 0 0 1 15,6 V10 A3,3 0 0 1 9,10 Z M6.5,10 A5.5,5.5 0 0 0 17.5,10 M12,15.5 V20 M9,20 H15");
    static readonly Geometry MutedIcon = Icon("M9,7 V6 A3,3 0 0 1 15,6 V11 M6.5,10 A5.5,5.5 0 0 0 14,15.1 M17.5,10 Q17.5,11.5 16.9,12.5 M12,15.5 V20 M9,20 H15 M4,4 L20,20");
    static readonly Geometry TypeIcon = Icon("M6,6 H18 Q20,6 20,8 V16 Q20,18 18,18 H6 Q4,18 4,16 V8 Q4,6 6,6 Z M7.5,10 H8 M12,10 H12.5 M16,10 H16.5 M8.5,14 H15.5");
    static readonly Geometry HomeIcon = Icon("M3.5,11 L12,4 L20.5,11 M6,9 V19 H10 V14 H14 V19 H18 V9");
    static readonly Geometry EndIcon = Icon("M12,3.5 V11 M7.2,6.5 A7,7 0 1 0 16.8,6.5");
    static readonly Geometry StopIcon = Icon("M8,6 H16 Q18,6 18,8 V16 Q18,18 16,18 H8 Q6,18 6,16 V8 Q6,6 8,6 Z");
    static readonly Geometry DetailsIcon = Icon("M6,12 H6.15 M11.92,12 H12.08 M17.85,12 H18");
    static readonly Geometry FoldIcon = Icon("M6.5,14 L12,8.5 L17.5,14");
    int pendingLevel, levelPosted;
    bool MayAnimate => window.IsVisible && !reduceMotion && !SystemParameters.HighContrast && SystemParameters.ClientAreaAnimation;

    internal ResidentBar(Window owner, Action mute, Action stop, Action reveal, Func<string, bool> submit, bool taskOnly = false, int slot = 0, Action interrupt = null)
    {
        this.taskOnly = taskOnly;
        this.interrupt = interrupt;
        this.slot = Math.Max(0, Math.Min(slot, 5));
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.mute = mute ?? throw new ArgumentNullException(nameof(mute));
        this.stop = stop ?? throw new ArgumentNullException(nameof(stop));
        this.reveal = reveal ?? throw new ArgumentNullException(nameof(reveal));
        this.submit = submit ?? throw new ArgumentNullException(nameof(submit));
        dispatcher = owner.Dispatcher;
        dispatcher.VerifyAccess();
        templates = CreateTemplates();

        window = new Window
        {
            Title = "RCEasyControl 常驻协作", Style = null,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Topmost = true, ShowActivated = false, ShowInTaskbar = false,
            AllowsTransparency = true, Background = Brushes.Transparent,
            WindowStartupLocation = WindowStartupLocation.Manual, SizeToContent = SizeToContent.Height,
            Width = 328, UseLayoutRounding = true,
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            FontSize = 15, Language = XmlLanguage.GetLanguage("zh-CN")
        };
        AutomationProperties.SetAutomationId(window, "ResidentBar");

        var contents = new StackPanel();
        var shell = new Border { Child = contents, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(24) };
        Use(shell, Border.BackgroundProperty, "ResidentPlate");
        Use(shell, Border.BorderBrushProperty, "ResidentLine");
        window.Content = shell;
        KeyboardNavigation.SetTabNavigation(shell, KeyboardNavigationMode.Cycle);

        var overview = new Grid { Margin = new Thickness(7, 4, 7, 4) };
        overview.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        overview.ColumnDefinitions.Add(new ColumnDefinition());
        overview.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contents.Children.Add(overview);

        wave = new Wave { Width = 34, Height = 30, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        Use(wave, Wave.StrokeProperty, "ResidentWave");
        Use(wave, Wave.GlowProperty, "ResidentGlow");
        var gripWave = new Border
        {
            Width = 36, MinHeight = 36, Margin = new Thickness(0, 0, 6, 0), CornerRadius = new CornerRadius(18),
            Child = taskOnly ? ActionGlyph() : wave, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center
        };
        InstallDrag(gripWave);
        overview.Children.Add(gripWave);

        var identity = new StackPanel
        {
            Margin = new Thickness(0, 0, 6, 0), Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(identity, 1);
        InstallDrag(identity);
        overview.Children.Add(identity);
        var stateLine = new Grid();
        stateLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stateLine.ColumnDefinitions.Add(new ColumnDefinition());
        identity.Children.Add(stateLine);
        statusDot = new Border
        {
            Width = 5, Height = 5, CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = statusScale, RenderTransformOrigin = new Point(.5, .5)
        };
        stateLine.Children.Add(statusDot);
        statusText = Text(15, true);
        statusText.TextWrapping = TextWrapping.NoWrap;
        statusText.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(statusText, 1);
        AutomationProperties.SetAutomationId(statusText, "ResidentStatus");
        AutomationProperties.SetLiveSetting(statusText, AutomationLiveSetting.Polite);
        stateLine.Children.Add(statusText);
        protectionNotice = Text(14);
        protectionNotice.Text = "仅显示基本状态";
        identity.Children.Add(protectionNotice);

        var headerControls = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        controlRail = new Border { Child = headerControls, CornerRadius = new CornerRadius(20), VerticalAlignment = VerticalAlignment.Center };
        Use(controlRail, Border.BackgroundProperty, "ResidentControl");
        Grid.SetColumn(controlRail, 2);
        overview.Children.Add(controlRail);
        muteButton = Button("ResidentMute", "静音", () => mute(), icon: MicIcon, inRail: true);
        inputButton = Button("ResidentInput", "打字", ToggleInput, icon: TypeIcon, inRail: true);
        reviewButton = Button("ResidentReview", "去确认", RevealOwner, primary: true);
        panelButton = Button("ResidentPanel", "回到主面板", RevealOwner, icon: HomeIcon);
        stopButton = Button("ResidentStop", "停止", () =>
        {
            if (taskOnly) window.Close();
            else interrupt?.Invoke();
        }, icon: StopIcon, inRail: true);
        DescribeButton(stopButton, taskOnly ? "停止本次任务" : "停止当前操作，保留对话");
        endButton = Button("ResidentEnd", "结束对话", () => window.Close(), icon: EndIcon, inRail: true);
        DescribeButton(endButton, "结束对话并关闭麦克风");
        detailsButton = Button("ResidentDetails", "查看详情", ToggleDetails, icon: DetailsIcon, inRail: true);
        AutomationProperties.SetAcceleratorKey(muteButton, "Ctrl+D");
        if (!taskOnly) AutomationProperties.SetAcceleratorKey(inputButton, "F9");
        foreach (var button in new[] { muteButton, inputButton, reviewButton, detailsButton, stopButton, endButton })
            headerControls.Children.Add(button);

        previewText = Text(15);
        previewText.Margin = new Thickness(4, 8, 4, 0);
        previewText.TextWrapping = TextWrapping.NoWrap;
        previewText.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetAutomationId(previewText, "ResidentPreview");
        previewRow = new Border
        {
            Child = previewText, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(12, 0, 12, 11)
        };
        Use(previewRow, Border.BorderBrushProperty, "ResidentLine");
        contents.Children.Add(previewRow);

        expanded = new StackPanel { Margin = new Thickness(12, 2, 12, 11) };
        contents.Children.Add(expanded);
        var details = new StackPanel { Margin = new Thickness(4, 9, 4, 0) };
        scopeText = Text(16, true);
        AutomationProperties.SetAutomationId(scopeText, "ResidentTarget");
        details.Children.Add(scopeText);
        usageText = Text(15);
        usageText.Margin = new Thickness(0, 3, 0, 0);
        details.Children.Add(usageText);
        detailText = Field("ResidentDetailBody", "最近一条回复或草稿", true);
        detailText.Margin = new Thickness(0, 9, 0, 0);
        details.Children.Add(detailText);
        detailSection = new Border { Child = details, BorderThickness = new Thickness(0, 1, 0, 0) };
        Use(detailSection, Border.BorderBrushProperty, "ResidentLine");
        expanded.Children.Add(detailSection);

        editor = Field("ResidentEditor", "输入要求", false);
        AutomationProperties.SetHelpText(editor, "Enter 提交，Shift + Enter 换行，Esc 收起。");
        TextCompositionManager.AddPreviewTextInputStartHandler(editor, OnComposition);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(editor, OnComposition);
        editor.PreviewTextInput += (s, e) => composing = false;
        editor.LostKeyboardFocus += (s, e) => composing = false;
        inputField = new Grid();
        inputField.Children.Add(editor);
        inputHint = Text(15);
        inputHint.Text = "写下你想做的事";
        inputHint.Margin = new Thickness(13, 10, 13, 8);
        inputHint.VerticalAlignment = VerticalAlignment.Top;
        inputHint.IsHitTestVisible = false;
        inputField.Children.Add(inputHint);
        expanded.Children.Add(inputField);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 7, 0, 0) };
        sendButton = Button("ResidentSubmit", "发送", Send, primary: true);
        actions.Children.Add(panelButton);
        actions.Children.Add(Button("ResidentFold", "收起", () => SetFold(Fold.Closed)));
        actions.Children.Add(sendButton);
        expanded.Children.Add(actions);
        editor.TextChanged += (s, e) => PresentEditor();

        ApplyPalette(SystemParameters.HighContrast);
        Present();
        window.Activated += OnActivated;
        window.Deactivated += OnDeactivated;
        window.PreviewKeyDown += OnKey;
        window.SizeChanged += OnSizeChanged;
        window.Closed += OnClosed;
        owner.Closed += OnOwnerClosed;
        SystemParameters.StaticPropertyChanged += OnSystemAppearanceChanged;
    }

    static void Use(FrameworkElement element, DependencyProperty property, string key) =>
        element.SetResourceReference(property, key);

    static TextBlock Text(double size, bool bold = false)
    {
        var block = new TextBlock
        {
            FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap, LineHeight = Math.Ceiling(size * 1.36)
        };
        Use(block, TextBlock.ForegroundProperty, "ResidentInk");
        return block;
    }

    static Geometry Icon(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    Button Button(string id, string label, Action invoke, bool primary = false, Geometry icon = null, bool inRail = false)
    {
        var button = new Button
        {
            Name = id, Content = label, MinHeight = 40, MinWidth = 40, Cursor = Cursors.Hand,
            Padding = icon == null ? new Thickness(11, 0, 11, 0) : new Thickness(8, 0, 8, 0),
            Margin = new Thickness(1, 0, 1, 0), FontSize = 15, FontWeight = FontWeights.SemiBold,
            FocusVisualStyle = null,
            Template = (ControlTemplate)templates["Button"]
        };
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, label);
        DescribeButton(button, label);
        ColorButton(button, primary, inRail);
        if (icon != null)
        {
            button.Tag = icon;
            button.ContentTemplate = (DataTemplate)templates["Icon"];
        }
        button.Click += (s, e) => { if (!disposed) invoke(); };
        return button;
    }

    static void ColorButton(Button button, bool primary, bool inRail)
    {
        Use(button, Control.ForegroundProperty, primary ? "ResidentOnSignal" : "ResidentInk");
        if (inRail && !primary) button.Background = Brushes.Transparent;
        else Use(button, Control.BackgroundProperty, primary ? "ResidentSignal" : "ResidentControl");
    }

    static void DescribeButton(Button button, string hint)
    {
        button.ToolTip = hint;
        AutomationProperties.SetHelpText(button, hint);
    }

    static void ShowAction(Button button, string label, Geometry icon, string hint, bool primary)
    {
        if (ReferenceEquals(button.Tag, icon) && Equals(button.ToolTip, hint)) return;
        button.Content = label;
        button.Tag = icon;
        AutomationProperties.SetName(button, label);
        DescribeButton(button, hint);
        ColorButton(button, primary, inRail: true);
    }

    TextBox Field(string id, string label, bool readOnly)
    {
        var box = new TextBox
        {
            Name = id, FontSize = 16, IsReadOnly = readOnly, IsUndoEnabled = false, AllowDrop = false,
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = !readOnly, MaxLength = 8000,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(12, 9, 12, 9), MinHeight = readOnly ? 42 : 58, MaxHeight = readOnly ? 220 : 124,
            Template = (ControlTemplate)templates["Text"]
        };
        Use(box, Control.BackgroundProperty, "ResidentField");
        Use(box, Control.ForegroundProperty, "ResidentInk");
        Use(box, TextBox.CaretBrushProperty, "ResidentInk");
        Use(box, TextBox.SelectionBrushProperty, "ResidentSignal");
        ContextMenuService.SetIsEnabled(box, false);
        CommandManager.AddPreviewCanExecuteHandler(box, (s, e) =>
        {
            if (ClipboardCommand(e.Command)) { e.CanExecute = false; e.Handled = true; }
        });
        CommandManager.AddPreviewExecutedHandler(box, (s, e) =>
        {
            if (ClipboardCommand(e.Command)) e.Handled = true;
        });
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetAutomationId(box, id);
        return box;
    }

    static bool ClipboardCommand(ICommand command) =>
        command == ApplicationCommands.Paste || command == ApplicationCommands.Copy || command == ApplicationCommands.Cut;

    static ResourceDictionary CreateTemplates() => (ResourceDictionary)XamlReader.Parse(@"
<ResourceDictionary xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"">
    <DataTemplate x:Key=""Icon"">
        <Path Width=""24"" Height=""24"" Stretch=""None"" IsHitTestVisible=""False""
              Data=""{Binding Tag, RelativeSource={RelativeSource AncestorType=Button}}""
              Stroke=""{Binding Foreground, RelativeSource={RelativeSource AncestorType=Button}}""
              StrokeThickness=""1.7"" StrokeStartLineCap=""Round"" StrokeEndLineCap=""Round"" StrokeLineJoin=""Round""/>
    </DataTemplate>
    <ControlTemplate x:Key=""Button"" TargetType=""Button"">
        <Grid Background=""Transparent"">
            <Border Background=""{TemplateBinding Background}"" CornerRadius=""20""/>
            <Border x:Name=""Feedback"" Background=""{TemplateBinding Foreground}"" CornerRadius=""20"" Opacity=""0"" IsHitTestVisible=""False""/>
            <ContentPresenter x:Name=""Face"" Margin=""{TemplateBinding Padding}"" VerticalAlignment=""Center"" HorizontalAlignment=""Center"" RenderTransformOrigin="".5,.5""/>
            <Border x:Name=""Focus"" BorderBrush=""{DynamicResource ResidentFocus}"" BorderThickness=""2"" CornerRadius=""20"" Visibility=""Collapsed"" IsHitTestVisible=""False""/>
        </Grid>
        <ControlTemplate.Triggers>
            <Trigger Property=""IsMouseOver"" Value=""True""><Setter TargetName=""Feedback"" Property=""Opacity"" Value="".10""/></Trigger>
            <Trigger Property=""IsPressed"" Value=""True"">
                <Setter TargetName=""Feedback"" Property=""Opacity"" Value="".20""/>
                <Setter TargetName=""Face"" Property=""RenderTransform""><Setter.Value><ScaleTransform ScaleX="".93"" ScaleY="".93""/></Setter.Value></Setter>
            </Trigger>
            <Trigger Property=""IsKeyboardFocused"" Value=""True""><Setter TargetName=""Focus"" Property=""Visibility"" Value=""Visible""/></Trigger>
            <Trigger Property=""IsEnabled"" Value=""False""><Setter Property=""Opacity"" Value="".52""/></Trigger>
        </ControlTemplate.Triggers>
    </ControlTemplate>
    <ControlTemplate x:Key=""Text"" TargetType=""TextBox"">
        <Border x:Name=""Edge"" Background=""{TemplateBinding Background}"" CornerRadius=""13"" BorderThickness=""1"" BorderBrush=""{DynamicResource ResidentLine}"">
            <ScrollViewer x:Name=""PART_ContentHost"" Focusable=""False"" Margin=""{TemplateBinding Padding}""/>
        </Border>
        <ControlTemplate.Triggers>
            <Trigger Property=""IsKeyboardFocusWithin"" Value=""True""><Setter TargetName=""Edge"" Property=""BorderBrush"" Value=""{DynamicResource ResidentFocus}""/></Trigger>
        </ControlTemplate.Triggers>
    </ControlTemplate>
</ResourceDictionary>");

    internal void Show(string targetName, bool reduceMotion)
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => Show(targetName, reduceMotion));
            return;
        }
        if (disposed) throw new ObjectDisposedException(nameof(ResidentBar));
        try
        {
            this.reduceMotion = reduceMotion;
            if (source == null)
            {
                var handle = new WindowInteropHelper(window).EnsureHandle();
                if (handle == IntPtr.Zero) throw new InvalidOperationException("无法创建常驻协作窗口。");
                source = HwndSource.FromHwnd(handle);
                if (source == null) throw new InvalidOperationException("无法取得常驻协作窗口句柄。");
                source.AddHook(WindowMessage);
                SetPassive(true);
            }

            RefreshProtection(true);
            ApplyTarget(targetName);
            Place();
            window.Show();
            RefreshProtection(false);
            if (!window.IsVisible || !IsWindowVisible(source.Handle))
                throw new InvalidOperationException("无法显示常驻协作窗口。");
            if (!MayAnimate) FinishMotion();
            Place();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Retarget(string targetName)
    {
        dispatcher.VerifyAccess();
        if (disposed) return;
        RefreshProtection(false);
        ApplyTarget(targetName);
    }

    void ApplyTarget(string targetName)
    {
        var nextTarget = protectedContent ? (targetName ?? "").Trim() : "";
        if (!string.Equals(target, nextTarget, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref targetVersion);
            target = nextTarget;
            state = "";
            detailText.Clear();
            editor.Clear();
            SetFold(Fold.Closed);
        }
        Present();
    }

    internal void Update(string state, string detail, bool muted, bool working, bool awaitingReview, bool interruptible = false)
    {
        var scope = Volatile.Read(ref targetVersion);
        var version = Interlocked.Increment(ref latestUpdate);
        OnUi(() =>
        {
            if (disposed || scope != Volatile.Read(ref targetVersion)) return;
            RefreshProtection(false);
            bool detailChanged = protectedContent && detail != null && version > appliedDetail;
            if (detailChanged)
            {
                appliedDetail = version;
                if (!string.Equals(detailText.Text, detail, StringComparison.Ordinal)) detailText.Text = detail;
            }
            if (version < appliedUpdate)
            {
                if (detailChanged) Present();
                return;
            }
            appliedUpdate = version;

            var oldTitle = statusText.Text;
            bool reviewStarted = !this.awaitingReview && awaitingReview;
            bool workStarted = !this.working && working;
            bool micChanged = muteState != muted;
            muteState = muted;
            this.working = working;
            canInterrupt = interruptible;
            this.awaitingReview = awaitingReview;
            this.state = protectedContent ? (state ?? "").Trim() : "";
            if (awaitingReview && fold == Fold.Input) SetFold(Fold.Closed);
            if (muted || !protectedContent) wave.SetLevel(0, MayAnimate && protectedContent);
            Present();

            if (reviewStarted || workStarted || micChanged || oldTitle != statusText.Text)
                AnimateStatus(reviewStarted, workStarted);
            if (oldTitle != statusText.Text && UIElementAutomationPeer.FromElement(statusText) is AutomationPeer peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        });
    }

    internal void Usage(long seconds, int requests, int limit)
    {
        if (disposed || taskOnly) return;
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        string next = ((int)time.TotalMinutes).ToString("00") + ":" + time.Seconds.ToString("00") + "  ·  " +
            requests + (limit > 0 ? "/" + limit : "") + " 次请求";
        if (next == usage) return;
        usage = next;
        RefreshScope();
    }
    void RefreshScope()
    {
        scopeText.Text = !protectedContent ? "仅显示基本状态" : target.Length == 0 ? NoTarget : target;
        usageText.Text = protectedContent ? usage : "";
        usageText.Visibility = usageText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Level(int percentage)
    {
        Interlocked.Exchange(ref pendingLevel, Math.Max(0, Math.Min(100, percentage)));
        if (Interlocked.Exchange(ref levelPosted, 1) == 0)
            OnUi(() =>
            {
                Interlocked.Exchange(ref levelPosted, 0);
                if (!disposed && protectedContent && !muteState)
                    wave.SetLevel(Volatile.Read(ref pendingLevel) / 100.0, MayAnimate);
            });
    }

    void OnUi(Action action)
    {
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }

    static FrameworkElement ActionGlyph()
    {
        var glyph = new Path
        {
            Data = Icon("M5,4 L19,11 12.5,13.5 10,20 Z"),
            Width = 17, Height = 17, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        Use(glyph, Shape.FillProperty, "ResidentWave");
        return glyph;
    }

    void Present()
    {
        statusText.Text = awaitingReview ? "需要确认" : state.Length > 0 ? state :
            taskOnly ? "正在处理" : muteState ? "已静音" : working ? "正在处理" : "正在听";
        Use(statusDot, Border.BackgroundProperty, awaitingReview ? "ResidentReviewDot" :
            muteState ? "ResidentInk" : working ? "ResidentWorkDot" : "ResidentListenDot");
        protectionNotice.Visibility = source != null && !protectedContent ? Visibility.Visible : Visibility.Collapsed;
        RefreshScope();
        var detail = protectedContent ? detailText.Text : "";
        previewText.Text = detail.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\n', ' ');
        bool hasDetail = !string.IsNullOrWhiteSpace(detail);
        // Keep the redundant idle prompts in details so speech and reply previews stay prominent.
        bool idleHint = (statusText.Text == "正在听" && detail == "直接说就好，无需按住按键。") ||
            (statusText.Text == "已静音" && (detail == "可以继续打字。点「恢复收音」继续说。" ||
                detail == "点击浮窗上的「恢复收音」。"));
        previewRow.Visibility = hasDetail && !idleHint && fold != Fold.Detail ? Visibility.Visible : Visibility.Collapsed;
        if (muteState) ShowAction(muteButton, "恢复收音", MutedIcon, "恢复收音  ·  Ctrl+D", primary: true);
        else ShowAction(muteButton, "静音", MicIcon, "静音  ·  Ctrl+D", primary: false);
        muteButton.Visibility = taskOnly ? Visibility.Collapsed : Visibility.Visible;
        if (taskOnly || !protectedContent)
            ShowAction(inputButton, "主面板", HomeIcon, taskOnly ? "回到主面板" : "回到主面板  ·  F9", primary: false);
        else if (fold == Fold.Input) ShowAction(inputButton, "收起输入", FoldIcon, "收起输入  ·  F9", primary: true);
        else ShowAction(inputButton, "打字", TypeIcon, "打字  ·  F9", primary: false);
        if (fold == Fold.Detail) ShowAction(detailsButton, "收起详情", FoldIcon, "收起详情", primary: true);
        else ShowAction(detailsButton, "查看详情", DetailsIcon,
            taskOnly ? "查看当前应用与任务详情" : "查看当前应用、用量与回复", primary: false);
        inputButton.Visibility = awaitingReview ? Visibility.Collapsed : Visibility.Visible;
        reviewButton.Visibility = awaitingReview ? Visibility.Visible : Visibility.Collapsed;
        detailsButton.Visibility = protectedContent ? Visibility.Visible : Visibility.Collapsed;
        panelButton.Visibility = fold == Fold.Detail && !taskOnly && !awaitingReview ? Visibility.Visible : Visibility.Collapsed;
        stopButton.Visibility = taskOnly || canInterrupt || working || awaitingReview ? Visibility.Visible : Visibility.Collapsed;
        endButton.Visibility = taskOnly ? Visibility.Collapsed : Visibility.Visible;
        expanded.Visibility = fold == Fold.Closed ? Visibility.Collapsed : Visibility.Visible;
        inputField.Visibility = fold == Fold.Input ? Visibility.Visible : Visibility.Collapsed;
        sendButton.Visibility = inputField.Visibility;
        detailSection.Visibility = fold == Fold.Detail ? Visibility.Visible : Visibility.Collapsed;
        detailText.Visibility = hasDetail && fold == Fold.Detail ? Visibility.Visible : Visibility.Collapsed;
        PresentEditor();
        if (window.IsVisible) QueuePlacement();
    }

    void PresentEditor()
    {
        inputHint.Visibility = editor.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        sendButton.IsEnabled = !awaitingReview && !string.IsNullOrWhiteSpace(editor.Text);
    }

    void RefreshProtection(bool request)
    {
        if (source == null) return;
        var handle = source.Handle;
        var wasProtected = protectedContent;
        if (request && CanExcludeCapture) SetWindowDisplayAffinity(handle, ExcludeFromCapture);
        protectedContent = CanExcludeCapture && GetWindowDisplayAffinity(handle, out uint current) && current == ExcludeFromCapture;
        if (protectedContent || !wasProtected) return;

        Interlocked.Increment(ref targetVersion);
        target = state = "";
        detailText.Clear();
        previewText.Text = "";
        editor.Clear();
        wave.SetLevel(0, false);
        SetFold(Fold.Closed);
        Present();
    }

    internal void ToggleInput()
    {
        if (disposed) return;
        if (awaitingReview) { RevealOwner(); return; }
        RefreshProtection(false);
        if (taskOnly || !protectedContent) { RevealOwner(); return; }
        SetFold(fold == Fold.Input ? Fold.Closed : Fold.Input);
    }

    void ToggleDetails()
    {
        RefreshProtection(false);
        if (protectedContent) SetFold(fold == Fold.Detail ? Fold.Closed : Fold.Detail);
    }

    void RevealOwner()
    {
        SetFold(Fold.Closed, restoreFocus: false);
        reveal();
    }

    void Send()
    {
        RefreshProtection(false);
        if (!protectedContent || fold != Fold.Input || awaitingReview || composing) return;
        var message = editor.Text.Trim();
        if (message.Length == 0) return;
        if (!submit(message) || disposed) return;
        editor.Clear();
        SetFold(Fold.Closed);
    }

    void SetFold(Fold next, bool restoreFocus = true)
    {
        if (disposed || fold == next || (next != Fold.Closed && !protectedContent)) return;
        var previous = fold;
        var handle = source?.Handle ?? IntPtr.Zero;
        var wasForeground = handle != IntPtr.Zero && GetForegroundWindow() == handle;
        fold = next;
        composing = false;
        // Keep an unfinished draft on blur. Sending, Escape, a scope change or losing protection clears it.
        Present();
        expanded.BeginAnimation(UIElement.OpacityProperty, null);
        if (fold == Fold.Closed)
        {
            SetPassive(true);
            if (Keyboard.FocusedElement is DependencyObject focused && Window.GetWindow(focused) == window)
                Keyboard.ClearFocus();
            if (restoreFocus && wasForeground && IsOnCurrentDesktop(foregroundBeforeEdit))
                SetForegroundWindow(foregroundBeforeEdit);
            foregroundBeforeEdit = IntPtr.Zero;
            return;
        }

        if (previous == Fold.Closed)
        {
            var current = GetForegroundWindow();
            foregroundBeforeEdit = current == handle ? IntPtr.Zero : current;
        }
        focusTransition = true;
        try
        {
            SetPassive(false);
            if (MayAnimate) expanded.BeginAnimation(UIElement.OpacityProperty, Ease(.52, 1, 150));
            window.Activate();
            FocusFold();
        }
        finally { focusTransition = false; }
    }

    void FocusFold()
    {
        if (fold == Fold.Input) editor.Focus();
        if (fold == Fold.Detail)
        {
            if (detailText.Visibility == Visibility.Visible) detailText.Focus();
            else detailsButton.Focus();
        }
    }

    void OnActivated(object sender, EventArgs e) => FocusFold();
    void OnDeactivated(object sender, EventArgs e)
    {
        if (!focusTransition) SetFold(Fold.Closed, restoreFocus: false);
    }

    void OnComposition(object sender, TextCompositionEventArgs e) => composing = true;

    void OnKey(object sender, KeyEventArgs e)
    {
        if (!composing && !taskOnly && (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control ||
            e.Key == Key.F9 && Keyboard.Modifiers == ModifierKeys.None))
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            if (e.Key == Key.D) mute(); else ToggleInput();
            return;
        }
        if (e.Key == Key.Escape && fold != Fold.Closed && !composing)
        {
            e.Handled = true;
            if (fold == Fold.Input) editor.Clear();
            SetFold(Fold.Closed);
        }
        else if (e.Key == Key.Enter && fold == Fold.Input && editor.IsKeyboardFocusWithin &&
            Keyboard.Modifiers == ModifierKeys.None && !composing)
        {
            e.Handled = true;
            if (!e.IsRepeat) Send();
        }
    }

    IntPtr WindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int MouseActivate = 0x21, DisplayChange = 0x7E, CompositionChange = 0x031E, DpiChanged = 0x02E0;
        if (message == MouseActivate && fold == Fold.Closed)
        {
            handled = true;
            return new IntPtr(3); // MA_NOACTIVATE
        }
        if (message == DisplayChange || message == CompositionChange || message == DpiChanged)
        {
            RefreshProtection(false);
            QueuePlacement();
        }
        return IntPtr.Zero;
    }

    void SetPassive(bool passive)
    {
        if (source == null) return;
        var handle = source.Handle;
        var styles = (GetWindowLong(handle, ExtendedStyle) | ToolWindow) & ~AppWindow;
        SetWindowLong(handle, ExtendedStyle, passive ? styles | NoActivate : styles & ~NoActivate);
    }

    void InstallDrag(UIElement grip)
    {
        grip.MouseLeftButtonDown += (s, e) =>
        {
            if (source == null || !GetWindowRect(source.Handle, out dragRect)) return;
            dragStart = grip.PointToScreen(e.GetPosition(grip));
            grip.CaptureMouse();
            e.Handled = true;
        };
        grip.MouseMove += (s, e) =>
        {
            if (source == null || !grip.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
            var current = grip.PointToScreen(e.GetPosition(grip));
            var offset = current - dragStart;
            if (Math.Abs(offset.X) < 3 && Math.Abs(offset.Y) < 3 && !moved) return;
            moved = true;
            Move(dragRect.Left + (int)offset.X, dragRect.Top + (int)offset.Y);
        };
        grip.MouseLeftButtonUp += (s, e) =>
        {
            if (grip.IsMouseCaptured) grip.ReleaseMouseCapture();
            QueuePlacement();
            e.Handled = true;
        };
    }

    void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) ArrangeHeader(e.NewSize.Width);
        QueuePlacement();
    }

    void ArrangeHeader(double width)
    {
        double minimum = taskOnly ? 214 : 302 + (stopButton.Visibility == Visibility.Visible ? 42 : 0);
        if (awaitingReview) minimum += 12;
        bool shortRow = width < minimum;
        Grid.SetRow(controlRail, shortRow ? 1 : 0);
        Grid.SetColumn(controlRail, shortRow ? 0 : 2);
        Grid.SetColumnSpan(controlRail, shortRow ? 3 : 1);
        controlRail.HorizontalAlignment = shortRow ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        controlRail.Margin = shortRow ? new Thickness(0, 4, 0, 0) : new Thickness(0);
    }

    double PreferredWidth()
    {
        if (fold != Fold.Closed || previewRow.Visibility == Visibility.Visible) return 400;
        double width = taskOnly ? 264 : (protectedContent ? 328 : 316) + (stopButton.Visibility == Visibility.Visible ? 42 : 0);
        return awaitingReview ? width + 12 : width;
    }

    void QueuePlacement()
    {
        if (disposed || pendingLayout != null) return;
        pendingLayout = dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            pendingLayout = null;
            if (!disposed && Mouse.Captured == null) Place();
        }));
    }

    void Place()
    {
        if (source == null || !GetWindowRect(source.Handle, out PixelRect rectangle)) return;
        var anchor = moved ? source.Handle : new WindowInteropHelper(owner).Handle;
        var monitor = MonitorFromWindow(anchor, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return;
        var dpi = source.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        double available = Math.Max(1, (info.Work.Right - info.Work.Left) / dpi.M11 - 24);
        var width = Math.Min(PreferredWidth(), available);
        if (Math.Abs(window.Width - width) >= 1) window.Width = width;
        ArrangeHeader(width);
        var widthPx = Math.Max(1, (int)Math.Round(width * dpi.M11));
        var heightPx = Math.Max(1, rectangle.Bottom - rectangle.Top);
        int x = !moved || !positioned ? info.Work.Left + (info.Work.Right - info.Work.Left - widthPx) / 2 : rectangle.Left;
        int y = !moved || !positioned ? info.Work.Top + (int)((18 + 125 * slot) * dpi.M22) : rectangle.Top;
        if (moved && y <= info.Work.Top + 36 * dpi.M22)
        {
            y = info.Work.Top + (int)(12 * dpi.M22);
            var left = info.Work.Left + (int)(12 * dpi.M11);
            var right = info.Work.Right - widthPx - (int)(12 * dpi.M11);
            var center = (left + right) / 2;
            var near = 40 * dpi.M11;
            if (x < left + near) x = left;
            else if (x > right - near) x = right;
            else if (Math.Abs(x - center) < near) x = center;
        }
        x = Math.Max(info.Work.Left, Math.Min(x, info.Work.Right - widthPx));
        y = Math.Max(info.Work.Top, Math.Min(y, info.Work.Bottom - heightPx));
        Move(x, y);
        positioned = true;
    }

    void Move(int x, int y) => SetWindowPos(source.Handle, IntPtr.Zero, x, y, 0, 0, MoveOnly);

    static DoubleAnimation Ease(double from, double to, int milliseconds) =>
        new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

    void AnimateStatus(bool reviewStarted, bool workStarted)
    {
        if (!MayAnimate) return;
        statusDot.BeginAnimation(UIElement.OpacityProperty, Ease(workStarted ? .36 : .58, 1, workStarted ? 185 : 130));
        double size = reviewStarted ? 1.48 : workStarted ? 1.22 : 1;
        statusScale.BeginAnimation(ScaleTransform.ScaleXProperty, Ease(size, 1, 165));
        statusScale.BeginAnimation(ScaleTransform.ScaleYProperty, Ease(size, 1, 165));
        reviewButton.BeginAnimation(UIElement.OpacityProperty, reviewStarted ? Ease(.68, 1, 155) : null);
    }

    void FinishMotion()
    {
        expanded.BeginAnimation(UIElement.OpacityProperty, null);
        statusDot.BeginAnimation(UIElement.OpacityProperty, null);
        statusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        statusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        reviewButton.BeginAnimation(UIElement.OpacityProperty, null);
        wave.FinishMotion();
    }

    void OnSystemAppearanceChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast) &&
            e.PropertyName != nameof(SystemParameters.ClientAreaAnimation)) return;
        OnUi(() =>
        {
            if (disposed) return;
            ApplyPalette(SystemParameters.HighContrast);
            if (!MayAnimate) FinishMotion();
        });
    }

    void ApplyPalette(bool highContrast)
    {
        var resources = window.Resources;
        resources["ResidentPlate"] = highContrast ? (Brush)SystemColors.WindowBrush :
            new LinearGradientBrush(Color.FromArgb(237, 22, 43, 74), Color.FromArgb(247, 7, 15, 30), 65);
        resources["ResidentInk"] = highContrast ? SystemColors.WindowTextBrush : Solid(0xF3F8FF);
        resources["ResidentLine"] = highContrast ? SystemColors.WindowTextBrush : Solid(0x425D84);
        resources["ResidentWave"] = highContrast ? SystemColors.WindowTextBrush : Solid(0x8BE1FF);
        resources["ResidentGlow"] = highContrast ? (Brush)Brushes.Transparent :
            new RadialGradientBrush(Color.FromArgb(129, 29, 161, 255), Color.FromArgb(0, 29, 161, 255));
        resources["ResidentControl"] = highContrast ? SystemColors.WindowBrush : Solid(0x1A365A);
        resources["ResidentField"] = highContrast ? SystemColors.WindowBrush : Solid(0x112541);
        resources["ResidentSignal"] = highContrast ? SystemColors.HighlightBrush : Solid(0x145FC4);
        resources["ResidentOnSignal"] = highContrast ? SystemColors.HighlightTextBrush : Brushes.White;
        resources["ResidentFocus"] = highContrast ? SystemColors.WindowTextBrush : Solid(0xA6E7FF);
        resources["ResidentReviewDot"] = highContrast ? SystemColors.WindowTextBrush : Solid(0xFFD389);
        resources["ResidentWorkDot"] = highContrast ? SystemColors.WindowTextBrush : Solid(0x83ACFF);
        resources["ResidentListenDot"] = highContrast ? SystemColors.WindowTextBrush : Solid(0x8BE1FF);
    }

    static SolidColorBrush Solid(int rgb) => new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    void OnOwnerClosed(object sender, EventArgs e) => Dispose();

    void OnClosed(object sender, EventArgs e)
    {
        disposed = true;
        pendingLayout?.Abort();
        pendingLayout = null;
        SystemParameters.StaticPropertyChanged -= OnSystemAppearanceChanged;
        owner.Closed -= OnOwnerClosed;
        source?.RemoveHook(WindowMessage);
        source = null;
        FinishMotion();
        editor.Clear();
        detailText.Clear();
        previewText.Text = scopeText.Text = usageText.Text = statusText.Text = "";
        target = state = usage = "";
        foregroundBeforeEdit = IntPtr.Zero;
        if (!programClose) stop();
    }

    public void Dispose()
    {
        if (!dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted) dispatcher.Invoke(Dispose);
            return;
        }
        if (disposed) return;
        programClose = true;
        window.Close();
    }

    sealed class Wave : FrameworkElement
    {
        internal static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
            "Stroke", typeof(Brush), typeof(Wave), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
        internal static readonly DependencyProperty GlowProperty = DependencyProperty.Register(
            "Glow", typeof(Brush), typeof(Wave), new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));
        static readonly DependencyProperty AmplitudeProperty = DependencyProperty.Register(
            "Amplitude", typeof(double), typeof(Wave), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        double level;

        internal void SetLevel(double value, bool animate)
        {
            if (animate && Math.Abs(value - level) < .015) return;
            var from = (double)GetValue(AmplitudeProperty);
            level = value;
            SetValue(AmplitudeProperty, value);
            if (animate && Math.Abs(from - value) > .015)
                BeginAnimation(AmplitudeProperty, Ease(from, value, 94), HandoffBehavior.SnapshotAndReplace);
            else FinishMotion();
        }

        internal void FinishMotion() => BeginAnimation(AmplitudeProperty, null);

        protected override void OnRender(DrawingContext drawing)
        {
            var level = (double)GetValue(AmplitudeProperty);
            var stroke = (Brush)GetValue(StrokeProperty);
            var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
            if (level > .02)
            {
                drawing.PushOpacity(level * .72);
                drawing.DrawEllipse((Brush)GetValue(GlowProperty), null, center, 17, 13);
                drawing.Pop();
            }
            for (int i = -2; i <= 2; i++)
            {
                double half = 1.25 + level * (1 - Math.Abs(i) * .23) * (i % 2 == 0 ? 9 : 7);
                var bar = new Rect(center.X + 4.4 * i - 1.15, center.Y - half, 2.3, 2 * half);
                drawing.DrawRoundedRectangle(stroke, null, bar, 1.15, 1.15);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PixelRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { internal int Size; internal PixelRect Monitor, Work; internal uint Flags; }

    static bool IsOnCurrentDesktop(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        uint windowThread = GetWindowThreadProcessId(handle, IntPtr.Zero);
        var desktop = GetThreadDesktop(windowThread);
        return desktop != IntPtr.Zero && desktop == GetThreadDesktop(GetCurrentThreadId());
    }

    static bool SupportsCaptureExclusion()
    {
        // Before Windows 10 version 2004 this flag can behave like WDA_MONITOR.
        var version = new NativeVersion { Size = Marshal.SizeOf(typeof(NativeVersion)) };
        return RtlGetVersion(ref version) == 0 && (version.Major > 10 || version.Major == 10 && version.Build >= 19041);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NativeVersion
    {
        internal int Size, Major, Minor, Build, Platform;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string ServicePack;
    }

    [DllImport("ntdll.dll")] static extern int RtlGetVersion(ref NativeVersion version);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr handle, uint affinity);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr handle, out uint affinity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr handle, int index, int value);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr handle, out PixelRect rectangle);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, IntPtr process);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr handle);
}
