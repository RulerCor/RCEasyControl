
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;

sealed partial class PanelUI
{
    static void ApplyInterfaceLanguage(Window window)
    {
        foreach (var pair in UiText.Resources())
            window.Resources[pair.Key] = pair.Value;
        window.Language = XmlLanguage.GetLanguage(UiText.Language);
    }

    void OpenLanguageChoices()
    {
        var language = new ComboBox
        {
            MinHeight = 44,
            ItemsSource = new[] { "简体中文", "English" },
            SelectedIndex = UiText.IsEnglish ? 1 : 0
        };
        AutomationProperties.SetName(language, UiText.Text("界面语言"));
        AutomationProperties.SetAutomationId(language, "PreferenceInterfaceLanguage");
        if (!BeginPreferenceChoices("界面语言",
            updated => updated.InterfaceLanguage = language.SelectedIndex == 1 ? UiText.English : UiText.Chinese,
            onSaved: updated =>
            {
                UiText.Select(updated.InterfaceLanguage);
                foreach (var desk in desks)
                {
                    ApplyInterfaceLanguage(desk.W);
                    if (desk.companion != null) ApplyInterfaceLanguage(desk.companion);
                    desk.RefreshStatusText();
                    if (desk.statusProblem) desk.SetMoment(Pulse.Stage.Fault);
                    desk.UpdateModelFace();
                    desk.RefreshCompanion();
                    desk.RefreshConversationLanguage();
                    desk.Adapt();
                }
                UpdateWorkspaces();
            })) return;
        Body.Children.Add(language);
    }
}
