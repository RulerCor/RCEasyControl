using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

// The windows share a static optical surface. No window or desktop pixels are sampled for it.
static class DesktopGlass
{
    internal static readonly Brush Ink = Brush("#10223D");
    internal static readonly Brush Secondary = Brush("#274568");
    internal static readonly Brush Blue = Brush("#0064DB");
    internal static readonly Brush Pale = Brush("#E8F2FB");
    internal static readonly Brush FieldEdge = Brush("#708CA8");
    internal static readonly Brush Porcelain = Gradient(new Point(0, 0), new Point(.72, 1),
        (0, "#FCFFFFFF"), (.48, "#FFF8FCFF"), (1, "#FFF0F6FD"));
    internal static readonly Brush Edge = Gradient(new Point(0, 0), new Point(.82, 1),
        (0, "#FFFFFF"), (.4, "#B2DFFF"), (.72, "#9DBAD9"), (1, "#CEE4F9"));
    internal static readonly Brush Navy = Gradient(new Point(0, 0), new Point(1, 1),
        (0, "#F2183151"), (.45, "#F8101D33"), (1, "#FA131E39"));
    internal static readonly Brush NavyEdge = Gradient(new Point(0, 0), new Point(1, 1),
        (0, "#90D8FF"), (.53, "#447EA8"), (1, "#768AC5"));

    internal static Brush Brush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    static Brush Gradient(Point from, Point to, params (double offset, string hex)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        foreach (var stop in stops)
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(stop.hex), stop.offset));
        brush.Freeze();
        return brush;
    }

    internal sealed class Arc : FrameworkElement
    {
        const double WidthAtOrigin = 216, HeightAtOrigin = 78;
        static readonly Drawing ribbon = MakeRibbon();

        internal Arc()
        {
            IsHitTestVisible = false;
        }

        static Drawing MakeRibbon()
        {
            var drawing = new DrawingGroup();
            using (var ink = drawing.Open())
            {
                // The narrow far rim and the denser near rim follow the same bend.
                ink.DrawGeometry(Gradient(new Point(.1, 1), new Point(.95, 0),
                    (0, "#007CB9F0"), (.18, "#758FDDFD"), (.45, "#D5E5FAFF"),
                    (.62, "#A278B4FA"), (.84, "#CE5CA1F2"), (1, "#0089C4FF")), null,
                    Geometry.Parse("M1,74 C49,75 88,60 126,29 C154,6 183,1 215,13 C176,10 149,34 127,49 C88,76 42,82 1,74 Z"));
                ink.DrawGeometry(Gradient(new Point(0, .84), new Point(.97, .18),
                    (0, "#00327CDE"), (.23, "#6384C9FC"), (.44, "#ECF9FFFF"),
                    (.57, "#D147ADFF"), (.71, "#DD176ED9"), (.85, "#B35A7DE8"), (1, "#0087C8FF")), null,
                    Geometry.Parse("M4,74 C54,77 97,60 130,35 C158,14 182,7 214,13 C178,11 157,31 131,49 C95,73 49,81 4,74 Z"));
                ink.DrawGeometry(Gradient(new Point(0, 1), new Point(1, 0),
                    (0, "#0043BEF2"), (.36, "#CF9AECFF"), (.58, "#F5FCFFFF"),
                    (.74, "#C2C3D8FF"), (.9, "#C9EDFCFF"), (1, "#00FFFFFF")), null,
                    Geometry.Parse("M10,74 C59,76 97,57 131,31 C160,9 187,6 211,13 C181,9 153,23 134,39 C99,65 55,77 10,74 Z"));
                ink.DrawGeometry(Gradient(new Point(.08, 1), new Point(1, .12),
                    (0, "#002482DB"), (.44, "#5777A6EF"), (.7, "#B62576DC"), (.87, "#BD536EDB"), (1, "#006DABE3")), null,
                    Geometry.Parse("M16,76 C59,79 102,65 132,43 C162,21 181,14 211,13 C179,17 158,33 135,50 C102,72 56,80 16,76 Z"));
                ink.DrawGeometry(null, new Pen(Gradient(new Point(.12, .92), new Point(.93, .12),
                    (0, "#00FFFFFF"), (.53, "#F2FFFFFF"), (.82, "#E5FFFFFF"), (1, "#00FFFFFF")), 1.55),
                    Geometry.Parse("M12,73 C59,73 96,58 130,32 C159,10 187,5 213,13"));
                ink.DrawGeometry(null, new Pen(Gradient(new Point(.22, .9), new Point(.93, .12),
                    (0, "#00CAF6FF"), (.43, "#929AEBFF"), (.7, "#CD8DE6FF"), (1, "#00A6D2FF")), 1.3),
                    Geometry.Parse("M27,76 C71,75 105,64 142,39 C164,24 179,15 209,14"));
            }
            drawing.Freeze();
            return drawing;
        }

        protected override void OnRender(DrawingContext context)
        {
            var scale = Math.Min(ActualWidth / WidthAtOrigin, ActualHeight / HeightAtOrigin);
            if (scale <= 0)
                return;
            context.PushTransform(new MatrixTransform(scale, 0, 0, scale,
                ActualWidth - WidthAtOrigin * scale, (ActualHeight - HeightAtOrigin * scale) / 2));
            context.DrawDrawing(ribbon);
            context.Pop();
        }

        internal void Reveal(bool move)
        {
            if (!move || !IsVisible)
                return;
            BeginAnimation(OpacityProperty, null);
            Opacity = .48;
            Emphasize(false, true);
        }

        internal void Emphasize(bool open, bool move)
        {
            var from = Opacity;
            var to = open ? .56 : 1;
            Opacity = to;
            if (!move || !IsVisible || Math.Abs(from - to) < .01)
            {
                BeginAnimation(OpacityProperty, null);
                return;
            }
            BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(open ? 130 : 185))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            }, HandoffBehavior.SnapshotAndReplace);
        }
    }
}

sealed partial class PanelUI
{
    Window companion;
    TextBlock talkTitle, talkHeading, talkStatus, talkHint, talkSpeech, talkUsage, talkRunNotice, talkSharing;
    Grid talkFeedback;
    Border talkFeedbackPlate, talkVoiceSurface;
    Grid talkPrompt;
    Path talkFeedbackGlyph;
    CompanionMeter talkMeter;
    Button talkOpen, talkPick, talkModelSetup;
    StackPanel talkComposer, talkConnection;
    Expander talkTools, talkLiveOptions;
    DesktopGlass.Arc talkArc;
    TextBox phrase, reply;
    TextBlock talkPlaceholder;
    Button talkMic, talkMute, talkStop, talkHintButton, talkAct, talkRehearse, talkLink, talkReview, talkDiscard;
    UniformGrid draftActions;
    VoiceFlow flow;
    internal Func<VoiceFlow> FlowFactory = () => new VoiceFlow();
    VoiceFlowEnd? talkInterruption;
    Task<NarrationResult> talkReplay;
    bool talkPreparing;
    string draftSpeech = "";
    bool talkDraftNeedsReview;
    internal Func<bool> CompanionGlassPolicyForTest { get; set; }

    void ForgetConversation()
    {
        ClearCompanionContext();
        draftSpeech = "";
        talkDraftNeedsReview = false;
        phrase?.Clear();
        reply?.Clear();
        if (talkSpeech != null)
            talkSpeech.Text = "";
    }
    void ToggleCompanion()
    {
        if (mcp || voiceCancel != null || selecting || InSheet || room != null)
            return;
        if (companion?.IsVisible == true)
        {
            HideCompanion();
            return;
        }
        if (companion == null)
            BuildCompanion();
        companion.Topmost = true;
        RefreshCompanion();
        companion.Show();
        talkArc.Reveal(motion);
        if (!ConsumerMode || ModelReady && picker.SelectedItem is Target)
            PrepareVoice();
        if (!practiceOnly)
        {
            companion.Activate();
            FocusTalkInput();
        }
        RefreshCompanion();
    }
    void HideCompanion()
    {
        if (liveCancel != null || flow != null)
            Stop("已结束语音和实时协作。");
        StopTalkReplay();
        companion?.Hide();
        ReleaseHiddenVoice();
    }
    void InterruptTalk(VoiceFlowEnd reason)
    {
        if (flow == null)
            return;
        talkInterruption ??= reason;
        flow.Interrupt(reason);
    }
    void StopTalkReplay()
    {
        if (talkReplay != null)
            _ = speaker.StopAsync();
    }
    static readonly FontFamily CompanionFont = new FontFamily("Microsoft YaHei UI, Segoe UI");
    static readonly Brush CompanionAcrylic = MakeCompanionTint(true);
    static readonly Brush CompanionPaper = MakeCompanionTint(false);

    static Brush MakeCompanionTint(bool acrylic)
    {
        // Let more of the system material through at the lit edge. The fallback is fully opaque.
        var tint = new LinearGradientBrush { StartPoint = new Point(.09, 0), EndPoint = new Point(.72, 1) };
        void Stop(double at, byte alpha, byte red, byte green, byte blue) =>
            tint.GradientStops.Add(new GradientStop(Color.FromArgb(acrylic ? alpha : (byte)255, red, green, blue), at));
        Stop(0,   207, 13, 49, 71);
        Stop(.2,  215, 12, 32, 59);
        Stop(.54, 223,  4, 15, 32);
        Stop(.84, 219,  6, 17, 37);
        Stop(1,   213, 18, 29, 62);
        tint.Freeze();
        return tint;
    }

    const string TalkControlStyles = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <Style x:Key="TalkFocusRing">
        <Setter Property="Control.Template">
            <Setter.Value>
                <ControlTemplate>
                    <Border Margin="-2" CornerRadius="23" BorderThickness="2"
                            BorderBrush="{DynamicResource Link}"/>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style TargetType="Button">
        <Setter Property="Background" Value="{DynamicResource Muted}"/>
        <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
        <Setter Property="FocusVisualStyle" Value="{StaticResource TalkFocusRing}"/>
        <Setter Property="BorderBrush" Value="{DynamicResource TalkControlLine}"/>
        <Setter Property="MinHeight" Value="44"/>
        <Setter Property="FontSize" Value="16"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="Button">
                    <Grid Background="Transparent">
                        <Border x:Name="Face" CornerRadius="22" Background="{TemplateBinding Background}"
                                BorderThickness="1" BorderBrush="{TemplateBinding BorderBrush}"/>
                        <Border x:Name="Tint" CornerRadius="22" Background="{DynamicResource TalkTouch}" Opacity="0"
                                IsHitTestVisible="False"/>
                        <ContentPresenter x:Name="Label" HorizontalAlignment="Center" VerticalAlignment="Center"
                                          Margin="{TemplateBinding Padding}" RecognizesAccessKey="True"/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Tint" Property="Opacity" Value=".08"/>
                            <Setter TargetName="Face" Property="BorderBrush" Value="{DynamicResource TalkHoverLine}"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Tint" Property="Background" Value="{DynamicResource TalkPress}"/>
                            <Setter TargetName="Tint" Property="Opacity" Value=".22"/>
                            <Setter TargetName="Face" Property="BorderBrush" Value="{DynamicResource Link}"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter TargetName="Tint" Property="Opacity" Value="0"/>
                            <Setter TargetName="Face" Property="BorderBrush" Value="{DynamicResource TalkControlLine}"/>
                            <Setter TargetName="Face" Property="Background" Value="{DynamicResource Muted}"/>
                            <Setter TargetName="Label" Property="TextElement.Foreground" Value="{DynamicResource TalkDisabledInk}"/>
                            <Setter Property="Cursor" Value="Arrow"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style TargetType="TextBox">
        <Setter Property="Background" Value="{DynamicResource Surface}"/>
        <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
        <Setter Property="CaretBrush" Value="{DynamicResource TalkCaret}"/>
        <Setter Property="SelectionBrush" Value="{DynamicResource Signal}"/>
        <Setter Property="SelectionTextBrush" Value="{DynamicResource OnSignal}"/>
        <Setter Property="SelectionOpacity" Value="1"/>
        <Setter Property="BorderBrush" Value="{DynamicResource TalkFieldLine}"/>
        <Setter Property="BorderThickness" Value="1.5"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="TextBox">
                    <Border x:Name="Field" CornerRadius="16" Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}">
                        <ScrollViewer x:Name="PART_ContentHost" Focusable="False"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsReadOnly" Value="True">
                            <Setter TargetName="Field" Property="Background" Value="{DynamicResource TalkCard}"/>
                        </Trigger>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Field" Property="BorderBrush" Value="{DynamicResource TalkHoverLine}"/>
                        </Trigger>
                        <Trigger Property="IsKeyboardFocusWithin" Value="True">
                            <Setter TargetName="Field" Property="BorderBrush" Value="{DynamicResource Link}"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style TargetType="Expander">
        <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="Expander">
                    <StackPanel>
                        <ToggleButton x:Name="Disclosure" HorizontalAlignment="Left" MinHeight="44" Padding="10,0"
                                      Foreground="{DynamicResource Ink}" Content="{TemplateBinding Header}"
                                      FocusVisualStyle="{StaticResource TalkFocusRing}"
                                      IsChecked="{Binding IsExpanded, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
                            <ToggleButton.Template>
                                <ControlTemplate TargetType="ToggleButton">
                                    <Border x:Name="Face" Background="Transparent" CornerRadius="22" Padding="{TemplateBinding Padding}"
                                            BorderThickness="1" BorderBrush="{DynamicResource TalkPlainLine}">
                                        <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                                            <ContentPresenter/>
                                            <Path x:Name="Chevron" Data="M2,3 L7,8 12,3" Stroke="{TemplateBinding Foreground}"
                                                  StrokeThickness="1.6" StrokeLineJoin="Round" Margin="7,0,0,0" VerticalAlignment="Center"/>
                                        </StackPanel>
                                    </Border>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property="IsChecked" Value="True">
                                            <Setter TargetName="Chevron" Property="Data" Value="M2,8 L7,3 12,8"/>
                                            <Setter TargetName="Chevron" Property="Stroke" Value="{DynamicResource TalkCaret}"/>
                                            <Setter TargetName="Face" Property="Background" Value="{DynamicResource Muted}"/>
                                            <Setter TargetName="Face" Property="BorderBrush" Value="{DynamicResource TalkControlLine}"/>
                                        </Trigger>
                                        <Trigger Property="IsMouseOver" Value="True">
                                            <Setter TargetName="Face" Property="Background" Value="{DynamicResource Hover}"/>
                                            <Setter TargetName="Face" Property="BorderBrush" Value="{DynamicResource Link}"/>
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </ToggleButton.Template>
                        </ToggleButton>
                        <ContentPresenter x:Name="Choices" Visibility="Collapsed" Margin="0,6,0,0"/>
                    </StackPanel>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsExpanded" Value="True">
                            <Setter TargetName="Choices" Property="Visibility" Value="Visible"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>
""";

    const string TalkScrollBarStyle = @"
<Style xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
       xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" TargetType=""ScrollBar"">
    <Style.Resources>
        <Style x:Key=""ScrollPage"" TargetType=""RepeatButton"">
            <Setter Property=""Focusable"" Value=""False""/>
            <Setter Property=""IsTabStop"" Value=""False""/>
            <Setter Property=""Template"">
                <Setter.Value>
                    <ControlTemplate TargetType=""RepeatButton"">
                        <Border Background=""Transparent""/>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
    </Style.Resources>
    <Style.Triggers>
        <Trigger Property=""Orientation"" Value=""Vertical"">
            <Setter Property=""Width"" Value=""14""/>
            <Setter Property=""Template"">
                <Setter.Value>
                    <ControlTemplate TargetType=""ScrollBar"">
                        <Track x:Name=""PART_Track"" IsDirectionReversed=""True"" Margin=""0,4"">
                            <Track.DecreaseRepeatButton>
                                <RepeatButton Style=""{StaticResource ScrollPage}"" Command=""ScrollBar.PageUpCommand""/>
                            </Track.DecreaseRepeatButton>
                            <Track.Thumb>
                                <Thumb MinHeight=""24"" Focusable=""False"">
                                    <Thumb.Template>
                                        <ControlTemplate TargetType=""Thumb"">
                                            <Grid Background=""Transparent"">
                                                <Border Background=""{DynamicResource Secondary}"" Margin=""4,0"" CornerRadius=""3""/>
                                            </Grid>
                                        </ControlTemplate>
                                    </Thumb.Template>
                                </Thumb>
                            </Track.Thumb>
                            <Track.IncreaseRepeatButton>
                                <RepeatButton Style=""{StaticResource ScrollPage}"" Command=""ScrollBar.PageDownCommand""/>
                            </Track.IncreaseRepeatButton>
                        </Track>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Trigger>
    </Style.Triggers>
</Style>";

    void BuildCompanion()
    {
        var area = SystemParameters.WorkArea;
        bool nativeFrame = GlassBackdrop.SupportsSystemBackdrop && (!practiceOnly || CompanionGlassPolicyForTest != null);
        var win = companion = new Window
        {
            Title = "协作浮窗",
            Topmost = true,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = !nativeFrame,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Width = Math.Min(area.Width - 16, 472),
            SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(220, area.Height - 28),
            WindowStartupLocation = WindowStartupLocation.Manual,
            FontFamily = CompanionFont,
            FontSize = 16,
            Language = XmlLanguage.GetLanguage("zh-CN"),
            UseLayoutRounding = true,
            Background = Brushes.Transparent,
            Left = practiceOnly ? -14000 : Math.Max(area.Left, area.Right - 492),
            Top = practiceOnly ? -13000 : area.Top + Math.Min(80, area.Height * .08),
            ShowActivated = !practiceOnly
        };
        win.Resources.MergedDictionaries.Add(W.Resources);
        win.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(TalkControlStyles));
        win.SetResourceReference(Control.ForegroundProperty, "Ink");
        win.Resources[typeof(ScrollBar)] = (Style)XamlReader.Parse(TalkScrollBarStyle);

        var root = new DockPanel();
        var radius = new CornerRadius(nativeFrame ? 8 : 25);
        var shell = new Border { CornerRadius = radius, BorderThickness = new Thickness(1.5), Child = root };
        shell.SetResourceReference(Border.BackgroundProperty, "Paper");
        shell.SetResourceReference(Border.BorderBrushProperty, "Line");
        win.Content = shell;

        // Keep the same WPF tree and HWND during policy changes, including while a draft has keyboard focus.
        GlassBackdrop backdrop = null;
        bool acrylic = false;
        if (!practiceOnly || CompanionGlassPolicyForTest != null)
        {
            bool rounded = false, protectedFromCapture = false;
            win.SourceInitialized += (s, e) =>
            {
                var handle = new WindowInteropHelper(win).Handle;
                protectedFromCapture = GlassBackdrop.ProtectFromCapture(handle);
                if (nativeFrame) rounded = GlassBackdrop.UseRoundedCorners(handle);
            };
            if (nativeFrame)
            {
                win.SetResourceReference(Window.BackgroundProperty, "Paper");
                WindowChrome.SetWindowChrome(win, new WindowChrome
                {
                    CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), CornerRadius = radius,
                    // Keep a DWM frame for the shadow and system corners under the solid fallback.
                    GlassFrameThickness = new Thickness(1), UseAeroCaptionButtons = false
                });
                backdrop = new GlassBackdrop(win, enabled =>
                {
                    acrylic = enabled;
                    UpdateMaterial(SystemParameters.HighContrast);
                }, CompanionGlassPolicyForTest, windowAllowsGlass: () => rounded && protectedFromCapture);
            }
        }

        void UpdateMaterial(bool contrast)
        {
            if (acrylic && !contrast)
                shell.Background = CompanionAcrylic;
            else
                shell.SetResourceReference(Border.BackgroundProperty, "Paper");
        }

        void ApplyContrast()
        {
            var colors = win.Resources;
            bool contrast = SystemParameters.HighContrast;
            colors["Paper"] = contrast ? SystemColors.WindowBrush : CompanionPaper;
            colors["Surface"] = contrast ? SystemColors.WindowBrush : FloatingGlass.Solid(0x0B182B);
            colors["TalkCard"] = contrast ? SystemColors.WindowBrush : FloatingGlass.Solid(0x13243E);
            colors["Ink"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.BrightInk;
            colors["Secondary"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.SecondaryInk;
            colors["Line"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Rim;
            colors["Muted"] = contrast ? SystemColors.ControlBrush : FloatingGlass.Rail;
            colors["Signal"] = contrast ? SystemColors.HighlightBrush : FloatingGlass.Blue;
            colors["Link"] = contrast ? SystemColors.HighlightBrush : FloatingGlass.Solid(0x83F5DC);
            colors["OnSignal"] = contrast ? SystemColors.HighlightTextBrush : Brushes.White;
            colors["Hover"] = contrast ? SystemColors.ControlBrush : FloatingGlass.Solid(0x233B5D);
            colors["Success"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Solid(0xAFF3D8);
            colors["TalkControlLine"] = contrast ? SystemColors.WindowTextBrush : DesktopGlass.Brush("#6F779BC2");
            colors["TalkPlainLine"] = contrast ? SystemColors.WindowTextBrush : Brushes.Transparent;
            colors["TalkDisabledInk"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Solid(0xA4B9D4);
            colors["TalkFieldLine"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Solid(0x7395B9);
            colors["TalkHoverLine"] = contrast ? SystemColors.HighlightBrush : FloatingGlass.Solid(0x96DFFF);
            colors["TalkTouch"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Solid(0x79D6FF);
            colors["TalkPress"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Solid(0x020B1C);
            colors["TalkCaret"] = contrast ? SystemColors.WindowTextBrush : colors["Link"];
            colors["TalkReceipt"] = contrast ? SystemColors.WindowBrush : FloatingGlass.Navy;
            colors["TalkReceiptEdge"] = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Rim;
            colors["TalkReceiptInk"] = colors["Ink"];
            colors["TalkReceiptAccent"] = colors["TalkCaret"];
            backdrop?.Refresh(true, contrast);
            UpdateMaterial(contrast);
            if (talkArc != null)
                ShowTalkControl(talkArc, !contrast);
        }
        ApplyContrast();

        Button Btn(string id, string title, Action fire)
        {
            var b = new Button
            {
                Name = id, Content = title, MinHeight = 44, Padding = new Thickness(14, 8, 14, 8),
                Margin = new Thickness(0, 0, 6, 6), FontSize = 16, FontWeight = FontWeights.SemiBold
            };
            AutomationProperties.SetAutomationId(b, id);
            b.Click += (s, e) => fire();
            b.MouseLeave += (s, e) =>
            {
                if (!motion || !b.IsVisible || !b.IsEnabled || b.Template?.FindName("Tint", b) is not Border tint)
                    return;
                tint.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.08, 0, TimeSpan.FromMilliseconds(110))
                    { FillBehavior = FillBehavior.Stop });
            };
            b.MouseEnter += (s, e) =>
            {
                if (b.Template?.FindName("Tint", b) is Border tint)
                    tint.BeginAnimation(UIElement.OpacityProperty, null);
            };
            return b;
        }
        TextBlock Txt(string text = "", int size = 17, bool semibold = false)
        {
            var block = new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, LineHeight = Math.Ceiling(size * 1.43),
                FontWeight = semibold ? FontWeights.SemiBold : FontWeights.Normal
            };
            block.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            return block;
        }

        var bar = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(22, 12, 12, 0) };
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        var hide = Btn("HideCompanion", "收起", HideCompanion);
        var open = talkOpen = Btn("TaskWindow", "主面板", () => { if (InSheet) RevealReview(); else RevealPanel(); });
        DecorateTalkButton(hide, "M4,8 L12,8", true);
        DecorateTalkButton(open, "M11,6 L11,12 L4,12 L4,5 L8,5 M9,3 L13,3 L13,7 M8,8 L13,3", true);
        AutomationProperties.SetHelpText(hide, "F9 收起协作浮窗。");
        DockPanel.SetDock(hide, Dock.Right);
        DockPanel.SetDock(open, Dock.Right);
        bar.Children.Add(hide);
        bar.Children.Add(open);
        var targetLine = new DockPanel { Margin = new Thickness(0, 0, 6, 6), VerticalAlignment = VerticalAlignment.Center };
        var targetIcon = TalkIcon("M2.5,4 L13.5,4 L13.5,12 L2.5,12 Z M3,6.5 L13,6.5");
        targetIcon.SetResourceReference(Shape.StrokeProperty, "TalkCaret");
        targetIcon.Margin = new Thickness(0, 0, 8, 0);
        targetIcon.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(targetIcon, Dock.Left);
        targetLine.Children.Add(targetIcon);
        talkTitle = Txt("协作", 16, true);
        talkTitle.TextWrapping = TextWrapping.NoWrap;
        talkTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        talkTitle.VerticalAlignment = VerticalAlignment.Center;
        targetLine.Children.Add(talkTitle);
        bar.Children.Add(targetLine);
        bar.MouseLeftButtonDown += (s, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                try { win.DragMove(); } catch (InvalidOperationException) { }
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(layout);
        var body = new StackPanel { Margin = new Thickness(22, 8, 22, 4) };
        var scroll = new ScrollViewer
        {
            Content = body, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        layout.Children.Add(scroll);

        var opening = new Grid { ClipToBounds = true, Margin = new Thickness(0, 0, 0, 12), MinHeight = 57 };
        opening.ColumnDefinitions.Add(new ColumnDefinition());
        opening.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        talkArc = new DesktopGlass.Arc { Width = 142, Height = 57, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(talkArc, 1);
        opening.Children.Add(talkArc);
        talkHeading = Txt("", 28, true);
        talkHeading.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(talkHeading, AutomationHeadingLevel.Level1);
        opening.Children.Add(talkHeading);
        body.Children.Add(opening);
        ApplyContrast();

        bool pickingFromCompanion = false;
        talkPick = Btn("TalkPickWindow", "选择窗口", () =>
        {
            if (InSheet || working || selecting || pickingFromCompanion)
                return;
            pickingFromCompanion = true;
            win.Topmost = false;
            RevealPanel();
            picker.Focus();
            picker.IsDropDownOpen = true;
        });
        void PickerClosed(object sender, EventArgs e)
        {
            if (!pickingFromCompanion)
                return;
            pickingFromCompanion = false;
            win.Dispatcher.BeginInvoke((Action)(() =>
            {
                if (companion != win || !win.IsVisible || InSheet || picker.IsDropDownOpen || !W.IsActive)
                    return;
                win.Topmost = true;
                win.Activate();
                FocusTalkInput();
            }), DispatcherPriority.Input);
        }
        picker.DropDownClosed += PickerClosed;
        talkPick.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(talkPick);
        StyleTalkAction(talkPick, true);

        talkModelSetup = Btn("TalkModelSetup", "设置模型", () =>
        {
            if (!ConsumerMode || ModelReady || InSheet)
                return;
            win.Topmost = false;
            RevealPanel();
            OpenModelSetup();
        });
        talkModelSetup.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(talkModelSetup);
        StyleTalkAction(talkModelSetup, true);

        talkComposer = new StackPanel();
        body.Children.Add(talkComposer);
        phrase = new TextBox
        {
            Name = "Say", TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top,
            MinHeight = 70, MaxHeight = 154, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(13, 10, 13, 10), MaxLength = 8000, FontSize = 18
        };
        phrase.SetResourceReference(Control.BackgroundProperty, "Surface");
        AutomationPropertiesShim(phrase, "新指令或补充说明");
        AutomationProperties.SetHelpText(phrase, "Ctrl + Enter 提交，Enter 换行。F8 开始或结束说话。");
        var prompt = talkPrompt = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        prompt.Children.Add(phrase);
        talkPlaceholder = Txt("输入指令…", 18);
        talkPlaceholder.Margin = new Thickness(15, 11, 15, 12);
        talkPlaceholder.IsHitTestVisible = false;
        talkPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "Secondary");
        prompt.Children.Add(talkPlaceholder);
        talkComposer.Children.Add(prompt);
        BuildCompanionContext(talkComposer, Btn);

        var voiceContent = new StackPanel();
        talkVoiceSurface = new Border
        {
            CornerRadius = new CornerRadius(16), Child = voiceContent, BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 9)
        };
        talkVoiceSurface.SetResourceReference(Border.BackgroundProperty, "TalkReceipt");
        talkVoiceSurface.SetResourceReference(Border.BorderBrushProperty, "TalkReceiptEdge");
        body.Children.Add(talkVoiceSurface);
        talkFeedback = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        talkFeedback.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        talkFeedback.ColumnDefinitions.Add(new ColumnDefinition());
        voiceContent.Children.Add(talkFeedback);
        talkFeedbackState = TalkFeedbackState.Unset;
        talkFeedbackGlyph = TalkIcon("");
        var plate = talkFeedbackPlate = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(16), Child = talkFeedbackGlyph,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 10, 0)
        };
        talkFeedbackGlyph.SetResourceReference(Shape.StrokeProperty, "TalkReceiptAccent");
        talkFeedback.Children.Add(plate);
        talkMeter = new CompanionMeter { Width = 36, Height = 36, Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top };
        talkMeter.SetResourceReference(CompanionMeter.StrokeProperty, "TalkReceiptAccent");
        talkFeedback.Children.Add(talkMeter);
        var feedbackText = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        Grid.SetColumn(feedbackText, 1);
        talkFeedback.Children.Add(feedbackText);
        talkStatus = Txt();
        talkStatus.SetResourceReference(TextBlock.ForegroundProperty, "TalkReceiptInk");
        AutomationProperties.SetLiveSetting(talkStatus, AutomationLiveSetting.Polite);
        feedbackText.Children.Add(talkStatus);
        talkHint = Txt("", 16);
        talkHint.Margin = new Thickness(0, 4, 0, 0);
        talkHint.SetResourceReference(TextBlock.ForegroundProperty, "TalkReceiptInk");
        feedbackText.Children.Add(talkHint);

        talkSpeech = Txt("", 16);
        talkSpeech.SetResourceReference(TextBlock.ForegroundProperty, "TalkReceiptInk");
        talkSpeech.Margin = new Thickness(0, 5, 0, 1);
        voiceContent.Children.Add(talkSpeech);
        InsertTalkChoice(body);
        talkChoice.CornerRadius = new CornerRadius(14);
        talkChoice.SetResourceReference(Border.BackgroundProperty, "TalkCard");
        talkChoice.SetResourceReference(Border.BorderBrushProperty, "TalkFieldLine");
        var keepDraft = Btn("KeepDraft", "加入输入框", KeepSpeech);
        talkDiscard = Btn("DiscardDraft", "丢弃这段", () =>
        {
            ClearSpeechChoices();
            draftSpeech = "";
            talkDraftNeedsReview = false;
            Status("已丢弃这段听写。可继续输入或重新听写。");
            if (win.IsActive)
                phrase.Focus();
        });
        StyleTalkAction(keepDraft, true);
        draftActions = new UniformGrid { Rows = 1, Columns = 2 };
        draftActions.Children.Add(keepDraft);
        draftActions.Children.Add(talkDiscard);
        body.Children.Add(draftActions);

        reply = new TextBox
        {
            Name = "AssistantReply", IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 46, MaxHeight = 180,
            Visibility = Visibility.Collapsed, Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 2, 0, 10)
        };
        reply.SetResourceReference(Control.BackgroundProperty, "Surface");
        AutomationPropertiesShim(reply, "协作回复");
        body.Children.Add(reply);
        reply.TextChanged += (s, e) =>
        {
            ShowTalkControl(reply, reply.Text.Length > 0);
            reply.ScrollToEnd();
            if (talkStop != null)
                RefreshTalkFeedback(flow != null, liveCancel != null);
        };

        talkUsage = Txt("", 16);
        talkUsage.Margin = new Thickness(0, 0, 0, 6);
        body.Children.Add(talkUsage);
        BuildLiveControls(body, Btn);
        liveCommands.Rows = 0;
        liveCommands.Columns = 2;
        liveCommands.Children.Remove(refreshLink);
        talkLiveOptions = new Expander { Header = "画面选项", Content = refreshLink, Margin = new Thickness(0, 4, 0, 6), FontSize = 16 };
        body.Children.Add(talkLiveOptions);

        talkRunNotice = Txt("", 16);
        talkRunNotice.Name = "TalkRunNotice";
        talkRunNotice.Margin = new Thickness(0, 4, 0, 4);
        body.Children.Add(talkRunNotice);

        var footer = new StackPanel { Margin = new Thickness(22, 6, 16, 13) };
        Grid.SetRow(footer, 1);
        layout.Children.Add(footer);
        var actions = new Grid();
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        actions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        actions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        footer.Children.Add(actions);
        var voiceActions = new WrapPanel();
        var requestActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(voiceActions);
        actions.Children.Add(requestActions);

        talkMic = Btn("TalkMic", "连续说话", () => _ = TalkOrListen());
        DecorateTalkButton(talkMic, "M6,4.5 C6,2 10,2 10,4.5 L10,8 C10,10.5 6,10.5 6,8 Z M4,7.5 L4,8 C4,13 12,13 12,8 L12,7.5 M8,12 L8,14.5 M6,14.5 L10,14.5");
        AutomationProperties.SetAcceleratorKey(talkMic, "F8");
        var mic = talkMic;
        var micTooltip = DependencyPropertyDescriptor.FromProperty(FrameworkElement.ToolTipProperty, typeof(Button));
        void KeepMicHelp(object sender, EventArgs e)
        {
            // Voice warm-up can refresh the shared microphone status after the float has set its help text.
            string help = AutomationProperties.GetHelpText(mic);
            if (!string.IsNullOrEmpty(help) && !Equals(mic.ToolTip, help)) mic.ToolTip = help;
        }
        micTooltip.AddValueChanged(mic, KeepMicHelp);
        talkStop = Btn("TalkStop", "停止", () =>
        {
            string message = flow != null ? "已停止听写。本轮语音已丢弃，仍可继续输入或重新听写。" :
                InSheet ? "已取消确认。可修改要求后再提交。" : "已停止，请核对已送达的动作。";
            CancelVoice();
            Stop(message);
        });
        DecorateTalkButton(talkStop, "M5,5 L11,5 L11,11 L5,11 Z");
        StyleTalkAction(talkStop, false);
        voiceActions.Children.Add(talkMic);
        voiceActions.Children.Add(talkStop);

        talkHintButton = Btn("TalkGuide", "指给我看", () => _ = SubmitTalk(true));
        talkRehearse = Btn("TalkRehearse", "演练这份草稿", () => _ = RehearseTalk());
        ToolTipService.SetShowOnDisabled(talkRehearse, true);
        talkAct = Btn("TalkAction", "帮我做", () => _ = SubmitTalk(false));
        talkReview = Btn("TalkReview", "回到主窗", () =>
        {
            if (liveCancel != null)
                _ = ReviewLive();
            else if (InSheet)
                RevealReview();
            else { RevealPanel(); input.Focus(); }
        });
        if (!ConsumerMode)
        {
            requestActions.Children.Add(talkHintButton);
            requestActions.Children.Add(talkRehearse);
        }
        requestActions.Children.Add(talkAct);
        requestActions.Children.Add(talkReview);

        talkConnection = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        talkSharing = Txt("", 16);
        talkSharing.Margin = new Thickness(0, 4, 6, 4);
        body.Children.Add(talkSharing);
        talkTools = new Expander { Header = "工具", FontSize = 16, IsTabStop = false };
        if (ConsumerMode)
        {
            talkTools.Content = talkConnection;
            body.Children.Add(talkTools);
        }
        else
            body.Children.Add(talkConnection);
        var connectionActions = new WrapPanel();
        talkConnection.Children.Add(connectionActions);
        talkLink = Btn("Live", "实时连接", () =>
        {
            if (liveCancel != null)
            {
                Stop("已断开实时协作。");
                return;
            }
            if (!practiceOnly && (!W.IsVisible || W.WindowState == WindowState.Minimized))
                RevealPanel();
            OpenRealtime();
        });
        DecorateTalkButton(talkLink, "M2,8 C4.7,5 11.3,5 14,8 M4.5,10 C6,8.4 10,8.4 11.5,10 M7,12 C7.6,11.5 8.4,11.5 9,12");
        talkMute = Btn("TalkMute", "静音", () => tray?.ToggleMute());
        StyleTalkAction(talkLink, false, true);
        StyleTalkAction(talkMute, false, true);
        if (ConsumerMode)
            connectionActions.Children.Add(talkHintButton);
        connectionActions.Children.Add(talkLink);
        connectionActions.Children.Add(talkMute);
        talkTools.Expanded += (s, e) => talkArc.Emphasize(true, motion);
        talkTools.Collapsed += (s, e) => talkArc.Emphasize(false, motion);

        void SetWidth(double width)
        {
            bool narrow = width < (ConsumerMode ? 306 : 380);
            double inset = width < 340 ? 12 : 22;
            bar.Margin = new Thickness(inset, 10, Math.Max(6, inset - 10), 0);
            body.Margin = new Thickness(inset, 1, inset, 4);
            footer.Margin = new Thickness(inset, 6, Math.Max(6, inset - 6), 13);
            talkArc.Width = width < 320 ? 65 : width < 390 ? 100 : 142;
            Grid.SetColumnSpan(voiceActions, narrow ? 2 : 1);
            Grid.SetColumn(requestActions, narrow ? 0 : 1);
            Grid.SetColumnSpan(requestActions, narrow ? 2 : 1);
            Grid.SetRow(requestActions, narrow ? 1 : 0);
            requestActions.HorizontalAlignment = narrow && !ConsumerMode ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            liveCommands.Columns = width < 334 ? 1 : 2;
        }
        SetWidth(win.Width);

        phrase.TextChanged += (s, e) =>
        {
            ShowTalkControl(talkPlaceholder, phrase.Text.Length == 0);
            RefreshTalkActions();
        };
        var dry = C("Dry");
        RoutedEventHandler updateDry = (s, e) => RefreshTalkActions();
        dry.Checked += updateDry;
        dry.Unchecked += updateDry;
        win.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape && (flow != null || talkReplay != null))
            {
                e.Handled = true;
                if (flow != null)
                {
                    InterruptTalk(VoiceFlowEnd.Cancelled);
                    Status("正在取消听写。释放后可直接输入或再说一次。");
                }
                StopTalkReplay();
            }
            else if (e.Key == Key.Escape && talkTools.IsExpanded)
            {
                e.Handled = true;
                talkTools.IsExpanded = false;
                FocusTalkInput();
            }
            else if (e.Key == Key.F9 && !e.IsRepeat)
            {
                e.Handled = true;
                HideCompanion();
            }
            else if (e.Key == Key.F8 && !e.IsRepeat)
            {
                e.Handled = true;
                if (talkMic.IsEnabled)
                    _ = TalkOrListen();
                else if (talkPick.IsVisible || talkModelSetup.IsVisible)
                    FocusTalkInput();
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && !e.IsRepeat)
            {
                e.Handled = true;
                if (talkAct.IsEnabled)
                    _ = SubmitTalk(false);
            }
        };
        win.Activated += (s, e) => RefreshCompanion();
        win.Deactivated += (s, e) =>
        {
            InterruptTalk(VoiceFlowEnd.Deactivated);
            StopTalkReplay();
            if (liveCancel != null)
                MuteRealtime();
            RefreshCompanion();
        };
        win.IsVisibleChanged += (s, e) =>
        {
            if (win.IsVisible)
                return;
            StopTalkVisuals();
            talkTools.IsExpanded = false;
            InvalidateFollowPoint("协作浮窗已收起。" + FollowPoint.AskAgain);
        };
        win.StateChanged += (s, e) =>
        {
            if (win.WindowState != WindowState.Minimized)
                return;
            StopTalkVisuals();
            InvalidateFollowPoint("协作浮窗已最小化。" + FollowPoint.AskAgain);
        };
        void SystemAppearanceChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SystemParameters.HighContrast) && e.PropertyName != nameof(SystemParameters.ClientAreaAnimation))
                return;
            void Update()
            {
                if (companion != win)
                    return;
                ApplyContrast();
                if (!motion || e.PropertyName == nameof(SystemParameters.HighContrast))
                    StopTalkVisuals();
                RefreshCompanion();
            }
            if (win.Dispatcher.CheckAccess())
                Update();
            else if (!win.Dispatcher.HasShutdownStarted)
                win.Dispatcher.BeginInvoke((Action)Update);
        }
        SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
        win.Closed += (s, e) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
            micTooltip.RemoveValueChanged(mic, KeepMicHelp);
            picker.DropDownClosed -= PickerClosed;
            dry.Checked -= updateDry;
            dry.Unchecked -= updateDry;
            if (liveCancel != null || flow != null)
                Stop("已结束协作。");
            StopTalkVisuals();
            InvalidateFollowPoint("协作浮窗已关闭。" + FollowPoint.AskAgain);
            StopTalkReplay();
            companion = null;
            ReleaseHiddenVoice();
            ForgetConversation();
        };
        win.SizeChanged += (s, e) =>
        {
            if (e.WidthChanged)
                SetWidth(e.NewSize.Width);
            if (!practiceOnly && win.Top >= area.Top && win.Top < area.Bottom && win.Left >= area.Left && win.Left < area.Right && win.Top + win.ActualHeight > area.Bottom)
                win.Top = Math.Max(area.Top, area.Bottom - win.ActualHeight - 6);
        };
        RefreshCompanion();
    }

    void FocusTalkInput()
    {
        if (talkPick.IsVisible)
            talkPick.Focus();
        else if (talkModelSetup.IsVisible)
            talkModelSetup.Focus();
        else if (phrase.IsVisible)
            phrase.Focus();
    }

    static void ShowTalkControl(UIElement element, bool show) =>
        element.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    static Path TalkIcon(string geometry)
    {
        var icon = new Path
        {
            Data = string.IsNullOrEmpty(geometry) ? Geometry.Empty : Geometry.Parse(geometry),
            Width = 16, Height = 16, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        icon.SetResourceReference(Shape.StrokeProperty, "Ink");
        return icon;
    }

    void DecorateTalkButton(Button button, string geometry, bool iconOnly = false)
    {
        // A content template adds an icon while the Button retains its text content and native automation peer.
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        row.SetValue(UIElement.IsHitTestVisibleProperty, false);
        var icon = new FrameworkElementFactory(typeof(Path));
        icon.SetValue(Path.DataProperty, Geometry.Parse(geometry));
        icon.SetValue(FrameworkElement.WidthProperty, 16.0);
        icon.SetValue(FrameworkElement.HeightProperty, 16.0);
        icon.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        icon.SetValue(Shape.StrokeThicknessProperty, 1.6);
        icon.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        icon.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        icon.SetValue(Shape.StrokeLineJoinProperty, PenLineJoin.Round);
        icon.SetBinding(Shape.StrokeProperty, new Binding
        {
            Path = new PropertyPath(System.Windows.Documents.TextElement.ForegroundProperty),
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ContentPresenter), 1)
        });
        row.AppendChild(icon);
        if (!iconOnly)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
            text.SetBinding(TextBlock.TextProperty, new Binding());
            row.AppendChild(text);
        }
        else
        {
            button.MinWidth = 44;
            button.Padding = new Thickness(0);
            button.SetResourceReference(Control.BorderBrushProperty, "TalkPlainLine");
            button.ToolTip = button.Content;
            AutomationPropertiesShim(button, button.Content.ToString());
            StyleTalkAction(button, false, true);
        }
        button.ContentTemplate = new DataTemplate { VisualTree = row };
    }

    void StyleTalkAction(Button button, bool primary, bool plain = false)
    {
        if (primary)
        {
            button.SetResourceReference(Control.BackgroundProperty, "Signal");
            button.SetResourceReference(Control.ForegroundProperty, "OnSignal");
        }
        else
        {
            if (plain)
                button.Background = Brushes.Transparent;
            else
                button.SetResourceReference(Control.BackgroundProperty, "Muted");
            button.SetResourceReference(Control.ForegroundProperty, "Ink");
        }
    }

    void RefreshCompanion()
    {
        var win = companion;
        if (win == null || talkStatus == null || talkStop == null)
            return;
        if (!motion && talkArc.HasAnimatedProperties)
            talkArc.Emphasize(talkTools.IsExpanded, false);
        var focused = win.IsActive ? Keyboard.FocusedElement as Control : null;
        var target = picker.SelectedItem as Target;
        bool live = liveCancel != null, listening = flow != null, hasDraft = draftSpeech.Length > 0;
        bool missingModel = ConsumerMode && !live && !ModelReady;
        bool canCompose = (target != null || ConsumerMode) && !missingModel;
        string engine = live ? "实时" : R("Model").IsChecked == true ? "模型" : "本地";
        talkTitle.Text = target == null ? "协作" :
            ConsumerMode ? target.ToString() : engine + " · " + target;
        talkTitle.ToolTip = talkTitle.Text;
        talkHeading.Text = CompanionHeading(target != null || ConsumerMode, missingModel, live);
        ShowTalkControl(talkOpen, ConsumerMode || target != null || InSheet);
        talkPick.IsEnabled = !InSheet && !working && !selecting;
        ShowTalkControl(talkPick, !ConsumerMode && target == null && talkPick.IsEnabled);
        talkModelSetup.IsEnabled = !InSheet && !working && !selecting;
        ShowTalkControl(talkModelSetup, missingModel && talkModelSetup.IsEnabled);
        ShowTalkControl(talkComposer, canCompose);
        ShowTalkControl(talkPrompt, !listening && !hasDraft || phrase.Text.Length > 0);
        ShowTalkControl(talkPlaceholder, phrase.Text.Length == 0);
        talkPlaceholder.Text = live ? "输入指令或补充说明…" : "输入指令…";
        bool stoppingSpeech = listening && talkInterruption.HasValue;
        ShowTalkControl(talkSpeech, listening && !stoppingSpeech || hasDraft && talkChoice?.Showing != true);
        if (!listening || stoppingSpeech)
            talkSpeech.Text = draftSpeech;
        ShowTalkControl(draftActions, !listening && hasDraft);

        bool micReserved = liveMicReserved || liveMicPreparation != null;
        bool canFinish = listening && talkInterruption == null && (talkPreparing || flow.IsListening);
        talkMic.Content = live ? micReserved ? "停止收音" : "语音直传" :
            listening ? talkPreparing ? "取消启动" : "结束说话" : working ? "改口说话" :
            ConsumerMode ? "说话" : "连续说话";
        string micHelp = TalkMicHelp(live, micReserved, listening);
        AutomationProperties.SetHelpText(talkMic, micHelp);
        talkMic.ToolTip = micHelp;
        talkMic.IsEnabled = !liveReviewing && (canFinish || micReserved ||
            !listening && canCompose && !Muted && !hasDraft && voiceCancel == null &&
            !selecting && !installingVoice && (!InSheet || !ConsumerMode && working) && (!live || realtimeMicAllowed && NewLiveTurn));
        ShowTalkControl(talkMic, canCompose && !InSheet || talkMic.IsEnabled);
        talkMute.Content = Muted ? "恢复收音" : "静音";
        talkMute.IsEnabled = tray != null && !practiceOnly;
        ShowTalkControl(talkMute, target != null && talkMute.IsEnabled &&
            (live || !ConsumerMode && !InSheet || Muted && canCompose));
        talkLink.Content = live ? "断开连接" : ConsumerMode ? "共享窗口" : "实时连接";
        talkLink.IsEnabled = live || target != null && !listening && !working && !InSheet && !selecting && !hasDraft && voiceCancel == null;
        ShowTalkControl(talkLink, talkLink.IsEnabled && (!live || !ConsumerMode));

        ShowTalkControl(talkUsage, live);
        ShowTalkControl(talkSharing, live);
        if (live)
            talkSharing.Text = livePictureAllowed ? liveAudioPicture ? "获准分享窗口画面，语音可附图。" :
                "获准分享所选窗口的画面。" : "本次连接不分享画面。";

        phrase.IsReadOnly = listening || voiceCancel != null || InSheet;
        bool canStop = working || live || liveAuthorizing || listening || drawing != null ||
            voiceCancel != null || talkReplay != null || talkChoice?.Showing == true;
        talkStop.Content = ConsumerMode && live ? "断开实时协作" :
            ConsumerMode && InSheet ? TalkAccessReview ? "取消授权" : "取消确认" : "停止";
        talkStop.IsEnabled = canStop;
        RefreshTalkActions();
        RefreshCompanionContext();
        if (ConsumerMode)
        {
            ShowTalkControl(continueTalk, false);
            ShowTalkControl(previousTalk, false);
            talkStop.IsEnabled = canStop;
        }
        ShowTalkControl(talkStop, talkStop.IsEnabled);
        RefreshTalkFeedback(listening, live);
        RecoverTalkFocus(win, focused);
    }

    string TalkMicHelp(bool live, bool micReserved, bool listening)
    {
        if (live) return micReserved ? "按 F8 停止收音。" : "按 F8 开始语音直传。";
        if (listening && talkPreparing) return "按 F8 取消启动听写。";
        if (listening) return "按 F8 结束听写，转写文字留在草稿中。";
        if (ConsumerMode && !working)
        {
            var route = SpeechRoute.Select(prefs.Options(), prefs.LocalSpeechOnly);
            return route == null ? "按 F8 开始持续对话。本机转写，文字交给所选模型。" :
                "按 F8 开始持续对话。音频会发送至 " + route.Label + "，可能计费。";
        }
        const string draft = "在本机转写为草稿，按 F8 开始或结束听写。";
        return prefs.Voice == StreamingVoice.Language ? draft + VoiceWarmthText(StreamingVoice.ModelState) : draft;
    }

    string CompanionHeading(bool hasTarget, bool missingModel, bool live)
    {
        if (!hasTarget)
            return "选择要协作的窗口";
        if (ConsumerMode && InSheet && (working || liveAuthorizing))
            return TalkAccessReview ? "核对访问范围" : "确认下一步";
        if (missingModel)
            return "先设置一个模型";
        if (live)
            return liveReady ? "实时协作" : "正在连接";
        if (flow != null)
        {
            if (talkInterruption.HasValue)
                return "正在停止听写";
            if (talkPreparing)
                return "正在准备听写";
            return flow.IsListening ? "正在听写" : "正在整理听写";
        }
        if (draftSpeech.Length > 0)
            return "核对听写文字";
        return working ? "正在处理要求" : "想做什么？";
    }

    void RecoverTalkFocus(Window win, Control previous)
    {
        if (previous == null || Window.GetWindow(previous) != win || previous.IsVisible && previous.IsEnabled)
            return;
        win.Dispatcher.BeginInvoke((Action)(() =>
        {
            if (companion != win || !win.IsActive ||
                Keyboard.FocusedElement is Control currentFocus && currentFocus != win && currentFocus.IsVisible && currentFocus.IsEnabled)
                return;
            if (talkReview.IsVisible)
                talkReview.Focus();
            else if (draftActions.IsVisible)
                ((Button)draftActions.Children[0]).Focus();
            else if (!phrase.IsVisible && talkMic.IsVisible)
                talkMic.Focus();
            else if (phrase.IsReadOnly && talkStop.IsVisible)
                talkStop.Focus();
            else
                FocusTalkInput();
        }), DispatcherPriority.Input);
    }

    void RefreshTalkActions()
    {
        if (companion == null || talkRehearse == null)
            return;
        string text = phrase.Text.Trim();
        bool live = liveCancel != null, hasTarget = picker.SelectedItem is Target;
        bool liveGuideOnly = live && (Guided || this.live?.GuidanceOnly == true);
        bool canSubmit = (hasTarget || ConsumerMode) && flow == null && draftSpeech.Length == 0 && voiceCancel == null && !selecting &&
            (live ? NewLiveTurn : ConsumerMode ? ModelReady && !InSheet : !InSheet || working);
        talkHintButton.Content = live ? "补充说明" : "指给我看";
        if (!live)
            talkHintButton.ToolTip = null;
        talkAct.Content = live ? "发送指令" : working ? "改方向" : ConsumerMode ? "执行" : "帮我做";
        AutomationProperties.SetHelpText(talkAct, live || working ? "" : "Ctrl + Enter 提交。");
        talkAct.IsEnabled = canSubmit && (!ConsumerMode || text.Length > 0);
        talkHintButton.IsEnabled = canSubmit && text.Length > 0;
        RefreshLiveControls();
        ShowTalkControl(talkHintButton, (ConsumerMode ? canSubmit : talkHintButton.IsEnabled) && (live || !working));
        bool showExecute = canSubmit && (ConsumerMode || text.Length > 0);
        ShowTalkControl(talkAct, showExecute);
        bool showTools = talkLink.Visibility == Visibility.Visible || talkMute.Visibility == Visibility.Visible ||
            ConsumerMode && talkHintButton.Visibility == Visibility.Visible;
        ShowTalkControl(ConsumerMode ? (UIElement)talkTools : talkConnection, showTools);
        if (talkTools.Visibility == Visibility.Collapsed)
            talkTools.IsExpanded = false;

        bool reviewInMain = InSheet && (!ConsumerMode || working || liveAuthorizing);
        talkReview.Content = live ? "核对建议" : ConsumerMode && InSheet && TalkAccessReview ? "查看授权" :
            InSheet ? "去确认" : "主面板";
        talkReview.IsEnabled = live ? !liveGuideOnly && liveSuggestion != null && !InSheet : flow == null;
        ShowTalkControl(talkReview, talkReview.IsEnabled && (live || reviewInMain) && (hasTarget || live));

        ShowTalkControl(liveCalloutLink, liveCalloutLink.IsEnabled);
        ShowTalkControl(pauseLink, pauseLink.IsEnabled);
        ShowTalkControl(followLink, liveReady && liveFollowAllowed && (followLink.IsEnabled || liveFollowing));
        ShowTalkControl(talkLiveOptions, liveReady && refreshLink.IsEnabled);
        if (talkLiveOptions.Visibility == Visibility.Collapsed)
            talkLiveOptions.IsExpanded = false;

        RefreshTalkRehearsal();
        bool layoutReview = talkReview.Visibility == Visibility.Visible;
        bool rehearsal = talkRehearse.IsEnabled;
        bool guidePrimary = !ConsumerMode && !live && text.Length > 0 && talkHintButton.Visibility == Visibility.Visible &&
            (Guided || LocalGuide.Parse(text).Status == LocalGuide.Status.Parsed);
        bool actPrimary = showExecute && talkAct.IsEnabled && !layoutReview && !guidePrimary && !rehearsal;
        StyleTalkAction(talkReview, layoutReview);
        StyleTalkAction(talkRehearse, rehearsal && !layoutReview && !guidePrimary);
        StyleTalkAction(talkHintButton, guidePrimary && !layoutReview);
        StyleTalkAction(talkAct, actPrimary);
        StyleTalkAction(talkMic, flow != null || liveMicReserved || liveMicPreparation != null ||
            !layoutReview && !guidePrimary && !actPrimary && !rehearsal);
    }

    void RefreshTalkRehearsal()
    {
        if (companion == null || talkRehearse == null)
            return;
        bool legacy = !ConsumerMode && liveCancel == null && picker.SelectedItem is Target;
        ShowTalkControl(talkRunNotice, legacy && Is("Dry") && !working);
        talkRunNotice.Text = legacy
            ? "「帮我做」和 Ctrl + Enter 会请求确认实际操作，即使主面板已勾选「仅演练」。"
            : "";
        ShowTalkControl(talkRehearse, legacy && Is("Dry") && R("Local").IsChecked == true && !Guided &&
            !InSheet && !working && draftSpeech.Length == 0);
        string problem = TalkRehearsalProblem(phrase.Text.Trim());
        talkRehearse.IsEnabled = problem == null;
        talkRehearse.ToolTip = problem ?? "检查草稿中的步骤，保留输入文字。";
    }

    enum TalkFeedbackState { Unset, None, Waiting, Recording, Approval, Result, Connected, Issue }
    TalkFeedbackState talkFeedbackState;
    const string TalkDraftAdded = "已加入输入框，可继续编辑。";
    bool TalkAccessReview => liveAuthorizing || T("SheetTitle").Text.StartsWith("允许", StringComparison.Ordinal);

    void RefreshTalkFeedback(bool listening, bool live)
    {
        bool localRecording = listening && flow.IsListening && talkInterruption == null;
        var liveAudio = liveReady ? this.live.Read() : null;
        bool liveRecording = liveAudio?.MicActive == true;
        bool recordingNow = localRecording || liveRecording;
        bool approval = InSheet && (working || liveAuthorizing);
        string status = T("State").Text;
        if (ConsumerMode && !statusProblem)
        {
            if (approval)
                status = TalkAccessReview ? "请在主面板核对本次授权。" : "请在主面板确认接下来的操作。";
            else if (listening && talkInterruption.HasValue)
                status = "本轮文字已丢弃，正在释放收音。";
        }
        bool showStatus = statusProblem || !string.IsNullOrWhiteSpace(status) && status != "就绪";
        ShowTalkControl(talkStatus, showStatus);
        if (talkStatus.Text != status)
        {
            talkStatus.Text = status;
            if (showStatus && companion?.IsVisible == true)
                UIElementAutomationPeer.CreatePeerForElement(talkStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        bool targetReady = !live && picker.SelectedItem is Target && (!ConsumerMode || ModelReady);
        talkHint.Text = live ? (livePaused && !liveLimitReached ? liveHalfPending ? "核对后可继续，收音需重新开启。" :
            "草稿已保留。继续后可重新开启收音。" : "") :
            localRecording ? "结束说话会保留转写，停止会丢弃本轮。" :
            !targetReady || InSheet || listening ? "" :
            working ? "可输入新要求改方向。请核对已送达的动作。" :
            followPoint != null && followRevision == revision ? followPoint.Hint :
            Muted ? "麦克风已静音，可以恢复收音或继续输入。" :
            ConsumerMode && (status == "任务已取消。" || status == "已取消。")
                ? "可以修改要求后再提交。" : "";
        ShowTalkControl(talkHint, talkHint.Text.Length > 0);
        bool showFeedback = showStatus || talkHint.Text.Length > 0 || recordingNow;
        ShowTalkControl(talkFeedback, showFeedback);
        ShowTalkControl(talkVoiceSurface, showFeedback || talkSpeech.Visibility == Visibility.Visible);
        talkVoiceSurface.Padding = new Thickness(10, 8, 13, 8);

        var remote = liveAudio?.Status;
        bool liveWaiting = remote is LiveSession.State.Observing or LiveSession.State.Listening or
            LiveSession.State.Waiting or LiveSession.State.Responding or LiveSession.State.Applying;
        var phase = recordingNow ? TalkFeedbackState.Recording :
            statusProblem || remote == LiveSession.State.Failed ? TalkFeedbackState.Issue :
            approval || remote is LiveSession.State.NeedsReview or LiveSession.State.Reviewing ? TalkFeedbackState.Approval :
            listening || working && !liveReady || liveWaiting ? TalkFeedbackState.Waiting :
            liveReady ? TalkFeedbackState.Connected :
            draftSpeech.Length > 0 || status == TalkDraftAdded || reply.Text.Length > 0 && !working ? TalkFeedbackState.Result :
            TalkFeedbackState.None;
        bool visible = companion?.IsVisible == true;
        ShowTalkControl(talkFeedbackPlate, !recordingNow);
        ShowTalkControl(talkMeter, recordingNow);
        if (!visible || !recordingNow)
            talkMeter.SetLevel(0, false);
        else if (liveRecording)
            talkMeter.SetLevel(liveAudio.MicLevelPercent, motion);
        else if (!motion)
            talkMeter.SetLevel(talkMeter.Level, false);

        if (phase == talkFeedbackState)
        {
            if (!motion)
                talkFeedbackGlyph.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }
        talkFeedbackState = phase;
        string icon = phase switch
        {
            TalkFeedbackState.Waiting => "M12.5,8 A4.5,4.5 0 1 1 8,3.5",
            TalkFeedbackState.Approval => "M4,7 L12,7 L12,13 L4,13 Z M6,7 L6,5 A2,2 0 0 1 10,5 L10,7",
            TalkFeedbackState.Result => "M3.5,8 L6.5,11 L12.5,5",
            TalkFeedbackState.Connected => "M2,8 C4.7,5 11.3,5 14,8 M4.5,10 C6,8.4 10,8.4 11.5,10 M7,12 C7.6,11.5 8.4,11.5 9,12",
            TalkFeedbackState.Issue => "M8,4 L8,9 M8,11.8 L8,12.2",
            _ => "M8,4 L8,4.5 M8,7 L8,12"
        };
        talkFeedbackGlyph.Data = Geometry.Parse(icon);
        if (!visible || !motion || phase == TalkFeedbackState.Recording || phase == TalkFeedbackState.None)
        {
            talkFeedbackGlyph.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }
        double from = talkFeedbackGlyph.Opacity < .99 ? talkFeedbackGlyph.Opacity : .76;
        talkFeedbackGlyph.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(145))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    void StopTalkVisuals()
    {
        talkFeedbackState = TalkFeedbackState.Unset;
        talkFeedbackGlyph?.BeginAnimation(UIElement.OpacityProperty, null);
        talkMeter?.SetLevel(0, false);
        talkArc?.Emphasize(talkTools?.IsExpanded == true, false);
    }

    sealed class CompanionMeter : FrameworkElement
    {
        static readonly Geometry[] arcs =
        {
            ReadArc("M14,15 C12.4,16.6 12.4,19.4 14,21 M22,15 C23.6,16.6 23.6,19.4 22,21"),
            ReadArc("M10,12 C7,15 7,21 10,24 M26,12 C29,15 29,21 26,24"),
            ReadArc("M6,9 C1.5,13 1.5,23 6,27 M30,9 C34.5,13 34.5,23 30,27")
        };
        public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
            "Stroke", typeof(Brush), typeof(CompanionMeter), new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
            "Level", typeof(double), typeof(CompanionMeter), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        double nextLevel;
        internal double Level => (double)GetValue(LevelProperty);

        static Geometry ReadArc(string data)
        {
            var geometry = Geometry.Parse(data);
            geometry.Freeze();
            return geometry;
        }

        internal void SetLevel(double percent, bool animate)
        {
            double next = Math.Max(0, Math.Min(100, percent));
            if (animate && next == nextLevel)
                return;
            double from = Level;
            nextLevel = next;
            SetValue(LevelProperty, next);
            if (!animate || from == next)
                BeginAnimation(LevelProperty, null);
            else
                BeginAnimation(LevelProperty, new DoubleAnimation(from, next, TimeSpan.FromMilliseconds(90))
                {
                    FillBehavior = FillBehavior.Stop,
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                }, HandoffBehavior.SnapshotAndReplace);
        }

        protected override void OnRender(DrawingContext context)
        {
            base.OnRender(context);
            var stroke = (Brush)GetValue(StrokeProperty);
            var pen = new Pen(stroke, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            context.DrawEllipse(stroke, null, new Point(18, 18), 2, 2);
            for (int index = 0; index < arcs.Length; index++)
            {
                double intensity = Math.Max(0, Math.Min(1, (Level - index * 28) / 35));
                context.PushOpacity(.3 + intensity * .7);
                context.DrawGeometry(null, pen, arcs[index]);
                context.Pop();
            }
        }
    }

    string TalkRehearsalProblem(string text)
    {
        if (ConsumerMode)
            return "当前协作使用模型处理自然语言。";
        if (liveCancel != null || liveAuthorizing)
            return "实时协作中无法演练草稿。";
        if (R("Local").IsChecked != true || Guided)
            return "请在主面板选择「本地指令」及后台、自动或前台模式。";
        if (!Is("Dry"))
            return "请在主面板勾选「仅演练」。";
        if (working || InSheet || selecting || flow != null || voiceCancel != null || talkReplay != null)
            return "请先结束当前任务、确认或听写。";
        if (picker.SelectedItem is not Target)
            return "请先在主面板选择目标窗口。";
        if (draftSpeech.Length != 0 || PendingSpeech(phrase).Count != 0)
            return "请先核对听写草稿，写明准确的控件名称或编号。";
        if (text.Length == 0)
            return "请先输入要演练的指令。";
        if (FollowPoint.Parse(text) != FollowPoint.Request.None)
            return "演练时请直接写明控件名称或编号。";
        return null;
    }
    async Task RehearseTalk()
    {
        if (companion?.IsVisible != true)
            return;
        var text = phrase.Text.Trim();
        if (TalkRehearsalProblem(text) != null || picker.SelectedItem is not Target target)
            return;
        if (Spoken.TryConvert(text, out var script))
            text = script;
        // With no explicit companion guidance choice, Local uses the main panel's Dry setting.
        await RunTalkTask(target, text, null, local: true);
    }
    void KeepSpeech()
    {
        if (flow != null || draftSpeech.Length == 0)
            return;
        string next = (phrase.Text.Length == 0 ? "" : phrase.Text.TrimEnd() + Environment.NewLine) + draftSpeech;
        if (next.Length > phrase.MaxLength)
        {
            Status("输入过长，请先缩短现有文字。", true);
            return;
        }
        phrase.Text = next;
        bool needsReview = talkDraftNeedsReview;
        if (needsReview)
            HoldSpeech(phrase, draftSpeech);
        phrase.CaretIndex = next.Length;
        draftSpeech = "";
        talkDraftNeedsReview = false;
        Status(needsReview ? UnclearSpeech : TalkDraftAdded, needsReview);
        phrase.Focus();
    }
    async Task TalkOrListen()
    {
        if (flow != null)
        {
            if (talkPreparing)
            {
                InterruptTalk(VoiceFlowEnd.Cancelled);
                Status("已取消启动听写。释放后可重试，也可直接输入。");
            }
            else if (flow.IsListening)
            {
                flow.Finish();
                Status("正在结束听写，等待最后一句转写。");
            }
            return;
        }
        if (liveCancel != null)
        {
            ToggleRealtimeMic();
            return;
        }
        if (ConsumerMode && (!ModelReady || InSheet))
            return;
        if (recording != null || Muted || voiceCancel != null || installingVoice || (!working && InSheet) || selecting || draftSpeech.Length != 0)
        {
            Status("请结束其他听写、取消静音或处理当前草稿。", true);
            return;
        }
        if (ConsumerMode && !working && companion?.IsVisible == true)
        {
            if (!practiceOnly) RevealPanel();
            OfferListening();
            return;
        }
        if (picker.SelectedItem is not Target target || companion?.IsVisible != true)
            return;
        if (working)
            Stop("已停止旧任务。请说出新的要求。");
        ClearSpeechChoices();
        VoiceFlow recognizer;
        try { recognizer = FlowFactory(); }
        catch (Exception)
        {
            Status(TalkEndMessage(VoiceFlowEnd.Failed), true);
            return;
        }
        using var currentFlow = flow = recognizer;
        talkInterruption = null;
        talkPreparing = true;
        recording = this;
        bool keepFollow = followPoint != null && followRevision == revision;
        var id = ++revision;
        if (keepFollow)
            followRevision = id;
        bool localMode = !ConsumerMode && R("Local").IsChecked == true;
        var speechScope = localMode ? SpeechContext() : null;
        var evidence = localMode ? new PilotVoice.FinalEvidence() : null;
        IReadOnlyList<string> alternatives = null;
        long speechVersion = speechChoiceVersion;
        ContextSpeech.Assessment speechAssessment = null;
        bool Current() => id == revision && flow == currentFlow && picker.SelectedItem == target && !Muted && companion?.IsVisible == true;
        ClearDrawing();
        EndRegion();
        Busy(true);
        B("Stop").Content = "取消语音协作";
        using var entry = Ledger.Shared.BeginTask(ActivityJournal.TaskKind.VoiceCommand);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var meter = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
        string heard = "", hint = "";
        using var lead = localMode && prefs.VoicePreview && SpeechPolicy()
            ? new SpeechPreview(this, () => Current() && talkInterruption == null && currentFlow.IsListening, value => hint = value)
            : null;
        meter.Tick += (s, e) =>
        {
            if (id != revision || currentFlow != flow || talkInterruption.HasValue)
                return;
            var level = currentFlow.Meter.TakePeak();
            if (currentFlow.IsListening && !talkInterruption.HasValue)
                talkMeter.SetLevel(level, motion);
            string time = watch.Elapsed.ToString(@"mm\:ss");
            string meterLine = ConsumerMode ? time + " · 音量 " + level + "%" :
                "本机听写    " + time + " / 00:45     " + level + "%";
            talkSpeech.Text = meterLine + "\n" + heard +
                (currentFlow.IsListening && hint.Length > 0 ? "\n" + hint : "");
        };
        meter.Start();
        talkSpeech.Text = "";
        Status("正在启动本机听写。");
        string replayText = null;
        try
        {
            await QuietForInputAsync();
            if (!Current())
                return;
            talkPreparing = false;
            var transcription = talkInterruption.HasValue ? null : currentFlow.StartAsync(prefs.Voice, draft =>
            {
                if (W.Dispatcher.HasShutdownStarted)
                    return;
                W.Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (!Current() || talkInterruption.HasValue || !currentFlow.IsCurrent(draft))
                        return;
                    heard = string.Join("  ", draft.Segments);
                    if (heard.Length > 152)
                        heard = "…" + heard.Substring(heard.Length - 151);
                    hint = "";
                    lead?.Feed(draft, () => currentFlow.IsCurrent(draft));
                }));
            }, evidence);
            if (transcription != null)
                Status(ConsumerMode ? "正在本机转写。文字会留在草稿中。" : "正在本机听写，语音只进入待确认草稿。");
            var result = transcription == null ? null : await transcription;
            if (!Current())
                return;
            var end = talkInterruption ?? result.End;
            var segments = talkInterruption.HasValue ? Array.Empty<string>() : result.Segments;
            bool ok = end != VoiceFlowEnd.Failed && end != VoiceFlowEnd.FinishTimedOut && segments.Count > 0;
            Ledger.Record(entry, ActivityJournal.PhaseKind.Voice, watch, ok);
            entry.Complete(ok);
            string raw = string.Join(Environment.NewLine, segments);
            bool final = end == VoiceFlowEnd.Finished || end == VoiceFlowEnd.EndOfInput;
            if (localMode && final && segments.Count == 1 && speechScope == null && lead != null)
                speechScope = CreateSpeechScope(await lead.ForFinal(), true, id);
            if (!Current() || talkInterruption.HasValue && segments.Count > 0)
                return;
            draftSpeech = raw;
            if (localMode && draftSpeech.Length > 0)
            {
                evidence.TryGetSingle(draftSpeech, out alternatives);
                var follow = FollowPoint.Parse(draftSpeech);
                if (follow != FollowPoint.Request.None)
                {
                    // 指代词沿用引导时的身份，听写候选不把它改写成别的控件名称。
                    if (follow == FollowPoint.Request.Unclear || !final || segments.Count != 1 ||
                        evidence.Unusable || alternatives.Count != 0)
                        speechAssessment = new ContextSpeech.Assessment(ContextSpeech.Outcome.Ambiguous);
                }
                else if (final && segments.Count == 1 && !evidence.Unusable &&
                    CanShowSpeechChoice(companion, speechScope, speechVersion, id) && speechScope != null)
                    speechAssessment = speechScope.Context.Assess(draftSpeech, alternatives, speechScope.Preview);
                else if ((evidence.Unusable || !final || segments.Count > 1 || lead != null || speechScope != null) &&
                    SpeechHasChanges(draftSpeech) || ContextSpeech.UnverifiedOriginal(draftSpeech, alternatives) && segments.Count == 1)
                    speechAssessment = new ContextSpeech.Assessment(ContextSpeech.Outcome.Ambiguous);
            }
            talkDraftNeedsReview = speechAssessment?.KeepsOriginal == true;
            if (end == VoiceFlowEnd.Replay)
                replayText = result.ReplayText;
            Status(TalkEndMessage(end, result == null), end == VoiceFlowEnd.Failed || end == VoiceFlowEnd.FinishTimedOut);
        }
        catch (Exception) { if (id == revision) Status(TalkEndMessage(VoiceFlowEnd.Failed), true); }
        finally
        {
            meter.Stop();
            lead?.Dispose();
            talkPreparing = false;
            talkInterruption = null;
            if (flow == currentFlow)
                flow = null;
            if (recording == this)
                recording = null;
            if (id == revision)
                Busy(false);
            if (!working && !MoreWork && room == null && liveCancel == null && drawing == null)
                poll.Stop();
            RefreshCompanion();
        }
        ShowTalkSpeechChoice(speechScope, speechAssessment, draftSpeech, alternatives, speechVersion, id);
        if (id == revision && recording == null && companion?.IsVisible == true && !string.IsNullOrWhiteSpace(replayText))
        {
            var replay = talkReplay = speaker.ReadSelectionAsync(replayText, NarrationSelectionSource.LocalReadAction,
                NarrationPrivacy.ReviewedNonSensitive, SpeechOutput);
            RefreshCompanion();
            try
            {
                await replay;
            }
            finally
            {
                if (talkReplay == replay)
                    talkReplay = null;
                RefreshCompanion();
            }
        }
    }
    string TalkEndMessage(VoiceFlowEnd end, bool cancelledBeforeStart = false)
    {
        bool hasDraft = draftSpeech.Length > 0;
        string recover = hasDraft ? "请核对已转写的片段，可加入输入框或丢弃后重说。" : "可重新听写或直接输入。";
        switch (end)
        {
            case VoiceFlowEnd.Deactivated: return "已离开浮窗，本轮听写已丢弃。可返回浮窗重新听写。";
            case VoiceFlowEnd.Cancelled:
                return (cancelledBeforeStart ? "已取消启动听写。" : "已取消本轮听写。") + "可重新听写或直接输入。";
            case VoiceFlowEnd.Stopped: return "已停止听写。" + recover;
            case VoiceFlowEnd.FinishTimedOut: return "最后一句转写超时。" + recover;
            case VoiceFlowEnd.Failed:
                string check = prefs.Voice == StreamingVoice.Language ? "请检查增强语音包，或在设置中改用 Windows 听写。" :
                    "请检查本机听写语言、麦克风权限和占用情况。";
                return "语音识别失败。" + recover + "\n" + check;
            default:
                return talkDraftNeedsReview ? UnclearSpeech :
                    hasDraft ? "已听完。核对后点击「加入输入框」。" : "没有听到可用的文字。" + recover;
        }
    }
    async Task SubmitTalk(bool guide)
    {
        if (companion?.IsVisible != true || flow != null || draftSpeech.Length > 0 || mcp || voiceCancel != null || selecting)
            return;
        var text = phrase.Text.Trim();
        var follow = FollowPoint.Parse(text);
        if (liveCancel != null)
        {
            if (follow == FollowPoint.Request.None || guide && liveReady && live.TextDirection != null)
                await SendLive(text, guide);
            else
                Status("实时指令请写明控件名称。可用「补充说明」续接本轮文字，或用「核对建议」查看可执行的建议。", true);
            return;
        }
        if (ConsumerMode)
        {
            if (!ModelReady || InSheet || !CanSubmitSpeech(phrase))
                return;
            if (text.Length == 0)
            {
                phrase.Focus();
                return;
            }
            if (working)
            {
                Stop("已打断，保留新要求。请先核对已送达的动作，再提交。");
                return;
            }
            if (AutomaticContext)
            {
                await DirectRequest(phrase, pointOnly: guide);
                return;
            }
            if (picker.SelectedItem is Target selected)
            {
                R("Model").IsChecked = true;
                await RunTalkTask(selected, text, guide, local: false);
            }
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            phrase.Focus();
            Status("请先输入或说出指令。");
            return;
        }
        if (!CanSubmitSpeech(phrase))
        {
            if (follow != FollowPoint.Request.None)
                ForgetFollowPoint(FollowPoint.AskAgain);
            return;
        }
        if (working)
        {
            Stop("旧任务已停止。请先核对是否已有操作送达。");
            Status("已打断，保留新要求。请先确认现状，再点「帮我做」或「指给我看」。");
            return;
        }
        if (InSheet)
            return;
        // A reviewed model continuation refers to prior user text, never to a stored local control.
        // BeginCompanionTurn rechecks scope, provenance and expiry before requesting read consent.
        bool modelContinuation = CanChooseContinuation && companionContext.Armed;
        if (!ConsumerMode && follow != FollowPoint.Request.None && !modelContinuation)
        {
            if (follow == FollowPoint.Request.Unclear)
            {
                ForgetFollowPoint(FollowPoint.AskAgain);
                Status("这句话可能包含否定、多个动作或不明确的位置。请用完整按钮名称重新指定。", true);
            }
            else if (R("Local").IsChecked != true)
                Status("当前模式无法沿用本机标记。请明确指定控件，或在模型模式中先选「继续上次」。", true);
            else
                await FollowControl(picker.SelectedItem as Target, text, guide);
            return;
        }
        if (picker.SelectedItem is not Target target)
            return;
        if (ToneCommand(text))
        {
            phrase.Clear();
            return;
        }
        if (LocalGuide.Parse(text).Intent == LocalGuide.Intent.ClearMarks)
        {
            ClearMarks();
            phrase.Clear();
            return;
        }
        bool local = R("Local").IsChecked == true;
        if (local && !guide && Spoken.TryConvert(text, out var script))
            text = script;
        await RunTalkTask(target, text, guide, local);
    }
    async Task RunTalkTask(Target target, string text, bool? guide, bool local)
    {
        if (ConsumerMode && (!ModelReady || local || !guide.HasValue || R("Model").IsChecked != true))
            return;
        if (text.Length > input.MaxLength)
        {
            Status("指令过长。", true);
            return;
        }
        reply.Clear();
        var window = companion;
        var turn = local ? null : BeginCompanionTurn(target, text);
        if (!local && turn == null)
            return;
        var run = Local(false, false, text, guide, turn, local && guide == false ? phrase : null);
        var id = revision;
        await run;
        if (companion == window && revision == id && picker.SelectedItem == target && liveCancel == null && !working && !statusProblem)
        {
            if (local && guide == true && followPoint != null && followRevision == id && phrase.Text.Trim() == text)
                phrase.Clear();
            if (ConsumerMode && hasAnswer)
            {
                reply.Text = Get<TextBox>("AnswerText").Text;
                if (phrase.Text.Trim() == text) phrase.Clear();
            }
            else if (log.Text.Length > 0)
                reply.Text = log.Text.Length > 1000 ? "…" + log.Text.Substring(log.Text.Length - 999) : log.Text;
        }
    }
    async Task FollowControl(Target target, string text, bool guide)
    {
        var point = followPoint;
        if (target == null || point == null || followRevision != revision)
        {
            Status(point == null ? followProblem : "刚才的引导已结束。" + FollowPoint.AskAgain, true);
            return;
        }
        bool? desired = FollowPoint.Desired(FollowPoint.Parse(text));
        if (point.IsSwitch != desired.HasValue)
        {
            Status(point.IsSwitch ? "请明确说打开它或关闭它。不会按猜测切换。" : "刚才指示的是按钮。请明确指定要切换的控件。", true);
            return;
        }
        if (!guide)
            ForgetFollowPoint("刚才的位置已用于一次核对。" + FollowPoint.AskAgain);
        activeFollow = point;
        try
        {
            await ReadTool(target, "正在核对刚才的位置", async (scope, id, ct) =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(point.Remaining(followNow()));
                var token = deadline.Token;
                try
                {
                    // A follow-up action reserves this window through review and readback.
                    // Keep the original deadline active while waiting for another run.
                    using var turn = guide ? null : await WindowQueue.Enter(target, note => Status(note), token);
                    CheckGuide(id, target, token);
                    var frame = await scope.Read(false, false, token, false);
                    CheckGuide(id, target, token);
                    var item = point.Revalidate(frame.View, followNow());
                    Present(frame);
                    if (guide)
                    {
                        await ShowGuide(id, frame, item, null, "#" + item.id + "   " + item.name, token);
                        CheckGuide(id, target, token);
                        followRevision = id;
                        if (phrase.Text.Trim() == text)
                            phrase.Clear();
                        return;
                    }
                    Mark(frame, item, null);
                    if (desired.HasValue && item.checkState == desired)
                    {
                        if (phrase.Text.Trim() == text)
                            phrase.Clear();
                        Status(desired.Value ? "当前已勾选，无需操作。" : "当前未勾选，无需操作。");
                        return;
                    }
                    var result = await scope.Act(frame, new Step { id = item.id, op = point.IsSwitch ? "toggle" : "press" }, null, false,
                        review =>
                        {
                            review.Message += "\n\n刚才指示的位置    左 " + Math.Round(item.bounds.Left) + "    上 " + Math.Round(item.bounds.Top);
                            return W.Dispatcher.InvokeAsync(() => Confirm(scope, review, token)).Task.Unwrap();
                        },
                        token, false, false, view => point.RevalidateForDispatch(view, followNow()), desired);
                    CheckGuide(id, target, ct);
                    Present(result);
                    ResetGuideBindings();
                    if (phrase.Text.Trim() == text)
                        phrase.Clear();
                    Status(desired.HasValue ? (desired.Value ? "已读回复选框，当前已勾选。" : "已读回复选框，当前未勾选。") : "已完成所选操作并重新读取窗口。");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
                {
                    throw new InvalidOperationException(scope.StopWarning ?? FollowPoint.Expired);
                }
            }, guide ? ActivityJournal.TaskKind.Read : ActivityJournal.TaskKind.Control);
        }
        finally
        {
            if (activeFollow == point)
                activeFollow = null;
        }
    }
}
