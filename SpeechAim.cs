using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

sealed partial class PanelUI
{
    // 一次听写绑定同一次手动读取。临时描边由 WPF 装饰层单独绘制。
    sealed class SpeechAim
    {
        static readonly TimeSpan ReadAge = TimeSpan.FromSeconds(30);
        static readonly TimeSpan PictureAge = TimeSpan.FromSeconds(8);
        static readonly TimeSpan ObservationAge = TimeSpan.FromMilliseconds(800);
        const string Label = @"(?<label>[A-Za-z0-9 \u3400-\u9fff]{2,32}?)";
        static readonly Regex Where = Phrase(Label + @" *(?:(?<role>按钮|输入框) *)?在(?:哪(?:里|儿)?|什么地方)[?。]?");
        static readonly Regex Fill = Phrase(@"在 *" + Label + @" *(?:输入框 *)?(?:里(?:面)?|中)? *输入(?!框|栏|法)[\p{L}\p{Nd} ]*[。]?");
        static readonly Regex HanSpace = new Regex(@"(?<=[\u3400-\u9fff]) +(?=[\u3400-\u9fff])",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
        static readonly Regex Veto = new Regex(@"[不别別勿莫没沒未否]|取消|撤[回销消]|停止|终止|算了|改口|更正|说错|跳过|等下|先停|退回",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));

        static Regex Phrase(string body) => new Regex(@"\A" + body + @"\z",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));

        readonly PanelUI panel;
        readonly Frame frame;
        readonly SpeechAuthority authority;
        readonly Target target;
        readonly IntPtr handle;
        readonly int pid;
        readonly long start;
        readonly Frame positionProbe;
        readonly Pen pen;
        Func<bool> current;
        Outline rowOutline, pictureOutline;
        bool watching;

        SpeechAim(PanelUI panel, Target target, SpeechAuthority authority)
        {
            this.panel = panel;
            this.authority = authority;
            this.target = target;
            frame = panel.displayed;
            handle = target.H;
            pid = target.Pid;
            start = target.Start;
            positionProbe = new Frame { View = frame.View };
            pen = new Pen(panel.ColorOf("Signal"), 2.5) { DashStyle = DashStyles.Dash };
        }

        internal static SpeechAim Create(PanelUI panel, Target target)
        {
            var authority = panel.speechAuthority;
            return authority != null && !authority.Preview && panel.SpeechContextCurrent(authority) &&
                Fresh(authority.Origin, ReadAge) ? new SpeechAim(panel, target, authority) : null;
        }

        // null 表示不定位，空字符串表示没有限定控件角色。
        internal static string LiteralOperation(IntentLead.Change change, string words)
        {
            if (change.Label == null || change.Label.Length > 32 || string.IsNullOrWhiteSpace(words) ||
                words.Length > IntentLead.MaxHypothesisLength)
                return null;
            try
            {
                string text = HanSpace.Replace(words.Normalize(NormalizationForm.FormKC).Trim(), "");
                if (Veto.IsMatch(text))
                    return null;
                bool filling = change.Request == IntentLead.RequestKind.WarmUp;
                var match = (filling ? Fill : Where).Match(text);
                if (!match.Success || !string.Equals(match.Groups["label"].Value.Trim(), change.Label, StringComparison.OrdinalIgnoreCase))
                    return null;
                return filling || match.Groups["role"].Value == "输入框" ? "set" :
                    match.Groups["role"].Value == "按钮" ? "press" : "";
            }
            catch (ArgumentException) { return null; }
            catch (RegexMatchTimeoutException) { return null; }
        }

        static bool Fresh(DateTime created, TimeSpan limit)
        {
            var age = DateTime.UtcNow - created;
            return age >= TimeSpan.Zero && age < limit;
        }

        bool PanelCurrent() => current?.Invoke() == true && panel.W.IsVisible &&
            panel.W.WindowState != WindowState.Minimized && panel.displayed == frame &&
            panel.SpeechContextCurrent(authority) && Fresh(authority.Origin, ReadAge) &&
            target.H == handle && target.Pid == pid && target.Start == start;

        internal void Present(View observed, string label, string operation, Func<bool> valid)
        {
            Clear();
            current = () => valid() && Fresh(observed.created, ObservationAge);
            if (!PanelCurrent() || observed.target != target ||
                !SpeechTargetAvailable(target))
            {
                Clear();
                return;
            }

            var before = Unique(frame.View, label, operation, authority.Context);
            var now = before == null ? null : Unique(observed, label, operation);
            if (now == null || before.bounds != now.bounds || !Desktop.SameItem(before, now))
            {
                Clear();
                return;
            }

            if (panel.itemsMode && panel.list.IsVisible)
            {
                var items = panel.list.ItemsSource;
                var item = panel.list.Items.OfType<Row>().FirstOrDefault(row => ReferenceEquals(row.Control, before));
                if (item != null && panel.list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row)
                    rowOutline = Outline.Add(row, pen, () => PanelCurrent() && panel.itemsMode && row.IsVisible &&
                        ReferenceEquals(panel.list.ItemsSource, items) &&
                        ReferenceEquals(row.Content, item) ? new Rect(row.RenderSize) : Rect.Empty);
            }
            if (PictureCurrent() && SamePosition() && !before.bounds.IsEmpty && frame.Bounds.Contains(before.bounds))
            {
                var pixels = frame.PixelRect(before);
                pictureOutline = Outline.Add(panel.overlay, pen, () =>
                {
                    if (!PanelCurrent() || !PictureCurrent() || pixels.IsEmpty)
                        return Rect.Empty;
                    var image = frame.View.image;
                    var fit = Fit(panel.overlay, image);
                    if (fit.IsEmpty)
                        return Rect.Empty;
                    double scale = fit.Width / image.PixelWidth;
                    return new Rect(fit.X + pixels.X * scale, fit.Y + pixels.Y * scale,
                        pixels.Width * scale, pixels.Height * scale);
                });
            }
            if (rowOutline == null && pictureOutline == null)
            {
                Clear();
                return;
            }

            panel.picker.SelectionChanged += PickerChanged;
            panel.W.IsVisibleChanged += VisibilityChanged;
            panel.W.StateChanged += WindowChanged;
            panel.W.AddHandler(Keyboard.PreviewKeyUpEvent, new KeyEventHandler(KeyReleased), true);
            panel.W.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ButtonClicked), true);
            watching = true;
        }

        static Item Unique(View view, string label, string operation, ContextSpeech context = null)
        {
            if (view.truncated || view.crop != Int32Rect.Empty || string.IsNullOrEmpty(view.token))
                return null;
            var controls = view.items.Where(item => item != null && !string.IsNullOrEmpty(item.op));
            var hits = controls.Where(item => string.Equals(item.name?.Trim(), label, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (hits.Length != 1)
                return null;
            var match = hits[0];
            if (string.IsNullOrEmpty(match.rid) || Runbook.IsRisk(match.nativeName ?? label) ||
                match.hwnd == IntPtr.Zero && match.node == null || operation.Length > 0 && match.op != operation ||
                view.items.Count(item => item?.rid == match.rid) != 1)
                return null;
            // 只接受字面命中。重名、近音和可见名称前后缀只会阻止定位。
            if (controls.Any(item => item != match && item.name != null &&
                item.name.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0))
                return null;
            try
            {
                context = context ?? ContextSpeech.Capture(view, new[] { match.id });
                return context != null && !context.HasCompetingLabel(label) ? match : null;
            }
            catch (ArgumentException) { return null; }
            catch (RegexMatchTimeoutException) { return null; }
        }

        bool PictureCurrent() => frame.View.image != null && panel.overlay.IsVisible &&
            ReferenceEquals(panel.preview.Source, frame.View.image) && Fresh(frame.View.created, PictureAge) &&
            Fresh(authority.Origin, PictureAge) && !frame.Bounds.IsEmpty && frame.Bounds.Width > 0 && frame.Bounds.Height > 0;

        bool SamePosition()
        {
            positionProbe.Bounds = Rect.Empty;
            positionProbe.MarkPosition();
            return positionProbe.Bounds == frame.Bounds;
        }

        internal bool Visible => rowOutline != null || pictureOutline != null;

        internal void Check()
        {
            if (current == null)
                return;
            if (!PanelCurrent() || !SpeechTargetAvailable(target) || pictureOutline != null && !SamePosition())
            {
                Clear();
                return;
            }
            if (pictureOutline != null && !PictureCurrent())
                Remove(ref pictureOutline);
            if (rowOutline != null && rowOutline.Area().IsEmpty)
                Remove(ref rowOutline);
            if (pictureOutline == null && rowOutline == null)
                Clear();
        }

        void PickerChanged(object sender, SelectionChangedEventArgs e) => Clear();
        void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => Check();
        void WindowChanged(object sender, EventArgs e) => Check();
        void KeyReleased(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F8 && !PanelCurrent())
                Clear();
        }
        void ButtonClicked(object sender, RoutedEventArgs e)
        {
            if (!PanelCurrent())
                Clear();
        }

        internal void Clear()
        {
            if (current == null)
                return;
            current = null;
            if (watching)
            {
                watching = false;
                panel.picker.SelectionChanged -= PickerChanged;
                panel.W.IsVisibleChanged -= VisibilityChanged;
                panel.W.StateChanged -= WindowChanged;
                panel.W.RemoveHandler(Keyboard.PreviewKeyUpEvent, new KeyEventHandler(KeyReleased));
                panel.W.RemoveHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ButtonClicked));
            }
            Remove(ref rowOutline);
            Remove(ref pictureOutline);
        }

        static void Remove(ref Outline outline)
        {
            outline?.Layer.Remove(outline);
            outline = null;
        }

        internal sealed class Outline : Adorner
        {
            internal readonly AdornerLayer Layer;
            internal readonly Func<Rect> Area;
            readonly Pen pen;

            Outline(FrameworkElement element, AdornerLayer layer, Pen pen, Func<Rect> area) : base(element)
            {
                Layer = layer;
                this.pen = pen;
                Area = area;
                IsHitTestVisible = false;
                Focusable = false;
                IsClipEnabled = true;
                ClipToBounds = true;
            }

            internal static Outline Add(FrameworkElement element, Pen pen, Func<Rect> area)
            {
                var layer = AdornerLayer.GetAdornerLayer(element);
                if (layer == null)
                    return null;
                var outline = new Outline(element, layer, pen, area);
                layer.Add(outline);
                return outline;
            }

            protected override void OnRender(DrawingContext drawing)
            {
                var rect = Area();
                if (rect.IsEmpty || rect.Width < 4 || rect.Height < 4 || !AdornedElement.IsVisible)
                    return;
                rect.Inflate(-1.5, -1.5);
                drawing.DrawRoundedRectangle(null, pen, rect, 3, 3);
            }
        }
    }
}
