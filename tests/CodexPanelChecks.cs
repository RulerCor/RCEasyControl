using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static OffscreenPanelChecks;

internal static class CodexPanelChecks
{
    [STAThread]
    private static int Main(string[] args) => Run(args, nameof(CodexPanelChecks),
        OpenExplicitly, ConnectAndRemove, RefuseAndRecover, CloseDuringRead, CloseDuringWrite, FindWithKeyboard);

    static StackPanel Body(PanelUI panel) => panel.Get<StackPanel>("SheetBody");
    static Button Button(PanelUI panel, string name) => Body(panel).Children.OfType<WrapPanel>().Single()
        .Children.OfType<Button>().Single(b => b.Name == name);
    static string Detail(PanelUI panel, string name = "LinkState") => ((StackPanel)Body(panel).Children.OfType<Border>().Single().Child)
        .Children.OfType<TextBlock>().Single(b => b.Name == name).Text;
    static bool ActionAvailable(PanelUI panel) => Button(panel, "LinkChange").Visibility == Visibility.Visible;
    static CodexLink.Result Result(CodexLink.Status status, bool changed = false) =>
        CodexLink.Result.Preview(status, "fixture-cli", changed);

    static PanelUI Make(LocalStore store)
    {
        var panel = Create(store);
        panel.CheckConnection = token => throw new InvalidOperationException("No CLI access in a UI fixture.");
        panel.ChangeConnection = (before, add, token) => throw new InvalidOperationException("No registration access in a UI fixture.");
        panel.W.Show();
        return panel;
    }

    static async Task OpenExplicitly(LocalStore store)
    {
        var panel = Make(store);
        var target = SelectSyntheticTarget(panel);
        Input(panel).Text = "点击 查询";
        long original = Field<long>(panel, "revision");
        int reads = 0;
        panel.CheckConnection = token => { reads++; return Task.FromResult(Result(CodexLink.Status.Conflict)); };
        Click(panel, "Connect");
        await Drain();
        Require(reads == 0 && !ActionAvailable(panel) && Text(panel, "SheetTitle") == "Codex 接入", "Implicit query or write");
        Click(Button(panel, "LinkCheck"));
        Require(reads == 1 && !ActionAvailable(panel) && Detail(panel) == "已有其他同名配置", "Conflict allowed an edit");
        Require(Detail(panel, "LinkPath").Contains("fixture-cli"), "CLI path hidden");
        Click(panel, "Accept");
        Require(!Visible(panel, "Shade") && Input(panel).Text == "点击 查询" &&
                panel.Get<ComboBox>("Picker").SelectedItem == target && original == Field<long>(panel, "revision") &&
                panel.Shared == null && Field<Session>(panel, "task") == null, "Opening a sheet touched user work or permission");
    }

    static async Task ConnectAndRemove(LocalStore store)
    {
        var panel = Make(store);
        int edits = 0;
        bool correct = true;
        var current = Result(CodexLink.Status.Missing);
        panel.CheckConnection = token => Task.FromResult(current);
        panel.ChangeConnection = (before, add, token) =>
        {
            correct &= before == current && add == (edits == 0);
            edits++;
            return Task.FromResult(Result(add ? CodexLink.Status.Connected : CodexLink.Status.Missing, true));
        };
        Click(panel, "Connect");
        var check = Button(panel, "LinkCheck");
        var change = Button(panel, "LinkChange");
        Click(check);
        Require(edits == 0 && ActionAvailable(panel) && Detail(panel, "LinkAbout").Contains("--mcp"), "Missing preview");
        Click(change);
        Require(edits == 1 && correct && !ActionAvailable(panel) && Detail(panel) == "已连接此副本" &&
            Detail(panel, "LinkAbout").Contains("重启"), "Registration was not verified");
        current = Result(CodexLink.Status.Connected);
        Click(check);
        Click(change);
        Require(edits == 1 && (string)change.Content == "确认移除", "Premature removal");
        current = Result(CodexLink.Status.Disabled);
        Click(check);
        Require((string)change.Content == "移除连接" && Detail(panel).Contains("停用"), "A read kept the previous confirmation");
        Click(change);
        Require(edits == 1, "Single click removed a disabled registration");
        Click(change);
        await Drain();
        Require(edits == 2 && correct && Detail(panel) == "连接已移除" && !ActionAvailable(panel), "Removal or snapshot reuse");
    }

    static async Task RefuseAndRecover(LocalStore store)
    {
        var panel = Make(store);
        Click(panel, "Connect");
        var check = Button(panel, "LinkCheck");
        foreach (var status in new[] { CodexLink.Status.Busy, CodexLink.Status.MissingCli, CodexLink.Status.Unknown, CodexLink.Status.Conflict })
        {
            panel.CheckConnection = token => Task.FromResult(Result(status));
            Click(check);
            Require(!ActionAvailable(panel) && check.IsEnabled, "Unexpected action for " + status);
        }
        panel.CheckConnection = token => Task.FromException<CodexLink.Result>(new Exception("fixture-marker"));
        Click(check);
        await Drain();
        Require(Detail(panel) == "无法确定当前状态" && Detail(panel, "LinkPath") == "" &&
            !Detail(panel, "LinkAbout").Contains("fixture-marker") && !ActionAvailable(panel), "Diagnostic escaped");
        panel.CheckConnection = token => Task.FromResult(Result(CodexLink.Status.Missing));
        panel.ChangeConnection = (before, add, token) => Task.FromResult(Result(CodexLink.Status.Connected, false));
        Click(check);
        Click(Button(panel, "LinkChange"));
        Require(!ActionAvailable(panel) && Detail(panel) == "请重新核对", "Stale confirmation was accepted");
    }

    static async Task CloseDuringRead(LocalStore store)
    {
        var panel = Make(store);
        var read = new TaskCompletionSource<CodexLink.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken active = default;
        panel.CheckConnection = token => { active = token; return read.Task; };
        Click(panel, "Connect");
        var check = Button(panel, "LinkCheck");
        Click(check);
        Require(!check.IsEnabled && !active.IsCancellationRequested, "Read was not pending");
        Click(panel, "Dismiss");
        Require(active.IsCancellationRequested, "Closing did not cancel read");
        Click(panel, "Connect");
        read.SetResult(Result(CodexLink.Status.Missing));
        await Drain();
        Require(!ActionAvailable(panel) && Detail(panel) == "", "A late response changed another session");
    }

    static async Task CloseDuringWrite(LocalStore store)
    {
        var panel = Make(store);
        var write = new TaskCompletionSource<CodexLink.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken active = default;
        panel.CheckConnection = token => Task.FromResult(Result(CodexLink.Status.Missing));
        panel.ChangeConnection = (prior, add, token) => { active = token; return write.Task; };
        Click(panel, "Connect");
        Click(Button(panel, "LinkCheck"));
        Click(Button(panel, "LinkChange"));
        Require(!Button(panel, "LinkCheck").IsEnabled && !Button(panel, "LinkChange").IsEnabled, "Concurrent edit allowed");
        Click(panel, "Dismiss");
        Require(active.CanBeCanceled && !active.IsCancellationRequested, "Closing interrupted a submitted write");
        write.SetResult(Result(CodexLink.Status.Connected, true));
        await Drain();
        Require(!Visible(panel, "Shade"), "Late write reopened the sheet");
    }

    static async Task FindWithKeyboard(LocalStore store)
    {
        var panel = Make(store);
        Require(KeyEvent(panel, Key.K, control: true), "Search shortcut missed");
        Body(panel).Children.OfType<TextBox>().Single().Text = "MCP";
        Click(panel, "Accept");
        await Drain();
        Require(Text(panel, "SheetTitle") == "Codex 接入" && Detail(panel) == "", "MCP search failed");
    }
}
