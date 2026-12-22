using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

internal static class VoiceSources
{
    private const int BufferSize = 128 * 1024;
    private const int RangeSize = 4 * 1024 * 1024;
    private const int DownloadLanes = 4;
    private const int DownloadAttempts = 6;
    private const long PayloadSize = 192390321;
    private const string RuntimeArchive = "runtime.tar.bz2";
    private const string ModelArchive = "model.tar.bz2";
    private const string ZipName = "voice.zip";
    private const string ReleaseRoot = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";
    private const string ApiRoot = "https://api.github.com/repos/k2-fsa/sherpa-onnx/releases/assets/";
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan RepairTimeout = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(45);

    // The order is the order of these members in each pinned tar archive.
    private static readonly Asset Runtime = new Asset(
        "sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts-lib", "v2.0.4", "856048017",
        8477986, "CB82AA455D4058AB68B64BA0DB79F35AABC407C93B679608116555EA1B6A18AE",
        new Member("lib/onnxruntime.dll", 17799168),
        new Member("lib/onnxruntime_providers_shared.dll", 104960),
        new Member("lib/sherpa-onnx-c-api.dll", 5258240));

    private static readonly Asset Model = new Asset(
        "sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05",
        "asr-models", "460927283",
        133898007, "8A6FCA056E1A342546EDD78BE4D50274E2C01898E7B8AE8FC336F6410319C399",
        new Member("decoder.onnx", 11309084),
        new Member("encoder.int8.onnx", 155278641),
        new Member("tokens.txt", 58806),
        new Member("joiner.int8.onnx", 2581422));

    internal static Task InstallAsync(string[] files, string destination, IProgress<int> progress, CancellationToken cancel)
        => InstallAsync(files, destination, progress, cancel, null, null);

    // Lets the checks supply a simulated transport and an isolated scratch directory.
    internal static Task InstallAsync(string[] files, string destination, IProgress<int> progress, CancellationToken cancel,
        HttpMessageHandler transport, string tempRoot)
    {
        string[] selection = files == null ? null : (string[])files.Clone();
        return RunInstallationAsync(destination, cancel, null,
            (path, token) => InstallCoreAsync(selection, path, progress, token, transport, tempRoot, null));
    }

    internal static Task<string> RepairAsync(string[] files, VoicePack.RepairPlan confirmed, IProgress<int> progress,
        CancellationToken cancel)
        => RepairWithDeadlineAsync(files, confirmed, progress, cancel, RepairTimeout);

    private static Task<string> RepairWithDeadlineAsync(string[] files, VoicePack.RepairPlan confirmed, IProgress<int> progress,
        CancellationToken cancel, TimeSpan timeout)
    {
        string[] selection = files == null ? null : (string[])files.Clone();
        return RunInstallationAsync(confirmed.Destination, cancel, timeout, (path, token) =>
        {
            VoicePack.RecheckRepair(confirmed, token);
            return InstallCoreAsync(selection, path, progress, token, null, null, confirmed);
        });
    }

    private static Task<string> RunInstallationAsync(string destination, CancellationToken cancel, TimeSpan? timeout,
        Func<string, CancellationToken, Task<string>> install)
    {
        return Task.Run(() =>
        {
            string path = VoicePack.LocalPath(destination);
            string key;
            using (SHA256 sha = SHA256.Create())
                key = Convert.ToBase64String(sha.ComputeHash(Encoding.Unicode.GetBytes(path.ToUpperInvariant())))
                    .Replace('/', '_');
            // The same thread owns the mutex across source preparation and commit. Windows
            // releases ownership if the installer exits before it can clean up.
            using var slot = new Mutex(false, @"Global\RCEasyControl.VoiceInstall." + key);
            cancel.ThrowIfCancellationRequested();
            bool entered;
            try { entered = slot.WaitOne(0); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered)
                throw new InvalidOperationException("另一个程序正在安装此语音包，请稍后再试。");
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                if (timeout.HasValue)
                    deadline.CancelAfter(timeout.Value);
                try { return install(path, deadline.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("语音包替换超时。请重新核验后重试。");
                }
            }
            finally { slot.ReleaseMutex(); }
        }, cancel);
    }

    private static async Task<string> InstallCoreAsync(string[] files, string destination, IProgress<int> progress,
        CancellationToken cancel, HttpMessageHandler transport, string tempRoot, VoicePack.RepairPlan repair)
    {
        cancel.ThrowIfCancellationRequested();
        if (files != null)
        {
            if (files.Length == 1 && string.Equals(Path.GetExtension(files[0]), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                return await VoicePack.InstallZipAsync(files[0], destination, progress, cancel, repair).ConfigureAwait(false);
            }
            if (files.Length != 2 || string.IsNullOrWhiteSpace(files[0]) || string.IsNullOrWhiteSpace(files[1]))
                throw new ArgumentException("请选择两个官方原始归档，或一个语音包 ZIP。", nameof(files));
        }

        bool online = files == null;
        int assemblyStart = online ? 52 : 30;
        int last = -1;
        Action<int> report = value =>
        {
            if (value <= last)
                return;
            last = value;
            progress?.Report(value);
        };
        report(0);

        long sourceWork = (Runtime.Length + Model.Length) * (online ? 2 : 1);
        Action<long> reportSource = bytes => report((int)(bytes * assemblyStart / sourceWork));
        var buffer = new byte[BufferSize];
        using (var temp = new StagingDirectory(tempRoot ?? Path.GetTempPath()))
        {
            using (HttpClient client = online ? CreateClient(transport) : null)
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                if (online)
                    deadline.CancelAfter(DownloadTimeout);
                try
                {
                    using (LockedArchive first = await AcquireAsync(files?[0], online ? Runtime : null, client,
                        temp, buffer, reportSource, deadline.Token).ConfigureAwait(false))
                    using (LockedArchive second = await AcquireAsync(files?[1], first.Asset == Runtime ? Model : Runtime,
                        client, temp, buffer, bytes => reportSource(bytes + first.Asset.Length * (online ? 2 : 1)),
                        deadline.Token).ConfigureAwait(false))
                    {
                        deadline.CancelAfter(Timeout.Infinite);
                        cancel.ThrowIfCancellationRequested();
                        string tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
                        if (!File.Exists(tar))
                            throw new FileNotFoundException("找不到 Windows 系统 tar.exe。");

                        long written = 0;
                        Action<int> advance = count =>
                        {
                            written += count;
                            report(assemblyStart + (int)(written * (70 - assemblyStart) / PayloadSize));
                        };
                        using (FileStream output = temp.CreateFile(ZipName, false))
                        using (var zip = new StoredZip(output))
                        {
                            Extract(first.Asset == Runtime ? first : second, tar, zip, buffer, advance, cancel);
                            Extract(first.Asset == Model ? first : second, tar, zip, buffer, advance, cancel);
                            zip.Finish();
                        }
                    }
                }
                catch (OperationCanceledException) when (online && !cancel.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    throw new IOException("下载语音归档超时。请重试或导入本地归档。");
                }
            }
            cancel.ThrowIfCancellationRequested();
            if (online)
            {
                temp.DeleteFile(RuntimeArchive);
                temp.DeleteFile(ModelArchive);
            }
            return await VoicePack.InstallZipAsync(Path.Combine(temp.Path, ZipName), destination,
                new InstallProgress(value => report(70 + value * 30 / 100)), cancel, repair).ConfigureAwait(false);
        }
    }

    private static async Task<LockedArchive> AcquireAsync(string path, Asset expected, HttpClient client,
        StagingDirectory temp, byte[] buffer, Action<long> report, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        long downloaded = 0;
        if (client != null)
        {
            string name = expected == Runtime ? RuntimeArchive : ModelArchive;
            using (FileStream target = temp.CreateFile(name, true))
                await DownloadAsync(client, expected, target, buffer, report, cancel).ConfigureAwait(false);
            path = Path.Combine(temp.Path, name);
            downloaded = expected.Length;
        }

        var source = new LockedArchive(path, expected);
        try
        {
            using (SHA256 hash = SHA256.Create())
            {
                long verified = 0;
                while (verified < source.Asset.Length)
                {
                    cancel.ThrowIfCancellationRequested();
                    int count = source.Stream.Read(buffer, 0, (int)Math.Min(buffer.Length, source.Asset.Length - verified));
                    if (count == 0)
                        throw new InvalidDataException("语音归档不完整。");
                    hash.TransformBlock(buffer, 0, count, null, 0);
                    verified += count;
                    report(downloaded + verified);
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                if (BitConverter.ToString(hash.Hash).Replace("-", "") != source.Asset.Sha256)
                    throw new InvalidDataException("语音归档 SHA-256 不符。");
            }
            cancel.ThrowIfCancellationRequested();
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private static HttpClient CreateClient(HttpMessageHandler transport)
    {
        var client = new HttpClient(transport ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = DownloadLanes,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseDefaultCredentials = false,
            UseProxy = false,
            SslProtocols = SslProtocols.Tls12
        });
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RCEasyControl/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/octet-stream");
        return client;
    }

    private static async Task DownloadAsync(HttpClient client, Asset asset, FileStream target, byte[] buffer,
        Action<long> report, CancellationToken cancel)
    {
        var ranges = new List<DownloadRange>();
        for (long start = 0; start < asset.Length; start += RangeSize)
            ranges.Add(new DownloadRange(start, Math.Min(start + RangeSize, asset.Length) - 1));

        using (var source = new DownloadSource(client, asset))
        using (var output = new DownloadOutput(target, report))
        {
            try
            {
                if (await DownloadParallelAsync(source, output, ranges, buffer, cancel).ConfigureAwait(false))
                    return;

                // A connection exhausted its retries. Keep the bytes already written and finish in order.
                foreach (DownloadRange range in ranges)
                    await TransferAsync(source, output, range, buffer, true, null, cancel).ConfigureAwait(false);
            }
            catch (RangeUnavailableException)
            {
                // This endpoint cannot serve the requested slices. Stream one complete response.
                output.Reset();
                await TransferAsync(source, output, new DownloadRange(0, asset.Length - 1), buffer,
                    false, null, cancel).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> DownloadParallelAsync(DownloadSource source, DownloadOutput output,
        List<DownloadRange> ranges, byte[] buffer, CancellationToken cancel)
    {
        using (var group = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int next = 0; // The first lane owns range zero.
            async Task RunLaneAsync(bool first, byte[] bodyBuffer)
            {
                try
                {
                    if (first)
                        await TransferAsync(source, output, ranges[0], bodyBuffer, true,
                            ranged => ready.TrySetResult(ranged), group.Token).ConfigureAwait(false);
                    if (!await ready.Task.ConfigureAwait(false))
                        return;

                    int index;
                    while ((index = Interlocked.Increment(ref next)) < ranges.Count)
                        await TransferAsync(source, output, ranges[index], bodyBuffer, true,
                            null, group.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (!(error is DownloadUnavailableException))
                {
                    group.Cancel();
                    throw;
                }
                finally
                {
                    if (first)
                        ready.TrySetResult(false);
                }
            }

            var lanes = new Task[Math.Min(DownloadLanes, ranges.Count)];
            lanes[0] = RunLaneAsync(true, buffer);
            for (int i = 1; i < lanes.Length; i++)
                lanes[i] = RunLaneAsync(false, new byte[BufferSize]);

            try
            {
                await Task.WhenAll(lanes).ConfigureAwait(false);
                return true;
            }
            catch
            {
                cancel.ThrowIfCancellationRequested();
                bool rangeUnavailable = false;
                foreach (Task lane in lanes)
                {
                    Exception failure = lane.Exception?.InnerException;
                    if (failure is RangeUnavailableException)
                        rangeUnavailable = true;
                    else if (failure != null && !(failure is DownloadUnavailableException))
                        await lane.ConfigureAwait(false);
                }
                if (rangeUnavailable)
                    throw new RangeUnavailableException();
                if (ready.Task.Result)
                    return false;
                throw;
            }
        }
    }

    private static async Task TransferAsync(DownloadSource source, DownloadOutput output, DownloadRange range,
        byte[] buffer, bool ranged, Action<bool> announce, CancellationToken cancel)
    {
        int failures = 0;
        bool triedAlternateRange = false;
        long end = range.End;
        while (range.Next <= end)
        {
            cancel.ThrowIfCancellationRequested();
            long start = range.Next;
            DownloadEndpoint endpoint = null;
            TimeSpan delay = TimeSpan.Zero;
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                try
                {
                    var result = await source.OpenAsync(ranged ? new RangeHeaderValue(start, end) : null,
                        attempt, cancel).ConfigureAwait(false);
                    endpoint = result.Endpoint;
                    using (HttpResponseMessage response = result.Response)
                    {
                        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        {
                            if (ranged)
                                throw new RangeUnavailableException();
                            throw new HttpRequestException("GitHub 未返回请求的语音归档数据。");
                        }

                        bool partial = response.StatusCode == HttpStatusCode.PartialContent;
                        long remaining = partial ? end - range.Next + 1 : source.Length;
                        ContentRangeHeaderValue actual = response.Content?.Headers.ContentRange;
                        if (partial
                            ? !ranged || actual == null || actual.Unit != "bytes" || actual.From != range.Next ||
                                actual.To != end || actual.Length != source.Length
                            : actual != null)
                            throw new InvalidDataException("GitHub 返回的语音归档分段范围不符。");

                        if (response.Content == null || response.Content.Headers.ContentEncoding.Count != 0 ||
                            (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength != remaining))
                            throw new InvalidDataException("GitHub 返回的语音归档大小或编码不符。");

                        if (!partial && ranged)
                        {
                            if (announce == null || range.Next != 0)
                                throw new RangeUnavailableException();
                            ranged = false;
                            end = source.Length - 1;
                        }
                        announce?.Invoke(ranged);
                        announce = null;

                        attempt.CancelAfter(ReadTimeout);
                        using (attempt.Token.Register(() => response.Dispose()))
                        using (Stream input = await OpenResponseStreamAsync(response).ConfigureAwait(false))
                        {
                            while (remaining > 0)
                            {
                                int count = await ReadResponseAsync(input, buffer, (int)Math.Min(buffer.Length, remaining),
                                    attempt).ConfigureAwait(false);
                                if (count == 0)
                                    throw new HttpRequestException("GitHub 下载连接提前关闭。");
                                remaining -= count;
                                if (remaining == 0 &&
                                    await ReadResponseAsync(input, new byte[1], 1, attempt).ConfigureAwait(false) != 0)
                                    throw new InvalidDataException("GitHub 返回的数据超过规定大小。");
                                await output.WriteAsync(range.Next, buffer, count, cancel).ConfigureAwait(false);
                                range.Next += count;
                            }
                        }
                    }
                }
                catch (RangeUnavailableException) when (endpoint != null && !endpoint.Api && !triedAlternateRange)
                {
                    triedAlternateRange = true;
                    // Give the pinned API a chance to serve the missing bytes before restarting the file.
                    source.Refresh(endpoint, true);
                }
                catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (ranged && range.Next - start >= BufferSize)
                        failures = 0;
                    if (++failures >= DownloadAttempts)
                        throw new DownloadUnavailableException();

                    if (endpoint != null && failures >= 2)
                        source.Refresh(endpoint, failures >= 3);
                    if (!ranged)
                    {
                        output.Reset();
                        range.Next = 0;
                    }
                    delay = TimeSpan.FromMilliseconds(500 << (failures - 1));
                    if (error is AssetResponseException rejected && rejected.RetryAfter > delay)
                        delay = rejected.RetryAfter;
                }
            }
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancel).ConfigureAwait(false);
        }
    }

    private sealed class DownloadRange
    {
        internal long Next;
        internal readonly long End;

        internal DownloadRange(long start, long end)
        {
            Next = start;
            End = end;
        }
    }

    private sealed class RangeUnavailableException : Exception
    {
    }

    private sealed class DownloadUnavailableException : IOException
    {
        internal DownloadUnavailableException() : base("无法从 GitHub 完整下载语音归档。") { }
    }

    private sealed class DownloadOutput : IDisposable
    {
        private readonly SemaphoreSlim writer = new SemaphoreSlim(1);
        private readonly FileStream file;
        private readonly Action<long> report;
        private long written;

        internal DownloadOutput(FileStream file, Action<long> report)
        {
            this.file = file;
            this.report = report;
        }

        internal async Task WriteAsync(long offset, byte[] buffer, int count, CancellationToken cancel)
        {
            await writer.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                file.Position = offset;
                await file.WriteAsync(buffer, 0, count, cancel).ConfigureAwait(false);
                written += count;
                report(written);
            }
            finally { writer.Release(); }
        }

        // Called only after all ranged writers have stopped, or during a single-stream retry.
        internal void Reset()
        {
            file.SetLength(0);
            written = 0;
        }

        public void Dispose() => writer.Dispose();
    }

    private sealed class AssetResponseException : HttpRequestException
    {
        internal readonly TimeSpan RetryAfter;

        internal AssetResponseException(TimeSpan retryAfter) : base("GitHub 未返回请求的语音归档数据。")
        {
            RetryAfter = retryAfter;
        }
    }

    private sealed class DownloadEndpoint
    {
        internal readonly Uri Uri;
        internal readonly bool Api;

        internal DownloadEndpoint(Uri uri, bool api)
        {
            Uri = uri;
            Api = api;
        }
    }

    private sealed class DownloadSource : IDisposable
    {
        private readonly HttpClient client;
        private readonly Asset asset;
        private readonly SemaphoreSlim resolving = new SemaphoreSlim(1);
        private DownloadEndpoint current = new DownloadEndpoint(null, false);

        internal DownloadSource(HttpClient client, Asset asset)
        {
            this.client = client;
            this.asset = asset;
        }
        internal long Length => asset.Length;

        internal void Refresh(DownloadEndpoint endpoint, bool alternate)
        {
            // A failure of an old request must never clear a newer redirect or change its origin.
            Interlocked.CompareExchange(ref current, new DownloadEndpoint(null, alternate ? !endpoint.Api : endpoint.Api),
                endpoint);
        }

        internal async Task<(HttpResponseMessage Response, DownloadEndpoint Endpoint)> OpenAsync(RangeHeaderValue range,
            CancellationTokenSource attempt, CancellationToken cancel)
        {
            DownloadEndpoint endpoint = Volatile.Read(ref current);
            if (endpoint.Uri == null)
            {
                await resolving.WaitAsync(cancel).ConfigureAwait(false);
                try
                {
                    endpoint = Volatile.Read(ref current);
                    if (endpoint.Uri == null)
                    {
                        try
                        {
                            var result = await SendAsync(endpoint.Api ? asset.ApiUri : asset.ReleaseUri, range, attempt)
                                .ConfigureAwait(false);
                            var discovered = new DownloadEndpoint(result.Uri, endpoint.Api);
                            Volatile.Write(ref current, discovered);
                            return (result.Response, discovered);
                        }
                        catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException)
                        {
                            cancel.ThrowIfCancellationRequested();
                            Refresh(endpoint, true);
                            throw;
                        }
                    }
                }
                finally { resolving.Release(); }
            }

            try
            {
                var result = await SendAsync(endpoint.Uri, range, attempt).ConfigureAwait(false);
                if (result.Uri != endpoint.Uri)
                {
                    var redirected = new DownloadEndpoint(result.Uri, endpoint.Api);
                    if (Interlocked.CompareExchange(ref current, redirected, endpoint) == endpoint)
                        endpoint = redirected;
                }
                return (result.Response, endpoint);
            }
            catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                Refresh(endpoint, false);
                throw;
            }
        }

        private async Task<(HttpResponseMessage Response, Uri Uri)> SendAsync(Uri uri, RangeHeaderValue range,
            CancellationTokenSource attempt)
        {
            for (int redirects = 0; redirects <= 4; redirects++)
            {
                attempt.CancelAfter(HeadersTimeout);
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    request.Headers.Range = range;
                    request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                    HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        attempt.Token).ConfigureAwait(false);
                    switch ((int)response.StatusCode)
                    {
                        case 200:
                        case 206:
                        case 416:
                            return (response, uri);
                        case 301:
                        case 302:
                        case 303:
                        case 307:
                        case 308:
                            using (response)
                            {
                                Uri location = response.Headers.Location;
                                if (location == null || !Uri.TryCreate(uri, location, out uri) || !AllowedRedirect(uri))
                                    throw new InvalidDataException("GitHub 下载重定向到未允许的地址。");
                            }
                            break;
                        default:
                            using (response)
                            {
                                RetryConditionHeaderValue retry = response.Headers.RetryAfter;
                                TimeSpan wait = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
                                throw new AssetResponseException(wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait);
                            }
                    }
                }
            }
            throw new InvalidDataException("GitHub 下载重定向次数过多。");
        }

        public void Dispose() => resolving.Dispose();
    }

    private static bool AllowedRedirect(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0 && uri.IdnHost == "release-assets.githubusercontent.com";

    private static async Task<Stream> OpenResponseStreamAsync(HttpResponseMessage response)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException || error is ObjectDisposedException)
        {
            throw new HttpRequestException("无法读取 GitHub 下载响应。");
        }
    }

    private static async Task<int> ReadResponseAsync(Stream input, byte[] buffer, int length, CancellationTokenSource attempt)
    {
        attempt.CancelAfter(ReadTimeout);
        try
        {
            return await input.ReadAsync(buffer, 0, length, attempt.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException || error is ObjectDisposedException)
        {
            throw new HttpRequestException("GitHub 下载连接中断。");
        }
    }

    private static void Extract(LockedArchive source, string tar, StoredZip zip, byte[] buffer,
        Action<int> advance, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        string arguments = "-xOf \"" + source.Path + "\" --";
        foreach (Member member in source.Asset.Members)
            arguments += " \"" + source.Asset.Prefix + "/" + member.Path + "\"";

        var start = new ProcessStartInfo(tar, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.SystemDirectory
        };
        start.EnvironmentVariables.Clear();
        start.EnvironmentVariables["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory);

        using (Process process = Process.Start(start))
        using (cancel.Register(() => StopTar(process)))
        {
            Task drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                Stream input = process.StandardOutput.BaseStream;
                foreach (Member member in source.Asset.Members)
                    zip.Append(member, input, buffer, advance, cancel);
                cancel.ThrowIfCancellationRequested();
                int extra = input.ReadByte();
                if (extra != -1)
                    throw new InvalidDataException("系统 tar 输出超过规定大小。");
                process.WaitForExit();
                cancel.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                    throw new InvalidDataException("系统 tar 无法读取语音归档。");
            }
            finally
            {
                StopTar(process);
                process.WaitForExit();
                drain.GetAwaiter().GetResult();
            }
        }
    }

    private static void StopTar(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    // ZIP32 with Stored entries. Framework 4.8's ZipArchive uses Deflate even with NoCompression.
    private sealed class StoredZip : IDisposable
    {
        private static readonly uint[] CrcTable = CreateCrcTable();
        private readonly BinaryWriter writer;
        private readonly List<Entry> entries = new List<Entry>();

        internal StoredZip(Stream output)
        {
            writer = new BinaryWriter(output, Encoding.ASCII, true);
        }

        internal void Append(Member member, Stream input, byte[] buffer, Action<int> advance, CancellationToken cancel)
        {
            byte[] name = Encoding.ASCII.GetBytes(Path.GetFileName(member.Path));
            uint offset = checked((uint)writer.BaseStream.Position);
            uint size = (uint)member.Length;
            writer.Write(0x04034b50u);
            WriteEntryFields(0, size, name.Length);
            writer.Write(name);

            int remaining = member.Length;
            uint crc = uint.MaxValue;
            while (remaining > 0)
            {
                cancel.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, Math.Min(remaining, buffer.Length));
                cancel.ThrowIfCancellationRequested();
                if (count == 0)
                    throw new InvalidDataException("系统 tar 未输出完整的语音文件。");
                for (int i = 0; i < count; i++)
                    crc = (crc >> 8) ^ CrcTable[(crc ^ buffer[i]) & 0xff];
                writer.Write(buffer, 0, count);
                remaining -= count;
                advance(count);
            }

            crc = ~crc;
            long end = writer.BaseStream.Position;
            writer.BaseStream.Position = offset + 14L; // CRC-32 field in the local file header.
            writer.Write(crc);
            writer.BaseStream.Position = end;
            entries.Add(new Entry(name, offset, size, crc));
        }

        internal void Finish()
        {
            uint start = checked((uint)writer.BaseStream.Position);
            foreach (Entry entry in entries)
            {
                writer.Write(0x02014b50u);
                writer.Write((ushort)20); // Made by ZIP 2.0 on DOS.
                WriteEntryFields(entry.Crc, entry.Size, entry.Name.Length);
                writer.Write((ushort)0); // Comment length.
                writer.Write((ushort)0); // Start disk.
                writer.Write((ushort)0); // Internal attributes.
                writer.Write(0u);         // External attributes.
                writer.Write(entry.Offset);
                writer.Write(entry.Name);
            }
            uint length = checked((uint)(writer.BaseStream.Position - start));
            writer.Write(0x06054b50u);
            writer.Write((ushort)0); // Disk number.
            writer.Write((ushort)0); // Central directory disk.
            writer.Write((ushort)entries.Count);
            writer.Write((ushort)entries.Count);
            writer.Write(length);
            writer.Write(start);
            writer.Write((ushort)0); // Archive comment length.
        }

        private void WriteEntryFields(uint crc, uint size, int nameLength)
        {
            writer.Write((ushort)20); // Version needed.
            writer.Write((ushort)0);  // Flags.
            writer.Write((ushort)0);  // Stored compression method.
            writer.Write((ushort)0);  // DOS time.
            writer.Write((ushort)33); // DOS date, 1980-01-01.
            writer.Write(crc);
            writer.Write(size);
            writer.Write(size);
            writer.Write((ushort)nameLength);
            writer.Write((ushort)0);  // Extra field length.
        }

        private static uint[] CreateCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint crc = i;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
                table[i] = crc;
            }
            return table;
        }

        public void Dispose() => writer.Dispose();

        private sealed class Entry
        {
            internal readonly byte[] Name;
            internal readonly uint Offset, Size, Crc;

            internal Entry(byte[] name, uint offset, uint size, uint crc)
            {
                Name = name;
                Offset = offset;
                Size = size;
                Crc = crc;
            }
        }
    }

    private sealed class Asset
    {
        internal readonly string Prefix, Sha256;
        internal readonly Uri ReleaseUri, ApiUri;
        internal readonly long Length;
        internal readonly Member[] Members;

        internal Asset(string prefix, string tag, string id, long length, string sha256, params Member[] members)
        {
            Prefix = prefix;
            ReleaseUri = new Uri(ReleaseRoot + tag + "/" + prefix + ".tar.bz2");
            ApiUri = new Uri(ApiRoot + id);
            Length = length;
            Sha256 = sha256;
            Members = members;
        }
    }

    private sealed class Member
    {
        internal readonly string Path;
        internal readonly int Length;

        internal Member(string path, int length)
        {
            Path = path;
            Length = length;
        }
    }

    private sealed class InstallProgress : IProgress<int>
    {
        private readonly Action<int> report;
        internal InstallProgress(Action<int> report)
        {
            this.report = report;
        }
        public void Report(int value) => report(value);
    }

    private sealed class LockedArchive : IDisposable
    {
        internal readonly string Path;
        internal readonly Asset Asset;
        internal readonly FileStream Stream;
        private readonly DirectoryPins directories;

        internal LockedArchive(string path, Asset expected)
        {
            Path = LocalPath(path);
            directories = new DirectoryPins(System.IO.Path.GetDirectoryName(Path));
            try
            {
                SafeFileHandle handle = OpenPinned(Path, false);
                try
                {
                    Stream = new FileStream(handle, FileAccess.Read, BufferSize);
                }
                catch { handle.Dispose(); throw; }
                Asset = Stream.Length == Runtime.Length ? Runtime : Stream.Length == Model.Length ? Model : null;
                if (Asset == null || (expected != null && Asset != expected))
                    throw new InvalidDataException("请选择各一个完整的官方运行库归档和模型归档。");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Stream?.Dispose();
            directories.Dispose();
        }
    }

    private sealed class StagingDirectory : IDisposable
    {
        private readonly DirectoryPins parent;
        private readonly DirectoryPins directory;
        private readonly List<string> files = new List<string>();
        internal readonly string Path;

        internal StagingDirectory(string root)
        {
            root = LocalPath(root);
            // VoicePack needs write sharing if the destination shares a staging ancestor.
            parent = new DirectoryPins(root, shareWrites: true);
            Path = System.IO.Path.Combine(root, "rcv-" + Guid.NewGuid().ToString("N"));
            bool created = false;
            try
            {
                if (!CreateDirectory(@"\\?\" + Path, IntPtr.Zero))
                    throw NativeError("无法创建语音包临时目录。");
                created = true;
                directory = new DirectoryPins(Path, false);
            }
            catch
            {
                if (created)
                    TryRemove(() => Directory.Delete(Path));
                parent.Dispose();
                throw;
            }
        }

        internal FileStream CreateFile(string name, bool asynchronous)
        {
            string path = System.IO.Path.Combine(Path, name);
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, asynchronous);
            files.Add(path);
            return stream;
        }

        internal void DeleteFile(string name)
        {
            string path = System.IO.Path.Combine(Path, name);
            if (files.Contains(path) && TryRemove(() => File.Delete(path)))
                files.Remove(path);
        }

        public void Dispose()
        {
            foreach (string file in files)
                TryRemove(() => File.Delete(file));
            directory.Dispose();
            TryRemove(() => Directory.Delete(Path));
            parent.Dispose();
        }

        private static bool TryRemove(Action action)
        {
            try
            {
                action();
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }
    }

    private static string LocalPath(string path)
    {
        if (path == null || path.Length < 3 || !((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) ||
            path[1] != ':' || (path[2] != '\\' && path[2] != '/') || path.IndexOf(':', 2) >= 0 ||
            path.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException("请选择本机磁盘上的绝对路径。", nameof(path));

        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full);
        foreach (string component in full.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string stem = component.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            bool device = stem == "CON" || stem == "NUL" || stem == "PRN" || stem == "AUX" ||
                stem == "CONIN$" || stem == "CONOUT$" || (stem.Length == 4 && "0123456789¹²³".IndexOf(stem[3]) >= 0 &&
                (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)));
            if (device || component.EndsWith(".", StringComparison.Ordinal) ||
                component.EndsWith(" ", StringComparison.Ordinal) || component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("语音归档路径包含不受支持的名称。", nameof(path));
        }
        DriveType type = new DriveInfo(root).DriveType;
        if (type != DriveType.Fixed && type != DriveType.Removable && type != DriveType.CDRom && type != DriveType.Ram)
            throw new ArgumentException("请选择本机磁盘上的路径。", nameof(path));
        return full.Length == root.Length ? root : full.TrimEnd('\\');
    }

    private sealed class DirectoryPins : IDisposable
    {
        private readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();

        internal DirectoryPins(string path, bool ancestors = true, bool shareWrites = false)
        {
            try
            {
                if (ancestors)
                {
                    string current = Path.GetPathRoot(path);
                    handles.Add(OpenPinned(current, true, shareWrites));
                    foreach (string component in path.Substring(current.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        current = Path.Combine(current, component);
                        handles.Add(OpenPinned(current, true, shareWrites));
                    }
                }
                else
                    handles.Add(OpenPinned(path, true, shareWrites));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (int i = handles.Count - 1; i >= 0; i--)
                handles[i].Dispose();
        }
    }

    // Keep the path from being renamed or deleted, and keep the archive bytes read-only.
    private static SafeFileHandle OpenPinned(string path, bool directory, bool shareWrites = false)
    {
        const uint ReadAttributes = 0x80, Traverse = 0x20, GenericRead = 0x80000000, ShareRead = 1, ShareWrite = 2;
        const uint OpenExisting = 3;
        const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000, SequentialScan = 0x08000000;
        SafeFileHandle handle = CreateFile(@"\\?\" + path, directory ? ReadAttributes | Traverse : GenericRead,
            shareWrites ? ShareRead | ShareWrite : ShareRead, IntPtr.Zero, OpenExisting,
            OpenReparsePoint | (directory ? BackupSemantics : SequentialScan), IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
                throw NativeError("无法锁定语音归档路径。");
            if (!GetFileInformationByHandleEx(handle, 9, out AttributeTag info, 8))
                throw NativeError("无法检查语音归档路径。");
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                ((info.Attributes & FileAttributes.Directory) != 0) != directory)
                throw new IOException("语音归档路径含有链接或特殊文件。");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static IOException NativeError(string message) =>
        new IOException(message, new Win32Exception(Marshal.GetLastWin32Error()));

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        internal FileAttributes Attributes;
        internal uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, IntPtr security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTag info, uint length);
}
