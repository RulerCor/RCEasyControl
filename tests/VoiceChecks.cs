using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;

internal static class VoiceChecks
{
    public static int Main()
    {
        try
        {
            RunAsync().GetAwaiter().GetResult();
            Console.WriteLine("PASS RCEasyControl voice checks");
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
        await FinishesAndCanListenAgain();
        await CancelsAndDisposes();
        await TimesOut();
        await StopsDuringSetup(false);
        await StopsDuringSetup(true);
        await HoldPreviewsAndFlushes();
        await HoldDeadlineFlushes();
        await CancellationSuppressesLateEvents();
        await StalledFinishReleasesSession();
        await ReportsAudioFailure();
        ChecksHintPreference();
        await UsesWaveInput();
    }

    private static async Task FinishesAndCanListenAgain()
    {
        var session = new FakeSession();
        int opened = 0;
        string language = null;
        using (var voice = new PilotVoice(name => { language = name; opened++; return session; }, TimeSpan.FromSeconds(10)))
        {
            voice.Finish();
            Require(opened == 0, "Finish alone opened an input");
            Task<string> listening = voice.ListenAsync("zh-CN", CancellationToken.None);
            await Within(session.Started.Task);
            Require(language == "zh-CN", "wrong language passed to the engine");
            await FailsWith<InvalidOperationException>(voice.ListenAsync("en-US", CancellationToken.None));
            Require(opened == 1, "overlapping listen created a second engine");
            voice.Finish();
            voice.Finish();
            await Within(session.Finished.Task);
            Require(!listening.IsCompleted, "Finish returned before final recognition");
            session.Complete("  打开设置  ");
            Require(await Within(listening) == "打开设置", "graceful finish lost the final text");
            Require(session.Disposed.Task.IsCompleted && !session.Cancelled.Task.IsCompleted,
                "natural completion did not release the engine cleanly");

            session = new FakeSession();
            listening = voice.ListenAsync(null, CancellationToken.None);
            await Within(session.Started.Task);
            session.Complete(null);
            Require(await Within(listening) == string.Empty, "silence did not produce an empty result");
        }
        Console.WriteLine("PASS one-shot result, graceful finish, silence, overlapping calls, and reuse");
    }

    private static async Task CancelsAndDisposes()
    {
        var session = new FakeSession();
        int opened = 0;
        using (var voice = new PilotVoice(_ => { opened++; return session; }, TimeSpan.FromSeconds(10)))
        using (var cancellation = new CancellationTokenSource())
        {
            await FailsWith<OperationCanceledException>(voice.ListenAsync(null, new CancellationToken(true)));
            Require(opened == 0, "a pre-cancelled listen opened an input");

            var listening = voice.ListenAsync(null, cancellation.Token);
            await Within(session.Started.Task);
            cancellation.Cancel();
            var error = await FailsWith<OperationCanceledException>(listening);
            Require(error.CancellationToken == cancellation.Token, "cancelled task did not preserve the token");
            await Within(session.Cancelled.Task);
            await Within(session.Disposed.Task);
        }

        session = new FakeSession();
        using (var voice = new PilotVoice(_ => session, TimeSpan.FromSeconds(10)))
        {
            var listening = voice.ListenAsync(null, CancellationToken.None);
            await Within(session.Started.Task);
            voice.Dispose();
            voice.Dispose();
            await FailsWith<OperationCanceledException>(listening);
            await Within(session.Cancelled.Task);
            await Within(session.Disposed.Task);
            await FailsWith<ObjectDisposedException>(voice.ListenAsync(null, CancellationToken.None));
        }
        Console.WriteLine("PASS pre-cancellation, cancellation during recognition, and disposal");
    }

    private static async Task TimesOut()
    {
        var session = new FakeSession();
        var limit = TimeSpan.FromMilliseconds(500);
        using (var voice = new PilotVoice(_ => session, limit))
        {
            var elapsed = Stopwatch.StartNew();
            var listening = voice.ListenAsync(null, CancellationToken.None);
            await Within(session.Started.Task);
            Require(await Within(listening) == string.Empty, "deadline did not return empty text");
            Require(elapsed.Elapsed >= TimeSpan.FromMilliseconds(400), "deadline fired early");
            await Within(session.Cancelled.Task);
            await Within(session.Disposed.Task);
        }
        Console.WriteLine("PASS capture deadline cancels the engine and discards late text");
    }

    private static async Task StopsDuringSetup(bool deadline)
    {
        var session = new FakeSession();
        var initializing = Signal();
        var release = Signal();
        var limit = deadline ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10);
        using (var voice = new PilotVoice(_ =>
        {
            initializing.TrySetResult(true);
            if (!release.Task.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("test setup remained blocked");
            return session;
        }, limit))
        {
            var listening = voice.ListenAsync(null, CancellationToken.None);
            try
            {
                await Within(initializing.Task);
                if (deadline)
                    Require(await Within(listening) == string.Empty, "deadline waited for blocked setup");
                else
                    voice.Finish();
            }
            finally { release.TrySetResult(true); }

            Require(await Within(listening) == string.Empty, "stopping during setup returned text");
            await Within(session.Disposed.Task);
            Require(!session.Started.Task.IsCompleted, "stopping during setup allowed input to start");
        }
        Console.WriteLine(deadline ? "PASS deadline covers blocked setup" : "PASS finish during setup leaves input closed");
    }

    private static async Task ReportsAudioFailure()
    {
        var session = new FakeSession();
        using (var voice = new PilotVoice(_ => session, TimeSpan.FromSeconds(10)))
        {
            var listening = voice.ListenAsync(null, CancellationToken.None);
            await Within(session.Started.Task);
            var busy = new COMException("Simulated device busy", unchecked((int)0x80045006));
            session.Complete(null, PilotVoice.AudioError(busy));
            var error = await FailsWith<InvalidOperationException>(listening);
            Require(error.InnerException == busy && error.Message.Contains("占用"), "missing device-busy message");
            Require(session.Disposed.Task.IsCompleted, "engine was not released after a fault");
        }
        Console.WriteLine("PASS asynchronous device failure and microphone-busy message");
    }

    private static async Task HoldPreviewsAndFlushes()
    {
        var session = new FakeSession();
        string[] hints = { "  Open Notepad!  ", "open notepad", null, "  ", new string('a', 121), "Search box" };
        int previews = 0;
        string latest = null;
        using (var voice = new PilotVoice(_ => session, TimeSpan.FromSeconds(10)))
        {
            var listening = voice.ListenAsync("en-US", CancellationToken.None, true, text =>
            {
                latest = text;
                previews++;
                if (previews == 1)
                    throw new InvalidOperationException("simulated preview observer failure");
            }, hints);
            hints[0] = "modified after calling ListenAsync";
            await Within(session.Started.Task);
            Require(session.Hold, "hold did not reach the session");
            Require(session.Hints.SequenceEqual(new[] { "Open Notepad", "Search box" }), "hints were not normalized and snapshotted");
            session.Preview("Open");
            session.Preview("Open Notepad close the");
            Require(previews == 2 && latest == "Open Notepad close the", "partial preview failed after an observer exception");
            Require(!listening.IsCompleted, "speaking a phrase ended the hold session");
            voice.Finish();
            voice.Finish();
            await Within(session.Finished.Task);
            session.Preview("late preview");
            Require(previews == 2, "a late preview appeared after release");
            session.Complete("Open Notepad close the window");
            Require(await Within(listening) == "Open Notepad close the window", "hold result lost a phrase");
            Require(session.Disposed.Task.IsCompleted, "hold success left the session open");
        }
        Console.WriteLine("PASS hold options, hint snapshot, preview observer failure, and final flush");
    }

    private static async Task HoldDeadlineFlushes()
    {
        var session = new FakeSession();
        using (var voice = new PilotVoice(_ => session, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(500)))
        {
            var listening = voice.ListenAsync(null, CancellationToken.None, true, null, null);
            await Within(session.Finished.Task);
            Require(!session.Cancelled.Task.IsCompleted, "hold limit cancelled instead of flushing");
            session.Complete("kept at the capture limit");
            Require(await Within(listening) == "kept at the capture limit", "hold limit discarded the transcript");
        }
        Console.WriteLine("PASS hold limit stops capture and retains the transcript");
    }

    private static async Task CancellationSuppressesLateEvents()
    {
        var session = new FakeSession { CompleteOnCancel = false };
        var next = new FakeSession();
        int opened = 0;
        int previews = 0;
        using (var voice = new PilotVoice(_ => opened++ == 0 ? session : next, TimeSpan.FromSeconds(10)))
        using (var cancellation = new CancellationTokenSource())
        {
            var listening = voice.ListenAsync(null, cancellation.Token, true, _ => previews++, null);
            await Within(session.Started.Task);
            session.Preview("first preview");
            voice.Finish();
            await Within(session.Finished.Task);
            cancellation.Cancel();
            Require((await FailsWith<OperationCanceledException>(listening)).CancellationToken == cancellation.Token,
                "cancellation during finalization lost its token");
            await Within(session.Cancelled.Task);
            await FailsWith<InvalidOperationException>(voice.ListenAsync(null, CancellationToken.None));
            session.Preview("too late");
            Require(opened == 1 && previews == 1, "cancellation accepted late preview or concurrent input");
            session.Complete("discarded");
            await Within(session.Disposed.Task);

            Task<string> reused = voice.ListenAsync(null, CancellationToken.None);
            var retry = Stopwatch.StartNew();
            while (reused.IsFaulted && !next.Started.Task.IsCompleted && retry.ElapsedMilliseconds < 1500)
            {
                await FailsWith<InvalidOperationException>(reused);
                await Task.Delay(10);
                reused = voice.ListenAsync(null, CancellationToken.None);
            }
            await Within(next.Started.Task);
            session.Preview("old session");
            session.Complete("old result");
            Require(!reused.IsCompleted && previews == 1, "late events reached a new listen");
            next.Complete("new result");
            Require(await Within(reused) == "new result", "cancelled hold left the instance unusable");
        }
        Console.WriteLine("PASS cancellation during finalization, stale events, and reuse");
    }

    private static async Task StalledFinishReleasesSession()
    {
        var session = new FakeSession();
        using (var voice = new PilotVoice(_ => session, TimeSpan.FromSeconds(20)))
        {
            var listening = voice.ListenAsync(null, CancellationToken.None, true, null, null);
            await Within(session.Started.Task);
            voice.Finish();
            await FailsWith<TimeoutException>(listening);
            Require(session.Cancelled.Task.IsCompleted && session.Disposed.Task.IsCompleted,
                "a stalled Stop left the engine locked");
        }
        Console.WriteLine("PASS stalled finish bounds the wait and releases the session");
    }

    private static async Task UsesWaveInput()
    {
        string[] languages = PilotVoice.Languages();
        Require(languages.SequenceEqual(languages.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)), "languages are not unique and sorted");
        Console.WriteLine("Installed desktop recognizers: " + string.Join(", ", languages));
        if (languages.Length == 0)
        {
            Console.WriteLine("SKIP WAV recognition (no desktop recognizer installed)");
            return;
        }

        using (var unsupported = WithInput(_ => throw new Exception("invalid language selected an audio input")))
        {
            var error = await FailsWith<InvalidOperationException>(unsupported.ListenAsync("zz-Invalid", CancellationToken.None));
            Require(error.Message.Contains("所选语言"), "missing unavailable-language message");
        }

        using (var silence = MakeWave(Array.Empty<byte>(), 0, 7))
        {
            var silenceTimedOut = Signal();
            using (var voice = WithInput(engine =>
            {
                engine.SetInputToWaveStream(silence);
                engine.RecognizeCompleted += (_, args) => silenceTimedOut.TrySetResult(args.InitialSilenceTimeout);
            }))
            {
                Require(await Within(voice.ListenAsync(languages[0], CancellationToken.None)) == string.Empty,
                    "silent PCM produced a transcript");
                Require(await Within(silenceTimedOut.Task), "silent PCM did not trigger the initial silence timeout");
            }
        }
        Console.WriteLine("PASS silent WAV and actual System.Speech initial silence timeout");

        await CheckSynthesizedPhrase(languages, "en-US", "Open the window");
        await CheckSynthesizedPhrase(languages, "zh-CN", "你好世界");
        var opportunities = new[]
        {
            await CheckHint(languages, "en-US", "Open Notepad", "Open Notepad"),
            await CheckHint(languages, "en-US", "Open the window", "Open Notepad"),
            await CheckHint(languages, "zh-CN", "单击保存", "单击保存"),
            await CheckHint(languages, "zh-CN", "关闭窗口", "单击保存")
        };
        Console.WriteLine("WAV expected text in top/near candidates: {0}/{1}; requested hint available on matching clips: {2}/{3}",
            opportunities.Count(x => x == true), opportunities.Count(x => x.HasValue),
            new[] { opportunities[0], opportunities[2] }.Count(x => x == true),
            new[] { opportunities[0], opportunities[2] }.Count(x => x.HasValue));
    }

    private static void ChecksHintPreference()
    {
        var hints = new[] { "保存", "单击保存" };
        const string raw = "赞其保存";
        Require(PilotVoice.WindowsRecognition.PreferHint(raw, .80f, hints,
            () => new[] { ("尝试保存", .78f), ("单击保存", .71f) }) == "单击保存",
            "exact hint did not beat a partial hint inside the confidence margin");
        Require(PilotVoice.WindowsRecognition.PreferHint(raw, .80f, hints,
            () => new[] { ("尝试保存", .78f), ("单击保存", .69f) }) == raw,
            "hint outside the confidence margin replaced the original text");
        Require(PilotVoice.WindowsRecognition.PreferHint(raw, .80f, hints,
            () => new[] { ("尝试保存", .78f) }) == raw,
            "hint absent from the alternatives changed the original text");
        Require(PilotVoice.WindowsRecognition.PreferHint("其他词", .80f, hints,
            () => new[] { ("尝试保存", .78f) }) == "尝试保存",
            "a supported partial hint was ignored");
        Require(PilotVoice.WindowsRecognition.PreferHint("单击保存！", .80f, hints,
            () => throw new InvalidOperationException("already matched")) == "单击保存！",
            "an exact top match lost its original formatting");
        Console.WriteLine("PASS deterministic hint ranking, confidence margin and unavailable candidates");
    }

    private static async Task<bool?> CheckHint(string[] languages, string culture, string phrase, string hint)
    {
        if (!languages.Contains(culture, StringComparer.OrdinalIgnoreCase))
            return null;
        using (var speech = SynthesizePhrase(culture, phrase))
        {
            if (speech == null)
                return null;
            string unhinted;
            using (var voice = WithInput(engine => engine.SetInputToWaveStream(speech)))
                unhinted = await Within(voice.ListenAsync(culture, CancellationToken.None));
            speech.Position = 0;
            string top = null;
            string[] eligible = Array.Empty<string>();
            void Observe(RecognitionResult result)
            {
                if (result == null || top != null)
                    return;
                top = result.Text;
                eligible = new[] { top }.Concat(result.Alternates.Where(alt => alt.Confidence >= result.Confidence - .10f)
                    .Select(alt => alt.Text)).Distinct(StringComparer.Ordinal).ToArray();
            }
            using (var voice = WithInput(engine =>
            {
                engine.SetInputToWaveStream(speech);
                engine.SpeechRecognized += (_, args) => Observe(args.Result);
                engine.RecognizeCompleted += (_, args) => Observe(args.Result);
            }))
            {
                string hinted = await Within(voice.ListenAsync(culture, CancellationToken.None, false, null, new[] { hint }));
                bool phraseAvailable = eligible.Any(text => SameHint(text, phrase));
                bool hintAvailable = eligible.Any(text => SameHint(text, hint));
                Require(top == null ? hinted.Length == 0 : eligible.Any(text => text.Trim() == hinted),
                    "WAV hint selection returned text outside the top/near candidates: " + hinted);
                Require(!hintAvailable || SameHint(hinted, hint), "WAV hint selection missed an available exact hint: " + hinted);
                Console.WriteLine("PASS WAV hints ({0}): spoken [{1}], baseline [{2}], top [{3}], hinted [{4}], expected candidate {5}, near candidates [{6}]",
                    culture, phrase, unhinted, top, hinted, phraseAvailable ? "hit" : "miss", string.Join(" / ", eligible));
                return phraseAvailable;
            }
        }
    }

    private static bool SameHint(string text, string hint) => text.Trim().TrimEnd('.', '。', '!', '！', '?', '？', '…').TrimEnd()
        .Equals(hint, StringComparison.OrdinalIgnoreCase);

    private static async Task CheckSynthesizedPhrase(string[] languages, string culture, string phrase)
    {
        if (!languages.Contains(culture, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("SKIP synthesized phrase (no " + culture + " recognizer installed)");
            return;
        }
        using (var speech = SynthesizePhrase(culture, phrase))
        {
            if (speech == null)
            {
                Console.WriteLine("SKIP synthesized phrase (no " + culture + " synthesis voice installed)");
                return;
            }
            using (var voice = WithInput(engine => engine.SetInputToWaveStream(speech)))
            {
                var result = await Within(voice.ListenAsync(" " + culture.ToUpperInvariant() + " ", CancellationToken.None));
                Require(result.TrimEnd('.', '!', '?', '。', '！', '？').Equals(phrase, StringComparison.OrdinalIgnoreCase),
                    "unexpected synthesized phrase transcript: " + result);
                Console.WriteLine("PASS synthesized speech WAV (" + culture + "): " + result);
            }
        }
    }

    private static PilotVoice WithInput(Action<System.Speech.Recognition.SpeechRecognitionEngine> setInput)
    {
        return new PilotVoice(language => PilotVoice.WindowsRecognition.Open(language, setInput), TimeSpan.FromSeconds(10)) { Meter = new PilotVoice.InputMeter() };
    }

    internal static byte[] SynthesizePcm(string culture, string phrase)
    {
        using (var synth = new SpeechSynthesizer())
        using (var samples = new MemoryStream())
        {
            var installed = synth.GetInstalledVoices(CultureInfo.GetCultureInfo(culture)).FirstOrDefault(voice => voice.Enabled);
            if (installed == null)
                return null;
            synth.SetOutputToAudioStream(samples, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.SelectVoice(installed.VoiceInfo.Name);
            synth.Speak(phrase);
            return samples.ToArray();
        }
    }

    private static MemoryStream SynthesizePhrase(string culture, string phrase)
    {
        byte[] samples = SynthesizePcm(culture, phrase);
        return samples == null ? null : MakeWave(samples, 1, 2);
    }

    private static MemoryStream MakeWave(byte[] samples, int secondsBefore, int secondsAfter)
    {
        const int sampleRate = 16000;
        const int bytesPerSecond = sampleRate * 2;
        int dataLength = bytesPerSecond * (secondsBefore + secondsAfter) + samples.Length;
        var wave = new MemoryStream();
        using (var writer = new BinaryWriter(wave, System.Text.Encoding.ASCII, true))
        {
            writer.Write(new[] { 'R', 'I', 'F', 'F' });
            writer.Write(dataLength + 36);
            writer.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(sampleRate);
            writer.Write(bytesPerSecond);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(new[] { 'd', 'a', 't', 'a' });
            writer.Write(dataLength);
            writer.Write(new byte[secondsBefore * bytesPerSecond]);
            writer.Write(samples);
            writer.Write(new byte[secondsAfter * bytesPerSecond]);
        }
        wave.Position = 0;
        return wave;
    }

    internal static TaskCompletionSource<bool> Signal()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static async Task<T> Within<T>(Task<T> task)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(12))) != task)
            throw new TimeoutException("Expected voice event was not observed");
        return await task;
    }

    private static async Task<T> FailsWith<T>(Task<string> task) where T : Exception
    {
        try
        {
            await Within(task);
        }
        catch (T error) { return error; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FakeSession : PilotVoice.IRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = Signal();
        internal readonly TaskCompletionSource<bool> Finished = Signal();
        internal readonly TaskCompletionSource<bool> Cancelled = Signal();
        internal readonly TaskCompletionSource<bool> Disposed = Signal();
        private Action<string, Exception> complete;
        private Action<string> preview;
        internal bool Hold;
        internal string[] Hints;
        internal bool CompleteOnCancel = true;

        public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart,
            Action<string, Exception> completed)
        {
            complete = completed;
            preview = partial;
            Hold = hold;
            Hints = hints;
            Started.SetResult(true);
            return true;
        }

        public void Finish() => Finished.SetResult(true);

        public void Cancel()
        {
            Cancelled.SetResult(true);
            if (CompleteOnCancel)
                Complete("late result");
        }

        public void Dispose() => Disposed.SetResult(true);

        internal void Complete(string text, Exception error = null) => complete(text, error);
        internal void Preview(string text) => preview?.Invoke(text);
    }
}
