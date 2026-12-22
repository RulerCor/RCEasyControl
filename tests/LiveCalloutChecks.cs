using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

static partial class LivePanelChecks
{
    static void GuidedCallout(Fixture f)
    {
        f.Panel.Get<RadioButton>("Guide").IsChecked = true;
        f.Targets.ArrangeCalloutFixture();
        IntPtr foreground = IntPtr.Zero;
        f.Panel.LiveFixtureGuideForeground = () => foreground;
        using (var peer = f.Connect())
        {
            var channel = f.Panel.LiveFixtureSession;
            var scope = f.Panel.LiveFixtureScope;
            RequestSuggestion(f, peer, "查询按钮在哪里？", "guide_text", 100, guided: true);
            var original = scope.Last;
            Require(channel.GuidanceOnly && channel.Read().Suggestion == null && !channel.Read().CanReview &&
                !f.CompanionButton("TalkReview").IsVisible && !f.CompanionButton("TalkReview").IsEnabled,
                "仅引导连接没有操作核对入口。");
            int prompts = 0;
            var attempt = channel.ReviewAsync(_ => { prompts++; return Task.FromResult(true); }, CancellationToken.None);
            Require(attempt.IsFaulted && attempt.Exception.GetBaseException() is UnauthorizedAccessException && prompts == 0,
                "直接调用会话核对也在提示或派发前拒绝。");
            Require(f.Panel.LiveFixtureMarker == null && !f.Panel.LiveFixtureGuideVisible,
                "光收到模型建议不会出现在窗口或面板上。");
            Click(f.CompanionButton("ShowLiveCallout"));
            Wait(() => f.Panel.LiveFixtureMarker?.name == SampleButton, "本机重新读取并选中建议位置。");
            Require(!f.Panel.LiveFixtureGuideVisible, "未切回目标窗不显示桌面指引。");
            Require(f.Panel.LiveFixtureMarkedFrame?.View.token != original.View.token &&
                f.Panel.LiveFixtureMarkedFrame?.View.image == null && original == scope.Last &&
                f.Panel.LiveFixtureMarkedFrame?.PointGrant == false, "控制列表来自新读取，保留原轮次且不采图。");
            foreground = f.Targets.First.H;
            Wait(() => f.Panel.LiveFixtureGuideVisible, "文字连接可把真实控件位置投到自建窗口。");
            Require(f.Panel.LiveFixtureMarker?.bounds == original.View.items.Find(i => i.name == SampleButton).bounds &&
                f.Targets.Clicks == 0 && !peer.HasBytes, "标记用真实坐标，且未发送新请求或操作。");
            foreground = IntPtr.Zero;
            Wait(() => !f.Panel.LiveFixtureGuideVisible, "目标失去前台后清除桌面标记。");
            Click(f.CompanionButton("TalkStop"));
            f.AssertIdle();
            Require(f.Panel.LiveFixtureMarker == null, "断开清除选择。");
        }
    }

    static void StaleCallout(Fixture f)
    {
        IntPtr foreground = IntPtr.Zero;
        f.Panel.LiveFixtureGuideForeground = () => foreground;
        using (var peer = f.Connect())
        {
            RequestSuggestion(f, peer, "找到查询", "stale_bounds", 100);
            f.Targets.MoveCalloutControl();
            Click(f.CompanionButton("ShowLiveCallout"));
            AssertStale(f, "控件坐标变化");

            RequestSuggestion(f, peer, "重新找到查询", "stale_identity", 100);
            var original = f.Panel.LiveFixtureScope.Last.View.items.Single(i => i.name == SampleButton);
            Click(f.CompanionButton("ShowLiveCallout"));
            Wait(() => f.Panel.LiveFixtureMarker != null, "等待切回期间已有初次本机读回。");
            f.Targets.ReplaceCalloutControl();
            var replacement = Take(Task.Run(() => Desktop.Scan(f.Targets.First, false, CancellationToken.None)),
                "读取同名替换夹具的真实控件。").items.Single(i => i.name == SampleButton);
            Require(replacement.bounds == original.bounds && replacement.id == original.id && replacement.rid != original.rid,
                "夹具复用了共享编号、名称和坐标，控件身份已更换。");
            foreground = f.Targets.First.H;
            AssertStale(f, "切回前被同名同位置控件替换");
            Require(!peer.HasBytes && f.Targets.Clicks == 0, "失效后没有上行请求或执行。");
        }
    }

    static void AssertStale(Fixture f, string change)
    {
        var button = f.CompanionButton("ShowLiveCallout");
        Wait(() => f.Panel.LiveFixtureSession.Read().Callout == null &&
            f.Panel.Get<TextBlock>("State").Text.Contains("已失效"), change + "时必须重新提交。");
        var channel = f.Panel.LiveFixtureSession;
        Require(!button.IsEnabled && f.Panel.LiveFixtureMarker == null && !f.Panel.LiveFixtureGuideVisible &&
            !channel.Read().CanReview && !f.CompanionButton("TalkReview").IsEnabled,
            change + "后未显示过期位置。");
        int prompts = 0;
        var review = channel.ReviewAsync(_ => { prompts++; return Task.FromResult(true); }, CancellationToken.None);
        Require(review.IsFaulted && review.Exception.GetBaseException() is InvalidOperationException && prompts == 0,
            change + "后会话也拒绝核对旧操作。");
    }

    static void AudioCallout(Fixture f)
    {
        f.Panel.Get<RadioButton>("Guide").IsChecked = true;
        f.Targets.ArrangeCalloutFixture();
        IntPtr foreground = IntPtr.Zero;
        f.Panel.LiveFixtureGuideForeground = () => foreground;
        var sheet = f.Open();
        sheet.Audio.IsChecked = true;
        using (var peer = f.Connect(sheet))
        {
            var channel = f.Panel.LiveFixtureSession;
            var window = f.Panel.LiveFixtureWindow;
            SetFixtureActivation(window, true);
            Click(f.CompanionButton("TalkMic"));
            Wait(() => f.AudioInput != null && channel.Read().MicActive, "引导连接只接入合成音源。");
            Volatile.Write(ref f.AudioInput.LoudFrames, 12);
            var request = Take(Task.Run(() =>
            {
                int chunks = 0;
                Dictionary<string, object> packet;
                do
                {
                    packet = peer.Next(null);
                    if (Equals(packet["type"], "input_audio_buffer.append"))
                        chunks++;
                } while (Equals(packet["type"], "input_audio_buffer.append"));
                if (!Equals(packet["type"], "input_audio_buffer.commit") || chunks == 0)
                    throw new InvalidOperationException("合成语音未分帧提交。");
                peer.AudioCommitted("callout_audio_item");
                peer.AudioItem("callout_audio_item");
                return peer.Next("response.create");
            }), "回环收到合成语音轮次。");
            var input = ((object[])Map(request, "response")["input"]).Cast<Dictionary<string, object>>().ToArray();
            Require(input.Length == 2 && Equals(input[1]["id"], "callout_audio_item"), "请求只引用当前音频条目。");
            var content = (object[])input[0]["content"];
            var payload = (Dictionary<string, object>)Json.Codec().DeserializeObject(
                (string)((Dictionary<string, object>)content.Single())["text"]);
            var control = ((object[])payload["controls"]).Cast<Dictionary<string, object>>()
                .Single(item => Equals(item["label"], SampleButton));
            Require(((string)payload["direction"]).StartsWith("本轮仅引导"), "合成语音轮次也带有引导要求。");
            peer.Created(request, "audio_guide");
            peer.Done(request, "audio_guide", new[]
            {
                new { type = "function_call", name = "propose_step", id = "call", arguments = Json.Dump(new
                    { token = (string)payload["token"], op = "press", id = (int)control["id"], text = "" }) }
            });
            Take(Task.Run(() => peer.Next("conversation.item.delete")), "音频轮次完成后回收远端条目。");
            peer.AudioDeleted("callout_audio_item");
            Wait(() => f.CompanionButton("ShowLiveCallout").IsEnabled, "音频回复提供本机指引。");
            Click(f.CompanionButton("ShowLiveCallout"));
            Wait(() => f.Panel.LiveFixtureMarker != null, "音频建议重新读取后选中控件。");
            SetFixtureActivation(window, false);
            foreground = f.Targets.First.H;
            Wait(() => f.AudioInput.Released && f.Panel.LiveFixtureGuideVisible, "失焦停止采集，已完成的建议可以标出。");
            Require(!channel.Read().MicActive && !channel.Read().CanReview && f.Targets.Clicks == 0 && !peer.HasBytes,
                "标出音频建议无需继续收音、发新请求或执行。");
        }
    }

    static void RevokeCallout(Fixture f)
    {
        f.Panel.Get<RadioButton>("Guide").IsChecked = true;
        f.Panel.LiveFixtureGuideForeground = () => IntPtr.Zero;
        using (var peer = f.Connect())
        {
            RequestSuggestion(f, peer, "找到查询", "revoke_guide", 100, guided: true);
            var button = f.CompanionButton("ShowLiveCallout");
            Click(button);
            Wait(() => f.Panel.LiveFixtureMarker != null, "等待切回前先选中本机列表项。");
            f.Panel.LiveFixtureSelect(f.Targets.Second);
            DispatchClick(button);
            PumpFor(150);
            Require(f.Panel.LiveFixtureMarker == null && !f.Panel.LiveFixtureGuideVisible &&
                f.Panel.LiveFixtureSession == null && f.Targets.Clicks == 0, "切窗撤销指引，旧按钮无法恢复。");
        }
    }
}

sealed partial class PanelUI
{
    internal Func<IntPtr> LiveFixtureGuideForeground
    {
        set => guideForeground = value;
    }
    internal Item LiveFixtureMarker => marker;
    internal Frame LiveFixtureMarkedFrame => liveCalloutFrame;
    internal bool LiveFixtureGuideVisible => drawing?.HasVisibleLayers == true;
}
