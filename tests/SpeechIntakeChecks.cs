using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

internal static class SpeechIntakeChecks
{
    const int FrameBytes = SpeechIntake.FrameBytes;
    const string Save = "点击保存";
    const string Correction = "不对，别点保存，改成预览";

    static int Main(string[] args)
    {
        (string Name, Action Run)[] cases =
        {
            (nameof(AvailableTurn), AvailableTurn),
            (nameof(NoRawStream), NoRawStream),
            (nameof(LocalOnlyPcm), LocalOnlyPcm),
            (nameof(UnavailableFactory), UnavailableFactory),
            (nameof(ConnectionLostBeforeCommit), ConnectionLostBeforeCommit),
            (nameof(FeedRejected), FeedRejected),
            (nameof(UnavailableResult), UnavailableResult),
            (nameof(WithdrawnResult), WithdrawnResult),
            (nameof(ResultTimeout), ResultTimeout),
            (nameof(StopButton), StopButton),
            (nameof(LocalControls), LocalControls),
            (nameof(PermissionAndDispose), PermissionAndDispose),
            (nameof(CorrectionBeforeCommit), CorrectionBeforeCommit),
            (nameof(NewOnsetDiscardsOldResult), NewOnsetDiscardsOldResult),
            (nameof(CorrectionBelowOnsetAfterCommit), CorrectionBelowOnsetAfterCommit),
            (nameof(UnrecognizedReplacementDoesNotReplay), UnrecognizedReplacementDoesNotReplay),
            (nameof(CorrectedDigitsInReplacement), CorrectedDigitsInReplacement),
            (nameof(SilenceAndProviderOnlyResult), SilenceAndProviderOnlyResult),
            (nameof(LateLocalFinal), LateLocalFinal),
            (nameof(UnavailableResultWithoutLocalText), UnavailableResultWithoutLocalText),
            (nameof(FalseStarts), FalseStarts),
            (nameof(AdaptiveNoiseFloor), AdaptiveNoiseFloor),
            (nameof(QuietSpeechAfterTyping), QuietSpeechAfterTyping),
            (nameof(WeakMicrophoneSpeech), WeakMicrophoneSpeech),
            (nameof(LateLocalFallback), LateLocalFallback),
            (nameof(PcmFramingAndTailLimit), PcmFramingAndTailLimit),
            (nameof(TextLimits), TextLimits),
            (nameof(TurnLimits), TurnLimits),
        };
        var selected = cases.Where(test => args.Length == 0 || args.Contains(test.Name)).ToArray();
        if (selected.Length == 0 || args.Any(name => !cases.Any(test => test.Name == name)))
        {
            Console.Error.WriteLine("Available cases: " + string.Join(", ", cases.Select(test => test.Name)));
            return 2;
        }

        int failures = 0;
        foreach (var test in selected)
        {
            try
            {
                test.Run();
                Console.WriteLine("PASS " + test.Name);
            }
            catch (Exception ex)
            {
                failures++;
                Console.Error.WriteLine("FAIL " + test.Name + " | " + ex.Message);
            }
        }
        Console.WriteLine($"{selected.Length - failures}/{selected.Length} passed, {failures} failed.");
        return failures == 0 ? 0 : 1;
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static SpeechDecision Decision(string words, string kind = "act") =>
        new SpeechDecision(words, new ListeningIntent(kind));

    static void AvailableTurn()
    {
        using var f = new Fixture();
        f.Intake.Warm();
        f.Intake.Warm();
        f.Intake.Poll();
        var turn = f.Turns.Single();
        turn.Preview("early provider preview");
        f.ExpectStaleAnnouncement(turn);
        Check(turn.Audio.Count == 0 && f.Previews.Count == 0 && f.Pauses.Count == 0,
            "A warmed idle session must neither send audio nor surface a preview or pause.");

        f.Frames(2, 1000);
        int id = f.Intake.Epoch;
        Check(f.Intake.Active && !f.Intake.LocalOnly && f.Pauses.SequenceEqual(new[] { id }),
            "Onset must pause once in the active epoch.");
        Check(f.Events.IndexOf("pause") < f.Events.IndexOf("feed") && turn.Audio.Count == 2,
            "Pause must close the dispatch gate before buffered PCM is handed to the turn.");
        turn.Announce(CancellationToken.None).GetAwaiter().GetResult();
        f.Intake.Hypothesis("点击");
        f.Intake.Hypothesis("点击");
        turn.Preview(Save);
        Check(f.Announcements.SequenceEqual(new[] { id }) && f.Previews.SequenceEqual(new[] { (id, "点击"), (id, Save) }),
            "Announcements and deduplicated previews must target the active epoch.");

        f.Frames(1, 1000);
        f.Intake.Recognized(" 点击 ");
        f.Intake.Recognized(" 保存 ");
        f.PollAfter(499);
        Check(turn.Commits == 0, "Cloud turn committed before its 500 ms last-voice boundary.");
        f.PollAfter(1);
        Check(turn.Commits == 1, "Cloud turn did not commit at 500 ms.");
        turn.Preview("preview after commit");
        f.Intake.Hypothesis("hypothesis after commit");
        var result = Decision(Save);
        turn.Result(result);
        Check(f.Phrases.Count == 0 && f.Previews.Count == 2, "Only Poll may release the sealed result, and previews must stop at commit.");
        f.Intake.Poll();
        f.ExpectPhrase(id, "点击 保存", result);
        Check(turn.Disposals == 1 && f.Events.IndexOf("dispose") < f.Events.IndexOf("dispatch"),
            "The finished connection must be invalidated before the phrase is dispatched.");
        f.Intake.Poll();
        Check(turn.Commits == 1 && f.Turns.Count == 2 && f.Phrases.Count == 1,
            "A finished turn must dispatch once and warm a fresh connection.");
    }

    static void NoRawStream()
    {
        using var f = new Fixture();
        f.Intake.Hypothesis("点击");
        f.Intake.Recognized("  " + Save + "  ");
        f.ExpectPhrase(f.Intake.Epoch, Save);
        var turn = f.Turns.Single();
        Check(turn.Audio.Count == 0 && turn.Commits == 0 && turn.Disposals == 1,
            "A text-only recognizer must never commit an audio turn.");
    }

    static void LocalOnlyPcm()
    {
        using var f = new Fixture(cloud: false);
        f.Intake.Warm();
        f.StartPcm();
        f.Elapse(219);
        f.Intake.Recognized(Save);
        f.PollAfter(89);
        Check(f.Phrases.Count == 0, "A local final still needs 90 ms to settle after recognition.");
        f.PollAfter(1);
        f.ExpectPhrase(f.Intake.Epoch, Save);
        Check(f.Intake.LocalOnly && f.Turns.Count == 0 && f.Routes.Count == 0,
            "Configured local-only must never open a turn or show a provider failure.");

        using var edge = new Fixture(cloud: false);
        edge.StartPcm(Save);
        edge.PollAfter(219);
        Check(edge.Phrases.Count == 0, "Local recognition must wait for 220 ms after voice.");
        edge.PollAfter(1);
        edge.ExpectPhrase(edge.Intake.Epoch, Save);
    }

    static void UnavailableFactory()
    {
        foreach (Func<FakeTurn, ISpeechTurn> open in new Func<FakeTurn, ISpeechTurn>[]
        {
            _ => null,
            _ => throw new InvalidOperationException("synthetic setup failure"),
        })
        {
            using var f = new Fixture(open: open);
            f.Intake.Warm();
            f.StartPcm(Save);
            f.PollAfter(220);
            f.ExpectPhrase(f.Intake.Epoch, Save);
            f.Intake.Warm();
            f.Intake.Poll();
            Check(f.Intake.LocalOnly && f.OpenAttempts == 1 && f.Routes.SequenceEqual(new[] { true }),
                "A failed factory must switch to local-only once for this intake.");
        }
    }

    static void ConnectionLostBeforeCommit()
    {
        using var f = new Fixture();
        f.Intake.Warm();
        var turn = f.Turns.Single();
        turn.Result(null);
        f.Intake.Poll();
        f.StartPcm(Save);
        f.PollAfter(220);
        f.ExpectPhrase(f.Intake.Epoch, Save);
        Check(turn.Disposals == 1 && turn.Commits == 0 && turn.Audio.Count == 0 && f.Intake.LocalOnly,
            "A connection that completed during warmup must be retired before any audio reaches it.");
    }

    static void FeedRejected()
    {
        using var f = new Fixture();
        f.Intake.Warm();
        var turn = f.Turns.Single();
        turn.AcceptAudio = false;
        f.StartPcm(Save);
        f.PollAfter(220);
        f.ExpectPhrase(f.Intake.Epoch, Save);
        turn.Preview("stale after Feed returned false");
        Check(turn.FeedAttempts == 1 && turn.Disposals == 1 && turn.Commits == 0 && f.Previews.Count == 0 &&
            f.Routes.SequenceEqual(new[] { true }), "Feed rejection must close the provider route exactly once.");
    }

    static void UnavailableResult()
    {
        foreach (Action<FakeTurn> finish in new Action<FakeTurn>[] { t => t.Result(null), t => t.Cancel(), t => t.Fault() })
        {
            using var f = new Fixture();
            var turn = f.Seal(Save);
            finish(turn);
            Check(f.Phrases.Count == 0, "An unavailable result cannot dispatch outside Poll.");
            f.Intake.Poll();
            f.ExpectPhrase(f.Intake.Epoch, Save);
            f.Intake.Poll();
            Check(f.Intake.LocalOnly && turn.Disposals == 1 && f.Routes.SequenceEqual(new[] { true }) && f.OpenAttempts == 1,
                "Null, canceled and faulted results must retire the route and use one local transcript.");
        }
    }

    static void WithdrawnResult()
    {
        using var f = new Fixture();
        var turn = f.Seal(Save);
        turn.Result(SpeechDecision.Withdrawn);
        f.Intake.Poll();
        f.ExpectPhrase(f.Intake.Epoch, Save, declined: true);
        Check(!f.Intake.LocalOnly && turn.Disposals == 1 && !f.Routes.Contains(true),
            "Explicit withdrawal must decline the phrase without taking the route offline or replaying local text.");
    }

    static void ResultTimeout()
    {
        using var f = new Fixture();
        var turn = f.Seal(Save);
        f.PollAfter(5599);
        Check(f.Phrases.Count == 0 && turn.Disposals == 0, "Provider result timed out before 5600 ms.");
        f.PollAfter(1);
        f.ExpectPhrase(f.Intake.Epoch, Save);
        turn.Result(Decision("删除文档"));
        turn.Preview("late preview after timeout");
        f.ExpectStaleAnnouncement(turn);
        f.Intake.Poll();
        Check(f.Phrases.Count == 1 && f.Previews.Count == 0 && f.Intake.LocalOnly && turn.Disposals == 1,
            "A late completion must never replace the single local fallback.");
    }

    static void StopButton()
    {
        using var f = new Fixture();
        var stopped = f.Seal(Save);
        int oldId = f.Intake.Epoch;
        stopped.Result(Decision(Save));
        f.Intake.Interrupt();
        Check(f.Intake.Epoch != oldId && !f.Intake.Active && stopped.Disposals == 1,
            "The stop button must invalidate the epoch and close its connection immediately.");
        stopped.Preview("late after stop");
        f.ExpectStaleAnnouncement(stopped);
        f.Intake.Hypothesis("trailing hypothesis");
        f.Intake.Recognized("trailing local final");
        f.Intake.Poll();
        Check(!f.Intake.Active && f.Phrases.Count == 0 && f.Previews.Count == 0,
            "Neither the queued result nor trailing recognizer events may restart an interrupted turn.");

        var next = f.Seal("打开预览");
        var result = Decision("打开预览");
        next.Result(result);
        f.Intake.Poll();
        f.ExpectPhrase(f.Intake.Epoch, "打开预览", result);
        Check(!ReferenceEquals(next, stopped), "Fresh onset must use a different connection after interruption.");
    }

    static void LocalControls()
    {
        foreach (var (words, kind) in new[] { (" 请你停一下！ ", "stop"), ("Please MUTE.", "mute"), ("停止聆听。", "end") })
        {
            using var f = new Fixture();
            var turn = f.Seal(Save);
            turn.Result(Decision(Save));
            f.Intake.Recognized(words);
            f.ExpectPhrase(f.Intake.Epoch, words);
            Check(SpeechPriority.Control(f.Phrases[0].Local) == kind && turn.Disposals == 1,
                "An exact local control must beat a pending provider result and dispatch immediately.");
            f.Intake.Poll();
            Check(f.Phrases.Count == 1 && f.Pauses.Count == 1, "A local control must replace the pending result in its epoch.");
        }
        foreach (string text in new[] { "输入停止", "按下停止按钮", "停车场", "please stop the video" })
            Check(SpeechPriority.Control(text) == "", "An embedded stop word was mistaken for a local control: " + text);

        using var idle = new Fixture();
        idle.Intake.Recognized("停");
        idle.ExpectPhrase(idle.Intake.Epoch, "停");
        Check(idle.Pauses.SequenceEqual(new[] { idle.Intake.Epoch }) && idle.OpenAttempts == 0,
            "Idle local stop must close the gate without starting a provider session.");
    }

    static void PermissionAndDispose()
    {
        using var f = new Fixture();
        f.Permitted = false;
        f.Intake.Warm();
        f.StartPcm(Save);
        f.Intake.Hypothesis(Save);
        f.Intake.Recognized("停");
        f.PollAfter(3000);
        Check(f.OpenAttempts == 0 && f.Phrases.Count == 0 && f.Pauses.Count == 0, "Permission must gate input, controls and warmup.");

        f.Permitted = true;
        var turn = f.Seal(Save);
        f.Permitted = false;
        turn.Preview("denied preview");
        f.ExpectStaleAnnouncement(turn);
        turn.Result(Decision(Save));
        f.Intake.Poll();
        int id = f.Intake.Epoch;
        f.Intake.Dispose();
        f.Intake.Dispose();
        f.Permitted = true;
        f.Intake.Warm();
        f.StartPcm(Save);
        f.Intake.Hypothesis(Save);
        f.Intake.Recognized("停");
        f.Intake.Interrupt();
        f.Intake.Poll();
        Check(f.OpenAttempts == 1 && f.Pauses.Count == 1 && f.Phrases.Count == 0 && f.Previews.Count == 0 &&
            f.Intake.Epoch == id + 1 && turn.Disposals == 1, "Permission loss and disposal must suppress queued results and future input.");
    }

    static void CorrectionBeforeCommit()
    {
        using var f = new Fixture();
        f.StartPcm(Save);
        f.Intake.Recognized(Correction);
        f.PollAfter(500);
        var turn = f.Turns.Single();
        turn.Result(Decision(Save));
        f.Intake.Poll();
        f.ExpectPhrase(f.Intake.Epoch, Save + " " + Correction);
        Check(SpeechPriority.Redirect(Correction) && !SpeechPriority.Redirect("点击预览"), "Correction cues must be distinguished from ordinary requests.");
    }

    static void NewOnsetDiscardsOldResult()
    {
        using var f = new Fixture();
        var old = f.Seal(Save);
        int oldId = f.Intake.Epoch;
        old.Result(Decision(Save));
        f.Frames(2, 1100);
        var next = f.Turns.Last();
        Check(f.Intake.Active && f.Intake.Epoch != oldId && old.Disposals == 1 && !ReferenceEquals(old, next),
            "Two voiced frames after commit must revoke the old proposal and open a new epoch.");
        old.Preview("stale preview from first connection");
        f.ExpectStaleAnnouncement(old);
        f.Frames(1, 1100);
        f.Intake.Recognized(Correction);
        f.PollAfter(500);
        Check(f.Phrases.Count == 0 && f.Previews.Count == 0 && next.Commits == 1, "Only the new turn may reach dispatch.");
        var corrected = Decision(Correction, "guide");
        next.Result(corrected);
        f.Intake.Poll();
        f.ExpectPhrase(f.Intake.Epoch, Save + " " + Correction, corrected);
    }

    static void CorrectionBelowOnsetAfterCommit()
    {
        using var f = new Fixture();
        var old = f.Seal(Save);
        f.Frames(2, 300);
        Check(f.Turns.Count == 1 && old.Disposals == 0, "Fixture left the old proposal pending without crossing PCM onset.");
        f.Intake.Recognized(Correction);
        old.Result(Decision(Save));
        f.Intake.Poll();
        f.PollAfter(2400);
        Check(f.Phrases.Count == 1 && !f.Phrases[0].Declined && f.Phrases[0].Live == null &&
            f.Phrases[0].Local.Contains(Correction),
            "A locally recognized correction after commit must replace the earlier cloud proposal with corrected local text. Observed: " + f.DescribePhrases());
    }

    static void UnrecognizedReplacementDoesNotReplay()
    {
        using var f = new Fixture();
        var old = f.Seal(Save);
        f.Frames(2, 1100);
        var next = f.Turns.Last();
        Check(old.Disposals == 1 && !ReferenceEquals(old, next), "Fixture must revoke the old proposal on replacement onset.");
        old.Result(Decision(Save));
        next.AcceptAudio = false;
        f.Frames(1, 1100);
        f.Frames(27, 0);
        f.Intake.Poll();
        f.PollAfter(3360);
        Check(f.Phrases.Count == 1 && f.Phrases[0].Declined && f.Phrases[0].Live == null && f.Phrases[0].Local == "",
            "If replacement speech has no transcript and its provider fails, the old command cannot become fresh local input. Observed: " + f.DescribePhrases());
    }

    static void CorrectedDigitsInReplacement()
    {
        using var f = new Fixture();
        var old = f.Seal("输入 12");
        f.StartPcm("不对，改成 21");
        var next = f.Turns.Last();
        Check(old.Disposals == 1 && !ReferenceEquals(old, next), "Fixture must seal the correction on a fresh turn.");
        f.PollAfter(500);
        Check(next.Commits == 1, "Fixture did not commit the replacement audio.");
        var result = Decision("不对，改成 21", "follow");
        next.Result(result);
        f.Intake.Poll();
        Check(f.Phrases.Count == 1 && f.Phrases[0].Local == "输入 12 不对，改成 21" && !f.Phrases[0].Declined &&
            ReferenceEquals(f.Phrases[0].Live, result),
            "Matching digits in the replacement should not conflict with digits from separately committed audio. Observed: " + f.DescribePhrases());
    }

    static void SilenceAndProviderOnlyResult()
    {
        using var f = new Fixture();
        f.StartPcm();
        var turn = f.Turns.Single();
        f.Frames(26, 0);
        f.PollAfter(150);
        Check(turn.Commits == 0, "Even at 670 ms, 26 quiet frames must not seal a turn without local text.");
        f.Frames(1, 0, interval: 0);
        f.Intake.Poll();
        Check(turn.Commits == 1, "The 27th quiet frame must permit commit at 670 ms.");
        var result = Decision("ambient speech", "ignore");
        turn.Result(result);
        f.PollAfter(279);
        Check(f.Phrases.Count == 0, "Wait for local recognition until 950 ms after the last voiced frame.");
        f.PollAfter(1);
        f.ExpectPhrase(f.Intake.Epoch, "", result);

        using var edge = new Fixture();
        edge.StartPcm();
        edge.Frames(27, 0);
        edge.PollAfter(129);
        Check(edge.Turns.Single().Commits == 0, "27 quiet frames at 669 ms must still wait for local text.");
        edge.PollAfter(1);
        Check(edge.Turns.Single().Commits == 1, "Commit must be allowed at 670 ms.");
    }

    static void LateLocalFinal()
    {
        using var f = new Fixture();
        f.StartPcm();
        f.Frames(27, 0);
        f.PollAfter(130);
        var turn = f.Turns.Single();
        Check(turn.Commits == 1, "Fixture must seal while the local final is still pending.");
        turn.Result(Decision("输入 21"));
        f.Intake.Poll();
        Check(f.Phrases.Count == 0, "The result must allow time for a late local final.");
        f.Intake.Recognized("输入 12");
        f.Intake.Poll();
        var phrase = f.Phrases.Single();
        Check(phrase.Local == "输入 12" && phrase.Live?.Words == "输入 12" && phrase.Live.Intent.Kind == "ask" && !phrase.Declined,
            "A late local final with conflicting digits must produce a clarification.");
        Check(SpeechPriority.Align("只看预览", Decision("打开预览")) == null,
            "A provider action must not discard a local read-only instruction.");
    }

    static void UnavailableResultWithoutLocalText()
    {
        using var f = new Fixture();
        f.StartPcm();
        f.Frames(27, 0);
        f.PollAfter(130);
        var turn = f.Turns.Single();
        Check(turn.Commits == 1, "Fixture must commit audio without a local final.");
        turn.Result(null);
        f.PollAfter(3229);
        Check(f.Phrases.Count == 0 && f.Intake.LocalOnly && turn.Disposals == 1,
            "A failed provider with no local text must retire while waiting for recognition.");
        f.PollAfter(1);
        f.ExpectPhrase(f.Intake.Epoch, "", declined: true);
    }

    static void FalseStarts()
    {
        using var f = new Fixture();
        f.Intake.Warm();
        var turn = f.Turns.Single();
        f.Frames(1, 4000);
        f.Frames(1, 0);
        f.Frames(1, 4000);
        f.Frames(27, 0);
        f.PollAfter(3000);
        Check(!f.Intake.Active && f.Pauses.Count == 0 && turn.FeedAttempts == 0 && turn.Commits == 0 && f.Phrases.Count == 0,
            "Separated impulse peaks must not start a turn, pause dispatch, or send audio.");

        f.Intake.Hypothesis("嗯");
        f.PollAfter(2399);
        Check(f.Intake.Active && f.Phrases.Count == 0, "An unfinished hypothesis must wait before being declined.");
        f.PollAfter(1);
        f.ExpectPhrase(f.Intake.Epoch, "", declined: true);
        Check(turn.Commits == 0, "The unfinished hypothesis must not commit an audio request.");

        using var silent = new Fixture(cloud: false);
        silent.StartPcm();
        silent.Frames(27, 0);
        silent.PollAfter(3359);
        Check(silent.Phrases.Count == 0, "Local-only silence must allow a late transcript through 3899 ms.");
        silent.PollAfter(1);
        silent.ExpectPhrase(silent.Intake.Epoch, "", declined: true);
    }

    static void AdaptiveNoiseFloor()
    {
        using var baseline = new Fixture(cloud: false);
        baseline.Frames(1, 359);
        baseline.Frames(2, 360);
        Check(baseline.Intake.Active && baseline.Pauses.Count == 1, "At a low noise floor, onset is inclusive at RMS 360.");

        using var f = new Fixture();
        f.Intake.Warm();
        f.Frames(40, -300);
        f.Frames(2, 500);
        Check(!f.Intake.Active && f.Turns.Single().FeedAttempts == 0, "An adapted noise floor must reject peaks that would trigger in quiet.");
        f.Frames(2, -1200);
        Check(f.Intake.Active && f.Pauses.Count == 1, "Speech above the adapted floor must still trigger onset.");
    }

    static byte[] QuietTone(int frequency)
    {
        var pcm = new byte[FrameBytes];
        for (int i = 0; i < pcm.Length; i += 2)
        {
            int value = (int)Math.Round(40 * Math.Sin(Math.PI * i * frequency / 16000));
            pcm[i] = unchecked((byte)value);
            pcm[i + 1] = unchecked((byte)(value >> 8));
        }
        return pcm;
    }

    static void WeakMicrophoneSpeech()
    {
        using var f = new Fixture();
        f.Intake.Warm();
        var turn = f.Turns.Single();
        f.Frames(12, 70);
        f.Frames(10, QuietTone(50));
        byte[] speech = QuietTone(500);
        f.Frames(5, speech);
        Check(!f.Intake.Active && f.Pauses.Count == 0 && turn.FeedAttempts == 0,
            "DC, low-frequency hum and a brief weak burst must not send audio or stop a task.");
        f.Frames(3, speech);
        Check(f.Intake.Active && f.Pauses.Count == 1 && f.Events.IndexOf("pause") < f.Events.IndexOf("feed"),
            "Sustained weak speech must open one turn and pause dispatch before sending PCM.");
        short sample = BitConverter.ToInt16(turn.Audio.Last(), 16);
        Check(turn.Audio.All(pcm => pcm.Length == FrameBytes) && sample == 480 && BitConverter.ToInt16(speech, 16) == 40,
            "The realtime turn must get amplified 16-bit PCM while leaving the original samples intact.");
        f.Frames(1, 15000);
        Check(BitConverter.ToInt16(turn.Audio.Last(), 0) == 15000,
            "A loud frame during a weak turn must not be amplified into clipping.");
        f.Frames(27, 0);
        f.PollAfter(130);
        Check(turn.Commits == 1, "A completed weak input must be submitted once.");
        var result = Decision(Save);
        turn.Result(result);
        f.PollAfter(280);
        f.PollAfter(1000);
        f.ExpectPhrase(f.Intake.Epoch, "", result);
    }

    static void LateLocalFallback()
    {
        foreach (bool cloud in new[] { false, true })
        {
            using var f = new Fixture(cloud);
            f.StartPcm();
            f.Frames(27, 0);
            f.PollAfter(130);
            if (cloud)
            {
                var turn = f.Turns.Single();
                Check(turn.Commits == 1, "Fixture must submit audio before losing realtime recognition.");
                turn.Result(null);
            }
            f.PollAfter(2330);
            Check(f.Intake.Active && f.Intake.LocalOnly && f.Phrases.Count == 0,
                "The local decoder must still be able to finish after three seconds of trailing silence.");
            f.Intake.Recognized(Save);
            f.PollAfter(90);
            f.PollAfter(1200);
            f.ExpectPhrase(f.Intake.Epoch, Save);
        }
    }

    static void QuietSpeechAfterTyping()
    {
        using var f = new Fixture();
        f.Intake.Warm();
        f.Frames(24, 0);
        f.Intake.Interrupt();
        f.Intake.Hypothesis("上一次说的话");
        Check(!f.Intake.Active, "A delayed hypothesis must not start audio after a typed turn.");
        byte[] whisper = Pcm(185);
        for (int i = 0; i < whisper.Length; i += 4)
        {
            whisper[i] = unchecked((byte)-185);
            whisper[i + 1] = 255;
        }
        for (int i = 0; i < 3; i++)
        {
            f.Elapse(20);
            f.Intake.Samples(whisper, 0, whisper.Length);
        }
        Check(!f.Intake.Active, "Brief low-level noises must not start a turn.");
        f.Elapse(20);
        f.Intake.Samples(whisper, 0, whisper.Length);
        Check(f.Intake.Active && f.Pauses.Count == 1 && f.Turns.Last().FeedAttempts > 0,
            "Sustained quiet speech should reopen audio and reach the real-time turn.");
        f.Intake.Recognized(Save);
        f.PollAfter(500);
        var turn = f.Turns.Last();
        Check(turn.Commits == 1, "Quiet speech should commit.");
        f.Intake.Recognized("停");
        f.ExpectPhrase(f.Intake.Epoch, "停");
        Check(turn.Disposals == 1, "Local stop must withdraw the quiet turn.");
    }

    static void PcmFramingAndTailLimit()
    {
        using var f = new Fixture();
        f.Intake.Warm();
        var turn = f.Turns.Single();
        var frames = Enumerable.Range(0, 13).Select(i => Pcm(10 + i)).Concat(new[] { Pcm(-1000), Pcm(1100) }).ToArray();
        byte[] padded = new byte[] { 255, 255, 255 }.Concat(frames.SelectMany(pcm => pcm)).Concat(new byte[] { 255 }).ToArray();
        f.Intake.Samples(padded, 3, 641);
        f.Intake.Samples(padded, 644, FrameBytes * frames.Length - 642);
        Check(turn.Audio.Count == 0, "A partial frame must not satisfy the second voiced frame or send pre-roll.");
        f.Intake.Samples(padded, padded.Length - 2, 1);
        Check(turn.Audio.Count == 11 && turn.Audio.SelectMany(pcm => pcm).SequenceEqual(frames.Skip(4).SelectMany(pcm => pcm)),
            "Odd-byte chunks and a nonzero source offset must preserve the 11 newest frames in order.");

        f.Frames(31, 0);
        Check(turn.Audio.Count == 41 && turn.Audio.Skip(11).All(pcm => pcm.All(b => b == 0)),
            "At most 30 quiet tail frames may be forwarded while Poll is stalled.");
    }

    static void TextLimits()
    {
        using var f = new Fixture(cloud: false);
        f.Intake.Hypothesis(new string('x', 321));
        Check(f.Previews.Count == 0, "A 321-character hypothesis must not be shown.");
        f.Intake.Hypothesis(new string('x', 320));
        Check(f.Previews.Single().Words.Length == 320, "A 320-character hypothesis must be shown.");
        string max = new string('字', 1600);
        f.Intake.Recognized(max);
        f.ExpectPhrase(f.Intake.Epoch, max);

        using var longTurn = new Fixture();
        longTurn.StartPcm(max);
        longTurn.Intake.Recognized("字");
        longTurn.ExpectPhrase(longTurn.Intake.Epoch, max + " 字", declined: true);
        Check(longTurn.Turns.Single().Commits == 0, "The assembled transcript must be declined as soon as it exceeds 1600 characters.");
        Check(SpeechPriority.Control("停".PadRight(80)) == "stop" && SpeechPriority.Control("停".PadRight(81)) == "",
            "The exact-control input limit must accept 80 characters and reject 81.");
    }

    static void TurnLimits()
    {
        using var f = new Fixture();
        f.Frames(2, 1000);
        var turn = f.Turns.Single();
        f.Frames(3500, 1000);
        f.Intake.Poll();
        Check(f.Intake.Active && f.Phrases.Count == 0 && turn.FeedAttempts == 3502, "3500 active frames must still be forwarded.");
        f.Frames(1, 1000);
        f.Intake.Poll();
        f.ExpectPhrase(f.Intake.Epoch, "", declined: true);
        Check(turn.FeedAttempts == 3502 && turn.Commits == 0, "The 3501st active frame must neither be forwarded nor committed.");

        using var wall = new Fixture(cloud: false);
        wall.Frames(2, 1000);
        wall.Elapse(75000);
        wall.Frames(1, 1000, interval: 0);
        wall.Intake.Poll();
        Check(wall.Intake.Active && wall.Phrases.Count == 0, "A turn with ongoing voice must survive exactly 75000 ms.");
        wall.PollAfter(1);
        wall.ExpectPhrase(wall.Intake.Epoch, "", declined: true);
    }

    static byte[] Pcm(int sample)
    {
        var frame = new byte[FrameBytes];
        for (int i = 0; i < frame.Length; i += 2)
        {
            frame[i] = unchecked((byte)sample);
            frame[i + 1] = unchecked((byte)(sample >> 8));
        }
        return frame;
    }

    sealed class Fixture : IDisposable
    {
        internal readonly SpeechIntake Intake;
        internal readonly List<FakeTurn> Turns = new List<FakeTurn>();
        internal readonly List<int> Pauses = new List<int>();
        internal readonly List<int> Announcements = new List<int>();
        internal readonly List<(int Id, string Words)> Previews = new List<(int, string)>();
        internal readonly List<SpokenPhrase> Phrases = new List<SpokenPhrase>();
        internal readonly List<bool> Routes = new List<bool>();
        internal readonly List<string> Events = new List<string>();
        internal bool Permitted = true;
        internal int OpenAttempts;
        long now = 10000;

        internal Fixture(bool cloud = true, Func<FakeTurn, ISpeechTurn> open = null)
        {
            ISpeechTurn Open(Func<CancellationToken, Task> announce, Action<string> preview)
            {
                OpenAttempts++;
                var turn = new FakeTurn(announce, preview, Events);
                var connection = open == null ? turn : open(turn);
                if (connection != null) Turns.Add(turn);
                return connection;
            }
            Intake = new SpeechIntake(cloud ? (Func<Func<CancellationToken, Task>, Action<string>, ISpeechTurn>)Open : null,
                (id, token) => { token.ThrowIfCancellationRequested(); Announcements.Add(id); return Task.CompletedTask; },
                id => { Events.Add("pause"); Pauses.Add(id); },
                (id, words) => Previews.Add((id, words)),
                phrase => { Events.Add("dispatch"); Phrases.Add(phrase); },
                Routes.Add, () => Permitted, () => now);
        }

        internal void Elapse(int milliseconds) => now += milliseconds;

        internal void PollAfter(int milliseconds)
        {
            Elapse(milliseconds);
            Intake.Poll();
        }

        internal void Frames(int count, int sample, int interval = 20) => Frames(count, Pcm(sample), interval);

        internal void Frames(int count, byte[] frame, int interval = 20)
        {
            for (int i = 0; i < count; i++)
            {
                Elapse(interval);
                Intake.Samples(frame, 0, frame.Length);
            }
        }

        internal void StartPcm(string words = null)
        {
            Frames(3, 1000);
            if (words != null) Intake.Recognized(words);
        }

        internal FakeTurn Seal(string words)
        {
            StartPcm(words);
            PollAfter(500);
            var turn = Turns.Last();
            Check(turn.Commits == 1 && Phrases.Count == 0, "Fixture did not reach a sealed, undispatched turn.");
            return turn;
        }

        internal void ExpectPhrase(int epoch, string words, SpeechDecision decision = null, bool declined = false)
        {
            Check(Phrases.Count == 1 && Phrases[0].Id == epoch && Phrases[0].Local == words &&
                ReferenceEquals(Phrases[0].Live, decision) && Phrases[0].Declined == declined,
                "Expected a single phrase with matching epoch, local text, live decision and declined state. Observed: " + DescribePhrases());
            Check(!Intake.Active, "Dispatch must close the active turn.");
        }

        internal string DescribePhrases() => Phrases.Count == 0 ? "none" : string.Join("; ", Phrases.Select(p =>
            $"epoch={p.Id}, local='{Short(p.Local)}', live='{Short(p.Live?.Words)}', kind={p.Live?.Intent.Kind ?? "none"}, declined={p.Declined}"));

        static string Short(string value) => value != null && value.Length > 60 ? value.Substring(0, 60) + "…" : value ?? "";

        internal void ExpectStaleAnnouncement(FakeTurn turn)
        {
            try { turn.Announce(CancellationToken.None).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("An inactive or stale connection was allowed to announce an audio destination.");
        }

        public void Dispose() => Intake.Dispose();
    }

    sealed class FakeTurn : ISpeechTurn
    {
        readonly TaskCompletionSource<SpeechDecision> completion = new TaskCompletionSource<SpeechDecision>();
        readonly List<string> events;
        internal readonly Func<CancellationToken, Task> Announce;
        internal readonly Action<string> Preview;
        internal readonly List<byte[]> Audio = new List<byte[]>();
        internal int FeedAttempts, Commits, Disposals;
        internal bool AcceptAudio = true;
        public bool Ready => true;
        public Task<SpeechDecision> Completion => completion.Task;

        internal FakeTurn(Func<CancellationToken, Task> announce, Action<string> preview, List<string> events)
        {
            Announce = announce;
            Preview = preview;
            this.events = events;
        }

        public bool Feed(byte[] pcm)
        {
            Check(Disposals == 0 && Commits == 0, "Intake fed a disposed or committed turn.");
            FeedAttempts++;
            events.Add("feed");
            if (!AcceptAudio) return false;
            Audio.Add((byte[])pcm.Clone());
            return true;
        }

        public void Commit()
        {
            Check(Disposals == 0 && Commits == 0, "Intake committed a disposed or already committed turn.");
            Commits++;
        }

        // Keep provider callbacks controllable after disposal to reproduce already-in-flight events.
        public void Dispose() { Disposals++; events.Add("dispose"); }
        internal void Result(SpeechDecision result) => completion.SetResult(result);
        internal void Cancel() => completion.SetCanceled();
        internal void Fault()
        {
            completion.SetException(new InvalidOperationException("synthetic provider failure"));
            _ = completion.Task.Exception;
        }
    }
}
