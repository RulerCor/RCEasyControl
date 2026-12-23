using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Recognition.SrgsGrammar;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public sealed class PilotVoice : IDisposable
{
    private const string NoRecognizer = "未找到桌面语音识别器。请在设置中安装增强语音，或为 Windows 添加语音识别语言。";
    private readonly object gate = new object();
    private readonly Func<string, IRecognitionSession> open;
    private readonly TimeSpan limit;
    private readonly TimeSpan holdLimit;
    private Request active;
    private bool disposed;
    internal InputMeter Meter
    {
        get; set;
    }

    public PilotVoice() : this(OpenDefault, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)) { }

    internal PilotVoice(Func<string, IRecognitionSession> open, TimeSpan limit, TimeSpan? holdLimit = null)
    {
        this.open = open;
        this.limit = limit;
        this.holdLimit = holdLimit ?? limit;
    }

    /// <summary>Lists installed desktop recognizer culture names, without using an audio input.</summary>
    public static string[] Languages()
    {
        try
        {
            return ReadLanguages();
        }
        catch (Exception error) when (IsSpeechUnavailable(error)) { return Array.Empty<string>(); }
    }

    /// <summary>Listens once using the specified recognizer, or prefers local Chinese dictation when omitted.</summary>
    public Task<string> ListenAsync(string language, CancellationToken ct) => ListenAsync(language, ct, false, null, null);

    /// <summary>
    /// Listens for one phrase or, with hold enabled, until Finish, cancellation, or the capture limit.
    /// The optional partial callback receives the full current preview on a background thread.
    /// Dispatch UI updates asynchronously and check the current request before applying queued previews.
    /// Hints are preferred phrases for selecting among recognition alternatives.
    /// </summary>
    public Task<string> ListenAsync(string language, CancellationToken ct, bool hold, Action<string> partial, string[] hints)
        => ListenAsync(language, ct, hold, partial, hints, null);

    internal Task<string> ListenAsync(string language, CancellationToken ct, bool hold, Action<string> partial,
        string[] hints, FinalEvidence evidence)
    {
        lock (gate)
        {
            if (disposed)
                return Task.FromException<string>(new ObjectDisposedException(nameof(PilotVoice)));
            if (ct.IsCancellationRequested)
                return Task.FromCanceled<string>(ct);
            if (active != null)
                return Task.FromException<string>(new InvalidOperationException("上一次听写仍在运行或正在释放麦克风。"));

            var supplied = (evidence == null ? hints ?? Array.Empty<string>() : Array.Empty<string>()).Take(256).ToArray();
            var controls = supplied.Where(SapiCommands.IsContextHint).Take(SapiCommands.MaxControls).ToArray();
            var phrases = supplied.Where(text => !SapiCommands.IsContextHint(text) && !string.IsNullOrWhiteSpace(text) && text.Length <= 120)
                .Select(HintKey).Where(text => text.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
            var request = new Request(hold ? holdLimit : limit, ct, hold);
            active = request;
            _ = Task.Run(() => ListenOnWorkerAsync(request, language, hold, partial, phrases, controls, evidence));
            return request.Result.Task;
        }
    }

    /// <summary>Ends capture and lets the recognizer finish processing the captured audio.</summary>
    public void Finish()
    {
        lock (gate)
            active?.Finish.TrySetResult(true);
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            active?.Result.TrySetCanceled();
        }
    }

    // The UI can release its process-wide input slot after recognition has disposed the device.
    internal Task WaitForReleaseAsync()
    {
        lock (gate)
            return active?.Released.Task ?? Task.CompletedTask;
    }

    private async Task ListenOnWorkerAsync(Request request, string language, bool hold, Action<string> partial,
        string[] hints, string[] controls, FinalEvidence evidence)
    {
        var completion = default(Recognition);
        try
        {
            if (request.CanStart)
            {
                using (var session = open(language))
                {
                    if (session is IFinalEvidenceSource detailed)
                        detailed.Evidence = evidence;
                    if (session is WindowsRecognition windows)
                    {
                        if (controls.Length != 0)
                            windows.UseContext(controls);
                        windows.Meter = Meter;
                    }
                    else if (session is StreamingVoice stream)
                        stream.Meter = Meter;
                    completion = await CaptureAsync(request, session, hold, partial, hints).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error)
        {
            completion = new Recognition(null, error);
        }

        lock (gate)
        {
            active = null;
            if (completion.Error == null)
                request.Result.TrySetResult(completion.Text?.Trim() ?? string.Empty);
            else
                request.Result.TrySetException(completion.Error);
        }
        try
        {
            request.Dispose();
        }
        finally { request.Released.TrySetResult(true); }
    }

    private static async Task<Recognition> CaptureAsync(Request request, IRecognitionSession session,
        bool hold, Action<string> partial, string[] hints)
    {
        if (!request.CanStart)
            return default(Recognition);

        var ended = new TaskCompletionSource<Recognition>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string> preview = partial == null ? null : (Action<string>)(text =>
        {
            if (!request.CanStart || ended.Task.IsCompleted)
                return;
            // A preview observer cannot interrupt recognition or prevent final completion.
            try
            {
                partial(text);
            }
            catch (Exception) { }
        });
        if (!session.Start(hold, preview, hints, () => request.CanStart,
            (text, error) => ended.TrySetResult(new Recognition(text, error))))
            return default(Recognition);

        try
        {
            Task first = await Task.WhenAny(ended.Task, request.Result.Task, request.Finish.Task).ConfigureAwait(false);
            if (first != request.Finish.Task || ended.Task.IsCompleted || request.Result.Task.IsCompleted)
                return ended.Task.IsCompleted ? ended.Task.Result : default(Recognition);

            session.Finish();
            Task finishDeadline = Task.Delay(TimeSpan.FromSeconds(session is StreamingVoice ? 28 : 3));
            Task last = await Task.WhenAny(ended.Task, request.Result.Task, finishDeadline).ConfigureAwait(false);
            if (last == finishDeadline && !ended.Task.IsCompleted && !request.Result.Task.IsCompleted)
                throw new TimeoutException("语音识别未能及时结束。请重试听写。");
            return ended.Task.IsCompleted ? ended.Task.Result : default(Recognition);
        }
        finally
        {
            if (!ended.Task.IsCompleted)
            {
                session.Cancel();
                // Give SAPI a chance to post its final callback before releasing the engine.
                await Task.WhenAny(ended.Task, Task.Delay(1000)).ConfigureAwait(false);
            }
        }
    }

    private struct Recognition
    {
        internal readonly string Text;
        internal readonly Exception Error;

        internal Recognition(string text, Exception error)
        {
            Text = text;
            Error = error;
        }
    }

    private sealed class Request : IDisposable
    {
        internal readonly TaskCompletionSource<string> Result =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Finish =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Released =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Timer timer;
        private readonly CancellationTokenRegistration cancellation;

        internal Request(TimeSpan limit, CancellationToken ct, bool hold)
        {
            cancellation = ct.Register(() => Result.TrySetCanceled(ct), false);
            timer = new Timer(_ =>
            {
                if (hold)
                    Finish.TrySetResult(true);
                else
                    Result.TrySetResult(string.Empty);
            }, null, limit, Timeout.InfiniteTimeSpan);
        }

        internal bool CanStart => !Result.Task.IsCompleted && !Finish.Task.IsCompleted;

        public void Dispose()
        {
            timer.Dispose();
            cancellation.Dispose();
        }
    }

    internal sealed class InputMeter
    {
        int peak, receivedPcm;
        internal bool HasPcm => Volatile.Read(ref receivedPcm) != 0;
        private Action<byte[], int, int> pcm;
        private Action<string> hypothesis;

        // Called on the capture reader. The slice is read-only and borrowed for
        // this call. Consumers must copy any PCM they need to keep.
        internal Action<byte[], int, int> Pcm
        {
            get => Volatile.Read(ref pcm);
            set => Volatile.Write(ref pcm, value);
        }

        // Set before starting continuous recognition. Empty clears the current phrase.
        // Both observers run synchronously and should return promptly.
        internal Action<string> Hypothesis
        {
            get => Volatile.Read(ref hypothesis);
            set => Volatile.Write(ref hypothesis, value);
        }

        internal void Report(int percent)
        {
            int value = Math.Min(100, Math.Max(0, percent));
            int previous;
            do
            {
                previous = Volatile.Read(ref peak);
                if (value <= previous)
                    return;
            } while (Interlocked.CompareExchange(ref peak, value, previous) != previous);
        }

        internal void Sample(byte[] pcm, int offset, int bytes)
        {
            if (!HasPcm) Volatile.Write(ref receivedPcm, 1);
            int largest = 0;
            for (int i = offset, end = offset + bytes - 1; i < end; i += 2)
            {
                int amplitude = Math.Abs((int)(short)(pcm[i] | (pcm[i + 1] << 8)));
                if (amplitude > largest)
                    largest = amplitude;
            }
            if (largest > 32)
                Report((int)Math.Round(100 * Math.Sqrt(largest / 32768.0)));
        }

        internal int TakePeak() => Interlocked.Exchange(ref peak, 0);
    }

    // Used on the recognizer's event or decode lane, with one preview per phrase.
    internal sealed class HypothesisPreview
    {
        private readonly InputMeter meter;
        private string last = string.Empty;

        internal HypothesisPreview(InputMeter meter) => this.meter = meter;

        internal void Publish(string text)
        {
            var notify = meter.Hypothesis;
            if (notify == null)
            {
                last = string.Empty;
                return;
            }
            if (text == last)
                return;
            last = text;
            try { notify(text); }
            catch (Exception) { }
        }

        internal void Reset() => Publish(string.Empty);
    }

    internal interface IRecognitionSession : IDisposable
    {
        bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart, Action<string, Exception> completed);
        void Finish();
        void Cancel();
    }

    internal interface IFinalEvidenceSource
    {
        FinalEvidence Evidence
        {
            set;
        }
    }

    // Each request owns its evidence. Alternates from different finalized segments never mix.
    internal sealed class FinalEvidence
    {
        private const float ConfidenceMargin = 0.10f;
        private string primary;
        private string[] alternatives;
        private bool multipleOrRejected;

        internal bool Unusable => multipleOrRejected;
        internal void Reject() => multipleOrRejected = true;

        internal void Record(string text, float confidence, Func<IEnumerable<(string Text, float Confidence)>> getAlternates)
        {
            text = text.Trim();
            if (text.Length == 0 || multipleOrRejected)
                return;
            if (primary != null)
            {
                Reject();
                return;
            }
            primary = text;
            try
            {
                alternatives = getAlternates().Where(item => Math.Abs(item.Confidence - confidence) <= ConfidenceMargin)
                    .Select(item => item.Text.Trim())
                    .Where(words => words.Length > 0 && !string.Equals(words, primary, StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal).Take(6).ToArray();
                if (alternatives.Length > 5)
                    Reject();
            }
            catch (Exception error) when (IsSpeechUnavailable(error) || error is InvalidOperationException)
            {
                Reject();
            }
        }

        internal bool TryGetSingle(string words, out IReadOnlyList<string> closeAlternatives)
        {
            bool single = !multipleOrRejected && primary != null && string.Equals(primary, words, StringComparison.Ordinal);
            closeAlternatives = single ? alternatives ?? Array.Empty<string>() : Array.Empty<string>();
            return single;
        }
    }

    internal interface IContinuousRecognitionSession : IDisposable
    {
        InputMeter Meter
        {
            set;
        }
        bool StartContinuous(Action<string> segment, Func<bool> canStart, Action<Exception> completed);
        void Finish();
        Task StopContinuousAsync();
    }

    internal static IContinuousRecognitionSession OpenContinuous(string language) =>
        (IContinuousRecognitionSession)OpenDefault(language);

    // Keep the optional speech assembly behind non-inlined calls so a load failure is catchable.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string[] ReadLanguages()
    {
        var installed = SpeechRecognitionEngine.InstalledRecognizers();
        try
        {
            return installed.Select(info => info.Culture.Name)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally
        {
            foreach (var info in installed)
                info.Dispose();
        }
    }

    internal static bool IsChineseLanguage(string language) =>
        string.Equals(language, "zh", StringComparison.OrdinalIgnoreCase) ||
        language?.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) == true;

    private static string AutomaticWindowsLanguage(string[] languages)
    {
        var chinese = languages.Where(IsChineseLanguage).ToArray();
        var choices = chinese.Length > 0 ? chinese : languages;
        return choices.FirstOrDefault(name => string.Equals(name, CultureInfo.CurrentUICulture.Name, StringComparison.OrdinalIgnoreCase))
            ?? choices.FirstOrDefault(name => string.Equals(name, CultureInfo.CurrentCulture.Name, StringComparison.OrdinalIgnoreCase))
            ?? choices.FirstOrDefault();
    }

    internal static string BackupLanguage(string preferred)
    {
        try
        {
            var installed = Languages();
            bool enhanced = preferred == StreamingVoice.Language ||
                string.IsNullOrWhiteSpace(preferred) && VoicePack.Present && !installed.Any(IsChineseLanguage);
            if (enhanced) return AutomaticWindowsLanguage(installed.Where(IsChineseLanguage).ToArray());
            if (VoicePack.Present && (string.IsNullOrWhiteSpace(preferred) || IsChineseLanguage(preferred) ||
                preferred.StartsWith("en-", StringComparison.OrdinalIgnoreCase))) return StreamingVoice.Language;
        }
        catch { /* A missing secondary engine cannot prevent text input. */ }
        return null;
    }

    private static IRecognitionSession OpenDefault(string language)
    {
        bool automatic = string.IsNullOrWhiteSpace(language);
        if (language == StreamingVoice.Language ||
            (automatic && VoicePack.Present && !Languages().Any(IsChineseLanguage)))
            return OpenEnhanced();
        try
        {
            return OpenMicrophone(language);
        }
        catch (Exception error) when (IsSpeechUnavailable(error) || (automatic && error is InvalidOperationException))
        {
            // This only covers engine initialization, before any audio device has been opened.
            if (automatic && VoicePack.Present)
                return OpenEnhanced();
            if (error is InvalidOperationException)
                throw;
            throw new InvalidOperationException(NoRecognizer, error);
        }
    }

    private static IRecognitionSession OpenEnhanced()
    {
        if (!VoicePack.Present)
            throw new InvalidOperationException("增强语音包不可用。请打开语音设置，在线安装或重新选择听写语言。");
        return new StreamingVoice(() => new MicrophoneInput());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IRecognitionSession OpenMicrophone(string language)
    {
        return WindowsRecognition.Open(language, engine => engine.SetInputToDefaultAudioDevice(), () => new MicrophoneInput());
    }

    private static string HintKey(string text) => text.Trim().TrimEnd('.', '!', '?', '。', '！', '？', '…').TrimEnd();

    private static bool IsSpeechUnavailable(Exception error)
    {
        return error is FileNotFoundException || error is FileLoadException || error is BadImageFormatException
            || error is TypeLoadException || error is DllNotFoundException || error is EntryPointNotFoundException
            || error is NotSupportedException || error is COMException || error is SecurityException
            || error is UnauthorizedAccessException;
    }

    internal static InvalidOperationException AudioError(Exception error)
    {
        switch ((uint)error.HResult)
        {
            case 0x80045006: // SPERR_DEVICE_BUSY
            case 0x8889000A: // AUDCLNT_E_DEVICE_IN_USE
            case 0x800700AA: // ERROR_BUSY
            case 0x80070020: // ERROR_SHARING_VIOLATION
                return new InvalidOperationException("麦克风正被其他应用占用。请释放后重试。", error);
            case 0x80070005: // E_ACCESSDENIED
                return new InvalidOperationException("无法访问麦克风。请检查 Windows 是否允许桌面应用使用麦克风。", error);
            default:
                // System.Speech can replace the original HRESULT with an InvalidOperationException.
                return new InvalidOperationException("麦克风无法使用。请检查默认输入设备、麦克风权限及设备是否被占用。", error);
        }
    }

    internal sealed class WindowsRecognition : IRecognitionSession, IContinuousRecognitionSession, IFinalEvidenceSource
    {
        private static readonly char[] DictationFormatting = { '\t', '\r', '\n' };
        private readonly SpeechRecognitionEngine engine;
        internal InputMeter Meter
        {
            get; set;
        }
        InputMeter IContinuousRecognitionSession.Meter
        {
            set => Meter = value;
        }
        private bool hasLevelHandler;
        private void OnLevel(object sender, AudioLevelUpdatedEventArgs args) => Meter?.Report(args.AudioLevel);
        private readonly Action<SpeechRecognitionEngine> setInput;
        private readonly Func<HoldAudioInput> openHoldInput;
        private readonly StringBuilder transcript = new StringBuilder();
        private HoldAudioInput holdInput;
        private Action<string> partial;
        private Action<string> segment;
        private HypothesisPreview preview;
        private volatile bool cancelled;
        private Action<string, Exception> completed;
        private string lastPreview = string.Empty;
        private string[] hints;
        private SapiCommands context;
        private FinalEvidence evidence;
        FinalEvidence IFinalEvidenceSource.Evidence
        {
            set => evidence = value;
        }
        private Task<string> review;
        private bool skipReview;
        private volatile bool recognitionEnded;

        private WindowsRecognition(SpeechRecognitionEngine engine, Action<SpeechRecognitionEngine> setInput,
            Func<HoldAudioInput> openHoldInput)
        {
            this.engine = engine;
            this.setInput = setInput;
            this.openHoldInput = openHoldInput;
        }

        internal static WindowsRecognition Open(string language, Action<SpeechRecognitionEngine> setInput,
            Func<HoldAudioInput> openHoldInput = null)
        {
            var installed = SpeechRecognitionEngine.InstalledRecognizers();
            SpeechRecognitionEngine engine = null;
            try
            {
                if (installed.Count == 0)
                    throw new InvalidOperationException(NoRecognizer);
                string requested = (language ?? string.Empty).Trim();
                var candidates = installed.OrderBy(info => info.Culture.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(info => info.Id, StringComparer.OrdinalIgnoreCase).ToArray();
                if (requested.Length == 0)
                    requested = AutomaticWindowsLanguage(candidates.Select(info => info.Culture.Name).ToArray());
                var selected = candidates.FirstOrDefault(info =>
                    string.Equals(info.Culture.Name, requested, StringComparison.OrdinalIgnoreCase));
                if (selected == null)
                    throw new InvalidOperationException("未安装所选语言的桌面语音识别器。请从已安装的语言中选择。");

                try
                {
                    engine = new SpeechRecognitionEngine(selected);
                    engine.InitialSilenceTimeout = TimeSpan.FromSeconds(4);
                    engine.BabbleTimeout = TimeSpan.FromSeconds(6);
                    engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(700);
                    engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(1200);
                    engine.LoadGrammar(new DictationGrammar());
                    return new WindowsRecognition(engine, setInput, openHoldInput);
                }
                catch (Exception error) when (IsSpeechUnavailable(error) || error is InvalidOperationException)
                {
                    engine?.Dispose();
                    throw new InvalidOperationException("无法启动所选语言的离线听写。请检查 Windows 桌面语音识别组件。", error);
                }
            }
            finally
            {
                foreach (var info in installed)
                    info.Dispose();
            }
        }

        public bool Start(bool hold, Action<string> onPartial, string[] phrases, Func<bool> canStart,
            Action<string, Exception> onCompleted)
        {
            partial = onPartial;
            completed = onCompleted;
            hints = phrases;
            engine.RecognizeCompleted += OnCompleted;
            engine.SpeechRecognized += OnRecognized;
            if (partial != null || preview != null)
                engine.SpeechHypothesized += OnHypothesized;
            if (partial != null || preview != null || context != null || evidence != null)
                engine.SpeechRecognitionRejected += OnRejected;
            try
            {
                if (hold)
                {
                    engine.InitialSilenceTimeout = TimeSpan.Zero;
                    engine.BabbleTimeout = TimeSpan.Zero;
                    engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(450);
                    engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(800);
                }
                if (hints.Length != 0 || context != null || evidence != null)
                    engine.MaxAlternates = 5;
                if (!canStart())
                    return false;
                if (hold && openHoldInput != null)
                {
                    holdInput = openHoldInput();
                    holdInput.Meter = Meter;
                    holdInput.TapPcm = segment != null;
                    engine.SetInputToAudioStream(holdInput, new SpeechAudioFormatInfo(HoldAudioInput.SampleRate,
                        AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                }
                else
                {
                    setInput(engine);
                    if (Meter != null)
                    {
                        // Some desktop recognizers do not implement level events.
                        try
                        {
                            engine.AudioLevelUpdated += OnLevel;
                            hasLevelHandler = true;
                        }
                        catch (Exception) { }
                    }
                }
                if (!canStart())
                    return false;
                engine.RecognizeAsync(hold ? RecognizeMode.Multiple : RecognizeMode.Single);
                if (canStart())
                    holdInput?.Start();
                return true;
            }
            catch (Exception error) when (IsSpeechUnavailable(error) || error is InvalidOperationException)
            {
                throw AudioError(error);
            }
        }

        public bool StartContinuous(Action<string> onSegment, Func<bool> canStart, Action<Exception> onCompleted)
        {
            segment = onSegment;
            if (segment != null && Meter?.Hypothesis != null)
                preview = new HypothesisPreview(Meter);
            return Start(true, null, Array.Empty<string>(), canStart, (_, error) => onCompleted(error));
        }

        internal void UseContext(string[] controls)
        {
            if (engine.RecognizerInfo.Culture.Name == "zh-CN")
                context = SapiCommands.FromHints(controls);
        }

        private void OnCompleted(object sender, RecognizeCompletedEventArgs args)
        {
            recognitionEnded = true;
            // SAPI can flag a graceful stop as Cancelled and still supply a final result.
            var error = args.Error;
            if (segment != null)
            {
                if (holdInput != null)
                    holdInput.TapPcm = false;
                preview?.Reset();
                completed(null, error == null ? null : AudioError(error));
                return;
            }
            if (error == null && transcript.Length == 0 && args.Result != null)
                transcript.Append(FinalText(args.Result));
            string text = error == null ? transcript.ToString() : null;
            if (error == null && !skipReview && review != null)
                _ = CompleteReviewAsync(text, review);
            else
                completed(text, error == null ? null : AudioError(error));
        }

        private async Task CompleteReviewAsync(string original, Task<string> pending)
        {
            // A slow optional recognizer must not hold up the editable draft.
            Task ready = await Task.WhenAny(pending, Task.Delay(240)).ConfigureAwait(false);
            string candidate = ready == pending && pending.Status == TaskStatus.RanToCompletion ? pending.Result : null;
            completed(candidate ?? original, null);
        }

        private void OnRecognized(object sender, SpeechRecognizedEventArgs args)
        {
            if (segment != null)
            {
                preview?.Reset();
                // 直接使用停顿后确认的原文，口令分类不受目标提示和候选改写影响。
                segment(FinalText(args.Result));
                return;
            }
            string text = FinalText(args.Result).Trim();
            if (text.Length == 0)
                return;

            bool first = transcript.Length == 0;
            if (NeedsSpace(text))
                transcript.Append(' ');
            transcript.Append(text);
            if (partial != null)
                Publish(transcript.ToString());
            if (context == null || skipReview)
                return;
            if (first)
                review = context.Review(args.Result, text, engine.RecognizerInfo.Id);
            else
                skipReview = true;
        }

        private void OnHypothesized(object sender, SpeechHypothesizedEventArgs args)
        {
            if (preview != null)
            {
                if (!cancelled && !recognitionEnded)
                    preview.Publish(SpokenText(args.Result).Trim());
                return;
            }
            string text = SpokenText(args.Result).Trim();
            Publish(transcript.ToString() + (NeedsSpace(text) ? " " : string.Empty) + text);
        }

        private void OnRejected(object sender, SpeechRecognitionRejectedEventArgs args)
        {
            evidence?.Reject();
            skipReview = true;
            preview?.Reset();
            if (partial != null)
                Publish(transcript.ToString());
        }

        private void Publish(string text)
        {
            if (text == lastPreview)
                return;
            lastPreview = text;
            partial(text);
        }

        private string FinalText(RecognitionResult result)
        {
            if (evidence == null)
                return ChooseText(result);
            string text = SpokenText(result);
            evidence.Record(text, result.Confidence, () => Alternatives(result));
            return text;
        }

        private string ChooseText(RecognitionResult result)
        {
            string text = SpokenText(result);
            if (hints.Length == 0 || context != null && SapiCommands.Blocks(text))
                return text;
            return PreferHint(text, result.Confidence, hints, () => Alternatives(result));
        }

        private static IEnumerable<(string Text, float Confidence)> Alternatives(RecognitionResult result)
        {
            foreach (RecognizedPhrase alternate in result.Alternates)
                yield return (SpokenText(alternate), alternate.Confidence);
        }

        internal static string PreferHint(string text, float confidence, string[] hints,
            Func<IEnumerable<(string Text, float Confidence)>> alternatives)
        {
            const float PreferredConfidenceMargin = 0.10f;
            int preference = HintPreference(text, hints);
            if (preference == 2)
                return text;

            try
            {
                foreach (var alternate in alternatives())
                {
                    if (alternate.Confidence < confidence - PreferredConfidenceMargin)
                        continue;
                    int score = HintPreference(alternate.Text, hints);
                    if (score == 2)
                        return alternate.Text;
                    if (score <= preference)
                        continue;
                    text = alternate.Text;
                    preference = score;
                }
            }
            catch (Exception error) when (IsSpeechUnavailable(error) || error is InvalidOperationException) { }
            return text;
        }

        private static int HintPreference(string text, string[] hints)
        {
            string key = HintKey(text);
            if (hints.Contains(key, StringComparer.OrdinalIgnoreCase))
                return 2;
            foreach (string hint in hints)
            {
                if (hint.Length < 2)
                    continue;
                int start = key.IndexOf(hint, StringComparison.OrdinalIgnoreCase);
                while (start >= 0)
                {
                    int end = start + hint.Length;
                    if ((start == 0 || IsCjk(hint[0]) || !char.IsLetterOrDigit(key[start - 1]))
                        && (end == key.Length || IsCjk(hint[hint.Length - 1]) || !char.IsLetterOrDigit(key[end])))
                        return 1;
                    start = key.IndexOf(hint, start + 1, StringComparison.OrdinalIgnoreCase);
                }
            }
            return 0;
        }

        private static string SpokenText(RecognizedPhrase phrase)
        {
            // The dictation grammar may format spoken commands such as "tab" into control characters.
            if (phrase.Text.IndexOfAny(DictationFormatting) < 0 || phrase.Words.Count == 0)
                return phrase.Text;
            var text = new StringBuilder();
            foreach (RecognizedWordUnit word in phrase.Words)
            {
                if (word.Text.Length == 0)
                    continue;
                if (NeedsSpace(text, word.Text))
                    text.Append(' ');
                text.Append(word.Text);
            }
            return text.Length == 0 ? phrase.Text : text.ToString();
        }

        private bool NeedsSpace(string next) => NeedsSpace(transcript, next);

        private static bool NeedsSpace(StringBuilder text, string next)
        {
            return text.Length != 0 && next.Length != 0 && !(IsCjk(text[text.Length - 1]) && IsCjk(next[0]));
        }

        private static bool IsCjk(char value)
        {
            return (value >= '\u3000' && value <= '\u30ff') || (value >= '\u3400' && value <= '\u9fff')
                || (value >= '\uac00' && value <= '\ud7af') || (value >= '\uf900' && value <= '\ufaff')
                || (value >= '\uff00' && value <= '\uffef');
        }

        public void Finish()
        {
            if (holdInput != null)
                holdInput.Finish();
            else if (!recognitionEnded)
                engine.RecognizeAsyncStop();
        }

        public void Cancel()
        {
            cancelled = true;
            if (holdInput != null)
            {
                holdInput.TapPcm = false;
                holdInput.Abort();
            }
            if (!recognitionEnded)
                engine.RecognizeAsyncCancel();
        }

        public Task StopContinuousAsync()
        {
            Cancel();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            cancelled = true;
            if (hasLevelHandler)
            {
                try
                {
                    engine.AudioLevelUpdated -= OnLevel;
                }
                catch (Exception) { }
            }
            engine.RecognizeCompleted -= OnCompleted;
            engine.SpeechRecognized -= OnRecognized;
            engine.SpeechHypothesized -= OnHypothesized;
            engine.SpeechRecognitionRejected -= OnRejected;
            try
            {
                if (holdInput != null)
                {
                    holdInput.TapPcm = false;
                    holdInput.Abort();
                }
                engine.Dispose();
            }
            finally { holdInput?.Dispose(); }
        }
    }

    internal abstract class HoldAudioInput : Stream
    {
        internal InputMeter Meter
        {
            get; set;
        }
        internal const int SampleRate = 16000;
        internal const int BytesPerSecond = SampleRate * 2;
        internal const int TrailingSilenceBytes = BytesPerSecond;
        private long position;
        internal volatile bool TapPcm;
        private bool hasLowByte;
        private byte lowByte;
        private byte[] splitSample;

        // Only synthesis at the end of a buffer may be omitted by a streaming decoder.
        // Device samples, including quiet or silent ones, are always delivered in full.
        internal int PaddingInLastRead
        {
            get; private set;
        }
        protected void MarkPadding(int bytes)
        {
            PaddingInLastRead = bytes;
        }

        internal abstract void Start();
        internal abstract void Finish();
        internal abstract void Abort();
        protected abstract int ReadAudio(byte[] buffer, int offset, int count);
        protected virtual bool TapsDuringRead => false;

        // The stream has one reader. Keep whole PCM16 frames even if a read
        // boundary falls between the two bytes of a sample.
        protected void TapCapturedPcm(byte[] buffer, int offset, int bytes)
        {
            if (!TapPcm || bytes == 0)
                return;
            var notify = Meter?.Pcm;
            if (notify == null && !hasLowByte && (bytes & 1) == 0)
                return;
            if (hasLowByte)
            {
                if (notify != null)
                {
                    if (splitSample == null)
                        splitSample = new byte[2];
                    splitSample[0] = lowByte;
                    splitSample[1] = buffer[offset];
                    NotifyPcm(notify, splitSample, 0, 2);
                }
                offset++;
                bytes--;
            }
            hasLowByte = (bytes & 1) != 0;
            if (hasLowByte)
                lowByte = buffer[offset + bytes - 1];
            int wholeBytes = bytes & ~1;
            if (notify != null && wholeBytes > 0 && TapPcm)
                NotifyPcm(notify, buffer, offset, wholeBytes);
        }

        private static void NotifyPcm(Action<byte[], int, int> notify, byte[] buffer, int offset, int bytes)
        {
            try { notify(buffer, offset, bytes); }
            catch (Exception) { }
        }

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        // System.Speech reads Length when attaching PCM. A short read marks the actual end.
        public override long Length => int.MaxValue;
        public override long Position
        {
            get => Interlocked.Read(ref position); set => Seek(value, SeekOrigin.Begin);
        }
        public sealed override int Read(byte[] buffer, int offset, int count)
        {
            PaddingInLastRead = 0;
            int read = ReadAudio(buffer, offset, count);
            int captured = read - PaddingInLastRead;
            if (captured > 0)
            {
                Meter?.Sample(buffer, offset, captured);
                if (TapPcm && !TapsDuringRead)
                    TapCapturedPcm(buffer, offset, captured);
            }
            Interlocked.Add(ref position, read);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long current = Position;
            // SAPI seeks to offset zero at activation and queries the current offset without moving it.
            if ((origin == SeekOrigin.Begin && offset == current) || (origin == SeekOrigin.Current && offset == 0))
                return current;
            throw new NotSupportedException();
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush()
        {
        }
    }

    private sealed class MicrophoneInput : HoldAudioInput
    {
        private const int BufferBytes = BytesPerSecond * 30 / 1000;
        private const int BufferCount = 12;
        private const int HeaderDone = 1;
        private const int HeaderInQueue = 0x10;
        private const uint CallbackEvent = 0x50000;
        private const uint WaveMapper = uint.MaxValue;
        private static readonly int HeaderSize = Marshal.SizeOf<WaveHeader>();
        private static readonly int RecordedOffset = Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Recorded)).ToInt32();
        private static readonly int FlagsOffset = Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags)).ToInt32();

        private readonly object audioGate = new object();
        private readonly AutoResetEvent ready = new AutoResetEvent(false);
        private readonly IntPtr[] headers = new IntPtr[BufferCount];
        private IntPtr device;
        private int prepared;
        private int next;
        private int copied;
        private int remainingBuffers;
        private int silenceBytes;
        private bool sealedInput;
        private bool aborted;

        internal MicrophoneInput()
        {
            try
            {
                var format = new WaveFormat
                {
                    Tag = 1,
                    Channels = 1,
                    Samples = SampleRate,
                    Bytes = BytesPerSecond,
                    Alignment = 2,
                    Bits = 16
                };
                Check(waveInOpen(out device, WaveMapper, ref format, ready.SafeWaitHandle.DangerousGetHandle(),
                    UIntPtr.Zero, CallbackEvent));
                for (int i = 0; i < headers.Length; i++)
                {
                    IntPtr header = headers[i] = Marshal.AllocHGlobal(HeaderSize + BufferBytes);
                    Marshal.StructureToPtr(new WaveHeader { Data = IntPtr.Add(header, HeaderSize), Length = BufferBytes }, header, false);
                    Check(waveInPrepareHeader(device, header, HeaderSize));
                    prepared++;
                    Check(waveInAddBuffer(device, header, HeaderSize));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal override void Start() => Check(waveInStart(device));

        internal override void Finish()
        {
            lock (audioGate)
            {
                if (sealedInput || aborted)
                    return;
                // Reset returns all queued headers, including the partial buffer at release.
                Check(waveInReset(device));
                sealedInput = true;
                remainingBuffers = headers.Length;
                silenceBytes = TrailingSilenceBytes;
                ready.Set();
            }
        }

        internal override void Abort()
        {
            lock (audioGate)
            {
                if (aborted)
                    return;
                aborted = true;
                if (device != IntPtr.Zero && !sealedInput)
                    waveInReset(device);
                ready.Set();
            }
        }

        protected override bool TapsDuringRead => true;

        protected override int ReadAudio(byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int captured = -1;
                lock (audioGate)
                {
                    if (aborted)
                        return 0;
                    if (sealedInput && remainingBuffers == 0)
                    {
                        int silence = Math.Min(count - total, silenceBytes);
                        Array.Clear(buffer, offset + total, silence);
                        MarkPadding(silence);
                        silenceBytes -= silence;
                        return total + silence;
                    }

                    IntPtr header = headers[next];
                    if ((Marshal.ReadInt32(header, FlagsOffset) & (HeaderDone | HeaderInQueue)) == HeaderDone)
                    {
                        int recorded = Marshal.ReadInt32(header, RecordedOffset);
                        captured = Math.Min(count - total, recorded - copied);
                        Marshal.Copy(IntPtr.Add(header, HeaderSize + copied), buffer, offset + total, captured);
                        copied += captured;
                        if (copied == recorded)
                        {
                            if (sealedInput)
                                remainingBuffers--;
                            else
                                Check(waveInAddBuffer(device, header, HeaderSize));
                            next = (next + 1) % headers.Length;
                            copied = 0;
                        }
                    }
                }
                if (captured < 0)
                {
                    // Silence still produces PCM. A disconnected or suspended
                    // driver may instead strand the reader without a callback.
                    if (!ready.WaitOne(4500))
                    {
                        lock (audioGate)
                            if (!aborted && !sealedInput && device != IntPtr.Zero &&
                                (Marshal.ReadInt32(headers[next], FlagsOffset) & HeaderDone) == 0)
                            {
                                TraceBook.Mark(TraceEvent.DeviceStall);
                                throw new IOException("音频输入已中断。");
                            }
                    }
                    continue;
                }
                TapCapturedPcm(buffer, offset + total, captured);
                total += captured;
            }
            return total;
        }

        protected override void Dispose(bool disposing)
        {
            if (!disposing)
                return;
            Abort();
            for (int i = 0; i < headers.Length; i++)
            {
                IntPtr header = headers[i];
                if (header == IntPtr.Zero)
                    continue;
                if (i >= prepared || waveInUnprepareHeader(device, header, HeaderSize) == 0)
                    Marshal.FreeHGlobal(header);
                headers[i] = IntPtr.Zero;
            }
            if (device != IntPtr.Zero && waveInClose(device) != 0)
                ready.SafeWaitHandle.SetHandleAsInvalid(); // The driver may still signal it after a failed close.
            device = IntPtr.Zero;
            ready.Dispose();
            base.Dispose(disposing);
        }

        private static void Check(uint result)
        {
            if (result == 0)
                return;
            const int AudioDeviceBusy = unchecked((int)0x80045006);
            throw new COMException("WinMM audio input error " + result, result == 4 ? AudioDeviceBusy : unchecked((int)0x80004005));
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WaveFormat
        {
            internal ushort Tag, Channels;
            internal int Samples, Bytes;
            internal ushort Alignment, Bits, Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            internal IntPtr Data;
            internal int Length, Recorded;
            internal UIntPtr User;
            internal int Flags, Loops;
            internal IntPtr Next;
            internal UIntPtr Reserved;
        }

        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInOpen(out IntPtr device, uint deviceId, ref WaveFormat format,
            IntPtr callback, UIntPtr instance, uint flags);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInAddBuffer(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInStart(IntPtr device);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInReset(IntPtr device);
        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint waveInClose(IntPtr device);
    }
}

// Kept with PilotVoice so core-only builds use the same bounded, local review.
internal sealed class SapiCommands
{
    internal const int MaxControls = 20;
    private const string ContextPrefix = "\u001fSAPI1|";
    private const string Numerals = "零一二三四五六七八九十";
    private const string Lead = @"\A\s*(?:请\s*(?:先\s*)?|先\s*)?";
    private const string GrammarName = "WindowCommands";
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private static readonly Regex Label = new Regex(@"\A[\u3400-\u9fff]{1,24}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Fill = new Regex(Lead + @"把(?<name>[\u3400-\u9fff]{1,24}?)(?<verb>[填田甜恬添天][成城程橙诚乘塍])\s*(?=\S)", RegexOptions.CultureInvariant);
    private static readonly Regex Field = new Regex(Lead + @"在第(?<n>[一二两三四五六七八九十]|10|[1-9])个输入(?<word>[框矿况旷眶邝])\s*(?:输入|填写)\s*(?=\S)", RegexOptions.CultureInvariant);
    private static readonly Regex Unsafe = new Regex(
        @"[不别勿莫没未否?？""「」“”]|收入|如果|除非|假[如使设]|要是|万一|否则|但是|或者|取消|停止|忽略|算了|跳过|随便|拒绝|" +
        @"怎么|为何|为什么|如何|什么是|念一下|读一下|几个字|(?:吗|呢|吧)[。！!\s]*\z|" +
        @"校验|验证|密[码马]|口[令另岭]|令牌|助记词|凭据|银行卡|身份证|\b(?:pin|otp|passcode|secret|password|not|unless|cancel)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HanGap = new Regex(@"(?<=[\u3400-\u9fff]) +(?=[\u3400-\u9fff])", RegexOptions.CultureInvariant);
    private static readonly Regex Separator = new Regex(@"然后|接着|随后|接下来|再(?=\s*[点按单切选等核])|[，,。；;]", RegexOptions.CultureInvariant);
    private static readonly string[] Operations = { "set", "press", "toggle", "select" };
    private static int replaying;
    private readonly View snapshot = new View();

    private SapiCommands(IEnumerable<Item> items) => snapshot.items.AddRange(items);

    /// <summary>Supplies ordinary phrase hints and typed control hints for a read window snapshot.</summary>
    internal static string[] Hints(IEnumerable<Item> controls)
    {
        if (controls == null)
            return Array.Empty<string>();
        var supplied = controls.Take(Desktop.MaxItems).Where(item => item != null).ToArray();
        var items = supplied.Where(item => item.id > 0 && item.id <= Desktop.MaxItems)
            .Select(item => new { Item = item, Name = BindingName(item.name) }).ToArray();
        var typed = items.Where(row => Operations.Contains(row.Item.op) &&
            Label.IsMatch(row.Name) && !Blocks(row.Name) && !Runbook.IsRisk(row.Item.nativeName) &&
            items.Count(other => other.Item.id == row.Item.id || Operations.Contains(other.Item.op) && other.Name == row.Name) == 1)
            .Take(MaxControls)
            .Select(row => ContextPrefix + row.Item.op + "|" + row.Item.id.ToString(CultureInfo.InvariantCulture) + "|" + row.Name);
        var phrases = supplied.Where(item => !string.IsNullOrEmpty(item.op) && !string.IsNullOrWhiteSpace(item.name) &&
                item.name.Length <= 32 && !Runbook.IsRisk(item.name) && !Runbook.IsRisk(item.nativeName))
            .SelectMany(item => new[] { item.name, item.op == "set" ? "在" + item.name + "输入" : Verb(item.op) + item.name })
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(58);
        return typed.Concat(phrases).ToArray();
    }

    internal static bool IsContextHint(string hint) => hint != null && hint.StartsWith(ContextPrefix, StringComparison.Ordinal);

    internal static SapiCommands FromHints(IEnumerable<string> hints)
    {
        var controls = new List<Item>();
        foreach (string hint in hints.Take(MaxControls))
        {
            if (!IsContextHint(hint) || hint.Length > 64)
                continue;
            var parts = hint.Substring(ContextPrefix.Length).Split('|');
            if (parts.Length == 3 && Operations.Contains(parts[0]) &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0 && id <= Desktop.MaxItems &&
                Label.IsMatch(parts[2]) && !Blocks(parts[2]))
                controls.Add(new Item { id = id, op = parts[0], name = parts[2] });
        }
        var unique = controls.Where(item => controls.Count(other => other.name == item.name || other.id == item.id) == 1).ToArray();
        return unique.Any(item => item.op == "set") ? new SapiCommands(unique) : null;
    }

    private static string BindingName(string name)
    {
        if (name == null)
            return "";
        int suffix = name.IndexOf(" [", StringComparison.Ordinal);
        return suffix < 0 ? name : name.Substring(0, suffix);
    }

    private static string Verb(string op) => op == "toggle" ? "切换" : op == "select" ? "选择" : "点击";

    internal static bool Blocks(string text)
    {
        string words = HanGap.Replace(text, "");
        return Unsafe.IsMatch(words) || Runbook.IsRisk(words);
    }

    // Permit changes only in a known field's command prefix. A second hypothesis must independently
    // match every other character. Keep the open recognizer's casing, formatting and literal payload.
    internal string Correction(string original)
    {
        if (original.Length == 0 || original.Length > 240 || Blocks(original))
            return null;
        Match field = Field.Match(original);
        Match fill = Fill.Match(original);
        Group edit;
        string replacement;
        if (field.Success)
        {
            string numeral = field.Groups["n"].Value;
            int id = numeral == "两" ? 2 : int.TryParse(numeral, out int number) ? number : Numerals.IndexOf(numeral, StringComparison.Ordinal);
            if (!snapshot.items.Any(item => item.op == "set" && item.id == id))
                return null;
            edit = field.Groups["word"];
            replacement = "框";
        }
        else
        {
            if (!fill.Success || !snapshot.items.Any(item => item.op == "set" && item.name == fill.Groups["name"].Value))
                return null;
            edit = fill.Groups["verb"];
            replacement = "填成";
        }
        if (edit.Value == replacement || IsBound(original))
            return null;
        string corrected = original.Remove(edit.Index, edit.Length).Insert(edit.Index, replacement);
        return IsBound(corrected) ? corrected : null;
    }

    private bool IsBound(string text)
    {
        if (!Spoken.TryConvert(text, out string script))
            return false;
        var lines = script.Split('\n');
        if (lines.Length > 3 || !lines[0].StartsWith("在 ", StringComparison.Ordinal))
            return false;
        try
        {
            foreach (string line in lines)
            {
                if (line.StartsWith("等待出现 ", StringComparison.Ordinal) || line.StartsWith("核对 ", StringComparison.Ordinal))
                    continue;
                var step = Desktop.Parse(snapshot, line);
                if (line.StartsWith("点击 ", StringComparison.Ordinal) && step.op != "press" ||
                    line.StartsWith("输入 ", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
        catch (Exception) { return false; } // Desktop.Parse reports a missing or ambiguous binding with Exception.
    }

    internal Task<string> Review(RecognitionResult result, string original, string recognizerId)
    {
        string proposal = Correction(original);
        if (proposal == null || Interlocked.CompareExchange(ref replaying, 1, 0) != 0)
            return null;
        bool queued = false;
        try
        {
            if (!SameWords(result.Text, original))
                return null;
            var close = result.Alternates.Where(alt => alt.Confidence >= result.Confidence - .10f)
                .Select(alt => alt.Text).Append(result.Text).Distinct(StringComparer.Ordinal).ToArray();
            if (close.Any(Blocks) || !ValueAgrees(original, close))
                return null;
            RecognizedAudio audio = result.Audio;
            if (audio == null || audio.Duration <= TimeSpan.Zero || audio.Duration > TimeSpan.FromSeconds(8) ||
                audio.Format.AverageBytesPerSecond * audio.Duration.TotalSeconds > 384 * 1024)
                return null;
            var pending = Task.Run(() => Replay(recognizerId, audio, proposal));
            queued = true;
            return pending;
        }
        catch (Exception error) when (OptionalFailure(error)) { return null; }
        finally { if (!queued) Interlocked.Exchange(ref replaying, 0); }
    }

    internal static bool ValueAgrees(string original, string[] evidence)
    {
        string value = FirstValue(original);
        if (value.Length == 0 || evidence.Length == 0)
            return false;
        // A chain can change multiple controls. Require unanimous text for its first operand.
        int agree = evidence.Count(heard => FirstValue(heard) == value);
        return Separator.IsMatch(original.TrimEnd('。')) ? agree == evidence.Length : agree * 2 > evidence.Length;
    }

    private static string FirstValue(string text)
    {
        Match prefix = Field.Match(text);
        if (!prefix.Success)
            prefix = Fill.Match(text);
        return prefix.Success ? Separator.Split(text.Substring(prefix.Length), 2)[0].Trim() : "";
    }

    private string Replay(string recognizerId, RecognizedAudio audio, string proposal)
    {
        try
        {
            using (var wave = new MemoryStream())
            using (var engine = new SpeechRecognitionEngine(recognizerId))
            {
                audio.WriteToWaveStream(wave);
                wave.Position = 0;
                engine.MaxAlternates = 0;
                engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(1250);
                engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(1500);
                engine.LoadGrammar(new DictationGrammar());
                engine.LoadGrammar(CreateGrammar());
                engine.SetInputToWaveStream(wave);
                var result = engine.Recognize();
                if (result?.Grammar.Name != GrammarName || result.Confidence < .88f || Blocks(result.Text))
                    return null;
                return SameWords(result.Text, proposal) ? proposal : null;
            }
        }
        catch (Exception error) when (OptionalFailure(error)) { return null; }
        finally { Interlocked.Exchange(ref replaying, 0); }
    }

    private static bool SameWords(string left, string right) => CompareText(left) == CompareText(right);
    private static string CompareText(string text) => HanGap.Replace(text.Trim().TrimEnd('。', '！', '!'), "");

    private static bool OptionalFailure(Exception error) => error is InvalidOperationException || error is ArgumentException ||
        error is FormatException || error is COMException || error is IOException || error is NotSupportedException || error is SecurityException;

    internal Grammar CreateGrammar()
    {
        var choices = new SrgsOneOf();
        var fields = Names("set", "输入框");
        choices.Items.Add(new SrgsItem(new SrgsText("把"), new SrgsOneOf(fields), new SrgsText("填成"), SrgsRuleRef.Dictation));
        choices.Items.Add(new SrgsItem(new SrgsText("在"), new SrgsOneOf(fields), new SrgsOneOf("输入", "填写", "收入"), SrgsRuleRef.Dictation));
        AddAction(choices, "press", "按钮", "点击", "点一下", "单击", "按下");
        AddAction(choices, "toggle", "复选框", "切换");
        AddAction(choices, "select", "选项", "选择");
        choices.Items.Add(new SrgsItem(new SrgsOneOf("等待出现", "等到出现", "核对"), SrgsRuleRef.Dictation));

        // Explicit SRGS rules avoid duplicate dictation references when the step repeats.
        var step = new SrgsRule("step", choices);
        var tail = new SrgsItem(new SrgsOneOf("然后", "接着", "随后", "接下来", "再"), new SrgsRuleRef(step));
        tail.SetRepeat(0, 2);
        var lead = new SrgsItem(new SrgsOneOf("请", "请先", "先"));
        lead.SetRepeat(0, 1);
        var root = new SrgsRule("command", lead, new SrgsRuleRef(step), tail) { Scope = SrgsRuleScope.Public };
        var document = new SrgsDocument(root) { Culture = Chinese };
        document.Rules.Add(step);
        return new Grammar(document) { Name = GrammarName, Weight = 1 };
    }

    private void AddAction(SrgsOneOf choices, string op, string kind, params string[] verbs)
    {
        string[] names = Names(op, kind);
        if (names.Length != 0)
            choices.Items.Add(new SrgsItem(new SrgsOneOf(verbs), new SrgsOneOf(names)));
    }

    private string[] Names(string op, string kind) => snapshot.items.Where(item => item.op == op)
        .SelectMany(item => item.id < Numerals.Length ? new[] { item.name, "第" + Numerals[item.id] + "个" + kind } : new[] { item.name })
        .Distinct(StringComparer.Ordinal).ToArray();
}
