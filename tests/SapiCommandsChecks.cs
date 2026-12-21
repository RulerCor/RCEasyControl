using System;
using System.Linq;
using System.Speech.Recognition;
using System.Threading;

internal static class SapiCommandsChecks
{
    private static int Main()
    {
        try
        {
            var hints = SapiCommands.Hints(new[]
            {
                Control(2, "set", "备注"), Control(3, "press", "筛选"), Control(4, "toggle", "仅显示可用 [Off]"),
                Control(5, "", "状态"), Control(6, "set", "只读字段", "验证码"), Control(7, "press", "保存"),
                Control(8, "set", "同名"), Control(9, "press", "同名"), Control(10, "set", "Host IP"), Control(11, "", "筛选")
            });
            var typed = hints.Where(SapiCommands.IsContextHint).ToArray();
            Require(typed.Length == 3, "Only unique safe action controls should be encoded for SAPI context.");
            Require(hints.Contains("在Host IP输入"), "A non-Chinese ordinary label was removed from phrase hints.");
            Require(!hints.Any(hint => hint.Contains("验证码") || hint.Contains("只读字段") || hint.Contains("保存")),
                "A sensitive field or action was included in the hints.");
            var context = SapiCommands.FromHints(typed);
            Require(context != null, "A snapshot with a valid field should enable context.");
            CheckHintIsolation(hints);
            CheckDraft(context);
            CheckAgreement();
            CheckGrammar(context);
            Console.WriteLine("PASS SAPI context hints, draft guard, value agreement and grammar load");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void CheckHintIsolation(string[] provided)
    {
        using (var voice = new PilotVoice(_ => new HintCapture(), TimeSpan.FromSeconds(3)))
        {
            var hints = provided.Where(SapiCommands.IsContextHint).Concat(new[] { " 示例！ ", "示例", null }).ToArray();
            string text = voice.ListenAsync("zh-CN", CancellationToken.None, false, null, hints).GetAwaiter().GetResult();
            Require(text == "draft", "ordinary session did not produce a draft");
        }
    }

    private static void CheckDraft(SapiCommands context)
    {
        const string payload = "杭州 A-001  02";
        string text = "把备注甜橙" + payload + "，然后点击筛选";
        string corrected = context.Correction(text);
        Require(corrected == "把备注填成" + payload + "，然后点击筛选", "The edit changed the free value or clause order.");
        Require(Spoken.TryConvert(corrected, out string script) && script == "在 「备注」 输入 " + payload + "\n点击 筛选",
            "The accepted transcript did not produce the expected editable draft.");
        Require(context.Correction("在第二个输入矿输入苏州然后切换仅显示可用") == "在第二个输入框输入苏州然后切换仅显示可用",
            "A spoken ordinal did not map to the read writable control.");

        foreach (string refused in new[]
        {
            "别把备注甜橙杭州", "把备注甜橙杭州然后不要点击筛选", "如果把备注甜橙杭州", "把备注甜橙杭州吗",
            "把备注甜橙验证码一二三", "把备注甜橙登录密码六七八", "把备注甜橙杭州然后点击保存",
            "把其他字段甜橙杭州", "把同名甜橙杭州", "把只读字段甜橙杭州", "把备注甜橙杭州然后点击其他窗口",
            "把备注甜橙杭州然后点击仅显示可用", "在第三个输入矿输入杭州", "在备注收入统计报表",
            "把备注填成杭州", "闲聊把备注甜橙杭州", "把备注甜橙味饮料这几个字读一下", "把备注甜橙「杭州」", ""
        })
            Require(context.Correction(refused) == null, "Unexpected correction: " + refused);
    }

    private static void CheckAgreement()
    {
        Require(SapiCommands.ValueAgrees("把备注甜橙杭州", new[] { "把备注甜橙杭州", "把备注田成杭州", "把备注田成黄州" }),
            "A stable single value was not recognized across close alternatives.");
        Require(!SapiCommands.ValueAgrees("把备注甜橙杭州", new[] { "把备注甜橙杭州", "把备注甜橙黄州" }),
            "Tied literal candidates allowed a correction.");
        string chain = "把备注甜橙一二三然后点击筛选";
        Require(!SapiCommands.ValueAgrees(chain, new[] { chain, "把备注填成123然后点击筛选" }),
            "A conflicting value allowed a chained correction.");
        Require(SapiCommands.ValueAgrees(chain, new[] { chain, "把备注填成一二三然后点击筛选" }),
            "The chained value was not compared separately from its command prefix.");
    }

    private static void CheckGrammar(SapiCommands context)
    {
        if (!PilotVoice.Languages().Contains("zh-CN"))
        {
            Console.WriteLine("SKIP grammar load (no zh-CN desktop recognizer)");
            return;
        }
        using (var engine = new SpeechRecognitionEngine(System.Globalization.CultureInfo.GetCultureInfo("zh-CN")))
        {
            engine.LoadGrammar(new DictationGrammar());
            engine.LoadGrammar(context.CreateGrammar());
            Require(engine.Grammars.Count == 2, "The context grammar must coexist with open dictation.");
        }
    }

    private static Item Control(int id, string op, string name, string nativeName = null) =>
        new Item { id = id, op = op, name = name, nativeName = nativeName };

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class HintCapture : PilotVoice.IRecognitionSession
    {
        public bool Start(bool hold, Action<string> partial, string[] hints, Func<bool> canStart, Action<string, Exception> completed)
        {
            Require(hints.SequenceEqual(new[] { "示例" }), "Context hints leaked into ordinary phrase matching.");
            completed("draft", null);
            return true;
        }

        public void Finish()
        {
        }
        public void Cancel()
        {
        }
        public void Dispose()
        {
        }
    }
}
