using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

// 检查原生复选框读写边界。全部消息只发给本进程创建的夹具。
internal static class FollowSwitchChecks
{
    const string Label = "深色模式";
    const int CheckBox = 0x2, AutoCheckBox = 0x3, AutoThreeState = 0x6;
    const int ChildStyle = 0x40000000, VisibleStyle = 0x10000000, ControlId = 27;
    const int GetCheck = 0xF0, SetCheck = 0xF1, Command = 0x111;
    const uint SendFlags = 0x23, SendTimeout = 600;

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (!OnPrivateDesktop())
        {
            Console.Error.WriteLine("请用 PrivateRun 在隔离桌面运行。");
            return 2;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            var cases = new (string Name, Func<CancellationToken, Task> Run)[]
            {
                ("缺少明确目标状态时拒绝指代开关", ObservationGate),
                ("审批期间回到原状态，两次读取无法区分", ApprovalStateRoundTrip),
                ("最终检查与消息投递之间仍可改变状态", BetweenCheckAndClick),
                ("父窗口回退后，既有会话仍接受回读", RestoredByParent),
                ("绝对设值只改变原生勾选，不通知父窗口", SetCheckDoesNotNotify),
                ("同为直接路由，手动二态和自动三态行为不同", OtherButtonStyles)
            };
            int passed = 0;
            foreach (var check in cases)
            {
                using var time = new CancellationTokenSource(TimeSpan.FromSeconds(9));
                try
                {
                    await check.Run(time.Token);
                    passed++;
                    Console.WriteLine("通过  " + check.Name);
                }
                catch (Exception error) { Console.Error.WriteLine("失败  " + check.Name + "  " + error.Message); }
            }
            Console.WriteLine("FollowSwitchChecks {0}/{1}", passed, cases.Length);
            app.Shutdown(passed == cases.Length ? 0 : 1);
        }));
        return app.Run();
    }

    static async Task ObservationGate(CancellationToken ct)
    {
        using var fixture = new Fixture();
        var scope = fixture.NewScope();
        try
        {
            var frame = await scope.Read(false, false, ct, false);
            bool asked = false;
            await RequireRefusal(() => scope.Act(frame, Toggle(Find(frame.View)), null, false,
                _ => { asked = true; return Task.FromResult(true); },
                ct, false, false, Find), "指代点击需要独立确认");
            Require(!asked && fixture.Notifications == 0 && fixture.State == 0, "拒绝前不应打开审批或投递。");
        }
        finally { scope.End(); }
    }

    static async Task ApprovalStateRoundTrip(CancellationToken ct)
    {
        using var fixture = new Fixture();
        var scope = fixture.NewScope();
        try
        {
            var frame = await scope.Read(false, false, ct, false);
            var item = Find(frame.View);
            Require(fixture.State == 0, "夹具初始应未勾选。");
            var result = await scope.Act(frame, Toggle(item), null, false, async _ =>
            {
                Require(fixture.Notifications == 0, "审批前已经投递。");
                fixture.SetState(1);
                Require(fixture.State == 1, "夹具未能模拟审批中勾选。");
                fixture.SetState(0);
                var after = await Task.Run(() => Find(Desktop.ReadView(fixture.Target, false, ct, true)), ct);
                Require(item.id == after.id && item.bounds == after.bounds && Desktop.SameItem(item, after),
                    "应复现同一位置的端点快照相同。");
                return true;
            }, ct, false, false);
            Require(fixture.Notifications == 1 && fixture.State == 1 && AtState(result.View, "On"),
                "既有切换仍会通过端点校验并投递一次。");
        }
        finally { scope.End(); }
    }

    static async Task BetweenCheckAndClick(CancellationToken ct)
    {
        using var fixture = new Fixture();
        var before = await Task.Run(() => Desktop.ReadView(fixture.Target, false, ct, true), ct);
        var item = Find(before);
        Require(fixture.State == 0, "夹具初始应未勾选。");
        await Task.Run(() => Desktop.Apply(before, Toggle(item), ct, strict: true, beforeDispatch: () =>
        {
            // 复用既有投递前回调，确定性地推进一次夹具自身的状态变化。
            fixture.SetState(1);
            Require(fixture.State == 1, "最后一次检查后应已勾选。");
        }), ct);
        Require(fixture.Notifications == 1 && fixture.State == 0,
            "定向点击会翻转投递时的实际状态，得到与请求勾选相反的结果。");
    }

    static async Task RestoredByParent(CancellationToken ct)
    {
        using var fixture = new Fixture(restoreOnClick: true);
        var scope = fixture.NewScope();
        try
        {
            var frame = await scope.Read(false, false, ct, false);
            var result = await scope.Act(frame, Toggle(Find(frame.View)), null, false,
                _ => Task.FromResult(true), ct, false, false);
            Require(fixture.Notifications == 1 && fixture.State == 0 && AtState(result.View, "Off") &&
                scope.Last == result && scope.StopWarning == null,
                "接收方回退后，现有通用切换仍会完成并发布结果。");
        }
        finally { scope.End(); }
    }

    static Task SetCheckDoesNotNotify(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var fixture = new Fixture();
        fixture.SetState(1);
        Require(fixture.State == 1 && fixture.Notifications == 0,
            "标准绝对设值改变勾选态，但不会发送点击通知。");
        return Task.CompletedTask;
    }

    static async Task OtherButtonStyles(CancellationToken ct)
    {
        using var manual = new Fixture(CheckBox);
        using var three = new Fixture(AutoThreeState);
        var manualView = await Task.Run(() => Desktop.ReadView(manual.Target, false, ct, true), ct);
        var threeView = await Task.Run(() => Desktop.ReadView(three.Target, false, ct, true), ct);
        Require(AtState(manualView, "Off") && AtState(threeView, "Off"),
            "手动二态和自动三态均可投影为可定向切换的未勾选控件。");
        await Task.Run(() => Desktop.Apply(manualView, Toggle(Find(manualView)), ct, strict: true), ct);
        Require(manual.Notifications == 1 && manual.State == 0, "手动二态无处理器时收到点击也不会自动勾选。");
        three.SetState(2);
        Require(three.State == 2, "初始未勾选不能用来识别二态。");
    }

    static Item Find(View view)
    {
        var matches = view.items.Where(i => i.nativeName == Label && i.kind == "CheckBox").ToArray();
        Require(!view.truncated && view.image == null && matches.Length == 1 &&
            matches[0].op == "toggle" && matches[0].direct && !matches[0].bounds.IsEmpty,
            "夹具应提供一项有位置、可定向切换的原生复选框。");
        return matches[0];
    }

    static bool AtState(View view, string state) => Find(view).name == Label + " [" + state + "]";
    static Step Toggle(Item item) => new Step { id = item.id, op = "toggle" };

    static async Task RequireRefusal(Func<Task> action, string message)
    {
        try
        {
            await action();
        }
        catch (Exception error) when (error.Message.Contains(message)) { return; }
        throw new InvalidOperationException("未收到预期的拒绝。");
    }

    static void Require(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }

    static bool OnPrivateDesktop()
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        var name = new StringBuilder(120);
        return GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _);
    }

    sealed class Fixture : Forms.Form
    {
        readonly IntPtr checkBox;
        readonly bool restoreOnClick;
        int notifications;
        internal readonly Target Target;

        internal Fixture(int style = AutoCheckBox, bool restoreOnClick = false)
        {
            this.restoreOnClick = restoreOnClick;
            Text = "复选框练习";
            Width = 280;
            Height = 140;
            ShowInTaskbar = false;
            var root = Handle;
            checkBox = CreateWindowEx(0, "Button", Label, ChildStyle | VisibleStyle | style, 20, 35, 180, 30,
                root, new IntPtr(ControlId), IntPtr.Zero, IntPtr.Zero);
            if (checkBox == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("无法创建标准复选框夹具。");
            }
            Show();
            Native.GetWindowThreadProcessId(root, out int pid);
            Target = new Target { H = root, Pid = pid, Start = Native.Start(pid), Title = Text, Exe = "自建练习" };
        }

        protected override bool ShowWithoutActivation => true;
        internal int Notifications => Volatile.Read(ref notifications);
        internal int State
        {
            get
            {
                long state = Message(GetCheck, 0).ToInt64();
                Require(state >= 0 && state <= 2, "夹具返回了未知勾选态。");
                return (int)state;
            }
        }

        internal Session NewScope() => new Session(Target, strict: true, picture: false, ocr: false, points: false);
        internal void SetState(int state) => Message(SetCheck, state);

        IntPtr Message(int message, int param)
        {
            Require(SendMessageTimeout(checkBox, message, new IntPtr(param), IntPtr.Zero,
                SendFlags, SendTimeout, out var result) != IntPtr.Zero, "夹具复选框消息未确认。");
            return result;
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == Command && message.LParam == checkBox && message.WParam.ToInt64() == ControlId)
            {
                if (restoreOnClick)
                    SetState(0);
                Interlocked.Increment(ref notifications);
            }
            base.WndProc(ref message);
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(int extended, string cls, string name, int style, int x, int y, int width,
        int height, IntPtr parent, IntPtr id, IntPtr instance, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
}
