using System;
using System.Diagnostics;
using System.Linq;

static class AppRequestChecks
{
    static int checks, errors;
    static void Check(bool ok, string label)
    {
        checks++;
        if (!ok) { errors++; Console.Error.WriteLine(label); }
    }
    static void Should(string app, AppRequest.Place location, bool mayStart, params string[] list)
    {
        foreach (var words in list)
        {
            var action = AppRequest.Parse(words);
            Check(action != null && action.Location == location && action.MayStart == mayStart &&
                TargetResolver.SameApplication(action.Name, app), "Wrong binding: " + words);
        }
    }

    static int Main()
    {
        try
        {
            Should("微信", AppRequest.Place.Taskbar, false, "点击任务栏上面的微信", "点一下任务栏上面的微 信。", "请点击屏幕下方任务栏上的微信图标",
                "在任务栏里点微信", "麻烦你帮我点下底部任务栏的微信", "请在 Windows 任务栏上点击微信", "单击任务栏上的「微信」", "click WeChat on the taskbar");
            Should("微信", AppRequest.Place.Taskbar, true, "打开任务栏上的微信", "把任务栏上的微　信打开", "请从任务栏打开微信");
            Should("企业微信", AppRequest.Place.Taskbar, false, "点击任务栏里的企业微信", "请点任务栏上面那个企业微 信图标");
            Should("QQ", AppRequest.Place.Tray, false, "单击右下角系统托盘的 QQ 图标", "点击通知区域的QQ", "在托盘中点击 QQ", "click QQ in the system tray");
            Should("微信", AppRequest.Place.Desktop, true, "双击桌面上的微信图标", "把桌面的微信打开", "点击桌面的微信快捷方式", "open WeChat on the desktop");
            Should("微信", AppRequest.Place.Start, true, "从开始菜单打开微信", "点开始菜单里面的微信");
            Should("微信", AppRequest.Place.App, true, "打开微 信", "请打开「微信」。", "帮我启动微信", "把微信打开", "open WeChat");
            Should("微信", AppRequest.Place.App, false, "切到微信", "帮我切换到微　信", "还原微信", "switch to WeChat");
            Should("chrome", AppRequest.Place.App, true, "打开谷歌浏览器", "打开Google Chrome", "Open Google Chrome");
            foreach (var phrase in new[] {
                "", null, "点微信", "点一下微信", "点登录", "点任务栏", "任务栏在哪儿", "帮我点击任务栏的开始", "输入点击任务栏上面的微信",
                "不要点击任务栏上面的微信", "他说“点击任务栏上的微信”", "点击任务栏上的微信吗？", "可以打开微信吗", "打开微信，不对，换成QQ",
                "点击任务栏上的微信或者QQ", "点任务栏上的微信还是QQ", "别打开微信", "请打开设置", "点工具栏上的微信",
                "点击微信里的搜索框", "在微信里搜索任务栏", "输入打开微信", "在浏览器打开微信网页版", "打开浏览器", "从开始菜单运行 cmd /c echo 1",
                "点击任务栏上的记事本然后发送", "从任务栏点开微信并给我发消息", "点任务栏的微信\n然后把消息发给我", "打开 https://example.org",
                "打开微信.exe", "点击任务栏上面的微星", "点任务栏上的未知程序", "检查任务栏的微信", "请打开../微信", "打开微信?","open wechat or qq",
                "please don't click WeChat on the taskbar", "launch powershell", "右键点击任务栏的微信", "点桌面上的文档.docx", "click Zoom on the desktop and enter 123" })
                Check(AppRequest.Parse(phrase) == null, "False action: " + phrase);
            foreach (var row in new[] {
                ("在微信的搜索框输入测试", "搜索框", "微信"), ("在企业微信里点击搜索", "微信", "企业微信"),
                ("请在记事本的工具栏里点保存", "工具栏", "记事本"), ("在浏览器里的搜索框搜索如何使用微信", "搜索框", "浏览器"),
                ("点击工具栏上面的保存", "工具栏", ""), ("点击当前窗口的登录", "当前窗口", ""),
                ("在地址栏里输入 a", "地址栏", ""), ("在 Word 里打开文档", "Word", "Word"),
                ("打开“论文初稿”", "论文初稿", "论文初稿"), ("在微信里搜索企业微信", "企业微信", "微信"),
                ("在浏览器里查找 Chrome 的教程", "Chrome", "浏览器"),
                ("把微信填到输入框", "输入框", ""), ("在谷歌浏览器里查找微信", "浏览器", "谷歌浏览器") })
                Check(AppRequest.WindowName(row.Item1, row.Item2) == row.Item3, "Wrong location: " + row.Item1 + " -> " + AppRequest.WindowName(row.Item1, row.Item2));
            Check(SpeechPriority.Align("点击任务栏上面的微信",new SpeechDecision("点击任务栏上面的企业微信",
                new ListeningIntent("act", "", "企业微信")))?.Intent.Kind == "ask", "Conflicting app name must pause");
            Check(SpeechPriority.Align("打开微 信",new SpeechDecision("打开 WeChat",
                new ListeningIntent("act", "", "WeChat")))?.Intent.Kind == "act", "Matching aliases should not prompt");
            Check(AppRequest.WindowName("在微信里输入，不对，改在记事本里输入", "记事本") == "记事本", "Correction should win");
            Should("腾讯会议", AppRequest.Place.Taskbar, false, "点击任务栏上的腾讯会议");
            Should("网易云音乐", AppRequest.Place.Tray, false, "点右下角托盘里的网易云音乐图标");
            Check(AppRequest.IsBrowser(new Target { Exe = "chrome.exe" }) && !AppRequest.IsBrowser(new Target { Exe = "notchrome", Title = "Chrome" }), "Browser process identity");
            foreach (var s in new[] { "点击任务栏上面的微信", "双击桌面上的微信快捷方式", "点托盘里那个没有名字的图标" })
                Check(AppRequest.ShellLocation(s,""), "Unknown shell location: " + s);
            foreach (var s in new[] { "在浏览器搜索任务栏", "输入桌面上的微信", "不要点任务栏里的图标", "点工具栏的查询", "在微信里搜索任务栏" })
                Check(!AppRequest.ShellLocation(s,""), "In-app text should stay in the app: " + s);
            var watch = Stopwatch.StartNew();
            foreach (var s in new[] { "点击" + new string(' ',180) + "t", "请" + new string(' ',142) + "查看", new string('微',199), new string('\0',198), new string('\ud800',25) })
                Check(AppRequest.Parse(s) == null, "Invalid input");
            Check(watch.ElapsedMilliseconds < 500, "Unexpectedly slow rejection");
            if (errors != 0) throw new Exception(errors + " failed out of " + checks);
            Console.WriteLine("PASS " + checks + " application gesture and context checks.");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
