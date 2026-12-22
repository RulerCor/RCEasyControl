// Run with .\test.ps1 -ManagedOnly -Only ProviderProxyChecks.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class ProviderProxyChecks
{
    const string OpenAiChat = "https://api.openai.com/v1/chat/completions";
    const string OpenAiResponses = "https://api.openai.com/v1/responses";
    const string Custom = "https://models.fixture.invalid/tenant-a/v1/chat/completions";
    const string CustomAlias = "HTTPS://MODELS.FIXTURE.INVALID:443/tenant-a/v1/responses/";
    const string Temporary = "https://temporary.fixture.invalid/session-only/v1/responses";
    const string Model = "proxy-fixture-model";
    const string Words = "fixture request";
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    static int checks;

    enum Call { Models, Speech, Text, Next }
    enum Reply { Success, Unavailable, Hold, Truncated }

    [STAThread]
    public static int Main()
    {
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "proxy-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            try
            {
                CheckPreferences(root);
                CheckHttp().GetAwaiter().GetResult();
            }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("RCEasyControl ProviderProxyChecks: {0} assertions passed.", checks);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void CheckPreferences(string root)
    {
        var presets = ModelCatalog.All.Where(p => p.Id != "custom").ToArray();
        foreach (var selected in presets)
        {
            var prefs = new Preferences();
            Check(!prefs.UsesSystemProxy(selected.Endpoint), selected.Id + " defaults to direct");
            prefs.SetSystemProxy(selected.Endpoint, true);
            foreach (var provider in presets)
                Equal(provider.Id == selected.Id, prefs.UsesSystemProxy(provider.Endpoint),
                    selected.Id + " must not change " + provider.Id);
            prefs.SetSystemProxy(selected.Endpoint, false);
            Equal(0, prefs.ProxyProviders.Count, selected.Id + " can return to direct");
        }

        var current = new Preferences { Url = OpenAiResponses, Model = Model, SaveModel = true, Responses = true };
        current.SetSystemProxy(OpenAiChat, true);
        Check(current.Options().UseSystemProxy, "OpenAI Chat and Responses share the provider selection");
        current.SetSystemProxy(ModelCatalog.WorkspaceEndpoint("fixture-one"), true);
        Check(current.UsesSystemProxy(ModelCatalog.WorkspaceEndpoint("fixture-two")), "Qwen workspaces share the provider selection");
        current.SetSystemProxy("http://localhost:11434/v1/responses", true);
        Check(current.UsesSystemProxy("http://127.0.0.1:11434/v1/chat/completions"), "Ollama aliases share the provider selection");

        current.SavedModels.Add(new SavedModel { Url = Custom, Model = Model });
        int builtIns = current.ProxyProviders.Count;
        current.SetSystemProxy(Custom, true);
        current.SetSystemProxy(CustomAlias, true);
        Equal(builtIns + 1, current.ProxyProviders.Count, "equivalent custom URLs create one selection");
        Check(current.UsesSystemProxy(CustomAlias), "custom endpoint normalizes scheme, host, default port and protocol suffix");
        foreach (string different in new[] {
            Custom.Replace("https://", "http://"),
            Custom.Replace("models.fixture", "other.fixture"),
            Custom.Replace(".invalid/", ".invalid:8443/"),
            Custom.Replace("tenant-a", "tenant-b")
        })
            Check(!current.UsesSystemProxy(different), "distinct custom endpoint remains direct");

        Check(current.UsesRealtimeSystemProxy(new Uri("wss://api.openai.com/v1/realtime")), "selected OpenAI realtime route");
        Check(!current.UsesRealtimeSystemProxy(new Uri("wss://api.openai.com:444/v1/realtime")), "different realtime origin");
        Check(!current.UsesRealtimeSystemProxy(new Uri("ws://127.0.0.1:8282/v1/realtime")), "local ws stays local");
        var gateway = new Preferences();
        gateway.SetSystemProxy("https://gateway.invalid:7443/team/deploy/v1/chat/completions", true);
        Check(gateway.UsesRealtimeSystemProxy(new Uri("wss://gateway.invalid:7443/team/deploy/v1/realtime")), "same realtime deployment");
        Check(!gateway.UsesRealtimeSystemProxy(new Uri("wss://gateway.invalid:7443/elsewhere/v1/realtime")), "other realtime deployment");
        var copy = current.Copy();
        Check(!ReferenceEquals(copy.ProxyProviders, current.ProxyProviders), "preferences copy owns its route list");
        copy.SetSystemProxy(OpenAiChat, false);
        copy.SetSystemProxy(CustomAlias, false);
        Check(!copy.Options().UseSystemProxy && !copy.UsesSystemProxy(Custom), "copy can remove selections");
        Check(current.Options().UseSystemProxy && current.UsesSystemProxy(CustomAlias), "copy preserves the original selections");

        var store = new LocalStore(root);
        var session = current.Copy();
        session.Url = Temporary;
        session.SaveModel = false;
        session.RememberChoice(current);
        session.SetSystemProxy(Temporary, true);
        Check(session.Options().UseSystemProxy, "temporary custom selection works within this session");
        store.Save(session);
        Check(session.Options().UseSystemProxy, "saving does not alter the live session selection");

        var restored = new LocalStore(root).Load(out bool failed);
        Check(!failed, "reload preferences");
        Equal(OpenAiResponses, restored.Url, "restore the previously saved profile");
        Check(restored.Options().UseSystemProxy, "built-in selection survives reload");
        Check(restored.UsesSystemProxy(CustomAlias), "saved custom profile selection survives reload");
        Check(!restored.UsesSystemProxy(Temporary), "temporary custom selection is pruned on save");
        Equal(builtIns + 1, restored.ProxyProviders.Count, "only retained provider selections survive");

        string path = Path.Combine(root, "preferences.bin");
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            string json = Encoding.UTF8.GetString(plain);
            Check(!json.Contains("temporary.fixture.invalid") && !json.Contains("session-only"),
                "temporary custom URL is absent from the stored document");
            Check(restored.ProxyProviders.All(key => !key.Contains("://") && !key.Contains("tenant-a")),
                "custom route identifiers do not contain raw endpoint URLs");
        }
        finally { Array.Clear(plain, 0, plain.Length); }

        var customProfile = restored.Copy();
        customProfile.Choices().Single(choice => choice.Url == Custom).Apply(customProfile);
        Check(customProfile.Options().UseSystemProxy, "reselecting a saved custom profile restores its route");
        restored.SetSystemProxy(CustomAlias, false);
        store.Save(restored);
        var disabled = store.Load(out failed);
        Check(!failed && !disabled.UsesSystemProxy(Custom) && disabled.Options().UseSystemProxy,
            "disabling a saved custom route persists without changing OpenAI");

        string legacy = Json.Dump(new { Url = OpenAiResponses, Model, SaveModel = true });
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(legacy), null, DataProtectionScope.CurrentUser));
        var old = store.Load(out failed);
        Check(!failed && old.ProxyProviders.Count == 0 && !old.Options().UseSystemProxy,
            "preferences without a proxy field load with direct defaults");
    }

    static async Task CheckHttp()
    {
        // Framework HTTP bypasses the proxy for loopback URLs. A numeric address
        // assigned to this machine still routes locally and requires no DNS.
        var local = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        if (local == null)
            throw new InvalidOperationException("The HTTP routing fixture requires a local non-loopback IPv4 address.");
        using var origin = new LocalHttp(local, false);
        using var proxy = new LocalHttp(IPAddress.Loopback, true);
        var fake = new FixtureProxy(origin.Address, proxy.Address);
        var resolver = Planner.ResolveSystemProxy;
        int resolutions = 0;
        Planner.ResolveSystemProxy = () =>
        {
            Interlocked.Increment(ref resolutions);
            return fake;
        };
        try
        {
            using var directHandler = Planner.CreateHandler();
            using var proxyHandler = Planner.CreateHandler(fake);
            Check(!directHandler.UseProxy && directHandler.Proxy == null, "default handler is direct");
            Check(proxyHandler.UseProxy && ReferenceEquals(fake, proxyHandler.Proxy), "explicit handler uses its supplied proxy");
            foreach (var handler in new[] { directHandler, proxyHandler })
                Check(!handler.AllowAutoRedirect && !handler.UseCookies && !handler.UseDefaultCredentials &&
                    handler.Credentials == null && handler.DefaultProxyCredentials == null, "handler still disables ambient credentials and redirects");

            string a = new Uri(origin.Address, "alpha/v1/chat/completions").AbsoluteUri;
            string b = new Uri(origin.Address, "beta/v1/responses").AbsoluteUri;
            var prefs = new Preferences { Url = a, Model = Model };
            var calls = (Call[])Enum.GetValues(typeof(Call));
            foreach (Call call in calls)
                await Success(origin, call, prefs.Options());
            Equal(0, Volatile.Read(ref resolutions), "direct traffic does not resolve the system proxy");

            prefs.SetSystemProxy(a, true);
            var alpha = prefs.Options();
            prefs.Url = b;
            var beta = prefs.Options();
            Check(alpha.UseSystemProxy && !beta.UseSystemProxy, "two custom services on one origin use independent settings");
            Check(ReferenceEquals(Planner.GetClient(beta), Planner.GetClient(null)), "default callers share the direct client");
            Check(ReferenceEquals(Planner.GetClient(alpha), Planner.GetClient(alpha)), "proxy callers share a client");
            Check(!ReferenceEquals(Planner.GetClient(alpha), Planner.GetClient(beta)), "direct and proxy client pools are distinct");
            foreach (Call call in calls)
            {
                await Success(proxy, call, alpha);
                await Success(origin, call, beta);
            }
            Check(Volatile.Read(ref resolutions) > 0, "normal proxy traffic used the process-local resolver");

            var explicitProxy = proxy.Expect(Call.Models, beta, Reply.Success);
            using (var limit = new CancellationTokenSource(Deadline))
            {
                string[] models = await ModelCatalog.ListAsync(beta, limit.Token, proxyHandler, Deadline);
                Equal(Model, models.Single(), "list overload uses the injected handler");
                await Within(explicitProxy.Arrived.Task, "injected proxy model list");
            }

            foreach (Call call in calls)
            {
                int directRequests = origin.Requests;
                var failure = proxy.Expect(call, alpha, Reply.Unavailable);
                using (var limit = new CancellationTokenSource(Deadline))
                {
                    var error = await Reject<InvalidOperationException>(Invoke(call, alpha, limit.Token), call + " proxy failure");
                    Check(error.Message.Contains("502"), call + " reports the proxy's HTTP failure");
                }
                await Within(failure.Arrived.Task, call + " proxy failure");
                Equal(directRequests, origin.Requests, call + " does not retry direct after a proxy failure");

                var pending = proxy.Expect(call, alpha, Reply.Hold);
                using (var cancel = new CancellationTokenSource())
                {
                    Task<string> request = Invoke(call, alpha, cancel.Token);
                    try
                    {
                        await Within(pending.Arrived.Task, call + " reaches proxy before cancellation");
                        cancel.Cancel();
                        var error = await Reject<OperationCanceledException>(request, call + " cancellation");
                        Equal(cancel.Token, error.CancellationToken, call + " preserves caller cancellation");
                    }
                    finally
                    {
                        cancel.Cancel();
                        pending.Release.TrySetResult(true);
                    }
                }
                Equal(directRequests, origin.Requests, call + " does not retry direct after cancellation");
            }

            var truncated = proxy.Expect(Call.Next, alpha, Reply.Truncated);
            int beforeTruncation = origin.Requests;
            using (var limit = new CancellationTokenSource(Deadline))
                await Reject<InvalidOperationException>(Invoke(Call.Next, alpha, limit.Token), "truncated proxy response");
            await Within(truncated.Arrived.Task, "truncated response was served by the proxy");
            Equal(beforeTruncation, origin.Requests, "a broken proxy response does not fall back to the origin");

            prefs.SetSystemProxy(a, false);
            prefs.SetSystemProxy(b, true);
            prefs.Url = a;
            var directAlpha = prefs.Options();
            prefs.Url = b;
            var proxiedBeta = prefs.Options();
            foreach (Call call in calls)
            {
                await Success(origin, call, directAlpha);
                await Success(proxy, call, proxiedBeta);
            }
            origin.Verify();
            proxy.Verify();
        }
        finally { Planner.ResolveSystemProxy = resolver; }
    }

    static async Task Success(LocalHttp server, Call call, ModelOptions model)
    {
        var exchange = server.Expect(call, model, Reply.Success);
        using var limit = new CancellationTokenSource(Deadline);
        string operation = call + (server.Proxied ? " via proxy" : " via origin");
        try
        {
            Equal(call == Call.Models ? Model : call == Call.Next ? "done" : "answer",
                await Invoke(call, model, limit.Token), operation + " result");
            await Within(exchange.Arrived.Task, operation + " reached the expected listener");
        }
        catch (Exception error)
        {
            if (exchange.Arrived.Task.IsFaulted) await exchange.Arrived.Task;
            throw new InvalidOperationException(operation + " failed", error);
        }
    }

    static async Task<string> Invoke(Call call, ModelOptions model, CancellationToken ct)
    {
        switch (call)
        {
            case Call.Models: return (await ModelCatalog.ListAsync(model, ct)).Single();
            case Call.Speech: return (await Planner.DecideSpeech(model, Words, null, false, ct)).Kind;
            case Call.Text: return (await Planner.DecideText(model, Words, null, false, ct)).Kind;
            case Call.Next:
                var view = new View { items = new List<Item>(), token = "proxy-fixture-observation" };
                return (await Planner.Next(Words, view, null, ct, model, null)).op;
            default: throw new ArgumentOutOfRangeException(nameof(call));
        }
    }

    static async Task Within(Task task, string operation)
    {
        if (await Task.WhenAny(task, Task.Delay(Deadline)) != task)
            throw new TimeoutException(operation);
        await task;
    }

    static async Task<T> Reject<T>(Task task, string operation) where T : Exception
    {
        try { await Within(task, operation); }
        catch (T error) { return error; }
        throw new Exception(operation + " unexpectedly succeeded");
    }

    static void Check(bool condition, string operation)
    {
        if (!condition) throw new InvalidOperationException(operation);
        Interlocked.Increment(ref checks);
    }

    static void Equal<T>(T expected, T actual, string operation) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), operation);

    sealed class FixtureProxy : IWebProxy
    {
        readonly Uri origin, proxy;
        public FixtureProxy(Uri origin, Uri proxy) { this.origin = origin; this.proxy = proxy; }
        public ICredentials Credentials { get; set; }
        public Uri GetProxy(Uri destination)
        {
            if (destination.Scheme != origin.Scheme || destination.Host != origin.Host || destination.Port != origin.Port)
                throw new InvalidOperationException("Fixture proxy only accepts the local test origin.");
            return proxy;
        }
        public bool IsBypassed(Uri destination) => false;
    }

    sealed class Exchange
    {
        public readonly string Method, Target, BodyField, Response;
        public readonly Reply Reply;
        public readonly TaskCompletionSource<bool> Arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exchange(Call call, ModelOptions model, bool proxied, Reply reply)
        {
            Reply = reply;
            var endpoint = new Uri(model.Url);
            bool responses = endpoint.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal);
            Method = call == Call.Models ? "GET" : "POST";
            if (call == Call.Models)
            {
                string suffix = responses ? "/responses" : "/chat/completions";
                endpoint = new UriBuilder(endpoint) { Path = endpoint.AbsolutePath.Substring(0, endpoint.AbsolutePath.Length - suffix.Length) + "/models" }.Uri;
                Response = Json.Dump(new { data = new[] { new { id = Model } } });
            }
            else
            {
                BodyField = call == Call.Next ? "task" : call == Call.Speech ? "speech" : "request";
                string content = call == Call.Next
                    ? Json.Dump(new { op = "done", id = 0, text = "fixture result" })
                    : Json.Dump(new { op = "answer", text = "fixture answer" });
                Response = Json.Dump(responses
                    ? (object)new { status = "completed", output_text = content }
                    : new { choices = new[] { new { message = new { content } } } });
            }
            Target = proxied ? endpoint.AbsoluteUri : endpoint.PathAndQuery;
        }

        public void CheckBody(byte[] body)
        {
            if (BodyField == null)
            {
                Equal(0, body.Length, "model discovery has no request body");
                return;
            }
            string json = Encoding.UTF8.GetString(body);
            Check(json.Contains(Model) && json.Contains("\\\"" + BodyField + "\\\"") && json.Contains(Words),
                "request body identifies the production " + BodyField + " entry point");
        }
    }

    sealed class LocalHttp : IDisposable
    {
        readonly bool proxied;
        readonly IPAddress bind;
        readonly TcpListener listener;
        readonly ConcurrentQueue<Exchange> expected = new ConcurrentQueue<Exchange>();
        readonly ConcurrentQueue<Exception> faults = new ConcurrentQueue<Exception>();
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly object gate = new object();
        readonly Task worker;
        TcpClient active;
        int requests;
        public Uri Address { get; }
        public bool Proxied => proxied;
        public int Requests => Volatile.Read(ref requests);

        public LocalHttp(IPAddress bind, bool proxied)
        {
            this.proxied = proxied;
            this.bind = bind;
            listener = new TcpListener(bind, 0) { ExclusiveAddressUse = true };
            listener.Start();
            Address = new UriBuilder("http", bind.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port).Uri;
            worker = Task.Run(Serve);
        }

        public Exchange Expect(Call call, ModelOptions model, Reply reply)
        {
            var exchange = new Exchange(call, model, proxied, reply);
            expected.Enqueue(exchange);
            return exchange;
        }

        void Serve()
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var client = listener.AcceptTcpClient();
                    if (!bind.Equals(((IPEndPoint)client.Client.RemoteEndPoint).Address))
                        continue;
                    lock (gate)
                    {
                        if (stop.IsCancellationRequested) return;
                        active = client;
                    }
                    try { ServeRequest(client); }
                    finally { lock (gate) active = null; }
                }
                catch (Exception) when (stop.IsCancellationRequested) { return; }
                catch (Exception error) { faults.Enqueue(error); }
            }
        }

        void ServeRequest(TcpClient client)
        {
            client.ReceiveTimeout = client.SendTimeout = (int)Deadline.TotalMilliseconds;
            using var stream = client.GetStream();
            using var input = new BufferedStream(stream);
            string line = ReadLine(input);
            Interlocked.Increment(ref requests);
            if (!expected.TryDequeue(out var exchange))
            {
                faults.Enqueue(new InvalidOperationException("Unexpected HTTP request on " + (proxied ? "proxy" : "origin")));
                Write(stream, 500, "{}");
                return;
            }
            try
            {
                Check(line.StartsWith(exchange.Method + " " + exchange.Target + " HTTP/1.", StringComparison.Ordinal),
                    "request matched expected method, target and HTTP routing form");
                int length = 0;
                bool sendContinue = false;
                int headers = 0;
                while ((line = ReadLine(input)).Length != 0)
                {
                    int colon = line.IndexOf(':');
                    if (++headers >= 64 || colon <= 0)
                        throw new InvalidDataException("Malformed or excessive fixture headers.");
                    string name = line.Substring(0, colon);
                    if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Unexpected credentials or cookies in fixture request.");
                    if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(line.Substring(colon + 1));
                    if (name.Equals("Expect", StringComparison.OrdinalIgnoreCase))
                        sendContinue = line.Substring(colon + 1).Trim().Equals("100-continue", StringComparison.OrdinalIgnoreCase);
                }
                if (length < 0 || length > 128 * 1024)
                    throw new InvalidDataException("Fixture request body exceeds the size limit.");
                Check(!sendContinue, "model requests do not wait for a 100 Continue reply");
                var body = new byte[length];
                for (int offset = 0; offset < length;)
                {
                    int read = input.Read(body, offset, length - offset);
                    if (read == 0) throw new EndOfStreamException("Incomplete fixture request.");
                    offset += read;
                }
                exchange.CheckBody(body);
                exchange.Arrived.TrySetResult(true);
                if (exchange.Reply == Reply.Hold)
                {
                    exchange.Release.Task.Wait(stop.Token);
                    return;
                }
                Write(stream, exchange.Reply == Reply.Unavailable ? 502 : 200, exchange.Response,
                    exchange.Reply == Reply.Truncated);
            }
            catch (Exception error)
            {
                exchange.Arrived.TrySetException(error);
                throw;
            }
        }

        static string ReadLine(Stream stream)
        {
            var line = new StringBuilder();
            while (line.Length < 8192)
            {
                int next = stream.ReadByte();
                if (next < 0) throw new EndOfStreamException("Incomplete fixture headers.");
                if (next == '\n') return line.ToString().TrimEnd('\r');
                line.Append((char)next);
            }
            throw new InvalidDataException("Fixture header exceeds the size limit.");
        }

        static void Write(Stream stream, int status, string json, bool truncated = false)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " Fixture\r\nContent-Type: application/json\r\nContent-Length: " +
                body.Length + "\r\nConnection: close\r\n\r\n");
            stream.Write(head, 0, head.Length);
            stream.Write(body, 0, body.Length - (truncated ? 1 : 0));
        }

        public void Verify()
        {
            Check(expected.IsEmpty, "all expected requests reached the listener");
            if (faults.TryPeek(out var fault))
                throw new InvalidOperationException("Local HTTP fixture failed.", fault);
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            lock (gate) active?.Close();
            worker.GetAwaiter().GetResult();
            stop.Dispose();
        }
    }
}
