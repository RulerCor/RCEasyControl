using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Drawing.Color;
using Follow = LiveSession.PictureFollowState;
using Loopback = RealtimeChecks.Loopback;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Peer = RealtimeChecks.Peer;
using Point = System.Drawing.Point;

static class LivePicturesChecks
{
    static readonly CancellationToken None = CancellationToken.None;
    const int WaitMs = 8000;
    const string JpegPrefix = "data:image/jpeg;base64,";
    const short SpeechSample = 0x1357;
    static readonly SortedSet<uint> SourceRoutes = new SortedSet<uint>();
    static int assertions;

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.SequenceEqual(new[] { "--fixture-input" }))
                return LivePicturesWindow.RunChild(true);
            if (args.SequenceEqual(new[] { "--fixture-private" }))
                return LivePicturesWindow.RunChild(false);
            bool input = args.SequenceEqual(new[] { "--input-desktop" });
            Check(input || args.SequenceEqual(new[] { "--private-desktop" }),
                "使用 --input-desktop 或经 PrivateRun 使用 --private-desktop");
            LivePicturesWindow.RequireDesktop(input);
            var clock = Stopwatch.StartNew();
            using (var foreground = new ForegroundGuard())
            {
                using (var window = new LivePicturesWindow(input))
                {
                    Authorization(window);
                    foreground.Verify();
                    TextPictures(window);
                    foreground.Verify();
                    VoicePictures(window);
                    foreground.Verify();
                    StopCancelAndRevoke(window);
                    window.Present("核对");
                }
                foreground.Verify();
            }
            Console.WriteLine("LivePicturesChecks 通过 {0} 项断言，耗时 {1} ms。捕获模式 {2}，原帧路由 {3}。",
                assertions, clock.ElapsedMilliseconds, GraphicsBridge.Name, string.Join(", ", SourceRoutes));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Authorization(LivePicturesWindow window)
    {
        using (var service = new Loopback())
        {
            var scope = NewScope(window, false);
            try
            {
                Reject<UnauthorizedAccessException>(() => Take(LiveSession.ConnectAsync(Options(service, false), scope, false, false, None)));
                Reject<UnauthorizedAccessException>(() => Take(LiveSession.ConnectAsync(Options(service, false), scope, true, true, None)));
                Check(scope.Last == null && !service.Pending, "缺少单窗或窗口画面授权时未建立连接或读取");
            }
            finally { scope.End(); }
        }
        using (var fixture = new Connection(window, sharePicture: false, pcm: true))
        {
            var live = fixture.Live;
            Reject<UnauthorizedAccessException>(() => live.StartPictureFollow(false));
            Reject<UnauthorizedAccessException>(() => live.StartPictureFollow(true));
            Reject<UnauthorizedAccessException>(() => live.StartMic(false, true));
            Reject<UnauthorizedAccessException>(() => live.StartMic(true, true));
            Check(!live.Read().PictureFollow.Available && !fixture.Input.Task.IsCompleted &&
                fixture.Scope.Last == null && !fixture.Peer.HasBytes, "缺少实时画面授权时拒绝跟随和语音附图");

            const string direction = "只核对控件摘要";
            long turn = Take(live.SendAsync(direction, None));
            var request = fixture.Peer.Next("response.create");
            Check(Contents(request).Length == 1 && fixture.Scope.Last.View.image == null,
                "实时会话未授权画面时只发送摘要且不捕图");
            AssertSummary(request, fixture.Scope.Last, direction);
            Complete(fixture, request, turn, "controls_only", "已核对夹具控件摘要。");
        }
        Console.WriteLine("授权与摘要通过，未授权路径没有捕图或附图。");
    }

    static void TextPictures(LivePicturesWindow window)
    {
        window.Present("初始");
        using (var fixture = new Connection(window))
        {
            var live = fixture.Live;
            Reject<UnauthorizedAccessException>(() => live.StartPictureFollow(false));
            const string direction = "查看夹具画面";
            long turn = Take(live.SendAsync(direction, None));
            Frame original = fixture.Scope.Last;
            AssertSource(original, LivePicturesWindow.BaseColor);
            var request = fixture.Peer.Next("response.create");
            var parts = Contents(request);
            Equal(2, parts.Length, "文字轮发送摘要和一张真实画面");
            AssertJpeg(parts[1], LivePicturesWindow.Width, LivePicturesWindow.BaseColor);
            AssertSummary(request, original, direction);
            Complete(fixture, request, turn, "text_picture", "已看到夹具按钮。", recommendButton: true);

            Reject<ArgumentException>(() => Take(live.SupplementAsync("   ", None)));
            Check(ReferenceEquals(original, fixture.Scope.Last) && !fixture.Peer.HasBytes, "空白补充未取图，未传输");
            turn = Take(live.RefreshPictureAsync(None));
            request = fixture.Peer.Next("response.create");
            Check(!ReferenceEquals(original, fixture.Scope.Last), "明确补图时重新读取");
            AssertSummary(request, fixture.Scope.Last, direction);
            AssertJpeg(Contents(request)[1], LivePicturesWindow.Width, LivePicturesWindow.BaseColor);
            Complete(fixture, request, turn, "explicit_picture", "已按明确请求更新画面。");

            window.Present("显示敏感标签");
            const string sensitiveDirection = "核对是否还有可用观察";
            turn = Take(live.SendAsync(sensitiveDirection, None));
            original = fixture.Scope.Last;
            AssertSource(original, LivePicturesWindow.BaseColor);
            Check(original.View.items.Any(i => i.name == LivePicturesWindow.SensitiveLabel ||
                i.nativeName == LivePicturesWindow.SensitiveLabel), "本地观察确实含合成敏感标签");
            request = fixture.Peer.Next("response.create");
            Equal(1, Contents(request).Length, "敏感控件出现时整张 JPEG 省略");
            AssertSummary(request, original, sensitiveDirection);
            Complete(fixture, request, turn, "sensitive_omitted", "已核对允许分享的控件。");
            Reject<InvalidOperationException>(() => Take(live.RefreshPictureAsync(None)));
            Check(live.Read().Requests == 3 && !fixture.Peer.HasBytes, "仅补图无法绕过敏感标签屏蔽");
        }

        window.Present("初始");
        using (var fixture = new Connection(window))
        {
            var live = fixture.Live;
            const string direction = "观察同一轮夹具变化";
            fixture.Hold();
            live.StartPictureFollow(true);
            long turn = Take(live.SendAsync(direction, None));
            Frame original = fixture.Scope.Last;
            AssertSource(original, LivePicturesWindow.BaseColor);
            Wait(() => live.Read().PictureFollow.Status == Follow.Unchanged, "同一真实画面被去重");
            int samples = live.Read().PictureFollow.Samples;
            window.Present("改变编辑区");
            Wait(() => live.Read().PictureFollow.Samples > samples && live.Read().PictureFollow.Status == Follow.Unchanged,
                "只有已遮黑的编辑区变化时不会附图");
            window.Present("改变按钮");
            AwaitStaged(fixture, turn, original);
            fixture.Release();
            var request = fixture.Peer.Next("response.create");
            var parts = Contents(request);
            Equal(3, parts.Length, "单次响应包含摘要、原图和一张变化图");
            AssertJpeg(parts[1], LivePicturesWindow.Width, LivePicturesWindow.BaseColor);
            int bytes = AssertJpeg(parts[2], RealtimeLink.MaxFollowSide, LivePicturesWindow.ChangedColor);
            AssertSummary(request, original, direction);
            AssertFollowUsage(fixture, original, bytes);
            Complete(fixture, request, turn, "text_follow", "夹具按钮颜色已变化。", recommendButton: true);
            Check(live.Read().Requests == 1 && !fixture.Peer.HasBytes, "变化图与原图共用一次响应请求");
        }
        Console.WriteLine("文字画面通过，核实原像素、遮罩、敏感标签整帧省略和同一轮变化图。");
    }

    static void VoicePictures(LivePicturesWindow window)
    {
        window.Present("初始");
        using (var fixture = new Connection(window, pcm: true))
        {
            const int speechFrames = 12;
            const string itemId = "fixture_pcm_picture";
            var live = fixture.Live;
            live.StartPictureFollow(true);
            live.StartMic(true, includePicture: true);
            var input = Take(fixture.Input.Task);
            input.Feed(SpeechSample, speechFrames);
            var pcm = new List<byte>();
            AppendPcm(pcm, fixture.Peer.Next("input_audio_buffer.append"));
            var original = fixture.Scope.Last;
            AssertSource(original, LivePicturesWindow.BaseColor);
            var listening = live.Read();
            Check(listening.MicActive && listening.MicSharesPicture && listening.MicLevelPercent > 0,
                "语音随图授权和合成输入状态已生效");

            window.Present("改变按钮");
            AwaitStaged(fixture, listening.Turn, original, audio: true);
            input.Feed(0, LiveMicrophone.TailFrames);
            ReadUntilAudioCommit(fixture.Peer, pcm);
            int speechBytes = speechFrames * LiveMicrophone.FrameBytes;
            Equal(speechBytes + LiveMicrophone.TailFrames * LiveMicrophone.FrameBytes, pcm.Count, "PCM 语音和尾部静音的字节数");
            Check(Enumerable.Range(0, pcm.Count / 2).All(i =>
                (short)(pcm[2 * i] | pcm[2 * i + 1] << 8) == (i * 2 < speechBytes ? SpeechSample : 0)),
                "回环逐样本收到原始小端 PCM16 和尾部静音");
            fixture.Peer.AudioCommitted(itemId);
            fixture.Peer.AudioItem(itemId);
            var request = fixture.Peer.Next("response.create");
            var items = Items(Response(request), "input");
            Equal(2, items.Length, "一次响应绑定当前语音引用和用户观察");
            Equal("item_reference", AsMap(items[1])["type"], "语音条目引用类型");
            Equal(itemId, AsMap(items[1])["id"], "仅引用回环确认的本轮音频条目");
            var parts = Contents(request);
            Equal(3, parts.Length, "语音轮含原图和同一轮变化图");
            AssertJpeg(parts[1], 640, LivePicturesWindow.BaseColor);
            int bytes = AssertJpeg(parts[2], RealtimeLink.MaxFollowSide, LivePicturesWindow.ChangedColor);
            AssertSummary(request, original, null);
            AssertFollowUsage(fixture, original, bytes);

            Complete(fixture, request, listening.Turn, "voice_follow", "已核对合成语音和夹具画面。");
            var delete = fixture.Peer.Next("conversation.item.delete");
            Equal(itemId, delete["item_id"], "回复后删除同一轮音频条目");
            fixture.Peer.AudioDeleted(itemId);
            live.StopMic();
            Wait(() => !live.MicrophoneBusy, "合成音频输入已释放");
            Equal(pcm.Count, live.Read().SentAudioBytes, "摘要音频用量与回环实际字节一致");
            Check(live.Read().Requests == 1 && !fixture.Peer.HasBytes, "语音随图最终只生成一次响应请求");
            Console.WriteLine("语音随图通过，回环核对 {0} 字节 PCM16、两张 JPEG、同轮引用和条目清理。", pcm.Count);
        }

        window.Present("初始");
        using (var fixture = new Connection(window, pcm: true))
        {
            const string itemId = "fixture_cancelled_pcm";
            var live = fixture.Live;
            live.StartPictureFollow(true);
            live.StartMic(true, includePicture: true);
            var input = Take(fixture.Input.Task);
            input.Feed(SpeechSample, 12);
            var pcm = new List<byte>();
            AppendPcm(pcm, fixture.Peer.Next("input_audio_buffer.append"));
            long turn = live.Read().Turn;
            Frame original = fixture.Scope.Last;
            window.Present("改变按钮");
            AwaitStaged(fixture, turn, original, audio: true);
            input.Feed(0, LiveMicrophone.TailFrames);
            ReadUntilAudioCommit(fixture.Peer, pcm);
            live.Cancel();
            live.StopMic();
            fixture.Peer.AudioCommitted(itemId);
            fixture.Peer.AudioItem(itemId);
            Equal(itemId, fixture.Peer.Next("conversation.item.delete")["item_id"], "迟到音频确认只触发删除");
            fixture.Peer.AudioDeleted(itemId);
            AssertSilent(fixture, 0);
            Equal(pcm.Count, live.Read().SentAudioBytes, "语音取消后无新 PCM 出站");
        }
        Console.WriteLine("语音取消通过，提交后的迟到确认只清理音频条目。");
    }

    static void StopCancelAndRevoke(LivePicturesWindow window)
    {
        window.Present("初始");
        using (var fixture = new Connection(window))
        {
            var live = fixture.Live;
            fixture.Hold();
            live.StartPictureFollow(true);
            long turn = Take(live.SendAsync("检查停止跟随", None));
            var original = fixture.Scope.Last;
            window.Present("改变按钮");
            AwaitStaged(fixture, turn, original);
            live.StopPictureFollow();
            fixture.Release();
            var request = fixture.Peer.Next("response.create");
            var parts = Contents(request);
            Equal(2, parts.Length, "停止跟随后只发送该轮已授权原图");
            AssertJpeg(parts[1], LivePicturesWindow.Width, LivePicturesWindow.BaseColor);
            Complete(fixture, request, turn, "stopped_follow", "已收到原图。");
            Equal(0, live.Read().PictureFollow.SentPictures, "停止跟随后暂存的变化图未发送");

            window.Present("初始");
            fixture.Hold();
            live.StartPictureFollow(true);
            turn = Take(live.SendAsync("检查整轮取消", None));
            original = fixture.Scope.Last;
            window.Present("改变按钮");
            AwaitStaged(fixture, turn, original);
            live.Cancel();
            fixture.Release();
            AssertSilent(fixture, 1);
            Equal(LiveSession.State.Interrupted, live.Read().Status, "取消后会话报告本轮已停止");
            Reject<InvalidOperationException>(() => Take(live.RefreshPictureAsync(None)));

            const string barrier = "检查取消后新一轮";
            turn = Take(live.SendAsync(barrier, None));
            request = fixture.Peer.Next("response.create");
            AssertSummary(request, fixture.Scope.Last, barrier);
            Equal(2, Contents(request).Length, "取消后的首个请求只含新轮原图");
            AssertJpeg(Contents(request)[1], LivePicturesWindow.Width, LivePicturesWindow.ChangedColor);
            Complete(fixture, request, turn, "after_cancel", "已收到新一轮画面。");
        }

        window.Present("初始");
        using (var fixture = new Connection(window))
        {
            var live = fixture.Live;
            fixture.Hold();
            live.StartPictureFollow(true);
            long turn = Take(live.SendAsync("检查窗口授权撤销", None));
            var original = fixture.Scope.Last;
            window.Present("改变按钮");
            AwaitStaged(fixture, turn, original);
            fixture.Scope.End();
            Take(live.Completion);
            Equal(LiveSession.State.Closed, live.Read().Status, "撤销单窗授权后关闭同一连接");
            Reject<InvalidOperationException>(() => Take(live.SendAsync("撤销后的新请求", None)));
            AssertSilent(fixture, 0);
        }
        Console.WriteLine("停止跟随、取消和撤销通过，待发变化图或已撤回整轮均未抵达回环。");
    }

    static void AssertSilent(Connection fixture, int requests)
    {
        Check(!SpinWait.SpinUntil(() => fixture.Peer.HasBytes, RealtimeLink.FollowIntervalMs + 100),
            "经过一个跟随周期仍无晚到协议数据");
        var snapshot = fixture.Live.Read();
        Check(snapshot.Requests == requests && snapshot.PictureFollow.SentPictures == 0 &&
            snapshot.PictureFollow.SentBytes == 0 && !snapshot.PictureFollow.Enabled && snapshot.Suggestion == null,
            "取消或撤销后请求、补图计数和建议均无残留");
    }

    static void AwaitStaged(Connection fixture, long turn, Frame original, bool audio = false)
    {
        Wait(() => fixture.Live.Read().PictureFollow.Status == Follow.Staged, "真实窗口变化图已暂存");
        var snapshot = fixture.Live.Read();
        Equal(turn, snapshot.PictureFollow.Turn, "暂存变化图绑定本轮");
        Equal(0, snapshot.PictureFollow.SentPictures, "暂存阶段尚未发送变化图");
        Check(ReferenceEquals(original, fixture.Scope.Last), "跟随读取保留原始会话观察令牌");
        if (!audio)
            Check(!fixture.Peer.HasBytes, "限流期间回环尚未收到请求");
    }

    static void AssertFollowUsage(Connection fixture, Frame original, int bytes)
    {
        var snapshot = fixture.Live.Read();
        Check(bytes <= RealtimeLink.MaxFollowJpegBytes && snapshot.PictureFollow.SentPictures == 1 &&
            snapshot.PictureFollow.SentBytes == bytes, "跟随用量与回环实际图片字节一致");
        Check(ReferenceEquals(original, fixture.Scope.Last), "附图发送后原始观察仍保留");
    }

    static void AssertSource(Frame frame, Color button)
    {
        Check(frame?.View.image != null, "真实授权观察得到窗口原始像素");
        var image = frame.View.image;
        Check(image.IsFrozen && frame.View.crop == Int32Rect.Empty &&
            image.PixelWidth == LivePicturesWindow.Width && image.PixelHeight == LivePicturesWindow.Height,
            "原始帧为完整夹具画面");
        // 标准线路没有原生图形扩展的 route，由 Capture.dll 从 HWND 提取 WGC 帧。
        if (!GraphicsBridge.Enabled)
            Equal(0u, frame.View.frameRoute, "标准 WGC 路径未使用图形扩展");
        SourceRoutes.Add(frame.View.frameRoute);
        AssertPixel(image, LivePicturesWindow.ButtonSample, button, 16, "原始帧中的按钮像素");
        AssertPixel(image, LivePicturesWindow.EditSample, LivePicturesWindow.EditColor, 16, "原始帧中的编辑区像素");
        AssertPixel(image, LivePicturesWindow.BackgroundSample, LivePicturesWindow.BackgroundColor, 16, "原始帧中的背景像素");
    }

    static int AssertJpeg(Map part, int width, Color button)
    {
        Equal("input_image", part["type"], "在用户观察中得到图片部分");
        Equal("low", part["detail"], "图片使用低细节传输");
        string data = (string)part["image_url"];
        Check(data.StartsWith(JpegPrefix, StringComparison.Ordinal), "回环收到 JPEG 数据 URL");
        byte[] jpeg = Convert.FromBase64String(data.Substring(JpegPrefix.Length));
        using (var stream = new MemoryStream(jpeg, writable: false))
        {
            var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var image = decoder.Frames.Single();
            Equal(width, image.PixelWidth, "JPEG 宽度符合原图、语音或跟随规格");
            Equal(LivePicturesWindow.Height * width / LivePicturesWindow.Width, image.PixelHeight, "JPEG 维持原窗口的长宽比");
            AssertPixel(image, LivePicturesWindow.ButtonSample, button, 32, "允许的按钮区域保留真实画面和变化");
            AssertPixel(image, LivePicturesWindow.EditSample, Color.Black, 20, "编辑区 JPEG 像素被遮黑");
            AssertPixel(image, LivePicturesWindow.BackgroundSample, Color.Black, 20, "未投影的背景 JPEG 像素被遮黑");
            AssertMask(image);
        }
        return jpeg.Length;
    }

    static void AssertPixel(BitmapSource image, Point source, Color expected, int tolerance, string detail)
    {
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int x = source.X * image.PixelWidth / LivePicturesWindow.Width;
        int y = source.Y * image.PixelHeight / LivePicturesWindow.Height;
        var bytes = new byte[3 * 3 * 4];
        converted.CopyPixels(new Int32Rect(x - 1, y - 1, 3, 3), bytes, 3 * 4, 0);
        for (int i = 0; i < bytes.Length; i += 4)
            if (Math.Abs(bytes[i] - expected.B) > tolerance || Math.Abs(bytes[i + 1] - expected.G) > tolerance ||
                Math.Abs(bytes[i + 2] - expected.R) > tolerance)
                throw new InvalidOperationException($"像素不符（{detail}），实际 RGB {bytes[i + 2]},{bytes[i + 1]},{bytes[i]}。");
        Check(true, detail);
    }

    static void AssertMask(BitmapSource image)
    {
        int width = image.PixelWidth, height = image.PixelHeight;
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[width * height * 4];
        converted.CopyPixels(pixels, width * 4, 0);
        var button = LivePicturesWindow.ButtonBounds;
        // JPEG 的相邻色度块会受剪裁边缘影响，保留一个 16 像素的边缘容差。
        int left = button.Left * width / LivePicturesWindow.Width - 16;
        int right = button.Right * width / LivePicturesWindow.Width + 16;
        int top = button.Top * height / LivePicturesWindow.Height - 16;
        int bottom = button.Bottom * height / LivePicturesWindow.Height + 16;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (x >= left && x < right && y >= top && y < bottom)
                    continue;
                int offset = (y * width + x) * 4;
                if (pixels[offset] > 20 || pixels[offset + 1] > 20 || pixels[offset + 2] > 20)
                    throw new InvalidOperationException($"按钮区域以外的 JPEG 像素未遮黑，夹具像素（{x}, {y}）。");
            }
        Check(true, "扫描按钮及其编码边缘以外的所有像素，均为黑色");
    }

    static void AssertSummary(Map request, Frame original, string direction)
    {
        Equal("none", Response(request)["conversation"], "响应使用隔离会话");
        var first = Contents(request)[0];
        Equal("input_text", first["type"], "摘要随用户文字部分发送");
        var summary = AsMap(Json.Codec().DeserializeObject((string)first["text"]));
        Check(new HashSet<string>(summary.Keys).SetEquals(new[] { "token", "direction", "transcript", "controls" }), "摘要字段严格限定");
        Equal(original.View.token, summary["token"], "摘要使用原始观察令牌");
        if (direction != null)
            Equal(direction, summary["direction"], "摘要使用当前文字方向");
        Equal("", summary["transcript"], "本轮摘要未附带额外转录");
        var controls = Items(summary, "controls").Select(AsMap).ToArray();
        Equal(2, controls.Length, "摘要只发送可用按钮和编辑框");
        var button = controls.Single(c => Equals(c["label"], LivePicturesWindow.ButtonLabel));
        var edit = controls.Single(c => Equals(c["label"], "编辑框"));
        Equal("press", button["op"], "按钮摘要操作");
        Equal("set", edit["op"], "编辑框摘要操作");
        Equal(original.View.items.Single(i => i.name == LivePicturesWindow.ButtonLabel).id, button["id"], "按钮编号绑定本地观察");
        Equal(original.View.items.Single(i => i.kind == "Edit").id, edit["id"], "编辑框编号绑定本地观察");
        Check(controls.All(c => new HashSet<string>(c.Keys).SetEquals(new[] { "id", "op", "label", "min", "max" })),
            "控件摘要字段严格限定");
        string serialized = Json.Dump(summary);
        Check(new[] { LivePicturesWindow.EditLabel, LivePicturesWindow.EditValue, LivePicturesWindow.SensitiveLabel,
            LivePicturesWindow.WindowTitle }.All(value => !serialized.Contains(value)), "摘要省略本地值、敏感标签及窗口标题");
    }

    static void Complete(Connection fixture, Map request, long turn, string id, string text, bool recommendButton = false)
    {
        var output = new List<object>
        {
            new { type = "message", role = "assistant", id = "fixture_text", content = new[] { new { type = "output_text", text } } }
        };
        var original = fixture.Scope.Last;
        if (recommendButton)
        {
            int button = original.View.items.Single(i => i.name == LivePicturesWindow.ButtonLabel).id;
            output.Add(new
            {
                type = "function_call",
                name = "propose_step",
                arguments = Json.Dump(new
                {
                    token = original.View.token,
                    op = "press",
                    id = button,
                    text = ""
                })
            });
        }
        fixture.Peer.Created(request, id);
        fixture.Peer.Done(request, id, output.ToArray());
        Wait(() => fixture.Live.Read().LinkStatus == RealtimeLink.Phase.Completed, "回环回复完成");
        var snapshot = fixture.Live.Read();
        Equal(turn, snapshot.Turn, "可见摘要属于本轮");
        Equal(text, snapshot.Text, "可见摘要来自回环回复");
        Equal(snapshot.Requests * 18L, snapshot.ChargedTokens, "会话摘要展示回环报告的累计用量");
        if (recommendButton)
            Check(snapshot.CanReview && snapshot.Suggestion.Token == original.View.token &&
                snapshot.Suggestion.Label == LivePicturesWindow.ButtonLabel, "建议保留原观察且仍需人工核对");
        else
            Check(snapshot.Suggestion == null, "只读摘要没有附带操作建议");
    }

    static void AppendPcm(List<byte> bytes, Map message)
    {
        Equal("input_audio_buffer.append", message["type"], "音频提交前只接收 PCM 帧");
        var chunk = Convert.FromBase64String((string)message["audio"]);
        Check(chunk.Length > 0 && chunk.Length <= 4800 && chunk.Length % LiveMicrophone.FrameBytes == 0, "音频包边界合法");
        bytes.AddRange(chunk);
    }

    static void ReadUntilAudioCommit(Peer peer, List<byte> bytes)
    {
        // 合成语音体量固定。把意外的无限追加作为测试故障处理。
        for (int i = 0; i < 40; i++)
        {
            var next = peer.Next(null);
            if (Equals(next["type"], "input_audio_buffer.commit"))
                return;
            AppendPcm(bytes, next);
        }
        throw new InvalidOperationException("合成语音轮未在有界 PCM 数据后提交。");
    }

    static Map AsMap(object value) => (Map)value;
    static object[] Items(Map value, string key) => (object[])value[key];
    static Map Response(Map request) => AsMap(request["response"]);
    static Map[] Contents(Map request) => Items(AsMap(Items(Response(request), "input")[0]), "content").Select(AsMap).ToArray();

    static Session NewScope(LivePicturesWindow window, bool picture) => new Session(window.Target,
        strict: true, picture: picture, ocr: false, points: false);
    static RealtimeLink.Options Options(Loopback service, bool pcm) => new RealtimeLink.Options
    {
        Endpoint = service.Url,
        Model = "fixture",
        EnablePcm16Input = pcm,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        TurnTimeout = TimeSpan.FromSeconds(8)
    };

    internal static void Check(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException("断言失败：" + detail);
        Interlocked.Increment(ref assertions);
    }

    static void Equal(object expected, object actual, string detail) =>
        Check(Equals(expected, actual), $"{detail}（预期 {expected}，实际 {actual}）");
    static void Wait(Func<bool> condition, string detail) => Check(SpinWait.SpinUntil(condition, WaitMs), detail);

    static void Take(Task task, [CallerLineNumber] int line = 0)
    {
        if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(WaitMs))
            throw new TimeoutException("等待任务超时，第 " + line + " 行。");
        task.GetAwaiter().GetResult();
    }

    internal static T Take<T>(Task<T> task, [CallerLineNumber] int line = 0)
    {
        Take((Task)task, line);
        return task.GetAwaiter().GetResult();
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T) { Interlocked.Increment(ref assertions); return; }
        throw new InvalidOperationException("预期拒绝：" + typeof(T).Name);
    }

    sealed class Connection : IDisposable
    {
        readonly Loopback service = new Loopback();
        public readonly Session Scope;
        public readonly LiveSession Live;
        public readonly Peer Peer;
        public readonly TaskCompletionSource<SyntheticPcm> Input =
            new TaskCompletionSource<SyntheticPcm>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Connection(LivePicturesWindow window, bool sharePicture = true, bool pcm = false)
        {
            Scope = NewScope(window, true);
            try
            {
                var options = Options(service, pcm);
                var opening = pcm ? OpenSynthetic(options, sharePicture) :
                    LiveSession.ConnectAsync(options, Scope, true, sharePicture, None);
                Peer = service.Accept();
                Peer.Upgrade();
                Peer.Send(new
                {
                    type = "session.created",
                    session = new
                    {
                        type = "realtime"
                    }
                });
                var session = AsMap(Peer.Next("session.update")["session"]);
                Equal(pcm, session.ContainsKey("audio"), "仅语音夹具启用 PCM16 输入");
                if (pcm)
                {
                    var format = AsMap(AsMap(AsMap(session["audio"])["input"])["format"]);
                    Equal("audio/pcm", format["type"], "会话声明 PCM 格式");
                    Equal(24000, format["rate"], "会话声明 24 kHz");
                }
                Peer.Send(new
                {
                    type = "session.updated",
                    session
                });
                Live = Take(opening);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        Task<LiveSession> OpenSynthetic(RealtimeLink.Options options, bool sharePicture)
        {
            // 使用真实授权适配器。测试仅通过现有注入入口替换音频设备。
            var adapter = typeof(LiveSession).GetNestedType("WindowScope", BindingFlags.NonPublic);
            var window = (LiveSession.IWindow)Activator.CreateInstance(adapter, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { Scope }, null);
            return LiveSession.ConnectAsync(options, window, true, sharePicture, None, stop =>
            {
                var synthetic = new SyntheticPcm(stop);
                Input.TrySetResult(synthetic);
                return synthetic;
            }, TimeSpan.FromMinutes(1));
        }

        internal void Hold()
        {
            Peer.Rates(18);
            Wait(() => Live.Read().RetryAfter > TimeSpan.FromSeconds(10), "回环暂缓协议发送以确定性暂存变化图");
        }

        internal void Release()
        {
            Peer.Rates(0, 1);
            Wait(() => Live.Read().RetryAfter == TimeSpan.Zero, "回环解除限流");
        }

        public void Dispose()
        {
            try
            {
                Scope.End();
                if (Live != null)
                {
                    Live.Dispose();
                    Take(Live.Completion);
                }
            }
            finally { Peer?.Dispose(); service.Dispose(); }
        }
    }

    sealed class SyntheticPcm : LiveMicrophone.IInput
    {
        readonly AutoResetEvent available = new AutoResetEvent(false);
        readonly ConcurrentQueue<short> frames = new ConcurrentQueue<short>();
        readonly WaitHandle[] wait;

        internal SyntheticPcm(WaitHandle stop)
        {
            wait = new[] { stop, available };
        }

        internal void Feed(short sample, int count)
        {
            for (int i = 0; i < count; i++)
                frames.Enqueue(sample);
            available.Set();
        }

        public void Start()
        {
        }

        public int Read(byte[] frame)
        {
            short sample;
            while (!frames.TryDequeue(out sample))
                if (WaitHandle.WaitAny(wait) == 0)
                    return 0;
            if (wait[0].WaitOne(LiveMicrophone.FrameMilliseconds))
                return 0;
            for (int i = 0; i < frame.Length; i += 2)
            {
                frame[i] = (byte)sample;
                frame[i + 1] = (byte)(sample >> 8);
            }
            return frame.Length;
        }

        public void Dispose() => available.Dispose();
    }

    sealed class ForegroundGuard : IDisposable
    {
        readonly IntPtr initial = Native.GetForegroundWindow();
        readonly Timer sampling;
        int changed;

        internal ForegroundGuard()
        {
            sampling = new Timer(_ =>
            {
                if (Native.GetForegroundWindow() != initial)
                    Interlocked.Exchange(ref changed, 1);
            }, null, 25, 25);
        }

        internal void Verify() => Check(Volatile.Read(ref changed) == 0 && Native.GetForegroundWindow() == initial,
            "测试期间的前台句柄抽样和各阶段边界一致");

        public void Dispose() => sampling.Dispose();
    }
}
