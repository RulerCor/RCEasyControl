using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;

internal static class VoiceTapChecks
{
    private const string FixtureMode = "RCEASYCONTROL_VOICE_TAP_FIXTURE_MODE";
    private const int Frame = StreamingWorker.FrameBytes;

    private static int Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--streaming-worker" }))
            return RunWorker();
        try
        {
            Exercise().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { StreamingVoice.Shutdown(); }
    }

    private static async Task Exercise()
    {
        CheckReadFallback();
        await CheckEarlyTap();
        await CheckEnhanced("preview");
        await CheckEnhanced("cancel");
        await CheckEnhanced("legacy");
        await CheckEnhanced("final-only");
        await CheckSapi();
    }

    private static void CheckReadFallback()
    {
        byte[] source = { 0, 128, 13, 200, 8, 34, 0, 0, 110, 255, 0, 0 };
        using var input = new FakeInput(source);
        var delivered = new List<byte>();
        var sizes = new List<int>();
        input.Meter = new PilotVoice.InputMeter
        {
            Pcm = (block, offset, count) =>
            {
                sizes.Add(count);
                delivered.AddRange(new ArraySegment<byte>(block, offset, count));
                throw new InvalidOperationException("Test observer failure.");
            }
        };
        input.TapPcm = true;
        input.Start();
        var buffer = Enumerable.Repeat((byte)255, 32).ToArray();
        Require(input.Read(buffer, 3, 5) == 5 && input.Meter.TakePeak() == 100,
            "The fallback read or peak changed.");
        Require(delivered.SequenceEqual(source.Take(4)), "An incomplete PCM16 frame was delivered.");
        input.Finish();
        Require(input.Read(buffer, 5, 12) == 12 && input.PaddingInLastRead == 5 &&
            input.Position == 17 && buffer[4] == source[1] && buffer[17] == 255,
            "Read size, padding, position, or offset changed.");
        Require(sizes.All(count => count % 2 == 0) && delivered.SequenceEqual(source),
            "The tap changed order, skipped real silence, or included synthetic padding.");
        Require(input.Read(buffer, 0, buffer.Length) == buffer.Length &&
            input.Meter.TakePeak() > 0 && delivered.SequenceEqual(source), "Padding leaked into the tap.");
        input.Abort();
        Require(input.Read(buffer, 0, buffer.Length) == 0, "Abort must stop reads.");
        Console.WriteLine("PASS fallback PCM16 slices, silence, padding, level and callback exceptions");
    }

    private static async Task CheckEarlyTap()
    {
        const int chunk = PilotVoice.HoldAudioInput.BytesPerSecond * 30 / 1000;
        byte[] source = Enumerable.Range(0, 8 * chunk).Select(i => (byte)i).ToArray();
        using var input = new ChunkedInput(source, chunk);
        var delivered = new ConcurrentQueue<byte>();
        var first = Signal();
        input.Meter = new PilotVoice.InputMeter
        {
            Pcm = (buffer, offset, count) =>
            {
                foreach (byte sample in new ArraySegment<byte>(buffer, offset, count))
                    delivered.Enqueue(sample);
                first.TrySetResult(true);
            }
        };
        input.TapPcm = true;
        var read = Task.Run(() => input.Read(new byte[source.Length + 8], 8, source.Length));
        try
        {
            await Within(first.Task);
            Require(!read.IsCompleted && delivered.SequenceEqual(source.Take(chunk)),
                "The early tap waited for the full read.");
        }
        finally { input.Finish(); }
        Require(await Within(read) == source.Length && delivered.SequenceEqual(source),
            "The full read redelivered an already tapped chunk.");
        Console.WriteLine("PASS early tap before a blocked read returns");
    }

    private static async Task CheckEnhanced(string mode)
    {
        Environment.SetEnvironmentVariable(FixtureMode, mode);
        try
        {
            int frames = mode == "cancel" ? 1 : 6;
            byte[] source = Enumerable.Range(0, frames * Frame).Select(i => (byte)i).ToArray();
            using var input = new FakeInput(source);
            using PilotVoice.IContinuousRecognitionSession session = new StreamingVoice(() => input);
            var records = new ConcurrentQueue<string>();
            var captured = new List<byte>();
            var previewSeen = Signal();
            var completed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var meter = new PilotVoice.InputMeter
            {
                Pcm = (block, offset, count) => captured.AddRange(new ArraySegment<byte>(block, offset, count))
            };
            if (mode != "final-only")
                meter.Hypothesis = text =>
                {
                    records.Enqueue("P" + text);
                    if ((text == "开" && mode == "cancel") || text == "天气")
                        previewSeen.TrySetResult(true);
                    throw new InvalidOperationException("Test observer failure.");
                };
            session.Meter = meter;
            Require(session.StartContinuous(text => records.Enqueue("F" + text), () => true,
                error => completed.TrySetResult(error)), "Enhanced fixture did not start.");
            await Within(input.Waiting.Task);
            if (mode == "preview" || mode == "cancel")
                await Within(previewSeen.Task);
            if (mode == "cancel")
                await Within(session.StopContinuousAsync());
            else
                session.Finish();
            Require(await Within(completed.Task) == null && input.Closed && captured.SequenceEqual(source),
                "Enhanced capture, completion, padding exclusion, or disposal failed.");
            string[] expected = mode == "preview"
                ? new[] { "P开", "P", "F打开", "P开", "P", "P天气", "P", "F天气怎么样" }
                : mode == "cancel" ? new[] { "P开", "P" } : new[] { "F打开", "F天气怎么样" };
            Require(records.SequenceEqual(expected), "Unexpected enhanced results: " + string.Join(" | ", records));
            Console.WriteLine("PASS enhanced " + mode);
        }
        finally { await StreamingVoice.ReleaseAsync(); }
    }

    private static async Task CheckSapi()
    {
        const string culture = "en-US";
        if (!PilotVoice.Languages().Contains(culture, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("SKIP SAPI fixture (no en-US desktop recognizer)");
            return;
        }
        using var synth = new SpeechSynthesizer();
        var voice = synth.GetInstalledVoices(CultureInfo.GetCultureInfo(culture)).FirstOrDefault(item => item.Enabled);
        if (voice == null)
        {
            Console.WriteLine("SKIP SAPI fixture (no en-US synthesis voice)");
            return;
        }
        synth.SelectVoice(voice.VoiceInfo.Name);
        byte[] source;
        using (var audio = new MemoryStream())
        {
            foreach (string phrase in new[] { "The weather is clear today.", "We are going to the park." })
            {
                synth.SetOutputToAudioStream(audio, new SpeechAudioFormatInfo(16000,
                    AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                synth.Speak(phrase);
                synth.SetOutputToNull();
                audio.Write(new byte[2 * PilotVoice.HoldAudioInput.BytesPerSecond], 0,
                    2 * PilotVoice.HoldAudioInput.BytesPerSecond);
            }
            source = audio.ToArray();
        }
        using var input = new FakeInput(source);
        using var session = PilotVoice.WindowsRecognition.Open(culture,
            _ => throw new InvalidOperationException("The fixture only accepts synthetic input."), () => input);
        using var captured = new MemoryStream();
        var records = new ConcurrentQueue<string>();
        var completed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Meter = new PilotVoice.InputMeter
        {
            Pcm = (block, offset, count) => captured.Write(block, offset, count),
            Hypothesis = text => records.Enqueue("P" + text)
        };
        Require(session.StartContinuous(text => records.Enqueue("F" + text), () => true,
            error => completed.TrySetResult(error)), "SAPI fixture did not start.");
        await Within(input.Waiting.Task);
        session.Finish();
        Require(await Within(completed.Task) == null && captured.ToArray().SequenceEqual(source),
            "SAPI completion or PCM capture failed.");
        var events = records.ToArray();
        var finals = events.Where(text => text.StartsWith("F", StringComparison.Ordinal)).ToArray();
        Require(finals.Length == 2 && finals[0].IndexOf("weather", StringComparison.OrdinalIgnoreCase) >= 0 &&
            finals[1].IndexOf("park", StringComparison.OrdinalIgnoreCase) >= 0,
            "Unexpected SAPI final segments: " + string.Join(" | ", events));
        Require(events[0].StartsWith("P", StringComparison.Ordinal) && events[0].Length > 1 &&
            events.Zip(events.Skip(1), (a, b) => a != b &&
                (!b.StartsWith("F", StringComparison.Ordinal) || a == "P")).All(valid => valid),
            "SAPI previews were repeated or not cleared at each final: " + string.Join(" | ", events));
        Console.WriteLine("PASS SAPI synthesized input, previews and final segments");
    }

    private static int RunWorker()
    {
        using var input = new BinaryReader(Console.OpenStandardInput());
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        var mode = Environment.GetEnvironmentVariable(FixtureMode);
        bool preview = mode == "preview" || mode == "cancel";
        if (input.ReadInt32() != StreamingWorker.Signature ||
            Environment.GetEnvironmentVariable(StreamingVoice.HypothesesProtocol) != "1")
            return 2;
        output.Write(mode == "legacy" ? StreamingWorker.Signature : StreamingVoice.HypothesesSignature);
        output.Flush();
        if (input.ReadInt32() != (preview ? StreamingVoice.BeginContinuousWithHypotheses : StreamingWorker.BeginContinuous))
            return 2;
        try
        {
            for (int index = 1; ; index++)
            {
                int count = input.ReadInt32();
                if (count == StreamingWorker.End)
                {
                    output.Write(false);
                    output.Write("天气怎么样");
                    output.Flush();
                    return 0;
                }
                if (count <= 0 || count > Frame || input.ReadBytes(count).Length != count)
                    return 2;
                bool endpoint = index == 3 || index == 5;
                string text = "";
                if (index == 3)
                    text = "打开";
                else if (preview && !endpoint)
                    text = index < 5 ? "开" : "天气";
                output.Write(endpoint);
                output.Write(text);
                output.Flush();
            }
        }
        catch (EndOfStreamException) { return 0; }
    }

    private sealed class FakeInput : PilotVoice.HoldAudioInput
    {
        private readonly object gate = new object();
        private readonly byte[] source;
        private bool finished, aborted;
        private int padding = TrailingSilenceBytes;
        internal readonly TaskCompletionSource<bool> Waiting = Signal();
        internal bool Closed { get; private set; }
        internal FakeInput(byte[] source) => this.source = source;
        internal override void Start() { }
        internal override void Finish()
        {
            lock (gate)
            {
                finished = true;
                Monitor.PulseAll(gate);
            }
        }
        internal override void Abort()
        {
            lock (gate)
            {
                aborted = true;
                Monitor.PulseAll(gate);
            }
        }
        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            lock (gate)
            {
                int cursor = (int)Position;
                int real = Math.Min(count, Math.Max(0, source.Length - cursor));
                while (real < count && !finished && !aborted)
                {
                    Waiting.TrySetResult(true);
                    Monitor.Wait(gate);
                }
                if (aborted)
                    return 0;
                if (real != 0)
                    Buffer.BlockCopy(source, cursor, buffer, offset, real);
                if (!finished)
                    return real;
                int take = Math.Min(count - real, padding);
                Array.Clear(buffer, offset + real, take);
                padding -= take;
                MarkPadding(take);
                return real + take;
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Abort();
                Closed = true;
            }
            base.Dispose(disposing);
        }
    }

    private sealed class ChunkedInput : PilotVoice.HoldAudioInput
    {
        private readonly TaskCompletionSource<bool> finish = Signal();
        private readonly byte[] source;
        private readonly int firstChunk;

        internal ChunkedInput(byte[] source, int firstChunk)
        {
            this.source = source;
            this.firstChunk = firstChunk;
        }

        protected override bool TapsDuringRead => true;
        internal override void Start() { }
        internal override void Finish() => finish.TrySetResult(true);
        internal override void Abort() => Finish();
        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            Buffer.BlockCopy(source, 0, buffer, offset, firstChunk);
            TapCapturedPcm(buffer, offset, firstChunk);
            finish.Task.GetAwaiter().GetResult();
            Buffer.BlockCopy(source, firstChunk, buffer, offset + firstChunk, count - firstChunk);
            TapCapturedPcm(buffer, offset + firstChunk, count - firstChunk);
            return count;
        }
    }

    private static TaskCompletionSource<bool> Signal() =>
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Within(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20))) != task)
            throw new TimeoutException("Voice tap fixture did not complete.");
        await task;
    }

    private static async Task<T> Within<T>(Task<T> task)
    {
        await Within((Task)task);
        return await task;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
