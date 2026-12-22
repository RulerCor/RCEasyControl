using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

internal static class UpdateUiChecks
{
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    const string ReleaseRoot = "https://github.com/RulerCor/RCEasyControl/releases/";
    const string LatestUrl = ReleaseRoot + "latest/download/RCEasyControl-update-v1.txt";
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly string SavedMarker = "update-test-" + Guid.NewGuid().ToString("N");
    static readonly string SessionMarker = "update-test-" + Guid.NewGuid().ToString("N");
    static readonly string OtherMarker = "update-test-" + Guid.NewGuid().ToString("N");
    static readonly Version Running = PanelUI.AppVersion;
    static readonly Version Older = new Version(0, 0, 0);
    static readonly Version Newer = new Version(Running.Major + 1, 0, 0);
    static readonly string InstallerUrl = ReleaseRoot + "download/v" + Newer +
        "/RCEasyControl-" + Newer + "-windows-x64-setup.exe";
    static readonly byte[] Sample = Encoding.ASCII.GetBytes("update UI checks: no executable data");

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            bool handoffOnly = args.Length == 1 && args[0] == "--handoff-only";
            Check(args.Length == 0 || handoffOnly, "请通过 PrivateRun 启动 UpdateUiChecks.exe，可指定 --handoff-only 仅检查交接。");
            RequirePrivateDesktop();
            foreach (string name in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
                Environment.SetEnvironmentVariable("RCEASYCONTROL_" + name, null);

            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Environment.SetEnvironmentVariable("TEMP", root);
                Environment.SetEnvironmentVariable("TMP", root);
                Equal(root, Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), "更新临时目录");
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                Exception failure = null;
                app.Dispatcher.InvokeAsync(async () =>
                {
                    try { await Run(root, handoffOnly); }
                    catch (Exception error) { failure = error; }
                    finally { app.Shutdown(); }
                });
                app.Run();
                if (failure != null) throw new InvalidOperationException("软件更新界面检查未通过。", failure);
                Console.WriteLine(handoffOnly ? "软件下载与交接离线检查通过（6 组）。" : "软件更新界面离线检查通过（9 组）。");
                return 0;
            }
            finally { Directory.Delete(root, true); }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static async Task Run(string root, bool handoffOnly)
    {
        VersionOrdering();
        Console.WriteLine("通过：应用版本比较");
        InstanceMatching();
        Console.WriteLine("通过：同路径实例匹配、排除自身和其他目录、处理退出及无法查询的实例");
        using (var key = new RSACryptoServiceProvider(3072,
            new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey }) { PersistKeyInCsp = false })
        {
            if (!handoffOnly)
            {
                using (var fixture = new Fixture(root, "preferences", key))
                    await PracticePreferences(fixture);
                Console.WriteLine("通过：自动与手动偏好隔离、练习窗口无被动请求");
                using (var fixture = new Fixture(root, "manual", key))
                    await ManualFailureAndClose(fixture);
                Console.WriteLine("通过：签名失败提示、关闭面板取消手动检查");
                using (var fixture = new Fixture(root, "automatic", key))
                    await AutomaticDiscovery(fixture);
                Console.WriteLine("通过：自动发现、并行任务提示同步、关闭窗口取消自动检查");
            }
            using (var fixture = new Fixture(root, "download", key))
                await SingleDownload(fixture);
            Console.WriteLine("通过：安装包等待确认、单面板重复确认防重与取消清理");
            using (var fixture = new Fixture(root, "parallel-download", key))
                await ParallelDownload(fixture);
            Console.WriteLine("通过：并行面板同版本防重、取消后另一面板可重试");
            using (var fixture = new Fixture(root, "setup-handoff", key))
                await SetupHandoff(fixture);
            Console.WriteLine("通过：模拟启动异常、交接期间防重、交接后可重试");
            using (var fixture = new Fixture(root, "installed-handoff", key))
                await InstalledHandoff(fixture);
            Console.WriteLine("通过：安装版交接前检测 MCP 等实例，退出后可重试并保留旧交接文件");
        }
    }

    static void VersionOrdering()
    {
        Equal(new Version(Assembly.GetExecutingAssembly().GetName().Version.ToString(3)), Running, "界面显示的应用版本");
        Check(PanelUI.NewerRelease(Newer, Running) && !PanelUI.NewerRelease(Older, Running) &&
            !PanelUI.NewerRelease(Running, Running), "应用版本应区分新版本、旧版本和同版本。");
        var installed = new Version(1, 9, 49, 99);
        Check(PanelUI.NewerRelease(new Version(1, 10, 0), installed) &&
            PanelUI.NewerRelease(new Version(1, 9, 50), installed) &&
            !PanelUI.NewerRelease(new Version(1, 9, 49), installed), "应按三段数字比较，忽略运行版本的修订号。");
        Check(!PanelUI.NewerRelease(new Version(2, 0), installed) &&
            !PanelUI.NewerRelease(new Version(2, 0, 0, 0), installed) &&
            !PanelUI.NewerRelease(Newer, new Version(1, 9)) &&
            !PanelUI.NewerRelease(null, installed) && !PanelUI.NewerRelease(Newer, null),
            "应拒绝空版本与格式无效的版本。");
    }

    static void InstanceMatching()
    {
        const int self = 1, portable = 2, exited = 3, unreadable = 4, mcp = 5;
        const string installed = @"C:\安装目录\RCEasyControl.exe";
        var images = new Dictionary<int, (bool Exited, string ImagePath)>
        {
            [portable] = (false, @"C:\其他目录\RCEasyControl.exe"),
            [exited] = (true, installed),
            [unreadable] = (false, null),
            [mcp] = (false, @"c:\安装目录\RCEASYCONTROL.EXE")
        };
        PanelUI.UpdateInstanceStatus Match(params int[] ids) =>
            PanelUI.CheckUpdateInstances(installed, self, ids, id => images[id]);
        Equal(PanelUI.UpdateInstanceStatus.Clear, Match(self, portable, exited), "自身应跳过，同名便携版和已退出实例不占用安装");
        Equal(PanelUI.UpdateInstanceStatus.Unknown, Match(self, unreadable), "文件路径无法查询时暂停更新");
        Equal(PanelUI.UpdateInstanceStatus.InUse, Match(self, unreadable, mcp), "无界面的同路径 MCP 实例占用安装");
    }

    static async Task PracticePreferences(Fixture fixture)
    {
        var shared = fixture.Store("shared");
        var separate = fixture.Store("separate", "separate", OtherMarker, disabled: true);
        var panel = await fixture.Open(shared);
        Equal("连接模型", panel.Get<TextBlock>("SheetTitle").Text, "首次使用设置");
        var provider = Id<ComboBox>(panel, "Provider");
        provider.SelectedItem = provider.Items.OfType<ModelCatalog.Provider>().Single(p => p.Id == "custom");
        Id<TextBox>(panel, "ServiceUrl").Text = Endpoint("session");
        Id<TextBox>(panel, "CustomModel").Text = "fixture-session";
        Id<PasswordBox>(panel, "ApiKey").Password = SessionMarker;
        Id<ComboBox>(panel, "Retention").SelectedIndex = 0;
        Click(panel, "Accept");
        Check(!InSheet(panel) && Load(shared).StoreRevision == null, "会话连接应保留在当前窗口。");

        // Simulate a saved connection created by another instance while this panel has a session connection.
        shared.Save(SavedConnection("saved", SavedMarker));
        var peer = await fixture.Open(shared);
        var unrelated = await fixture.Open(separate);
        string separateRevision = Load(separate).StoreRevision;
        OpenUpdates(panel);
        Equal(false, Id<CheckBox>(panel, "AutoUpdateCheck").IsChecked, "便携副本默认自动检查");
        Equal("RCEasyControl  " + Running, Info(panel, "UpdateVersion"), "更新页显示当前版本");
        CheckNoMarkers(panel);

        ToggleAutomatic(panel, true);
        var enabled = Load(shared);
        Check(!enabled.DisableUpdateCheck && enabled.CheckPortable, "便携版自动检查应当已启用。");
        Check(!PreferencesOf(peer).DisableUpdateCheck && PreferencesOf(peer).CheckPortable, "共享设置的并行窗口应同步启用。");
        CheckConnection(enabled, "saved", SavedMarker, persisted: true);
        CheckConnection(PreferencesOf(panel), "session", SessionMarker, persisted: false);
        Check(PreferencesOf(unrelated).DisableUpdateCheck && !PreferencesOf(unrelated).CheckPortable,
            "开启自动检查不应改变独立设置的窗口。");
        LeaveUpdates(panel);
        var optedIn = await fixture.Open(shared);
        await Idle();
        foreach (var practice in new[] { panel, peer, unrelated, optedIn })
            Check(Field<DispatcherTimer>(practice, "updateTimer") == null, "练习窗口不应注册自动检查计时器。");
        Check(PreferencesOf(optedIn).CheckPortable, "新开的练习窗口应载入已开启的便携更新偏好。");
        optedIn.W.Close();
        fixture.Feed.Verify(0, 0, "打开更新设置和开启自动检查");

        OpenUpdates(panel);
        Equal(true, Id<CheckBox>(panel, "AutoUpdateCheck").IsChecked, "重新打开后自动检查仍启用");
        ToggleAutomatic(panel, false);
        var disabled = Load(shared);
        Check(disabled.DisableUpdateCheck && !disabled.CheckPortable, "关闭自动检查应保存便携偏好。");
        Check(PreferencesOf(peer).DisableUpdateCheck && !PreferencesOf(peer).CheckPortable, "另一窗口应同步关闭。");
        CheckConnection(disabled, "saved", SavedMarker, persisted: true);
        CheckConnection(PreferencesOf(peer), "saved", SavedMarker, persisted: true);
        CheckConnection(PreferencesOf(panel), "session", SessionMarker, persisted: false);
        Equal(separateRevision, Load(separate).StoreRevision, "独立设置的存储版本");
        Check(PreferencesOf(unrelated).DisableUpdateCheck && !PreferencesOf(unrelated).CheckPortable,
            "独立设置的窗口不应随另一份设置改变。");
        CheckConnection(PreferencesOf(unrelated), "separate", OtherMarker, persisted: true);
        fixture.Feed.Verify(0, 0, "关闭自动检查");

        fixture.Manifest(Running);
        Click(panel, "Accept");
        await Wait(() => Info(panel, "UpdateStatus") == "已是最新稳定版。" && Accept(panel).IsEnabled, "手动检查应在自动检查关闭时完成");
        Equal(false, Id<CheckBox>(panel, "AutoUpdateCheck").IsChecked, "手动检查后的自动检查");
        Equal(disabled.StoreRevision, Load(shared).StoreRevision, "手动检查应保持持久化设置");
        CheckConnection(PreferencesOf(panel), "session", SessionMarker, persisted: false);
        CheckNoMarkers(panel);
        fixture.Feed.Verify(1, 0, "手动检查");
        fixture.NoModelRequests();
    }

    static async Task ManualFailureAndClose(Fixture fixture)
    {
        var panel = await fixture.Open(fixture.Store("profile", "saved", SavedMarker));
        OpenUpdates(panel);
        fixture.Manifest(Newer, invalidSignature: true);
        Click(panel, "Accept");
        await Wait(() => Info(panel, "UpdateStatus").StartsWith("无法验证 GitHub 发布信息。", StringComparison.Ordinal) &&
            Accept(panel).IsEnabled, "签名失败后应显示错误并恢复手动检查");
        Equal("检查更新", Accept(panel).Content, "签名失败后的主按钮");
        Equal("RCEasyControl  " + Running, Info(panel, "UpdateVersion"), "签名失败后的版本");
        Notice(panel, null);

        var pending = fixture.Feed.Delay(LatestUrl);
        Click(panel, "Accept");
        await Wait(() => pending.Started, "等待手动检查请求");
        Check(!Accept(panel).IsEnabled && !Id<CheckBox>(panel, "AutoUpdateCheck").IsEnabled,
            "检查期间应禁用重复确认和偏好修改。");
        Equal("取消", panel.Get<Button>("Decline").Content, "请求期间的关闭按钮");
        Click(panel, "Decline");
        await Wait(() => pending.Canceled && fixture.Feed.Released == 2, "关闭更新面板应取消请求");
        await pending.RespondLate(fixture.Signed(Newer));
        Check(InSheet(panel) && panel.Get<TextBlock>("SheetTitle").Text == "设置",
            "更新检查取消后的晚到响应不应覆盖父目录。");
        Click(panel, "Dismiss");
        Notice(panel, null);
        OpenUpdates(panel);
        Equal("检查更新", Accept(panel).Content, "重新打开后应可重试");
        Equal("", Info(panel, "UpdateStatus"), "重新打开后清除已取消请求的状态");
        fixture.Feed.Verify(2, 0, "签名校验与取消");
        fixture.NoModelRequests();
    }

    static async Task AutomaticDiscovery(Fixture fixture)
    {
        var store = fixture.Store("profile", "saved", SavedMarker);
        var first = await fixture.Open(store, automaticTimer: true);
        var second = await fixture.Open(store);
        await Tick(first);
        fixture.Feed.Verify(0, 0, "自动检查未启用");

        OpenUpdates(first);
        ToggleAutomatic(first, true);
        await Tick(first);
        fixture.Feed.Verify(0, 0, "更新面板打开期间");
        LeaveUpdates(first);

        fixture.Manifest(Running);
        await Tick(first);
        await AutomaticFinished(first, fixture, 1);
        Notice(first, null);
        Notice(second, null);

        fixture.Manifest(Newer, invalidSignature: true);
        await Tick(first);
        await AutomaticFinished(first, fixture, 2);
        Notice(first, null);
        Notice(second, null);
        Check(!InSheet(first) && !InSheet(second), "自动验签失败时不应打开更新面板。");

        fixture.Manifest(Newer);
        await Tick(first);
        await AutomaticFinished(first, fixture, 3);
        Notice(first, Newer);
        Notice(second, Newer);
        var late = await fixture.Open(store, automaticTimer: true);
        Notice(late, Newer);
        await Tick(late);
        fixture.Feed.Verify(3, 0, "并行窗口不重复自动检查");
        Click(second, "UpdateNotice");
        Check(Info(second, "UpdateVersion").StartsWith("发现新版本  " + Newer, StringComparison.Ordinal),
            "并行任务窗口应显示同一已验证版本。");
        Equal("下载并打开安装包", Accept(second).Content, "便携更新操作");
        Equal("已验证发布签名。", Info(second, "UpdateStatus"), "并行窗口的签名状态");
        Click(second, "Decline");
        fixture.Feed.Verify(3, 0, "打开并行任务窗口的更新提示");

        fixture.Manifest(Older);
        await Tick(first);
        await AutomaticFinished(first, fixture, 4);
        foreach (var panel in new[] { first, second, late }) Notice(panel, null);

        var pending = fixture.Feed.Delay(LatestUrl);
        await Tick(first);
        await Wait(() => pending.Started, "等待自动检查请求");
        var timer = Field<DispatcherTimer>(first, "updateTimer");
        timer.Interval = TimeSpan.FromSeconds(25);
        timer.Start();
        first.W.Close();
        Check(!timer.IsEnabled, "关闭窗口应停止检查计时器。");
        await Wait(() => pending.Canceled && fixture.Feed.Released == 5 &&
            Field<CancellationTokenSource>(first, "updateCheck") == null, "关闭窗口应取消自动检查");
        await pending.RespondLate(fixture.Signed(Newer));
        Notice(second, null);
        Notice(late, null);
        fixture.Feed.Verify(5, 0, "自动检查与迟到响应");
        fixture.NoModelRequests();
    }

    static async Task SingleDownload(Fixture fixture)
    {
        var panel = await fixture.OpenUpdatesWithoutModel("profile");
        await DiscoverUpdate(fixture, panel);
        fixture.Feed.Verify(1, 0, "发现版本后等待明确确认");

        Click(panel, "Accept");
        Equal("测试窗口不启动安装。", Info(panel, "UpdateStatus"), "练习窗口的安装保护");
        fixture.Feed.Verify(1, 0, "练习窗口的下载保护");

        var pending = fixture.Feed.Delay(InstallerUrl);
        // The handler holds the download at its headers and can only return an HTTP error.
        int alreadyReleased = fixture.Feed.Released;
        ConfirmDownload(panel);
        await Wait(() => pending.Started, "等待下载请求");
        Check(!Accept(panel).IsEnabled, "下载期间应禁用确认按钮。");
        EnableUpdatePath(panel, () => RaiseClick(Accept(panel)));
        await Idle();
        fixture.Feed.Verify(2, 1, "下载期间的重复确认");
        Equal(1, DownloadDirectories(fixture).Length, "下载临时目录数");

        panel.W.Close();
        await Wait(() => pending.Canceled && fixture.Feed.Released == alreadyReleased + 1 &&
            DownloadDirectories(fixture).Length == 0,
            "关闭窗口应取消下载并清理临时目录");
        pending.Reject();
        fixture.Feed.Verify(2, 1, "取消下载");
        fixture.NoModelRequests();
    }

    static async Task ParallelDownload(Fixture fixture)
    {
        var first = await fixture.OpenUpdatesWithoutModel("first");
        var second = await fixture.OpenUpdatesWithoutModel("second");
        await DiscoverUpdate(fixture, first);
        await DiscoverUpdate(fixture, second);

        var pending = fixture.Feed.Delay(InstallerUrl);
        ConfirmDownload(first);
        ConfirmDownload(second);
        OtherPanelDownloading(second);
        await Wait(() => pending.Started, "等待首个并行面板下载");
        Equal(1, DownloadDirectories(fixture).Length, "并行确认的下载临时目录数");
        fixture.Feed.Verify(3, 1, "并行确认同一版本");

        LeaveUpdates(second);
        Check(!pending.Canceled, "关闭第二个面板的更新页不应取消首个下载。");
        LeaveUpdates(first);
        await Wait(() => pending.Canceled && fixture.Feed.Released == 3 &&
            DownloadDirectories(fixture).Length == 0, "首个面板取消后应清理下载");
        pending.Reject();
        fixture.Feed.Verify(3, 1, "取消后等待重新确认");

        OpenUpdates(second);
        var retry = fixture.Feed.Delay(InstallerUrl);
        ConfirmDownload(second);
        await Wait(() => retry.Started, "等待第二个面板重新确认后的下载");
        retry.Reject();
        await Wait(() => DownloadFailed(second), "HTTP 失败后应恢复确认按钮");
        Equal(0, DownloadDirectories(fixture).Length, "HTTP 失败后的临时目录数");
        fixture.Feed.Verify(4, 2, "取消后由另一面板重试");
        fixture.NoModelRequests();
    }

    static async Task SetupHandoff(Fixture fixture)
    {
        var first = await fixture.OpenUpdatesWithoutModel("first");
        var second = await fixture.OpenUpdatesWithoutModel("second");
        await DiscoverUpdate(fixture, first);
        await DiscoverUpdate(fixture, second);

        int failedLaunches = 0;
        first.StartUpdateSetup = _ =>
        {
            failedLaunches++;
            throw new InvalidOperationException("模拟安装包启动失败。");
        };
        fixture.Feed.Expect(InstallerUrl, _ => Task.FromResult(OkResponse(new ByteArrayContent(Sample))));
        ConfirmDownload(first);
        await Wait(() => DownloadFailed(first), "模拟启动异常后应恢复确认按钮");
        Equal(1, failedLaunches, "模拟启动失败的次数");
        Equal(0, DownloadDirectories(fixture).Length, "模拟启动失败后的临时目录数");

        ProcessStartInfo handoff = null;
        second.StartUpdateSetup = start =>
        {
            handoff = start;
            ConfirmDownload(first);
        };
        fixture.Feed.Expect(InstallerUrl, _ => Task.FromResult(OkResponse(new ByteArrayContent(Sample))));
        ConfirmDownload(second);
        await Wait(() => Accept(second).IsEnabled &&
            Info(second, "UpdateStatus").StartsWith("已打开经核对的安装包。", StringComparison.Ordinal), "等待模拟安装包交接");
        OtherPanelDownloading(first);
        Equal(DownloadDirectories(fixture).Single(), handoff.WorkingDirectory, "交接的临时目录");
        Equal(handoff.WorkingDirectory, Path.GetDirectoryName(handoff.FileName), "交接的安装包位置");
        Check(!handoff.UseShellExecute && handoff.Arguments == "" && File.ReadAllBytes(handoff.FileName).SequenceEqual(Sample),
            "便携更新应交接核对后的文件及正确的启动参数。");
        fixture.Feed.Verify(4, 2, "启动异常后的重试与交接期间的重复确认");

        var retry = fixture.Feed.Delay(InstallerUrl);
        ConfirmDownload(first);
        await Wait(() => retry.Started, "交接完成后应允许重新确认");
        retry.Reject();
        await Wait(() => DownloadFailed(first), "交接后的请求应正常结束");
        Equal(handoff.WorkingDirectory, DownloadDirectories(fixture).Single(), "保留交接的临时目录");
        fixture.Feed.Verify(5, 3, "交接后重新确认");
        fixture.NoModelRequests();
    }

    static async Task InstalledHandoff(Fixture fixture)
    {
        const string inUse = "此安装仍被其他 RCEasyControl 实例使用。";
        const string unknown = "无法确认其他 RCEasyControl 实例是否已退出。";
        string installedPath = Path.Combine(fixture.Root, "假安装目录", "RCEasyControl.exe");
        var previousDownloads = DownloadDirectories(fixture);
        var previousInstallers = previousDownloads.SelectMany(path => Directory.GetFiles(path, "*.exe")).ToArray();
        Check(previousInstallers.Length > 0, "应有此前交接留下的模拟安装包。");
        var panel = await fixture.OpenUpdatesWithoutModel("installed", installedPath);
        var status = PanelUI.UpdateInstanceStatus.InUse;
        int probes = 0;
        panel.ProbeUpdateInstances = path =>
        {
            Equal(installedPath, path, "检测应使用当前安装的完整路径");
            probes++;
            return status;
        };
        bool closed = false;
        panel.W.Closed += (_, __) => closed = true;
        var launches = new List<ProcessStartInfo>();
        panel.StartUpdateSetup = start =>
        {
            Check(!closed, "交接应先于主窗口关闭。");
            launches.Add(start);
        };
        await DiscoverUpdate(fixture, panel, "更新并重新打开");
        Equal(0, probes, "检查清单应与实例占用检测隔离");
        bool Blocked(string message) => Accept(panel).IsEnabled &&
            Info(panel, "UpdateStatus").StartsWith(message, StringComparison.Ordinal);

        ConfirmDownload(panel);
        Check(Blocked(inUse) && !closed, "检测到同路径实例时应提示重试并保留主窗口。");
        status = PanelUI.UpdateInstanceStatus.Unknown;
        ConfirmDownload(panel);
        Check(Blocked(unknown) && !closed, "无法确认实例状态时应提示重试并保留主窗口。");
        Equal(2, probes, "确认后的占用预检次数");
        fixture.Feed.Verify(1, 0, "预检拦截后无需下载安装包");
        Equal(previousDownloads.Length, DownloadDirectories(fixture).Length, "预检拦截后的临时目录数");

        status = PanelUI.UpdateInstanceStatus.Clear;
        var pending = fixture.Feed.Delay(InstallerUrl);
        ConfirmDownload(panel);
        await Wait(() => pending.Started, "等待安装版模拟下载");
        status = PanelUI.UpdateInstanceStatus.InUse;
        pending.RespondInstaller();
        await Wait(() => Blocked(inUse), "下载后新启动的同路径 MCP 实例应阻止交接");
        Check(!closed && launches.Count == 0, "交接复查拦截后应保留主窗口和当前版本。");
        Equal(4, probes, "交接前应再次检查占用");
        Equal(previousDownloads.Length, DownloadDirectories(fixture).Length, "中断交接应清理本次下载");

        status = PanelUI.UpdateInstanceStatus.Clear;
        fixture.Feed.Expect(InstallerUrl, _ => Task.FromResult(OkResponse(new ByteArrayContent(Sample))));
        ConfirmDownload(panel);
        await Wait(() => closed, "其他实例退出后应可交接并关闭主窗口");
        Equal(6, probes, "重试应完成两次检查");
        var handoff = launches.Single();
        Check(handoff.Arguments == "--apply-update" && !handoff.UseShellExecute &&
            Path.GetDirectoryName(handoff.FileName) == handoff.WorkingDirectory &&
            File.ReadAllBytes(handoff.FileName).SequenceEqual(Sample), "安装版交接应使用已经核验的临时安装包。");
        Check(previousInstallers.All(path => File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(Sample)),
            "新一轮更新应保留此前交接的安装包。");
        fixture.Feed.Verify(3, 2, "安装版的中断与重试");
        fixture.NoModelRequests();
    }

    static async Task DiscoverUpdate(Fixture fixture, PanelUI panel, string actionLabel = "下载并打开安装包")
    {
        fixture.Manifest(Newer);
        Click(panel, "Accept");
        await Wait(() => Accept(panel).IsEnabled && Equals(Accept(panel).Content, actionLabel), "手动发现新版本");
    }

    static void ConfirmDownload(PanelUI panel) => EnableUpdatePath(panel, () => Click(panel, "Accept"));

    static void OtherPanelDownloading(PanelUI panel)
    {
        Equal("另一个窗口正在处理此版本的更新，请稍后重试。", Info(panel, "UpdateStatus"), "并行下载的提示");
        Check(Accept(panel).IsEnabled, "被拦截的面板应允许稍后重新确认。");
    }

    static bool DownloadFailed(PanelUI panel) => Accept(panel).IsEnabled &&
        Info(panel, "UpdateStatus").StartsWith("下载、校验或启动失败。", StringComparison.Ordinal);

    static string[] DownloadDirectories(Fixture fixture) => Directory.GetDirectories(fixture.Root, "RCEasyControl-update-*");

    static async Task AutomaticFinished(PanelUI panel, Fixture fixture, int count)
    {
        await Wait(() => fixture.Feed.Released == count && Field<CancellationTokenSource>(panel, "updateCheck") == null,
            "等待自动检查完成");
        fixture.Feed.Verify(count, 0, "自动检查只请求清单");
    }

    static async Task Tick(PanelUI panel)
    {
        var timer = Field<DispatcherTimer>(panel, "updateTimer");
        Check(timer != null, "应已注册自动更新计时器。");
        typeof(PanelUI).GetField("nextUpdateCheck", Private).SetValue(null, 0L);
        bool ticked = false;
        EventHandler observer = (_, __) => { timer.Stop(); ticked = true; };
        timer.Stop();
        timer.Tick += observer;
        try
        {
            timer.Interval = TimeSpan.FromMilliseconds(1);
            timer.Start();
            await Wait(() => ticked, "等待自动更新计时器");
        }
        finally
        {
            timer.Stop();
            timer.Tick -= observer;
        }
    }

    static void EnableUpdatePath(PanelUI panel, Action action)
    {
        // Change only this panel's update registration or confirmation callback.
        // The constructor and Loaded handlers still run in practice mode.
        var field = typeof(PanelUI).GetField("practiceOnly", Private);
        Check((bool)field.GetValue(panel), "界面夹具应处于练习模式。");
        field.SetValue(panel, false);
        try { action(); }
        finally { field.SetValue(panel, true); }
    }

    static string Endpoint(string label) => "https://update-ui.invalid/" + Uri.EscapeDataString(label) + "/chat/completions";
    static Preferences SavedConnection(string label, string marker, bool disabled = false) => new Preferences
    {
        Url = Endpoint(label), Model = "fixture-" + label, Key = marker,
        SaveModel = true, Remember = true, ReduceMotion = true, DisableUpdateCheck = disabled
    };

    static Preferences Load(LocalStore store)
    {
        var prefs = store.Load(out bool failed);
        Check(!failed, "无法读取测试设置。");
        return prefs;
    }

    static Preferences PreferencesOf(PanelUI panel) => Field<Preferences>(panel, "prefs");
    static void CheckConnection(Preferences prefs, string label, string marker, bool persisted)
    {
        Check(prefs.Url == Endpoint(label) && prefs.Model == "fixture-" + label && prefs.Key == marker &&
            prefs.SaveModel == persisted && prefs.Remember == persisted &&
            (persisted ? prefs.ReduceMotion : prefs.SessionSelection),
            "更新偏好应保留原连接、凭据和保存方式。");
    }

    static T Field<T>(PanelUI panel, string name) => (T)typeof(PanelUI).GetField(name, Private).GetValue(panel);
    static Button Accept(PanelUI panel) => panel.Get<Button>("Accept");
    static bool InSheet(PanelUI panel) => panel.Get<Grid>("Shade").Visibility == Visibility.Visible;
    static string Info(PanelUI panel, string id) => Id<TextBlock>(panel, id).Text;
    static void LeaveUpdates(PanelUI panel)
    {
        Click(panel, "Decline");
        Equal("设置", panel.Get<TextBlock>("SheetTitle").Text, "软件更新返回设置");
        Click(panel, "Dismiss");
        if (InSheet(panel))
        {
            Equal("快速查找", panel.Get<TextBlock>("SheetTitle").Text, "设置应回到查找入口");
            Click(panel, "Dismiss");
        }
        Check(!InSheet(panel), "关闭根目录应回到工作区。");
    }
    static void OpenUpdates(PanelUI panel)
    {
        var settings = panel.Get<Button>("Settings");
        if (settings.IsVisible) Click(settings);
        else
        {
            Click(panel, "MiniQuick");
            var results = Elements(panel.Get<StackPanel>("SheetBody")).OfType<ListBox>().Single();
            results.SelectedItem = results.Items.OfType<ListBoxItem>()
                .Single(item => AutomationProperties.GetName(item) == "功能  语音与模型设置");
            Click(panel, "Accept");
        }
        Equal("设置", panel.Get<TextBlock>("SheetTitle").Text, "软件更新应从设置进入");
        Click(Id<Button>(panel, "UpdateSettings"));
        Equal("软件更新", panel.Get<TextBlock>("SheetTitle").Text, "设置中的软件更新入口");
    }

    static void ToggleAutomatic(PanelUI panel, bool enabled)
    {
        var option = Id<CheckBox>(panel, "AutoUpdateCheck");
        Check(option.IsEnabled && option.IsChecked != enabled, "自动检查开关应可切换。");
        option.IsChecked = enabled;
        RaiseClick(option);
        Equal(enabled ? "已开启自动检查。" : "已关闭自动检查。仍可手动检查。",
            Info(panel, "UpdateStatus"), "更新偏好保存反馈");
    }

    static void Notice(PanelUI panel, Version version)
    {
        var notice = panel.Get<Button>("UpdateNotice");
        Equal(version == null ? Visibility.Collapsed : Visibility.Visible, notice.Visibility, "更新提示的可见性");
        if (version != null) Equal("更新到 " + version, notice.Content, "更新提示的版本");
    }

    static void CheckNoMarkers(PanelUI panel)
    {
        var texts = Elements(panel.Get<StackPanel>("SheetBody")).OfType<TextBlock>().Select(t => t.Text);
        Check(texts.All(text => !text.Contains(SavedMarker) && !text.Contains(SessionMarker) && !text.Contains(OtherMarker)),
            "软件更新面板不应显示模型凭据。");
    }

    static IEnumerable<FrameworkElement> Elements(FrameworkElement element)
    {
        yield return element;
        if (element is Panel panel)
            foreach (FrameworkElement child in panel.Children)
                foreach (var item in Elements(child)) yield return item;
    }

    static T Id<T>(PanelUI panel, string id) where T : FrameworkElement =>
        Elements(panel.Get<StackPanel>("SheetBody")).OfType<T>()
            .SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == id) ??
        throw new InvalidOperationException("未找到控件 " + id + "。");

    static void Click(PanelUI panel, string name) => Click(panel.Get<Button>(name));
    static void Click(Button button)
    {
        button.UpdateLayout();
        string id = AutomationProperties.GetAutomationId(button);
        Check(button.IsVisible && button.IsEnabled,
            "按钮应可见且可操作：" + button.Name + " " + id + "（可见 " + button.IsVisible + "，可用 " + button.IsEnabled + "）。");
        RaiseClick(button);
    }

    static void RaiseClick(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    static Task Idle() => Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task;
    static async Task Wait(Func<bool> ready, string description)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException(description + "。");
            await Task.Delay(15);
        }
    }

    static void Equal(object expected, object actual, string message) =>
        Check(Equals(expected, actual), message + "，预期 " + expected + "，得到 " + actual + "。");

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    sealed class Fixture : IDisposable
    {
        readonly string settings;
        readonly RSACryptoServiceProvider key;
        readonly List<PanelUI> panels = new List<PanelUI>();
        int modelCalls, enumerations;
        internal readonly string Root;
        internal readonly FeedFixture Feed;

        internal Fixture(string root, string name, RSACryptoServiceProvider key)
        {
            typeof(PanelUI).GetMethod("SetAvailable", Private).Invoke(null, new object[] { null });
            Root = root;
            settings = Path.Combine(root, name);
            this.key = key;
            Feed = new FeedFixture(key.ToXmlString(false));
        }

        internal LocalStore Store(string name, string label = null, string marker = null, bool disabled = false)
        {
            var store = new LocalStore(Path.Combine(settings, name));
            if (label != null) store.Save(SavedConnection(label, marker, disabled));
            return store;
        }

        internal async Task<PanelUI> Open(LocalStore store, bool automaticTimer = false)
        {
            var panel = new PanelUI(false, store, true, () =>
            {
                Interlocked.Increment(ref enumerations);
                return new List<Target>();
            }, true);
            Check(panel.ConsumerMode, "应使用 ConsumerMode 界面。");
            panels.Add(panel);
            panel.W.Closed += (s, e) => panels.Remove(panel);
            panel.DiscoverModels = (_, __) =>
            {
                Interlocked.Increment(ref modelCalls);
                throw new InvalidOperationException("测试中不得请求模型。");
            };
            panel.OpenUpdateFeed = Feed.Open;
            panel.GetInstalledUpdatePath = () => null;
            panel.ProbeUpdateInstances = _ => throw new InvalidOperationException("测试中不得查询真实进程。");
            panel.StartUpdateSetup = _ => throw new InvalidOperationException("测试中不得启动安装包。");
            if (automaticTimer)
                EnableUpdatePath(panel, () => typeof(PanelUI).GetMethod("InstallUpdates", Private).Invoke(panel, null));
            panel.W.ShowActivated = false;
            panel.W.ShowInTaskbar = false;
            panel.W.Show();
            await Wait(() => panel.W.IsLoaded, "等待 ConsumerMode 窗口载入");
            Field<DispatcherTimer>(panel, "updateTimer")?.Stop();
            return panel;
        }

        internal async Task<PanelUI> OpenUpdatesWithoutModel(string name, string installedPath = null)
        {
            var panel = await Open(Store(name));
            panel.GetInstalledUpdatePath = () => installedPath;
            Equal("连接模型", panel.Get<TextBlock>("SheetTitle").Text, "未配置模型的测试窗口的首次使用设置");
            Click(panel, "Decline");
            OpenUpdates(panel);
            return panel;
        }

        internal string Signed(Version version, bool invalidSignature = false)
        {
            byte[] digest;
            using (var sha = SHA256.Create()) digest = sha.ComputeHash(Sample);
            string signed = "RCEasyControl Windows x64 v1\n" + version + "\n" +
                Sample.Length.ToString(CultureInfo.InvariantCulture) + "\n" +
                BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant() + "\n";
            byte[] signature = key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            if (invalidSignature) signature[signature.Length - 1] ^= 1;
            return signed + Convert.ToBase64String(signature) + "\n";
        }

        internal void Manifest(Version version, bool invalidSignature = false)
        {
            string content = Signed(version, invalidSignature);
            Feed.Expect(LatestUrl, _ => Task.FromResult(OkResponse(new StringContent(content, Encoding.ASCII))));
        }

        internal void NoModelRequests()
        {
            Equal(0, Volatile.Read(ref modelCalls), "模型发现请求数");
            Equal(0, Volatile.Read(ref enumerations), "窗口枚举次数");
        }

        public void Dispose()
        {
            foreach (var panel in panels.ToArray()) panel.W.Close();
        }
    }

    static HttpResponseMessage OkResponse(HttpContent content) =>
        new HttpResponseMessage(HttpStatusCode.OK) { Content = content };

    sealed class PendingReply
    {
        readonly TaskCompletionSource<HttpResponseMessage> response =
            new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int started, canceled;
        internal bool Started => Volatile.Read(ref started) == 1;
        internal bool Canceled => Volatile.Read(ref canceled) == 1;

        internal async Task<HttpResponseMessage> Send(CancellationToken token)
        {
            using (token.Register(() => Volatile.Write(ref canceled, 1)))
            {
                Volatile.Write(ref started, 1);
                return await response.Task.ConfigureAwait(false);
            }
        }

        internal async Task RespondLate(string manifest)
        {
            var content = new TrackedContent(manifest);
            response.SetResult(OkResponse(content));
            await Wait(() => content.Disposed, "已取消请求的迟到响应应被释放");
            await Idle();
        }

        internal void Reject() => response.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        internal void RespondInstaller() => response.SetResult(OkResponse(new ByteArrayContent(Sample)));
    }

    sealed class TrackedContent : ByteArrayContent
    {
        int disposed;
        internal bool Disposed => Volatile.Read(ref disposed) == 1;
        internal TrackedContent(string text) : base(Encoding.ASCII.GetBytes(text)) { }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Volatile.Write(ref disposed, 1);
        }
    }

    sealed class FeedFixture
    {
        readonly string publicKey;
        readonly Queue<(string Url, Func<CancellationToken, Task<HttpResponseMessage>> Reply)> expected =
            new Queue<(string, Func<CancellationToken, Task<HttpResponseMessage>>)>();
        readonly object gate = new object();
        int opens, requests, downloads, released;
        string error;

        internal FeedFixture(string publicKey) => this.publicKey = publicKey;
        internal int Released => Volatile.Read(ref released);

        internal UpdateFeed Open()
        {
            Interlocked.Increment(ref opens);
            return new UpdateFeed(new Handler(this), publicKey, TimeSpan.FromSeconds(20));
        }

        internal void Expect(string url, Func<CancellationToken, Task<HttpResponseMessage>> reply)
        {
            lock (gate) expected.Enqueue((url, reply));
        }

        internal PendingReply Delay(string url)
        {
            var pending = new PendingReply();
            Expect(url, pending.Send);
            return pending;
        }

        internal void Verify(int count, int installerCount, string description)
        {
            lock (gate)
            {
                Check(error == null, error);
                Equal(count, requests, description + "的 HTTP 请求数");
                Equal(installerCount, downloads, description + "的安装包请求数");
                Equal(0, expected.Count, description + "的未使用响应数");
                if (count == 0) Equal(0, Volatile.Read(ref opens), description + "创建的更新源数");
            }
        }

        Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken token)
        {
            Func<CancellationToken, Task<HttpResponseMessage>> reply;
            lock (gate)
            {
                requests++;
                string url = request.RequestUri.AbsoluteUri;
                if (url.EndsWith("-setup.exe", StringComparison.Ordinal)) downloads++;
                if (expected.Count == 0 || expected.Peek().Url != url || request.Method != HttpMethod.Get ||
                    request.Content != null || request.Headers.Contains("Authorization") ||
                    request.Headers.Contains("Proxy-Authorization") || request.Headers.Contains("Cookie"))
                {
                    error = "更新请求目标、方法或凭据隔离与预期不符。";
                    throw new InvalidOperationException(error);
                }
                reply = expected.Dequeue().Reply;
            }
            return reply(token);
        }

        sealed class Handler : HttpMessageHandler
        {
            readonly FeedFixture owner;
            int disposed;
            internal Handler(FeedFixture owner) => this.owner = owner;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
                owner.Send(request, token);
            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref disposed, 1) == 0) Interlocked.Increment(ref owner.released);
                base.Dispose(disposing);
            }
        }
    }

    static void RequirePrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Check(desktop != IntPtr.Zero &&
            QueryDesktopInput(desktop, 6, out int input, sizeof(int), out _) && input == 0 &&
            QueryDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _),
            "测试只允许在 PrivateRun 创建的非输入桌面运行。");
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")]
    static extern bool QueryDesktopInput(IntPtr desktop, int index, out int value, int length, out int needed);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool QueryDesktopName(IntPtr desktop, int index, StringBuilder value, int length, out int needed);
}
