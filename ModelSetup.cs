using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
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
        if (!SavedModelLabels(item, out string model, out string route)) return "请重新配置模型";
        return route + "   " + model;
    }
    static bool SavedModelLabels(SavedModel item, out string modelName, out string route)
    {
        // Show the exact destination for custom routes, without credentials.
        var provider = ModelCatalog.Identify(item.Url);
        string model = item.EffectiveModel;
        modelName = "请重新配置模型";
        route = "";
        if (!Planner.IsModelId(model) || Planner.ContainsModelKey(model, item.Key))
            return false;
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
                    foreach (string suffix in new[] { "/chat/completions", "/responses" })
                        if (path.EndsWith(suffix, StringComparison.Ordinal)) path = path.Substring(0, path.Length - suffix.Length);
                    if (path != "/v1") service += path;
                    service += item.Responses ? " · Responses" : " · Chat";
                }
            }
            catch (InvalidOperationException) { return false; }
        }
        string mode = string.IsNullOrEmpty(item.Mode) ? "" : " · " + UiText.Text(ModelCatalog.ModeName(item.Mode));
        if (item.Mode == "fast" || item.Mode == "ultrafast") mode += "（加价）";
        var label = ModelCatalog.ModelName(model);
        if (label.StartsWith(service + " ", StringComparison.OrdinalIgnoreCase)) label = label.Substring(service.Length + 1);
        modelName = label;
        route = service + mode;
        return true;
    }
    void ResetModelContext()
    {
        if (MoreWork) CancelWindowTasks();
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
    // Keep the parent free of the editor's controls, credentials and request state.
    Action ModelMenu(bool first) => () => ConfigureModel(first);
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
        var providers = new ComboBox { ItemsSource = ModelCatalog.All, SelectedItem = selected, MinHeight = fieldHeight, FontSize = 15 };
        var models = new ComboBox { MinHeight = fieldHeight, MaxDropDownHeight = 270, FontSize = 16, FontWeight = FontWeights.SemiBold };
        var speed = new ComboBox { MinHeight = fieldHeight, FontSize = 15 };
        var remember = new ComboBox { MinHeight = fieldHeight, FontSize = 15 };
        CheckBox systemProxy = null;
        var customModel = new TextBox { MinHeight = fieldHeight, FontSize = 15, MaxLength = 180 };
        var address = new TextBox { MinHeight = fieldHeight, FontSize = 15, MaxLength = 2048 };
        var workspace = new TextBox { MinHeight = fieldHeight, FontSize = 15, MaxLength = 63 };
        var protocol = new ComboBox
        {
            MinHeight = fieldHeight, FontSize = 15,
            ItemsSource = new[] { "Chat Completions", "Responses" },
            SelectedIndex = 0
        };
        var secret = new PasswordBox { MinHeight = fieldHeight, FontSize = 15, Padding = new Thickness(12, 0, 12, 0), MaxLength = 4096 };
        var reload = new Button { Content = UiText.Text("获取模型"), Padding = new Thickness(10, 5, 10, 5), MinHeight = fieldHeight, FontSize = 15 };
        var forget = new Button { Content = UiText.Text("断开模型"), Style = (Style)W.FindResource("Ghost"), HorizontalAlignment = HorizontalAlignment.Left };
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
        TextBlock listStatus = null;
        void CancelRequest()
        {
            ++generation;
            var outstanding = request;
            request = null;
            outstanding?.Cancel();
            reload.Content = UiText.Text("获取模型");
            models.IsEnabled = true;
            if (listStatus != null) listStatus.Text = "";

            if (open) { B("Accept").IsEnabled = true; refreshListButton?.Invoke(); }
        }
        void Closed()
        {
            open = false;
            if (first)
            {
                Get<Grid>("Shade").SetResourceReference(Panel.BackgroundProperty, "Veil");
                Get<Grid>("Workspace").Visibility = Visibility.Visible;
                Get<DockPanel>("BottomLine").Visibility = Visibility.Visible;
                if (!closingPanel && W.IsActive) input.Focus();
            }
            CancelRequest();
            secret.Clear();
        }
        Button useOnce = null;
        Action useSelectedOnce = null;
        Expander diagnostics = null;
        void RevealErrorTrace()
        {
            if (diagnostics == null) return;
            diagnostics.Visibility = Visibility.Visible;
            if (diagnostics.IsExpanded)
            {
                diagnostics.IsExpanded = false;
                diagnostics.IsExpanded = true;
            }
        }
        void CloseWith(Preferences updated, string message, bool inMemory = false, Action fallback = null)
        {
            // Choosing session-only should not create a preferences folder on first run.
            updated.TrimProxyProviders();
            bool persist = !inMemory && (updated.SaveModel || prefs.SaveModel || prefs.Choices().Count > 0);
            if (persist)
            {
                try { store.Save(updated); }
                catch (Exception e)
                {
                    var stage = e.Data[typeof(LocalStore)] is TraceEvent point ? TraceBook.Label(point) : "保存本机设置";
                    Warn(UiText.Choose(stage + " failed. ", stage + "失败。") + ModelSaveIssue.Describe(e));
                    RevealErrorTrace();
                    useSelectedOnce = fallback;
                    if (useOnce != null)
                    {
                        useOnce.Visibility = !quick || fallback != null ? Visibility.Visible : Visibility.Collapsed;
                        if (useOnce.Visibility == Visibility.Visible) useOnce.BringIntoView();
                    }
                    return;
                }
            }
            TraceBook.Mark(inMemory ? TraceEvent.TryOnce : TraceEvent.ApplyChoice);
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
            AutomationProperties.SetName(item, UiText.Text(label));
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
            warning.Text = UiText.Text(message);
            warning.Visibility = Visibility.Visible;
            warning.BringIntoView();
        }
        void Accept() => Submit(false);
        void Submit(bool inMemory, bool temporary = false)
        {
            if (request != null || !open) return;
            if (quick)
            {
                OpenChild(() => EditModel(first, null, true), ModelMenu(first), "Accept");
                return;
            }
            using var trace = TraceBook.Begin(TraceEvent.CheckChoice);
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
                next.SaveModel = !temporary && remember.SelectedIndex >= 1;
                next.Remember = !temporary && remember.SelectedIndex == 2 && next.Key.Length > 0;
                if (editing.AskForKey && next.Url == existing.Url && next.Responses == existing.Responses &&
                    next.Options().Model == existing.Model && next.Mode == existing.Mode)
                    RequireSetting(next.Key.Length != 0, "请填写这个模型的 API 密钥。");
                RequireSetting(!prefs.ContainsSavedKey(next.Options().Model) && !prefs.ContainsSavedKey(next.Url),
                    "请将密钥只填在专用框里。");
                CheckModel(next.Options());
                if (inMemory)
                {
                    next.UseOnceAfterFailure(prefs, systemProxy.IsChecked == true);
                    CloseWith(next, "正在本次会话中使用此模型，原有设置未改动。", true);
                    return;
                }
                next.SetSystemProxy(next.Url, systemProxy.IsChecked == true);
                next.RememberChoice(prefs);
                CloseWith(next, next.Remember ? "模型和密钥已在本机加密保存。" :
                    next.SaveModel ? "已保存模型选择，密钥只在本次使用。" : "本次模型已选好。发送任务时才连接服务。");
            }
            catch (InvalidOperationException e)
            {
                TraceBook.Mark(TraceEvent.CheckChoice, failure: e);
                Warn(e.Message);
                RevealErrorTrace();
            }
            catch (Exception e)
            {
                TraceBook.Mark(TraceEvent.UiApplyFailure, failure: e);
                Warn("模型设置未能应用，请重试。" + ModelSaveIssue.Code(e));
                RevealErrorTrace();
            }
        }
        BeginSheet(quick ? "切换模型" : first ? "连接模型" : "模型与速度",
            quick ? "添加或编辑模型" : first ? "完成设置" : "使用这个模型", Accept, Closed);
        B("Decline").Content = UiText.Text(first ? "稍后设置" : "取消");
        if (first)
        {
            Get<Grid>("Shade").Background = Brushes.Transparent;
            Get<DockPanel>("BottomLine").Visibility = Visibility.Hidden;
            Get<Grid>("Workspace").Visibility = Visibility.Hidden;
            if (!quick) Line("连接后，直接说话或打字。");
        }
        SavedModel active = prefs.SaveModel ? SavedModel.From(prefs) : null;
        if (active != null) choices = choices.OrderByDescending(active.Same).ToList();
        void PickSaved(SavedModel entry, string rowId)
        {
            if (!open) return;
            useSelectedOnce = null;
            if (useOnce != null) useOnce.Visibility = Visibility.Collapsed;
            using var trace = TraceBook.Begin(TraceEvent.SwitchModel);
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
                OpenChild(() => EditModel(first, entry), ModelMenu(first), rowId);
                return;
            }
            try
            {
                var session = next.Copy();
                session.UseOnceAfterFailure(prefs, prefs.UsesSystemProxy(next.Url));
                next.RememberChoice(prefs);
                CloseWith(next, "已切换到 " + SavedCaption(entry) + "。", fallback: () =>
                    CloseWith(session, "本次会话使用 " + SavedCaption(entry) + "。", inMemory: true));
            }
            catch (InvalidOperationException e) { Warn(e.Message); }
            catch { Warn("暂时无法切换，请重新打开模型设置后再试。"); }
        }
        Button pendingRemoval = null;
        const string removeLabel = "移除";
        void RestoreRemoval(Button button)
        {
            if (button == null) return;
            button.Content = UiText.Text(removeLabel);
            button.ToolTip = UiText.Text("移除保存项");
            AutomationProperties.SetName(button, UiText.Format("移除 {0}", AutomationProperties.GetHelpText(button)));
        }
        void RemoveSaved(SavedModel entry, Button button)
        {
            if (!open) return;
            CancelRequest();
            useSelectedOnce = null;
            if (useOnce != null) useOnce.Visibility = Visibility.Collapsed;
            if (pendingRemoval != button)
            {
                RestoreRemoval(pendingRemoval);
                pendingRemoval = button;
                button.Content = UiText.Text("确认移除");
                button.ToolTip = UiText.Text("移除这个模型在本机的保存项及密钥");
                AutomationProperties.SetName(button, UiText.Format("确认移除 {0}", SavedCaption(entry)));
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
                SavedModelLabels(entry, out string modelName, out string routeLabel);
                string state = UiText.Text(currentChoice ? (ModelReady ? "当前" : "当前 · 需密钥") : entry.AskForKey ? "需密钥" : "");
                string label = string.Join("，", new[] { modelName, routeLabel, state }.Where(v => v.Length != 0));
                var strip = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                KeyboardNavigation.SetTabNavigation(strip, KeyboardNavigationMode.Local);
                var remove = new Button
                {
                    Style = (Style)W.FindResource("Ghost"), Content = UiText.Text(removeLabel), ToolTip = UiText.Text("移除保存项"),
                    Width = 78, MinHeight = 44, Padding = new Thickness(4, 5, 4, 5), FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center, TabIndex = 1
                };
                Tag(remove, "RemoveSavedModel" + index, "移除 " + label);
                AutomationProperties.SetHelpText(remove, label);
                DockPanel.SetDock(remove, Dock.Right);
                var words = new StackPanel();
                var name = ModelText(modelName, 17);
                name.FontWeight = FontWeights.SemiBold;
                words.Children.Add(name);
                if (routeLabel.Length > 0)
                {
                    var route = ModelText(routeLabel.Length <= 104 ? routeLabel :
                        routeLabel.Substring(0, 68) + "…" + routeLabel.Substring(routeLabel.Length - 32), 14, "Secondary");
                    words.Children.Add(route);
                }
                if (state.Length > 0) words.Children.Add(ModelText(state, 14, currentChoice ? "Success" : "Secondary"));
                var button = new Button
                {
                    Style = (Style)W.FindResource("RowButton"), ToolTip = label, MinHeight = 48,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 7, 12, 7),
                    Content = words, TabIndex = 0
                };
                if (currentChoice)
                {
                    button.SetResourceReference(Control.BackgroundProperty, "Tint");
                    button.SetResourceReference(Control.BorderBrushProperty, "Signal");
                }
                Tag(button, "SavedModel" + index++, label);
                button.Click += (s, e) => PickSaved(entry, AutomationProperties.GetAutomationId(button));
                remove.Click += (s, e) => RemoveSaved(entry, remove);
                strip.Children.Add(remove);
                strip.Children.Add(button);
                list.Children.Add(strip);
            }
            warning = Line("");
            warning.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
            warning.Visibility = Visibility.Collapsed;
            useOnce = new Button { Content = UiText.Text("仅本次使用"), HorizontalAlignment = HorizontalAlignment.Left,
                Style = (Style)W.FindResource("Ghost"), Visibility = Visibility.Collapsed };
            Tag(useOnce, "UseSavedWithoutSaving", "仅在本次会话中使用选中的模型");
            useOnce.Click += (s, e) => useSelectedOnce?.Invoke();
            Body.Children.Add(useOnce);
            diagnostics = ErrorTrace();
            return;
        }
        Body.Children.Add(ModelFieldPair(ModelField("服务商", providers), ModelField("模型", models)));
        var manualRow = ModelField("模型 ID", customModel);
        var regionRow = ModelField("北京业务空间 ID", workspace);
        var addressRow = ModelField("接口地址", address);
        var protocolRow = ModelField("接口格式", protocol);
        var compatibleRows = ModelFieldPair(addressRow, protocolRow, widerLeft: true);
        Body.Children.Add(regionRow);
        Body.Children.Add(compatibleRows);
        Body.Children.Add(manualRow);

        var keyToggle = new Button
        {
            Style = (Style)W.FindResource("Ghost"), Content = UiText.Text("添加密钥（可选）"),
            HorizontalAlignment = HorizontalAlignment.Left, MinHeight = fieldHeight, FontSize = 15
        };
        keyToggle.SetResourceReference(Control.ForegroundProperty, "Link");
        Tag(keyToggle, "OptionalKey", "添加可选密钥");
        Body.Children.Add(keyToggle);
        var keyRow = ModelField("API 密钥", secret);
        Body.Children.Add(keyRow);

        listStatus = ModelText("", 14, "Secondary");
        listStatus.Margin = new Thickness(12, 0, 0, 0);
        listStatus.VerticalAlignment = VerticalAlignment.Center;
        var discovery = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(reload, Dock.Left);
        discovery.Children.Add(reload);
        discovery.Children.Add(listStatus);
        Body.Children.Add(discovery);

        var modeRow = ModelField("响应速度", speed);
        Body.Children.Add(modeRow);
        var targetText = ModelText("", 15);
        var audioText = ModelText("", 15);
        var routeText = ModelText("", 15);
        var hint = ModelText("", 15);
        Body.Children.Insert(first ? Body.Children.IndexOf(keyRow) + 1 : Body.Children.IndexOf(keyToggle),
            ModelSummary(targetText, audioText, routeText, hint));

        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        Body.Children.Add(actions);
        var optionsButton = new Button
        {
            Style = (Style)W.FindResource("Ghost"), Padding = new Thickness(10, 5, 10, 5),
            MinHeight = fieldHeight, FontSize = 15
        };
        optionsButton.SetResourceReference(Control.ForegroundProperty, "Link");
        actions.Children.Add(optionsButton);
        var optionsPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        Body.Children.Add(optionsPanel);
        systemProxy = ConsumerCheck(optionsPanel, "此服务商使用系统代理", "ModelSystemProxy", false);
        systemProxy.FontSize = 15;
        systemProxy.ToolTip = UiText.Text("此服务商的其他模型也会使用 Windows 系统代理。");
        optionsPanel.Children.Add(ModelField("保存方式", remember));
        var retentionText = ModelText("", 14, "Secondary");
        optionsPanel.Children.Add(retentionText);
        if (fill == null && !string.IsNullOrWhiteSpace(existing.Url)) optionsPanel.Children.Add(forget);
        // Keep a chosen paid tier and an in-flight request visible when details are folded.
        void UpdateOptionalRows()
        {
            bool details = !first || optionsPanel.Visibility == Visibility.Visible;
            Show(discovery, Service().CanList && (details || request != null || Service().Models.Length == 0));
            Show(modeRow, speed.Items.Count > 1 && (details || SelectedMode().Length > 0));
        }
        void UpdateOptionsMenu(bool expanded)
        {
            Show(optionsPanel, expanded);
            UpdateOptionalRows();
            optionsButton.Content = UiText.Text(expanded ? "−  收起选项" : "+  更多选项");
            Tag(optionsButton, "SetupOptions", expanded ? "收起更多选项" : "展开更多选项");
            AutomationProperties.SetItemStatus(optionsButton, expanded ? "已展开" : "已收起");
            optionsButton.ToolTip = UiText.Text("代理与保存方式，以及服务支持的响应速度和模型列表。");
        }
        optionsButton.Click += (s, e) =>
        {
            bool expanded = optionsPanel.Visibility != Visibility.Visible;
            UpdateOptionsMenu(expanded);
            if (expanded) systemProxy.BringIntoView();
        };
        refreshListButton = UpdateOptionalRows;
        UpdateOptionsMenu(false);
        warning = Line("");
        warning.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        warning.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
        useOnce = new Button {
            Content = UiText.Text("仅本次使用，保留原设置"), Style = (Style)W.FindResource("Ghost"),
            Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, MinHeight = 44,
            ToolTip = UiText.Text("本次直接使用表单中的模型和密钥，不写入磁盘。下次启动仍采用上次保存的设置。")
        };
        Tag(useOnce, "UseWithoutSaving", "仅本次使用，保留原设置");
        useOnce.SetResourceReference(Control.ForegroundProperty, "Link");
        useOnce.Click += (s, e) => Submit(true);
        Body.Children.Add(useOnce);
        diagnostics = ErrorTrace();
        Button sessionOnly = null;
        if (first)
        {
            if (choices.Count == 0 && string.IsNullOrWhiteSpace(existing.Url))
            {
                sessionOnly = new Button { Content = UiText.Text("仅本次使用"), Style = (Style)W.FindResource("Ghost"), MinHeight = fieldHeight, FontSize = 15 };
                Tag(sessionOnly, "FirstSessionOnly", "仅本次使用，模型和密钥只在这次使用");
                sessionOnly.SetResourceReference(Control.ForegroundProperty, "Link");
                sessionOnly.Click += (s, e) =>
                {
                    if (request != null || !open) return;
                    // The shortcut does not change the form's saving choice if validation fails.
                    Submit(false, temporary: true);
                };
                actions.Children.Add(sessionOnly);
            }
            var offline = new Button { Content = UiText.Text("试试离线示例"), Style = (Style)W.FindResource("Ghost"), MinHeight = fieldHeight, FontSize = 15 };
            var codex = new Button { Content = UiText.Text("只连接 MCP"), Style = (Style)W.FindResource("Ghost"), MinHeight = fieldHeight, FontSize = 15 };
            offline.SetResourceReference(Control.ForegroundProperty, "Link");
            codex.SetResourceReference(Control.ForegroundProperty, "Link");
            offline.Click += (s, e) => { Dismiss(); _ = Local(false, true); };
            codex.Click += (s, e) => OpenChild(ConnectionPanel, ModelMenu(first), "UseMcp");
            Tag(offline, "TryWithoutKey", "试试离线示例");
            Tag(codex, "UseMcp", "只连接 MCP");
            actions.Children.Add(offline);
            actions.Children.Add(codex);
        }
        void Show(FrameworkElement element, bool on) => element.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        void SpeedHint()
        {
            var mode = SelectedMode();
            hint.Text = UiText.Text(mode == "fast" ? "Fast 按更高费率计费。" :
                mode == "ultrafast" ? "Ultrafast 按更高费率计费，受账号额度和地区限制。" : ModelCatalog.ModeHint(mode));
            Show(hint, mode.Length > 0);
        }
        void RefreshSpeed(string preferred = "")
        {
            bool manual = (models.SelectedItem as Preset)?.Id == null;
            Show(manualRow, manual);
            var modes = ModelCatalog.Modes(EndpointForMode(), SelectedModel());
            speed.ItemsSource = modes.Select(m => new Preset { Id = m, Label = UiText.Text(ModelCatalog.ModeName(m)) }).ToArray();
            speed.SelectedIndex = Math.Max(0, Array.IndexOf(modes, preferred));
            UpdateOptionalRows();
            SpeedHint();
        }
        bool CanShowModelId(string id, string key) => Planner.IsModelId(id) && id.Length <= 180 &&
            !Planner.ContainsModelKey(id, key) && !prefs.ContainsSavedKey(id);
        void Rebuild(string[] choices, string model, string mode)
        {
            string recommended = Service().Models.FirstOrDefault();
            string key = secret.Password.Trim();
            var items = choices.Where(v => CanShowModelId(v, key)).Distinct(StringComparer.Ordinal)
                .Select(id => new Preset { Id = id, Label = ModelCatalog.ModelName(id) + (id == recommended ? UiText.Choose(" · Recommended", " · 推荐") : "") }).ToList();
            items.Add(new Preset { Label = UiText.Text("手动填写模型名") });
            int found = string.IsNullOrWhiteSpace(model) ? 0 : items.FindIndex(v => v.Id == model);
            customModel.Text = found < 0 && !Planner.ContainsModelKey(model, key) && !prefs.ContainsSavedKey(model) ? model : "";
            models.ItemsSource = items;
            models.SelectedIndex = found < 0 ? items.Count - 1 : found;
            RefreshSpeed(mode);
        }
        void Retention()
        {
            B("Accept").Content = UiText.Text(remember.SelectedIndex == 2 ? "加密保存并继续" : first ? "完成设置" : "使用这个模型");
            retentionText.Text = UiText.Text(remember.SelectedIndex == 2 ?
                "用当前 Windows 账户加密保存。不同模型和速度档可以分别切换。" :
                remember.SelectedIndex == 0 ? "关闭应用后，本次密钥和模型选择会清除。" :
                "下次打开时会记得模型，密钥只在这次使用。");
            if (editing.Remember && remember.SelectedIndex != 2)
                retentionText.Text = UiText.Text("此选择只影响当前模型和速度档，其他已保存模型的密钥会保留。");
            if (sessionOnly != null) Show(sessionOnly, remember.SelectedIndex > 0);
            UpdateOptionsMenu(optionsPanel.Visibility == Visibility.Visible);
        }
        void OfferRetention(bool revealKey)
        {
            var options = new List<string> { "仅本次使用", "记住模型，不保存密钥" };
            if (revealKey) options.Add("用 Windows 加密保存模型和密钥");
            remember.ItemsSource = options.Select(UiText.Text).ToArray();
            bool configured = initial && !string.IsNullOrEmpty(existing.Url);
            bool optIn = configured ? editing.Remember : Service().RequiresKey && Service().Id != "custom";
            remember.SelectedIndex = configured && !editing.SaveModel ? 0 : revealKey && optIn ? 2 : 1;
            Retention();
        }
        void ShowRecipient()
        {
            var url = EndpointForMode();
            targetText.ToolTip = null;
            if (url.Length == 0 || prefs.ContainsSavedKey(url))
            {
                targetText.Text = UiText.Text(Service().Id == "qwen" ? "填写业务空间 ID 后可查看发送地址。" : "填写有效接口地址后可查看发送地址。");
                audioText.Text = UiText.Text("说话音频在本机转写。");
                routeText.Text = UiText.Text("填写地址后可选择是否经系统代理。");
            }
            else
            {
                var endpoint = new Uri(url);
                var options = new ModelOptions { Url = url, Model = SelectedModel(), Key = secret.Password.Trim() };
                var speech = SpeechRoute.Select(options, prefs.LocalSpeechOnly);
                string service = ModelCatalog.Identify(url).Id;
                string capable = service == "gemini" ? "Gemini 4 Live" : service == "openai" ? SpeechRoute.OpenAiModel : "";
                targetText.Text = UiText.Choose($"Text is sent to {endpoint.Authority}. The selected window is read as needed.",
                    $"文字发给 {endpoint.Authority}，按需读取目标窗口。");
                targetText.ToolTip = UiText.Text("请求可包含目标窗口的控件、画面和文字。");
                audioText.Text = speech != null
                    ? UiText.Choose($"Audio is sent to {speech.Label} and may incur charges.", $"说话音频发给 {speech.Label}，可能计费。")
                    : !prefs.LocalSpeechOnly && capable.Length > 0
                        ? UiText.Choose($"Audio can be sent to {capable} and may incur charges.", $"说话音频可发给 {capable}，可能计费。")
                        : UiText.Text("说话音频在本机转写。");
                string route = UiText.Text(systemProxy.IsChecked == true ? "使用 Windows 系统代理" : "直连");
                string fee = endpoint.IsLoopback ? "" : UiText.Choose(". Provider charges may apply", "，任务费用以服务商为准");
                string security = endpoint.Scheme == Uri.UriSchemeHttp && !endpoint.IsLoopback
                    ? UiText.Choose(" HTTP sends data in plaintext. Use a trusted network.", " HTTP 明文传输，请使用可信网络。")
                    : "";
                routeText.Text = route + fee + UiText.Choose(".", "。") + security;
            }
            reload.ToolTip = UiText.Text("仅请求此服务的模型列表，附当前密钥。");
        }
        void LoadRoute()
        {
            string url = Service().Id == "custom" ? EndpointForMode() : Service().Endpoint;
            systemProxy.IsEnabled = url.Length > 0;
            systemProxy.IsChecked = systemProxy.IsEnabled && editing.UsesSystemProxy(url);
            UpdateOptionsMenu(optionsPanel.Visibility == Visibility.Visible);
            ShowRecipient();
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
            Show(compatibleRows, custom);
            bool requiresSecret = item.RequiresKey || custom || initial && (editing.AskForKey || !string.IsNullOrEmpty(existing.Key));
            Show(keyRow, requiresSecret);
            Show(keyToggle, !requiresSecret);
            if (initial && string.Equals(EndpointForMode(), existing.Url, StringComparison.Ordinal) && !string.IsNullOrEmpty(existing.Url))
                secret.Password = existing.Key ?? "";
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
            forget.Content = UiText.Text("断开模型");
            Show(warning,false);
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
        void ModelEdited()
        {
            if (changing) return;
            RefreshSpeed();
            ShowRecipient();
        }
        models.SelectionChanged += (s, e) => ModelEdited();
        customModel.TextChanged += (s, e) => ModelEdited();
        speed.SelectionChanged += (s, e) => { if (!changing) { UpdateOptionalRows(); SpeedHint(); } };
        remember.SelectionChanged += (s, e) => Retention();
        keyToggle.Click += (s, e) =>
        {
            Show(keyRow, true);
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
                forget.Content = UiText.Text("确认断开");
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
            using var trace = TraceBook.Begin(TraceEvent.Catalog);
            var turn = ++generation;
            using var local = request = new CancellationTokenSource();
            B("Accept").IsEnabled = false;
            reload.Content = UiText.Text("取消");
            models.IsEnabled = false;
            warning.Visibility = Visibility.Collapsed;
            try
            {
                var options = new ModelOptions { Url = Endpoint(), Key = secret.Password.Trim(), UseSystemProxy = systemProxy.IsChecked == true };
                RequireSetting(!prefs.ContainsSavedKey(options.Url), "请将密钥只填在专用框里。");
                Planner.Endpoint(options);
                RequireSetting(!Service().RequiresKey || !string.IsNullOrEmpty(options.Key), "请先填写 API 密钥。");
                listStatus.Text = UiText.Text("正在获取模型…");
                var ids = await DiscoverModels(options, local.Token);
                TraceBook.Mark(TraceEvent.Catalog, ids?.Length ?? 0);
                if (!open || turn != generation || local.IsCancellationRequested) return;
                ids = ids?.Where(id => CanShowModelId(id, options.Key)).ToArray();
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
                listStatus.Text = UiText.Text("已更新列表");
                if (models.Items.Count > 2 && reload.IsKeyboardFocused) models.IsDropDownOpen = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                TraceBook.Mark(TraceEvent.Catalog, failure: ex);
                if (open && turn == generation)
                {
                    Warn(ex is InvalidOperationException ? ex.Message : "获取失败。请检查地址和密钥，或从预设中选择。");
                    RevealErrorTrace();
                }
            }
            finally
            {
                if (open && turn == generation)
                {
                    request = null;
                    B("Accept").IsEnabled = true;
                    models.IsEnabled = true;
                    reload.Content = UiText.Text("获取模型");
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
