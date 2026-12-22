using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

public enum NarrationSelectionSource
{
    Unknown,
    LocalReadAction,
    Remote,
    Unselected
}

public enum NarrationPrivacy
{
    Unknown,
    ReviewedNonSensitive,
    Sensitive
}

public enum NarrationStage
{
    Preparing = 1,
    Running,
    WaitingForConfirmation,
    Completed,
    Stopped,
    Failed
}

public enum NarrationGuide
{
    SelectTarget = 1,
    ReviewSteps,
    ConfirmLocally,
    SelectText
}

public enum NarrationResult
{
    Completed,
    Interrupted,
    Rejected,
    Closed,
    NoVoice,
    Failed
}

public sealed class NarrationSettings
{
    public static NarrationSettings Default { get; } = new NarrationSettings();
    public string VoiceName
    {
        get;
    }
    public int Rate
    {
        get;
    }
    public int Volume
    {
        get;
    }

    public NarrationSettings(string voiceName = null, int rate = 0, int volume = 75)
    {
        if (rate < -10 || rate > 10)
            throw new ArgumentOutOfRangeException(nameof(rate));
        if (volume < 0 || volume > 100)
            throw new ArgumentOutOfRangeException(nameof(volume));
        VoiceName = string.IsNullOrWhiteSpace(voiceName) ? null : voiceName.Trim();
        Rate = rate;
        Volume = volume;
    }
}

public sealed class NarrationVoice
{
    public string Name
    {
        get;
    }
    public string CultureName
    {
        get;
    }

    internal NarrationVoice(string name, string cultureName)
    {
        Name = name;
        CultureName = cultureName;
    }
}

public sealed class Narrator : IDisposable
{
    public const int MaximumSelectionLength = 2000;
    private static readonly NarrationCoordinator Shared = new NarrationCoordinator(() => new WindowsNarrationEngine());
    private readonly NarrationCoordinator coordinator;

    // 关闭状态与当前、待播请求统一由协调器的锁保护。
    internal bool Closed;

    public Narrator() : this(Shared) { }

    internal Narrator(NarrationCoordinator coordinator)
    {
        this.coordinator = coordinator;
    }

    public static Task<IReadOnlyList<NarrationVoice>> GetInstalledVoicesAsync() =>
        Task.Run<IReadOnlyList<NarrationVoice>>(WindowsNarrationEngine.ListVoices);

    // 仅由明确的本地朗读操作调用。来源和隐私判定由持有选区的调用方提供。
    public Task<NarrationResult> ReadSelectionAsync(string selectedText, NarrationSelectionSource source,
        NarrationPrivacy privacy, NarrationSettings settings = null)
    {
        if (source != NarrationSelectionSource.LocalReadAction || privacy != NarrationPrivacy.ReviewedNonSensitive ||
            selectedText == null || selectedText.Length > MaximumSelectionLength || string.IsNullOrWhiteSpace(selectedText))
            return Task.FromResult(NarrationResult.Rejected);

        try
        {
            XmlConvert.VerifyXmlChars(selectedText);
        }
        catch (XmlException) { return Task.FromResult(NarrationResult.Rejected); }

        return Submit(selectedText.Trim(), settings);
    }

    public Task<NarrationResult> AnnounceStageAsync(NarrationStage stage, NarrationSettings settings = null)
    {
        string text;
        switch (stage)
        {
            case NarrationStage.Preparing:
                text = "正在准备任务。";
                break;
            case NarrationStage.Running:
                text = "任务开始执行。";
                break;
            case NarrationStage.WaitingForConfirmation:
                text = "请检查并确认下一步。";
                break;
            case NarrationStage.Completed:
                text = "任务已完成。";
                break;
            case NarrationStage.Stopped:
                text = "任务已停止。";
                break;
            case NarrationStage.Failed:
                text = "任务未能完成。";
                break;
            default:
                return Task.FromResult(NarrationResult.Rejected);
        }
        return Submit(text, settings);
    }

    public Task<NarrationResult> ReadGuideAsync(NarrationGuide guide, NarrationSettings settings = null)
    {
        string text;
        switch (guide)
        {
            case NarrationGuide.SelectTarget:
                text = "请先选择要操作的窗口。";
                break;
            case NarrationGuide.ReviewSteps:
                text = "请检查任务步骤，再开始执行。";
                break;
            case NarrationGuide.ConfirmLocally:
                text = "请在本机确认是否继续。";
                break;
            case NarrationGuide.SelectText:
                text = "请选择要朗读的文字，再使用朗读按钮。";
                break;
            default:
                return Task.FromResult(NarrationResult.Rejected);
        }
        return Submit(text, settings);
    }

    // 停止和关闭仅取消本窗口的请求。等待返回的任务可确认资源已释放。
    public Task StopAsync() => coordinator.Stop(this, false);
    public Task CloseAsync() => coordinator.Stop(this, true);
    public void Dispose() => CloseAsync();

    private Task<NarrationResult> Submit(string text, NarrationSettings settings) =>
        coordinator.Submit(this, text, settings ?? NarrationSettings.Default);
}

internal interface INarrationEngine : IDisposable
{
    bool Prepare(NarrationSettings settings);
    void Speak(string text, Action<NarrationResult> completed);
    void Cancel();
}

internal sealed class NarrationCoordinator
{
    private sealed class Request
    {
        internal readonly Narrator Owner;
        internal readonly string Text;
        internal readonly NarrationSettings Settings;
        internal readonly TaskCompletionSource<NarrationResult> Finished =
            new TaskCompletionSource<NarrationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Interrupted;
        internal NarrationResult? Reported;

        internal Request(Narrator owner, string text, NarrationSettings settings)
        {
            Owner = owner;
            Text = text;
            Settings = settings;
        }
    }

    private readonly object gate = new object();
    private readonly Func<INarrationEngine> createEngine;
    private Request active;
    private Request pending;
    private bool workerRunning;

    internal NarrationCoordinator(Func<INarrationEngine> createEngine)
    {
        this.createEngine = createEngine;
    }

    internal Task<NarrationResult> Submit(Narrator owner, string text, NarrationSettings settings)
    {
        lock (gate)
        {
            if (owner.Closed)
                return Task.FromResult(NarrationResult.Closed);

            pending?.Finished.TrySetResult(NarrationResult.Interrupted);
            var request = new Request(owner, text, settings);
            pending = request;
            if (active != null)
                active.Interrupted = true;
            if (workerRunning)
                Monitor.Pulse(gate);
            else
            {
                workerRunning = true;
                var worker = new Thread(Drain) { IsBackground = true, Name = "RCEasyControl.Narrator" };
                worker.SetApartmentState(ApartmentState.MTA);
                worker.Start();
            }
            return request.Finished.Task;
        }
    }

    internal Task Stop(Narrator owner, bool close)
    {
        lock (gate)
        {
            if (close)
                owner.Closed = true;
            if (pending?.Owner == owner)
            {
                pending.Finished.TrySetResult(NarrationResult.Interrupted);
                pending = null;
            }
            if (active?.Owner != owner)
                return Task.CompletedTask;

            active.Interrupted = true;
            Monitor.Pulse(gate);
            return active.Finished.Task;
        }
    }

    private void Drain()
    {
        while (true)
        {
            Request request;
            lock (gate)
            {
                if (pending == null)
                {
                    workerRunning = false;
                    return;
                }
                request = active = pending;
                pending = null;
            }

            NarrationResult result = Run(request);
            lock (gate)
            {
                active = null;
                if (request.Interrupted && result != NarrationResult.Failed)
                    result = NarrationResult.Interrupted;
                request.Finished.TrySetResult(result);
            }
        }
    }

    private NarrationResult Run(Request request)
    {
        try
        {
            lock (gate)
                if (request.Interrupted)
                    return NarrationResult.Interrupted;

            using (INarrationEngine engine = createEngine())
            {
                if (!engine.Prepare(request.Settings))
                    return NarrationResult.NoVoice;
                lock (gate)
                    if (request.Interrupted)
                        return NarrationResult.Interrupted;

                engine.Speak(request.Text, result => Report(request, result));

                lock (gate)
                {
                    while (!request.Interrupted && !request.Reported.HasValue)
                        Monitor.Wait(gate);
                    if (request.Reported.HasValue)
                        return request.Reported.Value;
                }

                engine.Cancel();
                return NarrationResult.Interrupted;
            }
        }
        catch (Exception)
        {
            // 引擎异常可能包含系统细节。结果仅提供可供界面映射的状态。
            return NarrationResult.Failed;
        }
    }

    private void Report(Request request, NarrationResult result)
    {
        lock (gate)
        {
            if (active != request || request.Reported.HasValue)
                return;
            request.Reported = result;
            Monitor.Pulse(gate);
        }
    }
}

internal sealed class WindowsNarrationEngine : INarrationEngine
{
    private readonly SpeechSynthesizer synth = new SpeechSynthesizer();
    private readonly MemoryStream wave;
    private EventHandler<SpeakCompletedEventArgs> onCompleted;

    internal WindowsNarrationEngine()
    {
    }

    // 测试使用显式的内存输出，复用本机合成、音色选择与取消路径。
    internal WindowsNarrationEngine(MemoryStream wave)
    {
        this.wave = wave ?? throw new ArgumentNullException(nameof(wave));
    }

    internal static IReadOnlyList<NarrationVoice> ListVoices()
    {
        using (var synth = new SpeechSynthesizer())
        {
            synth.SetOutputToNull();
            return Array.AsReadOnly(EnabledVoices(synth));
        }
    }

    private static NarrationVoice[] EnabledVoices(SpeechSynthesizer synth) => synth.GetInstalledVoices()
        .Where(voice => voice.Enabled)
        .Select(voice => new NarrationVoice(voice.VoiceInfo.Name, voice.VoiceInfo.Culture.Name))
        .ToArray();

    internal static IEnumerable<NarrationVoice> VoiceOrder(IEnumerable<NarrationVoice> voices, string preferredName) => voices
        .Select(voice => new { Voice = voice, Rank = VoiceRank(voice, preferredName) })
        .Where(candidate => candidate.Rank < int.MaxValue)
        .OrderBy(candidate => candidate.Rank)
        .ThenBy(candidate => candidate.Voice.Name, StringComparer.OrdinalIgnoreCase)
        .Select(candidate => candidate.Voice);

    private static int VoiceRank(NarrationVoice voice, string preferredName)
    {
        if (string.Equals(voice.Name, preferredName, StringComparison.OrdinalIgnoreCase))
            return 0;
        var culture = voice.CultureName;
        if (culture.Equals("zh-CN", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (culture.Equals("zh", StringComparison.OrdinalIgnoreCase) || culture.StartsWith("zh-", StringComparison.OrdinalIgnoreCase))
            return 2;
        if (culture.Equals("en-US", StringComparison.OrdinalIgnoreCase))
            return 3;
        if (culture.Equals("en", StringComparison.OrdinalIgnoreCase) || culture.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
            return 4;
        return int.MaxValue;
    }

    public bool Prepare(NarrationSettings settings)
    {
        synth.SetOutputToNull();
        foreach (NarrationVoice voice in VoiceOrder(EnabledVoices(synth), settings.VoiceName))
        {
            try
            {
                synth.SelectVoice(voice.Name);
            }
            catch (ArgumentException) { continue; }
            catch (InvalidOperationException) { continue; }

            synth.Rate = settings.Rate;
            synth.Volume = settings.Volume;
            if (wave == null)
                synth.SetOutputToDefaultAudioDevice();
            else
                synth.SetOutputToWaveStream(wave);
            return true;
        }
        return false;
    }

    public void Speak(string text, Action<NarrationResult> completed)
    {
        onCompleted = (sender, args) => completed(args.Error != null ? NarrationResult.Failed :
            args.Cancelled ? NarrationResult.Interrupted : NarrationResult.Completed);
        synth.SpeakCompleted += onCompleted;
        synth.SpeakAsync(text);
    }

    public void Cancel() => synth.SpeakAsyncCancelAll();

    public void Dispose()
    {
        if (onCompleted != null)
            synth.SpeakCompleted -= onCompleted;
        synth.Dispose();
    }
}
