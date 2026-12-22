using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

internal sealed class Target
{
    internal IntPtr H => new IntPtr(1);
    internal int Pid => 1;
    internal int Checks { get; private set; }
    internal Action<int> OnCheck;
    internal Action CheckPrivacy;

    internal void Check()
    {
        Checks++;
        OnCheck?.Invoke(Checks);
    }
}

internal sealed class CaptureUnavailable : Exception
{
    internal CaptureUnavailable(string message) : base(message) { }
}

static class Desktop
{
    internal static void CheckCapture(Target target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        target.CheckPrivacy?.Invoke();
        target.Check();
    }
}

static class Native
{
    internal static void RequireVisibleFrame(IntPtr window) { }
}

static partial class GraphicsBridge
{
    delegate int PreviewFn(IntPtr plane, IntPtr context);
    delegate int WatchFn(ref Request req, uint interval, uint duration, PreviewFn callback, IntPtr context);
    delegate int BoxWatchFn();
    delegate int PreviewPlaneFn(IntPtr plane, uint pitch, IntPtr context);
    delegate int WatchPlaneFn(ref Request req, IntPtr box, uint interval, uint duration, PreviewPlaneFn callback, IntPtr context);
    static bool CanWatch => Enabled && plugin.Value.Watch != null;

    internal delegate int TestCopy(ref Plane plane, uint pitch, IntPtr context);
    internal delegate int TestVisit(ref Request request, ref Plane plane, TestCopy copy, IntPtr context);
    internal delegate int TestRead(ref Request request, ref Plane plane);

    internal static void ArrangeReaders(TestVisit visit, TestVisit pair, TestRead read = null, bool nativeForms = false)
    {
        var fixture = new Lazy<Plugin>(() => new Plugin
        {
            Features = new Info { features = 11u | (visit == null ? 0u : VisitCapability) |
                (pair == null ? 0u : PairCapability) | (nativeForms ? NativeForms : 0u) },
            Visit = visit == null ? null : (ref Request r, ref Plane p, BorrowFn copy, IntPtr c) => visit(ref r, ref p, copy.Invoke, c),
            Pair = pair == null ? null : (ref Request r, ref Plane p, BorrowFn copy, IntPtr c) => pair(ref r, ref p, copy.Invoke, c),
            Read = read == null ? null : new ReadFn(read.Invoke)
        });
        typeof(GraphicsBridge).GetField(nameof(plugin), BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, fixture);
    }

    internal static Task<int> ObserveFixture(int result, IntPtr offered, int callbackResult, bool strided,
        CancellationToken token) => TryStreamWatch(() => Task.Run(() =>
    {
        var request = new Request();
        var watch = TrackWatch((ref Request r, uint i, uint d, PreviewFn callback, IntPtr c) =>
        {
            callback(offered, c);
            return result;
        });
        var watchPlane = TrackWatchPlane((ref Request r, IntPtr b, uint i, uint d, PreviewPlaneFn callback, IntPtr c) =>
        {
            callback(offered, 0, c);
            return result;
        });
        int hr = strided ? watchPlane(ref request, IntPtr.Zero, 33, 1000, (_, _, _) => callbackResult, IntPtr.Zero) :
            watch(ref request, 33, 1000, (_, _) => callbackResult, IntPtr.Zero);
        token.ThrowIfCancellationRequested();
        if (hr < 0)
            throw new CaptureUnavailable("Fixture Watch failed (0x" + hr.ToString("X8") + ").");
    }));
}

namespace System.Windows
{
    internal readonly struct Int32Rect : IEquatable<Int32Rect>
    {
        internal static Int32Rect Empty => default;
        internal int X { get; }
        internal int Y { get; }
        internal int Width { get; }
        internal int Height { get; }

        internal Int32Rect(int x, int y, int width, int height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public bool Equals(Int32Rect other) =>
            X == other.X && Y == other.Y && Width == other.Width && Height == other.Height;
        public override bool Equals(object other) => other is Int32Rect area && Equals(area);
        public override int GetHashCode() => (X, Y, Width, Height).GetHashCode();
        public static bool operator ==(Int32Rect left, Int32Rect right) => left.Equals(right);
        public static bool operator !=(Int32Rect left, Int32Rect right) => !left.Equals(right);
    }
}

namespace System.Windows.Media
{
    internal static class PixelFormats
    {
        internal const int Bgra32 = 1;
    }
}

namespace System.Windows.Media.Imaging
{
    internal sealed class BitmapSource
    {
        // Keep failed calls' previews reachable so TryOriginal can probe their keys.
        internal static readonly List<BitmapSource> Created = new List<BitmapSource>();
        internal int PixelWidth { get; }
        internal int PixelHeight { get; }
        internal int Format { get; }
        internal byte FirstByte { get; }
        internal bool IsFrozen { get; private set; }

        private BitmapSource(int width, int height, int format, byte firstByte)
        {
            PixelWidth = width;
            PixelHeight = height;
            Format = format;
            FirstByte = firstByte;
        }

        internal static BitmapSource Create(int width, int height, double dpiX, double dpiY, int format,
            object palette, IntPtr pixels, int size, int stride)
        {
            var bitmap = new BitmapSource(width, height, format, Marshal.ReadByte(pixels));
            Created.Add(bitmap);
            return bitmap;
        }

        internal void Freeze() => IsFrozen = true;

        internal void CopyPixels(Int32Rect area, byte[] destination, int destinationStride, int offset) =>
            throw new NotSupportedException("The fixture only verifies ExactPixels backed by a borrowed plane copy.");
    }
}
