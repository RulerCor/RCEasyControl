using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static OffscreenPanelChecks;

internal static class WorkspaceChecks
{
    [STAThread]
    private static int Main(string[] args) => Run(args, nameof(WorkspaceChecks),
        CreatesBlankAndCopiesOnlyDraft, UpdatesTaskListAfterClose);

    private static async Task CreatesBlankAndCopiesOnlyDraft(LocalStore store)
    {
        var parent = Create(store);
        parent.W.Show();
        var target = SelectSyntheticTarget(parent);
        var grant = new Session(target, true, false, false, false);
        parent.Shared = grant;
        Input(parent).Text = "合成的模型任务草稿";
        parent.Get<RadioButton>("Model").IsChecked = true;
        parent.Get<CheckBox>("Dry").IsChecked = false;
        parent.Get<CheckBox>("Strict").IsChecked = false;
        parent.Get<CheckBox>("Picture").IsChecked = true;
        parent.Get<CheckBox>("Ocr").IsChecked = true;
        parent.Get<CheckBox>("Points").IsChecked = true;

        Require(KeyEvent(parent, Key.N, control: true), "Ctrl+N did not handle new task creation");
        var keyboardChild = Panels().Single(panel => panel != parent);
        AssertChild(keyboardChild, "", false, "Ctrl+N");
        Require(Panels().All(panel => TaskCount(panel, 2)), "Both workspaces must display the new window count");

        Click(parent, "Parallel");
        Require(Visible(parent, "Shade") && !parent.Get<Grid>("Workspace").IsEnabled &&
            Text(parent, "SheetTitle") == "并行任务", "The parallel task sheet did not open");
        Click(parent, "Accept");
        var sheetChild = Panels().Single(panel => panel != parent && panel != keyboardChild);
        AssertChild(sheetChild, "", false, "New task button");
        Require(!Visible(parent, "Shade") && parent.Get<Grid>("Workspace").IsEnabled,
            "Creating a new task did not restore the workspace behind the sheet");

        Click(parent, "Parallel");
        var copy = parent.Get<StackPanel>("SheetBody").Children.OfType<Button>()
            .Single(button => Equals(button.Content, "在新窗口中复用当前草稿"));
        Click(copy);
        var copyChild = Panels().Single(panel => panel != parent && panel != keyboardChild && panel != sheetChild);
        AssertChild(copyChild, "合成的模型任务草稿", true, "Copy draft button");
        Input(copyChild).Text = "副本独立编辑";
        await Drain();
        Require(Input(parent).Text == "合成的模型任务草稿" && parent.Shared == grant && grant.Active &&
            parent.Get<ComboBox>("Picker").SelectedItem == target && Panels().All(panel => TaskCount(panel, 4)),
            "Creating or editing child tasks modified the original grant, target, draft, or window count");
    }

    private static async Task UpdatesTaskListAfterClose(LocalStore store)
    {
        var parent = Create(store);
        parent.W.Show();
        Require(KeyEvent(parent, Key.N, control: true), "Ctrl+N did not create a second task");
        var other = Panels().Single(panel => panel != parent);
        Click(parent, "Parallel");
        var rows = parent.Get<StackPanel>("SheetBody").Children.OfType<DockPanel>().ToArray();
        Require(rows.Length == 2, "The task sheet must show both task windows");
        var open = rows.SelectMany(row => row.Children.OfType<Button>()).Single(button => Equals(button.Content, "查看"));
        Require(open.IsEnabled, "An open window should be available in the task list");

        other.W.Close();
        await WaitUntil(() => !open.IsEnabled, "closed workspace is disabled in the open task list");
        Require(Panels().Single() == parent && TaskCount(parent, 1) && parent.W.Title == "RCEasyControl" &&
            rows.SelectMany(row => row.Children.OfType<StackPanel>()).SelectMany(info => info.Children.OfType<TextBlock>())
                .Any(text => text.Text == "已关闭"), "The sheet or remaining task window did not reflect the close");
        Require(KeyEvent(parent, Key.Escape) && !Visible(parent, "Shade") && parent.Get<Grid>("Workspace").IsEnabled,
            "Esc did not dismiss the task list and restore the main controls");
    }

    private static void AssertChild(PanelUI panel, string draft, bool model, string entryPoint)
    {
        Require(panel.W.IsVisible && !panel.W.IsActive && !panel.W.ShowActivated && !panel.W.ShowInTaskbar &&
            panel.W.Left < -1000 && panel.W.Top < -1000, "The test task window must stay offscreen and inactive");
        var local = panel.Get<RadioButton>("Local").IsChecked;
        var modelMode = panel.Get<RadioButton>("Model").IsChecked;
        Require(Input(panel).Text == draft && modelMode == model && local == !model,
            $"{entryPoint} produced draft=[{Input(panel).Text}], Local={local}, Model={modelMode}");
        Require(panel.Shared == null && Field<Session>(panel, "task") == null &&
            panel.Get<ComboBox>("Picker").SelectedItem == null && !Field<bool>(panel, "working"),
            "A new task inherited a target, grant, or execution state");
        Require(panel.Get<CheckBox>("Dry").IsChecked == true && panel.Get<CheckBox>("Strict").IsChecked == true &&
            panel.Get<CheckBox>("Picture").IsChecked == false && panel.Get<CheckBox>("Ocr").IsChecked == false &&
            panel.Get<CheckBox>("Points").IsChecked == false, "A new task inherited permissive switches");
    }

    private static bool TaskCount(PanelUI panel, int count) =>
        Equals(panel.Get<Button>("Parallel").Content, count == 1 ? "并行任务" : "并行任务  " + count);
}
