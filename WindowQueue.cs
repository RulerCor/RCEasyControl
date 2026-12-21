using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

// Independent windows can progress together. One local run owns a particular HWND
// until it finishes or is cancelled, including the time spent in a confirmation sheet.
static class WindowQueue
{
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
    internal static async Task<IDisposable> Enter(Target target, Action<string> phase, CancellationToken ct)
    {
        var key = target.H;
        Entry item;
        bool occupied;
        lock (all)
        {
            if (!all.TryGetValue(key, out item))
                all.Add(key, item = new Entry());
            occupied = item.users++ > 0;
        }
        try
        {
            if (occupied)
                phase?.Invoke("等待同一窗口中的任务结束");
            await item.mutex.WaitAsync(ct).ConfigureAwait(false);
            return new Lease(key, item);
        }
        catch { Release(key, item); throw; }
    }
}
