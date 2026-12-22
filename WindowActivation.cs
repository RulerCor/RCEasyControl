using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// Ordinary app windows only. Hidden tray windows, background-only instructions,
// UIA probes, tentative speech, guide mode and previews never enter this path.
internal static class WindowActivation
{
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint relationship);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr hwnd, int index);

    static bool Ordinary(Target item) =>
        TargetResolver.Eligible(item) && Native.IsWindowVisible(item.H) &&
        Native.GetAncestor(item.H, 2) == item.H && GetWindow(item.H, 4) == IntPtr.Zero &&
        (GetWindowLong(item.H, -20) & (0x80 | 0x08000000)) == 0 &&
        !Native.Cloaked(item.H) && IsWindowEnabled(item.H) && !IsHungAppWindow(item.H);

    internal static Target[] Minimized(string name)
    {
        if (!TargetResolver.RecognizedApp(name)) return Array.Empty<Target>();
        return Native.List(0, true).Where(t => TargetResolver.SameApplication(name, t.Exe) && Ordinary(t)).ToArray();
    }

    static bool Matches(Target item, string name, bool iconic)
    {
        return TargetResolver.RecognizedApp(name) && item != null &&
            TargetResolver.SameApplication(item.Exe, name) && Matches(item, iconic);
    }

    static bool Matches(Target item, bool iconic)
    {
        try
        {
            if (!Ordinary(item) ||
                Native.GetWindowThreadProcessId(item.H, out int pid) == 0 || pid != item.Pid ||
                Native.IsIconic(item.H) != iconic) return false;
            using var process = Process.GetProcessById(pid);
            if (!TargetResolver.SameSpelling(item.Exe, process.ProcessName) || Native.Start(pid) != item.Start) return false;
            PilotPointer.CheckProcess(item);
            return true;
        }
        catch { return false; }
    }

    // The only dispatch here is SW_SHOWNOACTIVATE. Wait for the same HWND and
    // process to become available. A timeout never triggers a second attempt.
    internal static async Task<Target> Restore(Target item, string name, CancellationToken token)
    {
        if (token.IsCancellationRequested || !Matches(item, name, true)) return null;
        TraceBook.Mark(TraceEvent.RestoreRequest);
        if (token.IsCancellationRequested || !ShowWindowAsync(item.H, 4)) return null;
        var clock = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            if (!Native.IsIconic(item.H) && Matches(item, name, false))
            {
                TraceBook.Mark(TraceEvent.TargetRestored);
                return item;
            }
            if (!Native.IsWindowVisible(item.H) || Native.GetWindowThreadProcessId(item.H, out var pid) == 0 ||
                pid != item.Pid) break;
            await Task.Delay(18,token).ConfigureAwait(false);
        }
        while (clock.ElapsedMilliseconds < 720);
        TraceBook.Mark(TraceEvent.RestoreTimeout);
        return null;
    }

    internal static async Task<bool> Activate(Target item, string name, CancellationToken token)
    {
        if (token.IsCancellationRequested || !Named(item, name)) return false;
        using var source = OpenForeground(item);
        var original = source.Read();
        if (ForegroundTurn.Observe(original) != ForegroundTurnStatus.Ready) return false;
        using var reservation = await ForegroundTurn.ReserveAsync(token).ConfigureAwait(false);
        return await ForegroundTurn.PrepareAsync(source, original, reservation, token).ConfigureAwait(false) == ForegroundTurnStatus.Ready;
    }

    internal static async Task<bool> ActivateReserved(Target item, string name, ForegroundReservation reservation, CancellationToken token)
    {
        if (token.IsCancellationRequested || reservation?.IsHeld != true || !Named(item, name)) return false;
        using var source = OpenForeground(item);
        var original = source.Read();
        if (ForegroundTurn.Observe(original) != ForegroundTurnStatus.Ready) return false;
        return await ForegroundTurn.PrepareAsync(source, original, reservation, token).ConfigureAwait(false) == ForegroundTurnStatus.Ready;
    }

    static bool Named(Target item, string name) => item != null && TargetResolver.RecognizedApp(name) &&
        TargetResolver.SameApplication(item.Exe, name);

    internal static IForegroundTurnSource OpenForeground(Target item) => new ForegroundWindows(item);

    sealed class ForegroundWindows : IForegroundTurnSource
    {
        readonly Target target;
        readonly ControlLeaseWindows observation;

        internal ForegroundWindows(Target item)
        {
            target = new Target { H = item.H, Pid = item.Pid, Start = item.Start, Exe = item.Exe, Title = item.Title };
            observation = new ControlLeaseWindows(target);
        }

        public ForegroundSnapshot Read()
        {
            var sample = observation.Read();
            if (sample.Window == ControlLeaseWindow.DesktopUnavailable || sample.Window == ControlLeaseWindow.TargetUnavailable)
                return new ForegroundSnapshot(sample.Window);

            IntPtr foreground = Native.GetForegroundWindow();
            bool busy = sample.InputBusy;
            if (sample.Window == ControlLeaseWindow.OtherWindow)
            {
                // ControlLeaseWindows samples held inputs only when the target is active.
                for (int key = 1; key < 255 && !busy; key++)
                    busy = (Native.GetAsyncKeyState(key) & 0x8000) != 0;
                if (foreground == target.H)
                    return new ForegroundSnapshot(ControlLeaseWindow.NoForeground);
            }
            else if (foreground != target.H)
                return new ForegroundSnapshot(ControlLeaseWindow.NoForeground);

            return new ForegroundSnapshot(sample.Window, foreground, sample.LastInput, busy);
        }

        public ForegroundTurnStatus Request(ForegroundSnapshot before, CancellationToken token)
        {
            bool eligible = Matches(target, false);
            var status = SameObservation(before);
            if (status != ForegroundTurnStatus.Ready) return status;
            if (!eligible) return ForegroundTurnStatus.ActivationUnavailable;
            if (before.Window == ControlLeaseWindow.TargetActive) return ForegroundTurnStatus.Ready;
            token.ThrowIfCancellationRequested();
            if (SetForegroundWindow(target.H)) return ForegroundTurnStatus.Ready;
            status = SameObservation(before);
            return status == ForegroundTurnStatus.Ready ? ForegroundTurnStatus.ActivationDenied : status;
        }

        ForegroundTurnStatus SameObservation(ForegroundSnapshot before)
        {
            var current = Read();
            var status = ForegroundTurn.Observe(current);
            if (status != ForegroundTurnStatus.Ready) return status;
            if (current.LastInput != before.LastInput) return ForegroundTurnStatus.UserInput;
            return current.Foreground == before.Foreground && current.Window == before.Window
                ? ForegroundTurnStatus.Ready : ForegroundTurnStatus.ForegroundChanged;
        }

        public void Dispose() => observation.Dispose();
    }
}
