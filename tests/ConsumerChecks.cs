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
        [nameof(RememberModelWithoutKey)] = RememberModelWithoutKey,
        [nameof(SavedModelSwitching)] = SavedModelSwitching,
        [nameof(SavedModelWindows)] = SavedModelWindows,
        [nameof(ProtocolMismatch)] = ProtocolMismatch,
        [nameof(MissingKeyFeedback)] = MissingKeyFeedback,
        [nameof(LateModelList)] = LateModelList,
        [nameof(RoutineQueryAndOverwrite)] = RoutineQueryAndOverwrite,
        [nameof(PreviewGuideAndFollowup)] = PreviewGuideAndFollowup,
        [nameof(WorkspaceScopeAndRevocation)] = WorkspaceScopeAndRevocation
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
    static async Task OnboardingAndProviderSettings(Harness h)
    {
        var panel = await h.Open();
        var provider = Id<ComboBox>(panel, "Provider");
        Available(provider);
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
        h.ModelServer.Done(0);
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
        Choose(2, openAi, sol, Key, "fast");
        await Reopen();
        DraftReturned();
        Stored(openAi.Endpoint, openAi.Responses, sol, "fast", Key);
        EditSaved(3);
        Check(Id<PasswordBox>(panel, "ApiKey").Password == Key, "重开表单未恢复当前模型的密钥。");
        Click(panel, "Decline");
        OpenSaved(3);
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

    static async Task RoutineQueryAndOverwrite(Harness h)
    {
        var panel = await h.OpenLoopback(false);
        var target = await h.Window();
        await panel.Refresh(target.Target);
        target.FieldIs("");
        var server = h.ModelServer;
        var permission = new Permission();
        string setToken = null, pressToken = null, setHistory = null, pressHistory = null;
        server.Post(false, permission, Query, new string[0], "等待查询", turn =>
        {
            setToken = turn.Token;
            var edit = turn.Control("目的地", "set");
            setHistory = "填写 #" + edit["id"] + " 目的地";
            return turn.Step("set", "上海", edit);
        });
        server.Post(false, permission, Query, () => new[] { setHistory }, "等待查询", turn =>
        {
            pressToken = turn.Token;
            Check(pressToken != setToken, "编辑后模型收到旧观察令牌。");
            var button = turn.Control("查询", "press");
            pressHistory = "#" + button["id"] + "  点击  查询";
            return turn.Step("press", "", button);
        });
        server.Post(false, permission, Query, () => new[] { setHistory, pressHistory }, QueryResult, turn =>
        {
            Check(turn.Token != setToken && turn.Token != pressToken, "查询后未发送新回读结果。");
            return turn.Step("done", QueryResult);
        });

        await Start(panel, h, Query, expectedRequests: 0);
        Check(IdOrNull<CheckBox>(panel, "Routine") == null && IdOrNull<CheckBox>(panel, "ContinueGrant") == null &&
            SheetText(panel).Contains("3 分钟") && SheetText(panel).Contains("常规查询"), "访问范围应直接说明，无需配置。");
        int reviews = 0;
        var shade = Named<Grid>(panel, "Shade");
        DependencyPropertyChangedEventHandler opened = (s, e) => { if ((bool)e.NewValue) reviews++; };
        shade.IsVisibleChanged += opened;
        try
        {
            Accept(panel, permission);
            await h.Wait(() => !Busy(panel) || Sheet(panel), "常规查询未结束");
        }
        finally { shade.IsVisibleChanged -= opened; }
        Check(!Sheet(panel) && reviews == 0, "授权的空白地点查询又要求逐步确认。");
        AnswerIs(panel, QueryResult, target);
        target.FieldIs("上海");
        target.ResultIs(QueryResult);
        Available(Named<Button>(panel, "EndGrant"));
        server.Done(3);

        const string overwrite = "把目的地改成北京，先保留这个新值。";
        Input(panel).Text = overwrite;
        var reused = new Permission { Granted = true };
        server.Post(false, reused, overwrite, new string[0], QueryResult,
            turn => turn.Step("set", "北京", turn.Control("目的地", "set")), forbid: new[] { "上海，点击查询" });
        Click(panel, "Run");
        await h.Wait(() => Sheet(panel) || !Busy(panel), "非空字段未给出决定入口");
        Check(Sheet(panel) && server.Requests == 4 && IdOrNull<CheckBox>(panel, "Routine") == null,
            "同窗授权可省去模型访问确认，但必须单独确认非空字段覆盖。");
        Check(ActionDetails(panel, "北京"), "覆盖确认缺少可见的替换目标或新值。");
        target.FieldIs("上海");
        Click(panel, "Decline");
        await Finished(panel, h);
        target.FieldIs("上海");
        Equal(overwrite, Input(panel).Text, "拒绝覆盖后的草稿");
        ConspicuousGrantAbsent(panel);
        server.Done(4);

        var approved = new Permission();
        string history = null;
        server.Post(false, approved, overwrite, new string[0], QueryResult, turn =>
        {
            var edit = turn.Control("目的地", "set");
            history = "填写 #" + edit["id"] + " 目的地";
            return turn.Step("set", "北京", edit);
        });
        const string receipt = "已填北京，未重新查询。";
        server.Post(false, approved, overwrite, () => new[] { history }, QueryResult, turn => turn.Step("done", receipt));
        await Start(panel, h, overwrite, expectedRequests: 4);
        Check(SheetText(panel).Contains("3 分钟"), "同应用连续处理范围未展示。");
        Accept(panel, approved);
        await h.Wait(() => Sheet(panel) || !Busy(panel), "重新授权后缺少单次覆盖确认");
        Check(Sheet(panel) && server.Requests == 5 && ActionDetails(panel, "北京"),
            "模型读取授权被错误地当作非空覆盖授权。");
        target.FieldIs("上海");
        Click(panel, "Accept");
        await Finished(panel, h);
        AnswerIs(panel, receipt, target);
        target.FieldIs("北京");
        target.ResultIs(QueryResult);
        server.Done(6);
    }

    static bool ActionDetails(PanelUI panel, string value) =>
        Visuals(Named<StackPanel>(panel, "SheetBody")).OfType<TextBlock>()
            .Any(t => t.IsVisible && t.Text.Contains("目的地") && t.Text.Contains(value) &&
                (t.Text.Contains("替换") || t.Text.Contains("覆盖")));

    static async Task PreviewGuideAndFollowup(Harness h)
    {
        var panel = await h.OpenLoopback(true);
        var target = await h.Window();
        await panel.Refresh(target.Target);
        var server = h.ModelServer;
        const string preview = "先设想把目的地改成成都。";
        var previewPermission = new Permission();
        server.Post(true, previewPermission, preview, new string[0], "等待查询",
            turn => turn.Step("set", "成都", turn.Control("目的地", "set")));
        Input(panel).Text = preview;
        More(panel, "ShowPlan");
        await AccessSheet(panel, h, 0);
        Check(IdOrNull<CheckBox>(panel, "Routine") == null && IdOrNull<CheckBox>(panel, "ContinueGrant") == null,
            "只预览不应提供执行选项。");
        Accept(panel, previewPermission);
        await Finished(panel, h);
        AnswerIs(panel, "目的地", target);
        Equal(preview, Input(panel).Text, "只预览后的草稿");
        target.FieldIs("");
        ConspicuousGrantAbsent(panel);
        server.Done(1);

        More(panel, "GuideOnce");
        const string guide = "告诉我这个窗口里应该在哪儿输入。";
        const string guideAnswer = "请在目的地输入框填写地点。";
        var guidePermission = new Permission();
        server.Post(true, guidePermission, guide, new string[0], "等待查询",
            turn => turn.Step("guide", guideAnswer, turn.Control("目的地", "set")), guide: true);
        await Start(panel, h, guide, 1);
        Check(IdOrNull<CheckBox>(panel, "ContinueGrant") == null, "只指引不应提供持续操作授权。");
        Accept(panel, guidePermission);
        await Finished(panel, h);
        AnswerIs(panel, guideAnswer, target);
        target.FieldIs("");
        More(panel, "ReturnToWork");

        const string ambiguous = "帮我看看下一次出发怎么安排。";
        const string question = "你想从哪个城市出发？";
        var askPermission = new Permission();
        server.Post(true, askPermission, ambiguous, new string[0], "等待查询", turn => turn.Step("ask", question));
        await Start(panel, h, ambiguous, 2);
        Accept(panel, askPermission);
        await Finished(panel, h);
        AnswerIs(panel, question, target);
        Available(Named<Button>(panel, "FollowReply"));
        Available(Named<FrameworkElement>(panel, "ThreadBanner"));
        Click(panel, "FollowReply");
        Available(Named<FrameworkElement>(panel, "ThreadBanner"));
        const string clarification = "就从杭州市出发。";
        const string answer = "已了解，出发地是杭州市。";
        var followPermission = new Permission();
        server.Post(true, followPermission, clarification, new[] { ambiguous }, "等待查询", turn => turn.Step("done", answer), follow: true);
        await Start(panel, h, clarification, 3);
        Check(IdOrNull<CheckBox>(panel, "ContinueGrant") == null && SheetText(panel).Contains(ambiguous) &&
            SheetText(panel).Contains(clarification), "跟进前应显示本轮与上一轮文本，不提供持续操作授权。");
        Accept(panel, followPermission);
        await Finished(panel, h);
        AnswerIs(panel, answer, target);
        target.FieldIs("");
        server.Done(4);
    }

    static async Task WorkspaceScopeAndRevocation(Harness h)
    {
        var panel = await h.OpenLoopback(false);
        var first = await h.Window();
        var second = await h.Window();
        second.Seed(ForeignCity);
        await panel.Refresh(first.Target);
        var server = h.ModelServer;
        const string mainTask = "查看主任务窗口的练习状态甲。";
        var main = new Permission();
        server.Post(false, main, mainTask, new string[0], "等待查询",
            t => t.Step("done", "这是主任务窗口甲。"), forbid: new[] { ForeignCity });
        await Start(panel, h, mainTask, 0);
        Check(SheetText(panel).Contains("3 分钟"), "同应用连续处理范围未展示。");
        Accept(panel, main);
        await Finished(panel, h);
        AnswerIs(panel, "主任务窗口甲", first);
        Available(Named<Button>(panel, "EndGrant"));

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
        ConspicuousGrantAbsent(peer);
        await peer.Refresh(second.Target);
        Check(Named<CheckBox>(peer,"Picture").IsChecked == true && Named<CheckBox>(peer,"Ocr").IsChecked == true &&
            Named<CheckBox>(peer,"Points").IsChecked == true, "并行任务应独立启用按需画面读取。");
        Named<CheckBox>(peer,"Picture").IsChecked = false;
        const string peerTask = "核对并行任务的窗口状态乙。";
        var other = new Permission();
        server.Post(false, other, peerTask, new string[0], "已查询 " + ForeignCity,
            t => t.Step("done", "并行任务窗口乙。"), forbid: new[] { mainTask });
        await Start(peer, h, peerTask, 1);
        Accept(peer, other);
        await Finished(peer, h);
        AnswerIs(peer, "并行任务窗口乙", second);
        AnswerIs(panel, "主任务窗口甲", first);
        first.FieldIs("");
        second.FieldIs(ForeignCity);
        Available(Named<Button>(panel, "EndGrant"));

        Click(panel, "EndGrant");
        ConspicuousGrantAbsent(panel);
        Check(!Named<FrameworkElement>(panel, "ThreadBanner").IsVisible, "撤回后仍显示可发送的跟进上下文。");
        const string retry = "再查看一次主任务状态丙。";
        await Start(panel, h, retry, 2);
        Click(panel, "Decline");
        await Finished(panel, h);
        Equal(retry, Input(panel).Text, "拒绝重新授权后应保留草稿");
        server.Done(2);

        var afterRevoke = new Permission();
        var pending = server.Post(false, afterRevoke, retry, new string[0], "等待查询",
            t => t.Step("done", "已撤回等待中的结果样本。"), hold: true, forbid: new[] { mainTask, ForeignCity });
        await Start(panel, h, retry, 2);
        Check(SheetText(panel).Contains("3 分钟"), "同应用连续处理范围未展示。");
        Accept(panel, afterRevoke);
        await h.Wait(() => pending.Arrived, "重新授权后未开始请求");
        Click(panel, "Stop");
        pending.Release();
        await Finished(panel, h);
        await h.Wait(() => pending.Finished, "停止后服务端未释放回包");
        ConspicuousGrantAbsent(panel);
        Check(!Named<FrameworkElement>(panel, "AnswerCard").IsVisible &&
            !Named<FrameworkElement>(panel, "ThreadBanner").IsVisible, "停止后的迟到模型回复污染了面板。");
        Equal(retry, Input(panel).Text, "停止任务后的原草稿");
        server.Done(3);

        // Selecting another owned window also invalidates a grant independently of Stop.
        var forSwitch = new Permission();
        server.Post(false, forSwitch, retry, new string[0], "等待查询", t => t.Step("done", "已取得仅主窗口授权。"));
        await Start(panel, h, retry, 3);
        Check(SheetText(panel).Contains("3 分钟"), "同应用连续处理范围未展示。");
        Accept(panel, forSwitch);
        await Finished(panel, h);
        Available(Named<Button>(panel, "EndGrant"));
        var syntheticCrop = SeedRegion(panel, first.Target);
        Check(!ReferenceEquals(Named<Image>(peer, "Preview").Source, syntheticCrop),
            "当前面板的局部画面污染了另一个任务。");
        await panel.Refresh(second.Target);
        NoPicture(panel);
        Check(Displayed(panel) == null && Named<Image>(panel, "Preview").Source == null &&
            Named<Canvas>(panel, "Overlay").Children.Count == 0,
            "切换窗口后仍可读取旧目标的局部画面或覆盖层。");
        ConspicuousGrantAbsent(panel);
        Check(!Named<FrameworkElement>(panel, "ThreadBanner").IsVisible && !Named<Button>(panel, "FollowReply").IsVisible,
            "切换目标后仍保留前一窗口的跟进入口。");
        await Start(panel, h, "已切换到另一个练习目标。", 4);
        Click(panel, "Decline");
        await Finished(panel, h);
        AnswerIs(peer, "并行任务窗口乙", second);
        first.FieldIs("");
        second.ResultIs("已查询 " + ForeignCity);
        server.Done(4);
    }

    static async Task Start(PanelUI panel, Harness h, string text, int expectedRequests)
    {
        var options = ((Preferences)typeof(PanelUI).GetField("prefs", Private).GetValue(panel)).Options();
        Check(options.Url == h.ModelServer.Base + "/v1/" + (options.Responses ? "responses" : "chat/completions") &&
            options.Model == Model && options.Key == Key && options.Mode == "", "任务端点或模型超出模拟范围。");
        NoPicture(panel);
        Input(panel).Text = text;
        Click(panel, "Run");
        await AccessSheet(panel, h, expectedRequests);
    }

    static async Task AccessSheet(PanelUI panel, Harness h, int expectedRequests)
    {
        await h.Wait(() => Sheet(panel) || !Busy(panel), "模型访问确认未出现");
        Check(Sheet(panel) && Busy(panel) && !Input(panel).IsEnabled,
            "发送前应出现可操作的模型访问确认，并隔离背景。");
        Available(Named<Button>(panel, "Accept"));
        Available(Named<Button>(panel, "Decline"));
        string notice = SheetText(panel);
        Check(notice.Contains(new Uri(h.ModelServer.Base).Authority) && notice.Contains(Model) &&
            notice.Contains(Input(panel).Text), "模型访问确认未显示接收方、模型和本轮草稿。");
        Equal(expectedRequests, h.ModelServer.Requests, "访问确认前请求数");
    }

    static void Accept(PanelUI panel, Permission permission)
    {
        Available(Named<Button>(panel, "Accept"));
        permission.Granted = true;
        Click(panel, "Accept");
    }

    static Task Finished(PanelUI panel, Harness h) =>
        h.Wait(() => !Busy(panel) && !Sheet(panel), "任务未回到可操作状态");

    static Frame Displayed(PanelUI panel) => (Frame)typeof(PanelUI).GetField("displayed", Private).GetValue(panel);

    static BitmapSource SeedRegion(PanelUI panel, Target target)
    {
        // Inject only a synthetic WPF receipt. No picture grant, capture, or native image API.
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

    static void ConspicuousGrantAbsent(PanelUI panel)
    {
        Check(!Named<FrameworkElement>(panel, "ActiveGrant").IsVisible &&
            !Named<Button>(panel, "EndGrant").IsVisible, "无有效授权时仍显示持续授权控件。");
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
    static string SheetText(PanelUI panel) => string.Join("\n", Visuals(Named<StackPanel>(panel, "SheetBody"))
        .OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text));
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
        }

        internal async Task<PanelUI> Open()
        {
            token.ThrowIfCancellationRequested();
            var panel = new PanelUI(false, Store, true, () => new List<Target>(), true);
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

        internal async Task<PanelUI> OpenLoopback(bool responses)
        {
            var panel = await Open();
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

        public void Dispose()
        {
            using (child)
            {
                Demo.Close(child);
                if (!child.WaitForExit(350))
                {
                    child.Kill();
                    Check(child.WaitForExit(1500), "未能及时退出练习子进程。");
                }
            }
        }
    }

    sealed class Permission
    {
        internal volatile bool Granted;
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
                    "跟进请求未携带经确认的上一轮要求。");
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
            return Json.Dump(new { choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = step } } } });
        }
    }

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

        internal Exchange Post(bool responses, Permission permission, string task, string[] history, string result,
            Func<ModelTurn, string> reply, bool hold = false, bool follow = false, bool guide = false, string[] forbid = null) =>
            Post(responses, permission, task, () => history, result, reply, hold, follow, guide, forbid);

        internal Exchange Post(bool responses, Permission permission, string task, Func<string[]> history, string result,
            Func<ModelTurn, string> reply, bool hold = false, bool follow = false, bool guide = false, string[] forbid = null) =>
            Expect("POST", responses ? "/v1/responses" : "/v1/chat/completions", Key, body =>
            {
                Check(permission.Granted, "在模型访问确认之前发起了请求。");
                return reply(new ModelTurn(body, responses, task, history(), result, follow, guide, forbid));
            }, hold);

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
