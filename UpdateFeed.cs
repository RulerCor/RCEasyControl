using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

// Public GitHub content only. Model endpoints keep their own credential and proxy policy.
internal static class GitHubDownloads
{
    internal static HttpClientHandler CreateHandler() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        Credentials = null,
        PreAuthenticate = false,
        UseProxy = true,
        Proxy = new SystemProxy(),
        DefaultProxyCredentials = null,
        AutomaticDecompression = DecompressionMethods.None
    };

    private sealed class SystemProxy : IWebProxy
    {
        // Resolve Windows settings on the first request without inheriting application proxy credentials.
        private readonly Lazy<IWebProxy> proxy = new Lazy<IWebProxy>(WebRequest.GetSystemWebProxy);

        public ICredentials Credentials { get { return null; } set { } }
        public Uri GetProxy(Uri destination) => proxy.Value.GetProxy(destination);
        public bool IsBypassed(Uri host) => proxy.Value.IsBypassed(host);
    }
}

internal sealed class UpdateRelease
{
    internal Version Version;
    internal string Sha256;
    internal long Size;
}

internal sealed class UpdateFeed : IDisposable
{
    internal const string PublicKey = "<RSAKeyValue><Modulus>t6WQIvB3xUPSfeHtpO0wLfrO65sIN5xJU7jlqdZrKEIvVkfxCrhoBy2emJnEmxvpcpYrAhKF24xLTjrVn3HohdtgbLGfJDLdcBDOZNRx7moYMqCKtPp/ZCcENaMBWs9Is9fTuKwrxCXmsBR81Kv1eyUhuGX1ctNBj9UNclEf1JgDult/0e39CXdGN8o84GdYCITlgCeNL34+hGENS+WabYJIMra7IQv4ts5XMpehZCDjs77r5O75fyhdZ/FIHKDsTKTsaFLzlJeQ9l24PLnnzJe12IValnICw1MldIOkmmiXH00tgWYPHlEAc6Xf6Gvx5zQZ0FkT8dH6WcKRHiTkThQ4wrweslUbL1g2OZEkwIMPymOdmDg9HuYmNtf99J50j0ASuh8C9MvfLVlJwyr9KFKFt5YnC+dqBc1E6lxbzVfzg+Yy/BrjdljnxB7UuYnNch1BXa47hwmHH1YtmCiAPBBDcB0fYvMpk1K3hLScA8uDW+/UCjDsPK77NpOK+BON</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";

    private const string Header = "RCEasyControl Windows x64 v1";
    private const string GitHub = "https://github.com";
    private const string Releases = "/RulerCor/RCEasyControl/releases/";
    private const string FeedName = "RCEasyControl-update-v1.txt";
    private const string TaggedAssetPrefix = Releases + "download/v";
    private const long MaxInstallerBytes = 128L * 1024 * 1024;
    private const int MaxFeedBytes = 1024;
    private const int BufferSize = 64 * 1024;
    private const int MaxRedirects = 5;
    private const int KeyBits = 3072;
    private static readonly Uri LatestUri = new Uri(GitHub + Releases + "latest/download/" + FeedName);

    // Only records issued by Latest carry a signature. Use that snapshot for I/O across awaits.
    private static readonly ConditionalWeakTable<UpdateRelease, SignedRelease> Proofs =
        new ConditionalWeakTable<UpdateRelease, SignedRelease>();

    private readonly HttpClient client;
    private readonly string publicKey;
    private readonly TimeSpan checkTimeout;
    private readonly TimeSpan downloadTimeout;
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private bool disposed;

    internal UpdateFeed() : this(GitHubDownloads.CreateHandler(), PublicKey)
    {
    }

    internal UpdateFeed(HttpMessageHandler handler, string publicKey, TimeSpan? timeout = null)
    {
        client = new HttpClient(handler, true) { Timeout = Timeout.InfiniteTimeSpan };
        this.publicKey = publicKey;
        checkTimeout = timeout ?? TimeSpan.FromSeconds(30);
        downloadTimeout = timeout ?? TimeSpan.FromMinutes(5);
    }

    internal async Task<UpdateRelease> Latest(CancellationToken token)
    {
        using (var deadline = BeginOperation(token, checkTimeout))
        {
            try
            {
                var result = await Get(LatestUri, null, deadline.Token).ConfigureAwait(false);
                using (var response = result.Response)
                {
                    long? length = ContentLength(response);
                    if (length > MaxFeedBytes)
                        throw InvalidFeed();

                    byte[] bytes = new byte[MaxFeedBytes + 1];
                    int count = 0;
                    using (var body = await OpenBody(response, deadline.Token).ConfigureAwait(false))
                    {
                        while (count < bytes.Length)
                        {
                            int read = await ReadBody(body, bytes, count, bytes.Length - count, deadline.Token)
                                .ConfigureAwait(false);
                            if (read == 0) break;
                            count += read;
                        }
                    }

                    if (count > MaxFeedBytes || (length.HasValue && length.Value != count))
                        throw InvalidFeed();
                    var signed = Parse(bytes, count, publicKey);
                    if (result.Tag != null && result.Tag != signed.Version)
                        throw new UpdateError("更新清单版本与发布标签不一致。");
                    VerifySignature(signed, publicKey);
                    deadline.Token.ThrowIfCancellationRequested();

                    var release = new UpdateRelease
                    {
                        Version = signed.Version,
                        Sha256 = signed.Sha256,
                        Size = signed.Size
                    };
                    Proofs.Add(release, signed);
                    return release;
                }
            }
            catch (Exception error) when (IsOperationFailure(error))
            {
                throw Localize(error, token, deadline.Token, "检查更新超时。", "无法读取更新清单。");
            }
        }
    }

    internal async Task<string> Download(UpdateRelease release, string destinationDirectory,
        IProgress<int> progress, CancellationToken token)
    {
        using (var deadline = BeginOperation(token, downloadTimeout))
        {
            string ownedFile = null;
            bool verified = false;
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                var signed = GetProof(release);
                VerifySignature(signed, publicKey);
                string directory = Path.GetFullPath(destinationDirectory);
                RequireEmptyDirectory(directory);

                var url = new Uri(GitHub + InstallerPath(signed.Version));
                var result = await Get(url, signed.Version, deadline.Token).ConfigureAwait(false);
                using (var response = result.Response)
                {
                    long? length = ContentLength(response);
                    if (length.HasValue && length.Value != signed.Size)
                        throw BadInstaller();

                    using (var body = await OpenBody(response, deadline.Token).ConfigureAwait(false))
                    using (var hash = SHA256.Create())
                    {
                        RequireEmptyDirectory(directory);
                        deadline.Token.ThrowIfCancellationRequested();
                        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".exe");
                        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                        {
                            ownedFile = path;
                            progress?.Report(0);
                            int lastProgress = 0;
                            long total = 0;
                            byte[] buffer = new byte[BufferSize];
                            while (true)
                            {
                                int wanted = (int)Math.Min(buffer.Length, signed.Size - total + 1);
                                int read = await ReadBody(body, buffer, 0, wanted, deadline.Token).ConfigureAwait(false);
                                if (read == 0) break;
                                total += read;
                                if (total > signed.Size) throw BadInstaller();

                                hash.TransformBlock(buffer, 0, read, null, 0);
                                await output.WriteAsync(buffer, 0, read, deadline.Token).ConfigureAwait(false);
                                int percent = (int)Math.Min(99, total * 100 / signed.Size);
                                if (percent > lastProgress)
                                {
                                    lastProgress = percent;
                                    progress?.Report(percent);
                                }
                            }

                            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            if (total != signed.Size || DigestHex(hash.Hash) != signed.Sha256)
                                throw BadInstaller();
                            await output.FlushAsync(deadline.Token).ConfigureAwait(false);
                        }
                    }
                }

                deadline.Token.ThrowIfCancellationRequested();
                progress?.Report(100);
                deadline.Token.ThrowIfCancellationRequested();
                verified = true;
                return ownedFile;
            }
            catch (Exception error) when (IsOperationFailure(error))
            {
                throw Localize(error, token, deadline.Token, "下载更新超时。", "无法下载更新安装程序。");
            }
            finally
            {
                if (!verified && ownedFile != null)
                {
                    try { File.Delete(ownedFile); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is SecurityException) { }
                }
            }
        }
    }

    internal static FileStream LockVerified(string path, UpdateRelease release)
    {
        var signed = GetProof(release);
        VerifySignature(signed, signed.PublicKey);
        FileStream file = null;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
            using (var hash = SHA256.Create())
            {
                if (file.Length != signed.Size || DigestHex(hash.ComputeHash(file)) != signed.Sha256)
                    throw BadInstaller();
            }
            file.Position = 0;
            var verifiedFile = file;
            file = null;
            return verifiedFile;
        }
        catch (Exception error) when (!(error is UpdateError) && IsOperationFailure(error))
        {
            throw new UpdateError("无法校验本地更新安装程序。");
        }
        finally
        {
            file?.Dispose();
        }
    }

    private async Task<(HttpResponseMessage Response, Version Tag)> Get(Uri address, Version installerVersion,
        CancellationToken token)
    {
        Version tag = installerVersion;
        for (int redirects = 0; ; redirects++)
        {
            token.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            using (var request = new HttpRequestMessage(HttpMethod.Get, address))
            {
                request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                request.Headers.AcceptEncoding.ParseAdd("identity");
                response = await AwaitNetwork(client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token),
                    token, value => value.Dispose()).ConfigureAwait(false);
            }
            if (response.StatusCode == HttpStatusCode.OK)
                return (response, tag);

            using (response)
            {
                int status = (int)response.StatusCode;
                if (status != 301 && status != 302 && status != 303 && status != 307 && status != 308)
                    throw new UpdateError("更新服务器未返回完整文件。");

                Uri location = response.Headers.Location;
                if (redirects == MaxRedirects || location == null || !location.IsWellFormedOriginalString() ||
                    !Uri.TryCreate(address, location, out var next) || !AllowRedirect(next, installerVersion, ref tag))
                    throw new UpdateError("更新服务器的跳转地址无效。");
                address = next;
            }
        }
    }

    private static bool AllowRedirect(Uri next, Version installerVersion, ref Version tag)
    {
        if (next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.Fragment.Length != 0 ||
            next.UserInfo.Length != 0 || HasUserInfoDelimiter(next))
            return false;
        if (next.IdnHost == "release-assets.githubusercontent.com" || next.IdnHost == "objects.githubusercontent.com")
            return true;
        if (next.IdnHost != "github.com" || next.Query.Length != 0)
            return false;
        if (installerVersion != null)
            return next.AbsolutePath == InstallerPath(installerVersion);

        string path = next.AbsolutePath;
        const string suffix = "/" + FeedName;
        if (!path.StartsWith(TaggedAssetPrefix, StringComparison.Ordinal) ||
            !path.EndsWith(suffix, StringComparison.Ordinal) || path.Length <= TaggedAssetPrefix.Length + suffix.Length ||
            !TryVersion(path.Substring(TaggedAssetPrefix.Length, path.Length - TaggedAssetPrefix.Length - suffix.Length),
                out var nextTag) || (tag != null && nextTag != tag))
            return false;
        tag = nextTag;
        return true;
    }

    private static bool HasUserInfoDelimiter(Uri uri)
    {
        // Uri.UserInfo is empty for both a missing userinfo and an empty userinfo followed by '@'.
        string address = uri.OriginalString;
        int start = address.IndexOf("://", StringComparison.Ordinal) + 3;
        int end = address.IndexOfAny(new[] { '/', '?', '#' }, start);
        int delimiter = address.IndexOf('@', start);
        return delimiter >= 0 && (end < 0 || delimiter < end);
    }

    private static string InstallerPath(Version version) =>
        TaggedAssetPrefix + version.ToString(3) + "/RCEasyControl-" + version.ToString(3) + "-windows-x64-setup.exe";

    private static long? ContentLength(HttpResponseMessage response)
    {
        if (response.Content == null || response.Content.Headers.ContentEncoding.Count != 0)
            throw new UpdateError("更新服务器返回了不受支持的文件编码。");
        return response.Content.Headers.ContentLength;
    }

    private static Task<Stream> OpenBody(HttpResponseMessage response, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return AwaitNetwork(response.Content.ReadAsStreamAsync(), token, value => value.Dispose());
    }

    private static Task<int> ReadBody(Stream stream, byte[] buffer, int offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return AwaitNetwork(stream.ReadAsync(buffer, offset, count, token), token);
    }

    private static async Task<T> AwaitNetwork<T>(Task<T> operation, CancellationToken token, Action<T> discard = null)
    {
        // .NET Framework response streams can ignore a ReadAsync cancellation token after headers arrive.
        if (!operation.IsCompleted)
        {
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => stopped.TrySetResult(true)))
            {
                if (await Task.WhenAny(operation, stopped.Task).ConfigureAwait(false) != operation)
                {
                    _ = DiscardLateResult(operation, discard);
                    token.ThrowIfCancellationRequested();
                }
            }
        }
        return await operation.ConfigureAwait(false);
    }

    private static async Task DiscardLateResult<T>(Task<T> operation, Action<T> discard)
    {
        try
        {
            T result = await operation.ConfigureAwait(false);
            discard?.Invoke(result);
        }
        catch (Exception) { }
    }

    private static SignedRelease Parse(byte[] bytes, int count, string publicKey)
    {
        for (int i = 0; i < count; i++)
        {
            byte c = bytes[i];
            if (c != '\n' && (c < 32 || c > 126)) throw InvalidFeed();
        }
        string[] fields = Encoding.ASCII.GetString(bytes, 0, count).Split('\n');
        if (fields.Length != 6 || fields[0] != Header || fields[5] != "" || !TryVersion(fields[1], out var version) ||
            !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long size) ||
            size <= 0 || size > MaxInstallerBytes || fields[2] != size.ToString(CultureInfo.InvariantCulture) ||
            !IsSha256(fields[3]) || fields[4].Length != 512)
            throw InvalidFeed();

        byte[] signature = Convert.FromBase64String(fields[4]);
        if (signature.Length != KeyBits / 8 || Convert.ToBase64String(signature) != fields[4])
            throw InvalidFeed();
        var payload = new byte[count - fields[4].Length - 1];
        Buffer.BlockCopy(bytes, 0, payload, 0, payload.Length);
        return new SignedRelease(version, fields[3], size, payload, signature, publicKey);
    }

    private static bool TryVersion(string text, out Version version) =>
        Version.TryParse(text, out version) && version.Build >= 0 && version.Revision < 0 && text == version.ToString(3);

    private static bool IsSha256(string text)
    {
        if (text.Length != 64) return false;
        foreach (char c in text)
            if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
        return true;
    }

    private static SignedRelease GetProof(UpdateRelease release)
    {
        if (release == null || !Proofs.TryGetValue(release, out var signed) || release.Version != signed.Version ||
            release.Size != signed.Size || release.Sha256 != signed.Sha256)
            throw new UpdateError("更新清单未经验证或已更改。");
        return signed;
    }

    private static void VerifySignature(SignedRelease signed, string key)
    {
        bool valid;
        try
        {
            using (var rsa = new RSACryptoServiceProvider(new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey }))
            {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(key);
                valid = rsa.PublicOnly && rsa.KeySize == KeyBits &&
                    rsa.VerifyData(signed.Payload, signed.Signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
        }
        catch (Exception error) when (error is CryptographicException || error is XmlException || error is XmlSyntaxException ||
            error is ArgumentException || error is FormatException)
        {
            throw new UpdateError("更新验签公钥无效。");
        }
        if (!valid) throw new UpdateError("更新清单签名无效。");
    }

    private static void RequireEmptyDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            throw new UpdateError("更新下载目录必须已创建且为空。");
        using (var files = Directory.EnumerateFileSystemEntries(directory).GetEnumerator())
            if (files.MoveNext()) throw new UpdateError("更新下载目录必须已创建且为空。");
    }

    private CancellationTokenSource BeginOperation(CancellationToken token, TimeSpan timeout)
    {
        lock (lifetime)
        {
            if (disposed) throw new UpdateError("更新服务已关闭。");
            var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            deadline.CancelAfter(timeout);
            return deadline;
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            disposed = true;
        }
        try { lifetime.Cancel(); }
        finally
        {
            client.Dispose();
            lifetime.Dispose();
        }
    }

    private Exception Localize(Exception error, CancellationToken caller, CancellationToken deadline,
        string timeout, string fallback)
    {
        if (caller.IsCancellationRequested) return new OperationCanceledException("已取消更新操作。", caller);
        if (lifetime.IsCancellationRequested) return new OperationCanceledException("更新服务已关闭。");
        if (deadline.IsCancellationRequested || error is OperationCanceledException) return new TimeoutException(timeout);
        return error is UpdateError ? error : new UpdateError(fallback);
    }

    private static bool IsOperationFailure(Exception error) =>
        error is IOException || error is InvalidDataException || error is HttpRequestException || error is WebException ||
        error is UnauthorizedAccessException || error is SecurityException || error is CryptographicException ||
        error is InvalidOperationException || error is FormatException || error is ArgumentException ||
        error is NotSupportedException || error is OperationCanceledException;

    private static string DigestHex(byte[] digest) => BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
    private static UpdateError InvalidFeed() => new UpdateError("更新清单格式无效。");
    private static UpdateError BadInstaller() => new UpdateError("更新安装程序的大小或校验值与清单不一致。");

    private sealed class UpdateError : IOException
    {
        internal UpdateError(string message) : base(message) { }
    }

    private sealed class SignedRelease
    {
        internal readonly Version Version;
        internal readonly string Sha256;
        internal readonly long Size;
        internal readonly byte[] Payload;
        internal readonly byte[] Signature;
        internal readonly string PublicKey;

        internal SignedRelease(Version version, string sha256, long size, byte[] payload, byte[] signature, string publicKey)
        {
            Version = version;
            Sha256 = sha256;
            Size = size;
            Payload = payload;
            Signature = signature;
            PublicKey = publicKey;
        }
    }
}
