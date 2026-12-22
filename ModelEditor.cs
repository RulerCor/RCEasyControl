using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Path = System.Windows.Shapes.Path;

sealed partial class PanelUI
{
    static TextBlock ModelText(string text, double size = 15, string brush = "Ink")
    {
        var label = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return label;
    }

    static StackPanel ModelField(string label, FrameworkElement control)
    {
        var field = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var text = ModelText(label);
        text.FontWeight = FontWeights.SemiBold;
        text.Margin = new Thickness(0, 0, 0, 4);
        AutomationProperties.SetLabeledBy(control, text);
        field.Children.Add(text);
        field.Children.Add(control);
        return field;
    }

    static Grid ModelFieldPair(FrameworkElement left, FrameworkElement right, bool widerLeft = false)
    {
        var row = new Grid();
        var first = new ColumnDefinition();
        var second = new ColumnDefinition();
        row.ColumnDefinitions.Add(first);
        row.ColumnDefinitions.Add(second);
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.Children.Add(left);
        row.Children.Add(right);

        void Arrange(bool columns)
        {
            first.Width = new GridLength(widerLeft ? 3 : 2, GridUnitType.Star);
            second.Width = columns ? new GridLength(widerLeft ? 2 : 3, GridUnitType.Star) : new GridLength(0);
            Grid.SetRow(right, columns ? 0 : 1);
            Grid.SetColumn(right, columns ? 1 : 0);
            right.Margin = new Thickness(columns ? 12 : 0, 0, 0, 10);
        }
        Arrange(false);
        row.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) Arrange(e.NewSize.Width >= (widerLeft ? 420 : 320));
        };
        return row;
    }

    FrameworkElement ModelWelcome()
    {
        var intro = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        void AdaptIntro(object s, SizeChangedEventArgs e) =>
            intro.Visibility = W.ActualHeight >= 500 ? Visibility.Visible : Visibility.Collapsed;
        intro.Loaded += (s,e) => { W.SizeChanged += AdaptIntro; AdaptIntro(null,null); };
        intro.Unloaded += (s,e) => W.SizeChanged -= AdaptIntro;
        var crystal = new Grid
        {
            Width = 77, Height = 54, IsHitTestVisible = false, ClipToBounds = true
        };
        var mark = new Viewbox { Width = 41, Height = 28, Child = crystal, Margin = new Thickness(10, 0, 0, 0) };
        DockPanel.SetDock(mark, Dock.Right);
        intro.Children.Add(mark);

        void Facet(string geometry, string resource, double opacity = 1)
        {
            var outline = Geometry.Parse(geometry);
            outline.Freeze();
            var face = new Path { Data = outline, Stretch = Stretch.None, Opacity = opacity };
            face.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, resource);
            crystal.Children.Add(face);
        }

        Facet("M0,51 L47,0 L76,0 L29,51 Z", "Tint");
        Facet("M18,44 L43,3 L59,26 Z", "Signal", 0.68);
        Facet("M18,44 L59,26 L52,46 Z", "Signal", 0.32);
        Facet("M43,3 L59,26 L51,24 Z", "Success");
        Facet("M56,49 L69,34 L68,45 Z", "Success", 0.72);

        var words = ModelText("连接后，直接说话或打字。", 17);
        words.VerticalAlignment = VerticalAlignment.Center;
        intro.Children.Add(words);
        return intro;
    }

    static Border ModelSummary(params TextBlock[] lines)
    {
        var content = new StackPanel();
        foreach (var line in lines)
        {
            line.Margin = new Thickness(0, 1, 0, 1);
            content.Children.Add(line);
        }
        var summary = new Border
        {
            Child = content, BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 4, 4, 4), Margin = new Thickness(0, 4, 0, 5)
        };
        summary.SetResourceReference(Border.BorderBrushProperty, "Signal");
        return summary;
    }
}
