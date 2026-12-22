using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Loopback = RealtimeChecks.Loopback;
using Peer = RealtimeChecks.Peer;

static partial class LivePanelChecks
{
    const int WaitMs = 6000;
    const string SampleButton = "夹具按钮";
    const string OtherButton = "另一窗口的夹具按钮";
    const string SampleValue = "fixture-private-edit-value";
    static int assertions;

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            Require(args.Length == 0 && OnPrivateDesktop(), "请用 PrivateRun 在隔离桌面运行 WPF 测试。");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            int failures = 0;
            try
            {
                foreach (var check in new (string Name, Action<Fixture> Run)[]
                {
                    ("默认拒绝、字段更改和取消", Denial),
                    ("授权期间收起、关闭与最小化", PendingVisibility),
                    ("选窗变更后立即撤销并恢复", TargetChange),
                    ("文字范围、回复、用量和转回核对", TextAndReview),
                    ("仅引导文字连接，定位与隔离桌面标记", GuidedCallout),
                    ("布局变化和同名替换使建议失效", StaleCallout),
                    ("等待前台期间切窗撤销标记", RevokeCallout),
                    ("合成语音建议在切回目标时保留引导", AudioCallout),
                    ("画面单独授权与采集范围", PictureScope),
                    ("核对途中关闭与迟到同意", CloseDuringReview),
                    ("选定目标关闭后回收空闲连接", TargetClosed),
                    ("握手期间停止与重新授权", StopDuringConnect),
                    ("合成收音、浮窗失活和停止回收", AudioLifecycle),
                })
                {
                    try
                    {
                        using (var fixture = new Fixture())
                        {
                            check.Run(fixture);
                            Require(!Directory.Exists(fixture.StoreDirectory), "实时协作不应写入设置。");
                        }
                        Console.WriteLine("通过 " + check.Name);
                    }
                    catch (Exception e)
                    {
                        failures++;
                        Console.Error.WriteLine("失败 " + check.Name + " · " + e.Message);
                    }
                }
            }
            finally { app.Shutdown(); }
            Console.WriteLine("LivePanelChecks · {0} 项断言，{1} 组失败。", assertions, failures);
            return failures == 0 ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    static void Denial(Fixture f)
    {
        var sheet = f.Open();
        Require(f.Panel.W.IsVisible && f.Panel.LiveFixtureWindow.IsVisible && f.Accept.ActualHeight > 0,
            "主窗、浮窗及授权按钮已完成 WPF 布局。");
        Require(!sheet.Image.IsEnabled && sheet.Image.IsChecked == false && sheet.Audio.IsChecked == false &&
            sheet.Agree.IsChecked == false && !f.Accept.IsEnabled, "默认关闭画面、语音和确认。");
        DispatchClick(f.Accept);
        Require(f.Panel.LiveFixtureInSheet && !f.Panel.LiveFixtureConnecting, "未核对时提交不应创建连接。");
        sheet.Agree.IsChecked = true;
        sheet.Model.Text = "fixture-changed";
        Require(!f.Accept.IsEnabled, "更换模型使本次核对失效。");
        sheet.Model.Text = "fixture";
        sheet.Agree.IsChecked = true;
        sheet.Budget.Text = "511";
        Require(!f.Accept.IsEnabled, "更改用量阈值需要重新核对。");
        sheet.Agree.IsChecked = true;
        Click(f.Accept);
        Require(f.Panel.LiveFixtureInSheet && f.SheetBody.Children.OfType<TextBlock>().Any(t => t.Text.Contains("512 到")),
            "无效阈值留在授权页并提示。");
        sheet.Budget.Text = "512";
        sheet.Agree.IsChecked = true;
        sheet.Audio.IsChecked = true;
        Require(!f.Accept.IsEnabled, "更改语音授权使本次核对失效。");
        sheet.Agree.IsChecked = true;
        sheet.Key.Password = "fixture-fake-only";
        Require(!f.Accept.IsEnabled, "更改密钥使本次核对失效。");
        sheet.Agree.IsChecked = true;
        sheet.Server.Text = f.Service.Url + "?fixture=1";
        Require(sheet.Key.Password.Length == 0 && !f.Accept.IsEnabled, "更换服务后清空专用密钥和核对。");
        sheet.Agree.IsChecked = true;
        Click(f.Accept);
        Require(f.Panel.LiveFixtureInSheet && !f.Panel.LiveFixtureConnecting, "拒绝带查询参数的地址。");
        sheet.Server.Text = f.Service.Url;
        sheet.Model.Text = "fixture model with spaces";
        sheet.Agree.IsChecked = true;
        Click(f.Accept);
        Require(f.Panel.LiveFixtureInSheet && !f.Panel.LiveFixtureConnecting, "模型格式无效时不尝试握手。");
        sheet.Key.Password = "fixture-discarded";
        Click(f.Decline);
        Require(!f.Panel.LiveFixtureInSheet && sheet.Key.Password.Length == 0, "取消清空本次密钥。");
        NoConnection(f);
        sheet = f.Open();
        Require(sheet.Audio.IsChecked == false && sheet.Agree.IsChecked == false && sheet.Key.Password.Length == 0,
            "重新授权从空白权限开始。");
        Click(f.Decline);
    }

    static void PendingVisibility(Fixture f)
    {
        var sheet = f.Open();
        sheet.Key.Password = "fixture-discarded";
        sheet.Agree.IsChecked = true;
        var oldSubmit = f.Panel.LiveFixtureSubmit;
        Click(f.CompanionButton("HideCompanion"));
        Require(!f.Panel.LiveFixtureInSheet && sheet.Key.Password.Length == 0, "收起浮窗应立即撤销待授权页。");
        f.ShowCompanion();
        oldSubmit();
        NoConnection(f);

        sheet = f.Open();
        sheet.Agree.IsChecked = true;
        f.Panel.LiveFixtureWindow.Close();
        Require(!f.Panel.LiveFixtureInSheet, "关闭浮窗应立即撤销待授权页。");
        f.ShowCompanion();
        sheet = f.Open();
        sheet.Agree.IsChecked = true;
        f.Panel.W.WindowState = WindowState.Minimized;
        Wait(() => !f.Panel.LiveFixtureInSheet, "主面板最小化应撤销待授权页。");
        f.Panel.W.WindowState = WindowState.Normal;
        NoConnection(f);
    }

    static void TargetChange(Fixture f)
    {
        f.Open().Agree.IsChecked = true;
        f.Panel.LiveFixtureSelect(f.Targets.Second);
        Require(!f.Panel.LiveFixtureInSheet, "更换窗口应撤销待授权页。");
        f.Panel.LiveFixtureSelect(f.Targets.First);
        NoConnection(f);
        using (var peer = f.Connect())
        {
            var scope = f.Panel.LiveFixtureScope;
            var channel = f.Panel.LiveFixtureSession;
            f.Panel.LiveFixtureSelect(f.Targets.Second);
            Require(!scope.Active && !f.Panel.LiveFixtureConnecting && !f.Panel.LiveFixtureBusy,
                "切窗立即撤销原授权并解除工作状态。");
            Wait(() => channel.Completion.IsCompleted, "切窗释放旧会话。");
            f.AssertIdle();
        }
        using (var peer = f.Connect())
            Require(ReferenceEquals(f.Panel.LiveFixtureScope.Target, f.Targets.Second), "第二个窗口单独授权。");
    }

    static void TextAndReview(Fixture f)
    {
        f.Panel.Get<CheckBox>("Picture").IsChecked = true;
        var sheet = f.Open();
        Require(sheet.Image.IsEnabled && sheet.Image.IsChecked == false, "主面板画面开关不等于实时授权。");
        sheet.Agree.IsChecked = true;
        sheet.Image.IsChecked = true;
        Require(!f.Accept.IsEnabled, "改变画面授权需重新核对。");
        sheet.Image.IsChecked = false;
        using (var peer = f.Connect(sheet))
        {
            var scope = f.Panel.LiveFixtureScope;
            Require(!scope.Picture && !scope.Ocr && !scope.Points, "只批准控件范围，不授予画面或坐标。");
            Require(!f.CompanionButton("TalkMic").IsEnabled && f.CompanionButton("TalkStop").IsEnabled &&
                (string)f.Panel.Get<Button>("Stop").Content == "停止实时协作", "实时停止开启，语音保持禁用。");
            PumpFor(160);
            Require(!peer.HasBytes, "连接成功后没有自动观察或语音帧。");
            f.Panel.LiveFixturePhrase.Text = "保留草稿";
            Click(f.CompanionButton("HoldLive"));
            Require(!f.CompanionButton("TalkAction").IsEnabled && f.Panel.LiveFixturePhrase.Text == "保留草稿", "手动暂停保留输入。");
            Click(f.CompanionButton("HoldLive"));
            Require(f.CompanionButton("TalkAction").IsEnabled && !peer.HasBytes, "恢复不会自行发送。");

            RequestSuggestion(f, peer, "检查一次后取消", "first_review", 270);
            Wait(() => f.Panel.LiveFixtureUsage.Text.Contains("已过半") && f.Panel.LiveFixtureUsage.Text.Contains("1 轮"),
                "用量显示首轮和半额提示。");
            Click(f.CompanionButton("ShowLiveCallout"));
            Wait(() => f.Panel.LiveFixtureMarker?.name == SampleButton, "用量暂停仍可核对已收到的位置。");
            Require(!f.Panel.LiveFixtureInSheet && f.Targets.Clicks == 0 && !peer.HasBytes,
                "定位不打开操作确认、不执行、不上传。");
            Click(f.CompanionButton("TalkReview"));
            Wait(f.ReviewVisible, "核对在主窗显示。");
            Require(!f.Panel.LiveFixtureWindow.Topmost && f.Targets.Clicks == 0,
                "转回主窗核对时浮窗让出置顶，夹具按钮未执行。");
            Require((string)f.Decline.Content == "拒绝本次操作", "取消按当前建议范围标注。");
            Click(f.Decline);
            Wait(() => !f.Panel.LiveFixtureInSheet && !f.Panel.LiveFixtureReviewing && !f.CompanionButton("TalkReview").IsEnabled,
                "撤回核对后过期建议不可再次核对。");
            Require(f.Panel.LiveFixtureWindow.Topmost && f.Targets.Clicks == 0, "拒绝后还原浮窗，无操作送达。");

            Require(!f.CompanionButton("TalkAction").IsEnabled && !f.CompanionButton("TalkMic").IsEnabled &&
                f.CompanionButton("HoldLive").Content.ToString().Contains("继续"), "达到一半后新请求暂停。");
            Click(f.CompanionButton("HoldLive"));
            Wait(() => f.CompanionButton("TalkAction").IsEnabled, "手动续用后开放新指令。");
            RequestSuggestion(f, peer, "检查一次后允许", "second_review", 270);
            Click(f.CompanionButton("TalkReview"));
            Wait(f.ReviewVisible, "当前建议需单独再次核对。");
            Click(f.Accept);
            Wait(() => f.Targets.Clicks == 1 && f.Panel.Get<TextBlock>("State").Text.Contains("读回"),
                "显式确认只点击一次并显示读回结果。");
            Wait(() => f.Panel.LiveFixtureUsage.Text.Contains("已达到用量阈值"), "达到用量阈值更新指示。");
            var channel = f.Panel.LiveFixtureSession;
            Click(f.CompanionButton("TalkStop"));
            f.AssertIdle();
            Wait(() => channel.Completion.IsCompleted, "停止释放已连接的实时会话。");
            AssertPeerClosed(peer);
        }
    }

    static void CloseDuringReview(Fixture f)
    {
        Action oldSubmit;
        using (var peer = f.Connect())
        {
            RequestSuggestion(f, peer, "检查关闭后的确认", "closed_review", 20);
            Click(f.CompanionButton("TalkReview"));
            Wait(f.ReviewVisible, "执行授权确认页可见。");
            oldSubmit = f.Panel.LiveFixtureSubmit;
            var prior = f.Panel.LiveFixtureSession;
            f.Panel.LiveFixtureWindow.Close();
            Require(!f.Panel.LiveFixtureConnecting && !f.Panel.LiveFixtureInSheet && !f.Panel.LiveFixtureBusy,
                "关闭浮窗撤销正在核对的操作及连接。");
            Wait(() => prior.Completion.IsCompleted, "关闭核对释放会话。");
            AssertPeerClosed(peer);
            Require(f.Targets.Clicks == 0, "迟到确认没有执行原窗口操作。");
            f.ShowCompanion();
        }
        var sheet = f.Open();
        oldSubmit();
        Require(f.Panel.LiveFixtureInSheet && f.Panel.Get<TextBlock>("SheetTitle").Text == "实时协作" &&
            !f.Accept.IsEnabled, "旧核对的迟到同意无法关闭或通过新的授权页。");
        using (var peer = f.Connect(sheet))
        {
            Require(!f.CompanionButton("TalkReview").IsEnabled && f.Panel.LiveFixtureReply.Text.Length == 0,
                "重新授权后没有旧建议或回复。");
            RequestSuggestion(f, peer, "检查尚未进入核对页时停止", "queued_review", 20);
            Click(f.CompanionButton("TalkReview"));
            Click(f.CompanionButton("TalkStop"));
            PumpFor(160);
            f.AssertIdle();
            Require(f.Targets.Clicks == 0, "停止后队列中迟到的核对不会弹出或执行。");
        }
    }

    static void PictureScope(Fixture f)
    {
        var picture = f.Panel.Get<CheckBox>("Picture");
        picture.IsChecked = true;
        f.Panel.Get<CheckBox>("Ocr").IsChecked = true;
        f.Panel.Get<CheckBox>("Points").IsChecked = true;
        var sheet = f.Open();
        Require(!sheet.Follow.IsEnabled && !sheet.VoiceImage.IsEnabled, "未授权窗口画面前不可扩大范围。");
        sheet.Image.IsChecked = true;
        Require(sheet.Follow.IsEnabled && !sheet.VoiceImage.IsEnabled, "未授权收音不能启用语音带图。");
        sheet.Agree.IsChecked = true;
        sheet.Follow.IsChecked = true;
        Require(!f.Accept.IsEnabled, "画面跟随改变后需重新核对。");
        sheet.Audio.IsChecked = true;
        sheet.Agree.IsChecked = true;
        sheet.VoiceImage.IsChecked = true;
        Require(sheet.VoiceImage.IsEnabled && !f.Accept.IsEnabled, "语音带图改变后需重新核对。");
        sheet.Audio.IsChecked = false;
        Require(sheet.VoiceImage.IsChecked == false && !sheet.VoiceImage.IsEnabled, "撤销收音同时撤销语音带图。");
        picture.IsChecked = false;
        f.Authorize(sheet);
        Require(f.Panel.LiveFixtureInSheet && !f.Panel.LiveFixtureConnecting, "主面板撤销画面能力后需重新核对。");
        picture.IsChecked = true;
        using (var peer = f.Connect(sheet))
        {
            var scope = f.Panel.LiveFixtureScope;
            Require(scope.Picture && !scope.Ocr && !scope.Points && ReferenceEquals(scope.Target, f.Targets.First),
                "允许画面时仍只授予当前窗口，且没有 OCR 或坐标权限。");
            Wait(() => f.Panel.LiveFixtureUsage.Text.Contains("附画面"), "状态栏显示已批准画面。");
            Wait(() => f.CompanionButton("FollowLive").IsEnabled && f.Panel.LiveFixtureSession.Read().PictureFollow.Enabled, "单独许可的画面跟随已开启。");
            Click(f.CompanionButton("FollowLive"));
            Require(!f.Panel.LiveFixtureSession.Read().PictureFollow.Enabled, "手动关闭跟随。");
            Click(f.CompanionButton("FollowLive"));
            Require(f.Panel.LiveFixtureSession.Read().PictureFollow.Enabled && !peer.HasBytes, "恢复等待，空闲不发图。");
            f.Panel.LiveFixturePhrase.Text = "查看选定夹具画面";
            Click(f.CompanionButton("TalkAction"));
            var request = Take(Task.Run(() => peer.Next("response.create")), "回环收到单窗观察。");
            var content = RequestContent(request);
            if (content.Length == 1)
            {
                Require(scope.Last != null && scope.Last.View.target == f.Targets.First, "不可捕获时退回选定窗口的控件。");
                Console.WriteLine("隔离桌面的标准单窗采集未产出可分享画面，此轮只传控件。");
            }
            else
            {
                const string prefix = "data:image/jpeg;base64,";
                var data = (string)((Dictionary<string, object>)content[1])["image_url"];
                Require(content.Length == 2 && data.StartsWith(prefix, StringComparison.Ordinal), "每轮最多附一张 JPEG。");
                using (var stream = new MemoryStream(Convert.FromBase64String(data.Substring(prefix.Length))))
                {
                    var frame = new JpegBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Single();
                    Require(frame.PixelWidth > 0 && frame.PixelHeight > 0 && frame.PixelWidth <= 1280 && frame.PixelHeight <= 1280,
                        "回环收到尺寸受限的可解码 JPEG。");
                }
            }
            var original = scope.Last;
            var before = f.Panel.LiveFixtureSession.Read().Requests;
            f.Panel.LiveFixturePhrase.Text = "   ";
            var extra = f.CompanionButton("TalkGuide");
            Require(!extra.IsEnabled && f.CompanionButton("RefreshLive").IsEnabled, "空白补充说明禁用，可单独选择补充画面。");
            DispatchClick(extra);
            PumpFor(200);
            Require(ReferenceEquals(scope.Last, original) && !peer.HasBytes && before == f.Panel.LiveFixtureSession.Read().Requests,
                "空白补充不会取消建议、重读或发图。");
            f.Panel.LiveFixturePhrase.Text = "只解释这个按钮";
            Require(extra.IsEnabled && extra.ToolTip.ToString().Contains("查看选定夹具画面"), "有文字后可补充，并能核实原指令。");
            Click(f.CompanionButton("HideCompanion"));
            Require(!f.Panel.LiveFixtureConnecting && !scope.Active, "收起已连接的浮窗即撤销画面授权。");
            f.ShowCompanion();
        }
        sheet = f.Open();
        Require(sheet.Image.IsChecked == false && sheet.Agree.IsChecked == false, "下次连接需重新授权画面。");
        Click(f.Decline);
    }

    static void StopDuringConnect(Fixture f)
    {
        f.Authorize(f.Open());
        using (var oldPeer = f.TakePeer())
        {
            var configuration = StartHandshake(oldPeer);
            var scope = f.Panel.LiveFixtureScope;
            Require(f.Panel.LiveFixtureConnecting && f.Panel.LiveFixtureSession == null &&
                f.Panel.LiveFixtureUsage.Text.Contains("等待"), "握手未确认时显示连接中。");
            Click(f.CompanionButton("TalkStop"));
            f.AssertIdle();
            Require(!scope.Active, "连接中停止也撤销窗口授权。");
            using (var peer = f.Connect())
            {
                var current = f.Panel.LiveFixtureSession;
                try
                {
                    FinishHandshake(oldPeer, configuration);
                }
                catch (IOException) { }
                AssertPeerClosed(oldPeer);
                Require(ReferenceEquals(current, f.Panel.LiveFixtureSession) && f.Panel.LiveFixtureBusy,
                    "迟到握手不会清除或替换新连接。");
                f.Panel.W.WindowState = WindowState.Minimized;
                Wait(() => !f.Panel.LiveFixtureConnecting, "活动中的主面板最小化断开连接。");
                Wait(() => current.Completion.IsCompleted, "最小化释放连接资源。");
                f.Panel.W.WindowState = WindowState.Normal;
                f.AssertIdle();
            }
        }
    }

    static void TargetClosed(Fixture f)
    {
        using (var peer = f.Connect())
        {
            var channel = f.Panel.LiveFixtureSession;
            var scope = f.Panel.LiveFixtureScope;
            f.Targets.CloseFirst();
            Wait(() => !scope.Active && !f.Panel.LiveFixtureConnecting, "关闭目标窗应回收空闲会话。");
            f.AssertIdle();
            AssertPeerClosed(peer);
            Wait(() => channel.Completion.IsCompleted, "目标关闭后释放完整会话。");
            Require(f.Panel.Get<TextBlock>("State").Text.Contains("选定窗口已关闭"), "显示目标失效状态。");
        }
        f.Panel.LiveFixtureSelect(f.Targets.Second);
        using (var peer = f.Connect())
            Require(ReferenceEquals(f.Panel.LiveFixtureScope.Target, f.Targets.Second), "目标关闭后仍可另选窗口重新授权。");
    }

    static void AudioLifecycle(Fixture f)
    {
        var sheet = f.Open();
        sheet.Audio.IsChecked = true;
        using (var peer = f.Connect(sheet))
        {
            var window = f.Panel.LiveFixtureWindow;
            SetFixtureActivation(window, false);
            Click(f.CompanionButton("TalkMic"));
            PumpFor(160);
            Require(f.AudioInput == null && !peer.HasBytes, "浮窗未激活时不收音，连接时也不自动收音。");

            SetFixtureActivation(window, true);
            Click(f.CompanionButton("TalkMic"));
            Wait(() => f.AudioInput != null && f.Panel.LiveFixtureUsage.Text.Contains("录音 ") &&
                (string)f.CompanionButton("TalkMic").Content == "停止收音", "手动开启合成输入和录音指示。");
            var first = f.AudioInput;
            SetFixtureActivation(window, false);
            Wait(() => first.Released && !f.Panel.LiveFixtureUsage.Text.Contains("录音 ") &&
                (string)f.CompanionButton("TalkMic").Content == "语音直传", "浮窗失活停止采集并更新录音提示。");
            Require(f.Panel.LiveFixtureSession != null && !peer.HasBytes, "失活保留文字连接，低于起音门限的样本不上传。");

            SetFixtureActivation(window, true);
            Click(f.CompanionButton("TalkMic"));
            Wait(() => f.AudioInput != first && f.Panel.LiveFixtureMicHeld, "再次手动开启合成输入。");
            var second = f.AudioInput;
            second.HoldRelease = true;
            var channel = f.Panel.LiveFixtureSession;
            try
            {
                Click(f.CompanionButton("TalkStop"));
                f.AssertIdle();
                Wait(() => second.Releasing, "停止发出输入回收请求。");
                Require(f.Panel.LiveFixtureMicHeld && !channel.Completion.IsCompleted, "采集释放前保留全局麦克风占用。");
            }
            finally { second.HoldRelease = false; }
            Wait(() => second.Released && channel.Completion.IsCompleted && !f.Panel.LiveFixtureMicHeld,
                "停止最终释放合成输入、会话和麦克风占用。");
            AssertPeerClosed(peer);
        }
        sheet = f.Open();
        Require(sheet.Audio.IsChecked == false && sheet.Agree.IsChecked == false, "下次连接需重新授权语音。");
        Click(f.Decline);
    }

    // 只发给本测试在隔离桌面创建的 HWND，触发 WPF 窗口生命周期事件。
    static void SetFixtureActivation(Window window, bool active)
    {
        SendMessage(new WindowInteropHelper(window).Handle, 0x0006, new IntPtr(active ? 1 : 0), IntPtr.Zero);
        Require(window.IsActive == active, "WPF 浮窗激活状态已更新。");
    }

    static void RequestSuggestion(Fixture f, Peer peer, string text, string id, int tokens, bool guided = false)
    {
        f.Panel.LiveFixturePhrase.Text = text;
        Click(f.CompanionButton("TalkAction"));
        Dictionary<string, object> request;
        try
        {
            request = Take(Task.Run(() => peer.Next("response.create")), "收到夹具请求。");
        }
        catch (IOException e)
        {
            throw new InvalidOperationException(id + " 未收到请求 · " + f.Panel.Get<TextBlock>("State").Text, e);
        }
        var content = RequestContent(request);
        Require(content.Length == 1, "默认请求只有文字内容。");
        var payload = (Dictionary<string, object>)Json.Codec().DeserializeObject((string)((Dictionary<string, object>)content[0])["text"]);
        var controls = ((object[])payload["controls"]).Cast<Dictionary<string, object>>().ToArray();
        var button = controls.Single(c => Equals(c["label"], SampleButton));
        var direction = (string)payload["direction"];
        Require((guided ? direction.StartsWith("本轮仅引导") && direction.EndsWith(text) : direction == text) && controls.Length <= 48 &&
            !Json.Dump(payload).Contains(SampleValue) && !Json.Dump(payload).Contains(OtherButton),
            "只传本轮指令和选定窗口的可用控件名称，不传编辑框内容或其他窗口。");
        peer.Created(request, id);
        peer.Delta(id, "收到夹具指令。");
        Wait(() => f.Panel.LiveFixtureReply.Text.Contains("收到夹具指令。"), "浮窗流式显示文字。");
        peer.Done(request, id, new object[]
        {
            new { type = "message", role = "assistant", id = "text_item", content = new[] { new { type = "output_text", text = "收到夹具指令。" } } },
            new { type = "function_call", name = "propose_step", id = "call", arguments = Json.Dump(new
                { token = (string)payload["token"], op = "press", id = (int)button["id"], text = "" }) }
        }, input: tokens);
        Wait(() => f.CompanionButton("ShowLiveCallout").IsEnabled &&
            (guided ? f.Panel.LiveFixtureReply.Text.Contains("建议位置") :
                f.CompanionButton("TalkReview").IsEnabled && f.Panel.LiveFixtureReply.Text.Contains("待核对")),
            "完成流式回复后显示当前轮次的可用建议。");
    }

    static void AssertPeerClosed(Peer peer)
    {
        var read = Task.Run(() =>
        {
            try
            {
                peer.Next(null);
                return false;
            }
            catch (EndOfStreamException) { return true; }
            catch (IOException e) when (e.InnerException is SocketException socket &&
                (socket.SocketErrorCode == SocketError.ConnectionReset || socket.SocketErrorCode == SocketError.ConnectionAborted))
            {
                return true;
            }
        });
        Require(Take(read, "回环服务应看到客户端断开。"), "回环服务收到 TCP 结束。");
    }

    static Dictionary<string, object> StartHandshake(Peer peer) => Take(Task.Run(() =>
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
        return Map(peer.Next("session.update"), "session");
    }), "回环服务收到会话配置。");

    static void FinishHandshake(Peer peer, Dictionary<string, object> session) => peer.Send(new { type = "session.updated", session });
    static Dictionary<string, object> Map(Dictionary<string, object> value, string key) => (Dictionary<string, object>)value[key];
    static object[] RequestContent(Dictionary<string, object> request) =>
        (object[])((Dictionary<string, object>)((object[])Map(request, "response")["input"]).Single())["content"];

    static void NoConnection(Fixture f)
    {
        PumpFor(160);
        Require(f.ConnectAttempts == 0 && !f.Service.Pending && !f.Panel.LiveFixtureConnecting, "未授权不能连接到回环服务。");
    }

    static void DispatchClick(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Click(Button button)
    {
        Require(button.IsVisible && button.IsEnabled, "按钮可用 · " + button.Content);
        DispatchClick(button);
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
        assertions++;
    }

    static T Take<T>(Task<T> task, string message)
    {
        Wait(() => task.IsCompleted, message);
        return task.GetAwaiter().GetResult();
    }

    static void PumpFor(int ms)
    {
        var watch = Stopwatch.StartNew();
        Wait(() => watch.ElapsedMilliseconds >= ms, "等待 WPF 消息循环。");
    }

    static void Wait(Func<bool> predicate, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate() && watch.ElapsedMilliseconds < WaitMs)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(12) };
            timer.Tick += (_, __) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        Require(predicate(), message);
    }

    sealed class Sheet
    {
        public readonly TextBox Server, Model, Budget;
        public readonly PasswordBox Key;
        public readonly CheckBox Image, Audio, VoiceImage, Follow, Agree;

        public Sheet(StackPanel body)
        {
            TextBox Field(string name) => body.Children.OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == name);
            CheckBox Flag(string start) => body.Children.OfType<CheckBox>().Single(box => ((string)box.Content).StartsWith(start));
            Server = Field("服务地址");
            Model = Field("实时模型");
            Budget = Field("本次用量阈值，单位 token");
            Key = body.Children.OfType<PasswordBox>().Single();
            Image = Flag("文字轮次附带");
            Audio = Flag("允许在本次连接");
            VoiceImage = Flag("语音直传时");
            Follow = Flag("画面跟随");
            Agree = Flag("我已核对");
        }
    }

    sealed class Fixture : IDisposable
    {
        public readonly Loopback Service = new Loopback();
        public readonly TargetWindows Targets = new TargetWindows();
        public readonly PanelUI Panel;
        public readonly string StoreDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "live-panel-store-" + Guid.NewGuid().ToString("N"));
        public volatile QuietInput AudioInput;
        public int ConnectAttempts;
        public Button Accept => Panel.Get<Button>("Accept");
        public Button Decline => Panel.Get<Button>("Decline");
        public StackPanel SheetBody => Panel.Get<StackPanel>("SheetBody");

        public Fixture()
        {
            Panel = new PanelUI(false, new LocalStore(StoreDirectory), deferEnumeration: true,
                windows: () => new List<Target> { Targets.First, Targets.Second });
            Panel.LiveFixtureSetup(Service.Url, Targets.First, Targets.Second);
            Panel.ConnectLive = ConnectFixture;
            var window = Panel.W;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -12000;
            window.Top = -12000;
            window.Show();
            ShowCompanion();
        }

        Task<LiveSession> ConnectFixture(RealtimeLink.Options options, Session scope, bool pictures, CancellationToken token,
            bool guided)
        {
            ConnectAttempts++;
            Require(options.Endpoint == Service.Url && options.Model == "fixture" && string.IsNullOrEmpty(options.BearerKey),
                "夹具只连接自建的无凭据回环服务。");
            if (!options.EnablePcm16Input)
                return LiveSession.ConnectAsync(options, scope, true, pictures, token, guided);
            return LiveSession.ConnectAsync(options, new AudioWindow(scope), true, pictures, token,
                stop => AudioInput = new QuietInput(stop), TimeSpan.FromMinutes(2), guided);
        }

        public void ShowCompanion() => Click(Panel.Get<Button>("Companion"));
        public Button CompanionButton(string name) => LogicalTreeHelper.FindLogicalNode(Panel.LiveFixtureWindow, name) as Button;

        public Sheet Open()
        {
            Click(CompanionButton("Live"));
            Panel.W.UpdateLayout();
            Require(Panel.LiveFixtureInSheet && Panel.Get<TextBlock>("SheetTitle").Text == "实时协作", "浮窗打开实时授权页。");
            return new Sheet(SheetBody);
        }

        public void Authorize(Sheet sheet)
        {
            sheet.Budget.Text = "512";
            sheet.Agree.IsChecked = true;
            Click(Accept);
        }

        public Peer TakePeer() => Take(Task.Run(Service.Accept), "实时授权后连接回环服务。");

        public Peer Connect(Sheet sheet = null)
        {
            Authorize(sheet ?? Open());
            var peer = TakePeer();
            try
            {
                var config = StartHandshake(peer);
                Require(config.ContainsKey("audio") == (sheet?.Audio.IsChecked == true), "音频配置与本次授权一致。");
                FinishHandshake(peer, config);
                Wait(() => Panel.LiveFixtureSession != null && CompanionButton("TalkAction").IsEnabled || !Panel.LiveFixtureConnecting,
                    "实时连接就绪。");
                Require(Panel.LiveFixtureSession != null, "连接未就绪 · " + Panel.Get<TextBlock>("State").Text);
                return peer;
            }
            catch { peer.Dispose(); throw; }
        }

        public bool ReviewVisible() => Panel.LiveFixtureInSheet && Panel.Get<TextBlock>("SheetTitle").Text == "确认实时控件操作";

        public void AssertIdle()
        {
            Require(!Panel.LiveFixtureBusy && !Panel.LiveFixtureConnecting && !Panel.LiveFixtureInSheet &&
                Panel.LiveFixtureScope == null && Panel.LiveFixtureReply.Text.Length == 0 &&
                Panel.LiveFixtureUsage.Text.Length == 0 && !Panel.LiveFixtureUsage.IsVisible &&
                (string)CompanionButton("Live").Content == "实时连接" && !CompanionButton("TalkStop").IsEnabled,
                "停止后撤销授权、清空实时指示并恢复入口。");
        }

        public void Dispose()
        {
            var prior = Panel.LiveFixtureSession;
            try
            {
                Panel.W.Close();
                if (prior != null)
                    Wait(() => prior.Completion.IsCompleted, "关闭主窗释放会话。");
            }
            finally
            {
                Service.Dispose();
                Targets.Dispose();
            }
        }
    }

    sealed class AudioWindow : LiveSession.IWindow, LiveSession.ICalloutWindow
    {
        readonly Session scope;
        public AudioWindow(Session scope)
        {
            this.scope = scope;
        }
        public Target Target => scope.Target;
        public bool Strict => scope.Strict;
        public bool Picture => scope.Picture;
        public CancellationToken Token => scope.Token;
        public Frame Last => scope.Last;
        public string StopWarning => scope.StopWarning;
        public bool IsValid() => scope.IsValid();
        public Task<Frame> Observe(bool picture, CancellationToken token) => scope.Read(picture, false, token, false);
        public Task<Frame> ReadGuideControls(CancellationToken token) => scope.ReadGuideControls(token);
        public Task<Frame> Act(Frame expected, Step step, Func<Review, Task<bool>> ask, CancellationToken token) =>
            scope.Act(expected, step, null, false, ask, token, false, false);
    }

    sealed class QuietInput : LiveMicrophone.IInput
    {
        readonly WaitHandle stop;
        public volatile bool HoldRelease, Releasing, Released;
        public int LoudFrames;

        public QuietInput(WaitHandle stop)
        {
            this.stop = stop;
        }
        public void Start()
        {
        }

        public int Read(byte[] frame)
        {
            if (stop.WaitOne(20))
                return 0;
            int sample = Volatile.Read(ref LoudFrames) > 0 && Interlocked.Decrement(ref LoudFrames) >= 0 ? 3600 : 120;
            for (int i = 0; i < frame.Length; i += 2)
            {
                frame[i] = (byte)sample;
                frame[i + 1] = (byte)(sample >> 8);
            }
            return frame.Length;
        }

        public void Dispose()
        {
            Releasing = true;
            if (!SpinWait.SpinUntil(() => !HoldRelease, WaitMs))
                throw new TimeoutException("等待合成输入夹具释放。");
            Released = true;
        }
    }

    sealed class TargetWindows : IDisposable
    {
        readonly Thread thread;
        readonly Forms.Form first;
        Forms.Form second;
        readonly TaskCompletionSource<Forms.Form> ready = new TaskCompletionSource<Forms.Form>(TaskCreationOptions.RunContinuationsAsynchronously);
        int clicks;
        public int Clicks => Volatile.Read(ref clicks);
        public Target First, Second;

        public TargetWindows()
        {
            thread = new Thread(Run) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            first = Take(ready.Task, "建立隔离的目标窗口夹具。");
        }

        void Run()
        {
            try
            {
                using (var a = Make("选定窗口夹具", SampleButton))
                using (var b = Make("另一窗口夹具", OtherButton))
                {
                    a.Controls.OfType<Forms.Button>().Single().Click += (_, __) => Interlocked.Increment(ref clicks);
                    a.Shown += (_, __) =>
                    {
                        b.Show();
                        second = b;
                        First = Describe(a);
                        Second = Describe(b);
                        ready.TrySetResult(a);
                    };
                    a.Show();
                    Forms.Application.Run();
                }
            }
            catch (Exception e) { ready.TrySetException(e); }
        }

        static Forms.Form Make(string title, string label)
        {
            var form = new PrivateForm { Text = title, Width = 290, Height = 175, ShowInTaskbar = false };
            form.Controls.Add(new Forms.Button { Left = 24, Top = 25, Width = 170, Text = label });
            form.Controls.Add(new Forms.TextBox { Left = 24, Top = 60, Width = 220, Text = SampleValue });
            return form;
        }

        static Target Describe(Forms.Form form)
        {
            using (var process = Process.GetCurrentProcess())
                return new Target { H = form.Handle, Pid = process.Id, Start = process.StartTime.ToUniversalTime().Ticks, Title = form.Text, Exe = "实时测试" };
        }

        sealed class PrivateForm : Forms.Form
        {
            protected override bool ShowWithoutActivation => true;
        }

        public void CloseFirst() => first.BeginInvoke(new Action(first.Close));

        public void ArrangeCalloutFixture() => first.Invoke(new Action(() =>
        {
            first.Location = new System.Drawing.Point(42, 50);
            second.Location = new System.Drawing.Point(370, 50);
        }));

        public void MoveCalloutControl() => first.Invoke(new Action(() =>
            first.Controls.OfType<Forms.Button>().Single().Left += 12));

        public void ReplaceCalloutControl() => first.Invoke(new Action(() =>
        {
            var original = first.Controls.OfType<Forms.Button>().Single();
            var replacement = new Forms.Button { Bounds = original.Bounds, Text = original.Text };
            first.Controls.Add(replacement);
            first.Controls.SetChildIndex(replacement, first.Controls.GetChildIndex(original));
            _ = replacement.Handle;
            replacement.Click += (_, __) => Interlocked.Increment(ref clicks);
            original.Dispose();
        }));

        public void Dispose()
        {
            second.BeginInvoke(new Action(Forms.Application.ExitThread));
            Require(thread.Join(WaitMs), "隔离窗口夹具已退出。");
        }
    }

    static bool OnPrivateDesktop()
    {
        var name = new StringBuilder(128);
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop != IntPtr.Zero && GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal);
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
}

sealed partial class PanelUI
{
    internal Window LiveFixtureWindow => companion;
    internal TextBox LiveFixturePhrase => phrase;
    internal TextBox LiveFixtureReply => reply;
    internal TextBlock LiveFixtureUsage => talkUsage;
    internal LiveSession LiveFixtureSession => live;
    internal Session LiveFixtureScope => task;
    internal bool LiveFixtureBusy => working;
    internal bool LiveFixtureInSheet => InSheet;
    internal bool LiveFixtureConnecting => liveCancel != null;
    internal bool LiveFixtureReviewing => liveReviewing;
    internal bool LiveFixtureMicHeld => recording == this;
    internal Action LiveFixtureSubmit => submit;

    internal void LiveFixtureSetup(string endpoint, Target first, Target second)
    {
        liveEndpoint = endpoint;
        liveModel = "fixture";
        picker.ItemsSource = new[] { first, second };
        picker.SelectedItem = first;
        C("Picture").IsChecked = false;
        C("Strict").IsChecked = true;
        R("Silent").IsChecked = true;
    }

    internal void LiveFixtureSelect(Target value) => picker.SelectedItem = value;
}
