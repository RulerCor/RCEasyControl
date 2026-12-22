using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

// The three facets represent a pending operation. Only the microphone's
// measured envelope moves the bars. A stopped window needs no frame timer.
sealed class Pulse
{
    internal enum Stage { Idle, Listening, Composing, Reading, Thinking, Acting, Waiting, Success, Paused, Fault }
    readonly Grid host;
    readonly Canvas field = new Canvas { Width = 40, Height = 40, IsHitTestVisible = false };
    readonly Path[] facets = new Path[3];
    readonly ScaleTransform[] bars = new ScaleTransform[5];
    readonly Path symbol;
    readonly Canvas levels = new Canvas { Width = 40, Height = 40, IsHitTestVisible = false };
    Stage? state;
    bool reduced, lit;
    public Pulse(Grid parent)
    {
        host = parent;
        host.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = field, IsHitTestVisible = false });
        Path Gem(string data, string color)
        {
            var shape = new Path { Data = Geometry.Parse(data), Stretch = Stretch.None };
            shape.SetResourceReference(Shape.FillProperty,color);
            field.Children.Add(shape);
            return shape;
        }
        facets[0] = Gem("M2 10 L15 15 L19 33 L10 25 Z", "Link");
        facets[1] = Gem("M12 7 L26 14 L21 37 L17 21 Z", "Hot");
        facets[2] = Gem("M24 12 L38 3 L32 24 L23 34 L28 15 Z", "Signal");
        symbol = Gem("M0 0","Link");
        field.Children.Add(levels);
        for (int i=0;i<bars.Length;i++)
        {
            var column = new Rectangle { Width = 4, Height = 30, RenderTransformOrigin = new Point(.5,.5),
                RenderTransform = bars[i] = new ScaleTransform(1,.1), IsHitTestVisible = false };
            column.SetResourceReference(Shape.FillProperty,i == 2 ? "Hot" : "Link");
            Canvas.SetLeft(column,4 + i*7);
            Canvas.SetTop(column,5);
            levels.Children.Add(column);
        }
        host.IsVisibleChanged += (s,e) =>
        {
            if (state != null) Set(state.Value,reduced,true);
        };
        Set(Stage.Idle,true);
    }

    public void Level(double peak)
    {
        if (state != Stage.Listening || reduced || !host.IsVisible || double.IsNaN(peak)) return;
        double level = Math.Sqrt(Math.Max(0,Math.Min(100,peak))*.01);
        for (int i=0;i<bars.Length;i++)
        {
            var z = bars[i];
            double next = .12 + level * (.92 - Math.Abs(i-2)*.3);
            double previous = z.ScaleY;
            if (Math.Abs(previous - next) < .018) continue;
            z.ScaleY = next;
            z.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(previous,next,TimeSpan.FromMilliseconds(next > previous ? 68 : 146))
                { FillBehavior = FillBehavior.Stop });
        }
    }

    public void Set(Stage next,bool noMotion,bool reset=false)
    {
        bool flicker = !noMotion && host.IsVisible && next == Stage.Thinking;
        if (!reset && state == next && reduced == noMotion && flicker == lit) return;
        state = next;
        reduced = noMotion;
        lit = flicker;
        levels.Visibility = next == Stage.Listening ? Visibility.Visible : Visibility.Collapsed;
        foreach (var bar in bars)
        {
            bar.BeginAnimation(ScaleTransform.ScaleYProperty,null);
            bar.ScaleY = noMotion ? .6 : .13;
        }
        for (int i=0;i<facets.Length;i++)
        {
            var item = facets[i];
            item.BeginAnimation(UIElement.OpacityProperty,null);
            item.Visibility = next == Stage.Thinking || next == Stage.Idle ? Visibility.Visible : Visibility.Collapsed;
            if (!lit) continue;
            item.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(.42,1,TimeSpan.FromMilliseconds(545))
            {
                BeginTime = TimeSpan.FromMilliseconds(i*115), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
        }
        string path = next switch
        {
            Stage.Composing => "M5 8 H35 V12 H5Z M5 18 H30 V22 H5Z M5 28 H23 V32 H5Z",
            Stage.Reading => "M2 4 H14 V7 H5 V16 H2Z M26 4 H38 V16 H35 V7 H26Z M2 24 H5 V33 H14 V36 H2Z M26 33 H35 V24 H38 V36 H26Z M9 18 H31 V22 H9 Z",
            Stage.Acting => "M5 3 L36 17 L24 20 L33 30 L27 35 L18 24 L13 35 Z",
            Stage.Waiting or Stage.Paused => "M9 6 H16 V34 H9Z M24 6 H31 V34 H24Z",
            Stage.Success => "M3 20 L7 16 16 25 33 7 37 11 16 33Z",
            Stage.Fault => "M16 5 H24 L22 25 H18Z M17 29 H23 V35 H17Z",
            _ => null
        };
        symbol.Visibility = path == null ? Visibility.Collapsed : Visibility.Visible;
        if (path != null)
        {
            symbol.Data = Geometry.Parse(path);
            symbol.SetResourceReference(Shape.FillProperty,next == Stage.Fault ? "Error" :
                next == Stage.Paused || next == Stage.Waiting || next == Stage.Success ? "Hot" : "Link");
        }
    }
}
