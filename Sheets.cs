using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

sealed partial class PanelUI
{
    Action submit, afterDismiss;
    long sheetGeneration;
    IInputElement restoreFocus;
    bool InSheet => Get<Grid>("Shade").Visibility == Visibility.Visible;
    StackPanel Body => Get<StackPanel>("SheetBody");
    TextBlock Line(string text, bool strong = false)
    {
        var label = new TextBlock
        {
            Text = UiText.Text(text),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 24,
            Margin = new Thickness(0, strong ? 15 : 5, 0, 5),
            FontWeight = strong ? FontWeights.Bold : FontWeights.Normal,
            FontSize = strong ? 16 : 15
        };
        Body.Children.Add(label);
        return label;
    }
    TextBox Field(string name, string value, int limit = 300)
    {
        Line(name, true);
        var box = new TextBox { Text = value ?? "", MaxLength = limit, Height = 40 };
        AutomationPropertiesShim(box, name);
        Body.Children.Add(box);
        return box;
    }
    static void AutomationPropertiesShim(DependencyObject control, string label) => System.Windows.Automation.AutomationProperties.SetName(control, UiText.Text(label));
    CheckBox Flag(string text, bool value)
    {
        var check = new CheckBox { Content = UiText.Text(text), IsChecked = value, Margin = new Thickness(0, 5, 0, 0) };
        Body.Children.Add(check);
        return check;
    }
    ComboBox Choice(string label, string selected, string[] languages)
    {
        Line(label, true);
        var combo = new ComboBox { Height = 39, Padding = new Thickness(8), VerticalContentAlignment = VerticalAlignment.Center };
        combo.Items.Add(UiText.Text("跟随系统"));
        foreach (string s in languages)
            combo.Items.Add(s);
        combo.SelectedIndex = Math.Max(0, combo.Items.IndexOf(selected));
        AutomationPropertiesShim(combo, label);
        Body.Children.Add(combo);
        return combo;
    }
    // History contains only constructors for menus. A form, its password box and
    // any pending work are discarded before a different page becomes active.
    sealed class SheetParent
    {
        internal Action Reopen;
        internal string Title, FocusId;
        internal double Offset, ListOffset;
        internal SheetParent Parent;
    }
    SheetParent sheetParent;
    Action stopShortcutCapture;
    void SetSheetParent(SheetParent parent)
    {
        sheetParent = parent;
        var button = B("Dismiss");
        DockPanel.SetDock(button, parent == null ? Dock.Right : Dock.Left);
        button.Content = parent == null ? "\uE711" : "\uE72B";
        button.Margin = parent == null ? new Thickness() : new Thickness(-7,0,10,0);
        var label = parent == null ? "关闭面板" : "返回" + parent.Title;
        button.ToolTip = label;
        AutomationPropertiesShim(button, label);
    }
    static T SheetElement<T>(DependencyObject root, Func<T,bool> matches) where T : FrameworkElement
    {
        if (root is T item && matches(item)) return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
        {
            var child = SheetElement(VisualTreeHelper.GetChild(root, i), matches);
            if (child != null) return child;
        }
        return null;
    }
    T SheetItem<T>(string id) where T : FrameworkElement =>
        SheetElement<T>(Body, item => System.Windows.Automation.AutomationProperties.GetAutomationId(item) == id);
    void OpenChild(Action open, Action reopen, string focusId = null)
    {
        if (!InSheet || closingPanel) return;
        var page = new SheetParent
        {
            Reopen = reopen, Title = T("SheetTitle").Text, FocusId = focusId, Parent = sheetParent,
            Offset = Get<ScrollViewer>("SheetScroll").VerticalOffset,
            ListOffset = SheetItem<ScrollViewer>("SavedModels")?.VerticalOffset ?? 0
        };
        SwitchSheet(open, page);
    }
    void OpenFromBar(Action open, string name)
    {
        if (!barOpen) { open(); return; }
        long generation = sheetGeneration;
        open();
        if (InSheet && sheetGeneration == generation + 1)
            SetSheetParent(new SheetParent { Title = "工具栏", Reopen = () => { SetBar(true); B(name).Focus(); } });
    }
    void SwitchSheet(Action open, SheetParent parent, SheetParent restore = null)
    {
        long previous = sheetGeneration;
        var initialFocus = restoreFocus;
        Dismiss();
        if (closingPanel || InSheet || sheetGeneration != previous) return;
        open();
        if (!InSheet || sheetGeneration != previous + 1) return;
        restoreFocus = initialFocus;
        SetSheetParent(parent);
        if (restore == null) return;
        W.Dispatcher.InvokeAsync(() =>
        {
            if (closingPanel || !InSheet || sheetGeneration != previous + 1) return;
            if (restore.FocusId != null && W.IsActive)
            {
                var target = restore.FocusId == "Accept" ? B("Accept") : SheetItem<Button>(restore.FocusId);
                target?.Focus();
            }
            Get<ScrollViewer>("SheetScroll").ScrollToVerticalOffset(restore.Offset);
            SheetItem<ScrollViewer>("SavedModels")?.ScrollToVerticalOffset(restore.ListOffset);
        }, DispatcherPriority.Loaded);
    }
    void BackSheet()
    {
        if (!InSheet) return;
        var page = sheetParent;
        if (page == null) Dismiss();
        else SwitchSheet(page.Reopen, page.Parent, page);
    }
    bool HandleSheetKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool escape = key == Key.Escape;
        bool back = key == Key.BrowserBack || key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt;
        if (!escape && (!back || sheetParent == null)) return false;
        if (stopShortcutCapture != null && !escape) return false;
        if (e.IsRepeat) return true;
        if (stopShortcutCapture != null) { stopShortcutCapture(); return true; }
        var combo = SheetElement<ComboBox>(Body, item => item.IsDropDownOpen);
        if (combo != null) { combo.IsDropDownOpen = false; return true; }
        BackSheet();
        return true;
    }
    void BeginSheet(string title, string yes, Action accept, Action cancel = null)
    {
        if (InSheet)
            Dismiss();
        if (companion?.IsVisible == true)
            companion.Topmost = false;
        if (ConsumerMode)
        {
            bubble?.Hide();
            pulse?.Set(moment, true);
        }
        CloseComposerTools();
        ++sheetGeneration;
        restoreFocus = Keyboard.FocusedElement;
        submit = accept;
        afterDismiss = cancel;
        SetSheetParent(null);
        B("Decline").ToolTip = null;
        T("SheetTitle").Tag = title;
        T("SheetTitle").Text = UiText.Text(title);
        B("Accept").Content = UiText.Text(yes);
        B("Accept").IsEnabled = true;
        B("Decline").Content = UiText.Text("取消");
        Visible("Decline", true);
        Visible("Shade", true);
        Get<DockPanel>("BottomLine").IsEnabled = false;
        B("MiniQuick").IsEnabled = false;
        Get<Grid>("Workspace").IsEnabled = false;
        Get<StackPanel>("Tools").IsEnabled = false;
        RefreshCompanion();
        Body.Children.Clear();
        Get<ScrollViewer>("SheetScroll").ScrollToHome();
        B("Decline").Focus();
        if (motion)
        {
            Settle(Get<Border>("Drawer"), 10, 220);
        }
    }
    void Dismiss()
    {
        if (!InSheet)
            return;
        var call = afterDismiss;
        afterDismiss = null;
        sheetParent = null;
        stopShortcutCapture = null;
        submit = null;
        Visible("Shade", false);
        Get<DockPanel>("BottomLine").IsEnabled = true;
        B("MiniQuick").IsEnabled = !working && room == null;
        if (ConsumerMode) RefreshPulseMotion();
        Body.Children.Clear();
        Get<Grid>("Workspace").IsEnabled = true;
        Get<StackPanel>("Tools").IsEnabled = true;
        if (restoreFocus != null && W.IsActive)
            Keyboard.Focus(restoreFocus);
        restoreFocus = null;
        if (companion?.IsVisible == true && drawing == null)
            companion.Topmost = true;
        call?.Invoke();
        RefreshCompanion();
    }
    internal Task<bool> Confirm(Session scope, Review review, CancellationToken ct) => Confirm(scope, review, ct, null);

    async Task<bool> Confirm(Session scope, Review review, CancellationToken ct, DraftReview draft)
    {
        ct.ThrowIfCancellationRequested();
        if ((mcp ? Shared : task) != scope || !scope.Active)
            return false;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        long reviewId = 0, endsAt = stopwatch.ElapsedMilliseconds + 45000;
        BeginSheet(review.Title, review.ModelAccess ? "允许并开始" : "允许本次操作", () =>
        {
            if (sheetGeneration != reviewId || !InSheet) return;
            tcs.TrySetResult(stopwatch.ElapsedMilliseconds < endsAt && !ct.IsCancellationRequested &&
                scope.Active && (mcp ? Shared : task) == scope);
            Dismiss();
        }, () => tcs.TrySetResult(false));
        reviewId = sheetGeneration;
        B("Decline").Content = mcp ? UiText.Text("拒绝本次操作") : UiText.Text("拒绝并停止");
        if (review.Snapshot?.View.image != null)
            AddReviewPreview(review);
        if (review.LocalRows != null && !mcp)
        {
            Line(scope.Target.ToString(), true);
            ShowLocalReview(review, draft, row =>
            {
                if (!scope.Active || ct.IsCancellationRequested || !tcs.TrySetResult(false))
                    return;
                draft.Selected = row;
                draft.PriorActions = review.PriorActions;
                Dismiss();
            });
        }
        else
        {
            var content = Line(review.Message, !review.ModelAccess);
            if (review.ModelAccess)
            {
                content.FontSize = 16;
                content.LineHeight = 23;
                content.Margin = new Thickness(0,4,0,5);
            }
        }
        Line(review.Warning);
        if (review.ModelAccess) B("Decline").ToolTip = UiText.Text("45 秒内未确认会自动取消。");
        else Line("45 秒内未确认会自动取消。");
        activity = stopwatch.ElapsedMilliseconds;
        reviewPending = true;
        Status("等待你确认操作。");
        PromptReview();
        Announce(NarrationStage.WaitingForConfirmation);
        if (companion?.IsVisible == true)
            RevealReview();
        if (W.WindowState == WindowState.Minimized && (!ConsumerMode || room == null && taskBar == null && bubble == null))
        {
            W.ShowActivated = false;
            W.WindowState = WindowState.Normal;
        }
        using (var expiry = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            expiry.CancelAfter(45000);
            using (expiry.Token.Register(() => tcs.TrySetResult(false)))
            {
                bool ok = await tcs.Task;
                if ((mcp ? Shared : task) != scope || reviewId != sheetGeneration)
                    return false;
                reviewPending = false;
                bubble?.Hide();
                if (InSheet)
                    Dismiss();
                bool accepted = ok && stopwatch.ElapsedMilliseconds < endsAt && scope.Active && !ct.IsCancellationRequested;
                if (ConsumerMode) ProgressIndicator(accepted ? "正在核对" : "已取消", accepted ? "正在核对目标位置。" : "未执行刚才的操作。",
                    activity: accepted ? Pulse.Stage.Checking : Pulse.Stage.Paused);
                if (mcp)
                    Status(accepted ? "正在执行已确认的操作。" : "本次操作已取消，仍在共享选定窗口。");
                return accepted;
            }
        }
    }
    // A parallel task may have saved a recipe since this panel was opened.
    // Refresh before editing, keeping an in-memory key scoped to its own service.
    void RefreshPreferences()
    {
        var updated = store.Load(out bool failed);
        if (failed || prefs.StoreRevision == updated.StoreRevision)
            return;
        if (prefs.SessionSelection || prefs.SaveModel)
            updated.KeepCurrentChoice(prefs);
        else if (!updated.SaveModel)
            updated.CopyConnection(prefs);
        var changed = prefs.Url != updated.Url || prefs.Responses != updated.Responses ||
            prefs.UsesSystemProxy(prefs.Url) != updated.UsesSystemProxy(updated.Url) ||
            prefs.Options().Model != updated.Options().Model || prefs.Mode != updated.Mode || prefs.Key != updated.Key;
        ApplyVoicePreferences(updated);
        prefs = updated;
        if (ConsumerMode)
        {
            if (changed) ResetModelContext();
            UpdateModelFace();
        }
    }
    void Settings()
    {
        if (working || InSheet || voiceCancel != null || room != null)
            return;
        RefreshPreferences();
        if (ConsumerMode) { OpenOptions(); return; }
        TextBox endpoint = null, model = null, rounds = null;
        PasswordBox key = null;
        CheckBox responses = null, remember = null, reduce = null, batch = null, saveModel = null, global = null, reviewVoice = null;
        string[] voices, langs;
        ComboBox speech = null, ocr = null;
        Action<Preferences> applyCollaboration = null, applyVoice = null;
        TextBlock error = null;
        BeginSheet("设置", "保存设置", () =>
        {
            try
            {
                var updated = prefs.Copy();
                int n;
                Desktop.Require(int.TryParse(rounds.Text, out n) && n >= 1 && n <= 32, "规划轮数应在 1 到 32 之间。");
                updated.Rounds = n;
                updated.Model = model.Text.Trim();
                updated.Url = endpoint.Text.Trim();
                updated.Key = key.Password;
                updated.SaveModel = saveModel.IsChecked == true;
                updated.Responses = responses.IsChecked == true;
                updated.Remember = remember.IsChecked == true && updated.SaveModel;
                if (updated.Url != "")
                    Planner.Endpoint(updated.Options());
                Desktop.Require(updated.Url != "" || updated.Key == "", "填写模型接口后才能设置密钥。");
                updated.OneReview = batch.IsChecked == true;
                updated.ReduceMotion = reduce.IsChecked == true;
                updated.Language = ocr.SelectedIndex > 0 ? ocr.SelectedItem.ToString() : "";
                updated.Voice = speech.SelectedIndex > 0 ? speech.SelectedItem.ToString() : "";
                applyVoice?.Invoke(updated);
                applyCollaboration?.Invoke(updated);
                if (updated.Url != prefs.Url || updated.Model != prefs.Model || updated.Responses != prefs.Responses)
                {
                    updated.Mode = "";
                    if (updated.FastModel == prefs.FastModel) updated.ChooseFastModel = false;
                }
                if (updated.Url.Length > 0 && updated.Model.Length > 0) CheckModel(updated.Options());
                if (updated.Url != prefs.Url || updated.Model != prefs.Model || updated.FastModel != prefs.FastModel ||
                    updated.ChooseFastModel != prefs.ChooseFastModel || updated.Responses != prefs.Responses ||
                    updated.Remember != prefs.Remember || updated.SaveModel != prefs.SaveModel || updated.Key != prefs.Key)
                    updated.RememberChoice(prefs);
                bool wasGlobal = globalVoice;
                Desktop.Require(SetGlobalVoice(global.IsChecked == true), "Ctrl + Alt + 空格 已被其他程序或任务窗口使用。");
                try
                {
                    SaveAndBind(updated);
                }
                catch { SetGlobalVoice(wasGlobal); throw; }
                reviewOnRelease = reviewVoice.IsChecked == true;
                ApplyVoicePreferences(updated);
                prefs = updated;
                Dismiss();
                Status("设置已保存。");
                PrepareVoice();
            }
            catch (Exception e) { error.Text = e.Message; Get<ScrollViewer>("SheetScroll").ScrollToEnd(); }
        });
        Line("语音听写", true);
        try
        {
            voices = PilotVoice.Languages();
        }
        catch { voices = new string[0]; }
        bool installed = VoicePack.Present;
        if (installed)
            voices = voices.Concat(new[] { StreamingVoice.Language }).ToArray();
        speech = Choice("本机听写语言", prefs.Voice, voices);
        applyVoice = VoiceOptions(speech, installed);
        if (voices.Length == 0)
            Line("未安装桌面语音识别器，请在 Windows 中安装对应语言的语音组件。");
        global = Flag("在其他应用中按住 Ctrl + Alt + 空格说话", globalVoice);
        Line("全局快捷键仅绑定到当前任务窗口，关闭后失效。窗口内按住 F8 即可说话。转写内容须核对后手动执行。");
        reviewVoice = Flag("按住 F8 说完后直接核对后台操作", reviewOnRelease);
        Line("仅本窗口有效。先读取目标，在空白草稿中口述。仅演练时自动预览，取消演练后仍需点击允许。不会自动发送模型请求。");
        Line("任务模型", true);
        Line("本地指令和 MCP 无需填写模型。可从标题栏或 Ctrl + K 接入 Codex。独立模型任务会先确认服务地址和共享内容。");
        endpoint = Field("模型接口地址", prefs.Url, 2048);
        model = Field("模型名称", prefs.Model, 180);
        Line("接口密钥", true);
        key = new PasswordBox { Password = prefs.Key ?? "", Padding = new Thickness(9, 7, 9, 7), Height = 40, MaxLength = 4096 };
        AutomationPropertiesShim(key, "接口密钥");
        Body.Children.Add(key);
        var original = endpoint.Text.Trim();
        endpoint.TextChanged += (s, e) => { if (original != endpoint.Text.Trim()) key.Password = ""; };
        responses = Flag("使用 Responses 格式", prefs.Responses);
        responses.Click += (s, e) => key.Clear();
        saveModel = Flag("保留此接口和模型设置", prefs.SaveModel);
        remember = Flag("使用当前 Windows 账户加密保存密钥", prefs.Remember);
        remember.IsEnabled = prefs.SaveModel;
        saveModel.Click += (s, e) => { remember.IsEnabled = saveModel.IsChecked == true; if (!remember.IsEnabled) remember.IsChecked = false; };
        Line("可用 HTTP 或 HTTPS，默认使用 Chat Completions 格式。HTTP 会明文传输。");
        rounds = Field("最多规划轮数", prefs.Rounds.ToString(), 2);
        Line("任务与显示", true);
        batch = Flag("可核对的后台指令一次确认", prefs.OneReview);
        reduce = Flag("减少动态效果", prefs.ReduceMotion);
        try
        {
            langs = LocalOcr.Languages();
        }
        catch { langs = new string[0]; }
        ocr = Choice("本机文字识别语言", prefs.Language, langs);
        if (langs.Length == 0)
            Line("没有可用的 Windows 文字识别语言包。");
        applyCollaboration = CollaborationSettings();
        error = Line("");
        error.SetResourceReference(TextBlock.ForegroundProperty,"Error");
    }
    void SaveRecipe()
    {
        if (working || InSheet || voiceCancel != null)
            return;
        if (string.IsNullOrWhiteSpace(input.Text))
        {
            Status("输入任务后再保存。", true);
            return;
        }
        RefreshPreferences();
        TextBox name = null;
        TextBlock error = null;
        BeginSheet("保存到任务库", "保存任务", () =>
        {
            try
            {
                string label = name.Text.Trim();
                Desktop.Require(label.Length > 0, "请填写任务名称。");
                Desktop.Require(prefs.Recipes.Count < 40, "最多保存 40 项任务。");
                Desktop.Require(!prefs.Recipes.Any(m => m.Name.Equals(label, StringComparison.OrdinalIgnoreCase)), "已有同名任务，请换一个名称。");
                var next = prefs.Copy();
                next.Recipes.Add(new Recipe { Name = label, Script = input.Text, Model = ConsumerMode || R("Model").IsChecked == true });
                store.Save(next);
                prefs = next;
                Dismiss();
                Status("已保存  " + label);
                if (ConsumerMode) TaskNotice("已保存到任务库", false);
            }
            catch (Exception e)
            {
                error.Text = e is InvalidOperationException ? e.Message : UiText.Text("保存失败。") + ModelSaveIssue.Describe(e);
                error.BringIntoView();
            }
        });
        name = Field("任务名称", "", 52);
        Line("任务文字由当前 Windows 账户加密保存，不会保存窗口或截图。");
        if (!ConsumerMode) Line("再次载入时会切回演练模式，请先核对目标及控件编号。");
        if (ConsumerMode)
        {
            string first = input.Text.Trim().Split('\r','\n')[0];
            name.Text = first.Length > 32 ? first.Substring(0, 32) : first;
            name.SelectAll();
        }
        error = Line("");
        error.SetResourceReference(TextBlock.ForegroundProperty,"Error");
        name.Focus();
    }
    void Library()
    {
        Library(null);
    }
    void Library(Recipe selected)
    {
        if (working || InSheet || voiceCancel != null)
            return;
        RefreshPreferences();
        var available = prefs.Recipes.Where(r => !ConsumerMode || r.Model).ToList();
        ListBox items = null;
        TextBox view = null;
        Button remove = null;
        bool confirmDelete = false;
        bool replacing = ConsumerMode && !string.IsNullOrEmpty(input.Text);
        BeginSheet("任务库", replacing ? "替换草稿" : "填入任务", () =>
        {
            var item = items.SelectedItem as Recipe;
            if (item == null)
                return;
            if (ConsumerMode && !item.Model)
                return;
            C("Dry").IsChecked = !ConsumerMode;
            R(item.Model ? "Model" : "Local").IsChecked = true;
            // One native undo operation restores a draft without keeping a
            // second copy outside the editor or sending the recipe.
            input.BeginChange();
            try { input.SelectAll(); input.SelectedText = item.Script; input.CaretIndex = input.Text.Length; }
            finally { input.EndChange(); }
            Dismiss();
            PolicyChanged();
            if (W.IsActive) input.Focus();
            if (replacing && input.CanUndo) TaskNotice("已替换草稿。按 Ctrl+Z 可还原。", false);
            Status(ConsumerMode ? "已填入任务，检查后按 Enter 开始。" : "已载入，当前仅演练。");
        });
        if (available.Count == 0)
        {
            Line("还没有保存的任务。", true);
            Line(ConsumerMode ? "写好常用要求，点「保存任务」就能在这里再次使用。" : "在本地指令或模型任务中编写内容，再点「保存任务」。");
            B("Accept").IsEnabled = false;
            return;
        }
        Line(replacing ? "当前草稿会被替换，可按 Ctrl+Z 还原。" : "选好后填入输入框，按 Enter 才开始。");
        items = new ListBox { MaxHeight = 138, MinHeight = 50, ItemsSource = available.ToArray() };
        items.SetResourceReference(Control.BackgroundProperty,"Paper");
        AutomationPropertiesShim(items,"已保存的任务");
        Body.Children.Add(items);
        view = new TextBox { MinHeight = 64, MaxHeight = 134, VerticalContentAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 0, 8), TextWrapping = TextWrapping.Wrap, IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationPropertiesShim(view,"任务预览");
        Body.Children.Add(view);
        remove = new Button { Content = "移除所选任务", Style = (Style)W.FindResource("Ghost"), HorizontalAlignment = HorizontalAlignment.Left };
        remove.SetResourceReference(Control.ForegroundProperty,"Error");
        Body.Children.Add(remove);
        items.SelectionChanged += (s, e) => { var entry = items.SelectedItem as Recipe; view.Text = entry?.Script ?? ""; confirmDelete = false; remove.Content = UiText.Text("移除所选任务"); };
        int index = selected == null ? 0 : available.FindIndex(r => r.Name == selected.Name && r.Script == selected.Script && r.Model == selected.Model);
        items.SelectedIndex = index;
        if (index < 0)
        {
            B("Accept").IsEnabled = false;
            remove.IsEnabled = false;
            Line("任务库已更新，请返回并重新选择。", true);
        }
        var removalError = Line("");
        removalError.SetResourceReference(TextBlock.ForegroundProperty,"Error");
        remove.Click += (s, e) =>
        {
            if (!confirmDelete)
            {
                confirmDelete = true;
                remove.Content = UiText.Text("再次点击确认移除");
                return;
            }
            var item = items.SelectedItem as Recipe;
            if (item == null)
                return;
            try
            {
                var next = prefs.Copy();
                next.Recipes.Remove(item);
                store.Save(next);
                prefs = next;
                SwitchSheet(Library, sheetParent);
            }
            catch (Exception issue)
            {
                removalError.Text = UiText.Text("任务未移除。") + ModelSaveIssue.Describe(issue);
                removalError.BringIntoView();
            }
        };
    }
    void Syntax()
    {
        BeginSheet(UiText.Text("本地指令"), UiText.Text("插入示例"), () => { input.Text = Demo.Script; C("Dry").IsChecked = true; Dismiss(); PolicyChanged(); });
        Line("每行一条，按顺序执行。先读取窗口，可在控件列表双击插入指令。演练按当前页面检查，不会等待新页面。");
        Line("填写与点击", true);
        Line("输入 上海\n在「目的地」输入 上海\n在 #2 输入 上海\n点击 查询\n切换 只看直达\n选择 #4");
        Line("填写会替换整个字段，富文本编辑器会替换整份内容并可能丢失格式。控件名称必须唯一，编号可能随界面改变。");
        Line("展开与收起", true);
        Line("展开 #3\n收起 「目录」");
        Line("支持提供相应辅助功能的组合框和树节点，需要逐步确认。后台模式会拒绝这两个动作。");
        Line("调节滑块与滚动", true);
        Line("调节 #5 60\n滚动到 #4 75%");
        Line("滑块按控件范围调节。纵向滚动使用 0 到 100 的百分比。两者需要辅助功能权限。");
        Line("核对与等待", true);
        Line("核对 已查询\n等待出现 已查询 上海\n等待消失 加载中\n暂停 250");
        Line("等待最多 6 秒。暂停单位为毫秒。任务最多 32 行。");
        Line("画面操作", true);
        Line("点击 @120,80\n双击 @180,140\n滚动 @200,180 -2\n拖动 @50,70 到 @160,110");
        Line("先启用画面与画面操作。单击预览可插入坐标。坐标以画面左上角为原点，滚动正值向上。拖动须在同一控件中完成。");
        Line("按住 F8 连续说话", true);
        Line("在目的地输入上海，然后点击查询\n点一下查询，等到出现已查询上海\n松开后核对整理好的指令。Esc 可取消听写。");
        Line("可直接说「找窗口 记事本」或「找任务 每日查询」。按住 F8 适合说多步指令，单击听写会在停顿后结束。");
        Line("快捷键", true);
        Line("Ctrl + K  查找窗口、任务和设置\nCtrl + J  整理口语或还原原话\nCtrl + N  新建任务窗口\nCtrl + L  打开窗口列表\nCtrl + F  筛选控件\nCtrl + R  读取窗口\nCtrl + Enter  执行当前任务\nCtrl + S  保存任务\n双击 Esc  停止后续操作");
    }
}
