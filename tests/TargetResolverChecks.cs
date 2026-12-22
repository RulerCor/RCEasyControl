using System;
using System.Collections.Generic;
using System.Linq;

internal static class TargetResolverChecks
{
    static int count;

    static Target Window(int id, string exe, string title)
    {
        return new Target { H = new IntPtr(id), Pid = 1000 + id, Start = 2000 + id, Exe = exe, Title = title };
    }

    static void Check(bool ok, string label)
    {
        if (!ok)
            throw new InvalidOperationException(label);
        count++;
    }

    static void Matches(IEnumerable<Target> windows, string name, params Target[] expected)
    {
        var actual = TargetResolver.Match(windows, name);
        Check(actual.SequenceEqual(expected), "匹配结果有误「" + name + "」 实际句柄 " +
            string.Join(", ", actual.Select(t => t.H)));
    }

    static void Hints(IEnumerable<Target> windows, string words, string expected = "")
    {
        string actual = TargetResolver.Hint(words, windows);
        Check(actual == expected, "提取结果有误「" + words + "」 实际名称「" + actual + "」");
    }

    static void CompareAppNames()
    {
        var note1 = Window(1, @"C:\应用\NOTEPAD.EXE", "复盘清单.txt - 记事本");
        var note2 = Window(2, "notepad", "季度预算.txt - 记事本");
        var note3 = Window(3, "NotepadApp", "访谈记录 - Windows Notepad");
        var calc = Window(4, "ApplicationFrameHost", "計算機");
        var chrome = Window(5, "chrome", "记事本");
        var wechat = Window(6, "Weixin", "微信");
        var workChat = Window(7, "WXWork", "企业微信");
        var code = Window(8, "Code", "变更记录.md - Visual Studio Code");
        var fakeHost = Window(9, "ApplicationFrameHost", "微信");
        var editor = Window(10, "Notepad++", "会议资料.txt - Notepad++");
        var windows = new[] { chrome, note2, calc, note1, wechat, workChat, code, fakeHost, editor, note3 };

        Matches(windows, "  记事本  ", note2, note1, note3);
        Matches(windows, "記事本", note2, note1, note3);
        Matches(windows, "ＮＯＴＥＰＡＤ．ＥＸＥ", note2, note1);
        Matches(windows, "Windows Notepad", note2, note1, note3);
        Matches(windows, "计算器", calc);
        Matches(windows, "谷歌浏览器", chrome);
        Matches(windows, "微信", wechat);
        Matches(windows, "企業微信", workChat);
        Matches(windows, "ＶＳ　Ｃｏｄｅ", code);
        Matches(windows, "Notepad++", editor);
        Matches(windows, "浏览器");
        Matches(windows, "微信和企业微信");
        Matches(windows, "微 信", wechat);
        Matches(windows, "记 事 本", note2, note1, note3);
        Matches(new[] { chrome }, "记事本");
        Matches(new[] { workChat, fakeHost }, "微信");
        Matches(new[] { Window(11, "fakecalc", "计算器") }, "计算器");
        Matches(new[] { Window(12, "tool", "计算器.exe") }, "计算器.exe");
        Matches(windows, "Win");
        Matches(windows, "不存在的应用");
    }

    static void CompareDocumentNames()
    {
        var draft = Window(20, "excel", "季度预算—试算.xlsx - Excel");
        var xlsx = Window(21, "excel", "季度预算.xlsx – Microsoft Excel");
        var pdf = Window(22, "viewer", "季度预算.pdf - 阅读工具");
        var title = Window(23, "board", "季度预算");
        var dirty = Window(24, "notepad", "* C:\\示例\\研讨会记录.txt　－　记事本");
        var revision = Window(25, "notepad", "交接清单.txt - 修订.txt - 记事本");
        var tab = Window(26, "msedge", "产品会议 - 需求统计 - Microsoft Edge");
        var unicode = Window(27, "notepad", "Cafe\u0301.txt - Notepad");
        var unrelated = Window(28, "chrome", "研讨会记录.txt - Microsoft Word");
        var tool = Window(29, "星河编辑器", "备课资料 | 星河编辑器");
        var unspaced = Window(30, "winword", "课程表.docx—Microsoft Word");
        var windows = new[] { draft, xlsx, pdf, dirty, revision, tab, unicode, unrelated, tool, unspaced };

        Matches(windows, "季度预算", xlsx, pdf);
        Matches(windows.Reverse(), "季度预算", pdf, xlsx);
        Matches(windows.Concat(new[] { title }), "季度预算", title);
        Matches(windows, "季度预算.xlsx", xlsx);
        Matches(windows, "季度预算.pdf", pdf);
        Matches(windows, "季度预算—试算", draft);
        Matches(windows, "「研讨会记录」", dirty);
        Matches(windows, "研讨会记录.txt", dirty);
        Matches(windows, "交接清单.txt - 修订", revision);
        Matches(windows, "交接清单");
        Matches(windows, "产品会议");
        Matches(windows, "需求统计");
        Matches(windows, "产品会议 - 需求统计", tab);
        Matches(windows, "CAFÉ", unicode);
        Matches(windows, "备课资料", tool);
        Matches(windows, "课程表", unspaced);
        Matches(windows, "研讨会");
        Matches(windows, "预算");
        Matches(windows, "");
        Matches(windows, null);
        Matches(windows, "\uD800");
        Matches(null, "季度预算");
        Matches(new[] { Window(31, "editor", "原件.txt - 修订.xlsx") }, "原件");
        Matches(new[] { Window(32, "editor", "草稿.txt—修订.docx") }, "草稿");
    }

    static void FilterSnapshot()
    {
        var shell = Window(40, "explorer", "Program Manager");
        var tray = Window(41, "explorer.exe", "任务栏");
        var folder = Window(42, "Explorer", "项目资料");
        var own = Window(43, @"C:\示例\RCEasyControl.exe", "测试面板");
        var shellHost = Window(44, "ShellExperienceHost", "今日安排");
        var generic = Window(45, "other", "任务栏");
        var broken = new Target { Pid = 1046, Exe = "notepad", Title = "无句柄" };
        var badPid = new Target { H = new IntPtr(47), Exe = "notepad", Title = "无进程编号" };

        foreach (Target rejected in new[] { null, shell, tray, own, shellHost, broken, badPid,
            Window(48, "TextInputHost", "Windows 输入体验"), Window(49, "dwm", "桌面窗口管理器"),
            Window(50, "consent", "用户帐户控制"), Window(51, "System", "系统") })
            Check(!TargetResolver.Eligible(rejected), "不应接受该窗口「" + rejected?.Title + "」");

        Check(TargetResolver.Eligible(folder), "资源管理器的资料窗口应可匹配");
        Check(TargetResolver.Eligible(generic), "其他程序的同名窗口应可匹配");
        Matches(new[] { null, shell, tray, folder }, "文件资源管理器", folder);
        Matches(new[] { tray, generic }, "任务栏", generic);
        Matches(new[] { own }, "测试面板");
        Matches(new[] { shellHost }, "今日安排");
    }

    static void ExtractExplicitNames()
    {
        var note = Window(60, "notepad", "计划.txt - 记事本");
        var note2 = Window(61, "notepad", "讨论记录.txt - 记事本");
        var calc = Window(62, "CalculatorApp", "计算器");
        var chat = Window(63, "WeChat", "微信");
        var doc = Window(64, "winword", "中国区纪要.docx - Word");
        var edge = Window(65, "msedge", "待办事项 - Microsoft Edge");
        var write = Window(66, "wordpad", "写字板");
        var windows = new[] { note, note2, calc, chat, doc, edge, write };

        Hints(windows, "请打开记事本。", "记事本");
        Hints(windows, "麻烦帮我切换到「计算器」！", "计算器");
        Hints(windows, "打开《计划》", "计划");
        Hints(windows, "在計算機里面算二加二", "計算機");
        Hints(windows, "在中国区纪要中查找会议时间", "中国区纪要");
        Hints(windows, "在 Ｍｉｃｒｏｓｏｆｔ　Ｅｄｇｅ 的窗口中，搜索天气", "Ｍｉｃｒｏｓｏｆｔ　Ｅｄｇｅ");
        Hints(windows, "在 Edge 搜索天气", "Edge");
        Hints(windows, "在“记事本”里输入‘微信’", "记事本");
        Hints(windows, "在＂记事本＂里输入『打开微信』", "记事本");
        Hints(windows, "在记事本里输入“先打开‘计算器’，然后打开微信”", "记事本");
        Hints(windows, "用微信发送「打开记事本」", "微信");
        Hints(windows, "在记事本里复制内容到微信", "记事本");
        Hints(windows, "在记事本里写已经关闭微信", "记事本");

        foreach (string words in new[]
        {
            "把‘微信’输入到当前输入框", "输入“在微信里写你好”", "「打开计算器」", "搜索打开微信的教程",
            "在输入框里输入‘记事本’", "把结果发到微信", "复制到记事本", "给微信发一条消息", "记事本",
            "打开记事本和微信", "打开计算器 写字板", "打开记事本，再打开计算器", "打开记事本或计算器",
            "在记事本里写内容，然后在微信里搜索名字", "在微信里搜索天气、在记事本里输入日期",
            "在记事本里程碑中查找标题", "在记事本里输入“然后打开计算器", "在记事本里输入好吗？",
            "不要打开记事本", "在微信里不要发送", "打开记事本吗", "打开没有运行的应用", null, ""
        })
            Hints(windows, words);

        Hints(null, "打开微信");
        Hints(new[] { Window(67, "RCEasyControl", "控制面板预览") }, "打开控制面板预览");
        int enumerations = 0;
        IEnumerable<Target> Snapshot()
        {
            Check(++enumerations == 1, "快照应只读取一次");
            foreach (var window in windows)
                yield return window;
        }
        Hints(Snapshot(), "在中国区纪要中查找并读取日期", "中国区纪要");
    }

    static int Main()
    {
        try
        {
            CompareAppNames();
            CompareDocumentNames();
            FilterSnapshot();
            ExtractExplicitNames();
            foreach (string app in new[] { "星图工具", "画图", "文档甲.docx" })
                foreach (string format in new[] { "在{0}里输入测试", "请在「{0}」里读出标题", "帮我在{0}中读取内容" })
                    Check(TargetResolver.NamedLocation(string.Format(format, app)) == app, "找不到显式应用 " + app);
            foreach (string text in new[]{ "在这个窗口里查找名词","在当前应用中打开任务","在地址栏里输入天气","在输入框里搜索图表","在文档中查找词语","输入在记事本里写天气","在这里输入上海","帮我在搜索框搜索记事本" })
                Check(TargetResolver.NamedLocation(text) == "", "不应推断应用 " + text);
            Console.WriteLine("目标匹配器通过 " + count + " 项合成检查。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
