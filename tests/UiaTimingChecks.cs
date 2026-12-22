using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Controls = System.Windows.Controls;
using Wpf = System.Windows;

static class UiaTimingChecks
{
    [MTAThread]
    static int Main(string[] args) => CompatibilityChecks.RunTiming(args);
}

static partial class CompatibilityChecks
{
    internal static int RunTiming(string[] args)
    {
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            RequirePrivateDesktop();
            if (args.Length == 2 && args[0] == "--fixture")
                return Main(args);
            if (args.Length == 1 && args[0] == "WPF-local")
            {
                TimeLocalDispatcher();
                return 0;
            }
            var suite = args.Length == 1 ? args[0].Split('-') : new string[0];
            Check(suite.Length == 2 && new[] { "Win32", "WinForms", "WPF" }.Contains(suite[0]) &&
                new[] { "combo", "tree" }.Contains(suite[1]), "请指定夹具和控件组");
            string operation = suite[1] == "combo" ? "组合框展开" : "树节点选择";
            var clientType = Type.GetTypeFromCLSID(new Guid("e22ad333-b25f-460c-83d0-0581107395c9"), true);
            var client = (TimingAutomation)Activator.CreateInstance(clientType);
            try
            {
                Console.Error.WriteLine("COM 默认自动聚焦={0}，连接超时={1}ms，事务超时={2}ms，隔离桌面无前台窗口={3}",
                    client.GetAutoSetFocus(), client.GetConnectionTimeout(), client.GetTransactionTimeout(),
                    Native.GetForegroundWindow() == IntPtr.Zero);
                using (var log = new StreamWriter(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, args[0] + ".csv"),
                    false, new System.Text.UTF8Encoding(true))
                {
                    AutoFlush = true
                })
                using (var sentinel = new Fixture("焦点"))
                using (var fixture = new Fixture(suite[0]))
                {
                    log.WriteLine("夹具,动作,路径,轮次,准备毫秒,调用毫秒,核对或回读毫秒,总毫秒,夹具首见变化毫秒,变化前夹具回复次数");
                    var routes = new[] { "会话", "投递链", "托管UIA", "COM自动聚焦", "COM关闭自动聚焦", "COM连接400毫秒" };
                    for (int round = 0; round < 5; round++)
                    {
                        for (int i = 0; i < routes.Length; i++)
                        {
                            string route = routes[(i + round) % routes.Length];
                            try
                            {
                                TimeOperation(log, fixture, client, operation, route, round);
                            }
                            catch
                            {
                                Console.Error.WriteLine("{0} / {1} / 第{2}轮 / {3}", fixture.Family, operation, round + 1, route);
                                throw;
                            }
                        }
                    }
                }
            }
            finally { Marshal.ReleaseComObject(client); }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("计时测试失败 {0} / 0x{1:X8} / {2}", error.GetType().Name, error.HResult, error.Message);
            return 1;
        }
    }

    static void TimeLocalDispatcher()
    {
        using var log = new StreamWriter(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WPF-local.csv"),
            false, new System.Text.UTF8Encoding(true))
        {
            AutoFlush = true
        };
        log.WriteLine("线程内活动窗口,方法,轮次,毫秒");
        for (int round = 0; round < 5; round++)
        {
            TimeLocalWindow(log, round, active: false);
            TimeLocalWindow(log, round, active: true);
        }
    }

    static void TimeLocalWindow(TextWriter log, int round, bool active)
    {
        var ready = new TaskCompletionSource<(FixtureView view, Dispatcher dispatcher)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                RequirePrivateDesktop();
                var view = new FixtureView();
                MakeWpf(view);
                if (active)
                    SetActiveWindow(view.Handle);
                Check((GetTimingActiveWindow() == view.Handle) == active, "夹具活动窗口基线不符");
                ready.SetResult((view, Dispatcher.CurrentDispatcher));
                Dispatcher.Run();
                GC.KeepAlive(view);
            }
            catch (Exception error) { ready.TrySetException(error); }
        })
        {
            IsBackground = true
        };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        Check(ready.Task.Wait(8000), "同进程夹具未启动");
        var (fixture, dispatcher) = ready.Task.Result;
        try
        {
            Check(Native.GetForegroundWindow() == IntPtr.Zero, "隔离桌面获得了前台窗口");
            var root = AutomationElement.FromHandle(fixture.Handle);
            var combo = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
            using var process = Process.GetCurrentProcess();
            Check(combo != null && combo.Current.ProcessId == process.Id &&
                !combo.Current.IsPassword && combo.Current.IsEnabled, "同进程组合框身份或状态不符");
            var pattern = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            var clock = Stopwatch.StartNew();
            pattern.Expand();
            double automation = clock.Elapsed.TotalMilliseconds;
            Check(dispatcher.Invoke(() => fixture.ReadState[(int)Field.Combo]()) == 10, "同进程 UIA 未展开组合框");
            var provider = dispatcher.Invoke(() =>
            {
                var view = LocalCombo(HwndSource.FromHwnd(fixture.Handle).RootVisual);
                Check(view != null, "同进程夹具未找到组合框");
                return UIElementAutomationPeer.CreatePeerForElement(view).GetPattern(PatternInterface.ExpandCollapse);
            });
            var expand = provider?.GetType().GetInterface("System.Windows.Automation.Provider.IExpandCollapseProvider")?.GetMethod("Expand");
            Check(expand != null, "同进程夹具未取得标准展开提供者");
            dispatcher.Invoke(() => fixture.ShowCombo(false));
            clock.Restart();
            dispatcher.Invoke(() => expand.Invoke(provider, null));
            double peer = clock.Elapsed.TotalMilliseconds;
            Check(dispatcher.Invoke(() => fixture.ReadState[(int)Field.Combo]()) == 10, "标准提供者本地调用未展开组合框");
            dispatcher.Invoke(() => fixture.ShowCombo(false));
            clock.Restart();
            dispatcher.Invoke(() => fixture.ShowCombo(true));
            double direct = clock.Elapsed.TotalMilliseconds;
            Check(dispatcher.Invoke(() => fixture.ReadState[(int)Field.Combo]()) == 10, "夹具本地调用未展开组合框");
            log.WriteLine(string.Join(",", active, "托管UIA", round + 1, Measure(automation)));
            log.WriteLine(string.Join(",", active, "标准提供者本地调用", round + 1, Measure(peer)));
            log.WriteLine(string.Join(",", active, "夹具本地调用", round + 1, Measure(direct)));
        }
        finally
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            Check(ui.Join(4000), "同进程夹具未退出");
        }
    }

    static Controls.ComboBox LocalCombo(Wpf.DependencyObject node)
    {
        if (node is Controls.ComboBox combo)
            return combo;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = LocalCombo(VisualTreeHelper.GetChild(node, i));
            if (child != null)
                return child;
        }
        return null;
    }

    [DllImport("user32", EntryPoint = "GetActiveWindow")]
    static extern IntPtr GetTimingActiveWindow();

    static void TimeOperation(TextWriter log, Fixture fixture, TimingAutomation client, string operation, string route, int round)
    {
        bool expand = operation == "组合框展开";
        if (expand)
            Check(fixture.Ask("close-combo") == "ok", "无法收起组合框");
        Field field = expand ? Field.Combo : Field.Tree;
        int before = fixture.Read()[field];
        Check(expand ? before == 0 : before == 0 || before == 1, "夹具初始状态错误");
        int desired = expand ? 10 : 1 - before;
        string name = expand ? null : desired == 1 ? B : A;
        var session = new Session(fixture.Target, false, false, false, false);
        try
        {
            var frame = Read(session);
            var row = expand ? null : frame.View.items.Single(x => x.kind == "TreeItem" && x.SelectionName == name);
            var step = expand ? ExpansionStep(frame, "ComboBox", null, "展开") :
                Desktop.Parse(frame.View, "选择 #" + row.id);
            var item = frame.View.items.Single(x => x.id == step.id);
            Check(!item.IsDirect(step.op), "待测控件没有走 UIA");
            double prepare = 0, call = 0, verify = 0, observed = double.NaN;
            int unchanged = 0;
            var clock = Stopwatch.StartNew();
            if (route == "会话")
            {
                var journal = new ActivityJournal();
                using var activity = journal.BeginTask(ActivityJournal.TaskKind.Control);
                session.Activity = activity;
                int approvals = 0;
                var receipt = session.Act(frame, step, null, false, _ =>
                {
                    approvals++;
                    return Task.FromResult(true);
                }, None).GetAwaiter().GetResult();
                activity.Complete(true);
                var phases = journal.GetSnapshot().Tasks.Single().Phases;
                call = phases.Single(x => x.Kind == ActivityJournal.PhaseKind.Control).Total.TotalMilliseconds;
                verify = phases.Single(x => x.Kind == ActivityJournal.PhaseKind.ReadBack).Total.TotalMilliseconds;
                Check(approvals == 1 && receipt == session.Last && receipt.View.token != frame.View.token, "会话回执错误");
            }
            else if (route == "投递链")
            {
                int dispatches = 0;
                Desktop.Apply(frame.View, step, None, beforeDispatch: () =>
                {
                    dispatches++;
                    prepare = clock.Elapsed.TotalMilliseconds;
                });
                call = clock.Elapsed.TotalMilliseconds - prepare;
                Check(dispatches == 1, "投递次数错误");
            }
            else if (route == "托管UIA")
            {
                var pattern = item.node.GetCurrentPattern(expand ? ExpandCollapsePattern.Pattern : SelectionItemPattern.Pattern);
                prepare = clock.Elapsed.TotalMilliseconds;
                (call, observed, unchanged) = TimePattern(fixture, field, desired, round == 0,
                    expand ? (Action)((ExpandCollapsePattern)pattern).Expand : ((SelectionItemPattern)pattern).Select);
            }
            else
            {
                bool autoFocus = route != "COM关闭自动聚焦";
                uint connectionTimeout = route == "COM连接400毫秒" ? 400u : 2000u;
                client.SetAutoSetFocus(autoFocus);
                client.SetConnectionTimeout(connectionTimeout);
                Check(client.GetAutoSetFocus() == autoFocus && client.GetConnectionTimeout() == connectionTimeout,
                    "COM 客户端设置不符");
                var comRoot = client.ElementFromHandle(fixture.Target.H);
                var type = client.CreatePropertyCondition(30003, expand ? 50003 : 50024);
                var label = expand ? null : client.CreatePropertyCondition(30005, name);
                var condition = expand ? type : client.CreateAndCondition(type, label);
                TimingElement element = null;
                object pattern = null;
                try
                {
                    element = comRoot.FindFirst(4, condition);
                    Check(element != null && (int)element.GetCurrentPropertyValue(30002) == fixture.Target.Pid &&
                        element.GetRuntimeId().SequenceEqual(item.node.GetRuntimeId()) &&
                        !(bool)element.GetCurrentPropertyValue(30019) && (bool)element.GetCurrentPropertyValue(30010),
                        "COM 和托管 UIA 的夹具身份或状态不匹配");
                    pattern = element.GetCurrentPattern(expand ? 10005 : 10010);
                    prepare = clock.Elapsed.TotalMilliseconds;
                    (call, observed, unchanged) = TimePattern(fixture, field, desired, round == 0,
                        expand ? (Action)((TimingExpand)pattern).Expand : ((TimingSelect)pattern).Select);
                }
                finally
                {
                    if (pattern != null)
                        Marshal.ReleaseComObject(pattern);
                    if (element != null)
                        Marshal.ReleaseComObject(element);
                    if (!expand)
                    {
                        Marshal.ReleaseComObject(condition);
                        Marshal.ReleaseComObject(label);
                    }
                    Marshal.ReleaseComObject(type);
                    Marshal.ReleaseComObject(comRoot);
                }
            }
            double total = clock.Elapsed.TotalMilliseconds;
            Check(fixture.Wait(field, desired)[field] == desired, "夹具状态未变化");
            log.WriteLine(string.Join(",", new[] { fixture.Family, operation, route, Number(round + 1),
                Measure(prepare), Measure(call), Measure(verify), Measure(total), Measure(observed),
                double.IsNaN(observed) ? "" : Number(unchanged) }));
        }
        finally { session.End(); }
    }

    // 首轮从夹具的独立 IPC 通道观察状态，对照提供者发生变化和客户端返回的时间。
    static (double call, double observed, int unchanged) TimePattern(Fixture fixture, Field field, int desired, bool observe, Action action)
    {
        var clock = new Stopwatch();
        using var start = new ManualResetEventSlim(false);
        Task<(double observed, int unchanged)> observer = observe ? Task.Run(() =>
        {
            start.Wait();
            int unchanged = 0;
            do
            {
                if (fixture.Read()[field] == desired)
                    return (clock.Elapsed.TotalMilliseconds, unchanged);
                unchanged++;
                Thread.Sleep(30);
            } while (clock.ElapsedMilliseconds < 4500);
            return (double.NaN, unchanged);
        }) : null;
        clock.Start();
        start.Set();
        try
        {
            action();
            double elapsed = clock.Elapsed.TotalMilliseconds;
            var (observed, unchanged) = observer == null ? (double.NaN, 0) : observer.GetAwaiter().GetResult();
            return (elapsed, observed, unchanged);
        }
        finally { observer?.GetAwaiter().GetResult(); }
    }

    static string Measure(double value) => double.IsNaN(value) ? "" : value.ToString("F2", CultureInfo.InvariantCulture);

    // 接口槽位来自 Windows SDK UIAutomationClient.h。仅用于对照，不构成产品投递路径。
    [ComImport, Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface TimingAutomation
    {
        void _VtblGap1_3();
        TimingElement ElementFromHandle(IntPtr window);
        void _VtblGap2_16();
        TimingCondition CreatePropertyCondition(int property, [MarshalAs(UnmanagedType.Struct)] object value);
        void _VtblGap3_1();
        TimingCondition CreateAndCondition(TimingCondition first, TimingCondition second);
        void _VtblGap4_32();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAutoSetFocus();
        void SetAutoSetFocus([MarshalAs(UnmanagedType.Bool)] bool enabled);
        uint GetConnectionTimeout();
        void SetConnectionTimeout(uint milliseconds);
        uint GetTransactionTimeout();
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface TimingCondition
    {
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface TimingElement
    {
        void _VtblGap1_1();
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] GetRuntimeId();
        TimingElement FindFirst(int scope, TimingCondition condition);
        void _VtblGap2_4();
        [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int property);
        void _VtblGap3_5();
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int pattern);
    }

    [ComImport, Guid("619be086-1f4e-4ee4-bafa-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface TimingExpand
    {
        void Expand();
    }

    [ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface TimingSelect
    {
        void Select();
    }
}
