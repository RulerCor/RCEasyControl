using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Forms = System.Windows.Forms;

internal static class MinimizedTargetChecks
{
    const string OpenWeChat = "打开微 信";
    const string SendOnWeChat = "用微信发消息";
    const string WriteOnWeCom = "在企业微信发消息";

    [STAThread]
    static int Main(string[] args)
    {
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        if (!GetUserObjectInformationW(desktop, 2, name, name.Capacity * sizeof(char), out _) ||
            !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal) ||
            !GetUserObjectInformationW(desktop, 6, out int input, sizeof(int), out _) || input != 0)
        {
            Console.Error.WriteLine("请由 PrivateRun 在非活动隔离桌面运行 MinimizedTargetChecks。");
            return 2;
        }

        if (args.Length == 1) return PracticeWindow(args[0]);
        if (args.Length != 0) return 2;

        string scratch = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            Require(TargetResolver.RecognizedApp("微 信") && TargetResolver.RecognizedApp("企 業 微 信") &&
                !TargetResolver.RecognizedApp("微星"), "应用识别须使用已知别名");
            Require(TargetResolver.SameApplication("微 信", "Weixin") &&
                TargetResolver.SameApplication("企業微信", "WXWork") &&
                TargetResolver.SameApplication("试验文档", "试验 文档") &&
                !TargetResolver.SameApplication("企业微信", "微信") &&
                !TargetResolver.SameApplication("企业微星", "企业微信"), "应用等价须使用同组别名或相同拼写");
            using var personal = new Fixture(scratch, "Weixin", "minimized");
            using var work = new Fixture(scratch, "WXWork", "visible");
            using var browser = new Fixture(scratch, "chrome", "visible");
            using var tray = new Fixture(scratch, "WeChat", "hidden");
            var ids = new[] { personal.Process.Id, work.Process.Id, browser.Process.Id, tray.Process.Id };
            var panel = new PanelUI(false, new LocalStore(Path.Combine(scratch, "settings")), true,
                () => Native.List().Where(t => ids.Contains(t.Pid)).ToList(), true);
            try
            {
                var focus = Native.Identity(browser.Handle);
                var business = Native.Identity(work.Handle);
                Require(focus != null && business != null, "找不到可见的练习窗口");
                Require(Native.IsWindowVisible(personal.Handle) && Native.IsIconic(personal.Handle),
                    "个人微信练习窗应为可见样式的最小化顶层窗口");
                Require(!Native.IsWindowVisible(tray.Handle), "托盘练习窗应为隐藏顶层窗口");

                foreach (string words in new[] { OpenWeChat, SendOnWeChat, "请打开「微\u3000信」。" })
                {
                    var missing = panel.MinimizedCheckResolve(words, "", focus, focus);
                    Require(missing.Target == null && missing.Message.Contains("打开或还原"),
                        "最小化的显式目标不应回退到浏览器或保留目标：" + words);
                }
                var setup = panel.MinimizedCheckResolve("在企 業 微 信里搜索测试群", "微 信", focus, null);
                Require(PanelUI.SameAppWindow(setup.Target, business), "带空格的企业微信被个人微信截断");
                var corrected = panel.MinimizedCheckResolve(WriteOnWeCom, "微信", focus, null);
                Require(PanelUI.SameAppWindow(corrected.Target, business), "模型截出的“微信”覆盖了企业微信");
                Require(Native.IsIconic(personal.Handle) && !Native.IsWindowVisible(tray.Handle),
                    "解析不应显示练习窗口");
                Require(PanelUI.SameAppWindow(panel.MinimizedCheckResolve("输入测试文字", "", focus, null).Target, focus),
                    "无点名请求应保留原有焦点回退");

                var hidden = WindowActivation.Minimized("微 信");
                Require(hidden.Length == 1 && hidden[0].Pid == personal.Process.Id, "最小化恢复候选混入隐藏、浏览器或企业窗口");
                var canceled = WindowActivation.Restore(hidden[0], "微信", new CancellationToken(true)).GetAwaiter().GetResult();
                Require(canceled == null && Native.IsIconic(personal.Handle), "任务停止后还原了应用");
                var wrongName = WindowActivation.Restore(hidden[0], "企业微信", CancellationToken.None).GetAwaiter().GetResult();
                Require(wrongName == null && Native.IsIconic(personal.Handle), "还原了错误应用");
                hidden[0].Start++;
                var wrongId = WindowActivation.Restore(hidden[0], "微信", CancellationToken.None).GetAwaiter().GetResult();
                Require(wrongId == null && Native.IsIconic(personal.Handle), "还原前未检查进程启动时间");
                hidden[0].Start--;
                var before = Native.GetForegroundWindow();
                var revived = WindowActivation.Restore(hidden[0], "微信", CancellationToken.None).GetAwaiter().GetResult();
                Require(revived != null && PanelUI.SameAppWindow(Native.Identity(personal.Handle), revived), "最小化窗口未还原");
                Require(!Native.IsWindowVisible(tray.Handle) && Native.GetForegroundWindow() == before, "还原时抢占前台或显示了托盘窗口");
                personal.Dispose();
                using var visible = new Fixture(scratch, "Weixin", "visible");
                ids[0] = visible.Process.Id;
                var personalTarget = Native.Identity(visible.Handle);
                Require(personalTarget != null, "找不到可见的个人微信练习窗口");
                Require(PanelUI.SameAppWindow(panel.MinimizedCheckResolve(SendOnWeChat, "", focus, null).Target, personalTarget),
                    "可见个人微信应由进程身份命中");
                Require(PanelUI.SameAppWindow(panel.MinimizedCheckResolve(WriteOnWeCom, "微信", focus, null).Target, business),
                    "个人和企业窗口均可见时仍应匹配企业微信");

                work.Dispose();
                var missingBusiness = panel.MinimizedCheckResolve(WriteOnWeCom, "微信", personalTarget, null);
                Require(missingBusiness.Target == null && missingBusiness.Message.Contains("企业微信"),
                    "企业微信关闭后不应操作可见的个人微信");
                visible.Dispose();
                Require(panel.MinimizedCheckResolve(SendOnWeChat, "", focus, personalTarget).Target == null,
                    "练习进程关闭后，旧目标以及同名网页均不应被选中");
            }
            finally { panel.W.Close(); }
            Console.WriteLine("MinimizedTargetChecks 通过。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { Directory.Delete(scratch, true); }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static int PracticeWindow(string mode)
    {
        using var window = new PracticeForm { Text = "微信", Width = 240, Height = 140 };
        if (mode == "hidden")
        {
            Announce(window);
            Forms.Application.Run();
            return 0;
        }
        if (mode != "visible" && mode != "minimized") return 2;
        if (mode == "minimized") window.WindowState = Forms.FormWindowState.Minimized;
        window.Shown += (_, __) => Announce(window);
        Forms.Application.Run(window);
        return 0;
    }

    static void Announce(Forms.Form window) => Console.WriteLine(window.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));

    sealed class PracticeForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    sealed class Fixture : IDisposable
    {
        internal readonly Process Process;
        internal readonly IntPtr Handle;
        bool closed;

        internal Fixture(string root, string image, string mode)
        {
            string path = Path.Combine(root, image + ".exe");
            if (!File.Exists(path)) File.Copy(typeof(MinimizedTargetChecks).Assembly.Location, path);
            Process = Process.Start(new ProcessStartInfo(path, mode)
            {
                UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = root
            });
            try
            {
                var announced = Process.StandardOutput.ReadLineAsync();
                if (!announced.Wait(6000) || !long.TryParse(announced.Result, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out long raw) || raw == 0)
                    throw new InvalidOperationException("练习窗口未就绪：" + image + " " + mode);
                Handle = new IntPtr(raw);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            try
            {
                if (!Process.HasExited) Process.Kill();
                if (!Process.WaitForExit(6000)) throw new TimeoutException("练习进程未退出。");
            }
            finally { Process.Dispose(); }
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformationW(IntPtr desktop, int index, StringBuilder value, int length, out int needed);
    [DllImport("user32")]
    static extern bool GetUserObjectInformationW(IntPtr desktop, int index, out int value, int length, out int needed);
}

sealed partial class PanelUI
{
    internal (Target Target, string Message) MinimizedCheckResolve(string words, string model, Target focus, Target retained)
    {
        var result = ResolveRequest(words, model, focus, retained);
        return (result.Match, result.Message);
    }
}
