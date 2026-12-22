using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// 一次听写对应一个实例。只处理当前假设，返回可撤回的预览变更。
internal sealed class IntentLead
{
    internal enum EventKind
    {
        None, Preview, Withdraw
    }
    internal enum RequestKind
    {
        None, ReadControls, LocateCandidate, WarmUp
    }

    internal readonly struct Change
    {
        internal readonly EventKind Kind;
        internal readonly long Id;
        internal readonly RequestKind Request;
        internal readonly string Label;

        internal Change(EventKind kind, long id, RequestKind request = RequestKind.None, string label = null)
        {
            Kind = kind;
            Id = id;
            Request = request;
            Label = label;
        }
    }

    internal const int KnownStabilityMs = 120;
    internal const int UnknownStabilityMs = 220;
    internal const int FreshnessMs = 1100;
    internal const double MinimumConfidence = 0.78;
    internal const int MaxHypothesisLength = 240;
    private const int MaxLabelLength = 48;

    private readonly object gate = new object();
    private bool closed;
    private long latestTime = -1;
    private string lastHypothesis;
    private long lastHypothesisAt;
    private RequestKind pending;
    private string pendingLabel;
    private long stableSince;
    private int stabilityMs;
    private long sequence;
    private long activeId;

    // 时间戳使用同一单调时钟的毫秒数。缺少分数时传 null。
    internal Change Observe(string hypothesis, long timestampMs, double? confidence = null)
    {
        lock (gate)
        {
            if (closed)
                return default;

            Change withdrawn = Withdraw();
            if (timestampMs < 0 || timestampMs < latestTime)
            {
                ClearPending();
                return withdrawn;
            }
            latestTime = timestampMs;

            if (!TryRead(hypothesis, out string text, out RequestKind request, out string label))
            {
                lastHypothesis = null;
                ClearPending();
                return withdrawn;
            }

            bool repeated = string.Equals(lastHypothesis, text, StringComparison.OrdinalIgnoreCase);
            bool extendsPending = pending != RequestKind.None && lastHypothesis != null &&
                pending == request && string.Equals(pendingLabel, label, StringComparison.OrdinalIgnoreCase) &&
                timestampMs - lastHypothesisAt < FreshnessMs && text.StartsWith(lastHypothesis, StringComparison.OrdinalIgnoreCase);
            lastHypothesis = text;
            lastHypothesisAt = timestampMs;
            // 识别器重复投递同一快照时，不把它计作新的稳定证据。
            if (repeated || confidence.HasValue && !(confidence.Value >= MinimumConfidence && confidence.Value <= 1))
            {
                ClearPending();
                return withdrawn;
            }

            int required = confidence.HasValue ? KnownStabilityMs : UnknownStabilityMs;
            if (!extendsPending)
                stableSince = timestampMs;
            stabilityMs = extendsPending ? Math.Max(stabilityMs, required) : required;
            pending = request;
            pendingLabel = label;
            return withdrawn.Kind == EventKind.Withdraw ? withdrawn : Advance(timestampMs);
        }
    }

    internal Change Tick(long timestampMs)
    {
        lock (gate)
        {
            if (closed || timestampMs < 0 || timestampMs < latestTime)
                return default;
            latestTime = timestampMs;
            return Advance(timestampMs);
        }
    }

    internal Change End()
    {
        lock (gate)
        {
            closed = true;
            lastHypothesis = null;
            ClearPending();
            return Withdraw();
        }
    }

    internal bool IsCurrent(long id)
    {
        lock (gate)
            return id != 0 && id == activeId;
    }

    private Change Advance(long timestampMs)
    {
        if (timestampMs - lastHypothesisAt >= FreshnessMs)
        {
            ClearPending();
            return Withdraw();
        }
        if (pending == RequestKind.None || timestampMs - stableSince < stabilityMs)
            return default;

        activeId = ++sequence;
        var preview = new Change(EventKind.Preview, activeId, pending, pendingLabel);
        ClearPending();
        return preview;
    }

    private Change Withdraw()
    {
        if (activeId == 0)
            return default;
        var withdrawn = new Change(EventKind.Withdraw, activeId);
        activeId = 0;
        return withdrawn;
    }

    private void ClearPending()
    {
        pending = RequestKind.None;
        pendingLabel = null;
    }

    private const string Han = @"\u3400-\u9fff";
    private const string Gap = @"(?: +|(?=[" + Han + @"「“‘""']))";
    private const string Label = @"(?<label>.+?)";
    private const string Value = @"(?<value>.*)";
    private const string FillField = @"(?:填[写寫](?:一下)?|填一?下)";
    private const string Write = @"(?:輸入(?!框|欄|法)|输入(?!框|栏|法)|填入|" + FillField + ")";
    private const string Where = @"在(?:哪[里裡裏儿兒]?|什[么麼]地方)";

    private static Regex Pattern(string body) =>
        new Regex(body, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));

    private static Regex Entire(string body) => Pattern(@"\A(?:" + body + @")\z");

    private static readonly Regex Space = Pattern(@"\s+");
    private static readonly Regex HanGap = Pattern(@"(?<=[" + Han + @"]) +(?=[" + Han + @"])");
    private static readonly Regex Lead = Pattern(
        @"\A(?:(?:[嗯呃额額]+|那[个個]|[请請]你?|麻[烦煩]你?|[帮幫]我|先) *(?:[,，] *)?|" +
        @"(?:uh+|um+|please|could you|can you)(?: +| *, *))+");
    private static readonly Regex Veto = Pattern(
        @"[,，、;；:：…]|[.!。！]{2,}|不(?:要|想|[许許]|用|必|需要|[准準]|[对對]|是|行|再|[点點]|按|填|[输輸]|[选選]|看|找|查|搜)|" +
        @"先[别別]|[别別](?:[别別]|再|[点點]|按|填|[输輸]|[选選]|看|找|查|搜|去|[动動]|了|吧|急|的)|(?:不|[别別]|[没沒]|停) *[.!。！]?\z|" +
        @"算了|取消|停(?:一下|一停|止)|撤[回销銷]|[删刪]掉|等(?:等|一下|一等)|[说說][错錯]|我(?:是|的)意思|" +
        @"(?:更正|改口|改[点點按填用成为為]|[换換]|[另再]一[个個]|重[复複]|重新|再[来來]|再[点點按填]|" +
        @"或|还是|還是|要不|如果|除非|但是|可是|不过|不過|然后|然後|接[着著]|接下来|接下來|接下去|[顺順]便|[并並][且行]|同[时時]|以及|可能|也[许許]|大概)|" +
        @"(?:[0-9]+|[一二两兩三四五六七八九十多几幾]+) *(?:次|遍)(?!数|數)|" +
        @"(?<![a-z0-9])(?:no|nope|not|don['’]?t|don t|never|cancel|stop|abort|undo|wait|hold (?:on|up)|scratch that|" +
        @"forget it|actually|rather|instead|i mean|i meant|sorry|switch|change (?:it|to)|or|but|unless|if|maybe|perhaps|" +
        @"then|and|followed by|again|repeat|twice|thrice|(?:[0-9]+|one|two|three|four|five|several) times?|[0-9]+ *[x×])(?![a-z0-9])");

    private static readonly Regex Read = Entire(
        @"(?:指[给給]我看|[给給]我看看)(?:一下)?|看一下控件|看看(?:有)?哪些控件|(?:show me|point it out|show (?:the )?controls|list (?:the )?controls)");
    private static readonly Regex Click = Entire(
        @"(?:[点點](?:[击擊]|一下|按)?|[单單][击擊]|按下) *" + Label +
        @"|(?:click|tap|press)" + Gap + @"(?:the +)?" + Label);
    private static readonly Regex Fill = Entire(
        @"在 *" + Label + @" *(?:里(?:面)?|[裡裏](?:面)?|中)? *" + Write + " *" + Value +
        @"|把 *" + Label + @" *填(?:[写寫])? *[成为為] *" + Value +
        @"|" + FillField + " *" + Label + @"(?: *[为為] *" + Value + @")?" +
        @"|set" + Gap + @"(?:the +)?" + Label + @" +to(?:" + Gap + Value + @")?" +
        @"|fill(?: +(?:in|out))?" + Gap + @"(?:the +)?" + Label + @"(?: +with(?:" + Gap + Value + @")?)?" +
        @"|(?:type|enter)" + Gap + @"(?<value>.+?) +into" + Gap + @"(?:the +)?" + Label);
    private static readonly Regex Locate = Entire(
        @"(?:指[给給]我看|[给給]我指(?:一下)?|[给給]我看看|[找指]一下|定位) *" + Label + @"(?: *" + Where + @")?\??" +
        @"|把 *" + Label + @" *指[给給]我看|" + Label + @" *" + Where + @"\??" +
        @"|show me where" + Gap + @"(?:the +)?" + Label + @"(?: +is)?\??" +
        @"|(?:where is|where['’]s)" + Gap + @"(?:the +)?" + Label + @"\??" +
        @"|(?:show me(?! +where(?: +|\z))|point out|point me to|locate)" + Gap + @"(?:the +)?" + Label);

    private static readonly Regex Embedded = Pattern(
        @"[点點][击擊]|[点點]一下|[单單][击擊]|按下|" + Write + @"|指[给給]我看|" +
        @"(?<![a-z0-9])(?:click|tap|press|fill|type|enter|locate|show me|point out)(?![a-z0-9])");
    private static readonly Regex Role = Pattern(
        @"(?:按[钮鈕]|(?:[输輸]入|文[本字])框|欄位|栏位|字段|控件| +(?:button|field|input box|text box|control))\z");
    private static readonly Regex Ambiguous = Entire(
        @"[点點].*|[这這那](?:一?[个個]|里|裡|儿|兒)?|它|[上下前后後]一?[个個]|" +
        @"[左右上下](?:[边邊侧側面方]|[上下]角)|中[间間]|顶部|頂部|底部|第.*|按[钮鈕]|控件|[输輸]入框|文本框|文[本字]框|[选選][项項]|[欄栏]位|字段|" +
        @"一下|一[个個]|在哪[里裡儿兒]?|什[么麼]|(?:the +)?(?:it|one|this|that|here|there|button|control|input|field|text box|option|" +
        @"something|anything|where(?: is)?|what|next|the|in|out|to|with|please)|(?:this|that|next|last|first|second|third|[0-9]+(?:st|nd|rd|th))(?: +.*)?|on the +.*|[0-9]+");
    private static readonly Regex LabelShape = Entire(@"[\p{L}\p{Nd}](?:[\p{L}\p{M}\p{Nd} _'’\-]*[\p{L}\p{M}\p{Nd}])?");
    private static readonly Regex LabelRepeat = Pattern(
        @"(?<han>[" + Han + @"]{2,24})\k<han>|(?<![a-z0-9])(?<words>[a-z0-9]+(?: +[a-z0-9]+){0,3}) +\k<words>(?![a-z0-9])");

    private static bool TryRead(string hypothesis, out string text, out RequestKind request, out string label)
    {
        text = null;
        request = RequestKind.None;
        label = null;
        if (string.IsNullOrWhiteSpace(hypothesis) || hypothesis.Length > MaxHypothesisLength)
            return false;
        foreach (char c in hypothesis)
            if (char.IsControl(c) && c != '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.Format ||
                c == '\u2028' || c == '\u2029' || c == '…')
                return false;

        try
        {
            string normalized = hypothesis.Normalize(NormalizationForm.FormKC);
            if (normalized.Length > MaxHypothesisLength)
                return false;
            string spaced = HanGap.Replace(Space.Replace(normalized.Trim(), " "), "");
            string clause = Lead.Replace(spaced, "").TrimEnd();
            if (Veto.IsMatch(clause))
                return false;
            clause = clause.TrimEnd('.', '。', '!', '！', ' ');
            if (clause.Length == 0 || "吧吗嗎呢".IndexOf(clause[clause.Length - 1]) >= 0)
                return false;
            if (clause.EndsWith(" please", StringComparison.OrdinalIgnoreCase))
                clause = clause.Substring(0, clause.Length - " please".Length);
            text = clause;
            if (Read.IsMatch(clause))
            {
                request = RequestKind.ReadControls;
                return true;
            }

            Match match = Click.Match(clause);
            request = RequestKind.LocateCandidate;
            if (!match.Success)
                match = Locate.Match(clause);
            if (!match.Success)
            {
                match = Fill.Match(clause);
                request = RequestKind.WarmUp;
            }
            if (!match.Success)
                return false;
            string value = match.Groups["value"].Value;
            return value.IndexOf('?') < 0 && !Embedded.IsMatch(value) &&
                TryLabel(match.Groups["label"].Value.Trim(), out label);
        }
        catch (ArgumentException) { return false; } // 无效 Unicode。
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool TryLabel(string raw, out string label)
    {
        label = null;
        raw = Role.Replace(raw, "").TrimEnd();
        if (raw.Length == 0)
            return false;
        char closer = raw[0] == '「' ? '」' : raw[0] == '“' ? '”' : raw[0] == '‘' ? '’' :
            raw[0] == '"' || raw[0] == '\'' ? raw[0] : '\0';
        if (closer != '\0')
        {
            if (raw.Length < 3 || raw[raw.Length - 1] != closer)
                return false;
            raw = raw.Substring(1, raw.Length - 2).Trim();
        }
        if (raw.Length < (closer == '\0' ? 2 : 1) || raw.Length > MaxLabelLength ||
            !LabelShape.IsMatch(raw) || Ambiguous.IsMatch(raw) || Embedded.IsMatch(raw) || LabelRepeat.IsMatch(raw))
            return false;
        label = raw;
        return true;
    }
}
