using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

internal static class VoiceWarmthChecks
{
    private const string PackVariable = "RCEASYCONTROL_VOICE_WARMTH_TEST_PACK";
    private const string RootVariable = "RCEASYCONTROL_VOICE_WARMTH_TEST_ROOT";
    private const string ModeVariable = "RCEASYCONTROL_VOICE_WARMTH_TEST_MODE";
    private const string RoomMode = "--room-only";
    private const string RoomWorker = "room-fixture";
    private static string root;

    [DllImport("kernel32.dll")]
    private static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int size, out int needed);

    [STAThread]
    private static int Main(string[] args)
    {
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        if (!SetDefaultDllDirectories(0x800 | 0x200))
            return 2;
        if (args.Length == 1 && args[0] == "--streaming-worker")
            return Worker();
        bool roomOnly = args.Length == 2 && args[0] == RoomMode;
        if (args.Length != 2 || (!roomOnly && !Directory.Exists(args[0])) || !Directory.Exists(args[1]))
        {
            Console.Error.WriteLine("用法  VoiceWarmthChecks <已解包语音目录> <独立测试目录>");
            Console.Error.WriteLine("用法  VoiceWarmthChecks --room-only <独立测试目录>");
            return 2;
        }
        var desktop = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop, desktop.Capacity * 2, out _) ||
            !desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("请使用 PrivateRun 在隔离桌面运行。");
            return 2;
        }
        Console.OutputEncoding = new UTF8Encoding(false);
        foreach (string key in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + key, null);
        root = Path.Combine(Path.GetFullPath(args[1]), "voice-warmth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable(PackVariable, roomOnly ? null : Path.GetFullPath(args[0]));
        Environment.SetEnvironmentVariable(RootVariable, root);
        Environment.SetEnvironmentVariable(ModeVariable, null);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int result = 1;
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            try
            {
                if (roomOnly)
                    await CheckRoomWarmth();
                else
                    await Exercise();
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally
            {
                StreamingVoice.Shutdown();
                app.Shutdown();
            }
        }));
        app.Run();
        return result;
    }

    private static int Worker()
    {
        var folder = Environment.GetEnvironmentVariable(RootVariable);
        if (string.IsNullOrEmpty(folder))
            return 2;
        using (var process = Process.GetCurrentProcess())
            File.WriteAllText(Path.Combine(folder, "child-" + process.Id), "");
        string mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (mode == RoomWorker)
        {
            // 只模拟就绪握手和连续流开启，模型池仍管理真实的子进程。
            using var input = new BinaryReader(Console.OpenStandardInput());
            using var output = new BinaryWriter(Console.OpenStandardOutput());
            if (input.ReadInt32() != StreamingWorker.Signature)
                return 2;
            output.Write(StreamingWorker.Signature);
            output.Flush();
            try
            {
                if (input.ReadInt32() != StreamingWorker.BeginContinuous)
                    return 2;
                return input.BaseStream.ReadByte() == -1 ? 0 : 2;
            }
            catch (EndOfStreamException) { return 0; }
        }
        if (mode == "slow")
            Thread.Sleep(8000);
        return StreamingWorker.Run(mode == "fail"
            ? Path.Combine(folder, "missing-pack") : Environment.GetEnvironmentVariable(PackVariable));
    }

    private static async Task Exercise()
    {
        CheckPreferences();
        await CheckWarmCancellation();
        await CheckColdInputCancellation();
        await CheckRetryAndInstall();

        // SAPI writes to a PCM stream held in memory. No microphone or speaker is used.
        byte[] pcm = VoiceChecks.SynthesizePcm("zh-CN", "点击查询");
        Require(pcm?.Length > 0, "缺少 zh-CN 合成语音，无法生成试听夹具。");
        await CheckIdleAndDictation(pcm);
        await CheckPanels();
        await CheckRoomWarmth();
        await CheckShutdown();
    }

    private static void CheckPreferences()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "preferences"));
        byte[] plain = Encoding.UTF8.GetBytes("{\"Voice\":\"\",\"Recipes\":[]}");
        File.WriteAllBytes(Path.Combine(folder.FullName, "preferences.bin"),
            ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
        var store = new LocalStore(folder.FullName);
        var prefs = store.Load(out bool failed);
        Require(!failed && prefs.VoiceWarmSeconds == 60, "旧版设置未默认使用均衡模式。");
        foreach (int seconds in new[] { 0, 15, 60, 300 })
        {
            prefs.VoiceWarmSeconds = seconds;
            Require(prefs.Copy().VoiceWarmSeconds == seconds, "设置副本丢失保温选项。");
            store.Save(prefs);
            prefs = store.Load(out failed);
            Require(!failed && prefs.VoiceWarmSeconds == seconds, "保温选项未正确保存。");
        }
        prefs.VoiceWarmSeconds = 604800;
        try
        {
            store.Save(prefs);
            throw new Exception("允许无限制的保温时长。");
        }
        catch (InvalidDataException) { }
        Require(store.Load(out failed).VoiceWarmSeconds == 300 && !failed, "非法保存覆盖了原设置。");
        Console.WriteLine("通过 旧配置默认值、四种模式存取与非法保存");
    }

    private static async Task CheckWarmCancellation()
    {
        SetMode("slow");
        int count = Children().Length;
        Task warm = StreamingVoice.WarmAsync();
        Require(ReferenceEquals(warm, StreamingVoice.WarmAsync()), "多个预热请求未合并。");
        using var child = await LaunchedAfter(count);
        Require(StreamingVoice.ModelState == VoiceModelState.Warming, "缺少预热状态。");
        var clock = Stopwatch.StartNew();
        await StreamingVoice.ReleaseAsync();
        try
        {
            await warm;
            throw new Exception("过期预热错误地成功。");
        }
        catch (OperationCanceledException) { }
        await Exited(child);
        Require(clock.ElapsedMilliseconds < 3000 && StreamingVoice.ModelState == VoiceModelState.Cold,
            "预热取消未及时回收模型。");
        SetMode(null);
        Console.WriteLine("通过 并发预热合并与加载中取消，释放 {0} ms", clock.ElapsedMilliseconds);
    }

    private static async Task CheckRetryAndInstall()
    {
        SetMode("fail");
        try
        {
            await StreamingVoice.WarmAsync();
            throw new Exception("无效语音包错误地加载成功。");
        }
        catch (IOException) { }
        Require(StreamingVoice.ModelState == VoiceModelState.Failed, "加载失败未显示。");
        SetMode(null);
        int count = Children().Length;
        var clock = Stopwatch.StartNew();
        await StreamingVoice.WarmAsync();
        using var child = await LaunchedAfter(count);
        Require(StreamingVoice.Ready, "重试后引擎仍未就绪。");
        Console.WriteLine("实包冷预热 {0} ms，子进程私有内存 {1:F0} MiB",
            clock.ElapsedMilliseconds, child.PrivateMemorySize64 / 1048576.0);
        using (await StreamingVoice.HoldForInstallAsync(CancellationToken.None))
        {
            await Exited(child);
            Require(StreamingVoice.ModelState == VoiceModelState.Installing, "导入未持有引擎占用状态。");
            await StreamingVoice.WarmAsync();
            RejectCapture();
            Require(Children().Length == count + 1, "安装期间启动了引擎。");
        }
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try
            {
                using (await StreamingVoice.HoldForInstallAsync(cancel.Token))
                {
                }
                throw new Exception("已取消的安装取得了租约。");
            }
            catch (OperationCanceledException) { }
        }
        Require(StreamingVoice.ModelState == VoiceModelState.Cold, "安装租约释放失败。");
        Console.WriteLine("通过 实包重试、安装期间阻止预热及收音、取消导入");
    }

    private static async Task CheckColdInputCancellation()
    {
        SetMode("slow");
        int count = Children().Length;
        var input = new StreamingChecks.PacedInput(new byte[32000], realTime: true, holdToTalk: true);
        using var capture = new StreamingVoice(() => input);
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int partials = 0;
        using (var unapproved = new StreamingVoice(() => throw new Exception("未授权时打开了输入。")))
            Require(!unapproved.Start(true, null, null, () => false, (_, __) => { }), "听写跳过了授权检查。");
        Require(capture.Start(true, _ => Interlocked.Increment(ref partials), null, () => true,
            (text, error) => completed.TrySetResult(text.Length == 0 && error == null)), "取消夹具启动失败。");
        using var child = await LaunchedAfter(count);
        Require(input.Started.IsSet && StreamingVoice.ModelState == VoiceModelState.Warming, "录音未与模型冷启动并行。");
        capture.Cancel();
        await Until(() => completed.Task.IsCompleted, 3000);
        await Exited(child);
        Require(await completed.Task && partials == 0 && !StreamingVoice.Ready, "取消后仍交付了听写结果。");
        SetMode(null);
        Console.WriteLine("通过 输入授权、冷加载中停止收音及屏蔽旧结果");
    }

    private static async Task CheckIdleAndDictation(byte[] pcm)
    {
        StreamingVoice.SetRetention(0);
        int count = Children().Length;
        await StreamingVoice.WarmAsync();
        Require(!StreamingVoice.Ready && Children().Length == count, "按需模式启动了被动预热。");
        await Dictate(pcm, "按需冷听写");
        Require(!StreamingVoice.Ready && Children().Length == count + 1, "按需听写未立即释放模型。");

        StreamingVoice.SetRetention(300);
        count = Children().Length;
        await StreamingVoice.WarmAsync();
        using var child = await LaunchedAfter(count);
        await Dictate(pcm, "已就绪听写", verifyExclusive: true);
        var idle = Stopwatch.StartNew();
        await Task.Delay(1500);
        StreamingVoice.SetRetention(15);
        await Task.Delay(1500);
        await StreamingVoice.WarmAsync();
        Require(StreamingVoice.Ready && Children().Length == count + 1, "空闲期间未复用就绪进程。");
        await Exited(child, 16000);
        Require(!StreamingVoice.Ready && idle.ElapsedMilliseconds >= 14500 && idle.ElapsedMilliseconds < 17600,
            "空闲期限不合理，或切换模式与悬停延长了原期限。");
        Console.WriteLine("通过 300 秒切换至 15 秒的空闲回收，实测 {0} ms", idle.ElapsedMilliseconds);
    }

    private static async Task Dictate(byte[] pcm, string label, bool verifyExclusive = false)
    {
        var input = new StreamingChecks.PacedInput(pcm, realTime: true, holdToTalk: true);
        using var capture = new StreamingVoice(() => input);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        long partial = -1;
        Require(capture.Start(true, text =>
        {
            if (text.Length != 0)
                Interlocked.CompareExchange(ref partial, input.Clock.ElapsedMilliseconds, -1);
        }, null, () => true, (text, error) =>
        {
            if (error != null)
                result.TrySetException(error);
            else
                result.TrySetResult(text);
        }), "未启动合成 PCM。");
        if (verifyExclusive)
        {
            RejectCapture();
            try
            {
                using (await StreamingVoice.HoldForInstallAsync(CancellationToken.None))
                {
                }
                throw new Exception("听写时仍能获取安装租约。");
            }
            catch (InvalidOperationException) { }
        }
        await Task.Delay(pcm.Length / 32 + 100);
        long release = input.Clock.ElapsedMilliseconds;
        capture.Finish();
        await Until(() => result.Task.IsCompleted, 28000);
        string textResult = await result.Task;
        Require(Spoken.TryConvert(textResult, out string script) && script.Contains("点击 查询"),
            "合成口令未转成可核对的草稿。");
        Require(partial >= 0, "流式听写没有交付中间结果。");
        Console.WriteLine("{0}  首次中间结果 {1} ms，松开到稿 {2} ms",
            label, partial, input.Clock.ElapsedMilliseconds - release);
    }

    private static void RejectCapture()
    {
        bool opened = false;
        using var other = new StreamingVoice(() => { opened = true; throw new InvalidOperationException(); });
        try
        {
            other.Start(true, null, null, () => true, (_, __) => { });
            throw new Exception("并发录音获得了设备槽。");
        }
        catch (InvalidOperationException) { }
        Require(!opened, "另一会话越过授权打开了输入夹具。");
    }

    private static async Task CheckPanels()
    {
        var storage = new LocalStore(Path.Combine(root, "panels"));
        storage.Save(new Preferences { Voice = StreamingVoice.Language });
        var first = NewPanel(storage);
        var second = NewPanel(storage);
        try
        {
            int count = Children().Length;
            first.W.Show();
            await Until(() => first.FixtureVoiceCaption == "听写就绪  F8");
            using var child = await LaunchedAfter(count);
            second.W.Show();
            await Until(() => second.FixtureVoiceCaption == "听写就绪  F8");
            ((ITrayPanel)first).SetTrayOpen(false);
            Require(StreamingVoice.Ready && !child.HasExited, "隐藏单个窗口释放了其他可见窗口的模型。");
            ((ITrayPanel)second).SetTrayOpen(false);
            await Exited(child);
            Require(StreamingVoice.ModelState == VoiceModelState.Cold, "进入托盘后仍保留模型。");

            SetMode("slow");
            second.W.Show();
            await Until(() => second.FixtureVoiceCaption == "预热中  F8");
            using var warming = await LaunchedAfter(count + 1);
            second.FixtureSaveVoice("en-US", 0);
            await Exited(warming);
            Require(first.FixtureLanguage == "en-US" && second.FixtureLanguage == "en-US" && second.FixtureVoiceCaption == "说话  F8",
                "跨窗口热切换未同步或显示旧状态。");
            second.FixtureSaveVoice(StreamingVoice.Language, 0);
            second.CheckFixtureVoiceOptions();
            Require(Children().Length == count + 2, "切到按需时自动拉起了模型。");
            await CheckNarrationHandoff(first, second);
        }
        finally
        {
            SetMode(null);
            first.W.Close();
            second.W.Close();
            await StreamingVoice.ReleaseAsync();
        }
        Console.WriteLine("通过 隔离桌面双窗口、就绪与预热文案、托盘隐藏、热切换、选项绑定");
    }

    private static async Task CheckNarrationHandoff(PanelUI first, PanelUI second)
    {
        var active = new NarrationProbe();
        int creations = 0;
        var coordinator = new NarrationCoordinator(() =>
        {
            Interlocked.Increment(ref creations);
            return active;
        });
        using var firstSpeaker = new Narrator(coordinator);
        using var secondSpeaker = new Narrator(coordinator);
        first.BindFixtureNarrator(firstSpeaker);
        second.BindFixtureNarrator(secondSpeaker);
        var playback = firstSpeaker.AnnounceStageAsync(NarrationStage.Running);
        await Until(() => active.Started, 3000);
        try
        {
            var pending = secondSpeaker.AnnounceStageAsync(NarrationStage.Completed);
            var quiet = PanelUI.FixtureQuietForInput();
            await Until(() => active.Cancelled && pending.IsCompleted, 3000);
            Require(!quiet.IsCompleted && creations == 1, "朗读资源释放前已允许开始收音。");
            active.Release.TrySetResult(true);
            await Until(() => quiet.IsCompleted, 3000);
            await quiet;
            Require(await playback == NarrationResult.Interrupted && await pending == NarrationResult.Interrupted &&
                active.Disposed && creations == 1, "朗读未释放，或已取消的待播请求重新启动。");
        }
        finally { active.Release.TrySetResult(true); }
        Console.WriteLine("通过 跨窗口停止当前与待播朗读，等待播放资源释放");
    }

    private static async Task CheckRoomWarmth()
    {
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new[] { new RoomInput(releaseFirst.Task), new RoomInput(Task.CompletedTask) };
        int opened = 0;
        var targetWindow = new Window
        {
            Title = "持续对话测试窗口", Width = 240, Height = 140,
            ShowActivated = false, ShowInTaskbar = false
        };
        PanelUI panel = null;
        SetMode(RoomWorker);
        try
        {
            targetWindow.Show();
            using var process = Process.GetCurrentProcess();
            var target = new Target
            {
                H = new WindowInteropHelper(targetWindow).Handle, Pid = process.Id,
                Start = Native.Start(process.Id), Title = targetWindow.Title, Exe = "语音测试"
            };
            int workers = Children().Length;
            // 使用正式面板路径，包含持续对话结束时的模型回收。
            panel = new PanelUI(false, new LocalStore(Path.Combine(root, "room-preferences")),
                windows: () => new List<Target> { target });
            panel.BindFixtureRoom(target, language =>
            {
                Require(language == StreamingVoice.Language, "未选择增强语音。");
                int index = Interlocked.Increment(ref opened) - 1;
                Require(index < inputs.Length, "持续对话重复打开了识别器。");
                return inputs[index];
            });
            panel.W.ShowActivated = false;
            panel.W.ShowInTaskbar = false;
            panel.W.Show();
            await Until(() => StreamingVoice.Ready, 5000, "语音模型夹具未就绪。");
            using var worker = await LaunchedAfter(workers);

            panel.StartFixtureRoom();
            await Until(() => panel.FixtureRoomListening, 5000, "持续对话未开始收音。");
            panel.W.WindowState = WindowState.Minimized;
            await panel.W.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(panel.W.WindowState == WindowState.Minimized && panel.FixtureRoomListening &&
                inputs[0].CanStart() && inputs[0].Stops == 0 && StreamingVoice.Ready && !worker.HasExited,
                "主窗口最小化时，在线且未静音的持续对话或增强模型被停止。");

            panel.Stop("已结束测试对话。");
            panel.StartFixtureRoom();
            await Until(() => inputs[0].Stops == 1, 5000, "结束对话后旧识别器未收到停止信号。");
            Require(panel.FixtureRoomWaitingForRelease && Volatile.Read(ref opened) == 1,
                "快速重开未等待旧识别器释放。");
            releaseFirst.TrySetResult(true);
            await Until(() => panel.FixtureRoomListening, 5000, "旧识别器释放后未恢复收音。");
            await panel.W.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(Volatile.Read(ref opened) == 2 && inputs[0].Disposals == 1 && inputs[1].CanStart() &&
                inputs[1].Stops == 0 && StreamingVoice.Ready && !worker.HasExited && Children().Length == workers + 1,
                "上一场对话的延迟释放取消了快速重开的收音或模型。");

            panel.Stop("已结束测试对话。");
            await Until(() => inputs[1].Disposals == 1 && panel.FixtureRoomReleased && worker.HasExited,
                5000, "最小化时结束对话未释放收音和增强模型。");
            Require(inputs[1].Stops == 1 && StreamingVoice.ModelState == VoiceModelState.Cold,
                "结束持续对话后资源状态未恢复。");

            // 用真实的流式识别会话和无音频输入检查静音时的取消路径。
            var silent = new StreamingChecks.PacedInput(Array.Empty<byte>(), realTime: false, holdToTalk: true);
            panel.OpenRoomInput = language =>
            {
                Require(language == StreamingVoice.Language, "静音检查未选择增强语音。");
                return new StreamingVoice(() => silent);
            };
            panel.StartFixtureRoom();
            await Until(() => panel.FixtureRoomListening && silent.Started.IsSet && StreamingVoice.Ready,
                5000, "静音前增强语音未开始收音。");
            using var mutedWorker = await LaunchedAfter(workers + 1);
            panel.MuteFixtureRoom();
            await Until(() => panel.FixtureRoomMutedAndReleased && mutedWorker.HasExited &&
                StreamingVoice.ModelState == VoiceModelState.Cold, 5000,
                "静音后未释放收音和增强模型，或意外结束了持续对话。");
        }
        finally
        {
            releaseFirst.TrySetResult(true);
            panel?.W.Close();
            targetWindow.Close();
            await StreamingVoice.ReleaseAsync();
            SetMode(null);
        }
        Console.WriteLine("通过  在线时最小化保留增强语音、快速重开、结束释放模型和静音停止收音");
    }

    private sealed class RoomInput : PilotVoice.IContinuousRecognitionSession
    {
        private readonly Task release;
        private int stops, disposals;
        internal int Stops => Volatile.Read(ref stops);
        internal int Disposals => Volatile.Read(ref disposals);
        internal Func<bool> CanStart { get; private set; }
        public PilotVoice.InputMeter Meter { private get; set; }

        internal RoomInput(Task release) => this.release = release;

        public bool StartContinuous(Action<string> segment, Func<bool> canStart, Action<Exception> completed)
        {
            CanStart = canStart;
            return canStart();
        }

        public Task StopContinuousAsync()
        {
            Interlocked.Increment(ref stops);
            return release;
        }

        public void Finish() => throw new InvalidOperationException("夹具应当停止持续收音。");
        public void Dispose() => Interlocked.Increment(ref disposals);
    }

    private sealed class NarrationProbe : INarrationEngine
    {
        internal volatile bool Started, Cancelled, Disposed;
        internal readonly TaskCompletionSource<bool> Release =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Prepare(NarrationSettings settings) => true;
        public void Speak(string text, Action<NarrationResult> completed) => Started = true;
        public void Cancel() => Cancelled = true;
        public void Dispose() => Disposed = Release.Task.Wait(5000);
    }

    private static PanelUI NewPanel(LocalStore store)
    {
        var panel = new PanelUI(false, store, true, () => new List<Target>());
        panel.W.ShowActivated = false;
        panel.W.ShowInTaskbar = false;
        panel.BindFixtureVoiceWarmth();
        return panel;
    }

    private static async Task CheckShutdown()
    {
        SetMode("slow");
        StreamingVoice.SetRetention(60);
        int count = Children().Length;
        var warm = StreamingVoice.WarmAsync();
        using var child = await LaunchedAfter(count);
        StreamingVoice.Shutdown();
        try
        {
            await warm;
            throw new Exception("退出后预热仍完成。");
        }
        catch (OperationCanceledException) { }
        await Exited(child);
        await StreamingVoice.WarmAsync();
        RejectCapture();
        Require(Children().Length == count + 1, "退出后重新启动了模型。");
        Console.WriteLine("通过 退出中断加载、禁止重新预热或收音");
    }

    private static void SetMode(string mode) => Environment.SetEnvironmentVariable(ModeVariable, mode);
    private static string[] Children() => Directory.GetFiles(root, "child-*");

    private static async Task<Process> LaunchedAfter(int count)
    {
        await Until(() => Children().Length > count);
        string path = Children().OrderByDescending(File.GetLastWriteTimeUtc).First();
        return Process.GetProcessById(int.Parse(Path.GetFileName(path).Substring("child-".Length)));
    }

    private static Task Exited(Process child, int ms = 3000) => Until(() => child.HasExited, ms);

    private static async Task Until(Func<bool> condition, int ms = 26000, string message = "等待夹具状态超时。")
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds >= ms)
                throw new TimeoutException(message);
            await Task.Delay(20);
        }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

sealed partial class PanelUI
{
    internal void BindFixtureVoiceWarmth() => InstallVoiceWarmth(() => true);
    internal string FixtureVoiceCaption => B("Mic").Content as string;
    internal string FixtureLanguage => prefs.Voice;
    internal static Task FixtureQuietForInput() => QuietForInputAsync();

    internal void BindFixtureRoom(Target target, Func<string, PilotVoice.IContinuousRecognitionSession> open)
    {
        prefs.Url = "http://127.0.0.1:1/v1/chat/completions";
        prefs.Model = "voice-warmth-fixture";
        prefs.Voice = StreamingVoice.Language;
        prefs.VoiceWarmSeconds = 300;
        prefs.DisableUpdateCheck = true;
        R("Silent").IsChecked = true;
        C("Strict").IsChecked = true;
        C("Picture").IsChecked = false;
        picker.ItemsSource = new[] { target };
        picker.SelectedItem = target;
        OpenRoomInput = open;
        ListenDecision = (_, __, ___, ____, _____) => throw new InvalidOperationException("夹具不应请求模型。");
        BindFixtureVoiceWarmth();
    }

    internal bool FixtureRoomListening => room?.Online == true && room.Listening && !room.Muted;
    internal bool FixtureRoomWaitingForRelease => room?.Online == true && room.Starting && !room.Releasing.IsCompleted;
    internal bool FixtureRoomMutedAndReleased => room?.Online == true && room.Muted && !room.Listening &&
        room.Releasing.Status == TaskStatus.RanToCompletion;
    internal bool FixtureRoomReleased => room == null && recording != this;
    internal void StartFixtureRoom() => StartRoom((Target)picker.SelectedItem, prefs.Options(), false, 0);
    internal void MuteFixtureRoom() => MuteRoom(room);

    internal void BindFixtureNarrator(Narrator narrator)
    {
        var field = typeof(PanelUI).GetField("speaker", BindingFlags.Instance | BindingFlags.NonPublic);
        ((Narrator)field.GetValue(this)).Dispose();
        field.SetValue(this, narrator);
    }

    internal void FixtureSaveVoice(string language, int seconds)
    {
        var updated = prefs.Copy();
        updated.Voice = language;
        updated.VoiceWarmSeconds = seconds;
        store.Save(updated);
        ApplyVoicePreferences(updated);
        prefs = updated;
        PrepareVoice();
    }

    internal void CheckFixtureVoiceOptions()
    {
        BeginSheet("夹具设置", "保存", () => { });
        var speech = Choice("本机听写语言", prefs.Voice, new[] { StreamingVoice.Language });
        var apply = VoiceOptions(speech, true);
        var retention = Body.Children.OfType<System.Windows.Controls.ComboBox>().Last();
        VoiceWarmthChecks.Require(retention.SelectedIndex == 0 && retention.IsEnabled, "按需选项显示错误。");
        var edited = prefs.Copy();
        retention.SelectedIndex = 3;
        apply(edited);
        VoiceWarmthChecks.Require(edited.VoiceWarmSeconds == 300, "选项未写入候选设置。");
        speech.SelectedIndex = 0;
        VoiceWarmthChecks.Require(!retention.IsEnabled, "系统听写显示了可编辑的增强语音选项。");
        Dismiss();
    }
}
