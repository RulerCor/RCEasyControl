using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class RealtimeProxyChecks
{
    const string FixtureKey = "fixture-not-a-real-key";
    const int WaitMs = 5000;
    static int cases;

    static int Main()
    {
        try
        {
            Run();
            Console.WriteLine("本地代理检查通过 {0} 组。", cases);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("完成 {0} 组后失败。{1} {2}", cases, e.GetType().Name, e.Message);
            Console.Error.WriteLine(e.StackTrace);
            return 1;
        }
    }

    static void Run()
    {
        DirectByDefault();
        PlainLoopbackSkipsProxy();
        SystemBypass();
        ConnectTunnel("127.0.0.1", "HTTP/1.0 200\r\n\r\n");
        ConnectTunnel("[::1]", "HTTP/1.1 204\r\n\r\n");
        const string prefix = "HTTP/1.1 200 OK\r\nX-Fixture: ";
        const string suffix = "\r\n\r\n";
        ConnectTunnel("127.0.0.1", prefix + new string('x', 8192 - prefix.Length - suffix.Length) + suffix);
        RejectTunnel(prefix + new string('x', 8193 - prefix.Length - suffix.Length) + suffix, "限长");
        RejectTunnel("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Negotiate\r\n" +
            "Proxy-Authenticate: Basic realm=fixture\r\n\r\n", "代理认证挑战");
        RejectTunnel("HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:1/\r\n\r\n", "代理重定向");
        RejectTunnel("HTTP/1.1 2000 Bad Status\r\n\r\n", "非法状态码");
        RejectTunnel("HTTP/1.1 200 OK\r\n Bad: header\r\n\r\n", "非法响应头");
        RejectTunnel("HTTP/1.1 200 OK\r\n\0: header\r\n\r\n", "非法控制字符");
        RejectTunnel("HTTP/1.1 200 OK\r\nX-Fixture: cut", "提前断开", true);
        StalledTunnel(false);
        StalledTunnel(true);
        CancelDuringOriginTls();
        StalledLookup(false);
        StalledLookup(true);
        ProxySocketFailure();
        InvalidProxy(new Uri("socks5://127.0.0.1:1080"));
        InvalidProxy(new Uri("http://fixture-user:fixture-pass@127.0.0.1:1"));
        InvalidProxy(null);
        HttpsProxyStartsWithTls();
    }

    static void DirectByDefault()
    {
        using var origin = new Listener();
        var opening = RealtimeLink.ConnectAsync(Options(origin, () => throw new Exception("默认直连不查询代理"), false), default);
        using var peer = origin.Accept();
        TlsHello(peer);
        peer.Close();
        Reject<InvalidOperationException>(opening);
        cases++;
    }

    static void PlainLoopbackSkipsProxy()
    {
        using var origin = new Listener();
        var options = Options(origin, () => throw new Exception("回环 WS 不查询代理"));
        options.Endpoint = "ws://127.0.0.1:" + origin.Port + "/v1/realtime";
        options.BearerKey = null;
        var opening = RealtimeLink.ConnectAsync(options, default);
        using var peer = origin.Accept();
        var request = ReadHeader(peer);
        Check(request.StartsWith("GET /v1/realtime?model=fixture HTTP/1.1\r\n") &&
            request.IndexOf("Authorization:", StringComparison.OrdinalIgnoreCase) < 0, "回环 WS 直连且无认证头");
        peer.Close();
        Reject<InvalidOperationException>(opening);
        cases++;
    }

    static void SystemBypass()
    {
        using var origin = new Listener();
        using var proxy = new Listener();
        var rules = new WebProxy(proxy.Address) { BypassList = new[] { @"^https://127\.0\.0\.1:" } };
        var route = new Route(rules.GetProxy);
        var opening = RealtimeLink.ConnectAsync(Options(origin, () => route), default);
        using var peer = origin.Accept();
        TlsHello(peer);
        Check(route.Destination.AbsoluteUri == "https://127.0.0.1:" + origin.Port + "/v1/realtime",
            "PAC/代理规则得到原始路径和端口的 HTTPS URL");
        Check(!proxy.Pending, "bypass 未访问代理");
        peer.Close();
        Reject<InvalidOperationException>(opening);
        cases++;
    }

    static void ConnectTunnel(string host, string reply)
    {
        using var origin = new Listener();
        using var proxy = new Listener();
        var options = Options(origin, () => new Route(_ => proxy.Address));
        options.Endpoint = "wss://" + host + ":" + origin.Port + "/v1/realtime";
        var opening = RealtimeLink.ConnectAsync(options, default);
        using var peer = proxy.Accept();
        CheckConnect(peer, new Uri(options.Endpoint).Host + ":" + origin.Port);
        Check(!peer.Client.Poll(50000, SelectMode.SelectRead), "CONNECT 响应前不启动 TLS");
        Write(peer, reply);
        TlsHello(peer);
        peer.Close();
        Reject<InvalidOperationException>(opening);
        Check(!origin.Pending && !proxy.Pending, "TLS 失败未重试或接触直连源站");
        cases++;
    }

    static void RejectTunnel(string reply, string label, bool shutdown = false)
    {
        using var origin = new Listener();
        using var proxy = new Listener();
        var opening = RealtimeLink.ConnectAsync(Options(origin, () => new Route(_ => proxy.Address)), default);
        using var peer = proxy.Accept();
        CheckConnect(peer, "127.0.0.1:" + origin.Port);
        Write(peer, reply);
        if (shutdown)
            peer.Client.Shutdown(SocketShutdown.Send);
        Reject<InvalidOperationException>(opening);
        Closed(peer, label + "后立即结束连接");
        Check(!origin.Pending && !proxy.Pending, label + "后没有另建连接");
        cases++;
    }

    static void StalledTunnel(bool timeout)
    {
        using var origin = new Listener();
        using var proxy = new Listener();
        using var stop = new CancellationTokenSource();
        var options = Options(origin, () => new Route(_ => proxy.Address));
        if (timeout)
            options.ConnectTimeout = TimeSpan.FromMilliseconds(800);
        var opening = RealtimeLink.ConnectAsync(options, stop.Token);
        using var peer = proxy.Accept();
        CheckConnect(peer, "127.0.0.1:" + origin.Port);
        Write(peer, "HTTP/1.1 200 OK\r\nX-Fixture: incomplete");
        if (timeout)
            Check(Reject<InvalidOperationException>(opening).Message.Contains("超时"), "代理响应等待受握手时限约束");
        else
        {
            stop.Cancel();
            Reject<OperationCanceledException>(opening);
        }
        Closed(peer, "代理半包连接被关闭");
        Check(!origin.Pending && !proxy.Pending, "取消或超时没有再连接");
        cases++;
    }

    static void StalledLookup(bool timeout)
    {
        using var origin = new Listener();
        using var proxy = new Listener();
        using var stop = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        var options = Options(origin, () => new Route(_ =>
        {
            entered.Set();
            try
            {
                Check(release.Wait(WaitMs), "测试释放代理查询");
                return proxy.Address;
            }
            finally { returned.Set(); }
        }));
        options.ConnectTimeout = TimeSpan.FromMilliseconds(800);
        var opening = RealtimeLink.ConnectAsync(options, stop.Token);
        try
        {
            Check(entered.Wait(WaitMs), "模拟 PAC 查询已进入");
            if (timeout)
                Check(Reject<InvalidOperationException>(opening).Message.Contains("超时"), "PAC 查询等待受握手时限约束");
            else
            {
                stop.Cancel();
                Reject<OperationCanceledException>(opening);
            }
        }
        finally { release.Set(); }
        Check(returned.Wait(WaitMs) && !origin.Pending && !proxy.Pending, "PAC 返回后没有开始连接");
        cases++;
    }

    static void CancelDuringOriginTls()
    {
        using var origin = new Listener();
        using var proxy = new Listener();
        using var stop = new CancellationTokenSource();
        var opening = RealtimeLink.ConnectAsync(Options(origin, () => new Route(_ => proxy.Address)), stop.Token);
        using var peer = proxy.Accept();
        CheckConnect(peer, "127.0.0.1:" + origin.Port);
        Write(peer, "HTTP/1.1 200 OK\r\n\r\n");
        TlsHello(peer);
        stop.Cancel();
        Reject<OperationCanceledException>(opening);
        Closed(peer, "取消后关闭目标 TLS 所在的代理连接");
        Check(!origin.Pending && !proxy.Pending, "目标 TLS 取消后没有再连接");
        cases++;
    }

    static void ProxySocketFailure()
    {
        using var origin = new Listener();
        using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var address = new Uri("http://" + unavailable.LocalEndPoint);
        Reject<InvalidOperationException>(RealtimeLink.ConnectAsync(Options(origin, () => new Route(_ => address)), default));
        Check(!origin.Pending, "代理端口不可用时没有直连");
        cases++;
    }

    static void InvalidProxy(Uri address)
    {
        using var origin = new Listener();
        Reject<InvalidOperationException>(RealtimeLink.ConnectAsync(Options(origin, () => new Route(_ => address)), default));
        Check(!origin.Pending, "代理配置无效时没有直连");
        cases++;
    }

    static void HttpsProxyStartsWithTls()
    {
        using var origin = new Listener();
        using var proxy = new Listener();
        var secureProxy = new UriBuilder(proxy.Address) { Scheme = "https", Port = proxy.Port }.Uri;
        var opening = RealtimeLink.ConnectAsync(Options(origin, () => new Route(_ => secureProxy)), default);
        using var peer = proxy.Accept();
        TlsHello(peer);
        peer.Close();
        Reject<InvalidOperationException>(opening);
        Check(!origin.Pending && !proxy.Pending, "代理 TLS 失败后没有明文重试或直连");
        cases++;
    }

    static RealtimeLink.Options Options(Listener origin, Func<IWebProxy> route, bool use = true) => new RealtimeLink.Options
    {
        Endpoint = "wss://127.0.0.1:" + origin.Port + "/v1/realtime",
        Model = "fixture",
        BearerKey = FixtureKey,
        UseSystemProxy = use,
        SystemProxyProvider = route,
        ConnectTimeout = TimeSpan.FromSeconds(3)
    };

    static void CheckConnect(TcpClient peer, string authority) => Check(
        ReadHeader(peer) == "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n",
        "CONNECT 只携带目标主机和端口");

    static string ReadHeader(TcpClient peer)
    {
        var stream = peer.GetStream();
        var head = new StringBuilder();
        while (head.Length < 8192)
        {
            int b = stream.ReadByte();
            Check(b >= 0, "收到完整请求头");
            head.Append((char)b);
            if (b == '\n' && head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                return head.ToString();
        }
        throw new InvalidDataException("测试收到过长请求头");
    }

    static void TlsHello(TcpClient peer)
    {
        var stream = peer.GetStream();
        int type = stream.ReadByte();
        int major = stream.ReadByte();
        int minor = stream.ReadByte();
        int length = (stream.ReadByte() << 8) | stream.ReadByte();
        Check(type == 0x16 && major == 3 && minor >= 0 && length > 0, "收到 TLS 握手记录");
        var hello = new byte[length];
        for (int offset = 0; offset < length;)
        {
            int read = stream.Read(hello, offset, length - offset);
            Check(read > 0, "TLS 记录未截断");
            offset += read;
        }
        Check(hello[0] == 1 && !Encoding.ASCII.GetString(hello).Contains(FixtureKey), "ClientHello 不包含 API 凭据");
    }

    static void Write(TcpClient peer, string data)
    {
        var bytes = Encoding.ASCII.GetBytes(data);
        peer.GetStream().Write(bytes, 0, bytes.Length);
    }

    static void Closed(TcpClient peer, string label)
    {
        try { Check(peer.Client.Receive(new byte[1]) == 0, label); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { }
    }

    static T Reject<T>(Task task) where T : Exception
    {
        Check(((IAsyncResult)task).AsyncWaitHandle.WaitOne(WaitMs), "连接操作已结束");
        try { task.GetAwaiter().GetResult(); }
        catch (T e) { return e; }
        throw new InvalidOperationException("预期错误 " + typeof(T).Name);
    }

    static void Check(bool pass, string label)
    {
        if (!pass)
            throw new InvalidOperationException(label);
    }

    sealed class Route : IWebProxy
    {
        readonly Func<Uri, Uri> get;
        internal Uri Destination;

        internal Route(Func<Uri, Uri> get) { this.get = get; }

        public Uri GetProxy(Uri destination) => get(Destination = destination);
        public bool IsBypassed(Uri destination) => throw new InvalidOperationException("重复查询代理路由");
        public ICredentials Credentials
        {
            get => throw new InvalidOperationException("读取了系统代理凭据");
            set => throw new InvalidOperationException("写入了系统代理凭据");
        }
    }

    sealed class Listener : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        internal Listener() { listener.Start(); }
        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal Uri Address => new Uri("http://127.0.0.1:" + Port);
        internal bool Pending => listener.Pending();

        internal TcpClient Accept()
        {
            var pending = listener.AcceptTcpClientAsync();
            Check(((IAsyncResult)pending).AsyncWaitHandle.WaitOne(WaitMs), "回环站点收到连接");
            var peer = pending.GetAwaiter().GetResult();
            peer.ReceiveTimeout = WaitMs;
            peer.SendTimeout = WaitMs;
            return peer;
        }

        public void Dispose() => listener.Stop();
    }
}
