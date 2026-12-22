using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// The model classifies the request. This layer binds an explicit, complete
// application gesture to a Windows surface. A model-provided label alone can
// never trigger an icon, launch an application or select a foreground window.
internal sealed class AppRequest
{
    internal enum Place { App, Taskbar, Tray, Desktop, Start }
    internal readonly Place Location;
    internal readonly string Name;
    internal readonly bool MayStart;
    internal bool Icon => Location == Place.Taskbar || Location == Place.Tray;

    AppRequest(Place where, string name, bool launch)
    {
        Location = where;
        Name = name;
        MayStart = launch;
    }

    const string Lead = @"\A(?:(?:请(?:你)?|麻烦(?:你)?|帮我|给我|为我|能不能帮我|先|现在|直接|再|一下子)\s*){0,5}";
    const string LocationText = @"(?<where>(?:Windows\s*)?(?:系统托盘|托盘区?|通知区域?|任务栏|任务列|工作列|桌面|开始菜单|开始屏幕|任务条))";
    const string At = @"\s*(?:(?:屏幕|电脑|系统|下方|底部|右下角|下边|下面|最下方|最下面|下边栏|Windows)\s*的?\s*){0,3}" +
        LocationText + @"(?:\s*(?:右下角|底部|下方|上面|上边|下边|里边|里面|旁边|中间|上|里|中|内))?\s*(?:的)?\s*";
    const string Do = @"(?<action>鼠标左键点击|左键单击|单击|双击|点击|点开|点|按一下|帮我打开|打开|启动|切换到|切到|调出|唤起|还原|显示)(?:\s*(?:一下|下))?\s*";
    const string What = @"(?:(?:那个|这个|名为|叫做|叫)\s*)?(?<app>[^，。?!？！,;；\r\n]{1,64}?)(?:的)?(?:应用程序|应用|软件|客户端|快捷方式|图标|按钮|窗口)?";
    const string Tail = @"\s*(?:吧|一下|一下吧|就行|就好|谢谢)?[。！!,.，\s]*\z";
    static Regex Pattern(string value) => new Regex(value,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(40));
    static readonly Regex[] Shapes =
    {
        Pattern(Lead + Do + @"(?:在|从|位于)?" + At + What + Tail),
        Pattern(Lead + @"(?:在|到|从|去)" + At + @"(?:帮我)?\s*" + Do + What + Tail),
        Pattern(Lead + @"(?:把|将)?" + At + What + @"\s*(?:给我|帮我)?\s*" + Do + Tail),
        Pattern(Lead + Do + What + Tail),
        Pattern(Lead + @"(?:把|将)\s*" + What + @"\s*" + Do + Tail),
        Pattern(@"\A(?:please\s+)?(?<action>open|start|launch|switch to|click|double[ -]click|show|restore)\s+(?:the\s+)?(?<app>[^.?!,;\r\n]{1,64}?)(?:\s+(?:icon|button))?(?:\s+(?:on|from|in)\s+(?:the\s+)?(?<where>taskbar|system tray|notification area|desktop|start menu))?[\s.!]*\z")
    };
    static readonly Regex Area = Pattern(@"\A(?:Windows\s*)?(?:系统托盘|托盘区?|通知区域?|任务栏|任务列|工作列|桌面|开始菜单|开始屏幕|任务条|taskbar|system tray|desktop|start menu|notification area)\z");
    static readonly Regex SurfaceLead = Pattern(Lead + @"(?:" + Do + @"|(?:在|到|去|把|将|从|查看|看看|右键|右击|单击|双击|找到)\s*)(?:在|从|位于)?" + At);
    static readonly Regex Current = Pattern(@"\A(?:(?:当前|现在|这个|正在用|前台|刚才|本|此|该|活动|眼前)(?:的)?(?:软件|应用|窗口|页面|网页|程序|文档|界面|屏幕|标签页|页面上)?|这里|这儿|current (?:app|window|page))\z");
    static readonly Regex InternalPart = Pattern(@"\A(?:网页|页面|窗口|当前页|顶栏|标题栏|侧边栏|侧栏|状态栏|导航栏|工具栏|工具条|菜单栏|标签栏|地址栏|搜索栏|搜索框|输入框|编辑框|文本框|对话框|左上角|右上角|左下角|右下角|屏幕上方|屏幕下方|右边|左边|顶部|底部|上面|下面|按钮|toolbar|address bar|search box|this window)\z");
    static readonly Regex Browser = Pattern(@"\A(?:浏览器|瀏覽器|网页浏览器|默认浏览器|browser|web browser)\z");
    static readonly Regex BrowserCue = Pattern(Lead + @"(?:在|用|使用|切到|切换到)\s*(?:当前的?|这个|我的)?(?:浏览器|瀏覽器|网页浏览器)(?=上|里|中|内|的|打开|查|输|搜|点|访问|新建)");
    static readonly Regex AppLead = Pattern(Lead + @"(?:在|用|使用|切到|切换到|打开|进入|回到)\s*(?<target>[^，。?!？！,;；\r\n]{1,48}?)(?=(?:的?窗口)?(?:里面|里面的|里|中|内|上|的(?:搜索框|地址栏|输入框|工具栏|菜单栏|窗口|界面)|[,，]\s*(?:再|然后))|(?:搜索|输入|查找|点击|发送|给|打开|新建|访问|查看|填写))");
    static readonly Regex Revised = Pattern(@"(?:不对|说错了|我的意思是|改口|换到|改在|改用|换用|改到|而是|instead\b|i meant\b)");
    static readonly Regex WhiteSpace = Pattern(@"\s+");
    static string Clean(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        try
        {
            return WhiteSpace.Replace(value.Normalize(NormalizationForm.FormKC).Replace("\u200b", "").Replace("\ufeff", "").Replace("\u2060", "").Trim(), " ");
        }
        catch (ArgumentException) { return ""; }
    }
    static string Label(string raw)
    {
        raw = Clean(raw);
        if (raw.Length > 1 && new[] { "“”", "「」", "『』", "\"\"", "''", "‘’" }.Any(pair =>
            raw[0] == pair[0] && raw[raw.Length - 1] == pair[1])) raw = raw.Substring(1, raw.Length - 2).Trim();
        return raw;
    }

    internal static AppRequest Parse(string words)
    {
        if (string.IsNullOrWhiteSpace(words) || words.Length > 200 || words.Contains("\n") || words.Contains("\r")) return null;
        var value = Clean(words);
        if (value.IndexOfAny(new[] { '\r', '\n', '\0', '?', '？' }) >= 0) return null;
        foreach (var pattern in Shapes)
        {
            var m = pattern.Match(value);
            if (!m.Success) continue;
            string name = Label(m.Groups["app"].Value);
            if (!TargetResolver.RecognizedApp(name)) continue;
            string where = m.Groups["where"].Value.ToLowerInvariant();
            string verb = m.Groups["action"].Value.ToLowerInvariant();
            bool open = verb == "打开" || verb == "帮我打开" || verb == "点开" || verb == "启动" ||
                verb == "open" || verb == "start" || verb == "launch" || verb == "唤起" || verb == "调出";
            bool activate = open || verb == "切换到" || verb == "切到" || verb == "还原" ||
                verb == "switch to" || verb == "restore";
            if (where.Length == 0 && !activate) continue; // “点微信” can mean a control inside a page.
            if (where.Length == 0 && (name == "设置" || name.Equals("Settings", StringComparison.OrdinalIgnoreCase))) continue;
            var place = where.Length == 0 ? Place.App :
                where.Contains("托盘") || where.Contains("通知") || where == "system tray" || where == "notification area" ? Place.Tray :
                where.Contains("桌面") || where == "desktop" ? Place.Desktop :
                where.Contains("开始") || where == "start menu" ? Place.Start : Place.Taskbar;
            return new AppRequest(place, name, open || place == Place.Desktop || place == Place.Start);
        }
        return null;
    }

    internal static string ExplicitName(string words)
    {
        var item = Parse(words);
        if (item != null) return item.Name;
        var name = WindowName(words, "");
        return TargetResolver.RecognizedApp(name) ? name : TargetResolver.NamedWeChat(words);
    }

    internal static bool ExplicitLocation(string words, string name)
    {
        if (string.IsNullOrWhiteSpace(words) || words.Length > 512 || string.IsNullOrEmpty(name)) return false;
        var value = Clean(words);
        if (Revised.IsMatch(value)) return false;
        var match = AppLead.Match(value);
        return match.Success && TargetResolver.SameApplication(Label(match.Groups["target"].Value), name);
    }

    internal static bool ShellLocation(string words, string candidate)
    {
        if (Area.IsMatch(Clean(candidate))) return true;
        return words != null && words.Length <= 512 && SurfaceLead.IsMatch(Clean(words));
    }
    internal static bool Corrected(string words) => !string.IsNullOrEmpty(words) &&
        words.Length <= 8000 && Revised.IsMatch(Clean(words));

    internal static bool BrowserName(string value) => Browser.IsMatch(Clean(value));
    internal static bool IsBrowser(Target app) =>
        new[] { "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "iexplore", "360chrome", "360se", "arc", "zen" }
            .Contains(System.IO.Path.GetFileNameWithoutExtension(app.Exe ?? ""), StringComparer.OrdinalIgnoreCase);

    // A literal application location outranks a control label. Retain the
    // original model literal for unrecognized documents, search terms and quotes.
    internal static string WindowName(string words, string proposed)
    {
        string supplied = Clean(proposed);
        if (string.IsNullOrWhiteSpace(words) || words.Length > 512) return supplied;
        string value = Clean(words);
        if (supplied.Length > 0 && !TargetResolver.Mentioned(words, supplied)) return supplied;
        // Avoid reintroducing the first location after a change of mind.
        if (Revised.IsMatch(value)) return supplied;
        var match = AppLead.Match(value);
        string actual = match.Success ? Label(match.Groups["target"].Value) : "";
        if (TargetResolver.RecognizedApp(actual)) return actual;
        if (BrowserCue.IsMatch(value)) return value.Contains("瀏覽器") ? "瀏覽器" : "浏览器";
        if (Current.IsMatch(supplied) || InternalPart.IsMatch(supplied)) return "";
        return proposed ?? "";
    }
}
