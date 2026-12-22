using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

internal static class TargetResolver
{
    enum Quality { None, Prefix, Folded, FileStem, Exact }

    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static readonly Dictionary<string, string[]> AppNames = BuildAppNames();
    static readonly HashSet<string> FramedApps = new HashSet<string>(Names)
    {
        "calculatorapp", "microsoft.photos", "systemsettings", "winstore.app", "microsoft.notes"
    };
    static readonly HashSet<string> SystemProcesses = new HashSet<string>(Names)
    {
        "RCEasyControl", "System", "Idle", "Registry", "Secure System", "smss", "csrss", "wininit",
        "winlogon", "services", "lsass", "svchost", "dwm", "sihost", "ShellExperienceHost",
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "LockApp", "LogonUI",
        "TextInputHost", "RuntimeBroker", "ctfmon", "taskhostw", "fontdrvhost", "consent", "CredentialUIBroker"
    };
    static readonly HashSet<string> ExplorerShellTitles = new HashSet<string>(Names)
    {
        "", "Program Manager", "程序管理器", "程式管理員", "Taskbar", "任务栏", "工作列",
        "Start", "开始", "開始", "Windows Shell Experience Host"
    };
    static readonly HashSet<string> FileExtensions = new HashSet<string>(Names)
    {
        ".txt", ".md", ".rtf", ".log", ".pdf", ".doc", ".docx", ".docm", ".odt", ".wps",
        ".xls", ".xlsx", ".xlsm", ".csv", ".tsv", ".ods", ".et", ".ppt", ".pptx", ".pptm", ".odp", ".dps",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".tif", ".tiff", ".heic",
        ".mp3", ".wav", ".mp4", ".mov", ".mkv", ".zip", ".7z", ".rar",
        ".html", ".htm", ".css", ".js", ".ts", ".jsx", ".tsx", ".json", ".xml", ".yml", ".yaml",
        ".ini", ".toml", ".cs", ".csproj", ".sln", ".py", ".java", ".cpp", ".c", ".h", ".ps1", ".sql"
    };
    static readonly char[] PathSeparators = { '\\', '/' };
    static readonly char[] InvalidFileNameChars = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
    static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.CultureInvariant);
    static readonly Regex TitleDivider = new Regex(@" [-−] | ?[–—|] ?", RegexOptions.RightToLeft | RegexOptions.CultureInvariant);

    const int MaxHintLength = 512;
    const char Quoted = '\uFFFC';
    const string Action = "输入|键入|写入|写下|写|编辑|修改|搜索|搜|查找|找|计算|算|打开|关闭|查看|看|读取|读|点击|点|选择|选中|新建|保存|复制|粘贴|删除|发送|回复|播放|暂停|截图|滚动";
    const string WeChatAction = Action + "|发(?=消息|个|条|一|给|文件|图片)";
    static readonly Regex HintLead = new Regex(@"^\s*(?:(?:请|帮我|麻烦|先)\s*){0,4}(?<cue>切换到|切到|打开|在|使用|用)\s*", RegexOptions.CultureInvariant);
    static readonly Regex LocationEnd = new Regex(@"(?=(?:(?:的?窗口\s*)?(?:里面|里边|里|中|内)\s*[,，]?\s*|\s+)(?:" + Action + "))", RegexOptions.CultureInvariant);
    static readonly Regex ToolEnd = new Regex(@"(?=(?:" + Action + "))", RegexOptions.CultureInvariant);
    static readonly Regex WeChatLocationEnd = new Regex(@"(?=(?:(?:的?窗口\s*)?(?:里面|里边|里|中|内|上))?\s*[,，]?\s*(?:" + WeChatAction + "))", RegexOptions.CultureInvariant);
    static readonly Regex WeChatToolEnd = new Regex(@"(?=(?:" + WeChatAction + "))", RegexOptions.CultureInvariant);
    static readonly Regex AnotherTarget = new Regex(@"(?:[,，、;；。!?！？]|随后|然后|接着|再|并且?|同时|或者?|以及|和)\s*(?:(?:请|帮我|先|再|然后|接着)\s*)*(?:切换到|切到|打开|关闭|在|使用|用|到|去)", RegexOptions.CultureInvariant);

    // 只筛选快照中的身份和已知外壳。调用方在使用窗口前仍须校验实时身份。
    internal static bool Eligible(Target t)
    {
        if (t == null || t.H == IntPtr.Zero || t.Pid <= 0)
            return false;

        string process = ProcessName(t.Exe);
        return !SystemProcesses.Contains(process) &&
            (!Names.Equals(process, "explorer") || !ExplorerShellTitles.Contains(Normalize(t.Title)));
    }

    // Match orthographic variants only inside a target name. Never rewrite
    // the user's message, a contact name, a path, or the text to be inserted.
    static string Fold(string name) => name.Replace(" ", "").Replace("\u200b", "")
        .Replace("\ufeff", "").Replace("\u2060", "");

    static readonly Dictionary<string, string[]> SpokenApps = BuildSpokenApps();
    static Dictionary<string, string[]> BuildSpokenApps()
    {
        var names = new Dictionary<string, string[]>(Names);
        foreach (var pair in AppNames)
        {
            string compact = Fold(pair.Key);
            if (names.TryGetValue(compact, out var prior) && prior != pair.Value) names[compact] = null;
            else names[compact] = pair.Value;
        }
        return names;
    }

    static bool KnownApp(string name, out string[] processes) =>
        SpokenApps.TryGetValue(Fold(name), out processes) && processes != null;

    internal static bool RecognizedApp(string name) => KnownApp(Normalize(name), out _);

    internal static bool SameApplication(string first, string second) =>
        SameSpelling(first, second) ||
        KnownApp(Normalize(first), out var firstProcesses) &&
        KnownApp(Normalize(second), out var secondProcesses) && firstProcesses == secondProcesses;

    internal static bool Mentioned(string words, string app)
    {
        if (string.IsNullOrEmpty(app) || string.IsNullOrEmpty(words)) return false;
        if (words.IndexOf(app, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        // Some ASR providers emit “微 信” in one field and “微信” in another.
        // Equivalent spacing is fine. A synonym absent from the request isn't.
        var name = Fold(Normalize(app));
        return name.Length >= 2 && Fold(Normalize(words)).IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
    }
    internal static bool SameSpelling(string one, string two) =>
        Names.Equals(Fold(Normalize(one)), Fold(Normalize(two)));

    // A single missing, doubled, substituted or transposed character in a
    // well-known long app name. Never match arbitrary titles by edit distance.
    static bool Near(string input, string expected)
    {
        if (Math.Abs(input.Length - expected.Length) > 1) return false;
        bool chinese = expected.All(c => c >= 0x3400 && c <= 0x9fff);
        if (chinese)
        {
            if (input.Length < 3 || expected.Length < 3 || input.Length != expected.Length ||
                !input.All(c => c >= 0x3400 && c <= 0x9fff) || input[0] != expected[0]) return false;
        }
        else if (input.Length < 5 || expected.Length < 5 || !input.All(IsAsciiLetter) ||
            !expected.All(IsAsciiLetter)) return false;
        input = input.ToUpperInvariant();
        expected = expected.ToUpperInvariant();
        if (input.Length < expected.Length) (input,expected) = (expected,input);
        int i = 0;
        while (i < expected.Length && input[i] == expected[i]) i++;
        if (i == expected.Length) return true;
        if (input.Length != expected.Length) return input.Substring(i+1) == expected.Substring(i);
        return input.Substring(i+1) == expected.Substring(i+1) ||
            i + 1 < input.Length && input[i+1] == expected[i] && input[i] == expected[i+1] &&
            input.Substring(i+2) == expected.Substring(i+2);
    }
    static string[] NearbyApp(string name)
    {
        string word = Fold(name);
        if (word.Length < 3 || word.Length > 32 || word.EndsWith("吗",StringComparison.Ordinal) ||
            word.EndsWith("呢",StringComparison.Ordinal) || word.EndsWith("和",StringComparison.Ordinal)) return null;
        string[] result = null;
        foreach (var pair in SpokenApps)
        {
            if (pair.Value == null || !Near(word,pair.Key)) continue;
            if (result != null && result != pair.Value) return null;
            result = pair.Value;
        }
        return result;
    }

    // 返回最高匹配等级的所有候选，顺序与快照一致。
    internal static Target[] Match(IEnumerable<Target> candidates, string app)
    {
        string name = Unquote(Normalize(app));
        if (candidates == null || name.Length == 0)
            return Array.Empty<Target>();

        bool executable = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (!KnownApp(name, out string[] processes) && !executable)
            processes = NearbyApp(name);
        var matches = new List<Target>();
        var best = Quality.None;
        foreach (Target target in candidates)
        {
            if (!Eligible(target))
                continue;

            Quality quality = Compare(target, name, executable, processes);
            if (quality == Quality.None || quality < best)
                continue;
            if (quality > best)
            {
                matches.Clear();
                best = quality;
            }
            matches.Add(target);
        }
        return matches.ToArray();
    }

    static Quality Compare(Target target, string name, bool executable, string[] processes)
    {
        string process = ProcessName(target.Exe);
        if (executable)
            return process.Length != 0 && Names.Equals(name.Substring(0, name.Length - 4), process)
                ? Quality.Exact : Quality.None;
        if (Names.Equals(name, process))
            return Quality.Exact;

        string title = Normalize(target.Title);
        if (processes != null)
        {
            // 已知应用名由进程确认。打包应用可能由 Windows 窗口宿主显示。
            bool framedApp = Names.Equals(process, "ApplicationFrameHost") && FramedApps.Contains(processes[0]) &&
                KnownApp(title, out string[] framed) && framed == processes;
            return processes.Contains(process, Names) || framedApp ? Quality.Exact : Quality.None;
        }
        if (Names.Equals(name, title))
            return Quality.Exact;

        string file = FileDisplayName(title);
        var divider = TitleDivider.Match(title);
        if (divider.Success)
        {
            string label = title.Substring(divider.Index + divider.Length);
            string heading = FileDisplayName(title.Substring(0, divider.Index));
            bool appLabel = AppNames.TryGetValue(label, out string[] owners);
            if (Names.Equals(label, process) || (appLabel ? owners.Contains(process, Names) :
                FileStem(heading).Length != 0 && FileStem(file).Length == 0))
                file = heading;
        }
        if (Names.Equals(name, file))
            return Quality.Exact;
        string stem = FileStem(file);
        if (Names.Equals(name, stem)) return Quality.FileStem;
        string folded = Fold(name);
        if (folded.Length >= 2 && (Names.Equals(folded, Fold(file)) || Names.Equals(folded, Fold(stem))))
            return Quality.Folded;
        // Partial document titles need a substantial fragment, with no
        // missing version number. Return all ties for local disambiguation.
        if (folded.Length >= 4 && stem.Length > 0 && !TitleDivider.IsMatch(stem) && Fold(stem).StartsWith(folded, StringComparison.OrdinalIgnoreCase)
            && new string(stem.Where(char.IsDigit).ToArray()) == new string(name.Where(char.IsDigit).ToArray()))
            return Quality.Prefix;
        return Quality.None;
    }

    // 可在模型未提取名称时调用。只接受命令中单一、可在当前快照匹配的名称。
    internal static string Hint(string words, IEnumerable<Target> candidates)
    {
        if (candidates == null) return "";
        Target[] snapshot = null;
        return CommandTarget(words, name => Match(snapshot ??= candidates.ToArray(), name).Length != 0,
            LocationEnd, ToolEnd);
    }

    // These two app names are evidence even when their windows are absent.
    internal static string NamedWeChat(string words) =>
        CommandTarget(words, name => KnownApp(Normalize(name), out var apps) &&
            (apps == AppNames["微信"] || apps == AppNames["企业微信"]), WeChatLocationEnd, WeChatToolEnd);

    static string CommandTarget(string words, Func<string, bool> accepts, Regex locationEnd, Regex toolEnd)
    {
        if (string.IsNullOrWhiteSpace(words) || words.Length > MaxHintLength)
            return "";

        var lead = HintLead.Match(words);
        if (!lead.Success)
            return "";

        string tail = words.Substring(lead.Length).Trim().TrimEnd('。', '！', '!').TrimEnd();
        string outside = OutsideQuotes(tail);
        if (outside == null || outside.EndsWith("？", StringComparison.Ordinal) || outside.EndsWith("?", StringComparison.Ordinal))
            return "";

        string cue = lead.Groups["cue"].Value;
        if (cue == "打开" || cue == "切到" || cue == "切换到")
            return AnotherTarget.IsMatch(outside) ? "" : FindHint(tail, accepts);

        Regex endings = cue == "在" ? locationEnd : toolEnd;
        string hint = "";
        foreach (System.Text.RegularExpressions.Match end in endings.Matches(outside))
        {
            if (AnotherTarget.IsMatch(outside.Substring(end.Index)))
                continue;
            string found = FindHint(tail.Substring(0, end.Index), accepts);
            if (found.Length == 0)
                continue;
            if (hint.Length != 0 && !Names.Equals(Normalize(hint), Normalize(found)))
                return "";
            hint = found;
        }
        return hint;
    }

    // Never silently substitute the current app when the router overlooks a
    // literal application name. Field values and generic locations are not apps.
    internal static string NamedLocation(string words)
    {
        if (string.IsNullOrWhiteSpace(words)) return "";
        var lead = HintLead.Match(words);
        if (!lead.Success || lead.Groups["cue"].Value != "在") return "";
        string tail = words.Substring(lead.Length, Math.Min(220, words.Length - lead.Length)).TrimStart();
        var outside = OutsideQuotes(tail);
        if (outside == null) return "";
        var end = LocationEnd.Match(outside);
        if (!end.Success || end.Index < 1 || end.Index > 124) return "";
        string raw = tail.Substring(0,end.Index).Trim();
        string name = Unquote(raw);
        if (name.Length == 0) return "";
        if (name != raw) return name;
        var rest = outside.Substring(end.Index).TrimStart();
        if (rest.Length == 0 || "里中内的窗".IndexOf(rest[0]) < 0) return "";
        if (Regex.IsMatch(name, @"^(?:(?:当前|这[个里边]?|刚[才刚]|上[一个]+|本|该|前[面台]|同一[个]?|现在[的]?|活动|正在使用[的]?|选中[的]?|眼前[的]?)(?:的)?(?:软件|应用|窗口|页面|网页|程序|文档|界面|地方)?|窗口|文档|页面|网页|界面|这里|上面|下面|里面|左边|右边)$|(?:输入框|编辑框|文本框|文本域|搜索框|搜索栏|地址栏|目的地|查询栏|表格|表单|按钮|菜单|列表|对话框|字段|选项|工具栏|标题栏|下拉框|单元格|内容|这页|栏|框|列|行)$",
            RegexOptions.CultureInvariant)) return "";
        return name;
    }

    static string FindHint(string span, Func<string, bool> accepts)
    {
        string name = Unquote(span.Trim());
        string outside = OutsideQuotes(name);
        if (name.Length == 0 || outside == null || outside.IndexOf(Quoted) >= 0)
            return "";
        return accepts(name) ? name : "";
    }

    static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        try { return Spaces.Replace(value.Normalize(NormalizationForm.FormKC).Trim(), " "); }
        catch (ArgumentException) { return ""; }
    }

    static string ProcessName(string value)
    {
        string name = Normalize(value);
        name = name.Substring(name.LastIndexOfAny(PathSeparators) + 1);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
    }

    static string FileDisplayName(string title)
    {
        string file = title.Trim(' ', '*');
        bool drivePath = file.Length > 2 && file[1] == ':' && (file[2] == '\\' || file[2] == '/');
        return drivePath || file.StartsWith(@"\\", StringComparison.Ordinal)
            ? file.Substring(file.LastIndexOfAny(PathSeparators) + 1) : file;
    }

    static string FileStem(string file)
    {
        int dot = file.LastIndexOf('.');
        return dot > 0 && file.IndexOfAny(InvalidFileNameChars) < 0 && FileExtensions.Contains(file.Substring(dot))
            ? file.Substring(0, dot) : "";
    }

    static string Unquote(string text)
    {
        char close = text.Length >= 2 ? QuoteEnd(text[0]) : '\0';
        return close != '\0' && close == text[text.Length - 1] ? text.Substring(1, text.Length - 2).Trim() : text;
    }

    static char QuoteEnd(char c)
    {
        switch (c)
        {
            case '"': return '"';
            case '\'': return '\'';
            case '＂': return '＂';
            case '＇': return '＇';
            case '“': return '”';
            case '‘': return '’';
            case '「': return '」';
            case '『': return '』';
            case '《': return '》';
            case '〈': return '〉';
            default: return '\0';
        }
    }

    // 保留索引，使命令结构只能使用引号之外的字词。
    static string OutsideQuotes(string text)
    {
        var masked = text.ToCharArray();
        var ends = new Stack<char>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (ends.Count != 0)
                masked[i] = Quoted;
            if ((c == '\'' || c == '’') && i > 0 && i + 1 < text.Length &&
                IsAsciiLetter(text[i - 1]) && IsAsciiLetter(text[i + 1]))
                continue;
            if (ends.Count != 0 && c == ends.Peek())
            {
                ends.Pop();
                continue;
            }
            char close = QuoteEnd(c);
            if (close != '\0')
            {
                masked[i] = Quoted;
                ends.Push(close);
            }
            else if ("”’」』》〉".IndexOf(c) >= 0)
                return null;
        }
        return ends.Count == 0 ? new string(masked) : null;
    }

    static bool IsAsciiLetter(char c) => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z';

    static Dictionary<string, string[]> BuildAppNames()
    {
        var names = new Dictionary<string, string[]>(Names);
        void Add(string[] processes, params string[] labels)
        {
            foreach (string label in processes.Concat(labels))
                names[label] = processes;
        }

        Add(new[] { "notepad", "notepadapp" }, "记事本", "記事本", "Windows 记事本", "Windows 記事本", "Windows Notepad");
        Add(new[] { "wordpad", "write" }, "写字板", "寫字板");
        Add(new[] { "calculatorapp", "calculator", "calc" }, "计算器", "計算器", "計算機", "小算盤", "Windows 计算器");
        Add(new[] { "mspaint", "paint" }, "画图", "小畫家", "Microsoft Paint", "Paint 画图");
        Add(new[] { "explorer" }, "文件资源管理器", "资源管理器", "檔案總管", "File Explorer", "Windows Explorer");
        Add(new[] { "systemsettings" }, "设置", "設定", "Windows 设置", "Windows 設定", "Windows Settings", "Settings");
        Add(new[] { "windowsterminal", "wt" }, "Windows Terminal", "终端", "終端機", "Windows 终端");
        Add(new[] { "snippingtool" }, "截图工具", "截圖工具", "剪取工具", "截图和草图", "Snip & Sketch", "Snipping Tool");
        Add(new[] { "microsoft.photos", "photosapp" }, "照片", "Photos", "Microsoft Photos", "微软照片");
        Add(new[] { "winstore.app" }, "Microsoft Store", "微软商店", "应用商店", "Microsoft 应用商店");
        Add(new[] { "microsoft.notes", "stickynotes" }, "便笺", "便签", "自黏便箋", "Sticky Notes", "Microsoft Sticky Notes");
        Add(new[] { "msedge" }, "Edge", "Microsoft Edge", "Edge 浏览器", "微软浏览器", "微软 Edge", "微软 Edge 浏览器", "Microsoft Edge 浏览器");
        Add(new[] { "chrome" }, "Google Chrome", "Google 浏览器", "谷歌 Chrome", "Chrome 浏览器", "谷歌浏览器", "谷歌瀏覽器");
        Add(new[] { "firefox" }, "Mozilla Firefox", "火狐", "火狐浏览器", "火狐瀏覽器");
        Add(new[] { "winword" }, "Word", "Microsoft Word");
        Add(new[] { "excel" }, "Microsoft Excel");
        Add(new[] { "powerpnt" }, "PowerPoint", "Microsoft PowerPoint");
        Add(new[] { "code" }, "VS Code", "Visual Studio Code");
        Add(new[] { "notepad++" });
        Add(new[] { "wechat", "weixin" }, "微信", "微信电脑版", "电脑版微信", "微信桌面版", "微信 PC 版", "微信客户端", "威信");
        Add(new[] { "qq", "qqnt" }, "腾讯 QQ", "騰訊 QQ", "腾讯扣扣", "扣扣");
        Add(new[] { "dingtalk", "dingtalkmain" }, "钉钉", "釘釘");
        Add(new[] { "wemeetapp", "wemeet", "tencentmeeting" }, "腾讯会议", "騰訊會議", "Tencent Meeting");
        Add(new[] { "baidunetdisk" }, "百度网盘", "百度網盤");
        Add(new[] { "cloudmusic" }, "网易云音乐", "网易云", "網易雲音樂");
        Add(new[] { "qqmusic" }, "QQ音乐", "QQ音樂");
        Add(new[] { "bilibili" }, "哔哩哔哩", "哔哩哔哩客户端");
        Add(new[] { "steam" }, "Steam 客户端");
        Add(new[] { "cursor" }, "Cursor 编辑器");
        Add(new[] { "codex" }, "Codex 桌面版", "OpenAI Codex");
        Add(new[] { "chatgpt" }, "ChatGPT 桌面版");
        Add(new[] { "slack" });
        Add(new[] { "zoom" }, "Zoom Workplace");
        Add(new[] { "brave" }, "Brave 浏览器");
        Add(new[] { "opera" }, "Opera 浏览器");
        Add(new[] { "vivaldi" }, "Vivaldi 浏览器");
        Add(new[] { "onenote", "onenotem" }, "Microsoft OneNote");
        Add(new[] { "typora" });
        Add(new[] { "obsidian" });
        Add(new[] { "notion" });
        Add(new[] { "feishu", "lark" }, "飞书", "飛書");
        Add(new[] { "wps" }, "WPS Office", "金山文档");
        Add(new[] { "rcremote" }, "RC Remote", "RC 远程", "RC 远程桌面");
        Add(new[] { "ms-teams", "teams" }, "Microsoft Teams", "微软 Teams");
        Add(new[] { "outlook", "olk" }, "Microsoft Outlook");
        Add(new[] { "discord" });
        Add(new[] { "telegram" }, "Telegram Desktop", "电报");
        Add(new[] { "spotify" });
        Add(new[] { "photoshop" }, "Adobe Photoshop", "PS");
        Add(new[] { "obs64", "obs32" }, "OBS", "OBS Studio");
        Add(new[] { "devenv" }, "Visual Studio", "Microsoft Visual Studio");
        Add(new[] { "winrar" }, "WinRAR 压缩文件管理器");
        Add(new[] { "wxwork", "wecom" }, "企业微信", "企業微信", "企微", "WeChat Work", "企业威信", "企业微信电脑版");
        return names;
    }
}
