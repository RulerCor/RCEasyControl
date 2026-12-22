using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static IntentLead;

internal static class LeadChecks
{
    private static readonly (string text, RequestKind kind, string label)[] Phrases =
    {
        ("点击查询", RequestKind.LocateCandidate, "查询"),
        ("請 幫 我 點 擊 查 詢 按 鈕", RequestKind.LocateCandidate, "查詢"),
        ("嗯，先点一下「查询」按钮", RequestKind.LocateCandidate, "查询"),
        ("点击“票”", RequestKind.LocateCandidate, "票"),
        ("按下 Query", RequestKind.LocateCandidate, "Query"),
        ("click查询按钮", RequestKind.LocateCandidate, "查询"),
        ("COULD YOU CLICK THE Ｑｕｅｒｙ BUTTON PLEASE.", RequestKind.LocateCandidate, "Query"),
        ("tap 'Route settings'", RequestKind.LocateCandidate, "Route settings"),
        ("填写目的地", RequestKind.WarmUp, "目的地"),
        ("填写一下 Destination 字段", RequestKind.WarmUp, "Destination"),
        ("请在目的地里输入", RequestKind.WarmUp, "目的地"),
        ("麻烦把「目的地」填成苏州", RequestKind.WarmUp, "目的地"),
        ("在「目的地」輸入臺北", RequestKind.WarmUp, "目的地"),
        ("fill in the Destination field with Lyon", RequestKind.WarmUp, "Destination"),
        ("fill out Destination", RequestKind.WarmUp, "Destination"),
        ("set 目的地 to杭州", RequestKind.WarmUp, "目的地"),
        ("type Lyon into Destination", RequestKind.WarmUp, "Destination"),
        ("指给我看", RequestKind.ReadControls, null),
        ("給我看看", RequestKind.ReadControls, null),
        ("show me", RequestKind.ReadControls, null),
        ("list the controls", RequestKind.ReadControls, null),
        ("指给我看查询在哪里", RequestKind.LocateCandidate, "查询"),
        ("把查询指给我看", RequestKind.LocateCandidate, "查询"),
        ("筛选在哪儿？", RequestKind.LocateCandidate, "筛选"),
        ("show me where the Filters button is?", RequestKind.LocateCandidate, "Filters"),
        ("point me to the Query button", RequestKind.LocateCandidate, "Query"),
        ("where's the 目的地 field?", RequestKind.LocateCandidate, "目的地")
    };

    private static readonly string[] Ineligible =
    {
        null, "", " 	 ", "我在考虑怎么查询", "请问", "点击", "点击查", "click", "clickhouse",
        "点击这里", "点那个按钮", "点击第三个按钮", "click the button", "click that one", "click the",
        "点击「查询", "点击“查询」", "点击查询…", "click Query...", "点击查询？", "click Query maybe",
        "先别点击查询", "不要填目的地", "点击查询不对", "点击查询别查了", "查詢算了",
        "click Query no wait", "click Query nope", "click Query I mean Filters", "never click Query", "click Query don’t",
        "点击查询换筛选", "点击查询然后", "点击查询然后填写目的地", "填写目的地为上海点击查询",
        "点击查询按下筛选", "click Query and then click Filters", "switch to another window",
        "点击查询查询", "点击查询 查询 查询", "click Query Query", "click Route Settings Route Settings",
        "点击查询两次", "点击查询再点查询", "click Query again", "click Query 2x", "click Query twice",
        "click Query or Filters", "点击查询或筛选", "如果点查询", "点击查询吧", "show me where the", "set Destination today",
        "填", "set", "fill in", "fill with", "填写", "输入苏州", "type Lyon",
        "click Query\nFilters", "点\u200d击查询", "点击\ud800", "点击" + new string('甲', MaxHypothesisLength)
    };

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            Grammar();
            PrefixAndExpiry();
            UnknownAndProgress();
            NaturalCorrections();
            NegativeAndRepetition();
            Confidence();
            OrderingAndScope();
            Speed();
            Console.WriteLine("通过 8 组预览检查。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void Grammar()
    {
        foreach (var phrase in Phrases)
        {
            var lead = new IntentLead();
            Change preview = Prime(lead, phrase.text);
            Require(preview.Request == phrase.kind && preview.Label == phrase.label,
                "请求或标签错误：" + phrase.text + " / " + preview.Request + " / " + preview.Label);
            Withdrawn(lead, lead.End(), preview.Id, "正常结束");
        }
        foreach (string text in Ineligible)
        {
            var lead = new IntentLead();
            None(lead.Observe(text, 0, .98), "拒绝文本");
            None(lead.Tick(KnownStabilityMs), "误发预览：" + text);
        }
    }

    private static void PrefixAndExpiry()
    {
        var lead = new IntentLead();
        None(lead.Observe("点", 0, .94), "动词前缀");
        None(lead.Observe("点击", 40, .94), "裸动词");
        None(lead.Observe("点击查", 70, .94), "单字前缀");
        None(lead.Tick(200), "模糊前缀超时");
        None(lead.Observe("点击查询", 210, .94), "标签刚出现");
        None(lead.Tick(210 + KnownStabilityMs - 1), "尚未稳定");
        Change preview = lead.Tick(210 + KnownStabilityMs);
        Require(preview.Kind == EventKind.Preview && preview.Label == "查询" && lead.IsCurrent(preview.Id), "应显示查询");
        None(lead.Tick(210 + FreshnessMs - 1), "有效预览期间");
        Withdrawn(lead, lead.Tick(210 + FreshnessMs), preview.Id, "过期");
        None(lead.Tick(210 + FreshnessMs + 1), "不可重复撤回");
        None(lead.Observe("点击查询", 210 + FreshnessMs + 2, .97), "过期后的重复回调");
        None(lead.Tick(210 + FreshnessMs + 2 + KnownStabilityMs), "过期后重复文本不得复活");

        var overdue = new IntentLead();
        None(overdue.Observe("点击查询", 0, .94), "等待计时器");
        None(overdue.Tick(FreshnessMs), "延迟计时器不能补发过期结果");
        var fresh = new IntentLead();
        None(fresh.Observe("在目的地输入", 0, .94), "重现前的候选");
        None(fresh.Observe("在目的地输入苏州", FreshnessMs, .94), "长时间无更新要重新计时");
        Require(fresh.Tick(FreshnessMs + KnownStabilityMs).Request == RequestKind.WarmUp, "重新达到稳定窗口");
    }

    private static void UnknownAndProgress()
    {
        var lead = new IntentLead();
        None(lead.Observe("在目的地", 0), "尚无填写方向");
        None(lead.Observe("在目的地输入", 40), "刚出现填写方向");
        None(lead.Tick(40 + KnownStabilityMs), "未知分数采用更长窗口");
        None(lead.Observe("在目的地输入苏", 190, .96), "真实扩展时仍保留保守窗口");
        Change preview = lead.Observe("在目的地输入苏州", 40 + UnknownStabilityMs, .96);
        Require(preview.Kind == EventKind.Preview && preview.Request == RequestKind.WarmUp && preview.Label == "目的地",
            "填写预览只给出字段标签");
        Withdrawn(lead, lead.Observe("在目的地输入杭州", 280, .96), preview.Id, "只改填写值也撤回");
        None(lead.Tick(280 + KnownStabilityMs - 1), "改口后重新稳定");
        Change revised = lead.Tick(280 + KnownStabilityMs);
        Require(revised.Kind == EventKind.Preview && revised.Id != preview.Id && revised.Label == preview.Label,
            "修订后使用新编号，仍只给出字段标签");
    }

    private static void NaturalCorrections()
    {
        var lead = new IntentLead();
        Change first = Prime(lead, "click Query");
        Withdrawn(lead, lead.Observe("click Query, actually Filter", 200, .96), first.Id, "自然改口");
        None(lead.Tick(325), "带明确改口的整句持续抑制");
        None(lead.Observe("click Filters", 370, .94), "识别器改成完整新句");
        Change second = lead.Tick(370 + KnownStabilityMs);
        Require(second.Kind == EventKind.Preview && second.Label == "Filters" && second.Id > first.Id, "新目标可独立预览");
        Withdrawn(lead, lead.Observe("填写目的地", 520, .96), second.Id, "意图及语种切换");
        Change third = lead.Tick(520 + KnownStabilityMs);
        Require(third.Kind == EventKind.Preview && third.Request == RequestKind.WarmUp && third.Label == "目的地", "切换后重新稳定");
        Withdrawn(lead, lead.Observe("在目的地", 690, .96), third.Id, "识别回滚为未完成前缀");
        None(lead.Tick(850), "回滚后无可预览语句");

        var revision = new IntentLead();
        None(revision.Observe("点击查询", 0, .99), "首次候选");
        None(revision.Observe("点击筛选", 119, .99), "临界点前改写目标");
        None(revision.Tick(120), "旧目标的计时不能提前发布新目标");
        Require(revision.Tick(119 + KnownStabilityMs).Label == "筛选", "按修订时刻计算稳定窗口");
    }

    private static void NegativeAndRepetition()
    {
        foreach (string revision in new[] { "点击查询不要点", "点击查询, no", "点击查询点击查询", "点击查询再点一次", "点击查询，切换到列表", "", null })
        {
            var lead = new IntentLead();
            Change preview = Prime(lead, "点击查询");
            Withdrawn(lead, lead.Observe(revision, 200, .98), preview.Id, "追加否定、重复、切换或文本清空");
            None(lead.Tick(200 + KnownStabilityMs), "无重新显示：" + revision);
        }

        var repeat = new IntentLead();
        Change first = Prime(repeat, "click Query");
        Withdrawn(repeat, repeat.Observe("please CLICK   Query.", 200, .99), first.Id, "相同假设带格式变化");
        None(repeat.Observe("click Query", 260, .99), "连续重复");
        None(repeat.Tick(390), "连续重复不恢复");

        var pending = new IntentLead();
        None(pending.Observe("点击查询", 0, .99), "候选");
        None(pending.Observe("点击查询", 40, .99), "稳定前重复");
        None(pending.Tick(40 + KnownStabilityMs), "重复不算稳定证据");
    }

    private static void Confidence()
    {
        foreach (double score in new[] { 0, MinimumConfidence - .01, double.NaN, double.NegativeInfinity, double.PositiveInfinity, 1.01 })
        {
            var lead = new IntentLead();
            Change preview = Prime(lead, "填写目的地");
            Withdrawn(lead, lead.Observe("填写始发地", 170, score), preview.Id, "分数过低或无效");
            None(lead.Tick(330), "低分改词不重新发布");
            None(lead.Observe("填写始发地", 340, .99), "低分后的同一快照仍是重复");
            None(lead.Tick(500), "只靠相同快照的分数不能恢复");
        }
        var pending = new IntentLead();
        None(pending.Observe("填写目的地", 0, MinimumConfidence), "起始有效");
        None(pending.Observe("填写目的地为苏州", 100, .32), "稳定前置信度下降");
        None(pending.Tick(250), "撤去待定预览");
        None(pending.Observe("填写目的地为南京", 300, MinimumConfidence), "阈值上的新内容");
        Require(pending.Tick(300 + KnownStabilityMs).Label == "目的地", "有效分数可再次积累");
    }

    private static void OrderingAndScope()
    {
        var a = new IntentLead();
        var b = new IntentLead();
        Change first = Prime(a, "点击查询", 100);
        Change other = Prime(b, "show me");
        None(a.Tick(119), "过期计时器不影响当前状态");
        Withdrawn(a, a.Observe("点击筛选", 120, .96), first.Id, "拒收倒序识别结果并撤回");
        None(a.Tick(400), "倒序数据不能发布");
        Require(b.IsCurrent(other.Id), "一次听写的撤回不影响另一实例");
        None(a.Observe("点击筛选", 410, .96), "开始新候选");
        None(a.Observe("点击查询", -1, .96), "非法时间戳清除候选");
        None(a.Tick(550), "非法时间戳不可恢复");

        using (var released = new ManualResetEventSlim())
        {
            var late = Task.Run(() =>
            {
                Require(released.Wait(TimeSpan.FromSeconds(3)), "并行回调开始超时");
                None(b.Observe("click Filters", 800, .99), "已结束的语音实例拒绝迟到回调");
                None(b.Tick(1000), "已结束的语音实例拒绝迟到计时器");
            });
            Change ended = b.End();
            released.Set();
            Withdrawn(b, ended, other.Id, "结束后编号立即失效");
            None(b.End(), "重复结束");
            late.GetAwaiter().GetResult();
        }
    }

    private static void Speed()
    {
        const int count = 2400;
        string[] stream =
        {
            "click", "click Q", "click Query", "click Query, no, Filters", "click Filters",
            "填写目的地", "在目的地输入苏", "在目的地输入苏州", "在目的地输入苏州再点查询",
            "click " + new string('甲', MaxHypothesisLength - "click ".Length)
        };
        var ticks = new long[count];
        var lead = new IntentLead();
        for (int i = 0; i < count; i++)
        {
            long time = i * 40L;
            long start = Stopwatch.GetTimestamp();
            lead.Observe(stream[i % stream.Length], time, .9);
            lead.Tick(time + 20);
            ticks[i] = Stopwatch.GetTimestamp() - start;
        }
        lead.End();
        Array.Sort(ticks);
        double microseconds = 1000000d / Stopwatch.Frequency;
        double p50 = ticks[count / 2] * microseconds;
        double p95 = ticks[count * 95 / 100] * microseconds;
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "合成 {0} 次输入，每次含 Observe 和 Tick，P50 {1:F1} µs，P95 {2:F1} µs。", count, p50, p95));
        Require(p95 < 5000, "合成处理 P95 超过 5 ms");
    }

    private static Change Prime(IntentLead lead, string text, long at = 0)
    {
        None(lead.Observe(text, at, .95), "首帧不能直接发布：" + text);
        Change preview = lead.Tick(at + KnownStabilityMs);
        Require(preview.Kind == EventKind.Preview && preview.Id > 0 && lead.IsCurrent(preview.Id), "稳定后应有预览：" + text);
        return preview;
    }

    private static void Withdrawn(IntentLead lead, Change change, long id, string context)
    {
        Require(change.Kind == EventKind.Withdraw && change.Id == id &&
            change.Request == RequestKind.None && change.Label == null && !lead.IsCurrent(id), context);
    }

    private static void None(Change change, string context) =>
        Require(change.Kind == EventKind.None && change.Id == 0 && change.Request == RequestKind.None && change.Label == null, context);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
