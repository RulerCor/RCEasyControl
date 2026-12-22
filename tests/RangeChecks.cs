using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

// Build with build.ps1 -ManagedOnly -TestMain RangeChecks -TestSources tests/RangeChecks.cs.
// Run RangeChecks.exe in a Windows desktop session. --probe exercises only the WPF providers.
static class RangeChecks
{
    const string Title = "RCEasyControl range fixture";
    const string RangeName = "Writable range", ReadOnlyName = "Read-only range", DisabledName = "Disabled range";
    const string ScrollName = "Two-axis scroll", HorizontalName = "Horizontal-only scroll";
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly CancellationToken NoCancel = CancellationToken.None;

    [MTAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.SequenceEqual(new[] { "--fixture" }))
            {
                var sta = new Thread(RunFixture);
                sta.SetApartmentState(ApartmentState.STA);
                sta.Start();
                sta.Join();
            }
            else
            {
                bool probeOnly = args.SequenceEqual(new[] { "--probe" });
                Check(args.Length == 0 || probeOnly, "Usage: RangeChecks.exe [--probe]");
                using (var fixture = new Fixture())
                    Probe(fixture);
                if (!probeOnly)
                    using (var fixture = new Fixture())
                        Exercise(fixture);
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static void Probe(Fixture f)
    {
        var root = AutomationElement.FromHandle(f.Target.H);
        Check(root.Current.ProcessId == f.Target.Pid, "fixture UIA process identity");
        AutomationElement Find(string name)
        {
            var element = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
            Check(element != null, "fixture has no UIA element named " + name);
            return element;
        }

        var before = f.Read();
        var slider = (RangeValuePattern)Find(RangeName).GetCurrentPattern(RangeValuePattern.Pattern);
        Check(!slider.Current.IsReadOnly && slider.Current.Minimum == 20 && slider.Current.Maximum == 80, "writable slider provider");
        var readOnly = (RangeValuePattern)Find(ReadOnlyName).GetCurrentPattern(RangeValuePattern.Pattern);
        Check(readOnly.Current.IsReadOnly, "read-only slider provider");
        Check(!Find(DisabledName).Current.IsEnabled, "disabled slider provider");
        var scroller = (ScrollPattern)Find(ScrollName).GetCurrentPattern(ScrollPattern.Pattern);
        Check(scroller.Current.VerticallyScrollable && scroller.Current.HorizontallyScrollable, "two-axis scroll provider");
        var horizontal = (ScrollPattern)Find(HorizontalName).GetCurrentPattern(ScrollPattern.Pattern);
        Check(horizontal.Current.HorizontallyScrollable && !horizontal.Current.VerticallyScrollable, "horizontal-only scroll provider");
        Check(before.Horizontal > 0, "fixture horizontal offset must start above zero");

        var timer = Stopwatch.StartNew();
        slider.SetValue(60);
        f.Wait(s => Close(s.Range, 60), "direct slider receipt");
        scroller.SetScrollPercent(ScrollPattern.NoScroll, 60);
        var after = f.Wait(s => Close(s.Range, 60) && Close(s.Vertical, 60), "direct UIA provider receipt");
        Check(after.Horizontal == before.Horizontal && after.RangeChanges > before.RangeChanges &&
            after.ScrollChanges > before.ScrollChanges, "UIA probe receipt or horizontal offset");
        Console.WriteLine("PASS WPF/UIA probe, independent receipts in {0} ms", timer.ElapsedMilliseconds);
    }

    static void Exercise(Fixture f)
    {
        var normal = new Session(f.Target, false, false, false, false);
        var strict = new Session(f.Target, true, false, false, false);
        var times = new Dictionary<string, List<long>> { ["range"] = new List<long>(), ["scroll"] = new List<long>() };
        try
        {
            var initial = Read(normal);
            var start = f.Read();
            Numeric(initial, RangeName, "range", 20, 80, start.Range);
            Numeric(initial, ScrollName, "scroll", 0, 100, start.Vertical);
            Denied(normal, initial, ReadOnlyName, "range");
            Denied(normal, Read(normal), DisabledName, "range");
            Denied(normal, Read(normal), HorizontalName, "scroll");
            f.Unchanged(start);

            foreach (var op in times.Keys)
            {
                string name = op == "range" ? RangeName : ScrollName;
                var frame = Read(strict);
                var step = Build(Find(frame, name), "60");
                bool asked = false;
                Reject(() => Act(strict, frame, step, _ => { asked = true; return Task.FromResult(true); }), "已按仅后台要求暂停");
                Check(!asked, "strict mode reached confirmation for " + op);
                Reject(() => Desktop.Apply(frame.View, step, NoCancel, strict: true), "定向消息");
                f.Unchanged(start);
            }
            Console.WriteLine("PASS strict Session.Act and Desktop.Apply, disabled/read-only ranges, horizontal-only scroll");

            var invalid = new[] { "NaN", "Infinity", "-Infinity", "1e309" };
            foreach (var name in new[] { RangeName, ScrollName })
            {
                var item = Find(Read(normal), name);
                var low = item.op == "range" ? "19.99" : "-1";
                var high = item.op == "range" ? "80.01" : "100.01";
                foreach (string input in invalid.Concat(new[] { low, high }))
                {
                    var frame = Read(normal);
                    var live = Find(frame, name);
                    bool asked = false;
                    Reject(() => Act(normal, frame, Build(live, input), _ => { asked = true; return Task.FromResult(true); }),
                        input == low || input == high ? "范围" : "数值");
                    Check(!asked, "invalid input reached confirmation: " + input);
                    Reject(() => Desktop.Parse(frame.View, Command(live, input)));
                }
            }
            f.Unchanged(start);
            Console.WriteLine("PASS out-of-range and non-finite numbers through both command forms");

            void Write(string name, string text, bool parse)
            {
                var frame = Read(normal);
                var item = Find(frame, name);
                var step = parse ? Desktop.Parse(frame.View, Command(item, text)) : Build(item, text);
                Check(step.id == item.id && step.op == item.op && step.text == text, "step mapping for " + name);
                double value = double.Parse(text, Invariant);
                var before = f.Read();
                var timer = Stopwatch.StartNew();
                bool confirmed = false;
                var result = Act(normal, frame, step, review =>
                {
                    Check(!confirmed && review.Control == item && review.Snapshot == frame, "confirmation target for " + name);
                    confirmed = true;
                    return Task.FromResult(true);
                });
                var after = f.Wait(s => Close(name == RangeName ? s.Range : s.Vertical, value), name + " receipt " + text);
                times[item.op].Add(timer.ElapsedMilliseconds);
                Check(confirmed && !result.FocusChanged, "confirmation or foreground changed for " + name);
                Check(after.Horizontal == before.Horizontal, "vertical scroll moved the horizontal axis");
                if (name == RangeName)
                {
                    Check(after.RangeChanges > before.RangeChanges && after.ScrollChanges == before.ScrollChanges,
                        "range action did not exclusively change the slider");
                    Numeric(result, name, "range", 20, 80, value);
                }
                else
                {
                    Check(after.ScrollChanges > before.ScrollChanges && after.RangeChanges == before.RangeChanges,
                        "scroll action did not exclusively change the scroll viewer");
                    Numeric(result, name, "scroll", 0, 100, value);
                }
            }
            Write(RangeName, "60", false);
            Write(RangeName, "20", true);
            Write(RangeName, "80", true);
            Write(RangeName, "60", true);
            Write(ScrollName, "60", false);
            Write(ScrollName, "0", true);
            Write(ScrollName, "100", true);
            Write(ScrollName, "60", true);
            Write(ScrollName, "35.5", true);

            Changed(f, normal, RangeName, "tighten", "65", s => Close(s.Range, 60));
            Changed(f, normal, RangeName, "disable", "45", s => Close(s.Range, 60));
            Denied(normal, Read(normal), RangeName, "range");
            Changed(f, normal, ScrollName, "rename-scroll", "25", s => Close(s.Vertical, 35.5));
            Changed(f, normal, "Renamed scroll", "disable-scroll", "25", s => Close(s.Vertical, 35.5));
            Denied(normal, Read(normal), "Renamed scroll", "scroll");
            Console.WriteLine("PASS range/scroll writes, inclusive endpoints, horizontal preservation and post-confirmation changes");
            foreach (var pair in times)
            {
                var samples = pair.Value.OrderBy(n => n).ToArray();
                double median = (samples[(samples.Length - 1) / 2] + samples[samples.Length / 2]) / 2.0;
                Console.WriteLine("{0} Session.Act + receipt, n={1}, min/median/max {2}/{3:F1}/{4} ms",
                    pair.Key, samples.Length, samples.First(), median, samples.Last());
            }
        }
        finally
        {
            normal.End();
            strict.End();
        }
    }

    static void Changed(Fixture f, Session session, string name, string command, string value, Func<Receipt, bool> expected)
    {
        var frame = Read(session);
        var step = Build(Find(frame, name), value);
        Receipt changed = null;
        Reject(() => Act(session, frame, step, _ =>
        {
            changed = f.Read(command);
            return Task.FromResult(true);
        }), "变动");
        Check(changed != null && expected(changed), "fixture did not preserve value during " + command);
        f.Unchanged(changed);
    }

    static void Denied(Session session, Frame frame, string name, string op)
    {
        var item = Find(frame, name);
        Check(string.IsNullOrEmpty(item.op), name + " announced an action");
        Reject(() => Act(session, frame, new Step { id = item.id, op = op, text = "60" }, _ => Task.FromResult(true)), "不匹配");
    }

    static Frame Read(Session session) => session.Read(false, false, NoCancel).GetAwaiter().GetResult();
    static Frame Act(Session session, Frame frame, Step step, Func<Review, Task<bool>> confirm) =>
        session.Act(frame, step, null, false, confirm, NoCancel).GetAwaiter().GetResult();
    static Item Find(Frame frame, string name) => frame.View.items.Single(i => i.name == name);
    static Step Build(Item item, string text) => new Step { id = item.id, op = item.op, text = text };
    static string Command(Item item, string text) => (item.op == "range" ? "调节" : "滚动到") + " #" + item.id + " " + text;

    static void Numeric(Frame frame, string name, string op, double minimum, double maximum, double position)
    {
        var item = Find(frame, name);
        Check(item.op == op && !item.direct && item.minimum == minimum && item.maximum == maximum &&
            item.position.HasValue && Close(item.position.Value, position), "UIA projection for " + name);
    }

    static bool Close(double left, double right) => Math.Abs(left - right) < 0.001;
    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }
    static void Reject(Action operation, string reason = null)
    {
        try
        {
            operation();
        }
        catch (Exception e) when (e.GetType() == typeof(Exception) && (reason == null || e.Message.Contains(reason))) { return; }
        throw new InvalidOperationException("Expected product rejection " + reason);
    }

    sealed class Receipt
    {
        internal readonly double Range, Vertical, Horizontal;
        internal readonly int RangeChanges, ScrollChanges;
        internal readonly string Raw;

        internal Receipt(string line)
        {
            Raw = line;
            var fields = line.Split(' ');
            Check(fields.Length == 6, "malformed fixture receipt: " + line);
            Check(fields[5] == "0", "fixture window was activated");
            Range = double.Parse(fields[0], Invariant);
            Vertical = double.Parse(fields[1], Invariant);
            Horizontal = double.Parse(fields[2], Invariant);
            RangeChanges = int.Parse(fields[3], Invariant);
            ScrollChanges = int.Parse(fields[4], Invariant);
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly Target Target;

        internal Fixture()
        {
            using (var self = Process.GetCurrentProcess())
            {
                child = Process.Start(new ProcessStartInfo(self.MainModule.FileName, "--fixture")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true
                });
            }
            try
            {
                IntPtr hwnd = new IntPtr(long.Parse(Line(), Invariant));
                Target = new Target { H = hwnd, Pid = child.Id, Start = Native.Start(child.Id), Title = Title, Exe = "RangeChecks" };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }

        string Line()
        {
            var line = child.StandardOutput.ReadLineAsync();
            Check(line.Wait(8000), "fixture response timed out");
            Check(line.Result != null, "fixture exited before replying");
            return line.Result;
        }

        internal Receipt Read(string command = "read")
        {
            child.StandardInput.WriteLine(command);
            child.StandardInput.Flush();
            return new Receipt(Line());
        }

        internal Receipt Wait(Func<Receipt, bool> predicate, string label)
        {
            var timer = Stopwatch.StartNew();
            Receipt receipt;
            do
            {
                receipt = Read();
                if (predicate(receipt))
                    return receipt;
                Thread.Sleep(20);
            } while (timer.ElapsedMilliseconds < 2000);
            throw new InvalidOperationException(label + ", last receipt " + receipt.Raw);
        }

        internal void Unchanged(Receipt before)
        {
            Thread.Sleep(75); // Let provider-posted changes, including transient writes, reach the fixture event counters.
            var after = Read();
            Check(before.Raw == after.Raw, "rejected action changed fixture receipt: " + before.Raw + " -> " + after.Raw);
        }

        public void Dispose()
        {
            using (child)
            {
                if (child.HasExited)
                    return;
                child.StandardInput.Close();
                if (!child.WaitForExit(2000))
                {
                    child.Kill();
                    child.WaitForExit(2000);
                }
            }
        }
    }

    static T Named<T>(T control, string name) where T : FrameworkElement
    {
        AutomationProperties.SetName(control, name);
        return control;
    }

    static void RunFixture()
    {
        var slider = Named(new Slider { Minimum = 20, Maximum = 80, Value = 30, Height = 29, Focusable = false }, RangeName);
        var readOnly = Named(new ReadOnlySlider { Minimum = 20, Maximum = 80, Value = 37, Height = 29, Focusable = false }, ReadOnlyName);
        var disabled = Named(new Slider { Minimum = 20, Maximum = 80, Value = 43, IsEnabled = false, Height = 29, Focusable = false }, DisabledName);
        var scroll = Named(new ScrollViewer
        {
            Height = 130,
            Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Visible,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            Content = new Border { Width = 1450, Height = 1130 }
        }, ScrollName);
        var horizontal = Named(new ScrollViewer
        {
            Height = 56,
            Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Visible,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { Width = 1450, Height = 25 }
        }, HorizontalName);
        var panel = new StackPanel { Margin = new Thickness(14) };
        foreach (var control in new FrameworkElement[] { slider, readOnly, disabled, scroll, horizontal })
            panel.Children.Add(control);
        var host = new HwndSource(new HwndSourceParameters(Title, 420, 370)
        {
            WindowStyle = unchecked((int)0x80C80000), // WS_POPUP | WS_CAPTION | WS_SYSMENU
            ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
        });
        using (host)
            RunHost(host, panel, slider, readOnly, disabled, scroll, horizontal);
    }

    static void RunHost(HwndSource host, StackPanel panel, Slider slider, ReadOnlySlider readOnly, Slider disabled,
        ScrollViewer scroll, ScrollViewer horizontal)
    {
        var dispatcher = host.Dispatcher;
        int rangeChanges = 0, scrollChanges = 0, activations = 0;
        foreach (var control in new System.Windows.Controls.Primitives.RangeBase[] { slider, readOnly, disabled })
            control.ValueChanged += (_, __) => rangeChanges++;
        foreach (var viewer in new[] { scroll, horizontal })
            viewer.ScrollChanged += (_, e) =>
            {
                if (e.VerticalChange != 0 || e.HorizontalChange != 0)
                    scrollChanges++;
            };
        var hwnd = host.Handle;
        host.AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
        {
            if (msg == 0x0006 && (wp.ToInt64() & 0xffff) != 0)
                activations++; // WM_ACTIVATE
            if (msg == 0x0046)
            { // WM_WINDOWPOSCHANGING
                var position = Marshal.PtrToStructure<WindowPosition>(lp);
                position.Flags |= 0x0010; // SWP_NOACTIVATE, including provider-triggered positioning.
                Marshal.StructureToPtr(position, lp, false);
            }
            if (msg == 0x0021)
            { // WM_MOUSEACTIVATE
                handled = true;
                return new IntPtr(3); // MA_NOACTIVATE
            }
            return IntPtr.Zero;
        });
        panel.Loaded += (_, __) => scroll.ScrollToHorizontalOffset(137);
        host.RootVisual = panel;
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            Console.WriteLine(hwnd.ToInt64().ToString(Invariant));
            Task.Run(() =>
            {
                try
                {
                    string line;
                    while ((line = Console.ReadLine()) != null)
                    {
                        string command = line;
                        string receipt = dispatcher.Invoke(() =>
                        {
                            switch (command)
                            {
                                case "read":
                                    break;
                                case "tighten":
                                    slider.Maximum = 62;
                                    break;
                                case "disable":
                                    slider.IsEnabled = false;
                                    break;
                                case "rename-scroll":
                                    AutomationProperties.SetName(scroll, "Renamed scroll");
                                    break;
                                case "disable-scroll":
                                    scroll.IsEnabled = false;
                                    break;
                                default:
                                    throw new InvalidOperationException("Unknown fixture command");
                            }
                            return string.Format(Invariant, "{0:R} {1:R} {2:R} {3} {4} {5}", slider.Value,
                                scroll.VerticalOffset / scroll.ScrollableHeight * 100, scroll.HorizontalOffset,
                                rangeChanges, scrollChanges, activations);
                        }, DispatcherPriority.ApplicationIdle);
                        Console.WriteLine(receipt);
                    }
                }
                catch (Exception e) { Console.Error.WriteLine(e); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
        }));
        // UIAutomationCore can request activation even on a WS_EX_NOACTIVATE window.
        // Veto that request on the fixture's own STA and confirm WM_ACTIVATE never arrives.
        Hook guard = (code, wParam, lParam) => code == 5 && wParam == hwnd // HCBT_ACTIVATE
            ? new IntPtr(1) : CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        IntPtr hook = SetWindowsHookEx(5, guard, IntPtr.Zero, GetCurrentThreadId()); // WH_CBT, this thread only
        if (hook == IntPtr.Zero)
            throw new Win32Exception();
        try
        {
            Native.ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
            Dispatcher.Run();
        }
        finally { UnhookWindowsHookEx(hook); GC.KeepAlive(guard); }
    }

    // WPF's ProgressBar provides a read-only RangeValue pattern. Use slider control type
    // so the test reaches the product's read-only check for sliders.
    sealed class ReadOnlySlider : ProgressBar
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        sealed class Peer : ProgressBarAutomationPeer
        {
            internal Peer(ProgressBar owner) : base(owner) { }
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowPosition
    {
        internal IntPtr Hwnd, InsertAfter;
        internal int X, Y, Width, Height;
        internal uint Flags;
    }

    delegate IntPtr Hook(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, Hook hook, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
}
