using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

enum ForegroundTurnStatus
{
    Ready, BackgroundOnly, ActivationUnavailable, ActivationDenied, ActivationUnconfirmed,
    DesktopUnavailable, TargetUnavailable, ForegroundChanged, UserInput, Expired, Cancelled, Disposed
}

readonly struct ForegroundTurnResult
{
    internal readonly ForegroundTurnStatus Status;
    internal readonly ForegroundTurn Turn;
    internal bool CanUseDirectedFallback => Status == ForegroundTurnStatus.BackgroundOnly ||
        Status == ForegroundTurnStatus.ActivationUnavailable || Status == ForegroundTurnStatus.ActivationDenied;

    internal ForegroundTurnResult(ForegroundTurnStatus status, ForegroundTurn turn = null)
    {
        Status = status;
        Turn = turn;
    }
}

sealed class ForegroundReservation : IDisposable
{
    static readonly SemaphoreSlim Queue = new SemaphoreSlim(1, 1);
    int held = 1;
    internal bool IsHeld => Volatile.Read(ref held) == 1;

    ForegroundReservation() { }

    internal static async Task<ForegroundReservation> EnterAsync(CancellationToken token)
    {
        await Queue.WaitAsync(token).ConfigureAwait(false);
        if (token.IsCancellationRequested)
        {
            Queue.Release();
            token.ThrowIfCancellationRequested();
        }
        return new ForegroundReservation();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref held, 0) == 1)
            Queue.Release();
    }
}

readonly struct ForegroundSnapshot
{
    internal readonly ControlLeaseWindow Window;
    internal readonly IntPtr Foreground;
    internal readonly uint LastInput;
    internal readonly bool InputBusy;

    internal ForegroundSnapshot(ControlLeaseWindow window, IntPtr foreground = default,
        uint lastInput = 0, bool inputBusy = false)
    {
        Window = window;
        Foreground = foreground;
        LastInput = lastInput;
        InputBusy = inputBusy;
    }
}

interface IForegroundTurnSource : IDisposable
{
    ForegroundSnapshot Read();
    ForegroundTurnStatus Request(ForegroundSnapshot before, CancellationToken token);
}

sealed class ForegroundTurn : IDisposable
{
    internal const int MaximumTurnMilliseconds = 1500;
    const int ActivationMilliseconds = 200, PollMilliseconds = 20;
    readonly Session scope;
    readonly Target identity;
    readonly CancellationToken authorization, operation;
    readonly ForegroundReservation reservation;
    readonly IForegroundTurnSource source;
    readonly Stopwatch clock;
    readonly uint lastInput;
    readonly object gate = new object();
    ForegroundTurnStatus status = ForegroundTurnStatus.Ready;

    ForegroundTurn(Session scope, Target identity, CancellationToken authorization, CancellationToken operation,
        ForegroundReservation reservation, IForegroundTurnSource source, Stopwatch clock, uint lastInput)
    {
        this.scope = scope;
        this.identity = identity;
        this.authorization = authorization;
        this.operation = operation;
        this.reservation = reservation;
        this.source = source;
        this.clock = clock;
        this.lastInput = lastInput;
    }

    // Only parse the immutable final user request. Quoted contents are opaque.
    const RegexOptions RequestOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    const string ZhAction = @"操作|執行|执行|運行|运行|處理|处理|完成|繼續|继续|打開|打开|點擊|点击|輸入|输入|填寫|填写|保存|查|搜索|搜尋|給|给|用|幫我|帮我|點|点|把|將|将|在";
    const string ZhLocation = @"在\s*(?:(?!輸入|输入|鍵入|键入|寫|写|填|貼|贴|搜索|搜尋|發送|发送)[^：:]){1,60}?\s*(?:窗口(?:裡面|里面|裡|里|中|內|内)?|裡面|里面|里边|裡|里|中|內|内)\s*";
    const string ZhSwitch = @"切(?:換|换)?(?:(?:到|至)?\s*(?:目前的?|當前的?|当前的?)?\s*(?:應用|应用|窗(?:口)?|前[台臺]|桌面|螢幕|屏(?:幕)?)|走|$)|(?:搶(?:佔|占)?|抢(?:占)?|奪走|夺走|改變|改变|移動|移动|轉移|转移)\s*(?:目前的?|當前的?|当前的?|我的?)?\s*(?:前[台臺]|焦點|焦点|焦距|窗(?:口)?|鼠[標标]|鍵鼠|键鼠)|打[擾扰](?:我|$)";
    static readonly Regex Quoted = new Regex(@"「[^」]*(?:」|$)|『[^』]*(?:』|$)|“[^”]*(?:”|$)|‘[^’]*(?:’|$)|""(?:\\.|[^""\\])*(?:""|$)|(?<!\w)'(?:\\.|[^'\\])*'(?!\w)|`+[^\x60]*(?:`+|$)", RequestOptions);
    static readonly Regex Clause = new Regex(@"[,，、;；。!?！？\r\n]+", RequestOptions);
    static readonly Regex Chinese = new Regex(
        @"^(?:(?:也|並且?|并且?|但(?:是)?|而且|然後|然后|請|请|麻煩|麻烦|幫我|帮我|先|只|僅|仅|務必|务必|全程)\s*)*" +
        @"(?:(?:" + ZhLocation + @"|(?:在|走|用)\s*)?[後后][台臺](?:\s*(?:(?:模式\s*)?(?:下|中|裡|里)|模式))?\s*" +
        @"(?:(?:同時|同时|並行|并行|一起|先)\s*)*(?:" + ZhAction + @"|$)" +
        @"|(?:不(?:要|用|許|许|必)?|別|别|禁止|無需|无需|避免|不可)\s*(?:" + ZhSwitch + @")" +
        @"|(?:保持|保留)\s*(?:目前|當前|当前|現有|现有|原有|原來|原来)的?\s*(?:前[台臺](?:窗口)?|焦點|焦点|窗口))",
        RequestOptions);
    static readonly Regex English = new Regex(
        @"^(?:(?:and|but|then|please|just|only|kindly)\s+)*" +
        @"(?:(?:(?:in|from)\s+(?:the\s+)?background|background[ -]only)(?=$|\s+(?:mode|please|for|while|run|do|perform|execute|click|open|press|type|fill|enter)\b)" +
        @"|(?:do\s+not|don't|don’t|never|avoid|without)\s+(?:switch(?:ing)?\s+(?:(?:to\s+)?(?:the|a|another|current)\s+)?(?:windows?|apps?|applications?|desktops?|foreground)|(?:steal(?:ing)?|tak(?:e|ing)|chang(?:e|ing)|shift(?:ing)?)\s+(?:(?:the|my|current)\s+)*focus|activat(?:e|ing)\s+(?:the\s+)?(?:target\s+)?window)" +
        @"|keep\s+(?:(?:the|my|current)\s+)*(?:focus|foreground(?:\s+window)?|window)(?:\s+(?:as\s+is|unchanged|in\s+focus|focused)|$))\b",
        RequestOptions);
    static readonly Regex EnglishSuffix = new Regex(
        @"\b(?:in\s+(?:the\s+)?background(?:\s+only)?|without\s+(?:switching\s+(?:windows|apps|desktops)|(?:stealing|taking|changing|shifting)\s+(?:(?:the|my|current)\s+)*focus|activating\s+(?:the\s+)?(?:target\s+)?window)|without\s+focus)\s*$",
        RequestOptions);
    static readonly Regex EnglishPayload = new Regex(@"\b(?:type|enter|write|insert|paste|input|search\s+for|send|say|label|call|name|titled?|set\s+.+?\s+to)\b", RequestOptions);
    static readonly Regex EnglishLocation = new Regex(@"\b(?:in|into|on)\s+(?:the\s+)?(?:[\p{L}\p{N}][\p{L}\p{N}&.'-]*|\uFFFC)(?:\s+(?:app|window|tab|field|box))?\s*$", RequestOptions);
    static readonly Regex EnglishNegation = new Regex(@"\b(?:do\s+not|don't|don’t|never|avoid)\b", RequestOptions);
    static readonly Regex ChineseSuffix = new Regex(
        @"^(?:(?:請|请|幫我|帮我)\s*)?(?:點擊|点击|點|点|打開|打开|關閉|关闭|保存|處理|处理|完成|執行|执行|運行|运行)\s*.+?\s*(?:全程|僅在|仅在|只在|在)\s*[後后][台臺](?:\s*(?:操作|執行|执行|完成))?\s*$",
        RequestOptions);
    static readonly Regex PayloadLead = new Regex(
        @"(?:輸入|输入|鍵入|键入|填寫|填写|寫下|写下|發送|发送|粘貼|粘贴|搜尋|搜索)\s*(?:以下|下列|這段|这段|這些|这些)(?:文字|文本|內容|内容|字串|字符串|訊息|消息)|\b(?:type|enter|write|insert|paste|send)\s+(?:the\s+)?(?:following|this)\s+(?:text|message|string|words)\b",
        RequestOptions);

    internal static bool BackgroundRequested(string originalUserRequest)
    {
        if (string.IsNullOrWhiteSpace(originalUserRequest))
            return false;
        string request = Quoted.Replace(originalUserRequest, "\uFFFC");
        foreach (string clause in Clause.Split(request))
        {
            string words = clause.Trim();
            if (Chinese.IsMatch(words) || English.IsMatch(words) || ChineseSuffix.IsMatch(words))
                return true;
            var suffix = EnglishSuffix.Match(words);
            if (suffix.Success)
            {
                string prefix = words.Substring(0, suffix.Index);
                if (!EnglishNegation.IsMatch(prefix) && (!EnglishPayload.IsMatch(prefix) ||
                    prefix.TrimEnd().EndsWith("\uFFFC", StringComparison.Ordinal) || EnglishLocation.IsMatch(prefix)))
                    return true;
            }
            if (PayloadLead.IsMatch(words) && !words.Contains("\uFFFC"))
                break;
        }
        return false;
    }

    internal static Task<ForegroundReservation> ReserveAsync(CancellationToken token) => ForegroundReservation.EnterAsync(token);

    internal static Task<ForegroundTurnResult> AcquireAsync(Session scope, Target expected, bool backgroundOnly,
        CancellationToken operation) => AcquireAsync(scope, expected, backgroundOnly, operation, WindowActivation.OpenForeground);

    internal static async Task<ForegroundTurnResult> AcquireAsync(Session scope, Target expected, bool backgroundOnly,
        CancellationToken operation, Func<Target, IForegroundTurnSource> open)
    {
        if (backgroundOnly || scope?.Strict == true)
            return new ForegroundTurnResult(ForegroundTurnStatus.BackgroundOnly);
        if (scope == null || !Same(scope.Target, expected) || expected.H == IntPtr.Zero || expected.Pid <= 0 || expected.Start <= 0)
            return new ForegroundTurnResult(ForegroundTurnStatus.TargetUnavailable);

        var identity = new Target { H = expected.H, Pid = expected.Pid, Start = expected.Start, Exe = expected.Exe, Title = expected.Title };
        var authorization = scope.Token;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(authorization, operation);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        IForegroundTurnSource source = open(identity);
        ForegroundReservation reservation = null;
        try
        {
            var original = source.Read();
            var initialStatus = Observe(original);
            if (initialStatus != ForegroundTurnStatus.Ready)
                return new ForegroundTurnResult(initialStatus);

            reservation = await ReserveAsync(token).ConfigureAwait(false);
            var clock = Stopwatch.StartNew();
            if (!Same(identity, scope.Target) || !Same(identity, expected))
                return new ForegroundTurnResult(ForegroundTurnStatus.TargetUnavailable);
            if (!scope.Active)
                return new ForegroundTurnResult(ForegroundTurnStatus.Cancelled);

            var status = await PrepareAsync(source, original, reservation, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!scope.Active)
                return new ForegroundTurnResult(ForegroundTurnStatus.Cancelled);
            if (status != ForegroundTurnStatus.Ready)
                return new ForegroundTurnResult(status);
            var turn = new ForegroundTurn(scope, identity, authorization, operation, reservation, source, clock, original.LastInput);
            status = turn.Check(scope, expected);
            if (status != ForegroundTurnStatus.Ready)
                return new ForegroundTurnResult(status);
            source = null;
            reservation = null;
            return new ForegroundTurnResult(status, turn);
        }
        finally
        {
            try { source?.Dispose(); }
            finally { reservation?.Dispose(); }
        }
    }

    internal static async Task<ForegroundTurnStatus> PrepareAsync(IForegroundTurnSource source, ForegroundSnapshot original,
        ForegroundReservation reservation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (reservation?.IsHeld != true)
            return ForegroundTurnStatus.Disposed;

        var before = source.Read();
        var status = Compare(before, original.LastInput);
        if (status != ForegroundTurnStatus.Ready)
            return status;
        if (before.Window == ControlLeaseWindow.TargetInactive)
            return ForegroundTurnStatus.ForegroundChanged;

        var clock = Stopwatch.StartNew();
        status = source.Request(before, token);
        if (status != ForegroundTurnStatus.Ready)
            return status;
        token.ThrowIfCancellationRequested();
        if (before.Window == ControlLeaseWindow.TargetActive)
            return ForegroundTurnStatus.Ready;

        do
        {
            token.ThrowIfCancellationRequested();
            var current = source.Read();
            status = Compare(current, original.LastInput);
            if (status != ForegroundTurnStatus.Ready)
                return status;
            if (current.Window == ControlLeaseWindow.TargetActive)
                return ForegroundTurnStatus.Ready;
            if (current.Window == ControlLeaseWindow.OtherWindow && current.Foreground != before.Foreground)
                return ForegroundTurnStatus.ForegroundChanged;
            await Task.Delay(PollMilliseconds, token).ConfigureAwait(false);
        }
        while (clock.ElapsedMilliseconds < ActivationMilliseconds);
        return ForegroundTurnStatus.ActivationUnconfirmed;
    }

    internal static ForegroundTurnStatus Observe(ForegroundSnapshot sample)
    {
        if (sample.Window == ControlLeaseWindow.DesktopUnavailable)
            return ForegroundTurnStatus.DesktopUnavailable;
        if (sample.Window == ControlLeaseWindow.TargetUnavailable)
            return ForegroundTurnStatus.TargetUnavailable;
        if (sample.Window == ControlLeaseWindow.NoForeground)
            return ForegroundTurnStatus.ForegroundChanged;
        return sample.InputBusy ? ForegroundTurnStatus.UserInput : ForegroundTurnStatus.Ready;
    }

    static ForegroundTurnStatus Compare(ForegroundSnapshot sample, uint lastInput)
    {
        var seen = Observe(sample);
        if (seen != ForegroundTurnStatus.Ready)
            return seen;
        return sample.LastInput == lastInput ? ForegroundTurnStatus.Ready : ForegroundTurnStatus.UserInput;
    }

    internal ForegroundTurnStatus Check(Session scope, Target expected)
    {
        lock (gate)
        {
            if (status != ForegroundTurnStatus.Ready)
                return status;
            if (!ReferenceEquals(scope, this.scope) || !Same(identity, expected) || !Same(identity, scope.Target))
                return status = ForegroundTurnStatus.TargetUnavailable;
            if (!scope.Active || authorization.IsCancellationRequested || operation.IsCancellationRequested)
                return status = ForegroundTurnStatus.Cancelled;
            if (clock.ElapsedMilliseconds >= MaximumTurnMilliseconds)
                return status = ForegroundTurnStatus.Expired;

            var sample = source.Read();
            status = Compare(sample, lastInput);
            if (status == ForegroundTurnStatus.Ready && sample.Window != ControlLeaseWindow.TargetActive)
                status = ForegroundTurnStatus.ForegroundChanged;
            if (!scope.Active || authorization.IsCancellationRequested || operation.IsCancellationRequested)
                status = ForegroundTurnStatus.Cancelled;
            else if (status == ForegroundTurnStatus.Ready && clock.ElapsedMilliseconds >= MaximumTurnMilliseconds)
                status = ForegroundTurnStatus.Expired;
            return status;
        }
    }

    static bool Same(Target first, Target second) => first != null && second != null &&
        (first.H, first.Pid, first.Start) == (second.H, second.Pid, second.Start);

    public void Dispose()
    {
        lock (gate)
        {
            if (!reservation.IsHeld)
                return;
            status = ForegroundTurnStatus.Disposed;
            try { source.Dispose(); }
            finally { reservation.Dispose(); }
        }
    }
}
