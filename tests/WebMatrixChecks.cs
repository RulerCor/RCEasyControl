using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static partial class WebMatrixChecks
{
    static readonly string Base = AppDomain.CurrentDomain.BaseDirectory;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly CancellationToken None = CancellationToken.None;
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string mode = null;
        try
        {
            RequirePrivateDesktop();
            Check(args.Length == 1 && new[] { "normal", "password", "late-password", "pre-password", "pending-password" }.Contains(args[0]), "测试参数无效。");
            mode = args[0];
            using (var browser = new BrowserFixture(mode))
            {
                Console.WriteLine("Edge {0}，隔离桌面本地页回执已建立。", browser.Version);
                return RunMatrix(mode, browser);
            }
        }
        catch (Exception error)
        {
            string reason = error is FixtureFailure ? error.Message : "测试错误 " + error.GetType().Name +
                (error is Win32Exception native ? " / " + native.NativeErrorCode : "");
            Console.WriteLine(reason);
            if (mode != null && !File.Exists(Path.Combine(Base, "webmatrix-" + mode + ".csv")))
            {
                var row = new Row("夹具运行", mode == "normal" ? "表单页" : "密码页");
                row.Limit(reason);
                WriteReport(mode, new[] { row });
            }
            return 2;
        }
    }

    sealed class FixtureFailure : Exception
    {
        internal FixtureFailure(string message) : base(message) { }
    }

    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new FixtureFailure(message);
    }

    static IntPtr RequirePrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = DesktopName(desktop);
        Check(name.StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.Substring(DesktopPrefix.Length), "N", out _) &&
            GetDesktopFlag(desktop, 6, out int input, sizeof(int), out _) && input == 0,
            "必须通过 PrivateRun 在不接收输入的测试桌面运行。");
        return desktop;
    }

    static string DesktopName(IntPtr desktop)
    {
        var name = new StringBuilder(128);
        Check(GetDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _), "无法确认隔离桌面。");
        return name.ToString();
    }

    enum Field
    {
        Button, Text, List, Combo, ComboOpen, CheckBox, Scroll, Canvas, AccessibleCanvas,
        PasswordPresent, PasswordLaidOut, PasswordIntact, Focused, FocusEvents, BlurEvents, FocusInEvents, PointerDown, KeyDown
    }

    sealed class Sample
    {
        readonly int[] fields;
        internal Sample(int[] fields)
        {
            this.fields = fields;
        }
        internal int this[Field field] => fields[(int)field];
        internal bool SameAs(Sample other) => fields.SequenceEqual(other.fields);
    }

    sealed class BrowserFixture : IDisposable
    {
        readonly IntPtr desktop;
        readonly string staticTitle;
        readonly Regex receipt;
        readonly int pid;
        IntPtr process;
        internal readonly string Version;
        internal readonly Target Target;

        internal BrowserFixture(string mode)
        {
            desktop = RequirePrivateDesktop();
            string edge = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }
                .Where(path => !string.IsNullOrEmpty(path)).Select(path => Path.Combine(path, "Microsoft", "Edge", "Application", "msedge.exe"))
                .FirstOrDefault(File.Exists);
            Check(edge != null, "系统安装目录中没有 Edge。");
            CheckProfilePolicy();
            Version = FileVersionInfo.GetVersionInfo(edge).ProductVersion;
            Check(Regex.IsMatch(Version ?? "", @"\A[0-9.]+\z"), "无法确认 Edge 的版本号。");

            string key = Guid.NewGuid().ToString("N");
            staticTitle = "RCSTATIC-" + key;
            string template = Path.Combine(Base, "WebMatrixFixture.html");
            Check(File.Exists(template), "缺少本地静态夹具。");
            string space = Path.Combine(Base, "profiles", key);
            Check(!Directory.Exists(space), "Edge 测试配置目录已存在。");
            string profile = Directory.CreateDirectory(Path.Combine(space, "profile")).FullName;
            string html = Path.Combine(space, "WebMatrixLocal.html");
            File.WriteAllText(html, File.ReadAllText(template).Replace("__RUN__", key)
                .Replace("__CASE__", mode), new UTF8Encoding(false));
            string uri = new Uri(html).AbsoluteUri;
            receipt = new Regex("RCWEB-" + key + @"-([0-9]+(?:\.[0-9]+){" + Number((int)Field.KeyDown) + @"})(?![.0-9])", RegexOptions.CultureInvariant);
            var command = new StringBuilder("\"" + edge + "\" --user-data-dir=\"" + profile + "\"" +
                " --no-first-run --no-default-browser-check --disable-sync --disable-background-mode --window-size=900,760 --new-window \"" + uri + "\"");
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = DesktopName(desktop) };
            if (!CreateProcess(edge, command, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, Base, ref startup, out var child))
                throw new Win32Exception();
            process = child.Process;
            pid = child.Id;
            CloseHandle(child.Thread);
            try
            {
                var ready = WaitForPage();
                Target = new Target { H = ready, Pid = pid, Start = Native.Start(pid), Title = "网页兼容性夹具", Exe = "Edge" };
                Target.Check();
                var initial = Read();
                int initialPassword = mode == "password" ? 1 : 0;
                Check(initial[Field.PasswordPresent] == initialPassword && initial[Field.PasswordLaidOut] == initialPassword && initial[Field.PasswordIntact] == 1 &&
                    initial[Field.Button] == 0 && initial[Field.Text] == 0 && initial[Field.List] == 0 && initial[Field.Combo] == 0 &&
                    initial[Field.CheckBox] == 0 && initial[Field.Scroll] == 0 && initial[Field.Canvas] == 0 &&
                    initial[Field.AccessibleCanvas] == 0 && initial[Field.ComboOpen] == 0, "夹具初始状态不符。");
            }
            catch { Dispose(); throw; }
        }

        static void CheckProfilePolicy()
        {
            // 策略可以覆盖命令行配置路径。仅测试是否配置了该键值，不读取它的内容。
            foreach (var hive in new[] { Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryHive.CurrentUser })
                foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
                    using (var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view))
                    using (var key = root.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Edge", false))
                    {
                        var guarded = new[] { "UserDataDir", "RestoreOnStartup", "RestoreOnStartupURLs" };
                        Check(key == null || !key.GetValueNames().Intersect(guarded, StringComparer.OrdinalIgnoreCase).Any(),
                            "Edge 配置路径或启动页受策略管理，已停止启动。");
                    }
        }

        IntPtr WaitForPage()
        {
            var clock = Stopwatch.StartNew();
            bool sawWindow = false;
            var titles = new HashSet<string>();
            while (clock.ElapsedMilliseconds < 14000)
            {
                RequirePrivateDesktop();
                var found = IntPtr.Zero;
                EnumDesktopWindows(desktop, (window, _) =>
                {
                    Native.GetWindowThreadProcessId(window, out int owner);
                    if (owner != pid || !Native.IsWindowVisible(window))
                        return true;
                    sawWindow = true;
                    if (TryRead(window, titles) == null)
                        return true;
                    found = window;
                    return false;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero)
                    return found;
                uint state = WaitForSingleObject(process, 100);
                if (state == 0 && GetExitCodeProcess(process, out uint code))
                    throw new FixtureFailure("独立 Edge 进程在本地页就绪前退出（0x" + code.ToString("X8", Invariant) + "）。");
                Check(state == 258, "无法确认独立 Edge 进程的运行状态。");
            }
            throw new FixtureFailure(sawWindow ? "隔离桌面的 Edge 窗口未返回本地页回执（" + string.Join("、", titles) + "）。" :
                "隔离桌面的 Edge 未创建可见窗口。");
        }

        Sample TryRead(IntPtr window, HashSet<string> titles = null)
        {
            var caption = new StringBuilder(256);
            if (GetWindowText(window, caption, caption.Capacity) == 0)
            {
                titles?.Add("空标题");
                return null;
            }
            var value = caption.ToString();
            var match = receipt.Match(value);
            if (!match.Success && titles != null)
                titles.Add(value.Contains("RCWEB-") ? "回执格式异常" : value.Contains(staticTitle) ? "夹具静态标题" :
                    value.Contains("WebMatrixLocal.html") ? "本地文件名" : value.Contains("Edge") ? "浏览器标题" : "其他标题");
            return match.Success ? new Sample(match.Groups[1].Value.Split('.').Select(value => int.Parse(value, Invariant)).ToArray()) : null;
        }

        internal Sample Read()
        {
            RequirePrivateDesktop();
            Target.Check();
            var data = TryRead(Target.H);
            Check(data != null, "固定本地页的回执已丢失。");
            return data;
        }

        public void Dispose()
        {
            if (process == IntPtr.Zero)
                return;
            // 仅关闭本测试启动的进程。PrivateRun Job 管理其剩余子进程。
            TerminateProcess(process, 0);
            WaitForSingleObject(process, 1500);
            CloseHandle(process);
            process = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Child
    {
        public IntPtr Process, Thread; public int Id, ThreadId;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string app, StringBuilder command, IntPtr processAccess, IntPtr threadAccess,
        bool inherit, int flags, IntPtr environment, string directory, ref StartupInfo startup, out Child child);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr handle, out uint code);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32")] static extern bool EnumDesktopWindows(IntPtr desktop, Native.Visit visit, IntPtr arg);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetDesktopFlag(IntPtr desktop, int index, out int value, int bytes, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool GetDesktopName(IntPtr desktop, int index, StringBuilder value, int bytes, out int needed);
}
