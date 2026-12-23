using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

// A fixed-size status mark. Each stage has a readable resting shape and owns its animation.
sealed class Pulse : FrameworkElement
{
    internal enum Stage
    {
        Idle, Connecting, Listening, Composing, Thinking, Reading, Acting, Sent,
        Checking, Queued, Waiting, Reply, Success, Paused, Muted, Fault
    }

    internal static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        "Accent", typeof(Brush), typeof(Pulse), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        "Phase", typeof(double), typeof(Pulse), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    static readonly DependencyProperty AmplitudeProperty = DependencyProperty.Register(
        "Amplitude", typeof(double), typeof(Pulse), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    static readonly Point Center = new Point(16, 16);
    static readonly Geometry Facets = Shape("M9,12 L14,14 L15,22 Z M14,10 L20,13 L16,23 Z M20,12 L24,9 L22,18 L18,22 Z");
    static readonly Geometry PointerGlyph = Shape("M11,8 L23,16 L17,17 L14,23 Z");
    static readonly Geometry Frame = Shape("M13,9 H9 V13 M19,9 H23 V13 M9,19 V23 H13 M23,19 V23 H19");
    static readonly Geometry Reply = Shape("M10,10 H22 Q24,10 24,12 V19 Q24,21 22,21 H15 L11,24 V21 H10 Q8,21 8,19 V12 Q8,10 10,10 Z");
    static readonly Geometry Check = Shape("M9,16 L14,21 L23,11");
    static readonly Geometry Pause = Shape("M13,10 V22 M19,10 V22");
    static readonly Geometry Muted = Shape("M13,13 V11 A3,3 0 0 1 19,11 V16 M10,15 Q10,21 16,21 M22,16 L21,19 M16,21 V24 M8,8 L24,24");
    static readonly Geometry Fault = Shape("M16,9 V17 M16,22 V22.2");
    static readonly Geometry Review = Shape("M13,12 A3.4,3.4 0 1 1 18,15 Q16,16 16,18 M16,22 V22.2");
    static readonly Geometry Orbit = Shape("M16,2 A14,14 0 0 1 28.7,10.1");
    static readonly Transform SentOffset = Frozen(new TranslateTransform(2, 2));

    Brush penBrush;
    Pen outline, glyph;
    Size viewportSize;
    Transform viewport;
    double amplitude;
    bool reduced;
    internal Stage Current { get; private set; }
    internal double LevelValue => (double)GetValue(AmplitudeProperty);

    internal Pulse(Grid host = null)
    {
        IsHitTestVisible = false;
        Focusable = false;
        if (host != null)
        {
            SetResourceReference(AccentProperty, "Link");
            host.Children.Add(this);
        }
        IsVisibleChanged += (s, e) => RefreshAnimation(IsVisible);
    }

    internal static Stage VoiceStage(VoiceProgress progress) => progress switch
    {
        VoiceProgress.Transcribing => Stage.Composing,
        VoiceProgress.Interpreting => Stage.Thinking,
        _ => Stage.Listening
    };

    internal void Set(Stage next, bool noMotion, bool replay = false)
    {
        if (Current == next && reduced == noMotion && !replay) return;
        if (next != Stage.Listening || Current != Stage.Listening) Level(0);
        Current = next;
        reduced = noMotion;
        RefreshAnimation(true);
        InvalidateVisual();
    }

    void RefreshAnimation(bool play)
    {
        BeginAnimation(PhaseProperty, null);
        BeginAnimation(AmplitudeProperty, null);
        if (!play || reduced || !IsVisible) return;
        var loop = Current is Stage.Connecting or Stage.Composing or Stage.Thinking or Stage.Reading or Stage.Checking;
        if (!loop && Current is not (Stage.Acting or Stage.Sent or Stage.Success or Stage.Waiting or Stage.Reply or Stage.Fault)) return;
        BeginAnimation(PhaseProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(loop ? 1350 : 320))
        {
            RepeatBehavior = loop ? RepeatBehavior.Forever : new RepeatBehavior(1),
            FillBehavior = FillBehavior.Stop
        });
    }

    internal void Level(double percentage)
    {
        if (double.IsNaN(percentage) || (percentage > 0 && Current != Stage.Listening)) return;
        var value = Math.Sqrt(Math.Max(0, Math.Min(100, percentage)) / 100);
        if (value == amplitude && value != 0) return;
        var from = LevelValue;
        amplitude = value;
        SetValue(AmplitudeProperty, value);
        var duration = value > from ? 80 : 135;
        if (!reduced && IsVisible && Math.Abs(from - value) > .015)
            BeginAnimation(AmplitudeProperty, new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(duration))
            { FillBehavior = FillBehavior.Stop });
        else BeginAnimation(AmplitudeProperty, null);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var side = Math.Min(RenderSize.Width, RenderSize.Height);
        if (side <= 0) return;
        var brush = (Brush)GetValue(AccentProperty);
        if (brush == null) return;
        if (!ReferenceEquals(penBrush, brush))
        {
            penBrush = brush;
            outline = new Pen(brush, 1.2);
            glyph = new Pen(brush, 1.8)
            { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            // A mutable accent can still change through the resource or its subproperties.
            if (brush.IsFrozen)
            {
                outline.Freeze();
                glyph.Freeze();
            }
        }
        if (viewportSize != RenderSize)
        {
            viewportSize = RenderSize;
            var scale = side / 32;
            viewport = Frozen(new MatrixTransform(scale, 0, 0, scale,
                (viewportSize.Width - side) / 2, (viewportSize.Height - side) / 2));
        }
        var phase = (double)GetValue(PhaseProperty);
        dc.PushTransform(viewport);

        dc.PushOpacity(.09);
        dc.DrawEllipse(brush, null, Center, 14, 14);
        dc.Pop();
        dc.PushOpacity(.42);
        dc.DrawEllipse(null, outline, Center, 14, 14);
        dc.Pop();

        switch (Current)
        {
            case Stage.Listening:
                var level = LevelValue;
                for (int i = -2; i <= 2; i++)
                {
                    var half = 1.15 + (2 - Math.Abs(i)) * .65 + level * (6 - 1.65 * Math.Abs(i));
                    var x = 16 + i * 3.4;
                    dc.DrawLine(glyph, new Point(x, 16 - half), new Point(x, 16 + half));
                }
                break;
            case Stage.Connecting:
                DrawOrbit(dc, glyph, phase);
                dc.DrawEllipse(brush, null, Center, 1.65, 1.65);
                break;
            case Stage.Composing:
                for (int i = 0; i < 3; i++)
                {
                    double y = 11 + i * 5;
                    double lit = Math.Max(0, 1 - Math.Abs(i - phase * 3) / .9);
                    dc.PushOpacity(.65 + .35 * lit);
                    dc.DrawLine(glyph, new Point(10, y), new Point(22 - i * 2, y));
                    dc.Pop();
                }
                break;
            case Stage.Thinking:
                for (int i = -1; i <= 1; i++)
                {
                    double lift = phase > 0 ? Math.Max(0, Math.Sin((phase - .13 * (i + 1)) * Math.PI * 2)) * 2 : 0;
                    dc.DrawEllipse(brush, null, new Point(16 + i * 5, 16 - lift), 1.45, 1.45);
                }
                break;
            case Stage.Reading:
            case Stage.Checking:
                dc.DrawGeometry(null, glyph, Frame);
                if (Current == Stage.Checking)
                {
                    DrawOrbit(dc, outline, phase);
                    dc.DrawEllipse(null, outline, Center, 2.75, 2.75);
                }
                else
                {
                    var y = phase == 0 ? 16 : 12 + 8 * (.5 - .5 * Math.Cos(phase * Math.PI * 2));
                    dc.DrawLine(glyph, new Point(12, y), new Point(20, y));
                }
                break;
            case Stage.Acting:
            case Stage.Sent:
                if (Current == Stage.Sent)
                {
                    var radius = 3 + phase * 5;
                    dc.PushOpacity(1 - phase * .7);
                    dc.DrawEllipse(null, outline, new Point(12, 10), radius, radius);
                    dc.Pop();
                    dc.PushTransform(SentOffset);
                    dc.DrawGeometry(brush, null, PointerGlyph);
                    dc.Pop();
                }
                else
                {
                    var offset = -2 * Math.Sin(phase * Math.PI);
                    dc.PushTransform(new TranslateTransform(offset, -offset));
                    dc.DrawGeometry(brush, null, PointerGlyph);
                    dc.Pop();
                }
                break;
            case Stage.Queued:
                dc.DrawLine(glyph, new Point(10, 12), new Point(22, 12));
                dc.DrawLine(glyph, new Point(10, 16), new Point(22, 16));
                dc.DrawLine(glyph, new Point(10, 20), new Point(22, 20));
                break;
            case Stage.Idle:
                dc.DrawGeometry(brush, null, Facets);
                break;
            default:
                var shape = Current switch
                {
                    Stage.Waiting => Review, Stage.Reply => Reply, Stage.Success => Check,
                    Stage.Paused => Pause, Stage.Muted => Muted, _ => Fault
                };
                var bounce = 1 + .09 * Math.Sin(phase * Math.PI);
                dc.PushTransform(new ScaleTransform(bounce, bounce, 16, 16));
                dc.DrawGeometry(null, glyph, shape);
                dc.Pop();
                break;
        }
        dc.Pop();
    }

    void DrawOrbit(DrawingContext dc, Pen pen, double phase)
    {
        dc.PushTransform(new RotateTransform(360 * phase, 16, 16));
        dc.DrawGeometry(null, pen, Orbit);
        dc.Pop();
    }

    static Geometry Shape(string path)
    {
        return Frozen(Geometry.Parse(path));
    }

    static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
