using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class RealtimeChecks
{
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    const int TestWait = 6000;
    static int assertions;

    static int Main()
    {
        var timer = Stopwatch.StartNew();
        try
        {
            EndpointsAndHandshake();
            TextImageAndSuggestion();
            InterruptionsAndCoalescing();
            InvalidSuggestions();
            LimitsAndFreshness();
            FailuresAndDisconnect();
            AudioConfigurationAndCommit();
            AudioInterruptions();
            AudioBounds();
            Console.WriteLine("RealtimeChecks 通过 {0} 项断言，耗时 {1} ms。", assertions, timer.ElapsedMilliseconds);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static void EndpointsAndHandshake()
    {
        Equal("127.0.0.1", RealtimeLink.ResolveEndpoint("ws://localhost:7412/v1/realtime", "fixture", "").Host, "明文限定回环");
        Equal("wss", RealtimeLink.ResolveEndpoint("wss://api.openai.com/v1/realtime", "gpt-realtime", "").Scheme, "公开地址格式");
        Equal("ws", RealtimeLink.ResolveEndpoint("ws://[::1]/v1/realtime", "fixture", "").Scheme, "IPv6 回环格式");
        foreach (string url in new[]
        {
            "ws://example.invalid/v1/realtime", "https://example.invalid/v1/realtime",
            "wss://name@example.invalid/v1/realtime", "wss://example.invalid/v1/realtime?x=y",
            "wss://example.invalid/v1/realtime#x", "wss://example.invalid/v1/%72ealtime", "wss://example.invalid/v1/other",
            "wss://example.invalid/v1/realtime\r\n", "wss:///v1/realtime"
        })
            Reject<ArgumentException>(() => RealtimeLink.ResolveEndpoint(url, "fixture", ""));
        Reject<ArgumentException>(() => RealtimeLink.ResolveEndpoint("ws://127.0.0.1/v1/realtime", "fixture", "fixture-key"));
        Reject<ArgumentException>(() => RealtimeLink.ResolveEndpoint("wss://example.invalid/v1/realtime", "bad&model", ""));
        Reject<ArgumentException>(() => RealtimeLink.ResolveEndpoint("wss://example.invalid/v1/realtime", "fixture", "header\nvalue"));
        Reject<ArgumentException>(() => RealtimeLink.ResolveEndpoint("wss://fixture-key.example/v1/realtime", "fixture", "FIXTURE-KEY"));
        using (var source = new Loopback())
        using (var target = new Loopback())
        {
            var opening = source.Connect();
            using (var peer = source.Accept())
            {
                peer.ReadUpgrade();
                peer.WriteAscii("HTTP/1.1 307 Temporary Redirect\r\nLocation: " + target.Url + "\r\nContent-Length: 0\r\n\r\n");
                FixedError(() => Take(opening), "握手");
                Check(!target.Pending, "不跟随重定向");
            }
        }
        using (var source = new Loopback())
        {
            var opening = source.Connect();
            using (var peer = source.Accept())
            {
                peer.ReadUpgrade();
                peer.WriteAscii("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: invalid\r\n\r\n");
                FixedError(() => Take(opening), "协议");
            }
        }
        using (var source = new Loopback())
        {
            var opening = source.Connect(connectMilliseconds: 250);
            using (var peer = source.Accept())
            {
                peer.ReadUpgrade();
                FixedError(() => Take(opening), "超时");
            }
        }
        using (var source = new Loopback())
        using (var stop = new CancellationTokenSource())
        {
            var opening = source.Connect(stop: stop.Token);
            using (var peer = source.Accept())
            {
                peer.ReadUpgrade();
                stop.Cancel();
                Reject<OperationCanceledException>(() => Take(opening));
            }
        }
    }

    static void TextImageAndSuggestion()
    {
        using (var fixture = new Live())
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("sample_token_01");
            byte[] jpeg = TinyJpeg();
            string original = Convert.ToBase64String(jpeg);
            Reject<InvalidOperationException>(() => link.Start("查看", "", obs, false));
            Reject<InvalidOperationException>(() => link.Start("查看", "", obs, true, jpeg));
            Reject<ArgumentException>(() => link.Start("查看", "", obs, true, new byte[512 * 1024 + 1], true));
            Reject<ArgumentException>(() => link.Start("查看", "", obs, true, new byte[] { 255, 216, 255, 217 }, true));
            Reject<ArgumentException>(() => link.Start("查看", "", obs, true, AddComment(jpeg), true));
            Reject<ArgumentException>(() => link.Start("查看", "密钥: sample", obs, true));
            Reject<ArgumentException>(() => link.Start("查看", "fixture@example.invalid", obs, true));
            Reject<ArgumentException>(() => link.Start("查看", new string('字', 6001), obs, true));
            Reject<ArgumentException>(() => link.Start("查看", "\uD800", obs, true));
            Reject<InvalidOperationException>(() => link.Start("查看", "", Observe("fixture_future", DateTime.UtcNow.AddMinutes(1)), true));
            Check(!peer.HasBytes, "拒绝项没有网路写入");

            long turn = link.Start("检查设置", "请查看示例", obs, true, jpeg, true);
            jpeg[0] = 0;
            var request = peer.Next("response.create");
            var response = Object(request, "response");
            var content = Parts(response);
            Equal("none", Get(response, "conversation"), "单轮独立上下文");
            Equal("text", List(response, "output_modalities")[0], "只请求文字输出");
            Equal(512, Get(response, "max_output_tokens"), "服务侧输出上限");
            Equal("propose_step", Get((Dictionary<string, object>)List(response, "tools")[0], "name"), "只声明建议工具");
            Equal("input_image", Get(content[1], "type"), "公开画面类型");
            Equal("data:image/jpeg;base64," + original, Get(content[1], "image_url"), "发送经授权的 JPEG 副本");
            Equal("请查看示例", Get(Payload(response), "transcript"), "发送本地转写");
            Equal(obs.Token, Get(Payload(response), "token"), "发送观察令牌");
            Reject<ArgumentException>(() => link.Append("再看一下", obs, true, TinyJpeg(), true));
            peer.Created(request, "first");
            peer.Delta("first", "目前", true);
            Wait(() => link.Read().Text == "目前", "收到 UTF-8 分片增量");
            Equal(turn, link.Read().Turn, "流式文字归属当前轮");
            peer.Send(new
            {
                type = "response.function_call_arguments.done",
                response_id = "first",
                arguments = Proposal(obs.Token, "press", 1, "")
            });
            Check(link.Read().Proposal == null, "参数早到不会发布建议");
            peer.Delta("first", "可以继续。");
            peer.Done(request, "first", new[] { Message("目前可以继续。"), Call(Proposal(obs.Token, "press", 1, "")) });
            Wait(() => link.Read().Status == RealtimeLink.Phase.Completed, "收到最终文本和建议");
            var state = link.Read();
            Equal("目前可以继续。", state.Text, "最终文本");
            Equal(1, state.Proposal?.Id, "建议匹配允许的控件");
            Equal("press", state.Proposal?.Op, "建议匹配允许的操作");
            Check(link.IsCurrent(state.Proposal, obs.Token), "调用方当前令牌有效");
            Check(!link.IsCurrent(state.Proposal, "new_token_02"), "调用方令牌不符");
            Equal(11L, state.ReportedInputTokens, "输入用量");
            Equal(7L, state.ReportedOutputTokens, "输出用量");
            Equal(18L, state.ChargedTokens, "累计用量");
            Check(!peer.HasBytes, "建议未自动应答或执行");
            link.Cancel();
            Check(!link.IsCurrent(state.Proposal, obs.Token), "取消立即使建议失效");
        }
    }

    static void InterruptionsAndCoalescing()
    {
        using (var fixture = new Live())
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("interrupt_token");
            link.Start("先检查状态", "第一段", obs, true, TinyJpeg(), true);
            var first = peer.Next("response.create");
            peer.Created(first, "old");
            peer.Delta("old", "旧输出");
            Wait(() => link.Read().Text == "旧输出", "第一轮文字");
            long appended = link.Append("补充一", obs, true);
            var cancel = peer.Next("response.cancel");
            Equal("old", Get(cancel, "response_id"), "补充中断指定响应");
            Check(link.Read().Text == "", "补充后抑制旧文字");
            long last = link.Append("补充二", obs, true);
            Check(last > appended, "追加返回新的轮次");
            peer.Delta("old", "过时");
            peer.Done(first, "old", new[] { Call(Proposal(obs.Token, "press", 1, "")) });
            peer.Error(cancel, "response_cancel_not_active");
            var second = peer.Next("response.create");
            var response = Object(second, "response");
            Equal("第一段\n补充一\n补充二", Get(Payload(response), "transcript"), "逐段保留文字并合并排队响应");
            Equal(1, Parts(response).Length, "补充不重传旧 JPEG");
            Check(link.Read().Proposal == null, "过时结果未发布");

            var newer = Observe("new_direction_token");
            long redirected = link.Redirect("改为只说明状态", newer, true);
            Check(redirected > last, "改向返回新的轮次");
            Check(!peer.HasBytes, "等待 server response ID 后才发取消");
            peer.Created(second, "second");
            Equal("second", Get(peer.Next("response.cancel"), "response_id"), "抵达 ID 后取消指定响应");
            peer.Done(second, "second", new object[0], status: "cancelled");

            var third = peer.Next("response.create");
            Equal("改为只说明状态", Get(Payload(Object(third, "response")), "direction"), "改向替换用户指令");
            Equal("", Get(Payload(Object(third, "response")), "transcript"), "改向清除旧转写");
            Equal(newer.Token, Get(Payload(Object(third, "response")), "token"), "改向使用新观察");
            Reject<InvalidOperationException>(() => link.Append("旧观察", obs, true));
            Reject<InvalidOperationException>(() => link.Append("重复令牌", Observe(newer.Token), true));
            peer.Created(third, "third");
            link.Cancel();
            Equal(RealtimeLink.Phase.Cancelled, link.Read().Status, "本地立即取消");
            Equal("third", Get(peer.Next("response.cancel"), "response_id"), "显式取消");
            peer.Done(third, "third", new[] { Call(Proposal(newer.Token, "press", 1, "")) });
            Wait(() => link.Read().ChargedTokens == 54, "被替换和取消的响应仍计用量");
            Check(!peer.HasBytes && link.Read().Proposal == null, "取消不恢复队列或建议");
        }
    }

    static void InvalidSuggestions()
    {
        using (var fixture = new Live())
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("validate_token");
            foreach (string arguments in new[]
            {
                Proposal("wrong_token", "press", 1, ""),
                Proposal(obs.Token, "press", 8, ""),
                Proposal(obs.Token, "select", 1, ""),
                Proposal(obs.Token, "press", 1, "附加参数"),
                Proposal(obs.Token, "set", 2, "密码=示例"),
                Proposal(obs.Token, "range", 3, "10.01"),
                Proposal(obs.Token, "range", 3, "1e1"),
                Proposal(obs.Token, "point", 0, "click @0,0"),
                Proposal(obs.Token, "done", 0, " "),
                "{\"token\":\"validate_token\",\"op\":\"press\",\"id\":1,\"id\":1}",
                "{\"token\":\"validate_token\",\"op\":\"press\",\"id\":1,\"text\":\"\",\"extra\":0}",
                "{\"token\":\"validate_token\",\"op\":\"set\",\"id\":2,\"text\":\"\\uD800\"}"
            })
            {
                long turn = link.Start("核对建议", "", obs, true);
                var request = peer.Next("response.create");
                peer.Created(request, "validate");
                peer.Done(request, "validate", new[] { Call(arguments) });
                Wait(() => link.Read().Turn == turn && link.Read().Status == RealtimeLink.Phase.Completed, "不合规建议仍完成通道响应");
                Check(link.Read().Proposal == null && link.Read().Notice.Length > 0, "拒绝不合规建议 " + arguments);
            }
            link.Start("核对数值", "", obs, true);
            var valid = peer.Next("response.create");
            peer.Created(valid, "valid");
            peer.Done(valid, "valid", new[] { Call(Proposal(obs.Token, "range", 3, "9.5")) });
            Wait(() => link.Read().Proposal != null, "允许范围内的十进制数");
            Equal("9.5", link.Read().Proposal.Text, "保留建议参数");
            Check(!peer.HasBytes, "校验没有执行工具调用");
        }
    }

    static void LimitsAndFreshness()
    {
        using (var fixture = new Live())
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            peer.Rates(2);
            Wait(() => link.Read().RetryAfter > TimeSpan.FromMilliseconds(800), "观察公开速率信息");
            Reject<InvalidOperationException>(() => link.Start("查看", "", Observe("expired_token", DateTime.UtcNow.AddSeconds(-46)), true));
            var nearExpiry = Observe("near_expiry_token", DateTime.UtcNow.AddMilliseconds(-44500));
            link.Start("即将过期", "", nearExpiry, true);
            Wait(() => link.Read().Status == RealtimeLink.Phase.Expired, "速率等待时观察过期");
            Check(!peer.HasBytes, "队列中过期的输入未发送");

            var obs = Observe("rate_limited_token");
            link.Start("等待服务额度", "", obs, true);
            Check(link.Read().RetryAfter > TimeSpan.Zero && !peer.HasBytes, "速率等待保持排队");
            peer.Rates(0, 1);
            var request = peer.Next("response.create");
            peer.Created(request, "rate");
            peer.Done(request, "rate", new[] { Message("已完成") });
            Wait(() => link.Read().Status == RealtimeLink.Phase.Completed, "速率恢复后继续");
        }
        using (var fixture = new Live(budget: 512))
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("budget_fixture_token");
            link.Start("查看消耗", "", obs, true);
            var request = peer.Next("response.create");
            peer.Created(request, "budget");
            link.Append("已经排队的输入", obs, true);
            peer.Next("response.cancel");
            peer.Done(request, "budget", new object[0], input: 600, status: "cancelled");
            Wait(() => link.Read().Status == RealtimeLink.Phase.BudgetExceeded, "累计用量阻止待发送响应");
            Equal(607L, link.Read().ChargedTokens, "取消响应也计用量");
            Reject<InvalidOperationException>(() => link.Start("达到上限", "", obs, true));
            Check(!peer.HasBytes, "超额后没有新响应请求");
        }
        using (var fixture = new Live(turnMilliseconds: 500))
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("deadline_fixture_token");
            link.Start("待超时", "", obs, true);
            var request = peer.Next("response.create");
            peer.Created(request, "deadline");
            Equal("deadline", Get(peer.Next("response.cancel"), "response_id"), "响应时限触发取消");
            peer.Done(request, "deadline", new[] { Call(Proposal(obs.Token, "press", 1, "")) });
            Wait(() => link.Read().ChargedTokens == 18, "迟到结果只计用量");
            Check(link.Read().Status == RealtimeLink.Phase.Expired && link.Read().Proposal == null, "迟到建议不显示");
        }
        using (var fixture = new Live())
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("proposal_expiry_token", DateTime.UtcNow.AddMilliseconds(-43800));
            link.Start("查验时效", "", obs, true);
            var request = peer.Next("response.create");
            peer.Created(request, "expiry");
            peer.Done(request, "expiry", new[] { Call(Proposal(obs.Token, "press", 1, "")) });
            Wait(() => link.Read().Proposal != null, "过期前有建议");
            var proposal = link.Read().Proposal;
            Wait(() => link.Read().Status == RealtimeLink.Phase.Expired, "完成后观察仍会过期");
            Check(!link.IsCurrent(proposal, obs.Token), "过期建议无法重新使用");
        }
    }

    static void FailuresAndDisconnect()
    {
        using (var fixture = new Live())
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            link.Start("检查失败提示", "", Observe("error_fixture_token"), true);
            var request = peer.Next("response.create");
            peer.Error(request, "rate_limit_exceeded");
            Wait(() => link.Read().Status == RealtimeLink.Phase.RateLimited, "识别关联的限流错误");
            Check(!link.Read().Notice.Contains("fixture-private"), "服务错误文本不可见");
            Equal(8192L, link.Read().ChargedTokens, "无用量回报保守计入预算");
            Check(link.Read().RetryAfter > TimeSpan.Zero, "服务限流等待");
            peer.Close();
            Wait(() => link.Read().Status == RealtimeLink.Phase.Closed, "读到服务关闭");
            Take(link.Completion);
        }
        using (var fixture = new Live())
        {
            fixture.Peer.Send(new
            {
                type = "unrecognized_fixture",
                data = new string('A', 128 * 1024)
            });
            Wait(() => fixture.Link.Read().Status == RealtimeLink.Phase.Closed, "超量入站消息关闭会话");
            Check(fixture.Link.Read().Notice.Contains("过大"), "超量提示");
        }
        using (var fixture = new Live())
        {
            fixture.Link.Start("检查滚动上限", "", Observe("large_delta_token"), true);
            var request = fixture.Peer.Next("response.create");
            fixture.Peer.Created(request, "large");
            fixture.Peer.Delta("large", new string('A', 8192));
            Wait(() => fixture.Link.Read().Text.Length == 8192, "允许达到文字上限");
            fixture.Peer.Delta("large", "B");
            Wait(() => fixture.Link.Read().Status == RealtimeLink.Phase.Closed, "超量文本增量关闭会话");
            Check(fixture.Link.Read().Text.Length == 0, "关闭后丢弃未完成文字");
        }
        using (var fixture = new Live(turnMilliseconds: 200))
        {
            fixture.Link.Start("等待取消确认", "", Observe("cancel_timeout_token"), true);
            var request = fixture.Peer.Next("response.create");
            fixture.Peer.Created(request, "stalled");
            fixture.Peer.Next("response.cancel");
            Wait(() => fixture.Link.Read().Status == RealtimeLink.Phase.Closed, "服务未结束被取消的响应");
            Check(fixture.Link.Read().Notice.Contains("超时"), "取消等待有界");
        }
        using (var fixture = new Live())
        {
            fixture.Link.Start("检查关联", "", Observe("tag_fixture_token"), true);
            fixture.Peer.Next("response.create");
            fixture.Peer.Send(new
            {
                type = "response.created",
                response = new
                {
                    id = "unrelated",
                    status = "in_progress",
                    metadata = new
                    {
                        turn = "incorrect"
                    }
                }
            });
            Wait(() => fixture.Link.Read().Status == RealtimeLink.Phase.Closed, "拒绝外来响应关联");
        }
    }

    static void AudioConfigurationAndCommit()
    {
        using (var source = new Loopback())
        {
            var opening = source.Connect(enableAudio: true);
            using (var peer = source.Accept())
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
                peer.Next("session.update");
                peer.Send(new
                {
                    type = "session.updated",
                    session = new
                    {
                        type = "realtime",
                        output_modalities = new[] { "text" },
                        audio = new
                        {
                            input = new
                            {
                                format = new
                                {
                                    type = "audio/pcm",
                                    rate = 24000
                                },
                                turn_detection = new
                                {
                                    type = "server_vad"
                                }
                            }
                        }
                    }
                });
                FixedError(() => Take(opening), "协议");
                Check(!peer.HasBytes, "服务端未关闭自动断句时未传 PCM16");
            }
        }
        using (var fixture = new Live())
        {
            var obs = Observe("audio_disabled_token");
            Reject<InvalidOperationException>(() => fixture.Link.StartAudio("查看", obs, true));
            Reject<InvalidOperationException>(() => fixture.Link.AppendAudio(1, FakePcm(), true));
            Check(!fixture.Peer.HasBytes, "默认关闭音频入口");
        }
        using (var fixture = new Live(enableAudio: true))
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("audio_enabled_token");
            Reject<InvalidOperationException>(() => link.StartAudio("根据语音查看", obs, false));
            long turn = link.StartAudio("根据语音查看", obs, true);
            Wait(() => link.Read().Status == RealtimeLink.Phase.AudioBuffering, "已开启音频缓冲");
            Reject<InvalidOperationException>(() => link.AppendAudio(turn, FakePcm(), false));
            Reject<InvalidOperationException>(() => link.CommitAudio(turn, true));
            Check(!peer.HasBytes, "空音频和未授权帧未发送");
            var frame = FakePcm();
            string expected = Convert.ToBase64String(frame);
            link.AppendAudio(turn, frame, true);
            frame[0] = 87;
            Equal(expected, Get(peer.Next("input_audio_buffer.append"), "audio"), "发送已授权的 PCM16 帧副本");
            Reject<InvalidOperationException>(() => link.CommitAudio(turn, false));
            Check(!peer.HasBytes, "未授权不提交音频");
            link.CommitAudio(turn, true);
            peer.Next("input_audio_buffer.commit");
            Reject<InvalidOperationException>(() => link.AppendAudio(turn, FakePcm(), true));
            peer.AudioCommitted("item_audio_one");
            Check(!peer.HasBytes, "等待已提交的音频条目");
            peer.AudioItem("item_audio_one");
            var request = peer.Next("response.create");
            var response = Object(request, "response");
            var input = List(response, "input");
            Equal(2, input.Length, "音频轮有作用域文字和音频引用");
            var reference = (Dictionary<string, object>)input[1];
            Equal("item_reference", Get(reference, "type"), "公开音频条目引用");
            Equal("item_audio_one", Get(reference, "id"), "只引用本轮提交的音频");
            Equal(obs.Token, Get(Payload(response), "token"), "语音建议仍绑定观察令牌");
            Equal("", Get(Payload(response), "transcript"), "音频轮无需本地转写");
            Equal(1, Parts(response).Length, "音频轮没有 JPEG");
            Equal("text", List(response, "output_modalities")[0], "音频轮仍只要求文字输出");
            peer.Created(request, "audio_result");
            peer.Delta("audio_result", "语音已收到");
            peer.Done(request, "audio_result", new[] { Message("语音已收到"), Call(Proposal(obs.Token, "press", 1, "")) });
            Equal("item_audio_one", Get(peer.Next("conversation.item.delete"), "item_id"), "响应结束后清理音频条目");
            peer.AudioDeleted("item_audio_one");
            Wait(() => link.Read().Proposal != null, "语音轮的建议通过校验");
            Equal(4800, link.Read().SentAudioBytes, "音频字节计数");
            Equal(18L, link.Read().ChargedTokens, "音频响应计入统一用量");
        }
    }

    static void AudioInterruptions()
    {
        using (var fixture = new Live(enableAudio: true))
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            var obs = Observe("audio_interrupt_token");
            long first = link.StartAudio("第一种方向", obs, true);
            link.AppendAudio(first, FakePcm(), true);
            peer.Next("input_audio_buffer.append");
            Check(link.ClearAudio(first), "清除尚未提交的音频");
            peer.Next("input_audio_buffer.clear");
            Reject<InvalidOperationException>(() => link.AppendAudio(first, FakePcm(), true));
            Reject<InvalidOperationException>(() => link.CommitAudio(first, true));
            long second = link.StartAudio("第二种方向", obs, true);
            link.AppendAudio(second, FakePcm(), true);
            link.CommitAudio(second, true);
            Check(!link.ClearAudio(first), "旧轮清除不影响新轮");
            Check(!peer.HasBytes, "清除确认前缓冲新音频");
            peer.AudioCleared();
            peer.Next("input_audio_buffer.append");
            peer.Next("input_audio_buffer.commit");

            long third = link.StartAudio("改口后的方向", obs, true);
            link.AppendAudio(third, FakePcm(), true);
            link.CommitAudio(third, true);
            Check(!peer.HasBytes, "提交确认前不开始下一轮服务端缓冲");
            peer.AudioItem("item_audio_second");
            peer.AudioCommitted("item_audio_second");
            Equal("item_audio_second", Get(peer.Next("conversation.item.delete"), "item_id"), "删除刚提交但已改口的音频");
            Check(!peer.HasBytes, "删除确认前没有新帧");
            peer.AudioDeleted("item_audio_second");
            peer.Next("input_audio_buffer.append");
            peer.Next("input_audio_buffer.commit");
            peer.AudioCommitted("item_audio_third");
            peer.AudioItem("item_audio_third");
            var prior = peer.Next("response.create");
            Equal("改口后的方向", Get(Payload(Object(prior, "response")), "direction"), "改口后只用新的方向");
            peer.Created(prior, "old_audio");
            peer.Delta("old_audio", "音频旧输出");
            Wait(() => link.Read().Text == "音频旧输出", "音频回复增量可用");
            link.Redirect("改用文字方向", obs, true);
            Equal("old_audio", Get(peer.Next("response.cancel"), "response_id"), "改用文字时取消旧音频回复");
            Check(link.Read().Text == "" && link.Read().Proposal == null, "改向立即清除旧输出");
            peer.Done(prior, "old_audio", new[] { Call(Proposal(obs.Token, "press", 1, "")) });
            Equal("item_audio_third", Get(peer.Next("conversation.item.delete"), "item_id"), "取消响应后清除音频条目");
            peer.AudioDeleted("item_audio_third");
            var request = peer.Next("response.create");
            var response = Object(request, "response");
            Equal(1, List(response, "input").Length, "文字分支不引用旧音频");
            Equal("改用文字方向", Get(Payload(response), "direction"), "文本方向到达服务端");
            peer.Created(request, "new_text");
            peer.Done(request, "new_text", new[] { Message("只回复新方向") });
            Wait(() => link.Read().Text == "只回复新方向", "只发布替换后的文字");
        }
    }

    static void AudioBounds()
    {
        using (var fixture = new Live(enableAudio: true))
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            peer.Rates(5);
            Wait(() => link.Read().RetryAfter > TimeSpan.Zero, "音频也遵循服务速率限制");
            var obs = Observe("audio_queue_token", DateTime.UtcNow.AddSeconds(-44));
            long turn = link.StartAudio("测试音频队列", obs, true);
            Reject<ArgumentException>(() => link.AppendAudio(turn, new byte[3], true));
            Reject<ArgumentException>(() => link.AppendAudio(turn, new byte[4802], true));
            for (int i = 0; i < 10; i++)
                link.AppendAudio(turn, FakePcm(), true);
            Reject<InvalidOperationException>(() => link.AppendAudio(turn, FakePcm(), true));
            Check(!peer.HasBytes && link.Read().SentAudioBytes == 0, "音频队列超量拒绝且限流期间没有发送");
            Check(link.ClearAudio(turn), "限流时可清除整批排队 PCM16");
            peer.Rates(0, 1);
            var expiring = Observe("audio_near_expiry_token", obs.CapturedUtc.AddMilliseconds(250));
            long stale = link.StartAudio("观察即将过期", expiring, true);
            link.AppendAudio(stale, FakePcm(), true);
            peer.Next("input_audio_buffer.append");
            peer.Next("input_audio_buffer.clear");
            peer.AudioCleared();
            Wait(() => link.Read().Status == RealtimeLink.Phase.Expired, "过期音频自动清空");
            Reject<InvalidOperationException>(() => link.CommitAudio(stale, true));
            Equal(4800, link.Read().SentAudioBytes, "限流取消后的旧帧未发送");
        }
        using (var fixture = new Live(enableAudio: true))
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            long turn = link.StartAudio("检查提交错误", Observe("audio_commit_error_token"), true);
            link.AppendAudio(turn, FakePcm(), true);
            link.CommitAudio(turn, true);
            peer.Next("input_audio_buffer.append");
            peer.Error(peer.Next("input_audio_buffer.commit"), "input_audio_buffer_commit_empty");
            Wait(() => link.Read().Status == RealtimeLink.Phase.Closed, "音频缓冲错误停止会话");
            Check(!link.Read().Notice.Contains("fixture-private"), "音频错误不暴露原始消息");
        }
        using (var fixture = new Live(enableAudio: true))
        {
            var link = fixture.Link;
            var peer = fixture.Peer;
            long turn = link.StartAudio("检查条目关联", Observe("audio_match_fixture_token"), true);
            link.AppendAudio(turn, FakePcm(), true);
            link.CommitAudio(turn, true);
            peer.Next("input_audio_buffer.append");
            peer.Next("input_audio_buffer.commit");
            peer.AudioCommitted("confirmed_audio");
            peer.AudioItem("other_audio");
            Wait(() => link.Read().Status == RealtimeLink.Phase.Closed, "音频确认和条目不匹配时断开");
            Equal(0, link.Read().Requests, "不请求识别错误的音频条目");
        }
    }

    static byte[] FakePcm()
    {
        var frame = new byte[4800];
        for (int i = 0; i < frame.Length; i += 2)
        {
            frame[i] = (byte)(i % 42);
            frame[i + 1] = (byte)(i % 10);
        }
        return frame;
    }

    static RealtimeLink.Observation Observe(string token, DateTime? time = null) => new RealtimeLink.Observation(
        token, time ?? DateTime.UtcNow, new[]
        {
            new RealtimeLink.Control(1, "press", "示例按钮"),
            new RealtimeLink.Control(2, "set", "示例字段"),
            new RealtimeLink.Control(3, "range", "示例数值", 0m, 10m)
        });

    static byte[] TinyJpeg()
    {
        using (var bitmap = new Bitmap(8, 8))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var buffer = new MemoryStream())
        {
            graphics.Clear(Color.Navy);
            bitmap.Save(buffer, ImageFormat.Jpeg);
            return buffer.ToArray();
        }
    }

    static byte[] AddComment(byte[] jpeg)
    {
        var changed = new byte[jpeg.Length + 5];
        Buffer.BlockCopy(new byte[] { 255, 216, 255, 254, 0, 3, 65 }, 0, changed, 0, 7);
        Buffer.BlockCopy(jpeg, 2, changed, 7, jpeg.Length - 2);
        return changed;
    }

    static string Proposal(string token, string op, int id, string text) => Json.Dump(new { token, op, id, text });
    static object Call(string arguments) => new { type = "function_call", name = "propose_step", id = "call_item", arguments };
    static object Message(string text) => new
    {
        type = "message",
        role = "assistant",
        id = "text_item",
        content = new[] { new { type = "output_text", text } }
    };
    static object Get(Dictionary<string, object> value, string key) => value[key];
    static Dictionary<string, object> Object(Dictionary<string, object> value, string key) => (Dictionary<string, object>)value[key];
    static object[] List(Dictionary<string, object> value, string key) => (object[])value[key];
    static Dictionary<string, object> Decode(string value) => (Dictionary<string, object>)Json.Codec().DeserializeObject(value);
    static Dictionary<string, object>[] Parts(Dictionary<string, object> response) =>
        Array.ConvertAll(List((Dictionary<string, object>)List(response, "input")[0], "content"),
            part => (Dictionary<string, object>)part);
    static Dictionary<string, object> Payload(Dictionary<string, object> response) => Decode((string)Get(Parts(response)[0], "text"));

    static void Wait(Func<bool> condition, string description) =>
        Check(SpinWait.SpinUntil(condition, TestWait), description);

    static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException("断言失败：" + description);
        assertions++;
    }

    static void Equal(object expected, object actual, string description) =>
        Check(Equals(expected, actual), description + "（预期 " + expected + "，实际 " + actual + "）");

    static void Take(Task task)
    {
        if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(TestWait))
            throw new TimeoutException("测试等待任务超时。");
        task.GetAwaiter().GetResult();
    }

    static T Take<T>(Task<T> task)
    {
        Take((Task)task);
        return task.GetAwaiter().GetResult();
    }

    static T Reject<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex) { assertions++; return ex; }
        throw new InvalidOperationException("预期异常：" + typeof(T).Name);
    }

    static void FixedError(Action action, string expected) =>
        Check(Reject<InvalidOperationException>(action).Message.Contains(expected), "握手错误经过固定文案转换");

    sealed class Live : IDisposable
    {
        public readonly Loopback Listener;
        public readonly Peer Peer;
        public readonly RealtimeLink Link;

        public Live(int budget = 32000, int turnMilliseconds = 25000, bool enableAudio = false)
        {
            Listener = new Loopback();
            var opening = Listener.Connect(budget, turnMilliseconds, enableAudio: enableAudio);
            Peer = Listener.Accept();
            Peer.Upgrade();
            Peer.Send(new
            {
                type = "session.created",
                session = new
                {
                    type = "realtime"
                }
            });
            var session = Object(Peer.Next("session.update"), "session");
            Equal("realtime", Get(session, "type"), "公开会话类型");
            Equal("text", List(session, "output_modalities")[0], "会话文字模式");
            Equal(enableAudio, session.ContainsKey("audio"), "只有显式启用才配置音频");
            if (enableAudio)
            {
                var input = Object(Object(session, "audio"), "input");
                Equal("audio/pcm", Get(Object(input, "format"), "type"), "GA PCM 格式");
                Equal(24000, Get(Object(input, "format"), "rate"), "GA 采样率");
                Check(input.ContainsKey("turn_detection") && Get(input, "turn_detection") == null, "关闭服务端自动断句");
                Check(input.ContainsKey("transcription") && Get(input, "transcription") == null, "关闭附加转写");
            }
            Peer.Send(new
            {
                type = "session.updated",
                session
            });
            Link = Take(opening);
        }

        public void Dispose()
        {
            Link.Dispose();
            Peer.Dispose();
            Listener.Dispose();
            Take(Link.Completion);
        }
    }

    internal sealed class Loopback : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        public Loopback()
        {
            listener.Start();
        }
        public string Url => "ws://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/v1/realtime";
        public bool Pending => listener.Pending();
        public Task<RealtimeLink> Connect(int budget = 32000, int turnMilliseconds = 25000, int connectMilliseconds = 4000,
            CancellationToken stop = default(CancellationToken), bool enableAudio = false) =>
            RealtimeLink.ConnectAsync(new RealtimeLink.Options
            {
                Endpoint = Url,
                Model = "fixture",
                SessionTokenBudget = budget,
                ConnectTimeout = TimeSpan.FromMilliseconds(connectMilliseconds),
                TurnTimeout = TimeSpan.FromMilliseconds(turnMilliseconds),
                EnablePcm16Input = enableAudio
            }, stop);
        public Peer Accept() => new Peer(Take(listener.AcceptTcpClientAsync()));
        public void Dispose() => listener.Stop();
    }

    internal sealed class Peer : IDisposable
    {
        readonly TcpClient client;
        readonly NetworkStream stream;

        public Peer(TcpClient client)
        {
            this.client = client;
            client.NoDelay = true;
            stream = client.GetStream();
            stream.ReadTimeout = stream.WriteTimeout = TestWait;
        }

        public bool HasBytes => client.Available != 0;
        public bool IsDisconnected => client.Client.Poll(0, SelectMode.SelectRead) && !HasBytes;

        public string ReadUpgrade()
        {
            var request = new StringBuilder();
            while (request.Length < 8192)
            {
                request.Append((char)ReadByte());
                int size = request.Length;
                if (size >= 4 && request[size - 4] == '\r' && request[size - 3] == '\n' &&
                    request[size - 2] == '\r' && request[size - 1] == '\n')
                    break;
            }
            string header = request.ToString();
            Check(header.StartsWith("GET /v1/realtime?model=fixture HTTP/1.1\r\n", StringComparison.Ordinal), "公开 WebSocket 请求路径");
            Check(header.IndexOf("Authorization:", StringComparison.OrdinalIgnoreCase) < 0, "回环连接无授权头");
            Check(header.IndexOf("OpenAI-Beta:", StringComparison.OrdinalIgnoreCase) < 0, "仅使用正式协议");
            return header;
        }

        public void Upgrade()
        {
            string nonce = null;
            foreach (var line in ReadUpgrade().Split(new[] { "\r\n" }, StringSplitOptions.None))
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    nonce = line.Substring("Sec-WebSocket-Key:".Length).Trim();
            Check(nonce != null && Convert.FromBase64String(nonce).Length == 16, "标准 WebSocket 握手 nonce");
            using (var sha = SHA1.Create())
            {
                string accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(nonce + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                WriteAscii("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: keep-alive, Upgrade\r\nSec-WebSocket-Accept: " +
                    accept + "\r\n\r\n");
            }
        }

        public void WriteAscii(string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        public void Send(object message) => Frame(0x81, Utf8.GetBytes(Json.Dump(message)));

        void Frame(int header, byte[] payload)
        {
            using (var wire = new MemoryStream())
            {
                wire.WriteByte((byte)header);
                if (payload.Length < 126)
                    wire.WriteByte((byte)payload.Length);
                else if (payload.Length <= ushort.MaxValue)
                {
                    wire.WriteByte(126);
                    wire.WriteByte((byte)(payload.Length >> 8));
                    wire.WriteByte((byte)payload.Length);
                }
                else
                {
                    wire.WriteByte(127);
                    for (int i = 7; i >= 0; i--)
                        wire.WriteByte((byte)((long)payload.Length >> (8 * i)));
                }
                wire.Write(payload, 0, payload.Length);
                stream.Write(wire.GetBuffer(), 0, (int)wire.Length);
            }
        }

        public void Close() => Frame(0x88, new byte[] { 3, 232 });

        public Dictionary<string, object> Next(string expectedType)
        {
            using (var data = new MemoryStream())
            {
                bool started = false;
                while (true)
                {
                    int header = ReadByte();
                    int flags = ReadByte();
                    Check((flags & 128) != 0, "客户端按规范掩码");
                    long size = flags & 127;
                    if (size == 126)
                        size = ReadLength(2);
                    else if (size == 127)
                        size = ReadLength(8);
                    Check(size >= 0 && size <= 1024 * 1024 && data.Length + size <= 1024 * 1024, "夹具接收上限");
                    byte[] mask = ReadBytes(4);
                    byte[] frame = ReadBytes((int)size);
                    for (int i = 0; i < frame.Length; i++)
                        frame[i] ^= mask[i % 4];
                    int opcode = header & 15;
                    if (opcode == 9 || opcode == 10)
                        continue;
                    Equal(started ? 0 : 1, opcode, "客户端文字帧顺序");
                    started = true;
                    data.Write(frame, 0, frame.Length);
                    if ((header & 128) == 0)
                        continue;
                    var message = Decode(Utf8.GetString(data.ToArray()));
                    if (expectedType != null)
                        Equal(expectedType, Get(message, "type"), "客户端事件类型");
                    return message;
                }
            }
        }

        byte[] ReadBytes(int size)
        {
            var data = new byte[size];
            for (int offset = 0; offset < data.Length;)
            {
                int count = stream.Read(data, offset, data.Length - offset);
                if (count == 0)
                    throw new EndOfStreamException();
                offset += count;
            }
            return data;
        }

        int ReadByte()
        {
            int next = stream.ReadByte();
            if (next < 0)
                throw new EndOfStreamException();
            return next;
        }

        long ReadLength(int bytes)
        {
            long length = 0;
            for (int i = 0; i < bytes; i++)
                length = (length << 8) | (uint)ReadByte();
            return length;
        }

        static object Metadata(Dictionary<string, object> request) => Get(Object(request, "response"), "metadata");

        public void Created(Dictionary<string, object> request, string id) =>
            Send(new
            {
                type = "response.created",
                response = new
                {
                    id,
                    status = "in_progress",
                    metadata = Metadata(request)
                }
            });

        public void Done(Dictionary<string, object> request, string id, object[] output, int input = 11, string status = "completed") =>
            Send(new
            {
                type = "response.done",
                response = new
                {
                    id,
                    metadata = Metadata(request),
                    status,
                    output,
                    usage = new
                    {
                        input_tokens = input,
                        output_tokens = 7,
                        total_tokens = input + 7
                    }
                }
            });

        public void Error(Dictionary<string, object> request, string code) =>
            Send(new
            {
                type = "error",
                error = new
                {
                    event_id = Get(request, "event_id"),
                    code,
                    message = "fixture-private"
                }
            });

        public void Rates(double seconds, int remaining = 0) =>
            Send(new
            {
                type = "rate_limits.updated",
                rate_limits = new[] { new { name = "requests", remaining, reset_seconds = seconds } }
            });

        public void AudioCommitted(string itemId) => Send(new { type = "input_audio_buffer.committed", item_id = itemId });
        public void AudioItem(string itemId) => Send(new
        {
            type = "conversation.item.added",
            item = new
            {
                id = itemId,
                type = "message",
                role = "user",
                content = new[] { new { type = "input_audio" } }
            }
        });
        public void AudioCleared() => Send(new { type = "input_audio_buffer.cleared" });
        public void AudioDeleted(string itemId) => Send(new { type = "conversation.item.deleted", item_id = itemId });

        public void Delta(string id, string delta, bool fragment = false)
        {
            var payload = Utf8.GetBytes(Json.Dump(new
            {
                type = "response.output_text.delta",
                response_id = id,
                item_id = "text_item",
                output_index = 0,
                content_index = 0,
                delta
            }));
            if (!fragment)
            {
                Frame(0x81, payload);
                return;
            }
            int cut = Array.FindIndex(payload, value => value >= 0xE0) + 1;
            Check(cut > 0, "在 UTF-8 字符内部拆帧");
            var first = new byte[cut];
            var second = new byte[payload.Length - cut];
            Buffer.BlockCopy(payload, 0, first, 0, cut);
            Buffer.BlockCopy(payload, cut, second, 0, second.Length);
            Frame(0x01, first);
            Frame(0x80, second);
        }

        public void Dispose() => client.Dispose();
    }
}
