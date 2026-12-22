using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;
[assembly: System.Reflection.AssemblyTitle("RCEasyControl")]
[assembly: System.Reflection.AssemblyProduct("RCEasyControl")]
[assembly: System.Reflection.AssemblyCompany("RulerCor")]
[assembly: System.Reflection.AssemblyVersion("1.3.2.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.3.2.0")]

static class Entry
{
    [DllImport("kernel32.dll")] static extern bool SetDefaultDllDirectories(uint flags);
    [STAThread]
    public static int Main(string[] args)
    {
        AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false);
        AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        SetDefaultDllDirectories(0x00000800 | 0x00000200);
        if (args.Length == 1 && args[0] == "--streaming-worker")
            return StreamingWorker.Run(VoicePack.DirectoryPath);
        try
        {
            return Run(args);
        }
        finally { GraphicsBridge.Shutdown(); }
    }

    static int Run(string[] args)
    {
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Length == 1 && args[0] == "--practice")
        {
            Demo.Fixture();
            return 0;
        }
        if (args.Length == 1 && args[0] == "--mcp")
        {
            using (var host = new DesktopHost())
                new Mcp(host).Serve();
            return 0;
        }
        if (args.Length != 0)
            return 2;
        var app = new Application();
        TraceBook.Start(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RCEasyControl", "Logs"));
        app.Exit += (_, __) => { TraceBook.Mark(TraceEvent.Exit); TraceBook.Stop(); };
        using var tray = PanelUI.InstallTray(app);
        var panel = new PanelUI(false);
        app.MainWindow = panel.W;
        app.DispatcherUnhandledException += (s, e) =>
        {
            e.Handled = true;
            TraceBook.Mark(TraceEvent.UiError, failure: e.Exception);
            (tray?.Primary as PanelUI ?? panel).Recover("界面操作未完成，请检查窗口后再试。");
        };
        return app.Run(panel.W);
    }
}

// An idle stdio connection doesn't enumerate windows or start the WPF renderer.
sealed class DesktopHost : IWindowHost, IDisposable
{
    readonly object gate = new object();
    TaskCompletionSource<PanelUI> ready;
    Thread worker;
    volatile PanelUI visible;
    bool closing;
    public Session Current => visible?.Shared;
    Task<PanelUI> Open()
    {
        lock (gate)
        {
            if (closing)
                throw new OperationCanceledException();
            if (ready != null)
                return ready.Task;
            ready = new TaskCompletionSource<PanelUI>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker = new Thread(() =>
            {
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var panel = new PanelUI(true);
                    app.MainWindow = panel.W;
                    app.DispatcherUnhandledException += (s, e) => { e.Handled = true; panel.Recover("共享已中断。"); };
                    visible = panel;
                    ready.TrySetResult(panel);
                    app.Run();
                }
                catch (Exception) { ready.TrySetException(new InvalidOperationException("无法打开窗口授权面板。")); }
                finally { visible = null; }
            })
            {
                IsBackground = true,
                Name = "RCEasyControl surface"
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            return ready.Task;
        }
    }
    public async Task<Session> Grant(CancellationToken ct)
    {
        var ui = await Open().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return await ui.W.Dispatcher.InvokeAsync(() => ui.Request(ct)).Task.Unwrap().ConfigureAwait(false);
    }
    public Task<bool> Review(Session scope, Review action, CancellationToken ct)
    {
        var ui = visible;
        if (ui == null || Current != scope)
            return Task.FromResult(false);
        return ui.W.Dispatcher.InvokeAsync(() => ui.Confirm(scope, action, ct)).Task.Unwrap();
    }
    public void Report(Session scope, Frame frame, string message)
    {
        var ui = visible;
        if (ui == null)
            return;
        ui.W.Dispatcher.BeginInvoke((Action)(() => { if (ui.Shared == scope && scope.Active) ui.Report(frame, message); }));
    }
    public void Stop()
    {
        var ui = visible;
        if (ui == null)
            return;
        var scope = ui.Shared;
        scope?.End();
        ui.W.Dispatcher.BeginInvoke((Action)(() => { if (ui.Shared == scope) ui.Stop("已停止共享"); }));
    }
    public void Dispose()
    {
        lock (gate)
        {
            closing = true;
        }
        Stop();
        var ui = visible;
        if (ui != null)
            ui.W.Dispatcher.BeginInvoke((Action)(() => { ui.AllowClose = true; Application.Current.Shutdown(); }));
        if (worker != null)
            worker.Join(1500);
    }
}
