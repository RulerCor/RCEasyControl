// Build with build.ps1 -ManagedOnly -TestMain ModelCatalogChecks -TestSources tests\ModelCatalogChecks.cs.
// Run through PrivateRun. HTTP replies, model IDs and the planner observation are synthetic.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class ModelCatalogChecks
{
    const string Key = "fixture-credential-only-for-tests";
    const string OpenAi = "https://api.openai.com/v1/responses";
    const string OpenAiChat = "https://api.openai.com/v1/chat/completions";
    const string DeepSeek = "https://api.deepseek.com/chat/completions";
    const string DeepResponses = "https://api.deepseek.com/responses";
    const string Gemini = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";
    const string Custom = "https://models.example.invalid/tenant/api/v1/chat/completions";
    const string Done = "{\"op\":\"done\",\"id\":0,\"text\":\"完成\"}";
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);
    static int checks;

    [STAThread]
    public static int Main()
    {
        try
        {
            Catalog();
            InspectRequests().GetAwaiter().GetResult();
            Discover().GetAwaiter().GetResult();
            DiscoveryFailures().GetAwaiter().GetResult();
            Cancellation().GetAwaiter().GetResult();
            Console.WriteLine("RCEasyControl ModelCatalogChecks: " + checks + " assertions passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Catalog()
    {
        var providers = ModelCatalog.All;
        Equal("openai,deepseek,qwen,gemini,ollama,lmstudio,custom",
            string.Join(",", providers.Select(provider => provider.Id)), "provider order");
        Equal("gpt-6.2-sol", providers[0].Models[0], "preferred OpenAI model");
        foreach (var provider in providers)
        {
            Equal(provider, ModelCatalog.Identify(provider.Endpoint), "preset round trip");
            Equal(provider.Name, provider.ToString(), "provider display text");
            Check(provider.Models.All(id => !string.IsNullOrWhiteSpace(id)), "preset IDs are populated when supplied");
        }
        foreach (var address in new[]
        {
            "https://api.openai.com.attacker.invalid/v1/responses",
            "https://api.openai.com:8443/v1/responses",
            "https://api.openai.com/v1/other",
            "https://api.openai.com/v1/responses?key=value",
            "https://api.openai.com@private.invalid/v1/responses",
            "http://provider.example.invalid:11434/v1/chat/completions",
            "http://127.0.0.1:11434/unrelated",
            "https://space.team.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions"
        })
            Equal("custom", ModelCatalog.Identify(address).Id, "strict endpoint identity");
        Equal("ollama", ModelCatalog.Identify("http://localhost:11434/v1/responses/").Id, "local Responses route");
        Equal("qwen", ModelCatalog.Identify(
            "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions").Id, "legacy Beijing endpoint");

        string qwen = ModelCatalog.WorkspaceEndpoint(" LLM-Beijing-1 ");
        Equal("https://llm-beijing-1.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions",
            qwen, "workspace expansion");
        Equal("qwen", ModelCatalog.Identify(qwen).Id, "workspace identity");
        foreach (var invalid in new[] { null, "", "-id", "id-", "id.name", "a/b", "a@b", "a%2Fb", new string('a', 64) })
            Expect<InvalidOperationException>(() => ModelCatalog.WorkspaceEndpoint(invalid), "业务空间");

        Equal(",fast,ultrafast", string.Join(",", ModelCatalog.Modes(OpenAi, "gpt-6.2-sol")), "Sol on Responses");
        Equal(",fast,ultrafast", string.Join(",", ModelCatalog.Modes(OpenAi + "/.", "gpt-6.2-sol")),
            "mode availability uses the same canonical endpoint as transport");
        Equal("", string.Join(",", ModelCatalog.Modes(OpenAiChat, "gpt-6.2-sol")),
            "new OpenAI models opt into tiers on documented Responses route");
        Equal(",fast", string.Join(",", ModelCatalog.Modes(OpenAi, "gpt-6.3-astra")), "no undocumented Astra ultra");
        Equal(",fast", string.Join(",", ModelCatalog.Modes(OpenAiChat, "gpt-4.1")), "Fast on supported Chat model");
        Equal("", string.Join(",", ModelCatalog.Modes(OpenAi, "gpt-6.2-sol-ultrafast")), "model suffix has no meaning");
        Equal("", string.Join(",", ModelCatalog.Modes(Custom, "gpt-6.2-sol")), "no tiers for custom endpoint");
        Equal(",low,none", string.Join(",", ModelCatalog.Modes(DeepSeek, "deepseek-v4-pro")), "DeepSeek modes");
        Equal(",low,none", string.Join(",", ModelCatalog.Modes(qwen, "qwen3.8-flash")), "Qwen modes");
        Equal(",low,minimal", string.Join(",", ModelCatalog.Modes(Gemini, "gemini-helium")), "Gemini near-off is labelled separately");
        Equal(",low", string.Join(",", ModelCatalog.Modes(Gemini, "gemini-4-neon")), "Gemini Neon low only");
        Check(ModelCatalog.ModeHint("fast").Contains("费率") && ModelCatalog.ModeHint("none").Contains("准确率"),
            "mode disclosures");
        Check(ModelCatalog.ModelName("deepseek-flash").Contains("Flash"), "Flash displayed");
        Equal("owner/exact:id", ModelCatalog.ModelName("owner/exact:id"), "unknown model retains ID");

        using (var handler = Planner.CreateHandler())
        {
            Check(!handler.AllowAutoRedirect, "redirect policy");
            Check(!handler.UseCookies, "cookie policy");
            Check(!handler.UseDefaultCredentials && handler.Credentials == null, "credential policy");
            Check(!handler.UseProxy, "proxy policy");
            Equal(DecompressionMethods.None, handler.AutomaticDecompression, "no expansion of compressed response");
        }
    }

    static async Task InspectRequests()
    {
        var lan = ModelCatalog.CustomEndpoint("http://192.0.2.42:8326/v1", false, Key);
        Equal("http://192.0.2.42:8326/v1/chat/completions", lan, "HTTP Chat base with a custom port");
        Check((await Plan(lan, "local-model")).ContainsKey("messages"), "HTTP chat");
        var remote = ModelCatalog.CustomEndpoint("http://models.example.invalid:8080/store/v1/", true, Key);
        Equal("http://models.example.invalid:8080/store/v1/responses", remote, "HTTP Responses base with a prefix");
        Check((await Plan(remote, "local-model")).ContainsKey("input"), "HTTP responses");
        var defaults = await Plan(OpenAi, "gpt-6.2-sol");
        Check(defaults.ContainsKey("input") && Equals(defaults["store"], false), "Responses envelope and storage flag");
        foreach (string field in new[] { "service_tier", "reasoning", "thinking", "reasoning_effort" })
            Check(!defaults.ContainsKey(field), "the default omits mode fields");
        foreach (var mode in new[] { "fast", "ultrafast" })
        {
            var request = await Plan(OpenAi, "gpt-6.2-sol", mode);
            Equal("gpt-6.2-sol", request["model"], "OpenAI model ID is unchanged");
            Equal(mode, request["service_tier"], "OpenAI tier");
            Check(!request.ContainsKey("reasoning"), "tier retains default effort");
        }
        var openAiChat = await Plan(OpenAiChat, "gpt-4.1", "fast");
        Equal("fast", openAiChat["service_tier"], "Chat tier field");
        Check(openAiChat.ContainsKey("messages"), "Chat envelope");

        foreach (var model in new[] { "deepseek-flash", "deepseek-v4-pro" })
        {
            var low = await Plan(DeepSeek, model, "low");
            Equal("enabled", Obj(low["thinking"])["type"], "DeepSeek Chat enables thinking");
            Equal("low", low["reasoning_effort"], "DeepSeek Chat low effort");
            var off = await Plan(DeepSeek, model, "none");
            Equal("disabled", Obj(off["thinking"])["type"], "DeepSeek Chat disables thinking");
            Check(!off.ContainsKey("reasoning_effort"), "disabled thinking has no effort");
            foreach (var mode in new[] { "", "low", "none" })
            {
                var response = await Plan(DeepResponses, model, mode);
                Check(!response.ContainsKey("thinking") && !response.ContainsKey("reasoning_effort"),
                    "DeepSeek Responses uses the Responses protocol");
                if (mode == "")
                    Check(!response.ContainsKey("reasoning"), "DeepSeek uses vendor effort by default");
                else
                    Equal(mode, Obj(response["reasoning"])["effort"], "DeepSeek Responses effort");
            }
        }
        string qwen = ModelCatalog.WorkspaceEndpoint("llm-fixture");
        Equal("low", (await Plan(qwen, "qwen3.8-flash", "low"))["reasoning_effort"], "Qwen low effort");
        Equal("none", (await Plan(qwen, "qwen4-max", "none"))["reasoning_effort"], "Qwen disabled");
        Equal("minimal", (await Plan(Gemini, "gemini-helium", "minimal"))["reasoning_effort"], "Gemini minimal");
        Equal("none", (await Plan(Gemini, "gemini-2.5-flash-lite", "none"))["reasoning_effort"], "Gemini 2.5 model can disable");
        Equal("owner/new-model-v2", (await Plan(Custom, "owner/new-model-v2"))["model"], "custom default accepts new IDs");

        await RejectPlan(OpenAi, "gpt-6.3-astra", "ultrafast");
        await RejectPlan(OpenAi, "fixture-model", "fast");
        await RejectPlan(OpenAi, "gpt-6.2-sol", "private-mode-string");
        await RejectPlan(OpenAiChat, "gpt-6.2-sol", "ultrafast");
        await RejectPlan(OpenAiChat, "gpt-4.1", "fast", true);
        await RejectPlan(Custom, "gpt-6.2-sol", "fast");
        await RejectPlan(DeepSeek, "deepseek-v4-pro", "fast");
        await RejectPlan(DeepSeek, "unknown-deepseek", "low");
        await RejectPlan(Gemini, "gemini-helium", "none");
        await RejectPlan(Gemini, "gemini-4-neon", "minimal");
    }

    static async Task<Dictionary<string, object>> Plan(string url, string model, string mode = "")
    {
        Dictionary<string, object> body = null;
        using (var handler = new Stub(async (request, ct) =>
        {
            Equal(HttpMethod.Post, request.Method, "planner verb");
            Equal(Key, request.Headers.Authorization?.Parameter, "planner sends only the selected test credential");
            Equal(url, request.RequestUri.AbsoluteUri, "planner sends to the full configured endpoint");
            body = Obj(Json.Codec().DeserializeObject(await request.Content.ReadAsStringAsync()));
            return Reply(Json.Dump(url.EndsWith("/responses", StringComparison.Ordinal)
                ? (object)new { status = "completed", output_text = Done } :
                new { choices = new[] { new { message = new { content = Done } } } }));
        }))
        using (var client = new HttpClient(handler, false))
        {
            var step = await Planner.Next("读取示例", Fixture(), null, CancellationToken.None,
                new ModelOptions { Url = url, Key = Key, Model = model, Mode = mode }, null, client, Deadline);
            Equal("done", step.op, "terminal response");
            Equal(1, handler.Calls, "one planner request");
        }
        return body;
    }

    static async Task RejectPlan(string url, string model, string mode, bool responses = false)
    {
        using (var handler = new Stub((request, ct) => throw new Exception("unexpected request")))
        using (var client = new HttpClient(handler, false))
        {
            var error = await Reject<InvalidOperationException>(() => Planner.Next("读取示例", Fixture(),
                null, CancellationToken.None, new ModelOptions { Url = url, Key = Key, Model = model, Mode = mode, Responses = responses },
                null, client, Deadline), "所选模式");
            Check(!error.ToString().Contains(mode), "invalid mode stays private");
            Equal(0, handler.Calls, "invalid mode fails before transport");
        }
    }

    static async Task Discover()
    {
        foreach (var target in new[]
        {
            (Address: ModelCatalog.CustomEndpoint("http://192.0.2.42:8326/v1", false, Key), List: "http://192.0.2.42:8326/v1/models", Auth: Key),
            (Address: "http://models.example.invalid/v1/responses", List: "http://models.example.invalid/v1/models", Auth: (string)null),
            (Address: OpenAi, List: "https://api.openai.com/v1/models", Auth: Key),
            (Address: DeepSeek, List: "https://api.deepseek.com/models", Auth: Key),
            (Address: DeepResponses, List: "https://api.deepseek.com/models", Auth: Key),
            (Address: "https://api.deepseek.com/v1/chat/completions", List: "https://api.deepseek.com/models", Auth: Key),
            (Address: Gemini, List: "https://generativelanguage.googleapis.com/v1beta/openai/models", Auth: Key),
            (Address: "http://localhost:11434/v1/chat/completions", List: "http://127.0.0.1:11434/v1/models", Auth: (string)null),
            (Address: "http://127.0.0.1:1234/v1/responses", List: "http://127.0.0.1:1234/v1/models", Auth: Key),
            (Address: Custom + "/", List: "https://models.example.invalid/tenant/api/v1/models", Auth: Key)
        })
        {
            using (var handler = new Stub((request, ct) =>
            {
                Equal(HttpMethod.Get, request.Method, "discovery uses GET");
                Equal(target.List, request.RequestUri.AbsoluteUri, "same-origin list route");
                Check(request.Content == null, "discovery has no request body");
                Check(!request.Headers.Contains("Cookie"), "discovery has no cookie");
                Equal(target.Auth, request.Headers.Authorization?.Parameter, "only explicit key is sent");
                var records = new object[]
                {
                    new { id = "owner/text:stable" }, new { id = "私有模型" }, new { id = "owner/text:stable" },
                    new { id = Key }, new { id = 123 }, new { id = " leading-space" }, new { id = "line\nbreak" }
                };
                return Task.FromResult(Reply(Json.Dump(new { data = records })));
            }))
            {
                var ids = await ModelCatalog.ListAsync(new ModelOptions { Url = target.Address, Key = target.Auth },
                    CancellationToken.None, handler, Deadline);
                string expected = target.Auth == null ? "owner/text:stable,私有模型," + Key : "owner/text:stable,私有模型";
                Equal(expected, string.Join(",", ids), "IDs retain order and valid spelling");
                Equal(1, handler.Calls, "one discovery request");
                Check(!handler.Disposed, "injected transport stays caller-owned");
            }
        }
    }

    static async Task DiscoveryFailures()
    {
        foreach (var trial in new[] {
            (OpenAi, 401, "OpenAI API 项目密钥"), (Gemini, 401, "Gemini"),
            (Custom, 401, "同一服务"), (Custom, 407, "系统代理"),
            (Custom, 404, "手动填写"), (Custom, 403, "权限"), (Custom, 429, "额度")
        })
        using (var handler = new Stub((req, token) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)trial.Item2)
            { Content = new StringContent(Key) })))
        {
            var report = await Reject<InvalidOperationException>(() => List(handler, trial.Item1), trial.Item3);
            Check(handler.Calls == 1 && !report.Message.Contains(Key) &&
                report.Message.Contains("HTTP " + trial.Item2), "precise errors with no secret, replay or hidden fallback");
        }

        using (var handler = new Stub((request, ct) => throw new Exception("unexpected request")))
        {
            await Reject<InvalidOperationException>(() => List(handler, OpenAi, null), "先填写");
            await Reject<InvalidOperationException>(() => List(handler, Custom, "fake\r\nCookie: test"), "Bearer");
            await Reject<InvalidOperationException>(() => List(handler, "ftp://models.example.invalid/v1/responses"), "HTTPS");
            await Reject<InvalidOperationException>(() => List(handler, Custom + "?key=" + Key), "HTTPS");
            await Reject<InvalidOperationException>(() => List(handler,
                "https://models.example.invalid/tenant%2Ffixture/v1/responses"), "HTTPS");
            await Reject<InvalidOperationException>(() => List(handler, "https://guest:password@models.example.invalid/v1/responses"), "HTTPS");
            await Reject<InvalidOperationException>(() => List(handler,
                "https://models.example.invalid/" + Uri.EscapeDataString(Key) + "/responses"), "放错位置");
            await Reject<InvalidOperationException>(() => List(handler, "https://models.example.invalid/infer"), "完整");
            await Reject<InvalidOperationException>(() => List(handler, ModelCatalog.WorkspaceEndpoint("llm-fixture")), "预设");
            Equal(0, handler.Calls, "unsafe or unsupported settings never send");
        }
        foreach (var status in new[] { HttpStatusCode.TemporaryRedirect, HttpStatusCode.Unauthorized })
        {
            var body = new FixtureStream(40);
            using (var handler = new Stub((request, ct) =>
            {
                var result = new HttpResponseMessage(status) { ReasonPhrase = Key, Content = new StreamContent(body) };
                result.Headers.Location = new Uri(Custom + "/" + Key);
                return Task.FromResult(result);
            }))
            {
                var error = await Reject<InvalidOperationException>(() => List(handler), ((int)status).ToString());
                Check(!error.ToString().Contains(Key), "HTTP diagnostics omit private headers and response");
                Equal(0, body.BytesRead, "HTTP error body is unopened");
                Equal(1, handler.Calls, "redirects and errors never retry");
            }
        }

        foreach (string json in new[] { "{\"error\":{\"message\":\"" + Key + "\"}}", "[\"" + Key + "\"]",
            "{ \"data\":\"" + Key + "\" }", "{ malformed " + Key })
        {
            using (var handler = new Stub((request, ct) => Task.FromResult(Reply(json))))
            {
                var error = await Reject<InvalidOperationException>(() => List(handler), "模型列表无效");
                Check(!error.ToString().Contains(Key), "malformed data is private");
            }
        }
        using (var handler = new Stub((request, ct) => throw new HttpRequestException("fixture error " + Key)))
        {
            var error = await Reject<InvalidOperationException>(() => List(handler), "响应");
            Check(!error.ToString().Contains(Key), "transport exception is private");
        }
        foreach (bool declared in new[] { true, false })
        {
            var body = new FixtureStream(Planner.MaxReplyBytes + 200);
            using (var handler = new Stub((request, ct) =>
            {
                var content = new StreamContent(body);
                if (declared)
                    content.Headers.ContentLength = Planner.MaxReplyBytes + 200L;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }))
            {
                await Reject<InvalidOperationException>(() => List(handler), "2 MiB");
                Equal(declared ? 0 : Planner.MaxReplyBytes + 1, body.BytesRead, "bounded response bytes");
            }
        }
    }

    static async Task Cancellation()
    {
        using (var stop = new CancellationTokenSource())
        using (var handler = new Stub(async (request, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Reply("{\"data\":[]}");
        }))
        {
            var pending = List(handler, cancel: stop.Token);
            stop.Cancel();
            var error = await Reject<OperationCanceledException>(() => pending, null);
            Equal(stop.Token, error.CancellationToken, "discovery cancellation retains token");
            await Reject<OperationCanceledException>(() => List(handler, cancel: stop.Token), null);
            Equal(1, handler.Calls, "pre-cancelled discovery never starts");
            await Reject<TimeoutException>(() => List(handler, timeout: TimeSpan.FromMilliseconds(150)), "超时");
        }

        using (var stop = new CancellationTokenSource())
        {
            var body = new FixtureStream(0, true);
            using (var handler = new Stub((request, ct) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })))
            {
                var pending = List(handler, cancel: stop.Token);
                Check(await Task.WhenAny(body.Entered.Task, Task.Delay(Deadline)) == body.Entered.Task,
                    "response body reached pending read");
                stop.Cancel();
                Check(await Task.WhenAny(pending, Task.Delay(Deadline)) == pending, "cancellation unblocks the read");
                await Reject<OperationCanceledException>(() => pending, null);
                Check(body.Disposed, "cancel disposes response stream");
            }
        }

        var late = new FixtureStream(0, true);
        using (var handler = new Stub((request, ct) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(late) })))
        {
            await Reject<TimeoutException>(() => List(handler, timeout: TimeSpan.FromMilliseconds(200)), "超时");
            Check(late.Disposed, "deadline also applies while reading");
        }
    }

    static Task<string[]> List(Stub handler, string url = Custom, string key = Key,
        CancellationToken cancel = default, TimeSpan? timeout = null) =>
        ModelCatalog.ListAsync(new ModelOptions { Url = url, Key = key }, cancel, handler, timeout ?? Deadline);

    static HttpResponseMessage Reply(string json) => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    static View Fixture() => new View { items = new List<Item>(), token = "fixture-observation" };
    static Dictionary<string, object> Obj(object value) => (Dictionary<string, object>)value;

    static void Check(bool result, string description)
    {
        if (!result)
            throw new Exception(description);
        Interlocked.Increment(ref checks);
    }

    static void Equal<T>(T expected, T actual, string description) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), description);

    static void Expect<T>(Action code, string message) where T : Exception =>
        Reject<T>(() => { code(); return Task.CompletedTask; }, message).GetAwaiter().GetResult();

    static async Task<T> Reject<T>(Func<Task> code, string message) where T : Exception
    {
        try
        {
            await code();
        }
        catch (T error)
        {
            Check(message == null || error.Message.Contains(message), "expected " + message);
            return error;
        }
        throw new Exception("expected " + typeof(T).Name);
    }

    sealed class Stub : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send;
        public int Calls;
        public bool Disposed;

        public Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) { this.send = send; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return send(request, token);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    sealed class FixtureStream : Stream
    {
        readonly int length;
        readonly bool blocked;
        readonly TaskCompletionSource<int> read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int BytesRead;
        internal bool Disposed;

        internal FixtureStream(int length, bool blocked = false)
        {
            this.length = length;
            this.blocked = blocked;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int size = Math.Min(count, length - BytesRead);
            BytesRead += size;
            return size;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            Entered.TrySetResult(true);
            return blocked ? read.Task : Task.FromResult(Read(buffer, offset, count));
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (blocked)
                read.TrySetException(new ObjectDisposedException(nameof(FixtureStream)));
            base.Dispose(disposing);
        }
    }
}
