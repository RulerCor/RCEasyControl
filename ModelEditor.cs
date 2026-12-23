using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

sealed partial class PanelUI
{
    static TextBlock ModelText(string text, double size = 15, string brush = "Ink")
    {
        var label = new TextBlock { Text = UiText.Text(text), FontSize = size, TextWrapping = TextWrapping.Wrap };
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
