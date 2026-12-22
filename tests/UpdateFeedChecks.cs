using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class UpdateFeedChecks
{
    private const string ReleaseRoot = "https://github.com/RulerCor/RCEasyControl/releases/";
    private const string LatestUrl = ReleaseRoot + "latest/download/RCEasyControl-update-v1.txt";
    private const string TaggedFeed = ReleaseRoot + "download/v1.1.0/RCEasyControl-update-v1.txt";
    private const string InstallerUrl = ReleaseRoot + "download/v1.1.0/RCEasyControl-1.1.0-windows-x64-setup.exe";
    private const string AssetUrl = "https://release-assets.githubusercontent.com/synthetic/asset?sp=r&sig=mock%2Bvalue%3D&jwt=local";
    private const string ObjectUrl = "https://objects.githubusercontent.com/synthetic/asset";
    private const string RemoteMarker = "REMOTE_FIXTURE_SENTINEL";
    private static readonly byte[] Installer = Enumerable.Range(0, 160 * 1024).Select(i => (byte)(i % 251)).ToArray();
    private static readonly string Digest = Hash(Installer);
    private static readonly CancellationToken None = CancellationToken.None;
    private static int nextDestination;

    private static int Main()
    {
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "u-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            Run(root).GetAwaiter().GetResult();
            Console.WriteLine("更新后端离线检查通过（8 组）。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task Run(string root)
    {
        using (var key = TestKey())
        using (var otherKey = TestKey())
        using (var smallKey = TestKey(2048))
        {
            string publicKey = key.ToXmlString(false);
            string otherPublicKey = otherKey.ToXmlString(false);
            string manifest = Sign(key);
            await LatestSigned(key, publicKey, manifest);
            await RejectInvalidFeeds(key, publicKey, otherPublicKey, smallKey.ToXmlString(false), manifest);
            await RestrictRedirects(publicKey, manifest);
            await DownloadAndLock(root, publicKey, manifest);
            await RejectInvalidInstallers(root, publicKey, manifest);
            await RequireOriginalProof(root, publicKey, otherPublicKey, manifest);
            await CancelRequests(root, publicKey, manifest);
            await BoundOperations(root, publicKey, manifest);
        }
    }

    private static async Task LatestSigned(RSACryptoServiceProvider key, string publicKey, string manifest)
    {
        var handler = new MockHandler();
        handler.Add(LatestUrl, () => Redirect(TaggedFeed));
        handler.Add(TaggedFeed, () => Redirect(AssetUrl, 307));
        handler.Add(AssetUrl, () => Payload(Encoding.ASCII.GetBytes(manifest), chunked: true));
        handler.Add(LatestUrl, () => Text(Sign(key, "1.0.9")));
        handler.Add(LatestUrl, () => Text(Sign(key, size: "134217728")));
        using (var feed = new UpdateFeed(handler, publicKey))
        {
            Equal(0, handler.Calls, "构造期间不得发送请求。");
            var release = await feed.Latest(None);
            Equal(new Version(1, 1, 0), release.Version, "版本错误。");
            Equal(Digest, release.Sha256, "摘要错误。");
            Equal((long)Installer.Length, release.Size, "大小错误。");
            Equal(new Version(1, 0, 9), (await feed.Latest(None)).Version, "旧版本应交由界面判断。");
            Equal(134217728L, (await feed.Latest(None)).Size, "应接受大小上限。");
        }
        handler.Complete();
        Check(handler.WasDisposed, "应释放 HTTP 处理程序。");
    }

    private static async Task RejectInvalidFeeds(RSACryptoServiceProvider key, string publicKey, string otherKey,
        string smallKey, string manifest)
    {
        var cases = new[]
        {
            "\uFEFF" + manifest, manifest.Replace("\n", "\r\n"), manifest.TrimEnd('\n'), manifest + "\n",
            manifest.Insert(manifest.Length - 1, " "), manifest.Insert(0, " "), manifest.Replace("x64", "x86"),
            Sign(key, "1.01.0"), Sign(key, "1.1"), Sign(key, "1.1.0.0"), Sign(key, "1.1.0-beta"),
            Sign(key, "1.1.0+build"), Sign(key, "+1.1.0"), Sign(key, "1.１.0"), Sign(key, "2147483648.1.0"),
            Sign(key, size: "0"), Sign(key, size: "01"), Sign(key, size: "+1"), Sign(key, size: "134217729"),
            Sign(key, size: "9223372036854775808"), Sign(key, hash: Digest.ToUpperInvariant()),
            Sign(key, hash: Digest.Substring(1)), Sign(key, hash: new string('g', 64)),
            manifest.Replace("\n1.1.0\n", "\n1.2.0\n"), ChangeSignature(manifest, '!'),
            ChangeSignature(manifest, 'A'), new string('a', 1025)
        };
        var handler = new MockHandler();
        foreach (string invalid in cases)
            handler.Add(LatestUrl, () => Payload(Encoding.UTF8.GetBytes(invalid), chunked: true));
        handler.Add(LatestUrl, () => Payload(Encoding.ASCII.GetBytes(manifest), declared: 1));
        handler.Add(LatestUrl, () => Payload(Encoding.ASCII.GetBytes(manifest), encoding: "gzip"));
        handler.Add(LatestUrl, () => new HttpResponseMessage(HttpStatusCode.PartialContent));
        handler.Add(LatestUrl, () => throw new HttpRequestException(RemoteMarker));
        using (var feed = new UpdateFeed(handler, publicKey))
            for (int i = 0; i < cases.Length + 4; i++)
                await Reject<IOException>(() => feed.Latest(None), "无效清单 " + i);
        handler.Complete();

        foreach (string wrongKey in new[] { otherKey, smallKey, "INSERT_PUBLIC_XML_HERE" })
        {
            var wrongHandler = new MockHandler();
            wrongHandler.Add(LatestUrl, () => Text(manifest));
            using (var feed = new UpdateFeed(wrongHandler, wrongKey))
                await Reject<IOException>(() => feed.Latest(None), "拒绝不匹配或无效的公钥");
            wrongHandler.Complete();
        }
    }

    private static async Task RestrictRedirects(string publicKey, string manifest)
    {
        var handler = new MockHandler();
        var blocked = new[]
        {
            "http://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-update-v1.txt",
            "https://release-assets.githubusercontent.com.invalid/synthetic/file",
            "https://api.github.com/repos/RulerCor/RCEasyControl/releases/latest",
            "https://user@release-assets.githubusercontent.com/synthetic/file",
            "https://@release-assets.githubusercontent.com/synthetic/file",
            "//@objects.githubusercontent.com/synthetic/file",
            "https://objects.githubusercontent.com:444/synthetic/file",
            "https://objects.githubusercontent.com/synthetic/file#section",
            TaggedFeed.Replace("RulerCor", "OtherOwner"), TaggedFeed.Replace("v1.1.0", "v1.1.0-rc.1"),
            TaggedFeed.Replace("v1.1.0", "v1.01.0"), TaggedFeed.Replace("update-v1.txt", "update-v2.txt"),
            TaggedFeed + "?target=" + RemoteMarker, InstallerUrl
        };
        foreach (string location in blocked)
            handler.Add(LatestUrl, () => Redirect(location));
        handler.Add(LatestUrl, () => new HttpResponseMessage(HttpStatusCode.Redirect));
        string newerTag = TaggedFeed.Replace("v1.1.0", "v1.2.0");
        handler.Add(LatestUrl, () => Redirect(newerTag));
        handler.Add(newerTag, () => Redirect(ObjectUrl, 308));
        handler.Add(ObjectUrl, () => Text(manifest));
        handler.Add(LatestUrl, () => Redirect(TaggedFeed));
        handler.Add(TaggedFeed, () => Redirect(newerTag));
        handler.Add(LatestUrl, () => Redirect(AssetUrl));
        for (int i = 0; i < 5; i++) handler.Add(AssetUrl, () => Redirect(AssetUrl));

        using (var feed = new UpdateFeed(handler, publicKey))
        {
            for (int i = 0; i < blocked.Length; i++)
                await Reject<IOException>(() => feed.Latest(None), "拒绝跳转 " + i);
            await Reject<IOException>(() => feed.Latest(None), "拒绝缺少目标的跳转");
            await Reject<IOException>(() => feed.Latest(None), "拒绝在新标签下重放旧签名清单");
            await Reject<IOException>(() => feed.Latest(None), "拒绝跳转中切换发布标签");
            await Reject<IOException>(() => feed.Latest(None), "限制循环跳转");
        }
        handler.Complete();
    }

    private static async Task DownloadAndLock(string root, string publicKey, string manifest)
    {
        string directory = EmptyDestination(root);
        var handler = new MockHandler();
        handler.Add(LatestUrl, () => Text(manifest));
        handler.Add(InstallerUrl, () => Redirect(AssetUrl, 308));
        handler.Add(AssetUrl, () => Redirect(ObjectUrl, 303));
        handler.Add(ObjectUrl, () => Payload(Installer, chunked: true));
        UpdateRelease release;
        string path;
        var progress = new RecordingProgress();
        using (var feed = new UpdateFeed(handler, publicKey))
        {
            release = await feed.Latest(None);
            path = await feed.Download(release, directory, progress, None);
        }
        handler.Complete();

        Equal(directory, Path.GetDirectoryName(path), "下载文件须位于指定目录。");
        Check(Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) &&
            Path.GetExtension(path) == ".exe", "下载文件须使用新 GUID。");
        Check(Installer.SequenceEqual(File.ReadAllBytes(path)), "下载字节不一致。");
        Check(progress.Values.Count > 2 && progress.Values[0] == 0 && progress.Values.Last() == 100 &&
            progress.Values.Zip(progress.Values.Skip(1), (left, right) => left < right).All(value => value), "进度应递增到 100。");

        using (var file = UpdateFeed.LockVerified(path, release))
        {
            Equal(0L, file.Position, "校验锁应归位。");
            Equal((int)Installer[0], file.ReadByte(), "校验锁应可读。");
            using (File.OpenRead(path)) { }
            RejectSync<IOException>(() => { using (File.OpenWrite(path)) { } }, "锁定时禁止写入");
            RejectSync<IOException>(() => File.Delete(path), "锁定时禁止删除");
        }

        byte[] changed = ChangedInstaller();
        File.WriteAllBytes(path, changed);
        RejectSync<IOException>(() => { using (UpdateFeed.LockVerified(path, release)) { } }, "同大小文件篡改");
        File.WriteAllBytes(path, new byte[1]);
        RejectSync<IOException>(() => { using (UpdateFeed.LockVerified(path, release)) { } }, "文件大小改变");
        File.Delete(path);
    }

    private static async Task RejectInvalidInstallers(string root, string publicKey, string manifest)
    {
        string directory = EmptyDestination(root);
        var handler = new MockHandler();
        handler.Add(LatestUrl, () => Text(manifest));
        handler.Add(InstallerUrl, () => Payload(ChangedInstaller(), chunked: true));
        handler.Add(InstallerUrl, () => Payload(new byte[Installer.Length - 1], chunked: true));
        handler.Add(InstallerUrl, () => Payload(new byte[Installer.Length + 1], declared: Installer.Length));
        handler.Add(InstallerUrl, () => Payload(Installer, declared: Installer.Length + 1));
        handler.Add(InstallerUrl, () => Payload(Installer, encoding: "gzip"));
        handler.Add(InstallerUrl, () => Redirect(InstallerUrl.Replace("v1.1.0", "v1.2.0")));
        handler.Add(InstallerUrl, () => Redirect(InstallerUrl.Replace("windows-x64", "windows-arm64")));
        handler.Add(InstallerUrl, () => new HttpResponseMessage(HttpStatusCode.PartialContent));
        using (var feed = new UpdateFeed(handler, publicKey))
        {
            var release = await feed.Latest(None);
            string missing = Path.Combine(directory, "missing");
            await Reject<IOException>(() => feed.Download(release, missing, null, None), "目录未创建");
            Check(!Directory.Exists(missing), "下载不得创建目标目录。");
            string existing = Path.Combine(directory, "保留.txt");
            File.WriteAllText(existing, "已有文件");
            await Reject<IOException>(() => feed.Download(release, directory, null, None), "目录已有文件");
            Equal("已有文件", File.ReadAllText(existing), "下载应保留已有文件。");
            File.Delete(existing);
            Equal(1, handler.Calls, "目录不合格时不得请求下载。");

            for (int i = 0; i < 8; i++)
            {
                var progress = new RecordingProgress();
                await Reject<IOException>(() => feed.Download(release, directory, progress, None), "无效安装程序 " + i);
                Check(!Directory.EnumerateFileSystemEntries(directory).Any(), "失败后应清理部分下载。");
                Check(!progress.Values.Contains(100), "无效文件不应报告下载完成。");
            }
        }
        handler.Complete();
    }

    private static async Task RequireOriginalProof(string root, string publicKey, string otherKey, string manifest)
    {
        string directory = EmptyDestination(root);
        var handler = new MockHandler();
        handler.Add(LatestUrl, () => Text(manifest));
        using (var feed = new UpdateFeed(handler, publicKey))
        {
            var release = await feed.Latest(None);
            var copy = new UpdateRelease { Version = release.Version, Size = release.Size, Sha256 = release.Sha256 };
            await Reject<IOException>(() => feed.Download(copy, directory, null, None), "拒绝无签名副本");
            string path = Path.Combine(directory, "synthetic.exe");
            File.WriteAllBytes(path, Installer);
            RejectSync<IOException>(() => { using (UpdateFeed.LockVerified(path, copy)) { } }, "拒绝锁定无签名副本");
            release.Size++;
            await Reject<IOException>(() => feed.Download(release, directory, null, None), "拒绝改写大小");
            release.Size--;
            release.Sha256 = Hash(ChangedInstaller());
            RejectSync<IOException>(() => { using (UpdateFeed.LockVerified(path, release)) { } }, "拒绝改写摘要");
            release.Sha256 = Digest;
            release.Version = new Version(2, 0, 0);
            await Reject<IOException>(() => feed.Download(release, directory, null, None), "拒绝改写版本");
            release.Version = copy.Version;
            File.Delete(path);

            var otherHandler = new MockHandler();
            using (var other = new UpdateFeed(otherHandler, otherKey))
                await Reject<IOException>(() => other.Download(release, directory, null, None), "下载应使用当前公钥重新验签");
            otherHandler.Complete();
        }
        handler.Complete();
    }

    private static async Task CancelRequests(string root, string publicKey, string manifest)
    {
        var handler = new MockHandler();
        var pendingHeaders = Pending<HttpResponseMessage>();
        handler.AddAsync(LatestUrl, () => pendingHeaders.Task);
        using (var feed = new UpdateFeed(handler, publicKey))
        using (var canceled = new CancellationTokenSource())
        using (var pending = new CancellationTokenSource())
        {
            canceled.Cancel();
            var first = await Reject<OperationCanceledException>(() => feed.Latest(canceled.Token), "预先取消");
            Equal(canceled.Token, first.CancellationToken, "取消应保留调用方令牌。");
            Equal(0, handler.Calls, "预先取消时不得发送请求。");
            var request = feed.Latest(pending.Token);
            pending.Cancel();
            await Reject<OperationCanceledException>(() => request, "取消等待响应头");
            pendingHeaders.TrySetResult(Text(manifest));
        }
        handler.Complete();

        string directory = EmptyDestination(root);
        var body = new StalledBody(new byte[16]);
        handler = new MockHandler();
        handler.Add(LatestUrl, () => Text(manifest));
        handler.Add(InstallerUrl, () => Response(body));
        using (var feed = new UpdateFeed(handler, publicKey))
        using (var stop = new CancellationTokenSource())
        {
            var release = await feed.Latest(None);
            var request = feed.Download(release, directory, null, stop.Token);
            await Finish(body.ReadStarted.Task);
            Check(Directory.EnumerateFiles(directory).Any(), "应已开始写入部分下载。");
            stop.Cancel();
            await Reject<OperationCanceledException>(() => request, "取消忽略令牌的正文读取");
            Check(body.WasDisposed && !Directory.EnumerateFiles(directory).Any(), "取消应关闭流并清理文件。");
        }
        handler.Complete();
    }

    private static async Task BoundOperations(string root, string publicKey, string manifest)
    {
        var handler = new MockHandler();
        var body = new StalledBody(Array.Empty<byte>());
        handler.Add(LatestUrl, () => Response(body));
        using (var feed = new UpdateFeed(handler, publicKey, TimeSpan.FromMilliseconds(300)))
            await Reject<TimeoutException>(() => feed.Latest(None), "清单正文超时");
        Check(body.ReadStarted.Task.IsCompleted && body.WasDisposed, "清单超时应关闭正文流。");
        handler.Complete();

        string directory = EmptyDestination(root);
        handler = new MockHandler();
        body = new StalledBody(new byte[16]);
        handler.Add(LatestUrl, () => Text(manifest));
        handler.Add(InstallerUrl, () => Response(body));
        using (var feed = new UpdateFeed(handler, publicKey, TimeSpan.FromMilliseconds(500)))
        {
            var release = await feed.Latest(None);
            await Reject<TimeoutException>(() => feed.Download(release, directory, null, None), "安装程序正文超时");
        }
        Check(body.ReadStarted.Task.IsCompleted && body.WasDisposed && !Directory.EnumerateFiles(directory).Any(),
            "下载超时应关闭流并清理文件。");
        handler.Complete();

        handler = new MockHandler();
        var pendingHeaders = Pending<HttpResponseMessage>();
        handler.AddAsync(LatestUrl, () => pendingHeaders.Task);
        using (var feed = new UpdateFeed(handler, publicKey))
        {
            var request = feed.Latest(None);
            feed.Dispose();
            await Reject<OperationCanceledException>(() => request, "释放服务应取消活跃请求");
            pendingHeaders.TrySetResult(Text(manifest));
            await Reject<IOException>(() => feed.Latest(None), "服务释放后不得再检查更新");
        }
        handler.Complete();
    }

    private static RSACryptoServiceProvider TestKey(int bits = 3072) =>
        new RSACryptoServiceProvider(bits, new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey })
        { PersistKeyInCsp = false };

    private static string Sign(RSACryptoServiceProvider key, string version = "1.1.0", string size = null, string hash = null)
    {
        string content = "RCEasyControl Windows x64 v1\n" + version + "\n" +
            (size ?? Installer.Length.ToString(CultureInfo.InvariantCulture)) + "\n" + (hash ?? Digest) + "\n";
        return content + Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(content),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) + "\n";
    }

    private static string ChangeSignature(string manifest, char value)
    {
        int first = manifest.LastIndexOf('\n', manifest.Length - 2) + 1;
        return manifest.Substring(0, first) + (manifest[first] == value ? 'B' : value) + manifest.Substring(first + 1);
    }

    private static string Hash(byte[] bytes)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    private static byte[] ChangedInstaller()
    {
        var changed = (byte[])Installer.Clone();
        changed[changed.Length - 1] ^= 1;
        return changed;
    }

    private static HttpResponseMessage Redirect(string location, int code = 302)
    {
        var response = new HttpResponseMessage((HttpStatusCode)code);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Text(string text) => Payload(Encoding.ASCII.GetBytes(text));

    private static HttpResponseMessage Payload(byte[] bytes, bool chunked = false, long? declared = null, string encoding = null)
    {
        var response = chunked ? Response(new ChunkedBody(bytes)) :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        if (declared.HasValue) response.Content.Headers.ContentLength = declared;
        if (encoding != null) response.Content.Headers.ContentEncoding.Add(encoding);
        return response;
    }

    private static HttpResponseMessage Response(Stream stream) =>
        new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };

    private static string EmptyDestination(string root) =>
        Directory.CreateDirectory(Path.Combine(root, (++nextDestination).ToString(CultureInfo.InvariantCulture))).FullName;

    private static TaskCompletionSource<T> Pending<T>() =>
        new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Finish(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))) != task)
            throw new Exception("离线检查未在限时内返回。");
        await task;
    }

    private static async Task<T> Reject<T>(Func<Task> step, string name) where T : Exception
    {
        try { await Finish(step()); }
        catch (T error)
        {
            Check(!error.ToString().Contains(RemoteMarker), name + " 泄漏了远端内容。");
            return error;
        }
        throw new Exception(name + " 应被拒绝。");
    }

    private static void RejectSync<T>(Action step, string name) where T : Exception
    {
        try { step(); }
        catch (T) { return; }
        throw new Exception(name + " 应被拒绝。");
    }

    private static void Equal<T>(T expected, T actual, string message) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " 预期 " + expected + "，得到 " + actual + "。");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class RecordingProgress : IProgress<int>
    {
        internal readonly List<int> Values = new List<int>();
        public void Report(int value) => Values.Add(value);
    }

    private sealed class MockHandler : HttpMessageHandler
    {
        private readonly Queue<(string Url, Func<Task<HttpResponseMessage>> Reply)> replies =
            new Queue<(string, Func<Task<HttpResponseMessage>>)>();
        internal int Calls { get; private set; }
        internal bool WasDisposed { get; private set; }

        internal void Add(string url, Func<HttpResponseMessage> reply) => AddAsync(url, () => Task.FromResult(reply()));
        internal void AddAsync(string url, Func<Task<HttpResponseMessage>> reply) => replies.Enqueue((url, reply));
        internal void Complete() => Equal(0, replies.Count, "模拟响应未全部使用。");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Check(replies.Count != 0, "出现计划外的 HTTP 请求。");
            var next = replies.Dequeue();
            Equal(HttpMethod.Get, request.Method, "应使用 GET。");
            Equal(next.Url, request.RequestUri.AbsoluteUri, "请求地址不一致。");
            Check(!request.Headers.Contains("Cookie") && !request.Headers.Contains("Authorization") &&
                !request.Headers.Contains("Proxy-Authorization"), "请求不得包含凭据。");
            return next.Reply();
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private class ChunkedBody : MemoryStream
    {
        internal ChunkedBody(byte[] bytes) : base(bytes, false) { }
        public override bool CanSeek => false;
    }

    private sealed class StalledBody : ChunkedBody
    {
        internal readonly TaskCompletionSource<bool> ReadStarted = Pending<bool>();
        private readonly TaskCompletionSource<int> pendingRead = Pending<int>();
        internal bool WasDisposed { get; private set; }

        internal StalledBody(byte[] bytes) : base(bytes) { }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (Position != Length) return base.ReadAsync(buffer, offset, count, token);
            ReadStarted.TrySetResult(true);
            return pendingRead.Task;
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            if (disposing) pendingRead.TrySetResult(0);
            base.Dispose(disposing);
        }
    }
}
