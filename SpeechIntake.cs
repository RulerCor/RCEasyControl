using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal static class SpeechPriority
{
    // Exact controls stay local. Do not interpret "输入停止" or "停车场" as a stop.
    internal static string Control(string words)
    {
        if (string.IsNullOrWhiteSpace(words) || words.Length > 80) return "";
        string command = words.Trim().TrimEnd('。', '！', '!', '.', '，', ',', '？', '?').Trim().ToLowerInvariant();
        foreach (var prefix in new[] { "麻烦你", "麻烦", "请你", "请", "please " })
            if (command.StartsWith(prefix, StringComparison.Ordinal)) { command = command.Substring(prefix.Length).TrimStart(); break; }
        if (command.Any(c => c >= 0x3400 && c <= 0x9fff))
            command = command.Replace(" ", "").Replace("　", "");
        switch (command)
        {
            case "结束对话": case "关闭麦克风": case "停止收音": case "停止聆听":
            case "stop listening": case "end session": return "end";
            case "静音": case "暂停收音": case "mute": return "mute";
            case "停": case "停止": case "停一下": case "别动": case "先停": case "先停一下":
            case "停下": case "停下来": case "取消操作": case "取消": case "暂停": case "先别动":
            case "等一下": case "等等": case "不要了": case "算了": case "别做了": case "停停":
            case "停停停": case "stop": case "stop now": case "cancel": case "hold on": return "stop";
            default: return "";
        }
    }

    static Regex Pattern(string value) => new Regex(value,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
    const string ChangeValue = @"(?:改成|改为|换成)";
    static readonly Regex ValueChange = Pattern(ChangeValue);
    static readonly Regex Correction = Pattern(
        @"(?:^|[，,。!！\s])(?:不是|不对|说错了|我说错了|先别|先不要|我的意思是|停[，,。！!\s]|等等[，,。\s]|不要再|纠正一下)|" +
        @"(?:改口|别点|别按|不要点|不要按|不要发|别发|不要改|别改|先不做|算了[，,。])|" +
        @"\b(?:no[ ,]|actually\b|i meant\b|scratch that\b|stop[ ,]|don't\b|instead\b)");
    const string NamedWindow = @"(?<name>[^，。！？!?；;\r\n]{1,70}?)";
    const string Inside = @"(?:里面|里边|里|中|内)";
    static readonly Regex FieldEdit = Pattern(
        @"\A\s*(?:(?:另外(?:再)?|还有(?:再)?|顺便(?:再)?|同时(?:再)?|请(?:你)?|帮我|麻烦(?:你)?|再)[，,：:\s]*){0,5}" +
        @"(?:(?:在|到|用)\s*" + NamedWindow + @"(?:" + Inside + @"\s*(?:[，,]|把|将)|" +
        @"(?<=窗口)" + Inside + @"?\s*[,，]?\s*(?:把|将)?)|(?:把|将)\s*" + NamedWindow +
        @"(?<=窗口)" + Inside + @"?的)\s*[^，。！？!?；;\s][^，。！？!?；;\r\n]{0,59}?" +
        ChangeValue + @"\s*[^，。！？!?；;\s]");

    internal static bool ExplicitCorrection(string words)
    {
        if (string.IsNullOrEmpty(words)) return false;
        try { return Correction.IsMatch(words); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    internal static bool Redirect(string words)
    {
        if (string.IsNullOrEmpty(words)) return false;
        try { return ExplicitCorrection(words) || ValueChange.IsMatch(words); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    // The speech intake has no window identity and treats value changes as
    // possible corrections. Dispatch can distinguish an independently named window.
    internal static string FieldEditWindow(string words)
    {
        if (string.IsNullOrWhiteSpace(words) || words.Length > 8000 || ExplicitCorrection(words)) return "";
        try { return FieldEdit.Match(words).Groups["name"].Value.Trim(); }
        catch (RegexMatchTimeoutException) { return ""; }
    }

    static string Digits(string text) => new string(text.Where(char.IsDigit).ToArray());

    internal static SpeechDecision Align(string local, SpeechDecision heard)
    {
        if (heard == null || heard == SpeechDecision.Withdrawn || string.IsNullOrWhiteSpace(local)) return heard;
        if (Control(local).Length != 0) return new SpeechDecision(local, new ListeningIntent(Control(local)));
        var op = heard.Intent.Kind;
        if (op == "stop" || op == "mute" || op == "end") return heard;
        if (ExplicitCorrection(local) && !ExplicitCorrection(heard.Words) ||
            Redirect(local) && !Redirect(heard.Words)) return null;
        if (op != "act" && op != "follow" && op != "feature") return heard;
        // A real disagreement about a named app is different from a spacing
        // or language variant. Neither stream gets to silently change targets.
        var localApp = FieldEditWindow(local);
        if (localApp.Length == 0) localApp = AppRequest.ExplicitName(local);
        var liveApp = FieldEditWindow(heard.Words);
        if (liveApp.Length == 0) liveApp = AppRequest.ExplicitName(heard.Words);
        if (localApp.Length != 0 && liveApp.Length != 0 &&
            !TargetResolver.SameApplication(localApp,liveApp))
            return new SpeechDecision(local, new ListeningIntent("ask", "两次听到的应用名不同，请再说一次应用名。", recognitionConflict: true));
        var a = Digits(local);
        var b = Digits(heard.Words);
        if (a.Length != 0 && b.Length != 0 && a != b)
            return new SpeechDecision(local, new ListeningIntent("ask", "两次听到的数字不同，请再说一遍完整要求。", recognitionConflict: true));
        // Keep a local negative or read-only instruction out of the execution path.
        foreach (var word in new[] { "不要", "别", "不许", "不用", "只看", "只读", "不能", "do not", "don't", "never " })
            if (local.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 &&
                heard.Words.IndexOf(word, StringComparison.OrdinalIgnoreCase) < 0) return null;
        return heard;
    }
}

internal sealed class SpokenPhrase
{
    internal readonly int Id;
    internal readonly string Local;
    internal readonly SpeechDecision Live;
    internal readonly bool Declined;
    internal SpokenPhrase(int id, string local, SpeechDecision live, bool declined)
    {
        Id = id;
        Local = local;
        Live = live;
        Declined = declined;
    }
}

internal enum SpeechAudioState { Local, Connecting, Ready, Sending, Fallback }
internal enum VoiceProgress { Idle, Signal, Receiving, Transcribing, Interpreting }

// The same 16 kHz microphone feeds local recognition and this short rolling
// buffer. Speech onset can close the dispatch gate from the capture thread.
// Only Poll (on the owner dispatcher) can publish a finished non-local turn.
internal sealed class SpeechIntake : IDisposable
{
    internal const int FrameBytes = 640; // 20 ms at 16 kHz, signed mono.
    const int HistoryFrames = 11;
    const int SilenceFrames = 27;
    const int MaxTurnFrames = 3500;
    // The enhanced decoder can wait 2.8 seconds of trailing silence before producing its final.
    const int LocalFinalWaitMs = 3900;
    readonly object gate = new object();
    readonly byte[][] history = Enumerable.Range(0, HistoryFrames).Select(_ => new byte[FrameBytes]).ToArray();
    readonly byte[] frame = new byte[FrameBytes];
    readonly byte[] boosted = new byte[FrameBytes];
    readonly Func<long> now;
    readonly Func<Func<CancellationToken, Task>, Action<string>, ISpeechTurn> open;
    readonly Func<int, CancellationToken, Task> announce;
    readonly Action<int> pause;
    readonly Action<int, string> preview;
    readonly Action<SpokenPhrase> dispatch;
    readonly Action<bool> local;
    readonly Func<bool> permitted;
    int offset, count, start, loud, soft, weak, quiet, span, epoch;
    long lastVoice, recognizedAt, sealedAt, startedAt;
    bool closed, active, submitted, cloudUnavailable, requireOnset, hadPcm, audioSent;
    string prior = "", final = "", lastPartial = "";
    ISpeechTurn connection;
    int connectionNumber;
    double floor = 45, weakFloor = 8;
    bool pcmOnset, boostAudio;
    internal int Epoch { get { lock (gate) return epoch; } }
    internal bool Active { get { lock (gate) return active; } }
    internal VoiceProgress Progress
    {
        get
        {
            lock (gate)
            {
                if (!active) return VoiceProgress.Idle;
                return submitted || now() - lastVoice >= 360 ? VoiceProgress.Transcribing : VoiceProgress.Receiving;
            }
        }
    }
    internal bool LocalOnly { get { lock (gate) return open == null || cloudUnavailable; } }
    internal SpeechAudioState AudioState(out int utterance)
    {
        lock (gate)
        {
            utterance = active ? epoch : 0;
            if (open == null) return SpeechAudioState.Local;
            if (cloudUnavailable) return SpeechAudioState.Fallback;
            return connection?.Ready == true ? SpeechAudioState.Ready : SpeechAudioState.Connecting;
        }
    }
    string Transcript => final.Length == 0 || prior.Length == 0 ? final : prior + " " + final;

    internal SpeechIntake(Func<Func<CancellationToken, Task>, Action<string>, ISpeechTurn> open,
        Func<int, CancellationToken, Task> announce, Action<int> pause, Action<int,string> preview,
        Action<SpokenPhrase> dispatch, Action<bool> local, Func<bool> permitted, Func<long> clock = null)
    {
        this.open = open;
        this.announce = announce;
        this.pause = pause;
        this.preview = preview;
        this.dispatch = dispatch;
        this.local = local;
        this.permitted = permitted;
        now = clock ?? (() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);
    }

    internal void Warm()
    {
        lock (gate) Prepare();
    }

    void Prepare()
    {
        if (closed || connection != null || cloudUnavailable || open == null || !permitted()) return;
        int serial = ++connectionNumber;
        try
        {
            connection = open(token =>
            {
                int owner;
                lock (gate)
                {
                    if (closed || !active || serial != connectionNumber || !permitted()) throw new OperationCanceledException();
                    owner = epoch;
                }
                return announce(owner, token);
            }, words =>
            {
                lock (gate)
                    if (!closed && active && !submitted && serial == connectionNumber && permitted() && words?.Length > 0)
                        preview(epoch, words);
            });
            if (connection == null) Down();
        }
        catch { Down(); }
    }

    void ClearConnection()
    {
        ++connectionNumber;
        var previous = connection;
        connection = null;
        previous?.Dispose();
    }

    void Down()
    {
        ClearConnection();
        if (!cloudUnavailable && open != null)
        {
            cloudUnavailable = true;
            local(true);
        }
    }

    void ClearHistory()
    {
        foreach (var data in history) Array.Clear(data, 0, data.Length);
        count = start = 0;
    }

    void Add(byte[] data)
    {
        if (connection == null || submitted) return;
        if (boostAudio)
        {
            // Lift quiet speech for the realtime recognizer without changing the meter or clipping a louder frame.
            int peak = 0;
            for (int p = 0; p < data.Length; p += 2)
                peak = Math.Max(peak, Math.Abs((int)(short)(data[p] | data[p + 1] << 8)));
            int gain = Math.Max(1, Math.Min(12, 28000 / Math.Max(1, peak)));
            if (gain > 1)
            {
                for (int p = 0; p < data.Length; p += 2)
                {
                    int sample = (short)(data[p] | data[p + 1] << 8) * gain;
                    boosted[p] = (byte)sample;
                    boosted[p + 1] = (byte)(sample >> 8);
                }
                data = boosted;
            }
        }
        if (!connection.Feed(data)) Down();
        else audioSent = true;
    }

    void Begin(int source = 3)
    {
        if (active || closed || !permitted()) return;
        active = true;
        requireOnset = false;
        startedAt = lastVoice = now();
        quiet = span = 0;
        pcmOnset = source != 3;
        boostAudio = source == 2;
        TraceBook.Mark(TraceEvent.SpeechOnset, source);
        pause(++epoch);
        Prepare();
        for (int i = 0; i < count; i++) Add(history[(start - count + i + HistoryFrames) % HistoryFrames]);
        ClearHistory();
    }

    internal void Samples(byte[] buffer, int first, int length)
    {
        lock (gate)
        {
            if (closed || !permitted()) return;
            hadPcm = true;
            while (length > 0)
            {
                int n = Math.Min(FrameBytes - offset, length);
                Buffer.BlockCopy(buffer, first, frame, offset, n);
                length -= n;
                first += n;
                offset += n;
                if (offset != FrameBytes) continue;
                offset = 0;
                ObserveFrame();
            }
        }
    }
    void ObserveFrame()
    {
        long sum = 0, dc = 0, changes = 0;
        int previousSample = (short)(frame[0] | frame[1] << 8);
        for (int p = 0; p < frame.Length; p += 2)
        {
            int sample = (short)(frame[p] | frame[p + 1] << 8);
            int change = sample - previousSample;
            changes += (long)change * change;
            sum += (long)sample * sample;
            dc += sample;
            previousSample = sample;
        }
        const double samples = FrameBytes / 2.0;
        double mean = dc / samples, power = sum / samples;
        double rms = Math.Sqrt(power);
        bool following = active && !submitted;
        double ratio = following ? 2.2 : 3.1;
        bool voiced = rms >= Math.Max(following ? 205 : 360, floor * ratio);
        // A quiet microphone still carries alternating speech energy. Require
        // sustained evidence at this lower threshold and exclude DC offsets.
        double softThreshold = Math.Max(following ? 120 : 160, floor * ratio);
        double acPower = Math.Max(0, power - mean * mean);
        bool softVoice = acPower >= softThreshold * softThreshold;
        // Weak input must rise above the room's noise floor. The sample-to-sample energy check
        // rejects DC and low-frequency hum, and the longer onset gate rejects isolated spikes.
        double weakThreshold = following && boostAudio ? Math.Max(12, weakFloor * 1.9) : Math.Max(20, weakFloor * 3.1);
        bool speechBand = changes > acPower * samples * .004;
        bool weakVoice = speechBand && acPower >= weakThreshold * weakThreshold;
        if (!voiced && !softVoice && !following)
        {
            floor = Math.Min(420, .96 * floor + .04 * rms);
            if (!weakVoice) weakFloor = .96 * weakFloor + .04 * (speechBand ? Math.Sqrt(acPower) : 0);
        }
        loud = voiced ? Math.Min(loud + 1, 3) : 0;
        soft = softVoice ? Math.Min(soft + 1, 4) : 0;
        weak = weakVoice ? Math.Min(weak + 1, 6) : 0;
        if (!active || submitted)
        {
            Buffer.BlockCopy(frame, 0, history[start], 0, FrameBytes);
            start = (start + 1) % HistoryFrames;
            count = Math.Min(HistoryFrames, count + 1);
            if (loud < 2 && soft < 4 && weak < 6) return;
            int onset = loud >= 2 || soft >= 4 ? 1 : 2;
            if (submitted)
            {
                // Keep the earlier segment only as pending local context. The
                // cloud proposal for that segment loses its right to dispatch.
                string previous = Transcript;
                Reset(false);
                prior = previous;
            }
            Begin(onset);
            return;
        }
        span++;
        if (voiced || softVoice || (boostAudio && weakVoice))
        {
            pcmOnset = true;
            lastVoice = now();
            quiet = 0;
        }
        else quiet++;
        // Do not forward an unbounded tail if recognition stalls.
        if (quiet <= SilenceFrames + 3 && span <= MaxTurnFrames) Add(frame);
    }

    internal void Hypothesis(string words)
    {
        lock (gate)
        {
            if (closed || !permitted() || submitted || requireOnset) return;
            if (string.IsNullOrWhiteSpace(words)) { lastPartial = ""; return; }
            if (words == lastPartial) return;
            Begin();
            lastPartial = words;
            if (words.Length <= 320) preview(epoch, words);
        }
    }

    internal void Recognized(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return;
        string control = SpeechPriority.Control(segment);
        lock (gate)
        {
            if (closed || !permitted()) return;
            if (control.Length > 0)
            {
                // A local stop beats any pending response, including one waiting
                // on UI dispatch. Never submit the local control word for intent.
                if (!active) pause(++epoch);
                var stop = new SpokenPhrase(epoch, segment, null, false);
                Reset(true);
                dispatch(stop);
                return;
            }
            if (requireOnset) return;
            Begin();
            string words = segment.Trim();
            if (submitted && final.Length != 0)
            {
                if (words == final || !SpeechPriority.Redirect(words)) return;
                // Local recognition can detect a correction below the PCM onset threshold.
                // The sealed audio cannot contain it. Keep collecting local text in a fresh epoch.
                prior = Transcript;
                ClearConnection();
                submitted = audioSent = false;
                quiet = span = 0;
                startedAt = lastVoice = now();
                final = lastPartial = "";
                pause(++epoch);
                local(false);
            }
            final = final.Length == 0 ? words : final + " " + words;
            recognizedAt = now();
            if (Transcript.Length > 1600) { Finish(null, true); return; }
            // A recognizer with no raw stream (offline fixtures and legacy
            // adapters) can only deliver local text. Never infer an audio turn.
            if (!hadPcm) Finish(null, false);
        }
    }

    // Called regularly while the bar is visible. The local recognizer keeps
    // running throughout, including during setup and provider timeouts.
    internal void Poll()
    {
        lock (gate)
        {
            if (closed || !permitted()) return;
            long current = now();
            if (!submitted && connection != null && connection.Completion.IsCompleted) Down();
            if (!active)
            {
                Prepare();
                return;
            }
            bool recognized = final.Length > 0;
            if (span > MaxTurnFrames || current - startedAt > 75000)
            {
                Finish(null, true);
                return;
            }
            if (!submitted)
            {
                bool ended = quiet >= SilenceFrames && current - lastVoice >= 480;
                bool finalReady = recognized && current - recognizedAt >= 90 && current - lastVoice >=
                    (connection == null ? 220 : 500);
                if (!ended && !finalReady && !(recognized && span == 0 && current - recognizedAt >= 180))
                {
                    if (current - lastVoice >= (pcmOnset ? LocalFinalWaitMs : 2400)) Finish(null, true);
                    return;
                }
                if (!recognized && current - lastVoice < 670) return;
                if (connection == null || !audioSent)
                {
                    if (recognized || current - lastVoice >= LocalFinalWaitMs) Finish(null, !recognized);
                    return;
                }
                sealedAt = current;
                submitted = true;
                connection.Commit();
            }
            if (connection != null)
            {
                var pending = connection.Completion;
                if (!pending.IsCompleted && current - sealedAt < 5600) return;
                var outcome = pending.Status == TaskStatus.RanToCompletion ? pending.Result : null;
                if (outcome == SpeechDecision.Withdrawn)
                {
                    Finish(null, true);
                    return;
                }
                if (outcome != null)
                {
                    if (!recognized && current - lastVoice < 950) return;
                    // An explicit replacement can compare its words to the new audio only.
                    // Otherwise retain prior local context for the existing guard checks.
                    string comparison = prior.Length != 0 && SpeechPriority.Redirect(final) ? final : Transcript;
                    var matched = SpeechPriority.Align(comparison, outcome);
                    Finish(matched, matched == null && !recognized);
                    return;
                }
                Down();
            }
            if (recognized || current - lastVoice >= LocalFinalWaitMs) Finish(null, !recognized);
        }
    }

    void Finish(SpeechDecision heard, bool declined)
    {
        var result = new SpokenPhrase(epoch, Transcript, heard, declined);
        Reset(true);
        dispatch(result);
    }

    void Reset(bool clear)
    {
        if (active || clear) ClearConnection();
        if (clear)
        {
            Array.Clear(frame, 0, frame.Length);
            Array.Clear(boosted, 0, boosted.Length);
            ClearHistory();
            // Keep byte alignment if a provider split a sample at an odd byte.
            loud = soft = weak = 0;
        }
        requireOnset = clear && hadPcm;
        active = submitted = audioSent = pcmOnset = boostAudio = false;
        prior = final = lastPartial = "";
        quiet = span = 0;
        if (!closed && open != null && !cloudUnavailable) local(false);
    }

    internal void Interrupt()
    {
        lock (gate)
        {
            if (closed) return;
            ++epoch;
            Reset(true);
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            ++epoch;
            Reset(true);
        }
    }
}
