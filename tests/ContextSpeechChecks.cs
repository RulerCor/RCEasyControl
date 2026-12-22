using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Outcome = ContextSpeech.Outcome;
using Reason = ContextSpeech.Reason;

internal static class ContextSpeechChecks
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Action[] checks = { Exact, Mandarin, English, FillValue, Evidence, Restricted, Ambiguous, Authorization,
            Freshness, HintPrivacy, ParallelScans };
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
        Console.WriteLine("控件名称纠错：" + checks.Length + " 组通过。");
        if (args.SequenceEqual(new[] { "--replay" }))
        {
            try
            {
                Replay();
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        }
        return 0;
    }

    private static void Exact()
    {
        var view = Travel();
        var context = Capture(view);
        foreach (string words in new[] { "点击查询", "请选择直达。", "在目的地输入上海", "select 直达", "在 「目的地」 输入 上海" })
            Status(context, words, Outcome.Exact);
        var format = Offer(context, "点 击 查 询", "查询", 1, Reason.LabelFormatting);
        Choose(context, format, view, "按下 「查询」");
        Require(Spoken.TryConvert("选择直答", out string legacy) && legacy == "选择 直答", "旧口语解析应仍给出原目标");
    }

    private static void Mandarin()
    {
        var view = Travel(Item(4, "筛选", "press"), Item(5, "上海站点", "press"), Item(6, "蓝牙设备", "toggle"),
            Item(7, "倒序排列", "toggle"), Item(8, "城市列表", "select"));
        var context = Capture(view);
        Choose(context, Offer(context, "选择直答", "直达", 3, Reason.MandarinHomophone), view, "选择 「直达」");
        Choose(context, Offer(context, "点击筛旋", "筛选", 4, Reason.MandarinHomophone), view, "按下 「筛选」");
        Offer(context, "点击桑海站点", "上海站点", 5, Reason.MandarinNearSound);
        Offer(context, "切换难牙设备", "蓝牙设备", 6, Reason.MandarinNearSound);
        Offer(context, "选择陈市列表", "城市列表", 8, Reason.MandarinNearSound);
        Status(context, "切换支付宝", Outcome.Rejected);
        Status(context, "选择长途", Outcome.NoMatch);
        Status(context, "选择直", Outcome.NoMatch);
        Status(Capture(Fixture(Item(1, "达", "select"))), "选择答", Outcome.NoMatch);
        Status(Capture(Fixture(Item(1, "城市", "select"))), "选择成事", Outcome.Ambiguous);
    }

    private static void English()
    {
        var view = Fixture(Item(1, "Filter Results", "press"), Item(2, "Preview Items", "select"),
            Item(3, "Destination", "set"), Item(4, "Panel A", "toggle"), Item(5, "History", "press"));
        var context = Capture(view);
        Status(context, "click FILTER RESULTS", Outcome.Exact);
        Choose(context, Offer(context, "please click Filtar Results", "Filter Results", 1, Reason.EnglishSpelling),
            view, "按下 「Filter Results」");
        Offer(context, "select Preveiw Items", "Preview Items", 2, Reason.EnglishSpelling);
        Offer(context, "press Historyy", "History", 5, Reason.EnglishSpelling);
        Choose(context, Offer(context, "set Destinaton to Hong Kong", "Destination", 3, Reason.EnglishSpelling),
            view, "在 「Destination」 输入 Hong Kong");
        Offer(context, "enter 007 into Destinaton", "Destination", 3, Reason.EnglishSpelling);
        Status(context, "toggle Panel B", Outcome.NoMatch);
        Status(context, "click Filtar Resultz", Outcome.NoMatch);
        Status(context, "click Filter", Outcome.NoMatch);
    }

    private static void FillValue()
    {
        var view = Travel();
        var context = Capture(view);
        Choose(context, Offer(context, "在目的低输入上 海007", "目的地", 2, Reason.MandarinHomophone),
            view, "在 「目的地」 输入 上 海007");
        Choose(context, Offer(context, "把目地地填成AbC 008", "目的地", 2, Reason.MandarinHomophone),
            view, "在 「目的地」 输入 AbC 008");
        Require(context.Assess("在目的低输入一二三四").Suggestion == null, "数字折叠时应保留原话");
        Require(context.Assess("在目的低输入上海!").Suggestion == null, "填写值末尾的标点存在歧义时应保留原话");
        Require(context.Assess("在目的低输入上海，然后点击查询").Suggestion == null, "不要只修复组合指令的局部");
        Status(context, "在目的低输入银行卡密码", Outcome.Rejected);
        Status(context, "输入上海", Outcome.Ambiguous);
    }

    private static void Evidence()
    {
        var view = Travel(Item(4, "换乘", "select"));
        var context = Capture(view);
        Status(context, "谴责直达", Outcome.Unsupported);
        Offer(context, "谴责直达", "直达", 3, Reason.RecognitionAlternative, "选择直达");
        Offer(context, "选择直答", "直达", 3, Reason.RecognitionAlternative, "选择直达");
        Status(context, "讲解直达", Outcome.Unsupported, "选择直达");
        Status(context, "谴责直答", Outcome.Unsupported, "选择直达");
        Status(context, "选择直答", Outcome.Ambiguous, "选择换乘");
        Status(context, "谴责直达", Outcome.Ambiguous, "选择直达", "选择换乘");
        Status(context, "选择直答", Outcome.Rejected, "不要选择直达");
        Status(context, "在目的低输入上海", Outcome.Ambiguous, "在目的地输入杭州");
        Status(context, "点击查询", Outcome.Ambiguous, "选择直达");
        Status(context, "点击查询", Outcome.Rejected, "点击查询", "点击查询", "点击查询", "点击查询", "点击查询", "点击查询");
    }

    private static void Restricted()
    {
        var context = Capture(Travel(Item(4, "DeleteAccount", "press"), Item(5, "列表页", "select")));
        foreach (string words in new[] { "不要选择直答", "选择直答吧", "点击查询？", "许可能选直达", "选择直答或者换乘",
            "选择直答\u202e", "选择直答\n", "点击DeleteAccount", "选择不确定", "never select 直达", "选择直答或是列表页",
            "切换直答但是别点", "选择猜测…", new string('查', 241), "选择直\ud800答" })
            Status(context, words, Outcome.Rejected);
        foreach (string words in new[] { "选择#3", "拖动@200,300", "在第2个输入框输入上海" })
            Status(context, words, Outcome.Unsupported);
        Status(context, "选择这个选项", Outcome.Rejected);
        Status(context, "选择直答然后点击查询", Outcome.Ambiguous);
        Status(context, "切换列标页", Outcome.Rejected);
    }

    private static void Ambiguous()
    {
        var view = Travel(Item(4, "直达", "press"), Item(5, "Filter", "press"), Item(6, "FILTER", "press"));
        var context = Capture(view, 1, 2, 3, 5);
        Status(context, "选择直达", Outcome.Ambiguous);
        Status(context, "选择直答", Outcome.Ambiguous, "选择直达");
        Status(context, "click Filtre", Outcome.Ambiguous);
        var near = Capture(Fixture(Item(1, "查询", "press"), Item(2, "查寻", "press")), 1);
        Status(near, "点击查巡", Outcome.Ambiguous);
        Status(near, "点击查巡", Outcome.Ambiguous, "点击查询");
        Status(near, "点击查询", Outcome.Ambiguous);
        var spaced = Capture(Fixture(Item(1, "蓝牙 设备", "toggle"), Item(2, "蓝牙设备", "toggle")), 1);
        Status(spaced, "切换蓝牙设备", Outcome.Ambiguous);
        var margin = Capture(Fixture(Item(1, "桑海", "select"), Item(2, "上海", "select")));
        Status(margin, "选择桑亥", Outcome.Ambiguous);
    }

    private static void Authorization()
    {
        var view = Travel(Item(4, "筛选", "press"), Item(5, "列表页", "select"), Item(6, "备注", "set"));
        view.items[3].nativeName = "筛选并提交";
        view.items[4].direct = false;
        view.items[5].richClass = "FixtureRichEdit";
        var context = Capture(view, 2, 4, 5, 6);
        Status(context, "选择直答", Outcome.Rejected);
        Status(context, "点击筛旋", Outcome.Rejected);
        Status(context, "选择列标页", Outcome.Rejected);
        Status(context, "在备住输入上海", Outcome.Rejected);
        Require(ContextSpeech.Capture(view, null) == null && ContextSpeech.Capture(view, Array.Empty<int>()) == null,
            "没有明确授权，应关闭上下文提议");
        view.items[4].id = 3;
        Require(ContextSpeech.Capture(view, new[] { 2 }) == null, "编号不唯一的快照应拒绝");
    }

    private static void Freshness()
    {
        var view = Travel();
        var context = Capture(view);
        var suggestion = Offer(context, "选择直答", "直达", 3, Reason.MandarinHomophone);
        Require(!context.TryChoose(suggestion, Travel(), Ids(view), out _), "快照改变后候选应失效");
        Require(!Capture(view).TryChoose(suggestion, view, Ids(view), out _), "其它听写会话不能接受旧候选");
        Require(!context.TryChoose(suggestion, view, new[] { 1, 2 }, out _), "撤回授权后候选应失效");
        var before = view.target;
        view.target = new Target();
        Require(!context.TryChoose(suggestion, view, Ids(view), out _), "目标改变后候选应失效");
        view.target = before;
        view.items[2].rid = "replacement";
        Require(!context.TryChoose(suggestion, view, Ids(view), out _), "控件身份改变后候选应失效");
        view.items[2].rid = "fixture-3";
        view.items.Add(Item(4, "直达", "press"));
        Require(!context.TryChoose(suggestion, view, Ids(view), out _), "出现新的重名控件时应重新评估");
        view.truncated = true;
        Require(ContextSpeech.Capture(view, Ids(view)) == null, "不完整快照应拒绝");
        view.truncated = false;
        view.created = DateTime.UtcNow.AddMinutes(-3);
        Require(ContextSpeech.Capture(view, Ids(view)) == null, "过期快照应拒绝");
    }

    private static void HintPrivacy()
    {
        var view = Travel(Item(4, "私有夹具", "press"), Item(5, "验证码", "press"), Item(6, "直达", "toggle"));
        var hints = Capture(view, 1, 2, 3, 5).RecognitionPhrases();
        Require(hints.SequenceEqual(new[] { "点击查询", "按下查询", "click 查询" }), "提示只能来自唯一、获准的安全控件");
        Require(Capture(Travel()).RecognitionPhrases().Contains("选择直达"), "应提供已授权选项的识别短语");
    }

    private static void ParallelScans()
    {
        const string stations = "城池园林山区乡村镇桥街道码头河湖海湾";
        var view = Travel(Enumerable.Range(4, Desktop.MaxItems - 3)
            .Select(i => Item(i, new string(new[] { stations[i / stations.Length], stations[i % stations.Length] }), "press")).ToArray());
        var context = Capture(view);
        Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 2 }, i =>
            Require(context.Assess(i % 2 == 0 ? "选择直答" : "点击查询").Status == (i % 2 == 0 ? Outcome.Suggestion : Outcome.Exact),
                "共享快照的并发匹配应一致"));
        var ms = new List<double>();
        for (int i = 0; i < 160; ++i)
        {
            long start = Stopwatch.GetTimestamp();
            Require(context.Assess("选择直答").Status == Outcome.Suggestion, "满控件快照应可匹配");
            ms.Add((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
        }
        ms.Sort();
        Console.WriteLine("240 控件，热匹配耗时中位数 {0:F3} ms，P95 {1:F3} ms。", ms[79], ms[151]);
    }

    private static void Replay()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        var view = Travel();
        var context = Capture(view);
        var counts = new Dictionary<string, int>();
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            string[] sample = line.Split('\t');
            Require(sample.Length == 5 && (sample[0] == "windows" || sample[0] == "enhanced"), "预跑明细格式错误");
            var result = context.Assess(sample[4]);
            string draft = null;
            if (result.Status == Outcome.Exact)
                Require(Spoken.TryConvert(sample[4], out draft), "原话必须能生成草稿");
            else if (result.Status == Outcome.Suggestion)
                Require(context.TryChoose(result.Suggestion, view, Ids(view), out draft), "测试选择后必须能生成草稿");
            if (draft != null)
            {
                var step = Desktop.Parse(view, Instruction.Compile(draft).Single().source);
                Require(step.id.ToString() == sample[1] && step.op == sample[2] && step.text == sample[3], "预跑语义对照不符");
            }
            string group = sample[0] + " " + result.Status;
            counts.TryGetValue(group, out int count);
            counts[group] = count + 1;
        }
        Require(counts.Count > 0, "请输入合成语音的预跑结果");
        foreach (var count in counts.OrderBy(entry => entry.Key))
            Console.WriteLine("预跑转写复核 {0} {1} 条", count.Key, count.Value);
    }

    private static Item Item(int id, string name, string op) =>
        new Item { id = id, name = name, op = op, direct = true, rid = "fixture-" + id };

    private static View Fixture(params Item[] items) => new View { target = new Target(), items = items.ToList() };
    private static View Travel(params Item[] extra) => Fixture(new[]
        { Item(1, "查询", "press"), Item(2, "目的地", "set"), Item(3, "直达 [已选]", "select") }.Concat(extra).ToArray());
    private static int[] Ids(View view) => view.items.Select(item => item.id).ToArray();
    private static ContextSpeech Capture(View view, params int[] ids) => ContextSpeech.Capture(view, ids.Length == 0 ? Ids(view) : ids) ??
        throw new Exception("夹具未创建快照");

    private static void Status(ContextSpeech context, string words, Outcome expected, params string[] alternatives)
    {
        var actual = context.Assess(words, alternatives);
        Require(actual.Status == expected && actual.Suggestion == null, "「" + words + "」预期 " + expected + "，实际 " + actual.Status);
    }

    private static ContextSpeech.Candidate Offer(ContextSpeech context, string words, string name, int id, Reason basis, params string[] alternatives)
    {
        var result = context.Assess(words, alternatives);
        var candidate = result.Suggestion;
        Require(result.Status == Outcome.Suggestion && candidate != null && candidate.Name == name && candidate.ControlId == id &&
            candidate.Basis == basis && candidate.Explanation.Length > 0,
            "「" + words + "」的候选或理由有误，得到 " + result.Status + " " + candidate?.Basis);
        return candidate;
    }

    private static void Choose(ContextSpeech context, ContextSpeech.Candidate candidate, View view, string expected)
    {
        Require(context.TryChoose(candidate, view, Ids(view), out string draft) && expected == draft,
            "采用候选应生成预期草稿，实际为「" + draft + "」");
        var step = Desktop.Parse(view, Instruction.Compile(draft).Single().source);
        Require(step.id == candidate.ControlId && step.op == candidate.Operation, "现有草稿解析器必须绑定同一个控件");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
