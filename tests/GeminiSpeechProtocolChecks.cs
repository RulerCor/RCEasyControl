using System;
using System.IO;
using System.Linq;
using Map = System.Collections.Generic.Dictionary<string, object>;

internal static class GeminiSpeechProtocolChecks
{
    const string PrivateFixture = "private-fixture-不可记录";
    static int checks;

    static int Main()
    {
        try
        {
            SetupAndReady();
            ManualVadAndPcm();
            PreviewAndCommit();
            ToolRoundTrip();
            MalformedTools();
            ConflictingAndLateCalls();
            CancellationAndInterruption();
            MalformedFramesAndFailures();
            Console.WriteLine("GeminiSpeechProtocolChecks passed {0} assertions.", checks);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("GeminiSpeechProtocolChecks failed after {0} assertions. {1}", checks, error);
            return 1;
        }
    }

    static void SetupAndReady()
    {
        ISpeechProtocol protocol = new GeminiSpeechProtocol();
        string instructions = "Keep the user's words verbatim.\n样例 \"quoted\" \\";
        var start = Parse(protocol.Start(instructions));
        var setup = Child(start, "setup");
        Check(start.Count == 1 && (string)setup["model"] == "models/gemini-4-live", "Official Gemini 4 Live model");
        var generation = Child(setup, "generationConfig");
        Check(Items(generation, "responseModalities").SequenceEqual(new object[] { "AUDIO" }) &&
            !generation.ContainsKey("thinkingConfig"), "Native audio and fast default mode");
        Check(Child(setup, "inputAudioTranscription").Count == 0, "Input transcription enabled");
        var vad = Child(setup, "realtimeInputConfig");
        Check((bool)Child(vad, "automaticActivityDetection")["disabled"] &&
            (string)vad["activityHandling"] == "START_OF_ACTIVITY_INTERRUPTS", "Manual VAD with barge-in");
        Check((string)Item(Child(setup, "systemInstruction"), "parts")["text"] == instructions, "Verbatim instructions");

        var declaration = Item(Item(setup, "tools"), "functionDeclarations");
        Check((string)declaration["name"] == "route_speech" && (string)declaration["behavior"] == "BLOCKING",
            "Exactly one blocking function declaration");
        var parameters = Child(declaration, "parameters");
        var fields = new object[] { "words", "op", "text", "app" };
        Check((string)parameters["type"] == "OBJECT" && Items(parameters, "required").SequenceEqual(fields),
            "All four tool arguments required");
        var properties = Child(parameters, "properties");
        Check(properties.Count == 4 && fields.All(name => (string)Child(properties, (string)name)["type"] == "STRING"),
            "All four tool arguments are strings");
        Check(Items(Child(properties, "op"), "enum").SequenceEqual(new object[]
            { "act", "guide", "follow", "feature", "ask", "answer", "wait", "ignore", "stop", "mute", "end" }),
            "Tool operation enum");
        CheckOnlyReady(Read(protocol, "{\"setupComplete\":{\"sessionId\":\"fixture\"},\"usageMetadata\":{}}"));
        NoAction(Read(protocol, "{\"usageMetadata\":{}}"), "Usage metadata does not confirm readiness again");

        var noInstructions = Parse(new GeminiSpeechProtocol().Start(null));
        Check(!Child(noInstructions, "setup").ContainsKey("systemInstruction"), "Omit empty optional instructions");
        var duplicate = Ready();
        Reject(() => Read(duplicate, "{\"setupComplete\":{}}"), "Duplicate setup confirmation");
        var notStarted = new GeminiSpeechProtocol();
        Reject(() => Read(notStarted, "{\"setupComplete\":{}}"), "Setup confirmation before Start");
        var hiddenConfirmation = Started();
        Reject(() => Read(hiddenConfirmation, "{\"serverContent\":{\"setupComplete\":{}}}"), "No nested pseudo-confirmation");
        var twice = Started();
        Reject(() => twice.Start("Again."), "Start is single-use");
    }

    static void ManualVadAndPcm()
    {
        ISpeechProtocol protocol = Ready();
        foreach (int size in new[] { 640, 1280, 1920, 3200 })
        {
            var pcm = new byte[size];
            for (int i = 0; i < pcm.Length; i += 2)
            {
                short sample = (short)((i % 196) * 241 - 22000);
                pcm[i] = unchecked((byte)sample);
                pcm[i + 1] = unchecked((byte)(sample >> 8));
            }
            var expected = (byte[])pcm.Clone();
            var frames = protocol.Audio(pcm);
            bool first = size == 640;
            Check(frames.Length == (first ? 2 : 1) && (!first || Message(frames[0], "activityStart").Count == 0),
                "Exactly one VAD start, before the first audio chunk");
            Check(pcm.SequenceEqual(expected), "The input PCM is not modified");
            Array.Clear(pcm, 0, pcm.Length);
            var audio = Message(frames[frames.Length - 1], "audio");
            Check((string)audio["mimeType"] == "audio/pcm;rate=16000" &&
                Convert.FromBase64String((string)audio["data"]).SequenceEqual(expected), "PCM round trip is byte-exact");
        }
        string[] seal = protocol.Seal();
        Check(seal.Length == 1 && Message(seal[0], "activityEnd").Count == 0, "Seal sends only activityEnd");
        Reject(() => protocol.Audio(new byte[640]), "Audio after Seal");
        Reject(() => Sealed().Seal(), "Repeated Seal");
        Reject(() => Ready().Seal(), "Seal without an activity");
        Reject(() => Started().Audio(new byte[640]), "Audio before setupComplete");
        foreach (var invalid in new[] { null, new byte[0], new byte[639], new byte[641] })
            Reject(() => Ready().Audio(invalid), "Reject an incomplete PCM chunk");
    }

    static void PreviewAndCommit()
    {
        var protocol = Ready();
        protocol.Audio(new byte[640]);
        var interim = Read(protocol, "{\"serverContent\":{\"interimInputTranscription\":{\"text\":\"你\"}}}");
        Check(interim.Preview == "你" && interim.Result == null && interim.Reply == null, "Interim preview only");
        var output = Read(protocol, "{\"serverContent\":{\"outputTranscription\":{\"text\":\"assistant\"}," +
            "\"modelTurn\":{\"parts\":[{\"text\":\"route_speech\"},{\"inlineData\":{\"data\":\"AAA=\"," +
            "\"mimeType\":\"audio/pcm;rate=24000\"}}]}}}");
        NoAction(output, "Assistant audio and text are not an intent or input preview");
        var final = Read(protocol, "{\"serverContent\":{\"interimInputTranscription\":{\"text\":\"你\"}," +
            "\"inputTranscription\":{\"text\":\"你好\",\"finished\":true}}}");
        Check(final.Preview == "你好" && final.Result == null && final.Reply == null, "Prefer input transcription when both arrive");
        NoAction(Read(protocol, "{\"serverContent\":{\"inputTranscription\":{\"finished\":true}}}"),
            "Transcription completion without text is harmless");
        Reject(() => RouteCall(protocol, committed: false), "A prospective tool call cannot preempt Seal");

        var unsentSeal = Sealed();
        Reject(() => RouteCall(unsentSeal, committed: false), "Formed Seal is insufficient until the caller sends it");
        var earlyCommit = Ready();
        earlyCommit.Audio(new byte[640]);
        Reject(() => RouteCall(earlyCommit, committed: true), "Caller commit flag cannot skip generation of Seal");
    }

    static void ToolRoundTrip()
    {
        var protocol = Sealed();
        const string words = "  嗯，where's \"this\"?\n有个停顿  ";
        const string id = "fixture-\"唯一\"";
        var signal = RouteCall(protocol, id: id, args: Args(words, "ask", "  请问位置  ", ""));
        var result = Parse(signal.Result);
        Check(result.Count == 4 && (string)result["words"] == words && (string)result["op"] == "ask" &&
            (string)result["text"] == "  请问位置  " && (string)result["app"] == "",
            "One exact four-string result without waiting for transcription");
        var reply = Parse(signal.Reply);
        var response = Item(Child(reply, "toolResponse"), "functionResponses");
        Check(reply.Count == 1 && (string)response["id"] == id && (string)response["name"] == "route_speech" &&
            (string)Child(response, "response")["result"] == "收到意图" && !signal.Ready && !signal.Withdrawn,
            "Tool acknowledgement matches the opaque ID and only acknowledges receipt");
        NoAction(Read(protocol, "{\"serverContent\":{\"generationComplete\":true}}", true),
            "Normal end of generation does not repeat the result");
        NoAction(Read(protocol, "{\"serverContent\":{\"turnComplete\":true,\"interactionStatus\":\"IDLE\"," +
            "\"turnCompleteReason\":\"TURN_COMPLETE_REASON_UNSPECIFIED\"}}", true),
            "Normal end of turn does not repeat the result");

        var afterPreview = Ready();
        afterPreview.Audio(new byte[640]);
        Read(afterPreview, "{\"serverContent\":{\"inputTranscription\":{\"text\":\"different transcript\"}}}");
        afterPreview.Seal();
        Check((string)Parse(RouteCall(afterPreview, args: Args(words, "ignore", "", "")).Result)["words"] == words,
            "A transcription never rewrites the tool's canonical words field");
    }

    static void MalformedTools()
    {
        foreach (string raw in new[]
        {
            "{\"toolCall\":{}}",
            "{\"toolCall\":{\"functionCalls\":[]}}",
            "{\"toolCall\":{\"functionCalls\":[{}]}}",
            "{\"toolCall\":{\"functionCalls\":[null]}}",
            "{\"toolCall\":{\"functionCalls\":{}}}",
            "{\"toolCall\":{\"functionCalls\":[{},{}]}}"
        })
            Reject(() => Read(Sealed(), raw, true), "Malformed function call collection");

        Reject(() => RouteCall(Sealed(), name: PrivateFixture), "Wrong function");
        Reject(() => RouteCall(Sealed(), id: ""), "Missing usable tool ID");
        Reject(() => RouteCall(Sealed(), id: "  "), "Whitespace-only tool ID");
        Reject(() => RouteCall(Sealed(), id: 123), "Nonstring tool ID");
        Reject(() => RouteCall(Sealed(), args: "{\"words\":\"example\"}"), "Stringified args are not an args object");
        Reject(() => RouteCall(Sealed(), args: new object[0]), "Array args are not an args object");
        Reject(() => RouteCall(Sealed(), extra: new Map { ["willContinue"] = true }), "Incomplete streamed tool call");
        Reject(() => RouteCall(Sealed(), extra: new Map { ["partialArgs"] = new object[0] }), "Partial args are unsupported");
        foreach (string field in new[] { "words", "op", "text", "app" })
        {
            var missing = Args();
            missing.Remove(field);
            Reject(() => RouteCall(Sealed(), args: missing), "Missing required argument " + field);
            var invalid = Args();
            invalid[field] = null;
            Reject(() => RouteCall(Sealed(), args: invalid), "Null argument " + field);
            invalid[field] = 1;
            Reject(() => RouteCall(Sealed(), args: invalid), "Numeric argument " + field);
        }
        var extra = Args();
        extra["other"] = PrivateFixture;
        Reject(() => RouteCall(Sealed(), args: extra), "Unexpected fifth argument");
        extra.Remove("other");
        extra.Remove("words");
        extra["Words"] = PrivateFixture;
        Reject(() => RouteCall(Sealed(), args: extra), "Field names are exact and case-sensitive");
    }

    static void ConflictingAndLateCalls()
    {
        var repeated = Sealed();
        RouteCall(repeated);
        Reject(() => RouteCall(repeated), "A replay of the accepted ID is not a second result");
        Reject(() => RouteCall(repeated, id: "fresh"), "A failed turn cannot be reused");

        var conflicting = Sealed();
        RouteCall(conflicting);
        Reject(() => RouteCall(conflicting, id: "other"), "Second tool ID is a conflict");

        var late = Sealed();
        NoAction(Read(late, "{\"serverContent\":{\"generationComplete\":true}}", true),
            "Generation completion alone does not fabricate a result");
        Reject(() => RouteCall(late), "Tool received after generation completion is expired");

        var incomplete = Sealed();
        Reject(() => Read(incomplete, "{\"serverContent\":{\"turnComplete\":true}}", true),
            "A completed response without a tool fails for fallback");
        Reject(() => RouteCall(incomplete), "Tool cannot revive a completed failed response");
        var malformedCall = Sealed();
        RouteCall(malformedCall);
        Reject(() => Read(malformedCall,
            "{\"serverContent\":{\"turnComplete\":true,\"turnCompleteReason\":\"MALFORMED_FUNCTION_CALL\"}}", true),
            "A service failure during the cancellation window invalidates the candidate");
    }

    static void CancellationAndInterruption()
    {
        var protocol = Sealed();
        RouteCall(protocol);
        NoAction(Read(protocol, "{\"serverContent\":{\"turnComplete\":true}}", true), "Wait for late cancellation");
        CheckWithdrawn(Read(protocol, "{\"toolCallCancellation\":{\"ids\":[\"call_1\"]}}", true));
        CheckWithdrawn(Read(protocol, "{\"usageMetadata\":{}}", true));
        Reject(() => RouteCall(protocol, id: "new_after_cancel"), "A withdrawn result cannot be replaced by another tool");

        var bargeIn = Sealed();
        RouteCall(bargeIn);
        NoAction(Read(bargeIn, "{\"serverContent\":{\"interrupted\":false}}", true), "False interruption flag is harmless");
        CheckWithdrawn(Read(bargeIn, "{\"serverContent\":{\"interrupted\":true}}", true));
        CheckWithdrawn(Read(bargeIn, "{\"serverContent\":{\"turnComplete\":true}}", true));
        CheckWithdrawn(Read(Ready(), "{\"serverContent\":{\"interrupted\":true}}"));
        var rejectedResponse = Sealed();
        RouteCall(rejectedResponse);
        CheckWithdrawn(Read(rejectedResponse,
            "{\"serverContent\":{\"turnComplete\":true,\"turnCompleteReason\":\"RESPONSE_REJECTED\"}}", true));

        foreach (string raw in new[]
        {
            "{\"toolCallCancellation\":{\"ids\":[]}}",
            "{\"toolCallCancellation\":{\"ids\":\"call_1\"}}",
            "{\"toolCallCancellation\":{\"ids\":[null]}}",
            "{\"toolCallCancellation\":{\"ids\":[\"unknown\"]}}",
            "{\"toolCallCancellation\":{\"ids\":[\"CALL_1\"]}}"
        })
        {
            var candidate = Sealed();
            RouteCall(candidate);
            Reject(() => Read(candidate, raw, true), "Malformed or unrelated cancellation");
        }
    }

    static void MalformedFramesAndFailures()
    {
        foreach (string raw in new[]
        {
            "null", "[]", "{}",
            "{\"setupComplete\":true}",
            "{\"setupComplete\":null}",
            "{\"setupComplete\":{\"sessionId\":7}}",
            "{\"setupComplete\":{},\"error\":{}}",
            "{\"setupComplete\":{},\"serverContent\":{}}",
            "{\"setupComplete\":{},\"usageMetadata\":[]}"
        })
            Reject(() => Read(Started(), raw), "Malformed setup frame");
        foreach (string raw in new[]
        {
            "{\"serverContent\":null}",
            "{\"serverContent\":{\"interrupted\":\"true\"}}",
            "{\"serverContent\":{\"generationComplete\":7}}",
            "{\"serverContent\":{\"turnComplete\":null}}",
            "{\"serverContent\":{\"interimInputTranscription\":[]}}",
            "{\"serverContent\":{\"inputTranscription\":{\"text\":17}}}",
            "{\"serverContent\":{\"modelTurn\":{\"parts\":{}}}}",
            "{\"serverContent\":{\"modelTurn\":{\"parts\":[false]}}}",
            "{\"serverContent\":{\"outputTranscription\":{\"text\":[]}}}",
            "{\"serverContent\":{\"turnCompleteReason\":{}}}",
            "{\"messageType\":{\"toolCall\":{}}}",
            "{\"toolCall\":{},\"toolCallCancellation\":{}}"
        })
            Reject(() => Read(Sealed(), raw, true), "Malformed server payload");
        Reject(() => Read(Ready(), Json.Dump(new { error = new { message = PrivateFixture } })), "Redacted service error");
        var protocol = Ready();
        NoAction(Read(protocol, "{\"goAway\":{\"timeLeft\":\"30s\"}}"), "GoAway is advisory while the socket is open");
        NoAction(Read(protocol, "{\"voiceActivity\":{\"type\":\"ACTIVITY_START\"}}"), "Server VAD cannot commit the utterance");
    }

    static ISpeechProtocol Started()
    {
        ISpeechProtocol protocol = new GeminiSpeechProtocol();
        protocol.Start("Fixture.");
        return protocol;
    }

    static ISpeechProtocol Ready()
    {
        var protocol = Started();
        CheckOnlyReady(Read(protocol, "{\"setupComplete\":{}}"));
        return protocol;
    }

    static ISpeechProtocol Sealed()
    {
        var protocol = Ready();
        protocol.Audio(new byte[640]);
        protocol.Seal();
        return protocol;
    }

    static SpeechSignal RouteCall(ISpeechProtocol protocol, bool committed = true, object id = null,
        string name = "route_speech", object args = null, Map extra = null)
    {
        var call = new Map { ["id"] = id ?? "call_1", ["name"] = name, ["args"] = args ?? Args() };
        if (extra != null)
            foreach (var field in extra)
                call.Add(field.Key, field.Value);
        return Read(protocol, Json.Dump(new { toolCall = new { functionCalls = new[] { call } } }), committed);
    }

    static Map Args(string words = "hello", string op = "ask", string text = "", string app = "") =>
        new Map { ["words"] = words, ["op"] = op, ["text"] = text, ["app"] = app };

    static Map Parse(string json) => Json.Codec().DeserializeObject(json) as Map;
    static Map Child(Map parent, string field) => (Map)parent[field];
    static object[] Items(Map parent, string field) => (object[])parent[field];
    static Map Message(string raw, string field) => Child(Child(Parse(raw), "realtimeInput"), field);

    static Map Item(Map parent, string field)
    {
        var items = Items(parent, field);
        Check(items.Length == 1, "Exactly one " + field + " element");
        return (Map)items[0];
    }

    static SpeechSignal Read(ISpeechProtocol protocol, string raw, bool committed = false) =>
        protocol.Read(Parse(raw), committed);

    static void CheckOnlyReady(SpeechSignal signal) =>
        Check(signal != null && signal.Ready && signal.Preview == null && signal.Reply == null &&
            signal.Result == null && !signal.Withdrawn, "Ready is the only setup confirmation signal");

    static void NoAction(SpeechSignal signal, string message) =>
        Check(signal != null && !signal.Ready && signal.Preview == null && signal.Reply == null &&
            signal.Result == null && !signal.Withdrawn, message);

    static void CheckWithdrawn(SpeechSignal signal) =>
        Check(signal != null && signal.Withdrawn && !signal.Ready && signal.Preview == null &&
            signal.Reply == null && signal.Result == null, "A withdrawn response carries no intent or acknowledgement");

    static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException error)
        {
            Check(error.InnerException == null && !error.Message.Contains(PrivateFixture), message);
            return;
        }
        throw new Exception(message + " did not throw InvalidDataException.");
    }

    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
        checks++;
    }
}
