using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class SpeechBarStateChecks
{
    [STAThread]
    static int Main()
    {
        var desktop = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop,
                desktop.Capacity * 2, out _) ||
            !desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("Run SpeechBarStateChecks through PrivateRun.");
            return 1;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            LegacyAndTaskOnly();
            RoutesAndControls();
            NarrowAndTyping();
            PrivacyAndHighContrast();
            DispatcherOrderingAndMeter();
            StatusShapes();
            Console.WriteLine("SpeechBarStateChecks: 6/6 groups passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { app.Shutdown(); }
    }

    static void LegacyAndTaskOnly()
    {
        using (var f = new Fixture())
        {
            f.Layout(328);
            Must(!Shown(f.Route) && f.Status.Text == "正在听", "legacy idle header");
            f.Bar.Update("", "", true, false, false);
            Must(f.Status.Text == "已静音" && Equals(f.Button("ResidentMute").Content, "恢复收音"), "legacy mute");
            f.Bar.AudioRoute("本机转写", false);
            f.Bar.AudioRoute(null, false);
            f.Layout(328);
            Must(!Shown(f.Route) && f.Status.Text == "已静音", "clearing the route restores the legacy header");
        }
        using (var f = new Fixture(taskOnly: true))
        {
            f.Bar.AudioRoute("音频 → Gemini", true);
            f.Bar.Update("准备点击", "", false, true, false);
            f.Layout(264);
            Must(!Shown(f.Route) && !Shown(f.Button("ResidentMute")) && f.Status.Text == "准备点击", "task-only header");
            Click(f.Button("ResidentStop"));
            Must(f.Ends == 1, "task bar stop closes the task bar");
        }
        Console.WriteLine("PASS legacy and task-only");
    }

    static void RoutesAndControls()
    {
        using (var f = new Fixture())
        {
            f.Bar.AudioRoute("本机转写", false);
            f.Bar.Update("等待指令", "", false, false, false);
            f.Bar.Level(37);
            f.Layout(400);
            Must(!Shown(f.Route) && Shown(f.Status) && f.Status.Text == "等待指令", "one idle status with the route tucked away");
            f.Save("01-local.png");
            UiText.Select(UiText.English);
            f.Bar.SpeechProgress(VoiceProgress.Signal);
            f.Bar.Level(4);
            f.Layout(368);
            Must(f.Status.Text == "Mic signal" && f.Amplitude == .2, "weak microphone input is visible and localized");
            f.Save("06-weak-input-en.png");
            f.Bar.SpeechProgress(VoiceProgress.Transcribing);
            f.Layout(368);
            Must(f.Status.Text == "Transcribing" && !f.MeterAnimating, "transcription reads with motion reduced");
            f.Save("07-transcribing-en.png");
            UiText.Select(UiText.Chinese);
            f.Bar.SpeechProgress(VoiceProgress.Idle);

            f.Bar.Update("已点击，正在核对结果", "正在读取应用返回的结果。", false, true, false);
            f.Bar.AudioRoute("音频 → Gemini", true);
            f.Bar.Level(72);
            f.Layout(400);
            var routeSpot = f.Bounds(f.Route).TopLeft;
            var muteSpot = f.Bounds(f.Button("ResidentMute")).TopLeft;
            var stopSpot = f.Bounds(f.Button("ResidentStop")).TopLeft;
            Must(f.ActionAndRoute("已点击，正在核对结果", "收音中 · 音频 → Gemini"), "remote route during work");
            var peer = UIElementAutomationPeer.CreatePeerForElement(f.Route);
            Must(peer.GetName() == "收音中，音频发送至 Gemini" &&
                peer.GetLiveSetting() == AutomationLiveSetting.Polite, "spoken route and polite UIA live region");
            f.CheckControls("ResidentMute", "ResidentInput", "ResidentDetails", "ResidentStop", "ResidentEnd");
            f.Save("02-gemini-working.png");

            f.Bar.AudioRoute("音频 → OpenAI", true);
            f.Layout(400);
            Must(f.ActionAndRoute("已点击，正在核对结果", "收音中 · 音频 → OpenAI") &&
                f.Bounds(f.Route).TopLeft == routeSpot && f.Bounds(f.Button("ResidentMute")).TopLeft == muteSpot &&
                f.Bounds(f.Button("ResidentStop")).TopLeft == stopSpot, "routing holds the action and hit positions");
            Click(f.Button("ResidentStop"));
            Click(f.Button("ResidentMute"));
            Must(f.Interrupts == 1 && f.Mutes == 1 && f.Ends == 0, "mute, interrupt and end are independent");

            f.Bar.Update("准备点击", "", true, true, false);
            Must(!Shown(f.Route) && f.Status.Text == "准备点击", "muted capture leaves the task status");
            f.Bar.AudioRoute("已静音", false);
            f.Layout(400);
            Must(!Shown(f.Route) && f.Status.Text == "准备点击" && Equals(f.Button("ResidentMute").Content, "恢复收音"),
                "muted label and resume control");
            f.Save("03-muted-working.png");
            Click(f.Button("ResidentEnd"));
            Must(f.Ends == 1 && f.Interrupts == 1, "ending the conversation closes the bar");
        }
        Console.WriteLine("PASS routes, UIA names and controls");
    }

    static void NarrowAndTyping()
    {
        using (var f = new Fixture())
        {
            f.Bar.AudioRoute("音频 → OpenAI Realtime (test provider)", true);
            f.Bar.Update("正在核对目标位置与窗口状态", "", false, true, false);
            f.Bar.ToggleInput();
            var editor = f.Find<TextBox>("ResidentEditor");
            editor.Text = "请核对练习窗口。";
            f.Layout(220, 2);
            Must(Shown(editor) && f.Route.ActualHeight > f.Route.LineHeight && f.Status.ActualHeight > f.Status.LineHeight,
                "220 DIP / 200% wraps the route and the action at full font size");
            f.CheckControls("ResidentMute", "ResidentInput", "ResidentDetails", "ResidentStop", "ResidentEnd");
            Must(Math.Abs(f.Bounds(f.Button("ResidentMute")).Top - f.Bounds(f.Button("ResidentEnd")).Top) < 1,
                "five icon controls share one row at 220 DIP");
            f.Save("04-narrow-typing-200pct.png", 2);

            f.Bar.AudioRoute("语音已暂停", false);
            f.Layout(220, 2);
            Must(!Shown(f.Route) && f.Status.Text == "正在核对目标位置与窗口状态" && editor.Text == "请核对练习窗口。",
                "pausing leaves task and draft intact");
            Click(f.Button("ResidentSubmit"));
            Must(f.Submitted == "请核对练习窗口。" && !Shown(f.Find<FrameworkElement>("ResidentEditor")),
                "draft can be sent while voice is paused");

            f.Bar.AudioRoute("音频 → OpenAI", true);
            f.Bar.Update("待确认", "核对练习步骤。", false, true, true);
            f.Layout(168);
            Must(f.ActionAndRoute("需要确认", "收音中 · 音频 → OpenAI") && !Shown(f.Button("ResidentInput")),
                "route and review remain together at 168 DIP");
            f.CheckControls("ResidentMute", "ResidentReview", "ResidentDetails", "ResidentStop", "ResidentEnd");
            f.Bar.Retarget("另一个合成窗口");
            Must(f.Route.Text == "收音中 · 音频 → OpenAI", "retargeting preserves the session's audio route");
        }
        Console.WriteLine("PASS compact, 200% DPI, typing, pause and review");
    }

    static void PrivacyAndHighContrast()
    {
        using (var f = new Fixture(show: true))
        {
            f.Bar.AudioRoute("音频 → OpenAI", true);
            f.Bar.Update("合成的私密动作", "合成的私密回复", false, false, false);
            var handle = new WindowInteropHelper(f.Window).Handle;
            Must(GetWindowDisplayAffinity(handle, out uint affinity), "read exclusion on the owned fixture window");
            Console.WriteLine("PrivateRun bar affinity before forced fallback: 0x{0:X}", affinity);
            if (affinity == 0x11)
            {
                f.Bar.Level(62);
                Must(Math.Abs(f.Amplitude - Math.Sqrt(.62)) < .0001 && !f.MeterAnimating, "visible bar with reduce motion has a static sample");
            }
            Must(SetWindowDisplayAffinity(handle, 0), "clear exclusion on the owned fixture window");
            f.Bar.Update("合成的私密动作", "合成的私密回复", true, true, false);
            Must(!Shown(f.Route) && f.Status.Text == "正在处理" &&
                f.Find<TextBlock>("ResidentPreview").Text.Length == 0 &&
                f.Find<TextBlock>("ResidentTarget").Text == "仅显示基本状态" &&
                !Shown(f.Button("ResidentDetails")) && f.Amplitude == 0, "privacy fallback keeps only action class and route");
            Click(f.Button("ResidentInput"));
            Must(f.Reveals == 1 && !Shown(f.Find<TextBox>("ResidentEditor")), "unprotected typing goes to the owner");
        }
        using (var f = new Fixture())
        {
            f.Bar.Update("正在核对", "", false, true, false);
            f.Bar.AudioRoute("音频 → OpenAI", true);
            typeof(ResidentBar).GetMethod("ApplyPalette", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(f.Bar, new object[] { true });
            f.Layout(400);
            Must(Equals(f.Mark.GetValue(Pulse.AccentProperty), SystemColors.WindowTextBrush), "high contrast uses the system color for the mark");
            var foreground = (SolidColorBrush)f.Route.Foreground;
            Must(foreground.Color == SystemColors.WindowTextColor && f.Route.Text.Contains("OpenAI"),
                "high contrast uses system text color and keeps the provider label");
            f.CheckControls("ResidentMute", "ResidentStop", "ResidentEnd");
            f.Save("05-high-contrast.png");
        }
        Console.WriteLine("PASS native window privacy fallback and simulated high-contrast palette");
    }

    static void DispatcherOrderingAndMeter()
    {
        using (var f = new Fixture(show: true, reduceMotion: false))
        {
            f.Bar.AudioRoute("本机转写", false);
            Task.Run(() => f.Bar.AudioRoute("音频 → Gemini", true)).GetAwaiter().GetResult();
            f.Bar.AudioRoute("音频 → OpenAI", true);
            Drain();
            Must(f.Route.Text.EndsWith("OpenAI", StringComparison.Ordinal), "a queued older route cannot overwrite a newer route");
            var handle = new WindowInteropHelper(f.Window).Handle;
            if (GetWindowDisplayAffinity(handle, out uint affinity) && affinity == 0x11 &&
                !SystemParameters.HighContrast && SystemParameters.ClientAreaAnimation)
            {
                f.Bar.Level(84);
                Must(f.MeterAnimating, "a sample starts the level animation when motion is allowed");
                f.Bar.SpeechProgress(VoiceProgress.Transcribing);
                Must(f.MeterAnimating && f.Status.Text == "正在转写" && f.Mark.Current == Pulse.Stage.Composing,
                    "transcription has its own animated shape");
                f.Bar.SpeechProgress(VoiceProgress.Interpreting);
                Must(f.MeterAnimating && f.Mark.Current == Pulse.Stage.Thinking, "interpretation supersedes transcription");
                f.Bar.SpeechProgress(VoiceProgress.Receiving);
                Must(!f.MeterAnimating && f.Mark.Current == Pulse.Stage.Listening && f.Amplitude == 0,
                    "fresh speech cancels the old animation and starts with a cleared sample");
                f.Bar.Level(83);
                Must(f.MeterAnimating, "the new utterance meters its own samples");
                f.Bar.AudioRoute("语音已暂停", false);
                Must(!f.MeterAnimating && f.Amplitude == 0, "pausing stops the in-flight level animation immediately");
                f.Bar.AudioRoute("本机转写", false);
                f.Bar.SpeechProgress(VoiceProgress.Interpreting);
                f.Window.Hide();
                Must(!f.MeterAnimating, "hiding the window releases the animation clocks");
                Console.WriteLine("PASS native waveform animation and cancellation");
            }
            else Console.WriteLine("Native animated meter unavailable with this desktop's affinity or motion settings.");
        }
        using (var f = new Fixture())
        {
            f.Bar.AudioRoute("本机转写", false);
            f.Bar.Level(81);
            Must(Math.Abs(f.Amplitude - .9) < .0001 && !f.MeterAnimating, "static metered level with motion disabled");
            f.Bar.AudioRoute("语音已暂停", false);
            f.Bar.Level(92);
            Must(f.Amplitude == 0, "paused meter rejects late samples");
            f.Bar.AudioRoute("本机转写", false);
            Must(f.Amplitude == 0, "resuming starts with a cleared meter");
            f.Bar.Level(27);
            Must(Math.Abs(f.Amplitude - Math.Sqrt(.27)) < .0001, "resumed meter accepts fresh samples");
            f.Bar.Update("正在核对", "", true, true, false);
            f.Bar.Level(63);
            Must(f.Amplitude == 0, "muted meter rejects late samples");
            Task.Run(() => f.Bar.AudioRoute("音频 → Gemini", true)).GetAwaiter().GetResult();
            f.Bar.Dispose();
            Drain();
            Must(f.Route.Text.Length == 0, "closed bar rejects a queued route");
        }
        Console.WriteLine("PASS dispatcher ordering and static, paused and muted meter");
    }

    static void StatusShapes()
    {
        UiText.Select(UiText.English);
        try
        {
            using var f = new Fixture();
            var states = new[]
            {
                (Pulse.Stage.Connecting, "准备收音"),
                (Pulse.Stage.Listening, "正在接收语音"),
                (Pulse.Stage.Composing, "正在转写"),
                (Pulse.Stage.Thinking, "正在理解"),
                (Pulse.Stage.Reading, "正在查看"),
                (Pulse.Stage.Acting, "准备点击"),
                (Pulse.Stage.Sent, "操作已发出"),
                (Pulse.Stage.Checking, "已读回窗口"),
                (Pulse.Stage.Waiting, "需要确认"),
                (Pulse.Stage.Reply, "模型回复"),
                (Pulse.Stage.Success, "已完成"),
                (Pulse.Stage.Fault, "这句没处理"),
                (Pulse.Stage.Paused, "已暂停"),
                (Pulse.Stage.Muted, "已静音")
            };
            var icons = new HashSet<string>();
            Point? stopSpot = null;
            foreach (var (stage, label) in states)
            {
                bool review = stage == Pulse.Stage.Waiting;
                f.Bar.Update(label, "", stage == Pulse.Stage.Muted, true, review, activity: stage);
                if (stage == Pulse.Stage.Listening) f.Bar.Level(52);
                f.Layout(400);
                Must(f.Mark.Current == stage && !f.MeterAnimating, "static shape for " + stage);
                Must(icons.Add(f.MarkPixels()), "duplicate resting shape for " + stage);
                Must(!f.Status.Text.Any(c => c >= '\u4e00' && c <= '\u9fff'), "untranslated stage " + f.Status.Text);
                if (!review && stage != Pulse.Stage.Muted)
                {
                    var spot = f.Bounds(f.Button("ResidentStop")).TopLeft;
                    stopSpot ??= spot;
                    Must(spot == stopSpot.Value, "moving status displaced Stop for " + stage);
                }
                f.Save("stage-" + ((int)stage).ToString("00") + "-" + stage + ".png");
            }
            f.Bar.Update("准备点击", "", false, true, false, activity: Pulse.Stage.Acting);
            f.Bar.SpeechProgress(VoiceProgress.Signal);
            Must(f.Mark.Current == Pulse.Stage.Acting, "background signal does not take over the task mark");
            f.Bar.SpeechProgress(VoiceProgress.Receiving);
            Must(f.Mark.Current == Pulse.Stage.Listening, "voice onset takes over the task mark");
            f.Bar.Update("需要确认", "", false, true, true);
            Must(f.Mark.Current == Pulse.Stage.Waiting, "review takes priority over voice activity");
        }
        finally { UiText.Select(UiText.Chinese); }
        Console.WriteLine("PASS distinct stage shapes, language, priority and stable stop control");
    }

    static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    static bool Shown(FrameworkElement element)
    {
        for (DependencyObject node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement visual && visual.Visibility != Visibility.Visible) return false;
        return true;
    }

    static void Click(Button button)
    {
        Must(Shown(button) && button.IsEnabled, "missing enabled control " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static void Must(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static IEnumerable<DependencyObject> Elements(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in Elements(child))
                yield return descendant;
    }

    sealed class Fixture : IDisposable
    {
        readonly Window owner = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 230, Height = 120 };
        internal readonly ResidentBar Bar;
        internal readonly Window Window;
        Border Shell => (Border)Window.Content;
        internal int Mutes, Interrupts, Ends, Reveals;
        internal string Submitted;
        internal TextBlock Route => Find<TextBlock>("ResidentAudioRoute");
        internal TextBlock Status => Find<TextBlock>("ResidentStatus");
        internal readonly Pulse Mark;
        internal double Amplitude => Mark.LevelValue;
        internal bool MeterAnimating => Mark.HasAnimatedProperties;

        internal Fixture(bool taskOnly = false, bool show = false, bool reduceMotion = true)
        {
            Bar = new ResidentBar(owner, () => Mutes++, () => Ends++, () => Reveals++,
                text => { Submitted = text; return true; }, taskOnly, interrupt: () => Interrupts++);
            Mark = (Pulse)typeof(ResidentBar).GetField("pulse", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Bar);
            Window = Application.Current.Windows.OfType<Window>().Single(w => AutomationProperties.GetAutomationId(w) == "ResidentBar");
            if (show)
            {
                owner.Show();
                Bar.Show("合成的窗口", reduceMotion);
            }
            else
            {
                // An unshown WPF visual exercises the protected presentation without querying desktop content.
                typeof(ResidentBar).GetField("protectedContent", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Bar, true);
            }
        }

        internal T Find<T>(string id) where T : FrameworkElement =>
            Elements(Window).OfType<T>().Single(element => AutomationProperties.GetAutomationId(element) == id);

        internal Button Button(string id) => Find<Button>(id);

        internal bool ActionAndRoute(string action, string route) => Shown(Route) && Status.Text == action && Route.Text == route;

        internal void Layout(double width, double scale = 1)
        {
            typeof(ResidentBar).GetMethod("ArrangeHeader", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(Bar, new object[] { width });
            VisualTreeHelper.SetRootDpi(Shell, new DpiScale(scale, scale));
            Shell.Measure(new Size(width, double.PositiveInfinity));
            Shell.Arrange(new Rect(0, 0, width, Shell.DesiredSize.Height));
            Shell.UpdateLayout();
        }

        internal Rect Bounds(FrameworkElement element) =>
            element.TransformToAncestor(Shell).TransformBounds(new Rect(element.RenderSize));

        internal void CheckControls(params string[] ids)
        {
            var bounds = new Rect(Shell.RenderSize);
            var areas = new List<Rect> { Bounds(Status) };
            if (Shown(Route)) areas.Add(Bounds(Route));
            foreach (var id in ids)
            {
                var button = Button(id);
                var area = Bounds(button);
                Must(Shown(button) && button.IsEnabled && bounds.Contains(area) && area.Width >= 39.5 && area.Height >= 39.5,
                    "clipped or inaccessible control " + id + " " + area);
                Must(!areas.Any(other => Rect.Intersect(other, area).Width > .5 &&
                    Rect.Intersect(other, area).Height > .5), "overlapping control " + id + " " + area);
                areas.Add(area);
            }
        }

        internal string MarkPixels()
        {
            var bitmap = new RenderTargetBitmap(30, 30, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(Mark);
            var pixels = new byte[30 * 30 * 4];
            bitmap.CopyPixels(pixels, 30 * 4, 0);
            return Convert.ToBase64String(pixels);
        }

        internal void Save(string name, double scale = 1)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(Shell.ActualWidth * scale),
                (int)Math.Ceiling(Shell.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(Shell);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name))) encoder.Save(file);
        }

        public void Dispose()
        {
            Bar.Dispose();
            owner.Close();
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(IntPtr handle, out uint affinity);
    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(IntPtr handle, uint affinity);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
}
