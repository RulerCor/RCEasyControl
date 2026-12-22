using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

internal static class TargetResolver
{
    enum Quality { None, FileStem, Exact }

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
    static readonly Regex HintLead = new Regex(@"^\s*(?:(?:请|帮我|麻烦|先)\s*){0,4}(?<cue>切换到|切到|打开|在|使用|用)\s*", RegexOptions.CultureInvariant);
    static readonly Regex LocationEnd = new Regex(@"(?=(?:(?:的?窗口\s*)?(?:里面|里边|里|中|内)\s*[,，]?\s*|\s+)(?:" + Action + "))", RegexOptions.CultureInvariant);
    static readonly Regex ToolEnd = new Regex(@"(?=(?:" + Action + "))", RegexOptions.CultureInvariant);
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

    // 返回最高匹配等级的所有候选，顺序与快照一致。
    internal static Target[] Match(IEnumerable<Target> candidates, string app)
    {
        string name = Unquote(Normalize(app));
        if (candidates == null || name.Length == 0)
            return Array.Empty<Target>();

        bool executable = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        AppNames.TryGetValue(name, out string[] processes);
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
                AppNames.TryGetValue(title, out string[] framed) && framed == processes;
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
        return Names.Equals(name, FileStem(file)) ? Quality.FileStem : Quality.None;
    }

    // 可在模型未提取名称时调用。只接受命令中单一、可在当前快照匹配的名称。
    internal static string Hint(string words, IEnumerable<Target> candidates)
    {
        if (candidates == null || string.IsNullOrWhiteSpace(words) || words.Length > MaxHintLength)
            return "";

        var lead = HintLead.Match(words);
        if (!lead.Success)
            return "";

        string tail = words.Substring(lead.Length).Trim().TrimEnd('。', '！', '!').TrimEnd();
        string outside = OutsideQuotes(tail);
        if (outside == null || outside.EndsWith("？", StringComparison.Ordinal) || outside.EndsWith("?", StringComparison.Ordinal))
            return "";

        string cue = lead.Groups["cue"].Value;
        Target[] snapshot = null;
        if (cue == "打开" || cue == "切到" || cue == "切换到")
            return AnotherTarget.IsMatch(outside) ? "" : FindHint(tail, candidates, ref snapshot);

        Regex endings = cue == "在" ? LocationEnd : ToolEnd;
        string hint = "";
        foreach (System.Text.RegularExpressions.Match end in endings.Matches(outside))
        {
            if (AnotherTarget.IsMatch(outside.Substring(end.Index)))
                continue;
            string found = FindHint(tail.Substring(0, end.Index), candidates, ref snapshot);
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

    static string FindHint(string span, IEnumerable<Target> candidates, ref Target[] snapshot)
    {
        string name = Unquote(span.Trim());
        string outside = OutsideQuotes(name);
        if (name.Length == 0 || outside == null || outside.IndexOf(Quoted) >= 0)
            return "";
        if (snapshot == null)
            snapshot = candidates.ToArray();
        return Match(snapshot, name).Length != 0 ? name : "";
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
        Add(new[] { "msedge" }, "Edge", "Microsoft Edge", "Edge 浏览器", "微软浏览器");
        Add(new[] { "chrome" }, "Google Chrome", "Chrome 浏览器", "谷歌浏览器", "谷歌瀏覽器");
        Add(new[] { "firefox" }, "Mozilla Firefox", "火狐", "火狐浏览器", "火狐瀏覽器");
        Add(new[] { "winword" }, "Word", "Microsoft Word");
        Add(new[] { "excel" }, "Microsoft Excel");
        Add(new[] { "powerpnt" }, "PowerPoint", "Microsoft PowerPoint");
        Add(new[] { "code" }, "VS Code", "Visual Studio Code");
        Add(new[] { "notepad++" });
        Add(new[] { "wechat", "weixin" }, "微信");
        Add(new[] { "wxwork", "wecom" }, "企业微信", "企業微信");
        return names;
    }
}
