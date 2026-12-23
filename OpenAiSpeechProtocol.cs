using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Map = System.Collections.Generic.Dictionary<string, object>;

internal sealed class OpenAiSpeechProtocol : ISpeechProtocol
{
    internal const string Model = "gpt-realtime-2.1";
    const string ToolName = "route_speech";
    const string TurnKey = "speech_turn";
    const int InputBlockBytes = 640;
    const int MaxAppendInputBytes = 50 * InputBlockBytes;
    static readonly string[] Fields = { "words", "op", "text", "app" };
    static readonly string[] Operations =
        { "act", "guide", "follow", "feature", "ask", "answer", "wait", "ignore", "stop", "mute", "end" };
    static readonly int MaxArgumentsLength = Json.Codec().MaxJsonLength;

    // JavaScriptSerializer accepts some non-JSON syntax and collapses duplicate
    // members. Require exactly four JSON string pairs before deserializing.
    const string Hex = "[0-9a-fA-F]";
    const string UnicodeEscape = @"u(?:(?:[0-9a-cA-Ce-fE-F]" + Hex + "|[dD][0-7])" + Hex + "{2}|" +
        @"[dD][89a-bA-B]" + Hex + @"{2}\\u[dD][c-fC-F]" + Hex + "{2})";
    const string JsonString = @"""(?:[^""\\\x00-\x1f\uD800-\uDFFF]|[\uD800-\uDBFF][\uDC00-\uDFFF]|\\(?:[""\\/bfnrt]|" +
        UnicodeEscape + @"))*""";
    const string JsonPair = JsonString + @"[ \t\r\n]*:[ \t\r\n]*" + JsonString;
    static readonly Regex Envelope = new Regex(@"\A[ \t\r\n]*\{[ \t\r\n]*" + JsonPair +
        @"(?:[ \t\r\n]*,[ \t\r\n]*" + JsonPair + @"){3}[ \t\r\n]*\}[ \t\r\n]*\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    enum Stage { New, Connecting, Configuring, Ready, Committing, Requested, Responding, Completed, Withdrawn, Failed }

    readonly PcmResampler resampler = new PcmResampler();
    // Realtime may include an assistant message alongside the function call.
    readonly OutputItem[] output = new OutputItem[2];
    Stage stage;
    string instructions, sessionId, inputId, turnTag, responseId;
    long? sessionExpiry;
    bool hasAudio;

    public string Start(string instructions)
    {
        Require(stage == Stage.New, "Speech session already started.");
        this.instructions = instructions ?? "";
        stage = Stage.Connecting;
        return null;
    }

    public string[] Audio(byte[] pcm16)
    {
        Require(stage == Stage.Ready, "Speech session is not ready for audio.");
        CheckExpiry();
        Require(pcm16 != null && pcm16.Length != 0 && pcm16.Length % InputBlockBytes == 0,
            "Invalid speech PCM block.");
        var messages = new string[1 + (pcm16.Length - 1) / MaxAppendInputBytes];
        int offset = 0;
        for (int i = 0; i < messages.Length; i++)
        {
            int count = Math.Min(MaxAppendInputBytes, pcm16.Length - offset);
            messages[i] = Append(resampler.Convert(pcm16, offset, count));
            offset += count;
        }
        hasAudio = true;
        return messages;
    }

    public string[] Seal()
    {
        Require(stage == Stage.Ready && hasAudio, "No open speech turn with audio to commit.");
        CheckExpiry();
        stage = Stage.Committing;
        return new[]
        {
            Append(resampler.Flush()),
            Json.Dump(new { type = "input_audio_buffer.commit" })
        };
    }

    public SpeechSignal Read(Map frame, bool committed)
    {
        string type = NeedString(frame, "type");
        Require(type != "error", "OpenAI Realtime reported an error.");
        Require(stage != Stage.New && stage != Stage.Failed, "Unexpected OpenAI speech event.");
        if (stage == Stage.Withdrawn)
            return new SpeechSignal { Withdrawn = true };

        switch (type)
        {
            case "session.created":
                return OnSessionCreated(AsMap(frame, "session"));
            case "session.updated":
                return OnSessionUpdated(AsMap(frame, "session"));
            case "input_audio_buffer.committed":
                return OnCommitted(frame, committed);
            case "response.created":
                OnResponseCreated(AsMap(frame, "response"), committed);
                break;
            case "response.done":
                return OnResponseDone(AsMap(frame, "response"), committed);
            case "response.output_item.added":
            case "response.output_item.done":
                CheckResponse(NeedString(frame, "response_id"), committed);
                TrackItem(AsMap(frame, "item"), OutputIndex(frame), type == "response.output_item.done", false);
                break;
            case "response.function_call_arguments.delta":
            case "response.function_call_arguments.done":
                TrackArguments(frame, committed, type == "response.function_call_arguments.done");
                break;
            case "response.content_part.added":
            case "response.content_part.done":
                CheckTextOutput(frame, committed);
                Require(Text(AsMap(frame, "part"), "type") == "output_text", "Unexpected OpenAI content part.");
                break;
            case "response.output_text.delta":
            case "response.output_text.done":
                CheckTextOutput(frame, committed);
                NeedString(frame, type == "response.output_text.delta" ? "delta" : "text", allowEmpty: true);
                break;
            case "conversation.item.deleted":
            case "conversation.item.truncated":
                return OnWithdrawn(NeedString(frame, "item_id"), committed);
            case "input_audio_buffer.speech_started":
            case "input_audio_buffer.speech_stopped":
            case "input_audio_buffer.timeout_triggered":
            case "input_audio_buffer.cleared":
            case "conversation.item.input_audio_transcription.delta":
            case "conversation.item.input_audio_transcription.completed":
            case "conversation.item.input_audio_transcription.failed":
            case "conversation.item.input_audio_transcription.segment":
                throw Fail("Unexpected audio event in the manual speech session.");
            default:
                Require(!type.StartsWith("response.", StringComparison.Ordinal),
                    "Unexpected OpenAI response event.");
                break;
        }
        return new SpeechSignal();
    }

    SpeechSignal OnSessionCreated(Map session)
    {
        Require(stage == Stage.Connecting, "Unexpected OpenAI session creation.");
        CheckSession(session);
        sessionId = NeedString(session, "id");
        stage = Stage.Configuring;
        return new SpeechSignal
        {
            Reply = Json.Dump(new
            {
                type = "session.update",
                session = new
                {
                    type = "realtime",
                    instructions,
                    output_modalities = new[] { "text" },
                    audio = new
                    {
                        input = new
                        {
                            format = new { type = "audio/pcm", rate = 24000 },
                            turn_detection = (object)null,
                            transcription = (object)null
                        }
                    },
                    parallel_tool_calls = false,
                    tools = new[] { new
                    {
                        type = "function",
                        name = ToolName,
                        description = "Report the single speech intent for this utterance.",
                        parameters = new
                        {
                            type = "object",
                            properties = new
                            {
                                words = new { type = "string", description = "The user's verbatim speech for this turn. Do not rewrite or summarize." },
                                op = new { type = "string", @enum = Operations },
                                text = new { type = "string" },
                                app = new { type = "string" }
                            },
                            required = Fields,
                            additionalProperties = false
                        }
                    } },
                    tool_choice = new { type = "function", name = ToolName }
                }
            })
        };
    }

    SpeechSignal OnSessionUpdated(Map session)
    {
        Require(stage == Stage.Configuring, "Unexpected OpenAI session update.");
        CheckSession(session);
        Require(NeedString(session, "id") == sessionId, "OpenAI session confirmation does not match.");
        var input = AsMap(AsMap(session, "audio"), "input");
        var format = AsMap(input, "format");
        var choice = AsMap(session, "tool_choice");
        var tools = Value(session, "tools") as object[];
        var tool = tools?.Length == 1 ? tools[0] as Map : null;
        Require(Text(format, "type") == "audio/pcm" && IsNumber(Value(format, "rate"), 24000) &&
            ExplicitNull(input, "turn_detection") && ExplicitNull(input, "transcription") &&
            // The GA session confirmation can omit parallel_tool_calls. Result
            // validation still accepts exactly one route_speech call.
            TextOnly(session) && (!session.ContainsKey("parallel_tool_calls") ||
                Equals(Value(session, "parallel_tool_calls"), false)) &&
            Text(choice, "type") == "function" && Text(choice, "name") == ToolName &&
            ConfirmedTool(tool) &&
            Text(session, "instructions") == instructions,
            "OpenAI did not confirm the speech session configuration.");
        stage = Stage.Ready;
        return new SpeechSignal { Ready = true };
    }

    static bool ConfirmedTool(Map tool)
    {
        var parameters = AsMap(tool, "parameters");
        var properties = AsMap(parameters, "properties");
        if (Text(tool, "type") != "function" || Text(tool, "name") != ToolName ||
            Text(parameters, "type") != "object" || !Equals(Value(parameters, "additionalProperties"), false) ||
            properties?.Count != Fields.Length || !MatchesStrings(Value(parameters, "required"), Fields) ||
            !MatchesStrings(Value(AsMap(properties, "op"), "enum"), Operations))
            return false;
        foreach (string field in Fields)
            if (Text(AsMap(properties, field), "type") != "string")
                return false;
        return true;
    }

    static bool MatchesStrings(object values, string[] expected)
    {
        if (!(values is object[] elements) || elements.Length != expected.Length)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (object element in elements)
            if (!(element is string name) || !names.Add(name))
                return false;
        return names.SetEquals(expected);
    }

    void CheckSession(Map session)
    {
        Require(Text(session, "type") == "realtime" && Text(session, "model") == Model,
            "Unexpected OpenAI speech session model or type.");
        if (session.TryGetValue("expires_at", out object expiry))
        {
            Require(expiry is int || expiry is long, "Invalid OpenAI session expiration.");
            sessionExpiry = Convert.ToInt64(expiry);
        }
        CheckExpiry();
    }

    void CheckExpiry()
    {
        Require(!sessionExpiry.HasValue || sessionExpiry.Value > DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            "OpenAI speech session expired.");
    }

    SpeechSignal OnCommitted(Map frame, bool committed)
    {
        Require(stage == Stage.Committing && committed, "Unexpected OpenAI audio commit.");
        CheckExpiry();
        inputId = NeedString(frame, "item_id");
        Require(Value(frame, "previous_item_id") == null, "Unexpected prior item in the OpenAI speech turn.");
        turnTag = Guid.NewGuid().ToString("N");
        stage = Stage.Requested;
        return new SpeechSignal
        {
            Reply = Json.Dump(new
            {
                type = "response.create",
                response = new
                {
                    conversation = "none",
                    input = new[] { new { type = "item_reference", id = inputId } },
                    metadata = new Dictionary<string, string> { [TurnKey] = turnTag }
                }
            })
        };
    }

    void OnResponseCreated(Map response, bool committed)
    {
        Require(stage == Stage.Requested && committed && Text(response, "status") == "in_progress",
            "Unexpected OpenAI speech response creation.");
        CheckExpiry();
        Require(Text(AsMap(response, "metadata"), TurnKey) == turnTag, "OpenAI response is from another speech turn.");
        CheckResponseModality(response);
        responseId = NeedString(response, "id");
        stage = Stage.Responding;
    }

    SpeechSignal OnResponseDone(Map response, bool committed)
    {
        CheckResponse(NeedString(response, "id"), committed);
        if (Value(response, "metadata") is object metadata)
            Require(Text(metadata as Map, TurnKey) == turnTag, "OpenAI final response is from another speech turn.");
        string status = NeedString(response, "status");
        if (status == "cancelled")
            return Withdraw();
        Require(status == "completed", "OpenAI speech response did not complete.");
        if (Value(response, "status_details") is object details)
            Require(Text(details as Map, "type") == "completed", "Conflicting OpenAI speech response status.");
        CheckExpiry();
        CheckResponseModality(response);
        var items = Value(response, "output") as object[];
        Require(items != null && items.Length > 0 && items.Length <= output.Length,
            "Invalid final OpenAI response output.");
        OutputItem call = null;
        for (int i = 0; i < items.Length; i++)
        {
            var item = TrackItem(items[i] as Map, i, true, true);
            if (item.IsTool)
                call = item;
        }
        Require(call != null && (items.Length == output.Length || output[1] == null),
            "Missing or conflicting final OpenAI function call.");
        string raw = ValidateEnvelope(call);
        stage = Stage.Completed;
        return new SpeechSignal { Result = raw };
    }

    void CheckResponseModality(Map response)
    {
        if (response.ContainsKey("output_modalities"))
            Require(TextOnly(response), "Unexpected OpenAI speech response modality.");
    }

    void CheckResponse(string id, bool committed) =>
        Require(stage == Stage.Responding && committed && id == responseId, "Unexpected or stale OpenAI speech response.");

    void CheckTextOutput(Map frame, bool committed)
    {
        CheckResponse(NeedString(frame, "response_id"), committed);
        TrackOutput(OutputIndex(frame), NeedString(frame, "item_id"), false);
    }

    OutputItem TrackItem(Map item, int index, bool done, bool final)
    {
        string type = NeedString(item, "type");
        bool isTool = type == "function_call";
        Require(isTool || (type == "message" && Text(item, "role") == "assistant"),
            "Unexpected OpenAI response item.");
        var slot = TrackOutput(index, NeedString(item, "id"), isTool);
        if (isTool)
        {
            Require(Text(item, "name") == ToolName, "Unexpected OpenAI function name.");
            if (final || Value(item, "call_id") != null)
                TrackCallId(slot, NeedString(item, "call_id"));
            if (done && (final || Value(item, "arguments") != null))
                TrackFinalArguments(slot, NeedString(item, "arguments", allowEmpty: true));
        }
        if (final && item.ContainsKey("status"))
            Require(Text(item, "status") == "completed", "OpenAI response item was incomplete.");
        return slot;
    }

    OutputItem TrackOutput(int index, string id, bool isTool)
    {
        var other = output[1 - index];
        Require(other == null || (id != other.Id && isTool != other.IsTool), "Multiple or conflicting OpenAI response items.");
        var item = output[index];
        if (item == null)
            return output[index] = new OutputItem { Id = id, IsTool = isTool };
        Require(item.Id == id && item.IsTool == isTool, "Conflicting OpenAI response item.");
        return item;
    }

    void TrackArguments(Map frame, bool committed, bool done)
    {
        CheckResponse(NeedString(frame, "response_id"), committed);
        var slot = TrackOutput(OutputIndex(frame), NeedString(frame, "item_id"), true);
        if (done)
        {
            Require(Text(frame, "name") == ToolName, "Unexpected OpenAI function name.");
            TrackCallId(slot, NeedString(frame, "call_id"));
            TrackFinalArguments(slot, NeedString(frame, "arguments", allowEmpty: true));
        }
        else
        {
            string delta = NeedString(frame, "delta", allowEmpty: true);
            Require(slot.Arguments == null, "OpenAI sent function arguments after completion.");
            if (slot.Deltas == null)
                slot.Deltas = new StringBuilder();
            Require(delta.Length <= MaxArgumentsLength - slot.Deltas.Length, "OpenAI function arguments exceed the JSON codec limit.");
            slot.Deltas.Append(delta);
        }
    }

    void TrackCallId(OutputItem item, string id)
    {
        Require(item.CallId == null || item.CallId == id, "Conflicting OpenAI function call ID.");
        item.CallId = id;
    }

    void TrackFinalArguments(OutputItem item, string raw)
    {
        Require(raw.Length <= MaxArgumentsLength, "OpenAI function arguments exceed the JSON codec limit.");
        Require(item.Arguments == null || item.Arguments == raw, "Conflicting OpenAI function arguments.");
        item.Arguments = raw;
    }

    string ValidateEnvelope(OutputItem call)
    {
        string raw = call.Arguments;
        Require(call.Deltas == null || call.Deltas.ToString() == raw, "Conflicting OpenAI streamed function arguments.");
        Map fields = null;
        try
        {
            if (Envelope.IsMatch(raw))
                fields = Json.Codec().DeserializeObject(raw) as Map;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
            ex is RegexMatchTimeoutException)
        {
            // Provider arguments can contain speech and must stay out of errors.
        }
        Require(fields != null && fields.Count == Fields.Length, "Invalid OpenAI speech intent envelope.");
        foreach (string field in Fields)
            Require(Value(fields, field) is string, "Invalid OpenAI speech intent fields.");
        return raw;
    }

    SpeechSignal OnWithdrawn(string id, bool committed)
    {
        Require(committed && (id == inputId || id == output[0]?.Id || id == output[1]?.Id),
            "Unexpected OpenAI item withdrawal.");
        return Withdraw();
    }

    SpeechSignal Withdraw()
    {
        stage = Stage.Withdrawn;
        return new SpeechSignal { Withdrawn = true };
    }

    sealed class OutputItem
    {
        internal bool IsTool;
        internal string Id, CallId, Arguments;
        internal StringBuilder Deltas;
    }

    int OutputIndex(Map map)
    {
        object index = Value(map, "output_index");
        Require(index is int number && number >= 0 && number < output.Length, "Invalid OpenAI response output index.");
        return (int)index;
    }

    string NeedString(Map map, string key, bool allowEmpty = false)
    {
        string value = Text(map, key);
        Require(value != null && (allowEmpty || !string.IsNullOrWhiteSpace(value)), "Malformed OpenAI speech event.");
        return value;
    }

    void Require(bool good, string message)
    {
        if (!good)
            throw Fail(message);
    }

    InvalidDataException Fail(string message)
    {
        stage = Stage.Failed;
        return new InvalidDataException(message);
    }

    static object Value(Map map, string key) => map != null && map.TryGetValue(key, out object value) ? value : null;
    static Map AsMap(Map map, string key) => Value(map, key) as Map;
    static string Text(Map map, string key) => Value(map, key) as string;
    static bool ExplicitNull(Map map, string key) => map != null && map.TryGetValue(key, out object value) && value == null;
    static bool IsNumber(object value, int expected) => (value is int || value is long) && Convert.ToInt64(value) == expected;
    static bool TextOnly(Map owner) => Value(owner, "output_modalities") is object[] modes &&
        modes.Length == 1 && Equals(modes[0], "text");
    static string Append(byte[] pcm24) =>
        Json.Dump(new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(pcm24) });

    sealed class PcmResampler
    {
        // 3:2 polyphase interpolation with a 7.2 kHz Blackman-windowed sinc.
        // The symmetric kernel delays the wave by 32 input samples (2 ms).
        const int Delay = 32;
        const int HistorySize = 128;
        static readonly double[][] Weights = BuildWeights();
        readonly short[] history = new short[HistorySize];
        int write, phase;

        internal byte[] Convert(byte[] input, int offset, int count)
        {
            var output = new byte[count / 2 * 3];
            int position = 0;
            for (int i = offset; i < offset + count; i += 2)
                Push(unchecked((short)(input[i] | (input[i + 1] << 8))), output, ref position);
            return output;
        }

        internal byte[] Flush()
        {
            var output = new byte[Delay * 3];
            int position = 0;
            for (int i = 0; i < Delay; i++)
                Push(0, output, ref position);
            return output;
        }

        void Push(short sample, byte[] output, ref int position)
        {
            history[write] = sample;
            for (; phase < 3; phase += 2)
            {
                var weights = Weights[phase];
                double value = 0;
                for (int lag = 0; lag < weights.Length; lag++)
                    value += weights[lag] * history[(write - lag) & (HistorySize - 1)];
                int rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
                int pcm = Math.Max(short.MinValue, Math.Min(short.MaxValue, rounded));
                output[position++] = unchecked((byte)pcm);
                output[position++] = unchecked((byte)(pcm >> 8));
            }
            phase -= 3;
            write = (write + 1) & (HistorySize - 1);
        }

        static double[][] BuildWeights()
        {
            const double cutoff = 7200.0 / 16000;
            var phases = new double[3][];
            for (int phase = 0; phase < phases.Length; phase++)
            {
                var weights = phases[phase] = new double[2 * Delay + 1];
                double sum = 0;
                for (int lag = 0; lag < weights.Length; lag++)
                {
                    double shift = lag - Delay + phase / 3.0;
                    if (Math.Abs(shift) > Delay)
                        continue;
                    double angle = Math.PI * shift / Delay;
                    double window = 0.42 + 0.5 * Math.Cos(angle) + 0.08 * Math.Cos(2 * angle);
                    double sinc = shift == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * shift) / (Math.PI * shift);
                    sum += weights[lag] = sinc * window;
                }
                for (int lag = 0; lag < weights.Length; lag++)
                    weights[lag] /= sum;
            }
            return phases;
        }
    }
}
