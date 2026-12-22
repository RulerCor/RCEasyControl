using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;

internal sealed class Target
{
    internal IntPtr H => new IntPtr(1);
    internal int Pid => 1;
    internal int Checks { get; private set; }
    internal Action<int> OnCheck;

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

static partial class GraphicsBridge
{
    const uint Exact = 1, Classic = 2, Burst = 4;
    const bool Enabled = true;
    static readonly Lazy<TestPlugin> plugin = new Lazy<TestPlugin>();
    static readonly TestLifetime Lifetime = new TestLifetime();

    [StructLayout(LayoutKind.Sequential)]
    internal struct Request
    {
        public uint bytes, flags;
        public IntPtr window;
        public int process, maximum;
        public IntPtr cancelled;
        public int expectedWidth, expectedHeight, left, top, width, height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Plane
    {
        public uint bytes, route;
        public int width, height, sourceWidth, sourceHeight;
        public IntPtr pixels;
        public uint setupUs, frameUs, copyUs, reserved;
    }

    internal delegate int BorrowFn(ref Plane plane, uint pitch, IntPtr context);
    internal delegate int VisitFn(ref Request request, ref Plane plane, BorrowFn copy, IntPtr context);

    sealed class TestPlugin
    {
        internal FeatureSet Features;
        internal VisitFn Visit, Pair;
    }

    struct FeatureSet
    {
        internal uint features;
    }

    sealed class TestLifetime : IDisposable
    {
        internal IDisposable EnterNative() => this;
        public void Dispose() { }
    }

    internal static void ArrangeReaders(VisitFn visit, VisitFn pair)
    {
        plugin.Value.Features.features = pair == null ? 64u : 192u;
        plugin.Value.Visit = visit;
        plugin.Value.Pair = pair;
    }

    // The fixture supplies an exact 256x2 plane and a 128x1 preview.
    // A second source size gives the same preview size for the Pair mismatch test.
    static bool ValidReadPlane(Plane f, bool exact, bool classic, int maximum,
        Int32Rect region, int expectedWidth, int expectedHeight)
    {
        if (classic || maximum != 128 || region != Int32Rect.Empty || expectedWidth != 0 || expectedHeight != 0)
            throw new InvalidOperationException("The test double only accepts the untrimmed fixture request.");
        if (f.bytes != Marshal.SizeOf<Plane>() || f.pixels == IntPtr.Zero)
            return false;
        bool fixtureSource = f.sourceWidth == 256 && f.sourceHeight == 2;
        if (exact)
            return fixtureSource && f.width == 256 && f.height == 2 && f.route == 1;
        bool otherSource = f.sourceWidth == 512 && f.sourceHeight == 4;
        return (fixtureSource || otherSource) && f.width == 128 && f.height == 1 && f.route == 2;
    }

    static bool ValidPitch(int width, int height, uint pitch) => height > 0 && pitch == width * 4;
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
