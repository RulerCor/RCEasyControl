using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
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
        readonly IntPtr owner;
        bool finishing;
        IPickedSurface source;
        BitmapSource latest, shown, review;
        Int32Rect selected;
        Point? start, marker;
        volatile bool ended;
        bool reading, guarded, closing;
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
            Host.Owner = parent.W;
            Host.Icon = parent.W.Icon;
            var work = SystemParameters.WorkArea;
            Host.Width = Math.Max(Host.MinWidth, Math.Min(Host.Width, work.Width - 24));
            Host.Height = Math.Max(Host.MinHeight, Math.Min(Host.Height, work.Height - 30));
            viewport = At<Grid>("Viewport");
            shot = At<Image>("Shot");
            marks = At<Canvas>("Marks");
            question = Box("Question");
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
            Host.Deactivated += (s, e) => Mute();
            Host.ContentRendered += Opened;
            Host.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    End();
                }
                if (e.Key == Key.F8 && Keyboard.Modifiers == ModifierKeys.None)
                {
                    e.Handled = true;
                    if (!e.IsRepeat && Btn("Listen").IsEnabled)
                        _ = Dictate();
                }
            };
            tick.Tick += Pulse;
            Btn("StopLesson").Click += (s, e) => End();
            Btn("Whole").Click += (s, e) => Select(Int32Rect.Empty);
            Btn("ReadWords").Click += async (s, e) => await Recognize();
            Btn("Listen").Click += async (s, e) => await Dictate();
            viewport.SizeChanged += (s, e) => Draw();
            viewport.MouseLeftButtonDown += BeginBox;
            viewport.MouseMove += DragBox;
            viewport.MouseLeftButtonUp += EndBox;
            viewport.LostMouseCapture += (s, e) => { start = null; Draw(); };
            question.TextChanged += (s, e) => Refresh();
            InstallOnline();
            Refresh();
        }

        internal T At<T>(string name) where T : FrameworkElement => (T)Host.FindName(name);
        Button Btn(string n) => At<Button>(n);
        TextBlock Label(string n) => At<TextBlock>(n);
        TextBox Box(string n) => At<TextBox>(n);
        void Show(string n, bool show) => At<FrameworkElement>(n).Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        void Note(string s) => Label("Notice").Text = s;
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
                if (ended || picked == null || token.IsCancellationRequested)
                {
                    picked?.Dispose();
                    Final = "已取消选择，没有共享画面。";
                    return;
                }
                source = picked;
                clock.Restart();
                tick.Start();
                Refresh();
                Note(guarded ? "正在本机预览。先核对范围，画面不会自动发出。" : "系统未能保护讲解窗口，本次只允许本机预览。");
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
            int left = Math.Max(0, 120 - (int)clock.Elapsed.TotalSeconds);
            Label("Remaining").Text = (left / 60) + ":" + (left % 60).ToString("00");
            if (Local && start == null && now != null && now != shown)
                Display(now);
            if (connection != null)
                OnlineTick(now);
            Refresh();
        }

        void Display(BitmapSource image)
        {
            if (image == null || ended)
                return;
            shown = image;
            shot.Source = image;
            marker = null;
            Show("Empty", false);
            Draw();
        }

        void Refresh()
        {
            if (ended)
                return;
            Btn("ReadWords").IsEnabled = Editable;
            Btn("Whole").IsEnabled = Editable && selected != Int32Rect.Empty;
            Btn("Listen").IsEnabled = Local && Usable && !reading &&
                (listening != null ? !listening.IsCancellationRequested : !Muted && recording == null);
            Btn("Ask").IsEnabled = Editable && guarded && !string.IsNullOrWhiteSpace(question.Text);
            question.IsReadOnly = !Local || listening != null;
            viewport.Cursor = Editable ? Cursors.Cross : Cursors.Arrow;
            if (shown != null)
            {
                Label("Geometry").Text = selected == Int32Rect.Empty
                    ? shown.PixelWidth + " × " + shown.PixelHeight
                    : "框选   " + selected.Width + " × " + selected.Height;
            }
        }

        void ShowResult(string title, string value)
        {
            Label("ResultHead").Text = title;
            Box("Words").Text = value;
            Show("Results", value.Length > 0);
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
            Refresh();
            Note("正在本机识别，当前文字对应点击时的画面。");
            try
            {
                var lines = await Task.Run(() => LocalOcr.Read(LessonChannel.Crop(image, box), lang, token), token);
                if (revision != generation || !Local || !Usable)
                    return;
                ShowResult("本机文字   /   单次读取", string.Join(Environment.NewLine, lines.Select(line => line.text)));
                Note(lines.Length == 0 ? "没有识别到文字。" : "已识别 " + lines.Length + " 行，可直接选择文字。");
                if (lines.Length > 0)
                    At<ScrollViewer>("Rail").ScrollToEnd();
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

        async Task Dictate()
        {
            if (listening != null)
            {
                finishing = true;
                voice?.Finish();
                return;
            }
            if (!Local || !Usable || !Host.IsActive || Muted || recording != null || reading)
                return;
            using var c = CancellationTokenSource.CreateLinkedTokenSource(exit.Token);
            c.CancelAfter(30000);
            listening = c;
            finishing = false;
            recording = panel;
            long version = ++generation;
            Btn("Listen").Content = "结束听写   F8";
            Refresh();
            Note("本机听写中。再次按 F8 结束，切换窗口即取消。");
            try
            {
                await QuietForInputAsync();
                c.Token.ThrowIfCancellationRequested();
                if (!Host.IsActive || Muted || ended || finishing)
                    return;
                var mic = voice = panel.VoiceFactory();
                string words = await mic.ListenAsync(panel.prefs.Voice, c.Token, true, partial =>
                {
                    if (!ended && !c.IsCancellationRequested)
                        Host.Dispatcher.BeginInvoke((Action)(() =>
                        {
                            if (!ended && listening == c && !c.IsCancellationRequested)
                                Label("Heard").Text = partial;
                        }));
                }, null);
                if (!Local || !Usable || !Host.IsActive || c.IsCancellationRequested || version != generation || Muted)
                    return;
                if (!string.IsNullOrWhiteSpace(words))
                {
                    string updated = (question.Text.TrimEnd() + " " + words.Trim()).Trim();
                    if (updated.Length <= question.MaxLength)
                        question.Text = updated;
                    else
                    {
                        Note("内容过长。请先缩短问题。");
                        return;
                    }
                }
                Note("请核对听写结果。尚未发送。");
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
                Btn("Listen").Content = "本机听写   F8";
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
            Note(selected == Int32Rect.Empty ? "仅在本机查看全幅。" : "已框选。识别文字和讲解都只取框内。");
            Refresh();
            Draw();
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
                    Fill = new SolidColorBrush(Color.FromArgb(143, 14, 18, 16))
                };
                marks.Children.Add(dim);
                var border = new Rectangle { Width = w, Height = h, Stroke = new SolidColorBrush(Color.FromRgb(255, 105, 56)), StrokeThickness = 2 };
                Canvas.SetLeft(border, x);
                Canvas.SetTop(border, y);
                marks.Children.Add(border);
            }
            if (marker.HasValue)
            {
                double px = x + marker.Value.X * w, py = y + marker.Value.Y * h;
                foreach (var color in new[] { Brushes.White, Brushes.OrangeRed })
                {
                    var dot = new Ellipse { Width = 31, Height = 31, Stroke = color, StrokeThickness = color == Brushes.White ? 7 : 4 };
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
            panel.W.StateChanged -= OwnerStateChanged;
            panel.W.IsVisibleChanged -= OwnerVisibilityChanged;
            ++generation;
            tick.Stop();
            exit.Cancel();
            Mute();
            LeaveOnline();
            source?.Dispose();
            source = null;
            shot.Source = shown = latest = review = null;
            question.Clear();
            Box("Words").Clear();
            At<PasswordBox>("KeyBox").Clear();
            marks.Children.Clear();
        }
    }
}
