using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

sealed partial class PanelUI
{
    internal Func<ModelOptions, CancellationToken, Task<string[]>> DiscoverModels = ModelCatalog.ListAsync;
    sealed class Preset
    {
        internal string Id, Label;
        public override string ToString() => Label;
    }
    static void RequireSetting(bool valid, string explanation)
    {
        if (!valid) throw new InvalidOperationException(explanation);
    }
    bool ModelReady
    {
        get
        {
            if (prefs.AskForKey && string.IsNullOrEmpty(prefs.Key)) return false;
            try { CheckModel(prefs.Options()); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }
    static void CheckModel(ModelOptions options)
    {
        var endpoint = Planner.Endpoint(options);
        RequireSetting(Planner.IsModelId(options.Model) && options.Model.Length <= 180, "请选择模型，或填写完整模型名。");
        try { Planner.CheckServiceKey(endpoint, options.Key); }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException(string.IsNullOrEmpty(options.Key) ? "请填写这个服务的 API 密钥。" : "密钥格式有误，请检查空格和特殊字符。");
        }
        RequireSetting(!Planner.ContainsModelKey(options.Model, options.Key), "请检查模型名，密钥只填在专用框内。");
        ModelCatalog.ApplyMode(new Dictionary<string, object>(), endpoint, options.Model, options.Mode,
            options.Responses || endpoint.AbsolutePath.TrimEnd('/').EndsWith("/responses", StringComparison.OrdinalIgnoreCase));
    }
    static string SavedCaption(SavedModel item)
    {
        // Show the exact destination for custom routes, without credentials.
        var provider = ModelCatalog.Identify(item.Url);
        string model = item.EffectiveModel;
        if (!Planner.IsModelId(model) || Planner.ContainsModelKey(model, item.Key))
            return "请重新配置模型";
        string service = provider.Name;
        if (provider.Id == "custom" || provider.Id == "qwen" ||
            !string.Equals(provider.Endpoint, item.Url, StringComparison.Ordinal))
        {
            try
            {
                var uri = Planner.Endpoint(new ModelOptions { Url = item.Url, Key = item.Key });
                service = uri.Authority;
                if (provider.Id != "qwen")
                {
                    var path = uri.AbsolutePath.TrimEnd('/');
                    foreach (string route in new[] { "/chat/completions", "/responses" })
                        if (path.EndsWith(route, StringComparison.Ordinal)) path = path.Substring(0, path.Length - route.Length);
                    if (path != "/v1") service += path;
                    service += item.Responses ? " · Responses" : " · Chat";
                }
            }
            catch { return "请重新配置模型"; }
        }
        string mode = string.IsNullOrEmpty(item.Mode) ? "" : " · " + ModelCatalog.ModeName(item.Mode);
        if (item.Mode == "fast" || item.Mode == "ultrafast") mode += "（加价）";
        var label = ModelCatalog.ModelName(model);
        if (label.StartsWith(service + " ", StringComparison.OrdinalIgnoreCase)) label = label.Substring(service.Length + 1);
        return service + "   " + label + mode;
    }
    void ResetModelContext()
    {
        ClearCompanionContext();
        ClearFollowup();
        EndReplySession();
        ResetGuideBindings();
        HideResult();
    }
    void RevokeRemovedModels(Preferences before, Preferences after)
    {
        var keep = after.Choices();
        var removed = before.Choices().Where(a => !keep.Any(b => b.Same(a) &&
            a.Id == b.Id && a.Key == b.Key && a.Remember == b.Remember)).ToList();
        if (removed.Count == 0) return;
        foreach (var panel in desks.ToArray())
        {
            if (panel == this || panel.store != store || !panel.ConsumerMode || panel.closingPanel) continue;
            var active = SavedModel.From(panel.prefs);
            if (!panel.prefs.SaveModel || !removed.Any(a => a.Same(active) && a.Id == active.Id)) continue;
            panel.Stop("此模型已在另一个任务窗口移除或更换。");
            panel.prefs.ClearSelection();
            panel.RefreshPreferences();
            panel.ResetModelContext();
            panel.UpdateModelFace();
            panel.RefreshCompanion();
        }
    }
    void OpenModelSetup() => ConfigureModel(false);
    void ConfigureModel(bool first) => EditModel(first, null);
    void EditModel(bool first, SavedModel fill, bool showForm = false)
    {
        if (!ConsumerMode || InSheet || working || recording != null || selecting) return;
        if (room != null || liveCancel != null || flow != null || voiceCancel != null)
        {
            Status("请先结束对话或收音，再切换模型。");
            return;
        }
        RefreshPreferences();
        var choices = prefs.Choices();
        bool quick = !showForm && fill == null && choices.Count != 0 && (!first || !prefs.SaveModel);
        var editing = prefs.Copy();
        if (fill != null)
        {
            var saved = prefs.Choices().FirstOrDefault(m => m.Same(fill) && m.Id == fill.Id);
            if (saved == null) { Status("此模型已更改，请重新选择。"); return; }
            saved.Apply(editing);
        }
        var existing = editing.Options();
        var selected = string.IsNullOrWhiteSpace(existing.Url) ? ModelCatalog.All[0] : ModelCatalog.Identify(existing.Url);
        // A previously configured non-canonical route is never silently rewritten.
        if (selected.Id != "custom" && selected.Id != "qwen" && !string.IsNullOrWhiteSpace(existing.Url) &&
            (!string.Equals(existing.Url, selected.Endpoint, StringComparison.Ordinal) || existing.Responses != selected.Responses))
            selected = ModelCatalog.All.Single(p => p.Id == "custom");
        if (selected.Id == "qwen" && !existing.Url.Contains(".cn-beijing.maas.aliyuncs.com/"))
            selected = ModelCatalog.All.Single(p => p.Id == "custom");
        const double fieldHeight = 44;
        var providers = new ComboBox { ItemsSource = ModelCatalog.All, SelectedItem = selected, Height = fieldHeight };
        var models = new ComboBox { Height = fieldHeight, MaxDropDownHeight = 270, FontSize = 17, FontWeight = FontWeights.SemiBold };
        models.SetResourceReference(Control.BackgroundProperty, "Tint");
        var speed = new ComboBox { Height = fieldHeight };
        var remember = new ComboBox { Height = fieldHeight };
        CheckBox systemProxy = null;
        var customModel = new TextBox { Height = fieldHeight, MaxLength = 180 };
        var address = new TextBox { Height = fieldHeight, MaxLength = 2048 };
        var workspace = new TextBox { Height = fieldHeight, MaxLength = 63 };
        var protocol = new ComboBox
        {
            Height = fieldHeight,
            ItemsSource = new[] { "对话接口（Chat Completions）", "响应接口（Responses）" },
            SelectedIndex = 0
        };
        var secret = new PasswordBox { Height = fieldHeight, Padding = new Thickness(12,0,12,0), MaxLength = 4096 };
        var reload = new Button { Content = "获取模型", Padding = new Thickness(13,6,13,6), Margin = new Thickness(8,0,0,0), MinHeight = fieldHeight };
        var forget = new Button { Content = "断开模型", Style = (Style)W.FindResource("Ghost"), HorizontalAlignment = HorizontalAlignment.Left };
        forget.SetResourceReference(Control.ForegroundProperty, "Error");
        bool initial = true, changing = false, open = true, warned = false;
        int generation = 0;
        CancellationTokenSource request = null;
        ModelCatalog.Provider Service() => (ModelCatalog.Provider)providers.SelectedItem;
        string Endpoint()
        {
            var service = Service();
            if (service.Id == "qwen") return ModelCatalog.WorkspaceEndpoint(workspace.Text);
            if (service.Id != "custom") return service.Endpoint;
            return ModelCatalog.CustomEndpoint(address.Text, protocol.SelectedIndex == 1, secret.Password);
        }
        string SelectedModel() => (models.SelectedItem as Preset)?.Id ?? customModel.Text.Trim();
        string SelectedMode() => (speed.SelectedItem as Preset)?.Id ?? "";
        string EndpointForMode()
        {
            try { return Endpoint(); }
            catch (InvalidOperationException) { return ""; }
        }
        Action refreshListButton = null;
        void CancelRequest()
        {
            ++generation;
            var outstanding = request;
            request = null;
            outstanding?.Cancel();
            reload.Content = "获取模型";
            models.IsEnabled = true;

            if (open) { B("Accept").IsEnabled = true; refreshListButton?.Invoke(); }
        }
        void Closed()
        {
            open = false;
            if (first)
            {
                Get<Grid>("Shade").Background = new SolidColorBrush(Color.FromArgb(72,32,35,44));
                Get<Grid>("Workspace").Visibility = Visibility.Visible;
                Get<DockPanel>("BottomLine").Visibility = Visibility.Visible;
                if (!closingPanel && W.IsActive) input.Focus();
            }
            CancelRequest();
            secret.Clear();
        }
        void CloseWith(Preferences updated, string message)
        {
            // Choosing session-only should not create a preferences folder on first run.
            updated.TrimProxyProviders();
            bool persist = updated.SaveModel || prefs.SaveModel || prefs.Choices().Count > 0;
            if (persist) store.Save(updated);
            var prior = prefs;
            prefs = updated;
            RevokeRemovedModels(prior, updated);
            if (persist) ApplyRouteChanges(prior, updated);
            ResetModelContext();
            Dismiss();
            Status(message);
            UpdateModelFace();
            RefreshCompanion();
            if (W.IsActive) input.Focus();
        }
        void Tag(FrameworkElement item, string id, string label)
        {
            AutomationProperties.SetName(item,label);
            AutomationProperties.SetAutomationId(item,id);
        }
        Tag(providers, "Provider", "服务商");
        Tag(models, "ModelPreset", "模型");
        Tag(speed, "SpeedPreset", "响应速度");
        Tag(address, "ServiceUrl", "接口地址");
        Tag(workspace, "WorkspaceId", "业务空间 ID");
        Tag(secret, "ApiKey", "API 密钥");
        Tag(protocol, "Protocol", "接口格式");
        Tag(customModel, "CustomModel", "模型 ID");
        Tag(reload, "Discover", "获取服务端模型");
        Tag(remember, "Retention", "保存方式");
        Tag(forget, "ForgetService", "断开模型");
        TextBlock warning = null;
        void Warn(string message)
        {
            warning.Text = message;
            warning.Visibility = Visibility.Visible;
            warning.BringIntoView();
        }
        void Accept()
        {
            if (request != null || !open) return;
            if (quick)
            {
                Dismiss();
                EditModel(first, null, true);
                return;
            }
            try
            {
                var next = prefs.Copy();
                next.Model = SelectedModel();
                next.Url = Endpoint();
                next.Key = secret.Password.Trim();
                next.Responses = Service().Id == "custom" ? protocol.SelectedIndex == 1 : Service().Responses;
                next.FastModel = "";
                next.ChooseFastModel = false;
                if (next.Model == existing.Model && next.Url == existing.Url && next.Responses == existing.Responses)
                {
                    next.Model = editing.Model;
                    next.FastModel = editing.FastModel;
                    next.ChooseFastModel = editing.ChooseFastModel;
                }
                next.Mode = SelectedMode();
                next.SaveModel = remember.SelectedIndex >= 1;
                next.Remember = remember.SelectedIndex == 2 && next.Key.Length > 0;
                if (editing.AskForKey && next.Url == existing.Url && next.Responses == existing.Responses &&
                    next.Options().Model == existing.Model && next.Mode == existing.Mode)
                    RequireSetting(next.Key.Length != 0, "请填写这个模型的 API 密钥。");
                RequireSetting(!prefs.ContainsSavedKey(next.Options().Model) && !prefs.ContainsSavedKey(next.Url),
                    "请将密钥只填在专用框里。");
                CheckModel(next.Options());
                next.SetSystemProxy(next.Url, systemProxy.IsChecked == true);
                next.RememberChoice(prefs);
                CloseWith(next, next.Remember ? "模型和密钥已在本机加密保存。" :
                    next.SaveModel ? "已保存模型选择，密钥只在本次使用。" : "本次模型已选好。发送任务时才连接服务。");
            }
            catch (Exception e) { Warn(e is InvalidOperationException ? e.Message : "无法保存，请检查本机的配置目录。"); }
        }
        BeginSheet(quick ? "切换模型" : first ? "连接模型" : "模型与速度",
            quick ? "添加或编辑模型" : first ? "完成设置" : "使用这个模型", Accept, Closed);
        B("Decline").Content = first ? "稍后设置" : "取消";
        if (first && !quick)
        {
            Get<Grid>("Shade").SetResourceReference(Panel.BackgroundProperty, "Paper");
            Get<DockPanel>("BottomLine").Visibility = Visibility.Hidden;
            Get<Grid>("Workspace").Visibility = Visibility.Hidden;
            var intro = Line("连接后，直接说话或打字就能开始。");
            intro.FontSize = 16;
            intro.Margin = new Thickness(0,0,0,7);
        }
        SavedModel active = prefs.SaveModel ? SavedModel.From(prefs) : null;
        if (active != null) choices = choices.OrderByDescending(active.Same).ToList();
        void PickSaved(SavedModel entry)
        {
            if (!open) return;
            CancelRequest();
            if (entry.Same(active) && entry.Id == active.Id && !prefs.PinnedChoice && ModelReady)
            {
                Dismiss();
                if (W.IsActive) input.Focus();
                return;
            }
            var next = prefs.Copy();
            entry.Apply(next);
            if (active != null && entry.Same(active) && entry.Id == active.Id && !entry.Remember)
                next.Key = prefs.Key;
            try
            {
                if (entry.AskForKey && string.IsNullOrEmpty(next.Key)) throw new InvalidOperationException();
                CheckModel(next.Options());
            }
            catch (InvalidOperationException)
            {
                Dismiss();
                EditModel(first, entry);
                return;
            }
            try
            {
                next.RememberChoice(prefs);
                CloseWith(next, "已切换到 " + SavedCaption(entry) + "。");
            }
            catch (InvalidOperationException e) { Warn(e.Message); }
            catch { Warn("暂时无法切换，请重新打开模型设置后再试。"); }
        }
        Button pendingRemoval = null;
        void RemoveSaved(SavedModel entry, Button button)
        {
            if (!open) return;
            CancelRequest();
            if (pendingRemoval != button)
            {
                if (pendingRemoval != null) pendingRemoval.Content = "×";
                pendingRemoval = button;
                button.Content = "移除";
                button.ToolTip = "再点一次移除这个模型";
                AutomationProperties.SetName(button, "确认移除 " + SavedCaption(entry));
                return;
            }
            try
            {
                var next = prefs.Copy();
                next.RemoveChoice(entry);
                CloseWith(next, "已移除这个模型。");
            }
            catch (InvalidOperationException e) { Warn(e.Message); }
            catch { Warn("暂时无法移除，请重新打开模型设置后再试。"); }
        }
        if (quick)
        {
            var list = new StackPanel();
            var modelsView = new ScrollViewer
            {
                Content = list, MaxHeight = Math.Max(148, Math.Min(382, W.ActualHeight - 256)), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0,0,0,8)
            };
            Tag(modelsView, "SavedModels", "已保存的模型");
            Body.Children.Add(modelsView);
            int index = 0;
            foreach (var entry in choices)
            {
                bool currentChoice = entry.Same(active);
                string label = SavedCaption(entry);
                if (!currentChoice && entry.AskForKey) label += " · 需密钥";
                if (currentChoice) label = "✓  " + label;
                var strip = new DockPanel { Margin = new Thickness(0,1,0,1) };
                var remove = new Button
                {
                    Style = (Style)W.FindResource("Ghost"), Content = "×", ToolTip = "移除这个模型",
                    MinWidth = 40, MinHeight = 40, Padding = new Thickness(9,4,9,4), FontSize = 16
                };
                Tag(remove, "RemoveSavedModel" + index, "移除 " + label);
                DockPanel.SetDock(remove, Dock.Right);
                remove.Click += (s, e) => RemoveSaved(entry, remove);
                strip.Children.Add(remove);
                var button = new Button
                {
                    Style = (Style)W.FindResource("Ghost"), ToolTip = label, MinHeight = 42,
                    HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(12,5,12,5),
                    Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 15,
                        FontWeight = currentChoice ? FontWeights.SemiBold : FontWeights.Medium }
                };
                if (currentChoice)
                {
                    button.SetResourceReference(Control.ForegroundProperty, "Link");
                    button.SetResourceReference(Control.BackgroundProperty, "Tint");
                }
                Tag(button, "SavedModel" + index++, label);
                button.Click += (s, e) => PickSaved(entry);
                strip.Children.Add(button);
                list.Children.Add(strip);
            }
            warning = Line("");
            warning.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
            warning.Visibility = Visibility.Collapsed;
            return;
        }
        FrameworkElement Pair(StackPanel parent, string label, FrameworkElement item)
        {
            var stack = new Grid { Margin = new Thickness(0,3,0,3) };
            stack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            stack.ColumnDefinitions.Add(new ColumnDefinition());
            var left = new TextBlock { Text = label, FontSize = 15, FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1,0,11,0), TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(item,1);
            stack.Children.Add(left);
            stack.Children.Add(item);
            void Measure()
            {
                bool wrap = stack.ActualWidth > 1 && stack.ActualWidth < 409;
                if ((stack.RowDefinitions.Count > 0) == wrap) return;
                stack.RowDefinitions.Clear();
                if (wrap)
                {
                    stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                }
                Grid.SetColumnSpan(left, wrap ? 2 : 1);
                Grid.SetColumn(item, wrap ? 0 : 1);
                Grid.SetColumnSpan(item, wrap ? 2 : 1);
                Grid.SetRow(item, wrap ? 1 : 0);
                left.Margin = new Thickness(1,0,10,wrap ? 6 : 0);
            }
            stack.SizeChanged += (s, e) => Measure();
            parent.Children.Add(stack);
            return stack;
        }
        Pair(Body, "服务商", providers);
        var regionRow = Pair(Body, "北京业务空间 ID", workspace);
        var addressRow = Pair(Body, "接口地址", address);
        var protocolRow = Pair(Body, "接口格式", protocol);
        var row = new DockPanel();
        DockPanel.SetDock(reload, Dock.Right);
        row.Children.Add(reload);
        row.Children.Add(models);
        Pair(Body, "模型", row);
        var manualRow = Pair(Body, "模型 ID", customModel);

        var keyToggle = new Button { Style = (Style)W.FindResource("Ghost"), Content = "添加密钥（可选）", HorizontalAlignment = HorizontalAlignment.Left, MinHeight = fieldHeight };
        keyToggle.SetResourceReference(Control.ForegroundProperty, "Link");
        Tag(keyToggle, "OptionalKey", "添加可选密钥");
        var keyFields = new Grid();
        keyFields.Children.Add(secret);
        keyFields.Children.Add(keyToggle);
        Pair(Body, "API 密钥", keyFields);
        var modeRow = Pair(Body, "响应速度", speed);
        var hint = Line("");
        hint.LineHeight = 21;
        hint.Margin = new Thickness(0,2,0,4);

        var targetText = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        var disclosure = new Border
        {
            Child = targetText,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12,8,12,8),
            Margin = new Thickness(0,7,0,0)
        };
        disclosure.SetResourceReference(Border.BackgroundProperty, "Paper");
        Body.Children.Add(disclosure);

        var actions = new WrapPanel { Margin = new Thickness(0,4,0,0) };
        Body.Children.Add(actions);
        var optionsButton = new Button { Style = (Style)W.FindResource("Ghost"), Padding = new Thickness(10,6,10,6) };
        optionsButton.SetResourceReference(Control.ForegroundProperty, "Link");
        actions.Children.Add(optionsButton);
        var optionsPanel = new StackPanel();
        Body.Children.Add(optionsPanel);
        systemProxy = ConsumerCheck(optionsPanel, "此服务商使用系统代理", "ModelSystemProxy", false);
        systemProxy.ToolTip = "同一服务商的其他模型也会使用 Windows 系统代理。可在设置中分别选择。";
        Pair(optionsPanel, "保存方式", remember);
        var retentionText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
            Margin = new Thickness(0,4,0,4)
        };
        optionsPanel.Children.Add(retentionText);
        if (fill == null && !string.IsNullOrWhiteSpace(existing.Url)) optionsPanel.Children.Add(forget);
        // Keep the initial connection to the provider, model and required credentials.
        // A selected billing tier and an in-flight list request must always stay visible.
        void UpdateOptionalRows()
        {
            bool details = !first || optionsPanel.Visibility == Visibility.Visible;
            Show(reload, Service().CanList && (details || request != null || Service().Models.Length == 0));
            Show(modeRow, speed.Items.Count > 1 && (details || SelectedMode().Length > 0));
        }
        void UpdateOptionsMenu(bool expanded)
        {
            Show(optionsPanel, expanded);
            UpdateOptionalRows();
            string retention = remember.SelectedIndex == 2 ? "加密保存密钥" : remember.SelectedIndex == 0 ? "仅本次" : "仅记住模型";
            var title = "更多选项" + (systemProxy.IsChecked == true ? " · 系统代理" : "");
            optionsButton.Content = (expanded ? "▾" : "▸") + "  " + title + (first && remember.SelectedIndex == 2 ? "" : " · " + retention);
            Tag(optionsButton, "SetupOptions", (expanded ? "收起" : "展开") + title + "，" + retention);
            optionsButton.ToolTip = "系统代理、保存方式和可用的响应速度";
        }
        optionsButton.Click += (s, e) =>
        {
            bool expanded = optionsPanel.Visibility != Visibility.Visible;
            UpdateOptionsMenu(expanded);
            if (expanded) (first && modeRow.IsVisible ? modeRow : optionsPanel).BringIntoView();
        };
        refreshListButton = UpdateOptionalRows;
        UpdateOptionsMenu(false);
        warning = Line("");
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        warning.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
        if (first)
        {
            var offline = new Button { Content = "试试离线示例", Style = (Style)W.FindResource("Ghost") };
            var codex = new Button { Content = "只连接 MCP", Style = (Style)W.FindResource("Ghost") };
            offline.SetResourceReference(Control.ForegroundProperty, "Link");
            codex.SetResourceReference(Control.ForegroundProperty, "Link");
            offline.Click += (s, e) => { Dismiss(); _ = Local(false, true); };
            codex.Click += (s, e) => { Dismiss(); ConnectionPanel(); };
            Tag(offline, "TryWithoutKey", "试试离线示例");
            Tag(codex, "UseMcp", "只连接 MCP");
            actions.Children.Add(offline);
            actions.Children.Add(codex);
        }
        void Show(FrameworkElement element, bool on) => element.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        void SpeedHint()
        {
            var mode = SelectedMode();
            hint.Text = ModelCatalog.ModeHint(mode);
            Show(hint, mode.Length > 0);
            if (mode.Length > 0) Settle(hint, 3);
        }
        void RefreshSpeed(string preferred = "")
        {
            bool manual = (models.SelectedItem as Preset)?.Id == null;
            Show(manualRow, manual);
            var modes = ModelCatalog.Modes(EndpointForMode(), SelectedModel());
            speed.ItemsSource = modes.Select(m => new Preset { Id = m, Label = ModelCatalog.ModeName(m) }).ToArray();
            speed.SelectedIndex = Math.Max(0, Array.IndexOf(modes, preferred));
            UpdateOptionalRows();
            SpeedHint();
        }
        void Rebuild(string[] choices, string model, string mode)
        {
            var items = choices.Where(v => !string.IsNullOrWhiteSpace(v) && v.Length <= 180).Distinct(StringComparer.Ordinal)
                .Select(id => new Preset { Id = id, Label = ModelCatalog.ModelName(id) }).ToList();
            items.Add(new Preset { Label = "手动填写模型名" });
            int found = string.IsNullOrWhiteSpace(model) ? 0 : items.FindIndex(v => v.Id == model);
            customModel.Text = found < 0 ? model : "";
            models.ItemsSource = items;
            models.SelectedIndex = found < 0 ? items.Count - 1 : found;
            RefreshSpeed(mode);
        }
        void Retention()
        {
            B("Accept").Content = remember.SelectedIndex == 2 ? "加密保存并继续" : first ? "完成设置" : "使用这个模型";
            retentionText.Text = remember.SelectedIndex == 2 ?
                "用当前 Windows 账户加密保存。不同模型和速度档可以分别切换。" :
                remember.SelectedIndex == 0 ? "关闭应用后，本次密钥和模型选择会清除。" :
                "下次打开时会记得模型，密钥只在这次使用。";
            if (editing.Remember && remember.SelectedIndex != 2)
                retentionText.Text = "此选择只影响当前模型和速度档，其他已保存模型的密钥会保留。";
            UpdateOptionsMenu(optionsPanel.Visibility == Visibility.Visible);
        }
        void OfferRetention(bool revealKey)
        {
            var options = new List<string> { "仅本次使用", "记住模型，不保存密钥" };
            if (revealKey) options.Add("用 Windows 加密保存模型和密钥");
            remember.ItemsSource = options;
            bool configured = initial && !string.IsNullOrEmpty(existing.Url);
            bool optIn = configured ? editing.Remember : Service().RequiresKey && Service().Id != "custom";
            remember.SelectedIndex = configured && !editing.SaveModel ? 0 : revealKey && optIn ? 2 : 1;
            Retention();
        }
        void ShowRecipient()
        {
            var url = EndpointForMode();
            const string sharing = "按需读取目标窗口的控件、画面和文字。";
            targetText.ToolTip = null;
            if (url.Length == 0)
            {
                string guidance = Service().Id == "qwen" ? "请填写百炼北京业务空间 ID，API 密钥可在阿里云控制台获取。" :
                    "可填 HTTP 或 HTTPS 地址，例如 http://主机:端口/v1。";
                targetText.Text = guidance + "\n模型会收到你的要求和相关窗口内容。";
            }
            else
            {
                var endpoint = new Uri(url);
                string fee = endpoint.IsLoopback ? "" : endpoint.Scheme == Uri.UriSchemeHttp
                    ? "HTTP 明文传输，请使用可信网络。" : "费用以服务商费率为准。";
                string keyScope = secret.Visibility == Visibility.Visible && endpoint.Scheme == Uri.UriSchemeHttps ? "密钥只发给该地址。" : "";
                targetText.Text = "要求和语音转写会发给 " + endpoint.Authority + "。模型" +
                    sharing + "\n" + keyScope + fee;
                targetText.ToolTip = endpoint.GetLeftPart(UriPartial.Authority);
            }
            reload.ToolTip = Service().CanList ? "仅请求此服务的模型列表，附当前密钥，不含任务和窗口数据。" : "";
        }
        void LoadRoute()
        {
            string url = Service().Id == "custom" ? EndpointForMode() : Service().Endpoint;
            systemProxy.IsEnabled = url.Length > 0;
            systemProxy.IsChecked = systemProxy.IsEnabled && editing.UsesSystemProxy(url);
            UpdateOptionsMenu(optionsPanel.Visibility == Visibility.Visible);
        }
        systemProxy.Click += (s, e) =>
        {
            CancelRequest();
            Show(warning, false);
            string url = Service().Id == "custom" ? EndpointForMode() : Service().Endpoint;
            if (url.Length > 0) editing.SetSystemProxy(url, systemProxy.IsChecked == true);
            UpdateOptionsMenu(optionsPanel.Visibility == Visibility.Visible);
            ShowRecipient();
        };
        void ChangeService()
        {
            changing = true;
            CancelRequest();
            var item = Service();
            Show(warning, false);
            secret.Clear();
            workspace.Clear();
            address.Clear();
            bool custom = item.Id == "custom", region = item.Id == "qwen";
            if (initial && region && Uri.TryCreate(existing.Url, UriKind.Absolute, out Uri regionUri))
                workspace.Text = regionUri.Host.Split('.')[0];
            if (initial && custom) address.Text = existing.Url;
            protocol.SelectedIndex = (initial && custom ? existing.Responses ||
                (existing.Url ?? "").TrimEnd('/').EndsWith("/responses", StringComparison.OrdinalIgnoreCase) : item.Responses) ? 1 : 0;
            Show(regionRow, region);
            Show(addressRow, custom);
            Show(protocolRow, custom);
            bool requiresSecret = item.RequiresKey || custom || initial && (editing.AskForKey || !string.IsNullOrEmpty(existing.Key));
            Show(secret, requiresSecret);
            Show(keyToggle, !requiresSecret);
            if (initial && string.Equals(EndpointForMode(), existing.Url, StringComparison.Ordinal) && !string.IsNullOrEmpty(existing.Url))
                secret.Password = existing.Key ?? "";
            ShowRecipient();
            Rebuild(item.Models, initial ? existing.Model : "", initial ? existing.Mode : "");
            OfferRetention(requiresSecret);
            LoadRoute();
            changing = false;
            initial = false;
        }
        void DestinationEdited()
        {
            if (!open || changing) return;
            CancelRequest();
            secret.Clear();
            if (remember.SelectedIndex > 1) remember.SelectedIndex = 1;
            warned = false;
            forget.Content = "断开模型";
            Show(warning,false);
            ShowRecipient();
            Rebuild(Service().Models, "", "");
            LoadRoute();
        }
        providers.SelectionChanged += (s, e) => { if (providers.SelectedIndex >= 0) ChangeService(); };
        address.TextChanged += (s, e) =>
        {
            if (changing) return;
            if (address.Text.TrimEnd('/').EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
                protocol.SelectedIndex = 1;
            else if (address.Text.TrimEnd('/').EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                protocol.SelectedIndex = 0;
            DestinationEdited();
        };
        workspace.TextChanged += (s, e) => DestinationEdited();
        protocol.SelectionChanged += (s, e) => DestinationEdited();
        secret.PasswordChanged += (s, e) =>
        {
            if (changing || !open) return;
            CancelRequest();
            ShowRecipient();
            Show(warning,false);
        };
        models.SelectionChanged += (s, e) => { if (!changing) RefreshSpeed(); };
        customModel.TextChanged += (s, e) => { if (!changing) RefreshSpeed(); };
        speed.SelectionChanged += (s, e) => { if (!changing) { UpdateOptionalRows(); SpeedHint(); } };
        remember.SelectionChanged += (s, e) => Retention();
        keyToggle.Click += (s, e) =>
        {
            Show(secret, true);
            Show(keyToggle, false);
            OfferRetention(true);
            ShowRecipient();
            secret.Focus();
        };
        forget.Click += (s, e) =>
        {
            if (!warned)
            {
                Warn("断开本窗口的模型并移除对应的保存项。其他模型和环境变量会保留。");
                warned = true;
                forget.Content = "确认断开";
                return;
            }
            try
            {
                var next = prefs.Copy();
                if (next.SaveModel) next.RemoveChoice(SavedModel.From(next));
                else
                {
                    var saved = next.OtherConnection;
                    next.ClearSelection();
                    next.OtherConnection = saved;
                }
                CloseWith(next, "已断开模型。");
            }
            catch { Warn("暂时无法更新本机的设置。"); }
        };
        reload.Click += async (s, e) =>
        {
            if (request != null) { CancelRequest(); ShowRecipient(); return; }
            var turn = ++generation;
            using var local = request = new CancellationTokenSource();
            B("Accept").IsEnabled = false;
            reload.Content = "取消";
            models.IsEnabled = false;
            warning.Visibility = Visibility.Collapsed;
            try
            {
                var options = new ModelOptions { Url = Endpoint(), Key = secret.Password.Trim(), UseSystemProxy = systemProxy.IsChecked == true };
                RequireSetting(!prefs.ContainsSavedKey(options.Url), "请将密钥只填在专用框里。");
                var destination = Planner.Endpoint(options);
                RequireSetting(!Service().RequiresKey || !string.IsNullOrEmpty(options.Key), "请先填写 API 密钥。");
                targetText.Text = (options.UseSystemProxy ? "按系统代理设置连接 " : "正在连接 ") + destination.Authority + "…";
                var ids = await DiscoverModels(options, local.Token);
                if (!open || turn != generation || local.IsCancellationRequested) return;
                RequireSetting(ids != null && ids.Length > 0, "服务没有返回模型，可以手动填写。");
                string selectedId = SelectedModel(), activeMode = SelectedMode();
                changing = true;
                try
                {
                    if (!string.IsNullOrEmpty(selectedId) && !ids.Contains(selectedId))
                        ids = new[] { selectedId }.Concat(ids).ToArray();
                    Rebuild(ids, selectedId, activeMode);
                }
                finally { changing = false; }
                models.IsDropDownOpen = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (open && turn == generation)
                    Warn(ex is InvalidOperationException ? ex.Message : "获取失败。请检查地址和密钥，或从预设中选择。");
            }
            finally
            {
                if (open && turn == generation)
                {
                    request = null;
                    B("Accept").IsEnabled = true;
                    models.IsEnabled = true;
                    reload.Content = "获取模型";
                    UpdateOptionalRows();
                    ShowRecipient();
                }
            }
        };
        ChangeService();
        if (fill != null && secret.IsVisible)
        {
            secret.Focus();
            secret.BringIntoView();
        }
        else providers.Focus();
    }
}
