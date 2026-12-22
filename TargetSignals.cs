using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

// One optional notification source for one authorized, control-only wait.
sealed class TargetSignals : IDisposable
{
    const uint NameChange = 0x800C, ValueChange = 0x800E;
    const uint SynchronizeAndQuery = 0x00101000;
    const uint QueueActivity = 0x04FF, RemoveMessage = 1;
    const uint InputAvailable = 4, WaitTimeout = 258, Quit = 0x0012;
    const int MinWakeDelay = 75, WindowCheckInterval = 500;

    readonly Target target;
    readonly CancellationToken cancel;
    readonly object gate = new object();
    // WaitAsync uses the managed semaphore. No semaphore wait handle is created.
    readonly SemaphoreSlim pulse = new SemaphoreSlim(0, 1);
    readonly TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    ManualResetEvent shutdown;
    bool started;
    volatile bool stopped, listening;
    uint targetThread;
    // One waiter and one hook thread per operation. Keep at most one hint
    // between scans, including one arriving as a timed wait expires.
    int armed = 1;
    long lastHint = -1;

    internal TargetSignals(Target target, CancellationToken cancel)
    {
        this.target = target;
        this.cancel = cancel;
    }

    internal static bool Enabled => !string.Equals(Environment.GetEnvironmentVariable("RCEASYCONTROL_WAIT"), "poll", StringComparison.OrdinalIgnoreCase);
    internal bool Listening => listening;
    internal Task Completion => completion.Task;

    internal Task WaitAsync(int milliseconds)
    {
        cancel.ThrowIfCancellationRequested();
        EnsureStarted();
        return stopped ? Task.Delay(milliseconds, cancel) : WaitForHint(milliseconds);
    }

    void EnsureStarted()
    {
        lock (gate)
        {
            if (started || stopped)
                return;
            started = true;
            try
            {
                new Thread(Pump) { IsBackground = true, Name = "RCEasyControl window notifications" }.Start();
            }
            catch (Exception e) when (e is ThreadStateException || e is OutOfMemoryException || e is SecurityException)
            {
                stopped = true;
                completion.TrySetResult(true);
            }
        }
    }

    // Throttle consecutive wakeups, not the first useful change. Never
    // postpone a polling deadline to satisfy the notification cooldown.
    internal static int Cooldown(long previous, long started, long now, int timeout)
    {
        if (previous < 0 || timeout <= 0)
            return 0;
        double ms = 1000d / Stopwatch.Frequency;
        double gap = MinWakeDelay - (now - previous) * ms;
        double left = timeout - (now - started) * ms;
        return (int)Math.Ceiling(Math.Max(0, Math.Min(gap, left)));
    }
    async Task WaitForHint(int milliseconds)
    {
        long start = Stopwatch.GetTimestamp();
        if (!await pulse.WaitAsync(milliseconds, cancel).ConfigureAwait(false))
            return;
        int pause = Cooldown(lastHint, start, Stopwatch.GetTimestamp(), milliseconds);
        if (pause > 0)
            await Task.Delay(pause, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        lastHint = Stopwatch.GetTimestamp();
        Volatile.Write(ref armed, 1);
    }

    void Pump()
    {
        try
        {
            if (stopped || cancel.IsCancellationRequested)
                return;
            using (var exit = new ManualResetEvent(false))
            using (cancel.Register(Dispose))
            {
                lock (gate)
                {
                    if (stopped)
                        return;
                    shutdown = exit;
                }
                try
                {
                    Listen(exit);
                }
                finally
                {
                    lock (gate)
                    {
                        stopped = true;
                        shutdown = null;
                    }
                }
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException || e is DllNotFoundException ||
            e is OutOfMemoryException || e is SecurityException || e is ObjectDisposedException)
        {
            // Notifications are optional. The owning wait continues with its timer.
        }
        finally
        {
            stopped = true;
            completion.TrySetResult(true);
        }
    }

    void Listen(ManualResetEvent exit)
    {
        if (cancel.IsCancellationRequested || target.Pid <= 0 || target.H == IntPtr.Zero)
            return;
        try
        {
            target.Check();
        }
        catch { return; }
        targetThread = Native.GetWindowThreadProcessId(target.H, out int pid);
        if (targetThread == 0 || pid != target.Pid)
            return;

        // The held process handle pins the process identity and wakes the worker on exit.
        IntPtr process = OpenProcess(SynchronizeAndQuery, false, (uint)pid);
        if (process == IntPtr.Zero)
            return;
        IntPtr name = IntPtr.Zero, value = IntPtr.Zero;
        WinEvent callback = OnEvent;
        try
        {
            if (!GetProcessTimes(process, out long created, out _, out _, out _) ||
                DateTime.FromFileTimeUtc(created).Ticks != target.Start || stopped || cancel.IsCancellationRequested || !RootIsAlive())
                return;
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            name = SetWinEventHook(NameChange, NameChange, IntPtr.Zero, callback, (uint)pid, targetThread, 2);
            if (name == IntPtr.Zero || stopped || cancel.IsCancellationRequested)
                return;
            value = SetWinEventHook(ValueChange, ValueChange, IntPtr.Zero, callback, (uint)pid, targetThread, 2);
            if (value == IntPtr.Zero || stopped || cancel.IsCancellationRequested)
                return;
            listening = true;
            var handles = new[] { exit.SafeWaitHandle.DangerousGetHandle(), process };
            while (!stopped && !cancel.IsCancellationRequested && RootIsAlive())
            {
                uint result = MsgWaitForMultipleObjectsEx(2, handles, WindowCheckInterval, QueueActivity, InputAvailable);
                if (result == WaitTimeout)
                    continue;
                if (result != 2)
                    break;
                // The hook thread owns no windows or input and never examines message payloads.
                if (PeekMessage(out Message message, IntPtr.Zero, 0, 0, RemoveMessage))
                {
                    if (message.Id == Quit)
                        break;
                    DispatchMessage(ref message);
                }
            }
        }
        finally
        {
            if (value != IntPtr.Zero)
                UnhookWinEvent(value);
            if (name != IntPtr.Zero)
                UnhookWinEvent(name);
            listening = false;
            CloseHandle(process);
            GC.KeepAlive(callback);
        }
    }

    bool RootIsAlive() => Native.GetWindowThreadProcessId(target.H, out int pid) == targetThread &&
        pid == target.Pid && Native.GetAncestor(target.H, 2) == target.H &&
        Native.IsWindowVisible(target.H) && !Native.IsIconic(target.H);

    void OnEvent(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint eventThread, uint time)
    {
        if (!listening || stopped || cancel.IsCancellationRequested || Volatile.Read(ref armed) == 0 ||
            (kind != NameChange && kind != ValueChange) || window == IntPtr.Zero || (objectId != 0 && objectId != -4) ||
            eventThread != targetThread || Native.GetWindowThreadProcessId(window, out int pid) != targetThread ||
            pid != target.Pid || Native.GetAncestor(window, 2) != target.H || !Native.Owns(target, window))
            return;
        if (Interlocked.Exchange(ref armed, 0) == 1 && pulse.CurrentCount == 0)
            pulse.Release();
    }

    public void Dispose()
    {
        lock (gate)
        {
            stopped = true;
            shutdown?.Set();
            if (!started)
                completion.TrySetResult(true);
        }
    }

    delegate void WinEvent(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint eventThread, uint time);
    [StructLayout(LayoutKind.Sequential)]
    struct Message
    {
        internal IntPtr Window;
        internal uint Id;
        internal UIntPtr WParam;
        internal IntPtr LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Reserved;
    }
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEvent callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint timeout, uint mask, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint desiredAccess, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}
