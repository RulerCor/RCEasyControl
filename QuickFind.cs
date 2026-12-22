using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

sealed partial class PanelUI
{
    private sealed class MatchRow
    {
        internal string Kind, Title, Details, Terms;
        internal Action Choose;
        internal int Score(string query)
        {
            if (query.Length == 0)
                return 1;
            if (Title.Equals(query, StringComparison.OrdinalIgnoreCase))
                return 5;
            if (Title.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                return 4;
            if (Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return 3;
            string combined = Kind + " " + Title + " " + Terms;
            return query.Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries)
                .All(part => combined.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) ? 2 : 0;
        }
    }

    // A search can select a local target or open a task preview. It cannot read a target or run a task.
    private static bool SpokenSearch(string words, out string kind, out string query)
    {
        kind = query = "";
        if (string.IsNullOrWhiteSpace(words) || words.Length > 140)
            return false;
        var m = Regex.Match(words.Trim(), @"^(?:(?:请\s*)?(?:查?找|搜[索]?)\s*(窗口|任务)|find\s+(window|task)\b)\s*[,，]?\s*([^\r\n？?！!。，,;；]+?)[。.]*$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
        if (!m.Success)
            return false;
        query = m.Groups[3].Value.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 96)
            return false;
        kind = m.Groups[1].Value == "窗口" || m.Groups[2].Value.Equals("window", StringComparison.OrdinalIgnoreCase) ? "窗口" : "任务";
        return true;
    }

    private void QuickFind(string query = "", string kind = "")
    {
        if (mcp || working || InSheet || selecting || voiceCancel != null)
            return;
        RefreshPreferences();
        var options = new List<MatchRow>();
        void Tool(string title, string detail, string terms, Action action)
        {
            options.Add(new MatchRow { Kind = "功能", Title = title, Details = detail, Terms = terms, Choose = action });
        }
        if (desks.Count < Limit)
            Tool("新建并行任务", "Ctrl + N", "并发 new parallel window", () => NewPanel(false));
        Tool("Codex 接入", "MCP", "连接 注册 客户端 窗口授权 mcp connect", ConnectionPanel);
        Tool("语音与模型设置", "", "中英 听写 安装 麦克风 模型 语音包 下载 settings speech voice", Settings);
        if (ConsumerMode)
        {
            Tool("系统代理", "按服务商选择", "代理 网络 地址 连接 模型 服务商 proxy Windows", OpenProxyChoices);
            Tool("选择模型与速度", "", "快速 模型 配置 快速档 fast flash", OpenModelSetup);
            Tool("练习一次", "离线", "示例 上手", () => _ = Local(false, true));
            Tool("听写和语音包", "", "语音包 麦克风 中英", OpenVoiceChoices);
        }
        else Tool("查看本地指令", "", "语法 示例 帮助 快捷键 help syntax", Syntax);
        Tool("打开任务库", "", "保存 任务 模板 library recipes", () => Library());
        Tool("切换紧凑模式", "", "小窗 compact", () => SetCompact(!compact));
        Tool("协作浮窗", "F9", "改口 连续对话 语音 任务 实时 live", ToggleCompanion);
        Tool("桌面讲解", "只读", "显示器 屏幕 实时 选择 局部 讲解 教学 screen guide", OpenLesson);
        Tool("查看耗时", "P50 · P95", "延迟 图形 RCG 性能 统计 latency", Diagnostics);
        Tool("指给我看", "引导", "标记 指针 位置 画笔 guide", () => R("Guide").IsChecked = true);
        Tool("朗读所选文字", "本机", "语音 播报 读出 speak", () => _ = SpeakSelection());
        Tool("停止朗读", "本机", "打断 stop voice", () => _ = speaker.StopAsync());
        Tool("清除标记", "", "清空便签 清除引导 clear", ClearMarks);
        foreach (var task in prefs.Recipes.Where(r => !ConsumerMode || r.Model))
        {
            var item = task;
            options.Add(new MatchRow
            {
                Kind = "任务",
                Title = item.Name,
                Details = item.Model ? "模型" : "本地",
                Choose = () => Library(item)
            });
        }
        foreach (var window in picker.Items.OfType<Target>())
        {
            var item = window;
            options.Add(new MatchRow
            {
                Kind = "窗口",
                Title = string.IsNullOrEmpty(item.Title) ? item.Exe ?? "" : item.Title,
                Details = item.Exe,
                Terms = item.Exe,
                Choose = () =>
                {
                    if (!picker.Items.Contains(item))
                    {
                        Status("窗口列表已变化，请重新查找。", true);
                        return;
                    }
                    picker.SelectedItem = item;
                    Status("已选择  " + item.Exe + "。按 Ctrl + R 读取窗口。");
                }
            });
        }

        var rows = new ListBox { MaxHeight = 368, MinHeight = 118, Margin = new Thickness(0, 12, 0, 8) };
        AutomationPropertiesShim(rows, "查找结果");
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 23 };
        void Pick()
        {
            var match = (rows.SelectedItem as ListBoxItem)?.Tag as MatchRow;
            if (match == null || !InSheet || working || voiceCancel != null)
                return;
            Dismiss();
            match.Choose();
        }
        BeginSheet(kind.Length == 0 ? "快速查找" : "查找" + kind, "选择", Pick);
        var search = Field(kind.Length == 0 ? "窗口、已保存的任务或功能" : "按名称查找", query, 96);
        Body.Children.Add(rows);
        Body.Children.Add(summary);
        Line("按 ↑ ↓ 选择，按 Enter 打开，Esc 取消。这里不会读取窗口或执行任务。");
        if (kind.Length == 0)
            Line("按住 F8 说「找窗口 记事本」或「找任务 每日查询」。");

        void Filter()
        {
            string term = search.Text.Trim();
            var results = options.Where(row => kind.Length == 0 || row.Kind == kind)
                .Select(row => new { Row = row, Score = row.Score(term) }).Where(r => r.Score > 0)
                .OrderByDescending(r => r.Score).Select(r => r.Row).ToArray();
            rows.Items.Clear();
            foreach (var item in results.Take(80))
            {
                var panel = new DockPanel();
                var icon = new TextBlock { Text = item.Kind, FontSize = 13, Width = 52, VerticalAlignment = VerticalAlignment.Center };
                panel.Children.Add(icon);
                var detail = new TextBlock
                {
                    Text = item.Details ?? "",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(10, 0, 0, 0),
                    MaxWidth = 102,
                    Opacity = .74,
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(detail, Dock.Right);
                panel.Children.Add(detail);
                panel.Children.Add(new TextBlock { Text = item.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 16 });
                var entry = new ListBoxItem { Content = panel, Tag = item, ToolTip = item.Title };
                AutomationPropertiesShim(entry, item.Kind + "  " + item.Title);
                entry.MouseDoubleClick += (sender, e) => { e.Handled = true; Pick(); };
                rows.Items.Add(entry);
            }
            B("Accept").IsEnabled = rows.Items.Count > 0;
            rows.SelectedIndex = rows.Items.Count > 0 ? 0 : -1;
            if (rows.SelectedItem != null)
                rows.ScrollIntoView(rows.SelectedItem);
            summary.Text = results.Length == 0 ? "没有匹配项。可先刷新窗口列表，或换一个关键词。"
                : "找到 " + results.Length + " 项" + (results.Length > 80 ? "，显示前 80 项。输入更多关键词可缩小范围。" : "。");
        }
        search.TextChanged += (sender, e) => Filter();
        search.PreviewKeyDown += (sender, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Pick();
                return;
            }
            if (rows.Items.Count == 0 || e.Key != Key.Up && e.Key != Key.Down)
                return;
            e.Handled = true;
            rows.SelectedIndex = Math.Max(0, Math.Min(rows.Items.Count - 1, rows.SelectedIndex + (e.Key == Key.Up ? -1 : 1)));
            rows.ScrollIntoView(rows.SelectedItem);
        };
        rows.PreviewKeyDown += (sender, e) => { if (e.Key == Key.Enter) { e.Handled = true; Pick(); } };
        Filter();
        search.Loaded += (sender, e) =>
        {
            if (!InSheet || !Body.Children.Contains(search))
                return;
            search.Focus();
            search.SelectAll();
        };
        search.Focus();
    }
}
