using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

sealed partial class PanelUI
{
    private sealed class MatchRow
    {
        internal string Kind, Title, Details, Terms;
        internal Action Choose;
        internal bool OpensPage;
        internal string ActionLabel;
        internal Target Window;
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
            string combined = Kind + " " + Title + " " + Details + " " + Terms;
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

    private void QuickFind(string query = "", string kind = "", string filter = null,
        (string Kind, string Title)? restore = null)
    {
        if (mcp || working || InSheet || selecting || voiceCancel != null)
            return;
        RefreshPreferences();
        var options = new List<MatchRow>();
        void Tool(string title, string detail, string terms, Action action, bool page = false, string actionLabel = null)
        {
            options.Add(new MatchRow { Kind = "功能", Title = title, Details = detail, Terms = terms, Choose = action,
                OpensPage = page, ActionLabel = actionLabel ?? (page ? "打开" : title) });
        }
        if (ConsumerMode || desks.Count < Limit)
            Tool("并行任务", ConsumerMode ? "查看进度，继续输入下一项要求" : "打开新的任务窗口", "并发 新建 new parallel window", () =>
            {
                if (ConsumerMode) OpenTaskList(true); else NewPanel(false);
            }, actionLabel: ConsumerMode ? "查看任务" : "新建任务窗口");
        Tool("Codex 接入", "MCP", "连接 注册 客户端 窗口授权 mcp connect", ConnectionPanel, true);
        Tool("语音与模型设置", "", "中英 听写 安装 麦克风 模型 语音包 下载 settings speech voice", Settings, true);
        if (ConsumerMode)
        {
            Tool("系统代理", "按服务商选择", "代理 网络 地址 连接 模型 服务商 proxy Windows", OpenProxyChoices, true);
            Tool("选择模型与速度", "切换已保存的模型，或连接新模型", "快速 模型 配置 快速档 fast flash", OpenModelSetup, true);
            Tool("练习一次", "只操作离线示例窗口", "示例 上手", () => _ = Local(false, true), actionLabel: "开始离线练习");
            Tool("听写和语音包", "", "语音包 麦克风 中英", OpenVoiceChoices, true);
            Tool("软件更新", UpdateLabel, "版本 检查 下载 安装 update", OpenUpdates, true);
        }
        else
        {
            Tool("查看本地指令", "", "语法 示例 帮助 快捷键 help syntax", Syntax, true);
            Tool("刷新窗口", "更新可选窗口列表", "重载 refresh", () => _ = Refresh());
            Tool("持续观察", "只读取本机选定窗口", "观察 watch", () => _ = Watch());
            Tool("练习一次", "只操作离线示例窗口", "离线练习 示例 上手", () => _ = Local(false, true), actionLabel: "开始离线练习");
        }
        Tool("打开任务库", "", "保存 任务 模板 library recipes", () => Library(), true);
        Tool("切换紧凑模式", "", "小窗 compact", () => SetCompact(!compact));
        Tool("协作浮窗", "F9", "改口 连续对话 语音 任务 实时 live", ToggleCompanion);
        Tool("桌面讲解", "只读", "显示器 屏幕 实时 选择 局部 讲解 教学 screen guide", OpenLesson);
        Tool("详细日志", "查看或导出", "失败 错误 记录 诊断 日志 log", OpenLogPanel, true);
        Tool("查看耗时", "查看任务用时和各阶段记录", "延迟 图形 RCG 性能 统计 latency", Diagnostics, true);
        Tool("指给我看", "标出位置，由你操作", "标记 指针 位置 画笔 guide", () => R("Guide").IsChecked = true,
            actionLabel: "启用指引");
        Tool("朗读所选文字", "在本机朗读", "语音 播报 读出 speak", () => _ = SpeakSelection(), actionLabel: "朗读所选文字");
        Tool("停止朗读", "", "打断 stop voice", () => _ = speaker.StopAsync(), actionLabel: "停止朗读");
        Tool("清除标记", "", "清空便签 清除引导 clear", ClearMarks, actionLabel: "清除标记");
        foreach (var task in prefs.Recipes.Where(r => !ConsumerMode || r.Model))
        {
            var item = task;
            options.Add(new MatchRow
            {
                Kind = "任务",
                Title = string.IsNullOrWhiteSpace(item.Name) ? "未命名任务" : item.Name,
                Details = item.Model ? "模型任务" : "本地任务",
                ActionLabel = "预览任务",
                OpensPage = true, Choose = () => Library(item)
            });
        }
        foreach (var window in picker.Items.OfType<Target>())
        {
            var item = window;
            options.Add(new MatchRow
            {
                Kind = "窗口",
                Title = string.IsNullOrWhiteSpace(item.Title) ? item.Exe ?? "未命名窗口" : item.Title,
                Details = ReferenceEquals(picker.SelectedItem, item) ? "已选窗口  " + item.Exe : item.Exe,
                Terms = item.Exe,
                ActionLabel = "选定窗口",
                Window = item,
                Choose = () =>
                {
                    picker.SelectedItem = item;
                    Status("已选窗口  " + item);
                }
            });
        }

        var rows = new ListBox { MaxHeight = 276, Padding = new Thickness(4), Margin = new Thickness(0, 8, 0, 0) };
        ScrollViewer.SetCanContentScroll(rows, false);
        PreferenceBrush(rows, Control.BackgroundProperty, "Crystal", "Surface");
        rows.SetResourceReference(Control.BorderBrushProperty, "Line");
        rows.BorderThickness = new Thickness(1);
        AutomationPropertiesShim(rows, "查找结果");
        AutomationProperties.SetAutomationId(rows, "QuickFindResults");
        var summary = PreferenceText("", 14);
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        summary.VerticalAlignment = VerticalAlignment.Center;
        summary.Margin = new Thickness(0, 4, 8, 4);
        var categories = new ComboBox { MinHeight = 44, FontSize = 15, MinWidth = 126, Margin = new Thickness(0, 4, 12, 4) };
        var filters = new[] { "", "窗口", "任务", "功能" };
        categories.ItemsSource = new[] { "全部类型", "窗口", "任务", "功能" };
        categories.SelectedIndex = Math.Max(0, Array.IndexOf(filters, filter));
        AutomationPropertiesShim(categories, "结果类型");
        AutomationProperties.SetAutomationId(categories, "QuickFindType");
        string Scope() => kind.Length > 0 ? kind : filters[Math.Max(0, categories.SelectedIndex)];
        var resultHeader = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (kind.Length == 0) resultHeader.Children.Add(categories);
        resultHeader.Children.Add(summary);
        var markerStyle = new Style(typeof(Border));
        markerStyle.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Hidden));
        markerStyle.Triggers.Add(new DataTrigger
        {
            Binding = new Binding(nameof(ListBoxItem.IsSelected))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ListBoxItem), 1)
            },
            Value = true,
            Setters = { new Setter(UIElement.VisibilityProperty, Visibility.Visible) }
        });
        TextBox search = null;
        void Pick()
        {
            var match = (rows.SelectedItem as ListBoxItem)?.Tag as MatchRow;
            if (match == null || !InSheet || working || voiceCancel != null)
                return;
            if (match.Window != null && !picker.Items.Contains(match.Window))
            {
                Filter();
                PreferenceStatus(summary, "这个窗口已不在列表中。请重新选择。", true);
                return;
            }
            if (match.OpensPage)
            {
                string typed = search.Text, scope = Scope();
                OpenChild(match.Choose, () => QuickFind(typed, kind, scope, (match.Kind, match.Title)));
            }
            else { Dismiss(); match.Choose(); }
        }
        BeginSheet(kind.Length == 0 ? "快速查找" : "查找" + kind, "选择", Pick);
        var label = PreferenceText(kind.Length == 0 ? "窗口、已保存的任务或功能" : "按名称查找", 15, true);
        label.Margin = new Thickness(0, 0, 0, 6);
        Body.Children.Add(label);
        search = new TextBox { Text = query, MaxLength = 96, MinHeight = 44, FontSize = 16 };
        PreferenceBrush(search, Control.BackgroundProperty, "Field", "Paper");
        AutomationProperties.SetLabeledBy(search, label);
        AutomationProperties.SetAutomationId(search, "QuickFindQuery");
        AutomationProperties.SetHelpText(search, UiText.Text("按上下键选项，按 Enter 确认。在主界面也可按住 F8 说找窗口或找任务，再说名称。"));
        Body.Children.Add(search);
        Body.Children.Add(resultHeader);
        Body.Children.Add(rows);

        rows.SelectionChanged += (sender, e) =>
        {
            var match = (rows.SelectedItem as ListBoxItem)?.Tag as MatchRow;
            B("Accept").Content = match?.ActionLabel ?? UiText.Text("选择");
            B("Accept").IsEnabled = match != null;
        };

        void Filter()
        {
            string term = search.Text.Trim();
            string scope = Scope();
            var results = options.Where(row => (scope.Length == 0 || row.Kind == scope) &&
                    (row.Window == null || picker.Items.Contains(row.Window)))
                .Select(row => new { Row = row, Score = row.Score(term) }).Where(r => r.Score > 0)
                .OrderByDescending(r => r.Score).Select(r => r.Row).ToArray();
            rows.Items.Clear();
            foreach (var item in results.Take(80))
            {
                var panel = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var marker = new Border
                {
                    Style = markerStyle, Width = 3, Height = 20, Margin = new Thickness(2, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
                    RenderTransform = new SkewTransform(-14, 0), RenderTransformOrigin = new Point(.5, .5)
                };
                marker.SetResourceReference(Border.BackgroundProperty, "Signal");
                panel.Children.Add(marker);
                var text = new StackPanel();
                text.Children.Add(PreferenceText(item.Title, 16, true));
                var details = new[] { scope.Length == 0 ? item.Kind : "", item.Details };
                string caption = string.Join("  ", details.Where(value => !string.IsNullOrWhiteSpace(value)));
                if (caption.Length > 0)
                {
                    var detail = PreferenceText(caption, 14);
                    detail.SetResourceReference(TextBlock.ForegroundProperty, "Secondary");
                    text.Children.Add(detail);
                }
                panel.Children.Add(text);
                var entry = new ListBoxItem { Content = panel, Tag = item, MinHeight = 44 };
                AutomationPropertiesShim(entry, item.Kind + "  " + item.Title);
                if (!string.IsNullOrWhiteSpace(item.Details)) AutomationProperties.SetHelpText(entry, item.Details);
                entry.MouseDoubleClick += (sender, e) => { e.Handled = true; Pick(); };
                rows.Items.Add(entry);
            }
            rows.SelectedItem = rows.Items.OfType<ListBoxItem>().FirstOrDefault(entry =>
            {
                var item = (MatchRow)entry.Tag;
                return restore.HasValue && restore.Value.Kind == item.Kind && restore.Value.Title == item.Title;
            }) ?? rows.Items.OfType<ListBoxItem>().FirstOrDefault();
            restore = null;
            if (rows.SelectedItem != null)
                rows.ScrollIntoView(rows.SelectedItem);
            B("Accept").IsEnabled = rows.SelectedItem != null;
            rows.Visibility = rows.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
            PreferenceStatus(summary, results.Length == 0 ? "没有匹配项。可换个关键词。"
                : results.Length > 80 ? "显示前 80 项。可继续输入来缩小范围。" : "找到 " + results.Length + " 项",
                announce: false);
        }
        categories.SelectionChanged += (sender, e) => Filter();
        search.TextChanged += (sender, e) => Filter();
        bool composingSearch = false;
        TextCompositionManager.AddPreviewTextInputStartHandler(search, (sender, e) => composingSearch = true);
        TextCompositionManager.AddPreviewTextInputHandler(search, (sender, e) => composingSearch = false);
        search.LostKeyboardFocus += (sender, e) => composingSearch = false;
        search.PreviewKeyDown += (sender, e) =>
        {
            if (composingSearch || Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (!e.IsRepeat) Pick();
                return;
            }
            if (rows.Items.Count == 0 || e.Key != Key.Up && e.Key != Key.Down)
                return;
            e.Handled = true;
            rows.SelectedIndex = Math.Max(0, Math.Min(rows.Items.Count - 1, rows.SelectedIndex + (e.Key == Key.Up ? -1 : 1)));
            rows.ScrollIntoView(rows.SelectedItem);
        };
        rows.PreviewKeyDown += (sender, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (!e.IsRepeat) Pick();
            }
        };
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
