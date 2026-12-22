using System;
using System.IO;
using System.Runtime.InteropServices;

static partial class LocalBench
{
    const uint ActivePaths = 2, VirtualModeAware = 0x10, VirtualRefreshAware = 0x40;
    const uint PathSupportsVirtualMode = 8, PathBoostsRefresh = 0x10;
    const int InvalidParameter = 87, InsufficientBuffer = 122;
    const int CurrentSettings = -1;
    const uint DisplayFrequencyField = 0x00400000;

    static int MeasureDisplays(string directory)
    {
        Directory.CreateDirectory(directory);
        using (var csv = NewCsv(directory, "display-refresh.csv"))
        {
            Row(csv, "path", "query_flags", "query_status", "source_name_status", "enum_status", "enum_hz",
                "path_num", "path_den", "path_hz", "signal_num", "signal_den", "signal_hz", "boost_refresh");
            // Validate the SDK layouts before allowing the native APIs to write into the buffers.
            Require(Marshal.SizeOf<DisplayPath>() == 72 && Marshal.SizeOf<DisplayMode>() == 64 &&
                Marshal.SizeOf<DevMode>() == 220 && Marshal.SizeOf<SourceName>() == 84, "显示模式结构大小不符。");
            int status = InvalidParameter;
            uint usedFlags = ActivePaths;
            DisplayPath[] paths = null;
            DisplayMode[] modes = null;
            foreach (uint flags in new[] { ActivePaths | VirtualModeAware | VirtualRefreshAware,
                ActivePaths | VirtualModeAware, ActivePaths })
            {
                usedFlags = flags;
                status = GetPaths(flags, out paths, out modes);
                if (status != InvalidParameter)
                    break;
            }
            if (status != 0 || paths.Length == 0)
            {
                uint? primary = EnumFrequency(null, out string enumStatus);
                Row(csv, "primary_fallback", usedFlags, status, null, enumStatus, primary,
                    null, null, null, null, null, null, null);
                Console.WriteLine("活动显示路径不可用（状态 {0}）。默认源的当前模式 {1} Hz。", status, primary?.ToString(Invariant) ?? "未知");
                return 2;
            }

            bool complete = true;
            for (int index = 0; index < paths.Length; index++)
            {
                var path = paths[index];
                var name = new SourceName
                {
                    Type = 1,
                    Size = (uint)Marshal.SizeOf<SourceName>(),
                    Adapter = path.Source.Adapter,
                    Id = path.Source.Id
                };
                int nameStatus = DisplayConfigGetDeviceInfo(ref name);
                uint? enumHz = null;
                string enumResult = "无对应显示源";
                if (nameStatus == 0 && !string.IsNullOrEmpty(name.Name))
                    enumHz = EnumFrequency(name.Name, out enumResult);
                var signal = SignalRate(path, modes, usedFlags);
                Row(csv, index + 1, usedFlags, status, nameStatus, enumResult, enumHz,
                    path.Target.Refresh.Numerator, path.Target.Refresh.Denominator, path.Target.Refresh.Hz,
                    signal?.Numerator, signal?.Denominator, signal?.Hz, (path.Flags & PathBoostsRefresh) != 0 ? 1 : 0);
                Console.WriteLine("显示路径 {0}　当前模式 {1} Hz　路径 {2} Hz　目标信号 {3} Hz",
                    index + 1, enumHz?.ToString(Invariant) ?? "未知", path.Target.Refresh.Hz ?? "未知", signal?.Hz ?? "未知");
                complete &= enumHz.HasValue && path.Target.Refresh.Hz != null;
            }
            return complete ? 0 : 2;
        }
    }

    static int GetPaths(uint flags, out DisplayPath[] paths, out DisplayMode[] modes)
    {
        paths = null;
        modes = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int status = GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount);
            if (status != 0)
                return status;
            paths = new DisplayPath[pathCount];
            modes = new DisplayMode[modeCount];
            status = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (status == InsufficientBuffer)
                continue; // Topology changed between the size and data calls.
            if (status == 0)
            {
                Array.Resize(ref paths, checked((int)pathCount));
                Array.Resize(ref modes, checked((int)modeCount));
            }
            return status;
        }
        return InsufficientBuffer;
    }

    static uint? EnumFrequency(string name, out string status)
    {
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        if (!EnumDisplaySettings(name, CurrentSettings, ref mode))
        {
            status = "查询失败";
            return null;
        }
        if ((mode.Fields & DisplayFrequencyField) == 0 || mode.DisplayFrequency <= 1)
        {
            status = "驱动默认或未知";
            return null;
        }
        status = "成功";
        return mode.DisplayFrequency;
    }

    static Rational? SignalRate(DisplayPath path, DisplayMode[] modes, uint flags)
    {
        bool packed = (flags & VirtualModeAware) != 0 && (path.Flags & PathSupportsVirtualMode) != 0;
        uint index = packed ? path.Target.ModeIndex >> 16 : path.Target.ModeIndex;
        if (index == (packed ? 0xFFFFu : uint.MaxValue) || index >= modes.Length)
            return null;
        var mode = modes[index];
        if (mode.Type != 2 || mode.Id != path.Target.Id || mode.Adapter.Low != path.Target.Adapter.Low ||
            mode.Adapter.High != path.Target.Adapter.High)
            return null;
        return mode.Signal.Vertical;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Luid
    {
        internal uint Low;
        internal int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rational
    {
        internal uint Numerator, Denominator;
        internal string Hz => Numerator == 0 || Denominator == 0 ? null :
            ((double)Numerator / Denominator).ToString("F6", Invariant);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SourceInfo
    {
        internal Luid Adapter;
        internal uint Id, ModeIndex, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TargetInfo
    {
        internal Luid Adapter;
        internal uint Id, ModeIndex, OutputTechnology, Rotation, Scaling;
        internal Rational Refresh;
        internal uint ScanLineOrdering, Available, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayPath
    {
        internal SourceInfo Source;
        internal TargetInfo Target;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SignalInfo
    {
        internal ulong PixelRate;
        internal Rational Horizontal, Vertical;
        internal uint ActiveWidth, ActiveHeight, TotalWidth, TotalHeight, Standard, ScanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DisplayMode
    {
        internal uint Type, Id;
        internal Luid Adapter;
        // The target signal is the largest member of DISPLAYCONFIG_MODE_INFO's union.
        internal SignalInfo Signal;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SourceName
    {
        internal uint Type, Size;
        internal Luid Adapter;
        internal uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Device;
        internal ushort SpecVersion, DriverVersion, Size, DriverExtra;
        internal uint Fields;
        internal int PositionX, PositionY;
        internal uint DisplayOrientation, DisplayFixedOutput;
        internal short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string FormName;
        internal ushort LogPixels;
        internal uint BitsPerPixel, Width, Height, Flags, DisplayFrequency;
        internal uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
        ref uint modeCount, [Out] DisplayMode[] modes, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SourceName name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EnumDisplaySettings(string name, int index, ref DevMode mode);
}
