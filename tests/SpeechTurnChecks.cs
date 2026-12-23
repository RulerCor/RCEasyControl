using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Map = System.Collections.Generic.Dictionary<string, object>;

internal static class SpeechTurnChecks
{
    const int Frame = 640, MinAudio = 5 * Frame, Batch = 10 * Frame;
    const int QueueLimit = 150 * Frame, TurnLimit = 3750 * Frame, WaitMs = 8000;
    const string Key = "fixture-speechpump-key", OtherKey = "fixture-speechpump-other";
    const string Words = "别关闭记事本，请看颜色";
    const string OpenAiUrl = "https://api.openai.com/v1/responses";
    const string GoogleUrl = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";
    static readonly string Result = Json.Dump(new { words = Words, op = "guide", text = "view", app = "记事本" });

    static int Main() => Run().GetAwaiter().GetResult();

    static async Task<int> Run()
    {
        (string name, Func<Task> run)[] cases =
        {
            ("current provider and proxy / local-only isolation", Routes),
            ("setup gate / destination gate / ordered copied and batched audio", PumpFlow),
            ("open timeout", () => SetupTimeout(blockOpen: true)),
            ("setup confirmation timeout", () => SetupTimeout(blockOpen: false)),
            ("slow setup within the new deadline", SlowSetup),
            ("destination acknowledgement timeout", DestinationTimeout),
            ("blocked send timeout", WriteTimeout),
            ("committed result timeout", ResultTimeout),
            ("ready idle outlives setup timer", ReadyIdle),
            ("stop during startup scrubs queued copies", StopWhileOpening),
            ("stop during destination acknowledgement suppresses send and scrubs queue", StopAtDestination),
            ("local cancellation drops late response and isolates next turn", CancelAndNext),
            ("local cancellation during result classification", CancelDuringClassification),
            ("real Gemini protocol round trip", () => GeminiRoundTrip(withdraw: false)),
            ("Gemini tool cancellation before release", () => GeminiRoundTrip(withdraw: true)),
            ("malformed and out-of-turn intent envelopes", RejectedIntents),
            ("queue limit", QueueBound),
            ("cumulative PCM limit", TurnBound),
            ("minimum PCM and invalid input", BadPcm),
            ("server frame budget at boundary", () => FrameBound(extra: false)),
            ("server frame budget over boundary", () => FrameBound(extra: true)),
            ("offline faults and teardown isolation", OfflineFaults),
            ("ReadFrame fragments and split UTF-8", ReadFragments),
            ("ReadFrame byte and fragment limits", ReadBounds),
            ("ReadFrame binary, close, malformed data and cancellation", ReadRejections)
        };
        int passed = 0;
        foreach (var (name, run) in cases)
        {
            try
            {
                await run();
                Console.WriteLine("PASS " + name);
                passed++;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL " + name + Environment.NewLine + error);
            }
        }
        Console.WriteLine($"{passed}/{cases.Length} SpeechTurn checks passed.");
        return passed == cases.Length ? 0 : 1;
    }

    static async Task Routes()
    {
        var options = new ModelOptions { Url = OpenAiUrl, Model = "fixture-task-model", Key = Key, UseSystemProxy = true };
        var first = SpeechRoute.Select(options, false);
        options.Url = GoogleUrl;
        options.Key = OtherKey;
        options.UseSystemProxy = false;
        var second = SpeechRoute.Select(options, false);
        Check(first != null && second != null, "Both official task routes can select speech");
        Check(SpeechRoute.Select(options, true) == null, "Local-only selection never opens a cloud route");
        Check(SpeechRoute.Select(new ModelOptions { Url = "https://fixture.invalid/v1/responses", Key = Key }, false) == null,
            "Compatible endpoint never receives the speech route");
        Check(SpeechRoute.Select(new ModelOptions { Url = OpenAiUrl, Key = "" }, false) == null &&
            SpeechRoute.Select(new ModelOptions { Url = GoogleUrl, Key = "bad key" }, false) == null,
            "Missing and invalid credentials disable cloud speech");

        var openAi = new Wire();
        var gemini = new Wire();
        using var firstTurn = Turn(openAi, route: first);
        using var nextTurn = Turn(gemini, route: second);
        var currentOpenAi = await Within(openAi.Opened.Task, "OpenAI route handed to socket");
        var currentGemini = await Within(gemini.Opened.Task, "Gemini route handed to socket");
        Check(ReferenceEquals(first, currentOpenAi) && !currentOpenAi.Google && currentOpenAi.UseSystemProxy &&
            currentOpenAi.LiveModel == "gpt-realtime-2.1" && currentOpenAi.Key == Key, "Original OpenAI route snapshot");
        Check(ReferenceEquals(second, currentGemini) && currentGemini.Google && !currentGemini.UseSystemProxy &&
            currentGemini.LiveModel == "gemini-4-live" && currentGemini.Key == OtherKey, "New Gemini route snapshot");
        firstTurn.Dispose();
        nextTurn.Dispose();
        await Finished(firstTurn, openAi, SpeechDecision.Withdrawn);
        await Finished(nextTurn, gemini, SpeechDecision.Withdrawn);
    }

    static async Task PumpFlow()
    {
        var open = Signal<bool>();
        var destination = Signal<bool>();
        var destinationEntered = Signal<bool>();
        var write = Signal<bool>();
        var wire = new Wire
        {
            OpenGate = open.Task,
            BeforeSend = data => data.StartsWith("head:", StringComparison.Ordinal) ? write.Task : null
        };
        var codec = new Codec(encode: true);
        var previews = new Trace<string>();
        using var turn = Turn(wire, codec, before: ct =>
        {
            destinationEntered.TrySetResult(true);
            return WithCancellation(destination.Task, ct);
        }, preview: previews.Add);
        await Within(wire.Opened.Task, "blocked Open");
        var expected = new List<byte>();
        var borrowed = new byte[Frame];
        for (int i = 1; i <= 13; i++)
        {
            for (int j = 0; j < borrowed.Length; j++) borrowed[j] = (byte)(i * 19 + j);
            expected.AddRange(borrowed);
            Check(turn.Feed(borrowed), "Microphone callback can enqueue while Open is blocked");
            Array.Clear(borrowed, 0, borrowed.Length);
        }
        Check(wire.Sends.Count == 0 && !destinationEntered.Task.IsCompleted, "No send or destination prompt during Open");

        open.TrySetResult(true);
        Check(await wire.Sends.At(0) == "setup", "Setup is the first write");
        wire.Push(new SpeechSignal { Reply = "setup-reply", Preview = "pre-setup" });
        Check(await wire.Sends.At(1) == "setup-reply", "Required setup reply is serialized");
        await wire.Reads.At(1);
        await StaysPending(destinationEntered.Task, "Setup reply cannot trigger destination acknowledgement");
        Check(codec.AudioCalls.Count == 0 && wire.Sends.Count == 2 && previews.Count == 0 &&
            !destinationEntered.Task.IsCompleted, "Audio waits for actual setup confirmation");

        wire.Push(new SpeechSignal { Ready = true, Preview = "pre-audio" });
        await Within(destinationEntered.Task, "destination acknowledgement invoked");
        await StaysPending(wire.FirstAudio.Task, "No audio write can overtake destination acknowledgement");
        Check(codec.AudioCalls.Count == 0 && wire.Sends.Count == 2 && previews.Count == 0,
            "No encoding or sending audio while the destination prompt is blocked");
        destination.TrySetResult(true);
        string head = await wire.Sends.At(2);
        Check(head.StartsWith("head:", StringComparison.Ordinal) && wire.Sends.Count == 3 &&
            wire.ActiveWrites == 1 && wire.ActiveReads == 1,
            "First write is in flight with one outstanding reader and no overlapping write");
        write.TrySetResult(true);
        await wire.Sends.At(5);
        string[] audio = wire.Sends.Items.Skip(2).Take(4).ToArray();
        Check(audio.Select(s => s.Substring(0, s.IndexOf(':'))).SequenceEqual(new[] { "head", "tail", "head", "tail" }) &&
            audio.SelectMany(s => Convert.FromBase64String(s.Substring(s.IndexOf(':') + 1))).SequenceEqual(expected),
            "Coalesced and split messages preserve the order and contents of borrowed PCM");
        Check(codec.AudioCalls.Items.Select(p => p.Length).SequenceEqual(new[] { Batch, 3 * Frame }),
            "Startup backlog coalesces at a 10-frame boundary");

        wire.Push(new SpeechSignal { Preview = "样例预览" });
        Check(await previews.At(0) == "样例预览", "Preview while speaking reaches local callback");
        wire.Push(new SpeechSignal { Preview = new string('x', 321) });
        await wire.Reads.At(4);
        Check(previews.Count == 1, "Oversized preview is discarded");

        turn.Commit();
        turn.Commit();
        Check(!turn.Feed(new byte[Frame]), "Commit rejects later microphone frames");
        Check(await wire.Sends.At(6) == "seal-1" && await wire.Sends.At(7) == "seal-2",
            "Seal follows every audio message exactly once");
        wire.Push(new SpeechSignal { Preview = "post-commit", Result = Result });
        AssertDecision(await Finished(turn, wire));
        Check(previews.Count == 1 && wire.Sends.Count == 8 && codec.AudioCalls.Items.All(Cleared),
            "No final preview or duplicate seal, and pump-owned audio is scrubbed");
    }

    static async Task SetupTimeout(bool blockOpen)
    {
        var wire = new Wire { OpenGate = blockOpen ? Signal<bool>().Task : null, ReadFailsOnCancellation = !blockOpen };
        using var turn = Turn(wire, setupMs: 300);
        await Within(wire.Opened.Task, "Open started");
        if (!blockOpen) await wire.Reads.At(0);
        Check(turn.Feed(new byte[MinAudio]), "PCM is accepted before setup timeout");
        var copies = PendingCopies(turn);
        await Finished(turn, wire, null);
        var stage = blockOpen ? "[LiveConnect]" : "[LiveSetupSent]";
        Check(TraceBook.Report().Split('\n').Any(line => line.Contains(stage) && line.Contains("Timeout 0x")),
            "Setup cancellation did not report a timeout in its original phase");
        Check(copies.Length == 1 && Cleared(copies[0]) && PendingCopies(turn).Length == 0 &&
            wire.Sends.Count == (blockOpen ? 0 : 1), "Setup timeout scrubs its queue with no audio write");
    }

    static async Task SlowSetup()
    {
        var wire = new Wire();
        using var turn = new SpeechTurn(Route(), _ => Task.CompletedTask, null, () => wire, new Codec());
        await Within(wire.Opened.Task, "Open started");
        await wire.Reads.At(0);
        await Task.Delay(5700);
        Check(!turn.Completion.IsCompleted, "A slow but active setup hit the old deadline");
        await Ready(wire);
        await wire.Reads.At(1);
        Check(turn.Ready && !turn.Completion.IsCompleted, "Late setup confirmation did not enable realtime voice");
    }

    static async Task DestinationTimeout()
    {
        var wire = new Wire();
        var entered = Signal<bool>();
        var never = Signal<bool>();
        using var turn = Turn(wire, before: ct =>
        {
            entered.TrySetResult(true);
            return WithCancellation(never.Task, ct);
        });
        await Ready(wire);
        Check(turn.Feed(new byte[MinAudio]), "Destination timeout has queued PCM");
        await Within(entered.Task, "Destination acknowledgement waiting");
        await Finished(turn, wire, null);
        Check(wire.Sends.Count == 1, "Destination timeout never sends audio");
    }

    static async Task WriteTimeout()
    {
        var never = Signal<bool>();
        var codec = new Codec();
        var wire = new Wire { BeforeSend = data => data == "audio" ? never.Task : null };
        using var turn = Turn(wire, codec);
        await Ready(wire);
        Check(turn.Feed(Pcm(MinAudio)), "Send timeout starts with PCM data");
        turn.Commit();
        Check(await wire.Sends.At(1) == "audio" && wire.ActiveWrites == 1, "Audio write is actually stalled");
        await Finished(turn, wire, null);
        Check(wire.Sends.Count == 2 && Cleared(codec.AudioCalls.Items.Single()), "Failed write is scrubbed with no seal");
    }

    static async Task ResultTimeout()
    {
        var wire = new Wire();
        using var turn = Turn(wire, resultMs: 300);
        await Ready(wire);
        await Seal(turn, wire);
        await Finished(turn, wire, null);
    }

    static async Task ReadyIdle()
    {
        var wire = new Wire();
        int prompted = 0;
        using var turn = Turn(wire, before: _ =>
        {
            Interlocked.Increment(ref prompted);
            return Task.CompletedTask;
        }, setupMs: 600);
        Check(!turn.Ready, "Transport cannot report ready before the setup acknowledgement");
        await Ready(wire);
        await wire.Reads.At(1);
        Check(turn.Ready, "The provider setup acknowledgement must report readiness");
        await Task.Delay(850);
        Check(!turn.Completion.IsCompleted && prompted == 0 && wire.Sends.Count == 1,
            "Warm setup wait is disabled once ready, with no destination prompt or silent audio");
        turn.Dispose();
        await Finished(turn, wire, SpeechDecision.Withdrawn);
    }

    static async Task StopWhileOpening()
    {
        var never = Signal<bool>();
        var wire = new Wire { OpenGate = never.Task };
        using var turn = Turn(wire);
        await Within(wire.Opened.Task, "Open pending");
        var borrowed = Pcm(MinAudio);
        Check(turn.Feed(borrowed), "Startup queues an input copy");
        var copy = PendingCopies(turn).Single();
        Check(!ReferenceEquals(copy, borrowed) && copy.SequenceEqual(borrowed), "Queue owns its copy");
        turn.Dispose();
        turn.Commit();
        turn.Dispose();
        await Finished(turn, wire, SpeechDecision.Withdrawn);
        Check(Cleared(copy) && PendingCopies(turn).Length == 0 && borrowed.All(b => b == 0x5a) && wire.Sends.Count == 0,
            "Stop scrubs owned data and leaves the borrowed buffer intact");
        Check(!turn.Feed(borrowed), "Stopped pump rejects further data");
    }

    static async Task StopAtDestination()
    {
        var entered = Signal<bool>();
        var released = Signal<bool>();
        var wire = new Wire();
        var codec = new Codec();
        using var turn = Turn(wire, codec, before: ct =>
        {
            entered.TrySetResult(true);
            return WithCancellation(released.Task, ct);
        });
        await Ready(wire);
        Check(turn.Feed(Pcm(Batch)), "First batch queued");
        await Within(entered.Task, "First batch taken before destination acknowledgement");
        Check(turn.Feed(Pcm(Frame)), "Second batch queues independently of the destination UI");
        var copy = PendingCopies(turn).Single();
        turn.Dispose();
        released.TrySetResult(true);
        await Finished(turn, wire, SpeechDecision.Withdrawn);
        Check(Cleared(copy) && PendingCopies(turn).Length == 0 && wire.Sends.Count == 1,
            "Stop clears the backlog and prevents transmission even when UI acknowledgement races with stop");
    }

    static async Task CancelAndNext()
    {
        var stale = new Wire();
        using var first = Turn(stale);
        await Ready(stale);
        await Seal(first, stale);
        first.Dispose();
        stale.Push(new SpeechSignal { Result = Result });
        await Finished(first, stale, SpeechDecision.Withdrawn);

        var next = new Wire();
        using var second = Turn(next);
        await Ready(next);
        await Seal(second, next);
        Check(!second.Completion.IsCompleted, "Previous socket response cannot finish a new turn");
        next.Push(new SpeechSignal { Result = Json.Dump(new { words = "继续等待", op = "wait", text = "", app = "" }) });
        var own = await Finished(second, next);
        Check(own?.Words == "继续等待" && own.Intent.Kind == "wait", "New turn uses its own result");
    }

    static async Task CancelDuringClassification()
    {
        var wire = new Wire();
        var entered = Signal<bool>();
        using var release = new ManualResetEventSlim();
        var codec = new Codec
        {
            BeforeRead = signal =>
            {
                if (signal.Result == null) return;
                entered.TrySetResult(true);
                Check(release.Wait(WaitMs), "Test released protocol classifier");
            }
        };
        using var turn = Turn(wire, codec);
        await Ready(wire);
        await Seal(turn, wire);
        wire.Push(new SpeechSignal { Result = Result });
        try
        {
            await Within(entered.Task, "Protocol is classifying the committed response");
            turn.Dispose();
        }
        finally { release.Set(); }
        var decision = await Finished(turn, wire);
        Check(ReferenceEquals(decision, SpeechDecision.Withdrawn),
            "Stop during classification must withdraw the pending result; got " + (decision?.Intent.Kind ?? "null"));
    }

    static async Task GeminiRoundTrip(bool withdraw)
    {
        var ack = Signal<bool>();
        var wire = new Wire
        {
            BeforeSend = text => withdraw && text.StartsWith("{\"toolResponse\"", StringComparison.Ordinal) ? ack.Task : null
        };
        var previews = new Trace<string>();
        // No injected codec. The selected provider instantiates the actual Gemini state machine.
        using var turn = new SpeechTurn(Route(google: true), _ => Task.CompletedTask, previews.Add, () => wire);
        var setup = (Map)Parse(await wire.Sends.At(0))["setup"];
        Check((string)setup["model"] == "models/gemini-4-live" && !wire.Sends.Items[0].Contains(Key),
            "Gemini setup uses provider model and keeps the fixture key out of JSON");
        var pcm = Pcm(MinAudio);
        Check(turn.Feed(pcm), "Gemini buffers PCM while waiting for setupComplete");
        await wire.Reads.At(0);
        Check(wire.Sends.Count == 1, "Gemini has no realtimeInput before setupComplete");
        wire.Push(Parse("{\"setupComplete\":{}}"));
        Check(((Map)Parse(await wire.Sends.At(1))["realtimeInput"]).ContainsKey("activityStart"), "Gemini starts manual activity");
        var audio = (Map)((Map)Parse(await wire.Sends.At(2))["realtimeInput"])["audio"];
        Check((string)audio["mimeType"] == "audio/pcm;rate=16000" &&
            Convert.FromBase64String((string)audio["data"]).SequenceEqual(pcm), "Gemini sends unchanged PCM16");
        wire.Push(Parse("{\"serverContent\":{\"inputTranscription\":{\"text\":\"记事本\"}}}"));
        Check(await previews.At(0) == "记事本", "Gemini partial words reach the preview callback");
        turn.Commit();
        Check(((Map)Parse(await wire.Sends.At(3))["realtimeInput"]).ContainsKey("activityEnd"), "Gemini ends activity before classification");
        wire.Push(Parse(Json.Dump(new
        {
            toolCall = new { functionCalls = new[] { new { id = "fixture-call", name = "route_speech", args = Parse(Result) } } }
        })));
        var toolReply = (Map)Parse(await wire.Sends.At(4))["toolResponse"];
        var response = (Map)((object[])toolReply["functionResponses"]).Single();
        Check((string)response["id"] == "fixture-call" && (string)response["name"] == "route_speech",
            "Pump writes the Gemini acknowledgement for the same call");
        if (withdraw)
        {
            wire.Push(Parse("{\"toolCallCancellation\":{\"ids\":[\"fixture-call\"]}}"));
            ack.TrySetResult(true);
            await Finished(turn, wire, SpeechDecision.Withdrawn);
        }
        else
            AssertDecision(await Finished(turn, wire));
        Check(wire.Sends.Count == 5, "Gemini emits one acknowledgement and no replay");
    }

    static async Task RejectedIntents()
    {
        foreach (var (label, envelope) in new[]
        {
            ("off-phrase target", Json.Dump(new { words = "看颜色", op = "guide", text = "view", app = "记事本" })),
            ("unknown operation", Json.Dump(new { words = "看颜色", op = "unknown", text = "", app = "" })),
            ("fixture credential in words", Json.Dump(new { words = Key, op = "wait", text = "", app = "" })),
            ("fixture credential in answer", Json.Dump(new { words = "问好", op = "answer", text = Key, app = "" })),
            ("duplicate field", "{\"words\":\"样例\",\"op\":\"wait\",\"op\":\"ignore\",\"app\":\"\"}"),
            ("non-string field", "{\"words\":\"样例\",\"op\":\"wait\",\"text\":1,\"app\":\"\"}"),
            ("overlong words", Json.Dump(new { words = new string('x', 1601), op = "wait", text = "", app = "" }))
        })
        {
            var wire = new Wire();
            using var turn = Turn(wire);
            await Ready(wire);
            await Seal(turn, wire);
            wire.Push(new SpeechSignal { Result = envelope });
            Check(await Finished(turn, wire) == null, "Reject " + label);
        }

        var premature = new Wire();
        using var earlyTurn = Turn(premature);
        await Ready(premature);
        premature.Push(new SpeechSignal { Result = Result });
        await Finished(earlyTurn, premature, null);
        Check(premature.Sends.Count == 1, "Valid-looking result cannot bypass commit");
    }

    static async Task QueueBound()
    {
        var wire = new Wire { OpenGate = Signal<bool>().Task };
        using var turn = Turn(wire);
        await Within(wire.Opened.Task, "Queue test blocks setup");
        var input = Pcm(Batch);
        for (int i = 0; i < QueueLimit / Batch; i++)
            Check(turn.Feed(input), "Accept exactly three seconds of waiting PCM");
        var queued = PendingCopies(turn);
        Check(queued.Sum(bytes => bytes.Length) == QueueLimit, "Queue accounted for exactly its configured byte budget");
        Check(!turn.Feed(Pcm(Frame)), "Reject a frame beyond the waiting byte budget");
        await Finished(turn, wire, SpeechDecision.Withdrawn);
        Check(queued.All(Cleared) && PendingCopies(turn).Length == 0 && wire.Sends.Count == 0, "Overflow scrubs queue and aborts without audio");
    }

    static async Task TurnBound()
    {
        var wire = new Wire();
        var codec = new Codec();
        using var turn = Turn(wire, codec);
        await Ready(wire);
        var pcm = Pcm(Batch);
        for (int i = 1; i <= TurnLimit / Batch; i++)
        {
            Check(turn.Feed(pcm), "Accept PCM up to the total limit at batch " + i);
            Check(await wire.Sends.At(i) == "audio", "Drain each batch so this checks total rather than waiting bytes");
        }
        Check(!turn.Feed(Pcm(Frame)), "Reject any additional frame after 75 seconds of PCM");
        await Finished(turn, wire, SpeechDecision.Withdrawn);
        Check(codec.AudioCalls.Items.Sum(b => b.Length) == TurnLimit && codec.AudioCalls.Items.All(Cleared),
            "All accepted PCM reached the codec and was scrubbed");
    }

    static async Task BadPcm()
    {
        foreach (byte[] input in new[] { null, Array.Empty<byte>(), new byte[Frame - 1] })
        {
            var wire = new Wire();
            using var turn = Turn(wire);
            await Ready(wire);
            Check(!turn.Feed(input), "Reject null, empty and partial PCM");
            await Finished(turn, wire, SpeechDecision.Withdrawn);
            Check(wire.Sends.Count == 1, "Invalid PCM never reaches the wire");
        }
        var shortWire = new Wire();
        using var shortTurn = Turn(shortWire);
        await Ready(shortWire);
        Check(shortTurn.Feed(new byte[MinAudio - Frame]), "Queue sub-minimum speech provisionally");
        shortTurn.Commit();
        await Finished(shortTurn, shortWire, SpeechDecision.Withdrawn);
        Check(!shortWire.Sends.Items.Contains("seal-1"), "A sub-minimum utterance is never finalized");
    }

    static async Task FrameBound(bool extra)
    {
        var wire = new Wire();
        using var turn = Turn(wire);
        await Ready(wire);
        await Seal(turn, wire);
        // Setup confirmation and the final result each consume one frame.
        for (int i = 0; i < 4094 + (extra ? 1 : 0); i++) wire.Push(new SpeechSignal());
        wire.Push(new SpeechSignal { Result = Result });
        var result = await Finished(turn, wire);
        if (extra) Check(result == null, "A 4097th server frame cannot return a result");
        else AssertDecision(result);
    }

    static async Task OfflineFaults()
    {
        var ready = Signal<bool>();
        using (var turn = new SpeechTurn(Route(), _ => Task.CompletedTask, null, () =>
        {
            ready.TrySetResult(true);
            throw FixtureFault();
        }))
        {
            await Within(ready.Task, "Factory fault injected");
            Check(await Within(turn.Completion, "Factory failure settles") == null, "Factory exception permits local fallback");
        }

        var open = new Wire { OpenGate = Task.FromException(FixtureFault()), FailCleanup = true };
        using (var turn = Turn(open)) await Finished(turn, open, null);

        var send = new Wire { BeforeSend = _ => Task.FromException(FixtureFault()) };
        using (var turn = Turn(send)) await Finished(turn, send, null);

        var receive = new Wire();
        using (var turn = Turn(receive))
        {
            await Ready(receive);
            receive.FailRead();
            await Finished(turn, receive, null);
        }

        var decode = new Wire();
        using (var turn = Turn(decode, new Codec { BeforeRead = _ => throw FixtureFault() }))
        {
            await decode.Sends.At(0);
            decode.Push(new SpeechSignal { Ready = true });
            await Finished(turn, decode, null);
        }

        var destination = new Wire();
        using (var turn = Turn(destination, before: _ => Task.FromException(FixtureFault())))
        {
            await Ready(destination);
            Check(turn.Feed(Pcm(MinAudio)), "Injected destination failure has audio pending");
            await Finished(turn, destination, null);
            Check(destination.Sends.Count == 1, "Destination exception never transmits audio");
        }

        var healthy = new Wire();
        using var next = Turn(healthy);
        await Ready(healthy);
        await Seal(next, healthy);
        healthy.Push(new SpeechSignal { Result = Result });
        AssertDecision(await Finished(next, healthy));
    }

    static async Task ReadFragments()
    {
        const string value = "你好🎙";
        byte[] raw = Encoding.UTF8.GetBytes("{\"value\":\"" + value + "\"}");
        var fragments = raw.Select((b, i) => new Piece(new[] { b }, WebSocketMessageType.Text, i == raw.Length - 1));
        using var wire = new FrameWire(fragments);
        var scratch = Pcm(8192);
        var map = await SpeechSocket.ReadFrame(wire, scratch, false, CancellationToken.None);
        Check((string)map["value"] == value && wire.ReadCount == raw.Length && Cleared(scratch),
            "Text is decoded only after all successive fragments, including a split UTF-8 scalar");
    }

    static async Task ReadBounds()
    {
        string prefix = "{\"value\":\"", suffix = "\"}";
        var at = prefix + new string('x', SpeechSocket.Limit - prefix.Length - suffix.Length) + suffix;
        using var limit = new FrameWire(Split(at));
        var scratch = Pcm(8192);
        var exact = await SpeechSocket.ReadFrame(limit, scratch, false, CancellationToken.None);
        Check(((string)exact["value"]).Length == SpeechSocket.Limit - prefix.Length - suffix.Length && Cleared(scratch),
            "Accept exactly 256 KiB after reassembly");
        await RejectFrame<InvalidDataException>(Split(at + " "));
        var empty = new Piece(Array.Empty<byte>(), WebSocketMessageType.Text, false);
        var end = Text("{}");
        using var pieces = new FrameWire(Enumerable.Repeat(empty, 1023).Append(end));
        var document = await SpeechSocket.ReadFrame(pieces, scratch, false, CancellationToken.None);
        Check(document.Count == 0 && pieces.ReadCount == 1024 && Cleared(scratch), "Accept fragment number 1024");
        Check(await RejectFrame<InvalidDataException>(Enumerable.Repeat(empty, 1024).Append(end)) == 1024,
            "Stop reading before fragment number 1025");
    }

    static async Task ReadRejections()
    {
        var binary = new Piece(Encoding.UTF8.GetBytes("{\"ok\":true}"), WebSocketMessageType.Binary, true);
        using var wire = new FrameWire(new[] { binary });
        var scratch = Pcm(8192);
        var accepted = await SpeechSocket.ReadFrame(wire, scratch, true, CancellationToken.None);
        Check(Equals(accepted["ok"], true) && Cleared(scratch), "Gemini's binary JSON is decoded as UTF-8");
        await RejectFrame<InvalidDataException>(new[] { binary });
        var close = new Piece(Array.Empty<byte>(), WebSocketMessageType.Close, true);
        await RejectFrame<InvalidDataException>(new[] { close });
        await RejectFrame<InvalidDataException>(new[] { Text("{", end: false), close });
        await RejectFrame<InvalidDataException>(new[] { Text("{", end: false), binary }, allowBinary: true);
        await RejectFrame<InvalidDataException>(new[] { Text("[]") });
        await RejectFrame<DecoderFallbackException>(new[] { new Piece(new byte[] { 0xc3, 0x28 }, WebSocketMessageType.Text, true) });
        await RejectFrame<DecoderFallbackException>(new[] { new Piece(new byte[] { 0xe4, 0xb8 }, WebSocketMessageType.Binary, true) },
            allowBinary: true);
        Check(await RejectFrame<OperationCanceledException>(new[] { Text("{}") }, token: new CancellationToken(true)) == 0,
            "Cancellation before first receive does no socket I/O");
    }

    static async Task<int> RejectFrame<T>(IEnumerable<Piece> data, bool allowBinary = false, CancellationToken token = default)
        where T : Exception
    {
        using var wire = new FrameWire(data);
        var scratch = Pcm(8192);
        try { await SpeechSocket.ReadFrame(wire, scratch, allowBinary, token); }
        catch (T)
        {
            Check(Cleared(scratch), "Read buffer is scrubbed on failure");
            return wire.ReadCount;
        }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    static async Task Ready(Wire wire)
    {
        Check(await wire.Sends.At(0) == "setup", "Fixture starts with setup");
        wire.Push(new SpeechSignal { Ready = true });
    }

    static async Task Seal(SpeechTurn turn, Wire wire)
    {
        Check(turn.Feed(Pcm(MinAudio)), "Feed minimum valid utterance");
        turn.Commit();
        Check(await wire.Sends.At(1) == "audio" && await wire.Sends.At(2) == "seal-1" &&
            await wire.Sends.At(3) == "seal-2", "Audio is written before seal");
    }

    static SpeechTurn Turn(Wire wire, Codec codec = null, SpeechRoute route = null,
        Func<CancellationToken, Task> before = null, Action<string> preview = null, int setupMs = 5500, int resultMs = 5000) =>
        new SpeechTurn(route ?? Route(), before ?? (_ => Task.CompletedTask), preview, () => wire, codec ?? new Codec(), setupMs, resultMs);

    static SpeechRoute Route(bool google = false) => SpeechRoute.Select(new ModelOptions
    {
        Url = google ? GoogleUrl : OpenAiUrl,
        Key = Key,
        Model = "fixture-task-model"
    }, false) ?? throw new InvalidOperationException("Fixture route could not be selected");

    static async Task<SpeechDecision> Finished(SpeechTurn turn, Wire wire)
    {
        var result = await Within(turn.Completion, "SpeechTurn completion");
        int reads = wire.Reads.Count;
        if (reads != 0) await wire.ReadExits.At(reads - 1);
        Check(wire.Aborts > 0 && wire.Disposals == 1 && wire.ActiveWrites == 0 && wire.ActiveReads == 0,
            "Socket teardown leaves no writer or reader active");
        Check(!wire.Overlap, "No concurrent receives or writes");
        return result;
    }

    static async Task Finished(SpeechTurn turn, Wire wire, SpeechDecision expected)
    {
        var actual = await Finished(turn, wire);
        Check(ReferenceEquals(actual, expected), expected == null
            ? "Transport failure must allow local fallback"
            : "Explicit cancellation must prevent local replay");
    }

    static void AssertDecision(SpeechDecision result) =>
        Check(result?.Words == Words && result.Intent.Kind == "guide" && result.Intent.Text == "view" &&
            result.Intent.App == "记事本", "Validated decision preserves words, operation and literal target");

    static byte[][] PendingCopies(SpeechTurn turn)
    {
        // Observe the actual owned copies so clearing only the queue cannot satisfy the test.
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var gate = typeof(SpeechTurn).GetField("gate", flags).GetValue(turn);
        lock (gate) return ((Queue<byte[]>)typeof(SpeechTurn).GetField("pending", flags).GetValue(turn)).ToArray();
    }

    static Piece Text(string text, bool end = true) => new Piece(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, end);

    static IEnumerable<Piece> Split(string data)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        for (int offset = 0; offset < bytes.Length; offset += 8192)
        {
            var chunk = bytes.Skip(offset).Take(8192).ToArray();
            yield return new Piece(chunk, WebSocketMessageType.Text, offset + chunk.Length == bytes.Length);
        }
    }

    static byte[] Pcm(int length) => Enumerable.Repeat((byte)0x5a, length).ToArray();
    static bool Cleared(byte[] bytes) => bytes.All(b => b == 0);
    static Map Parse(string text) => (Map)Json.Codec().DeserializeObject(text);
    static IOException FixtureFault() => new IOException("fixture transport fault");
    static TaskCompletionSource<T> Signal<T>() => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task<T> Within<T>(Task<T> task, string stage)
    {
        using var timer = new CancellationTokenSource();
        var timeout = Task.Delay(WaitMs, timer.Token);
        Check(await Task.WhenAny(task, timeout) == task, "Timed out waiting for " + stage);
        timer.Cancel();
        return await task;
    }

    static async Task WithCancellation(Task work, CancellationToken token)
    {
        var cancelled = Signal<bool>();
        using var registration = token.Register(() => cancelled.TrySetCanceled());
        var completed = await Task.WhenAny(work, cancelled.Task);
        await completed;
    }

    static async Task StaysPending(Task observed, string message) =>
        Check(await Task.WhenAny(observed, Task.Delay(120)) != observed, message);

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    sealed class Trace<T>
    {
        readonly List<T> items = new List<T>();
        readonly Dictionary<int, TaskCompletionSource<T>> waits = new Dictionary<int, TaskCompletionSource<T>>();
        internal int Count { get { lock (items) return items.Count; } }
        internal T[] Items { get { lock (items) return items.ToArray(); } }

        internal void Add(T value)
        {
            lock (items)
            {
                int index = items.Count;
                items.Add(value);
                if (waits.TryGetValue(index, out var waiting))
                {
                    waits.Remove(index);
                    waiting.TrySetResult(value);
                }
            }
        }

        internal Task<T> At(int index)
        {
            lock (items)
            {
                if (index < items.Count) return Task.FromResult(items[index]);
                if (!waits.TryGetValue(index, out var waiting)) waits[index] = waiting = Signal<T>();
                return Within(waiting.Task, typeof(T).Name + " trace item " + index);
            }
        }
    }

    sealed class Wire : ISpeechSocket
    {
        readonly ConcurrentQueue<Task<Map>> frames = new ConcurrentQueue<Task<Map>>();
        readonly SemaphoreSlim arrivals = new SemaphoreSlim(0);
        internal readonly TaskCompletionSource<SpeechRoute> Opened = Signal<SpeechRoute>();
        internal readonly TaskCompletionSource<bool> FirstAudio = Signal<bool>();
        internal readonly Trace<string> Sends = new Trace<string>();
        internal readonly Trace<bool> Reads = new Trace<bool>();
        internal readonly Trace<bool> ReadExits = new Trace<bool>();
        internal Task OpenGate;
        internal Func<string, Task> BeforeSend;
        internal bool FailCleanup, ReadFailsOnCancellation;
        internal int ActiveReads, ActiveWrites, Aborts, Disposals;
        internal volatile bool Overlap;

        public async Task Open(SpeechRoute route, CancellationToken token)
        {
            Opened.TrySetResult(route);
            if (OpenGate != null) await WithCancellation(OpenGate, token);
        }

        public async Task Send(string json, CancellationToken token)
        {
            if (Interlocked.Increment(ref ActiveWrites) != 1) Overlap = true;
            try
            {
                Sends.Add(json);
                if (json.StartsWith("head:", StringComparison.Ordinal)) FirstAudio.TrySetResult(true);
                var until = BeforeSend?.Invoke(json);
                if (until != null) await WithCancellation(until, token);
            }
            finally { Interlocked.Decrement(ref ActiveWrites); }
        }

        public async Task<Map> Receive(CancellationToken token)
        {
            if (Interlocked.Increment(ref ActiveReads) != 1) Overlap = true;
            try
            {
                Reads.Add(true);
                await arrivals.WaitAsync(token);
                Check(frames.TryDequeue(out var next), "Signalled fake socket frame exists");
                return await next;
            }
            catch (OperationCanceledException) when (ReadFailsOnCancellation)
            {
                throw new IOException("Fixture socket closed", new ObjectDisposedException("fixture socket"));
            }
            finally
            {
                Interlocked.Decrement(ref ActiveReads);
                ReadExits.Add(true);
            }
        }

        internal void Push(SpeechSignal signal) => Push(new Map { ["signal"] = signal });
        internal void Push(Map frame) => Push(Task.FromResult(frame));
        internal void FailRead() => Push(Task.FromException<Map>(FixtureFault()));
        void Push(Task<Map> next)
        {
            frames.Enqueue(next);
            arrivals.Release();
        }

        public void Abort()
        {
            Interlocked.Increment(ref Aborts);
            if (FailCleanup) throw FixtureFault();
        }

        public void Dispose()
        {
            Interlocked.Increment(ref Disposals);
            if (FailCleanup) throw FixtureFault();
        }
    }

    sealed class Codec : ISpeechProtocol
    {
        readonly bool encode;
        internal readonly Trace<byte[]> AudioCalls = new Trace<byte[]>();
        internal Action<SpeechSignal> BeforeRead;
        internal Codec(bool encode = false) { this.encode = encode; }

        public string Start(string instructions)
        {
            Check(instructions == Planner.AudioRoutingPolicy && !instructions.Contains(Key), "Only the routing policy reaches setup");
            return "setup";
        }

        public string[] Audio(byte[] bytes)
        {
            AudioCalls.Add(bytes);
            return encode
                ? new[] { "head:" + Convert.ToBase64String(bytes, 0, bytes.Length / 2),
                    "tail:" + Convert.ToBase64String(bytes, bytes.Length / 2, bytes.Length / 2) }
                : new[] { "audio" };
        }

        public string[] Seal() => new[] { "seal-1", "seal-2" };

        public SpeechSignal Read(Map frame, bool committed)
        {
            var signal = (SpeechSignal)frame["signal"];
            BeforeRead?.Invoke(signal);
            return signal;
        }
    }

    sealed class Piece
    {
        internal readonly byte[] Bytes;
        internal readonly WebSocketMessageType Type;
        internal readonly bool End;
        internal Piece(byte[] bytes, WebSocketMessageType type, bool end) { Bytes = bytes; Type = type; End = end; }
    }

    sealed class FrameWire : WebSocket
    {
        readonly Queue<Piece> pieces;
        internal int ReadCount { get; private set; }
        internal FrameWire(IEnumerable<Piece> pieces) { this.pieces = new Queue<Piece>(pieces); }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string CloseStatusDescription => null;
        public override string SubProtocol => null;
        public override WebSocketState State => WebSocketState.Open;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(pieces.Count != 0, "ReadFrame attempted to read beyond the supplied fragments");
            var piece = pieces.Dequeue();
            Check(piece.Bytes.Length <= buffer.Count, "Fixture fragment fits in the receive block");
            Buffer.BlockCopy(piece.Bytes, 0, buffer.Array, buffer.Offset, piece.Bytes.Length);
            ReadCount++;
            return Task.FromResult(new WebSocketReceiveResult(piece.Bytes.Length, piece.Type, piece.End));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token) =>
            throw new NotSupportedException();
        public override Task CloseAsync(WebSocketCloseStatus status, string description, CancellationToken token) =>
            throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string description, CancellationToken token) =>
            throw new NotSupportedException();
        public override void Abort() { }
        public override void Dispose() { }
    }
}
