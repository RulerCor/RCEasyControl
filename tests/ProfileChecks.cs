using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Client = McpProfiles.Client;

static class ProfileChecks
{
    const string PlainPath = @"C:\Program Files\Fixture\new\tools\RCEasyControl.exe";
    const string SpecialPath = @"d:\中文 😀 O'Brien ‘左右’ ‚低‛ & ` $(保持原样) %TEMP%! [括号] #;=+\RCEasyControl.EXE";
    const string VariablePath = @"D:\Fixture\${workspaceFolder}\RCEasyControl.exe";
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 1 && args[0] == "--emit-fixtures")
        {
            // 供独立的 TOML 和 PowerShell 解析器验证，输出只含虚构路径。
            Console.WriteLine(Json.Serialize(new[] { PlainPath, SpecialPath, VariablePath }.Select(path => new
            {
                Path = path,
                Codex = McpProfiles.Create(Client.CodexCli, path).Snippet,
                PowerShell = McpProfiles.Create(Client.Generic, path).Snippet
            })));
            return 0;
        }

        var checks = new Action[]
        {
            CheckOptions, CheckClaudeAndCursor, CheckVSCode, CheckCodex,
            CheckPowerShell, CheckClientExpansion, CheckInvalidPaths
        };
        foreach (var check in checks)
        {
            try
            {
                check();
                Console.WriteLine("通过 {0}", check.Method.Name);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("失败 {0}\n{1}", check.Method.Name, error);
                return 1;
            }
        }
        Console.WriteLine("全部通过，共 {0} 组。", checks.Length);
        return 0;
    }

    static void CheckOptions()
    {
        var options = McpProfiles.Options;
        var values = Enum.GetValues(typeof(Client)).Cast<Client>();
        Require(options.Select(option => option.ClientId).SequenceEqual(values), "选项必须覆盖所有客户端配置。");
        Require(options.Select(option => option.DisplayName).Distinct().Count() == options.Count, "选项名称重复。");
        foreach (var option in options)
        {
            var profile = McpProfiles.Create(option.ClientId, PlainPath);
            Require(profile.Command == PlainPath, "单独填写的程序路径应保持原样。");
            Require(profile.Arguments.SequenceEqual(new[] { "--mcp" }), "应使用单独的 --mcp 参数。");
            Require(profile.Instructions.Any(c => c >= '\u4e00' && c <= '\u9fff'), "缺少中文操作步骤。");
            Require(!profile.Snippet.Contains(PlainPath) || option.ClientId == Client.Generic,
                "配置文件中的 Windows 反斜杠需要转义。");
        }
    }

    static void CheckClaudeAndCursor()
    {
        foreach (string path in new[] { PlainPath, SpecialPath })
        {
            foreach (Client client in new[] { Client.ClaudeDesktop, Client.Cursor })
            {
                var entry = ReadJsonEntry(client, path, "mcpServers");
                Require(entry.Count == 2, "该客户端的标准配置只需 command 和 args。");
            }
        }
    }

    static void CheckVSCode()
    {
        foreach (string path in new[] { PlainPath, SpecialPath })
        {
            var editor = ReadJsonEntry(Client.VSCodeEditor, path, "servers");
            Require(editor.Count == 3 && (string)editor["type"] == "stdio", "编辑器配置应声明 stdio。");
            var copilot = ReadJsonEntry(Client.VSCodeCopilot, path, "mcpServers");
            Require(copilot.Count == 4 && (string)copilot["type"] == "stdio", "Copilot 配置应声明 stdio。");
            Require(((IList)copilot["tools"]).Cast<object>().SequenceEqual(new object[] { "*" }), "Copilot 工具列表格式错误。");
        }
    }

    static Dictionary<string, object> ReadJsonEntry(Client client, string path, string rootKey)
    {
        var snippet = McpProfiles.Create(client, path).Snippet;
        var root = Json.Deserialize<Dictionary<string, object>>(snippet);
        Require(root.Count == 1 && root.ContainsKey(rootKey), "JSON 根属性错误。");
        var servers = (Dictionary<string, object>)root[rootKey];
        Require(servers.Count == 1 && servers.ContainsKey("rceasycontrol"), "服务名错误。");
        var entry = (Dictionary<string, object>)servers["rceasycontrol"];
        Require((string)entry["command"] == path, "JSON 程序路径往返不一致。");
        Require(((IList)entry["args"]).Cast<object>().SequenceEqual(new object[] { "--mcp" }), "JSON 参数往返不一致。");
        return entry;
    }

    static void CheckCodex()
    {
        const string commandKey = "command = ";
        const string argsKey = "args = ";
        foreach (string path in new[] { PlainPath, SpecialPath, VariablePath })
        {
            var lines = McpProfiles.Create(Client.CodexCli, path).Snippet.Split('\n');
            Require(lines.Length == 3 && lines[0] == "[mcp_servers.rceasycontrol]", "Codex TOML 表格式错误。");
            Require(lines[1].StartsWith(commandKey, StringComparison.Ordinal), "Codex 缺少 command。");
            Require(lines[2].StartsWith(argsKey, StringComparison.Ordinal), "Codex 缺少 args。");
            // 生成的 TOML 基本字符串与 JSON 双引号字符串共享反斜杠语法。
            Require(Json.Deserialize<string>(lines[1].Substring(commandKey.Length)) == path, "TOML 程序路径往返不一致。");
            Require(Json.Deserialize<string[]>(lines[2].Substring(argsKey.Length)).SequenceEqual(new[] { "--mcp" }),
                "TOML 参数往返不一致。");
        }
    }

    static void CheckPowerShell()
    {
        Require(McpProfiles.Create(Client.Generic, PlainPath).Snippet == @"& 'C:\Program Files\Fixture\new\tools\RCEasyControl.exe' --mcp",
            "通用命令应使用单引号和调用运算符。");
        Require(McpProfiles.Create(Client.Generic, SpecialPath).Snippet ==
            @"& 'd:\中文 😀 O''Brien ‘‘左右’’ ‚‚低‛‛ & ` $(保持原样) %TEMP%! [括号] #;=+\RCEasyControl.EXE' --mcp",
            "通用命令应将普通和弯单引号分别加倍。");
    }

    static void CheckClientExpansion()
    {
        foreach (Client client in new[] { Client.Cursor, Client.VSCodeEditor, Client.VSCodeCopilot })
            ExpectInvalid(() => McpProfiles.Create(client, VariablePath));
        const string bareVariable = @"D:\Fixture\$User\RCEasyControl.exe";
        ExpectInvalid(() => McpProfiles.Create(Client.VSCodeCopilot, bareVariable));
        ReadJsonEntry(Client.VSCodeEditor, bareVariable, "servers");
        ReadJsonEntry(Client.ClaudeDesktop, VariablePath, "mcpServers");
        Require(McpProfiles.Create(Client.Generic, VariablePath).Snippet.Contains("'" + VariablePath + "'"),
            "通用命令应保留变量样式的字面路径。");
    }

    static void CheckInvalidPaths()
    {
        var invalid = new[]
        {
            null, "", " ", "RCEasyControl.exe", @"C:RCEasyControl.exe", @"\Tools\RCEasyControl.exe",
            @"\\server\share\RCEasyControl.exe", @"\\?\C:\Tools\RCEasyControl.exe",
            @"C:\Tools\RCEasyControl.cmd", @"C:\Tools\RCEasyControl.exe --mcp", @"C:\Tools\RCEasyControl.exe ",
            @"C:\..\RCEasyControl.exe", @"C:\Tools.\RCEasyControl.exe", @"C:\Tools\\RCEasyControl.exe",
            "C:\\Tools\\\"quoted\"\\RCEasyControl.exe", "C:\\Tools\\line\nfeed\\RCEasyControl.exe",
            "C:\\Tools\\line\u2028separator\\RCEasyControl.exe", "C:\\Tools\\nul\0\\RCEasyControl.exe",
            "C:\\Tools\\unpaired\ud800\\RCEasyControl.exe", @"C:\Tools\RCEasyControl.exe:other.exe"
        };
        foreach (var option in McpProfiles.Options)
        {
            foreach (string path in invalid)
                ExpectInvalid(() => McpProfiles.Create(option.ClientId, path));
        }
        ExpectInvalid(() => McpProfiles.Create((Client)(-1), PlainPath));
    }

    static void ExpectInvalid(Action create)
    {
        try
        {
            create();
        }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("无效输入生成了可复制片段。");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
