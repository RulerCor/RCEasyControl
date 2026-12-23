using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

// One instance belongs to one companion. The dispatcher owns all mutable state.
sealed class CompanionContext
{
    const int LifetimeMs = 180000, MaxTurns = 3, MaxSavedLength = 320, MaxTaskLength = 8000;
    const string ReferenceLabel = "过往用户要求（仅供参考）\n";
    const string Followup = "本轮要求决定要做什么。过往要求只用于理解指代和修改。先核对当前状态，已完成或结果不明的动作不要重做。本轮没有明确要求的操作，请先询问。\n\n本轮要求\n";
    static readonly Regex SensitiveMarkers = new Regex(
        @"@|bearer|sk-|(?:key|password|passwd|secret|token|密钥|密码)[""']?[ \t]*[:=：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    readonly List<string> requests = new List<string>(MaxTurns);
    Target target;
    IntPtr handle;
    int process, permissions;
    long start, expires;
    ModelOptions model;
    public Turn Pending
    {
        get; private set;
    }
    public bool HasHistory => requests.Count != 0;
    public bool IsBound => model != null;
    public bool Armed
    {
        get; private set;
    }
    public string Preview => Armed ? string.Join("\n\n", requests.Select((text, index) => "第 " + (index + 1) + " 条\n" + text)) : "";

    public sealed class Turn
    {
        public readonly ModelOptions Model;
        public readonly string Text, TaskText, ReviewText, SaveText;
        public readonly IReadOnlyList<string> Prior;
        public readonly int UntilExpiry;

        internal Turn(ModelOptions model, string text, string saveText, string[] prior, int untilExpiry)
        {
            Model = model;
            Text = text;
            SaveText = saveText;
            Prior = Array.AsReadOnly(prior);
            UntilExpiry = untilExpiry;
            TaskText = prior.Length == 0 ? text : Followup + text;
            ReviewText = "\n\n本轮任务文字\n" + TaskText + (prior.Length == 0
                ? "\n\n发送前会过滤可识别的敏感字段。"
                : "\n\n随本轮发送的过往要求\n\n" + string.Join("\n\n", prior));
        }
    }

    public bool Matches(Target selected, ModelOptions options, int allowed, long now) =>
        model != null && options != null && target == selected && selected.H == handle && selected.Pid == process &&
        selected.Start == start && allowed == permissions && (expires == 0 || now < expires) &&
        model.Url?.Trim() == options.Url?.Trim() && model.Model?.Trim() == options.Model?.Trim() &&
        model.UseSystemProxy == options.UseSystemProxy && model.Mode == options.Mode && model.Responses == options.Responses && model.Key == options.Key && model.Directions == options.Directions;

    public void Toggle()
    {
        if (Pending == null && HasHistory)
            Armed = !Armed;
    }

    public void Clear()
    {
        requests.Clear();
        Armed = false;
        Pending = null;
        model = null;
        target = null;
        expires = 0;
    }

    public Turn Begin(Target selected, ModelOptions options, int allowed, string text, bool enteredByUser, long now)
    {
        bool carry = Armed;
        if (Pending != null || selected == null || options == null || string.IsNullOrWhiteSpace(text) || text.Length > MaxTaskLength)
            return null;
        if (carry && (!Matches(selected, options, allowed, now) || !enteredByUser || requests.Contains(text) ||
            text.Length + Followup.Length > MaxTaskLength || !PlainText(Followup + text, options.Key)))
            return null;

        if (!carry)
        {
            Clear();
            target = selected;
            handle = selected.H;
            process = selected.Pid;
            start = selected.Start;
            model = options;
            permissions = allowed;
        }
        string save = enteredByUser && text.Length <= MaxSavedLength && PlainText(ReferenceLabel + text, options.Key) ? text : null;
        var prior = requests.Select(value => ReferenceLabel + value).ToArray();
        Armed = false;
        return Pending = new Turn(options, text, save, prior, carry ? (int)(expires - now) : 0);
    }

    public void Complete(Turn turn, bool success, long now)
    {
        if (Pending != turn)
            return;
        if (!success || turn.SaveText == null || expires != 0 && now >= expires)
        {
            Clear();
            return;
        }
        Pending = null;
        if (expires == 0)
            expires = now + LifetimeMs;
        if (requests.Count == MaxTurns)
            requests.RemoveAt(0);
        requests.Add(turn.SaveText);
    }

    // Keep only text that can pass through the planner's existing redaction unchanged.
    // A missed eligibility check must never relax that redaction at transport time.
    internal static bool PlainText(string value, string key)
    {
        if ((!string.IsNullOrEmpty(key) && value.Contains(key)) || SensitiveMarkers.IsMatch(value))
            return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsSurrogate(c) && !char.IsSurrogatePair(value, i))
                return false;
            if (CharUnicodeInfo.GetUnicodeCategory(value, i) == UnicodeCategory.Format)
                return false;
            if (char.IsHighSurrogate(c))
                i++;
            else if (char.IsControl(c) && c != '\t' && c != '\r' && c != '\n')
                return false;
        }
        return true;
    }
}

sealed partial class PanelUI
{
    readonly CompanionContext companionContext = new CompanionContext();
    DispatcherTimer companionContextWatch;
    Button continueTalk;
    TextBox previousTalk;
    bool phraseFromDraft;

    int TalkPermissions => (Is("Picture") ? 1 : 0) | (Is("Ocr") ? 2 : 0) | (Is("Points") ? 4 : 0);
    bool TalkModel => R("Model").IsChecked == true && liveCancel == null && !liveAuthorizing;
    bool CanChooseContinuation => TalkModel && companion?.IsVisible == true && !working && !InSheet && !selecting &&
        flow == null && voiceCancel == null && draftSpeech.Length == 0;

    void BuildCompanionContext(StackPanel body, Func<string, string, Action, Button> button)
    {
        continueTalk = button("ContinueTalk", "继续上次", () =>
        {
            if (!CanChooseContinuation || !CheckCompanionContext())
                return;
            companionContext.Toggle();
            RefreshCompanion();
            if (companionContext.Armed && !practiceOnly)
                phrase.Focus();
        });
        continueTalk.HorizontalAlignment = HorizontalAlignment.Left;
        continueTalk.Visibility = Visibility.Collapsed;
        continueTalk.ToolTip = UiText.Text("查看要沿用的要求，再填写这次新增或修改的内容。");
        body.Children.Add(continueTalk);
        previousTalk = new TextBox
        {
            Name = "PreviousTalk",
            IsReadOnly = true,
            IsUndoEnabled = false,
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 105,
            Padding = new Thickness(10),
            Margin = new Thickness(2, 0, 2, 6)
        };
        AutomationPropertiesShim(previousTalk, "本轮沿用的过往要求");
        body.Children.Add(previousTalk);
        phraseFromDraft = false;
        phrase.TextChanged += (s, e) =>
        {
            if (draftSpeech.Length > 0 && phrase.Text.Length > 0)
                phraseFromDraft = true;
        };
        phrase.PreviewTextInput += (s, e) =>
        {
            if (!phraseFromDraft || phrase.Text.Length != 0 || draftSpeech.Length != 0)
                return;
            // Clearing the editor alone still allows Undo to recover non-typed text.
            phrase.IsUndoEnabled = false;
            phrase.IsUndoEnabled = true;
            phraseFromDraft = false;
        };
        DataObject.AddPastingHandler(phrase, (s, e) => phraseFromDraft = true);
        phrase.AddHandler(DragDrop.PreviewDropEvent, new DragEventHandler((s, e) => phraseFromDraft = true), true);
        companion.IsVisibleChanged += (s, e) => { if (!(bool)e.NewValue) ClearCompanionContext(); };
    }

    void ClearCompanionContext()
    {
        bool cancel = companionContext.Pending != null;
        companionContext.Clear();
        companionContextWatch?.Stop();
        previousTalk?.Clear();
        if (continueTalk != null)
            continueTalk.Visibility = previousTalk.Visibility = Visibility.Collapsed;
        if (cancel)
            current?.Cancel();
    }

    bool InCompanionScope() => TalkModel && companion?.IsVisible == true &&
        companionContext.Matches(picker.SelectedItem as Target, prefs.Options(), TalkPermissions, stopwatch.ElapsedMilliseconds);

    bool CheckCompanionContext()
    {
        if (!companionContext.IsBound)
            return false;
        if (InCompanionScope() && TargetStillAvailable(picker.SelectedItem as Target))
            return true;
        ClearCompanionContext();
        RefreshCompanion();
        return false;
    }

    static bool TargetStillAvailable(Target target)
    {
        try
        {
            target.Check();
            return true;
        }
        catch { return false; }
    }

    void RefreshCompanionContext()
    {
        if (continueTalk == null)
            return;
        if (companionContext.IsBound && !InCompanionScope())
            ClearCompanionContext();
        bool canContinue = CanChooseContinuation && companionContext.HasHistory;
        continueTalk.Visibility = canContinue ? Visibility.Visible : Visibility.Collapsed;
        continueTalk.Content = companionContext.Armed ? UiText.Text("取消沿用") : UiText.Text("继续上次");
        bool show = canContinue && companionContext.Armed;
        previousTalk.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        string preview = show ? companionContext.Preview : "";
        if (previousTalk.Text != preview)
            previousTalk.Text = preview;
        if (show)
            talkPlaceholder.Text = UiText.Text("填写本轮新增或修改的要求。");
        talkStop.IsEnabled |= companionContext.HasHistory;
    }

    CompanionContext.Turn BeginCompanionTurn(Target target, string text)
    {
        if (!TargetStillAvailable(target) || companionContext.Armed && !CheckCompanionContext())
        {
            ClearCompanionContext();
            Status("窗口或会话已改变，请核对后重新提交。", true);
            return null;
        }
        var turn = companionContext.Begin(target, prefs.Options(), TalkPermissions, text, !phraseFromDraft, stopwatch.ElapsedMilliseconds);
        if (turn == null)
        {
            Status("续接需要一条新输入的要求。请缩短文字并移除敏感字段，或取消沿用后单独提交。", true);
            return null;
        }
        if (companionContextWatch == null)
        {
            companionContextWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            companionContextWatch.Tick += (s, e) => CheckCompanionContext();
        }
        companionContextWatch.Start();
        return turn;
    }

    void CompleteCompanionTurn(CompanionContext.Turn turn, bool success)
    {
        if (companionContext.Pending != turn)
            return;
        success = success && InCompanionScope() && TargetStillAvailable(picker.SelectedItem as Target);
        companionContext.Complete(turn, success, stopwatch.ElapsedMilliseconds);
        if (!companionContext.IsBound)
            companionContextWatch.Stop();
        if (success && phrase.Text.Trim() == turn.Text)
            phrase.Clear();
    }
}
