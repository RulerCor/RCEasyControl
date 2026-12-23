using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// Compile with /main:SpeechRouteChecks. Official hostnames are URI fixtures only.
// This process never opens a transport, reads preferences or starts recognition.
static class SpeechRouteChecks
{
    const string OpenAiHost = "api.openai.com";
    const string GeminiHost = "generativelanguage.googleapis.com";
    const string ResponsesPath = "/v1/responses";
    const string ChatPath = "/v1/chat/completions";
    const string GeminiPath = "/v1beta/openai/chat/completions";
    const string OpenAiLive = "gpt-realtime-2.1";
    const string GeminiLive = "gemini-4-live";
    const string LocalWords = "请在记事本里输入上海";
    static int passed, failed;

    public static int Main()
    {
        ProviderChecks("OpenAI", OpenAiHost, ResponsesPath, OpenAiLive, false, "invalid-test-key-openai");
        ProviderChecks("Gemini", GeminiHost, GeminiPath, GeminiLive, true, "invalid-test-key-gemini");
        Check("No model options means local transcription", () => SpeechRoute.Select(null, false) == null);
        Console.WriteLine("SpeechRouteChecks: {0} passed, {1} failed.", passed, failed);
        return failed == 0 ? 0 : 1;
    }

    static void ProviderChecks(string provider, string host, string path, string liveModel, bool google, string key)
    {
        string url = "https://" + host + path;
        void Case(string label, Func<bool> check) => Check("[" + provider + "] " + label, check);
        ModelOptions Options(string address, string credential, bool proxy, string model = "fixture-task-model") =>
            new ModelOptions { Url = address, Key = credential, Model = model, Responses = !google, UseSystemProxy = proxy };

        foreach (bool proxy in new[] { false, true })
        {
            string mode = proxy ? " with system proxy" : " direct";
            var options = Options(url, key, proxy);
            Case("Official endpoint selects the provider's fixed live model" + mode, () =>
                Matches(SpeechRoute.Select(options, false), provider, liveModel, google, key, proxy));
            Case("Only-local overrides an eligible endpoint" + mode, () => SpeechRoute.Select(options, true) == null);
            Case("Official host accepts case normalization and standard HTTPS port" + mode, () =>
                Matches(SpeechRoute.Select(Options("https://" + host.ToUpperInvariant() + ":443" + path + "/", key, proxy), false),
                    provider, liveModel, google, key, proxy));
            if (!google)
                Case("Official Chat Completions also selects OpenAI" + mode, () =>
                    Matches(SpeechRoute.Select(Options("https://" + host + ChatPath, key, proxy), false),
                        provider, liveModel, google, key, proxy));

            foreach (var (label, address) in new[]
            {
                ("third-party relay with matching API path", "https://relay.example.invalid" + path),
                ("custom service whose path contains the official host", "https://relay.example.invalid/" + host + path),
                ("official hostname as a prefix", "https://" + host + ".relay.example.invalid" + path),
                ("official hostname as a suffix", "https://relay." + host + path),
                ("official hostname followed by a dot", "https://" + host + "." + path),
                ("IPv4 loopback", "http://127.0.0.1:11434" + path),
                ("IPv6 loopback", "http://[::1]:1234" + path),
                ("localhost proxy", "http://localhost:8999" + path),
                ("non-HTTPS official host", "http://" + host + path),
                ("nonstandard port on official host", "https://" + host + ":444" + path),
                ("unsupported path on official host", "https://" + host + "/relay" + path),
                ("official host in userinfo", "https://" + host + "@relay.example.invalid" + path),
                ("userinfo on official host", "https://fixture@" + host + path),
                ("query on official URL", url + "?model=fixture"),
                ("empty query on official URL", url + "?"),
                ("fragment on official URL", url + "#fixture"),
                ("backslash in official URL", "https://" + host + path.Replace('/', '\\')),
                ("no URL", null),
                ("blank URL", " \t ")
            })
                Case("No cloud route for " + label + " even with the exact live model ID" + mode, () =>
                    SpeechRoute.Select(Options(address, key, proxy, liveModel), false) == null);
        }

        var snapshot = Options(url, key, true);
        var selected = SpeechRoute.Select(snapshot, false);
        snapshot.Url = "https://replacement.example.invalid";
        snapshot.Key = "invalid-replacement-key";
        snapshot.UseSystemProxy = false;
        Case("Selected route snapshots its provider, key and proxy flag", () =>
            Matches(selected, provider, liveModel, google, key, true));

        foreach (var (label, invalidKey) in new[]
        {
            ("missing", null), ("empty", ""), ("blank", " \t "), ("surrounding whitespace", " " + key + " "),
            ("header line break", key + "\r\nFixture: value"), ("NUL", key + "\0"), ("non-ASCII", key + "字"),
            ("comma", key + ",fixture"), ("4097 characters", new string('k', 4097))
        })
            Case("Cloud route rejects " + label + " key", () => SpeechRoute.Select(Options(url, invalidKey, false), false) == null);
        string maxKey = new string('k', 4096);
        Case("Cloud route accepts a syntactically valid 4096-character fixture key", () =>
            Matches(SpeechRoute.Select(Options(url, maxKey, false), false), provider, liveModel, google, maxKey, false));
        string bearerOnly = key + "+/=";
        Case(google ? "Gemini rejects a key with Bearer-only characters" : "OpenAI accepts syntactically valid Bearer punctuation", () =>
        {
            var route = SpeechRoute.Select(Options(url, bearerOnly, false), false);
            return google ? route == null : Matches(route, provider, liveModel, false, bearerOnly, false);
        });
        Case("Cloud route requires a nonblank saved task model", () =>
            SpeechRoute.Select(Options(url, key, false, " \t "), false) == null);

        var audioRoute = SpeechRoute.Select(Options(url, key, false), false);
        AudioChecks(provider, key);
        IntakeChecks(provider, audioRoute, SpeechRoute.Select(Options(url, key, true), true));
    }

    static bool Matches(SpeechRoute route, string provider, string liveModel, bool google, string key, bool proxy) =>
        route != null && route.Provider == provider && route.LiveModel == liveModel && route.Google == google &&
        route.Key == key && route.UseSystemProxy == proxy;

    static void AudioChecks(string provider, string key)
    {
        void Accept(string label, string raw, string words, string op, string text = "", string app = "") =>
            Check("[" + provider + "] " + label, () => IsDecision(Planner.AudioDecision(raw, key), words, op, text, app));
        void Reject(string label, string raw) =>
            Check("[" + provider + "] " + label, () => RejectsAudio(raw, key));
        void NoAction(string label, string raw) =>
            Check("[" + provider + "] " + label, () => RejectsAudio(raw, key, allowNonAction: true));

        Accept("Exact app name and original language", Args(LocalWords, "act", app: "记事本"), LocalWords, "act", app: "记事本");
        Accept("Current-window action has blank app and text", Args("点击保存", "act"), "点击保存", "act");
        Accept("Visual guidance preserves view and app", Args("告诉我画图里红色在哪", "guide", "view", "画图"),
            "告诉我画图里红色在哪", "guide", "view", "画图");
        const string correction = "记事本，不对，改成在画图里打开示例";
        Accept("Correction preserves the abandoned words and the selected replacement", Args(correction, "follow", app: "画图"),
            correction, "follow", app: "画图");
        const string alternatives = "要么打开记事本，要么打开画图，我还没选";
        const string question = "要打开哪个应用？";
        Accept("Ambiguity carries a clarification without a selected app", Args(alternatives, "ask", question), alternatives, "ask", question);
        Accept("Unfinished speech can wait", Args("发给……", "wait"), "发给……", "wait");
        Accept("Blank transcript can explicitly ignore", Args(" \t\r\n ", "ignore"), "", "ignore");
        Accept("Exact local control can be represented", Args("请停一下", "stop"), "请停一下", "stop");
        Accept("Feature must be an allowlisted name", Args("打开语音设置", "feature", "voice"), "打开语音设置", "feature", "voice");
        Accept("Field order and JSON whitespace are flexible", "\t{\r\n\"app\" : \"\", \"text\":\"\", \"op\" : \"ignore\", \"words\":\"\" }\n",
            "", "ignore");
        Accept("Escaped quotes, line break and supplementary Unicode survive decoding",
            "{\"words\":\"输入\\n\\\"星号\\\" \\uD83C\\uDF1F\",\"op\":\"act\",\"text\":\"\",\"app\":\"\"}",
            "输入\n\"星号\" 🌟", "act");

        string maxWords = new string('字', 1598) + "🌟";
        Accept("1600 UTF-16 units in the transcript are allowed", Args(maxWords, "act"), maxWords, "act");
        Reject("1601 UTF-16 units in the transcript are rejected", Args(maxWords + "字", "act"));
        string maxReply = Args("测试", "ignore").PadRight(16000);
        Accept("16000 characters of raw arguments are allowed", maxReply, "测试", "ignore");
        Reject("16001 characters of raw arguments are rejected", maxReply + " ");
        string maxName = new string('窗', 120);
        Accept("120 characters in a grounded app are allowed", Args("打开" + maxName, "act", app: maxName), "打开" + maxName, "act", app: maxName);
        Reject("121 characters in a grounded app are rejected", Args("打开" + maxName + "窗", "act", app: maxName + "窗"));
        string maxText = new string('答', 1000);
        Accept("1000 characters of answer text are allowed", Args("请回答", "answer", maxText), "请回答", "answer", maxText);
        Reject("1001 characters of answer text are rejected", Args("请回答", "answer", maxText + "答"));

        string good = Args(LocalWords, "act", app: "记事本");
        foreach (var (label, raw) in new[]
        {
            ("Missing JSON", null), ("Blank JSON", " \t "), ("Object wrapped in an array", "[" + good + "]"),
            ("Code fence", "```json\n" + good + "\n```"), ("Second object", good + good), ("Trailing comma", good.Insert(good.Length - 1, ",")),
            ("Missing app", "{\"words\":\"打开\",\"op\":\"act\",\"text\":\"\"}"),
            ("Duplicate op in place of app", "{\"words\":\"打开\",\"op\":\"ignore\",\"text\":\"\",\"op\":\"act\"}"),
            ("Extra field", good.Insert(good.Length - 1, ",\"tool\":\"fixture\"")),
            ("Nonstring words", "{\"words\":null,\"op\":\"act\",\"text\":\"\",\"app\":\"\"}"),
            ("Nonstring op", "{\"words\":\"打开\",\"op\":true,\"text\":\"\",\"app\":\"\"}"),
            ("Nonstring text", "{\"words\":\"打开\",\"op\":\"act\",\"text\":{},\"app\":\"\"}"),
            ("Nonstring app", "{\"words\":\"打开\",\"op\":\"act\",\"text\":\"\",\"app\":[]}"),
            ("Literal newline within a JSON string", "{\"words\":\"打\n开\",\"op\":\"act\",\"text\":\"\",\"app\":\"\"}"),
            ("Non-JSON whitespace", "\u00a0" + good),
            ("Lone escaped surrogate", "{\"words\":\"\\uD800\",\"op\":\"act\",\"text\":\"\",\"app\":\"\"}"),
            ("Embedded NUL in decoded words", Args("打\0开", "act")),
            ("Embedded NUL in decoded answer", Args("请回答", "answer", "答\0复")),
            ("Blank words with action", Args("　\t ", "act")), ("Blank op", Args(LocalWords, " ")),
            ("Blank ask text", Args("发给谁", "ask", " \t ")), ("Whitespace-only app", Args(LocalWords, "act", app: " ")),
            ("Whitespace-padded app", Args(LocalWords, "act", app: " 记事本")), ("Whitespace-padded action text", Args(LocalWords, "act", "view ")),
            ("Unsupported op", Args(LocalWords, "exec")), ("Action arguments in text", Args(LocalWords, "act", "open=fixture")),
            ("Unlisted feature", Args("打开设置", "feature", "voice?fixture=1")),
            ("Unexpected app for a non-action", Args(alternatives, "ask", question, "画图")),
            ("Unexpected text for stop", Args("停下", "stop", "click")),
            ("Invented app", Args(LocalWords, "act", app: "计算器")),
            ("Fixture key repeated in transcript", Args("重复 " + key, "ignore")),
            ("Fixture key repeated in answer", Args("请回答", "answer", "示例-" + key)),
            ("Fixture key repeated in app", Args(LocalWords, "act", app: key))
        })
            Reject(label + " is rejected", raw);

        NoAction("Correction cannot authorize the abandoned target", Args(correction, "follow", app: "记事本"));
        NoAction("Unresolved alternatives cannot authorize an action", Args(alternatives, "act", app: "画图"));
        NoAction("A negative transcript cannot authorize the negated action", Args("不要打开记事本", "act", app: "记事本"));
    }

    static void IntakeChecks(string provider, SpeechRoute route, SpeechRoute localRoute)
    {
        void Case(string label, Func<bool> check) => Check("[" + provider + "] " + label, check);
        Case("Only-local route dispatches the local transcript once", () =>
            Dispatches(localRoute, LocalWords, () => throw new InvalidOperationException(), null, localOnly: true));
        if (route == null)
        {
            Case("Live intake fixture requires an eligible speech route", () => false);
            return;
        }
        Case("Missing live result falls back to the local transcript once", () =>
            Dispatches(route, LocalWords, () => null, null, localOnly: true));
        Case("An invalid live decision falls back to the local transcript once", () =>
            Dispatches(route, LocalWords, () => Planner.AudioDecision(Args(LocalWords, "act", app: "画图"), route.Key),
                null, localOnly: true));
        Case("Explicit withdrawal declines without replaying the local transcript", () =>
            Dispatches(route, LocalWords, () => SpeechDecision.Withdrawn, null, declined: true));
        Case("Matching live and local transcripts retain the live action", () =>
            Dispatches(route, LocalWords, () => Planner.AudioDecision(Args(LocalWords, "act", app: "记事本"), route.Key), "act"));
        Case("Missing local negation in the live transcript drops the live action", () =>
            Dispatches(route, "只看预览，不要点击", () => Planner.AudioDecision(Args("点击预览", "act"), route.Key), null));
        Case("An omitted last-moment correction falls back to local words", () =>
            Dispatches(route, "不对，先别点保存", () => Planner.AudioDecision(Args("点击保存", "act"), route.Key), null));
        Case("Conflicting digits request clarification", () =>
            Dispatches(route, "输入 12", () => Planner.AudioDecision(Args("输入 21", "act"), route.Key), "ask"));
    }

    static bool Dispatches(SpeechRoute route, string local, Func<SpeechDecision> reply, string op, bool localOnly = false, bool declined = false)
    {
        long clock = 0;
        int opened = 0, committed = 0;
        var phrases = new List<SpokenPhrase>();
        Func<Func<CancellationToken, Task>, Action<string>, ISpeechTurn> open = null;
        if (route != null)
            open = (_, __) =>
            {
                opened++;
                return new FixtureTurn(() => { committed++; return reply(); });
            };
        using var intake = new SpeechIntake(open, (_, __) => Task.CompletedTask, _ => { }, (_, __) => { },
            phrases.Add, _ => { }, () => true, () => clock);

        // Three synthetic 20 ms frames at amplitude 1024 establish speech onset.
        var pcm = new byte[SpeechIntake.FrameBytes];
        for (int i = 1; i < pcm.Length; i += 2) pcm[i] = 4;
        for (int i = 0; i < 3; i++)
        {
            clock += 20;
            intake.Samples(pcm, 0, pcm.Length);
        }
        intake.Recognized(local);
        clock += 500;
        intake.Poll();
        intake.Poll();
        if (phrases.Count != 1 || intake.LocalOnly != localOnly || (route == null ? opened != 0 : committed != 1))
            return false;
        var phrase = phrases[0];
        return phrase.Local == local && phrase.Declined == declined && phrase.Live?.Intent.Kind == op &&
            (op == null || phrase.Live.Words == local) &&
            (op != "ask" || (phrase.Live.Intent.App == "" && !string.IsNullOrWhiteSpace(phrase.Live.Intent.Text)));
    }

    sealed class FixtureTurn : ISpeechTurn
    {
        readonly Func<SpeechDecision> reply;
        readonly TaskCompletionSource<SpeechDecision> result = new TaskCompletionSource<SpeechDecision>();
        internal FixtureTurn(Func<SpeechDecision> reply) { this.reply = reply; }
        public bool Ready => true;
        public Task<SpeechDecision> Completion => result.Task;
        public bool Feed(byte[] _) => true;
        public void Commit()
        {
            try { result.SetResult(reply()); }
            catch (InvalidDataException error) { result.SetException(error); }
            catch (InvalidOperationException error) { result.SetException(error); }
        }
        public void Dispose() => result.TrySetCanceled();
    }

    static string Args(string words, string op, string text = "", string app = "") => Json.Dump(new { words, op, text, app });

    static bool IsDecision(SpeechDecision decision, string words, string op, string text, string app) =>
        decision != null && decision != SpeechDecision.Withdrawn && decision.Words == words &&
        decision.Intent.Kind == op && decision.Intent.Text == text && decision.Intent.App == app;

    static bool RejectsAudio(string raw, string key, bool allowNonAction = false)
    {
        try
        {
            var decision = Planner.AudioDecision(raw, key);
            return allowNonAction && (decision.Intent.Kind == "ask" || decision.Intent.Kind == "wait" || decision.Intent.Kind == "ignore");
        }
        catch (InvalidDataException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    static void Check(string label, Func<bool> test)
    {
        try
        {
            if (test()) { passed++; return; }
        }
        catch (Exception error)
        {
            label += " (unexpected " + error.GetType().Name + ")";
        }
        failed++;
        Console.WriteLine("FAIL {0}", label);
    }
}
