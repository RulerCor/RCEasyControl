using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Loopback = RealtimeChecks.Loopback;
using Peer = RealtimeChecks.Peer;
using FollowState = LiveSession.PictureFollowState;

static class LivePictureFollowChecks
{
    static readonly CancellationToken None = CancellationToken.None;
    static readonly TimeSpan WaitTime = TimeSpan.FromSeconds(7);
    static int assertions;

    [MTAThread]
    static int Main()
    {
        try
        {
            var clock = Stopwatch.StartNew();
            Authorization();
            TextFollowAndReview();
            StopCancelAndPermissionLoss();
            VoiceFollowAndAcknowledgments();
            VoiceEndAndCancelDuringSample();
            VoiceEndsBeforeObservation();
            ExpiredObservation();
            WireBoundsAndStalePicture();
            Console.WriteLine("LivePictureFollowChecks 通过 {0} 项断言，耗时 {1} ms。", assertions, clock.ElapsedMilliseconds);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static void Authorization()
    {
        using (var fixture = new Fixture(pictures: false, pcm: true))
        {
            Reject<UnauthorizedAccessException>(() => fixture.Live.StartPictureFollow(false));
            Reject<UnauthorizedAccessException>(() => fixture.Live.StartPictureFollow(true));
            Reject<UnauthorizedAccessException>(() => fixture.Live.StartMic(true, includePicture: true));
            Reject<UnauthorizedAccessException>(() => fixture.Live.StartMic(false));
            Check(!fixture.Live.Read().PictureFollow.Available && !fixture.Input.Task.IsCompleted &&
                !fixture.Peer.HasBytes && fixture.Window.Samples == 0, "缺少画面或语音授权时不采集、不发送");
        }
        using (var fixture = new Fixture(pictures: true, pcm: false))
        {
            Reject<InvalidOperationException>(() => fixture.Live.StartMic(true, includePicture: true));
            fixture.Live.StartPictureFollow(true);
            Check(fixture.Live.Read().PictureFollow.Available && !fixture.Input.Task.IsCompleted, "画面授权不启用语音");
        }
    }

    static void TextFollowAndReview()
    {
        using (var fixture = new Fixture())
        {
            var live = fixture.Live;
            var window = fixture.Window;
            live.StartPictureFollow(true);
            Thread.Sleep(950);
            Check(live.Read().PictureFollow.Status == FollowState.Waiting && window.Samples == 0 &&
                !fixture.Peer.HasBytes, "空闲时不采集、不发请求");
            fixture.HoldRequests();
            long turn = Take(live.SendAsync("看一下示例窗口", None));
            var original = window.Last;
            Wait(() => live.Read().PictureFollow.Status == FollowState.Unchanged, "相同画面去重");
            Check(ReferenceEquals(original, window.Last), "采样不消费原观察");
            window.Color = 240;
            Wait(() => live.Read().PictureFollow.Status == FollowState.Staged, "实际变化进入当前轮");
            int samples = window.Samples;
            Wait(() => window.Samples > samples && live.Read().PictureFollow.Status == FollowState.Staged, "重复候选合并");
            Check(!fixture.Peer.HasBytes && live.Read().Requests == 0, "采样期间未创建模型响应");
            fixture.ReleaseRequests();
            var request = fixture.Peer.Next("response.create");
            var content = Content(request);
            Equal(3, content.Length, "同一消息携带原图和一张变化图");
            Check(Image(content[1]) != Image(content[2]), "附加画面来自实际变化");
            Check(ReferenceEquals(window.Last, original), "附图没有改写窗口观察");
            Equal(original.View.token, Token(request), "响应绑定原观察令牌");
            Equal(1, live.Read().PictureFollow.SentPictures, "按实际发出的补图计数");
            Check(live.Read().PictureFollow.SentBytes > 0 &&
                live.Read().PictureFollow.SentBytes <= RealtimeLink.MaxFollowJpegBytes, "补图字节在上限内");
            int streamingSamples = window.Samples;
            fixture.Peer.Created(request, "text_follow");
            Thread.Sleep(950);
            Equal(streamingSamples, window.Samples, "生成回复期间不读窗口");
            Check(!fixture.Peer.HasBytes, "生成中没有追加协议事件");
            Finish(fixture.Peer, request, "text_follow", original.View.token, created: true);
            Wait(() => live.Read().CanReview, "原观察的控件仍可核对");
            var late = new LiveSession.ActionSuggestion(
                new RealtimeLink.Suggestion(turn, window.FollowToken, "press", 1, ""), "示例按钮", DateTime.UtcNow);
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(late, (_, ct) => Task.FromResult(true), None)));
            var entered = Signal<bool>();
            var answer = Signal<bool>();
            var review = live.ReviewAsync(live.Read().Suggestion, (_, ct) =>
            {
                entered.TrySetResult(true);
                return answer.Task;
            }, None);
            Take(entered.Task);
            Thread.Sleep(950);
            Check(window.Samples == streamingSamples && window.Dispatches == 0 && !fixture.Peer.HasBytes, "审批期间不采集、不发送、不执行");
            answer.TrySetResult(false);
            Check(!Take(review) && window.Dispatches == 0, "拒绝后无动作");
        }
    }

    static void StopCancelAndPermissionLoss()
    {
        using (var fixture = new Fixture())
        {
            var live = fixture.Live;
            var window = fixture.Window;
            fixture.HoldRequests();
            live.StartPictureFollow(true);
            Take(live.SendAsync("停止跟随前暂存", None));
            window.Color = 240;
            Wait(() => live.Read().PictureFollow.Status == FollowState.Staged, "停止前有已暂存补图");
            live.StopPictureFollow();
            fixture.ReleaseRequests();
            var request = fixture.Peer.Next("response.create");
            Equal(2, Content(request).Length, "停止清除补图，保留原指令已授权的原图");
            Finish(fixture.Peer, request, "stopped_follow", Token(request));
            Wait(() => live.Read().CanReview, "停止跟随可正常收到原指令建议");
            var stale = live.Read().Suggestion;
            Equal(0, live.Read().PictureFollow.SentPictures, "停止前的暂存不算已发送");

            fixture.HoldRequests();
            live.StartPictureFollow(true);
            var release = Signal<bool>();
            window.HoldFollow = release;
            int samples = window.Samples;
            Take(live.SendAsync("取消采样中的轮次", None));
            window.Color = 80;
            Wait(() => window.Samples > samples, "取消时采样正在运行");
            live.Cancel();
            release.TrySetResult(true);
            window.HoldFollow = null;
            fixture.ReleaseRequests();
            Check(!live.Read().PictureFollow.Enabled && live.Read().Suggestion == null, "取消同时撤回跟随与旧建议");
            Reject<InvalidOperationException>(() => Take(live.ReviewAsync(stale, (_, ct) => Task.FromResult(true), None)));
            Thread.Sleep(300);
            Check(!fixture.Peer.HasBytes && window.Dispatches == 0, "迟到采样和旧审批均未发出");

            fixture.HoldRequests();
            live.StartPictureFollow(true);
            Take(live.SendAsync("画面权限即将失效", None));
            window.Color = 240;
            Wait(() => live.Read().PictureFollow.Status == FollowState.Staged, "权限失效前存在补图");
            window.Picture = false;
            fixture.ReleaseRequests();
            request = fixture.Peer.Next("response.create");
            Equal(1, Content(request).Length, "发送前画面权限失效则排除原图和补图");
            Finish(fixture.Peer, request, "picture_lost", Token(request));
            Wait(() => live.Read().CanReview, "画面权限失效仍可完成文字指令");
            window.Revoke();
            Take(live.Completion);
            Check(!live.Read().PictureFollow.Available && live.Read().Status == LiveSession.State.Closed,
                "窗口授权撤销关闭实时协作");
        }
    }

    static void VoiceFollowAndAcknowledgments()
    {
        using (var fixture = new Fixture(pcm: true))
        {
            var live = fixture.Live;
            var peer = fixture.Peer;
            live.StartPictureFollow(true);
            live.StartMic(true, includePicture: true);
            var input = Take(fixture.Input.Task);
            input.Feed(3500, 65);
            peer.Next("input_audio_buffer.append");
            var original = fixture.Window.Last;
            fixture.Window.Color = 240;
            Wait(() => live.Read().PictureFollow.Status == FollowState.Staged, "收音时补图暂存到语音轮");
            Check(live.Read().MicSharesPicture, "公开语音画面状态");
            input.Feed(0, 20);
            DrainTo(peer, "input_audio_buffer.commit");
            peer.AudioItem("follow_audio_item");
            Thread.Sleep(100);
            Check(!peer.HasBytes, "只有音频条目事件，仍不启动响应");
            peer.AudioCommitted("follow_audio_item");
            var request = peer.Next("response.create");
            Equal(3, Content(request).Length, "语音原图和补图装入同一消息");
            Equal("none", Object(request, "response")["conversation"], "沿用隔离响应");
            var inputItems = Items(Object(request, "response"), "input");
            Equal(2, inputItems.Length, "图片和音频引用共用单次响应");
            Equal("follow_audio_item", AsMap(inputItems[1])["id"], "引用本轮已确认的音频");
            Equal(original.View.token, Token(request), "语音和画面使用同一控件观察令牌");
            Finish(peer, request, "voice_follow", fixture.Window.FollowToken);
            peer.Next("conversation.item.delete");
            peer.AudioDeleted("follow_audio_item");
            Wait(() => live.Read().LinkStatus == RealtimeLink.Phase.Completed, "语音回复完成");
            Check(live.Read().Suggestion == null && fixture.Window.Dispatches == 0,
                "补图观察的令牌不能批准动作");
            live.StopMic();
            Wait(() => !live.MicrophoneBusy, "语音结束后释放合成采集");
            Check(live.Read().Requests == 1 && !peer.HasBytes, "整轮只发一个模型响应请求");
        }
    }

    static void VoiceEndAndCancelDuringSample()
    {
        using (var fixture = new Fixture(pcm: true))
        {
            var live = fixture.Live;
            var peer = fixture.Peer;
            live.StartPictureFollow(true);
            live.StartMic(true, includePicture: true);
            var input = Take(fixture.Input.Task);
            var release = Signal<bool>();
            fixture.Window.HoldFollow = release;
            input.Feed(3100, 65);
            peer.Next("input_audio_buffer.append");
            fixture.Window.Color = 240;
            try
            {
                Wait(() => fixture.Window.Samples == 1, "语音结束前有慢采样");
                input.Feed(0, 20);
                DrainTo(peer, "input_audio_buffer.commit");
                peer.AudioCommitted("late_picture_audio");
                peer.AudioItem("late_picture_audio");
                var request = peer.Next("response.create");
                Equal(2, Content(request).Length, "音频结束不等待正在进行的画面采样");
                release.TrySetResult(true);
                fixture.Window.HoldFollow = null;
                peer.Created(request, "interrupted_audio");
                live.Cancel();
                peer.Next("response.cancel");
                Finish(peer, request, "interrupted_audio", Token(request), created: true);
                peer.Next("conversation.item.delete");
                peer.AudioDeleted("late_picture_audio");
                Check(live.Read().Suggestion == null && live.Read().PictureFollow.SentPictures == 0,
                    "迟到帧和被打断的建议均作废");
                live.StopMic();
                Wait(() => !live.MicrophoneBusy, "打断后释放采集");
                Take(live.SendAsync("恢复到文字", None));
                request = peer.Next("response.create");
                Equal(1, Items(Object(request, "response"), "input").Length, "恢复后的回复没有旧音频引用");
                Finish(peer, request, "recovered_text", Token(request));
                Wait(() => live.Read().CanReview, "打断后可正常完成新轮");
            }
            finally { release.TrySetResult(true); }
        }
    }

    static void ExpiredObservation()
    {
        using (var fixture = new Fixture())
        {
            var live = fixture.Live;
            fixture.HoldRequests();
            fixture.Window.ObservationAge = TimeSpan.FromSeconds(44);
            live.StartPictureFollow(true);
            Take(live.SendAsync("观察即将过期", None));
            fixture.Window.Color = 240;
            Wait(() => live.Read().LinkStatus == RealtimeLink.Phase.Expired, "该轮观察令牌到期");
            fixture.ReleaseRequests();
            Thread.Sleep(300);
            Equal(0, live.Read().Requests, "过期观察与补图均没有发送");
            Check(!fixture.Peer.HasBytes && !live.Read().CanReview, "过期轮不可补图或审批");
        }
    }

    static void VoiceEndsBeforeObservation()
    {
        using (var fixture = new Fixture(pcm: true))
        {
            var live = fixture.Live;
            var peer = fixture.Peer;
            var release = Signal<bool>();
            fixture.Window.HoldObserve = release;
            try
            {
                live.StartMic(true, includePicture: true);
                var input = Take(fixture.Input.Task);
                input.Feed(3200, 8);
                input.Feed(0, 19);
                Wait(() => Volatile.Read(ref input.Reads) >= 27, "短句和尾部静音先于窗口读取结束");
                Check(!peer.HasBytes, "原观察完成前缓冲本轮短句");
                release.TrySetResult(true);
                DrainTo(peer, "input_audio_buffer.commit");
                peer.AudioCommitted("short_audio");
                peer.AudioItem("short_audio");
                var request = peer.Next("response.create");
                Equal(2, Content(request).Length, "短句结束后仍与同次观察的原图一起发送");
                Finish(peer, request, "short_reply", Token(request));
                peer.Next("conversation.item.delete");
                peer.AudioDeleted("short_audio");
                Wait(() => live.Read().CanReview, "短句完成且仍要求复核");
            }
            finally { release.TrySetResult(true); }
        }
    }

    static void WireBoundsAndStalePicture()
    {
        using (var service = new Loopback())
        {
            var opening = service.Connect(enableAudio: true);
            using (var peer = Handshake(service))
            using (var link = Take(opening))
            {
                peer.Rates(16);
                Wait(() => link.Read().RetryAfter > TimeSpan.Zero, "等待协议层限流");
                byte[] jpeg = FixtureJpeg(48);
                var observation = new RealtimeLink.Observation("fixture_follow_budget",
                    DateTime.UtcNow.AddSeconds(-5), Array.Empty<RealtimeLink.Control>());
                Reject<InvalidOperationException>(() => link.StartAudio("检查上传权限", observation, false, jpeg, true));
                Reject<InvalidOperationException>(() => link.StartAudio("检查图片权限", observation, true, jpeg, false));
                long turn = link.StartScoped("补图时限和字节测试", "", observation, false, jpeg, false, () => true, None);
                Check(!link.TryStagePicture(turn + 1, jpeg, DateTime.UtcNow), "拒绝其他轮次补图");
                Check(!link.TryStagePicture(turn, FixtureJpeg(400), DateTime.UtcNow), "补图尺寸上限");
                Check(!link.TryStagePicture(turn, new byte[65537], DateTime.UtcNow), "补图字节上限");
                Check(!link.TryStagePicture(turn, jpeg, DateTime.UtcNow.AddSeconds(-4)), "拒绝过期补图");
                Check(link.TryStagePicture(turn, jpeg, DateTime.UtcNow.AddMilliseconds(-2600)), "允许新鲜但即将过期的补图");
                Check(!link.TryStagePicture(turn, jpeg, DateTime.UtcNow), "连续暂存受频次限制");
                Thread.Sleep(500);
                peer.Rates(0, 1);
                var request = peer.Next("response.create");
                Equal(2, Content(request).Length, "响应发出前补图已过期则丢弃");
                Finish(peer, request, "expired_picture", Token(request));
                Wait(() => link.Read().Status == RealtimeLink.Phase.Completed, "过期补图不影响原轮完成");
                peer.Rates(16);
                Wait(() => link.Read().RetryAfter > TimeSpan.Zero, "续测暂存次数时暂停模型请求");
                observation = new RealtimeLink.Observation("fixture_follow_budget_next", DateTime.UtcNow,
                    Array.Empty<RealtimeLink.Control>());
                turn = link.StartScoped("检查会话补图额度", "", observation, false, jpeg, false, () => true, None);
                for (int i = 1; i < 8; i++)
                {
                    Thread.Sleep(RealtimeLink.FollowIntervalMs + 25);
                    Check(link.TryStagePicture(turn, jpeg, DateTime.UtcNow), "在额度内可合并本轮补图");
                }
                Check(!link.Read().FollowBudgetAvailable && !link.CanFollowPicture(turn), "达到会话暂存次数上限");
                peer.Rates(0, 1);
                request = peer.Next("response.create");
                Equal(3, Content(request).Length, "多次暂存仍只附加最后一张");
                Equal(1, link.Read().SentFollowPictures, "淘汰的暂存不会记为上传");
                Equal(jpeg.Length, link.Read().SentFollowBytes, "上传用量是补图 JPEG 原始字节");
                Finish(peer, request, "bounded_pictures", Token(request));
                Wait(() => link.Read().Status == RealtimeLink.Phase.Completed, "预算检查后会话正常结束");
                link.Dispose();
                Take(link.Completion);
            }
        }
    }

    static byte[] FixtureJpeg(int width)
    {
        var pixels = new byte[width * 8 * 4];
        var image = BitmapSource.Create(width, 8, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        return Native.Encode(image);
    }

    static void DrainTo(Peer peer, string expected)
    {
        for (int i = 0; i < 40; i++)
        {
            string type = (string)peer.Next(null)["type"];
            if (type == expected)
                return;
            Equal("input_audio_buffer.append", type, "先排空音频，再提交");
        }
        throw new InvalidOperationException("未收到预期的音频事件。");
    }

    static Dictionary<string, object> AsMap(object value) => (Dictionary<string, object>)value;
    static Dictionary<string, object> Object(Dictionary<string, object> value, string key) => AsMap(value[key]);
    static object[] Items(Dictionary<string, object> value, string key) => (object[])value[key];
    static object[] Content(Dictionary<string, object> request) =>
        Items(AsMap(Items(Object(request, "response"), "input")[0]), "content");
    static string Token(Dictionary<string, object> request) =>
        (string)AsMap(Json.Codec().DeserializeObject((string)AsMap(Content(request)[0])["text"]))["token"];
    static string Image(object part) => (string)AsMap(part)["image_url"];

    static void Finish(Peer peer, Dictionary<string, object> request, string response, string token, bool created = false)
    {
        if (!created)
            peer.Created(request, response);
        peer.Done(request, response, new object[]
        {
            new { type = "function_call", name = "propose_step", arguments = Json.Dump(new { token, op = "press", id = 1, text = "" }) }
        });
    }

    static TaskCompletionSource<T> Signal<T>() => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    static void Wait(Func<bool> predicate, string detail) => Check(SpinWait.SpinUntil(predicate, WaitTime), detail);
    static void Check(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException("断言失败：" + detail);
        Interlocked.Increment(ref assertions);
    }
    static void Equal(object expected, object actual, string detail) =>
        Check(Equals(expected, actual), detail + "（预期 " + expected + "，实际 " + actual + "）");
    static void Take(Task task)
    {
        Check(((IAsyncResult)task).AsyncWaitHandle.WaitOne(WaitTime), "夹具任务按时结束");
        task.GetAwaiter().GetResult();
    }
    static T Take<T>(Task<T> task)
    {
        Take((Task)task);
        return task.GetAwaiter().GetResult();
    }
    static void Reject<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T) { Interlocked.Increment(ref assertions); return; }
        throw new InvalidOperationException("预期异常：" + typeof(T).Name);
    }

    static Peer Handshake(Loopback service)
    {
        var peer = service.Accept();
        peer.Upgrade();
        peer.Send(new
        {
            type = "session.created",
            session = new
            {
                type = "realtime"
            }
        });
        var session = Object(peer.Next("session.update"), "session");
        peer.Send(new
        {
            type = "session.updated",
            session
        });
        return peer;
    }

    sealed class Fixture : IDisposable
    {
        readonly Loopback service = new Loopback();
        public readonly Peer Peer;
        public readonly LiveSession Live;
        public readonly FakeWindow Window;
        public readonly TaskCompletionSource<SyntheticInput> Input = Signal<SyntheticInput>();

        public Fixture(bool pictures = true, bool pcm = false)
        {
            Window = new FakeWindow { Picture = pictures };
            var options = new RealtimeLink.Options
            {
                Endpoint = service.Url,
                Model = "fixture",
                EnablePcm16Input = pcm,
                TurnTimeout = TimeSpan.FromSeconds(5)
            };
            var opening = LiveSession.ConnectAsync(options, Window, true, pictures, None, stop =>
            {
                var input = new SyntheticInput(stop);
                Input.TrySetResult(input);
                return input;
            }, TimeSpan.FromMinutes(1));
            Peer = Handshake(service);
            Live = Take(opening);
        }

        public void HoldRequests()
        {
            Peer.Rates(15);
            Wait(() => Live.Read().RetryAfter > TimeSpan.FromSeconds(10), "回环已暂停发送请求");
        }

        public void ReleaseRequests()
        {
            Peer.Rates(0, 1);
            Wait(() => Live.Read().RetryAfter == TimeSpan.Zero, "回环已释放发送队列");
        }

        public void Dispose()
        {
            Window.HoldFollow?.TrySetResult(true);
            Window.HoldObserve?.TrySetResult(true);
            Live.Dispose();
            Take(Live.Completion);
            Peer.Dispose();
            service.Dispose();
            Window.Dispose();
        }
    }

    sealed class FakeWindow : LiveSession.IWindow, LiveSession.IFollowWindow, IDisposable
    {
        readonly CancellationTokenSource revoked = new CancellationTokenSource();
        public Target Target { get; } = new Target { H = new IntPtr(9), Pid = 17, Start = 28 };
        public bool Strict => true;
        public bool Picture
        {
            get; set;
        }
        public CancellationToken Token => revoked.Token;
        volatile Frame last;
        public Frame Last => last;
        public string StopWarning => null;
        public volatile TaskCompletionSource<bool> HoldFollow;
        public volatile TaskCompletionSource<bool> HoldObserve;
        public int Samples, Dispatches;
        public volatile int Color = 80;
        public volatile string FollowToken;
        public TimeSpan ObservationAge;
        public bool IsValid() => !Token.IsCancellationRequested;

        public async Task<Frame> Observe(bool picture, CancellationToken ct)
        {
            var hold = HoldObserve;
            if (hold != null)
                await hold.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var frame = MakeFrame(picture);
            frame.View.created -= ObservationAge;
            last = frame;
            return frame;
        }

        public async Task<Frame> ObserveFollow(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var hold = HoldFollow;
            Interlocked.Increment(ref Samples);
            if (hold != null)
                await hold.Task.ConfigureAwait(false);
            var frame = MakeFrame(true);
            FollowToken = frame.View.token;
            return frame;
        }

        public async Task<Frame> Act(Frame expected, Step step, Func<Review, Task<bool>> ask, CancellationToken ct)
        {
            Check(ReferenceEquals(expected, last), "核对请求仍引用原始窗口帧");
            last = null;
            if (!await ask(new Review { Snapshot = expected }).ConfigureAwait(false))
                throw new OperationCanceledException();
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Dispatches);
            return await Observe(false, ct).ConfigureAwait(false);
        }

        Frame MakeFrame(bool picture)
        {
            const int width = 96, height = 64;
            var view = new View { target = Target };
            view.items.Add(new Item
            {
                id = 1,
                kind = "Button",
                name = "示例按钮",
                op = "press",
                direct = true,
                rid = "fixture_button",
                bounds = new Rect(4, 4, 48, 36)
            });
            if (picture)
            {
                var pixels = new byte[width * height * 4];
                byte color = (byte)Color;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i + 1] = color;
                    pixels[i + 3] = 255;
                }
                view.image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                view.image.Freeze();
            }
            return new Frame { View = view, Bounds = new Rect(0, 0, width, height) };
        }

        public void Revoke() => revoked.Cancel();
        public void Dispose() => revoked.Dispose();
    }

    sealed class SyntheticInput : LiveMicrophone.IInput
    {
        readonly WaitHandle stop;
        readonly AutoResetEvent available = new AutoResetEvent(false);
        readonly ConcurrentQueue<short> samples = new ConcurrentQueue<short>();
        public int Reads;

        public SyntheticInput(WaitHandle stop)
        {
            this.stop = stop;
        }
        public void Start()
        {
        }
        public void Feed(short sample, int count)
        {
            for (int i = 0; i < count; i++)
                samples.Enqueue(sample);
            available.Set();
        }
        public int Read(byte[] frame)
        {
            short sample;
            while (!samples.TryDequeue(out sample))
                if (WaitHandle.WaitAny(new[] { stop, available }) == 0)
                    return 0;
            if (stop.WaitOne(20))
                return 0;
            for (int i = 0; i < frame.Length; i += 2)
            {
                frame[i] = (byte)sample;
                frame[i + 1] = (byte)(sample >> 8);
            }
            Interlocked.Increment(ref Reads);
            return frame.Length;
        }
        public void Dispose() => available.Dispose();
    }
}
