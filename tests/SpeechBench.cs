using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

internal static class SpeechBench
{
    private const int BytesPerMillisecond = PilotVoice.HoldAudioInput.BytesPerSecond / 1000;

    public static int Main()
    {
        try
        {
            RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task RunAsync()
    {
        string[] languages = PilotVoice.Languages();
        await MeasureLanguage(languages, "en-US", "Open the window", "Close the window", "Open");
        await MeasureLanguage(languages, "zh-CN", "你好世界", "请关闭窗口", "你好");
    }

    private static async Task MeasureLanguage(string[] languages, string culture, string first, string second, string prefix)
    {
        if (!languages.Contains(culture, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("SKIP {0} (missing desktop recognizer)", culture);
            return;
        }

        byte[] firstPcm = VoiceChecks.SynthesizePcm(culture, first);
        byte[] secondPcm = VoiceChecks.SynthesizePcm(culture, second);
        if (firstPcm == null || secondPcm == null)
        {
            Console.WriteLine("SKIP {0} (missing synthesis voice)", culture);
            return;
        }

        string expected = first + (culture == "zh-CN" ? string.Empty : " ") + second;
        PacedWave input = null;
        using (var voice = new PilotVoice(language => PilotVoice.WindowsRecognition.Open(language,
            _ => throw new InvalidOperationException("Benchmark requires synthetic stream input"), () => input), TimeSpan.FromSeconds(20)))
        {
            foreach (int initialSilence in new[] { 4400, 450 })
            {
                const int gap = 2000;
                byte[] speech = new byte[initialSilence * BytesPerMillisecond].Concat(firstPcm)
                    .Concat(new byte[gap * BytesPerMillisecond]).Concat(secondPcm).ToArray();
                const int releasePadding = 100;
                // Further speech exists in the source, beyond the simulated button release.
                byte[] samples = speech.Concat(new byte[700 * BytesPerMillisecond]).Concat(firstPcm).ToArray();
                var clock = Stopwatch.StartNew();
                input = new PacedWave(samples, clock);
                long firstPreview = -1;
                long firstMatchingWord = -1;
                long multiPhrasePreview = -1;
                Task<string> listening = voice.ListenAsync(culture, CancellationToken.None, true, text =>
                {
                    if (text.Length == 0)
                        return;
                    long now = clock.ElapsedMilliseconds;
                    Interlocked.CompareExchange(ref firstPreview, now, -1);
                    if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        Interlocked.CompareExchange(ref firstMatchingWord, now, -1);
                    if (text.StartsWith(first, StringComparison.OrdinalIgnoreCase) && text.Length > first.Length)
                        Interlocked.CompareExchange(ref multiPhrasePreview, now, -1);
                }, null);

                long start = await VoiceChecks.Within(input.Started.Task);
                long releaseDue = start + speech.Length / BytesPerMillisecond + releasePadding;
                await Task.Delay((int)Math.Max(0, releaseDue - clock.ElapsedMilliseconds));
                VoiceChecks.Require(!listening.IsCompleted, "hold completed before release");
                long release = clock.ElapsedMilliseconds;
                voice.Finish();
                string result = await VoiceChecks.Within(listening);
                long complete = clock.ElapsedMilliseconds;
                long sealedAt = await VoiceChecks.Within(input.Sealed.Task);
                long onset = start + initialSilence + PcmOnset(firstPcm);
                bool exact = expected.Equals(result, StringComparison.OrdinalIgnoreCase);
                Console.WriteLine("ASR exact={0}, reference=[{1}], result=[{2}]", exact, expected, result);
                VoiceChecks.Require(!string.IsNullOrWhiteSpace(result) &&
                    result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && result.Length > first.Length,
                    "missing first word or second phrase: " + result);
                VoiceChecks.Require(input.LastSourceByte >= speech.Length &&
                    input.LastSourceByte < speech.Length + 700 * BytesPerMillisecond &&
                    result.IndexOf(first, first.Length, StringComparison.OrdinalIgnoreCase) < 0,
                    "missing speech or audio from after release");
                VoiceChecks.Require(firstPreview >= onset && firstMatchingWord >= firstPreview && multiPhrasePreview < release && multiPhrasePreview > firstPreview,
                    "real SAPI did not preview both phrases before release");
                VoiceChecks.Require(sealedAt >= release && sealedAt - release < 500, "stop did not promptly seal the input");
                Console.WriteLine("PASS {0} (initial silence {1} ms): [{2}]", culture, initialSilence, result);
                Console.WriteLine("  Listen to capture {0} ms, speech onset to preview {1} ms, to matching first word {2} ms, release to seal {3} ms, to final {4} ms",
                    start, firstPreview - onset, firstMatchingWord - onset, sealedAt - release, complete - release);
            }

            var idleClock = Stopwatch.StartNew();
            input = new PacedWave(new byte[BytesPerMillisecond * 2000], idleClock);
            Task<string> quiet = voice.ListenAsync(culture, CancellationToken.None, true, null, null);
            await VoiceChecks.Within(input.Started.Task);
            voice.Finish();
            VoiceChecks.Require(await VoiceChecks.Within(quiet) == string.Empty, "release in silence generated a transcript");

            var cancelClock = Stopwatch.StartNew();
            input = new PacedWave(new byte[BytesPerMillisecond * 450].Concat(firstPcm).ToArray(), cancelClock);
            var observed = VoiceChecks.Signal();
            using (var cancel = new CancellationTokenSource())
            {
                Task<string> listening = voice.ListenAsync(culture, cancel.Token, true, text =>
                {
                    if (text.Length > 0)
                        observed.TrySetResult(true);
                }, null);
                await VoiceChecks.Within(observed.Task);
                long cancelAt = cancelClock.ElapsedMilliseconds;
                cancel.Cancel();
                try
                {
                    await VoiceChecks.Within(listening);
                    throw new InvalidOperationException("real SAPI cancellation published a result");
                }
                catch (OperationCanceledException error) when (error.CancellationToken == cancel.Token) { }
                long abortedAt = await VoiceChecks.Within(input.Aborted.Task);
                await VoiceChecks.Within(input.Closed.Task);
                VoiceChecks.Require(!input.Sealed.Task.IsCompleted, "cancellation applied a graceful flush to the input");
                Console.WriteLine("PASS {0} silent release and active cancellation (cancel to abort {1} ms, to close {2} ms)",
                    culture, abortedAt - cancelAt, cancelClock.ElapsedMilliseconds - cancelAt);
            }
        }
    }

    // Locate the first audible PCM sample, excluding the synthesizer's own initial silence.
    private static int PcmOnset(byte[] bytes)
    {
        for (int i = 0; i + 1 < bytes.Length; i += 2)
        {
            short sample = (short)(bytes[i] | bytes[i + 1] << 8);
            if (Math.Abs((int)sample) >= 512)
                return i / BytesPerMillisecond;
        }
        throw new InvalidOperationException("Synthesizer produced no audible PCM");
    }

    private sealed class PacedWave : PilotVoice.HoldAudioInput
    {
        private readonly object gate = new object();
        private readonly byte[] samples;
        private readonly Stopwatch clock;
        private long start = -1;
        private int cutoff = -1;
        private bool aborted;
        internal int LastSourceByte
        {
            get; private set;
        }

        internal readonly TaskCompletionSource<long> Started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<long> Sealed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<long> Aborted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Closed = VoiceChecks.Signal();

        internal PacedWave(byte[] samples, Stopwatch clock)
        {
            this.samples = samples;
            this.clock = clock;
        }

        internal override void Start()
        {
            lock (gate)
            {
                start = clock.ElapsedMilliseconds;
                Started.SetResult(start);
                Monitor.PulseAll(gate);
            }
        }

        internal override void Finish()
        {
            lock (gate)
            {
                long now = clock.ElapsedMilliseconds;
                cutoff = start < 0 ? 0 : (int)(now - start) * BytesPerMillisecond;
                Sealed.TrySetResult(now);
                Monitor.PulseAll(gate);
            }
        }

        internal override void Abort()
        {
            lock (gate)
            {
                aborted = true;
                Aborted.TrySetResult(clock.ElapsedMilliseconds);
                Monitor.PulseAll(gate);
            }
        }

        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            int pos = (int)Position;
            lock (gate)
            {
                while (!aborted && cutoff < 0)
                {
                    long wait = start + (pos + count) / BytesPerMillisecond - clock.ElapsedMilliseconds;
                    if (start >= 0 && wait <= 0)
                        break;
                    Monitor.Wait(gate, start < 0 ? Timeout.Infinite : (int)wait);
                }
                if (aborted)
                    return 0;

                int audioEnd = cutoff < 0 ? samples.Length : Math.Min(samples.Length, cutoff);
                int written = cutoff < 0 ? count : Math.Min(count, Math.Max(0, cutoff + TrailingSilenceBytes - pos));
                int copy = Math.Min(written, Math.Max(0, audioEnd - pos));
                if (copy != 0)
                {
                    Array.Copy(samples, pos, buffer, offset, copy);
                    LastSourceByte = pos + copy;
                }
                Array.Clear(buffer, offset + copy, written - copy);
                return written;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Abort();
                Closed.TrySetResult(true);
            }
            base.Dispose(disposing);
        }
    }
}
