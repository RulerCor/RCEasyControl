using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media.Animation;

sealed partial class PanelUI
{
    private const string AutomaticVoiceLabel = "自动选择，优先中文";

    void OpenVoiceChoices()
    {
        ComboBox speech = null, budget = null, audio = null;
        CheckBox global = null;
        if (!BeginPreferenceChoices("听写与语音", updated =>
        {
            updated.Voice = SelectedPreferenceLanguage(speech);
            if (audio.SelectedIndex >= 0)
                updated.LocalSpeechOnly = audio.SelectedIndex == 1;
            if (budget.SelectedIndex >= 0)
                updated.ListeningBudget = Preferences.ListeningBudgets[budget.SelectedIndex];
        }, updated =>
        {
            bool enable = global.IsChecked == true;
            bool register = enable && !globalVoice;
            // Acquire a new binding first. Keep an existing one until persistence succeeds.
            if (register && !SetGlobalVoice(true))
                throw new InvalidOperationException("Ctrl + Alt + 空格 已被其他程序或任务窗口使用。");
            try
            {
                store.Save(updated);
            }
            catch
            {
                if (register)
                    SetGlobalVoice(false);
                throw;
            }
            if (!enable && globalVoice)
                SetGlobalVoice(false);
        }, ApplyVoicePreferences, PrepareVoice))
            return;

        string[] languages;
        try { languages = PilotVoice.Languages(); }
        catch { languages = Array.Empty<string>(); }
        bool installed = voicePackCheck?.Invoke() ?? VoicePack.Present;
        if (installed)
            languages = languages.Concat(new[] { StreamingVoice.Language }).ToArray();

        var route = SpeechRoute.Select(prefs.Options(), false);
        audio = ConsumerCombo(Body, "说话时的音频", "PreferenceAudioRoute",
            new[] { route == null ? "自动（当前在本机转写）" : "自动（" + route.Label + "）",
                "仅在本机转写" }, prefs.LocalSpeechOnly ? 1 : 0);
        var routeNotice = ConsumerText("");
        routeNotice.Margin = new Thickness(0,6,0,6);
        void ExplainAudio()
        {
            routeNotice.Text = audio.SelectedIndex == 1 || route == null ?
                UiText.Text("音频留在本机。转写文字可交给所选模型。") :
                UiText.Choose($"Shares the {route.Provider} API key with the model. Audio goes to {route.Label} and may incur charges. Local dictation is used if the connection fails.",
                    $"与当前模型共用 {route.Provider} 的 API 密钥。音频发给 {route.Label}，可能计费。连接失败时使用本机转写。");
        }
        audio.SelectionChanged += (s,e) => ExplainAudio();
        ExplainAudio();
        Body.Children.Add(routeNotice);
        LinkRow("模型与 API 密钥", "打开当前连接的服务商、密钥和代理设置",
            () => EditModel(false, null, true), "VoiceModelSettings", OpenVoiceChoices);
        var advanced = ConsumerDetails(null, "更多语音设置", "PreferenceVoiceDetails", out var details);
        speech = ConsumerLanguage(details, "本机听写语言", "PreferenceVoiceLanguage", prefs.Voice, languages,
            AutomaticVoiceLabel);
        VoiceOptions(speech, installed, advanced);
        budget = ConsumerCombo(details, "每次对话的模型请求上限", "ListeningBudget",
            Preferences.ListeningBudgets.Select(n => n == 0 ? UiText.Text("不限次数") : UiText.Choose(n.ToString(), n + " 次")).ToArray(),
            Math.Max(0, Array.IndexOf(Preferences.ListeningBudgets, prefs.ListeningBudget)));
        budget.ToolTip = UiText.Text("判断语句和规划任务都计入。达到上限后结束本次对话。");

        global = ConsumerCheck(details, "在其他应用中按住 Ctrl + Alt + 空格说话", "PreferenceGlobalVoice", globalVoice);
        var shortcutNotice = ConsumerText("生成听写草稿。关闭任务窗口后，快捷键失效。");
        void ExplainShortcut() => shortcutNotice.Visibility = global.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        global.Checked += (s, e) => ExplainShortcut();
        global.Unchecked += (s, e) => ExplainShortcut();
        ExplainShortcut();
        details.Children.Add(shortcutNotice);
        Body.Children.Add(advanced);
    }

    void OpenControlChoices()
    {
        Func<string> shortcut = null, directions = null;
        ComboBox route = null, pace = null, ocr = null;
        Slider rounds = null;
        if (!BeginPreferenceChoices("快捷键与操作", updated =>
        {
            updated.PanelKey = shortcut();
            updated.QuickCompanion = updated.PanelKey.Length > 0 && route.SelectedIndex == 1;
            updated.Pace = pace.SelectedIndex;
            updated.Rounds = (int)rounds.Value;
            updated.Directions = directions();
            updated.Language = SelectedPreferenceLanguage(ocr);
        }, updated =>
        {
            if (updated.PanelKey != prefs.PanelKey || updated.QuickCompanion != prefs.QuickCompanion)
                SaveAndBind(updated);
            else
                store.Save(updated);
        }))
            return;

        var keyboard = ConsumerGroup(Body);
        shortcut = ConsumerShortcut(keyboard, out route);

        ConsumerDetails(Body, "更多操作设置", "PreferenceControlDetails", out var details);
        pace = ConsumerCombo(details, "动作速度", "PreferencePace", Paces, prefs.Pace);
        pace.ToolTip = UiText.Text("调整操作节奏。模型速度可以在模型页单独设置。");
        rounds = ConsumerSlider(details, "最多规划轮数", "PreferenceRounds", 1, 32, prefs.Rounds, " 轮", 4);
        string[] languages;
        try { languages = LocalOcr.Languages(); }
        catch { languages = Array.Empty<string>(); }
        ocr = ConsumerLanguage(details, "本机文字识别语言", "PreferenceOcrLanguage", prefs.Language, languages);
        if (languages.Length == 0)
            details.Children.Add(ConsumerText("没有可用的 Windows 文字识别语言包。"));
        directions = ConsumerDirections(details);
    }

    void OpenOutputChoices()
    {
        CheckBox reduce = null, read = null;
        ComboBox bubbles = null, tones = null, names = null;
        Slider rate = null, volume = null;
        if (!BeginPreferenceChoices("显示与朗读", updated =>
        {
            updated.HideBubbles = bubbles.SelectedIndex == 2;
            // Keep the last privacy choice while all reply popups are hidden.
            if (!updated.HideBubbles)
                updated.PrivateBubbles = bubbles.SelectedIndex == 1;
            updated.ReduceMotion = reduce.IsChecked == true;
            updated.CaptionTone = tones.SelectedIndex;
            updated.ReadStages = read.IsChecked == true;
            updated.Speaker = names.SelectedIndex > 0 ? (string)names.SelectedItem : "";
            updated.SpeechRate = (int)rate.Value;
            updated.SpeechVolume = (int)volume.Value;
        }, afterClose: () =>
        {
            RefreshPulseMotion();
            room?.Bar?.SetReducedMotion(prefs.ReduceMotion);
        }))
            return;

        bubbles = ConsumerCombo(Body, "回复弹窗", "PreferenceBubbleMode",
            new[] { "显示回复内容", "仅显示任务状态", "关闭" }, prefs.HideBubbles ? 2 : prefs.PrivateBubbles ? 1 : 0,
            inlineLabel: true);
        bubbles.ToolTip = UiText.Text("持续对话仍会显示麦克风状态和停止按钮。");
        AutomationProperties.SetHelpText(bubbles, (string)bubbles.ToolTip);
        reduce = ConsumerCheck(Body, "减少动态效果", "PreferenceReduceMotion", prefs.ReduceMotion);

        read = ConsumerCheck(Body, "朗读任务进度和提示", "PreferenceReadStages", prefs.ReadStages);
        var advanced = ConsumerDetails(Body, "更多显示与朗读设置", "PreferenceOutputDetails", out var more);
        tones = ConsumerCombo(more, "桌面标注配色", "PreferenceCaptionTone", Tones, prefs.CaptionTone);
        var narration = ConsumerDetails(null, "朗读声音与音量", "PreferenceNarrationDetails", out var details);
        var voices = string.IsNullOrEmpty(prefs.Speaker)
            ? new[] { "自动选择，优先中文" }
            : new[] { "自动选择，优先中文", prefs.Speaker };
        names = ConsumerCombo(details, "本机朗读声音", "PreferenceSpeaker", voices, voices.Length - 1);
        var voiceStatus = ConsumerLiveLine(details);
        rate = ConsumerSlider(details, "语速", "PreferenceSpeechRate", -10, 10, prefs.SpeechRate, "", 2);
        volume = ConsumerSlider(details, "朗读音量", "PreferenceSpeechVolume", 0, 100, prefs.SpeechVolume, "%", 10);

        void PlaceNarration()
        {
            narration.IsExpanded = false;
            if (narration.Parent is StackPanel parent)
                parent.Children.Remove(narration);
            if (read.IsChecked == true)
                Body.Children.Insert(Body.Children.IndexOf(advanced), narration);
            else
                more.Children.Add(narration);
        }
        read.Checked += (sender, args) => PlaceNarration();
        read.Unchecked += (sender, args) => PlaceNarration();
        PlaceNarration();

        bool requested = false;
        narration.Expanded += async (sender, args) =>
        {
            if (requested || !ReferenceEquals(args.OriginalSource, narration))
                return;
            requested = true;
            SetConsumerFeedback(voiceStatus, "正在读取 Windows 朗读声音…");
            try
            {
                var installed = await Narrator.GetInstalledVoicesAsync();
                if (!Body.Children.Contains(advanced))
                    return;
                foreach (var item in installed)
                    if (!names.Items.Contains(item.Name))
                        names.Items.Add(item.Name);
                SetConsumerFeedback(voiceStatus, installed.Count == 0 ? "没有可用的 Windows 朗读声音。" : "");
            }
            catch
            {
                if (Body.Children.Contains(advanced))
                {
                    requested = false;
                    SetConsumerFeedback(voiceStatus, "无法列出本机声音。可收起后重新展开。");
                }
            }
        };
    }

    bool BeginPreferenceChoices(string title, Action<Preferences> edit, Action<Preferences> persist = null,
        Action<Preferences> onSaved = null, Action afterClose = null)
    {
        if (mcp || InSheet || working || voiceCancel != null || recording != null)
            return false;

        RefreshPreferences();
        var error = ConsumerLiveLine();
        error.FontWeight = FontWeights.SemiBold;

        BeginSheet(title, "保存设置", () =>
        {
            var updated = prefs.Copy();
            try
            {
                edit(updated);
                if (persist == null)
                    store.Save(updated);
                else
                    persist(updated);
            }
            catch (Exception ex)
            {
                if (!Body.Children.Contains(error))
                    Body.Children.Add(error);
                string reason = ex.Data[typeof(LocalStore)] is TraceEvent ? ModelSaveIssue.Describe(ex) : UiText.Text(ex.Message);
                SetConsumerFeedback(error, UiText.Text("未保存设置。") + " " + reason);
                error.BringIntoView();
                return;
            }

            onSaved?.Invoke(updated);
            prefs = updated;
            BackSheet();
            Status("设置已保存。");
            afterClose?.Invoke();
        });
        return true;
    }

    Func<string> ConsumerShortcut(StackPanel group, out ComboBox routeChoice)
    {
        const string off = "关闭";
        var record = new Button { Content = UiText.Text("录制组合键"), MinWidth = 104, MinHeight = 44 };
        AutomationProperties.SetAutomationId(record, "PreferenceRecordShortcut");
        var choose = ConsumerCombo(group, "全局快捷键", "PreferencePanelShortcut",
            new[] { off, "Ctrl+Alt+R", "Ctrl+Shift+F9" }, 0, record);
        if (!string.IsNullOrEmpty(prefs.PanelKey))
        {
            if (!choose.Items.Contains(prefs.PanelKey))
                choose.Items.Add(prefs.PanelKey);
            choose.SelectedItem = prefs.PanelKey;
        }
        var feedback = ConsumerLiveLine(group);
        var route = routeChoice = ConsumerCombo(group, "按键时", "PreferenceShortcutRoute",
            new[] { "打开或收起主窗口", "在当前应用旁打开协作浮窗" }, prefs.QuickCompanion ? 1 : 0);
        var routeLabel = AutomationProperties.GetLabeledBy(route);
        var hint = ConsumerText("");
        hint.Margin = new Thickness(0, 8, 0, 0);
        group.Children.Add(hint);

        void UpdateRoute()
        {
            bool enabled = choose.SelectedIndex > 0;
            routeLabel.Visibility = route.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = UiText.Text(enabled && route.SelectedIndex == 1
                ? "快捷键只预选当前窗口。麦克风和画面须另行开启。再按一次会停止当前任务并收起浮窗。"
                : "在主窗口按 F9 可打开或收起协作浮窗。");
        }

        bool recordingKey = false;
        void StopRecording(string message)
        {
            recordingKey = false;
            stopShortcutCapture = null;
            record.Content = UiText.Text("录制组合键");
            SetConsumerFeedback(feedback, message);
        }
        record.Click += (sender, args) =>
        {
            if (recordingKey)
            {
                StopRecording("");
                return;
            }
            if (!record.IsKeyboardFocusWithin && !record.Focus())
                return;
            recordingKey = true;
            stopShortcutCapture = () => StopRecording("");
            record.Content = UiText.Text("停止录制");
            SetConsumerFeedback(feedback, "按住 Ctrl、Alt、Shift 或 Windows 键，再按另一个键。");
        };
        record.LostKeyboardFocus += (sender, args) =>
        {
            if (recordingKey)
                StopRecording("");
        };
        record.PreviewKeyDown += (sender, args) =>
        {
            if (!recordingKey)
                return;
            var key = args.Key == Key.System ? args.SystemKey :
                args.Key == Key.ImeProcessed ? args.ImeProcessedKey :
                args.Key == Key.DeadCharProcessed ? args.DeadCharProcessedKey : args.Key;
            var modifiers = args.KeyboardDevice.Modifiers;
            if (key == Key.Escape || (key == Key.Tab && (modifiers & ~ModifierKeys.Shift) == ModifierKeys.None))
                return;
            if (modifiers == ModifierKeys.None && (key == Key.Enter || key == Key.Space))
            {
                args.Handled = args.IsRepeat;
                return;
            }
            args.Handled = true;
            if (args.IsRepeat || (key >= Key.LeftShift && key <= Key.RightAlt) || key == Key.LWin || key == Key.RWin)
                return;

            if (!TryConsumerShortcut(modifiers, key, out string gesture, out string error))
            {
                SetConsumerFeedback(feedback, error);
                return;
            }

            if (!choose.Items.Contains(gesture))
                choose.Items.Add(gesture);
            choose.SelectedItem = gesture;
            StopRecording("组合键已录制，保存后生效。");
        };
        choose.SelectionChanged += (sender, args) =>
        {
            UpdateRoute();
            if (!recordingKey)
                SetConsumerFeedback(feedback, "");
        };
        route.SelectionChanged += (sender, args) => UpdateRoute();
        UpdateRoute();
        return () => choose.SelectedIndex > 0 ? (string)choose.SelectedItem : "";
    }

    static bool TryConsumerShortcut(ModifierKeys modifiers, Key key, out string gesture, out string error)
    {
        gesture = null;
        error = new TrayHotkey(modifiers, key).Validate();
        if (error != null)
            return false;
        try
        {
            var converter = new KeyGestureConverter();
            gesture = converter.ConvertToInvariantString(new KeyGesture(key, modifiers));
            ParseKey(gesture);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is InvalidOperationException)
        {
            error = "无法使用此组合键，请选用其他主键或增加一个修饰键。";
            return false;
        }
    }

    Func<string> ConsumerDirections(StackPanel parent)
    {
        var values = new[] { "", "优先选择不改动原文档的做法。", "尽量保留原文档的排版和格式。" };
        int selected = Array.IndexOf(values, prefs.Directions ?? "");
        var choices = ConsumerCombo(parent, "任务偏好", "PreferenceDirections",
            new[] { "默认", "保留原文档", "保留原排版", "自定义" }, selected < 0 ? values.Length : selected);
        var note = ConsumerText("任务偏好会随要求发给模型。请勿填写密钥或隐私信息。");
        note.Margin = new Thickness(0, 8, 0, 8);
        parent.Children.Add(note);
        var custom = new TextBox
        {
            Text = selected < 0 ? prefs.Directions : "",
            MaxLength = 1600,
            MinHeight = 96,
            MaxHeight = 180,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        ConsumerIdentify(custom, "自定义任务偏好", "PreferenceCustomDirections");
        parent.Children.Add(custom);
        void Update() => custom.Visibility = choices.SelectedIndex == values.Length ? Visibility.Visible : Visibility.Collapsed;
        choices.SelectionChanged += (sender, args) => Update();
        Update();
        return () => choices.SelectedIndex == values.Length ? custom.Text.Trim() : values[choices.SelectedIndex];
    }

    static StackPanel ConsumerGroup(StackPanel parent)
    {
        var group = new StackPanel();
        var frame = new Border
        {
            Child = group,
            Padding = new Thickness(16, 8, 16, 12),
            Margin = new Thickness(0, 8, 0, 12)
        };
        frame.SetResourceReference(Border.BackgroundProperty,
            SystemParameters.HighContrast ? SystemColors.WindowBrushKey : (object)"Paper");
        parent.Children.Add(frame);
        return group;
    }

    Expander ConsumerDetails(StackPanel parent, string label, string id, out StackPanel body)
    {
        var content = body = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var header = ConsumerText(label);
        header.FontWeight = FontWeights.SemiBold;
        header.MinHeight = 44;
        header.Padding = new Thickness(0, 10, 0, 8);
        var expander = new Expander { Header = header, Content = content, Margin = new Thickness(0, 10, 0, 0) };
        ConsumerIdentify(expander, label, id);
        expander.SetResourceReference(Control.ForegroundProperty, ConsumerInk);
        expander.Expanded += (sender, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, expander))
                AnimateConsumerFeedback(content, 0.76, 150);
        };
        expander.Collapsed += (sender, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, expander))
                content.BeginAnimation(UIElement.OpacityProperty, null);
        };
        content.Unloaded += (sender, args) => content.BeginAnimation(UIElement.OpacityProperty, null);
        parent?.Children.Add(expander);
        return expander;
    }

    static void ConsumerIdentify(DependencyObject control, string label, string id)
    {
        AutomationProperties.SetName(control, UiText.Text(label));
        AutomationProperties.SetAutomationId(control, id);
    }

    static object ConsumerInk => SystemParameters.HighContrast ? SystemColors.WindowTextBrushKey : (object)"Ink";

    static TextBlock ConsumerText(string text)
    {
        var label = new TextBlock
        {
            Text = UiText.Text(text),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 15,
            LineHeight = 23,
            Language = XmlLanguage.GetLanguage(UiText.Language)
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, ConsumerInk);
        return label;
    }

    static TextBlock ConsumerLabel(StackPanel parent, string label)
    {
        var heading = ConsumerText(label);
        heading.FontSize = 16;
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0, 12, 0, 6);
        parent.Children.Add(heading);
        return heading;
    }

    static CheckBox ConsumerCheck(StackPanel parent, string label, string id, bool value)
    {
        var check = new CheckBox
        {
            Content = ConsumerText(label),
            IsChecked = value,
            MinHeight = 44,
            Margin = new Thickness(0, 4, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ConsumerIdentify(check, label, id);
        parent.Children.Add(check);
        return check;
    }

    static ComboBox ConsumerCombo(StackPanel parent, string label, string id, string[] items, int selected,
        Button action = null, IValueConverter display = null, bool inlineLabel = false)
    {
        var heading = ConsumerLabel(parent, label);
        var combo = new ComboBox
        {
            MinHeight = 44,
            Padding = new Thickness(10, 7, 10, 7),
            VerticalContentAlignment = VerticalAlignment.Center,
            MaxDropDownHeight = 320,
            ItemTemplate = ConsumerOptionTemplate(display)
        };
        foreach (string item in items)
            combo.Items.Add(item);
        combo.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, selected));
        ConsumerIdentify(combo, label, id);
        AutomationProperties.SetLabeledBy(combo, heading);
        if (inlineLabel)
        {
            var row = new DockPanel();
            parent.Children.Remove(heading);
            heading.Margin = new Thickness(0, 0, 12, 0);
            heading.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(heading, Dock.Left);
            row.Children.Add(heading);
            combo.MinWidth = 176;
            row.Children.Add(combo);
            parent.Children.Add(row);
        }
        else if (action == null)
            parent.Children.Add(combo);
        else
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            action.Margin = new Thickness(8, 0, 0, 0);
            action.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(action, 1);
            row.Children.Add(combo);
            row.Children.Add(action);
            parent.Children.Add(row);
        }
        return combo;
    }

    static DataTemplate ConsumerOptionTemplate(IValueConverter display)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetBinding(TextBlock.TextProperty, new Binding { Converter = display ?? new ConsumerOptionLabel() });
        return new DataTemplate { VisualTree = text };
    }

    sealed class ConsumerOptionLabel : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => UiText.Text(value as string);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    static ComboBox ConsumerLanguage(StackPanel parent, string label, string id, string saved, string[] languages,
        string automatic = "跟随系统")
    {
        var options = new[] { automatic }.Concat(languages).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        int selected = Array.FindIndex(options, language => string.Equals(language, saved, StringComparison.OrdinalIgnoreCase));
        var combo = ConsumerCombo(parent, label, id, options, selected, display: new ConsumerLanguageName());

        if (selected < 0 && !string.IsNullOrWhiteSpace(saved))
        {
            var unavailable = new ComboBoxItem
            {
                Content = ConsumerLanguageName.Display(saved) + "（当前不可用）",
                Tag = saved
            };
            combo.Items.Add(unavailable);
            combo.SelectedItem = unavailable;
        }
        return combo;
    }

    static string SelectedPreferenceLanguage(ComboBox combo)
    {
        if (combo.SelectedIndex <= 0)
            return "";
        return combo.SelectedItem is ComboBoxItem prior ? (string)prior.Tag : (string)combo.SelectedItem;
    }

    sealed class ConsumerLanguageName : IValueConverter
    {
        internal static string Display(string language)
        {
            if (language == "跟随系统" || language == AutomaticVoiceLabel || language == StreamingVoice.Language)
                return language;
            try
            {
                var culture = CultureInfo.GetCultureInfo(language);
                return culture.DisplayName + " · " + culture.Name;
            }
            catch (CultureNotFoundException) { return language; }
        }

        public object Convert(object value, Type target, object parameter, CultureInfo culture) =>
            value is string language ? Display(language) : value;
        public object ConvertBack(object value, Type target, object parameter, CultureInfo culture) =>
            Binding.DoNothing;
    }

    static Slider ConsumerSlider(StackPanel parent, string label, string id, int min, int max, int value,
        string unit, int largeChange)
    {
        var heading = ConsumerLabel(parent, label);
        var readout = ConsumerText("");
        readout.FontWeight = FontWeights.SemiBold;
        readout.Margin = new Thickness(12, 0, 0, 0);
        readout.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel();
        DockPanel.SetDock(readout, Dock.Right);
        row.Children.Add(readout);
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Max(min, Math.Min(max, value)),
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            IsMoveToPointEnabled = true,
            SmallChange = 1,
            LargeChange = largeChange,
            MinHeight = 44,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ConsumerIdentify(slider, label, id);
        AutomationProperties.SetLabeledBy(slider, heading);
        void Readout() => readout.Text = ((int)slider.Value).ToString(CultureInfo.CurrentCulture) + unit;
        slider.ValueChanged += (sender, args) => Readout();
        Readout();
        row.Children.Add(slider);
        parent.Children.Add(row);
        return slider;
    }

    static TextBlock ConsumerLiveLine(StackPanel parent = null)
    {
        var text = ConsumerText("");
        text.Visibility = Visibility.Collapsed;
        text.Margin = new Thickness(0, 8, 0, 8);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        text.Unloaded += (sender, args) => text.BeginAnimation(UIElement.OpacityProperty, null);
        parent?.Children.Add(text);
        return text;
    }

    void SetConsumerFeedback(TextBlock line, string text)
    {
        if (line.Text == text)
            return;
        line.Text = UiText.Text(text);
        line.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (line.Visibility == Visibility.Collapsed)
        {
            line.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }
        AnimateConsumerFeedback(line, 0.82, 120);
        if (line.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void AnimateConsumerFeedback(UIElement element, double from, int milliseconds)
    {
        if (motion)
        {
            var fade = new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            element.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }
        else
            element.BeginAnimation(UIElement.OpacityProperty, null);
    }
}
