using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

static partial class TargetKeys
{
    static partial void FixtureForeground(ref IntPtr? result)
    {
        result = KeyChecks.Foreground;
    }
    static partial void FixtureActivity(ref uint? result)
    {
        result = KeyChecks.ActivityStamp();
    }
}

static class KeyChecks
{
    const string TextA = "甲😀乙\r\n第二行";
    const string TextB = "旁路🧪";
    const string FindName = "查找下一个";
    const int FindId = 311;
    const int EmGetSel = 0xB0, EmSetSel = 0xB1, EmSetPasswordChar = 0xCC;
    static readonly CancellationToken NoCancel = CancellationToken.None;
    static IntPtr foreground;
    static int inputEpoch;
    static bool changingInput;
    internal static IntPtr Foreground => Interlocked.CompareExchange(ref foreground, IntPtr.Zero, IntPtr.Zero);
    internal static uint ActivityStamp() => (uint)(changingInput ? Interlocked.Increment(ref inputEpoch) : Volatile.Read(ref inputEpoch));
    static void ForegroundAs(IntPtr hwnd) => Interlocked.Exchange(ref foreground, hwnd);

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            CheckPrivateDesktop();
            if (args.SequenceEqual(new[] { "--fixture" }))
            {
                ServeFixture();
                return 0;
            }
            Check(args.Length == 0, "请用 PrivateRun.exe 启动 KeyChecks.exe。");
            Parser();
            using (var f = new Fixture())
            {
                Selection(f);
                Guards(f);
                Shortcuts(f);
                TimeoutsAndParallelism(f);
            }
            Console.WriteLine("通过，真实自建原生窗口与隔离桌面上的键盘操作测试。");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetType().Name + "　" + e.Message);
            foreach (var line in (e.StackTrace ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Take(6))
                Console.Error.WriteLine(line);
            return 1;
        }
    }

    static void Parser()
    {
        Check(TargetKeys.Normalize(" shift ＋ CONTROL ＋ end ") == "Ctrl+Shift+End", "组合键顺序或全角分隔");
        Check(TargetKeys.Normalize("控制+行首") == "Ctrl+Home", "中文键名");
        Check(TargetKeys.Normalize("ctrl+a") == "Ctrl+A", "大小写规范化");
        foreach (string bad in new[] { null, "", "Ctrl++A", "CTRL+CONTROL+A", "Alt+F4", "Win+L", "Ctrl+Alt+Delete",
            "Ctrl+V", "Ctrl+C", "Ctrl+S", "Ctrl+P", "Ctrl+W", "Ctrl+Shift+Esc", "F12", "Shift+F", "a", "Ctrl+Z", "Enter",
            "Ctrl+A,Ctrl+F", "Ctrl+F\nCtrl+G", "Shift+Shift+Home" })
            Reject(() => TargetKeys.Normalize(bad), "不支持");
        Console.WriteLine("通过，键名解析、系统组合键、剪贴板及敏感组合键拒绝。");
    }

    static void Selection(Fixture f)
    {
        var frame = f.Scan();
        int edit = Find(frame, f.Edit), other = Find(frame, f.Other);
        void Apply(int id, string key, int start, int end)
        {
            var receipt = TargetKeys.EditSelection(frame, id, key, NoCancel);
            Check(receipt.Start == start && receipt.End == end, "选区回执 " + key);
        }
        var timer = Stopwatch.StartNew();
        Apply(edit, "Ctrl+A", 0, TextA.Length);
        f.Expect("edit", 0, TextA.Length);
        f.Expect("other", 0, 0);
        Apply(edit, "Ctrl+End", TextA.Length, TextA.Length);
        Apply(edit, "Ctrl+Shift+Home", 0, TextA.Length);
        Reject(() => Apply(edit, "Ctrl+Shift+End", TextA.Length, TextA.Length), "现有选区");
        Apply(edit, "Ctrl+Home", 0, 0);
        Apply(edit, "Ctrl+Shift+End", 0, TextA.Length);
        Reject(() => Apply(edit, "Home", 0, 0), "多行");
        Apply(other, "Ctrl+A", 0, TextB.Length);
        Apply(other, "End", TextB.Length, TextB.Length);
        Apply(other, "Shift+Home", 0, TextB.Length);
        Apply(other, "Home", 0, 0);
        f.Expect("other", 0, 0);
        f.Expect("edit", 0, TextA.Length);
        Check(f.Command("intact") == "1", "内容或焦点被修改，或投递了低层键盘/剪贴板消息");
        Console.WriteLine("通过，9 次后台选区操作累计 {0} ms，含 UIA 校验；覆盖 Unicode、多行、扩选和原生回读。", timer.ElapsedMilliseconds);
        Reject(() => TargetKeys.EditSelection(frame, other, "Shift+End", NoCancel, () => f.Command("move")), "插入点已变化");
        f.Expect("other", 1, 1);
        f.Command("long");
        var large = f.Scan(f.DecoyRoot);
        var entire = TargetKeys.EditSelection(large, Find(large, f.DecoyEdit), "Ctrl+A", NoCancel);
        Check(entire.Start == 0 && entire.End == 70002, "选区超过 16 位后未按实际位置读取");
        f.Expect("decoy", 0, 70002);
        f.Command("short");
        Console.WriteLine("通过，超过 65,535 个 UTF-16 码元的选区使用完整索引。");
    }

    static void Guards(Fixture f)
    {
        Frame fresh = f.Scan();
        int edit = Find(fresh, f.Edit), button = Find(fresh, f.Button);
        Action write = () => TargetKeys.EditSelection(fresh, edit, "Ctrl+A", NoCancel);
        Reject(() => TargetKeys.EditSelection(fresh, button, "Ctrl+A", NoCancel), "原生编辑框");
        Reject(() => TargetKeys.EditSelection(fresh, edit, "Ctrl+F", NoCancel), "后台仅支持");
        Reject(() => TargetKeys.EditSelection(fresh, edit + 900, "Ctrl+A", NoCancel), "控件编号");
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            RejectCanceled(() => TargetKeys.EditSelection(fresh, edit, "Ctrl+Home", cancel.Token));
        }
        using (var cancel = new CancellationTokenSource())
        {
            int marked = 0;
            RejectCanceled(() => TargetKeys.EditSelection(fresh, edit, "Ctrl+Home", cancel.Token,
                () => { marked++; cancel.Cancel(); }));
            Check(marked == 1, "未到达投递标记或重复标记");
        }
        string initial = f.Command("edit");
        ForegroundAs(f.Root);
        Reject(write, "前台");
        ForegroundAs(IntPtr.Zero);
        f.Command("disable");
        Reject(write, "变化");
        f.Command("enable");
        f.Command("minimize");
        Reject(write, "最小化");
        f.Command("restore");
        f.Command("mask");
        Reject(write, "密码");
        f.Command("unmask");
        Check(f.Command("edit") == initial, "拒绝前发送了选区消息");

        if (f.Command("protect") == "1")
        {
            Reject(write, "受保护");
            Check(f.Command("unprotect") == "1", "无法恢复夹具窗口保护状态");
            Console.WriteLine("通过，显示保护窗口拒绝。");
        }
        else
            Console.WriteLine("跳过，隔离桌面无法启用夹具窗口的显示保护。");

        fresh.View.created -= TimeSpan.FromMinutes(3);
        Reject(write, "过期");
        fresh = f.Scan();
        fresh.View.target.Pid++;
        Reject(write, "身份");
        fresh = f.Scan();
        fresh.View.target.Start++;
        Reject(write, "身份");
        var wrongRoot = f.Scan();
        wrongRoot.View.target.H = f.DecoyRoot;
        Reject(() => TargetKeys.EditSelection(wrongRoot, edit, "Ctrl+Home", NoCancel), "变化");
        using (var foreign = new Fixture())
        {
            var wrongProcess = f.Scan();
            wrongProcess.View.target = foreign.Scan().View.target;
            Reject(() => TargetKeys.EditSelection(wrongProcess, edit, "Ctrl+Home", NoCancel), "变化");
            Check(foreign.Command("writes") == "0", "其他进程收到选区写入");
        }
        var stale = f.Scan();
        int staleId = Find(stale, f.Other);
        f.Other = new IntPtr(long.Parse(f.Command("replace")));
        Reject(() => TargetKeys.EditSelection(stale, staleId, "Ctrl+A", NoCancel), "变化");
        Console.WriteLine("通过，失效观察、取消、前台、最小化、禁用、密码、进程及同进程错误窗口拒绝。");
    }

    static void Shortcuts(Fixture f)
    {
        using (var current = Process.GetCurrentProcess())
        {
            var binding = f.Binding(current.MainModule.FileName);
            Reject(() => new TargetKeys.Registration("Ctrl+F", current.MainModule.FileName, f.Class, FindId, "删除"),
                "敏感");
            var wrongBinding = f.Binding(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "另一应用.exe"));
            var frame = f.Scan();
            int edit = Find(frame, f.Edit), other = Find(frame, f.Other), button = Find(frame, f.Button);
            Task<TargetKeys.ShortcutReceipt> Run(TargetKeys.Registration entry, string keys, int focus, Func<Review, CancellationToken, Task<bool>> approve,
                CancellationToken ct) => TargetKeys.InvokeShortcutAsync(frame, button, focus, keys, entry, approve, ct);
            int asked = 0;
            Task<bool> Yes(Review review, CancellationToken ct)
            {
                Check(review.Control.id == button && review.Snapshot == frame &&
                    review.Message.Contains("Ctrl+F") && review.Message.Contains(FindName), "确认展示范围");
                asked++;
                return Task.FromResult(true);
            }
            Reject(() => Run(null, "Ctrl+F", edit, Yes, NoCancel).GetAwaiter().GetResult(), "本地登记");
            Reject(() => Run(binding, "Ctrl+G", edit, Yes, NoCancel).GetAwaiter().GetResult(), "本地登记");
            Reject(() => Run(wrongBinding, "Ctrl+F", edit, Yes, NoCancel).GetAwaiter().GetResult(), "登记不匹配");
            f.Command("duplicate");
            Reject(() => Run(binding, "Ctrl+F", edit, Yes, NoCancel).GetAwaiter().GetResult(), "登记不匹配");
            f.Command("unique");
            Check(asked == 0, "拒绝的键或应用进入确认");
            RejectCanceled(() => Run(binding, "Ctrl+F", edit, (_, __) => Task.FromResult(false), NoCancel).GetAwaiter().GetResult());

            f.Command("focus");
            ForegroundAs(f.Root);
            Reject(() => Run(binding, "Ctrl+F", other, Yes, NoCancel).GetAwaiter().GetResult(), "焦点");
            changingInput = true;
            try
            {
                Reject(() => Run(binding, "Ctrl+F", edit, Yes, NoCancel).GetAwaiter().GetResult(), "新的输入");
            }
            finally { changingInput = false; }
            Task<bool> RenameAfterApproval(Review review, CancellationToken ct)
            {
                var approved = Yes(review, ct);
                f.Command("rename");
                return approved;
            }
            Reject(() => Run(binding, "Ctrl+F", edit, RenameAfterApproval, NoCancel).GetAwaiter().GetResult(), "变化");
            f.Command("reset-name");
            Check(f.Command("clicks") == "0", "拒绝的操作发出了命令");

            ForegroundAs(IntPtr.Zero);
            using (var cancel = new CancellationTokenSource())
            {
                Task<bool> StopAfterApproval(Review review, CancellationToken ct)
                {
                    cancel.CancelAfter(100);
                    return Yes(review, ct);
                }
                RejectCanceled(() => Run(binding, "Ctrl+F", edit, StopAfterApproval, cancel.Token).GetAwaiter().GetResult());
            }
            Check(f.Command("clicks") == "0", "取消后发出了命令");

            Task<bool> ApproveAndReturn(Review review, CancellationToken ct)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(80).ConfigureAwait(false);
                    ForegroundAs(f.Root);
                });
                return Yes(review, ct);
            }
            var delivered = Run(binding, "Ctrl+F", edit, ApproveAndReturn, NoCancel).GetAwaiter().GetResult();
            Check(!delivered.FocusChanged && asked == 5 && f.Command("clicks") == "1" && f.Command("intact") == "1",
                "命令次数、焦点、内容或键盘消息发生变化");
            f.Command("focus-after");
            var focusShift = Run(binding, "Ctrl+F", edit, Yes, NoCancel).GetAwaiter().GetResult();
            Check(focusShift.FocusChanged && f.Command("clicks") == "2", "同窗口内命令引起的焦点变化未回报");
            f.Command("focus");
            ForegroundAs(IntPtr.Zero);
        }
        Console.WriteLine("通过，逐次确认、登记身份、焦点、模拟输入接管与真实原生命令单次投递。");
    }

    static void TimeoutsAndParallelism(Fixture f)
    {
        using (var current = Process.GetCurrentProcess())
        {
            var frame = f.Scan();
            int button = Find(frame, f.Button), edit = Find(frame, f.Edit);
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = TargetKeys.InvokeShortcutAsync(frame, button, edit, "Ctrl+F", f.Binding(current.MainModule.FileName),
                (_, __) => { reached.TrySetResult(true); return decision.Task; }, NoCancel);
            try
            {
                Check(Task.WhenAny(reached.Task, pending, Task.Delay(6000)).GetAwaiter().GetResult() == reached.Task,
                    "未进入待确认状态");
                Reject(() => TargetKeys.EditSelection(frame, edit, "Ctrl+Home", NoCancel), "已有键盘操作");
                var other = f.Scan(f.DecoyRoot);
                int otherId = Find(other, f.DecoyEdit);
                var result = TargetKeys.EditSelection(other, otherId, "Ctrl+A", NoCancel);
                Check(result.End == TextB.Length, "同进程另一个窗口无法独立执行");
                f.Expect("decoy", 0, TextB.Length);
            }
            finally
            {
                decision.TrySetResult(false);
                RejectCanceled(() => pending.GetAwaiter().GetResult());
            }
            f.Command("slow");
            var elapsed = Stopwatch.StartNew();
            RejectUncertain(() => TargetKeys.EditSelection(frame, edit, "Ctrl+Home", NoCancel));
            Check(elapsed.ElapsedMilliseconds < 1300, "消息等待超时未生效");
            f.Expect("edit", 0, 0);
            Check(f.Command("writes") == "6", "拒绝或超时引发重复投递");
        }
        Console.WriteLine("通过，同窗口互斥、另一窗口可用，迟到选区写入返回未核实且没有重发。");
    }

    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    static void Reject(Action action, string expected)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Check(e.Message.Contains(expected), "应拒绝「" + expected + "」，实际为「" + e.Message + "」。");
            return;
        }
        throw new InvalidOperationException("未拒绝「" + expected + "」。");
    }

    static void RejectCanceled(Action action)
    {
        try
        {
            action();
        }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("应在投递前取消。");
    }

    static void RejectUncertain(Action action)
    {
        try
        {
            action();
        }
        catch (TargetKeys.Uncertain) { return; }
        throw new InvalidOperationException("应返回未核实。");
    }

    static int Find(Frame frame, IntPtr hwnd) => frame.View.items.Single(i =>
        i.hwnd == hwnd || i.node != null && new IntPtr(i.node.Cached.NativeWindowHandle) == hwnd).id;

    static void CheckPrivateDesktop()
    {
        var name = new StringBuilder(256);
        Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
            name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Split('-').Last(), "N", out _), "必须在 PrivateRun 创建的隔离桌面运行。");
    }

    sealed class Fixture : IDisposable
    {
        readonly Process process;
        internal readonly IntPtr Root, Edit, Button, DecoyRoot, DecoyEdit;
        internal IntPtr Other;
        internal readonly string Class;

        internal Fixture()
        {
            using (var current = Process.GetCurrentProcess())
                process = Process.Start(new ProcessStartInfo(current.MainModule.FileName, "--fixture")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                });
            try
            {
                var hello = Read().Split('|');
                Check(hello.Length == 7 && hello[0] == "READY", "夹具启动失败");
                Root = Handle(hello[1]);
                Edit = Handle(hello[2]);
                Other = Handle(hello[3]);
                Button = Handle(hello[4]);
                DecoyRoot = Handle(hello[5]);
                DecoyEdit = Handle(hello[6]);
                var cls = new StringBuilder(256);
                Check(GetClassName(Root, cls, cls.Capacity) > 0, "夹具窗口类不存在");
                Class = cls.ToString();
            }
            catch { Dispose(); throw; }
        }

        static IntPtr Handle(string value) => new IntPtr(long.Parse(value));
        string Read()
        {
            var pending = process.StandardOutput.ReadLineAsync();
            Check(Task.WhenAny(pending, Task.Delay(6500)).GetAwaiter().GetResult() == pending, "夹具响应超时");
            return pending.GetAwaiter().GetResult() ?? "";
        }

        internal string Command(string command)
        {
            process.StandardInput.WriteLine(command);
            process.StandardInput.Flush();
            return Read();
        }

        internal void Expect(string name, int start, int end) =>
            Check(Command(name) == start + " " + end, name + " 实际选区不符");

        internal TargetKeys.Registration Binding(string path) => new TargetKeys.Registration("Ctrl+F", path, Class, FindId, FindName);

        internal Frame Scan(IntPtr root = default(IntPtr))
        {
            var target = new Target
            {
                H = root == IntPtr.Zero ? Root : root,
                Pid = process.Id,
                Start = Native.Start(process.Id),
                Title = "键盘夹具",
                Exe = "KeyChecks"
            };
            return new Frame { View = Desktop.Scan(target, false, NoCancel) };
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(2500))
                        process.Kill();
                }
            }
            finally { process.Dispose(); }
        }
    }

    sealed class RootWindow : Form
    {
        internal IntPtr CommandButton;
        internal IntPtr FocusAfterCommand;
        internal int Clicks
        {
            get; private set;
        }
        internal int OtherCommands
        {
            get; private set;
        }
        protected override bool ShowWithoutActivation => true;
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x111 && message.WParam.ToInt64() == FindId)
            {
                if (CommandButton != IntPtr.Zero && message.LParam == CommandButton)
                {
                    Clicks++;
                    if (FocusAfterCommand != IntPtr.Zero)
                    {
                        SetFocus(FocusAfterCommand);
                        FocusAfterCommand = IntPtr.Zero;
                    }
                }
                else
                    OtherCommands++;
                return;
            }
            base.WndProc(ref message);
        }
    }

    sealed class EditObserver : NativeWindow
    {
        internal int Writes
        {
            get; private set;
        }
        internal int Inputs
        {
            get; private set;
        }
        internal bool Slow;
        internal EditObserver(IntPtr hwnd)
        {
            AssignHandle(hwnd);
        }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == EmSetSel)
            {
                Writes++;
                if (Slow)
                {
                    Slow = false;
                    Thread.Sleep(650);
                }
            }
            if (message.Msg == 0x000C || (message.Msg >= 0x100 && message.Msg <= 0x109) ||
                (message.Msg >= 0x300 && message.Msg <= 0x304))
                Inputs++;
            base.WndProc(ref message);
        }
    }

    static void ServeFixture()
    {
        using (var root = new RootWindow { Text = "键盘夹具", Width = 470, Height = 320 })
        using (var decoy = new RootWindow { Text = "旁路夹具", Width = 360, Height = 210, Left = 530 })
        {
            IntPtr edit = Child(root.Handle, "Edit", TextA, 101, 10, 0x4);
            IntPtr other = Child(root.Handle, "Edit", TextB, 122, 85, 0);
            IntPtr button = Child(root.Handle, "Button", FindName, FindId, 161, 0);
            var watcher = new EditObserver(edit);
            var neighbor = new EditObserver(other);
            IntPtr decoyEdit = Child(decoy.Handle, "Edit", TextB, 101, 12, 0);
            IntPtr duplicate = IntPtr.Zero;
            root.CommandButton = button;
            decoy.Show();
            root.Show();
            Focus(root, edit);
            Console.WriteLine(string.Join("|", new[] { "READY", root.Handle.ToString(), edit.ToString(), other.ToString(),
                button.ToString(), decoy.Handle.ToString(), decoyEdit.ToString() }));
            var reader = new Thread(() =>
            {
                string command;
                while ((command = Console.ReadLine()) != null)
                {
                    var request = command;
                    string result = (string)root.Invoke(new Func<string>(() =>
                    {
                        switch (request)
                        {
                            case "edit":
                                return ReadRange(edit);
                            case "other":
                                return ReadRange(other);
                            case "decoy":
                                return ReadRange(decoyEdit);
                            case "clicks":
                                return root.Clicks.ToString();
                            case "writes":
                                return watcher.Writes.ToString();
                            case "intact":
                                return Text(edit) == TextA && Text(other) == TextB && Text(decoyEdit) == TextB &&
                                    GetFocus() == edit && watcher.Inputs == 0 && neighbor.Inputs == 0 &&
                                    root.OtherCommands == 0 && decoy.Clicks == 0 && decoy.OtherCommands == 0 ? "1" : "0";
                            case "disable":
                                EnableWindow(edit, false);
                                break;
                            case "enable":
                                EnableWindow(edit, true);
                                break;
                            case "minimize":
                                ShowWindow(root.Handle, 6);
                                break;
                            case "restore":
                                ShowWindow(root.Handle, 9);
                                Focus(root, edit);
                                break;
                            case "focus":
                                Focus(root, edit);
                                break;
                            case "focus-after":
                                root.FocusAfterCommand = other;
                                break;
                            case "mask":
                                SendMessage(other, EmSetPasswordChar, new IntPtr('*'), IntPtr.Zero);
                                break;
                            case "unmask":
                                SendMessage(other, EmSetPasswordChar, IntPtr.Zero, IntPtr.Zero);
                                break;
                            case "protect":
                                return SetWindowDisplayAffinity(root.Handle, 1) ? "1" : "0";
                            case "unprotect":
                                return SetWindowDisplayAffinity(root.Handle, 0) ? "1" : "0";
                            case "slow":
                                watcher.Slow = true;
                                break;
                            case "long":
                                Check(SetWindowText(decoyEdit, new string('字', 70000) + "😀"), "夹具长文本初始化");
                                break;
                            case "short":
                                Check(SetWindowText(decoyEdit, TextB), "夹具短文本恢复");
                                break;
                            case "move":
                                SendMessage(other, EmSetSel, new IntPtr(1), new IntPtr(1));
                                break;
                            case "rename":
                                Check(SetWindowText(button, "查找上一个"), "夹具按钮重命名");
                                break;
                            case "reset-name":
                                Check(SetWindowText(button, FindName), "夹具按钮名称恢复");
                                break;
                            case "duplicate":
                                duplicate = Child(root.Handle, "Button", "重复命令", FindId, 230, 0);
                                break;
                            case "unique":
                                Check(DestroyWindow(duplicate), "移除重复按钮");
                                break;
                            case "replace":
                                neighbor.ReleaseHandle();
                                DestroyWindow(other);
                                other = Child(root.Handle, "Edit", TextB, 122, 85, 0);
                                neighbor = new EditObserver(other);
                                return other.ToString();
                        }
                        return "OK";
                    }));
                    Console.WriteLine(result);
                }
                root.BeginInvoke(new Action(root.Close));
            })
            {
                IsBackground = true
            };
            reader.Start();
            Application.Run(root);
        }
    }

    static void Focus(RootWindow root, IntPtr edit)
    {
        SetActiveWindow(root.Handle);
        SetFocus(edit);
    }

    static IntPtr Child(IntPtr parent, string cls, string text, int id, int y, int style)
    {
        var child = CreateWindowEx(0, cls, text, 0x50010000 | style, 10, y, 230, 55, parent, new IntPtr(id), IntPtr.Zero, IntPtr.Zero);
        Check(child != IntPtr.Zero, "创建自建原生控件失败");
        return child;
    }

    static string ReadRange(IntPtr edit)
    {
        SendGetSel(edit, EmGetSel, out int start, out int end);
        return start + " " + end;
    }

    static string Text(IntPtr hwnd)
    {
        var text = new StringBuilder(256);
        GetWindowText(hwnd, text, text.Capacity);
        return text.ToString();
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder name, int size, out int need);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder cls, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool SetWindowText(IntPtr hwnd, string text);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(int ex, string cls, string text, int style,
        int x, int y, int w, int height, IntPtr parent, IntPtr id, IntPtr instance, IntPtr args);
    [DllImport("user32")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool EnableWindow(IntPtr hwnd, bool enabled);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32")] static extern IntPtr SetActiveWindow(IntPtr hwnd);
    [DllImport("user32")] static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32")] static extern IntPtr GetFocus();
    [DllImport("user32", EntryPoint = "SendMessageW")] static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wp, IntPtr lp);
    [DllImport("user32", EntryPoint = "SendMessageW")] static extern IntPtr SendGetSel(IntPtr hwnd, int message, out int start, out int end);
}
