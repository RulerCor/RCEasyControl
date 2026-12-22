using System;
using System.Linq;
using System.Text;
using Outcome = ContextSpeech.Outcome;
using Reason = ContextSpeech.Reason;

internal static class SpeechDisambiguationChecks
{
    public static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Action[] checks = { LiteralCollisions, LiteralWithNoise, FillAlternatives, SemanticVeto, ExplicitNumber,
            ManualPreview, Revalidation, FinalEvidence, ReviewEvidence };
        foreach (var check in checks)
        {
            try
            {
                check();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(check.Method.Name + " 未通过：" + error.Message);
                return 1;
            }
        }
        Console.WriteLine("听写歧义与安全选择：" + checks.Length + " 组通过。");
        return 0;
    }

    private static void LiteralCollisions()
    {
        var labels = Fixture(Row(1, "花园径道", "select"), Row(2, "华源镜岛", "toggle"));
        Check(ContextSpeech.Capture(labels, new[] { 1 }), "选择花园径道", Outcome.Ambiguous);
        var single = Fixture(Row(3, "舟"), Row(4, "州", direct: false));
        Check(Context(single), "点击舟", Outcome.Ambiguous);
        var near = Fixture(Row(5, "联动面板"), Row(6, "年动面板"));
        Check(Context(near), "按下联动面板", Outcome.Ambiguous);
        Check(Context(near), "按下联动面板", Outcome.Ambiguous, "按下联动面版");
        var repeated = Fixture(Row(7, "Atlas Grid", "press"), Row(8, "Ａｔｌａｓ Grid", "set"));
        Check(Context(repeated), "click Atlas Grid", Outcome.Ambiguous);
        Require(!Context(repeated).RecognitionPhrases().Any(phrase => phrase.Contains("Atlas")), "重名不应进入辅助识别短语");
    }

    private static void LiteralWithNoise()
    {
        var view = Fixture(Row(1, "索引面板"), Row(2, "调色工具"));
        var context = Context(view);
        const string raw = "请按下索引面板";
        Check(context, raw, Outcome.Exact, "按下 索引面板");
        Choose(context, view, raw, "#1", Reason.LiteralWithNoise, "按下索影面板", "晴按下索引面板", "按下便签预览");
        Choose(context, view, "点击索引面板", "#1", Reason.LiteralWithNoise, ".己索引面板");
        Check(context, raw, Outcome.Ambiguous, "按下调色工具");
        Check(context, raw, Outcome.Ambiguous, "按下调色工巨");
        Check(context, raw, Outcome.Ambiguous, "使用索引面板");
        Check(context, raw, Outcome.Ambiguous, ".改索引面板");
        Check(context, "按下索引面版", Outcome.Ambiguous, "按下便签预览");
    }

    private static void FillAlternatives()
    {
        var view = Fixture(Row(1, "线路备注", "set"), Row(2, "行程摘要", "set"));
        var context = Context(view);
        const string raw = "在线路备注输入湖 畔009";
        var result = context.Assess(raw, new[] { "在线路贝注输入湖 畔009", "再线路备注输入湖 畔009", "在合计金额输入湖 畔009" });
        Require(result.Suggestion?.Value == "湖 畔009" && result.Suggestion.Basis == Reason.LiteralWithNoise &&
            context.TryChoose(result.Suggestion, view, Ids(view), out var draft) && draft == "在 「线路备注」 输入 湖 畔009",
            "采用候选时必须保留首选填写值的原始空格");
        Check(context, raw, Outcome.Ambiguous, "在线路贝注输入湖畔009");
        Check(context, raw, Outcome.Ambiguous, "在行程摘要输入湖 畔009");
        Check(context, raw, Outcome.Ambiguous, "再线路备注输入海 畔009");
        Check(context, raw, Outcome.Rejected, "在线路备注输入凭据");
        Check(context, raw, Outcome.Ambiguous, "点击便签页");
    }

    private static void SemanticVeto()
    {
        var context = Context(Fixture(Row(1, "索引面板"), Row(2, "分类视图", "select")));
        foreach (string words in new[] { "先別按下索引面板", "按下索引面板等等", "点击索引面板，我的意思是分类视图",
            "按下索引面板更正", "click Index Panel actually", "点击索引面板，选择分类视图？" })
        {
            Check(context, words, Outcome.Rejected);
            Check(context, "按下索引面板", Outcome.Rejected, "按下索影面板", words);
        }
        Check(context, "按下索引面板", Outcome.Rejected, "点击提交索引");
        Check(context, "按下索引面板", Outcome.Ambiguous, "选择分类视图");
        Check(context, "点击 @20,30", Outcome.Rejected);
        Check(context, "按键 #2 Ctrl+A", Outcome.Rejected);
        Check(context, "按下索引面板，然后选择分类视图", Outcome.Ambiguous,
            "点击索引面板，然后选择分类视图");
        Check(context, "按下索引面板，然后选择分类视图", Outcome.Unsupported);
    }

    private static void ExplicitNumber()
    {
        var privateName = Row(10, "索引面板");
        privateName.nativeName = "上传草稿";
        var view = Fixture(Row(2, "地图缩略图"), Row(3, "常用页", "toggle"),
            Row(8, "提交预览"), Row(9, "标尺", direct: false), privateName);
        var context = Context(view);
        foreach (string words in new[] { "点击第八个按钮", "press #8", "点击 #9", "按下第十个按钮",
            "点击 #3", "点击第2个按钮，然后按下 #8" })
            Check(context, words, Outcome.Rejected);
        Check(context, "点击 #2", Outcome.Unsupported);
        Check(context, "点击第二个按钮", Outcome.Unsupported);
        Check(context, "点击第二个按钮", Outcome.Ambiguous, "点击第八个按钮");
        Check(ContextSpeech.Capture(view, new[] { 3 }), "点击第二个按钮", Outcome.Rejected);
        Require(ContextSpeech.UnverifiedOriginal("点击第二个按钮", null) &&
            ContextSpeech.UnverifiedOriginal("在 #2 输入 页签", Array.Empty<string>()),
            "没有控件范围时不应直接整理识别出的编号");
    }

    private static void ManualPreview()
    {
        var view = Fixture(Row(4, "历史预览"));
        var scope = Context(view);
        const string raw = "点击历史预览";
        Check(scope, raw, Outcome.Exact);
        var result = scope.Assess(raw, requireChoice: true);
        Require(result.Suggestion?.Basis == Reason.LiteralLabel && result.KeepsOriginal &&
            scope.TryChoose(result.Suggestion, view, Ids(view), out var draft) && draft == "按下 「历史预览」",
            "仅本次预查的字面命中必须经过手选");
        Require(scope.Assess("按下 #4", requireChoice: true).KeepsOriginal, "仅预查不能直接整理编号");
    }

    private static void Revalidation()
    {
        var view = Fixture(Row(1, "索引面板"), Row(2, "调色工具"));
        var scope = Context(view);
        var candidate = scope.Assess("按下索引面板", new[] { "按下索影面板" }).Suggestion;
        Require(candidate != null && scope.TryChoose(candidate, view, Ids(view), out _), "夹具应能手选");
        Require(!scope.TryChoose(candidate, view, new[] { 1 }, out _), "授权范围改变应撤回手选");
        view.items[1].nativeName = "调色主题";
        Require(!scope.TryChoose(candidate, view, Ids(view), out _), "复核必须覆盖其他控件");
        view.items[1].nativeName = null;
        var fresh = Fixture(Row(1, "索引面板"), Row(2, "调色工具"));
        Require(scope.SameControls(Context(fresh)) && !scope.TryChoose(candidate, fresh, Ids(fresh), out _),
            "列表相同也不能把旧选择用于另一目标");
        fresh.items.Add(Row(3, "查看帮助"));
        Require(!scope.SameControls(Context(fresh)), "完整的可操作控件列表变化应阻止采用");
    }

    private static void ReviewEvidence()
    {
        var view = Fixture(Row(1, "索引面板"), Row(2, "分类视图", "select"));
        var context = Context(view);
        const string multi = "按下索引面板，然后选择分类视图";
        Require(context.Assess(multi).CanReview, "已手动读窗且控件名唯一的多步指令应可核对");
        Require(!context.Assess(multi, requireChoice: true).CanReview, "仅预查时禁止自动准备");
        Require(!context.Assess(multi, new[] { "按下索引面板，然后选择分类列表" }).CanReview,
            "多步有备选时禁止自动准备");
        foreach (string raw in new[] { "按下 #1", "按下 #1，然后选择分类视图",
            "按下索引面板，然后选择 #2", "请不要按下索引面板，然后选择分类视图",
            "按下索引面板，然后选择分类列表", "按下索引面版，然后选择分类视图" })
            Require(!context.Assess(raw).CanReview, "错误进入自动核对 " + raw);
        view.items[0].name = "索引预览";
        Require(!Context(view).Assess(multi).CanReview, "名称变动后必须阻止自动核对");
        view.created = DateTime.UtcNow.AddMinutes(-3);
        Require(Context(view) == null, "旧的手动读窗记录不可继续用于自动核对");
    }

    private static void FinalEvidence()
    {
        var evidence = new PilotVoice.FinalEvidence();
        evidence.Record("按下索引面板", .8f, () => new[] { ("按下索影面板", .79f), ("按下调色工具", .6f) });
        Require(evidence.TryGetSingle("按下索引面板", out var alternatives) && alternatives.SequenceEqual(new[] { "按下索影面板" }),
            "只能使用首选对应的近分备选");
        evidence.Record("不对", .81f, () => Array.Empty<(string, float)>());
        Require(evidence.Unusable && !evidence.TryGetSingle("按下索引面板", out alternatives) && alternatives.Count == 0,
            "分段纠正后旧的备选应失效");
        evidence = new PilotVoice.FinalEvidence();
        evidence.Record("按下索引面板", .8f, () => Enumerable.Range(1, 6).Select(i => ("按下标签" + i, .79f)));
        Require(evidence.Unusable && !evidence.TryGetSingle("按下索引面板", out _), "备选数量超限应保持原话");
    }

    private static Item Row(int id, string name, string op = "press", bool direct = true) =>
        new Item { id = id, name = name, op = op, direct = direct, rid = "fixture-" + id };

    private static View Fixture(params Item[] rows) => new View { target = new Target(), items = rows.ToList() };
    private static int[] Ids(View view) => view.items.Select(item => item.id).ToArray();
    private static ContextSpeech Context(View view) => ContextSpeech.Capture(view, Ids(view));

    private static void Check(ContextSpeech context, string raw, Outcome outcome, params string[] alternatives)
    {
        var result = context.Assess(raw, alternatives);
        Require(result.Status == outcome && result.Suggestion == null, "「" + raw + "」预期 " + outcome +
            "，实际为 " + result.Status + " " + result.Suggestion?.Basis);
    }

    private static void Choose(ContextSpeech context, View view, string raw, string id, Reason reason, params string[] alternatives)
    {
        var result = context.Assess(raw, alternatives);
        var option = result.Suggestion;
        Require(result.Status == Outcome.Suggestion && result.KeepsOriginal && option?.Basis == reason,
            "「" + raw + "」手选状态或理由不符，实际为 " + result.Status + " " + option?.Basis);
        Require(context.TryChoose(option, view, Ids(view), out var draft) &&
            ("#" + Desktop.Parse(view, draft).id) == id, "手选草稿必须绑定预期控件");
    }

    private static void Require(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException(label);
    }
}
