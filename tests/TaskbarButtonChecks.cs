using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static TaskbarButtons;

internal static class TaskbarButtonChecks
{
    const string Weixin = @"Appid: C:\Program Files\Tencent\Weixin\Weixin.exe";
    const string Work = @"Appid: C:\Program Files (x86)\WXWork\WXWork.exe";
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    static int assertions;

    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--desktop")
                PrivateDesktop();
            else
            {
                Check(args.Length == 0, "unknown test arguments");
                LabelsAndSurfaces();
                Dispatch().GetAwaiter().GetResult();
            }
            Console.WriteLine("TaskbarButtonChecks passed (" + assertions + " assertions).");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void LabelsAndSurfaces()
    {
        var wechat = new Button(Surface.ModernTask, "WeChat - 1 running window", Weixin);
        var wecom = new Button(Surface.ModernTask, "企业微信 - 2 running windows", Work);
        var tray = new Button(Surface.ModernTray, "微信", "NotifyItemIcon");
        var wecomTray = new Button(Surface.LegacyTray, "企业微信", "0");

        Expect("微信", false, 1, false, wecom, wechat, tray, wecomTray);
        Expect("WeChat", false, 1, false, wecom, wechat, tray);
        Expect("企业微信", false, 0, false, wecom, wechat, tray);
        Expect("WeChat Work", false, 0, false, wecom, wechat);
        Expect("微信", true, 2, false, wecom, wechat, tray, wecomTray);
        Expect("WeCom", true, 3, false, wecom, wechat, tray, wecomTray);
        Expect("微信", true, -1, false, wechat, wecom);
        Expect("微信", false, 0, false, tray);
        Expect("微信", false, -1, true, wechat, tray, wechat); // Duplicate on a secondary taskbar.
        Expect("微信", false, 0, false, wechat, tray, tray);
        Expect("微信", true, -1, true, wechat, tray, tray);
        Expect("微信", false, -1, true, wechat,
            new Button(Surface.LegacyTask, "微信 - 1 个正在运行的窗口", "", enabled: false));
        Expect("微信", false, -1, true, wechat, new Button(Surface.ModernTask, "文件传输助手", Weixin));
        Expect("微信", false, 0, false, wechat,
            new Button(Surface.ModernTask, "WeChat", Weixin, visible: false));
        Expect("微信", false, -1, false, new Button(Surface.Other, "WeChat", Weixin));

        Check(CanInvoke("微信", new Button(Surface.ModernTask, "微信", "Appid: Tencent.Weixin")), "explicit personal app ID");
        Check(CanInvoke("微信", new Button(Surface.ModernTask, "微信", "Appid: WeChat")), "short personal app ID");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信", "Appid: Tencent.WXWork")), "different app ID");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信", "Appid: Tencent.WeChat._crx_fake")), "only complete IDs");
        Check(CanInvoke("微信", wechat), "modern task list recognizes the shell display name and executable ID");
        Check(CanInvoke("企业微信", wecom), "a genuine grouped button represents one taskbar action");
        Check(!CanInvoke("微信", wecom) && !CanInvoke("企业微信", wechat), "separate WeChat and WeCom identities");
        Check(CanInvoke("微信", new Button(Surface.ModernTask, "微信 (已固定)", Weixin)), "localized pinned label");
        Check(CanInvoke("微信", new Button(Surface.LegacyTask, "微信 - 2 个窗口正在运行", "")), "localized legacy group count");
        Check(CanInvoke("WeChat", new Button(Surface.LegacyTask, "微信（1 個正在執行的視窗）", "")), "traditional group count");
        Check(CanInvoke("微信", new Button(Surface.LegacyTray, "微信（2 条未读消息）", "")), "fullwidth tray label");
        Check(CanInvoke("微信", new Button(Surface.ModernTray, "WeChat\r\n4 new messages", "NotifyItemIcon")), "tray tooltip line break");
        Check(!CanInvoke("微信", new Button(Surface.ModernTray, "微信文件传输助手", "NotifyItemIcon")), "tray substring");
        Check(!CanInvoke("微信", new Button(Surface.ModernTray, "微信 - 1 running window", "NotifyItemIcon")), "task decoration on tray");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信 - Google Chrome", "Appid: Chrome")), "browser window title");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信 - 1 running window", "Appid: Chrome._crx_abc")), "PWA named WeChat");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信 - 1 running window", Work)), "name/identity conflict");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信", "TaskListButton")), "modern missing identity");
        Check(!CanInvoke("微信", new Button(Surface.LegacyTask, "微信", "")), "legacy bare window title");
        Check(!CanInvoke("微信", new Button(Surface.LegacyTask, "微信 - 2 running windows", "Appid: mystery")), "legacy conflicting identity");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信", "Appid: Weixin.exe")), "relative implicit ID");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信", @"Appid: C:\Browser\..\Weixin.exe")), "noncanonical implicit ID");
        Check(!CanInvoke("微信", new Button(Surface.ModernTask, "微信", Weixin, enabled: false)), "disabled application");
        Check(CanInvoke("PowerPoint", new Button(Surface.ModernTask,
            "PowerPoint - 1 running window", "Appid: Microsoft.Office.POWERPNT.EXE.15")), "explicit application ID");

        Check(ClassifyModern("Taskbar.TaskListButtonAutomationPeer", Weixin) == Surface.ModernTask, "Win11 app peer");
        Check(ClassifyModern("SystemTray.NotifyIconView", "NotifyItemIcon") == Surface.ModernTray, "visible Win11 notify peer");
        Check(ClassifyModern("SystemTray.IconView", "SystemTrayIcon") == Surface.Other, "OS status icon");
        Check(ClassifyModern("SystemTray.ChevronIconView", "NotifyItemIcon") == Surface.Other, "overflow toggle");
        Check(ClassifyModern("Taskbar.ExperienceToggleButton", "StartButton") == Surface.Other, "Start button");
        Check(ClassifyModern("Taskbar.ExperienceToggleButton", "TaskViewButton") == Surface.Other, "Task View");
        Check(IsExplorerPath(@"D:\Windows", @"D:\WINDOWS\EXPLORER.EXE"), "system Windows directory may be on another drive");
        Check(!IsExplorerPath(@"D:\Windows", @"D:\Downloads\explorer.exe"), "basename is insufficient");
        Check(!IsExplorerPath(@"D:\Windows", @"D:\Windows\System32\explorer.exe"), "different path below Windows");
        Check(!IsExplorerPath(@"D:\Windows", @"D:\Windows\explorer.exe.bak"), "different extension");
        Check(!AllowedName("Start"), "reject system label before desktop probing");
        Check(!AllowedName("设置"), "reject Settings");
    }

    static void Expect(string name, bool trayOnly, int index, bool ambiguous, params Button[] buttons)
    {
        Check(Choose(name, buttons, trayOnly, out bool liveAmbiguous) == index && liveAmbiguous == ambiguous,
            "selection of " + name + " with trayOnly=" + trayOnly + " and expected index " + index);
    }

    static async Task Dispatch()
    {
        var dispatcher = new Dispatcher(Wait);
        var calls = 0;
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            Check(await dispatcher.Run(cancel.Token, _ => throw new InvalidOperationException()) == Result.Canceled,
                "pre-canceled work skipped");
        }
        Check(await dispatcher.Run(CancellationToken.None, gate =>
        {
            Check(Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA, "UIA worker uses MTA");
            var first = gate.Invoke(() => Interlocked.Increment(ref calls));
            gate.Invoke(() => Interlocked.Increment(ref calls));
            return first;
        }) == Result.Invoked && calls == 1, "one committed action");
        Check(await dispatcher.Run(CancellationToken.None, gate =>
            gate.Invoke(() => throw new COMException("simulated failed invoke"))) == Result.Uncertain,
            "exception after entering Invoke is uncertain");
        Check(await dispatcher.Run(CancellationToken.None, _ => throw new COMException("simulated failed scan")) == Result.Unavailable,
            "exception during scan is unavailable");
        await StalledScan(cancelScan: true);
        await StalledScan(cancelScan: false);
        await StalledInvoke(cancelInvoke: true);
        await StalledInvoke(cancelInvoke: false);
    }

    static async Task StalledScan(bool cancelScan)
    {
        var dispatcher = new Dispatcher(cancelScan ? Wait : TimeSpan.FromSeconds(1));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var finished = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var result = dispatcher.Run(cancel.Token, gate =>
        {
            entered.Set();
            if (!release.Wait(Wait))
                return Result.Unavailable;
            Result late = gate.Invoke(() => Interlocked.Increment(ref attempts));
            finished.SetResult(late);
            return late;
        });
        try
        {
            Check(entered.Wait(Wait), "probe entered");
            if (cancelScan)
                cancel.Cancel();
            Result expected = cancelScan ? Result.Canceled : Result.Unavailable;
            Check(await Bounded(result) == expected, "blocked probe reports " + expected + " before release");
            Check(await dispatcher.Run(CancellationToken.None, _ =>
            {
                Interlocked.Increment(ref attempts);
                return Result.Invoked;
            }) == Result.Unavailable, "stalled provider retains the only worker slot");
            release.Set();
            Check(await Bounded(finished.Task) == expected && attempts == 0, "late probe cannot dispatch");
        }
        finally { release.Set(); }
    }

    static async Task StalledInvoke(bool cancelInvoke)
    {
        var dispatcher = new Dispatcher(cancelInvoke ? Wait : TimeSpan.FromSeconds(1));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var result = dispatcher.Run(cancel.Token, gate => gate.Invoke(() =>
        {
            Interlocked.Increment(ref attempts);
            entered.Set();
            release.Wait(Wait);
            finished.SetResult(true);
        }));
        try
        {
            Check(entered.Wait(Wait), "invoke entered");
            if (cancelInvoke)
                cancel.Cancel();
            Check(await Bounded(result) == Result.Uncertain && attempts == 1, "blocked invoke reports uncertainty");
            Check(await dispatcher.Run(CancellationToken.None, _ =>
            {
                Interlocked.Increment(ref attempts);
                return Result.Invoked;
            }) == Result.Unavailable && attempts == 1, "in-flight invocation is not duplicated");
            release.Set();
            Check(await Bounded(finished.Task), "mock invocation released");
        }
        finally { release.Set(); }
    }

    static async Task<T> Bounded<T>(Task<T> task)
    {
        if (await Task.WhenAny(task, Task.Delay(Wait)) != task)
            throw new TimeoutException("taskbar fixture did not complete");
        return await task;
    }

    static Result WaitForResult(Task<Result> task) => Bounded(task).GetAwaiter().GetResult();

    static void PrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(256);
        Check(GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
            "the native smoke test requires the PrivateRun desktop");
        Check(WaitForResult(InvokeAsync("微信", CancellationToken.None)) == Result.Unavailable,
            "private desktop without Explorer");
        Check(WaitForResult(InvokeAsync("企业微信", CancellationToken.None, trayOnly: true)) == Result.Unavailable,
            "private desktop without notification area");

        var instance = GetModuleHandle(null);
        WindowProc proc = DefWindowProc;
        var cls = new WindowClass { Proc = proc, Instance = instance, Name = "Shell_TrayWnd" };
        Check(RegisterClass(ref cls) != 0, "register mock taskbar class on the private desktop");
        var hwnd = CreateWindowEx(0, cls.Name, "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        try
        {
            Check(hwnd != IntPtr.Zero, "create mock HWND without showing it");
            bool enumerated = false;
            Check(EnumDesktopWindows(desktop, (candidate, _) =>
            {
                enumerated |= candidate == hwnd;
                return true;
            }, IntPtr.Zero) && enumerated, "mock taskbar is discoverable on its assigned desktop");
            Check(WaitForResult(InvokeAsync("微信", CancellationToken.None)) == Result.Unavailable,
                "native shell class alone does not authenticate the process");
        }
        finally
        {
            if (hwnd != IntPtr.Zero)
                DestroyWindow(hwnd);
            UnregisterClass(cls.Name, instance);
            GC.KeepAlive(proc);
        }
    }

    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
        Interlocked.Increment(ref assertions);
    }

    delegate IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
    delegate bool EnumWindowProc(IntPtr hwnd, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WindowClass
    {
        internal uint Style;
        internal WindowProc Proc;
        internal int ClassExtra, WindowExtra;
        internal IntPtr Instance, Icon, Cursor, Background;
        internal string Menu, Name;
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string module);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr desktop, EnumWindowProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int len, out int bytes);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WindowClass value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool UnregisterClass(string name, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint exStyle, string cls, string title, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
}
