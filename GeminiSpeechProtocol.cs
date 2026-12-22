using System;
using System.IO;
using Map = System.Collections.Generic.Dictionary<string, object>;

internal sealed class GeminiSpeechProtocol : ISpeechProtocol
{
    const string Route = "route_speech";
    const int PcmFrameBytes = 640;
    const string ActivityStart = "{\"realtimeInput\":{\"activityStart\":{}}}";
    const string ActivityEnd = "{\"realtimeInput\":{\"activityEnd\":{}}}";
    static readonly string[] RouteFields = { "words", "op", "text", "app" };

    enum Phase { New, AwaitingSetup, Ready, Speaking, Sealed, Withdrawn, Failed }

    Phase phase;
    string routeCallId;
    bool responseEnded;

    public string Start(string instructions)
    {
        if (phase != Phase.New)
            throw Fail("Gemini Live setup has already started.");

        var setup = new Map
        {
            ["model"] = "models/gemini-4-live",
            ["generationConfig"] = new { responseModalities = new[] { "AUDIO" } },
            ["inputAudioTranscription"] = new { },
            ["realtimeInputConfig"] = new
            {
                automaticActivityDetection = new { disabled = true },
                activityHandling = "START_OF_ACTIVITY_INTERRUPTS"
            },
            ["tools"] = new[]
            {
                new
                {
                    functionDeclarations = new[]
                    {
                        new
                        {
                            name = Route,
                            description = "Report the intent of the current spoken utterance once.",
                            behavior = "BLOCKING",
                            parameters = new
                            {
                                type = "OBJECT",
                                required = RouteFields,
                                properties = new Map
                                {
                                    ["words"] = new { type = "STRING", description = "Verbatim user speech without rewriting." },
                                    ["op"] = new
                                    {
                                        type = "STRING",
                                        @enum = new[] { "act", "guide", "follow", "feature", "ask", "answer",
                                            "wait", "ignore", "stop", "mute", "end" }
                                    },
                                    ["text"] = new { type = "STRING" },
                                    ["app"] = new { type = "STRING" }
                                }
                            }
                        }
                    }
                }
            }
        };
        if (!string.IsNullOrEmpty(instructions))
            setup["systemInstruction"] = new { parts = new[] { new { text = instructions } } };

        string message = Json.Dump(new { setup });
        phase = Phase.AwaitingSetup;
        return message;
    }

    public string[] Audio(byte[] pcm16)
    {
        if (phase != Phase.Ready && phase != Phase.Speaking)
            throw Fail("Gemini Live audio is outside the open utterance.");
        if (pcm16 == null || pcm16.Length == 0 || pcm16.Length % PcmFrameBytes != 0)
            throw Fail("Gemini Live audio must contain complete PCM frames.");

        string audio = Json.Dump(new
        {
            realtimeInput = new
            {
                audio = new { mimeType = "audio/pcm;rate=16000", data = Convert.ToBase64String(pcm16) }
            }
        });
        bool first = phase == Phase.Ready;
        phase = Phase.Speaking;
        return first ? new[] { ActivityStart, audio } : new[] { audio };
    }

    public string[] Seal()
    {
        if (phase != Phase.Speaking)
            throw Fail("Gemini Live cannot seal an inactive utterance.");

        phase = Phase.Sealed;
        return new[] { ActivityEnd };
    }

    public SpeechSignal Read(Map frame, bool committed)
    {
        if (phase == Phase.New || phase == Phase.Failed || frame == null || frame.Count == 0)
            throw Fail("Gemini Live received a frame outside a valid session.");
        if (frame.ContainsKey("error"))
            throw Fail("Gemini Live reported a server error.");

        string eventName = null;
        Map payload = null;
        foreach (var field in frame)
        {
            if (!(field.Value is Map body))
                throw Fail("Gemini Live received an invalid frame.");
            if (field.Key == "usageMetadata")
                continue;
            if (eventName != null)
                throw Fail("Gemini Live received conflicting frame events.");
            eventName = field.Key;
            payload = body;
        }

        if (eventName == "setupComplete")
        {
            if (phase != Phase.AwaitingSetup)
                throw Fail("Gemini Live sent an unexpected setup confirmation.");
            Optional<string>(payload, "sessionId");
            phase = Phase.Ready;
            return new SpeechSignal { Ready = true };
        }
        if (phase == Phase.AwaitingSetup)
            throw Fail("Gemini Live sent a frame before confirming setup.");

        switch (eventName)
        {
            case "serverContent": return ReadContent(payload);
            case "toolCall": return ReadTool(payload, committed);
            case "toolCallCancellation": return ReadCancellation(payload);
            case "goAway":
            case "sessionResumptionUpdate":
            case "voiceActivity":
            case "voiceActivityDetectionSignal":
            case null:
                return new SpeechSignal { Withdrawn = phase == Phase.Withdrawn };
            default:
                throw Fail("Gemini Live sent an unknown frame event.");
        }
    }

    SpeechSignal ReadContent(Map content)
    {
        // A withdrawal applies even if a tool result has already been delivered.
        if (Flag(content, "interrupted"))
            phase = Phase.Withdrawn;
        if (phase == Phase.Withdrawn)
            return new SpeechSignal { Withdrawn = true };

        // The Google Gen AI SDK exposes the optional terminal reason on LiveServerContent.
        string reason = Optional<string>(content, "turnCompleteReason");
        if (reason == "RESPONSE_REJECTED")
        {
            phase = Phase.Withdrawn;
            return new SpeechSignal { Withdrawn = true };
        }
        if (reason != null && reason != "TURN_COMPLETE_REASON_UNSPECIFIED")
            throw Fail("Gemini Live ended the response with a service failure.");

        bool turnComplete = Flag(content, "turnComplete");
        bool generationComplete = Flag(content, "generationComplete");
        var modelTurn = Optional<Map>(content, "modelTurn");
        var parts = modelTurn == null ? null : Optional<object[]>(modelTurn, "parts");
        if (parts != null)
            foreach (var part in parts)
                if (!(part is Map))
                    throw Fail("Gemini Live received an invalid model part.");
        ReadTranscript(content, "outputTranscription");

        string preview = ReadTranscript(content, "inputTranscription");
        string interim = ReadTranscript(content, "interimInputTranscription");
        if (turnComplete && routeCallId == null)
            throw Fail("Gemini Live completed the turn without an intent call.");
        responseEnded |= turnComplete || generationComplete;
        return new SpeechSignal { Preview = string.IsNullOrEmpty(preview) ? interim : preview };
    }

    SpeechSignal ReadTool(Map payload, bool committed)
    {
        if (phase != Phase.Sealed || !committed || responseEnded || routeCallId != null)
            throw Fail("Gemini Live sent an early, late, or duplicate intent call.");
        var calls = Optional<object[]>(payload, "functionCalls");
        if (calls == null || calls.Length != 1 || !(calls[0] is Map call))
            throw Fail("Gemini Live must send exactly one intent call.");

        string id = Optional<string>(call, "id");
        var args = Optional<Map>(call, "args");
        if (string.IsNullOrWhiteSpace(id) || Optional<string>(call, "name") != Route ||
            call.ContainsKey("partialArgs") || Flag(call, "willContinue") ||
            args == null || args.Count != RouteFields.Length)
            throw Fail("Gemini Live sent an invalid or incomplete intent call.");
        foreach (string field in RouteFields)
            if (!args.TryGetValue(field, out var value) || !(value is string))
                throw Fail("Gemini Live sent invalid intent arguments.");

        string result = Json.Dump(args);
        string reply = Json.Dump(new
        {
            toolResponse = new
            {
                functionResponses = new[]
                {
                    new { id, name = Route, response = new { result = "收到意图" } }
                }
            }
        });
        routeCallId = id;
        return new SpeechSignal { Reply = reply, Result = result };
    }

    SpeechSignal ReadCancellation(Map payload)
    {
        var ids = Optional<object[]>(payload, "ids");
        if (ids == null || ids.Length == 0)
            throw Fail("Gemini Live sent an invalid tool cancellation.");
        bool matches = false;
        foreach (var value in ids)
        {
            if (!(value is string id) || string.IsNullOrWhiteSpace(id))
                throw Fail("Gemini Live sent an invalid tool cancellation.");
            matches |= string.Equals(id, routeCallId, StringComparison.Ordinal);
        }
        if (!matches)
            throw Fail("Gemini Live cancelled an unknown intent call.");
        phase = Phase.Withdrawn;
        return new SpeechSignal { Withdrawn = true };
    }

    string ReadTranscript(Map content, string field)
    {
        var transcription = Optional<Map>(content, field);
        return transcription == null ? null : Optional<string>(transcription, "text");
    }

    T Optional<T>(Map source, string field) where T : class
    {
        if (!source.TryGetValue(field, out var value))
            return null;
        if (value is T item)
            return item;
        throw Fail("Gemini Live received an invalid field type.");
    }

    bool Flag(Map source, string field)
    {
        if (!source.TryGetValue(field, out var value))
            return false;
        if (value is bool flag)
            return flag;
        throw Fail("Gemini Live received an invalid flag.");
    }

    InvalidDataException Fail(string message)
    {
        phase = Phase.Failed;
        return new InvalidDataException(message);
    }
}
