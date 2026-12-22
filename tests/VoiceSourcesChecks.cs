using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

internal static class VoiceSourcesChecks
{
    private const int RuntimeLength = 8477986;
    private const int ModelLength = 133898007;
    private const int ChunkSize = 4 * 1024 * 1024;
    private static readonly Uri Blob = new Uri("https://release-assets.githubusercontent.com/test-object");
    private static readonly string[] PackEntries =
    {
        "onnxruntime.dll", "onnxruntime_providers_shared.dll", "sherpa-onnx-c-api.dll",
        "decoder.onnx", "encoder.int8.onnx", "tokens.txt", "joiner.int8.onnx"
    };

    private static string root, temp, sentinel;

    private static int Main(string[] args)
    {
        if (args.Length != 0 && args.Length != 2)
        {
            Console.Error.WriteLine("Usage: VoiceSourcesChecks.exe [archive1.tar.bz2 archive2.tar.bz2]");
            return 2;
        }

        root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vs" + Guid.NewGuid().ToString("N").Substring(0, 10));
        temp = Path.Combine(root, "scratch");
        Directory.CreateDirectory(temp);
        sentinel = Path.Combine(temp, "unrelated.txt");
        File.WriteAllText(sentinel, "keep");
        var timer = Stopwatch.StartNew();
        try
        {
            CheckDownloadSettings();
            CheckLocalRejections();
            CheckRetryAndResume();
            CheckSignedUrlRefresh();
            CheckCdnBodyFailover();
            CheckProgressRestoresRetries();
            CheckApiRetainsRanges();
            CheckBackoffCancellation();
            CheckParallelRetry(true);
            CheckParallelRetry(false);
            CheckRangeFallback(HttpStatusCode.OK);
            CheckRangeFallback(HttpStatusCode.RequestedRangeNotSatisfiable);
            CheckSingleStreamRetry();
            CheckParallelCancellation();
            CheckResponses();
            CheckRedirects();
            CheckOnlineCancellation();
            CheckBodyCancellation();
            Console.WriteLine("PASS simulated parallel downloads, fallback, response validation, cancellation and scratch cleanup ({0:F2} s).",
                timer.Elapsed.TotalSeconds);
            if (args.Length == 2)
                CheckRealArchives(args.Select(Path.GetFullPath).ToArray());
            else
                CheckDefaultZipEntryPoint();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void CheckDownloadSettings()
    {
        using (var first = VoiceSources.CreateDownloadHandler())
        using (var next = VoiceSources.CreateDownloadHandler())
        {
            Require(first.UseProxy && first.Proxy != null && !ReferenceEquals(first.Proxy, next.Proxy),
                "Each public download should resolve the Windows network settings independently.");
            Require(!first.AllowAutoRedirect && !first.UseCookies && !first.UseDefaultCredentials &&
                first.Credentials == null && !first.PreAuthenticate && first.DefaultProxyCredentials == null &&
                first.Proxy.Credentials == null, "Unexpected automatic redirect, cookies or credentials.");
            first.Proxy.Credentials = new NetworkCredential("test", "synthetic");
            Require(first.Proxy.Credentials == null && next.Proxy.Credentials == null,
                "Public requests must not retain proxy credentials.");
            Require(first.AutomaticDecompression == DecompressionMethods.None &&
                first.SslProtocols == System.Security.Authentication.SslProtocols.Tls12 &&
                first.MaxConnectionsPerServer == 4, "Download range or transport limits changed.");
        }
        Console.WriteLine("PASS public download uses Windows network settings without cookies or credentials");
    }

    private static void CheckLocalRejections()
    {
        string small = Path.Combine(root, "too-short.tar.bz2");
        string wrongHash = Path.Combine(root, "plausible-length.tar.bz2");
        File.WriteAllBytes(small, new byte[1]);
        using (FileStream output = File.Create(wrongHash))
            output.SetLength(RuntimeLength);
        using (var noNetwork = Script((_, __) => throw new InvalidOperationException("Local import used HTTP.")))
        {
            Expect<ArgumentException>(() => Run(Array.Empty<string>(), "empty", null, noNetwork));
            Expect<ArgumentException>(() => Run(new[] { small }, "wrong-count", null, noNetwork));
            Expect<ArgumentException>(() => Run(new[] { @"\\server\share\asset", small }, "unc", null, noNetwork));
            Expect<ArgumentException>(() => Run(new[] { small + ":stream", small }, "ads", null, noNetwork));
            Expect<InvalidDataException>(() => Run(new[] { small, wrongHash }, "short", null, noNetwork), "完整");
            Expect<InvalidDataException>(() => Run(new[] { wrongHash, small }, "wrong-hash", null, noNetwork), "SHA-256");
            using (var stop = new CancellationTokenSource())
            {
                Expect<OperationCanceledException>(() => Run(new[] { wrongHash, small }, "hash-cancel",
                    value => { if (value == 1) stop.Cancel(); }, noNetwork, stop.Token));
            }
        }
        Require(File.Exists(small) && File.Exists(wrongHash), "Import touched either input.");
    }

    private static void CheckRetryAndResume()
    {
        const int cut = 131072;
        var resumed = new List<long>();
        using (var transport = Script((_, request) =>
        {
            long start = request.Headers.Range.Ranges.Single().From.Value;
            long end = request.Headers.Range.Ranges.Single().To.Value;
            if (request.RequestUri.Host == "github.com")
            {
                Require(start == 0 && end == ChunkSize - 1, "Expected the official release URL and its first range.");
                Require(request.RequestUri.AbsolutePath ==
                    "/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts-lib.tar.bz2",
                    "Unexpected release URL.");
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (request.RequestUri.Host == "api.github.com")
            {
                Require(request.RequestUri.AbsoluteUri == "https://api.github.com/repos/k2-fsa/sherpa-onnx/releases/assets/856048017" &&
                    start == 0, "Expected the fixed API asset fallback.");
                return Redirect(Blob);
            }
            Require(request.RequestUri == Blob, "Expected the signed CDN URL to be reused.");
            lock (resumed)
                resumed.Add(start);
            return Partial(start, end, RuntimeLength, start == 0 ? cut : checked((int)(end - start + 1)));
        }))
        {
            var progress = new List<int>();
            Expect<InvalidDataException>(() => Run(null, "fake-online", progress.Add, transport), "SHA-256");
            Require(transport.Calls == 6 && resumed.OrderBy(start => start).SequenceEqual(
                new long[] { 0, cut, ChunkSize, 2 * ChunkSize }), "Did not resume only the interrupted range.");
            CheckProgress(progress, false);
        }
    }

    private static void CheckSignedUrlRefresh()
    {
        Uri renewed = new Uri(Blob, "/renewed-object");
        int redirects = 0;
        using (var transport = Script((_, request) =>
        {
            var range = request.Headers.Range.Ranges.Single();
            if (request.RequestUri.Host == "github.com")
                return Redirect(Interlocked.Increment(ref redirects) == 1 ? Blob : renewed);
            if (request.RequestUri == Blob && range.From != 0)
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            Require(request.RequestUri == Blob || request.RequestUri == renewed, "Download escaped the asset endpoints.");
            return Partial(range.From.Value, range.To.Value, RuntimeLength,
                checked((int)(range.To.Value - range.From.Value + 1)));
        }))
        {
            Expect<InvalidDataException>(() => Run(null, "renew-signed-url", null, transport), "SHA-256");
            Require(redirects == 2, "Concurrent retries did not share one refreshed redirect.");
        }
    }

    private static void CheckCdnBodyFailover()
    {
        Uri renewed = new Uri(Blob, "/renewed");
        Uri apiBlob = new Uri(Blob, "/api-asset");
        int releaseCalls = 0, apiCalls = 0;
        const int prefix = 131072;
        using (var transport = Script((_, request) =>
        {
            var range = request.Headers.Range.Ranges.Single();
            long start = range.From.Value, end = range.To.Value;
            if (request.RequestUri.Host == "github.com")
                return Redirect(Interlocked.Increment(ref releaseCalls) == 1 ? Blob : renewed);
            if (request.RequestUri.Host == "api.github.com")
            {
                Require(start == prefix && request.RequestUri.AbsolutePath ==
                    "/repos/k2-fsa/sherpa-onnx/releases/assets/856048017", "API failover lost the segment offset or asset pin.");
                Interlocked.Increment(ref apiCalls);
                return Redirect(apiBlob);
            }
            int count = (int)(end - start + 1);
            if (start == 0)
                count = prefix;
            if (start == prefix && request.RequestUri != apiBlob)
                count = 0;
            return Partial(start, end, RuntimeLength, count);
        }))
        {
            Expect<InvalidDataException>(() => Run(null, "stale-response-body", null, transport), "SHA-256");
            Require(releaseCalls == 2 && apiCalls == 1, "A stalled response did not refresh and then fail over.");
        }
    }

    private static void CheckProgressRestoresRetries()
    {
        const int step = ChunkSize / 8;
        var starts = new List<long>();
        using (var transport = Script((_, request) =>
        {
            var range = request.Headers.Range.Ranges.Single();
            long start = range.From.Value, end = range.To.Value;
            int length = (int)(end - start + 1);
            if (start < ChunkSize)
            {
                lock (starts)
                    starts.Add(start);
                length = Math.Min(step, length);
            }
            return Partial(start, end, RuntimeLength, length);
        }))
        {
            var progress = new List<int>();
            Expect<InvalidDataException>(() => Run(null, "slow-progress", progress.Add, transport), "SHA-256");
            Require(starts.SequenceEqual(Enumerable.Range(0, 8).Select(index => (long)index * step)) &&
                transport.Calls == 10, "A progressing segment exhausted retries or started over.");
            CheckProgress(progress, false);
        }
    }

    private static void CheckApiRetainsRanges()
    {
        int discovery = 0;
        var accepted = new List<long>();
        using (var transport = Script((_, request) =>
        {
            Require(request.Headers.Range != null, "Restarted the whole file before trying the pinned API.");
            var range = request.Headers.Range.Ranges.Single();
            long start = range.From.Value, end = range.To.Value;
            if (request.RequestUri.Host == "github.com" && start != 0)
                return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            if (request.RequestUri.Host == "api.github.com")
            {
                Interlocked.Increment(ref discovery);
                return Redirect(Blob);
            }
            lock (accepted)
                accepted.Add(start);
            return Partial(start, end, RuntimeLength, (int)(end - start + 1));
        }))
        {
            Expect<InvalidDataException>(() => Run(null, "api-preserves-ranges", null, transport), "SHA-256");
            Require(discovery == 1 && accepted.OrderBy(start => start).SequenceEqual(new long[] { 0, ChunkSize, 2 * ChunkSize }),
                "Switching to the pinned API repeated or skipped a range.");
        }
    }

    private static void CheckBackoffCancellation()
    {
        using (var stop = new CancellationTokenSource())
        using (var waiting = new ManualResetEventSlim())
        using (var transport = Script((_, __) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)429);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
            waiting.Set();
            return response;
        }))
        {
            string destination = Path.Combine(root, "backoff-cancel");
            Task install = VoiceSources.InstallAsync(null, destination, null, stop.Token, transport, temp);
            bool started = waiting.Wait(TimeSpan.FromSeconds(5));
            stop.Cancel();
            bool done = ((IAsyncResult)install).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            Require(started && done && transport.Calls == 1 && !Directory.Exists(destination),
                "Cancellation did not interrupt the rate limit wait.");
            Expect<OperationCanceledException>(() => install.GetAwaiter().GetResult());
            CheckScratch();
        }
    }

    private static void CheckParallelRetry(bool recover)
    {
        const int cut = 131072;
        const int lastRange = ChunkSize;
        var firstReads = new AsyncBarrier(3);
        int tailAttempts = 0;
        var progress = new List<int>();
        using (var transport = Script((_, request) =>
        {
            var range = request.Headers.Range.Ranges.Single();
            long start = range.From.Value, end = range.To.Value;
            long expectedSize = end - start + 1;
            if (start == lastRange + cut)
            {
                int attempt = Interlocked.Increment(ref tailAttempts);
                return Partial(start, end, RuntimeLength, recover && attempt == 6 ? (int)expectedSize : 0);
            }

            Require(start == 0 || start == ChunkSize || start == 2 * ChunkSize,
                "Changed an unrelated range boundary during sequential recovery.");
            var body = new SimulatedBody(start == lastRange ? cut : expectedSize, firstReads);
            return Partial(start, end, RuntimeLength, body);
        }))
        {
            string job = "sequential-recovery-" + recover;
            if (recover)
                Expect<InvalidDataException>(() => Run(null, job, progress.Add, transport), "SHA-256");
            else
                Expect<IOException>(() => Run(null, job, progress.Add, transport), "完整下载");
            if (recover)
                CheckProgress(progress, false);
            else
                Require(progress.SequenceEqual(new[] { 0 }), "A prefix smaller than 1% reported progress.");
            Require(firstReads.Arrivals == 3, "Three runtime bodies were not read simultaneously.");
            Require(tailAttempts == (recover ? 6 : 11) && transport.Calls == 3 + tailAttempts,
                "Sequential fallback did not preserve the other ranges.");
        }
    }

    private static void CheckRangeFallback(HttpStatusCode status)
    {
        using (var waiting = new ManualResetEventSlim())
        using (var blocking = new BlockingBody(waiting))
        {
            int fullCalls = 0;
            using (var transport = Script((_, request) =>
            {
                if (request.Headers.Range == null)
                {
                    Require(blocking.Closed, "The single stream started while a ranged body was active.");
                    Interlocked.Increment(ref fullCalls);
                    return Full(new SimulatedBody(RuntimeLength, null));
                }
                var range = request.Headers.Range.Ranges.Single();
                if (range.From == 0)
                    return Partial(0, ChunkSize - 1, RuntimeLength, blocking);
                Require(waiting.Wait(TimeSpan.FromSeconds(5)), "The first response body did not start.");
                return status == HttpStatusCode.OK
                    ? Full(new SimulatedBody(RuntimeLength, null))
                    : new HttpResponseMessage(status);
            }))
            {
                var progress = new List<int>();
                Expect<InvalidDataException>(() => Run(null, "unsupported-" + status, progress.Add, transport), "SHA-256");
                Require(fullCalls == 1, "An unsupported range did not fall back to exactly one full request.");
                CheckProgress(progress, false);
            }
        }
    }

    private static void CheckSingleStreamRetry()
    {
        using (var transport = Script((call, request) =>
        {
            Require((request.Headers.Range != null) == (call == 1), "The full-body retry used a range.");
            return Full(new SimulatedBody(call == 1 ? 7 * 1024 * 1024 : RuntimeLength, null));
        }))
        {
            var progress = new List<int>();
            Expect<InvalidDataException>(() => Run(null, "full-retry", progress.Add, transport), "SHA-256");
            Require(transport.Calls == 2, "Unexpected full-stream retry count.");
            CheckProgress(progress, false);
        }
    }

    private static void CheckParallelCancellation()
    {
        using (var stop = new CancellationTokenSource())
        using (var waiting = new CountdownEvent(3))
        {
            var bodies = new List<BlockingBody>();
            using (var transport = Script((_, request) =>
            {
                var range = request.Headers.Range.Ranges.Single();
                var body = new BlockingBody(() => waiting.Signal());
                lock (bodies)
                    bodies.Add(body);
                return Partial(range.From.Value, range.To.Value, RuntimeLength, body);
            }))
            {
                string destination = Path.Combine(root, "parallel-cancel");
                Task install = VoiceSources.InstallAsync(null, destination, null, stop.Token, transport, temp);
                bool started = waiting.Wait(TimeSpan.FromSeconds(5));
                stop.Cancel();
                bool stopped = ((IAsyncResult)install).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                Require(started && stopped, "Cancellation did not drain all active range bodies.");
                Expect<OperationCanceledException>(() => install.GetAwaiter().GetResult());
                Require(bodies.Count == 3 && bodies.All(body => body.Closed) && !Directory.Exists(destination),
                    "A canceled lane was left open or published its destination.");
                CheckScratch();
            }
        }
    }

    private static void CheckResponses()
    {
        using (var full = Script((_, __) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[RuntimeLength])
        }))
        {
            Expect<InvalidDataException>(() => Run(null, "full-body", null, full), "SHA-256");
            Require(full.Calls == 1, "Full-response fallback performed extra requests.");
        }

        foreach (var test in new Func<HttpResponseMessage>[]
        {
            () => Partial(1, ChunkSize, RuntimeLength, 0),
            () => Partial(0, ChunkSize - 1, RuntimeLength + 1, 0),
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[RuntimeLength + 1]) },
            () => Partial(0, ChunkSize - 1, RuntimeLength, 0, ChunkSize + 1)
        })
        {
            using (var transport = Script((_, __) => test()))
            {
                Expect<InvalidDataException>(() => Run(null, "bad-response", null, transport));
                Require(transport.Calls == 1, "Retried an invalid response.");
            }
        }

        // Check actual EOF independently of Content-Length. The other ranges return valid, bounded bodies.
        using (var oversized = Script((_, request) =>
        {
            var range = request.Headers.Range.Ranges.Single();
            int length = checked((int)(range.To.Value - range.From.Value + 1));
            return Partial(range.From.Value, range.To.Value, RuntimeLength,
                range.From == 0 ? length + 1 : length);
        }))
        {
            Expect<InvalidDataException>(() => Run(null, "oversized", null, oversized), "超过规定大小");
            Require(oversized.Calls <= 3, "Retried an oversized response body.");
        }

        using (var unavailable = Script((_, __) => new HttpResponseMessage((HttpStatusCode)429)))
        {
            Expect<VoiceSources.DownloadUnavailableException>(() => Run(null, "unavailable", null, unavailable), "完整下载");
            Require(unavailable.Calls == 6, "Transient failure exceeded its retry limit.");
        }
    }

    private static void CheckRedirects()
    {
        foreach (string url in new[]
        {
            "http://release-assets.githubusercontent.com/object",
            "https://release-assets.githubusercontent.com.evil.invalid/object",
            "https://release-assets.githubusercontent.com:444/object",
            "https://userinfo@release-assets.githubusercontent.com/object",
            "https://release-assets.githubusercontent.com/object#fragment",
            "https://api.github.com/other-path"
        })
        {
            using (var transport = Script((_, __) => Redirect(new Uri(url))))
            {
                Expect<InvalidDataException>(() => Run(null, "bad-redirect", null, transport), "重定向");
                Require(transport.Calls == 1, "Followed a redirect outside the allowlist.");
            }
        }

        using (var loop = Script((_, __) => Redirect(Blob)))
        {
            Expect<InvalidDataException>(() => Run(null, "redirect-loop", null, loop), "重定向");
            Require(loop.Calls == 5, "Redirect limit did not apply.");
        }
    }

    private static void CheckOnlineCancellation()
    {
        using (var stop = new CancellationTokenSource())
        using (var waiting = new ManualResetEventSlim())
        using (var transport = new ScriptedHandler(async (_, __, token) =>
        {
            waiting.Set();
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            throw new InvalidOperationException("Canceled read resumed.");
        }))
        {
            string destination = Path.Combine(root, "network-cancel");
            Task install = VoiceSources.InstallAsync(null, destination, null, stop.Token, transport, temp);
            bool started = waiting.Wait(TimeSpan.FromSeconds(5));
            stop.Cancel();
            Expect<OperationCanceledException>(() => install.GetAwaiter().GetResult());
            Require(started && !Directory.Exists(destination), "Cancellation missed the active HTTP request.");
            CheckScratch();
        }
    }

    private static void CheckBodyCancellation()
    {
        using (var stop = new CancellationTokenSource())
        using (var waiting = new ManualResetEventSlim())
        using (var body = new BlockingBody(waiting))
        using (var transport = Script((_, __) =>
        {
            var content = new StreamContent(body);
            content.Headers.ContentLength = ChunkSize;
            content.Headers.ContentRange = new ContentRangeHeaderValue(0, ChunkSize - 1, RuntimeLength);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }))
        {
            string destination = Path.Combine(root, "body-cancel");
            Task install = VoiceSources.InstallAsync(null, destination, null, stop.Token, transport, temp);
            bool started = waiting.Wait(TimeSpan.FromSeconds(5));
            stop.Cancel();
            bool completed = ((IAsyncResult)install).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            Require(started && completed && body.Closed && !Directory.Exists(destination),
                "Cancellation did not interrupt an active response body.");
            Expect<OperationCanceledException>(() => install.GetAwaiter().GetResult());
            CheckScratch();
        }
    }

    private static void CheckRealArchives(string[] files)
    {
        var timer = Stopwatch.StartNew();
        Require(File.Exists(files[0]) && File.Exists(files[1]), "Offline archive not found.");
        string[] original = (string[])files.Clone();
        int runtimeIndex = new FileInfo(files[0]).Length == RuntimeLength ? 0 : 1;
        string runtimeCopy = Path.Combine(root, "运行库 官方原包.dl");
        File.Copy(files[runtimeIndex], runtimeCopy);
        files[runtimeIndex] = runtimeCopy;
        string zip = Path.Combine(root, "本地语音包.ZIP");

        var progress = new List<int>();
        using (var noNetwork = Script((_, __) => throw new InvalidOperationException("Offline import used HTTP.")))
        {
            var offlineTimer = Stopwatch.StartNew();
            Run(files, "offline-a", value =>
            {
                progress.Add(value);
                if (value == 32)
                {
                    Expect<IOException>(() => { using (File.Open(runtimeCopy, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { } });
                    Require(File.Exists(runtimeCopy), "An archive was removed while tar was active.");
                }
                if (value == 100)
                {
                    string stagedZip = Directory.GetFiles(temp, "voice.zip", SearchOption.AllDirectories).Single();
                    File.Copy(stagedZip, zip);
                }
            }, noNetwork, installed: true);
            Console.WriteLine("Offline import took {0:F2} s before independent verification.", offlineTimer.Elapsed.TotalSeconds);
            CheckProgress(progress, true);
            Require(progress.Contains(32), "Did not check the archive lock during extraction.");
            VerifyInstalled("offline-a");
            CheckZip(zip);

            Array.Reverse(files);
            Run(files, "offline-b", null, noNetwork, installed: true);
            VerifyInstalled("offline-b");

            string legacyDestination = Path.Combine(root, "legacy-zip");
            progress.Clear();
            VoiceSources.InstallAsync(new[] { zip }, legacyDestination, new ProgressSink(progress.Add), CancellationToken.None)
                .GetAwaiter().GetResult();
            CheckProgress(progress, true);
            VerifyInstalled("legacy-zip");

            using (var stop = new CancellationTokenSource())
            {
                Expect<OperationCanceledException>(() => Run(files, "extract-cancel",
                    value => { if (value >= 32) stop.Cancel(); }, noNetwork, stop.Token));
            }

            Expect<InvalidDataException>(() => Run(new[] { runtimeCopy, runtimeCopy }, "duplicate", null, noNetwork), "各一个");
            Require(noNetwork.Calls == 0, "An offline entry point used HTTP.");
        }

        var modelReads = new AsyncBarrier(4);
        using (var transport = SimulateOfficialFiles(original[runtimeIndex], original[1 - runtimeIndex], modelReads))
        {
            progress.Clear();
            Run(null, "simulated-official", progress.Add, transport, installed: true);
            CheckProgress(progress, true);
            VerifyInstalled("simulated-official");
            Require(modelReads.Arrivals == 4, "Expected four in-flight model responses.");
            Require(transport.Calls == 37, "The simulated end-to-end download repeated a redirect or range.");
        }

        Require(File.Exists(original[0]) && File.Exists(original[1]), "Import removed an official archive.");
        Console.WriteLine("PASS official archives in both orders, ZIP layout and legacy import, tar cancellation, " +
            "read lock and end-to-end simulated download ({0:F2} s).", timer.Elapsed.TotalSeconds);
    }

    private static ScriptedHandler SimulateOfficialFiles(string runtime, string model, AsyncBarrier modelReads)
    {
        return Script((_, request) =>
        {
            if (request.RequestUri.Host == "github.com")
            {
                Uri target = new Uri(Blob, request.RequestUri.AbsolutePath.StartsWith(
                    "/k2-fsa/sherpa-onnx/releases/download/v2.0.4/", StringComparison.Ordinal) ? "/runtime" : "/model");
                return Redirect(target);
            }

            bool runtimeRequest = request.RequestUri.AbsolutePath == "/runtime";
            long size = runtimeRequest ? RuntimeLength : ModelLength;
            var range = request.Headers.Range.Ranges.Single();
            long start = range.From.Value;
            long end = range.To.Value;
            Require(end < size && end - start < ChunkSize, "Client requested a range outside the pinned asset.");
            var stream = new FileStream(runtimeRequest ? runtime : model, FileMode.Open, FileAccess.Read,
                FileShare.Read, 131072, true);
            stream.Position = start;
            var body = new SimulatedBody(end - start + 1, !runtimeRequest && start < 4L * ChunkSize ? modelReads : null, stream);
            return Partial(start, end, size, body);
        });
    }

    private static void CheckDefaultZipEntryPoint()
    {
        string invalidZip = Path.Combine(root, "broken.zip");
        File.WriteAllText(invalidZip, "broken");
        string destination = Path.Combine(root, "bad-zip-destination");
        Expect<InvalidDataException>(() => VoiceSources.InstallAsync(new[] { invalidZip }, destination,
            null, CancellationToken.None).GetAwaiter().GetResult());
        Require(File.Exists(invalidZip) && !Directory.Exists(destination), "ZIP handoff changed disk state on failure.");
        Console.WriteLine("PASS public ZIP entry point delegated invalid ZIP handling.");
    }

    private static void Run(string[] files, string name, Action<int> progress, HttpMessageHandler transport,
        CancellationToken cancel = default(CancellationToken), bool installed = false)
    {
        string destination = Path.Combine(root, name);
        try
        {
            VoiceSources.InstallAsync(files, destination, progress == null ? null : new ProgressSink(progress),
                cancel, transport, temp).GetAwaiter().GetResult();
        }
        catch
        {
            Require(!Directory.Exists(destination), "A failed install published its destination: " + name);
            throw;
        }
        finally
        {
            CheckScratch();
        }
        Require(Directory.Exists(destination) == installed, "Unexpected publish state: " + name);
    }

    private static void VerifyInstalled(string name)
    {
        string directory = Path.Combine(root, name);
        using (VoicePack.Verify(directory))
        {
            Require(Directory.GetFiles(directory).Select(Path.GetFileName).OrderBy(entry => entry, StringComparer.Ordinal)
                .SequenceEqual(PackEntries.OrderBy(entry => entry, StringComparer.Ordinal)), "Unexpected installed files.");
        }
    }

    private static void CheckZip(string zip)
    {
        long length = new FileInfo(zip).Length;
        Require(length == 192391121, "ZIP size does not equal the pinned payload plus 800 bytes of headers.");
        using (FileStream input = File.OpenRead(zip))
        using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
        {
            Require(archive.Entries.Select(entry => entry.FullName).SequenceEqual(PackEntries),
                "ZIP entries do not match the pinned archive order.");
            Require(archive.Entries.All(entry => entry.Length == entry.CompressedLength), "ZIP used compression.");
        }
    }

    private static void CheckProgress(List<int> progress, bool success)
    {
        Require(progress.Count > 1 && progress[0] == 0, "Progress did not start at zero and advance.");
        Require(progress.Zip(progress.Skip(1), (first, second) => first < second).All(increased => increased),
            "Progress was not monotonic.");
        Require(success ? progress.Last() == 100 : progress.Last() < 100, "Bad final progress.");
    }

    private static void CheckScratch() =>
        Require(Directory.GetFileSystemEntries(temp).SequenceEqual(new[] { sentinel }) &&
            File.ReadAllText(sentinel) == "keep", "Scratch cleanup leaked files or removed unrelated data.");

    private static ScriptedHandler Script(Func<int, HttpRequestMessage, HttpResponseMessage> respond) =>
        new ScriptedHandler((call, request, _) => Task.FromResult(respond(call, request)));

    private static HttpResponseMessage Redirect(Uri target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = target;
        return response;
    }

    private static HttpResponseMessage Partial(long start, long end, long total, int bytes) =>
        Partial(start, end, total, new SimulatedBody(bytes, null));

    private static HttpResponseMessage Full(Stream body)
    {
        var content = new StreamContent(body);
        content.Headers.ContentLength = RuntimeLength;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Partial(long start, long end, long total, int bytes, long declared)
    {
        HttpResponseMessage response = Partial(start, end, total, bytes);
        response.Content.Headers.ContentLength = declared;
        return response;
    }

    private static HttpResponseMessage Partial(long start, long end, long total, Stream body)
    {
        var content = new StreamContent(body);
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, total);
        content.Headers.ContentLength = end - start + 1;
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    private static void Expect<T>(Action action, string messagePart = null) where T : Exception
    {
        try
        {
            action();
        }
        catch (T error)
        {
            if (messagePart == null || error.Message.Contains(messagePart))
                return;
            throw new InvalidOperationException("Unexpected exception detail.", error);
        }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class ProgressSink : IProgress<int>
    {
        private readonly Action<int> report;
        internal ProgressSink(Action<int> report)
        {
            this.report = report;
        }
        public void Report(int value) => report(value);
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<int, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond;
        private int calls;
        internal int Calls => Volatile.Read(ref calls);

        internal ScriptedHandler(Func<int, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            this.respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Require(request.Method == HttpMethod.Get && request.RequestUri.Scheme == Uri.UriSchemeHttps &&
                (request.Headers.Range == null || request.Headers.Range.Unit == "bytes"), "Expected an HTTPS GET.");
            Require(request.Headers.Authorization == null && !request.Headers.Contains("Cookie"), "Sent credentials.");
            Require(request.Headers.Accept.Any(value => value.MediaType == "application/octet-stream"), "Missing asset media type.");
            Require(request.Headers.CacheControl.NoCache && request.Headers.CacheControl.NoStore, "Unexpected HTTP cache policy.");
            return respond(Interlocked.Increment(ref calls), request, cancel);
        }
    }

    private sealed class AsyncBarrier
    {
        private readonly int expected;
        private int arrivals;
        private readonly TaskCompletionSource<bool> all = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal AsyncBarrier(int expected)
        {
            this.expected = expected;
        }
        internal int Arrivals => Volatile.Read(ref arrivals);

        internal async Task ArriveAsync(CancellationToken cancel)
        {
            if (Interlocked.Increment(ref arrivals) == expected)
                all.TrySetResult(true);
            Task wait = Task.Delay(TimeSpan.FromSeconds(5), cancel);
            if (await Task.WhenAny(all.Task, wait).ConfigureAwait(false) != all.Task)
            {
                cancel.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The responses were not read in parallel.");
            }
        }
    }

    private sealed class SimulatedBody : Stream
    {
        private readonly AsyncBarrier barrier;
        private readonly Stream source;
        private long remaining;
        private bool firstRead = true;

        internal SimulatedBody(long size, AsyncBarrier barrier, Stream source = null)
        {
            remaining = size;
            this.barrier = barrier;
            this.source = source;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (firstRead && barrier != null)
                await barrier.ArriveAsync(cancel).ConfigureAwait(false);
            firstRead = false;
            int read = (int)Math.Min(remaining, count);
            if (read == 0)
                return 0;
            if (source == null)
                Array.Clear(buffer, offset, read);
            else
                read = await source.ReadAsync(buffer, offset, read, cancel).ConfigureAwait(false);
            remaining -= read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                source?.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class BlockingBody : Stream
    {
        private readonly Action waiting;
        private readonly TaskCompletionSource<int> read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Closed
        {
            get; private set;
        }

        internal BlockingBody(ManualResetEventSlim waiting) : this(waiting.Set) { }
        internal BlockingBody(Action waiting)
        {
            this.waiting = waiting;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // Simulates a transport whose pending read only ends when the body is closed.
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel)
        {
            waiting();
            return read.Task;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Closed = true;
                read.TrySetException(new ObjectDisposedException(nameof(BlockingBody)));
            }
            base.Dispose(disposing);
        }
    }
}
