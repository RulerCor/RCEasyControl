using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

static class ForegroundTurnChecks
{
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
                Synthetic().GetAwaiter().GetResult();
            else if (args.Length == 1 && (args[0] == "--desktop" || args[0] == "--fixture"))
            {
                RequirePrivateDesktop();
                if (args[0] == "--fixture")
                    return RunFixture();
                RealWindows();
            }
            else
                return 2;

            Console.WriteLine(args.Length == 0 ? "PASS ForegroundTurn synthetic checks" : "PASS ForegroundTurn PrivateRun windows");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Reason(ForegroundTurnStatus actual, ForegroundTurnStatus expected) =>
        Require(actual == expected, "Expected " + expected + ", got " + actual);

    static async Task Cancelled(Task wait)
    {
        try { await wait; }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected cancellation.");
    }

    static async Task<T> Wait<T>(Task<T> task)
    {
        if (await Task.WhenAny(task, Task.Delay(5000)) != task)
            throw new TimeoutException("Foreground check did not complete.");
        return await task;
    }

    static async Task Synthetic()
    {
        foreach (string words in new[] {
            "后台", "请在后台给记事本输入内容", "請在後臺完成", "只用后台模式", "保存，别切窗口",
            "在记事本里输入“不要切窗”，不要抢我的焦点", "保存；不要切换当前窗口",
            "只需保存，不切到前台", "不要切换", "别切走", "點擊儲存，請保留目前的焦點",
            "保存报告全程在后台", "click Save in the background", "click Save in background",
            "Please don't switch to another window", "Don't steal focus", "Do not activate the target window",
            "In the background, open Word", "open Word; keep the current window focused",
            "Type 'background' in the background", "open it without switching apps", "background-only",
            "后台在记事本输入上海", "在后台查一下天气", "请在后台同时在记事本里输入上海，同时在计算器里算三加二",
            "在微信里后台搜索张三", "在「微信」里后台搜索张三", "在微信窗口后台搜索张三",
            "别打扰我，帮我保存", "不要抢窗口", "不要抢我的鼠标", "别抢前台",
            "找一下天气，别打扰我", "后台同时执行这两个任务", "后台帮我点击保存",
            "帮我保存，不要切屏", "請在後臺同時在記事本裡輸入上海", "在微信裡後臺搜尋張三",
            "type Shanghai in Notepad in the background", "perform both tasks in the background"
        })
            Require(ForegroundTurn.BackgroundRequested(words), "Missed background directive: " + words);
        foreach (string words in new[] {
            null, "", "输入后台", "输入后台运行", "在记事本输入后台", "输入：不要切窗",
            "输入以下内容：后台。不要切窗。", "输入“不要切窗，后台执行”", "输入“后台，不要切窗",
            "搜索后台日志", "打开后台管理页面", "在后台管理页面搜索", "选择「后台」按钮",
            "type background", "type in the background", "enter the following text: blue; don't switch windows",
            "type \"testing, don't switch windows\"", "find background apps",
            "open the background settings tab", "don't run it in the background", "show it in the foreground",
            "在微信里输入后台", "在微信窗口搜索后台", "在记事本输入在微信里后台搜索张三",
            "输入别打扰我", "输入不要切屏", "输入不要抢窗口", "输入不要抢我的鼠标",
            "输入“别打扰我，后台同时执行这两个任务”", "搜索后台同时执行两个任务",
            "type 'start the download in Notepad in the background'", "click the Background color button"
        })
            Require(!ForegroundTurn.BackgroundRequested(words), "Mistook content for a directive: " + words);
        Console.WriteLine("PASS bilingual background directives and literal payloads");

        var first = MakeTarget(101);
        var second = MakeTarget(102);
        var scope = Scope(first);
        var nextScope = Scope(second);
        var background = await ForegroundTurn.AcquireAsync(scope, first, true, CancellationToken.None,
            _ => throw new InvalidOperationException("Background operation touched the foreground platform."));
        Reason(background.Status, ForegroundTurnStatus.BackgroundOnly);
        Require(background.Turn == null && background.CanUseDirectedFallback, "Background route obtained a turn.");
        Reason((await ForegroundTurn.AcquireAsync(Scope(first, true), first, false, CancellationToken.None,
            _ => throw new InvalidOperationException("Strict session was overridden."))).Status, ForegroundTurnStatus.BackgroundOnly);
        Reason((await Acquire(scope, second, new Fake(second))).Status, ForegroundTurnStatus.TargetUnavailable);

        var alpha = new Fake(first);
        var beta = new Fake(second);
        var acquired = await Acquire(scope, first, alpha);
        Reason(acquired.Status, ForegroundTurnStatus.Ready);
        using (acquired.Turn)
        {
            var queued = Acquire(nextScope, second, beta);
            Require(!queued.IsCompleted && beta.Requests == 0, "Another target could activate during the current turn.");
            using var canceled = new CancellationTokenSource();
            var canceledSource = new Fake(second);
            var canceledWaiter = Acquire(nextScope, second, canceledSource, canceled.Token);
            canceled.Cancel();
            await Cancelled(canceledWaiter);
            Require(canceledSource.Disposals == 1 && canceledSource.Requests == 0 && !queued.IsCompleted,
                "Cancelling a waiter released the current turn or performed an activation.");
            Reason(acquired.Turn.Check(scope, first), ForegroundTurnStatus.Ready);
            alpha.Active(lastInput: 12);
            Reason(acquired.Turn.Check(scope, first), ForegroundTurnStatus.UserInput);
            alpha.Active();
            Reason(acquired.Turn.Check(scope, first), ForegroundTurnStatus.UserInput);
            Require(!queued.IsCompleted, "The invalidated turn released before the owner finished.");
            acquired.Turn.Dispose();
            acquired.Turn.Dispose();

            var following = await Wait(queued);
            using (following.Turn)
            {
                Reason(following.Status, ForegroundTurnStatus.Ready);
                Require(beta.Requests == 1 && alpha.Disposals == 1, "A turn was activated or disposed more than once.");
                var blocked = ForegroundTurn.ReserveAsync(CancellationToken.None);
                Require(!blocked.IsCompleted, "Duplicate release increased the queue capacity.");
                Reason(following.Turn.Check(Scope(second), second), ForegroundTurnStatus.TargetUnavailable);
                Reason(following.Turn.Check(nextScope, second), ForegroundTurnStatus.TargetUnavailable);
                following.Turn.Dispose();
                using var ticket = await Wait(blocked);
            }
        }
        Console.WriteLine("PASS shared queue, cross-window isolation, cancellation and exact release");

        var takeover = new Fake(first);
        Task<ForegroundTurnResult> delayed;
        using (await ForegroundTurn.ReserveAsync(CancellationToken.None))
        {
            delayed = Acquire(scope, first, takeover);
            Require(!delayed.IsCompleted, "Expected a pending foreground turn.");
            takeover.Other(lastInput: 14);
        }
        var afterInput = await Wait(delayed);
        Reason(afterInput.Status, ForegroundTurnStatus.UserInput);
        Require(!afterInput.CanUseDirectedFallback && takeover.Requests == 0, "User took over while waiting.");

        foreach (var (requested, expected, fallback) in new[] {
            (ForegroundTurnStatus.ActivationDenied, ForegroundTurnStatus.ActivationDenied, true),
            (ForegroundTurnStatus.ActivationUnavailable, ForegroundTurnStatus.ActivationUnavailable, true),
            (ForegroundTurnStatus.Ready, ForegroundTurnStatus.ActivationUnconfirmed, false),
            (ForegroundTurnStatus.ForegroundChanged, ForegroundTurnStatus.ForegroundChanged, false)
        })
        {
            var source = new Fake(first) { RequestStatus = requested, AutoActive = false };
            var result = await Acquire(scope, first, source);
            Reason(result.Status, expected);
            Require(result.Turn == null && result.CanUseDirectedFallback == fallback && source.Requests == 1 &&
                source.Disposals == 1, "Unexpected fallback, retry or cleanup.");
        }

        var restoredFocus = new Fake(first);
        using (var turn = (await Acquire(scope, first, restoredFocus)).Turn)
        {
            restoredFocus.Other();
            Reason(turn.Check(scope, first), ForegroundTurnStatus.ForegroundChanged);
            restoredFocus.Active();
            Reason(turn.Check(scope, first), ForegroundTurnStatus.ForegroundChanged);
        }

        var moved = new Fake(first);
        using (var turn = (await Acquire(scope, first, moved)).Turn)
        {
            first.Start++;
            Reason(turn.Check(scope, first), ForegroundTurnStatus.TargetUnavailable);
            first.Start--;
        }

        var revokedScope = Scope(first);
        using (var turn = (await Acquire(revokedScope, first, new Fake(first))).Turn)
        {
            revokedScope.End();
            Reason(turn.Check(revokedScope, first), ForegroundTurnStatus.Cancelled);
        }
        using (var cancellation = new CancellationTokenSource())
        {
            var waiting = new Fake(first) { AutoActive = false };
            var inActivation = Acquire(scope, first, waiting, cancellation.Token);
            await Wait(waiting.Requested.Task);
            cancellation.Cancel();
            await Cancelled(inActivation);
            Require(waiting.Disposals == 1 && waiting.Requests == 1, "Cancel during activation retried or leaked.");
        }

        using (var turn = (await Acquire(scope, first, new Fake(first))).Turn)
        {
            await Task.Delay(ForegroundTurn.MaximumTurnMilliseconds + 20);
            Reason(turn.Check(scope, first), ForegroundTurnStatus.Expired);
        }

        for (int i = 0; i < 64; i++)
        {
            var owner = await ForegroundTurn.ReserveAsync(CancellationToken.None);
            using var raced = new CancellationTokenSource();
            var contender = ForegroundTurn.ReserveAsync(raced.Token);
            await Task.WhenAll(Task.Run(owner.Dispose), Task.Run(raced.Cancel));
            try { using var winner = await Wait(contender); }
            catch (OperationCanceledException) { }
            using var probe = await Wait(ForegroundTurn.ReserveAsync(CancellationToken.None));
            using var check = new CancellationTokenSource();
            var stillExclusive = ForegroundTurn.ReserveAsync(check.Token);
            Require(!stillExclusive.IsCompleted, "A cancellation race released a permit twice.");
            check.Cancel();
            await Cancelled(stillExclusive);
        }
        Console.WriteLine("PASS takeover, revoke, identity, timeout, fallback and 64 cancellation races");
    }

    static Target MakeTarget(int hwnd) => new Target { H = new IntPtr(hwnd), Pid = 12, Start = 42 };
    static Session Scope(Target target, bool strict = false) => new Session(target, strict, false, false, false);

    static Task<ForegroundTurnResult> Acquire(Session scope, Target target, Fake source, CancellationToken token = default) =>
        ForegroundTurn.AcquireAsync(scope, target, false, token, _ => source);

    sealed class Fake : IForegroundTurnSource
    {
        readonly IntPtr target;
        ForegroundSnapshot sample;
        internal bool AutoActive = true;
        internal int Requests, Disposals;
        internal ForegroundTurnStatus RequestStatus = ForegroundTurnStatus.Ready;
        internal readonly TaskCompletionSource<bool> Requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Fake(Target target)
        {
            this.target = target.H;
            Other();
        }

        internal void Other(uint lastInput = 11) => sample = new ForegroundSnapshot(ControlLeaseWindow.OtherWindow, new IntPtr(900), lastInput);
        internal void Active(uint lastInput = 11) => sample = new ForegroundSnapshot(ControlLeaseWindow.TargetActive, target, lastInput);

        public ForegroundSnapshot Read() => sample;
        public ForegroundTurnStatus Request(ForegroundSnapshot before, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests++;
            if (AutoActive && RequestStatus == ForegroundTurnStatus.Ready)
                Active(before.LastInput);
            Requested.TrySetResult(true);
            return RequestStatus;
        }
        public void Dispose() => Disposals++;
    }

    static void RealWindows()
    {
        using var first = new Fixture("Weixin");
        using var second = new Fixture("WXWork");
        var scope = Scope(first.Target);
        var other = Scope(second.Target);
        using var owner = ForegroundTurn.ReserveAsync(CancellationToken.None).GetAwaiter().GetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        var inaccessible = ForegroundTurn.AcquireAsync(scope, first.Target, false, token).GetAwaiter().GetResult();
        Reason(inaccessible.Status, ForegroundTurnStatus.DesktopUnavailable);
        Require(!inaccessible.CanUseDirectedFallback, "An unavailable input desktop must stop a request for foreground.");
        var background = ForegroundTurn.AcquireAsync(other, second.Target, true, token).GetAwaiter().GetResult();
        Reason(background.Status, ForegroundTurnStatus.BackgroundOnly);
        Require(background.Turn == null, "Private background path must not wait on foreground ownership.");
        Require(!WindowActivation.ActivateReserved(first.Target, "微信", owner, token).GetAwaiter().GetResult(),
            "An inactive private desktop accepted normal activation.");

        // The established strict receiver path edits only the designated fixture.
        var view = Desktop.ReadView(second.Target, false, token, false);
        var edit = view.items.Single(i => i.kind == "Edit");
        const string payload = "background fixture payload";
        Desktop.Apply(view, new Step { id = edit.id, op = "set", text = payload }, token, strict: true);
        Require(second.Line() == payload, "Wrong value received by the target fixture.");
        first.Inspect(); second.Inspect();
        Require(first.Line() == "idle" && second.Line() == "idle", "Fixture control changed focus or activated.");
    }

    static int RunFixture()
    {
        using var window = new QuietWindow { Text = "Foreground fixture", Width = 240, Height = 100 };
        using var edit = new Forms.TextBox { Text = "untouched", Dock = Forms.DockStyle.Top };
        window.Controls.Add(edit);
        edit.TextChanged += (_, __) => Console.WriteLine(edit.Text);
        window.Shown += (_, __) =>
        {
            Console.WriteLine(window.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
            _ = Task.Run(() =>
            {
                while (Console.ReadLine() == "inspect")
                    window.Invoke((Action)(() => Console.WriteLine(window.ActivatedOnDesktop || edit.Focused || Native.GetForegroundWindow() == window.Handle
                        ? "active" : "idle")));
            });
        };
        Forms.Application.Run(window);
        return 0;
    }

    sealed class QuietWindow : Forms.Form
    {
        internal bool ActivatedOnDesktop;
        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref Forms.Message message)
        {
            if ((message.Msg == 0x0006 || message.Msg == 0x001c) && Native.GetForegroundWindow() == message.HWnd)
                ActivatedOnDesktop = true;
            base.WndProc(ref message);
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly string root;
        readonly Process process;
        internal readonly Target Target;

        internal Fixture(string name)
        {
            root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "window-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string exe = Path.Combine(root, name + ".exe");
                File.Copy(typeof(ForegroundTurnChecks).Assembly.Location, exe);
                process = Process.Start(new ProcessStartInfo(exe, "--fixture")
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = root
                });
                var h = new IntPtr(long.Parse(Line(), CultureInfo.InvariantCulture));
                Target = Native.Identity(h);
                Require(Target != null && Target.Pid == process.Id, "Fixture identity was unexpected.");
            }
            catch { Dispose(); throw; }
        }

        internal string Line() => Wait(process.StandardOutput.ReadLineAsync()).GetAwaiter().GetResult();
        internal void Inspect() => process.StandardInput.WriteLine("inspect");

        public void Dispose()
        {
            if (process != null)
            {
                try
                {
                    if (!process.HasExited) process.Kill();
                    Require(process.WaitForExit(5000), "Foreground fixture did not exit.");
                }
                finally { process.Dispose(); }
            }
            Directory.Delete(root, recursive: true);
        }
    }

    static void RequirePrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Require(GetUserObjectInformationW(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal) &&
            GetUserObjectInformationW(desktop, 6, out int input, sizeof(int), out _) && input == 0,
            "Run window fixtures through PrivateRun on its inactive desktop.");
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformationW(IntPtr desktop, int index, StringBuilder value, int length, out int needed);
    [DllImport("user32")]
    static extern bool GetUserObjectInformationW(IntPtr desktop, int index, out int value, int length, out int needed);
}
