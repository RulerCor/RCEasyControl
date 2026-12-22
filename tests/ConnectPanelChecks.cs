using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Client = McpProfiles.Client;

internal static class ConnectPanelChecks
{
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    const string VariableFolder = @"\${workspaceFolder}\";
    static readonly string Executable = Assembly.GetExecutingAssembly().Location;
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            Require(OnPrivateDesktop(), "请用 PrivateRun 在隔离桌面运行此测试。");
            bool variable = args.SequenceEqual(new[] { "--variable-path" });
            Require((variable || args.Length == 0) && Executable.Contains(VariableFolder) == variable,
                "请将变量路径测试副本放在 ${workspaceFolder} 目录下，并传入 --variable-path。");
            foreach (string name in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
                Environment.SetEnvironmentVariable("RCEASYCONTROL_" + name, null, EnvironmentVariableTarget.Process);

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                using (var fixture = new Fixture())
                {
                    Render(fixture);
                    Console.WriteLine("通过 WPF 渲染与可访问控件");
                    SwitchAndCopy(fixture, variable);
                    Console.WriteLine("通过 客户端切换、配置验证与模拟复制");
                    CodexIsolation(fixture);
                    Console.WriteLine("通过 Codex 入口独立性与重新打开");
                }
            }
            finally { app.Shutdown(); }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Render(Fixture f)
    {
        Require(f.Panel.Get<TextBlock>("SheetTitle").Text == "Codex 接入", "原有接入入口不可用。");
        Require((Client)f.Clients.SelectedValue == Client.Generic && f.Clients.Items.Count == 6, "初始 MCP 选项错误。");
        var peer = new ComboBoxAutomationPeer(f.Clients);
        Require(peer.GetName() == "MCP 客户端" && f.Clients.Focusable && f.Clients.IsTabStop, "客户端选择器缺少键盘或读屏入口。");
        Require(f.Snippet.IsReadOnly && f.Get<TextBox>("McpProfileCommand").IsReadOnly &&
            AutomationProperties.GetName(f.Snippet) == "PowerShell 启动命令" &&
            AutomationProperties.GetLiveSetting(f.Status) == AutomationLiveSetting.Polite, "配置字段或复制回执缺少可访问属性。");

        var drawer = f.Panel.Get<Border>("Drawer");
        Require(drawer.ActualWidth > 0 && drawer.ActualWidth <= f.Panel.W.ActualWidth &&
            f.Clients.ActualHeight >= 36 && f.Snippet.ActualHeight > 18 && f.Help.ActualHeight > 0,
            "紧凑宽度下的配置界面没有完成布局。");
        Require(VisualChildren(f.Clients).OfType<TextBlock>().Any(label => label.Text == "通用 MCP"),
            "下拉框未绘制所选客户端名称。");
        int width = (int)Math.Ceiling(drawer.ActualWidth);
        int height = (int)Math.Ceiling(drawer.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawer);
        var pixels = new int[width * height];
        bitmap.CopyPixels(pixels, width * sizeof(int), 0);
        Require(pixels.Any(pixel => pixel != 0 && pixel != pixels[0]), "隔离桌面上的 WPF 画面为空。");
        f.RequirePassive();
    }

    static void SwitchAndCopy(Fixture f, bool variable)
    {
        foreach (var option in McpProfiles.Options)
        {
            Client client = option.ClientId;
            f.Clients.SelectedValue = client;
            Require(f.Status.Text.Length == 0, "切换客户端后沿用了上次的复制回执。");
            bool rejected = variable && (client == Client.Cursor || client == Client.VSCodeEditor || client == Client.VSCodeCopilot);
            if (rejected)
            {
                int copies = f.Copied.Count;
                Require(f.Snippet.Text.Length == 0 && !f.CopyButton.IsEnabled &&
                    !f.Get<Button>("McpProfileCopyCommand").IsEnabled && f.Help.Text.Contains("通用 MCP"),
                    "客户端会展开路径变量时仍展示旧配置或缺少恢复说明。");
                Click(f.CopyButton);
                Require(f.Copied.Count == copies, "无效的客户端选项仍可复制。");
                continue;
            }

            var profile = McpProfiles.Create(client, Executable);
            bool generic = client == Client.Generic;
            Require(f.Snippet.Text.Replace("\r\n", "\n") == profile.Snippet && f.CopyButton.IsEnabled &&
                f.Help.Text.EndsWith(profile.Instructions, StringComparison.Ordinal), "配置或帮助未更新为当前客户端。");
            VerifySnippet(client, f.Snippet.Text);
            Click(f.CopyButton);
            Require(f.Copied.LastOrDefault() == profile.Snippet && f.Status.Text == "已复制。", "模拟复制的配置或回执错误。");
            var command = f.Get<TextBox>("McpProfileCommand");
            var copyPath = f.Get<Button>("McpProfileCopyCommand");
            Require(command.IsVisible == generic && copyPath.IsEnabled == generic, "程序路径应随通用配置显示。");
            if (generic)
            {
                Require(command.Text == Executable && f.Get<TextBlock>("McpProfileArguments").Text == "参数  --mcp",
                    "通用配置需要独立的程序路径和参数。");
                Click(copyPath);
                Require(f.Copied.Last() == Executable && f.Status.Text == "已复制程序路径。", "程序路径复制失败。");
            }
            if (client == Client.CodexCli)
                Require(f.Help.Text.Contains("可在上方检查同一条"), "Codex CLI 手动配置缺少登记入口提示。");
        }

        f.Clients.SelectedValue = null;
        Require(f.Snippet.Text.Length == 0 && !f.CopyButton.IsEnabled && f.Status.Text.Length == 0, "空选择保留了可复制内容。");
        f.Clients.SelectedValue = Client.Generic;
        int before = f.Copied.Count;
        f.ClipboardBusy = true;
        Click(f.CopyButton);
        Require(f.Copied.Count == before && f.Status.Text.Contains("请重试"), "模拟剪贴板被占用时未报告失败。");
        f.ClipboardBusy = false;
        Click(f.CopyButton);
        Require(f.Copied.Count == before + 1 && f.Status.Text == "已复制。", "模拟复制重试失败。");
        f.RequirePassive();
    }

    static void VerifySnippet(Client client, string text)
    {
        if (client == Client.Generic)
        {
            Require(text == "& '" + Executable.Replace("'", "''") + "' --mcp", "通用启动命令没有正确引用程序路径。");
            return;
        }
        if (client == Client.CodexCli)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            Require(lines.Length == 3 && lines[0] == "[mcp_servers.rceasycontrol]" &&
                lines[1].StartsWith("command = ", StringComparison.Ordinal) && lines[2].StartsWith("args = ", StringComparison.Ordinal),
                "Codex 手动配置的 TOML 结构错误。");
            Require(Json.Deserialize<string>(lines[1].Substring("command = ".Length)) == Executable &&
                Json.Deserialize<string[]>(lines[2].Substring("args = ".Length)).SequenceEqual(new[] { "--mcp" }),
                "Codex 手动配置的程序或参数错误。");
            return;
        }
        string key = client == Client.VSCodeEditor ? "servers" : "mcpServers";
        var data = Json.Deserialize<Dictionary<string, object>>(text);
        var entry = (Dictionary<string, object>)((Dictionary<string, object>)data[key])["rceasycontrol"];
        Require((string)entry["command"] == Executable &&
            ((IList)entry["args"]).Cast<string>().SequenceEqual(new[] { "--mcp" }), "JSON 配置的程序路径或参数错误。");
        if (client == Client.VSCodeEditor || client == Client.VSCodeCopilot)
            Require((string)entry["type"] == "stdio", "所选客户端需要 stdio 类型。");
        if (client == Client.VSCodeCopilot)
            Require(((IList)entry["tools"]).Cast<string>().SequenceEqual(new[] { "*" }), "Copilot 工具字段错误。");
    }

    static void CodexIsolation(Fixture f)
    {
        f.Clients.SelectedValue = Client.CodexCli;
        Click(f.CopyButton);
        var change = f.Get<Button>("LinkChange");
        Require(change.Visibility == Visibility.Collapsed && f.Checks == 0 && f.Changes == 0, "复制 TOML 触发了 Codex 管理操作。");

        Click(f.Get<Button>("LinkCheck"));
        Require(f.Checks == 1 && f.Changes == 0 && change.IsVisible && (string)change.Content == "连接此副本",
            "原有 Codex 检查未给出相应的显式操作。");
        f.Clients.SelectedValue = Client.Generic;
        Click(f.CopyButton);
        Require(f.Checks == 1 && f.Changes == 0 && change.IsVisible, "手动配置干扰了 Codex 登记状态。");
        Click(f.Panel.Get<Button>("Accept"));
        Require(!f.Panel.Get<Grid>("Shade").IsVisible && f.Panel.Shared == null &&
            !Directory.Exists(f.StoreDirectory) && f.Panel.Get<TextBox>("Input").Text == "fixture task",
            "打开或关闭接入页修改了窗口授权、任务内容或本地设置。");

        f.Open();
        Require(f.Checks == 1 && f.Changes == 0 && (Client)f.Clients.SelectedValue == Client.Generic &&
            f.Status.Text.Length == 0 && f.Get<Button>("LinkChange").Visibility == Visibility.Collapsed, "重新打开时沿用了上次的接入状态。");
    }

    static IEnumerable<DependencyObject> VisualChildren(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in VisualChildren(child))
                yield return descendant;
        }
    }

    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    sealed class Fixture : IDisposable
    {
        internal readonly string StoreDirectory = Path.Combine(Path.GetDirectoryName(Executable), "prefs-" + Guid.NewGuid().ToString("N"));
        internal readonly PanelUI Panel;
        internal readonly List<string> Copied = new List<string>();
        internal int Checks, Changes;
        internal bool ClipboardBusy;
        internal ComboBox Clients => Get<ComboBox>("McpProfileClient");
        internal Button CopyButton => Get<Button>("McpProfileCopy");
        internal TextBlock Help => Get<TextBlock>("McpProfileHelp");
        internal TextBlock Status => Get<TextBlock>("McpProfileStatus");
        internal TextBox Snippet => Get<TextBox>("McpProfileSnippet");

        internal Fixture()
        {
            Panel = new PanelUI(false, new LocalStore(StoreDirectory), deferEnumeration: true, windows: () => new List<Target>());
            Panel.VoiceFactory = () => throw new InvalidOperationException("fixture microphone");
            Panel.CheckConnection = token =>
            {
                Checks++;
                return Task.FromResult(CodexLink.Result.Preview(CodexLink.Status.Missing, "fixture-cli"));
            };
            Panel.ChangeConnection = (prior, add, token) =>
            {
                Changes++;
                return Task.FromResult(prior);
            };
            Panel.CopyMcpText = value =>
            {
                if (ClipboardBusy)
                    throw new ExternalException("fixture clipboard");
                Copied.Add(value);
            };
            var window = Panel.W;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -12000;
            window.Top = -12000;
            window.MinWidth = 420;
            window.Width = 448;
            window.Show();
            Panel.Get<TextBox>("Input").Text = "fixture task";
            Open();
        }

        internal void Open()
        {
            Click(Panel.Get<Button>("Connect"));
            Panel.W.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(Panel.W.UpdateLayout));
        }

        internal T Get<T>(string name) where T : FrameworkElement =>
            VisualChildren(Panel.Get<StackPanel>("SheetBody")).OfType<T>().Single(control => control.Name == name);

        internal void RequirePassive() =>
            Require(Checks == 0 && Changes == 0 && Panel.Shared == null && !Directory.Exists(StoreDirectory),
                "手动配置触发了登记、授权或本地设置写入。");

        public void Dispose() => Panel.W.Close();
    }

    static bool OnPrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        return desktop != IntPtr.Zero &&
            GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal);
    }

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
}
