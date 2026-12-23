using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Map = System.Collections.Generic.Dictionary<string, object>;

static class OpenAiSpeechProtocolChecks
{
    const string SessionId = "sess_fixture";
    const string InputId = "item_speech";
    const string ResponseId = "resp_fixture";
    const string CallId = "call_fixture";
    const string FunctionId = "item_route";
    const string ToolName = "route_speech";
    const string Directions = "Use the exact requested operation and preserve the user's words.";
    const string Intent = " { \"app\":\"\", \"op\":\"guide\", \"words\":\"打开帮助🙂\", \"text\":\"\" } ";
    static int checks;

    static int Main()
    {
        Action[] suites =
        {
            SessionConfiguration, RejectWrongSession, RejectInvalidInputs, CommitAndFinalResult,
            FinalResponseWithCompanionMessage, RejectPrematureAndStaleResults, RejectConflictingResults,
            RejectInvalidEnvelopes, CancellationAndWithdrawal, FailureIsSanitized,
            PcmShapeAndBoundaries, PcmPitchAndSpectrum, PcmSaturation
        };
        try
        {
            foreach (var suite in suites)
                suite();
            Console.WriteLine("OpenAI speech protocol: {0} checks in {1} offline suites passed.", checks, suites.Length);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void SessionConfiguration()
    {
        var protocol = new OpenAiSpeechProtocol();
        Check(protocol.Start(Directions) == null, "Wait for session.created before configuring.");
        CheckIdle(protocol.Read(Decode("{\"type\":\"conversation.created\"}"), false));
        var signal = protocol.Read(Frame("session.created", "session", Created()), false);
        Check(!signal.Ready && signal.Result == null && signal.Preview == null, "Session creation alone does not authorize audio.");
        Map update = Decode(signal.Reply);
        Check((string)update["type"] == "session.update", "Use the GA session.update event.");
        Map config = Child(update, "session");
        Check((string)config["type"] == "realtime" && !config.ContainsKey("model") &&
            (string)config["instructions"] == Directions, "The handshake fixes the model and the caller supplies the instructions.");
        Check(ArrayOf(config, "output_modalities").SequenceEqual(new object[] { "text" }) &&
            (bool)config["parallel_tool_calls"] == false, "Configure text-only and serialize tool calls.");
        Map input = Child(Child(config, "audio"), "input");
        Map format = Child(input, "format");
        Check((string)format["type"] == "audio/pcm" && (int)format["rate"] == 24000 &&
            input["turn_detection"] == null && input["transcription"] == null, "Use 24 kHz raw PCM, manual commit and no ASR.");
        Map choice = Child(config, "tool_choice");
        var tool = (Map)ArrayOf(config, "tools").Single();
        Check((string)choice["type"] == "function" && (string)choice["name"] == ToolName &&
            (string)tool["type"] == "function" && (string)tool["name"] == ToolName &&
            !tool.ContainsKey("strict"), "Force the single supported function.");
        Map parameters = Child(tool, "parameters");
        Map properties = Child(parameters, "properties");
        var fields = new object[] { "words", "op", "text", "app" };
        Check(ArrayOf(parameters, "required").SequenceEqual(fields) && !(bool)parameters["additionalProperties"] &&
            properties.Count == fields.Length && properties.Values.All(field => (string)((Map)field)["type"] == "string"),
            "All four fields are required string properties.");
        Check(ArrayOf(Child(properties, "op"), "enum").SequenceEqual(new object[]
            { "act", "guide", "follow", "feature", "ask", "answer", "wait", "ignore", "stop", "mute", "end" }),
            "Operation schema uses the application's exact options.");
        var ready = protocol.Read(Frame("session.updated", "session", Effective(config)), false);
        Check(ready.Ready && ready.Reply == null && ready.Result == null && !ready.Withdrawn, "Only the matching effective update becomes ready.");

        protocol = Configuring(out var omitted);
        omitted.Remove("parallel_tool_calls");
        Check(protocol.Read(Frame("session.updated", "session", omitted), false).Ready,
            "Accept the GA session confirmation that omits parallel_tool_calls.");
    }

    static void RejectWrongSession()
    {
        var wrongModel = Created();
        wrongModel["model"] = "gpt-realtime-2.1-mini";
        Reject(() => Started().Read(Frame("session.created", "session", wrongModel), false), "Wrong model");
        var expired = Created();
        expired["expires_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1;
        Reject(() => Started().Read(Frame("session.created", "session", expired), false), "Expired session");
        Reject(() => Started().Read(Frame("session.updated", "session", Created()), false), "Premature update");
        foreach (Action<Map> change in new Action<Map>[]
        {
            config => config["id"] = "sess_other",
            config => config["type"] = "transcription",
            config => config.Remove("output_modalities"),
            config => config["parallel_tool_calls"] = true,
            config => config["parallel_tool_calls"] = null,
            config => config["tool_choice"] = "auto",
            config => config["tools"] = new object[0],
            config => Child(Child(config, "audio"), "input").Remove("turn_detection"),
            config => Child(Child(config, "audio"), "input")["transcription"] = new { model = "gpt-transcribe" },
            config => Child(Child(Child(config, "audio"), "input"), "format")["rate"] = 16000,
            config => config["instructions"] = "different",
            config => Child((Map)ArrayOf(config, "tools")[0], "parameters")["required"] = new[] { "words" },
        })
        {
            Map config;
            var protocol = Configuring(out config);
            change(config);
            Reject(() => protocol.Read(Frame("session.updated", "session", config), false), "Mismatched session confirmation");
        }
    }

    static void RejectInvalidInputs()
    {
        Reject(() => Started().Audio(new byte[640]), "Audio before Ready");
        Reject(() => Ready().Audio(null), "Null PCM");
        Reject(() => Ready().Audio(new byte[0]), "Empty PCM");
        Reject(() => Ready().Audio(new byte[641]), "Unaligned PCM");
        Reject(() => Ready().Seal(), "Empty seal");
        Reject(() => Sealed().Seal(), "Repeated seal");
        Reject(() => Sealed().Audio(new byte[640]), "Append after seal");
        Reject(() => Ready().Read(Frame("input_audio_buffer.speech_stopped"), false), "Unexpected server VAD");
        Reject(() => Ready().Read(Frame("conversation.item.input_audio_transcription.delta"), false), "Unexpected side ASR");
        Reject(() => Ready().Read(null, false), "Null frame");
        Reject(() => Ready().Read(Decode("{\"type\":1}"), false), "Non-string event type");
    }

    static void CommitAndFinalResult()
    {
        var protocol = Sealed();
        var signal = protocol.Read(Commit(), true);
        Check(signal.Reply != null && !signal.Ready && signal.Result == null, "Acknowledge the commit with one response request.");
        var request = Decode(signal.Reply);
        var body = Child(request, "response");
        var reference = (Map)ArrayOf(body, "input").Single();
        Check((string)request["type"] == "response.create" && (string)body["conversation"] == "none" &&
            (string)reference["type"] == "item_reference" && (string)reference["id"] == InputId,
            "The response is scoped to the acknowledged input.");
        var metadata = Child(body, "metadata");
        CheckIdle(protocol.Read(Response("response.created", "in_progress", metadata), true));
        CheckIdle(protocol.Read(ItemEvent("response.output_item.added", Function("", status: "in_progress")), true));
        CheckIdle(protocol.Read(Delta(Intent.Substring(0, 13)), true));
        CheckIdle(protocol.Read(Delta(Intent.Substring(13)), true));
        CheckIdle(protocol.Read(ArgumentsDone(Intent), true));
        CheckIdle(protocol.Read(ItemEvent("response.output_item.done", Function(Intent)), true));
        var result = protocol.Read(Response("response.done", "completed", metadata, Function(Intent)), true);
        Check(result.Result == Intent && result.Reply == null && !result.Withdrawn, "Return the original JSON exactly once on successful response.done.");
        Reject(() => protocol.Read(Response("response.done", "completed", metadata, Function(Intent)), true), "Duplicate terminal result");
    }

    static void FinalResponseWithCompanionMessage()
    {
        var turn = Responding();
        var message = new { type = "message", role = "assistant", id = "item_comment", status = "completed" };
        CheckIdle(turn.Protocol.Read(ItemEvent("response.output_item.added", message), true));
        CheckIdle(turn.Protocol.Read(ArgumentsDone(Intent, index: 1), true));
        var result = turn.Protocol.Read(Response("response.done", "completed", turn.Metadata, message, Function(Intent)), true);
        Check(result.Result == Intent, "One assistant message may accompany the only function result.");

        const string escaped = "{\"\\u0077ords\":\"\\ud83d\\ude42\",\"op\":\"wait\",\"text\":\"\",\"app\":\"\"}";
        var finalOnly = Responding();
        Check(finalOnly.Protocol.Read(Response("response.done", "completed", finalOnly.Metadata, Function(escaped)), true).Result == escaped,
            "The successful final response may supply the complete arguments; preserve JSON escapes.");
    }

    static void RejectPrematureAndStaleResults()
    {
        Reject(() => Sealed().Read(Commit(), false), "Server commit before client confirms Seal was sent");
        Reject(() => Ready().Read(Commit(), true), "Commit without local Seal");
        Reject(() => Sealed().Read(Decode("{\"type\":\"input_audio_buffer.committed\",\"item_id\":\"item_speech\",\"previous_item_id\":\"item_old\"}"), true),
            "Unexpected conversation history");
        Reject(() => Sealed().Read(Frame("input_audio_buffer.committed"), true), "Missing committed item ID");
        Reject(() => Ready().Read(ArgumentsDone(Intent), false), "Premature tool arguments");
        Reject(() => Ready().Read(Response("response.done", "completed", null, Function(Intent)), false), "Premature final result");

        var pending = Sealed();
        var request = pending.Read(Commit(), true);
        var metadata = Child(Child(Decode(request.Reply), "response"), "metadata");
        Check(!metadata.Values.SequenceEqual(Responding().Metadata.Values), "Each response request has a different turn marker.");
        Reject(() => pending.Read(Response("response.created", "in_progress", new Map { ["speech_turn"] = "old" }), true),
            "Response with stale turn marker");
        var turn = Responding();
        var final = Response("response.done", "completed", turn.Metadata, Function(Intent));
        Reject(() => turn.Protocol.Read(final, false), "Committed flag cannot be dropped before final result");
        var stale = Responding();
        var staleFrame = Response("response.done", "completed", stale.Metadata, Function(Intent));
        Child(staleFrame, "response")["id"] = "resp_old";
        Reject(() => stale.Protocol.Read(staleFrame, true), "Stale response ID");
        var mismatch = Responding();
        Reject(() => mismatch.Protocol.Read(Response("response.done", "completed", new Map { ["speech_turn"] = "old" }, Function(Intent)), true),
            "Final response marker conflict");
    }

    static void RejectConflictingResults()
    {
        RejectFinal("completed", Function(Intent), Function(Intent, id: "item_second"));
        RejectFinal("completed", Function(Intent, name: "another_tool"));
        RejectFinal("completed", Function(Intent, status: "incomplete"));
        RejectFinal("completed", new { type = "message", role = "assistant", id = "message", status = "completed" });
        RejectFinal("completed");
        RejectFinal("incomplete", Function(Intent));
        RejectFinal("failed", Function(Intent));

        var split = Responding();
        CheckIdle(split.Protocol.Read(ArgumentsDone(Intent), true));
        Reject(() => split.Protocol.Read(Response("response.done", "completed", split.Metadata,
            Function(Intent.Replace("guide", "wait"))), true), "Arguments disagree with final response");
        var deltas = Responding();
        CheckIdle(deltas.Protocol.Read(Delta("{"), true));
        Reject(() => deltas.Protocol.Read(Response("response.done", "completed", deltas.Metadata, Function(Intent)), true),
            "Streamed arguments disagree with final response");
        var call = Responding();
        CheckIdle(call.Protocol.Read(ArgumentsDone(Intent), true));
        Reject(() => call.Protocol.Read(Response("response.done", "completed", call.Metadata, Function(Intent, callId: "call_other")), true),
            "Call identity changed at completion");
        var replaced = Responding();
        CheckIdle(replaced.Protocol.Read(ArgumentsDone(Intent), true));
        Reject(() => replaced.Protocol.Read(Response("response.done", "completed", replaced.Metadata, Function(Intent, id: "item_replacement")), true),
            "Output identity changed at completion");
        var competing = Responding();
        CheckIdle(competing.Protocol.Read(ArgumentsDone(Intent), true));
        Reject(() => competing.Protocol.Read(ArgumentsDone(Intent, index: 1), true), "Second streamed function");

        var oversized = Responding();
        CheckIdle(oversized.Protocol.Read(Delta("{"), true));
        var limitFrame = Delta("");
        limitFrame["delta"] = new string('x', Json.Codec().MaxJsonLength);
        Reject(() => oversized.Protocol.Read(limitFrame, true), "Cumulative function argument deltas must fit the JSON codec");
    }

    static void RejectInvalidEnvelopes()
    {
        foreach (string invalid in new[]
        {
            "", "null", "[]", "{}", "{\"words\":\"x\",\"op\":\"wait\",\"text\":\"\"}",
            "{\"words\":\"x\",\"op\":\"wait\",\"text\":0,\"app\":\"\"}",
            "{\"words\":\"x\",\"op\":\"wait\",\"text\":null,\"app\":\"\"}",
            "{\"words\":\"a\",\"words\":\"b\",\"op\":\"wait\",\"app\":\"\"}",
            "{\"words\":\"a\",\"\\u0077ords\":\"b\",\"op\":\"wait\",\"app\":\"\"}",
            "{\"words\":\"a\",\"op\":\"wait\",\"text\":\"\",\"app\":\"\",\"app\":\"\"}",
            "{\"words\":\"a\",\"op\":\"wait\",\"text\":\"\",\"else\":\"\"}",
            "{'words':'a','op':'wait','text':'','app':''}",
            "{\"words\":\"a\",\"op\":\"wait\",\"text\":\"\",\"app\":\"\",}",
            "{\"words\":\"a\",\"op\":\"wait\",\"text\":\"\",\"app\":\"\"}{}",
            "{\"words\":\"\\uD800\",\"op\":\"wait\",\"text\":\"\",\"app\":\"\"}",
            "{\"words\":\"a\nb\",\"op\":\"wait\",\"text\":\"\",\"app\":\"\"}",
        })
            RejectFinal("completed", Function(invalid));
    }

    static void CancellationAndWithdrawal()
    {
        var cancelled = Responding();
        CheckIdle(cancelled.Protocol.Read(ItemEvent("response.output_item.added",
            new { type = "function_call", id = FunctionId, name = ToolName, call_id = (string)null }), true));
        CheckIdle(cancelled.Protocol.Read(ArgumentsDone("{\"words\":"), true));
        var signal = cancelled.Protocol.Read(Response("response.done", "cancelled", null), true);
        Check(signal.Withdrawn && signal.Result == null && signal.Reply == null, "Cancellation withdraws partial arguments.");
        signal = cancelled.Protocol.Read(Response("response.done", "completed", cancelled.Metadata, Function(Intent)), true);
        Check(signal.Withdrawn && signal.Result == null, "A withdrawn turn cannot later yield a result.");

        var revoked = Responding();
        CheckIdle(revoked.Protocol.Read(ItemEvent("response.output_item.added", Function("", status: "in_progress")), true));
        signal = revoked.Protocol.Read(Frame("conversation.item.deleted", "item_id", FunctionId), true);
        Check(signal.Withdrawn && signal.Result == null, "Deletion of the current output withdraws the turn.");
        var input = Responding();
        signal = input.Protocol.Read(Frame("conversation.item.deleted", "item_id", InputId), true);
        Check(signal.Withdrawn && signal.Result == null, "Deletion of the input withdraws the turn.");
        var unrelated = Responding();
        Reject(() => unrelated.Protocol.Read(Frame("conversation.item.deleted", "item_id", "item_old"), true),
            "Old item deletion cannot withdraw the current turn");
    }

    static void FailureIsSanitized()
    {
        const string marker = "fixture_private_spoken_sentence";
        var provider = Reject(() => Ready().Read(Frame("error", "error", new { message = marker }), false), "Provider error");
        var turn = Responding();
        var result = Reject(() => turn.Protocol.Read(Response("response.done", "completed", turn.Metadata, Function(marker)), true),
            "Invalid provider argument string");
        Check(!provider.ToString().Contains(marker) && !result.ToString().Contains(marker) &&
            provider.InnerException == null && result.InnerException == null, "Error contains neither provider diagnostics nor raw speech.");
    }

    static void PcmShapeAndBoundaries()
    {
        foreach (int blocks in new[] { 1, 2, 3 })
        {
            var protocol = Ready();
            byte[] data = Pcm(320 * blocks, i => (short)(i - 300));
            byte[] original = (byte[])data.Clone();
            Check(AudioBytes(protocol.Audio(data).Single()).Length == blocks * 960, "Each 20 ms is 960 output bytes.");
            Check(data.SequenceEqual(original), "Audio preserves caller's input buffer.");
            string[] seal = protocol.Seal();
            Check(seal.Length == 2 && AudioBytes(seal[0]).Length == 96 &&
                (string)Decode(seal[1])["type"] == "input_audio_buffer.commit",
                "Flush the two-millisecond tail before commit.");
        }

        byte[] pcm = Pcm(320 * 119, i => unchecked((short)(i * 104729)));
        byte[] whole = Render(pcm, new[] { 119 }, false);
        byte[] split = Render(pcm, new[] { 1, 3, 2, 11, 5 }, true);
        Check(whole.SequenceEqual(split), "Whole and irregular chunks, including tail, are sample-identical and input is not retained.");
        Check(whole.Length == (pcm.Length / 2 + 32) * 3, "Total PCM duration includes only the fixed two-millisecond tail.");
    }

    static void PcmPitchAndSpectrum()
    {
        const int inputCount = 19200;
        const int skip = 2400;
        const int count = 24000;
        const int amplitude = 14000;
        var tone = Samples(Render(Sine(inputCount, 1100, amplitude), new[] { 3, 1, 2 }, false));
        int crossings = 0;
        double error = 0;
        for (int i = skip; i < skip + count; i++)
        {
            if (tone[i - 1] < 0 && tone[i] >= 0)
                crossings++;
            double expected = amplitude * Math.Sin(2 * Math.PI * 1100 * (i - 48) / 24000);
            double difference = tone[i] - expected;
            error += difference * difference;
        }
        double relativeRms = Math.Sqrt(error / count) / amplitude;
        Check(Math.Abs(crossings - 1100) <= 1 && relativeRms < 0.002,
            "Output pitch and phase match 24 kHz audio with the specified 2 ms delay.");

        var high = Samples(Render(Sine(inputCount, 6500, amplitude), new[] { 2, 3, 1 }, false));
        double pass = Magnitude(high, skip, count, 6500);
        double image = Math.Max(Magnitude(high, skip, count, 9500), Magnitude(high, skip, count, 1500));
        double rejection = 20 * Math.Log10(image / pass);
        Check(Math.Abs(pass / amplitude - 1) < 0.02, "6.5 kHz passes within 2% of input amplitude.");
        Check(rejection < -60, "Both 6.5 kHz interpolation images are suppressed by at least 60 dB.");
        Console.WriteLine("PCM: {0} crossings/s; relative RMS error {1:P3}; 6.5 kHz gain {2:F4}; image rejection {3:F1} dB.",
            crossings, relativeRms, pass / amplitude, rejection);
    }

    static void PcmSaturation()
    {
        short[] quiet = Samples(Render(Pcm(640, i => (short)(i / 160 % 2 == 0 ? -12000 : 12000)), new[] { 1 }, false));
        short[] loud = Samples(Render(Pcm(640, i => (short)(i / 160 % 2 == 0 ? -30000 : 30000)), new[] { 2 }, false));
        int positive = 0, negative = 0;
        for (int i = 75; i < quiet.Length - 75; i++)
        {
            if (quiet[i] * 2.5 > short.MaxValue + 2)
            {
                Check(loud[i] == short.MaxValue, "Positive filter overshoot saturates.");
                positive++;
            }
            if (quiet[i] * 2.5 < short.MinValue - 2)
            {
                Check(loud[i] == short.MinValue, "Negative filter overshoot saturates.");
                negative++;
            }
        }
        Check(positive > 0 && negative > 0, "The fixture creates over-range interpolation in both directions.");
    }

    static OpenAiSpeechProtocol Started()
    {
        var protocol = new OpenAiSpeechProtocol();
        protocol.Start(Directions);
        return protocol;
    }

    static OpenAiSpeechProtocol Configuring(out Map config)
    {
        var protocol = Started();
        var signal = protocol.Read(Frame("session.created", "session", Created()), false);
        config = Effective(Child(Decode(signal.Reply), "session"));
        return protocol;
    }

    static OpenAiSpeechProtocol Ready()
    {
        var protocol = Configuring(out Map config);
        if (!protocol.Read(Frame("session.updated", "session", config), false).Ready)
            throw new Exception("Fixture session failed to become ready.");
        return protocol;
    }

    static OpenAiSpeechProtocol Sealed()
    {
        var protocol = Ready();
        protocol.Audio(Pcm(1600, i => (short)(i - 800)));
        protocol.Seal();
        return protocol;
    }

    static (OpenAiSpeechProtocol Protocol, Map Metadata) Responding()
    {
        var protocol = Sealed();
        var reply = protocol.Read(Commit(), true).Reply;
        var metadata = Child(Child(Decode(reply), "response"), "metadata");
        protocol.Read(Response("response.created", "in_progress", metadata), true);
        return (protocol, metadata);
    }

    static Map Created() => Decode(Json.Dump(new
    {
        id = SessionId,
        type = "realtime",
        @object = "realtime.session",
        model = OpenAiSpeechProtocol.Model,
        expires_at = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300
    }));

    static Map Effective(Map config)
    {
        foreach (var field in Created())
            config[field.Key] = field.Value;
        return config;
    }

    static Map Commit() => Decode(Json.Dump(new { type = "input_audio_buffer.committed", item_id = InputId, previous_item_id = (string)null }));
    static Map Frame(string type, string key = null, object value = null)
    {
        var map = new Map { ["type"] = type };
        if (key != null)
            map[key] = value;
        return Decode(Json.Dump(map));
    }

    static Map Response(string type, string status, Map metadata, params object[] output) =>
        Frame(type, "response", new { id = ResponseId, status, metadata, output, output_modalities = new[] { "text" } });

    static object Function(string arguments, string name = ToolName, string id = FunctionId,
        string callId = CallId, string status = "completed") =>
        new { type = "function_call", id, name, call_id = callId, arguments, status };

    static Map ItemEvent(string type, object item) =>
        Decode(Json.Dump(new { type, item, response_id = ResponseId, output_index = 0 }));

    static Map Delta(string delta) => Decode(Json.Dump(new
    {
        type = "response.function_call_arguments.delta",
        response_id = ResponseId,
        output_index = 0,
        item_id = FunctionId,
        delta
    }));

    static Map ArgumentsDone(string arguments, int index = 0) => Decode(Json.Dump(new
    {
        type = "response.function_call_arguments.done",
        response_id = ResponseId,
        output_index = index,
        item_id = FunctionId,
        call_id = CallId,
        name = ToolName,
        arguments
    }));

    static void RejectFinal(string status, params object[] items)
    {
        var turn = Responding();
        Reject(() => turn.Protocol.Read(Response("response.done", status, turn.Metadata, items), true), "Reject final response");
    }

    static InvalidDataException Reject(Action action, string description)
    {
        try
        {
            action();
        }
        catch (InvalidDataException failure)
        {
            checks++;
            return failure;
        }
        throw new Exception(description + " should fail with InvalidDataException.");
    }

    static void CheckIdle(SpeechSignal signal) =>
        Check(signal != null && !signal.Ready && !signal.Withdrawn && signal.Result == null &&
            signal.Reply == null && signal.Preview == null, "Intermediate event cannot produce a result.");

    static void Check(bool condition, string label)
    {
        if (!condition)
            throw new Exception(label);
        checks++;
    }

    static Map Decode(string json) => (Map)Json.Codec().DeserializeObject(json);
    static Map Child(Map map, string key) => (Map)map[key];
    static object[] ArrayOf(Map map, string key) => (object[])map[key];

    static byte[] AudioBytes(string message)
    {
        var append = Decode(message);
        if ((string)append["type"] != "input_audio_buffer.append")
            throw new Exception("Expected append event.");
        return Convert.FromBase64String((string)append["audio"]);
    }

    static byte[] Render(byte[] pcm, int[] blockCounts, bool overwrite)
    {
        var protocol = Ready();
        var output = new List<byte>();
        int offset = 0;
        int piece = 0;
        while (offset < pcm.Length)
        {
            int size = Math.Min(blockCounts[piece % blockCounts.Length] * 640, pcm.Length - offset);
            var block = new byte[size];
            Buffer.BlockCopy(pcm, offset, block, 0, size);
            var appends = protocol.Audio(block);
            if (overwrite)
                Array.Clear(block, 0, block.Length);
            foreach (string append in appends)
                output.AddRange(AudioBytes(append));
            offset += size;
            piece++;
        }
        output.AddRange(AudioBytes(protocol.Seal()[0]));
        return output.ToArray();
    }

    static byte[] Sine(int count, double frequency, int amplitude) =>
        Pcm(count, i => (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * frequency * i / 16000)));

    static byte[] Pcm(int count, Func<int, short> sample)
    {
        var result = new byte[count * 2];
        for (int i = 0; i < count; i++)
        {
            short value = sample(i);
            result[2 * i] = unchecked((byte)value);
            result[2 * i + 1] = unchecked((byte)(value >> 8));
        }
        return result;
    }

    static short[] Samples(byte[] pcm)
    {
        var result = new short[pcm.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = unchecked((short)(pcm[2 * i] | pcm[2 * i + 1] << 8));
        return result;
    }

    static double Magnitude(short[] data, int offset, int count, double frequency)
    {
        double real = 0, imaginary = 0;
        for (int i = 0; i < count; i++)
        {
            double angle = 2 * Math.PI * frequency * i / 24000;
            real += data[offset + i] * Math.Cos(angle);
            imaginary += data[offset + i] * Math.Sin(angle);
        }
        return 2 * Math.Sqrt(real * real + imaginary * imaginary) / count;
    }
}
