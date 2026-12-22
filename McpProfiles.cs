using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static class McpProfiles
{
    internal enum Client
    {
        ClaudeDesktop, Cursor, VSCodeCopilot, VSCodeEditor, CodexCli, Generic
    }

    internal sealed class Option
    {
        internal Option(Client client, string displayName)
        {
            ClientId = client;
            DisplayName = displayName;
        }

        public Client ClientId
        {
            get;
        }
        public string DisplayName
        {
            get;
        }
    }

    internal sealed class Profile
    {
        internal Profile(string command, string snippet, string instructions)
        {
            Command = command;
            Snippet = snippet;
            Instructions = instructions;
        }

        internal string Command
        {
            get;
        }
        internal IReadOnlyList<string> Arguments => StdioArguments;
        internal string Snippet
        {
            get;
        }
        internal string Instructions
        {
            get;
        }
    }

    const string ServerName = "rceasycontrol";
    const string StdioArgument = "--mcp";
    static readonly IReadOnlyList<string> StdioArguments = Array.AsReadOnly(new[] { StdioArgument });
    static readonly char[] InvalidComponentCharacters = Path.GetInvalidFileNameChars();

    internal static IReadOnlyList<Option> Options
    {
        get;
    } = Array.AsReadOnly(new[]
    {
        new Option(Client.ClaudeDesktop, "Claude Desktop"),
        new Option(Client.Cursor, "Cursor"),
        new Option(Client.VSCodeCopilot, "VS Code（Copilot）"),
        new Option(Client.VSCodeEditor, "VS Code（编辑器配置）"),
        new Option(Client.CodexCli, "Codex CLI"),
        new Option(Client.Generic, "通用 MCP")
    });

    internal static Profile Create(Client client, string executablePath)
    {
        ValidatePath(executablePath);
        // 客户端在解析 JSON 后展开变量，转义 JSON 字符无法阻止展开。
        bool interpolatesPath = client == Client.VSCodeCopilot
            ? Regex.IsMatch(executablePath, @"\$(?:\{|[A-Za-z_])")
            : (client == Client.Cursor || client == Client.VSCodeEditor) &&
                executablePath.IndexOf("${", StringComparison.Ordinal) >= 0;
        if (interpolatesPath)
            throw new ArgumentException("该客户端可能将程序路径中的字符当作变量。请选择通用 MCP，或使用其他安装路径。", nameof(executablePath));

        switch (client)
        {
            case Client.ClaudeDesktop:
                return Json(executablePath, "mcpServers",
                    "在 Claude Desktop 的设置中打开「Developer → Edit Config」。",
                    "保存后完全退出并重新打开 Claude Desktop。");
            case Client.Cursor:
                return Json(executablePath, "mcpServers",
                    "在用户目录下打开或新建 .cursor\\mcp.json。",
                    "保存后重新打开 Cursor。");
            case Client.VSCodeCopilot:
                return Json(executablePath, "mcpServers",
                    "打开或新建用户目录下的 .copilot\\mcp-config.json。若已设置 COPILOT_HOME，请使用该目录。",
                    "保存后在 VS Code 中开启本机 Copilot 会话。",
                    stdio: true, copilot: true);
            case Client.VSCodeEditor:
                return Json(executablePath, "servers",
                    "在本机 VS Code 的命令面板选择「MCP: Open User Configuration」。",
                    "保存后用「MCP: List Servers」启动服务。",
                    stdio: true);
            case Client.CodexCli:
                string command = executablePath.Replace("\\", "\\\\");
                return new Profile(executablePath,
                    $"[mcp_servers.{ServerName}]\ncommand = \"{command}\"\nargs = [\"{StdioArgument}\"]",
                    "打开 Codex CLI 的 config.toml（默认位于用户目录下的 .codex，设置了 CODEX_HOME 时使用该目录）。"
                    + "加入下方配置段。已有同名配置段时，核对后更新。保存后开启新会话。");
            case Client.Generic:
                string literal = Regex.Replace(executablePath, "['\u2018\u2019\u201a\u201b]", match => match.Value + match.Value);
                return new Profile(executablePath, $"& '{literal}' {StdioArgument}",
                    $"添加标准输入输出（stdio）服务，名称填 {ServerName}。分别填写程序路径和参数。"
                    + "需要单行 PowerShell 启动命令时，复制下方片段。");
            default:
                throw new ArgumentOutOfRangeException(nameof(client));
        }
    }

    static Profile Json(string path, string root, string open, string afterSaving, bool stdio = false, bool copilot = false)
    {
        string command = new JavaScriptSerializer().Serialize(path);
        string fields = stdio ? "      \"type\": \"stdio\",\n" : "";
        string tools = copilot ? ",\n      \"tools\": [\"*\"]" : "";
        string snippet = "{\n" +
            $"  \"{root}\": {{\n" +
            $"    \"{ServerName}\": {{\n" +
            fields +
            $"      \"command\": {command},\n" +
            $"      \"args\": [\"{StdioArgument}\"]" + tools + "\n" +
            "    }\n  }\n}";
        return new Profile(path, snippet, open +
            $"新文件可复制整段。已有配置时，将 {ServerName} 合并到 {root} 对象中。若该对象不存在，请新增。若已有同名项，请先核对。" +
            afterSaving);
    }

    static void ValidatePath(string path)
    {
        const string invalidPath = "请使用本机程序的绝对 .exe 路径。";
        if (path == null)
            throw new ArgumentNullException(nameof(path), invalidPath);
        if (path.Length < 7 || "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz".IndexOf(path[0]) < 0 ||
            path[1] != ':' || path[2] != '\\' || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(invalidPath, nameof(path));

        foreach (string component in path.Substring(3).Split('\\'))
        {
            if (component.Length == 0 || component.EndsWith(".", StringComparison.Ordinal) ||
                component.EndsWith(" ", StringComparison.Ordinal) || component.IndexOfAny(InvalidComponentCharacters) >= 0)
                throw new ArgumentException(invalidPath, nameof(path));
        }
        for (int i = 3; i < path.Length; i++)
        {
            char c = path[i];
            if (char.IsHighSurrogate(c) && i + 1 < path.Length && char.IsLowSurrogate(path[i + 1]))
            {
                i++;
                continue;
            }
            if (char.IsSurrogate(c) || char.IsControl(c) || c == '\u2028' || c == '\u2029')
                throw new ArgumentException(invalidPath, nameof(path));
        }
    }
}
