using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

enum ControlLeasePhase
{
    WaitingForTarget, WaitingForRelease, Countdown, Active, Stopped
}

enum ControlLeaseStop
{
    None, AuthorizationRevoked, Cancelled, Disposed, TargetUnavailable, DesktopUnavailable,
    ManualSwitchRequired, ForegroundLost, TargetInactive, UserInput, WaitExpired, LeaseExpired, ObservationGap
}

readonly struct ControlLeaseStatus
{
    internal readonly ControlLeasePhase Phase;
    internal readonly int RemainingMilliseconds;
    internal readonly ControlLeaseStop Reason;

    internal ControlLeaseStatus(ControlLeasePhase phase, int remaining, ControlLeaseStop reason = ControlLeaseStop.None)
    {
        Phase = phase;
        RemainingMilliseconds = remaining;
        Reason = reason;
    }
}

enum ControlLeaseWindow
{
    DesktopUnavailable, TargetUnavailable, NoForeground, OtherWindow, TargetInactive, TargetActive
}

readonly struct ControlLeaseObservation
{
    internal readonly ulong Time;
    internal readonly ControlLeaseWindow Window;
    internal readonly uint LastInput;
    internal readonly bool InputBusy;

    internal ControlLeaseObservation(ulong time, ControlLeaseWindow window, uint lastInput = 0, bool inputBusy = false)
    {
        Time = time;
        Window = window;
        LastInput = lastInput;
        InputBusy = inputBusy;
    }
}

interface IControlLeaseSource : IDisposable
{
    ControlLeaseObservation Read();
}

sealed class ControlLease : IDisposable
{
    internal const int WaitMilliseconds = 15000, CountdownMilliseconds = 1200, LeaseMilliseconds = 8000;
    internal const int PollMilliseconds = 50, MaximumGapMilliseconds = 350, SwitchInputMilliseconds = 500;
    const string ReservationName = @"Local\RCEasyControl.ControlLease.v1";

    readonly object gate = new object();
    readonly Target target;
    readonly EventWaitHandle reservation;
    readonly IControlLeaseSource source;
    readonly CancellationToken authorization, operation;
    readonly TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<ControlLeaseStop> ended = new TaskCompletionSource<ControlLeaseStop>(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Timer timer;
    ControlLeaseStatus status;
    ulong began, lastSample, quietSince, activeSince;
    uint initialInput, lastInput;
    bool initialized, disposed;

    ControlLease(Target target, EventWaitHandle reservation, IControlLeaseSource source,
        CancellationToken authorization, CancellationToken operation, bool monitor)
    {
        this.target = target;
        this.reservation = reservation;
        this.source = source;
        this.authorization = authorization;
        this.operation = operation;
        if (monitor)
            timer = new Timer(Tick, null, Timeout.Infinite, Timeout.Infinite);
    }

    // 只从本地用户主动确认的入口调用。使用同一 Session 的窗口和撤销令牌。
    internal static bool TryBegin(Session scope, CancellationToken operation, out ControlLease lease)
    {
        if (scope == null)
            throw new ArgumentNullException(nameof(scope));
        return TryBegin(scope.Target, scope.Token, operation, ReservationName, t => new ControlLeaseWindows(t), true, out lease);
    }

    // 测试可使用独立的会话对象名称和手动采样。
    internal static bool TryBegin(Target target, CancellationToken authorization, CancellationToken operation,
        string reservationName, Func<Target, IControlLeaseSource> open, bool monitor, out ControlLease lease)
    {
        if (target == null || target.H == IntPtr.Zero || target.Pid <= 0 || target.Start <= 0)
            throw new ArgumentException("需要有效的已授权窗口。", nameof(target));
        lease = null;
        var reservation = new EventWaitHandle(false, EventResetMode.ManualReset, reservationName, out bool created);
        if (!created)
        {
            reservation.Dispose();
            return false;
        }

        IControlLeaseSource source = null;
        ControlLease pending = null;
        try
        {
            var identity = new Target { H = target.H, Pid = target.Pid, Start = target.Start };
            source = open(identity);
            pending = new ControlLease(identity, reservation, source, authorization, operation, monitor);
            pending.Tick(null);
            lease = pending;
            return true;
        }
        catch
        {
            if (pending != null)
                pending.Dispose();
            else
            {
                try
                {
                    source?.Dispose();
                }
                finally { reservation.Dispose(); }
            }
            throw;
        }
    }

    internal Task<bool> Ready => ready.Task;
    internal Task<ControlLeaseStop> Ended => ended.Task;

    internal ControlLeaseStatus Status
    {
        get
        {
            lock (gate)
                return status;
        }
    }

    // 状态仅供显示。每次投递前都要在同一执行线程上重新核对。
    internal bool TryUse(Target expected)
    {
        lock (gate)
        {
            if (status.Phase != ControlLeasePhase.Active)
                return false;
            if (expected == null || expected.H != target.H || expected.Pid != target.Pid || expected.Start != target.Start)
            {
                Stop(ControlLeaseStop.TargetUnavailable);
                return false;
            }
            RefreshLocked();
            return status.Phase == ControlLeasePhase.Active;
        }
    }

    internal void Refresh()
    {
        lock (gate)
            RefreshLocked();
    }

    void Tick(object unused)
    {
        lock (gate)
        {
            RefreshLocked();
            if (status.Phase != ControlLeasePhase.Stopped)
                timer?.Change(PollMilliseconds, Timeout.Infinite);
        }
    }

    bool CheckCancellation()
    {
        if (authorization.IsCancellationRequested)
            Stop(ControlLeaseStop.AuthorizationRevoked);
        else if (operation.IsCancellationRequested)
            Stop(ControlLeaseStop.Cancelled);
        return status.Phase == ControlLeasePhase.Stopped;
    }

    void RefreshLocked()
    {
        if (status.Phase == ControlLeasePhase.Stopped || CheckCancellation())
            return;

        ControlLeaseObservation sample;
        try
        {
            sample = source.Read();
        }
        catch (Exception e) when (e is Win32Exception || e is UnauthorizedAccessException ||
            e is DllNotFoundException || e is EntryPointNotFoundException)
        {
            Stop(ControlLeaseStop.DesktopUnavailable);
            return;
        }
        if (CheckCancellation())
            return;
        if (sample.Window == ControlLeaseWindow.DesktopUnavailable)
        {
            Stop(ControlLeaseStop.DesktopUnavailable);
            return;
        }
        if (sample.Window == ControlLeaseWindow.TargetUnavailable)
        {
            Stop(ControlLeaseStop.TargetUnavailable);
            return;
        }

        ulong now = sample.Time;
        if (!initialized)
        {
            // 初始样本必须看到另一个前台窗口，已有前台状态不能充当本次切换。
            if (sample.Window != ControlLeaseWindow.OtherWindow)
            {
                Stop(ControlLeaseStop.ManualSwitchRequired);
                return;
            }
            initialized = true;
            began = lastSample = now;
            initialInput = lastInput = sample.LastInput;
            status = new ControlLeaseStatus(ControlLeasePhase.WaitingForTarget, WaitMilliseconds);
            return;
        }
        if (now < lastSample || now - lastSample > MaximumGapMilliseconds)
        {
            Stop(ControlLeaseStop.ObservationGap);
            return;
        }
        lastSample = now;

        if (status.Phase == ControlLeasePhase.Active)
        {
            if (now - activeSince >= LeaseMilliseconds)
                Stop(ControlLeaseStop.LeaseExpired);
            else if (RequireForeground(sample) && (sample.InputBusy || sample.LastInput != lastInput))
                Stop(ControlLeaseStop.UserInput);
            else if (status.Phase == ControlLeasePhase.Active)
                status = new ControlLeaseStatus(ControlLeasePhase.Active, LeaseMilliseconds - (int)(now - activeSince));
            return;
        }

        ulong waiting = now - began;
        if (waiting >= WaitMilliseconds)
        {
            Stop(ControlLeaseStop.WaitExpired);
            return;
        }

        if (status.Phase == ControlLeasePhase.WaitingForTarget)
        {
            if (sample.Window == ControlLeaseWindow.NoForeground || sample.Window == ControlLeaseWindow.OtherWindow)
            {
                status = new ControlLeaseStatus(ControlLeasePhase.WaitingForTarget, WaitMilliseconds - (int)waiting);
                return;
            }
            // LASTINPUTINFO 使用 32 位系统计时。差值按无符号回绕计算。
            uint inputAge = unchecked((uint)now - sample.LastInput);
            if (sample.LastInput == initialInput || inputAge >= waiting || inputAge > SwitchInputMilliseconds)
            {
                Stop(ControlLeaseStop.ManualSwitchRequired);
                return;
            }
            quietSince = now;
        }

        if (!RequireForeground(sample))
            return;
        bool changed = sample.LastInput != lastInput;
        lastInput = sample.LastInput;
        if (sample.InputBusy)
        {
            status = new ControlLeaseStatus(ControlLeasePhase.WaitingForRelease, CountdownMilliseconds);
            return;
        }
        if (changed || status.Phase == ControlLeasePhase.WaitingForRelease)
            quietSince = now;
        ulong quiet = now - quietSince;
        if (quiet < CountdownMilliseconds)
        {
            status = new ControlLeaseStatus(ControlLeasePhase.Countdown, CountdownMilliseconds - (int)quiet);
            return;
        }
        activeSince = now;
        status = new ControlLeaseStatus(ControlLeasePhase.Active, LeaseMilliseconds);
        ready.TrySetResult(true);
    }

    bool RequireForeground(ControlLeaseObservation sample)
    {
        if (sample.Window == ControlLeaseWindow.TargetActive)
            return true;
        Stop(sample.Window == ControlLeaseWindow.TargetInactive ? ControlLeaseStop.TargetInactive : ControlLeaseStop.ForegroundLost);
        return false;
    }

    void Stop(ControlLeaseStop reason)
    {
        if (status.Phase == ControlLeasePhase.Stopped)
            return;
        status = new ControlLeaseStatus(ControlLeasePhase.Stopped, 0, reason);
        timer?.Change(Timeout.Infinite, Timeout.Infinite);
        ended.TrySetResult(reason);
        ready.TrySetResult(false);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            Stop(ControlLeaseStop.Disposed);
            timer?.Dispose();
            try
            {
                source.Dispose();
            }
            finally { reservation.Dispose(); }
        }
    }
}

sealed class ControlLeaseWindows : IControlLeaseSource
{
    const uint SynchronizeAndQueryLimited = 0x00101000, WaitTimeout = 258;
    const uint DesktopReceivesInput = 6, CurrentSession = uint.MaxValue;
    const int ConnectState = 8, ConnectedAndActive = 0;
    const uint GuiMenuOrMove = 0x1E;

    readonly Target target;
    readonly uint thread;
    readonly SafeWaitHandle process;

    internal ControlLeaseWindows(Target target)
    {
        this.target = target;
        thread = Native.GetWindowThreadProcessId(target.H, out int pid);
        if (thread == 0 || pid != target.Pid)
            return;
        var handle = OpenProcess(SynchronizeAndQueryLimited, false, (uint)pid);
        if (!handle.IsInvalid && GetProcessTimes(handle, out long created, out _, out _, out _) &&
            DateTime.FromFileTimeUtc(created).Ticks == target.Start)
            process = handle;
        else
            handle.Dispose();
    }

    internal bool IsTargetAvailable() => process != null && WaitForSingleObject(process, 0) == WaitTimeout &&
        Native.GetWindowThreadProcessId(target.H, out int pid) == thread && pid == target.Pid &&
        Native.GetAncestor(target.H, 2) == target.H && Native.IsWindowVisible(target.H) && IsWindowEnabled(target.H) &&
        !Native.IsIconic(target.H) && !Native.Cloaked(target.H);

    public ControlLeaseObservation Read()
    {
        if (!IsInputDesktop() || !IsSessionActive())
            return new ControlLeaseObservation(GetTickCount64(), ControlLeaseWindow.DesktopUnavailable);
        if (!IsTargetAvailable())
            return new ControlLeaseObservation(GetTickCount64(), ControlLeaseWindow.TargetUnavailable);

        var before = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref before))
            return new ControlLeaseObservation(GetTickCount64(), ControlLeaseWindow.DesktopUnavailable);

        IntPtr foreground = Native.GetForegroundWindow();
        bool held = foreground == target.H && AnyKeyOrButtonDown();
        var window = Classify(foreground);
        if (window == ControlLeaseWindow.TargetActive && !IsTargetAvailable())
            window = ControlLeaseWindow.TargetUnavailable;
        var after = new LastInputInfo { Size = before.Size };
        if (!GetLastInputInfo(ref after) || !IsInputDesktop())
            return new ControlLeaseObservation(GetTickCount64(), ControlLeaseWindow.DesktopUnavailable);
        if (Native.GetForegroundWindow() != foreground)
            window = ControlLeaseWindow.NoForeground;
        return new ControlLeaseObservation(GetTickCount64(), window, after.Tick, held || before.Tick != after.Tick);
    }

    ControlLeaseWindow Classify(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero)
            return ControlLeaseWindow.NoForeground;
        if (foreground != target.H)
            return ControlLeaseWindow.OtherWindow;
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref info) && info.Active == target.H && info.Focus != IntPtr.Zero &&
            Native.Owns(target, info.Focus) && (info.Flags & GuiMenuOrMove) == 0
            ? ControlLeaseWindow.TargetActive : ControlLeaseWindow.TargetInactive;
    }

    static bool AnyKeyOrButtonDown()
    {
        // 只聚合当前按下状态，不读取低位、不保存键号、不接收键盘或鼠标消息。
        for (int key = 1; key < 255; key++)
            if ((Native.GetAsyncKeyState(key) & 0x8000) != 0)
                return true;
        return false;
    }

    static bool IsSessionActive()
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, ConnectState, out IntPtr buffer, out uint bytes))
            return false;
        try
        {
            return buffer != IntPtr.Zero && bytes >= sizeof(int) && Marshal.ReadInt32(buffer) == ConnectedAndActive;
        }
        finally { WTSFreeMemory(buffer); }
    }

    static bool IsInputDesktop()
    {
        IntPtr current = GetThreadDesktop(GetCurrentThreadId());
        return current != IntPtr.Zero && GetUserObjectInformation(current, DesktopReceivesInput,
            out int receivesInput, sizeof(int), out _) && receivesInput != 0;
    }

    public void Dispose() => process?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    struct LastInputInfo
    {
        internal uint Size, Tick;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GuiThreadInfo
    {
        internal uint Size, Flags;
        internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal int Left, Top, Right, Bottom;
    }

    [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern SafeWaitHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeWaitHandle handle, out long created, out long exited, out long kernel, out long user);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInputInfo input);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")] static extern bool GetUserObjectInformation(IntPtr obj, uint index, out int value, uint bytes, out uint needed);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)] static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int infoClass, out IntPtr buffer, out uint bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
}
