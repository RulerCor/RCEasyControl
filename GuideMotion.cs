using System;
using System.Windows;
using System.Windows.Media;

// Feedback follows the dispatch clock. These samples never schedule or dispatch an action.
static class GuideMotion
{
    internal enum Gesture { Locate, Click, Double, Drag, Scroll, Up, Down, Type }
    internal const double CursorSize = 30, TargetMargin = 31, RouteMargin = 9;
    internal const double MaxFlight = 360, MaxRoute = 500;
    internal const int LandingMs = 180, DeliveryMs = 310, DoubleDeliveryMs = 360;

    internal static readonly SolidColorBrush Deep = Solid(0x13, 0x16, 0x15);
    internal static readonly SolidColorBrush Plate = Solid(0x1E, 0x22, 0x20);
    internal static readonly SolidColorBrush Paper = Solid(0xF7, 0xF9, 0xF5);
    internal static readonly SolidColorBrush Mint = Solid(0xA2, 0xDF, 0xC3);
    internal static readonly SolidColorBrush Lime = Solid(0xDC, 0xEC, 0xB4);
    static readonly Brush DarkMint = Solid(0x20, 0x64, 0x58);
    static readonly Pen ShadowEdge = Line(Deep, 4);
    static readonly Pen LightEdge = Line(Paper, 1.5);
    static readonly Pen DarkRing = Line(Deep, 3.6);
    static readonly Pen MintRing = Line(Mint, 1.4);
    static readonly Pen LimeRing = Line(Lime, 1.4);
    static readonly Pen CaptionGlyphBack = Line(Deep, 3);
    static readonly Pen CaptionGlyph = Line(Mint, 1.55);
    static readonly Pen CaptionGlyphSent = Line(Lime, 1.55);
    static readonly Pen Brackets = Line(Mint, 1.7);
    static readonly Pen BracketBack = Line(Deep, 3.1);
    static readonly Pen RouteBack = Dashes(Deep, 3.2, 2.2);
    static readonly Pen RouteFront = Dashes(Mint, 1.3, 7.1);
    static readonly Pen RouteSent = Dashes(Lime, 1.3, 7.1);
    static readonly Geometry ReadBack = Shape("M -2,-4 H -5 V -1 M 2,-4 H 5 V -1 M -5,1 V 4 H -2 M 5,1 V 4 H 2 M -1,0 H 1");
    // Leave the tip just clear of the diamond that marks the exact receiver point.
    static readonly Geometry Tip = Shape("M 3,3 L 25,10.1 L 17,14.45 L 21,21.1 L 17.5,25 L 12.7,17.9 L 7.2,21.3 Z");
    static readonly Geometry Face = Shape("M 3.7,3.85 L 23.7,10.3 L 12.6,11.75 Z");
    static readonly Geometry Bevel = Shape("M 3.7,3.85 L 12.6,11.75 L 7.45,19.8 Z M 12.8,15.4 L 17,14.8 L 20.1,20.9 L 17.65,23.7 Z");
    static readonly Geometry Ear = Shape("M 17.75,16.2 L 20.1,20.9 L 18.8,22.4 Z");
    static readonly Geometry Reticle = Shape("M -1,-0.45 L -1,-0.68 L -0.68,-1 L -0.45,-1"
        + " M 0.45,-1 L 0.68,-1 L 1,-0.68 L 1,-0.45 M 1,0.45 L 1,0.68 L 0.68,1 L 0.45,1"
        + " M -0.45,1 L -0.68,1 L -1,0.68 L -1,0.45");
    static readonly Geometry Diamond = Shape("M 0,-3.8 L 3.8,0 L 0,3.8 L -3.8,0 Z");
    static readonly Geometry WindowRail = Shape("M 0,1 L 4,0 L 28,0 L 26,0.62 L 10,0.62 L 7,1 Z");
    static readonly Geometry WindowShard = Shape("M 8,1 L 12,0 L 16,0 L 12,1 Z");
    static readonly Geometry[] Icons =
    {
        Shape("M -5,0 A 5,5 0 1 1 5,0 A 5,5 0 1 1 -5,0 M -1.3,0 L 1.3,0"),
        Shape("M -4.6,0 A 4.6,4.6 0 1 1 4.6,0 A 4.6,4.6 0 1 1 -4.6,0 M 0,-1.1 L 0,1.1"),
        Shape("M -6.3,0 A 3.5,3.5 0 1 1 0.7,0 A 3.5,3.5 0 1 1 -6.3,0 M 3,-3.5 A 3.5,3.5 0 0 1 3,3.5"),
        Shape("M -6,0 L 6,0 M 2.6,-3.4 L 6,0 L 2.6,3.4 M -6,-2.4 L -6,2.4"),
        Shape("M -3.4,-2.5 L 0,-5.4 L 3.4,-2.5 M -3.4,2.5 L 0,5.4 L 3.4,2.5"),
        Shape("M -4.1,-0.8 L 0,-4.2 L 4.1,-0.8 M -4.1,3.7 L 0,0.3 L 4.1,3.7"),
        Shape("M -4.1,-3.7 L 0,-0.3 L 4.1,-3.7 M -4.1,0.8 L 0,4.2 L 4.1,0.8"),
        Shape("M -3.3,-5.3 L 3.3,-5.3 M 0,-5.3 L 0,5.3 M -3.3,5.3 L 3.3,5.3")
    };

    internal static Gesture ForItem(string op) =>
        op == "set" ? Gesture.Type : op == "press" ? Gesture.Click : op == "scroll" ? Gesture.Scroll : Gesture.Locate;

    internal static double Ease(double t)
    {
        double rest = 1 - t;
        return 1 - rest * rest * rest;
    }

    internal static int FlightDuration(double distance, double scale) =>
        (int)Math.Min(175, 88 + distance / scale * 0.25);

    internal static Vector Bend(Point from, Point to, Rect clip, double scale)
    {
        Vector distance = to - from;
        var normal = new Vector(-distance.Y, distance.X);
        normal.Normalize();
        var middle = from + distance * 0.5;
        if (Vector.Multiply(new Point(clip.Left + clip.Width / 2, clip.Top + clip.Height / 2) - middle, normal) < 0)
            normal = -normal;
        return normal * Math.Min(13 * scale, distance.Length / 8);
    }

    internal static Point Flight(Point from, Point to, Vector bend, double t) =>
        from + (to - from) * t + bend * (4 * t * (1 - t));

    internal static Rect FlightExtent(Point from, Point to, Vector bend, double scale)
    {
        var area = new Rect(from, to);
        // Account for Bézier extrema with the full perpendicular deflection on both axes.
        area.Inflate(Math.Abs(bend.X) + CursorSize * scale, Math.Abs(bend.Y) + CursorSize * scale);
        return area;
    }

    internal static void DrawCursor(DrawingContext dc, bool sent, bool highContrast)
    {
        if (highContrast)
        {
            dc.DrawGeometry(SystemColors.WindowBrush, Line(SystemColors.WindowBrush, 3.7), Tip);
            dc.DrawGeometry(null, Line(SystemColors.WindowTextBrush, 1.6), Tip);
            return;
        }
        dc.DrawGeometry(Deep, ShadowEdge, Tip);
        dc.DrawGeometry(DarkMint, null, Bevel);
        dc.DrawGeometry(sent ? Lime : Mint, null, Face);
        dc.DrawGeometry(Lime, null, Ear);
        dc.DrawGeometry(null, LightEdge, Tip);
    }

    internal static void DrawTarget(DrawingContext dc, Point point, double scale, Gesture gesture, bool end,
        bool sent, double phase, bool highContrast)
    {
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, point.X, point.Y));
        Pen rim = highContrast ? Line(SystemColors.WindowTextBrush, 1.5) : sent ? LimeRing : MintRing;
        if (phase >= 0)
        {
            if (sent && gesture == Gesture.Double)
            {
                DrawWave(dc, rim, phase * 1.63);
                DrawWave(dc, rim, (phase - 0.37) * 1.59);
            }
            else if (sent && (gesture == Gesture.Up || gesture == Gesture.Down))
            {
                double y = (gesture == Gesture.Up ? -1 : 1) * (10 + 10 * Ease(phase));
                dc.PushOpacity(0.85 * (1 - phase));
                dc.PushTransform(new TranslateTransform(0, y));
                dc.DrawGeometry(null, CaptionGlyphBack, Icons[(int)gesture]);
                dc.DrawGeometry(null, rim, Icons[(int)gesture]);
                dc.Pop();
                dc.Pop();
            }
            else
                DrawWave(dc, rim, phase);
        }
        double radius = end ? 8 : 7;
        DrawReticle(dc, radius, highContrast ? Line(SystemColors.WindowBrush, 3.7) : DarkRing, rim);
        dc.DrawGeometry(rim.Brush, highContrast ? Line(SystemColors.WindowBrush, 1.2) : Line(Deep, 1.2), Diamond);
        dc.Pop();
    }

    static void DrawWave(DrawingContext dc, Pen rim, double phase)
    {
        if (phase < 0 || phase >= 1)
            return;
        double radius = 8.5 + 15 * Ease(phase);
        dc.PushOpacity(0.78 * (1 - phase));
        DrawReticle(dc, radius, DarkRing, rim);
        dc.Pop();
    }

    static void DrawReticle(DrawingContext dc, double radius, Pen backing, Pen front)
    {
        var shape = Reticle.Clone();
        shape.Transform = new ScaleTransform(radius, radius);
        dc.DrawGeometry(null, backing, shape);
        dc.DrawGeometry(null, front, shape);
    }

    internal static void DrawRoute(DrawingContext dc, Point start, Point end, double scale, bool sent, double phase, bool highContrast)
    {
        Vector distance = end - start;
        if (distance.Length <= 23 * scale)
            return;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, start.X, start.Y));
        Vector unit = distance;
        unit.Normalize();
        var first = (Point)(unit * 10);
        var last = (Point)(distance / scale - unit * 11);
        dc.DrawLine(highContrast ? Dashes(SystemColors.WindowBrush, 3.2, 2.2) : RouteBack, first, last);
        dc.DrawLine(highContrast ? Dashes(SystemColors.WindowTextBrush, 1.3, 7.1) : sent ? RouteSent : RouteFront, first, last);
        if (sent && phase >= 0)
        {
            var center = first + (last - first) * Ease(phase);
            dc.PushOpacity(0.85 * (1 - phase));
            dc.PushTransform(new TranslateTransform(center.X, center.Y));
            dc.DrawGeometry(Lime, DarkRing, Diamond);
            dc.Pop();
            dc.Pop();
        }
        dc.Pop();
    }

    internal static void DrawBrackets(DrawingContext dc, Rect area, double scale, bool edit, bool sent,
        double phase, bool highContrast)
    {
        var dark = highContrast ? SystemColors.WindowBrush : BracketBack.Brush;
        var light = highContrast ? SystemColors.WindowTextBrush : sent ? Lime : Brackets.Brush;
        var backing = Line(dark, BracketBack.Thickness * scale);
        var front = Line(light, Brackets.Thickness * scale);
        if (edit)
        {
            var chamfer = CutPlate(area, 3 * scale);
            dc.DrawGeometry(null, backing, chamfer);
            dc.DrawGeometry(null, front, chamfer);
            if (sent && phase >= 0 && !highContrast)
            {
                double length = Math.Min(29 * scale, area.Width / 3);
                double x = area.Left + (area.Width - length) * Ease(phase);
                dc.PushOpacity(0.82 * (1 - phase));
                dc.DrawLine(Line(Brushes.White, 2.25 * scale), new Point(x, area.Top), new Point(x + length, area.Top));
                dc.Pop();
            }
            return;
        }
        var corners = new StreamGeometry();
        using (var path = corners.Open())
        {
            double arm = Math.Min(10 * scale, Math.Min(area.Width, area.Height) / 3);
            Corner(area.TopLeft, 1, 1);
            Corner(area.TopRight, -1, 1);
            Corner(area.BottomLeft, 1, -1);
            Corner(area.BottomRight, -1, -1);
            void Corner(Point point, int x, int y)
            {
                path.BeginFigure(point + new Vector(0, arm * y), false, false);
                path.LineTo(point, true, false);
                path.LineTo(point + new Vector(arm * x, 0), true, false);
            }
        }
        dc.DrawGeometry(null, backing, corners);
        dc.DrawGeometry(null, front, corners);
    }

    internal static Geometry CutPlate(Rect box, double cut)
    {
        cut = Math.Min(cut, Math.Min(box.Width, box.Height) / 3);
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            path.BeginFigure(new Point(box.Left + cut, box.Top), true, true);
            path.LineTo(box.TopRight, true, false);
            path.LineTo(new Point(box.Right, box.Bottom - cut), true, false);
            path.LineTo(new Point(box.Right - cut, box.Bottom), true, false);
            path.LineTo(box.BottomLeft, true, false);
            path.LineTo(new Point(box.Left, box.Top + cut), true, false);
        }
        shape.Freeze();
        return shape;
    }

    internal static void DrawCaption(DrawingContext dc, Rect plate, double scale, Gesture gesture, bool sent,
        bool readBack, bool highContrast)
    {
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, plate.Left + 13 * scale, plate.Top + plate.Height / 2));
        Geometry icon = readBack ? ReadBack : Icons[(int)gesture];
        if (!highContrast)
            dc.DrawGeometry(null, CaptionGlyphBack, icon);
        dc.DrawGeometry(null, highContrast ? Line(SystemColors.WindowTextBrush, 1.8) : sent ? CaptionGlyphSent : CaptionGlyph, icon);
        dc.Pop();
    }

    internal static void DrawWindowCorner(DrawingContext dc, Size size, bool left, bool top, bool highContrast)
    {
        dc.PushClip(new RectangleGeometry(new Rect(size)));
        dc.PushTransform(new MatrixTransform(size.Width / 28 * (left ? 1 : -1), 0, 0,
            size.Height * (top ? 1 : -1), left ? 0 : size.Width, top ? 0 : size.Height));
        dc.DrawRectangle(highContrast ? SystemColors.WindowBrush : Deep, null, new Rect(0, 0, 28, 1));
        dc.DrawGeometry(highContrast ? SystemColors.WindowTextBrush : Mint, null, WindowRail);
        if (!highContrast)
            dc.DrawGeometry(Lime, null, WindowShard);
        dc.Pop();
        dc.Pop();
    }

    static SolidColorBrush Solid(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    static Pen Line(Brush brush, double width)
    {
        var pen = new Pen(brush, width)
        {
            StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat, DashCap = PenLineCap.Flat,
            LineJoin = PenLineJoin.Bevel
        };
        pen.Freeze();
        return pen;
    }

    static Pen Dashes(Brush brush, double width, double space)
    {
        var pen = Line(brush, width).Clone();
        pen.DashStyle = new DashStyle(new[] { 2.9 / width, space }, 0);
        pen.Freeze();
        return pen;
    }

    static Geometry Shape(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }
}
