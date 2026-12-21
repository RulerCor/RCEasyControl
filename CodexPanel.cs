using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

sealed partial class PanelUI
{
    internal Func<CancellationToken, Task<CodexLink.Result>> CheckConnection = CodexLink.CheckAsync;
    internal Func<CodexLink.Result, bool, CancellationToken, Task<CodexLink.Result>> ChangeConnection = CodexLink.ChangeAsync;

    void ConnectionPanel()
    {
        if (mcp || InSheet || working || voiceCancel != null)
            return;
        BeginSheet("Codex 接入", "完成", Dismiss);
        Visible("Decline", false);
        // Opening a sheet never runs the CLI. Only an explicit check reveals an action.
        Line("连接后，Codex 可以请求访问一个窗口。每次共享都需要你选窗，实际操作仍需确认。无需配置任务模型。");
        var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var check = new Button { Name = "LinkCheck", Content = "检查接入状态", Margin = new Thickness(0, 0, 8, 6) };
        var change = new Button { Name = "LinkChange", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(check);
        row.Children.Add(change);
        Body.Children.Add(row);
        var details = new StackPanel { Margin = new Thickness(14, 10, 14, 12) };
        var heading = new TextBlock { Name = "LinkState", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, FontSize = 16 };
        var detail = new TextBlock { Name = "LinkAbout", TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 5, 0, 0) };
        var path = new TextBlock { Name = "LinkPath", TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 6, 0, 0), Opacity = .82 };
        details.Children.Add(heading);
        details.Children.Add(detail);
        details.Children.Add(path);
        var card = new Border
        {
            Child = details,
            Background = ColorOf("Paper"),
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = ColorOf("Line"),
            Margin = new Thickness(0, 3, 0, 8),
            Visibility = Visibility.Collapsed
        };
        Body.Children.Add(card);
        {
            Line("其他 MCP 客户端", true);
            Line("使用标准输入输出启动此程序，单独添加参数 --mcp。");
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var executable = new TextBox { Text = exe, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8) };
            AutomationPropertiesShim(executable, "MCP 启动程序路径");
            executable.GotKeyboardFocus += (s, e) => executable.SelectAll();
            Body.Children.Add(executable);
        }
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

        void State(string label, string info, string cli = null)
        {
            card.Visibility = Visibility.Visible;
            heading.Text = label;
            detail.Text = info;
            path.Text = string.IsNullOrEmpty(cli) ? "" : "Codex CLI   " + cli;
            path.Visibility = path.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            card.BringIntoView();
        }
        void Show(CodexLink.Result result, bool submitted = false)
        {
            current = submitted ? null : result;
            removing = false;
            check.Content = "重新检查";
            change.Visibility = Visibility.Collapsed;
            card.BorderBrush = ColorOf("Line");
            if (result == null)
            {
                State("无法确定当前状态", "请检查 Codex CLI 后重新查询。若刚才已提交操作，请先确认结果。");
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
                        active ? restart + "请在 Codex 中请求使用 rceasycontrol 选择窗口。"
                            : "可在 Codex 中启用，也可以从这里移除本副本的登记。", result.Path);
                    card.BorderBrush = active ? ColorOf("Ink") : ColorOf("Signal");
                    change.Content = "移除连接";
                    if (!submitted)
                        change.Visibility = Visibility.Visible;
                    break;
                case CodexLink.Status.Missing:
                    State(result.Changed ? "连接已移除" : "尚未连接", restart +
                        "点击「连接此副本」将通过下面的 CLI 在当前 Codex 配置中添加 rceasycontrol。" +
                        Environment.NewLine + System.Reflection.Assembly.GetExecutingAssembly().Location + " --mcp", result.Path);
                    change.Content = "连接此副本";
                    change.Background = ColorOf("Signal");
                    if (SystemParameters.HighContrast)
                        change.Foreground = SystemColors.HighlightTextBrush;
                    if (!submitted)
                        change.Visibility = Visibility.Visible;
                    break;
                case CodexLink.Status.Conflict:
                    State("已有其他同名配置", "请在 Codex 中核对 rceasycontrol 的启动路径和参数。原有设置会保留。", result.Path);
                    break;
                case CodexLink.Status.Busy:
                    State("正在处理其他接入操作", "请稍后重新检查。", result.Path);
                    break;
                case CodexLink.Status.MissingCli:
                    State("未找到 Codex CLI", "请先安装 Codex 桌面版，或将官方 CLI 添加到 PATH 后重新打开程序。");
                    break;
                default:
                    State("无法确定当前状态", "请在 Codex 中检查配置后重试。若刚才已提交操作，请先确认结果。", result.Path);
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
                    State("移除此副本的连接？", "会从当前 Codex 配置中删除 rceasycontrol 登记。已启动的会话请另行停止。", current.Path);
                    change.Content = "确认移除";
                    return;
                }
            }
            changing = modify;
            var job = pending = new CancellationTokenSource();
            check.IsEnabled = change.IsEnabled = false;
            change.ClearValue(Control.BackgroundProperty);
            change.ClearValue(Control.ForegroundProperty);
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
        check.Focus();
    }
}
