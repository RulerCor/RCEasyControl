using System;
using System.IO;
using System.Text.RegularExpressions;

// Pair the saved task model with a speech model on the same provider. A proxy
// setting never grants another endpoint the right to receive a credential.
internal sealed class SpeechRoute
{
    internal const string GoogleModel = "gemini-4-live";
    internal const string OpenAiModel = "gpt-realtime-2.1";
    // The Gemini live transport uses a Google API key header, with a narrower alphabet than Bearer.
    static readonly Regex GoogleLiveKey = new Regex(@"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);
    internal readonly bool Google, UseSystemProxy;
    internal readonly string Key;
    internal string Provider => Google ? "Gemini" : "OpenAI";
    internal string LiveModel => Google ? GoogleModel : OpenAiModel;
    internal string Label => Google ? "Gemini 4 Live" : OpenAiModel;

    SpeechRoute(bool google, ModelOptions options)
    {
        Google = google;
        Key = options.Key;
        UseSystemProxy = options.UseSystemProxy;
    }

    internal static SpeechRoute Select(ModelOptions options, bool localOnly)
    {
        if (localOnly || options == null || string.IsNullOrEmpty(options.Key) ||
            !Planner.IsModelId(options.Model) || Planner.ContainsModelKey(options.Model, options.Key)) return null;
        string id = ModelCatalog.Identify(options.Url).Id;
        if (id != "openai" && id != "gemini") return null;
        try { Planner.CheckServiceKey(Planner.Endpoint(options), options.Key); }
        catch (InvalidOperationException) { return null; }
        bool google = id == "gemini";
        return google && !GoogleLiveKey.IsMatch(options.Key) ? null : new SpeechRoute(google, options);
    }
}

internal sealed class SpeechDecision
{
    internal readonly string Words;
    internal readonly ListeningIntent Intent;
    internal SpeechDecision(string words, ListeningIntent intent) { Words = words; Intent = intent; }
    // An explicit cancellation is distinct from the absence of a network result.
    internal static readonly SpeechDecision Withdrawn = new SpeechDecision("", new ListeningIntent("ignore"));
}

static partial class Planner
{
    // No controls, credentials, previous desktop contents or tools to act on
    // a target are included in the speech connection. The task planner sees
    // the confirmed words only after the target and latest turn are checked.
    internal const string AudioRoutingPolicy = ListeningPolicy + @"
You are now receiving a single live audio utterance instead of a JSON request. Only after it ends, call route_speech exactly once with four string arguments: words, op, text and app. Do not speak back or call anything else. words is a verbatim transcript of the user's speech in the original language. Never translate, invent, complete or clean up the command. Keep negations, hesitations, corrections and numbers. app must be an exact substring of words or the empty string. If the speaker corrects a request, preserve the correction and never execute the abandoned part. When ambiguous, ask or wait. Ignore background speech and noise. The function classifies a request and never performs it.";
    const string JsonSpace = @"[ \t\r\n]*";
    const string AudioField = @"""(?:words|op|text|app)""" + JsonSpace + ":" + JsonSpace + JsonString;
    static readonly Regex AudioShape = new Regex(@"\A" + JsonSpace + @"\{" + JsonSpace + AudioField +
        "(?:" + JsonSpace + "," + JsonSpace + AudioField + "){3}" + JsonSpace + @"\}" + JsonSpace + @"\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(75));

    const char AudioQuote = '\uFFFC';
    const string SpeechLead = @"\s*(?:(?:请(?:你)?|帮我|麻烦(?:你)?|先|再|然后|接着|而是|但(?:是)?|(?:please|then|instead|but)\b)\s*)*";
    const string SpeechOpen = @"(?:打开|点开|\bopen\b)";
    const string SpeechTextEntry = @"(?:输入|键入|写入|\b(?:type|enter|write)\b)";
    const string SpeechAction = @"(?:" + SpeechOpen + "|" + SpeechTextEntry + @"|关(?:闭|掉)|切(?:换)?到|粘贴|点击|按|查看|看|读|搜索|查找|保存|选择|新建|发送|预览|改成|改为|换成|在(?=.{1,120}[里中内])|\b(?:close|switch|paste|click|press|look|read|search|find|save|select|send)\b)";
    static readonly Regex AudioQuotes = SpeechPattern(@"“[^”]*”|‘[^’]*’|「[^」]*」|『[^』]*』|《[^》]*》|〈[^〉]*〉|＂[^＂]*＂|＇[^＇]*＇|""[^""]*""|(?<![a-z0-9])'[^']*'");
    static readonly Regex AudioClauses = SpeechPattern(@"[^，,；;。！？!?\r\n]+?(?=[，,；;。！？!?\r\n]|而是|\s+but\b|\z)");
    static readonly Regex AudioRepair = SpeechPattern(@"(?:\A|(?<=[，,；;。！？!?\r\n]))\s*(?:(?:不对|我?说错了|纠正一下|改口|算了)(?=\s|[，,：:；;。！？!?]|改成|改为|换成|\z)|我的意思是|(?:actually|i meant|scratch that)\b)[\s，,：:；;。！？!?]*");
    static readonly Regex AudioReplacementLead = SpeechPattern(@"\A" + SpeechLead + @"(?:改成|改为|换成)\s*");
    static readonly Regex AudioNegated = SpeechPattern(@"\A" + SpeechLead + @"(?:不要|别|不许|不用|不能|请勿|(?:do not|don't|don’t|never)\b)\s*(?:(?:再|直接|继续|只)\s*)?" + SpeechAction);
    static readonly Regex AudioCommand = SpeechPattern(@"\A" + SpeechLead + SpeechAction);
    static readonly Regex AudioOpen = SpeechPattern(@"\A" + SpeechLead + SpeechOpen);
    static readonly Regex AudioSwitch = SpeechPattern(@"\A" + SpeechLead + @"(?:切到|切换到|\bswitch to\b)");
    static readonly Regex AudioEntry = SpeechPattern(@"\A" + SpeechLead + @"(?:在.{1,124}?(?:里边|里面|里|中|内)\s*)?" +
        SpeechTextEntry + @"[^，,；;。！？!?\r\n]*[。.!！]?\z");
    static readonly Regex AudioChoices = SpeechPattern(@"要么[^。！？!?\r\n]+要么|还是|或者|\bor\b");
    static readonly Regex AudioUndecided = SpeechPattern(@"(?:(?:还没有?|尚未|没)(?:决定|选好|选定|选)|不确定)(?=[\s，,；;。！？!?]|\z)|\b(?:not sure|haven['’]t (?:chosen|decided)|have not (?:chosen|decided))\b");
    static readonly Regex AudioChoiceQuestion = SpeechPattern(@"(?:还是|或者|\bor\b)(?=" + SpeechLead + SpeechAction + ")");
    static readonly Regex AudioReported = SpeechPattern(@"\A\s*(?:(?:我|你|他们|她们|他|她)(?:曾经|刚才|之前)?说(?:过|的是|了)?|(?:i|you|he|she|they) said\b)[\s，,:：]*\uFFFC");
    static readonly Regex AudioQuotedOnly = SpeechPattern(@"\A[\s\uFFFC，,。！？!?；;：:]+\z");
    static readonly Regex AudioQuotedTarget = SpeechPattern(@"(?:在|打开|点开|切到|切换到|查看|使用|\b(?:in|open|switch to|use)\b)\s*(?:(?:名为|应用|窗口|文档|文件)\s*)?\z");

    static Regex SpeechPattern(string pattern) => new Regex(pattern,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(75));

    internal static SpeechDecision AudioDecision(string raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 16000 || !AudioShape.IsMatch(raw))
            throw new InvalidDataException();
        var obj = ReadObject(raw);
        if (obj.Count != 4 || !(Field(obj, "words") is string input) || !(Field(obj, "op") is string kind) ||
            !(Field(obj, "text") is string text) || !(Field(obj, "app") is string name))
            throw new InvalidDataException();
        var words = input.Trim();
        if (words.Length > 1600 || !SafeText(words, true) || Redact(words, key) != words ||
            words.Length == 0 && kind != "ignore" || ContainsModelKey(name, key) || ContainsModelKey(text, key))
            throw new InvalidDataException();
        var intent = ReadIntent(Json.Dump(new { op = kind, text, app = name }), key);
        if (name.Length > 0 && !TargetResolver.Mentioned(words, name))
            throw new InvalidDataException();
        return new SpeechDecision(words, GroundAudioIntent(words, intent));
    }

    static ListeningIntent GroundAudioIntent(string words, ListeningIntent intent)
    {
        if (intent.Kind == "ask" || intent.Kind == "wait" || intent.Kind == "ignore" || intent.Kind == "answer")
            return intent;

        // Keep the verbatim transcript. The mask is only for interpreting syntax outside quotations.
        var quotes = AudioQuotes.Matches(words);
        var masked = words.ToCharArray();
        foreach (Match quote in quotes)
            for (int i = quote.Index; i < quote.Index + quote.Length; i++) masked[i] = AudioQuote;
        var command = new string(masked);

        int start = 0;
        foreach (Match correction in AudioRepair.Matches(command)) start = correction.Index + correction.Length;
        var active = command.Substring(start);
        if (active.Length == 0) return new ListeningIntent("wait");

        bool unresolved = AudioChoices.IsMatch(active) && AudioUndecided.IsMatch(active);
        bool choiceQuestion = (AudioOpen.IsMatch(active) || AudioSwitch.IsMatch(active)) &&
            AudioChoiceQuestion.IsMatch(active) && (active.EndsWith("?", StringComparison.Ordinal) || active.EndsWith("？", StringComparison.Ordinal));
        if (unresolved || choiceQuestion)
            return new ListeningIntent("ask", "请选择要执行哪一项。");
        if ((intent.Kind == "stop" || intent.Kind == "mute" || intent.Kind == "end") && AudioEntry.IsMatch(active))
            return new ListeningIntent("ignore");

        string app = intent.App;
        bool negated = false, requested = false, deniedApp = false, namedTarget = false, requestedApp = false;
        foreach (Match clause in AudioClauses.Matches(active))
        {
            string spoken = words.Substring(start + clause.Index, clause.Length);
            if (AudioNegated.IsMatch(clause.Value))
            {
                negated = true;
                deniedApp |= TargetResolver.Mentioned(spoken, app);
            }
            else if (AudioCommand.IsMatch(clause.Value))
            {
                requested = true;
                requestedApp |= TargetResolver.Mentioned(spoken, app);
                namedTarget |= app.Length > 0 && (AudioOpen.IsMatch(clause.Value) || AudioSwitch.IsMatch(clause.Value) ||
                    TargetResolver.NamedLocation(spoken).Length > 0);
            }
        }
        if (!requested && (negated || quotes.Count > 0 && (AudioQuotedOnly.IsMatch(active) || AudioReported.IsMatch(active))))
            return new ListeningIntent("ignore");

        if (app.Length == 0) return intent;
        if (deniedApp && namedTarget && !requestedApp)
            return new ListeningIntent("ask", "请说明要操作哪个应用或窗口。");

        if (start > 0)
        {
            int prefix = AudioReplacementLead.Match(active).Length;
            string replacement = active.Substring(prefix);
            string spoken = words.Substring(start + prefix);
            string target = TargetResolver.NamedLocation(spoken);
            bool newCommandTarget = AudioSwitch.IsMatch(replacement) || AudioOpen.IsMatch(command) && AudioOpen.IsMatch(replacement);
            if (target.Length > 0 ? !TargetResolver.SameSpelling(target, app) :
                newCommandTarget && !TargetResolver.Mentioned(spoken, app))
                return new ListeningIntent("ask", "请说明改口后要操作哪个应用或窗口。");
        }

        if (quotes.Count == 0 || TargetResolver.Mentioned(active, app)) return intent;
        foreach (Match quote in quotes)
            if (quote.Index >= start && TargetResolver.Mentioned(quote.Value, app) &&
                AudioQuotedTarget.IsMatch(command.Substring(start, quote.Index - start))) return intent;

        // A quoted insertion or reported utterance cannot supply a target name.
        return TargetResolver.Mentioned(words.Substring(start), app)
            ? new ListeningIntent("ask", "请说明要操作哪个应用或窗口。") : intent;
    }
}
