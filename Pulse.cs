using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

// A compact vector mark with separate bands. Only the active bands animate.
// It has no authority over a task and never estimates progress.
sealed class Pulse
{
    internal enum Stage { Idle, Listening, Composing, Reading, Thinking, Acting, Waiting, Success, Paused, Fault }
    readonly Grid host;
    readonly Viewbox symbol;
    readonly Canvas baseLayer;
    readonly RotateTransform orbit = new RotateTransform();
    readonly RotateTransform spin = new RotateTransform();
    readonly ScaleTransform breath = new ScaleTransform(1, 1);
    readonly System.Windows.Shapes.Path cue;
    Stage? showing;
    bool reduced;
    public Pulse(Grid parent)
    {
        host = parent;
        symbol = new Viewbox { Stretch = Stretch.Uniform, IsHitTestVisible = false };
        var root = new Canvas { Width = 168, Height = 128 };
        symbol.Child = root;
        parent.Children.Add(symbol);
        var halo = new System.Windows.Shapes.Ellipse
        {
            Width = 168, Height = 128,
            Fill = new RadialGradientBrush(new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(48, 69, 120, 255), 0.1),
                new GradientStop(Color.FromArgb(22, 133, 103, 255), 0.52),
                new GradientStop(Color.FromArgb(0, 66, 178, 255), 1)
            })
        };
        root.Children.Add(halo);
        baseLayer = new Canvas { Width = 168, Height = 128, RenderTransformOrigin = new Point(.5, .5), RenderTransform = breath };
        root.Children.Add(baseLayer);
        var full = new Canvas { Width = 168, Height = 128, RenderTransformOrigin = new Point(.5, .5), RenderTransform = orbit };
        baseLayer.Children.Add(full);
        full.Children.Add(Band("M38,63 C34,33 63,10 93,12 C126,14 142,42 134,69 C125,99 93,109 71,98 C95,108 122,81 119,55 C117,30 92,19 73,27 C52,36 51,56 58,72 C65,88 83,95 96,94 C71,110 42,94 38,63 Z",
            "#0ABEF4", "#2760EC", "#7941E2", "#C567FF", .96, 0));
        full.Children.Add(Band("M38,55 C50,28 74,24 91,40 C109,57 103,81 124,86 C109,101 96,90 87,77 C74,58 64,46 54,54 C34,71 65,116 102,99 C68,129 21,95 38,55 Z",
            "#36DBEC", "#0187F0", "#4649E7", "#9958FB", .95, 18));
        var layer = new Canvas { Width = 168, Height = 128, RenderTransformOrigin = new Point(.5, .5), RenderTransform = spin };
        full.Children.Add(layer);
        layer.Children.Add(Band("M33,60 C39,27 74,12 92,21 C118,33 102,65 90,80 C76,98 67,100 69,108 C36,104 23,76 33,60 Z M46,56 C33,85 62,104 76,85 C93,68 105,37 88,28 C68,19 50,43 46,56 Z",
            "#13D0E9", "#0F8CFF", "#86CBFF", "#946AFF", .83, -20));
        layer.Children.Add(Band("M45,29 C74,6 110,16 125,46 C143,81 117,114 88,115 C59,116 43,85 48,66 C47,102 96,111 116,84 C135,56 100,4 45,29 Z",
            "#49DBFD", "#4BB0FF", "#634BF1", "#D987F8", .94, 10));
        layer.Children.Add(Band("M69,15 C115,4 143,40 133,72 C131,37 106,10 69,15 Z M36,78 C49,107 84,118 110,104 C87,123 46,114 36,78 Z",
            "#3DD6EF", "#177CF6", "#953FE7", "#FF90F4", .86, 20));
        cue = new System.Windows.Shapes.Path { StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, StrokeThickness = 6, Stretch = Stretch.None };
        root.Children.Add(cue);
        parent.IsVisibleChanged += (s, e) =>
        {
            if (!parent.IsVisible) Halt();
            else if (showing.HasValue) Set(showing.Value, reduced, true);
        };
        parent.Unloaded += (s, e) => Halt();
    }
    static System.Windows.Shapes.Path Band(string data, string a, string b, string c, string d, double opacity, double angle)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        var fill = new LinearGradientBrush(new GradientStopCollection
        {
            new GradientStop((Color)ColorConverter.ConvertFromString(a),0),
            new GradientStop((Color)ColorConverter.ConvertFromString(b),.32),
            new GradientStop((Color)ColorConverter.ConvertFromString(c),.68),
            new GradientStop((Color)ColorConverter.ConvertFromString(d),1)
        }, angle);
        fill.Freeze();
        return new System.Windows.Shapes.Path { Data = geometry, Fill = fill, Opacity = opacity };
    }
    static void Turn(RotateTransform transform, double start, double end, int ms, bool loop = false)
    {
        transform.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(start, end, TimeSpan.FromMilliseconds(ms))
        {
            RepeatBehavior = loop ? RepeatBehavior.Forever : new RepeatBehavior(1),
            EasingFunction = loop ? null : new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }
    void Halt()
    {
        spin.BeginAnimation(RotateTransform.AngleProperty, null);
        orbit.BeginAnimation(RotateTransform.AngleProperty, null);
        breath.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        breath.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        cue.BeginAnimation(UIElement.OpacityProperty, null);
    }
    public void Level(double peak)
    {
        if (reduced || showing != Stage.Listening || !host.IsVisible)
            return;
        var scale = .89 + Math.Min(100, Math.Max(0, peak)) * .0023;
        EaseScale(scale, 105);
    }
    void EaseScale(double value, int milliseconds)
    {
        var animation = new DoubleAnimation(breath.ScaleX, value, TimeSpan.FromMilliseconds(milliseconds))
        { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        breath.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        breath.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }
    public void Set(Stage stage, bool noMotion, bool reset = false)
    {
        if (!reset && showing == stage && reduced == noMotion)
            return;
        double initial = orbit.Angle, startSpin = spin.Angle;
        var previous = showing;
        showing = stage;
        reduced = noMotion;
        Halt();
        bool finished = stage == Stage.Success;
        bool alert = stage == Stage.Fault || stage == Stage.Paused;
        bool waiting = stage == Stage.Waiting;
        cue.Data = finished ? Geometry.Parse("M65,64 L78,77 102,51") :
            alert ? Geometry.Parse("M84,48 L84,65 M84,79 L84,80") :
            waiting ? Geometry.Parse("M76,52 L76,76 M92,52 L92,76") : null;
        cue.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, finished ? "Success" : alert ? "Error" : "Link");
        baseLayer.Opacity = finished || alert || waiting ? .24 : 1;
        baseLayer.Visibility = SystemParameters.HighContrast && cue.Data != null ? Visibility.Hidden : Visibility.Visible;
        orbit.Angle = spin.Angle = 0;
        if (noMotion || !host.IsVisible) return;
        if (stage == Stage.Thinking || stage == Stage.Composing || stage == Stage.Reading || stage == Stage.Acting)
        {
            Turn(orbit, initial, initial + 360, stage == Stage.Acting ? 1900 : 3300, true);
            Turn(spin, startSpin, startSpin - 360, stage == Stage.Thinking ? 2100 : 3560, true);
        }
        else
        {
            double Short(double v) => v - Math.Round(v / 360) * 360;
            Turn(orbit, previous == null ? -24 : Short(initial), 0, 300);
            Turn(spin, Short(startSpin), 0, 270);
            if (cue.Data != null)
                cue.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
            if (stage == Stage.Listening) EaseScale(.89, 125);
        }
    }
}
