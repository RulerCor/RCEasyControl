using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

static class LatencyChecks
{
    const string Title = "控件耗时夹具", ButtonName = "更新结果", EditName = "测试输入";
    const int GetCount = 0x8120, SetMask = 0x8121, MaskOnClick = 0x8122, SetPasswordChar = 0xCC;
    static readonly CultureInfo Format = CultureInfo.InvariantCulture;
    static readonly CancellationToken None = CancellationToken.None;

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            RequirePrivateDesktop();
            if (args.SequenceEqual(new[] { "--forms" }) || args.SequenceEqual(new[] { "--native" }))
            {
                RunFixture(args[0] == "--forms");
                return 0;
            }

            int trials = args.Length == 0 ? 0 : int.Parse(args.Single(), Format);
            Check(trials >= 0 && trials <= 200, "耗时样本须为 0 至 200 轮。");
            Console.WriteLine("窗口,阶段,轮次,毫秒");
            foreach (bool forms in new[] { true, false })
                using (var fixture = new Fixture(forms))
                    Exercise(fixture, forms, trials);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("夹具测试失败。" + error.GetBaseException().Message);
            return 1;
        }
    }

    static void Exercise(Fixture fixture, bool forms, int trials)
    {
        var target = fixture.Target;
        Check(Native.Start(target.Pid) == target.Start, "创建时间须与 Process.StartTime 的 UTC ticks 完全一致。");
        var wrong = new Target { H = target.H, Pid = target.Pid, Start = target.Start + 1 };
        Reject(wrong.Check, "身份改变");
        var session = new Session(target, strict: true, picture: false, ocr: false, points: false);
        var alias = forms ? "WinForms" : "Win32";
        try
        {
            for (int round = -4; round < Math.Max(1, trials); round++)
            {
                long identityStart = Stopwatch.GetTimestamp();
                long created = Native.Start(target.Pid);
                long identityEnd = Stopwatch.GetTimestamp();
                Check(created == target.Start, "重复查询的进程创建时间发生了变化。");
                int count = fixture.Request(GetCount);
                var frame = Read(session);
                var step = Locate(frame, forms);
                long began = Stopwatch.GetTimestamp();
                Desktop.Apply(frame.View, step, None, strict: true);
                long sent = Stopwatch.GetTimestamp();
                Check(fixture.Request(GetCount) == ++count, "单次操作必须恰好发送一次。");

                frame = Read(session);
                step = Locate(frame, forms);
                long ready = Stopwatch.GetTimestamp();
                var readback = Act(session, frame, step);
                long returned = Stopwatch.GetTimestamp();
                CheckReadback(session, frame, readback, forms, ++count);
                Check(fixture.Request(GetCount) == count, "完整回读操作必须恰好发送一次。");

                long start = Stopwatch.GetTimestamp();
                frame = Read(session);
                step = Locate(frame, forms);
                long located = Stopwatch.GetTimestamp();
                readback = Act(session, frame, step);
                long done = Stopwatch.GetTimestamp();
                CheckReadback(session, frame, readback, forms, ++count);
                Check(fixture.Request(GetCount) == count, "带定位的完整操作必须恰好发送一次。");

                if (round >= 0 && trials != 0)
                {
                    Emit(alias, "进程创建时间", round, identityEnd - identityStart);
                    Emit(alias, "已定位单次", round, sent - began);
                    Emit(alias, "已定位及完整回读", round, returned - ready);
                    Emit(alias, "定位", round, located - start);
                    Emit(alias, "定位及完整回读", round, done - start);
                }
            }

            var original = Read(session);
            var action = Locate(original, forms);
            int unchanged = fixture.Request(GetCount);
            int prompts = 0;
            Task<bool> Unexpected(Review _)
            {
                ++prompts;
                return Task.FromResult(false);
            }
            fixture.Request(SetMask, '*');
            Reject(() => Act(session, original, action, Unexpected), Desktop.Password);
            Check(prompts == 0 && session.Last == null && fixture.Request(GetCount) == unchanged,
                "密码已可见时不得基于旧观察进入单次确认。");
            fixture.Request(SetMask);
            original = Read(session);
            action = Locate(original, forms);
            var edit = original.View.items.Single(item => item.op == "set");
            var fill = new Step { id = edit.id, op = "set", text = "不得写入" };
            fixture.Request(SetMask, '*');
            Reject(() => session.Batch(original, new[] { action, fill }, false, false, false, Unexpected, None)
                .GetAwaiter().GetResult(), Desktop.Password);
            Check(prompts == 0 && session.Last == null && fixture.Request(GetCount) == unchanged,
                "密码已可见时不得基于旧观察进入批量确认。");
            fixture.Request(SetMask);
            original = Read(session);
            action = Locate(original, forms);
            Reject(() => Act(session, original, action, _ =>
            {
                fixture.Request(SetMask, '*');
                return Task.FromResult(true);
            }), Desktop.Password);
            Check(fixture.Request(GetCount) == unchanged, "确认期间发现密码时必须停止发送。");
            Reject(() => Read(session), Desktop.Password);
            fixture.Request(SetMask);

            original = Read(session);
            action = Locate(original, forms);
            try
            {
                Act(session, original, action, _ =>
                {
                    session.Invalidate();
                    return Task.FromResult(true);
                });
                throw new Exception("撤销观察后仍执行了动作。");
            }
            catch (OperationCanceledException) { }
            Check(fixture.Request(GetCount) == unchanged, "撤销观察后夹具收到了动作。");
            original = Read(session);
            var fresh = Act(session, original, Locate(original, forms));
            CheckReadback(session, original, fresh, forms, unchanged + 1);
            Check(fixture.Request(GetCount) == unchanged + 1, "恢复后操作未恰好发送一次。");
            Reject(() => Act(session, original, Locate(original, forms)), "本次观察已使用");
            fixture.Request(MaskOnClick);
            Reject(() => Act(session, fresh, Locate(fresh, forms)), "操作已发出，无法核实结果。");
            Check(session.Last == null && session.StopWarning != null && fixture.Request(GetCount) == unchanged + 2,
                "回读发现密码时应保留不确定提示，丢弃观察且不重复动作。");
            fixture.Request(SetMask);
            Check(Read(session).View.items.Any(item => item.name == ResultText(unchanged + 2)), "清除夹具掩码后应能重新读回已送达结果。");
        }
        finally { session.End(); }
    }

    static Frame Read(Session session) => session.Read(false, false, None, allowPoint: false).GetAwaiter().GetResult();

    static Frame Act(Session session, Frame frame, Step step, Func<Review, Task<bool>> approve = null) =>
        session.Act(frame, step, null, false, approve, None, readOcr: false, allowPoint: false).GetAwaiter().GetResult();

    static Step Locate(Frame frame, bool forms)
    {
        Check(frame.View.classic == forms && !frame.View.truncated && frame.View.items.Count == 4,
            "应完整读取目标路径上的四个夹具控件。");
        var button = frame.View.items.Single(item => item.name == ButtonName);
        Check(button.direct && button.op == "press" && !button.bounds.IsEmpty, "夹具按钮缺少定向消息或位置。");
        return new Step { id = button.id, op = button.op };
    }

    static void CheckReadback(Session session, Frame previous, Frame fresh, bool forms, int count)
    {
        Check(fresh != previous && fresh.View.token != previous.View.token && session.Last == fresh &&
            fresh.View.image == null && !fresh.PointGrant && !fresh.FocusChanged, "回读应发布新的无画面控件帧。");
        Check(Locate(previous, forms).id == Locate(fresh, forms).id &&
            fresh.View.items.Any(item => item.name == ResultText(count) && item.op == "" && !item.bounds.IsEmpty),
            "回读应保留控件编号并包含本轮结果及位置。");
    }

    static void Emit(string fixture, string phase, int round, long ticks) =>
        Console.WriteLine("{0},{1},{2},{3}", fixture, phase, round + 1, (ticks * 1000d / Stopwatch.Frequency).ToString("F4", Format));

    static string ResultText(int count) => "已完成 " + count.ToString("D4", Format);

    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    static void Reject(Action action, string reason)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error.Message.IndexOf(reason, StringComparison.Ordinal) >= 0) { return; }
        throw new InvalidOperationException("预期拒绝原因：" + reason);
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly Target Target;

        internal Fixture(bool forms)
        {
            child = Process.Start(new ProcessStartInfo(typeof(LatencyChecks).Assembly.Location, forms ? "--forms" : "--native")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            });
            try
            {
                var reply = child.StandardOutput.ReadLineAsync();
                Check(reply.Wait(5000) && long.TryParse(reply.Result, NumberStyles.None, Format, out _), "夹具窗口未就绪。");
                Target = new Target
                {
                    H = new IntPtr(long.Parse(reply.Result, Format)),
                    Pid = child.Id,
                    Start = child.StartTime.ToUniversalTime().Ticks,
                    Title = Title
                };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }

        internal int Request(int message, int value = 0)
        {
            Target.Check();
            Check(SendMessageTimeout(Target.H, message, new IntPtr(value), IntPtr.Zero, 0x23, 1000, out IntPtr receipt) != IntPtr.Zero,
                "夹具命令没有回执。");
            return receipt.ToInt32();
        }

        public void Dispose()
        {
            using (child)
            {
                if (child.HasExited)
                    return;
                child.StandardInput.Close();
                if (!child.WaitForExit(1500) && !child.HasExited)
                {
                    child.Kill();
                    child.WaitForExit(1500);
                }
            }
        }
    }

    static void RunFixture(bool forms)
    {
        if (forms)
        {
            using (var window = new FormsFixture())
            {
                window.Show();
                Serve(window.Handle);
                Forms.Application.Run(window);
            }
            return;
        }

        var handle = CreateWindowEx(0x08000080, "Static", Title, 0x00CF0000,
            24, 24, 300, 180, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Check(handle != IntPtr.Zero, "原生夹具窗口创建失败。");
        var native = new NativeFixture(handle);
        Native.ShowWindow(handle, 4);
        Serve(handle);
        Forms.Application.Run();
        GC.KeepAlive(native);
    }

    static void Serve(IntPtr h)
    {
        Console.WriteLine(h.ToInt64().ToString(Format));
        new Thread(() =>
        {
            Console.ReadLine();
            PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
        })
        {
            IsBackground = true
        }.Start();
    }

    sealed class FormsFixture : Forms.Form
    {
        readonly Forms.TextBox edit;
        int clicks;
        bool maskOnClick;
        internal FormsFixture()
        {
            Text = Title;
            ClientSize = new Size(280, 145);
            ShowInTaskbar = false;
            edit = new Forms.TextBox { Left = 12, Top = 36, Width = 165, AccessibleName = EditName, Text = "夹具值", TabStop = false };
            var label = new Forms.Label { Text = EditName, Left = 12, Top = 12 };
            var button = new Forms.Button { Text = ButtonName, Left = 12, Top = 68, Width = 120, TabStop = false };
            var result = new Forms.Label { Text = ResultText(0), Left = 12, Top = 107, Width = 175 };
            Controls.AddRange(new Forms.Control[] { label, edit, button, result });
            button.Click += (_, __) =>
            {
                result.Text = ResultText(++clicks);
                if (maskOnClick)
                {
                    maskOnClick = false;
                    SendMessage(edit.Handle, SetPasswordChar, new IntPtr('*'), IntPtr.Zero);
                }
            };
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000080;
                return cp;
            }
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == GetCount)
            {
                message.Result = new IntPtr(clicks);
                return;
            }
            if (message.Msg == MaskOnClick)
            {
                maskOnClick = true;
                return;
            }
            if (message.Msg == SetMask)
            {
                SendMessage(edit.Handle, SetPasswordChar, message.WParam, IntPtr.Zero);
                return;
            }
            base.WndProc(ref message);
        }
    }

    sealed class NativeFixture : Forms.NativeWindow
    {
        readonly IntPtr edit, result;
        int clicks;
        bool maskOnClick;

        internal NativeFixture(IntPtr h)
        {
            NewControl(h, "Static", EditName, 0, 12, 1);
            edit = NewControl(h, "Edit", "夹具值", 0x80, 36, 2);
            NewControl(h, "Button", ButtonName, 0, 68, 3);
            result = NewControl(h, "Static", ResultText(0), 0, 107, 4);
            AssignHandle(h);
        }

        static IntPtr NewControl(IntPtr root, string type, string name, uint style, int top, int id)
        {
            var child = CreateWindowEx(0, type, name, 0x50000000 | style,
                12, top, 165, 24, root, new IntPtr(id), IntPtr.Zero, IntPtr.Zero);
            Check(child != IntPtr.Zero, "原生夹具子控件创建失败。");
            return child;
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == GetCount)
            {
                message.Result = new IntPtr(clicks);
                return;
            }
            if (message.Msg == MaskOnClick)
            {
                maskOnClick = true;
                return;
            }
            if (message.Msg == SetMask)
            {
                SendMessage(edit, SetPasswordChar, message.WParam, IntPtr.Zero);
                return;
            }
            if (message.Msg == 0x111 && message.WParam.ToInt64() == 3)
            {
                SetWindowText(result, ResultText(++clicks));
                if (maskOnClick)
                {
                    maskOnClick = false;
                    SendMessage(edit, SetPasswordChar, new IntPtr('*'), IntPtr.Zero);
                }
            }
            if (message.Msg == 2)
                Forms.Application.ExitThread();
            base.WndProc(ref message);
        }
    }

    static void RequirePrivateDesktop()
    {
        var name = new StringBuilder(128);
        var prefix = "RCEasyControl-RangeChecks-";
        Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
            name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _), "请用 PrivateRun 启动隔离桌面测试。");
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(uint styleEx, string cls, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr id, IntPtr instance, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool SetWindowText(IntPtr h, string text);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr wp, IntPtr lp,
        uint flags, uint timeout, out IntPtr receipt);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool PostMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder name, int len, out int needed);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
}
