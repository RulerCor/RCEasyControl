using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Loopback = RealtimeChecks.Loopback;
using Peer = RealtimeChecks.Peer;
using Phase = RealtimeLink.Phase;

static class LessonChannelChecks
{
    const int WaitMs = 6000;
    const string Question = "设置位于哪里？";
    const string ImagePrefix = "data:image/jpeg;base64,";
    static readonly Color Blue = Color.FromRgb(24, 70, 210);
    static readonly Color Green = Color.FromRgb(24, 180, 54);
    static readonly Color Red = Color.FromRgb(232, 32, 36);
    static readonly Color Yellow = Color.FromRgb(224, 190, 32);
    static int assertions;

    [STAThread]
    static int Main()
    {
        var timer = Stopwatch.StartNew();
        try
        {
            Run(ApprovalAndBounds);
            Run(RevocationDuringHandshake);
            Run(CropAndNewQuestion);
            Run(ExplanationWire);
            Run(FollowAndRates);
            Run(PauseAndBudget);
            Run(RevocationCancellationAndDisconnect);
            Run(ProviderRejectionAndTimeout);
            Run(PictureAndByteLimits);
            Console.WriteLine("LessonChannelChecks 通过 {0} 项断言，耗时 {1} ms。", assertions, timer.ElapsedMilliseconds);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static void Run(Action test)
    {
        test();
        Console.WriteLine("通过 " + test.Method.Name);
    }

    static void ApprovalAndBounds()
    {
        var frame = Solid(96, 72, Blue);
        using (var service = new Loopback())
        using (var stop = new CancellationTokenSource())
        {
            var options = Options(service);
            Reject<UnauthorizedAccessException>(() => Take(LessonChannel.Open(options, false, true, Question,
                frame, Int32Rect.Empty, () => true, stop.Token)));
            Reject<UnauthorizedAccessException>(() => Take(LessonChannel.Open(options, true, true, Question,
                frame, Int32Rect.Empty, null, stop.Token)));
            Reject<UnauthorizedAccessException>(() => Take(LessonChannel.Open(options, true, true, Question,
                frame, Int32Rect.Empty, () => false, stop.Token)));
            Reject<UnauthorizedAccessException>(() => Take(LessonChannel.Open(options, true, true, Question,
                frame, Int32Rect.Empty, () => true, CancellationToken.None)));
            options.EnablePcm16Input = true;
            Reject<UnauthorizedAccessException>(() => Take(Open(options, frame, stop.Token)));
            options.EnablePcm16Input = false;
            foreach (var box in new[]
            {
                new Int32Rect(-1, 0, 24, 24), new Int32Rect(0, -1, 24, 24),
                new Int32Rect(73, 0, 24, 24), new Int32Rect(0, 49, 24, 24),
                new Int32Rect(0, 0, 23, 24), new Int32Rect(2, 2, 0, 0),
                new Int32Rect(int.MaxValue, 0, 24, 24), new Int32Rect(0, 0, int.MaxValue, 24)
            })
                Reject<InvalidOperationException>(() => Take(Open(options, frame, stop.Token, box)));
            foreach (var prompt in new[] { "  ", new string('字', 1201) })
                Reject<ArgumentException>(() => Take(Open(options, frame, stop.Token, prompt: prompt)));
            var unfrozen = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgra32, null, new byte[4096], 128);
            Reject<InvalidOperationException>(() => Take(Open(options, unfrozen, stop.Token)));
            Reject<InvalidOperationException>(() => Take(Open(options, Solid(1441, 24, Blue), stop.Token)));
            stop.Cancel();
            Reject<OperationCanceledException>(() => Take(Open(options, frame, stop.Token)));
            Check(!service.Pending, "无授权、取消和坏输入均不会建立连接");
        }
    }

    static void RevocationDuringHandshake()
    {
        using (var service = new Loopback())
        using (var stop = new CancellationTokenSource())
        {
            int allowed = 1;
            var opening = Open(Options(service), Solid(32, 32, Blue), stop.Token,
                active: () => Volatile.Read(ref allowed) == 1);
            using (var peer = service.Accept())
            {
                var session = SessionUpdate(peer);
                Volatile.Write(ref allowed, 0);
                Acknowledge(peer, session);
                Reject<OperationCanceledException>(() => Take(opening));
                Wait(() => peer.IsDisconnected, "握手期间撤回后关闭，未发送提问或画面");
            }
        }
        using (var service = new Loopback())
        using (var stop = new CancellationTokenSource())
        {
            var opening = Open(Options(service), Solid(32, 32, Blue), stop.Token);
            using (var peer = service.Accept())
            {
                SessionUpdate(peer);
                stop.Cancel();
                Reject<OperationCanceledException>(() => Take(opening));
                Wait(() => peer.IsDisconnected, "握手期间取消时关闭，未发送提问或画面");
            }
        }
    }

    static void CropAndNewQuestion()
    {
        var region = new Int32Rect(49, 45, 72, 48);
        var frame = Frame(191, 139, (x, y) => !Contains(region, x, y) ? Red :
            x < region.X + 24 ? Blue : y < region.Y + 24 ? Green : Yellow);
        using (var first = new Fixture(frame, region, follow: false))
        {
            var request = first.Peer.Next("response.create");
            byte[] jpeg = Inspect(request, Question);
            var image = Decode(jpeg);
            Equal(72, image.PixelWidth, "线上 JPEG 裁切宽度");
            Equal(48, image.PixelHeight, "线上 JPEG 裁切高度");
            Near(Blue, image, 0, 0);
            Near(Blue, image, 0, 47);
            Near(Green, image, 71, 0);
            Near(Yellow, image, 71, 47);
            Equal(jpeg.Length, first.Channel.Payload, "累计实际 JPEG 字节数");
            Check(first.Channel.IsLatest(frame) && !first.Channel.Following, "单次讲解关联核对帧");
            Finish(first, request, "cropped", "在右上角。\r\n[[1000,0]]");
            Equal("在右上角。", LessonChannel.ReadCaption(first.Channel.Read().Text, out Point? mark), "提取纯文字");
            Equal(new Point(1, 0), mark, "二维坐标边界标记归一化");
            AfterGap();
            Check(!Take(first.Channel.Consider(Solid(191, 139, Yellow))) && !first.Peer.HasBytes,
                "单次授权在等待窗口结束后仍不跟随");
            first.Stop.Cancel();
            Equal(Phase.Closed, first.Channel.Read().Status, "改问前取消旧授权");
            Equal("", first.Channel.Read().Text, "取消后清除旧答案");
        }

        var scaledRegion = new Int32Rect(72, 36, 1296, 648);
        var scaled = Frame(1440, 720, (x, y) => Contains(scaledRegion, x, y) ? Green : Red);
        const string revision = "请解释右侧颜色的含义。";
        using (var revised = new Fixture(scaled, scaledRegion, prompt: revision))
        {
            var request = revised.Peer.Next("response.create");
            var jpeg = Decode(Inspect(request, revision));
            Equal(960, jpeg.PixelWidth, "缩放后的 JPEG 长边上限");
            Equal(480, jpeg.PixelHeight, "裁切后等比例缩放");
            Near(Green, jpeg, 0, 0);
            Near(Green, jpeg, 959, 479);
            Finish(revised, request, "revised", "这是合成的绿色区域。");
            Equal("这是合成的绿色区域。", LessonChannel.ReadCaption(revised.Channel.Read().Text, out var mark), "保留纯文字");
            Check(!mark.HasValue, "纯文字没有标记");
        }

        foreach (string suffix in new[] { "[[1001,10]]", "[[0,9999]]", "[[-1,5]]", "[[1.5,6]]", "[[1,2]] 续写", "[[1,2,3]]" })
        {
            LessonChannel.ReadCaption("示例\n" + suffix, out var mark);
            Check(!mark.HasValue, "非法坐标或不在结尾的标记不能绘制");
        }
        LessonChannel.ReadCaption("同一行 [[200,700]]", out var inline);
        Check(!inline.HasValue, "坐标须位于单独一行");
        Equal("", LessonChannel.ReadCaption(new string('字', 8193) + "\n[[0,0]]", out var oversized), "过滤超长回执");
        Check(!oversized.HasValue, "超长回执不绘制标记");
    }

    static void ExplanationWire()
    {
        using (var service = new Loopback())
        using (var stop = new CancellationTokenSource())
        {
            var options = Options(service);
            options.ExplanationOnly = true;
            options.EnablePcm16Input = true;
            Reject<ArgumentException>(() => Take(RealtimeLink.ConnectAsync(options, stop.Token)));
            Check(!service.Pending, "仅讲解模式和 PCM 互斥");
            options.EnablePcm16Input = false;
            var opening = RealtimeLink.ConnectAsync(options, stop.Token);
            using (var peer = service.Accept())
            {
                Acknowledge(peer, SessionUpdate(peer));
                using (var link = Take(opening))
                {
                    var frame = Native.Encode(Solid(64, 48, Blue));
                    var obs = Observation();
                    Reject<InvalidOperationException>(() => link.Start(Question, "", obs, true, frame, true));
                    Reject<InvalidOperationException>(() => link.Append("补充问题", obs, true));
                    Reject<InvalidOperationException>(() => link.Redirect("修改问题", obs, true, frame, true));
                    Reject<InvalidOperationException>(() => link.StartAudio(Question, obs, true));
                    Reject<InvalidOperationException>(() => link.AppendAudio(1, new byte[4800], true));
                    Reject<InvalidOperationException>(() => link.CommitAudio(1, true));
                    Reject<InvalidOperationException>(() => link.StartScoped(Question, "", obs, false, frame, true, () => true, CancellationToken.None));
                    Reject<InvalidOperationException>(() => link.StartScoped(Question, "", obs, false, frame, false, () => true, stop.Token));
                    Reject<InvalidOperationException>(() => link.StartScoped(Question, "", obs, false, null, true, () => true, stop.Token));
                    Reject<InvalidOperationException>(() => link.StartScoped(Question, "", obs, false, frame, true, null, stop.Token));
                    Reject<InvalidOperationException>(() => link.StartScoped(Question, "", Observation(new RealtimeLink.Control(1, "press", "示例")),
                        false, frame, true, () => true, stop.Token));
                    Reject<InvalidOperationException>(() => link.StartScoped(Question, "未核对的转写", obs, false, frame, true, () => true, stop.Token));
                    Check(!peer.HasBytes, "未授权入口无法写入内容");

                    peer.Rates(12);
                    Wait(() => link.Read().RetryAfter > TimeSpan.FromSeconds(9), "回环暂停发送队列");
                    int allowed = 1;
                    long turn = link.StartScoped(Question, "", obs, false, frame, true, () => Volatile.Read(ref allowed) == 1, stop.Token);
                    Check(!link.CanFollowPicture(turn), "仅讲解模式没有追加画面授权入口");
                    Check(!link.TryStagePicture(turn, frame, DateTime.UtcNow), "不允许将未经选定的第二张画面塞进请求");
                    Volatile.Write(ref allowed, 0);
                    peer.Rates(0, 1);
                    Wait(() => link.Read().Status == Phase.Rejected || link.Read().Status == Phase.Cancelled,
                        "排队后撤回授权，发送门拒绝整轮");
                    Equal(0, link.Read().Requests, "排队后撤回未发请求");
                    Check(!peer.HasBytes, "排队后不会补发文字或图片");

                    link.StartScoped(Question, "", Observation(), false, frame, true, () => true, stop.Token);
                    var request = peer.Next("response.create");
                    Inspect(request, Question);
                    peer.Created(request, "only_text");
                    peer.Send(new
                    {
                        type = "response.output_audio.delta",
                        response_id = "only_text",
                        delta = "AAAA"
                    });
                    peer.Send(new
                    {
                        type = "response.function_call_arguments.done",
                        response_id = "only_text",
                        arguments = "{}"
                    });
                    peer.Delta("only_text", "可见文字。", fragment: true);
                    Wait(() => link.Read().Text == "可见文字。", "仅显示文字增量");
                    peer.Done(request, "only_text", new[] { Message("可见文字。") });
                    Wait(() => link.Read().Status == Phase.Completed, "允许纯文字结果");
                    Equal(0, link.Read().SentAudioBytes, "讲解不发送 PCM");
                    Equal(0, link.Read().SentFollowPictures, "单轮只有一张选区图");
                    Check(link.Read().Proposal == null && !peer.HasBytes, "不解析或执行工具事件");

                    foreach (var output in new[]
                    {
                        new[] { Message("不得保留。"), (object)new { type = "function_call", name = "propose_step", arguments = "{}" } },
                        new object[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_audio", transcript = "不得显示。" } } } }
                    })
                    {
                        link.StartScoped(Question, "", Observation(), false, frame, true, () => true, stop.Token);
                        request = peer.Next("response.create");
                        peer.Created(request, "bad_output");
                        peer.Done(request, "bad_output", output);
                        Wait(() => link.Read().Status == Phase.Rejected, "含工具或音频的最终响应被拒绝");
                        Check(link.Read().Text == "" && link.Read().Proposal == null && !peer.HasBytes, "拒绝结果不显示、不执行");
                    }

                    Volatile.Write(ref allowed, 1);
                    link.StartScoped(Question, "", Observation(), false, frame, true, () => Volatile.Read(ref allowed) == 1, stop.Token);
                    request = peer.Next("response.create");
                    peer.Created(request, "cancelled");
                    peer.Delta("cancelled", "旧流式文字");
                    Wait(() => link.Read().Text == "旧流式文字", "取消前收到文字");
                    Volatile.Write(ref allowed, 0);
                    Equal("", link.Read().Text, "底层讲解授权撤回时立即清除旧文字");
                    var cancel = peer.Next("response.cancel");
                    Equal("cancelled", cancel["response_id"], "取消仅针对当前响应");
                    peer.Delta("cancelled", "迟到的增量");
                    peer.Done(request, "cancelled", new[] { Message("迟到的最终答案。\n[[0,0]]") });
                    Wait(() => link.Read().ChargedTokens == 72, "已处理迟到结果的计量");
                    Check(link.Read().Status == Phase.Cancelled && link.Read().Text == "" && link.Read().Proposal == null,
                        "迟到结果无法恢复已取消的轮次");
                }
            }
        }
    }

    static void FollowAndRates()
    {
        var region = new Int32Rect(17, 13, 48, 48);
        var first = Solid(88, 72, Blue);
        var identical = Solid(88, 72, Blue);
        var outside = Frame(88, 72, (x, y) => Contains(region, x, y) ? Blue : Red);
        var change = Frame(88, 72, (x, y) => Contains(region, x, y) ? Yellow : Red);
        using (var fixture = new Fixture(first, region))
        {
            var request = fixture.Peer.Next("response.create");
            AfterGap();
            Check(!Take(fixture.Channel.Consider(change)), "服务忙时不会排队旧图片");
            Finish(fixture, request, "first", "已看到蓝色。");
            fixture.Peer.Rates(15);
            Wait(() => fixture.Channel.Read().RetryAfter > TimeSpan.FromSeconds(10), "读取服务限速");
            Check(!Take(fixture.Channel.Consider(change)), "服务限速期间不跟随");
            fixture.Peer.Rates(0, 1);
            Wait(() => fixture.Channel.Read().RetryAfter == TimeSpan.Zero, "服务解除限速");
            Check(!Take(fixture.Channel.Consider(first)), "同一帧对象不发");
            Check(!Take(fixture.Channel.Consider(identical)), "不同对象的相同像素不发");
            AfterGap();
            Check(!Take(fixture.Channel.Consider(outside)), "选区之外所有像素变化也不发");
            Check(fixture.Channel.Submitted == 1 && fixture.Channel.Read().Requests == 1 && !fixture.Peer.HasBytes,
                "静态、限速及区域外变化均没有线路流量");
            AfterGap();
            var a = fixture.Channel.Consider(change);
            var b = fixture.Channel.Consider(change);
            Check(Take(a) != Take(b), "并发调用只能提交一张图");
            var next = fixture.Peer.Next("response.create");
            Near(Yellow, Decode(Inspect(next, Question)), 24, 24);
            fixture.Peer.Created(next, "changed");
            fixture.Peer.Delta("first", "上轮迟到的内容");
            fixture.Peer.Delta("changed", "区域已变化。");
            Wait(() => fixture.Channel.Read().Text == "区域已变化。", "上一轮增量不串入新轮");
            Finish(fixture, next, "changed", "区域已变化。", created: true);
            Check(!Take(fixture.Channel.Consider(first)) && !fixture.Peer.HasBytes, "上一张刚发送时，下一次变化也必须等待帧间隔");
            Check(fixture.Channel.IsLatest(change) && !fixture.Channel.IsLatest(first) && fixture.Channel.Read().Requests == 2,
                "仅最新发送帧可作为位置标注依据");
        }
    }

    static void PauseAndBudget()
    {
        var first = Solid(48, 48, Blue);
        var change = Solid(48, 48, Green);
        var third = Solid(48, 48, Yellow);
        using (var fixture = new Fixture(first, budget: 512))
        {
            var request = fixture.Peer.Next("response.create");
            Reject<InvalidOperationException>(() => fixture.Channel.Resume(true));
            Finish(fixture, request, "half", "已用一半。", input: 249);
            Equal(256L, fixture.Channel.Read().ChargedTokens, "恰好半额触发暂停");
            Check(fixture.Channel.RequiresResume, "过半需要明确确认");
            AfterGap();
            Reject<InvalidOperationException>(() => fixture.Channel.Resume(false));
            Check(!Take(fixture.Channel.Consider(change)) && !fixture.Peer.HasBytes, "未确认恢复时没有线路流量");
            fixture.Channel.Resume(true);
            Check(!fixture.Channel.RequiresResume, "同一讲解只确认一次");
            Reject<InvalidOperationException>(() => fixture.Channel.Resume(true));
            Check(Take(fixture.Channel.Consider(change)), "确认恢复后可发变化选区");
            request = fixture.Peer.Next("response.create");
            Finish(fixture, request, "budget", "已到会话上限。", input: 249);
            Equal(512L, fixture.Channel.Read().ChargedTokens, "计量达到会话硬上限");
            AfterGap();
            Check(!Take(fixture.Channel.Consider(third)) && !fixture.Peer.HasBytes, "硬上限拒发后续变化");
            Reject<InvalidOperationException>(() => fixture.Channel.Resume(true));
        }
    }

    static void RevocationCancellationAndDisconnect()
    {
        var frame = Solid(48, 48, Blue);
        var change = Solid(48, 48, Red);
        using (var fixture = new Fixture(frame))
        {
            var request = fixture.Peer.Next("response.create");
            fixture.Peer.Created(request, "revoked");
            fixture.Peer.Delta("revoked", "撤回前的文字");
            Wait(() => fixture.Channel.Read().Text == "撤回前的文字", "撤回前存在流式答案");
            fixture.Revoke();
            var state = fixture.Channel.Read();
            Check(state.Status == Phase.Closed && state.Text == "" && state.Proposal == null, "撤回后清除已生成的答复并关闭");
            Wait(() => fixture.Peer.IsDisconnected, "撤回关闭网络连接");
            Check(!fixture.Channel.IsLatest(frame) && !Take(fixture.Channel.Consider(change)), "撤回后作废旧帧，禁止继续发送");
        }
        using (var fixture = new Fixture(frame))
        {
            var request = fixture.Peer.Next("response.create");
            fixture.Peer.Created(request, "cancelled");
            fixture.Peer.Delta("cancelled", "取消前的文字");
            Wait(() => fixture.Channel.Read().Text == "取消前的文字", "取消前存在流式答案");
            fixture.Stop.Cancel();
            Wait(() => fixture.Peer.IsDisconnected, "取消令牌主动断开连接");
            var state = fixture.Channel.Read();
            Check(state.Status == Phase.Closed && state.Text == "" && !fixture.Channel.CanSend, "取消后不再展示或发送");
        }
        using (var fixture = new Fixture(frame))
        {
            var request = fixture.Peer.Next("response.create");
            fixture.Peer.Created(request, "broken");
            fixture.Peer.Delta("broken", "未完成文字");
            Wait(() => fixture.Channel.Read().Text == "未完成文字", "断开前存在未完成答案");
            fixture.Peer.Dispose();
            Wait(() => fixture.Channel.Read().Status == Phase.Closed, "回环连接被异常中断");
            Check(!fixture.Channel.CanSend && !Take(fixture.Channel.Consider(change)), "连接断开后禁止再次提交");
            Check(fixture.Channel.Read().Text == "" && fixture.Channel.Read().Proposal == null, "断开后清除未完成答案");
        }
        using (var fixture = new Fixture(frame))
        {
            fixture.Peer.Next("response.create");
            fixture.Peer.Send(new
            {
                type = "response.created",
                response = new
                {
                    id = "foreign",
                    status = "in_progress",
                    metadata = new
                    {
                        turn = "foreign_turn"
                    }
                }
            });
            Wait(() => fixture.Channel.Read().Status == Phase.Closed, "轮次标记不匹配时断开");
            Check(!fixture.Channel.CanSend && fixture.Channel.Read().Text == "", "错轮回复无法进入讲解");
        }
        using (var fixture = new Fixture(frame))
        {
            var request = fixture.Peer.Next("response.create");
            Finish(fixture, request, "resized", "等待新画面。");
            Reject<InvalidOperationException>(() => Take(fixture.Channel.Consider(Solid(48, 49, Red))));
            Wait(() => fixture.Peer.IsDisconnected, "画面尺寸改变后重新核对授权");
        }
    }

    static void ProviderRejectionAndTimeout()
    {
        var frame = Solid(48, 48, Blue);
        var change = Solid(48, 48, Yellow);
        using (var fixture = new Fixture(frame))
        {
            var request = fixture.Peer.Next("response.create");
            fixture.Peer.Error(request, "rate_limit_exceeded");
            Wait(() => fixture.Channel.Read().Status == Phase.RateLimited, "接收服务限速错误");
            Check(fixture.Channel.Read().RetryAfter > TimeSpan.Zero && !Take(fixture.Channel.Consider(change)), "服务退避期间不提交");
            Equal(8192L, fixture.Channel.Read().ChargedTokens, "服务无用量回执时保守计量");
            Wait(() => fixture.Channel.Read().RetryAfter == TimeSpan.Zero, "限速错误的退避到期");
            Check(Take(fixture.Channel.Consider(change)), "限速恢复后允许新变化帧");
            request = fixture.Peer.Next("response.create");
            Near(Yellow, Decode(Inspect(request, Question)), 24, 24);
            Finish(fixture, request, "recovered", "已恢复。");
        }
        using (var fixture = new Fixture(frame, turnTimeout: TimeSpan.FromMilliseconds(500)))
        {
            var request = fixture.Peer.Next("response.create");
            fixture.Peer.Created(request, "slow");
            var cancel = fixture.Peer.Next("response.cancel");
            Equal("slow", cancel["response_id"], "讲解沿用调用方设置的本轮时限");
            fixture.Peer.Done(request, "slow", new[] { Message("超时旧结果\n[[5,5]]") });
            Wait(() => fixture.Channel.Read().ChargedTokens == 18, "超时响应只结算用量");
            Check(fixture.Channel.Read().Status == Phase.Expired && fixture.Channel.Read().Text == "", "超时回复不可显示");
        }
    }

    static void PictureAndByteLimits()
    {
        var maxPictures = Task.Run(PictureLimit);
        try
        {
            ByteLimits();
        }
        finally { Take(maxPictures, 45000); }
    }

    static void PictureLimit()
    {
        var a = Solid(32, 32, Blue);
        var b = Solid(32, 32, Green);
        using (var fixture = new Fixture(a))
        {
            for (var i = 0; i < LessonChannel.MaxPictures; i++)
            {
                if (i > 0)
                {
                    AfterGap();
                    Check(Take(fixture.Channel.Consider(i % 2 == 0 ? a : b)), "上限以内允许下一图");
                }
                Finish(fixture, fixture.Peer.Next("response.create"), "picture_" + i, "清晰。");
            }
            Equal(20, fixture.Channel.Read().Requests, "二十张画面的实际线路请求");
            AfterGap();
            Check(fixture.Channel.Full && !Take(fixture.Channel.Consider(a)) && !fixture.Peer.HasBytes, "第二十一张画面不可发送");
        }
    }

    static void ByteLimits()
    {
        var oversized = Noise(960, 960, 9);
        Check(Native.Encode(oversized).Length > 512 * 1024, "单图字节夹具确实超过 512 KiB");
        using (var service = new Loopback())
        using (var stop = new CancellationTokenSource())
        {
            var opening = Open(Options(service), oversized, stop.Token);
            using (var peer = service.Accept())
            {
                Acknowledge(peer, SessionUpdate(peer));
                Reject<InvalidOperationException>(() => Take(opening));
                Wait(() => peer.IsDisconnected, "单图超出限额时未发送并关闭");
            }
        }
        var a = Noise(720, 720, 10);
        var b = Noise(720, 720, 11);
        var low = Solid(720, 720, Yellow);
        using (var fixture = new Fixture(a))
        {
            int payload = 0;
            for (int i = 0; i < LessonChannel.MaxPictures; i++)
            {
                if (i > 0)
                {
                    AfterGap();
                    var input = i % 2 == 0 ? a : b;
                    if (Native.Encode(input).Length > LessonChannel.MaxBytes - payload)
                    {
                        Reject<InvalidOperationException>(() => Take(fixture.Channel.Consider(input)));
                        Equal(i, fixture.Channel.Submitted, "拒绝超额图不占用张数");
                        Equal(payload, fixture.Channel.Payload, "拒绝超额图不增加流量");
                        Check(!fixture.Peer.HasBytes, "累计超出 3 MiB 的本帧未外发");
                        AfterGap();
                        Check(Take(fixture.Channel.Consider(low)), "同尺寸低流量帧仍可使用剩余额度");
                        payload += Inspect(fixture.Peer.Next("response.create"), Question).Length;
                        Check(payload <= LessonChannel.MaxBytes && fixture.Channel.Payload == payload, "线上 JPEG 累计不越额");
                        return;
                    }
                    Check(Take(fixture.Channel.Consider(input)), "剩余额度足够时跟随");
                }
                var request = fixture.Peer.Next("response.create");
                payload += Inspect(request, Question).Length;
                Finish(fixture, request, "bytes_" + i, "清晰。");
            }
            throw new InvalidOperationException("夹具未触发字节上限。");
        }
    }

    static RealtimeLink.Options Options(Loopback service, int budget = 32000, TimeSpan? turnTimeout = null) =>
        new RealtimeLink.Options
        {
            Endpoint = service.Url,
            Model = "fixture",
            SessionTokenBudget = budget,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            TurnTimeout = turnTimeout ?? TimeSpan.FromSeconds(10)
        };

    static Task<LessonChannel> Open(RealtimeLink.Options options, BitmapSource frame, CancellationToken stop,
        Int32Rect region = default, string prompt = Question, bool follow = true, Func<bool> active = null) =>
        LessonChannel.Open(options, true, follow, prompt, frame, region, active ?? (() => true), stop);

    static Dictionary<string, object> SessionUpdate(Peer peer)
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
        var modalities = (object[])session["output_modalities"];
        Check(modalities.Length == 1 && Equals("text", modalities[0]), "会话只请求文字输出");
        Check(!session.ContainsKey("audio") && !session.ContainsKey("tools"), "会话不配置音频或工具");
        Check(((string)session["instructions"]).Contains("[[x,y]]"), "会话配置讲解坐标协议");
        return session;
    }

    static void Acknowledge(Peer peer, Dictionary<string, object> session) => peer.Send(new { type = "session.updated", session });

    static byte[] Inspect(Dictionary<string, object> request, string prompt)
    {
        var response = Map(request["response"]);
        Equal("none", response["conversation"], "讲解每轮使用独立上下文");
        Equal("none", response["tool_choice"], "讲解明确禁止工具调用");
        Equal(0, ((object[])response["tools"]).Length, "讲解不声明任何工具");
        Equal(512, response["max_output_tokens"], "讲解请求固定输出限额");
        var outputs = (object[])response["output_modalities"];
        Check(outputs.Length == 1 && Equals("text", outputs[0]), "本轮仅文字输出");
        var input = (object[])response["input"];
        Equal(1, input.Length, "本轮只有一条用户输入且无音频引用");
        var parts = (object[])Map(input[0])["content"];
        Equal(2, parts.Length, "本轮只发问题与一张选区图");
        Equal("input_text", Map(parts[0])["type"], "第一部分为文字输入");
        var payload = Map(Json.Codec().DeserializeObject((string)Map(parts[0])["text"]));
        Equal(prompt, payload["direction"], "服务只收到本次核对的问题");
        Equal("", payload["transcript"], "不发送转写");
        Equal(0, ((object[])payload["controls"]).Length, "不发送控件信息");
        Equal("input_image", Map(parts[1])["type"], "第二部分为画面输入");
        var url = (string)Map(parts[1])["image_url"];
        Check(url.StartsWith(ImagePrefix, StringComparison.Ordinal), "线上图像为 JPEG");
        return Convert.FromBase64String(url.Substring(ImagePrefix.Length));
    }

    static void Finish(Fixture fixture, Dictionary<string, object> request, string id, string caption, int input = 11, bool created = false)
    {
        if (!created)
            fixture.Peer.Created(request, id);
        fixture.Peer.Done(request, id, new[] { Message(caption) }, input);
        Wait(() => fixture.Channel.Read().Status == Phase.Completed, "完成本轮讲解");
        Equal(caption, fixture.Channel.Read().Text, "显示本轮答案");
    }

    static RealtimeLink.Observation Observation(params RealtimeLink.Control[] controls) =>
        new RealtimeLink.Observation(Guid.NewGuid().ToString("N"), DateTime.UtcNow, controls);

    static object Message(string text) => new
    {
        type = "message",
        role = "assistant",
        id = "text_item",
        content = new[] { new { type = "output_text", text } }
    };

    static bool Contains(Int32Rect box, int x, int y) => x >= box.X && x < box.X + box.Width && y >= box.Y && y < box.Y + box.Height;

    static BitmapSource Solid(int width, int height, Color color) => Frame(width, height, (x, y) => color);

    static BitmapSource Frame(int width, int height, Func<int, int, Color> color)
    {
        var pixels = new byte[width * height * 4];
        int offset = 0;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var c = color(x, y);
                pixels[offset++] = c.B;
                pixels[offset++] = c.G;
                pixels[offset++] = c.R;
                pixels[offset++] = 255;
            }
        return Freeze(width, height, pixels);
    }

    static BitmapSource Noise(int width, int height, int seed)
    {
        var pixels = new byte[width * height * 4];
        new Random(seed).NextBytes(pixels);
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        return Freeze(width, height, pixels);
    }

    static BitmapSource Freeze(int width, int height, byte[] pixels)
    {
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        return frame;
    }

    static BitmapSource Decode(byte[] bytes)
    {
        using (var stream = new MemoryStream(bytes, writable: false))
            return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
    }

    static void Near(Color expected, BitmapSource image, int x, int y)
    {
        var rgb = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        rgb.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        Check(Math.Abs(expected.B - pixel[0]) <= 15 && Math.Abs(expected.G - pixel[1]) <= 15 &&
            Math.Abs(expected.R - pixel[2]) <= 15, "解码像素符合选区内合成颜色");
    }

    static Dictionary<string, object> Map(object value) => (Dictionary<string, object>)value;
    static void AfterGap() => Thread.Sleep(LessonChannel.MinGap + 60);
    static void Wait(Func<bool> condition, string message) => Check(SpinWait.SpinUntil(condition, WaitMs), message);
    static void Equal(object expected, object actual, string message) => Check(Equals(expected, actual),
        message + "（预期 " + expected + "，实际 " + actual + "）");

    static void Check(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException("断言失败：" + message);
        Interlocked.Increment(ref assertions);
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

    static void Take(Task task, int waitMs = WaitMs)
    {
        if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(waitMs))
            throw new TimeoutException("夹具等待超时。");
        task.GetAwaiter().GetResult();
    }

    static T Take<T>(Task<T> task)
    {
        Take((Task)task);
        return task.GetAwaiter().GetResult();
    }

    sealed class Fixture : IDisposable
    {
        readonly Loopback service = new Loopback();
        int allowed = 1;
        internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
        internal readonly Peer Peer;
        internal readonly LessonChannel Channel;

        internal Fixture(BitmapSource frame, Int32Rect region = default, int budget = 32000, bool follow = true,
            string prompt = Question, TimeSpan? turnTimeout = null)
        {
            try
            {
                var opening = Open(Options(service, budget, turnTimeout), frame, Stop.Token, region, prompt,
                    follow, () => Volatile.Read(ref allowed) == 1);
                Peer = service.Accept();
                Acknowledge(Peer, SessionUpdate(Peer));
                Channel = Take(opening);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Revoke() => Volatile.Write(ref allowed, 0);

        public void Dispose()
        {
            Stop.Cancel();
            Channel?.Dispose();
            Peer?.Dispose();
            service.Dispose();
            Stop.Dispose();
        }
    }
}
