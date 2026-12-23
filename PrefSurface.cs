using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

sealed partial class PanelUI
{
    void PreferenceBrush(FrameworkElement element, DependencyProperty property, string resource, string fallback)
    {
        element.SetResourceReference(property, W.TryFindResource(resource) != null ? resource : fallback);
    }

    TextBlock PreferenceText(string text, double size = 15, bool strong = false)
    {
        var label = new TextBlock
        {
            Text = UiText.Text(text), FontSize = size, LineHeight = size * 1.52, TextWrapping = TextWrapping.Wrap,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        return label;
    }

    Border PreferenceGroup(FrameworkElement content)
    {
        var face = new Border
        {
            Child = content, Padding = new Thickness(14, 10, 14, 10), CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 10, 0, 10)
        };
        PreferenceBrush(face, Border.BackgroundProperty, "Crystal", "Surface");
        face.SetResourceReference(Border.BorderBrushProperty, "Line");
        return face;
    }

    Button PreferenceButton(string text, string id, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = UiText.Text(text), Style = (Style)W.FindResource("Ghost"), FontSize = 15,
            MinHeight = 44, MinWidth = 44, Margin = new Thickness(0, 2, 6, 2)
        };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += click;
        return button;
    }

    void PreferenceStatus(TextBlock label, string message, bool error = false, bool announce = true)
    {
        message = UiText.Text(message);
        bool changed = label.Text != message;
        label.Text = message;
        label.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        label.SetResourceReference(TextBlock.ForegroundProperty, error ? "Error" : "Ink");
        if (changed && announce && label.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
