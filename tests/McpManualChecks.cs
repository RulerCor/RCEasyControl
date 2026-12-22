using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

static class McpManualChecks
{
    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var desktop = new StringBuilder(128);
            Require(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop, desktop.Capacity * sizeof(char), out _) &&
                desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
                "请用 PrivateRun 在隔离桌面运行。");
            Require(args.Length == 1, "请传入 docs/mcp.md 的路径。");
            if (args[0] == "--practice")
                return Entry.Main(args);
            if (args[0] == "--serve")
            {
                using (var host = new PracticeHost())
                    new Mcp(host).Serve();
                return 0;
            }

            string markdown = File.ReadAllText(args[0], new UTF8Encoding(false, true)).Replace("\r\n", "\n");
            CheckProfiles(markdown);
            var examples = Blocks(markdown, "jsonl")
                .Select(block => block.Split('\n').Select(Parse).ToArray()).ToArray();
            Require(examples.Length == 2, "应包含练习流程和独立调用示例。");
            using (var server = StartServer())
            {
                try
                {
                    CheckProtocol(markdown, examples, server);
                }
                finally
                {
                    server.StandardInput.Close();
                    if (!server.WaitForExit(6000))
                    {
                        server.Kill();
                        throw new TimeoutException("MCP 夹具未及时退出。");
                    }
                }
                Require(server.ExitCode == 0, "MCP 夹具异常退出。");
            }
            Console.WriteLine("通过 11 个工具的字段、2 种配置片段、" + examples.Sum(block => block.Length) + " 条 JSON-RPC 示例及离线练习。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    static void CheckProfiles(string markdown)
    {
        foreach (string anchor in new[] { "使用方法", "Client guide", "Tools", "Examples" })
            Require(markdown.Split('\n').Contains("## " + anchor), "缺少原有文档锚点 " + anchor);

        string json = Blocks(markdown, "json").Single();
        var server = (Map)((Map)Parse(json)["mcpServers"])["rceasycontrol"];
        var path = (string)server["command"];
        var generated = McpProfiles.Create(McpProfiles.Client.ClaudeDesktop, path);
        Require(Json.Dump(Parse(json)) == Json.Dump(Parse(generated.Snippet)), "JSON 配置示例与生成片段不一致。");
        Require(Blocks(markdown, "toml").Single() == McpProfiles.Create(McpProfiles.Client.CodexCli, path).Snippet,
            "TOML 配置示例与生成片段不一致。");
    }

    static Process StartServer()
    {
        var start = new ProcessStartInfo(typeof(McpManualChecks).Assembly.Location, "--serve")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        var server = Process.Start(start);
        server.StandardInput.AutoFlush = true;
        return server;
    }

    static void CheckProtocol(string markdown, Map[][] examples, Process server)
    {
        var initialized = Exchange(server, Parse(
            "{\"jsonrpc\":\"2.0\",\"id\":-1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"clientInfo\":{\"name\":\"manual-fixture\",\"version\":\"1\"}}}"));
        Require((string)initialized["protocolVersion"] == "2025-11-25", "初始化未协商示例的协议版本。");
        server.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        var tools = (IList)Exchange(server, Parse("{\"jsonrpc\":\"2.0\",\"id\":-2,\"method\":\"tools/list\"}"))["tools"];
        var schemas = tools.Cast<Map>().ToDictionary(tool => (string)tool["name"], tool => (Map)tool["inputSchema"]);
        var rows = markdown.Split('\n').Where(line => line.StartsWith("| `window_", StringComparison.Ordinal))
            .Select(line => line.Split('|')).ToDictionary(row => Fields(row[1]).Single());
        Require(rows.Count == 11 && new HashSet<string>(rows.Keys).SetEquals(schemas.Keys), "工具表与 tools/list 不一致。");
        foreach (var entry in schemas)
        {
            var row = rows[entry.Key];
            var required = ((IList)entry.Value["required"]).Cast<string>().ToArray();
            var properties = ((Map)entry.Value["properties"]).Keys;
            Require(new HashSet<string>(required).SetEquals(Fields(row[2])) &&
                new HashSet<string>(properties.Except(required)).SetEquals(Fields(row[3])),
                "字段与 tools/list 不一致 " + entry.Key);
        }
        var formatRow = markdown.Split('\n').Single(line => line.StartsWith("| `format` |", StringComparison.Ordinal));
        var documentedFormats = Fields(formatRow.Split('|')[2]);
        var formatSchemas = schemas.Select(entry => new { entry.Key, Properties = (Map)entry.Value["properties"] })
            .Where(tool => tool.Properties.ContainsKey("format")).ToArray();
        Require(new HashSet<string>(formatSchemas.Select(tool => tool.Key))
            .SetEquals(new[] { "window_observe", "window_detail", "window_wait_change" }), "画面编码工具声明不一致。");
        foreach (var tool in formatSchemas)
        {
            var schema = (Map)tool.Properties["format"];
            Require(Equals(schema["type"], "string") && ((IList)schema["enum"]).Cast<string>().SequenceEqual(documentedFormats),
                "画面编码取值与文档不一致 " + tool.Key);
        }

        var requests = examples.SelectMany(block => block).ToArray();
        Require(requests.Select(request => request["id"]).Distinct().Count() == requests.Length, "示例请求编号重复。");
        var covered = new HashSet<string>();
        foreach (var request in requests)
        {
            Require((string)request["jsonrpc"] == "2.0" && (string)request["method"] == "tools/call",
                "示例 JSON-RPC 请求格式错误。");
            var call = (Map)request["params"];
            string name = (string)call["name"];
            CheckValue(call["arguments"], schemas[name]);
            covered.Add(name);
        }
        Require(covered.SetEquals(schemas.Keys), "示例应覆盖全部工具。");

        Map frame = null;
        foreach (Map request in examples[0])
        {
            var call = (Map)request["params"];
            var arguments = (Map)call["arguments"];
            if ((string)call["name"] == "window_act")
            {
                BindControl(arguments, frame);
                arguments["token"] = frame["token"];
            }
            string reply = Tool(server, request);
            if ((string)call["name"] != "window_stop")
                frame = Parse(reply);
            if ((string)call["name"] == "window_wait")
            {
                Require(((IList)frame["items"]).Cast<Map>().Any(item => (string)item["name"] == "已查询 上海"), "练习缺少查询回执。");
                CheckAdditionalExamples(examples[1], server);
            }
        }
        var status = examples[1].Single(request => (string)((Map)request["params"])["name"] == "window_status");
        Require(!(bool)Parse(Tool(server, status))["shared"], "停止后仍有共享。");
    }

    static void CheckAdditionalExamples(Map[] requests, Process server)
    {
        var observe = Parse("{\"jsonrpc\":\"2.0\",\"id\":-3,\"method\":\"tools/call\",\"params\":{\"name\":\"window_observe\",\"arguments\":{}}}");
        var frame = Parse(Tool(server, observe));
        foreach (var request in requests)
        {
            var call = (Map)request["params"];
            var args = (Map)call["arguments"];
            if (args.ContainsKey("since"))
            {
                args["since"] = frame["token"];
                var delta = Parse(Tool(server, request));
                Require((bool)delta["delta"] && !Equals(delta["token"], args["since"]), "增量没有返回新令牌。");
            }
            else if (args.TryGetValue("steps", out object steps))
            {
                frame = Parse(Tool(server, observe));
                foreach (Map step in (IList)steps)
                    BindControl(step, frame);
                args["token"] = frame["token"];
                Tool(server, request);
            }
            else if ((string)call["name"] == "window_detail" || (string)call["name"] == "window_wait_change" || args.ContainsKey("image"))
            {
                string error = Tool(server, request, true);
                Require(error.Contains("未允许画面"), "控件共享允许了画面请求。");
            }
        }
    }

    static void BindControl(Map step, Map frame)
    {
        string name = (string)step["op"] == "set" ? "目的地" : "查询";
        var control = ((IList)frame["items"]).Cast<Map>()
            .Single(item => (string)item["name"] == name && Equals(item["op"], step["op"]));
        Require((string)control["route"] == "background", "练习控件的后台路径不可用。");
        step["id"] = control["id"];
    }

    static string Tool(Process server, Map request, bool expectError = false)
    {
        var result = Exchange(server, request);
        var content = (IList)result["content"];
        string text = (string)((Map)content[0])["text"];
        Require((bool)result["isError"] == expectError, text);
        Require(!expectError || content.Count == 1, "失败的工具调用返回了额外内容。");
        return text;
    }

    static void CheckValue(object value, Map schema)
    {
        string type = (string)schema["type"];
        if (type == "object")
        {
            var fields = (Map)value;
            var properties = (Map)schema["properties"];
            Require(((IList)schema["required"]).Cast<string>().All(fields.ContainsKey) &&
                fields.Keys.All(properties.ContainsKey), "示例缺少字段或含未知字段。");
            foreach (var field in fields)
                CheckValue(field.Value, (Map)properties[field.Key]);
            return;
        }
        if (type == "array")
        {
            var items = (IList)value;
            CheckBounds(items.Count, schema, "minItems", "maxItems");
            foreach (var item in items)
                CheckValue(item, (Map)schema["items"]);
            return;
        }
        switch (type)
        {
            case "integer":
                CheckBounds((int)value, schema, "minimum", "maximum");
                break;
            case "string":
                CheckBounds(((string)value).Length, schema, "minLength", "maxLength");
                break;
            case "boolean":
                Require(value is bool, "示例布尔参数类型错误。");
                break;
            default:
                throw new InvalidOperationException("未识别的 schema 类型 " + type);
        }
        if (schema.TryGetValue("enum", out object choices))
            Require(((IList)choices).Contains(value), "示例参数超出枚举范围。");
    }

    static void CheckBounds(int value, Map schema, string minimum, string maximum) =>
        Require((!schema.TryGetValue(minimum, out var low) || value >= (int)low) &&
            (!schema.TryGetValue(maximum, out var high) || value <= (int)high), "示例参数超出范围。");

    static Map Exchange(Process server, Map request)
    {
        // Escape non-ASCII in transport so the parent's redirected stream code page is immaterial.
        string payload = Regex.Replace(Json.Dump(request), @"[^\x00-\x7f]", match => "\\u" + ((int)match.Value[0]).ToString("x4"));
        server.StandardInput.WriteLine(payload);
        var read = server.StandardOutput.ReadLineAsync();
        Require(read.Wait(10000) && read.Result != null, "MCP 夹具没有响应。");
        var reply = Parse(read.Result);
        Require(Equals(reply["id"], request["id"]) && reply.ContainsKey("result"), "MCP 应答无效。");
        return (Map)reply["result"];
    }

    static IEnumerable<string> Blocks(string markdown, string language) =>
        Regex.Matches(markdown, "(?m)^```" + language + "\n([\\s\\S]*?)\n```$").Cast<Match>().Select(match => match.Groups[1].Value);

    static IEnumerable<string> Fields(string cell) =>
        Regex.Matches(cell, "`([^`]+)`").Cast<Match>().Select(match => match.Groups[1].Value);

    static Map Parse(string json) => Json.Codec().Deserialize<Map>(json);

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    sealed class PracticeHost : IWindowHost, IDisposable
    {
        Process fixture;
        public Session Current
        {
            get; private set;
        }

        public Task<Session> Grant(CancellationToken ct)
        {
            if (Current != null)
                return Task.FromResult(Current);
            fixture = Demo.Spawn();
            return Task.FromResult(Current = new Session(Demo.Wait(fixture, ct), true, false, false, false));
        }

        public Task<bool> Review(Session scope, Review action, CancellationToken ct) =>
            Task.FromResult(scope == Current && !ct.IsCancellationRequested);

        public void Report(Session scope, Frame frame, string message)
        {
        }

        public void Stop()
        {
            Current?.End();
            Current = null;
        }

        public void Dispose()
        {
            Stop();
            if (fixture == null)
                return;
            using (fixture)
            {
                Demo.Close(fixture);
                if (!fixture.WaitForExit(3000))
                    fixture.Kill();
            }
        }
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
}
