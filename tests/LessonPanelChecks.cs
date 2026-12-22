using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Lesson = PanelUI.LessonPresenter;
using Loopback = RealtimeChecks.Loopback;
using Peer = RealtimeChecks.Peer;

internal static class LessonPanelChecks
{
    const int TimeoutMs = 5500;
    const int RasterWidth = 640, RasterHeight = 320;
    static readonly Int32Rect Region = new Int32Rect(185, 95, 270, 145);
    static readonly Color Original = Color.FromRgb(36, 112, 197);
    static readonly Color Changed = Color.FromRgb(35, 144, 72);
    const string Question = "请说明练习区域";
    static int assertions;
    static string english;

    [STAThread]
    static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var name = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("仅可在 PrivateRun 创建的隔离桌面运行。");
            return 2;
        }
        foreach (string key in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + key, null, EnvironmentVariableTarget.Process);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, error) =>
        {
            Console.Error.WriteLine(error.Exception);
            error.Handled = true;
            app.Shutdown(1);
        };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            english = LocalOcr.Languages().FirstOrDefault(tag => tag == "en" || tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase));
            var cases = new (string Name, Func<Task> Run)[]
            {
                ("从更多操作打开、预览、框选、本机 OCR 和原面板", LocalPreview),
                ("从搜索打开、核对裁切图与重新授权", SearchAndReview),
                ("本机听写、结束和切换窗口后的迟到回调", LocalDictation),
                ("选择器取消、停止、迟到选择结果", PickerCancellation),
                ("最小化、关闭、主面板停止和来源结束", WindowLifecycle),
                ("回环讲解、圈定位、画面跟随和撤销", LoopbackLesson)
            };
            int passed = 0;
            foreach (var check in cases)
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    await check.Run();
                    passed++;
                    Console.WriteLine("通过 {0}（{1} ms）", check.Name, watch.ElapsedMilliseconds);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("失败 " + check.Name + "\n" + error);
                }
            }
            Console.WriteLine("LessonPanelChecks {0}/{1}，{2} 项断言", passed, cases.Length, assertions);
            app.Shutdown(passed == cases.Length ? 0 : 1);
        }));
        return app.Run();
    }

    static async Task LocalPreview()
    {
        using var f = await Fixture.Open();
        var input = f.Panel.Get<TextBox>("Input");
        input.Text = "保留主面板草稿";
        f.Panel.Get<RadioButton>("Model").IsChecked = true;
        var picker = f.Panel.Get<ComboBox>("Picker");
        picker.ItemsSource = new[] { f.Target };
        picker.SelectedItem = f.Target;
        f.ClickToolbarButton(f.Panel.Get<Button>("Companion"));
        var companion = Field<Window>(f.Panel, "companion");
        Need(companion != null && companion.IsVisible, "讲解前原协作浮窗可用");

        var lesson = await f.Start();
        Need(!companion.IsVisible && f.Panel.Shared == null, "讲解未独立隔开原协作入口");
        Need(f.Frame.Limits == (1440, 120, 120000), "预览范围、间隔或会话时限改变");
        Need(!lesson.At<Button>("Ask").IsEnabled && lesson.At<Button>("ReadWords").IsEnabled,
            "没有问题时可发起讲解，或本机识别不可用");
        Need(!f.Frame.Publish(CreateFrame(Original, false, freeze: false)), "接受了未冻结位图");
        SelectRegion(lesson);
        var read = lesson.At<Button>("ReadWords");
        Click(read);
        await Until(() => read.IsEnabled, "本机 OCR 完成");
        string words = lesson.At<TextBox>("Words").Text;
        if (english != null)
        {
            Need(words.Contains("ALPHA 123") && !words.Contains("OUTSIDE") &&
                lesson.At<TextBox>("Words").IsReadOnly && lesson.At<FrameworkElement>("Results").IsVisible,
                "本机 OCR 未提取框内文字，或读到了框外文字");
        }
        else
        {
            Need(lesson.At<TextBlock>("Notice").Text.Length > 0, "本机 OCR 缺少反馈");
            Console.WriteLine("本机没有英语 OCR，跳过英文识别结果断言。");
        }
        Click(lesson.At<Button>("Whole"));
        Need(lesson.At<Canvas>("Marks").Children.Count == 0 && lesson.At<TextBox>("Words").Text == "" &&
            !lesson.At<Button>("Whole").IsEnabled, "取消框选后仍显示旧边框或旧识别结果");
        Need(KeyAt(lesson.Host, Key.Escape), "讲解窗口未处理 Esc");
        await f.Ended();
        Need(picker.SelectedItem == f.Target && input.Text == "保留主面板草稿" &&
            f.Panel.Get<RadioButton>("Model").IsChecked == true && f.Panel.Shared == null && f.TargetClicks == 0,
            "讲解改变了原面板目标、草稿、模式或执行状态");
        f.ClickToolbarButton(f.Panel.Get<Button>("Companion"));
        Need(companion.IsVisible, "讲解关闭后无法重新打开原协作浮窗");
        var settings = await f.Find("语音与模型设置", "语音与模型设置");
        Need(KeyAt(settings, Key.Enter), "设置搜索结果未处理 Enter");
        var title = f.Panel.Get<TextBlock>("SheetTitle");
        Need(title.IsVisible && title.Text == "设置", "讲解关闭后原操作面板未恢复");
        Click(f.Panel.Get<Button>("Dismiss"));
    }

    static async Task SearchAndReview()
    {
        using var f = await Fixture.Open();
        var lesson = await f.Start(search: true);
        CheckDisplayProtection(lesson);
        SelectRegion(lesson);
        Configure(lesson, f.Service.Url);
        Click(lesson.At<Button>("Ask"));
        var shot = lesson.At<Image>("Shot");
        var reviewed = (BitmapSource)shot.Source;
        Need(reviewed.PixelWidth == Region.Width && reviewed.PixelHeight == Region.Height &&
            Pixel(reviewed, 9, 9) == Original && lesson.At<Canvas>("Marks").Children.Count == 0,
            "核对页仍显示框外像素，或裁切偏移");
        Need(lesson.At<FrameworkElement>("Approval").IsVisible && !lesson.At<FrameworkElement>("Local").IsVisible &&
            !lesson.At<Button>("ReadWords").IsEnabled && !lesson.At<Button>("Whole").IsEnabled &&
            lesson.At<TextBlock>("ScopeHint").Text.Contains(Question), "核对页仍可更改本机范围或遗漏待发送问题");
        var newer = CreateFrame(Changed, true);
        Need(await Task.Run(() => f.Frame.Publish(newer)), "源未接受新帧");
        await Task.Delay(280);
        Need(shot.Source == reviewed && !f.Service.Pending, "未授权时核对图刷新或打开了连接");

        var agree = lesson.At<CheckBox>("Agree");
        var connect = lesson.At<Button>("Connect");
        var follow = lesson.At<CheckBox>("Follow");
        var endpoint = lesson.At<TextBox>("Address");
        var model = lesson.At<TextBox>("ModelName");
        var secret = lesson.At<PasswordBox>("KeyBox");
        AssertAgreementReset(() => follow.IsChecked = true, "画面跟随");
        AssertAgreementReset(() => model.Text = "fixture-changed", "服务模型");
        AssertAgreementReset(() => secret.Password = "仅测试", "临时密钥");
        AssertAgreementReset(() => endpoint.Text += "/other", "服务地址");
        Need(secret.Password.Length == 0, "服务地址改变后仍保存上一服务的密钥");
        secret.Password = "另一项测试";
        agree.IsChecked = true;
        Click(lesson.At<Button>("Leave"));
        Need(shot.Source == newer && lesson.At<Canvas>("Marks").Children.Count == 2 &&
            lesson.At<TextBox>("Question").Text == Question && !f.Service.Pending,
            "撤回核对后丢失本机问题和框选，或没有恢复最新全幅");
        Configure(lesson, f.Service.Url);
        Click(lesson.At<Button>("Ask"));
        Need(agree.IsChecked == false && follow.IsChecked == false && secret.Password.Length == 0 &&
            !connect.IsEnabled, "再次核对继承了密钥、跟随选项或授权");
        connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(160);
        Need(!f.Service.Pending, "禁用的连接按钮事件绕开了授权检查");
        Click(lesson.At<Button>("StopLesson"));
        await f.Ended();
        Need(!Directory.Exists(f.StoreDirectory), "讲解服务或临时密钥写入了设置");

        void AssertAgreementReset(Action edit, string setting)
        {
            agree.IsChecked = true;
            Need(connect.IsEnabled, "勾选确认后无法提交");
            edit();
            Need(agree.IsChecked == false && !connect.IsEnabled, setting + "改变后旧授权仍有效");
        }
    }

    static async Task LocalDictation()
    {
        using var f = await Fixture.Open();
        var lesson = await f.Start();
        var listen = lesson.At<Button>("Listen");
        var question = lesson.At<TextBox>("Question");
        var heard = lesson.At<TextBlock>("Heard");
        question.Text = "原问题";
        var first = f.Voice();
        ActivateFixture(lesson.Host, true);
        Click(listen);
        await Within(first.Started.Task, "启动模拟听写");
        Need(first.Hold && question.IsReadOnly && !lesson.At<Button>("ReadWords").IsEnabled &&
            !lesson.At<Button>("Ask").IsEnabled, "听写未锁定问题和阅读、提交入口");
        await Task.Run(() => first.Partial("实时预览"));
        await Until(() => heard.Text == "实时预览", "显示模拟语音中间稿");
        Need(KeyAt(lesson.Host, Key.F8), "讲解未接管 F8");
        await Within(first.Finishing.Task, "结束模拟听写");
        first.Complete("补充文字");
        await Until(() => !question.IsReadOnly, "结束后解锁问题");
        Need(question.Text == "原问题 补充文字" && heard.Text == "" && first.Disposed.Task.IsCompleted &&
            !f.Service.Pending, "听写未保留草稿，或未经核对发起了连接");

        var second = f.Voice(holdRelease: true);
        Click(listen);
        await Within(second.Started.Task, "启动第二次模拟听写");
        ActivateFixture(lesson.Host, false);
        await Within(second.Cancelling.Task, "切换窗口取消模拟收音");
        await Within(second.Releasing.Task, "模拟听写正在释放设备");
        await Task.Run(() => second.Partial("迟到的中间稿"));
        ActivateFixture(lesson.Host, true);
        await Task.Delay(220);
        try
        {
            Need(!listen.IsEnabled && question.IsReadOnly, "上一个听写仍在释放时已允许再开听写");
            Need(heard.Text == "" && question.Text == "原问题 补充文字", "取消后应用了迟到语音稿");
        }
        finally { second.AllowRelease.TrySetResult(true); }
        await Within(second.Disposed.Task, "取消的听写代理已释放");
        await Until(() => listen.IsEnabled && !question.IsReadOnly, "释放设备后恢复听写入口");
        Click(lesson.At<Button>("StopLesson"));
        await f.Ended();
    }

    static async Task PickerCancellation()
    {
        using var f = await Fixture.Open();
        var cancelled = NewSignal<IPickedSurface>();
        var lesson = await f.BeginPick(cancelled.Task);
        Need(!lesson.At<Button>("ReadWords").IsEnabled && !lesson.At<Button>("Listen").IsEnabled,
            "等待选择来源时仍可读图或收音");
        cancelled.SetResult(null);
        await f.Ended();
        Need(f.Panel.Get<TextBlock>("State").Text.Contains("已取消选择"), "选择器取消缺少主面板反馈");

        var late = NewSignal<IPickedSurface>();
        lesson = await f.BeginPick(late.Task, search: true);
        Click(lesson.At<Button>("StopLesson"));
        await f.Ended();
        Need(f.PickToken.IsCancellationRequested, "等待选择期间停止未取消选择器");
        using var stale = new MemorySurface();
        var fresh = await f.Start();
        late.SetResult(stale);
        await Until(() => stale.Disposals == 1, "释放迟到的选择结果");
        Need(stale.Runs == 0 && fresh.At<Image>("Shot").Source == f.Frame.First && fresh.Host.IsVisible,
            "已结束的选择结果启动了采集或改写了新窗口");
        fresh.Host.Close();
        await f.Ended();

        var minimized = NewSignal<IPickedSurface>();
        await f.BeginPick(minimized.Task);
        f.Panel.W.WindowState = WindowState.Minimized;
        await f.Ended("等待选择时最小化主面板");
        Need(f.PickToken.IsCancellationRequested, "主面板最小化未取消尚未选定的来源");
        minimized.SetCanceled();
        f.Panel.W.WindowState = WindowState.Normal;
        var hidden = NewSignal<IPickedSurface>();
        await f.BeginPick(hidden.Task);
        f.Panel.W.Hide();
        await f.Ended("等待选择时隐藏主面板");
        Need(f.PickToken.IsCancellationRequested, "主面板隐藏未取消尚未选定的来源");
        hidden.SetCanceled();
    }

    static async Task WindowLifecycle()
    {
        using (var f = await Fixture.Open())
        {
            var lesson = await f.Start();
            lesson.At<TextBox>("Question").Text = Question;
            lesson.Host.WindowState = WindowState.Minimized;
            await f.Ended("讲解窗最小化");
            await f.CheckReleased(lesson);
            lesson = await f.Start();
            lesson.Host.Close();
            await f.Ended("讲解窗关闭");
            await f.CheckReleased(lesson);
            lesson = await f.Start();
            ((ITrayPanel)f.Panel).StopFromTray();
            await f.Ended("托盘停止");
            await f.CheckReleased(lesson);
            lesson = await f.Start();
            f.Frame.SourceEnded();
            await f.Ended("画面来源结束");
            await f.CheckReleased(lesson);
            Need(f.Panel.Get<TextBlock>("State").Text.Contains("来源已结束"), "来源终止没有反馈");
            lesson = await f.Start();
            f.Panel.W.WindowState = WindowState.Minimized;
            await f.Ended("主面板最小化");
            await f.CheckReleased(lesson);
            f.Panel.W.WindowState = WindowState.Normal;
            lesson = await f.Start();
            f.ClosePanel();
            await f.Ended("主面板关闭");
            await f.CheckReleased(lesson);
        }
    }

    static async Task LoopbackLesson()
    {
        using var f = await Fixture.Open();
        var lesson = await f.Start();
        var handle = new WindowInteropHelper(lesson.Host).Handle;
        if (Protected(handle))
        {
            Console.WriteLine("使用隔离桌面的真实显示保护和 127.0.0.1 回环。");
            await OnlineThroughPanel(f, lesson);
            await SinglePicture(f, lesson);
        }
        else
        {
            Need(!Field<bool>(lesson, "guarded"), "保护未生效却允许讲解联网");
            Console.WriteLine("隔离桌面未通过显示保护，在线回归由讲解通道直接使用回环夹具。");
            await OnlineThroughChannel(f);
        }
        Click(lesson.At<Button>("StopLesson"));
        await f.Ended();
    }

    static async Task SinglePicture(Fixture f, Lesson lesson)
    {
        Configure(lesson, f.Service.Url);
        Click(lesson.At<Button>("Ask"));
        Need(lesson.At<CheckBox>("Follow").IsChecked == false, "新授权默认打开了画面跟随");
        lesson.At<CheckBox>("Agree").IsChecked = true;
        Click(lesson.At<Button>("Connect"));
        using var peer = await Within(Task.Run(f.Service.Accept), "单张模式回环握手");
        await Handshake(peer);
        var request = await ReadImage(peer, Original);
        peer.Created(request, "single");
        Answer(peer, request, "single", "单张回答", "500,500");
        await Until(() => lesson.At<TextBlock>("Notice").Text.Contains("不会再发送"), "单张讲解完成");
        Need(f.Frame.Publish(CreateFrame(Changed, true)), "单张模式发布本机变化帧");
        await Task.Delay(LessonChannel.MinGap + 260);
        Need(!peer.HasBytes && lesson.At<TextBox>("Words").Text == "单张回答" &&
            Pixel((BitmapSource)lesson.At<Image>("Shot").Source, 9, 9) == Original,
            "单张授权被扩为跟随，或回答落到了新画面");
        Click(lesson.At<Button>("Leave"));
        await AssertDisconnected(peer);
    }

    static async Task OnlineThroughPanel(Fixture f, Lesson lesson)
    {
        SelectRegion(lesson);
        Configure(lesson, f.Service.Url);
        Click(lesson.At<Button>("Ask"));
        lesson.At<CheckBox>("Follow").IsChecked = true;
        lesson.At<CheckBox>("Agree").IsChecked = true;
        Click(lesson.At<Button>("Connect"));
        using var peer = await Within(Task.Run(f.Service.Accept), "回环握手");
        await Handshake(peer);
        var request = await ReadImage(peer, Original);
        peer.Created(request, "lesson-first");
        peer.Delta("lesson-first", "第一张");
        await Until(() => lesson.At<TextBox>("Words").Text == "第一张", "显示讲解中间结果");
        Need(lesson.At<Canvas>("Marks").Children.Count == 0, "流式文字尚未完成就画圈");
        peer.Delta("lesson-first", "\n[[250,750]]");
        Answer(peer, request, "lesson-first", "第一张", "250,750");
        await Until(() => lesson.At<TextBox>("Words").Text == "第一张" && lesson.At<Canvas>("Marks").Children.Count == 2, "显示讲解与圈定位");
        CheckMarker(lesson, .25, .75);

        Need(f.Frame.Publish(CreateFrame(Original, true)), "发布仅框外变化的一帧");
        await Task.Delay(LessonChannel.MinGap + 260);
        Need(!peer.HasBytes, "框外变化触发了回传");
        Need(f.Frame.Publish(CreateFrame(Changed, true)), "发布框内变化的一帧");
        request = await ReadImage(peer, Changed);
        await Until(() => lesson.At<Canvas>("Marks").Children.Count == 0 && lesson.At<TextBox>("Words").Text == "",
            "新画面尚未完成时仍带有旧答案或旧圈");
        peer.Created(request, "lesson-second");
        Answer(peer, request, "lesson-second", "第二张", "800,200", input: 16000);
        await Until(() => lesson.At<Button>("Resume").IsVisible, "过半额度暂停跟随");
        Need(lesson.At<TextBox>("Words").Text == "第二张", "新回答没有对应到新画面");
        CheckMarker(lesson, .8, .2);
        Need(f.Frame.Publish(CreateFrame(Original, false)), "发布第三帧");
        await Task.Delay(LessonChannel.MinGap + 260);
        Need(!peer.HasBytes, "暂停状态仍补发图片");
        Click(lesson.At<Button>("Resume"));
        request = await ReadImage(peer, Original);
        peer.Created(request, "lesson-third");
        Click(lesson.At<Button>("Leave"));
        IgnoreDisconnect(() => Answer(peer, request, "lesson-third", "迟到讲解", "500,500"));
        await AssertDisconnected(peer);
        Need(!lesson.At<FrameworkElement>("Online").IsVisible && lesson.At<TextBox>("Words").Text == "" &&
            ((BitmapSource)lesson.At<Image>("Shot").Source).PixelWidth == RasterWidth,
            "撤销后保留了连接、迟到讲解或远端裁切图");
    }

    static async Task OnlineThroughChannel(Fixture f)
    {
        using var grant = new CancellationTokenSource();
        var options = new RealtimeLink.Options { Endpoint = f.Service.Url, Model = "fixture", SessionTokenBudget = 32000 };
        var opening = LessonChannel.Open(options, true, true, Question, f.Frame.First, Region,
            () => !grant.IsCancellationRequested, grant.Token);
        using var peer = await Within(Task.Run(f.Service.Accept), "回环握手");
        await Handshake(peer);
        using var channel = await Within(opening, "提交第一张裁切图");
        var request = await ReadImage(peer, Original);
        peer.Created(request, "lesson-first");
        Answer(peer, request, "lesson-first", "第一张", "250,750");
        await Until(() => channel.Read().Status == RealtimeLink.Phase.Completed, "通道收到回环讲解");
        CheckCaption(channel, "第一张", new Point(.25, .75));
        await Task.Delay(LessonChannel.MinGap + 50);
        Need(!await channel.Consider(CreateFrame(Original, true)) && !peer.HasBytes, "框外变化触发了上传");
        await Task.Delay(LessonChannel.MinGap + 50);
        var changed = CreateFrame(Changed, true);
        Need(await channel.Consider(changed), "框内变化未触发跟随");
        request = await ReadImage(peer, Changed);
        peer.Created(request, "lesson-second");
        Answer(peer, request, "lesson-second", "第二张", "800,200", input: 16000);
        await Until(() => channel.Read().Status == RealtimeLink.Phase.Completed, "通道收到第二张讲解");
        CheckCaption(channel, "第二张", new Point(.8, .2));
        Need(channel.RequiresResume && !await channel.Consider(f.Frame.First) && !peer.HasBytes, "过半额度后仍发送");
        channel.Resume(true);
        await Task.Delay(LessonChannel.MinGap + 50);
        Need(await channel.Consider(f.Frame.First), "恢复后未提交变化画面");
        request = await ReadImage(peer, Original);
        peer.Created(request, "lesson-third");
        grant.Cancel();
        IgnoreDisconnect(() => Answer(peer, request, "lesson-third", "迟到讲解", "500,500"));
        await AssertDisconnected(peer);
        Need(!channel.CanSend && !await channel.Consider(changed) && channel.Read().Status != RealtimeLink.Phase.Completed,
            "撤销后通道仍处理迟到回答或提供补发");
    }

    static void CheckCaption(LessonChannel channel, string expected, Point point)
    {
        string caption = LessonChannel.ReadCaption(channel.Read().Text, out var marker);
        Need(caption == expected && marker == point, "服务坐标未正确解析为当前图的相对位置");
        Need(LessonChannel.ReadCaption("无效坐标\n[[1001,5]]", out marker) == "无效坐标" && marker == null,
            "越界点生成了圆圈");
    }

    static void CheckMarker(Lesson lesson, double x, double y)
    {
        Rect area = ImageRect(lesson);
        var circles = lesson.At<Canvas>("Marks").Children.OfType<Ellipse>().ToArray();
        Need(circles.Length == 2 && circles.All(e => Math.Abs(Canvas.GetLeft(e) + e.Width / 2 - area.Left - x * area.Width) < 1 &&
            Math.Abs(Canvas.GetTop(e) + e.Height / 2 - area.Top - y * area.Height) < 1),
            "圈中心没有落在裁切图的相对坐标上");
    }

    static async Task Handshake(Peer peer)
    {
        await Within(Task.Run(() =>
        {
            peer.Upgrade();
            peer.Send(new
            {
                type = "session.created",
                session = new
                {
                    type = "realtime"
                }
            });
            var session = Map(peer.Next("session.update")["session"]);
            Need(!session.ContainsKey("audio") && !session.ContainsKey("tools"), "讲解会话请求开启了音频或工具");
            peer.Send(new
            {
                type = "session.updated",
                session
            });
            return true;
        }), "回环确认无音频会话");
    }

    static async Task<Dictionary<string, object>> ReadImage(Peer peer, Color expected)
    {
        var request = await Within(Task.Run(() => peer.Next("response.create")), "回环接收讲解请求");
        var response = Map(request["response"]);
        Need((string)response["tool_choice"] == "none" && ((object[])response["tools"]).Length == 0,
            "讲解请求包含可调用工具");
        var content = ((object[])Map(((object[])response["input"]).Single())["content"]).Select(Map).ToArray();
        Need(content.Length == 2 && (string)content[0]["type"] == "input_text" && (string)content[1]["type"] == "input_image",
            "发送内容超出问题和单张图片");
        var prompt = Map(Json.Codec().DeserializeObject((string)content[0]["text"]));
        Need((string)prompt["direction"] == Question && (string)prompt["transcript"] == "" &&
            ((object[])prompt["controls"]).Length == 0, "请求附带了语音稿或控件数据");
        const string prefix = "data:image/jpeg;base64,";
        string url = (string)content[1]["image_url"];
        Need(url.StartsWith(prefix, StringComparison.Ordinal), "图片未用预期的 JPEG 数据格式");
        using var bytes = new MemoryStream(Convert.FromBase64String(url.Substring(prefix.Length)));
        var image = BitmapFrame.Create(bytes, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var pixel = Pixel(image, 9, 9);
        Need(image.PixelWidth == Region.Width && image.PixelHeight == Region.Height &&
            Math.Abs(pixel.R - expected.R) < 10 && Math.Abs(pixel.G - expected.G) < 10 && Math.Abs(pixel.B - expected.B) < 10,
            "回环收到的 JPEG 包含框外像素或来自错误帧");
        return request;
    }

    static Dictionary<string, object> Map(object value) => (Dictionary<string, object>)value;

    static void Answer(Peer peer, Dictionary<string, object> request, string id, string text, string point, int input = 11)
    {
        peer.Done(request, id, new object[]
        {
            new { type = "message", role = "assistant", id = "text_item", content = new[]
            {
                new { type = "output_text", text = text + "\n[[" + point + "]]" }
            } }
        }, input);
    }

    static async Task AssertDisconnected(Peer peer)
    {
        Need(await Within(Task.Run(() =>
        {
            try
            {
                peer.Next(null);
                return false;
            }
            catch (EndOfStreamException) { return true; }
            catch (IOException e) when (PeerDisconnected(e)) { return true; }
        }), "撤销后回环断开"), "撤销后服务仍收到消息");
    }

    static bool PeerDisconnected(IOException error) => error.InnerException is SocketException socket &&
        (socket.SocketErrorCode == SocketError.ConnectionReset || socket.SocketErrorCode == SocketError.ConnectionAborted ||
            socket.SocketErrorCode == SocketError.Shutdown);

    static void IgnoreDisconnect(Action send)
    {
        try
        {
            send();
        }
        catch (IOException e) when (PeerDisconnected(e)) { }
    }

    static void CheckDisplayProtection(Lesson lesson)
    {
        var ask = lesson.At<Button>("Ask");
        lesson.At<TextBox>("Question").Text = Question;
        var handle = new WindowInteropHelper(lesson.Host).Handle;
        if (Protected(handle))
        {
            Need(ask.IsEnabled, "显示保护已通过，无法核对讲解");
            return;
        }
        Need(!ask.IsEnabled && lesson.At<TextBlock>("Notice").Text.Contains("只允许本机预览"),
            "显示保护失败后未禁用远端讲解");
        // 仅打开本机核对页。后续网络测试使用另一个夹具，正式 WDA 校验仍生效。
        SetField(lesson, "guarded", true);
        lesson.At<TextBox>("Question").Text += " ";
        Need(ask.IsEnabled, "模拟保护后无法核对范围");
        Console.WriteLine("隔离桌面 WDA 失败，核对页使用本机测试模拟。");
    }

    static bool Protected(IntPtr handle) => GetWindowDisplayAffinity(handle, out var value) && value == 0x11;

    static void SelectRegion(Lesson lesson)
    {
        Rect bounds = ImageRect(lesson);
        Need(!bounds.IsEmpty, "预览控件尚未实际布局");
        Point OnImage(int x, int y) => new Point(bounds.Left + bounds.Width * x / RasterWidth,
            bounds.Top + bounds.Height * y / RasterHeight);
        // 使用真实 WPF 布局上的坐标，直接调用框选换算和提交。无需控制系统鼠标。
        var selection = Lesson.BoxFromDrag(bounds, RasterWidth, RasterHeight,
            OnImage(Region.X + Region.Width, Region.Y + Region.Height), OnImage(Region.X, Region.Y));
        Need(selection == Region, "反向拖动的像素坐标偏移");
        Need(Lesson.BoxFromDrag(bounds, RasterWidth, RasterHeight,
            new Point(bounds.Left - 1, bounds.Top), OnImage(100, 100)) == Int32Rect.Empty, "从画面外开始仍能框选");
        lesson.Select(selection);
        var box = lesson.At<Canvas>("Marks").Children.OfType<Rectangle>().Single();
        Point top = OnImage(Region.X, Region.Y);
        Need(Math.Abs(Canvas.GetLeft(box) - top.X) < 1 && Math.Abs(Canvas.GetTop(box) - top.Y) < 1 &&
            lesson.At<TextBlock>("Geometry").Text.Contains("270 × 145") && lesson.At<Button>("Whole").IsEnabled,
            "框选未正确标在预览或无法撤销");
    }

    static Rect ImageRect(Lesson lesson)
    {
        var layout = lesson.At<Grid>("Viewport");
        var image = (BitmapSource)lesson.At<Image>("Shot").Source;
        double scale = Math.Min(layout.ActualWidth / image.PixelWidth, layout.ActualHeight / image.PixelHeight);
        double width = image.PixelWidth * scale, height = image.PixelHeight * scale;
        return new Rect((layout.ActualWidth - width) / 2, (layout.ActualHeight - height) / 2, width, height);
    }

    static void Configure(Lesson lesson, string loopback)
    {
        lesson.At<TextBox>("Question").Text = Question;
        lesson.At<TextBox>("Address").Text = loopback;
        lesson.At<TextBox>("ModelName").Text = "fixture";
        lesson.At<PasswordBox>("KeyBox").Clear();
    }

    static BitmapSource CreateFrame(Color inside, bool outsideChanged, bool freeze = true)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var background = outsideChanged ? Brushes.LightGreen : Brushes.Bisque;
            dc.DrawRectangle(background, null, new Rect(0, 0, RasterWidth, RasterHeight));
            dc.DrawRectangle(new SolidColorBrush(inside), null, new Rect(Region.X, Region.Y, Region.Width, Region.Height));
            dc.DrawRectangle(Brushes.White, null, new Rect(Region.X + 28, Region.Y + 29, Region.Width - 56, 87));
            DrawText("ALPHA 123", Region.X + 39, Region.Y + 45);
            DrawText("OUTSIDE 789", 24, 26);

            void DrawText(string text, double x, double y)
            {
                var glyphs = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 37, Brushes.Black, 1);
                dc.DrawText(glyphs, new Point(x, y));
            }
        }
        var render = new RenderTargetBitmap(RasterWidth, RasterHeight, 96, 96, PixelFormats.Pbgra32);
        render.Render(visual);
        var raster = new FormatConvertedBitmap(render, PixelFormats.Bgra32, null, 0);
        if (freeze)
            raster.Freeze();
        return raster;
    }

    static Color Pixel(BitmapSource source, int x, int y)
    {
        if (source.Format != PixelFormats.Bgra32)
            source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var bytes = new byte[4];
        source.CopyPixels(new Int32Rect(x, y, 1, 1), bytes, 4, 0);
        return Color.FromRgb(bytes[2], bytes[1], bytes[0]);
    }

    static void ActivateFixture(Window window, bool active)
    {
        SendMessage(new WindowInteropHelper(window).Handle, 0x0006, new IntPtr(active ? 1 : 0), IntPtr.Zero);
        Need(window.IsActive == active, "注入自建窗口的激活事件失败");
    }

    static bool KeyAt(FrameworkElement element, Key key)
    {
        var source = PresentationSource.FromVisual(element);
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        element.RaiseEvent(args);
        return args.Handled;
    }

    static void Click(Button button)
    {
        Need(button.IsVisible && button.IsEnabled, "按钮不可用 · " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static void Need(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
        Interlocked.Increment(ref assertions);
    }

    static TaskCompletionSource<T> NewSignal<T>() => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task Until(Func<bool> ready, string name)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.ElapsedMilliseconds >= TimeoutMs)
                throw new TimeoutException(name);
            await Task.Delay(15);
        }
    }

    static async Task<T> Within<T>(Task<T> task, string name)
    {
        await Within((Task)task, name);
        return await task;
    }

    static async Task Within(Task task, string name)
    {
        using var timer = new CancellationTokenSource();
        if (await Task.WhenAny(task, Task.Delay(TimeoutMs, timer.Token)) != task)
            throw new TimeoutException(name);
        timer.Cancel();
        await task;
    }

    static FieldInfo PrivateField(object instance, string name) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ??
        throw new MissingFieldException(instance.GetType().Name, name);

    static T Field<T>(object instance, string name) => (T)PrivateField(instance, name).GetValue(instance);
    static void SetField(object instance, string name, object value) => PrivateField(instance, name).SetValue(instance, value);

    sealed class Fixture : IDisposable
    {
        internal readonly PanelUI Panel;
        internal readonly Loopback Service = new Loopback();
        internal readonly Target Target;
        internal readonly string StoreDirectory = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            "lesson-panel-" + Guid.NewGuid().ToString("N"));
        internal int TargetClicks;
        internal MemorySurface Frame;
        internal CancellationToken PickToken;
        readonly Window targetWindow;
        readonly List<Recognition> voices = new List<Recognition>();
        Task opening = Task.CompletedTask;
        bool panelClosed;

        Fixture()
        {
            Panel = new PanelUI(false, new LocalStore(StoreDirectory), deferEnumeration: true,
                windows: () => new List<Target> { Target }, useModelWorkspace: true);
            if (english != null)
                Field<Preferences>(Panel, "prefs").Language = english;
            Panel.VoiceFactory = () => throw new InvalidOperationException("测试未配置模拟听写");
            Panel.W.ShowActivated = false;
            Panel.W.ShowInTaskbar = false;
            Panel.W.Closed += (_, __) => panelClosed = true;
            Panel.W.Show();
            Panel.W.UpdateLayout();
            var button = new Button { Content = "练习按钮" };
            button.Click += (_, __) => TargetClicks++;
            targetWindow = new Window
            {
                Title = "讲解练习窗口",
                Content = button,
                Width = 260,
                Height = 140,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            targetWindow.Show();
            using var process = Process.GetCurrentProcess();
            Target = new Target
            {
                H = new WindowInteropHelper(targetWindow).Handle,
                Pid = process.Id,
                Start = process.StartTime.ToUniversalTime().Ticks,
                Title = targetWindow.Title,
                Exe = "讲解夹具"
            };
        }

        internal static async Task<Fixture> Open()
        {
            var fixture = new Fixture();
            try
            {
                var panel = fixture.Panel;
                await Until(() => panel.W.IsLoaded, "主面板完成载入");
                if (panel.Get<Grid>("Shade").IsVisible)
                {
                    var later = panel.Get<Button>("Decline");
                    Need(Equals(later.Content, "稍后设置"), "主面板启动后出现意外弹层");
                    Click(later);
                }
                Need(panel.ConsumerMode && !panel.Get<Button>("Lesson").IsVisible,
                    "用户模式未启用，或旧的桌面讲解按钮仍可见");
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        internal void ClickToolbarButton(Button button)
        {
            if (!button.IsVisible && Panel.Get<Button>("AllTools") != null)
                Click(Panel.Get<Button>("More"));
            Click(button);
        }

        Button MoreItem(string id, string label)
        {
            var allTools = Panel.Get<Button>("AllTools");
            if (allTools != null)
                ClickToolbarButton(allTools);
            else
                Click(Panel.Get<Button>("More"));

            var title = Panel.Get<TextBlock>("SheetTitle");
            Need(title.IsVisible && title.Text == "更多操作", "未打开更多操作");
            IEnumerable<Button> Entries(DependencyObject root)
            {
                foreach (var node in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                {
                    if (node is Button item) yield return item;
                    else foreach (var nested in Entries(node)) yield return nested;
                }
            }
            var row = Entries(Panel.Get<StackPanel>("SheetBody"))
                .SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == id);
            Need(row != null && row.IsVisible && row.IsEnabled && AutomationProperties.GetName(row) == label, "更多操作缺少入口 · " + label);
            row.BringIntoView();
            return row;
        }

        internal async Task<TextBox> Find(string query, string label)
        {
            var quick = Panel.Get<Button>("Quick");
            var miniQuick = Panel.Get<Button>("MiniQuick");
            Click(quick.IsVisible ? quick : miniQuick.IsVisible ? miniQuick : MoreItem("FindMore", "查找功能"));
            var sheet = Panel.Get<StackPanel>("SheetBody");
            var searchBox = sheet.Children.OfType<TextBox>().Single();
            searchBox.Text = query;
            Panel.W.UpdateLayout();
            await Until(() => PresentationSource.FromVisual(searchBox) != null, "快速查找输入框完成布局");
            var rows = sheet.Children.OfType<ListBox>().Single();
            Need(rows.Items.Count == 1 && rows.SelectedItem is ListBoxItem selected &&
                AutomationProperties.GetName(selected).Contains(label), "搜索词未找到" + label);
            return searchBox;
        }

        internal async Task<Lesson> BeginPick(Task<IPickedSurface> result, bool search = false)
        {
            Need(opening.IsCompleted && Panel.W.IsVisible, "上一讲解未结束");
            var picked = NewSignal<IntPtr>();
            Panel.LessonPicker = (owner, token) =>
            {
                PickToken = token;
                picked.SetResult(owner);
                return result;
            };
            Action open;
            if (search)
            {
                var searchBox = await Find("屏幕 讲解", "桌面讲解");
                open = () => Need(KeyAt(searchBox, Key.Enter), "快速查找未处理 Enter");
            }
            else
            {
                var row = MoreItem("PresentDesktop", "桌面讲解");
                open = () => Click(row);
            }
            opening = Panel.W.Dispatcher.InvokeAsync(open).Task;
            await Within(await Task.WhenAny(opening, picked.Task), "打开桌面讲解");
            var window = Field<Lesson>(Panel, "lesson");
            Need(window != null && window.Host.IsVisible && window.Host.Owner == Panel.W, "讲解没有打开自建 WPF 窗口");
            Need(await Within(picked.Task, "调用内存选择器") == new WindowInteropHelper(window.Host).Handle &&
                PickToken.CanBeCanceled, "选择器没有收到讲解 HWND 和取消标记");
            return window;
        }

        internal async Task<Lesson> Start(bool search = false)
        {
            Frame = new MemorySurface();
            var window = await BeginPick(Task.FromResult<IPickedSurface>(Frame), search);
            await Until(() => window.At<Image>("Shot").Source == Frame.First, "显示自建预览图");
            Need(!window.At<FrameworkElement>("Empty").IsVisible && window.At<TextBlock>("Remaining").Text.Length == 4,
                "预览已出现但仍显示选择提示或未开始计时");
            return window;
        }

        internal async Task Ended(string reason = "讲解退出")
        {
            await Within(opening, reason + "后原面板解除模态");
            Need(Field<Lesson>(Panel, "lesson") == null && !Field<bool>(Panel, "working"), "讲解结束后主面板仍在忙碌");
        }

        internal async Task CheckReleased(Lesson lesson)
        {
            Need(!lesson.Host.IsVisible && PickToken.IsCancellationRequested && Frame.Disposals == 1 &&
                lesson.At<Image>("Shot").Source == null && lesson.At<TextBox>("Question").Text == "",
                "讲解结束后没有清理窗口、来源和问题");
            Need(!await Task.Run(() => Frame.Publish(Frame.First)) && lesson.At<Image>("Shot").Source == null,
                "停止后仍接受迟到帧");
        }

        internal Recognition Voice(bool holdRelease = false)
        {
            var voice = new Recognition(holdRelease);
            voices.Add(voice);
            Panel.VoiceFactory = () => new PilotVoice(_ => voice, TimeSpan.FromSeconds(12));
            return voice;
        }

        internal void ClosePanel()
        {
            if (!panelClosed)
                Panel.W.Close();
        }

        public void Dispose()
        {
            foreach (var voice in voices)
                voice.AllowRelease.TrySetResult(true);
            ClosePanel();
            targetWindow.Close();
            Service.Dispose();
        }
    }

    sealed class MemorySurface : IPickedSurface
    {
        readonly TaskCompletionSource<bool> finished = NewSignal<bool>();
        Func<BitmapSource, bool> publish;
        internal readonly BitmapSource First = CreateFrame(Original, false);
        internal (int, int, int) Limits;
        internal int Runs, Disposals;
        public bool Active => Volatile.Read(ref Disposals) == 0;

        public async Task RunAsync(int maxSide, int interval, int duration, Func<BitmapSource, bool> callback, CancellationToken token)
        {
            Limits = (maxSide, interval, duration);
            Interlocked.Increment(ref Runs);
            publish = callback;
            using var registration = token.Register(() => finished.TrySetCanceled());
            Need(await Task.Run(() => Publish(First)), "预览拒绝自建的冻结帧");
            await finished.Task;
        }

        internal bool Publish(BitmapSource image) => publish(image);
        internal void SourceEnded() => finished.TrySetResult(true);

        public void Dispose()
        {
            Interlocked.Increment(ref Disposals);
            finished.TrySetResult(true);
        }
    }

    sealed class Recognition : PilotVoice.IRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = NewSignal<bool>(), Finishing = NewSignal<bool>(),
            Cancelling = NewSignal<bool>(), Releasing = NewSignal<bool>(), AllowRelease = NewSignal<bool>(),
            Disposed = NewSignal<bool>();
        Action<string> partial;
        Action<string, Exception> completed;
        internal bool Hold;

        internal Recognition(bool holdRelease)
        {
            if (!holdRelease)
                AllowRelease.SetResult(true);
        }

        public bool Start(bool hold, Action<string> preview, string[] hints, Func<bool> canStart, Action<string, Exception> done)
        {
            if (!canStart())
                return false;
            Hold = hold;
            partial = preview;
            completed = done;
            Started.SetResult(true);
            return true;
        }

        internal void Partial(string text) => partial(text);
        internal void Complete(string text) => completed(text, null);
        public void Finish() => Finishing.TrySetResult(true);
        public void Cancel()
        {
            Cancelling.TrySetResult(true);
            Complete("迟到的终稿");
        }
        public void Dispose()
        {
            Releasing.TrySetResult(true);
            if (!AllowRelease.Task.Wait(TimeoutMs))
                throw new TimeoutException("模拟设备释放超时");
            Disposed.TrySetResult(true);
        }
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr window, out uint mask);
}
