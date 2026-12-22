using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

// 原生关闭按 HWND 生效。授权和正在返回的原生调用各自保留引用。
sealed class CaptureLifetime
{
    sealed class Window
    {
        internal int Users;
        internal bool Used, Queued;
        internal TaskCompletionSource<bool> Closing, WatchDone;
        internal CancellationToken WatchToken;
    }

    sealed class Lease : IDisposable
    {
        readonly CaptureLifetime owner;
        readonly IntPtr handle;
        readonly bool watching;
        Window window;

        internal Lease(CaptureLifetime owner, IntPtr handle, Window window, bool watching)
        {
            this.owner = owner;
            this.handle = handle;
            this.window = window;
            this.watching = watching;
        }

        public void Dispose()
        {
            var active = Interlocked.Exchange(ref window, null);
            if (active != null)
                owner.Release(handle, active, watching);
        }
    }

    sealed class NativeCall : IDisposable
    {
        CaptureLifetime owner;

        internal NativeCall(CaptureLifetime owner) => this.owner = owner;

        public void Dispose()
        {
            var active = Interlocked.Exchange(ref owner, null);
            if (active == null)
                return;
            lock (active.windows)
                active.nativeCalls--;
        }
    }

    readonly Dictionary<IntPtr, Window> windows = new Dictionary<IntPtr, Window>();
    readonly Action<IntPtr> close;
    readonly Action<Action> schedule;
    int nativeCalls;
    bool stopping;

    internal CaptureLifetime(Action<IntPtr> close, Action<Action> schedule)
    {
        this.close = close;
        this.schedule = schedule;
    }

    internal bool Stopping => Volatile.Read(ref stopping);

    // 退出需要排除两份 DLL 的调用，包括尚未返回的回调和已经开始的按窗关闭。
    internal IDisposable TryEnterNative()
    {
        lock (windows)
        {
            if (stopping)
                return null;
            var call = new NativeCall(this);
            nativeCalls++;
            return call;
        }
    }

    internal IDisposable EnterNative() => TryEnterNative() ??
        throw new CaptureUnavailable("采集组件正在退出。");

    // 只有首次退出且原生侧空闲时，调用者才可以执行终止接口。
    internal bool TryBeginShutdown()
    {
        lock (windows)
        {
            if (stopping)
                return false;
            Volatile.Write(ref stopping, true);
            return nativeCalls == 0;
        }
    }

    // 只在 windows 锁内调用。
    Window GetWindow(IntPtr handle)
    {
        if (!windows.TryGetValue(handle, out var window))
            windows.Add(handle, window = new Window());
        return window;
    }

    internal IDisposable Retain(IntPtr handle)
    {
        lock (windows)
        {
            var window = GetWindow(handle);
            window.Users++;
            return new Lease(this, handle, window, false);
        }
    }

    internal IDisposable Enter(IntPtr handle, CancellationToken token, out bool waited, int watchMilliseconds = 0)
    {
        if (handle == IntPtr.Zero)
            throw new ArgumentException("采集需要具体窗口。", nameof(handle));
        waited = false;
        bool watching = watchMilliseconds > 0;
        Stopwatch wait = null;
        while (true)
        {
            Task blocked;
            lock (windows)
            {
                token.ThrowIfCancellationRequested();
                var window = GetWindow(handle);
                blocked = window.Closing?.Task;
                if (blocked == null && watching && window.WatchDone != null)
                {
                    if (!window.WatchToken.IsCancellationRequested)
                        throw new CaptureUnavailable("已有任务正在观察同一窗口，请先停止该任务。");
                    blocked = window.WatchDone.Task;
                }
                if (blocked == null)
                {
                    if (watching)
                    {
                        window.WatchDone = Signal();
                        window.WatchToken = token;
                    }
                    window.Users++;
                    window.Used = true;
                    return new Lease(this, handle, window, watching);
                }
            }

            // 只有同一窗口已经进入原生关闭，或上一条已取消的观察尚未返回，才会等待。
            waited = true;
            if (watching && wait == null)
                wait = Stopwatch.StartNew();
            int timeout = watching ? (int)Math.Max(0, watchMilliseconds - wait.ElapsedMilliseconds) : Timeout.Infinite;
            if (!blocked.Wait(timeout, token))
                return null;
        }
    }

    static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    void Release(IntPtr handle, Window window, bool watching)
    {
        TaskCompletionSource<bool> watchDone = null;
        bool queue = false;
        lock (windows)
        {
            if (watching)
            {
                watchDone = window.WatchDone;
                window.WatchDone = null;
                window.WatchToken = default;
            }
            if (--window.Users == 0 && !window.Queued && window.Closing == null)
            {
                if (window.Used)
                    queue = window.Queued = true;
                else
                    windows.Remove(handle);
            }
        }
        watchDone?.SetResult(true);
        if (queue)
            schedule(() => CloseIfIdle(handle, window));
    }

    void CloseIfIdle(IntPtr handle, Window window)
    {
        TaskCompletionSource<bool> closed;
        lock (windows)
        {
            window.Queued = false;
            if (window.Users != 0)
                return;
            window.Used = false;
            closed = window.Closing = Signal();
        }

        try
        {
            close(handle);
        }
        finally
        {
            lock (windows)
            {
                window.Closing = null;
                if (window.Users == 0)
                    windows.Remove(handle);
            }
            closed.SetResult(true);
        }
    }
}
