using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

sealed partial class PanelUI
{
    internal Func<CancellationToken, Task<CodexLink.Result>> CheckConnection = CodexLink.CheckAsync;
    internal Func<CodexLink.Result, bool, CancellationToken, Task<CodexLink.Result>> ChangeConnection = CodexLink.ChangeAsync;
    internal Action<string> CopyMcpText = Clipboard.SetText;

    void ConnectionPanel()
    {
        if (mcp || InSheet || working || voiceCancel != null)
            return;
        BeginSheet("Codex 接入", "完成", BackSheet);
        Visible("Decline", false);
        // Opening a sheet never runs the CLI. Only an explicit check reveals an action.
        Line("在 Codex 中请求共享时，默认预选当前窗口。你可以更换窗口，核对可见内容后再允许共享。实际操作另行确认。");
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var check = McpAction("LinkCheck", "检查接入状态");
        check.SetResourceReference(Control.BackgroundProperty, "Muted");
        var change = McpAction("LinkChange", "");
        var keep = McpAction("LinkKeep", "保留连接");
        change.Visibility = keep.Visibility = Visibility.Collapsed;
        row.Children.Add(check);
        row.Children.Add(keep);
        row.Children.Add(change);
        Body.Children.Add(row);
        var details = new StackPanel();
        var heading = PreferenceText("", 16, true);
        heading.Name = "LinkState";
        AutomationProperties.SetLiveSetting(heading, AutomationLiveSetting.Polite);
        var detail = PreferenceText("");
        detail.Name = "LinkAbout";
        detail.Margin = new Thickness(0, 4, 0, 0);
        var path = PreferenceText("", 14);
        path.Name = "LinkPath";
        path.Margin = new Thickness(0, 5, 0, 0);
        path.SetResourceReference(TextBlock.ForegroundProperty, "Secondary");
        details.Children.Add(heading);
        details.Children.Add(detail);
        details.Children.Add(path);
        var card = PreferenceGroup(details);
        card.BorderThickness = new Thickness(3, 0, 0, 0);
        card.Margin = new Thickness(0, 2, 0, 8);
        card.Visibility = Visibility.Collapsed;
        Body.Children.Add(card);
        var profiles = AddMcpProfiles();
        CodexLink.Result current = null;
        CancellationTokenSource pending = null;
        bool dismissed = false, removing = false, changing = false;
        var previous = afterDismiss;
        afterDismiss = () =>
        {
            dismissed = true;
            // A submitted change can be in progress in the CLI. Let it verify
            // completion. A read can be cancelled when the user leaves the sheet.
            if (!changing)
                pending?.Cancel();
            previous?.Invoke();
        };

        void State(string label, string info, string cli = null, string accent = "Line")
        {
            card.Visibility = Visibility.Visible;
            detail.Text = info;
            path.Text = string.IsNullOrEmpty(cli) ? "" : "Codex CLI   " + cli;
            path.Visibility = path.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            card.SetResourceReference(Border.BorderBrushProperty, accent);
            PreferenceStatus(heading, label, accent == "Error");
            if (!profiles.IsKeyboardFocusWithin)
                row.BringIntoView();
        }
        void StyleChange(string style, bool danger = false)
        {
            change.SetResourceReference(FrameworkElement.StyleProperty, style);
            if (danger)
                change.SetResourceReference(Control.ForegroundProperty, "Error");
            else
                change.ClearValue(Control.ForegroundProperty);
        }
        void Show(CodexLink.Result result, bool submitted = false)
        {
            current = submitted ? null : result;
            removing = false;
            check.Content = UiText.Text("重新检查");
            change.Visibility = keep.Visibility = Visibility.Collapsed;
            StyleChange("Ghost");
            if (result == null)
            {
                State("无法确定当前状态", "请检查 Codex CLI 后重新查询。若刚才已提交操作，请先确认结果。", accent: "Error");
                return;
            }
            if (submitted && !result.Changed && (result.State == CodexLink.Status.Missing ||
                result.State == CodexLink.Status.Connected || result.State == CodexLink.Status.Disabled))
            {
                State("请重新核对", "登记状态或运行环境已改变。请再次检查接入状态后决定是否继续。", result.Path);
                return;
            }
            string restart = result.Changed ? "重启 Codex 或新建 CLI 会话后生效。" : "";
            switch (result.State)
            {
                case CodexLink.Status.Connected:
                case CodexLink.Status.Disabled:
                    bool active = result.State == CodexLink.Status.Connected;
                    State(active ? "已连接此副本" : "已登记，在 Codex 中停用",
                        active ? restart + "可以在 Codex 中请求选择并查看一个窗口。"
                            : "可在 Codex 中启用，也可以从这里移除本副本的登记。", result.Path,
                        active ? "Success" : "Line");
                    change.Content = UiText.Text("移除连接");
                    StyleChange("Ghost", true);
                    if (!submitted)
                        change.Visibility = Visibility.Visible;
                    break;
                case CodexLink.Status.Missing:
                    State(result.Changed ? "连接已移除" : "尚未连接", result.Changed ? restart :
                        "将此副本登记到当前 Codex 配置。" + Environment.NewLine +
                        System.Reflection.Assembly.GetExecutingAssembly().Location + " --mcp", result.Path,
                        result.Changed ? "Success" : "Line");
                    change.Content = UiText.Text("连接此副本");
                    StyleChange("Primary");
                    if (!submitted)
                        change.Visibility = Visibility.Visible;
                    break;
                case CodexLink.Status.Conflict:
                    State("已有其他同名配置", "请在 Codex 中核对 rceasycontrol 的启动路径和参数。", result.Path, "Error");
                    break;
                case CodexLink.Status.Busy:
                    State("正在处理其他接入操作", "请稍后重新检查。", result.Path);
                    break;
                case CodexLink.Status.MissingCli:
                    State("未找到 Codex CLI", "请先安装 Codex 桌面版，或将官方 CLI 添加到 PATH 后重新打开程序。", accent: "Error");
                    break;
                default:
                    State("无法确定当前状态", "请在 Codex 中检查配置后重试。若刚才已提交操作，请先确认结果。", result.Path, "Error");
                    break;
            }
        }
        async Task RequestLink(bool modify)
        {
            if (pending != null || dismissed || modify && current == null)
                return;
            bool connect = modify && current.State == CodexLink.Status.Missing;
            if (modify && !connect)
            {
                if (current.State != CodexLink.Status.Connected && current.State != CodexLink.Status.Disabled)
                    return;
                if (!removing)
                {
                    removing = true;
                    State("移除此副本的连接？", "会从当前 Codex 配置中删除 rceasycontrol 登记。已启动的会话请另行停止。", current.Path, "Error");
                    change.Content = UiText.Text("确认移除");
                    keep.Visibility = Visibility.Visible;
                    keep.Focus();
                    return;
                }
            }
            changing = modify;
            var job = pending = new CancellationTokenSource();
            check.IsEnabled = change.IsEnabled = false;
            keep.Visibility = Visibility.Collapsed;
            StyleChange("Ghost");
            State(!modify ? "正在检查" : connect ? "正在连接" : "正在移除",
                  modify ? "正在重新核对配置并检查操作结果。" : "只检查 rceasycontrol 登记，不会更改配置。");
            try
            {
                var result = modify ? await ChangeConnection(current, connect, job.Token) : await CheckConnection(job.Token);
                if (!dismissed)
                    Show(result, modify);
            }
            catch (Exception) { if (!dismissed) Show(null); }
            finally
            {
                pending = null;
                changing = false;
                job.Dispose();
                if (!dismissed)
                    check.IsEnabled = change.IsEnabled = true;
            }
        }
        check.Click += async (_, __) => await RequestLink(false);
        change.Click += async (_, __) => await RequestLink(true);
        keep.Click += (_, __) => { Show(current); change.Focus(); };
        check.Focus();
    }

    Button McpAction(string name, string label)
    {
        var button = new Button
        {
            Name = name, Content = label, FontSize = 15, MinHeight = 44,
            Margin = new Thickness(0, 0, 8, 4)
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "Ghost");
        return button;
    }

    StackPanel AddMcpProfiles()
    {
        var title = Line("手动配置客户端", true);
        title.Margin = new Thickness(0, 12, 0, 3);
        var section = new StackPanel();
        Body.Children.Add(section);
        var clients = new ComboBox
        {
            Name = "McpProfileClient",
            SelectedValuePath = nameof(ComboBoxItem.Tag),
            MinHeight = 44, FontSize = 15,
            Margin = new Thickness(0, 2, 0, 5)
        };
        foreach (var option in McpProfiles.Options)
            clients.Items.Add(new ComboBoxItem { Content = option.DisplayName, Tag = option.ClientId });
        AutomationPropertiesShim(clients, "MCP 客户端");
        section.Children.Add(clients);
        var help = PreferenceText("");
        help.Name = "McpProfileHelp";
        section.Children.Add(help);

        var details = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
        section.Children.Add(details);
        var fields = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        fields.Children.Add(PreferenceText("程序路径", 15, true));
        var command = ProfileTextBox("McpProfileCommand", "MCP 启动程序路径");
        fields.Children.Add(command);
        var arguments = PreferenceText("", 14);
        arguments.Name = "McpProfileArguments";
        arguments.Margin = new Thickness(0, 3, 0, 0);
        fields.Children.Add(arguments);
        details.Children.Add(fields);

        var snippet = ProfileTextBox("McpProfileSnippet", "MCP 配置片段");
        details.Children.Add(snippet);
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var copySnippet = McpAction("McpProfileCopy", "");
        var copyCommand = McpAction("McpProfileCopyCommand", "复制程序路径");
        buttons.Children.Add(copySnippet);
        buttons.Children.Add(copyCommand);
        details.Children.Add(buttons);
        var status = PreferenceText("");
        status.Name = "McpProfileStatus";
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        details.Children.Add(status);

        string executable = System.Reflection.Assembly.GetExecutingAssembly().Location;
        McpProfiles.Profile profile = null;
        void UpdateProfile()
        {
            profile = null;
            PreferenceStatus(status, "");
            details.Visibility = Visibility.Collapsed;
            command.Clear();
            arguments.Text = string.Empty;
            snippet.Clear();
            copySnippet.IsEnabled = copyCommand.IsEnabled = false;
            if (!((clients.SelectedItem as ComboBoxItem)?.Tag is McpProfiles.Client client))
            {
                help.Text = UiText.Text("请选择要手动配置的 MCP 客户端。");
                return;
            }
            bool generic = client == McpProfiles.Client.Generic;
            try
            {
                profile = McpProfiles.Create(client, executable);
            }
            catch (ArgumentException)
            {
                help.Text = generic
                    ? "当前程序路径无法生成配置。请从本机磁盘上的应用副本打开。"
                    : "当前程序路径无法用于此客户端。请尝试选择通用 MCP，或从不含变量式字符的本地安装路径打开。";
                return;
            }

            help.Text = client == McpProfiles.Client.CodexCli
                ? "可在上方检查同一条 rceasycontrol 登记。" + profile.Instructions
                : profile.Instructions;
            fields.Visibility = copyCommand.Visibility = generic ? Visibility.Visible : Visibility.Collapsed;
            if (generic)
            {
                command.Text = profile.Command;
                arguments.Text = UiText.Format("参数  {0}", string.Join(" ", profile.Arguments));
            }
            snippet.Text = profile.Snippet;
            AutomationPropertiesShim(snippet, generic ? "PowerShell 启动命令" : "MCP 配置片段");
            copySnippet.Content = generic ? UiText.Text("复制启动命令") : UiText.Text("复制配置");
            copySnippet.IsEnabled = true;
            copyCommand.IsEnabled = generic;
            details.Visibility = Visibility.Visible;
        }

        void Copy(string value, string confirmation)
        {
            if (string.IsNullOrEmpty(value))
                return;
            try
            {
                CopyMcpText(value);
                PreferenceStatus(status, confirmation);
            }
            catch (ExternalException)
            {
                PreferenceStatus(status, "暂时无法访问剪贴板。请重试，或选中文本后按 Ctrl+C。", true);
            }
            status.Dispatcher.InvokeAsync(() => { if (status.IsVisible) status.BringIntoView(); }, DispatcherPriority.Loaded);
        }

        clients.SelectionChanged += (s, e) => UpdateProfile();
        copySnippet.Click += (s, e) => Copy(profile?.Snippet, "已复制。");
        copyCommand.Click += (s, e) => Copy(copyCommand.IsEnabled ? profile?.Command : null, "已复制程序路径。");
        clients.SelectedValue = McpProfiles.Client.Generic;
        return section;
    }

    TextBox ProfileTextBox(string name, string label)
    {
        var box = new TextBox
        {
            Name = name,
            IsReadOnly = true,
            AcceptsReturn = true,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 124,
            VerticalContentAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 0, 0)
        };
        PreferenceBrush(box, Control.BackgroundProperty, "Field", "Paper");
        AutomationPropertiesShim(box, label);
        return box;
    }
}
