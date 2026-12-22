using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

// 通过 PrivateRun.exe 启动。该程序只读取自建控件，也不加载任何画面组件。
static class FormPrivacyChecks
{
    const string Heading = "窗体隐私测试", InitialName = "测试按钮", NewName = "已改名按钮";
    const string Sample = "fixture-value-41", ChangedSample = "fixture-value-42";
    static readonly CancellationToken None = CancellationToken.None;

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var name = new StringBuilder(128);
            Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
                name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal), "请通过 PrivateRun 启动。");
            if (args.Length == 2 && args[0] == "--fixture")
                RunFixture(int.Parse(args[1], CultureInfo.InvariantCulture));
            else if (args.Length == 2 && args[0] == "--foreign")
                RunForeign(ParseHandle(args[1]));
            else
            {
                Check(!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RCEasyControl.Capture.dll")) &&
                    !File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RCEasyControl.Graphics.dll")), "测试目录不能有画面组件。");
                bool baseline = args.SequenceEqual(new[] { "--baseline" });
                Check(args.Length == 0 || baseline, "未知参数。");
                using (var fixture = new Fixture(4))
                {
                    CheckPrivacy(fixture, baseline);
                    Measure(fixture, 4);
                    fixture.Command("slow-name");
                    Measure(fixture, 4, "名称提供器另等 15 ms，");
                }
                using (var fixture = new Fixture(84))
                    Measure(fixture, 84);
                CheckLimit();
                Console.WriteLine("通过窗体隐私与回退测试。");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void CheckPrivacy(Fixture fixture, bool baseline)
    {
        var t = fixture.Target;
        var original = Desktop.Scan(t, false, None);
        var button = original.items.Single(i => i.name == InitialName);
        Check(original.classic && button.op == "press" && !button.bounds.IsEmpty &&
            original.items.All(i => !i.name.Contains(Sample)), "经典观察保留按钮和边界，并且不返回编辑值。");

        fixture.Command("reset");
        Desktop.CheckCapture(t, None);
        var counts = fixture.Counts();
        Check((baseline ? counts[0] > 0 : counts[0] == 0) && counts[1] > 0 && counts[2] >= 2,
            "名称、MSAA 状态或两轮原生密码探测的调用次数异常。");
        Console.WriteLine("4 控件检查调用次数：名称 {0}，MSAA 状态 {1}，密码字符探测 {2}。", counts[0], counts[1], counts[2]);

        fixture.Command("change");
        Desktop.CheckCapture(t, None);
        var refreshed = Desktop.Scan(t, false, None);
        Check(refreshed.items.Any(i => i.name == NewName && i.id == button.id && i.bounds == button.bounds) &&
            refreshed.items.All(i => i.name != InitialName && !i.name.Contains(ChangedSample)), "名称变化未反映到新视图，或编辑值被读出。");
        Reject(() => Desktop.Direct(original, new Step { id = button.id, op = "press" }), "界面有变动");

        foreach (string protection in new[] { "style", "mask", "state", "hidden-state", "root-state" })
        {
            // 同一目标在两次检查之间变化，后一轮必须独自发现密码信号。
            Desktop.CheckCapture(t, None);
            fixture.Command(protection);
            Reject(() => Desktop.CheckCapture(t, None), Desktop.Password);
            Reject(() => Native.Shot(t, None), Desktop.Password);
            Reject(() => Desktop.Scan(t, true, None), Desktop.Password);
            fixture.Command("clear");
        }
        Console.WriteLine("通过编辑值变化、名称重校验、密码样式、独立掩码、可见及隐藏 MSAA PROTECTED、根状态。");
        if (!baseline)
        {
            fixture.Command("insert-on-state");
            Reject(() => Desktop.CheckCapture(t, None), "控件发生变化");
            Reject(() => Desktop.CheckCapture(t, None), Desktop.Password);
            fixture.Command("remove-inserted");
            Desktop.CheckCapture(t, None);
            Console.WriteLine("通过读取进行中插入受保护控件、后续拒绝与恢复。");
        }

        fixture.Command("panel");
        Check(!Desktop.Scan(t, false, None).classic, "未知子类应回退至 UI 自动化。");
        Desktop.CheckCapture(t, None);
        fixture.Command("panel-mask");
        Reject(() => Desktop.CheckCapture(t, None), Desktop.Password);
        fixture.Command("clear");
        fixture.Command("no-panel");
        Check(Desktop.Scan(t, false, None).classic, "移除不支持的子控件后应恢复经典路径。");

        using (var foreign = Start("--foreign " + FormatHandle(t.H)))
        {
            try
            {
                var h = ParseHandle(Reply(foreign));
                Check(Native.GetWindowThreadProcessId(h, out int pid) != 0 && pid == foreign.Id &&
                    Native.GetAncestor(h, 1) == t.H && !Native.Owns(t, h) && !Native.CheckChildren(t, None), "跨进程子 HWND 未正确就位。");
                Reject(() => Desktop.CheckCapture(t, None), "其他进程");
            }
            finally { Stop(foreign); }
        }
        Desktop.CheckCapture(t, None);
        var wrongStart = new Target { H = t.H, Pid = t.Pid, Start = t.Start - 1 };
        var wrongPid = new Target { H = t.H, Pid = 0, Start = t.Start };
        Reject(() => Desktop.CheckCapture(wrongStart, None), "身份改变");
        Reject(() => Desktop.CheckCapture(wrongPid, None), "身份改变");
        string affinity = fixture.Request("protect-frame");
        if (affinity == "protected" || affinity == "unknown")
            Reject(() => Native.CheckedShot(t, None), "窗口受保护或无法确认画面权限");
        if (affinity == "protected")
            fixture.Command("unprotect-frame");
        Console.WriteLine(affinity == "protected" ? "通过受保护窗口的画面权限拒绝。" : affinity == "unknown" ?
            "通过无法确认画面权限时的拒绝。" : "隔离桌面无法设置显示亲和性，跳过该项实测。");
        Console.WriteLine("通过未知子类回退、回退中的密码检查、外部进程子窗口拒绝和目标身份校验。");

        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            Cancelled(() => Desktop.CheckCapture(t, cancellation.Token), cancellation.Token);
            Cancelled(() => Native.CheckedShot(t, cancellation.Token), cancellation.Token);
        }
        using (var cancellation = new CancellationTokenSource())
        {
            fixture.Command("stall");
            var read = Task.Run(() => Desktop.CheckCapture(t, cancellation.Token));
            Check(Reply(fixture.Process) == "busy", "未进入正在进行的 MSAA 读取。");
            cancellation.Cancel();
            Cancelled(() => read.GetAwaiter().GetResult(), cancellation.Token);
            Check(Reply(fixture.Process) == "idle", "暂缓的 MSAA 读取未恢复。");
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    Desktop.CheckCapture(t, None);
                    break;
                }
                catch (Exception error) when (error.Message.Contains("仍在等待") && deadline.ElapsedMilliseconds < 3000)
                {
                    Thread.Sleep(20);
                }
            }
        }
        Console.WriteLine("通过提前取消、MSAA 正在响应时取消和同一目标恢复。");
    }

    static void CheckLimit()
    {
        using (var fixture = new Fixture(Desktop.MaxItems + 4))
        {
            var t = fixture.Target;
            var over = Desktop.Scan(t, false, None);
            Check(over.classic && over.truncated && over.items.Count == Desktop.MaxItems, "经典投影上限异常。");
            Reject(() => Desktop.CheckCapture(t, None), Desktop.Incomplete);
            fixture.Command("sparse");
            var atLimit = Desktop.Scan(t, false, None);
            Check(atLimit.classic && !atLimit.truncated && atLimit.items.Count == Desktop.MaxItems, "隐藏、空白控件应从投影计数排除。");
            Desktop.CheckCapture(t, None);
            fixture.Command("one-more");
            Reject(() => Desktop.CheckCapture(t, None), Desktop.Incomplete);
            Console.WriteLine("通过经典控件投影上限、稀疏窗体验证和新增名称后重新拒绝。");
        }
    }

    static void Measure(Fixture fixture, int count, string condition = "")
    {
        var t = fixture.Target;
        var view = Desktop.Scan(t, false, None);
        Check(view.classic && view.items.Count == count, "性能样本没有走经典路径或控件数不符。");
        for (int i = 0; i < 6; i++)
            Desktop.CheckCapture(t, None);
        var samples = new double[51];
        var timer = new Stopwatch();
        for (int i = 0; i < samples.Length; i++)
        {
            timer.Restart();
            Desktop.CheckCapture(t, None);
            timer.Stop();
            samples[i] = timer.Elapsed.TotalMilliseconds;
        }
        Array.Sort(samples);
        Console.WriteLine("{0}{1} 控件 CheckCapture，{2} 次，p50 {3:F3} ms，p95 {4:F3} ms。", condition, count, samples.Length,
            samples[samples.Length / 2], samples[(int)Math.Ceiling(samples.Length * .95) - 1]);
    }

    static void RunFixture(int count)
    {
        Forms.Application.EnableVisualStyles();
        using (var root = new FixtureForm())
        {
            var edit = new ProbeEdit { AccessibleName = "测试输入框", Text = Sample, Bounds = new Rectangle(10, 8, 150, 24) };
            var button = new ProbeButton { AccessibleName = InitialName, Text = InitialName, Bounds = new Rectangle(168, 8, 130, 24) };
            var labels = Enumerable.Range(0, count - 2).Select(i => new Forms.Label
            {
                Text = "测试标签 " + i,
                Bounds = new Rectangle(10 + 69 * (i % 10), 45 + 18 * (i / 10), 68, 17)
            }).ToArray();
            using (var panel = new Forms.Panel { Location = new Point(307, 8), Size = new Size(150, 30) })
            {
                var nested = new ProbeEdit { AccessibleName = "嵌套测试框", Bounds = new Rectangle(2, 2, 130, 23) };
                ProbeButton inserted = null;
                panel.Controls.Add(nested);
                root.Controls.AddRange(new Forms.Control[] { edit, button });
                root.Controls.AddRange(labels);
                root.Shown += (_, __) =>
                {
                    Console.WriteLine(FormatHandle(root.Handle));
                    Task.Run(() => Serve(root, command =>
                    {
                        switch (command)
                        {
                            case "reset":
                                button.Names = button.States = edit.Masks = 0;
                                break;
                            case "counts":
                                return button.Names + " " + button.States + " " + edit.Masks;
                            case "change":
                                button.AccessibleName = NewName;
                                edit.Text = ChangedSample;
                                break;
                            case "style":
                                edit.UseSystemPasswordChar = true;
                                break;
                            case "mask":
                                edit.Masked = true;
                                break;
                            case "state":
                                button.Protected = true;
                                break;
                            case "hidden-state":
                                button.Protected = true;
                                button.Hide();
                                break;
                            case "root-state":
                                root.Protected = true;
                                break;
                            case "clear":
                                edit.UseSystemPasswordChar = edit.Masked = nested.Masked = button.Protected = root.Protected = false;
                                button.Show();
                                break;
                            case "panel":
                                root.Controls.Add(panel);
                                break;
                            case "panel-mask":
                                nested.Masked = true;
                                break;
                            case "no-panel":
                                root.Controls.Remove(panel);
                                break;
                            case "stall":
                                button.Stall = true;
                                break;
                            case "slow-name":
                                button.NameDelay = 15;
                                break;
                            case "insert-on-state":
                                button.DuringState = () =>
                                {
                                    inserted = new ProbeButton { Protected = true, Text = "新建敏感控件" };
                                    root.Controls.Add(inserted);
                                };
                                break;
                            case "remove-inserted":
                                inserted.Dispose();
                                break;
                            case "protect-frame":
                                SetWindowDisplayAffinity(root.Handle, 0x11);
                                if (!GetWindowDisplayAffinity(root.Handle, out uint affinity))
                                    return "unknown";
                                return affinity != 0 ? "protected" : "unavailable";
                            case "unprotect-frame":
                                Check(SetWindowDisplayAffinity(root.Handle, 0), "无法清除测试窗口的显示亲和性。");
                                break;
                            case "sparse":
                                labels[0].Hide();
                                foreach (var label in labels.Skip(1).Take(3))
                                    label.Text = "   ";
                                break;
                            case "one-more":
                                labels[1].Text = "恢复的标签";
                                break;
                            default:
                                throw new InvalidOperationException("未知测试命令。" + string.Join(" ", command.Select(c => ((int)c).ToString("X4"))));
                        }
                        return "ok";
                    }));
                };
                Forms.Application.Run(root);
            }
        }
    }

    static void Serve(Forms.Form root, Func<string, string> request)
    {
        try
        {
            string command;
            // The parent may use CP 65001 even when this child starts without a console.
            // Accept the UTF-8 signature once, before the first ASCII fixture command.
            using var commands = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true), true);
            while ((command = commands.ReadLine()) != null)
                Console.WriteLine(root.Invoke(request, command));
        }
        catch (Exception error) { Console.WriteLine(error.GetBaseException().Message); }
        finally { root.BeginInvoke((Action)root.Close); }
    }

    static void RunForeign(IntPtr parent)
    {
        // 此子进程只使用同一隔离桌面上传来的测试父窗口。
        var child = CreateWindowEx(0, "Static", "外部测试子窗口", 0x50000000,
            5, 5, 100, 15, parent, new IntPtr(820), IntPtr.Zero, IntPtr.Zero);
        Check(child != IntPtr.Zero, "无法创建跨进程子控件。");
        using (var host = new Forms.Control())
        using (var context = new Forms.ApplicationContext())
        {
            var pump = host.Handle;
            Task.Run(() => { Console.ReadLine(); host.BeginInvoke((Action)context.ExitThread); });
            Console.WriteLine(FormatHandle(child));
            Forms.Application.Run(context);
        }
    }

    sealed class FixtureForm : Forms.Form
    {
        public bool Protected;
        public FixtureForm()
        {
            Text = Heading;
            ShowInTaskbar = false;
            ClientSize = new Size(712, 500);
        }
        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var value = base.CreateParams;
                value.ExStyle |= 0x08000080;
                return value;
            }
        }
        protected override Forms.AccessibleObject CreateAccessibilityInstance() => new RootProvider(this);
        sealed class RootProvider : Forms.Control.ControlAccessibleObject
        {
            readonly FixtureForm root;
            public RootProvider(FixtureForm root) : base(root) { this.root = root; }
            public override Forms.AccessibleStates State => root.Protected ? Forms.AccessibleStates.Protected : base.State;
        }
    }

    sealed class ProbeEdit : Forms.TextBox
    {
        public bool Masked;
        public int Masks;
        protected override void WndProc(ref Forms.Message m)
        {
            if (m.Msg == 0xD2)
            {
                Masks++;
                if (Masked)
                {
                    m.Result = new IntPtr('*');
                    return;
                }
            }
            base.WndProc(ref m);
        }
    }

    sealed class ProbeButton : Forms.Button
    {
        public bool Protected, Stall;
        public int Names, States, NameDelay;
        public Action DuringState;
        protected override Forms.AccessibleObject CreateAccessibilityInstance() => new ButtonProvider(this);
        sealed class ButtonProvider : Forms.Control.ControlAccessibleObject
        {
            readonly ProbeButton button;
            public ButtonProvider(ProbeButton button) : base(button) { this.button = button; }
            public override Forms.AccessibleRole Role => Forms.AccessibleRole.PushButton;
            public override string Name
            {
                get
                {
                    button.Names++;
                    if (button.NameDelay != 0)
                        Thread.Sleep(button.NameDelay);
                    return button.AccessibleName;
                }
                set
                {
                    button.AccessibleName = value;
                }
            }
            public override Forms.AccessibleStates State
            {
                get
                {
                    button.States++;
                    var duringState = button.DuringState;
                    button.DuringState = null;
                    duringState?.Invoke();
                    if (button.Stall)
                    {
                        button.Stall = false;
                        Console.WriteLine("busy");
                        Thread.Sleep(400);
                        Console.WriteLine("idle");
                    }
                    return button.Protected ? Forms.AccessibleStates.Protected : Forms.AccessibleStates.None;
                }
            }
        }
    }

    sealed class Fixture : IDisposable
    {
        public readonly Process Process;
        public readonly Target Target;
        public Fixture(int count)
        {
            Process = Start("--fixture " + count.ToString(CultureInfo.InvariantCulture));
            try
            {
                Target = new Target
                {
                    H = ParseHandle(Reply(Process)),
                    Pid = Process.Id,
                    Start = Process.StartTime.ToUniversalTime().Ticks,
                    Title = Heading
                };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }
        public void Command(string request)
        {
            var reply = Request(request);
            Check(reply == "ok", "窗体测试命令失败。" + request + " → " + reply);
        }
        public int[] Counts() => Request("counts").Split(' ').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        public string Request(string command)
        {
            Process.StandardInput.WriteLine(command);
            Process.StandardInput.Flush();
            return Reply(Process);
        }
        public void Dispose()
        {
            try
            {
                Stop(Process);
            }
            finally { Process.Dispose(); }
        }
    }

    static Process Start(string args) => Process.Start(new ProcessStartInfo(typeof(FormPrivacyChecks).Assembly.Location, args)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        StandardOutputEncoding = new UTF8Encoding(false)
    });
    static void Stop(Process child)
    {
        child.StandardInput.Close();
        if (!child.WaitForExit(2000))
        {
            child.Kill();
            child.WaitForExit(2000);
        }
    }
    static string Reply(Process child)
    {
        var reply = child.StandardOutput.ReadLineAsync();
        Check(reply.Wait(6000) && reply.Result != null, "自建测试窗口没有响应。");
        return reply.Result;
    }
    static string FormatHandle(IntPtr h) => h.ToInt64().ToString(CultureInfo.InvariantCulture);
    static IntPtr ParseHandle(string text) => new IntPtr(long.Parse(text, CultureInfo.InvariantCulture));
    static void Reject(Action act, string message)
    {
        try
        {
            act();
        }
        catch (Exception error) when (error.Message.Contains(message)) { return; }
        throw new InvalidOperationException("预期拒绝原因：" + message);
    }
    static void Cancelled(Action act, CancellationToken token)
    {
        try
        {
            act();
        }
        catch (OperationCanceledException error) when (error.CancellationToken == token) { return; }
        throw new InvalidOperationException("读取没有按指定令牌取消。");
    }
    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(uint exStyle, string cls, string text, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr id, IntPtr instance, IntPtr parameter);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder data, int bytes, out int needed);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(IntPtr h, out uint affinity);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
}
