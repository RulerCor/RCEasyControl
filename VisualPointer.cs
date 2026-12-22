using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

sealed class VisualPointer : Canvas
{
    internal const string OptionLabel = "显示动作指引";
    const double ArrowLength = 13, TipGap = 17;

    internal static void Add(Canvas canvas, Rect image, BitmapSource bitmap, PointAction action,
        bool review, bool animate)
    {
        string verb;
        switch (action.op)
        {
            case "click":
                verb = "点击落点";
                break;
            case "double":
                verb = "双击落点";
                break;
            case "drag":
                verb = "拖动方向";
                break;
            case "scroll":
                verb = action.delta > 0 ? "滚轮向上" : "滚轮向下";
                break;
            default:
                return;
        }
        bool drag = action.op == "drag";
        bool Contains(int x, int y) => x >= 0 && y >= 0 && x < bitmap.PixelWidth && y < bitmap.PixelHeight;
        if (!Contains(action.x, action.y) || drag && !Contains(action.endX, action.endY))
            return;

        double scale = image.Width / bitmap.PixelWidth;
        Point At(int x, int y) => new Point(image.Left + x * scale, image.Top + y * scale);
        var start = At(action.x, action.y);
        var end = drag ? At(action.endX, action.endY) : start;
        var layer = new VisualPointer { IsHitTestVisible = false, Clip = new RectangleGeometry(image) };
        // 圆环、中心点、拖动路径和用户标注都绘制在指引之上。
        SetZIndex(layer, -1);
        string accent = review ? "Success" : "Signal";
        layer.DrawArrow(image, start, end, animate && review && drag, accent);
        layer.DrawLabel(image, start, end, (review ? "待确认 · " : "预览 · ") + verb, accent);
        if (layer.Children.Count > 0)
            canvas.Children.Add(layer);
    }

    void DrawArrow(Rect image, Point start, Point end, bool animate, string accent)
    {
        var travel = end - start;
        double travelRoom = travel.Length - 2 * TipGap - ArrowLength;
        var points = travelRoom >= 5 ? Arrow(end, travel) : null;
        double approach = 0;
        if (points != null && Fits(image, points))
            approach = Math.Min(96, travelRoom);
        else
        {
            // 靠边时从图像内侧指向落点。
            var inward = new Vector(end.X < image.Left + image.Width / 2 ? -1 : 1,
                end.Y < image.Top + image.Height / 2 ? -1 : 1);
            points = Arrow(end, inward);
            if (!Fits(image, points))
                return;
        }
        var arrow = new Polygon { Points = points, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Bevel };
        arrow.SetResourceReference(Shape.FillProperty, accent);
        arrow.SetResourceReference(Shape.StrokeProperty, "Paper");
        Children.Add(arrow);
        if (animate && approach >= 10)
        {
            travel.Normalize();
            var offset = new TranslateTransform();
            arrow.RenderTransform = offset;
            var duration = TimeSpan.FromMilliseconds(240);
            offset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-travel.X * approach, 0, duration) { FillBehavior = FillBehavior.Stop });
            offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-travel.Y * approach, 0, duration) { FillBehavior = FillBehavior.Stop });
        }
    }

    static PointCollection Arrow(Point end, Vector towards)
    {
        towards.Normalize();
        var normal = new Vector(-towards.Y, towards.X);
        var tip = end - towards * TipGap;
        var tail = tip - towards * ArrowLength;
        return new PointCollection { tip, tail + normal * 6, tip - towards * 9, tail - normal * 6 };
    }

    static bool Fits(Rect image, PointCollection points)
    {
        image.Inflate(-1, -1);
        foreach (var point in points)
            if (!image.Contains(point))
                return false;
        return true;
    }

    void DrawLabel(Rect image, Point start, Point end, string caption, string accent)
    {
        var text = new TextBlock { Text = caption, FontSize = 16, FontWeight = FontWeights.SemiBold };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var badge = new Border
        {
            BorderThickness = new Thickness(3, 1, 1, 1),
            Padding = new Thickness(10, 5, 14, 5),
            Child = text
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Paper");
        badge.SetResourceReference(Border.BorderBrushProperty, accent);
        badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = badge.DesiredSize;
        image.Inflate(-6, -6);
        if (image.IsEmpty || size.Width > image.Width || size.Height > image.Height)
            return;
        var marks = new Rect(start, end);
        marks.Inflate(32, 32);
        var direction = end - start;
        var normal = new Vector(-direction.Y, direction.X) / Math.Max(1, direction.Length);
        double clearance = 32 + (Math.Abs(normal.X) * size.Width + Math.Abs(normal.Y) * size.Height) / 2;
        foreach (var top in new[] { image.Bottom - size.Height, image.Top })
        {
            foreach (var left in new[] { image.Right - size.Width, image.Left })
            {
                var box = new Rect(new Point(left, top), size);
                var center = new Point(left + size.Width / 2, top + size.Height / 2);
                if (marks.IntersectsWith(box) && Math.Abs(Vector.Multiply(center - start, normal)) <= clearance)
                    continue;
                SetLeft(badge, left);
                SetTop(badge, top);
                Children.Add(badge);
                return;
            }
        }
    }
}

sealed partial class PanelUI
{
    bool showVisualPointer;

    MenuItem VisualPointerOption()
    {
        var option = new MenuItem
        {
            Header = VisualPointer.OptionLabel,
            IsCheckable = true,
            IsChecked = showVisualPointer
        };
        option.Click += (s, e) =>
        {
            if (!CanvasReady)
                return;
            showVisualPointer = option.IsChecked;
            DrawMarker();
        };
        return option;
    }

    void AddReviewPreview(Review review)
    {
        var viewport = new Grid { Height = 198, ClipToBounds = true };
        viewport.SetResourceReference(Panel.BackgroundProperty, "Muted");
        var img = new Image { Source = review.Snapshot.View.image, Stretch = Stretch.Uniform };
        var marks = new Canvas { IsHitTestVisible = false };
        viewport.Children.Add(img);
        viewport.Children.Add(marks);
        bool shown = false;
        void Draw()
        {
            DrawOn(marks, review.Snapshot, review.Control, review.Pointer, null, true, !shown);
            shown |= showVisualPointer && marks.ActualWidth >= 1 && marks.ActualHeight >= 1;
        }
        marks.SizeChanged += (s, e) => Draw();
        Body.Children.Add(viewport);
        if (review.Pointer == null)
            return;

        var option = Flag(VisualPointer.OptionLabel, showVisualPointer);
        void Change()
        {
            showVisualPointer = option.IsChecked == true;
            DrawMarker();
            Draw();
        }
        option.Checked += (s, e) => Change();
        option.Unchecked += (s, e) => Change();
    }
}
