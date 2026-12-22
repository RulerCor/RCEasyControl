using System;
using System.Collections.Generic;
using System.Linq;

internal static class SpokenNameChecks
{
    static Target Window(int id, string exe, string title)
    {
        return new Target { H = new IntPtr(id), Pid = 1000 + id, Start = 2000 + id, Exe = exe, Title = title };
    }

    static string Show(string value)
    {
        return value == null ? "<null>" : "「" + value.Replace("\t", "\\t")
            .Replace("\u00A0", "\\u00A0").Replace("\u3000", "\\u3000") + "」";
    }

    static string Describe(IEnumerable<Target> targets)
    {
        return "[" + string.Join(", ", targets.Select(t => $"#{t.H} {t.Exe} {Show(t.Title)}")) + "]";
    }

    static int Main()
    {
        var weixin = Window(1, @"C:\Synthetic\Weixin.exe", "项目会话");
        var secondWeixin = Window(2, "Weixin.exe", "文件传输助手");
        var wecom = Window(3, "WeCom.exe", "工作群");
        var wechatPage = Window(4, "chrome.exe", "微信");
        var spacedPage = Window(5, "chrome.exe", "微 信");
        var englishPage = Window(6, "firefox.exe", "We Chat");
        var executablePage = Window(7, "msedge.exe", "Weixin.exe");
        var helper = Window(8, "WeixinHelper.exe", "微信");
        var framedPage = Window(9, "ApplicationFrameHost.exe", "微信");
        var notepad = Window(10, "Notepad.exe", "草稿.txt - Notepad");
        var msi = Window(11, "MSICenter.exe", "微星");
        var apps = new[] { wechatPage, helper, spacedPage, wecom, englishPage, framedPage, weixin };
        var ambiguous = new[] { secondWeixin, spacedPage, weixin };

        int passed = 0;
        var failures = new List<string>();

        void Check(bool ok, string method, string input, string expected, string actual, Target[] candidates = null)
        {
            if (ok)
            {
                passed++;
                return;
            }

            string snapshot = candidates == null ? "" : $"，候选句柄 [{string.Join(", ", candidates.Select(t => t.H))}]";
            failures.Add($"{method} {Show(input)} 期望 {expected}，实际 {actual}{snapshot}");
        }

        void Match(Target[] candidates, string name, params Target[] expected)
        {
            Target[] actual = TargetResolver.Match(candidates, name);
            Check(actual.SequenceEqual(expected), "Match", name, Describe(expected), Describe(actual), candidates);
        }

        void Hint(Target[] candidates, string words, string expected = "")
        {
            string actual = TargetResolver.Hint(words, candidates);
            Check(actual == expected, "Hint", words, Show(expected), Show(actual), candidates);
        }

        void NamedLocation(string words, string expected = "")
        {
            string actual = TargetResolver.NamedLocation(words);
            Check(actual == expected, "NamedLocation", words, Show(expected), Show(actual));
        }

        Match(apps, "微信", weixin);
        Match(new[] { weixin }, "微 信", weixin);
        Match(apps, "微 信", weixin);
        Match(apps, "微  信", weixin);
        Match(apps, "微\u3000信", weixin);
        Match(apps, "微\t\u00A0信", weixin);
        Match(new[] { notepad }, "记 事 本", notepad);
        Match(new[] { notepad }, "記事本", notepad);
        Match(apps, "企业微信", wecom);
        Match(apps, "企業微信", wecom);
        Match(apps, "企 業 微 信", wecom);
        Match(apps, "wEcHaT", weixin);
        Match(apps, "ＷｅＣｈａｔ", weixin);
        Match(apps, "We Chat", weixin);
        Match(new[] { executablePage, weixin }, "WEIXIN.EXE", weixin);
        Match(new[] { executablePage }, "Microsoft  Edge", executablePage);

        Match(new[] { wechatPage, helper, framedPage, wecom }, "微信");
        Match(new[] { spacedPage, helper, wecom }, "微 信");
        Match(new[] { englishPage, wecom }, "We Chat");
        Match(new[] { weixin, msi }, "微星", msi);
        Match(new[] { wechatPage, helper, wecom }, "威信");
        Match(apps, "微信支付");
        Match(apps, "微");
        Match(new[] { weixin, executablePage }, "WeChat.exe");
        Match(ambiguous, "微信", secondWeixin, weixin);
        Match(ambiguous.Reverse().ToArray(), "微 信", weixin, secondWeixin);

        // The caller verifies this name against the original transcript.
        Hint(new[] { weixin }, "切换到微 信", "微 信");
        Hint(new[] { weixin }, "请打开「微\u3000信」。", "微\u3000信");
        Hint(new[] { weixin }, "帮我在微  信的窗口里，搜索群名", "微  信");
        Hint(new[] { weixin }, "用We Chat搜索群名", "We Chat");
        Hint(apps, "在企業微信中查找测试群", "企業微信");
        Hint(new[] { secondWeixin, weixin }, "在微 信里搜索测试群", "微 信");
        Hint(new[] { spacedPage, helper, wecom }, "切换到微 信");
        Hint(apps, "打开微 信，再打开企業微信");
        Hint(apps, "在微 信里搜索群名，然后在企業微信里搜索群名");
        Hint(apps, "在企業微信里输入「打开微 信」", "企業微信");
        Hint(apps, "输入「切换到微 信」");
        Hint(apps, "切换到微 信？");

        NamedLocation("在微 信里搜索群名", "微 信");
        NamedLocation("请在「微\u3000信」的窗口中，查找群名", "微\u3000信");
        NamedLocation("在企 業 微 信中查找群名", "企 業 微 信");
        NamedLocation("在 We Chat 里搜索群名", "We Chat");
        NamedLocation("在这个窗口里输入微 信");
        NamedLocation("在搜索框里输入「微 信」");
        NamedLocation("输入「在微 信里搜索群名」");
        NamedLocation("在「微 信里搜索群名");

        foreach (string failure in failures)
            Console.Error.WriteLine(failure);
        Console.WriteLine($"SpokenNameChecks: {passed + failures.Count} 项，{passed} 通过，{failures.Count} 失败。");
        return failures.Count == 0 ? 0 : 1;
    }
}
