using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

// 语音候选与编辑框相邻。所有入口共用 Button.Click 和同一组失效条件。
sealed class SpeechChoice : Border
{
    readonly TextBlock heard, detail;
    readonly Button apply, keep;
    readonly DispatcherTimer expiry;
    readonly Action changed;
    Func<bool> valid;
    Func<CancellationToken, Task> choose;
    CancellationTokenSource choosing;

    internal SpeechChoice(Action changed = null)
    {
        this.changed = changed;
        Name = "SpeechChoice";
        Visibility = Visibility.Collapsed;
        Margin = new Thickness(0, 6, 0, 7);
        Padding = new Thickness(10, 7, 10, 7);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "Paper");
        SetResourceReference(BorderBrushProperty, "Ink");
        var content = new StackPanel();
        heard = Line("SpeechChoiceOriginal", FontWeights.Normal);
        detail = Line("SpeechChoiceDetail", FontWeights.SemiBold);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        content.Children.Add(new ScrollViewer
        {
            Content = heard,
            MaxHeight = 84,
            Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        content.Children.Add(detail);
        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        apply = new Button
        {
            Name = "AdoptSpeechChoice",
            MinHeight = 38,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold
        };
        apply.SetResourceReference(Control.BackgroundProperty, "Signal");
        apply.SetResourceReference(Control.ForegroundProperty, "OnSignal");
        keep = new Button { Name = "KeepSpeechOriginal", MinHeight = 38, Padding = new Thickness(9, 4, 9, 4), FontSize = 15 };
        keep.Click += (s, e) => Clear();
        apply.Click += async (s, e) => await Choose();
        buttons.Children.Add(apply);
        buttons.Children.Add(keep);
        content.Children.Add(buttons);
        Child = content;
        expiry = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        expiry.Tick += (s, e) => { if (valid?.Invoke() != true) Clear(); };
    }

    static TextBlock Line(string name, FontWeight weight)
    {
        var line = new TextBlock { Name = name, TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = weight };
        line.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        return line;
    }

    internal bool Showing => valid != null;

    internal void Show(string original, string explanation, Func<bool> current,
        Func<CancellationToken, Task> adopt = null, bool adopted = false)
    {
        if (!current())
            return;
        Clear();
        valid = current;
        choose = adopt;
        heard.Text = UiText.Format("听写原话  {0}", original);
        detail.Text = explanation;
        apply.Content = adopted ? UiText.Text("还原原话") : UiText.Text("填入草稿");
        apply.Visibility = adopt == null ? Visibility.Collapsed : Visibility.Visible;
        apply.IsEnabled = adopt != null;
        keep.Content = adopted ? UiText.Text("关闭") : UiText.Text("保留原话");
        Visibility = Visibility.Visible;
        expiry.Start();
        changed?.Invoke();
    }

    async Task Choose()
    {
        if (valid?.Invoke() != true)
        {
            Clear();
            return;
        }
        if (choose == null || choosing != null)
            return;
        using var request = new CancellationTokenSource();
        choosing = request;
        apply.IsEnabled = false;
        try
        {
            await choose(request.Token);
        }
        finally
        {
            if (choosing == request)
            {
                choosing = null;
                apply.IsEnabled = true;
            }
        }
    }

    internal void Clear()
    {
        if (!Showing)
            return;
        choosing?.Cancel();
        choosing = null;
        valid = null;
        choose = null;
        expiry.Stop();
        Visibility = Visibility.Collapsed;
        heard.Text = detail.Text = "";
        changed?.Invoke();
    }
}

sealed partial class PanelUI
{
    sealed class SpeechAuthority
    {
        internal readonly View View;
        internal readonly string Token;
        internal readonly DateTime Created;
        internal readonly DateTime Origin;
        internal readonly int[] Ids;
        internal readonly ContextSpeech Context;
        internal readonly bool Preview;
        internal readonly long Session;

        internal SpeechAuthority(View view, int[] ids, ContextSpeech context, bool preview, long session, DateTime? origin = null)
        {
            View = view;
            Token = view.token;
            Created = view.created;
            Origin = origin ?? Created;
            Ids = ids;
            Context = context;
            Preview = preview;
            Session = session;
        }
    }

    SpeechAuthority speechAuthority;
    SpeechChoice f8Choice, talkChoice;
    long speechChoiceVersion;
    readonly List<string> pendingMainSpeech = new List<string>(), pendingTalkSpeech = new List<string>();
    const string UnclearSpeech = "这段听写需要核实。请在输入框中改用准确的控件名称或编号。";

    void InstallSpeechChoice()
    {
        f8Choice = new SpeechChoice();
        Get<StackPanel>("TaskHead").Children.Add(f8Choice);
        WireSpeechChoice(W, input, f8Choice);
        picker.SelectionChanged += (s, e) => RevokeSpeechChoice();
        foreach (var name in new[] { "Local", "Model", "Silent", "Automatic", "Together", "Guide" })
            R(name).Checked += (s, e) => ClearSpeechChoices();
    }

    void InsertTalkChoice(StackPanel body)
    {
        talkChoice = new SpeechChoice(RefreshCompanion);
        body.Children.Add(talkChoice);
        WireSpeechChoice(companion, phrase, talkChoice);
    }

    void WireSpeechChoice(Window window, TextBox editor, SpeechChoice card)
    {
        var pending = PendingSpeech(editor);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        editor.TextChanged += (s, e) =>
        {
            if (pending.Count != 0 || removed.Count != 0)
            {
                string text = editor.Text.Replace("\r\n", "\n");
                bool Present(string original) => text.IndexOf(original, StringComparison.Ordinal) >= 0;
                pending.AddRange(removed.Where(Present));
                // 原话离开草稿后仍可能被撤销恢复。撤销历史清除后才丢弃缺席的原话。
                if (e.UndoAction == UndoAction.Clear)
                    removed.Clear();
                else
                {
                    removed.RemoveWhere(Present);
                    removed.UnionWith(pending.Where(original => !Present(original)));
                }
                pending.RemoveAll(original => !Present(original));
            }
            ClearSpeechChoices();
        };
        window.Deactivated += (s, e) => ClearSpeechChoices();
        window.IsVisibleChanged += (s, e) => { if (!window.IsVisible) ClearSpeechChoices(); };
        window.StateChanged += (s, e) => { if (window.WindowState == WindowState.Minimized) ClearSpeechChoices(); };
        window.PreviewKeyDown += (s, e) =>
        {
            if (e.Key != Key.Escape || !card.Showing)
                return;
            ClearSpeechChoices();
            e.Handled = true;
        };
    }

    void ClearSpeechChoices()
    {
        ++speechChoiceVersion;
        f8Choice?.Clear();
        talkChoice?.Clear();
    }

    void RevokeSpeechChoice()
    {
        speechAuthority = null;
        ClearSpeechChoices();
    }

    List<string> PendingSpeech(TextBox editor) => editor == input ? pendingMainSpeech : pendingTalkSpeech;

    void HoldSpeech(TextBox editor, string original)
    {
        original = original?.Replace("\r\n", "\n");
        if (!string.IsNullOrEmpty(original) && !PendingSpeech(editor).Contains(original))
            PendingSpeech(editor).Add(original);
    }

    bool CanSubmitSpeech(TextBox editor)
    {
        if (R("Local").IsChecked != true || PendingSpeech(editor).Count == 0)
            return true;
        Status(UnclearSpeech, true);
        editor.Focus();
        return false;
    }

    static bool SpeechHasChanges(string words)
    {
        if (Spoken.TryConvert(words, out string script))
            return Instruction.Compile(script).Any(command => command.Changes);
        try
        {
            return Instruction.Compile(words).Any(command => command.Changes);
        }
        catch (Exception) { return false; } // 不能按本地指令语法提交的文字仍可编辑。
    }

    static int[] SpeechIds(View view) => view.items.Where(item => item != null && item.direct &&
        item.richClass == null && (item.op == "press" || item.op == "select" || item.op == "toggle" || item.op == "set") &&
        !Runbook.IsRisk(item.nativeName ?? item.name ?? "")).Select(item => item.id).ToArray();

    // 明确的本地「读取窗口」为这一份已读且通过隐私检查的完整快照提供草稿范围。
    void AuthorizeSpeechChoice(Frame frame)
    {
        var view = frame.View;
        if (frame == displayed)
            speechAuthority = CreateSpeechScope(view, false, revision);
    }

    // Only a successful, local, read-only rehearsal can carry forward an existing
    // explicit read. A changed control, expired read or different scope requires Ctrl+R.
    void KeepRehearsalContext(SpeechAuthority prior)
    {
        if (prior == null || prior.Preview || displayed == null || !reviewOnRelease || !Is("Strict") ||
            !Is("Dry") || DateTime.UtcNow - prior.Origin >= TimeSpan.FromMinutes(2))
            return;
        var current = CreateSpeechScope(displayed.View, false, revision);
        if (current == null || prior.View.target != current.View.target || !prior.Ids.SequenceEqual(current.Ids))
            return;
        var before = prior.View.items;
        var after = current.View.items;
        if (before.Count != after.Count)
            return;
        for (int k = 0; k < before.Count; ++k)
        {
            var a = before[k];
            var b = after[k];
            if (a.id != b.id || a.rid != b.rid || a.kind != b.kind || a.name != b.name ||
                a.nativeName != b.nativeName || a.op != b.op || a.expansion != b.expansion ||
                a.direct != b.direct || a.selected != b.selected || a.hwnd != b.hwnd || a.richClass != b.richClass)
                return;
        }
        speechAuthority = new SpeechAuthority(current.View, current.Ids, current.Context, false, revision, prior.Origin);
    }

    bool SpeechPolicy() => !mcp && R("Local").IsChecked == true && !Guided &&
        liveCancel == null && !InSheet && !Muted && !selecting;

    SpeechAuthority CreateSpeechScope(View view, bool preview, long session)
    {
        if (view == null || view.target != picker.SelectedItem || !SpeechPolicy() ||
            view.truncated || view.crop != Int32Rect.Empty || preview && (!prefs.VoicePreview || revision != session))
            return null;
        var ids = SpeechIds(view);
        var context = ContextSpeech.Capture(view, ids);
        return context == null ? null : new SpeechAuthority(view, ids, context, preview, session);
    }

    SpeechAuthority SpeechContext() => SpeechContextCurrent(speechAuthority) &&
        SpeechTargetAvailable(speechAuthority.View.target) ? speechAuthority : null;

    bool SpeechContextCurrent(SpeechAuthority scope)
    {
        if (scope == null || !SpeechPolicy() || scope.View.truncated ||
            scope.View.token != scope.Token || scope.View.created != scope.Created ||
            scope.View.target != picker.SelectedItem)
            return false;
        if (scope.Preview ? !prefs.VoicePreview || scope.Session != revision :
            scope != speechAuthority || scope.View != displayed?.View)
            return false;
        var age = DateTime.UtcNow - scope.Origin;
        return age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(2);
    }

    bool CanShowSpeechChoice(Window window, SpeechAuthority scope, long version, long session) =>
        window?.IsVisible == true && window.WindowState != WindowState.Minimized &&
        speechChoiceVersion == version && revision == session && SpeechPolicy() &&
        (scope == null || SpeechContextCurrent(scope));

    static bool SpeechTargetAvailable(Target target)
    {
        try
        {
            target.Check();
            return true;
        }
        catch (Exception) { return false; }
    }

    static string SpeechAction(string op) =>
        op == "set" ? "填写" : op == "select" ? "选择" : op == "toggle" ? "切换" : "按下";

    void ShowSpeechChoice(Window window, SpeechChoice card, TextBox editor, SpeechAuthority scope,
        ContextSpeech.Assessment result, string raw, IReadOnlyList<string> alternatives,
        long version, long session, Func<bool> draftMatches, Func<string, bool> insert)
    {
        if (result?.KeepsOriginal != true)
            return;
        bool Current() => CanShowSpeechChoice(window, scope, version, session) && !working &&
            voiceCancel == null && flow == null && !editor.IsReadOnly && draftMatches() &&
            (scope == null || SpeechTargetAvailable(scope.View.target));
        var candidate = result.Suggestion;
        if (candidate == null)
        {
            string explanation = result.Status == ContextSpeech.Outcome.NoMatch ? "找不到可核实的控件。" :
                result.Status == ContextSpeech.Outcome.Rejected ? "原话或控件未通过安全核对。" :
                "转写或控件存在歧义。";
            card.Show(raw, explanation + " 请改用准确的动作、控件名称或编号。", Current);
            return;
        }
        string value = candidate.Operation == "set" ? "\n填写内容 「" + candidate.Value + "」" : "";
        card.Show(raw, SpeechAction(candidate.Operation) + "  " + candidate.Name + "（#" + candidate.ControlId + "）\n" +
            candidate.Explanation + value, Current, async cancel =>
        {
            if (!scope.Context.TryChoose(candidate, scope.View, scope.Ids.Intersect(SpeechIds(scope.View)).ToArray(), out string draft))
            {
                RevokeSpeechChoice();
                Status("候选已失效，请重新读取窗口。", true);
                return;
            }
            bool live = await Task.Run(() => CheckSpeechBinding(scope, candidate, draft, raw, alternatives, cancel));
            if (cancel.IsCancellationRequested || !Current())
            {
                if (!cancel.IsCancellationRequested)
                    card.Clear();
                return;
            }
            if (!live)
            {
                RevokeSpeechChoice();
                Status("控件已变化或不可用，请重新读取窗口。", true);
            }
            else if (insert(draft))
            {
                Status("已采用候选，草稿可继续编辑。");
            }
        });
    }

    static bool CheckSpeechBinding(SpeechAuthority scope, ContextSpeech.Candidate proposed,
        string draft, string raw, IReadOnlyList<string> alternatives, CancellationToken cancel)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            // 只重新读取同一目标的控件。重新匹配，避免新出现的同名或近音控件夺取绑定。
            var fresh = Desktop.ReadView(scope.View.target, false, cancel, false);
            var ids = scope.Ids.Intersect(SpeechIds(fresh)).ToArray();
            var context = ContextSpeech.Capture(fresh, ids);
            if (!scope.Context.SameControls(context))
                return false;
            var live = context.Assess(raw, alternatives, scope.Preview).Suggestion;
            if (live == null || live.ControlId != proposed.ControlId || live.Name != proposed.Name ||
                live.Operation != proposed.Operation || live.Value != proposed.Value ||
                !context.TryChoose(live, fresh, ids, out string verified) || verified != draft)
                return false;
            var before = Desktop.ResolveSnapshot(scope.View, Desktop.Parse(scope.View, draft));
            var after = Desktop.ResolveSnapshot(fresh, Desktop.Parse(fresh, draft));
            return fresh.items.Count(item => item.rid == after.rid) == 1 && Desktop.SameItem(before, after);
        }
        catch (Exception) { return false; }
    }

    bool ReplaceF8Speech(string initial, int start, string original, string draft)
    {
        if (!ReplaceSpeechText(input, start, original.Length, draft))
            return false;
        if (draft == original && input.Text.IndexOf(original, StringComparison.Ordinal) ==
            input.Text.LastIndexOf(original, StringComparison.Ordinal))
            pendingMainSpeech.Remove(original.Replace("\r\n", "\n"));
        CanRevert(initial, original);
        return true;
    }

    bool ReplaceSpeechText(TextBox editor, int start, int length, string draft)
    {
        if (start < 0 || start + length > editor.Text.Length || editor.Text.Length - length + draft.Length > editor.MaxLength)
        {
            Status("输入过长，请先缩短现有文字。", true);
            return false;
        }
        editor.Select(start, length);
        editor.SelectedText = draft;
        editor.Select(start + draft.Length, 0);
        editor.ScrollToEnd();
        editor.Focus();
        return true;
    }

    void ShowTalkSpeechChoice(SpeechAuthority scope, ContextSpeech.Assessment assessment, string raw,
        IReadOnlyList<string> alternatives, long version, long session)
    {
        if (assessment == null)
            return;
        string initial = phrase.Text;
        ShowSpeechChoice(companion, talkChoice, phrase, scope, assessment, raw, alternatives, version, session,
            () => draftSpeech == raw && phrase.Text == initial, draft =>
            {
                string prefix = initial.Length == 0 || initial.EndsWith("\n", StringComparison.Ordinal) ? "" : Environment.NewLine;
                if (!ReplaceSpeechText(phrase, initial.Length, 0, prefix + draft))
                    return false;
                draftSpeech = "";
                talkDraftNeedsReview = false;
                string adopted = phrase.Text;
                long adoptedVersion = speechChoiceVersion;
                talkChoice.Show(raw, "已填入可编辑草稿。", () => CanShowSpeechChoice(companion, scope, adoptedVersion, session) &&
                    draftSpeech.Length == 0 && phrase.Text == adopted && !phrase.IsReadOnly, _ =>
                {
                    if (ReplaceSpeechText(phrase, initial.Length + prefix.Length, draft.Length, raw))
                    {
                        HoldSpeech(phrase, raw);
                        Status("已还原听写原话。");
                    }
                    return Task.CompletedTask;
                }, adopted: true);
                RefreshCompanion();
                return true;
            });
    }
}
