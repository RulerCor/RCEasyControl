using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

sealed partial class PanelUI
{
    LessonPresenter lesson;
    internal Func<IntPtr, CancellationToken, Task<IPickedSurface>> LessonPicker = PickedSurface.PickAsync;

    void OpenLesson()
    {
        if (!CanvasReady || lesson != null || !W.IsVisible || voiceCancel != null || liveAuthorizing)
            return;
        CancelGuideWork("正在打开只读讲解。");
        ClearMarks();
        EndRegion();
        HideCompanion();
        RefreshPreferences();
        long id = ++revision;
        var dialog = new LessonPresenter(this);
        lesson = dialog;
        Status("桌面讲解仅供查看，按 Esc 结束。");
        Busy(true);
        try
        {
            dialog.Host.ShowDialog();
        }
        finally
        {
            dialog.End();
            if (lesson == dialog)
                lesson = null;
            if (revision == id)
            {
                Busy(false);
                Status(dialog.Final);
            }
        }
    }

    // This UI is deliberately separate from selected-window action sessions.
    // The picker is never entered on launch, by the model or by an MCP request.
    internal sealed partial class LessonPresenter
    {
        internal readonly Window Host;
        readonly PanelUI panel;
        readonly Grid viewport;
        readonly Image shot;
        readonly Canvas marks;
        readonly TextBox question;
        readonly DispatcherTimer tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        readonly Stopwatch clock = new Stopwatch();
        readonly CancellationTokenSource exit = new CancellationTokenSource();
        readonly HashSet<UIElement> transitions = new HashSet<UIElement>();
        readonly IntPtr owner;
        int remainingSeconds = -1;
        bool finishing;
        IPickedSurface source;
        BitmapSource latest, shown, review;
        Int32Rect selected;
        Point? start, marker;
        volatile bool ended;
        bool reading, guarded, closing, stacked;
        long generation;
        CancellationTokenSource listening;
        PilotVoice voice;
        internal string Final { get; private set; } = "桌面讲解已结束。";

        [DllImport("user32.dll")]
        static extern bool SetWindowDisplayAffinity(IntPtr window, uint mask);
        [DllImport("user32.dll")]
        static extern bool GetWindowDisplayAffinity(IntPtr window, out uint mask);
        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr h);

        internal LessonPresenter(PanelUI parent)
        {
            panel = parent;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Lesson.xaml"))
                Host = (Window)XamlReader.Load(s);
            ApplyInterfaceLanguage(Host);
            Host.Owner = parent.W;
            Host.Icon = parent.W.Icon;
            var work = SystemParameters.WorkArea;
            Host.MinWidth = Math.Min(Host.MinWidth, work.Width);
            Host.MinHeight = Math.Min(Host.MinHeight, work.Height);
            Host.Width = Math.Max(Host.MinWidth, Math.Min(Host.Width, work.Width - 20));
            Host.Height = Math.Max(Host.MinHeight, Math.Min(Host.Height, work.Height - 24));
            viewport = At<Grid>("Viewport");
            shot = At<Image>("Shot");
            marks = At<Canvas>("Marks");
            question = Box("Question");
            ApplyAppearance();
            Host.SizeChanged += (s, e) => ArrangeContent();
            Box("Address").Text = parent.liveEndpoint;
            Box("ModelName").Text = parent.liveModel;
            owner = new WindowInteropHelper(Host).EnsureHandle();
            guarded = SetWindowDisplayAffinity(owner, 0x11) && GetWindowDisplayAffinity(owner, out var mask) && mask == 0x11;
            Host.Closing += (s, e) => { closing = true; Release(); };
            Host.Closed += (s, e) => { closing = true; Release(); };
            Host.StateChanged += (s, e) => { if (Host.WindowState == WindowState.Minimized) End(); };
            Host.IsVisibleChanged += (s, e) =>
            {
                if ((bool)e.NewValue || closing)
                    return;
                Release();
                // WPF can hide an owned window without closing its modal loop.
                Host.Dispatcher.BeginInvoke((Action)End);
            };
            parent.W.StateChanged += OwnerStateChanged;
            parent.W.IsVisibleChanged += OwnerVisibilityChanged;
            Host.Deactivated += (s, e) =>
            {
                if (viewport.IsMouseCaptured)
                    viewport.ReleaseMouseCapture();
                Mute();
            };
            Host.ContentRendered += Opened;
            Host.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    if (e.IsRepeat)
                        return;
                    var choice = At<ComboBox>("ServiceChoice");
                    if (choice.IsDropDownOpen)
                    {
                        choice.IsDropDownOpen = false;
                        return;
                    }
                    if (listening != null)
                    {
                        CancelDictation();
                        return;
                    }
                    if (viewport.IsMouseCaptured)
                    {
                        viewport.ReleaseMouseCapture();
                        return;
                    }
                    if (review != null && connection == null)
                    {
                        LeaveOnline("已取消核对。尚未发送画面。");
                        FocusWhenVisible(question);
                        return;
                    }
                    End();
                    return;
                }
                if (e.Key == Key.F8 && Keyboard.Modifiers == ModifierKeys.None)
                {
                    e.Handled = true;
                    if (!e.IsRepeat && Btn("Listen").IsEnabled)
                        _ = Dictate();
                }
                else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && question.IsKeyboardFocusWithin)
                {
                    e.Handled = true;
                    if (!e.IsRepeat && Btn("Ask").IsEnabled)
                        Review();
                }
            };
            tick.Tick += Pulse;
            Btn("StopLesson").Click += (s, e) => End();
            Btn("Whole").Click += (s, e) =>
            {
                Select(Int32Rect.Empty);
                FocusWhenVisible(Btn("ReadWords"));
            };
            Btn("ReadWords").Click += async (s, e) => await Recognize();
            Btn("CloseWords").Click += (s, e) =>
            {
                ShowResult("", "");
                Note("已关闭识别结果。可以重新识别当前画面。");
                FocusWhenVisible(Btn("ReadWords"));
            };
            Btn("Listen").Click += async (s, e) => await Dictate();
            Btn("CancelListening").Click += (s, e) => CancelDictation();
            At<Grid>("Preview").SizeChanged += (s, e) =>
            {
                if (e.WidthChanged)
                    ArrangePictureActions(e.NewSize.Width);
            };
            viewport.SizeChanged += (s, e) => Draw();
            viewport.MouseLeftButtonDown += BeginBox;
            viewport.MouseMove += DragBox;
            viewport.MouseLeftButtonUp += EndBox;
            viewport.LostMouseCapture += (s, e) => { start = null; Draw(); };
            question.TextChanged += (s, e) => Refresh();
            InstallOnline();
            Flag("Follow").Checked += PreviewScopeChanged;
            Flag("Follow").Unchecked += PreviewScopeChanged;
            InstallServiceChoice();
            Box("Address").TextChanged += (s, e) => UpdateServiceSummary();
            Box("ModelName").TextChanged += (s, e) => UpdateServiceSummary();
            At<StackPanel>("Approval").IsVisibleChanged += (s, e) =>
            {
                if ((bool)e.NewValue)
                {
                    bool valid = UpdateServiceSummary();
                    if (!valid)
                        At<ComboBox>("ServiceChoice").SelectedItem = At<ComboBoxItem>("CustomService");
                    At<Expander>("ServiceSettings").IsExpanded = !valid;
                    Label("ScopeHint").Text = question.Text.Trim();
                    FocusWhenVisible(Btn("Leave"));
                }
            };
            Btn("Connect").Click += (s, e) =>
            {
                Refresh();
                if (connection != null)
                    FocusWhenVisible(Btn("Leave"));
            };
            Btn("Leave").Click += (s, e) => FocusWhenVisible(question);
            ArrangeContent();
            Refresh();
            SystemParameters.StaticPropertyChanged += SystemPreferencesChanged;
        }

        internal T At<T>(string name) where T : FrameworkElement => (T)Host.FindName(name);
        Button Btn(string n) => At<Button>(n);
        TextBlock Label(string n) => At<TextBlock>(n);
        TextBox Box(string n) => At<TextBox>(n);
        void Show(string n, bool show)
        {
            var view = At<FrameworkElement>(n);
            var next = show ? Visibility.Visible : Visibility.Collapsed;
            if (view.Visibility == next)
                return;
            view.Visibility = next;
            if (n == "WorkRail" || n == "Approval")
                ArrangeContent();
            // The ScrollViewer materializes its content on its first layout. Make the frozen
            // review and service summary available to keyboard navigation in this same action.
            if (show && n == "WorkRail")
                view.UpdateLayout();
            if (show && (n == "WorkRail" || n == "Resume"))
                Reveal(view);
        }

        void Note(string text, bool completed = false)
        {
            var notice = Label("Notice");
            text = UiText.Text(text);
            if (ended || notice.Text == text)
                return;
            notice.Text = text;
            var icon = At<Path>("NoticeGlyph");
            icon.Tag = completed ? "Completed" :
                connection != null || !guarded || reading || listening != null ? "Information" : null;
            if (Host.IsVisible)
            {
                if (completed)
                    Reveal(icon);
                Reveal(notice);
                UIElementAutomationPeer.CreatePeerForElement(notice)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }

        void FocusWhenVisible(UIElement target)
        {
            Host.Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() =>
            {
                if (!ended && Host.IsActive && target.IsVisible && target.IsEnabled)
                    target.Focus();
            }));
        }

        void PreviewScopeChanged(object sender, RoutedEventArgs e)
        {
            if (ended || review == null || connection != null)
                return;
            Refresh();
        }

        void SystemPreferencesChanged(object sender, PropertyChangedEventArgs e)
        {
            if (ended || e.PropertyName != nameof(SystemParameters.HighContrast) &&
                e.PropertyName != nameof(SystemParameters.ClientAreaAnimation))
                return;
            if (Host.Dispatcher.CheckAccess())
                ApplyAppearance();
            else
                Host.Dispatcher.BeginInvoke((Action)ApplyAppearance);
        }

        void ApplyAppearance()
        {
            if (ended)
                return;
            bool contrast = SystemParameters.HighContrast;
            var colors = Host.Resources;
            void Use(string key, string hex, Brush system)
            {
                if (contrast)
                {
                    colors[key] = system;
                    return;
                }
                var color = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                color.Freeze();
                colors[key] = color;
            }
            Use("LessonPaper", "#131615", SystemColors.WindowBrush);
            Use("LessonSurface", "#1E2220", SystemColors.WindowBrush);
            Use("LessonPreview", "#191D1B", SystemColors.WindowBrush);
            Use("LessonInk", "#F2F5F1", SystemColors.WindowTextBrush);
            Use("LessonSecondary", "#CAD2CB", SystemColors.WindowTextBrush);
            Use("LessonMuted", "#2A312D", SystemColors.ControlBrush);
            Use("LessonLine", "#717E75", SystemColors.WindowTextBrush);
            Use("LessonSignal", "#A2DFC3", SystemColors.HighlightBrush);
            Use("LessonOnSignal", "#12251B", SystemColors.HighlightTextBrush);
            Use("LessonGreen", "#AFE2BB", SystemColors.WindowTextBrush);
            Use("LessonLink", "#A2DFC3", SystemColors.WindowTextBrush);
            Use("LessonFocus", "#BEF0D6", SystemColors.HighlightBrush);
            Use("LessonOutline", "#56635A", SystemColors.WindowTextBrush);
            Use("LessonFieldLine", "#717E75", SystemColors.WindowTextBrush);
            Use("LessonControlLine", "#56635A", SystemColors.WindowTextBrush);
            Use("LessonReceipt", "#252B27", SystemColors.WindowBrush);
            Use("LessonReceiptEdge", "#A2DFC3", SystemColors.WindowTextBrush);
            Use("LessonReceiptInk", "#F2F5F1", SystemColors.WindowTextBrush);
            Use("LessonReceiptAccent", "#AFE2BB", SystemColors.WindowTextBrush);
            Use("LessonDanger", "#FFAAA2", SystemColors.WindowTextBrush);
            Use("LessonSelectionShade", "#A0131615", SystemColors.WindowBrush);

            if (!panel.motion)
                StopTransitions();
            if (shown != null)
                Draw();
        }

        void ArrangeContent()
        {
            double width = Host.ActualWidth > 0 ? Host.ActualWidth : Host.Width;
            double height = Host.ActualHeight > 0 ? Host.ActualHeight : Host.Height;
            bool compact = width < 790 || height < 590;
            bool splitHeader = width < 425 && Local;
            At<Grid>("Layout").Margin = compact ? new Thickness(10, 8, 10, 9) : new Thickness(23, 13, 23, 12);
            At<Border>("Headline").Margin = new Thickness(2, 0, 2, compact ? 7 : 13);
            At<Border>("Framing").Padding = new Thickness(compact ? 0 : 2);
            var headerActions = At<DockPanel>("HeaderActions");
            Grid.SetRow(headerActions, splitHeader ? 1 : 0);
            Grid.SetColumn(headerActions, splitHeader ? 0 : 1);
            Grid.SetColumnSpan(headerActions, splitHeader ? 2 : 1);
            headerActions.HorizontalAlignment = HorizontalAlignment.Right;

            Label("Mode").FontSize = width < 500 ? 23 : 27;
            var rail = At<Border>("WorkRail");
            stacked = width < 730;
            bool hasRail = rail.Visibility == Visibility.Visible;
            Grid.SetRow(rail, stacked ? 1 : 0);
            Grid.SetColumn(rail, stacked ? 0 : 1);
            rail.Width = stacked ? double.NaN : Math.Round(Math.Max(302, Math.Min(412, width * .39)));
            rail.Margin = stacked ? new Thickness(0, 7, 0, 0) : new Thickness(12, 0, 0, 0);
            rail.BorderThickness = new Thickness(1);
            var stage = At<Grid>("Stage");
            bool stackedReview = stacked && hasRail && At<StackPanel>("Approval").Visibility == Visibility.Visible;
            bool shortReview = stackedReview && height < 510;
            stage.RowDefinitions[0].Height = new GridLength(shortReview ? .57 : stackedReview ? .72 : 1, GridUnitType.Star);
            stage.RowDefinitions[1].Height = stacked && hasRail ? new GridLength(1.15, GridUnitType.Star) : new GridLength(0);
            At<StackPanel>("RailActions").Margin = new Thickness(16, shortReview ? 2 : 6, 16, shortReview ? 2 : 6);
            ArrangePictureActions(At<Grid>("Preview").ActualWidth);
            AlignScopeCopy();
            var composerActions = At<WrapPanel>("ComposerActions");
            bool stackComposer = width < 625;
            Grid.SetRow(composerActions, stackComposer ? 1 : 0);
            Grid.SetColumn(composerActions, stackComposer ? 0 : 1);
            Grid.SetColumnSpan(composerActions, stackComposer ? 2 : 1);
            Grid.SetColumnSpan(At<Grid>("QuestionField"), stackComposer ? 2 : 1);
            question.MaxLines = height < 550 ? 2 : 4;
            At<ScrollViewer>("Transcript").MaxHeight = height < 550 ? 48 : 72;
        }

        void AlignScopeCopy()
        {
            var cost = Label("Cost");
            if (!string.IsNullOrEmpty(cost.Text))
                cost.Text = stacked ? cost.Text.Replace("左侧", "上方").Replace("on the left", "above") :
                    cost.Text.Replace("上方", "左侧").Replace("above", "on the left");
        }

        void ArrangePictureActions(double width)
        {
            bool stack = width < (Local || connection != null ? 380 : 338);
            var actions = At<WrapPanel>("PictureActions");
            Grid.SetRow(actions, stack ? 1 : 0);
            Grid.SetColumn(actions, stack ? 0 : 1);
            Grid.SetColumnSpan(actions, stack ? 2 : 1);
            Grid.SetColumnSpan(At<StackPanel>("Caption"), stack ? 2 : 1);
            actions.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            actions.Margin = new Thickness(0, stack ? 3 : 0, 0, 0);
        }

        void Reveal(FrameworkElement element)
        {
            if (ended || !Host.IsVisible || !panel.motion)
                return;
            transitions.Add(element);
            double from = element.Opacity < .99 ? element.Opacity : .86;
            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            }, HandoffBehavior.SnapshotAndReplace);
        }

        void StopTransitions()
        {
            foreach (var item in transitions)
                item.BeginAnimation(UIElement.OpacityProperty, null);
            transitions.Clear();
        }

        void InstallServiceChoice()
        {
            var defaults = new RealtimeLink.Options();
            var choice = At<ComboBox>("ServiceChoice");
            var current = At<ComboBoxItem>("CurrentService");
            var standard = At<ComboBoxItem>("DefaultService");
            var custom = At<ComboBoxItem>("CustomService");
            bool hasCurrent = panel.liveEndpoint != defaults.Endpoint || panel.liveModel != defaults.Model;
            Show("CurrentService", hasCurrent);
            choice.SelectedItem = hasCurrent ? current : standard;
            choice.SelectionChanged += (s, e) =>
            {
                bool editing = choice.SelectedItem == custom;
                Show("ServiceFields", editing);
                if (!editing)
                {
                    bool useDefault = choice.SelectedItem == standard;
                    Box("Address").Text = useDefault ? defaults.Endpoint : panel.liveEndpoint;
                    Box("ModelName").Text = useDefault ? defaults.Model : panel.liveModel;
                }
            };
        }

        bool UpdateServiceSummary()
        {
            string address = Box("Address").Text.Trim();
            string model = Box("ModelName").Text.Trim();
            try
            {
                // This validates and normalizes the displayed destination without making a connection.
                var endpoint = RealtimeLink.ResolveEndpoint(address, model, "");
                Label("Destination").Text = endpoint.AbsoluteUri;
                Label("ServiceModel").Text = UiText.Choose("Model ", "模型 ") + model;
                Show("KeyEntry", endpoint.Scheme != "ws");
                Label("KeyLabel").Text = UiText.Text(endpoint.IsLoopback ? "临时密钥（可选）" : "临时密钥（仅本次使用）");
                return true;
            }
            catch (ArgumentException)
            {
                Label("Destination").Text = UiText.Text("请在服务设置中检查地址和模型。");
                Label("ServiceModel").Text = "";
                Label("KeyLabel").Text = UiText.Text("临时密钥");
                Show("KeyEntry", true);
                return false;
            }
        }
        bool Local => !ended && review == null && connection == null;
        bool Usable => !ended && source?.Active == true && !exit.IsCancellationRequested;
        bool Editable => Local && Usable && !reading && listening == null && shown != null;

        async void Opened(object sender, EventArgs e)
        {
            Host.ContentRendered -= Opened;
            try
            {
                if (ended)
                    return;
                var token = exit.Token;
                IPickedSurface picked = await panel.LessonPicker(owner, token);
                if (ended || token.IsCancellationRequested)
                {
                    picked?.Dispose();
                    return;
                }
                if (picked == null)
                {
                    Final = "已取消选择，没有共享画面。";
                    return;
                }
                source = picked;
                clock.Restart();
                tick.Start();
                Refresh();
                Label("Empty").Text = UiText.Text("正在打开画面");
                Note("已选好来源。收到画面后即可框选或识别文字。");
                await source.RunAsync(1440, 120, 120000, image =>
                {
                    if (!Usable || image == null || !image.IsFrozen)
                        return false;
                    Interlocked.Exchange(ref latest, image);
                    if (Usable)
                        return true;
                    Interlocked.CompareExchange(ref latest, null, image);
                    return false;
                }, token);
                if (!ended)
                    Final = "画面来源已结束或到达两分钟上限。";
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!ended) Final = "系统选择或只读预览中断。请确认来源可见、受支持且当前桌面未锁定。"; }
            finally { End(); }
        }

        void Pulse(object sender, EventArgs e)
        {
            if (!Usable || clock.ElapsedMilliseconds >= 120000 || !Host.IsVisible || Host.WindowState == WindowState.Minimized ||
                !panel.W.IsVisible || panel.W.WindowState == WindowState.Minimized)
            {
                Final = "本次只读讲解已结束。";
                End();
                return;
            }
            var now = Volatile.Read(ref latest);
            if (now != null && shown != null && (now.PixelWidth != shown.PixelWidth || now.PixelHeight != shown.PixelHeight))
            {
                Final = "来源尺寸已改变，请重新选择。";
                End();
                return;
            }
            UpdateTime(Math.Max(0, 120 - (int)clock.Elapsed.TotalSeconds));
            if (Local && start == null && now != null && now != shown)
                Display(now);
            if (connection != null)
                OnlineTick(now);
            Refresh();
        }

        void UpdateTime(int seconds)
        {
            if (seconds == remainingSeconds)
                return;
            remainingSeconds = seconds;
            Label("Remaining").Text = seconds / 60 + ":" + (seconds % 60).ToString("00");
            var arc = At<Path>("TimeArc");
            if (seconds == 120)
            {
                arc.Data = new EllipseGeometry(new Point(11, 11), 9, 9);
                return;
            }
            double angle = 2 * Math.PI * seconds / 120;
            var end = new Point(11 + 9 * Math.Sin(angle), 11 - 9 * Math.Cos(angle));
            var shape = new StreamGeometry();
            using (var path = shape.Open())
            {
                path.BeginFigure(new Point(11, 2), false, false);
                path.ArcTo(end, new Size(9, 9), 0, seconds > 60, SweepDirection.Clockwise, true, false);
            }
            shape.Freeze();
            arc.Data = shape;
        }

        void Display(BitmapSource image)
        {
            if (image == null || ended)
                return;
            bool first = shown == null;
            shown = image;
            shot.Source = image;
            marker = null;
            Draw();
            if (first)
            {
                Show("Waiting", false);
                Reveal(shot);
                Note(guarded
                    ? "画面只在本机显示。最小化或关闭窗口会结束预览。"
                    : "系统未能保护讲解窗口。本次只允许本机预览、识字和听写。");
                FocusWhenVisible(question);
            }
        }

        const string ScreenIcon = "M6,5 H26 Q30,5 30,9 V21 Q30,25 26,25 H6 Q2,25 2,21 V9 Q2,5 6,5 Z M16,25 V30 M10,30 H22";
        const string ReadIcon = "M3,11 V7 Q3,3 7,3 H11 M21,3 H25 Q29,3 29,7 V11 M3,21 V25 Q3,29 7,29 H11 M21,29 H25 Q29,29 29,25 V21 M9,11 H23 M16,11 V23";
        const string VoiceIcon = "M11,8 A5,5 0 0 1 21,8 V15 A5,5 0 0 1 11,15 Z M6,15 A10,10 0 0 0 26,15 M16,25 V30";
        const string ReviewIcon = "M16,2 Q22,6 28,7 V14 C28,21 23,27 16,30 C9,27 4,21 4,14 V7 Q10,6 16,2 Z M12,14 A4,4 0 1 1 20,14 A4,4 0 1 1 12,14 M19,17 L22,20";
        const string ExplainIcon = "M7,4 H25 Q30,4 30,9 V20 Q30,25 25,25 H14 L7,30 V25 Q2,25 2,20 V9 Q2,4 7,4 Z M9,12 H23 M9,18 H18";

        void SetMode(string text, string icon)
        {
            var mode = Label("Mode");
            string caption = UiText.Text(text);
            var glyph = At<Path>("StatusGlyph");
            // The online presenter also writes the mode directly, including its legacy foreground.
            if (mode.ReadLocalValue(TextBlock.ForegroundProperty) != DependencyProperty.UnsetValue)
                mode.ClearValue(TextBlock.ForegroundProperty);
            if (mode.Text == caption && glyph.Tag as string == icon)
                return;
            mode.Text = caption;
            glyph.Tag = icon;
            glyph.Data = Geometry.Parse(icon);
            glyph.SetResourceReference(Shape.StrokeProperty, text == "本机预览" ? "LessonGreen" : "LessonLink");
            Reveal(glyph);
            Reveal(mode);
        }

        void Refresh()
        {
            if (ended)
                return;
            bool ready = shown != null;
            bool areaSelected = selected != Int32Rect.Empty;
            bool canEdit = Editable;
            bool hasQuestion = !string.IsNullOrWhiteSpace(question.Text);
            bool hasResult = At<StackPanel>("Results").Visibility == Visibility.Visible;
            Show("WorkRail", ready && (!Local || hasResult));
            Show("CloseWords", Local && hasResult);
            Show("Countdown", ready);
            Show("PreviewTools", ready);
            Show("Local", ready && Local);
            Show("PictureActions", listening == null);
            Show("AreaHint", listening == null || !guarded);
            Show("ReadWords", Local);
            Show("Whole", Local && areaSelected);
            Show("RailActions", !Local && (connection == null || Btn("Resume").Visibility == Visibility.Visible));
            Show("Ask", Local && guarded && listening == null);
            Show("CancelListening", listening != null && !listening.IsCancellationRequested);
            Show("QuestionHint", question.Text.Length == 0);
            Label("QuestionHint").Text = UiText.Text(guarded ? "想问画面里的什么？" : "输入问题或在本机听写…");
            Show("Transcript", listening != null && Label("Heard").Text.Length > 0);
            Btn("ReadWords").IsEnabled = canEdit;
            Btn("ReadWords").Content = UiText.Text(reading ? "正在识别" : "识别文字");
            Btn("Whole").IsEnabled = canEdit && areaSelected;
            Btn("Listen").IsEnabled = ready && Local && Usable && !reading &&
                (listening != null ? !finishing && !listening.IsCancellationRequested : !Muted && recording == null);
            Btn("Ask").IsEnabled = canEdit && guarded && hasQuestion;
            question.IsReadOnly = !Local || listening != null;
            viewport.Cursor = canEdit ? Cursors.Cross : Cursors.Arrow;

            var stop = Btn("StopLesson");
            stop.Tag = connection != null ? "Sharing" : null;
            stop.Content = UiText.Text(connection != null ? "停止共享" : source == null ? "取消选择" : "结束预览");
            if (!ready)
            {
                SetMode("桌面讲解", ScreenIcon);
                return;
            }
            if (Local)
            {
                if (reading)
                    SetMode("正在识别文字", ReadIcon);
                else if (listening != null && (finishing || listening.IsCancellationRequested))
                    SetMode("正在结束听写", VoiceIcon);
                else if (listening != null)
                    SetMode(voice == null ? "正在准备听写" : "本机听写中", VoiceIcon);
                else
                    SetMode("本机预览", ScreenIcon);
                Label("Geometry").Text = areaSelected
                    ? UiText.Choose("Selection  ", "选区  ") + selected.Width + " × " + selected.Height
                    : UiText.Choose("Full frame  ", "全幅  ") + shown.PixelWidth + " × " + shown.PixelHeight;
                Label("AreaHint").Text = UiText.Text(!guarded ? "窗口保护不可用，仅限本机查看。" :
                    areaSelected ? "只识别或讲解框内内容。" : "在画面上拖动，框选要看的部分。");
            }
            else if (connection == null)
            {
                AlignScopeCopy();
                SetMode("尚未发送", ReviewIcon);
                Label("Geometry").Text = UiText.Text(areaSelected ? "只发送框内画面" : "发送选定来源的完整画面");
                Label("AreaHint").Text = UiText.Text(Flag("Follow").IsChecked == true
                    ? "同一范围有变化时会补发。请留意通知和切换后的内容。"
                    : "画面已定格。");
            }
            else
            {
                string mode = Flag("Follow").IsChecked == true ? "变化跟随已授权" : "单次提问已授权";
                if (Btn("Resume").Visibility == Visibility.Visible)
                    mode = "画面跟随已暂停";
                SetMode(mode, ExplainIcon);
                Label("Geometry").Text = UiText.Text(areaSelected ? "本次讲解的选区" : "本次讲解的完整画面");
                Label("AreaHint").Text = UiText.Text("操作由你完成。已发送的内容无法收回。");
            }
        }

        void ShowResult(string title, string value)
        {
            bool first = value.Length > 0 && Box("Words").Text.Length == 0;
            Label("ResultHead").Text = UiText.Text(title);
            Box("Words").Text = value;
            Show("Results", value.Length > 0);
            if (ended)
                return;
            if (Local)
            {
                Show("WorkRail", value.Length > 0);
                Show("CloseWords", value.Length > 0);
            }
            if (first)
            {
                At<ScrollViewer>("Rail").ScrollToTop();
                Reveal(Label("ResultHead"));
            }
        }

        async Task Recognize()
        {
            if (!Editable)
                return;
            var image = shown;
            var box = selected;
            var token = exit.Token;
            string lang = panel.prefs.Language;
            long revision = ++generation;
            reading = true;
            if (Box("Words").Text.Length > 0)
                Label("ResultHead").Text = UiText.Text("上次识别的文字");
            Refresh();
            Note("正在本机识别刚才看到的画面。");
            try
            {
                var lines = await Task.Run(() => LocalOcr.Read(LessonChannel.Crop(image, box), lang, token), token);
                if (revision != generation || !Local || !Usable)
                    return;
                ShowResult("识别的文字", string.Join(Environment.NewLine, lines.Select(line => line.text)));
                Note(lines.Length == 0 ? "没找到文字。试试重新框选。" : UiText.Choose($"Lines read locally: {lines.Length}. Select text to copy.", $"已在本机识别 {lines.Length} 行，可选中文字复制。"),
                    completed: lines.Length > 0);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (Local) Note("未能识别。请核对本机 OCR 语言包或调整框选范围。"); }
            finally { reading = false; Refresh(); }
        }

        internal void Mute()
        {
            listening?.Cancel();
            if (!ended)
                Label("Heard").Text = "";
            Refresh();
        }

        void CancelDictation()
        {
            Mute();
            Note("已取消听写。可继续输入。");
            FocusWhenVisible(question);
        }

        async Task Dictate()
        {
            if (listening != null)
            {
                if (finishing || listening.IsCancellationRequested)
                    return;
                finishing = true;
                voice?.Finish();
                Note("正在结束本机听写。");
                Refresh();
                return;
            }
            if (!Local || !Usable || shown == null || !Host.IsActive || Muted || recording != null || reading)
                return;
            using var c = CancellationTokenSource.CreateLinkedTokenSource(exit.Token);
            c.CancelAfter(30000);
            listening = c;
            finishing = false;
            recording = panel;
            long version = ++generation;
            Btn("Listen").Content = UiText.Text("结束听写");
            Refresh();
            Note("正在准备本机听写。切换窗口会取消收音。");
            try
            {
                await QuietForInputAsync();
                c.Token.ThrowIfCancellationRequested();
                if (!Host.IsActive || Muted || ended || finishing)
                {
                    Note("已取消收音。");
                    return;
                }
                var mic = voice = panel.VoiceFactory();
                var recognition = mic.ListenAsync(panel.prefs.Voice, c.Token, true, partial =>
                {
                    if (!ended && !c.IsCancellationRequested)
                        Host.Dispatcher.BeginInvoke((Action)(() =>
                        {
                            if (!ended && listening == c && !c.IsCancellationRequested)
                            {
                                Label("Heard").Text = partial;
                                Show("Transcript", !string.IsNullOrEmpty(partial));
                                At<ScrollViewer>("Transcript").ScrollToEnd();
                            }
                        }));
                }, null);
                Note("语音只在本机处理。切换窗口会取消听写。");
                Refresh();
                string words = await recognition;
                if (!Local || !Usable || !Host.IsActive || c.IsCancellationRequested || version != generation || Muted)
                    return;
                if (!string.IsNullOrWhiteSpace(words))
                {
                    string updated = (question.Text.TrimEnd() + " " + words.Trim()).Trim();
                    if (updated.Length <= question.MaxLength)
                    {
                        question.Text = updated;
                        question.CaretIndex = updated.Length;
                        question.ScrollToEnd();
                    }
                    else
                    {
                        Note("内容过长。请先缩短问题。");
                        return;
                    }
                }
                Note(string.IsNullOrWhiteSpace(words) ? "没有听清。可以再试一次或直接输入。" : "请核对听写结果。尚未发送。",
                    completed: !string.IsNullOrWhiteSpace(words));
            }
            catch (OperationCanceledException) { if (!ended) Note("已取消收音。"); }
            catch (Exception) { if (!ended) Note("听写未完成。可以检查本机语音设置或直接打字。"); }
            finally
            {
                if (voice != null)
                {
                    await voice.WaitForReleaseAsync();
                    voice.Dispose();
                }
                if (recording == panel)
                    recording = null;
                voice = null;
                listening = null;
                Label("Heard").Text = "";
                Btn("Listen").Content = UiText.Text("说话");
                Refresh();
            }
        }

        Rect ImageBounds()
        {
            var image = shot.Source as BitmapSource;
            if (image == null || viewport.ActualHeight <= 0 || viewport.ActualWidth <= 0)
                return Rect.Empty;
            double zoom = Math.Min(viewport.ActualWidth / image.PixelWidth, viewport.ActualHeight / image.PixelHeight);
            double w = image.PixelWidth * zoom, h = image.PixelHeight * zoom;
            return new Rect((viewport.ActualWidth - w) / 2, (viewport.ActualHeight - h) / 2, w, h);
        }

        internal static Int32Rect BoxFromDrag(Rect surface, int width, int height, Point a, Point b)
        {
            if (surface.IsEmpty || surface.Width <= 0 || surface.Height <= 0 || !surface.Contains(a))
                return Int32Rect.Empty;
            int X(double x) => Math.Max(0, Math.Min(width, (int)Math.Round((x - surface.Left) * width / surface.Width)));
            int Y(double y) => Math.Max(0, Math.Min(height, (int)Math.Round((y - surface.Top) * height / surface.Height)));
            return new Int32Rect(Math.Min(X(a.X), X(b.X)), Math.Min(Y(a.Y), Y(b.Y)), Math.Abs(X(a.X) - X(b.X)), Math.Abs(Y(a.Y) - Y(b.Y)));
        }
        void BeginBox(object sender, MouseButtonEventArgs e)
        {
            if (!Editable)
                return;
            var p = e.GetPosition(viewport);
            if (!ImageBounds().Contains(p))
                return;
            if (viewport.CaptureMouse())
                start = p;
            e.Handled = true;
        }
        Int32Rect Dragging(Point p) => BoxFromDrag(ImageBounds(), shown.PixelWidth, shown.PixelHeight, start.Value, p);
        void DragBox(object sender, MouseEventArgs e)
        {
            if (start.HasValue && Editable && viewport.IsMouseCaptured)
                Draw(Dragging(e.GetPosition(viewport)));
        }
        void EndBox(object sender, MouseButtonEventArgs e)
        {
            if (!start.HasValue || !Editable)
                return;
            var next = Dragging(e.GetPosition(viewport));
            start = null;
            viewport.ReleaseMouseCapture();
            if (next.Width < LessonChannel.SmallSide || next.Height < LessonChannel.SmallSide)
            {
                Draw();
                Note("选区太小。原范围保持不变。");
                return;
            }
            Select(next);
        }
        internal void Select(Int32Rect rectangle)
        {
            if (!Editable)
                return;
            LessonChannel.Area(shown, rectangle);
            selected = rectangle;
            marker = null;
            ShowResult("", "");
            Note(selected == Int32Rect.Empty ? "已恢复完整画面。当前仅在本机查看。" :
                guarded ? "已选好范围。提问前可先核对画面和服务。" : "已选好范围。可在本机识别框内的文字。");
            Refresh();
            Draw();
            Reveal(Label("Geometry"));
        }

        void Draw(Int32Rect? drag = null)
        {
            marks.Children.Clear();
            var bounds = ImageBounds();
            if (bounds.IsEmpty || review != null && connection == null)
                return;
            var box = review == null ? drag ?? selected : Int32Rect.Empty;
            double x = bounds.Left, y = bounds.Top, w = bounds.Width, h = bounds.Height;
            if (box != Int32Rect.Empty)
            {
                x += bounds.Width * box.X / shown.PixelWidth;
                y += bounds.Height * box.Y / shown.PixelHeight;
                w *= box.Width / (double)shown.PixelWidth;
                h *= box.Height / (double)shown.PixelHeight;
                var hole = new RectangleGeometry(new Rect(x, y, w, h));
                var dim = new Path
                {
                    Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(bounds), hole),
                    Fill = (Brush)Host.Resources["LessonSelectionShade"]
                };
                marks.Children.Add(dim);
                var border = new Rectangle { Width = w, Height = h, Stroke = (Brush)Host.Resources["LessonLink"], StrokeThickness = 2 };
                Canvas.SetLeft(border, x);
                Canvas.SetTop(border, y);
                marks.Children.Add(border);
            }
            if (marker.HasValue)
            {
                double px = x + marker.Value.X * w, py = y + marker.Value.Y * h;
                var surround = (Brush)Host.Resources["LessonPreview"];
                foreach (var color in new[] { surround, (Brush)Host.Resources["LessonSignal"] })
                {
                    var dot = new Ellipse { Width = 31, Height = 31, Stroke = color, StrokeThickness = color == surround ? 7 : 4 };
                    Canvas.SetLeft(dot, px - 15.5);
                    Canvas.SetTop(dot, py - 15.5);
                    marks.Children.Add(dot);
                }
            }
        }

        void OwnerStateChanged(object sender, EventArgs e)
        {
            if (panel.W.WindowState == WindowState.Minimized)
                End();
        }
        void OwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!(bool)e.NewValue)
                End();
        }

        internal void End()
        {
            if (closing)
                return;
            closing = true;
            Release();
            Host.Close();
        }
        void Release()
        {
            if (ended)
                return;
            ended = true;
            SystemParameters.StaticPropertyChanged -= SystemPreferencesChanged;
            panel.W.StateChanged -= OwnerStateChanged;
            panel.W.IsVisibleChanged -= OwnerVisibilityChanged;
            ++generation;
            tick.Stop();
            StopTransitions();
            exit.Cancel();
            if (viewport.IsMouseCaptured)
                viewport.ReleaseMouseCapture();
            Mute();
            LeaveOnline();
            source?.Dispose();
            source = null;
            shot.Source = shown = latest = review = null;
            question.Clear();
            Label("Heard").Text = "";
            Box("Words").Clear();
            At<PasswordBox>("KeyBox").Clear();
            marks.Children.Clear();
        }
    }
}
