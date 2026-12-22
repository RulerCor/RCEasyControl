using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

// Independent windows can progress together. One local run owns a particular HWND
// until it finishes or is cancelled, including the time spent in a confirmation sheet.
static class WindowQueue
{
    internal const string Waiting = "正在等待此窗口上的其他任务结束。";
    sealed class Entry
    {
        internal readonly SemaphoreSlim mutex = new SemaphoreSlim(1, 1);
        internal int users;
    }
    sealed class Lease : IDisposable
    {
        readonly IntPtr key;
        Entry item;
        internal Lease(IntPtr key, Entry item)
        {
            this.key = key;
            this.item = item;
        }
        public void Dispose()
        {
            var active = Interlocked.Exchange(ref item, null);
            if (active == null)
                return;
            active.mutex.Release();
            Release(key, active);
        }
    }
    static readonly Dictionary<IntPtr, Entry> all = new Dictionary<IntPtr, Entry>();
    static void Release(IntPtr key, Entry entry)
    {
        lock (all)
        {
            if (--entry.users == 0)
            {
                all.Remove(key);
                entry.mutex.Dispose();
            }
        }
    }
    internal static Task<IDisposable> Enter(Target target, Action<string> phase, CancellationToken ct) =>
        Enter(target.H, phase, ct);

    internal static async Task<IDisposable> Enter(IntPtr key, Action<string> phase, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Entry item;
        Task admission;
        CancellationTokenSource notification = null;
        lock (all)
        {
            if (!all.TryGetValue(key, out item))
                all.Add(key, item = new Entry());
            if (item.users++ > 0 && phase != null)
                notification = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Reserve the position before reporting the wait. A slow status callback
            // must not let a later caller join ahead of this one.
            admission = item.mutex.WaitAsync(notification?.Token ?? ct);
        }
        try
        {
            if (notification != null)
            {
                try { phase(Waiting); }
                catch
                {
                    notification.Cancel();
                    // The lease may already have been handed over while reporting.
                    try
                    {
                        await admission.ConfigureAwait(false);
                        item.mutex.Release();
                    }
                    catch (OperationCanceledException) { }
                    throw;
                }
            }
            await admission.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                item.mutex.Release();
                ct.ThrowIfCancellationRequested();
            }
            return new Lease(key, item);
        }
        catch { Release(key, item); throw; }
        finally { notification?.Dispose(); }
    }
}
