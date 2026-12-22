using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using static GraphicsBridge;

static class DirectViewLateCancelTests
{
    const int Invalid = unchecked((int)0x80070057);
    const int Abort = unchecked((int)0x80004004);
    const int Unsupported = unchecked((int)0x80004001);
    const int NoDevice = unchecked((int)0x887A0004);
    const byte OriginalByte = 0x35, PreviewByte = 0xA1;
    enum Outcome { Image, Rejected, Canceled }
    delegate void EditMetadata(ref Plane metadata);

    static int passed;
    static int failed;

    public static int Main()
    {
        Environment.SetEnvironmentVariable("RCEASYCONTROL_CAPTURE", "auto");
        RunRoute(pair: false);
        RunRoute(pair: true);

        Run("Visit/extra callback with success status", false, Outcome.Rejected, 1,
            f => { f.Send(); f.Send(); f.ReportSuccess = true; }, new[] { 0, Invalid });
        Run("Pair/cancel between callbacks", true, Outcome.Canceled, 1,
            f => { f.Send(); f.Cancellation.Cancel(); f.Send(preview: true); }, new[] { 0, Abort });
        Run("Pair/preview first", true, Outcome.Rejected, 1,
            f => f.Send(preview: true), new[] { Invalid });
        Run("Pair/second full plane", true, Outcome.Rejected, 1,
            f => { f.Send(); f.Send(); }, new[] { 0, Invalid });
        Run("Pair/preview from another source size", true, Outcome.Rejected, 1,
            f => { f.Send(); f.Send(preview: true, otherSource: true); }, new[] { 0, Invalid });
        Run("Pair/missing preview with success status", true, Outcome.Rejected, 1,
            f => f.Send(), new[] { 0 });
        Run("Pair/extra callback with success status", true, Outcome.Rejected, 1,
            f => { f.SendExpected(); f.Send(preview: true); f.ReportSuccess = true; }, new[] { 0, 0, Invalid });

        RunFallbackChecks();
        Console.WriteLine($"Capture cases: {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    static void RunRoute(bool pair)
    {
        string route = pair ? "Pair" : "Visit";
        int[] validCallbacks = pair ? new[] { 0, 0 } : new[] { 0 };
        Run(route + "/successful control", pair, Outcome.Image, 2, f => f.SendExpected(), validCallbacks);
        Run(route + "/cancel inside final target check", pair, Outcome.Canceled, 2,
            f => f.SendExpected(), validCallbacks, f => f.Target.OnCheck = check =>
            {
                if (check != 2)
                    return;
                Require(f.ReaderCompleted, "Final Check ran before the reader returned.");
                Require(!f.Cancellation.IsCancellationRequested, "Cancellation must be injected inside final Check.");
                Require(BitmapSource.Created.Count == 1 && BitmapSource.Created[0].IsFrozen,
                    "The output candidate must already exist and be frozen.");
                Require(!TryOriginal(BitmapSource.Created[0], out _), "Original was published before final Check.");
                f.Cancellation.Cancel();
            });
        Run(route + "/already canceled", pair, Outcome.Canceled, 0,
            f => f.SendExpected(), Array.Empty<int>(), f => f.Cancellation.Cancel());
        Run(route + "/cancel before the first callback", pair, Outcome.Canceled, 1,
            f => { f.Cancellation.Cancel(); f.Send(); }, new[] { Abort });
        Run(route + "/cancel after the callbacks", pair, Outcome.Canceled, 1,
            f => { f.SendExpected(); f.Cancellation.Cancel(); }, validCallbacks);
        Run(route + "/invalid borrowed plane header", pair, Outcome.Rejected, 1,
            f => f.Send(badHeader: true), new[] { Invalid });
        Run(route + "/invalid borrowed pitch", pair, Outcome.Rejected, 1,
            f => f.Send(badPitch: true), new[] { Invalid });

        foreach (var corruption in new (string Name, EditMetadata Edit)[]
        {
            ("borrowed pointer", (ref Plane p) => p.pixels = new IntPtr(1)),
            ("header size", (ref Plane p) => p.bytes--),
            ("source width", (ref Plane p) => p.sourceWidth++),
            ("source height", (ref Plane p) => p.sourceHeight++),
            ("width", (ref Plane p) => p.width++),
            ("height", (ref Plane p) => p.height++),
            ("route", (ref Plane p) => p.route++),
            ("reserved field", (ref Plane p) => p.reserved++)
        })
        {
            Run(route + "/invalid returned metadata: " + corruption.Name, pair, Outcome.Rejected, 1,
                f => { f.SendExpected(); corruption.Edit(ref f.Metadata); }, validCallbacks);
        }
    }

    static void RunFallbackChecks()
    {
        var target = new Target();
        var none = CancellationToken.None;
        BitmapSource Visit() => TryVisit(target, true, false, false, none, 128, Int32Rect.Empty, 0, 0, out _);

        Run("explicit capability and device failure allowlist", () =>
        {
            foreach (uint hr in new uint[] { 0x80004001, 0x80070032, 0x887A0004, 0x887A0005, 0x887A0007 })
                Require(CanRetryCapture(unchecked((int)hr)), $"Unavailable code 0x{hr:X8} was rejected.");
            foreach (uint hr in new uint[] { 0, 1, 0x80070005, 0x8000000B, 0x80070057, 0x80004004, 0x800704C7,
                0x8000000A, 0x800705B4, 0x887A000A, 0x887A002B, 0x80004005 })
                Require(!CanRetryCapture(unchecked((int)hr)), $"Unsafe fallback for 0x{hr:X8}.");
        });

        Run("Pair and Visit capability failures preserve owned Read and skip repeated calls", () =>
        {
            int pairCalls = 0, visitCalls = 0, readCalls = 0;
            ArrangeReaders(
                (ref Request r, ref Plane p, TestCopy c, IntPtr x) => { visitCalls++; return Unsupported; },
                (ref Request r, ref Plane p, TestCopy c, IntPtr x) => { pairCalls++; return Unsupported; },
                (ref Request r, ref Plane p) =>
                {
                    readCalls++;
                    Require((r.flags & 2) == 0, "The missing native-form capability was requested.");
                    p.route = 1;
                    p.width = p.height = p.sourceWidth = p.sourceHeight = 2;
                    p.pixels = Marshal.AllocCoTaskMem(16);
                    return 0;
                });
            for (int i = 0; i < 2; i++)
            {
                Require(Visit() == null, "The unsupported borrowed read returned an image.");
                Require(TryRead(target, false, true, false, none, out var frame), "The available owned read was bypassed.");
                DiscardRead(ref frame, true);
            }
            Require(pairCalls == 1 && visitCalls == 1 && readCalls == 2, "Unexpected native attempt counts.");
        });

        Run("device failure skips other RCG read entries and rechecks privacy", () =>
        {
            int visits = 0;
            ArrangeReaders((ref Request r, ref Plane p, TestCopy c, IntPtr x) => { visits++; return NoDevice; }, null,
                (ref Request r, ref Plane p) => throw new InvalidOperationException("Called Read after device failure."));
            target.CheckPrivacy = () => throw new CaptureUnavailable("Synthetic privacy refusal");
            try { ExpectRefusal(() => Visit(), "Synthetic privacy refusal"); }
            finally { target.CheckPrivacy = null; }
            Require(Visit() == null && !TryRead(target, true, false, false, none, out _) && !CanCapture(true, false),
                "The failed graphics device remained eligible.");
            Require(visits == 2, "The privacy refusal changed the retry state.");
        });

        Run("unsupported status with unexpected owned output refuses fallback", () =>
        {
            ArrangeReaders(null, null, (ref Request r, ref Plane p) => { p.pixels = new IntPtr(1); return Unsupported; });
            ExpectRefusal(() => TryRead(target, true, false, false, none, out _), "0x80004001");
            Require(CanCapture(true, false), "Malformed output changed the retry state.");
        });

        Run("borrowed plane rejection stays terminal when the provider reports unsupported", () =>
        {
            ArrangeReaders((ref Request r, ref Plane p, TestCopy c, IntPtr x) =>
            {
                var bad = new Plane();
                Require(c(ref bad, 0, x) == Invalid, "Invalid borrowed plane was accepted.");
                return Unsupported;
            }, null);
            ExpectRefusal(() => Visit(), "0x80004001");
        });

        foreach (bool strided in new[] { false, true })
        {
            int Observe(int hr, IntPtr offered, int callbackResult) =>
                ObserveFixture(hr, offered, callbackResult, strided, none).GetAwaiter().GetResult();
            Run(strided ? "WatchPlane startup fallback" : "Watch startup fallback", () =>
            {
                Require(Observe(Unsupported, IntPtr.Zero, 0) == Unsupported, "Clean startup failure was not propagated.");
                Require(Observe(1, IntPtr.Zero, 0) == 0, "Normal stop requested fallback.");
                ExpectRefusal(() => Observe(Unsupported, new IntPtr(1), 0), "0x80004001");
                ExpectRefusal(() => Observe(Unsupported, IntPtr.Zero, Abort), "0x80004001");
                ExpectRefusal(() => Observe(Invalid, IntPtr.Zero, 0), "0x80070057");
                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                try { ObserveFixture(Unsupported, IntPtr.Zero, 0, strided, canceled.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { return; }
                throw new InvalidOperationException("Cancellation was converted to Watch fallback.");
            });
        }
    }

    static void ExpectRefusal(Action capture, string text)
    {
        try { capture(); }
        catch (CaptureUnavailable error) when (error.Message.Contains(text)) { return; }
        throw new InvalidOperationException("Expected capture refusal containing " + text);
    }

    static void Run(string name, bool pair, Outcome expected, int checkCount, Action<Fixture> serve,
        int[] callbackResults, Action<Fixture> configure = null) =>
        Run(name, () => Verify(pair, expected, checkCount, serve, callbackResults, configure));

    static void Run(string name, Action check)
    {
        try
        {
            check();
            passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception failure)
        {
            failed++;
            Console.Error.WriteLine($"FAIL {name}: {failure}");
        }
    }

    static void Verify(bool pair, Outcome expected, int checkCount, Action<Fixture> serve,
        int[] callbackResults, Action<Fixture> configure)
    {
        BitmapSource.Created.Clear();
        using var fixture = new Fixture(pair, serve);
        configure?.Invoke(fixture);
        var token = fixture.Cancellation.Token;
        BitmapSource result = null;
        Plane metadata = default;
        Outcome actualOutcome = Outcome.Image;
        try
        {
            result = TryVisit(fixture.Target, exact: true, classic: false, burst: false, token,
                128, Int32Rect.Empty, 0, 0, out metadata);
        }
        catch (OperationCanceledException failure)
        {
            Require(failure.CancellationToken == token, "Cancellation exception carried a different token.");
            actualOutcome = Outcome.Canceled;
        }
        catch (CaptureUnavailable) { actualOutcome = Outcome.Rejected; }

        Require(fixture.Target.Checks == checkCount, $"Unexpected target check count: {fixture.Target.Checks}.");
        Require(fixture.Reads == (callbackResults.Length == 0 ? 0 : 1), "Unexpected reader invocation count.");
        Require(fixture.CallbackResults.Count == callbackResults.Length, "Unexpected callback count.");
        for (int i = 0; i < callbackResults.Length; i++)
        {
            int actual = fixture.CallbackResults[i];
            Require(actual == callbackResults[i], $"Callback {i + 1} returned 0x{actual:X8}.");
        }

        if (result != null)
        {
            Require(BitmapSource.Created.Count == 1 && ReferenceEquals(BitmapSource.Created[0], result),
                "Expected the one created bitmap to be returned.");
            Require(result.IsFrozen && result.PixelWidth == (pair ? 128 : 256) && result.PixelHeight == (pair ? 1 : 2)
                && result.FirstByte == (pair ? PreviewByte : OriginalByte), "Unexpected returned bitmap.");
            Require(metadata.pixels == IntPtr.Zero && metadata.width == 256 && metadata.height == 2,
                "Successful output metadata must describe the first plane without its borrowed pointer.");
        }

        foreach (BitmapSource candidate in BitmapSource.Created)
        {
            bool published = TryOriginal(candidate, out ExactPixels original);
            bool expectedPublication = expected == Outcome.Image && pair && ReferenceEquals(candidate, result);
            Require(published == expectedPublication, "Unexpected original publication.");
            if (published)
            {
                Require(original.PixelWidth == 256 && original.PixelHeight == 2, "Unexpected original dimensions.");
                var pixel = new byte[4];
                original.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
                Require(pixel[0] == OriginalByte, "The original must survive the borrowed buffer being cleared.");
            }
        }

        Require((result != null) == (expected == Outcome.Image), "Unexpected image return.");
        Require(actualOutcome == expected, "Unexpected capture outcome.");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    sealed class Fixture : IDisposable
    {
        internal readonly Target Target = new Target();
        internal readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
        internal readonly List<int> CallbackResults = new List<int>();
        internal Plane Metadata;
        internal bool ReaderCompleted { get; private set; }
        internal int Reads { get; private set; }
        internal bool ReportSuccess;

        readonly bool pair;
        readonly Action<Fixture> serve;
        TestCopy borrow;

        internal Fixture(bool pair, Action<Fixture> serve)
        {
            this.pair = pair;
            this.serve = serve;
            if (pair)
                ArrangeReaders(UnexpectedVisit, Read);
            else
                ArrangeReaders(Read, null);
        }

        public void Dispose() => Cancellation.Dispose();

        static int UnexpectedVisit(ref Request request, ref Plane metadata, TestCopy callback, IntPtr context) =>
            throw new InvalidOperationException("The Pair fixture was routed to Visit.");

        int Read(ref Request request, ref Plane metadata, TestCopy callback, IntPtr context)
        {
            Reads++;
            Require(request.cancelled != IntPtr.Zero, "The reader did not receive a cancellation handle.");
            borrow = callback;
            try
            {
                serve(this);
                metadata = Metadata;
                ReaderCompleted = true;
                return ReportSuccess || CallbackResults.Count == 0 ? 0 : CallbackResults[CallbackResults.Count - 1];
            }
            finally { borrow = null; }
        }

        internal void SendExpected()
        {
            Send();
            if (pair)
                Send(preview: true);
        }

        internal void Send(bool preview = false, bool otherSource = false, bool badHeader = false, bool badPitch = false)
        {
            var plane = new Plane
            {
                bytes = badHeader ? 0 : (uint)Marshal.SizeOf<Plane>(),
                route = preview ? 2u : 1u,
                width = preview ? 128 : 256,
                height = preview ? 1 : 2,
                sourceWidth = otherSource ? 512 : 256,
                sourceHeight = otherSource ? 4 : 2
            };
            if (CallbackResults.Count == 0)
                Metadata = plane;
            int stride = plane.width * 4;
            var pixels = new byte[stride * plane.height];
            pixels[0] = preview ? PreviewByte : OriginalByte;
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                plane.pixels = pinned.AddrOfPinnedObject();
                CallbackResults.Add(borrow(ref plane, (uint)(badPitch ? stride - 1 : stride), IntPtr.Zero));
                Array.Clear(pixels, 0, pixels.Length);
            }
            finally { pinned.Free(); }
        }
    }
}
