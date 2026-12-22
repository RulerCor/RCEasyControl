using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Loopback = RealtimeChecks.Loopback;
using Peer = RealtimeChecks.Peer;

static class LiveSessionChecks
{
    static readonly CancellationToken None = CancellationToken.None;
    const int WaitMs = 6000;
    static int checks;

    [MTAThread]
    static int Main(string[] args)
    {
        try
        {
            var elapsed = Stopwatch.StartNew();
            if (args.SequenceEqual(new[] { "--desktop" }))
                DesktopFixture();
            else
            {
                Require(args.Length == 0, "隔离桌面用 --desktop 启动。");
                AuthorizationAndExpiry();
                ScopedImagesAndRetirement();
                ReviewPinning();
                RevocationAndUncertainResult();
                AudioBargeInAndMute();
                AudioReviewSurvivesMute();
            }
            Console.WriteLine("LiveSessionChecks 通过 {0} 项断言，耗时 {1} ms。", checks, elapsed.ElapsedMilliseconds);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static void AuthorizationAndExpiry()
    {
        using (var service = new Loopback())
        using (var window = new MockWindow { Picture = false })
        {
            Reject<UnauthorizedAccessException>(() => Take(LiveSession.ConnectAsync(Settings(service), window,
                false, false, None, null, TimeSpan.FromMinutes(2))));
            Reject<UnauthorizedAccessException>(() => Take(LiveSession.ConnectAsync(Settings(service), window,
                true, true, None, null, TimeSpan.FromMinutes(2))));
            Require(!service.Pending && window.Reads == 0, "未授权不连接、不观察");
        }
        using (var fixture = new Fixture(duration: TimeSpan.FromMilliseconds(900)))
        {
            var session = fixture.Session;
            Equal(LiveSession.State.Ready, session.Read().Status, "连接后空闲");
            Equal(DateTimeKind.Utc, session.Read().ConnectedUtc.Kind, "连接时间 UTC");
            Reject<UnauthorizedAccessException>(() => session.StartMic(false));
            Reject<InvalidOperationException>(() => session.StartMic(true));
            Reject<ArgumentException>(() => session.SendAsync("密码：fixture", None));
            Require(!fixture.Peer.HasBytes && fixture.Mock.Reads == 0, "拒绝项未触发读取或上传");
            Take(session.Completion);
            Equal(LiveSession.State.Closed, session.Read().Status, "到期后自动释放连接");
            Equal(TimeSpan.Zero, session.Read().Remaining, "到期剩余时间");
            Reject<InvalidOperationException>(() => session.SendAsync("连接已结束", None));
        }
    }

    static void ScopedImagesAndRetirement()
    {
        using (var fixture = new Fixture(picture: true))
        {
            var live = fixture.Session;
            var peer = fixture.Peer;
            var window = fixture.Mock;

            var first = Request(fixture, "查看可控项");
            var payload = UserPayload(first);
            var controls = ArrayField(payload, "controls").Select(x => (Dictionary<string, object>)x).ToArray();
            Equal(2, controls.Length, "仅上传允许的后台控件");
            Equal("编辑框", Field(controls[1], "label"), "编辑器用通用名称");
            Require(!Json.Dump(payload).Contains("fixture-private-value"), "没有外发原始字段内容");
            var picture = Content(first);
            Equal(2, picture.Length, "已批准观察携带经过筛选的 JPEG");
            AssertPicture((string)Field(picture[1], "image_url"));
            Give(peer, first, "photo", "这里有示例按钮。", "press", 1, "");
            Wait(() => live.Read().Status == LiveSession.State.NeedsReview, "建议发出后停止");
            var old = live.Read().Suggestion;
            Equal("样例按钮", old.Label, "只读建议包含可见名称");
            Equal(0, window.Dispatches, "模型输出不能操作窗口");

            int reads = window.Reads;
            foreach (var blank in new string[] { null, "", " ", "\t\n" })
                Reject<ArgumentException>(() => Take(live.SupplementAsync(blank, None)));
            Require(!peer.HasBytes && window.Reads == reads && live.Read().Suggestion?.Turn == old.Turn &&
                live.TextDirection == "查看可控项", "空白补充没有新增观察、发送或作废当前建议");

            window.Sensitive = true;
            var next = Take(live.SupplementAsync("补充一条说明", None));
            var supplied = peer.Next("response.create");
            var observations = UserPayload(supplied);
            Equal("查看可控项", Field(observations, "direction"), "补充保留当前方向");
            Equal("补充一条说明", Field(observations, "transcript"), "上传本次补充文字");
            Require(!Equals(Field(payload, "token"), Field(observations, "token")), "补充生成新观察");
            Equal(1, Content(supplied).Length, "发现疑似秘密字段整张图省略");
            var names = Json.Dump(observations);
            Require(!names.Contains("登录密码") && !names.Contains("fixture-private-value"), "敏感控件未出现在摘要中");
            Give(peer, supplied, "supplement", "读完。", "press", 1, "");
            Wait(() => live.Read().Suggestion?.Turn == next, "补充观察的新建议");
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(old, (_, ct) => Task.FromResult(true), None)));
            Equal(0, window.Dispatches, "旧界面按钮不能确认新建议");

            var quit = Request(fixture, "只说明");
            Give(peer, quit, "readonly", "", "stop", 0, "只读说明。");
            Wait(() => live.Read().Text == "只读说明。", "只读终止建议转换成说明");
            Require(live.Read().Suggestion == null, "结束说明没有动作");
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(_ => Task.FromResult(true), None)));
            Equal(3, live.Read().Requests, "展示网络用量");
        }
    }

    static void ReviewPinning()
    {
        using (var fixture = new Fixture())
        {
            var live = fixture.Session;
            var peer = fixture.Peer;
            var window = fixture.Mock;
            var first = Request(fixture, "等待人工确认");
            Give(peer, first, "review_one", "可点击。", "press", 1, "");
            Wait(() => live.Read().Suggestion != null, "有可审核建议");

            var entered = Signal<Review>();
            var answer = Signal<bool>();
            var dismissed = Signal<bool>();
            var waiting = live.ReviewAsync((review, ct) =>
            {
                ct.Register(() => dismissed.TrySetResult(true));
                entered.TrySetResult(review);
                return answer.Task;
            }, None);
            var reviewData = Take(entered.Task);
            Require(reviewData.Snapshot == null && reviewData.Pointer == null, "确认正文不携带原始图和点位");
            Require(reviewData.Message.Contains("样例按钮"), "确认正文来自锁定动作");
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(_ => Task.FromResult(true), None)));
            var second = Request(fixture, "改用新的观察");
            Take(dismissed.Task);
            Reject<OperationCanceledException>(() => Take(waiting));
            answer.TrySetResult(true);
            Equal(0, window.Dispatches, "晚到的旧确认不会执行");
            Give(peer, second, "review_two", "", "press", 1, "");
            Wait(() => live.Read().CanReview, "出现替换后的建议，上一确认已经退出");

            var delayed = Signal<Review>();
            var agree = Signal<bool>();
            var changed = live.ReviewAsync(r => { delayed.TrySetResult(r); return agree.Task; }, None);
            Wait(() => delayed.Task.IsCompleted || changed.IsCompleted, "收到复核回调或失败");
            if (changed.IsCompleted)
                Take(changed);
            Take(delayed.Task);
            window.ActiveFrame.View.items[0].rid = "changed_identity";
            agree.TrySetResult(true);
            Reject<InvalidOperationException>(() => Take(changed));
            Equal(0, window.Dispatches, "批准期间控件身份改变会阻止派发");

            var third = Request(fixture, "核对并执行");
            Give(peer, third, "review_three", "", "press", 1, "");
            Wait(() => live.Read().Suggestion != null, "出现锁定动作");
            var pinned = live.Read().Suggestion;
            window.ApplyHold = Signal<bool>();
            var approved = live.ReviewAsync(pinned, (_, ct) => Task.FromResult(true), None);
            Wait(() => live.Read().Status == LiveSession.State.Applying, "批准后保留动作锁");
            Reject<InvalidOperationException>(() => live.SendAsync("试图替换已批准动作", None));
            Equal(0, window.Dispatches, "等待动作派发边界");
            window.ApplyHold.TrySetResult(true);
            Require(Take(approved), "确认后只派发原动作");
            Equal(1, window.Dispatches, "派发一次");
            Equal(1, window.Applied.id, "派发原始控件编号");
            Equal("press", window.Applied.op, "派发原始操作");
            Equal(LiveSession.State.Applied, live.Read().Status, "完成后报告重新观察");
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(pinned, (_, ct) => Task.FromResult(true), None)));
            Require(!peer.HasBytes, "批准后不自动请求下一步");

            var fourth = Request(fixture, "明确拒绝");
            Give(peer, fourth, "review_four", "", "press", 1, "");
            Wait(() => live.Read().Suggestion != null, "获得可拒绝动作");
            Require(!Take(live.ReviewAsync(_ => Task.FromResult(false), None)), "明确拒绝返回 false");
            Equal(LiveSession.State.Declined, live.Read().Status, "明确拒绝状态");
            Equal(1, window.Dispatches, "拒绝未派发且不能重用");
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(_ => Task.FromResult(true), None)));
        }
    }

    static void RevocationAndUncertainResult()
    {
        using (var fixture = new Fixture())
        {
            var live = fixture.Session;
            var peer = fixture.Peer;
            var window = fixture.Mock;
            var req = Request(fixture, "需要重新核对");
            Give(peer, req, "uncertain", "", "press", 1, "");
            Wait(() => live.Read().Suggestion != null, "等待不确定结果测试");
            window.FailAfterDispatch = true;
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(_ => Task.FromResult(true), None)));
            Equal(1, window.Dispatches, "实际派发后观察失败");
            Require(live.Read().Notice.Contains("请先重新读取"), "结果未核实提示");
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(_ => Task.FromResult(true), None)));
            Require(!peer.HasBytes && window.Dispatches == 1, "没有自动重试");
            window.FailAfterDispatch = false;
            var next = Request(fixture, "复核后给新建议");
            Give(peer, next, "revocation", "", "press", 1, "");
            Wait(() => live.Read().Suggestion != null, "撤销测试获得建议");
            var entered = Signal<bool>();
            var release = Signal<bool>();
            var reviewing = live.ReviewAsync(_ => { entered.TrySetResult(true); return release.Task; }, None);
            Take(entered.Task);
            window.Revoke();
            Take(live.Completion);
            release.TrySetResult(true);
            Reject<OperationCanceledException>(() => Take(reviewing));
            Equal(LiveSession.State.Closed, live.Read().Status, "单窗授权撤销同时关闭实时连接");
            Equal(1, window.Dispatches, "撤销后的同意不派发");
        }
    }

    static void AudioBargeInAndMute()
    {
        using (var fixture = new Fixture(enableAudio: true))
        {
            var live = fixture.Session;
            var peer = fixture.Peer;
            var req = Request(fixture, "等待新的语音方向");
            Give(peer, req, "draft_before_voice", "已有建议。", "press", 1, "");
            Wait(() => live.Read().Suggestion != null, "语音打断前存在建议");
            var shown = Signal<bool>();
            var reply = Signal<bool>();
            var reviewing = live.ReviewAsync(_ => { shown.TrySetResult(true); return reply.Task; }, None);
            Take(shown.Task);
            live.StartMic(true);
            var input = Take(fixture.Opened.Task);
            input.Feed(3000, 12);
            var first = peer.Next("input_audio_buffer.append");
            Require(Convert.FromBase64String((string)Field(first, "audio")).Length > 0, "送出合成 PCM16 帧");
            Wait(() => live.Read().MicLevelPercent > 0 && live.Read().MicActive, "音量和麦克风状态");
            Reject<OperationCanceledException>(() => Take(reviewing));
            reply.TrySetResult(true);
            Require(live.Read().Suggestion == null && fixture.Mock.Dispatches == 0, "插话使旧建议和审批失效");
            input.Feed(0, 20);
            var next = peer.Next(null);
            int frames = 1;
            while (Equals("input_audio_buffer.append", Field(next, "type")))
            {
                frames++;
                next = peer.Next(null);
            }
            Require(frames >= 2, "语音连续分帧");
            Equal("input_audio_buffer.commit", Field(next, "type"), "本地语音尾随静音后提交");
            peer.AudioCommitted("first_voice");
            peer.AudioItem("first_voice");
            var generation = peer.Next("response.create");
            var response = Object(generation, "response");
            Equal("first_voice", Field((Dictionary<string, object>)ArrayField(response, "input")[1], "id"), "只引用本轮声音");
            Equal(1, Content(generation).Length, "直接音频分支不发送 JPEG");
            Give(peer, generation, "completed_voice", "声音已收到。", "stop", 0, "只需说明。");
            peer.Next("conversation.item.delete");
            peer.AudioDeleted("first_voice");
            Wait(() => live.Read().Text == "声音已收到。", "音频轮显示文字");

            input.Feed(3500, 7);
            peer.Next("input_audio_buffer.append");
            live.StopMic();
            Require(!live.Read().MicActive && live.Read().MicLevelPercent == 0, "静音立即归零");
            while (true)
            {
                string type = (string)Field(peer.Next(null), "type");
                if (type == "input_audio_buffer.clear")
                    break;
                Equal("input_audio_buffer.append", type, "只有静音前已经发送的音频帧");
            }
            peer.AudioCleared();
            Require(input.Released.Wait(WaitMs), "静音实际释放合成输入源");
            Require(live.Read().Suggestion == null && fixture.Mock.Dispatches == 0, "静音没有留下可执行音频建议");
        }
    }

    static void AudioReviewSurvivesMute()
    {
        using (var fixture = new Fixture(enableAudio: true))
        using (var releaseMicrophone = new ManualResetEventSlim())
        {
            var live = fixture.Session;
            var peer = fixture.Peer;
            const string textBeforeSpeech = "前一轮的文字方向";
            var initial = Request(fixture, textBeforeSpeech);
            Give(peer, initial, "prior_text_round", "这里有按钮。", "press", 1, "");
            Wait(() => live.Read().CanReview && live.TextDirection == textBeforeSpeech, "语音前有未处理的文字建议");
            live.StartMic(true);
            var input = Take(fixture.Opened.Task);
            input.HoldRelease = releaseMicrophone;
            try
            {
                input.Feed(3600, 12);
                input.Feed(0, 20);
                var request = peer.Next(null);
                int chunks = 0;
                while (Equals("input_audio_buffer.append", Field(request, "type")))
                {
                    chunks++;
                    request = peer.Next(null);
                }
                Require(chunks > 0, "锁定核对前用合成音频生成建议");
                Equal("input_audio_buffer.commit", Field(request, "type"), "锁定核对前提交音频");
                peer.AudioCommitted("review_voice_item");
                peer.AudioItem("review_voice_item");
                var response = peer.Next("response.create");
                Require(!Json.Dump(UserPayload(response)).Contains(textBeforeSpeech) && live.TextDirection == null,
                    "新语音轮没有带入前一轮未处理文字");
                Give(peer, response, "review_voice", "请核对这个操作。", "press", 1, "");
                peer.Next("conversation.item.delete");
                peer.AudioDeleted("review_voice_item");
                Wait(() => live.Read().CanReview, "得到可核对音频建议");
                Require(live.Read().MicActive && live.MicrophoneBusy, "核对前仍可监听");
                int reads = fixture.Mock.Reads;
                Reject<InvalidOperationException>(() => Take(live.SupplementAsync("不要沿用旧文字", None)));
                Reject<InvalidOperationException>(() => Take(live.RefreshPictureAsync(None)));
                Require(!peer.HasBytes && live.Read().CanReview && fixture.Mock.Reads == reads,
                    "语音后不能补发旧文字或图片，保留当前建议");

                var entered = Signal<bool>();
                var approve = Signal<bool>();
                var visible = live.Read().Suggestion;
                var review = live.ReviewAsync(visible, (_, ct) =>
                {
                    entered.TrySetResult(true);
                    return approve.Task;
                }, None);
                Take(entered.Task);
                var state = live.Read();
                Require(!state.MicActive && state.MicLevelPercent == 0, "锁定音频建议即停止输入");
                Require(live.MicrophoneBusy, "设备释放前继续占用录音资源");
                Reject<InvalidOperationException>(() => live.StartMic(true));
                live.StopMic();
                Equal(LiveSession.State.Reviewing, live.Read().Status, "浮窗失活静音保留已锁定的核对");
                Require(!review.IsCompleted, "静音后仍等待用户决定");

                releaseMicrophone.Set();
                Wait(() => !live.MicrophoneBusy, "释放输入后录音占用清零");
                live.StopMic();
                Equal(LiveSession.State.Reviewing, live.Read().Status, "设备释放后的失活事件也保留核对");
                Equal(0, fixture.Mock.Dispatches, "清理输入不会批准操作");
                approve.TrySetResult(true);
                Require(Take(review), "被静音保留的建议可由用户明确批准");
                Equal(1, fixture.Mock.Dispatches, "音频建议仅派发一次");
                Equal(1, fixture.Mock.Applied.id, "音频建议派发锁定的控件");
                Require(!peer.HasBytes, "核对期间静音没有发送新音频");
            }
            finally
            {
                releaseMicrophone.Set();
                input.Released.Wait(WaitMs);
            }
        }
    }

    static void DesktopFixture()
    {
        using (var window = new PracticeWindow())
        {
            var scope = new Session(window.Target, strict: true, picture: false, ocr: false, points: false);
            try
            {
                using (var fixture = new Fixture(scope: scope))
                {
                    var request = Request(fixture, "请点样例按钮");
                    var controls = ArrayField(UserPayload(request), "controls");
                    var button = controls.Cast<Dictionary<string, object>>().Single(c => Equals(Field(c, "label"), "样例按钮"));
                    int id = (int)Field(button, "id");
                    Give(fixture.Peer, request, "private_desktop_decline", "", "press", id, "");
                    Wait(() => fixture.Session.Read().Suggestion != null, "独立桌面的真实控件建议");
                    Require(!Take(fixture.Session.ReviewAsync(_ => Task.FromResult(false), None)), "真实 Session 拒绝");
                    Equal(0, Volatile.Read(ref window.Clicks), "拒绝时独立窗口未点击");
                    request = Request(fixture, "重新读取后点样例按钮");
                    button = ArrayField(UserPayload(request), "controls").Cast<Dictionary<string, object>>()
                        .Single(c => Equals(Field(c, "label"), "样例按钮"));
                    Give(fixture.Peer, request, "private_desktop_accept", "", "press", (int)Field(button, "id"), "");
                    Wait(() => fixture.Session.Read().Suggestion != null, "独立桌面重新给出建议");
                    Require(Take(fixture.Session.ReviewAsync(_ => Task.FromResult(true), None)), "真实 Session 完成单次审批");
                    Equal(1, Volatile.Read(ref window.Clicks), "独立窗口仅点击一次");
                    Require(!fixture.Peer.HasBytes, "真实 Session 执行后没有自动继续");
                }
            }
            finally { scope.End(); }
        }
    }

    static Dictionary<string, object> Request(Fixture fixture, string text)
    {
        Take(fixture.Session.SendAsync(text, None));
        return fixture.Peer.Next("response.create");
    }

    static void Give(Peer peer, Dictionary<string, object> request, string id, string text, string operation, int control, string value)
    {
        string token = (string)Field(UserPayload(request), "token");
        var output = new List<object>();
        if (text.Length != 0)
            output.Add(new
            {
                type = "message",
                role = "assistant",
                id = "text_item",
                content = new[] { new { type = "output_text", text } }
            });
        output.Add(new
        {
            type = "function_call",
            name = "propose_step",
            id = "call",
            arguments = Json.Dump(new
            {
                token,
                op = operation,
                id = control,
                text = value
            })
        });
        peer.Created(request, id);
        if (text.Length != 0)
            peer.Delta(id, text);
        peer.Done(request, id, output.ToArray());
    }

    static void AssertPicture(string data)
    {
        const string prefix = "data:image/jpeg;base64,";
        Require(data.StartsWith(prefix, StringComparison.Ordinal), "JPEG 数据 URL");
        using (var stream = new MemoryStream(Convert.FromBase64String(data.Substring(prefix.Length))))
        {
            var jpeg = new JpegBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var bitmap = new FormatConvertedBitmap(jpeg.Frames[0], PixelFormats.Bgra32, null, 0);
            byte[] pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(10, 12, 1, 1), pixel, 4, 0);
            Require(pixel[1] > 120, "授权控件的像素保留");
            bitmap.CopyPixels(new Int32Rect(54, 22, 1, 1), pixel, 4, 0);
            Require(pixel[0] < 24 && pixel[1] < 24 && pixel[2] < 24, "可编辑控件区域被遮盖");
            bitmap.CopyPixels(new Int32Rect(74, 44, 1, 1), pixel, 4, 0);
            Require(pixel[0] < 24 && pixel[1] < 24 && pixel[2] < 24, "未投影区域为黑色");
        }
    }

    static object Field(Dictionary<string, object> value, string field) => value[field];
    static object[] ArrayField(Dictionary<string, object> value, string field) => (object[])value[field];
    static Dictionary<string, object> Object(Dictionary<string, object> value, string field) =>
        (Dictionary<string, object>)value[field];
    static Dictionary<string, object>[] Content(Dictionary<string, object> request)
    {
        var response = Object(request, "response");
        return ArrayField((Dictionary<string, object>)ArrayField(response, "input")[0], "content")
            .Cast<Dictionary<string, object>>().ToArray();
    }
    static Dictionary<string, object> UserPayload(Dictionary<string, object> request) =>
        (Dictionary<string, object>)Json.Codec().DeserializeObject((string)Field(Content(request)[0], "text"));

    static RealtimeLink.Options Settings(Loopback service, bool enableAudio = false) => new RealtimeLink.Options
    {
        Endpoint = service.Url,
        Model = "fixture",
        EnablePcm16Input = enableAudio,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        TurnTimeout = TimeSpan.FromSeconds(4)
    };

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("断言失败：" + message);
        checks++;
    }

    static void Equal(object expected, object actual, string message) =>
        Require(Equals(expected, actual), message + "（预期 " + expected + "，实际 " + actual + "）");

    static TaskCompletionSource<T> Signal<T>() => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    static void Wait(Func<bool> predicate, string message) => Require(SpinWait.SpinUntil(predicate, WaitMs), message);

    static void Take(Task task, [CallerLineNumber] int line = 0)
    {
        if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(WaitMs))
            throw new TimeoutException("测试任务等待超时，第 " + line + " 行。");
        task.GetAwaiter().GetResult();
    }

    static T Take<T>(Task<T> task, [CallerLineNumber] int line = 0)
    {
        Take((Task)task, line);
        return task.GetAwaiter().GetResult();
    }

    static void Reject<T>(Action call) where T : Exception
    {
        try
        {
            call();
        }
        catch (T) { checks++; return; }
        throw new InvalidOperationException("预期异常：" + typeof(T).Name);
    }

    sealed class Fixture : IDisposable
    {
        readonly Loopback service = new Loopback();
        public readonly MockWindow Mock;
        public readonly TaskCompletionSource<SyntheticInput> Opened = Signal<SyntheticInput>();
        public readonly Peer Peer;
        public readonly LiveSession Session;

        public Fixture(bool picture = false, bool enableAudio = false, TimeSpan? duration = null, Session scope = null)
        {
            var options = Settings(service, enableAudio);
            Task<LiveSession> opening;
            if (scope == null)
            {
                Mock = new MockWindow { Picture = picture };
                opening = LiveSession.ConnectAsync(options, Mock, true, picture, None, stop =>
                {
                    var input = new SyntheticInput(stop);
                    Opened.TrySetResult(input);
                    return input;
                }, duration ?? TimeSpan.FromMinutes(2));
            }
            else
                opening = LiveSession.ConnectAsync(options, scope, true, picture, None);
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
            var update = Object(Peer.Next("session.update"), "session");
            Peer.Send(new
            {
                type = "session.updated",
                session = update
            });
            Session = Take(opening);
        }

        public void Dispose()
        {
            Session.Dispose();
            Take(Session.Completion);
            Peer.Dispose();
            service.Dispose();
            Mock?.Dispose();
        }
    }

    sealed class MockWindow : LiveSession.IWindow, IDisposable
    {
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly object gate = new object();
        Frame last;
        public volatile Frame ActiveFrame;
        public volatile bool Sensitive, FailAfterDispatch;
        public volatile Step Applied;
        public volatile TaskCompletionSource<bool> ApplyHold;
        public int Reads, Dispatches;
        public Target Target { get; } = new Target { H = new IntPtr(7), Pid = 14, Start = 21, Title = "隔离模拟窗口" };
        public bool Strict => true;
        public bool Picture
        {
            get; set;
        }
        public CancellationToken Token => stop.Token;
        public Frame Last
        {
            get
            {
                lock (gate)
                    return last;
            }
        }
        public string StopWarning
        {
            get; private set;
        }
        public bool IsValid() => !stop.IsCancellationRequested;

        public Task<Frame> Observe(bool picture, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            stop.Token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Reads);
            lock (gate)
            {
                last = FrameFor(Target, picture, Sensitive);
                return Task.FromResult(last);
            }
        }

        public async Task<Frame> Act(Frame expected, Step step, Func<Review, Task<bool>> ask, CancellationToken ct)
        {
            if (ask == null)
                throw new InvalidOperationException("模拟窗口要求审批。");
            lock (gate)
            {
                if (last != expected)
                    throw new InvalidOperationException("观察无法一次性使用。");
                ActiveFrame = last;
                last = null;
            }
            if (!await ask(new Review { Snapshot = expected, Warning = "核对模拟操作。" }).ConfigureAwait(false))
                throw new OperationCanceledException();
            var hold = ApplyHold;
            if (hold != null)
                await hold.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            stop.Token.ThrowIfCancellationRequested();
            Applied = step;
            Interlocked.Increment(ref Dispatches);
            if (FailAfterDispatch)
            {
                StopWarning = "刚才的操作结果未核实，请先重新读取，勿重复操作。";
                throw new InvalidOperationException("仅夹具使用的故障细节。");
            }
            StopWarning = null;
            return await Observe(false, ct).ConfigureAwait(false);
        }

        public void Revoke() => stop.Cancel();
        public void Dispose() => stop.Dispose();
    }

    static Frame FrameFor(Target target, bool picture, bool sensitive)
    {
        var view = new View { target = target };
        view.items.Add(new Item
        {
            id = 1,
            kind = "Button",
            name = "样例按钮",
            op = "press",
            rid = "button",
            direct = true,
            bounds = new Rect(4, 4, 36, 28)
        });
        view.items.Add(new Item
        {
            id = 2,
            kind = "Edit",
            name = "fixture-private-value",
            op = "set",
            rid = "edit",
            direct = true,
            bounds = new Rect(38, 10, 39, 22)
        });
        view.items.Add(new Item
        {
            id = 3,
            kind = "Button",
            name = "非后台按钮",
            op = "press",
            rid = "foreground",
            direct = false,
            bounds = new Rect(55, 37, 31, 15)
        });
        if (sensitive)
            view.items.Add(new Item
            {
                id = 4,
                kind = "Edit",
                name = "登录密码",
                op = "set",
                rid = "secret",
                direct = true,
                bounds = new Rect(52, 52, 38, 8)
            });
        if (picture)
        {
            const int width = 96, height = 64;
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    bool button = x < 40 && y < 32;
                    pixels[i + 1] = button ? (byte)230 : (byte)0;
                    pixels[i + 2] = button ? (byte)0 : (byte)240;
                    pixels[i + 3] = 255;
                }
            view.image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            view.image.Freeze();
        }
        return new Frame { View = view, Bounds = new Rect(0, 0, 96, 64) };
    }

    sealed class SyntheticInput : LiveMicrophone.IInput
    {
        readonly WaitHandle stop;
        readonly AutoResetEvent available = new AutoResetEvent(false);
        readonly ConcurrentQueue<short> samples = new ConcurrentQueue<short>();
        public readonly ManualResetEventSlim Released = new ManualResetEventSlim();
        public volatile ManualResetEventSlim HoldRelease;

        public SyntheticInput(WaitHandle stop)
        {
            this.stop = stop;
        }
        public void Start()
        {
        }

        public void Feed(short sample, int frames)
        {
            for (int i = 0; i < frames; i++)
                samples.Enqueue(sample);
            available.Set();
        }

        public int Read(byte[] frame)
        {
            short sample;
            while (!samples.TryDequeue(out sample))
                if (WaitHandle.WaitAny(new WaitHandle[] { stop, available }) == 0)
                    return 0;
            if (stop.WaitOne(16))
                return 0;
            for (int i = 0; i < frame.Length; i += 2)
            {
                frame[i] = (byte)sample;
                frame[i + 1] = (byte)(sample >> 8);
            }
            return frame.Length;
        }

        public void Dispose()
        {
            if (HoldRelease != null && !HoldRelease.Wait(WaitMs))
                throw new TimeoutException("合成输入释放夹具超时。");
            available.Dispose();
            Released.Set();
        }
    }

    sealed class PracticeWindow : IDisposable
    {
        readonly Thread ui;
        readonly TaskCompletionSource<Forms.Form> ready = Signal<Forms.Form>();
        readonly Forms.Form form;
        public int Clicks;
        public Target Target;

        public PracticeWindow()
        {
            ui = new Thread(Open) { IsBackground = true };
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            form = Take(ready.Task);
        }

        void Open()
        {
            using (var view = new PrivateForm { Text = "单窗实时测试夹具", Width = 260, Height = 145 })
            using (var button = new Forms.Button { Left = 25, Top = 25, Width = 125, Text = "样例按钮" })
            {
                view.Controls.Add(button);
                button.Click += (_, __) => Interlocked.Increment(ref Clicks);
                view.Shown += (_, __) =>
                {
                    using (var process = Process.GetCurrentProcess())
                        Target = new Target
                        {
                            H = view.Handle,
                            Pid = process.Id,
                            Start = process.StartTime.ToUniversalTime().Ticks,
                            Title = view.Text,
                            Exe = "LiveSessionChecks"
                        };
                    ready.TrySetResult(view);
                };
                Forms.Application.Run(view);
            }
        }

        public void Dispose()
        {
            form.BeginInvoke(new Action(form.Close));
            Require(ui.Join(WaitMs), "独立桌面窗口已退出");
        }

        sealed class PrivateForm : Forms.Form
        {
            protected override bool ShowWithoutActivation => true;
        }
    }
}
