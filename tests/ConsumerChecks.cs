using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

static class ConsumerChecks
{
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    const string Model = "consumer-fixture-model";
    const string Key = "consumer-fixture-auth-shared-no-real-credential";
    const string SeparateKey = "consumer-fixture-auth-second-no-real-credential";
    const string Query = "请把目的地填成上海，点击查询，再根据窗口结果告诉我。";
    const string ForeignCity = "独立窗口样本戊";
    const string QueryResult = "已查询 上海";
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    [STAThread]
    static int Main(string[] args)
    {
        ClearProcessSettings();
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        try
        {
            RequirePrivateDesktop();
            if (args.SequenceEqual(new[] { "--practice" }))
            {
                Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
                Demo.Fixture();
                return 0;
            }
            if (args.Length == 2 && args[0] == "--installed-checks") return RunInstalled(args[1]);
            Check(args.Length == 0, "在 PrivateRun 下启动 ConsumerChecks.exe，无需参数。");
            return AtInstallLocation();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static void ClearProcessSettings()
    {
        foreach (string name in Environment.GetEnvironmentVariables(EnvironmentVariableTarget.Process).Keys)
            if (name.StartsWith("RCEASYCONTROL_", StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.Process);
    }

    static void RequirePrivateDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Check(desktop != IntPtr.Zero &&
            QueryDesktopInput(desktop, 6, out int receivesInput, sizeof(int), out _) && receivesInput == 0 &&
            QueryDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _),
            "须在 PrivateRun 创建的非输入桌面运行。");
    }

    static string Executable => Assembly.GetExecutingAssembly().Location;

    static Dictionary<string, Func<Harness, Task>> Groups() => new Dictionary<string, Func<Harness, Task>>
    {
        [nameof(OnboardingAndProviderSettings)] = OnboardingAndProviderSettings,
        [nameof(CustomHttpModelSettings)] = CustomHttpModelSettings,
        [nameof(FailedModelWrite)] = FailedModelWrite,
        [nameof(ProviderSettings)] = ProviderSettings,
        [nameof(RememberModelWithoutKey)] = RememberModelWithoutKey,
        [nameof(SavedModelSwitching)] = SavedModelSwitching,
        [nameof(SavedModelWindows)] = SavedModelWindows,
        [nameof(ProtocolMismatch)] = ProtocolMismatch,
        [nameof(MissingKeyFeedback)] = MissingKeyFeedback,
        [nameof(LateModelList)] = LateModelList,
        [nameof(DirectQueryAndOverwrite)] = DirectQueryAndOverwrite,
        [nameof(PreviewGuideAndFollowup)] = PreviewGuideAndFollowup,
        [nameof(WorkspaceScopeAndStop)] = WorkspaceScopeAndStop,
        [nameof(VoiceRoomAndWindowSwitch)] = VoiceRoomAndWindowSwitch
    };

    static int AtInstallLocation()
    {
        var clock = Stopwatch.StartNew();
        string root = Path.Combine(Path.GetDirectoryName(Executable), "consumer data-" + Guid.NewGuid().ToString("N").Substring(0, 10));
        string install = Path.Combine(root, "Programs", "RCEasyControl");
        Check(!Directory.Exists(root) && !File.Exists(root), "模拟安装目录出现路径冲突。");
        Directory.CreateDirectory(install);
        try
        {
            string exe = Path.Combine(install, "RCEasyControl.exe");
            File.Copy(Executable, exe);
            int failures = 0;
            foreach (string group in Groups().Keys)
                if (RunGroup(exe, install, group, clock) != 0) failures++;
            if (!Directory.GetFileSystemEntries(install).SequenceEqual(new[] { exe }))
            {
                Console.Error.WriteLine("FAIL InstallLocation: 安装目录出现额外配置或运行产物。");
                failures++;
            }
            else Console.WriteLine("PASS InstallLocation");
            return failures == 0 ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }

    static int RunGroup(string exe, string install, string group, Stopwatch clock)
    {
        int remaining = 66000 - (int)clock.ElapsedMilliseconds;
        Check(remaining > 0, "ConsumerChecks 超出 66 秒硬期限。");
        using (var child = Process.Start(new ProcessStartInfo(exe, "--installed-checks " + group)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            WorkingDirectory = install
        }))
        {
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(remaining))
            {
                child.Kill();
                child.WaitForExit(1500);
                throw new TimeoutException("ConsumerChecks 超出 66 秒硬期限，最后一组为 " + group);
            }
            Check(Task.WaitAll(new Task[] { output, errors }, 750), "隔离子进程退出后标准输出管道未关闭。");
            Console.Write(output.Result);
            if (errors.Result.Length > 0)
                Console.Write(errors.Result);
            return child.ExitCode;
        }
    }

    static int RunInstalled(string group)
    {
        var install = new DirectoryInfo(Path.GetDirectoryName(Executable));
        Check(install.Name == "RCEasyControl" && install.Parent.Name == "Programs" &&
            install.Parent.Parent.Name.StartsWith("consumer data-", StringComparison.Ordinal) &&
            Directory.GetCurrentDirectory() == install.FullName && Path.GetFileName(Executable) == "RCEasyControl.exe",
            "测试进程须从独立模拟安装目录启动。");
        Check(Groups().TryGetValue(group, out var test), "未知的测试组。");
        string profile = Path.Combine(install.Parent.Parent.FullName, "Profiles", group);
        Console.OutputEncoding = Utf8;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (sender, args) =>
        {
            Console.Error.WriteLine(args.Exception);
            args.Handled = true;
            app.Shutdown(1);
        };
        app.Dispatcher.InvokeAsync(async () =>
        {
            var clock = Stopwatch.StartNew();
            int result = 0;
            try
            {
                using (var time = new CancellationTokenSource(TimeSpan.FromSeconds(56)))
                using (var h = new Harness(profile, time.Token))
                    await test(h);
                Console.WriteLine("PASS {0} ({1:F2} s)", group, clock.Elapsed.TotalSeconds);
            }
            catch (Exception ex)
            {
                result = 1;
                Console.Error.WriteLine("FAIL {0}: {1}", group, ex);
            }
            app.Shutdown(result);
        });
        return app.Run();
    }
    static async Task ProviderSettings(Harness h)
    {
        var panel = await h.Open();
        var more = Id<Button>(panel, "SetupOptions");
        Click(more);
        var route = Id<CheckBox>(panel, "ModelSystemProxy");
        Available(route);
        Check(route.IsChecked == false, "新配置默认直连。");
        void Change(bool on)
        {
            route.IsChecked = on;
            route.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, route));
        }
        Change(true);
        Id<PasswordBox>(panel, "ApiKey").Password = Key;
        Check(route.IsChecked == true, "填密钥不应重置系统代理。");
        SelectProvider(panel, "deepseek");
        Check(route.IsChecked == false, "切换服务商串用了代理。");
        SelectProvider(panel, "openai");
        Check(route.IsChecked == true, "切回服务商丢失本次表单的代理选择。");
        SelectProvider(panel, "custom");
        var address = Id<TextBox>(panel, "ServiceUrl");
        address.Text = "http://model.invalid:8021/alpha/v1";
        Check(route.IsChecked == false && route.IsEnabled, "新的独立地址沿用了旧代理。");
        Change(true);
        address.Text = "http://model.invalid:8021/beta/v1";
        Check(route.IsChecked == false, "不同部署使用了相同的系统代理选项。");
        address.Text = "http://model.invalid:8021/alpha/v1";
        Check(route.IsChecked == true, "切回相同自定义部署未恢复代理。");
        Id<TextBox>(panel, "CustomModel").Text = Model;
        Id<PasswordBox>(panel, "ApiKey").Password = Key;
        var pending = new TaskCompletionSource<string[]>();
        CancellationToken active = default(CancellationToken);
        ModelOptions incoming = null;
        panel.DiscoverModels = (options, token) =>
        {
            incoming = options;
            active = token;
            return pending.Task;
        };
        Click(Id<Button>(panel, "Discover"));
        Check(incoming?.UseSystemProxy == true && incoming.Url == address.Text + "/chat/completions",
            "获取模型列表时缺少代理或请求了错误部署。");
        Change(false);
        Check(active.IsCancellationRequested && Named<Button>(panel, "Accept").IsEnabled,
            "更改代理没有取消旧列表请求。");
        pending.SetResult(new[] { "retired-model" });
        await IdleDispatch();
        Check(!Id<ComboBox>(panel, "ModelPreset").Items.Cast<object>().Any(x => PresetId(x) == "retired-model"),
            "迟到的模型列表覆盖新路由。");
        Change(true);
        Id<ComboBox>(panel, "Retention").SelectedIndex = 2;
        Click(panel, "Accept");
        var saved = h.Store.Load(out bool failed);
        Check(!failed && saved.ProxyProviders.Count == 1 && saved.Options().UseSystemProxy &&
            !saved.UsesSystemProxy(ModelCatalog.All[0].Endpoint), "表单保存了未选中服务的临时更改。");
        var peer = await h.Open();
        Preferences Other() => (Preferences)typeof(PanelUI).GetField("prefs", Private).GetValue(peer);
        Check(Other().Options().UseSystemProxy, "新面板丢失自定义代理。");
        Click(panel, "Settings");
        Click(Id<Button>(panel, "ProxyOptions"));
        var custom = Id<CheckBox>(panel, "Proxy_custom0");
        var openai = Id<CheckBox>(panel, "Proxy_openai");
        Check(custom.IsChecked == true && openai.IsChecked == false &&
            Id<CheckBox>(panel, "Proxy_deepseek").IsChecked == false, "服务商列表未恢复独立的代理选择。");
        CheckModelTextPrivacy(panel);
        custom.IsChecked = false;
        openai.IsChecked = true;
        Id<CheckBox>(panel, "Proxy_gemini").IsChecked = true;
        Click(panel, "Accept");
        saved = h.Store.Load(out failed);
        Check(!failed && !saved.Options().UseSystemProxy && saved.ProxyProviders.Count == 2 &&
            saved.ProxyProviders.Contains("openai") && saved.ProxyProviders.Contains("gemini") &&
            !Other().Options().UseSystemProxy && Other().Key == Key && Other().Model == Model,
            "代理变更未同步、串用了身份或影响未选中的服务。");
        Click(Id<Button>(panel, "ProxyOptions"));
        Id<CheckBox>(panel, "Proxy_openai").IsChecked = false;
        Click(panel, "Decline");
        Check(h.Store.Load(out failed).ProxyProviders.Contains("openai") && !failed, "取消后仍修改了代理。");
        h.ModelServer.Done(0);
    }

    static async Task OnboardingAndProviderSettings(Harness h)
    {
        var panel = await h.Open();
        var provider = Id<ComboBox>(panel, "Provider");
        Available(provider);
        var introduction = SheetText(panel);
        Check(introduction.Contains("直接说话或打字"), "首启应说明配置后可以直接开始任务。");
        CheckModelTargetText(panel, new Uri(ModelCatalog.All.Single(p => p.Id == "openai").Endpoint).Authority);
        Available(Id<Button>(panel, "TryWithoutKey"));
        Check(Id<ComboBox>(panel, "Retention").SelectedIndex == 2 && Equals(Named<Button>(panel,"Accept").Content,"加密保存并继续"),
            "首次使用有密钥的预设时应在主操作上说明加密保存。");
        Available(Id<Button>(panel, "UseMcp"));
        var optional = Id<Button>(panel, "SetupOptions");
        Check(!Id<ComboBox>(panel,"SpeedPreset").IsVisible && !Id<Button>(panel,"Discover").IsVisible &&
            !Id<ComboBox>(panel,"Retention").IsVisible, "带预设的首次连接应收起速度、获取和保存设置。");
        Click(optional);
        Available(Id<ComboBox>(panel,"SpeedPreset"));
        Available(Id<Button>(panel,"Discover"));
        Available(Id<ComboBox>(panel,"Retention"));
        SelectPreset(Id<ComboBox>(panel,"SpeedPreset"),"ultrafast");
        Click(optional);
        Available(Id<ComboBox>(panel,"SpeedPreset"));
        Check(FeeVisible(panel) && !Id<Button>(panel,"Discover").IsVisible, "折叠后收费档仍须可见。");
        SelectPreset(Id<ComboBox>(panel,"SpeedPreset"),"");
        Check(!Id<ComboBox>(panel,"SpeedPreset").IsVisible && !FeeVisible(panel), "返回服务默认档后收起速度。");
        SelectProvider(panel,"ollama");
        Available(Id<Button>(panel,"Discover"));
        SelectProvider(panel,"openai");
        Check(!Id<Button>(panel,"Discover").IsVisible, "重选服务后仍按目录可用性展示。");
        Check(!Named<Grid>(panel, "Workspace").IsEnabled && !Named<Grid>(panel, "Workspace").IsVisible,
            "首次引导应隔离后台工作区。");
        Click(panel, "Decline");
        Check(!Directory.Exists(h.Profile), "稍后配置不应创建配置目录。");
        Available(Named<TextBox>(panel, "Input"));
        const string draft = "一段先保留的车次查询草稿。";
        Input(panel).Text = draft;
        Click(panel, "Run");
        Available(Id<ComboBox>(panel, "Provider"));
        Check(Input(panel).Text == draft && !Input(panel).IsEnabled, "未配置模型时应保留草稿并禁用背景输入。");
        Click(panel, "Decline");
        Check(Input(panel).Text == draft && Input(panel).IsEnabled && !Directory.Exists(h.Profile),
            "取消配置后应返回原草稿，且无保存。");

        Click(panel, "Run");
        SelectProvider(panel, "openai");
        var key = Id<PasswordBox>(panel, "ApiKey");
        Available(key);
        key.Password = Key;
        SelectProvider(panel, "deepseek");
        Check(key.Password.Length == 0, "切换服务商时保留了上一服务商的密钥。");
        key.Password = SeparateKey;
        SelectProvider(panel, "ollama");
        Check(key.Password.Length == 0 && !key.IsVisible, "免密钥本机服务应清除旧密钥，并默认收起密钥输入。");
        Click(Id<Button>(panel, "OptionalKey"));
        Available(key);
        key.Password = SeparateKey;
        SelectProvider(panel, "custom");
        Check(key.Password.Length == 0, "自定义接口继承了其他服务商的密钥。");
        var address = Id<TextBox>(panel, "ServiceUrl");
        var protocol = Id<ComboBox>(panel, "Protocol");
        Available(address);
        Available(protocol);
        address.Text = h.ModelServer.Base + "/v1/responses";
        Equal(1, protocol.SelectedIndex, "Responses 地址应选择对应协议");
        key.Password = Key;
        address.Text = h.ModelServer.Base + "/new/v1/chat/completions";
        Check(key.Password.Length == 0 && protocol.SelectedIndex == 0, "修改目标地址或协议后密钥没有隔离。");
        address.Text = h.ModelServer.Base + "/v1";
        key.Password = Key;
        protocol.SelectedIndex = 1;
        Check(key.Password.Length == 0, "独立切换协议时未隔离旧密钥。");

        SelectProvider(panel, "openai");
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), "gpt-6.2-sol");
        var rates = Id<ComboBox>(panel, "SpeedPreset");
        Available(rates);
        Equal("", PresetId(rates.SelectedItem), "较高费率应要求主动选择");
        SelectPreset(rates, "ultrafast");
        Check(FeeVisible(panel), "应在选择高价档时显示费用说明。");
        Click(panel, "Accept");
        Check(Sheet(panel) && !Directory.Exists(h.Profile), "缺少密钥时不得保存高价配置。");
        key.Password = Key;
        Click(panel, "Decline");
        Check(!Sheet(panel) && Input(panel).Text == draft && !Directory.Exists(h.Profile),
            "拒绝高价档设置后不得保存，也不得丢弃草稿。");

        Click(panel, "Run");
        SelectProvider(panel, "openai");
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), "gpt-6.2-sol");
        if (!Id<ComboBox>(panel, "SpeedPreset").IsVisible) Click(Id<Button>(panel, "SetupOptions"));
        SelectPreset(Id<ComboBox>(panel, "SpeedPreset"), "ultrafast");
        Id<PasswordBox>(panel, "ApiKey").Password = Key;
        Id<ComboBox>(panel, "Retention").SelectedIndex = 2;
        Click(panel, "Accept");
        Check(!Sheet(panel) && Input(panel).Text == draft, "保存高价档应返回原草稿。");
        var saved = h.Store.Load(out bool failed);
        Check(!failed && saved.SaveModel && saved.Remember && saved.Key == Key && saved.Responses &&
            saved.Url == ModelCatalog.All.Single(p => p.Id == "openai").Endpoint && saved.Model == "gpt-6.2-sol" &&
            saved.Mode == "ultrafast", "高价档或明确选择加密保存的密钥未正确持久化。");
        var body = new Map();
        ModelCatalog.ApplyMode(body, Planner.Endpoint(saved.Options()), saved.Model, saved.Mode, saved.Responses);
        Keys(body, "service_tier");
        Equal("ultrafast", body["service_tier"], "高价档请求字段");
        var reopened = await h.Open();
        Click(reopened, "ModelChoice");
        CheckSavedModelRows(reopened, 1);
        Click(reopened, "Accept");
        Equal("ultrafast", PresetId(Id<ComboBox>(reopened, "SpeedPreset").SelectedItem), "重开后的已保存费率");
        Equal(Key, Id<PasswordBox>(reopened, "ApiKey").Password, "明确加密保存后的密钥");
        CheckModelTargetText(reopened, new Uri(saved.Url).Authority);
        h.ModelServer.Done(0);
    }

    static async Task FailedModelWrite(Harness h)
    {
        var panel = await h.Open();
        SelectProvider(panel, "custom");
        const string url = "http://192.0.2.42:8326/v1";
        const string name = "aggregate/provider-v4-1-flash-instruct";
        Id<TextBox>(panel, "ServiceUrl").Text = url;
        Id<PasswordBox>(panel, "ApiKey").Password = Key;
        panel.DiscoverModels = (options, ct) => Task.FromResult(new[] { "alternate", name });
        Click(Id<Button>(panel, "Discover"));
        await h.Wait(() => Named<Button>(panel,"Accept").IsEnabled, "模拟的列表请求没有返回");
        var models = Id<ComboBox>(panel, "ModelPreset");
        SelectPreset(models, name);
        models.IsDropDownOpen = false;
        var retention = Id<ComboBox>(panel, "Retention");
        if (!retention.IsVisible) Click(Id<Button>(panel,"SetupOptions"));
        retention.SelectedIndex = 2;
        Id<CheckBox>(panel,"ModelSystemProxy").IsChecked = true;
        Click(Id<Button>(panel,"SetupOptions"));
        Directory.CreateDirectory(h.Profile);
        string primary = Path.Combine(h.Profile, "preferences.bin");
        string oldTemp = primary + ".tmp";
        File.WriteAllText(oldTemp, "abandoned");
        using (File.Open(oldTemp, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Click(panel, "Accept");
            Check(!Sheet(panel) && File.Exists(primary), "遗留的临时文件阻止新设置写入");
        }
        Check(File.ReadAllText(oldTemp) == "abandoned", "不应修改其他实例的旧暂存文件");
        var saved = h.Store.Load(out bool failed);
        Check(!failed && saved.Model == name && saved.Key == Key && saved.Options().UseSystemProxy,
            "从列表选择的长模型名、密钥或代理未保存");
        var original = File.ReadAllBytes(primary);
        Click(panel, "ModelChoice");
        Click(panel, "Accept");
        Id<PasswordBox>(panel, "ApiKey").Password = SeparateKey;
        Id<CheckBox>(panel,"ModelSystemProxy").IsChecked = false;
        using (File.Open(primary, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Click(panel, "Accept");
            Check(Sheet(panel) && SheetText(panel).Contains("占用") && !SheetText(panel).Contains(SeparateKey),
                "占用时应留在表单，解释实际原因且不回显凭证");
            var details = Id<Expander>(panel, "ErrorTrace");
            Check(details.IsVisible, "保存失败后应能直接查看日志");
            details.IsExpanded = true;
            panel.W.UpdateLayout();
            var log = Id<TextBox>(panel, "TracePreview").Text;
            Check(log.Contains("[ReadPrimary]") && log.Contains("0x80070020") &&
                log.Contains("[Encrypt]") && !log.Contains(SeparateKey) && !log.Contains(Key) &&
                !log.Contains("192.0.2") && !log.Contains(name) && !log.Contains(h.Profile),
                "日志须准确区分加密、保存占用并避免敏感内容");
            Check(Id<Button>(panel, "TraceExport").IsEnabled && Id<Button>(panel, "TraceCopy").IsEnabled,
                "错误日志需要支持复制和导出");
            details.IsExpanded = false;
            var once = Id<Button>(panel, "UseWithoutSaving");
            Available(once);
            Click(once);
            Check(!Sheet(panel), "仅本次使用又访问了占用中的文件");
        }
        var current = (Preferences)typeof(PanelUI).GetField("prefs", Private).GetValue(panel);
        Check(!current.SaveModel && !current.Remember && current.Model == name && current.Key == SeparateKey &&
            !current.Options().UseSystemProxy && current.Choices().Single().Key == Key &&
            File.ReadAllBytes(primary).SequenceEqual(original), "临时选择改写了旧密钥或复用了旧路由");
        var other = current.Copy();
        other.Pace = 1;
        h.Store.Save(other);
        var after = h.Store.Load(out failed);
        Check(!failed && after.Model == name && after.Key == Key && after.Options().UseSystemProxy && after.Pace == 1,
            "无关设置持久化了临时密钥或路由");
        h.ModelServer.Done(0);
    }

    static async Task CustomHttpModelSettings(Harness h)
    {
        const string address = "http://192.0.2.42:8326/v1";
        const string authority = "192.0.2.42:8326";
        var panel = await h.Open();
        SelectProvider(panel, "custom");
        var endpoint = Id<TextBox>(panel, "ServiceUrl");
        var modelId = Id<TextBox>(panel, "CustomModel");
        var key = Id<PasswordBox>(panel, "ApiKey");
        Available(endpoint);
        Available(modelId);
        Available(key);
        int discoveryCalls = 0;
        Task<string[]> RejectDiscovery(ModelOptions model, CancellationToken token)
        {
            discoveryCalls++;
            throw new InvalidOperationException("保存界面不得连接测试地址。");
        }
        panel.DiscoverModels = RejectDiscovery;

        endpoint.Text = address + "?fixture=invalid";
        modelId.Text = Model;
        Click(panel, "Accept");
        Check(Sheet(panel) && !Directory.Exists(h.Profile) && SheetText(panel).Contains("查询或片段"),
            "带查询字符串的手动地址应报错且不保存。");

        endpoint.Text = address;
        modelId.Text = Model;
        key.Password = "invalid bearer key";
        Click(panel, "Accept");
        Check(Sheet(panel) && !Directory.Exists(h.Profile) && SheetText(panel).Contains("密钥格式"),
            "格式错误的手动密钥应报错且不保存。");

        key.Password = Key;
        CheckModelTargetText(panel, authority);
        Check(SheetText(panel).Contains("HTTP 明文传输"), "自定义 HTTP 地址应提示明文传输。");
        var retention = Id<ComboBox>(panel, "Retention");
        if (!retention.IsVisible) Click(Id<Button>(panel, "SetupOptions"));
        Available(retention);
        retention.SelectedIndex = 2;
        Click(panel, "Accept");
        var saved = h.Store.Load(out bool failed);
        Check(!Sheet(panel) && !failed && saved.SaveModel && saved.Remember && saved.Key == Key &&
            saved.Model == Model && !saved.Responses && saved.Url == address + "/chat/completions",
            "自定义 HTTP 模型、协议或手动选择保存的密钥没有正确持久化。");

        h.Close(panel);
        panel = await h.Open();
        panel.DiscoverModels = RejectDiscovery;
        Click(panel, "ModelChoice");
        CheckSavedModelRows(panel, 1);
        Click(panel, "Accept");
        Equal(saved.Url, Id<TextBox>(panel, "ServiceUrl").Text, "重开的自定义 HTTP 地址");
        Equal(Key, Id<PasswordBox>(panel, "ApiKey").Password, "重开的自定义 HTTP 密钥");
        CheckModelTargetText(panel, authority);
        CheckModelTextPrivacy(panel);
        await IdleDispatch();
        Equal(0, discoveryCalls, "填写、保存或重开设置时的模型发现次数");
        h.ModelServer.Done(0);
    }

    static void CheckModelTargetText(PanelUI panel, string authority)
    {
        string text = SheetText(panel);
        Check(text.Contains(authority) && text.Contains("目标窗口") && text.Contains("按需读取"),
            "模型设置应说明请求接收地址和按需读取的目标窗口。");
        Check(!text.Contains("另行授权") && !text.Contains("另行确认") && !text.Contains("另行允许"),
            "模型设置仍承诺普通任务逐次确认窗口访问。");
    }

    static async Task RememberModelWithoutKey(Harness h)
    {
        var panel = await h.Open();
        SelectProvider(panel, "openai");
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), "gpt-6.2-sol");
        if (!Id<ComboBox>(panel, "SpeedPreset").IsVisible) Click(Id<Button>(panel, "SetupOptions"));
        SelectPreset(Id<ComboBox>(panel, "SpeedPreset"), "ultrafast");
        Id<PasswordBox>(panel, "ApiKey").Password = Key;
        Id<ComboBox>(panel, "Retention").SelectedIndex = 1;
        Click(panel, "Accept");
        var saved = h.Store.Load(out bool failed);
        Check(!failed && saved.SaveModel && !saved.Remember && saved.Key == "" && saved.Mode == "ultrafast",
            "只记模型的设置必须保存所选费率并同步清除密钥。");
        var reopened = await h.Open();
        Equal("gpt-6.2-sol", PresetId(Id<ComboBox>(reopened, "ModelPreset").SelectedItem), "重开后的已保存模型");
        Equal("ultrafast", PresetId(Id<ComboBox>(reopened, "SpeedPreset").SelectedItem), "重开后的已保存费率");
        Available(Id<ComboBox>(reopened, "SpeedPreset"));
        Check(FeeVisible(reopened), "重新连接时不能收起已选的收费提示。");
        Check(Id<PasswordBox>(reopened, "ApiKey").Password.Length == 0,
            "只记模型时，重开不得恢复进程内密钥。");
        h.ModelServer.Done(0);
    }
    static async Task SavedModelSwitching(Harness h)
    {
        const string draft = "切换模型前保留的查询草稿。";
        const string sol = "gpt-6.2-sol", astra = "gpt-6.3-astra";
        const string flash = "deepseek-flash", pro = "deepseek-v4-pro";
        var openAi = ModelCatalog.All.Single(p => p.Id == "openai");
        var deepSeek = ModelCatalog.All.Single(p => p.Id == "deepseek");
        int discoveryCalls = 0;

        async Task<PanelUI> OpenPanel()
        {
            var opened = await h.Open();
            opened.DiscoverModels = (options, token) =>
            {
                Interlocked.Increment(ref discoveryCalls);
                return Task.FromResult(Array.Empty<string>());
            };
            return opened;
        }

        var panel = await OpenPanel();

        async Task Reopen()
        {
            h.Close(panel);
            panel = await OpenPanel();
            Input(panel).Text = draft;
        }

        void OpenSaved(int count)
        {
            Click(panel, "ModelChoice");
            CheckSavedModelRows(panel, count);
        }

        void EditSaved(int count)
        {
            OpenSaved(count);
            Click(panel, "Accept");
            Available(Id<ComboBox>(panel, "Provider"));
        }

        void DraftReturned()
        {
            Check(!Sheet(panel) && Input(panel).IsEnabled && Input(panel).Text == draft,
                "完成模型操作后应关闭表单并返回原草稿。");
            CheckModelTextPrivacy(panel);
        }

        void Save(int retention, string key)
        {
            var password = Id<PasswordBox>(panel, "ApiKey");
            Available(password);
            password.Password = key;
            var retentionBox = Id<ComboBox>(panel, "Retention");
            if (!retentionBox.IsVisible) Click(Id<Button>(panel, "SetupOptions"));
            Available(retentionBox);
            retentionBox.SelectedIndex = retention;
            CheckModelTextPrivacy(panel);
            Click(panel, "Accept");
            DraftReturned();
        }

        void Speed(string mode)
        {
            var speed = Id<ComboBox>(panel, "SpeedPreset");
            if (!speed.IsVisible) Click(Id<Button>(panel, "SetupOptions"));
            SelectPreset(speed, mode);
        }

        void Stored(string endpoint, bool responses, string model, string mode, string key)
        {
            var saved = h.Store.Load(out bool failed);
            Check(!failed && saved.SaveModel && saved.Url == endpoint && saved.Responses == responses &&
                saved.Model == model && saved.Mode == mode, "已保存的当前服务、协议、模型或速度档有误。");
            Check(saved.Remember == (key.Length > 0) && saved.Key == key, "已保存模型的密钥或保存方式有误。");
            if (key.Length > 0)
                Check(Named<Button>(panel, "ModelChoice").ToolTip is string hint && hint.Contains(model) &&
                    (mode.Length == 0 || hint.Contains(ModelCatalog.ModeName(mode))), "工作区未切换至所选模型和速度档。");
        }

        void Choose(int index, ModelCatalog.Provider provider, string model, string key, string mode = "")
        {
            Click(Id<Button>(panel, "SavedModel" + index));
            DraftReturned();
            Stored(provider.Endpoint, provider.Responses, model, mode, key);
        }

        Click(panel, "Decline");
        Input(panel).Text = draft;
        Click(panel, "ModelChoice");
        SelectProvider(panel, "openai");
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), sol);
        Speed("fast");
        Save(2, Key);

        EditSaved(1);
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), astra);
        Speed("");
        Save(2, SeparateKey);

        EditSaved(2);
        SelectProvider(panel, "deepseek");
        Check(Id<PasswordBox>(panel, "ApiKey").Password.Length == 0, "直接更换服务后必须清空密码框。");
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), flash);
        Speed("");
        Save(2, Key);

        OpenSaved(3);
        string backup = Path.Combine(h.Profile, "preferences.bin.bak");
        var recent = File.ReadAllBytes(backup);
        var older = File.ReadAllBytes(backup + ".1");
        using (File.Open(Path.Combine(h.Profile, "preferences.bin"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(backup + ".1", FileMode.Open, FileAccess.Read, FileShare.None))
            Choose(2, openAi, sol, Key, "fast");
        Check(File.ReadAllBytes(backup).SequenceEqual(recent) && File.ReadAllBytes(backup + ".1").SequenceEqual(older),
            "切换模型改动了无法更新的备份。");
        Check(TraceBook.Report().Contains("[BackupDeferred]"), "最近备份被占用时没有记录暂缓事件。");
        await Reopen();
        DraftReturned();
        Stored(openAi.Endpoint, openAi.Responses, sol, "fast", Key);
        EditSaved(3);
        Check(Id<PasswordBox>(panel, "ApiKey").Password == Key, "重开表单未恢复当前模型的密钥。");
        Click(panel, "Decline");
        CheckSavedModelRows(panel, 3);
        Choose(0, openAi, sol, Key, "fast");

        EditSaved(3);
        Speed("ultrafast");
        Save(2, SeparateKey);
        OpenSaved(4);
        Choose(1, openAi, sol, Key, "fast");

        // Save the same provider, model and tier again from a different active tier.
        EditSaved(4);
        Speed("ultrafast");
        Save(2, SeparateKey);
        OpenSaved(4);
        Click(Id<Button>(panel, "RemoveSavedModel1"));
        CheckSavedModelRows(panel, 4);
        Stored(openAi.Endpoint, openAi.Responses, sol, "ultrafast", SeparateKey);
        Check(Input(panel).Text == draft, "首次点击移除时应保留原草稿。");
        Click(Id<Button>(panel, "RemoveSavedModel1"));
        if (Sheet(panel)) Click(panel, "Decline");
        DraftReturned();

        await Reopen();
        OpenSaved(3);
        Choose(0, openAi, sol, SeparateKey, "ultrafast");
        OpenSaved(3);
        Choose(1, deepSeek, flash, Key);
        OpenSaved(3);
        Choose(2, openAi, astra, SeparateKey);

        // A saved loopback destination also detects direct HTTP calls during selection.
        EditSaved(3);
        FillLoopback(panel, h.ModelServer, responses: false);
        Save(2, Key);
        OpenSaved(4);
        Choose(1, openAi, astra, SeparateKey);
        OpenSaved(4);
        Click(Id<Button>(panel, "SavedModel1"));
        DraftReturned();
        Stored(h.ModelServer.Base + "/v1/chat/completions", false, Model, "", Key);

        OpenSaved(4);
        Choose(2, deepSeek, flash, Key);
        EditSaved(4);
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), pro);
        Speed("");
        Save(1, SeparateKey);
        Stored(deepSeek.Endpoint, deepSeek.Responses, pro, "", "");

        await Reopen();
        if (Sheet(panel)) Click(panel, "Decline");
        OpenSaved(5);
        Choose(1, deepSeek, flash, Key);
        OpenSaved(5);
        Click(Id<Button>(panel, "SavedModel1"));
        Check(Sheet(panel) && Input(panel).Text == draft, "未保存密钥的云模型应保留表单和原草稿。");
        var provider = Id<ComboBox>(panel, "Provider");
        var modelPreset = Id<ComboBox>(panel, "ModelPreset");
        Check((provider.SelectedItem as ModelCatalog.Provider)?.Id == deepSeek.Id &&
            PresetId(modelPreset.SelectedItem) == pro, "等待填写密钥的表单未指向选中的已保存模型。");
        var missingKey = Id<PasswordBox>(panel, "ApiKey");
        Available(missingKey);
        Check(missingKey.Password.Length == 0, "未保存密钥的云模型复用了其他条目的密钥。");
        Available(Named<Button>(panel, "Decline"));
        CheckModelTextPrivacy(panel);
        Click(panel, "Decline");
        CheckSavedModelRows(panel, 5);
        Click(panel, "Decline");
        DraftReturned();

        await IdleDispatch();
        Check(Volatile.Read(ref discoveryCalls) == 0, "打开或切换已保存模型时发起了模型发现请求。");
        h.ModelServer.Done(0);
    }

    static async Task SavedModelWindows(Harness h)
    {
        string address = h.ModelServer.Base + "/v1/chat/completions";
        var initial = new Preferences();
        var first = new Preferences { Model = "model-one", Url = address, Key = Key, Remember = true, SaveModel = true };
        first.RememberChoice(initial);
        var second = first.Copy();
        second.Model = "model-two";
        second.Key = SeparateKey;
        second.RememberChoice(first);
        h.Store.Save(second);
        var main = await h.Open();
        var peer = await h.Open();
        Preferences Current(PanelUI p) => (Preferences)typeof(PanelUI).GetField("prefs", Private).GetValue(p);
        Input(main).Text = "面板甲保留的草稿";
        Input(peer).Text = "面板乙保留的草稿";
        Click(main, "ModelChoice");
        Click(Id<Button>(main, "SavedModel1"));
        Check(Current(main).Key == Key && Current(peer).Key == SeparateKey, "切换改变了另一个面板的模型。");
        Click(peer, "ModelChoice");
        CheckSavedModelRows(peer, 2);
        Check(Current(peer).Model == "model-two" && Current(peer).Key == SeparateKey, "刷新已保存列表时串用了另一个面板的模型。");
        Click(peer, "Decline");
        int requests = 0;
        main.TextDecision = (model, text, recent, working, token) =>
        {
            requests++;
            throw new InvalidOperationException("密钥进入了模型请求。");
        };
        Input(main).Text = "不应提交 " + SeparateKey;
        Check(Current(main).ContainsSavedKey(Input(main).Text), "未识别另一连接的密钥。");
        Click(main, "Run");
        await IdleDispatch();
        Check(requests == 0 && Input(main).Text.EndsWith(SeparateKey), "旧连接的密钥被提交或被静默改写。");
        Input(main).Text = "面板甲保留的草稿";
        Click(main, "ModelChoice");
        Click(Id<Button>(main, "RemoveSavedModel1"));
        Click(Id<Button>(main, "RemoveSavedModel1"));
        await IdleDispatch();
        Check(Current(main).Key == Key && Current(peer).Key == "" && Current(peer).Model == "",
            "删除后仍有并行窗口持有被移除项，或当前连接被错误清除。");
        Check(Input(main).Text == "面板甲保留的草稿" && Input(peer).Text == "面板乙保留的草稿", "删除模型不应清空并行草稿。");
        var persisted = h.Store.Load(out bool failed);
        Check(!failed && persisted.Choices().Single().Key == Key, "删除没有清除保存的密钥。");
        Click(peer, "ModelChoice");
        CheckSavedModelRows(peer, 1);
        Click(Id<Button>(peer, "SavedModel0"));
        Check(Current(peer).Key == Key && Current(peer).Model == "model-one", "移除后应允许重新选择其他模型。");
        h.ModelServer.Done(0);
    }

    static void CheckSavedModelRows(PanelUI panel, int count)
    {
        Check(Sheet(panel), "应能打开已保存的模型。");
        Check(!Visuals(Named<StackPanel>(panel, "SheetBody")).OfType<PasswordBox>().Any(), "快速切换页不得装载密钥框。");
        panel.W.UpdateLayout();
        var ids = Visuals(Named<StackPanel>(panel, "SheetBody")).OfType<Button>().Where(b => b.IsVisible)
            .Select(AutomationProperties.GetAutomationId).ToArray();
        IEnumerable<string> IndexedButtons(string prefix) => ids.Where(id => !string.IsNullOrEmpty(id) &&
            id.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(id.Substring(prefix.Length), out _));

        var indexes = Enumerable.Range(0, count).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        Check(IndexedButtons("SavedModel").SequenceEqual(indexes.Select(i => "SavedModel" + i)),
            "已保存模型按钮的数量或顺序有误，预期 " + count.ToString(CultureInfo.InvariantCulture) + " 项。");
        var removeButtons = IndexedButtons("RemoveSavedModel").ToArray();
        Check(removeButtons.Length == count && indexes.All(i => removeButtons.Contains("RemoveSavedModel" + i)),
            "移除按钮与已保存模型未一一对应。");
        CheckModelTextPrivacy(panel);
    }

    static void CheckModelTextPrivacy(PanelUI panel)
    {
        void CheckText(string text) => Check(text == null || !text.Contains(Key) && !text.Contains(SeparateKey),
            "模型设置在列表、普通文本或无障碍描述中显示了模拟密钥。");

        panel.W.UpdateLayout();
        foreach (var element in Visuals(panel.W).OfType<FrameworkElement>())
        {
            CheckText((element as TextBlock)?.Text);
            CheckText((element as TextBox)?.Text);
            CheckText((element as ContentControl)?.Content as string);
            CheckText(element.ToolTip as string);
            CheckText((element.ToolTip as ToolTip)?.Content as string);
            CheckText(AutomationProperties.GetName(element));
            CheckText(AutomationProperties.GetHelpText(element));
        }
    }

    static async Task ProtocolMismatch(Harness h)
    {
        var panel = await h.Open();
        FillLoopback(panel, h.ModelServer, false);
        Id<TextBox>(panel, "ServiceUrl").Text = h.ModelServer.Base + "/v1/chat/completions";
        var key = Id<PasswordBox>(panel, "ApiKey");
        key.Password = Key;
        Id<ComboBox>(panel, "Protocol").SelectedIndex = 1;
        Check(key.Password.Length == 0, "改用不匹配的协议后仍保留了旧密钥。");
        Click(panel, "Accept");
        Available(Id<ComboBox>(panel, "Protocol"));
        Available(Named<Button>(panel, "Decline"));
        Check(Sheet(panel) && !Directory.Exists(h.Profile), "不匹配的协议路径不得写入设置。");
        h.ModelServer.Done(0);
    }

    static async Task MissingKeyFeedback(Harness h)
    {
        var panel = await h.Open();
        SelectProvider(panel, "openai");
        SelectPreset(Id<ComboBox>(panel, "ModelPreset"), "gpt-6.2-sol");
        if (!Id<ComboBox>(panel, "SpeedPreset").IsVisible) Click(Id<Button>(panel, "SetupOptions"));
        SelectPreset(Id<ComboBox>(panel, "SpeedPreset"), "ultrafast");
        Click(panel, "Accept");
        var notice = Visuals(Named<StackPanel>(panel, "SheetBody")).OfType<TextBlock>()
            .SingleOrDefault(t => t.IsVisible && AutomationProperties.GetLiveSetting(t) == AutomationLiveSetting.Polite);
        Check(Sheet(panel) && !Directory.Exists(h.Profile) && notice != null &&
            (notice.Text.Contains("密钥") || notice.Text.Contains("API Key")),
            "缺少 API 密钥时，应在确认区指出缺项。实际反馈 " + notice?.Text);
        Available(Id<PasswordBox>(panel, "ApiKey"));
        Available(Named<Button>(panel, "Decline"));
        h.ModelServer.Done(0);
    }

    static bool FeeVisible(PanelUI panel)
    {
        // Check the information, without depending on wording, order, or the row container.
        return Visuals(Named<StackPanel>(panel, "SheetBody")).OfType<TextBlock>()
            .Any(t => t.IsVisible && t.Text.Contains("Ultrafast") &&
                (t.Text.Contains("费") || t.Text.Contains("价格")));
    }

    static async Task LateModelList(Harness h)
    {
        var panel = await h.Open();
        var server = h.ModelServer;
        FillLoopback(panel, server, responses: false);
        var discover = Id<Button>(panel, "Discover");
        var models = Id<ComboBox>(panel, "ModelPreset");
        var accept = Named<Button>(panel, "Accept");
        CancellationToken oldToken = default;
        Task<string[]> oldWire = null;
        var lateDelivery = new TaskCompletionSource<string[]>();
        int calls = 0;
        // Keep the first real loopback GET alive so it actually returns after cancellation.
        // A canceled HTTP client would only exercise the cancellation exception branch.
        panel.DiscoverModels = (options, token) =>
        {
            if (calls++ != 0) return ModelCatalog.ListAsync(options, token);
            oldToken = token;
            oldWire = ModelCatalog.ListAsync(options, CancellationToken.None);
            return lateDelivery.Task;
        };

        var old = server.Expect("GET", "/v1/models", Key, _ => Catalog("late-old-model"), hold: true);
        Click(discover);
        await h.Wait(() => old.Arrived, "第一条模型列表请求未到达");
        Check(!accept.IsEnabled && !models.IsEnabled, "获取模型时不得保存或修改模型选择。");
        Click(discover);
        Check(oldToken.IsCancellationRequested && accept.IsEnabled && models.IsEnabled,
            "取消列表请求后未恢复操作，或未通知旧请求取消。");

        Id<TextBox>(panel, "ServiceUrl").Text = server.Base + "/next/v1";
        Id<PasswordBox>(panel, "ApiKey").Password = SeparateKey;
        var next = server.Expect("GET", "/next/v1/models", SeparateKey, _ => Catalog("new-list-model"), hold: true);
        Click(discover);
        await h.Wait(() => next.Arrived, "替换后的模型列表请求未到达");
        old.Release();
        await h.Wait(() => oldWire?.IsCompleted == true, "已取消列表的晚到响应未实际完成");
        var oldIds = await oldWire;
        Equal("late-old-model", oldIds.Single(), "取消后回环确实返回旧列表");
        lateDelivery.SetResult(oldIds);
        await IdleDispatch();
        Check(Sheet(panel) && !accept.IsEnabled && !models.IsEnabled && !models.IsDropDownOpen &&
            !models.Items.Cast<object>().Any(x => PresetId(x) == "late-old-model"),
            "旧响应改变了新请求的选择、下拉框或按钮状态。");
        next.Release();
        await h.Wait(() => accept.IsEnabled && models.IsEnabled, "当前列表没有恢复选择");
        Check(models.Items.Cast<object>().Any(x => PresetId(x) == "new-list-model") &&
            !models.Items.Cast<object>().Any(x => PresetId(x) == "late-old-model"),
            "模型列表混入已取消的旧结果。");
        models.IsDropDownOpen = false;
        Click(panel, "Decline");
        Check(!Directory.Exists(h.Profile), "浏览模型列表不应写入设置。");
        server.Done(2);
    }

    static string Catalog(string id) => Json.Dump(new { data = new[] { new { id } } });

    static async Task DirectQueryAndOverwrite(Harness h)
    {
        var panel = await h.OpenLoopback(false);
        var target = await h.Window();
        await panel.Refresh(target.Target);
        target.FieldIs("");
        var server = h.ModelServer;
        int sheets = h.SheetsOpened(panel);
        More(panel, "InspectHere");
        await FinishedDirect(panel, h, sheets + 1);
        var observation = Displayed(panel);
        Check(observation?.View?.target == target.Target && observation.View.image == null &&
            observation.View.items.Any(item => item.name == "等待查询"), "本机查看应读回所选练习窗口的控件。");
        server.Done(0);

        Click(panel, "CloseDetails");
        string setToken = null, pressToken = null, setHistory = null, pressHistory = null;
        server.Post(false, Query, Array.Empty<string>(), "等待查询", turn =>
        {
            setToken = turn.Token;
            var edit = turn.Control("目的地", "set");
            setHistory = "填写 #" + edit["id"] + " 目的地";
            return turn.Step("set", "上海", edit);
        });
        server.Post(false, Query, () => new[] { setHistory }, "等待查询", turn =>
        {
            pressToken = turn.Token;
            Check(pressToken != setToken, "编辑后模型收到旧观察令牌。");
            var button = turn.Control("查询", "press");
            pressHistory = "#" + button["id"] + "  点击  查询";
            return turn.Step("press", "", button);
        });
        server.Post(false, Query, () => new[] { setHistory, pressHistory }, QueryResult, turn =>
        {
            Check(turn.Token != setToken && turn.Token != pressToken, "查询后未发送新回读结果。");
            return turn.Step("done", QueryResult);
        });

        await RunDirect(panel, h, Query);
        AnswerIs(panel, QueryResult, target);
        target.FieldIs("上海");
        target.ResultIs(QueryResult);
        CheckLegacyControlsRemoved(panel);
        server.Done(3);

        const string overwrite = "把目的地改为北京。";
        string history = null;
        server.Post(false, overwrite, Array.Empty<string>(), QueryResult, turn =>
        {
            var edit = turn.Control("目的地", "set");
            history = "填写 #" + edit["id"] + " 目的地";
            return turn.Step("set", "北京", edit);
        }, forbid: new[] { Query });
        const string receipt = "已填北京，未重新查询。";
        server.Post(false, overwrite, () => new[] { history }, QueryResult, turn => turn.Step("done", receipt));
        await RunDirect(panel, h, overwrite);
        AnswerIs(panel, receipt, target);
        target.FieldIs("北京");
        target.ResultIs(QueryResult);

        const string read = "请只告诉我窗口里的查询结果。";
        server.Post(false, read, Array.Empty<string>(), QueryResult,
            turn => turn.Step("set", "武汉", turn.Control("目的地", "set")), forbid: new[] { overwrite });
        await RunDirect(panel, h, read);
        Available(Named<FrameworkElement>(panel, "AnswerCard"));
        Check(Named<TextBlock>(panel, "AnswerHeadline").Text == "任务已停止" &&
            !string.IsNullOrWhiteSpace(Named<TextBox>(panel, "AnswerText").Text) &&
            !Named<Button>(panel, "FollowReply").IsVisible, "模型提出越权覆盖后应结束任务并显示原因。");
        Equal(read, Input(panel).Text, "越权操作停止后保留原草稿");
        target.FieldIs("北京");
        target.ResultIs(QueryResult);
        CheckLegacyControlsRemoved(panel);
        server.Done(6);
    }

    static async Task PreviewGuideAndFollowup(Harness h)
    {
        var panel = await h.OpenLoopback(true);
        var target = await h.Window();
        await panel.Refresh(target.Target);
        var server = h.ModelServer;
        const string preview = "先设想把目的地改成成都。";
        server.Post(true, preview, Array.Empty<string>(), "等待查询",
            turn => turn.Step("set", "成都", turn.Control("目的地", "set")));
        int sheets = h.SheetsOpened(panel);
        CheckLoopbackSetup(panel, h);
        Input(panel).Text = preview;
        More(panel, "ShowPlan");
        // More opens the tools sheet. Preview itself opens no further sheet.
        await FinishedDirect(panel, h, sheets + 1);
        AnswerIs(panel, "目的地", target);
        Check(Named<TextBox>(panel, "AnswerText").Text.Contains("只预览了下一步"), "预览应显示建议及未执行的状态。");
        Equal(preview, Input(panel).Text, "只预览后的草稿");
        target.FieldIs("");
        CheckLegacyControlsRemoved(panel);
        server.Done(1);

        More(panel, "GuideOnce");
        const string guide = "告诉我这个窗口里应该在哪儿输入。";
        const string guideAnswer = "请在目的地输入框填写地点。";
        server.Post(true, guide, Array.Empty<string>(), "等待查询",
            turn => turn.Step("guide", guideAnswer, turn.Control("目的地", "set")), guide: true);
        await RunDirect(panel, h, guide);
        AnswerIs(panel, guideAnswer, target);
        target.FieldIs("");
        More(panel, "ReturnToWork");

        const string ambiguous = "帮我看看下一次出发怎么安排。";
        const string question = "你想从哪个城市出发？";
        server.Post(true, ambiguous, Array.Empty<string>(), "等待查询", turn => turn.Step("ask", question));
        await RunDirect(panel, h, ambiguous);
        AnswerIs(panel, question, target);
        Available(Named<Button>(panel, "FollowReply"));
        Available(Named<FrameworkElement>(panel, "ThreadBanner"));
        Click(panel, "FollowReply");
        Available(Named<FrameworkElement>(panel, "ThreadBanner"));
        const string clarification = "就从杭州市出发。";
        const string answer = "已了解，出发地是杭州市。";
        server.Post(true, clarification, new[] { ambiguous, "Assistant asked: " + question }, "等待查询", turn => turn.Step("done", answer), follow: true);
        await RunDirect(panel, h, clarification);
        AnswerIs(panel, answer, target);
        target.FieldIs("");
        server.Done(4);
    }

    static async Task WorkspaceScopeAndStop(Harness h)
    {
        var panel = await h.OpenLoopback(false);
        var first = await h.Window();
        var second = await h.Window();
        second.Seed(ForeignCity);
        await panel.Refresh(first.Target);
        var server = h.ModelServer;
        const string mainTask = "查看主任务窗口的练习状态甲。";
        server.Post(false, mainTask, Array.Empty<string>(), "等待查询",
            t => t.Step("done", "这是主任务窗口甲。"), forbid: new[] { ForeignCity });
        await RunDirect(panel, h, mainTask);
        AnswerIs(panel, "主任务窗口甲", first);

        var existing = new HashSet<PanelUI>(Panels());
        var parallel = Named<Button>(panel, "Parallel");
        PanelUI peer;
        if (parallel.IsVisible && parallel.IsEnabled)
        {
            Click(parallel);
            Click(panel, "Accept");
            peer = Panels().Single(p => !existing.Contains(p));
        }
        else
        {
            // The toolbar may hide at the machine's natural size. Use the
            // same creation entry point as Ctrl+N without injecting keyboard input.
            peer = (PanelUI)typeof(PanelUI).GetMethod("NewPanel", Private).Invoke(panel, new object[] { false, null });
        }
        h.Track(peer);
        await h.Wait(() => peer.W.IsLoaded, "并行任务未载入");
        Check(!Named<FrameworkElement>(peer, "AnswerCard").IsVisible && !Named<FrameworkElement>(peer, "ThreadBanner").IsVisible &&
            !Named<Button>(peer, "FollowReply").IsVisible, "并行面板继承了其他任务内容。");
        CheckLegacyControlsRemoved(peer);
        await peer.Refresh(second.Target);
        Check(Named<CheckBox>(peer,"Picture").IsChecked == true && Named<CheckBox>(peer,"Ocr").IsChecked == true &&
            Named<CheckBox>(peer,"Points").IsChecked == true, "并行任务应独立启用按需画面读取。");
        Named<CheckBox>(peer,"Picture").IsChecked = false;
        const string pendingTask = "把主任务窗口的目的地填成苏州。";
        var pending = server.Post(false, pendingTask, Array.Empty<string>(), "等待查询",
            t => t.Step("set", "苏州", t.Control("目的地", "set")), hold: true, forbid: new[] { mainTask, ForeignCity });
        int mainSheets = h.SheetsOpened(panel);
        Submit(panel, h, pendingTask);
        await h.Wait(() => pending.Arrived || Sheet(panel), "主面板的在途请求未到达");
        Check(pending.Arrived && Busy(panel) && !Sheet(panel), "明确要求应直接开始，等待模型时应可停止。");

        const string peerTask = "核对并行任务的窗口状态乙。";
        server.Post(false, peerTask, Array.Empty<string>(), "已查询 " + ForeignCity,
            t => t.Step("done", "并行任务窗口乙。"), forbid: new[] { mainTask, pendingTask });
        await RunDirect(peer, h, peerTask);
        AnswerIs(peer, "并行任务窗口乙", second);
        Check(Busy(panel) && !pending.Finished, "并行任务结束前主面板的请求应仍在等待。");
        first.FieldIs("");
        second.FieldIs(ForeignCity);

        Click(panel, "Stop");
        pending.Release();
        await FinishedDirect(panel, h, mainSheets);
        await h.Wait(() => pending.Finished, "停止后服务端未释放回包");
        await IdleDispatch();
        CheckLegacyControlsRemoved(panel);
        Check(!Named<FrameworkElement>(panel, "AnswerCard").IsVisible &&
            !Named<FrameworkElement>(panel, "ThreadBanner").IsVisible, "停止后的迟到模型回复污染了面板。");
        Equal(pendingTask, Input(panel).Text, "停止任务后的原草稿");
        first.FieldIs("");
        server.Done(3);

        const string beforeSwitch = "再查看一次主任务状态丙。";
        server.Post(false, beforeSwitch, Array.Empty<string>(), "等待查询", t => t.Step("done", "仍在主窗口丙。"),
            forbid: new[] { mainTask, pendingTask, ForeignCity });
        await RunDirect(panel, h, beforeSwitch);
        AnswerIs(panel, "仍在主窗口丙", first);
        Available(Named<Button>(panel, "FollowReply"));
        var syntheticCrop = SeedRegion(panel, first.Target);
        Check(!ReferenceEquals(Named<Image>(peer, "Preview").Source, syntheticCrop),
            "当前面板的局部画面污染了另一个任务。");
        await panel.Refresh(second.Target);
        NoPicture(panel);
        Check(Displayed(panel) == null && Named<Image>(panel, "Preview").Source == null &&
            Named<Canvas>(panel, "Overlay").Children.Count == 0,
            "切换窗口后仍可读取旧目标的局部画面或覆盖层。");
        CheckLegacyControlsRemoved(panel);
        Check(!Named<FrameworkElement>(panel, "ThreadBanner").IsVisible && !Named<Button>(panel, "FollowReply").IsVisible,
            "切换目标后仍保留前一窗口的跟进入口。");
        const string switched = "查看切换后的练习目标。";
        server.Post(false, switched, Array.Empty<string>(), "已查询 " + ForeignCity,
            t => t.Step("done", "只读回切换后的目标。"), forbid: new[] { mainTask, pendingTask, beforeSwitch, peerTask });
        await RunDirect(panel, h, switched);
        AnswerIs(panel, "只读回切换后的目标", second);
        AnswerIs(peer, "并行任务窗口乙", second);
        first.FieldIs("");
        second.ResultIs("已查询 " + ForeignCity);
        server.Done(5);
    }

    static async Task VoiceRoomAndWindowSwitch(Harness h)
    {
        // Keep the simulated foreground outside the two equally named matches.
        var neutral = await h.Window();
        neutral.Target.Exe = "neutral-fixture";
        var first = await h.Window();
        first.Target.Exe = "route-fixture";
        first.Target.Title = "甲班次";
        var second = await h.Window();
        second.Target.Exe = first.Target.Exe;
        second.Target.Title = "乙班次";
        second.Seed(ForeignCity);
        var panel = await h.OpenLoopback(false, () => new List<Target> { neutral.Target, first.Target, second.Target });

        Click(panel, "Settings");
        Click(Id<Button>(panel, "VoiceOptions"));
        var advanced = Id<Expander>(panel, "PreferenceVoiceDetails");
        var route = Id<ComboBox>(panel,"PreferenceAudioRoute");
        Check(route.IsVisible && route.SelectedIndex == 0, "语音去向应自动匹配当前服务");
        route.SelectedIndex = 1;
        Check(!advanced.IsExpanded, "请求上限应放在默认折叠的语音高级设置。");
        advanced.IsExpanded = true;
        var budget = Id<ComboBox>(panel, "ListeningBudget");
        Available(budget);
        Check(budget.SelectedIndex == 0 && budget.Items.Cast<string>().SequenceEqual(
            new[] { "不限次数", "20 次", "50 次", "100 次", "200 次" }), "语音请求上限的默认值或可选项有误。");
        budget.SelectedIndex = 2;
        Click(panel, "Accept");
        var saved = h.Store.Load(out bool failed);
        Check(!failed && saved.LocalSpeechOnly && saved.ListeningBudget == 50, "语音请求上限未写入临时设置。");
        Click(panel, "Accept");

        var recognition = new SyntheticRecognition();
        int inputOpens = 0;
        panel.OpenRoomInput = _ =>
        {
            Check(Interlocked.Increment(ref inputOpens) == 1, "同一次持续对话重复开启识别器。");
            return recognition;
        };
        CheckLoopbackSetup(panel, h);
        int sheets = h.SheetsOpened(panel);
        Click(panel, "HandsFree");
        await h.Wait(() => Sheet(panel) || (Room(panel) is object active && RoomValue<bool>(active, "Listening")),
            "点击说话未直接启动合成识别");
        var room = Room(panel);
        Check(room != null && !Sheet(panel) && h.SheetsOpened(panel) == sheets,
            "点击说话出现旧的开始持续对话页面，或未创建对话。");
        Equal(50, RoomValue<int>(room, "Limit"), "当前对话采用保存的请求上限");

        var server = h.ModelServer;
        const string ambiguous = "读取 route-fixture 的查询结果。";
        server.Speech(ambiguous, Array.Empty<string>(), "route-fixture");
        recognition.Emit(ambiguous);
        await h.Wait(() => Sheet(panel), "两个名称相同的窗口未要求澄清");
        Equal(sheets + 1, h.SheetsOpened(panel), "窗口歧义只打开一次澄清页");
        Equal(1, server.Requests, "选定窗口前只能发送语音意图请求");
        Available(Id<TextBox>(panel, "ChooseByName"));
        Check(SheetText(panel).Contains("名称或序号") && Id<Button>(panel, "UseApp1").ToolTip.ToString().Contains("甲班次") &&
            Id<Button>(panel, "UseApp2").ToolTip.ToString().Contains("乙班次"),
            "澄清页应列出两个匹配的练习窗口。");

        const string firstReply = "甲班次正在等待查询。";
        server.Post(false, ambiguous, Array.Empty<string>(), "等待查询",
            t => t.Step("done", firstReply), forbid: new[] { ForeignCity, second.Target.Title });
        Click(Id<Button>(panel, "UseApp1"));
        await VoiceReply(firstReply, first);

        const string switchTask = "读取乙班次的查询结果。";
        const string secondReply = "乙班次结果已核对。";
        server.Speech(switchTask, new[] { ambiguous }, second.Target.Title);
        server.Post(false, switchTask, Array.Empty<string>(), "已查询 " + ForeignCity,
            t => t.Step("done", secondReply), forbid: new[] { ambiguous, firstReply });
        recognition.Emit(switchTask);
        await VoiceReply(secondReply, second);
        Equal(4, RoomValue<int>(room, "RequestsStarted"), "语音路由与两次窗口规划均计入同一对话");
        first.FieldIs("");
        second.FieldIs(ForeignCity);

        const string pendingTask = "把乙班次的目的地改为南京。";
        server.Speech(pendingTask, new[] { switchTask }, second.Target.Title);
        var pending = server.Post(false, pendingTask, Array.Empty<string>(), "已查询 " + ForeignCity,
            t => t.Step("set", "南京", t.Control("目的地", "set")), hold: true, forbid: new[] { ambiguous, switchTask });
        recognition.Emit(pendingTask);
        await h.Wait(() => pending.Arrived || Sheet(panel), "关闭窗口前模型未收到绑定的任务");
        Check(pending.Arrived && Busy(panel) && !Sheet(panel), "断开测试需要在目标操作回复尚未到达时关闭窗口。");
        second.Disconnect();
        await h.Wait(() => Room(panel) == null && !Busy(panel) && recognition.Disposed,
            "目标窗口关闭后未停止在途任务并释放合成识别器");
        pending.Release();
        await h.Wait(() => pending.Finished, "断开后服务端未释放延迟响应");
        await IdleDispatch();
        Check(!Named<FrameworkElement>(panel, "AnswerCard").IsVisible && !Named<Button>(panel, "FollowReply").IsVisible &&
            h.SheetsOpened(panel) == sheets + 1, "断开后仍显示迟到结果、跟进入口或额外确认页。");
        first.FieldIs("");
        neutral.FieldIs("");
        CheckLegacyControlsRemoved(panel);
        server.Done(6);

        async Task VoiceReply(string answer, Fixture fixture)
        {
            await h.Wait(() => Sheet(panel) || !ReferenceEquals(room, Room(panel)) ||
                (!Busy(panel) && RoomValue<Task>(room, "Active") == null &&
                    Named<TextBox>(panel, "AnswerText").Text.Contains(answer)), "未收到持续对话的窗口回执");
            Check(ReferenceEquals(room, Room(panel)) && RoomValue<bool>(room, "Listening") &&
                !Sheet(panel) && h.SheetsOpened(panel) == sheets + 1 && Volatile.Read(ref inputOpens) == 1,
                "已明确目标的对话应持续使用同一识别器，且无需再确认。");
            AnswerIs(panel, answer, fixture);
        }
    }

    static object Room(PanelUI panel) => typeof(PanelUI).GetField("room", Private).GetValue(panel);

    static T RoomValue<T>(object room, string name) => (T)room.GetType().GetField(name, Private).GetValue(room);

    static void CheckLoopbackSetup(PanelUI panel, Harness h)
    {
        var options = ((Preferences)typeof(PanelUI).GetField("prefs", Private).GetValue(panel)).Options();
        Check(options.Url == h.ModelServer.Base + "/v1/" + (options.Responses ? "responses" : "chat/completions") &&
            options.Model == Model && options.Key == Key && options.Mode == "", "任务端点或模型超出模拟范围。");
        NoPicture(panel);
    }

    static void Submit(PanelUI panel, Harness h, string text)
    {
        CheckLoopbackSetup(panel, h);
        Input(panel).Text = text;
        Click(panel, "Run");
    }

    static async Task RunDirect(PanelUI panel, Harness h, string text)
    {
        int sheets = h.SheetsOpened(panel);
        Submit(panel, h, text);
        await FinishedDirect(panel, h, sheets);
    }

    static async Task FinishedDirect(PanelUI panel, Harness h, int sheets)
    {
        await h.Wait(() => h.SheetsOpened(panel) != sheets || !Busy(panel), "任务未回到可操作状态");
        Check(!Sheet(panel) && h.SheetsOpened(panel) == sheets, "直接执行、预览或指引时出现额外确认页。");
    }

    static Frame Displayed(PanelUI panel) => (Frame)typeof(PanelUI).GetField("displayed", Private).GetValue(panel);

    static BitmapSource SeedRegion(PanelUI panel, Target target)
    {
        // Inject a synthetic WPF receipt without calling a capture API.
        var bitmap = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
        bitmap.Freeze();
        var area = new Frame
        {
            View = new View
            {
                target = target, image = bitmap, sourceWidth = 8, sourceHeight = 8,
                crop = new Int32Rect(1, 1, 2, 2)
            }
        };
        typeof(PanelUI).GetMethod("Present", Private).Invoke(panel, new object[] { area });
        Check(ReferenceEquals(Displayed(panel), area) && ReferenceEquals(Named<Image>(panel, "Preview").Source, bitmap),
            "合成局部画面未进入被测面板。");
        return bitmap;
    }

    static void AnswerIs(PanelUI panel, string evidence, Fixture target)
    {
        Available(Named<FrameworkElement>(panel, "AnswerCard"));
        var answer = Named<TextBox>(panel, "AnswerText");
        Check(answer.IsVisible && answer.IsReadOnly && answer.Text.Contains(evidence),
            "未显示对应的模型回执，得到 " + answer.Text);
        var current = Displayed(panel);
        Check(current?.View?.target == target.Target && current.View.image == null && !current.PointGrant &&
            current.View.crop.IsEmpty && current.Text.Length == 0 && Named<Image>(panel, "Preview").Source == null,
            "回读帧、画面或区域超出了选定的单个练习窗口。");
    }

    static void NoPicture(PanelUI panel)
    {
        Check(Named<CheckBox>(panel, "Strict").IsChecked == true &&
            Named<CheckBox>(panel, "Picture").IsChecked != true &&
            Named<CheckBox>(panel, "Ocr").IsChecked != true &&
            Named<CheckBox>(panel, "Points").IsChecked != true,
            "台架只允许运行默认后台控件模式。");
    }

    static void CheckLegacyControlsRemoved(PanelUI panel)
    {
        Check(new[] { "ActiveGrant", "EndGrant", "GrantHint" }.All(name => panel.W.FindName(name) == null),
            "普通任务界面仍注册旧的持续授权控件。");
    }

    static void FillLoopback(PanelUI panel, Loopback server, bool responses)
    {
        SelectProvider(panel, "custom");
        var address = Id<TextBox>(panel, "ServiceUrl");
        var protocol = Id<ComboBox>(panel, "Protocol");
        var custom = Id<TextBox>(panel, "CustomModel");
        var key = Id<PasswordBox>(panel, "ApiKey");
        Available(address);
        Available(protocol);
        Available(custom);
        Available(key);
        address.Text = server.Base + "/v1";
        protocol.SelectedIndex = responses ? 1 : 0;
        custom.Text = Model;
        key.Password = Key;
    }

    static void SelectProvider(PanelUI panel, string id)
    {
        var combo = Id<ComboBox>(panel, "Provider");
        Available(combo);
        combo.SelectedItem = combo.Items.OfType<ModelCatalog.Provider>().Single(p => p.Id == id);
    }

    static void SelectPreset(ComboBox combo, string id)
    {
        Available(combo);
        combo.SelectedItem = combo.Items.Cast<object>().Single(item => PresetId(item) == id);
    }

    static string PresetId(object obj) => (string)obj?.GetType().GetField("Id", Private)?.GetValue(obj);

    static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visuals(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    static T IdOrNull<T>(PanelUI panel, string id) where T : FrameworkElement
    {
        panel.W.UpdateLayout();
        return Visuals(Named<StackPanel>(panel, "SheetBody")).OfType<T>()
            .SingleOrDefault(c => AutomationProperties.GetAutomationId(c) == id);
    }

    static T Id<T>(PanelUI panel, string id) where T : FrameworkElement =>
        IdOrNull<T>(panel, id) ?? throw new InvalidOperationException("找不到 AutomationId " + id);

    static T Named<T>(PanelUI panel, string name) where T : FrameworkElement =>
        panel.Get<T>(name) ?? throw new InvalidOperationException("找不到控件 " + name);

    static TextBox Input(PanelUI panel) => Named<TextBox>(panel, "Input");
    static bool Busy(PanelUI panel) => (bool)typeof(PanelUI).GetField("working", Private).GetValue(panel);
    static bool Sheet(PanelUI panel) => Named<Grid>(panel, "Shade").IsVisible;
    static IEnumerable<PanelUI> Panels() => (IEnumerable<PanelUI>)typeof(PanelUI).GetField("desks", Private).GetValue(null);
    static string SheetText(PanelUI panel)
    {
        panel.W.UpdateLayout();
        return string.Join("\n", Visuals(Named<StackPanel>(panel, "SheetBody"))
            .OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text));
    }
    static Task IdleDispatch() => Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task;

    static void Available(FrameworkElement element)
    {
        element.UpdateLayout();
        Check(element.Visibility == Visibility.Visible && element.IsVisible && element.IsEnabled,
            "控件未处于可操作状态 " + element.Name + " " + AutomationProperties.GetAutomationId(element) +
            " (Visibility=" + element.Visibility + ", IsVisible=" + element.IsVisible + ", IsEnabled=" + element.IsEnabled + ")");
    }

    static void Click(PanelUI panel, string name)
    {
        if (name == "ModelChoice" && !Named<Button>(panel, name).IsVisible)
            Click(Named<Button>(panel, "More"));
        Click(Named<Button>(panel, name));
    }
    static void Click(Button button)
    {
        Available(button);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    static void More(PanelUI panel, string id)
    {
        Click(panel, "More");
        Click(panel, "AllTools");
        Click(Id<Button>(panel, id));
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Equal(object expected, object actual, string label) =>
        Check(Equals(expected, actual), label + "，预期 " + expected + "，得到 " + actual + "。");

    static void Keys(Map map, params string[] expected) =>
        Check(map.Count == expected.Length && expected.All(map.ContainsKey),
            "JSON 字段不匹配，实际字段为 " + string.Join(", ", map.Keys));

    static Map Parse(string json) => Json.Codec().Deserialize<Map>(json);

    sealed class Harness : IDisposable
    {
        internal readonly string Profile;
        internal readonly LocalStore Store;
        internal readonly Loopback ModelServer = new Loopback();
        readonly CancellationToken token;
        readonly List<PanelUI> panels = new List<PanelUI>();
        readonly List<Fixture> fixtures = new List<Fixture>();
        readonly Dictionary<PanelUI, int> sheetsOpened = new Dictionary<PanelUI, int>();

        internal Harness(string profile, CancellationToken token)
        {
            Profile = profile;
            Store = new LocalStore(profile);
            this.token = token;
        }

        internal void Track(PanelUI panel)
        {
            Check(panel != null && panel.ConsumerMode, "未进入 ConsumerMode。");
            panels.Add(panel);
            sheetsOpened.Add(panel, 0);
            Named<Grid>(panel, "Shade").IsVisibleChanged += (_, e) =>
            {
                if ((bool)e.NewValue) sheetsOpened[panel]++;
            };
            panel.VoiceFactory = () => throw new InvalidOperationException("ConsumerChecks 禁用实际听写。");
            panel.OpenRoomInput = _ => throw new InvalidOperationException("ConsumerChecks 只允许使用合成语音。");
        }

        internal int SheetsOpened(PanelUI panel) => sheetsOpened[panel];

        internal async Task<PanelUI> Open(Func<List<Target>> enumerate = null)
        {
            token.ThrowIfCancellationRequested();
            var panel = new PanelUI(false, Store, true, enumerate ?? (() => new List<Target>()), true);
            Track(panel);
            panel.W.ShowActivated = false;
            panel.W.ShowInTaskbar = false;
            panel.W.Show();
            await Wait(() => panel.W.IsLoaded, "ConsumerMode 主窗口未载入");
            return panel;
        }

        internal void Close(PanelUI panel)
        {
            panel.W.Close();
            panels.Remove(panel);
        }

        internal async Task<PanelUI> OpenLoopback(bool responses, Func<List<Target>> enumerate = null)
        {
            var panel = await Open(enumerate);
            FillLoopback(panel, ModelServer, responses);
            Id<ComboBox>(panel, "Retention").SelectedIndex = 0;
            Click(panel, "Accept");
            Check(!Sheet(panel) && !Directory.Exists(Profile), "本次使用应结束引导且不写入配置。");
            Check(!Named<Grid>(panel,"TargetRow").IsVisible && !Named<TextBlock>(panel,"Reason").IsVisible &&
                !Named<DockPanel>(panel,"Foot").IsVisible && !Named<TextBlock>(panel,"Placeholder").IsVisible,
                "默认输入区应隐藏辅助说明与可选工具。");
            Click(panel,"More");
            Available(Named<Button>(panel, "ModelChoice"));
            Click(panel,"More");
            Check(Named<CheckBox>(panel, "Picture").IsChecked == true &&
                Named<CheckBox>(panel, "Points").IsChecked == true && Named<CheckBox>(panel, "Ocr").IsChecked == true &&
                !Named<StackPanel>(panel,"Access").IsVisible, "自动能力应默认开启并隐藏技术选项。");
            // Keep this control-only transport fixture independent of Windows capture.
            Named<CheckBox>(panel, "Picture").IsChecked = false;
            NoPicture(panel);
            return panel;
        }

        internal async Task<Fixture> Window()
        {
            var fixture = new Fixture(Demo.Spawn(), token);
            fixtures.Add(fixture);
            await fixture.Load();
            return fixture;
        }

        internal async Task Wait(Func<bool> ready, string reason)
        {
            var timeout = Stopwatch.StartNew();
            do
            {
                token.ThrowIfCancellationRequested();
                ModelServer.CheckAlive();
                if (ready()) return;
                await Task.Delay(18, token);
            }
            while (timeout.ElapsedMilliseconds < 4300);
            var states = panels.Select(p => Named<TextBlock>(p, "State").Text);
            throw new TimeoutException(reason + "。面板状态 " + string.Join(" / ", states));
        }

        public void Dispose()
        {
            foreach (var panel in Enumerable.Reverse(panels))
                panel.W.Close();
            foreach (var fixture in Enumerable.Reverse(fixtures))
                fixture.Dispose();
            ModelServer.Dispose();
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        readonly CancellationToken token;
        internal Target Target { get; private set; }
        Item editor, query;

        internal Fixture(Process child, CancellationToken token)
        {
            this.child = child;
            this.token = token;
        }

        internal async Task Load()
        {
            Target = await Task.Run(() => Demo.Wait(child, token), token);
            var view = ReadControls();
            editor = view.items.Single(i => i.name == "目的地" && i.IsDirect("set"));
            query = view.items.Single(i => i.name == "查询" && i.IsDirect("press"));
        }

        View ReadControls()
        {
            Check(!child.HasExited && Target.Pid == child.Id && Target.Start == child.StartTime.ToUniversalTime().Ticks,
                "练习窗口进程身份变化。");
            return Desktop.ReadView(Target, picture: false, cancel: token, includeBounds: false);
        }

        internal void Seed(string value)
        {
            Check(Native.Owns(Target, editor.hwnd) && Native.Owns(Target, query.hwnd), "播种只能操作自造窗。");
            Native.SendControl(Target, editor.hwnd, value, token);
            Native.SendControl(Target, query.hwnd, null, token);
            ResultIs("已查询 " + value);
        }

        internal void FieldIs(string expected)
        {
            Check(!child.HasExited && Target.Pid == child.Id && Target.Start == child.StartTime.ToUniversalTime().Ticks &&
                Native.Owns(Target, editor.hwnd), "只允许读回本测试创建的普通输入框。");
            var buffer = new StringBuilder(64);
            Check(ReadWindowText(editor.hwnd, 0x000D, new IntPtr(buffer.Capacity), buffer, 0x22, 500, out _) != IntPtr.Zero,
                "无法读取练习输入框。");
            Equal(expected, buffer.ToString(), "目标练习窗口的输入值");
        }

        internal void ResultIs(string result) =>
            Check(ReadControls().items.Count(i => i.name == result && i.op == "") == 1,
                "目标练习窗口缺少实际查询结果 " + result);

        internal void Disconnect()
        {
            Demo.Close(child);
            if (!child.WaitForExit(350))
            {
                child.Kill();
                Check(child.WaitForExit(1500), "未能及时退出练习子进程。");
            }
        }

        public void Dispose()
        {
            using (child) Disconnect();
        }
    }

    sealed class SyntheticRecognition : PilotVoice.IContinuousRecognitionSession
    {
        Action<string> segment;
        Action<Exception> completed;
        internal volatile bool Disposed;
        public PilotVoice.InputMeter Meter { private get; set; }

        public bool StartContinuous(Action<string> onSegment, Func<bool> canStart, Action<Exception> onCompleted)
        {
            if (!canStart()) return false;
            segment = onSegment;
            completed = onCompleted;
            return true;
        }

        internal void Emit(string text) => segment(text);
        public void Finish() => completed(null);
        public Task StopContinuousAsync() => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    sealed class ModelTurn
    {
        internal readonly string Token;
        readonly Map[] items;
        readonly bool responses;

        internal ModelTurn(string body, bool responses, string task, string[] history, string result,
            bool follow, bool guide, string[] forbidden)
        {
            this.responses = responses;
            Check(!body.Contains(Key) && !body.Contains(SeparateKey) && (forbidden == null || forbidden.All(s => !body.Contains(s))),
                "模型请求混入密钥、其他窗口内容或无关历史。");
            var data = Parse(body);
            Equal(Model, data["model"], "模型 ID");
            Equal(false, data["stream"], "流式开关");
            Map user;
            string policy;
            if (responses)
            {
                Keys(data, "model", "stream", "instructions", "input", "store");
                Equal(false, data["store"], "Responses 服务端存储开关");
                user = ((IList)data["input"]).Cast<Map>().Single();
                policy = (string)data["instructions"];
            }
            else
            {
                Keys(data, "model", "stream", "messages");
                var messages = ((IList)data["messages"]).Cast<Map>().ToArray();
                Equal(2, messages.Length, "Chat 消息数量");
                Keys(messages[0], "role", "content");
                Equal("system", messages[0]["role"], "Chat 系统角色");
                policy = (string)messages[0]["content"];
                user = messages[1];
            }
            Check(!string.IsNullOrWhiteSpace(policy) && policy.Contains("read-only guidance") == guide,
                "指引模式没有对应只读协议约束。");
            Keys(user, "role", "content");
            Equal("user", user["role"], "用户消息角色");
            Map payload = ((IList)user["content"]).Cast<Map>().Single();
            Keys(payload, "type", "text");
            Equal(responses ? "input_text" : "text", payload["type"], "消息内容类型");
            var content = Parse((string)payload["text"]);
            Keys(content, "task", "preferences", "history", "window");
            var received = (string)content["task"];
            var actualHistory = ((IList)content["history"]).Cast<string>().ToArray();
            if (follow)
                Check(received.EndsWith("\n" + task, StringComparison.Ordinal) && actualHistory.Length == history.Length &&
                    actualHistory.Zip(history, (a, e) => a.EndsWith("\n" + e, StringComparison.Ordinal)).All(ok => ok),
                    "跟进请求未携带同一窗口与模型的上一轮要求。");
            else
            {
                Equal(task, received, "当前任务");
                Check(actualHistory.SequenceEqual(history), "模型操作历史与本轮实际操作不一致。收到 " +
                    string.Join(" | ", actualHistory));
            }
            Equal("", content["preferences"], "模型偏好范围");
            var window = (Map)content["window"];
            Keys(window, "token", "items", "truncated", "ocr", "background_only", "picture");
            Token = (string)window["token"];
            Check(Guid.TryParseExact(Token, "N", out _) && Equals(false, window["truncated"]) &&
                Equals(true, window["background_only"]) && Equals("", window["ocr"]) && window["picture"] == null,
                "模型观察范围须为无图、无 OCR 的单窗后台控件。");
            items = ((IList)window["items"]).Cast<Map>().ToArray();
            foreach (var item in items) Keys(item, "id", "kind", "name", "op", "background", "expand_collapse", "limits");
            Check(items.All(i => i["id"] is int n && n > 0 && i["expand_collapse"] == null && i["limits"] == null) &&
                items.Select(i => i["id"]).Distinct().Count() == items.Length, "控件范围或编号异常。");
            Check(items.Count(i => Equals(i["name"], result) && Equals(i["op"], "")) == 1 &&
                items.All(i => !(i["name"] is string s) ||
                    !s.StartsWith("已查询 ", StringComparison.Ordinal) || s == result),
                "模型未收到预期窗口结果，或混入另一目标的结果。");
        }

        internal Map Control(string name, string op) => items.Single(i =>
            Equals(i["name"], name) && Equals(i["op"], op) && Equals(i["background"], true));

        internal string Step(string op, string text, Map control = null)
        {
            string step = Json.Dump(new { op, id = control == null ? 0 : (int)control["id"], text, token = Token });
            if (responses)
                return Json.Dump(new
                {
                    status = "completed",
                    output = new[] { new { type = "message", role = "assistant", status = "completed",
                        content = new[] { new { type = "output_text", text = step } } } }
                });
            return ChatReply(step);
        }
    }

    static string ChatReply(string content) =>
        Json.Dump(new { choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content } } } });

    sealed class Exchange
    {
        readonly ManualResetEventSlim release = new ManualResetEventSlim(false);
        internal readonly string Verb, Path, Key;
        internal readonly Func<string, string> Respond;
        internal readonly bool Held;
        internal volatile bool Arrived, Finished;

        internal Exchange(string verb, string path, string key, Func<string, string> reply, bool hold)
        {
            Verb = verb;
            Path = path;
            Key = key;
            Respond = reply;
            Held = hold;
        }

        internal void Release() => release.Set();

        internal void Wait()
        {
            if (Held) Check(release.Wait(6000), "回环脚本未释放延迟响应。");
        }
    }

    sealed class Loopback : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly ConcurrentQueue<Exchange> expected = new ConcurrentQueue<Exchange>();
        readonly List<Exchange> all = new List<Exchange>();
        readonly ConcurrentQueue<Exception> errors = new ConcurrentQueue<Exception>();
        readonly CancellationTokenSource closing = new CancellationTokenSource();
        readonly Task accept;
        int requests;
        internal int Requests => Volatile.Read(ref requests);
        internal readonly string Base, Authority;

        internal Loopback()
        {
            listener.Start();
            Authority = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
            Base = "http://" + Authority;
            accept = AcceptLoop();
        }

        internal Exchange Expect(string verb, string path, string key, Func<string, string> reply, bool hold = false)
        {
            var exchange = new Exchange(verb, path, key, reply, hold);
            all.Add(exchange);
            expected.Enqueue(exchange);
            return exchange;
        }

        internal Exchange Speech(string words, string[] prior, string app) =>
            Expect("POST", "/v1/chat/completions", Key, body =>
            {
                Check(!body.Contains(Key) && !body.Contains(SeparateKey) && !body.Contains(ForeignCity),
                    "语音路由请求混入窗口数据或密钥。");
                var data = Parse(body);
                Keys(data, "model", "stream", "messages");
                Equal(Model, data["model"], "语音路由使用当前模型");
                Equal(false, data["stream"], "语音路由流式开关");
                var messages = ((IList)data["messages"]).Cast<Map>().ToArray();
                Equal(2, messages.Length, "语音路由消息数量");
                Equal("system", messages[0]["role"], "语音路由系统角色");
                Equal("user", messages[1]["role"], "语音路由用户角色");
                var request = Parse((string)messages[1]["content"]);
                Keys(request, "speech", "prior_requests", "operating");
                Equal(words, request["speech"], "合成识别提交的语句");
                Equal(false, request["operating"], "上一轮已结束");
                Check(((IList)request["prior_requests"]).Cast<string>().SequenceEqual(prior),
                    "语音路由的上一轮范围未随任务和目标更新。");
                return ChatReply(Json.Dump(new { op = "act", text = "", app }));
            });

        internal Exchange Post(bool responses, string task, string[] history, string result,
            Func<ModelTurn, string> reply, bool hold = false, bool follow = false, bool guide = false, string[] forbid = null) =>
            Post(responses, task, () => history, result, reply, hold, follow, guide, forbid);

        internal Exchange Post(bool responses, string task, Func<string[]> history, string result,
            Func<ModelTurn, string> reply, bool hold = false, bool follow = false, bool guide = false, string[] forbid = null) =>
            Expect("POST", responses ? "/v1/responses" : "/v1/chat/completions", Key,
                body => reply(new ModelTurn(body, responses, task, history(), result, follow, guide, forbid)), hold);

        async Task AcceptLoop()
        {
            try
            {
                while (!closing.IsCancellationRequested)
                {
                    var connection = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    _ = Task.Run(() => Serve(connection));
                }
            }
            catch (Exception ex)
            {
                if (!closing.IsCancellationRequested) errors.Enqueue(ex);
            }
        }

        void Serve(TcpClient client)
        {
            Exchange exchange = null;
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = client.SendTimeout = 2500;
                    var pipe = client.GetStream();
                    var request = Line(pipe);
                    Interlocked.Increment(ref requests);
                    Check(expected.TryDequeue(out exchange), "回环收到未授权或未计划的额外请求。");
                    Equal(exchange.Verb + " " + exchange.Path + " HTTP/1.1", request, "回环方法与路径");
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (string header = Line(pipe); header.Length != 0; header = Line(pipe))
                    {
                        int split = header.IndexOf(':');
                        Check(split > 0 && headers.Count < 32, "回环请求头格式异常。");
                        headers.Add(header.Substring(0, split), header.Substring(split + 1).Trim());
                    }
                    Equal(Authority, headers["Host"], "回环 Host");
                    Equal("Bearer " + exchange.Key, headers["Authorization"], "回环授权头");
                    Check(!headers.ContainsKey("Transfer-Encoding") && !headers.ContainsKey("Cookie"),
                        "回环不应发送分段体或 Cookie。");
                    int length = headers.TryGetValue("Content-Length", out var value)
                        ? int.Parse(value, CultureInfo.InvariantCulture) : 0;
                    string body = "";
                    if (exchange.Verb == "POST")
                    {
                        Check(length > 0 && length <= 128 * 1024 &&
                            headers["Content-Type"].StartsWith("application/json", StringComparison.OrdinalIgnoreCase),
                            "回环 POST 需要有限大小的 JSON。");
                        if (headers.TryGetValue("Expect", out var expect))
                        {
                            Equal("100-continue", expect, "回环 Expect");
                            Write(pipe, "HTTP/1.1 100 Continue\r\n\r\n");
                        }
                        var bytes = new byte[length];
                        for (int offset = 0; offset < length;)
                        {
                            int count = pipe.Read(bytes, offset, length - offset);
                            Check(count > 0, "回环 JSON 被截断。");
                            offset += count;
                        }
                        body = Utf8.GetString(bytes);
                    }
                    else Equal(0, length, "模型列表 GET 请求体大小");
                    var response = Utf8.GetBytes(exchange.Respond(body));
                    exchange.Arrived = true;
                    exchange.Wait();
                    try
                    {
                        Write(pipe, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " +
                            response.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
                        pipe.Write(response, 0, response.Length);
                    }
                    catch (IOException) when (exchange.Held) { /* A canceled client can close before a delayed reply. */ }
                }
                catch (Exception ex)
                {
                    if (!closing.IsCancellationRequested) errors.Enqueue(ex);
                }
                finally
                {
                    if (exchange != null) exchange.Finished = true;
                }
            }
        }

        static string Line(Stream pipe)
        {
            var line = new StringBuilder();
            while (line.Length < 8192)
            {
                int value = pipe.ReadByte();
                Check(value >= 0 && value <= 127, "回环 HTTP 请求头截断或非 ASCII。");
                if (value == '\r')
                {
                    Equal((int)'\n', pipe.ReadByte(), "回环 HTTP 行结束");
                    return line.ToString();
                }
                Check(value >= 32 || value == '\t', "回环 HTTP 请求头含控制字符。");
                line.Append((char)value);
            }
            throw new InvalidDataException("回环 HTTP 请求行过长。");
        }

        static void Write(Stream pipe, string ascii)
        {
            var bytes = Encoding.ASCII.GetBytes(ascii);
            pipe.Write(bytes, 0, bytes.Length);
        }

        internal void CheckAlive()
        {
            if (errors.TryPeek(out var error))
                throw new InvalidOperationException("本地模型夹具拒绝了实际请求。", error);
        }

        internal void Done(int count)
        {
            CheckAlive();
            Equal(count, Requests, "已完成的回环交换总数");
            Check(expected.IsEmpty && all.All(x => x.Arrived), "有计划的回环交换未实际发生。");
        }

        public void Dispose()
        {
            closing.Cancel();
            foreach (var exchange in all) exchange.Release();
            listener.Stop();
            accept.Wait(300);
            closing.Dispose();
        }
    }

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")]
    static extern bool QueryDesktopInput(IntPtr handle, int index, out int input, int size, out int needed);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool QueryDesktopName(IntPtr handle, int index, StringBuilder name, int size, out int needed);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    static extern IntPtr ReadWindowText(IntPtr hwnd, uint message, IntPtr size, StringBuilder buffer,
        uint flags, uint timeout, out IntPtr result);
}
