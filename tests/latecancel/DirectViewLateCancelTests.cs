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
    const byte OriginalByte = 0x35, PreviewByte = 0xA1;
    enum Outcome { Image, Empty, Canceled }
    delegate void EditMetadata(ref Plane metadata);

    static int passed;
    static int failed;

    public static int Main()
    {
        RunRoute(pair: false);
        RunRoute(pair: true);

        Run("Visit/extra callback with success status", false, Outcome.Empty, 1,
            f => { f.Send(); f.Send(); f.ReportSuccess = true; }, new[] { 0, Invalid });
        Run("Pair/cancel between callbacks", true, Outcome.Canceled, 1,
            f => { f.Send(); f.Cancellation.Cancel(); f.Send(preview: true); }, new[] { 0, Abort });
        Run("Pair/preview first", true, Outcome.Empty, 1,
            f => f.Send(preview: true), new[] { Invalid });
        Run("Pair/second full plane", true, Outcome.Empty, 1,
            f => { f.Send(); f.Send(); }, new[] { 0, Invalid });
        Run("Pair/preview from another source size", true, Outcome.Empty, 1,
            f => { f.Send(); f.Send(preview: true, otherSource: true); }, new[] { 0, Invalid });
        Run("Pair/missing preview with success status", true, Outcome.Empty, 1,
            f => f.Send(), new[] { 0 });
        Run("Pair/extra callback with success status", true, Outcome.Empty, 1,
            f => { f.SendExpected(); f.Send(preview: true); f.ReportSuccess = true; }, new[] { 0, 0, Invalid });

        Console.WriteLine($"DirectView cases: {passed} passed, {failed} failed");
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
        Run(route + "/already canceled", pair, Outcome.Canceled, 1,
            f => f.SendExpected(), Array.Empty<int>(), f => f.Cancellation.Cancel());
        Run(route + "/cancel before the first callback", pair, Outcome.Canceled, 1,
            f => { f.Cancellation.Cancel(); f.Send(); }, new[] { Abort });
        Run(route + "/cancel after the callbacks", pair, Outcome.Canceled, 1,
            f => { f.SendExpected(); f.Cancellation.Cancel(); }, validCallbacks);
        Run(route + "/invalid borrowed plane header", pair, Outcome.Empty, 1,
            f => f.Send(badHeader: true), new[] { Invalid });
        Run(route + "/invalid borrowed pitch", pair, Outcome.Empty, 1,
            f => f.Send(badPitch: true), new[] { Invalid });

        foreach (var corruption in new (string Name, EditMetadata Edit)[]
        {
            ("borrowed pointer", (ref Plane p) => p.pixels = new IntPtr(1)),
            ("header size", (ref Plane p) => p.bytes--),
            ("source width", (ref Plane p) => p.sourceWidth++),
            ("source height", (ref Plane p) => p.sourceHeight++),
            ("width", (ref Plane p) => p.width++),
            ("height", (ref Plane p) => p.height++),
            ("route", (ref Plane p) => p.route++)
        })
        {
            Run(route + "/invalid returned metadata: " + corruption.Name, pair, Outcome.Empty, 1,
                f => { f.SendExpected(); corruption.Edit(ref f.Metadata); }, validCallbacks);
        }
    }

    static void Run(string name, bool pair, Outcome expected, int checkCount, Action<Fixture> serve,
        int[] callbackResults, Action<Fixture> configure = null)
    {
        try
        {
            Verify(pair, expected, checkCount, serve, callbackResults, configure);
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
        bool canceled = false;
        try
        {
            result = TryVisit(fixture.Target, exact: true, classic: false, burst: false, token,
                128, Int32Rect.Empty, 0, 0, out metadata);
        }
        catch (OperationCanceledException failure)
        {
            Require(failure.CancellationToken == token, "Cancellation exception carried a different token.");
            canceled = true;
        }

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
        Require(canceled == (expected == Outcome.Canceled), "Unexpected cancellation outcome.");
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
        BorrowFn borrow;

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

        static int UnexpectedVisit(ref Request request, ref Plane metadata, BorrowFn callback, IntPtr context) =>
            throw new InvalidOperationException("The Pair fixture was routed to Visit.");

        int Read(ref Request request, ref Plane metadata, BorrowFn callback, IntPtr context)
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
