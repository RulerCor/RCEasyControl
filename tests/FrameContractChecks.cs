using System;
using System.Runtime.InteropServices;
using System.Windows;
using Plane = GraphicsBridge.Plane;

static class FrameContractChecks
{
    static int count;
    static void Check(bool ok, string reason)
    {
        if (!ok)
            throw new InvalidOperationException(reason);
        count++;
    }

    static int Main()
    {
        try
        {
            var info = new GraphicsBridge.Info { bytes = 24, abi = 2, features = 511, maxTargets = 6, maxSide = 16384, maxPixels = 32000000 };
            Check(GraphicsBridge.Compatible(info), "valid features");
            var changed = info;
            changed.bytes--;
            Check(!GraphicsBridge.Compatible(changed), "short struct");
            changed = info;
            changed.maxTargets = 0;
            Check(!GraphicsBridge.Compatible(changed), "no targets");
            changed = info;
            changed.features &= ~8u;
            Check(!GraphicsBridge.Compatible(changed), "no cancellation");
            changed = info;
            changed.abi = 3;
            Check(!GraphicsBridge.Compatible(changed), "unknown ABI");
            changed = info;
            changed.maxSide = 1439;
            Check(!GraphicsBridge.Compatible(changed), "truncated preview");
            changed = info;
            changed.maxPixels--;
            Check(!GraphicsBridge.Compatible(changed), "insufficient source pixels");
            Check(GraphicsBridge.Route(0).Contains("Windows") && GraphicsBridge.Route(7).Contains("选区") &&
                GraphicsBridge.Route(uint.MaxValue).Contains("未知"), "diagnostic routes");

            var p = new Plane { bytes = 48, route = 1, sourceWidth = 3839, sourceHeight = 2159, width = 3839, height = 2159, pixels = new IntPtr(7) };
            bool Read(Plane frame, bool exact = false, bool classic = false, int maximum = 1440) =>
                GraphicsBridge.ValidReadPlane(frame, exact, classic, maximum, Int32Rect.Empty, 0, 0);
            var half = new Plane { bytes = 48, route = 2, sourceWidth = 2112, sourceHeight = 187, width = 1440, height = 128, pixels = new IntPtr(7) };
            Check(Read(half), "half up at 127.5");
            half.height = 127;
            Check(!Read(half), "no floating truncation");
            half.sourceWidth = 187; half.sourceHeight = 2112; half.width = 128; half.height = 1440;
            Check(Read(half), "half up portrait");
            half.width--;
            Check(!Read(half), "wrong portrait short edge");
            Check(Read(p, true), "exact");
            Check(!Read(p), "large preview");
            p.width = 1440;
            p.height = 810;
            p.route = 4;
            Check(Read(p) && !Read(p, true), "direct");
            p.route = 8;
            bool Scaled(Plane plane, bool classic = true, bool exact = false) =>
                GraphicsBridge.ValidReadPlane(plane, exact, classic, 1440, Int32Rect.Empty, 0, 0, true);
            Check(!Read(p) && !Read(p, false, true) && !Scaled(p, false) && Scaled(p) && !Scaled(p, true, true),
                "scaled form needs capability, opt-in and non-exact form");
            Check(!GraphicsBridge.ValidReadPlane(p, false, true, 1440,
                new Int32Rect(0, 0, 3839, 2159), 3839, 2159, true), "scaled form cannot return a crop");
            p.height--;
            Check(!Scaled(p), "scaled form dimensions");
            p.height++;
            Check(GraphicsBridge.Route(8).Contains("表单"), "scaled form diagnostic route");
            p.route = 2;
            Check(Read(p), "copied");
            p.bytes = 49;
            Check(!Read(p), "result size");
            p.bytes = 48;
            p.width--;
            Check(!Read(p), "short width");
            p.width++;
            p.height--;
            Check(!Read(p), "wrong aspect");
            p.height++;
            p.route = 7;
            Check(!Read(p), "tile cannot authorize an action");
            p.route = 2;
            p.pixels = IntPtr.Zero;
            Check(!Read(p), "null pixels");
            p.pixels = new IntPtr(7);
            p.width = p.sourceWidth = 16384;
            p.height = p.sourceHeight = 2048;
            p.route = 1;
            Check(!Read(p, true), "too many pixels");
            p.width = 1440;
            p.height = p.sourceHeight = 1;
            p.route = 2;
            Check(Read(p), "single scanline");
            p.sourceWidth++;
            Check(!Read(p), "source limit");
            p.width = p.sourceWidth = 384;
            p.height = p.sourceHeight = 133;
            p.route = 3;
            Check(Read(p, false, true) && !Read(p) && !Read(p, true, true), "form guard");

            p.route = 8;
            Check(!Scaled(p), "scaled form cannot report a full native plane");
            var crop = new Int32Rect(5, 7, 361, 97);
            bool Part(Plane frame, bool exact = false) =>
                GraphicsBridge.ValidReadPlane(frame, exact, false, 128, crop, 384, 133);
            p.width = 361; p.height = 97; p.route = 5;
            Check(Part(p, true) && !Part(p), "exact crop");
            p.width = 128; p.height = 34; p.route = 6;
            Check(Part(p) && !Part(p, true), "scaled crop");
            crop.X = 24;
            Check(!Part(p), "out of range crop");
            crop.X = 5;
            p.sourceHeight++;
            Check(!Part(p), "stale source");

            Check(GraphicsBridge.ValidPitch(79, 81, 320), "padded tail");
            Check(GraphicsBridge.ValidPitch(1440, 810, 5760), "tight");
            Check(!GraphicsBridge.ValidPitch(79, 81, 315), "short pitch");
            Check(!GraphicsBridge.ValidPitch(79, 81, uint.MaxValue), "overflowing pitch");
            Check(!GraphicsBridge.ValidPitch(1, 16384, 131072), "overlong span");
            Check(!GraphicsBridge.ValidPitch(int.MaxValue, -1, 0), "bad shape");

            // A failed call did not transfer ownership. A non-null sentinel
            // must never reach CoTaskMemFree. Abandoned S_OK is freed once.
            GraphicsBridge.DiscardRead(ref p, false);
            Check(p.pixels == IntPtr.Zero && p.route == 0, "clear unowned data");
            p.pixels = Marshal.AllocCoTaskMem(32);
            GraphicsBridge.DiscardRead(ref p, true);
            GraphicsBridge.DiscardRead(ref p, true);
            Check(p.pixels == IntPtr.Zero, "clear owned data");
            Console.WriteLine("PASS RCG contract checks x{0}", count);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }
}
