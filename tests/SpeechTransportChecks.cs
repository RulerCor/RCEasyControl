using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class SpeechTransportChecks
{
    const string Key = "fixture-speech-key";
    const string Model = "fixture-realtime-1.3";
    const string OpenAiHost = "api.openai.com";
    const string GoogleHost = "generativelanguage.googleapis.com";
    const string OpenAiPath = "/v1/realtime";
    const string GooglePath = "/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
    const int WaitMs = 5000;
    static readonly Type TransportType = typeof(RealtimeLink).GetNestedType("Transport", BindingFlags.NonPublic);
    static int cases;

    static int Main()
    {
        try
        {
            foreach (bool gemini in new[] { false, true })
            {
                LocalUpgrade(gemini, false);
                LocalUpgrade(gemini, true);
                RejectProxy(gemini);
                InterruptTunnel(gemini);
            }
            RejectInputs();
            RejectProviderError();
            RejectUnresponsiveLookup(StopMode.Cancel);
            RejectUnresponsiveLookup(StopMode.Abort);
            RejectUnresponsiveLookup(StopMode.Dispose);
            RejectUnresponsiveLookup(StopMode.Timeout);
            Console.WriteLine("SpeechTransportChecks 通过 {0} 组本地检查。", cases);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("SpeechTransportChecks 完成 {0} 组后失败。{1}", cases, ex);
            return 1;
        }
    }

    static void LocalUpgrade(bool gemini, bool useProxy)
    {
        // Exercise the same route and HTTP upgrade code on a loopback wire with a fixture credential.
        // SpeechTransport.Open keeps its official WSS endpoint and validates TLS before this upgrade.
        var fields = new object[] { gemini, gemini ? "models/fixture-live" : Model, Key, null, null };
        var speechRequest = typeof(RealtimeLink.SpeechTransport).GetMethod("Request", BindingFlags.NonPublic | BindingFlags.Static);
        var official = (Uri)speechRequest.Invoke(null, fields);
        string path = gemini ? GooglePath : OpenAiPath;
        string query = gemini ? "" : "?model=" + Model;
        Check(official.AbsoluteUri == "wss://" + (gemini ? GoogleHost : OpenAiHost) + path, "固定 WSS 目标");

        using var peerSite = new Listener();
        using var unusedOrigin = new Listener();
        int port = useProxy ? unusedOrigin.Port : peerSite.Port;
        var origin = new Uri("ws://127.0.0.1:" + port + path);
        var proxy = new Route(_ => peerSite.Address);
        Func<IWebProxy> route = useProxy ? () => proxy : (Func<IWebProxy>)null;
        using var wire = (IDisposable)Activator.CreateInstance(TransportType, true);
        var opener = TransportType.GetMethod("OpenConnection", BindingFlags.Instance | BindingFlags.NonPublic);
        var opening = (Task)opener.Invoke(wire, new[] { origin, fields[3], fields[4], route, CancellationToken.None });
        using var client = peerSite.Accept();
        var peer = client.GetStream();
        string authority = "127.0.0.1:" + port;
        if (useProxy)
        {
            CheckConnect(peer, authority);
            Write(peer, "HTTP/1.1 200 OK\r\n\r\n");
        }
        string request = ReadHeader(peer);
        string[] lines = request.Split(new[] { "\r\n" }, StringSplitOptions.None);
        Check(lines[0] == "GET " + path + query + " HTTP/1.1" && lines[1] == "Host: " + authority, "Upgrade 路径和主机");
        var auth = gemini ? "x-goog-api-key: " + Key : "Authorization: Bearer " + Key;
        var otherAuth = gemini ? "Authorization:" : "x-goog-api-key:";
        Check(Array.IndexOf(lines, auth) >= 0 && request.IndexOf(otherAuth, StringComparison.OrdinalIgnoreCase) < 0 &&
            request.IndexOf(Key, StringComparison.Ordinal) == request.LastIndexOf(Key, StringComparison.Ordinal),
            "供应商凭据仅出现在对应认证头");
        const string nonceHeader = "Sec-WebSocket-Key: ";
        string nonce = Array.Find(lines, line => line.StartsWith(nonceHeader, StringComparison.Ordinal))?.Substring(nonceHeader.Length);
        Check(nonce != null, "Upgrade 包含客户端握手 nonce");
        using var sha = SHA1.Create();
        var accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(nonce + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        Write(peer, "HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
            "Sec-WebSocket-Accept: " + accept + "\r\n\r\n");
        var frame = new byte[] { 0x81, 1, (byte)'x' };
        peer.Write(frame, 0, frame.Length);
        Finish(opening);
        var socket = (WebSocket)TransportType.GetProperty("Socket").GetValue(wire);
        var data = new byte[16];
        var read = socket.ReceiveAsync(new ArraySegment<byte>(data), CancellationToken.None);
        Finish(read);
        Check(read.Result.EndOfMessage && read.Result.MessageType == WebSocketMessageType.Text &&
            read.Result.Count == 1 && data[0] == (byte)'x', "升级后保留完整 WebSocket 帧");
        Check(!unusedOrigin.Pending, "代理模式未额外访问源站");
        var blockedRead = socket.ReceiveAsync(new ArraySegment<byte>(data), CancellationToken.None);
        Check(!blockedRead.IsCompleted, "WebSocket 读取在等待下一帧");
        TransportType.GetMethod("Abort", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(wire, null);
        Check(((IAsyncResult)blockedRead).AsyncWaitHandle.WaitOne(WaitMs) &&
            (blockedRead.IsFaulted || blockedRead.IsCanceled), "中止底层 TCP 会唤醒等待中的 WebSocket 读取");
        _ = blockedRead.Exception;
        cases++;
    }

    static void RejectProxy(bool gemini)
    {
        using var proxy = new Listener();
        using var transport = new RealtimeLink.SpeechTransport();
        var route = new Route(_ => proxy.Address);
        var opening = transport.Open(gemini, Model, Key, () => route, CancellationToken.None);
        using var client = proxy.Accept();
        string host = gemini ? GoogleHost : OpenAiHost;
        Check(route.Destination.AbsoluteUri == "https://" + host + (gemini ? GooglePath : OpenAiPath), "PAC 仅获得固定 HTTPS 路径");
        CheckConnect(client.GetStream(), host + ":443");
        Write(client.GetStream(), "HTTP/1.1 407 Proxy Authentication Required\r\nX-Echo: " + Key + "\r\n\r\n");
        CheckFailure<InvalidOperationException>(opening);
        Check(transport.Socket == null && !proxy.Pending, "代理拒绝后关闭且不再请求代理");
        var report = TraceBook.Report();
        Check(report.Contains("[LiveProxyStatus]  n=407") && !report.Contains(Key), "CONNECT status must be logged without proxy headers");
        Closed(client);
        cases++;
    }

    static void InterruptTunnel(bool duringTls)
    {
        using var proxy = new Listener();
        using var transport = new RealtimeLink.SpeechTransport();
        using var stop = new CancellationTokenSource();
        var opening = transport.Open(duringTls, Model, Key, () => new Route(_ => proxy.Address), stop.Token);
        using var client = proxy.Accept();
        var peer = client.GetStream();
        CheckConnect(peer, (duringTls ? GoogleHost : OpenAiHost) + ":443");
        if (duringTls)
        {
            Write(peer, "HTTP/1.1 200 OK\r\n\r\n");
            Check(peer.ReadByte() == 0x16 && peer.ReadByte() == 3 && peer.ReadByte() >= 0, "CONNECT 后首先启动目标 TLS");
            int high = peer.ReadByte(), low = peer.ReadByte();
            Check(high >= 0 && low >= 0 && (high != 0 || low != 0), "TLS 握手记录长度");
            var hello = new byte[(high << 8) | low];
            for (int offset = 0; offset < hello.Length;)
            {
                int count = peer.Read(hello, offset, hello.Length - offset);
                Check(count > 0, "接收到完整 ClientHello");
                offset += count;
            }
            Check(hello[0] == 1 && !Encoding.ASCII.GetString(hello).Contains(Key), "目标 TLS 认证前未发送密钥");
            transport.Abort();
        }
        else
        {
            Write(peer, "HTTP/1.1 200 OK\r\nX-Fixture: incomplete");
            stop.Cancel();
        }
        CheckFailure<OperationCanceledException>(opening);
        Check(transport.Socket == null, "取消过程中未发布 Socket");
        Closed(client);
        cases++;
    }

    static void RejectInputs()
    {
        using var transport = new RealtimeLink.SpeechTransport();
        int queries = 0;
        Func<IWebProxy> route = () => { Interlocked.Increment(ref queries); return null; };
        foreach (bool gemini in new[] { false, true })
            foreach (string invalid in new[] { null, "", " " + Key, Key + "\r\nInjected: fixture", Key + "\0", Key + "中", new string('k', 4097) })
                CheckFailure<ArgumentException>(transport.Open(gemini, Model, invalid, route, CancellationToken.None));
        CheckFailure<ArgumentException>(transport.Open(true, null, Key + ",extra", route, CancellationToken.None));
        foreach (string invalid in new[] { null, "", "https://example.invalid/v1/realtime", "bad&key=injection",
            "prefix-" + Key, "sk-fixture-not-a-real-key", new string('a', 129) })
            CheckFailure<ArgumentException>(transport.Open(false, invalid, Key, route, CancellationToken.None));
        CheckFailure<OperationCanceledException>(transport.Open(false, Model, Key, route, new CancellationToken(true)));
        transport.Dispose();
        CheckFailure<ObjectDisposedException>(transport.Open(true, null, Key, route, CancellationToken.None));
        Check(queries == 0 && transport.Socket == null, "非法输入、已取消及已释放的连接未进入代理或网络路径");
        cases++;
    }

    static void RejectProviderError()
    {
        using var transport = new RealtimeLink.SpeechTransport();
        CheckFailure<InvalidOperationException>(transport.Open(false, Model, Key,
            () => throw new InvalidOperationException("fixture error " + Key), CancellationToken.None));
        CheckFailure<ObjectDisposedException>(transport.Open(false, Model, Key,
            () => throw new InvalidOperationException("fixture retry"), CancellationToken.None));
        cases++;
    }

    enum StopMode { Cancel, Abort, Dispose, Timeout }

    static void RejectUnresponsiveLookup(StopMode mode)
    {
        using var proxy = new Listener();
        using var transport = new RealtimeLink.SpeechTransport();
        using var stop = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        var route = new Route(_ =>
        {
            entered.Set();
            try { return release.Wait(TimeSpan.FromSeconds(25)) ? proxy.Address : throw new TimeoutException(); }
            finally { returned.Set(); }
        });
        var opening = transport.Open(true, null, Key, () => route, stop.Token);
        try
        {
            Check(entered.Wait(WaitMs), "进入隔离 PAC 模拟查询");
            CheckFailure<InvalidOperationException>(transport.Open(true, null, Key, () => route, CancellationToken.None));
            if (mode == StopMode.Timeout)
                CheckFailure<TimeoutException>(opening, 16000);
            else
            {
                var timer = Stopwatch.StartNew();
                switch (mode)
                {
                    case StopMode.Cancel: stop.Cancel(); break;
                    case StopMode.Abort: transport.Abort(); break;
                    case StopMode.Dispose: Parallel.Invoke(transport.Abort, transport.Dispose, transport.Dispose); break;
                }
                Check(timer.ElapsedMilliseconds < 1000, "停止调用不会等待挂起的 PAC 查询");
                CheckFailure<OperationCanceledException>(opening);
            }
            Parallel.Invoke(transport.Abort, transport.Dispose, transport.Dispose);
            Check(transport.Socket == null, "并发停止和重复释放后没有活动 Socket");
        }
        finally
        {
            release.Set();
            Check(returned.Wait(WaitMs), "PAC 模拟查询在清理时返回");
        }
        Check(!proxy.Pending, "PAC 停止后返回的代理地址不触发连接");
        cases++;
    }

    static void CheckConnect(Stream peer, string authority) => Check(
        ReadHeader(peer) == "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n",
        "CONNECT 仅包含目标主机和端口");

    static string ReadHeader(Stream peer)
    {
        var text = new StringBuilder();
        while (text.Length < 8192)
        {
            int value = peer.ReadByte();
            Check(value >= 0, "收到完整请求头");
            text.Append((char)value);
            if (value == '\n' && text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                return text.ToString();
        }
        throw new InvalidDataException("测试收到过长请求头。");
    }

    static void Write(Stream peer, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        peer.Write(bytes, 0, bytes.Length);
    }

    static void Closed(TcpClient client)
    {
        try { Check(client.Client.Receive(new byte[1]) == 0, "预期代理连接已经关闭"); }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { }
    }

    static void Finish(Task task)
    {
        Check(((IAsyncResult)task).AsyncWaitHandle.WaitOne(WaitMs), "异步操作在时限内完成");
        task.GetAwaiter().GetResult();
    }

    static void CheckFailure<T>(Task task, int wait = WaitMs) where T : Exception
    {
        Check(((IAsyncResult)task).AsyncWaitHandle.WaitOne(wait), "连接失败或取消在时限内完成");
        try { task.GetAwaiter().GetResult(); }
        catch (T ex)
        {
            Check(ex.InnerException == null && !ex.ToString().Contains(Key), "错误诊断未保留凭据或代理错误正文");
            return;
        }
        throw new InvalidOperationException("预期错误 " + typeof(T).Name);
    }

    static void Check(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException(label);
    }

    sealed class Route : IWebProxy
    {
        readonly Func<Uri, Uri> getProxy;
        internal Uri Destination { get; private set; }
        internal Route(Func<Uri, Uri> getProxy) { this.getProxy = getProxy; }
        public Uri GetProxy(Uri destination) => getProxy(Destination = destination);
        public bool IsBypassed(Uri destination) => throw new InvalidOperationException("不能重复查询代理路由。");
        public ICredentials Credentials
        {
            get => throw new InvalidOperationException("不能读取系统代理凭据。");
            set => throw new InvalidOperationException("不能更改系统代理凭据。");
        }
    }

    sealed class Listener : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        internal Listener() { listener.Start(); }
        internal bool Pending => listener.Pending();
        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal Uri Address => new Uri("http://127.0.0.1:" + Port);

        internal TcpClient Accept()
        {
            var pending = listener.AcceptTcpClientAsync();
            Finish(pending);
            var client = pending.Result;
            client.ReceiveTimeout = WaitMs;
            client.SendTimeout = WaitMs;
            return client;
        }

        public void Dispose() => listener.Stop();
    }
}
