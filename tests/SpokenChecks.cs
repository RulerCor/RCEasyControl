using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

static class SpokenChecks
{
    private static readonly (string words, string script)[] Accepted =
    {
        ("在目的地输入上海，然后点击查询", "在 「目的地」 输入 上海\n点击 查询"),
        ("把目的地填成上海，点一下查询，等到出现已查询上海", "在 「目的地」 输入 上海\n点击 查询\n等待出现 已查询 上海"),
        ("在第4个输入框输入苏州，然后按下查询", "在 #4 输入 苏州\n按下 查询"),
        ("点击第3个按钮", "按下 #3"),
        ("点击第三个按钮", "按下 #3"),
        ("点击第十一号按钮", "按下 #11"),
        ("按下第 二 十 三 个 按 钮", "按下 #23"),
        ("按下第一百零二号按钮", "按下 #102"),
        ("在第两百一十个输入框填写杭州", "在 #210 输入 杭州"),
        ("在第４个文本框输入苏州", "在 #4 输入 苏州"),
        ("在第 4 个 输 入 框 输 入 苏 州", "在 #4 输入 苏 州"),
        ("在 ＃００４ 输 入 北京", "在 #4 输入 北京"),
        ("在编号四输入南京", "在 #4 输入 南京"),
        ("点击 #03", "点击 #3"),
        ("按下编号三", "按下 #3"),
        ("切换第二个复选框", "切换 #2"),
        ("选择第七个选项", "选择 #7"),
        ("请 先 在 目的地 输 入 上 海， 然 后， 点 击 查 询。", "在 「目的地」 输入 上 海\n点击 查 询"),
        ("在 目的 地 输入 纽约然后点击查询", "在 「目的 地」 输入 纽约\n点击 查询"),
        ("请在「目的地」里输入杭州，接着点 查询！", "在 「目的地」 输入 杭州\n点击 查询"),
        ("把「城市」设置为台北；按下查询", "在 「城市」 输入 台北\n按下 查询"),
        ("把目的地填写为北京，再点击查询", "在 「目的地」 输入 北京\n点击 查询"),
        ("在目的地输入苏州；点击查询；核对已查询苏州", "在 「目的地」 输入 苏州\n点击 查询\n核对 已查询 苏州"),
        ("在目的地输入苏 州；点击查询；核对已查询苏 州", "在 「目的地」 输入 苏 州\n点击 查询\n核对 已查询 苏 州"),
        ("在目的地输入上海，点击查询，等到出现「已查询上海」", "在 「目的地」 输入 上海\n点击 查询\n等待出现 已查询上海"),
        ("在其他字段输入上海，点击查询，等到出现已查询上海", "在 「其他字段」 输入 上海\n点击 查询\n等待出现 已查询上海"),
        ("等待出现已查询上海", "等待出现 已查询上海"),
        ("在城市输入Ｎｅｗ  Ｙｏｒｋ", "在 「城市」 输入 Ｎｅｗ  Ｙｏｒｋ"),
        ("在标题输入「纽约，纽约；然后见。真的？」", "在 「标题」 输入 纽约，纽约；然后见。真的？"),
        ("在标题输入“1.25, 2.40”", "在 「标题」 输入 1.25, 2.40"),
        ("在标题输入「标签“原文”」", "在 「标题」 输入 标签“原文”"),
        ("输入上海", "输入 上海"),
        ("在编号四输入〇一二三", "在 #4 输入 0123"),
        ("在城市填写幺 三 八 零 零 一 二 三 四 五 六", "在 「城市」 输入 13800123456"),
        ("输入零零零零", "输入 0000"),
        ("输入零一二", "输入 零一二"),
        ("输入一二三四路", "输入 一二三四路"),
        ("输入一九八四年", "输入 一九八四年"),
        ("输入“零幺 二三”", "输入 零幺 二三"),
        ("输入TestLib 三十三", "输入 TestLib 33"),
        ("输入 Studio 十一 月", "输入 Studio 十一 月"),
        ("输入「Studio 十一」", "输入 Studio 十一"),
        ("输入" + new string('零', 32), "输入 " + new string('0', 32)),
        ("输入" + new string('零', 33), "输入 " + new string('零', 33)),
        ("输入别府", "输入 别府"),
        ("输入不来梅", "输入 不来梅"),
        ("输入再见", "输入 再见"),
        ("输入「😀」", "输入 😀"),
        ("选择直达车次，切换只看直达", "选择 直达车次\n切换 只看直达"),
        ("展开编号三，再收起目录", "展开 #3\n收起 目录"),
        ("请展 开 下拉列表，然后收 起 ＃３", "展开 下拉列表\n收起 #3"),
        ("expand #3 and then collapse Directory", "展开 #3\n收起 Directory"),
        ("点击展开菜单", "点击 展开菜单"),
        ("点击「查询，筛选」", "点击 查询，筛选"),
        ("点击查询按钮", "点击 查询按钮"),
        ("等出现结果行", "等待出现 结果行"),
        ("等到显示结果行", "等待出现 结果行"),
        ("等到查询结果出现", "等待出现 查询结果"),
        ("等到加载中消失", "等待消失 加载中"),
        ("等待消失加载中", "等待消失 加载中"),
        ("核对一下已查询 上海", "核对 已查询 上海"),
        ("检查是否出现“加载完成。”", "核对 加载完成。"),
        ("暂 停 两 秒钟", "暂停 2000"),
        ("稍等三百毫秒", "暂停 300"),
        ("等一千零二十毫秒", "暂停 1020"),
        ("等待一万毫秒", "暂停 10000"),
        ("暂停 ２５０", "暂停 250"),
        ("暂停 1 毫秒", "暂停 1"),
        ("等半秒", "暂停 500"),
        ("暂停 ０．７５ 秒", "暂停 750"),
        ("暂停 0.5 秒", "暂停 500"),
        ("点击查询\r\n暂停一秒\n核对结果行", "点击 查询\n暂停 1000\n核对 结果行"),
        ("set Destination to Shanghai, then click Query, then wait for Ready", "在 「Destination」 输入 Shanghai\n点击 Query\n等待出现 Ready"),
        ("SET Destination TO Shanghai", "在 「Destination」 输入 Shanghai"),
        ("type Shanghai into Destination", "在 「Destination」 输入 Shanghai"),
        ("enter O'Hare into Destination", "在 「Destination」 输入 O'Hare"),
        ("fill \"Destination City\" with \"New York, NY\"", "在 「Destination City」 输入 New York, NY"),
        ("type \"Salt Lake City\"", "输入 Salt Lake City"),
        ("TYPE #4 Suzhou", "在 #4 输入 Suzhou"),
        ("set 「Destination」 Tokyo", "在 「Destination」 输入 Tokyo"),
        ("type \"cancel, then wait for a reply\"", "输入 cancel, then wait for a reply"),
        ("type \"3.14\"; press Lookup", "输入 3.14\n按下 Lookup"),
        ("please first click Query and then verify Ready.", "点击 Query\n核对 Ready"),
        ("tap \"Preview and Print\"", "点击 Preview and Print"),
        ("click the third button", "按下 #3"),
        ("press the 11th button", "按下 #11"),
        ("click 42nd button", "按下 #42"),
        ("set the fourth input field to Suzhou", "在 #4 输入 Suzhou"),
        ("select the second option; toggle the first checkbox", "选择 #2\n切换 #1"),
        ("wait until Results ready appears", "等待出现 Results ready"),
        ("wait until Loading is gone, verify \"Results ready!\"", "等待消失 Loading\n核对 Results ready!"),
        ("wait until Loading disappears", "等待消失 Loading"),
        ("wait gone Pending", "等待消失 Pending"),
        ("check \"Ready?\"", "核对 Ready?"),
        ("pause for two seconds; pause 250ms", "暂停 2000\n暂停 250"),
        ("wait for 50 milliseconds", "暂停 50"),
        ("pause for half a second", "暂停 500"),
        ("wait for 0.001 seconds", "暂停 1"),
        ("wait for \"10 minutes\"", "等待出现 10 minutes"),
        ("pause 100", "暂停 100"),
        ("暂停十秒；暂停十秒；暂停十秒", "暂停 10000\n暂停 10000\n暂停 10000"),
        ("please 点击 查询！", "点击 查询")
    };

    private static readonly string[] Rejected =
    {
        null, "", " \r\n\t ", "你好，帮我处理一下", "运行任务", "帮我点一下", "点击", "点一下", "单击", "输入", "在目的地输入", "等待",
        "等一下", "暂停", "点击查询吗", "点击查询？", "click Query?", "click", "wait until Ready", "wait until Ready might appear", "在 输入框",
        "往下滚动", "向上滑一下", "滚动", "scroll down", "scroll to 50%", "点击 @120,80", "点击＠120，80", "click 120 80",
        "点击那个", "点击它", "点击按钮", "点击左边的按钮", "点击3", "点击第3个", "click the button", "click it",
        "点击那个按钮", "点击右上角", "点击最后一个按钮", "click that button", "click the one on the left", "点击两次查询", "click Query twice",
        "点击#0", "点＃-3", "点#2147483648", "点击第三十十个按钮", "点击第一百二个按钮", "click the 3th button", "click the 11st button",
        "点击第二个输入框", "在第4个按钮输入上海", "切换第三个选项", "选择第三个复选框", "press Enter", "press ctrl+c", "按下回车",
        "不要展开目录", "先别收起目录", "展开 #0", "展开 @3", "展开目录并收起窗格", "expand Directory and collapse Sidebar",
        "press the escape key", "点击鼠标左键", "勾选只看直达", "切换到只看直达", "toggle Wi-Fi off", "toggle off Wi-Fi",
        "不要点击查询", "先别输上海", "取消", "别点查询", "点击查询然后取消", "点查询别按返回", "点击查询，算了",
        "点击查询，再停止", "点击取消", "点击「取消」", "点击查询，不对", "输入上海不是苏州", "输入不是上海", "点击查询或者搜索",
        "don't click Query", "click Query, never mind", "click Query and then stop", "type Shanghai, scratch that", "click Query or Lookup",
        "点击确认", "点一下支付", "按下删 除", "切换共享", "选择银行卡", "点击导出", "点击令牌", "在密码输入测试值",
        "在 验 证 码 输入 5678", "输入密码1234", "type password 1234", "set Passcode to 1234", "click Ｄｅｌｅｔｅ", "核对验证码1234",
        "press \"Send\"", "click Run", "click Clear", "click Query then upload file", "点击查询再打开设置",
        "在目的地输入上海，然后", "然后点击查询", "点查询，", "click Query;", "click Query, then,", "点击查询，，，等一下",
        "点击查询，然后说点别的", "输入上海点击查询", "输入上海并点击查询", "type Shanghai and click Query", "type Shanghai click Query",
        "输入上海并打开设置", "click Query and open Settings", "选择上海还是苏州",
        "在目的地输入上海，@12,34", "在目的地输入上海，等待出现", "点击查询后按下返回", "点击查询如果已经准备好了",
        "在目的地输入「上海", "在目的地输入上海」", "type \"New York", "type \"\"", "type \" \"", "type \"  Berlin\"",
        "在目的地输入「第一行\n第二行」", "type \"Berlin\" now", "type \"A\"\"B\"", "在「」输入上海", "点击「#3」",
        "verify \"」Ready\"", "verify \"Ready「\"", "输入\0上海", "输入\ud800", "输\u200b入上海", "点击\u202e查询", "点\U000e0020击查询",
        "输入\ufffe", "输入\ufdd8", "输入\U0010ffff",
        "暂停零秒", "暂停〇毫秒", "暂停十一秒", "暂停一百零两秒", "暂停 25 sec", "暂停一下", "暂停 0.5 毫秒",
        "pause -1 ms", "pause for 1 minute", "pause 10001", "暂停十秒；暂停十秒；暂停十秒；暂停1毫秒",
        "pause 99999999999999999999999999.5 seconds", "wait for 10 minutes", "wait for 1.0001 seconds", "wait for -1 seconds",
        "点查询；" + string.Join("；", Enumerable.Repeat("点查询", 32)), "输入" + new string('甲', 2001),
        "核对" + new string('甲', 201), "输入" + new string('甲', 8000)
    };

    public static int Main(string[] args)
    {
        try
        {
            foreach (var test in Accepted)
                Check(test.words, test.script);
            foreach (string words in Rejected)
                Reject(words);
            string[] examples = Spoken.Examples;
            foreach (string message in examples)
                Require(Spoken.TryConvert(message, out _), "example failed: " + message);
            examples[0] = "";
            Require(Spoken.Examples[0].Length > 0, "example catalog was mutable through its getter");

            Check("输入 " + new string('甲', 2000), "输入 " + new string('甲', 2000));
            Check("核对 " + new string('甲', 200), "核对 " + new string('甲', 200));
            Check(string.Join("；", Enumerable.Repeat("点查询", 32)), string.Join("\n", Enumerable.Repeat("点击 查询", 32)));
            InvariantEnglish();
            BindFixture();

            Console.WriteLine($"PASS {Accepted.Length + 4} accepted, {Rejected.Length} rejected, {examples.Length} examples, and in-memory fixture checks");
            if (args.Contains("--benchmark"))
                Benchmark();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Check(string words, string expected)
    {
        Require(Spoken.TryConvert(words, out string script), "rejected: " + Display(words));
        Require(script == expected, "wrong script for " + Display(words) + "\nExpected:\n" + expected + "\nActual:\n" + script);
        Require(Instruction.Compile(script).Length == script.Split('\n').Length, "compiled step count changed");
    }

    private static void Reject(string words)
    {
        bool accepted = Spoken.TryConvert(words, out string script);
        Require(!accepted && script == "", "expected empty failure for " + Display(words) + "\nActual:\n" + script);
    }

    private static string Display(string words) => words == null ? "<null>" : words.Length <= 100 ? words : words.Substring(0, 100) + "...";

    private static void InvariantEnglish()
    {
        CultureInfo saved = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Check("CLICK THE THIRD BUTTON", "按下 #3");
        }
        finally { Thread.CurrentThread.CurrentCulture = saved; }
    }

    private static void BindFixture()
    {
        // Fixture mirrors the names and visible result in the practice form without opening a window.
        var view = new View();
        view.items.AddRange(new[]
        {
            new Item { id = 1, kind = "Text", name = "行程查询", op = "" },
            new Item { id = 2, kind = "Button", name = "返回", op = "press" },
            new Item { id = 3, kind = "Button", name = "查询", op = "press" },
            new Item { id = 4, kind = "Edit", name = "目的地", op = "set" },
            new Item { id = 5, kind = "CheckBox", name = "只看直达", op = "toggle" },
            new Item { id = 6, kind = "ListItem", name = "直达车次", op = "select" },
            new Item { id = 7, kind = "Text", name = "已查询 上海", op = "" }
        });
        var plan = Compile("把目的地填成上海，点一下查询，等到出现已查询上海");
        Step set = Desktop.Parse(view, plan[0].source);
        Require(set.id == 4 && set.op == "set" && set.text == "上海", "fixture set target or text changed");
        Require(Desktop.Parse(view, plan[1].source).id == 3, "fixture query target changed");
        Require(plan[2].kind == "wait" && new Frame { View = view }.Has(plan[2].operand), "practice result cannot be matched literally");

        var numbered = Compile("在第4个输入框输入苏州，然后按下查询，点击第3个按钮");
        Require(Desktop.Parse(view, numbered[0].source).text == "苏州", "numbered fill lost destination");
        Require(Desktop.Parse(view, numbered[1].source).id == 3, "press did not bind to the query");
        Require(Desktop.Parse(view, numbered[2].source).id == 3, "ordinal did not use the displayed ID");

        var controls = Compile("切换只看直达，选择直达车次");
        Require(Desktop.Parse(view, controls[0].source).op == "toggle", "toggle lost its requested action");
        Require(Desktop.Parse(view, controls[1].source).op == "select", "select lost its requested action");

        RequireParseFailure(view, Compile("点击第五个按钮")[0].source);
        RequireParseFailure(view, Compile("点击第九个按钮")[0].source);
        view.items.Add(new Item { id = 8, kind = "Button", name = "查询", op = "press" });
        RequireParseFailure(view, Compile("点击查询")[0].source);
    }

    private static Instruction[] Compile(string words)
    {
        Require(Spoken.TryConvert(words, out string script), "fixture utterance failed: " + words);
        return Instruction.Compile(script);
    }

    private static void RequireParseFailure(View view, string script)
    {
        try
        {
            Desktop.Parse(view, script);
        }
        catch (Exception) { return; }
        throw new InvalidOperationException("fixture unexpectedly resolved " + script);
    }

    private static void Benchmark()
    {
        const int samples = 10000;
        var ticks = new long[samples];
        for (int i = 0; i < samples; i++)
        {
            string words = Accepted[i % Accepted.Length].words;
            long start = Stopwatch.GetTimestamp();
            if (!Spoken.TryConvert(words, out _))
                throw new InvalidOperationException("benchmark conversion failed");
            ticks[i] = Stopwatch.GetTimestamp() - start;
        }
        Array.Sort(ticks);
        double microseconds = 1000000d / Stopwatch.Frequency;
        Console.WriteLine($"BENCH warm {samples} conversions, p50 {ticks[samples / 2] * microseconds:F1} us, p95 {ticks[samples * 95 / 100] * microseconds:F1} us");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
