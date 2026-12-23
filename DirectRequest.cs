using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

sealed partial class PanelUI
{
    // A model may name a literal in the request. Window titles and process lists
    // stay local. Only the bound target is read when starting a task.
    // One unanswered question survives the user's next message in this panel only.
    string clarifying, clarifyQuestion;
    long clarifyUntil;
    ModelOptions clarifyService;
    void RememberQuestion(string words, ModelOptions options, string question)
    {
        clarifying = words != null && words.Length <= 320 && CompanionContext.PlainText(words,options.Key) ? words : null;
        clarifyService = clarifying == null ? null : options;
        clarifyQuestion = clarifying == null ? null : SafeContextExcerpt(question);
        clarifyUntil = stopwatch.ElapsedMilliseconds + 180000;
    }
    string PendingQuestion(ModelOptions p)
    {
        var m = clarifyService;
        if (m != null && stopwatch.ElapsedMilliseconds < clarifyUntil && p.Url == m.Url && p.Key == m.Key &&
            p.UseSystemProxy == m.UseSystemProxy && p.Model == m.Model && p.Responses == m.Responses && p.Mode == m.Mode && p.Directions == m.Directions)
            return clarifying;
        ForgetQuestion();
        return null;
    }
    void ForgetQuestion() { clarifying = clarifyQuestion = null; clarifyService = null; }

    Target automaticTarget;
    bool AutomaticContext => picker.SelectedItem == null || picker.SelectedItem == automaticTarget;
    internal Func<ModelOptions, string, string[], bool, CancellationToken, Task<ListeningIntent>> TextDecision = Planner.DecideText;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int WindowBits(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindow")]
    static extern IntPtr Adjacent(IntPtr hwnd, uint relation);

    internal static bool SameAppWindow(Target a, Target b) => a != null && b != null &&
        a.H == b.H && a.Pid == b.Pid && a.Start == b.Start;

    Target[] Candidates()
    {
        var list = enumerate();
        return list.Where(t => TargetResolver.Eligible(t) && TargetStillAvailable(t))
            .GroupBy(t => t.H).Select(g => g.First()).ToArray();
    }
    // Snapshot focus at the time of the request, not when an HTTP call completes.
    // Ignore utility overlays behind the assistant. Never change the foreground.
    Target FrontApp()
    {
        if (practiceOnly) return Candidates().FirstOrDefault();
        var focus = Native.GetForegroundWindow();
        if (focus == IntPtr.Zero) return null;
        var seen = new HashSet<IntPtr>();
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        int own = self.Id;
        for (var h = focus; h != IntPtr.Zero && seen.Count < 160 && seen.Add(h); h = Adjacent(h, 2))
        {
            if (Native.GetWindowThreadProcessId(h, out int pid) == 0 || pid == own || pid <= 0) continue;
            if ((WindowBits(h, -20) & (0x80 | 0x08000000)) != 0 ||
                h != focus && (WindowBits(h,-20) & 8) != 0 || Native.IsIconic(h) || !Native.IsWindowVisible(h)) continue;
            Target target;
            try { target = ForegroundCandidate(h); } catch { continue; }
            if (TargetResolver.Eligible(target)) return target;
        }
        return null;
    }
    Target SafeFocus()
    {
        try { return FrontApp(); }
        catch { return null; }
    }
    sealed class Resolution
    {
        internal Target Match;
        internal Target[] Choices;
        internal string Message;
        internal string Name;
    }
    Resolution ResolveRequest(string words, string app, Target focus, Target retained)
    {
        var all = Candidates();
        var name = AppRequest.WindowName(words, app);
        // A spoken correction can mention both applications. Never replace
        // the final model-bound literal with an earlier WeChat location.
        bool corrected = AppRequest.Corrected(words);
        string exact = corrected ? "" : TargetResolver.NamedWeChat(words);
        if (exact.Length != 0) name = exact;
        if (!corrected && name.Length == 0) name = TargetResolver.Hint(words, all);
        if (!corrected && string.IsNullOrEmpty(name)) name = TargetResolver.NamedLocation(words);
        if (!string.IsNullOrEmpty(name))
        {
            if (!TargetResolver.Mentioned(words, name))
                return new Resolution { Message = UiText.Text("请再说一次应用或文档名。") };
            var named = AppRequest.BrowserName(name) ? all.Where(AppRequest.IsBrowser).ToArray() : TargetResolver.Match(all, name);
            TraceBook.Mark(TraceEvent.TargetName, named.Length);
            if (named.Length == 1) return new Resolution { Match = named[0], Name = name };
            if (named.Length == 0)
            {
                TraceBook.Mark(TraceEvent.TargetMissing);
                return new Resolution { Name = name, Message = UiText.Format("没找到「{0}」。打开或还原它后再试。", name) };
            }
            TraceBook.Mark(TraceEvent.TargetAmbiguous, named.Length);
            var active = named.FirstOrDefault(t => SameAppWindow(t, focus));
            if (active != null) return new Resolution { Match = active, Name = name };
            return new Resolution { Choices = named, Message = UiText.Format("有多个「{0}」。说出文档名，或点一下要操作的应用。", name) };
        }
        TraceBook.Mark(TraceEvent.TargetFocus);
        var preferred = retained ?? focus;
        if (preferred != null)
        {
            var match = all.FirstOrDefault(t => SameAppWindow(t, preferred));
            if (match != null) return new Resolution { Match = match };
            return new Resolution { Message = UiText.Text("刚才的应用已关闭或最小化。请还原它，或直接说出另一个应用名。") };
        }
        if (all.Length == 1) return new Resolution { Match = all[0] };
        return new Resolution { Choices = all, Message = UiText.Text(all.Length == 0 ?
            "没有可用的应用。打开要操作的应用后再试。" : "想在哪个应用里做？说出名字，或点一下应用。") };
    }
    void BindAutomatic(Target target)
    {
        if (target == null || !TargetStillAvailable(target)) throw new InvalidOperationException("这个应用已经不可用。");
        if (SameAppWindow(picker.SelectedItem as Target, target))
        {
            automaticTarget = (Target)picker.SelectedItem;
            return;
        }
        ++listVersion;
        ClearFollowup();
        automaticTarget = target;
        picker.ItemsSource = new[] { target };
        picker.SelectedItem = target;
        Visible("Prompt", false);
    }
    Func<string, bool> chooseByName;
    // A clarification narrows the original request to one matching local window.
    static int ChoiceIndex(Target[] choices, string raw)
    {
        string name = (raw ?? "").Trim().TrimEnd('。','！','!','.','，',',').Trim();
        if (name.Length == 0 || name.Length > 255) return -1;
        string digit = name;
        if (digit.StartsWith("第", StringComparison.Ordinal)) digit = digit.Substring(1);
        if (digit.EndsWith("个",StringComparison.Ordinal)) digit = digit.Substring(0,digit.Length-1);
        int order = digit.Length == 1 ? "零一二三四五六七八九十".IndexOf(digit[0]) : 0;
        if (order < 1 && !int.TryParse(digit, out order)) order = 0;
        if (order > 0 && order <= choices.Length) return order-1;
        var matches = TargetResolver.Match(choices,name);
        return matches.Length == 1 ? Array.IndexOf(choices,matches[0]) : -1;
    }
    void OfferAlternatives(Resolution result, Action<Target> resume)
    {
        if (result.Choices == null || result.Choices.Length < 2)
        {
            Answer("需要确认应用", result.Message, false, activity: Pulse.Stage.Waiting);
            return;
        }
        if (!practiceOnly && W.WindowState == WindowState.Minimized) RevealPanel();
        var answer = new TextBox { Height = 40, MaxLength = 255, Padding = new Thickness(10,4,10,4),
            Margin = new Thickness(0,6,0,12), ToolTip = UiText.Text("输入文档名或序号") };
        System.Windows.Automation.AutomationProperties.SetName(answer,UiText.Text("输入文档名或序号"));
        System.Windows.Automation.AutomationProperties.SetAutomationId(answer,"ChooseByName");
        void ApplyName()
        {
            if (chooseByName?.Invoke(answer.Text) == true) return;
            answer.SelectAll();
            answer.Focus();
        }
        BeginSheet("在哪个应用里做？", "继续", ApplyName, () => chooseByName = null);
        Line(room == null ? "输入名称或序号，也可以直接点选。" : "说出名称或序号，例如“第二个”。");
        Body.Children.Add(answer);
        long sheetId = sheetGeneration;
        chooseByName = words =>
        {
            if (!InSheet || sheetGeneration != sheetId) return false;
            int index = ChoiceIndex(result.Choices, words);
            if (index < 0) { T("SheetTitle").Text = UiText.Text("请再确认名称或序号"); return false; }
            var selected = result.Choices[index];
            Dismiss();
            if (!TargetStillAvailable(selected)) { Status("应用已关闭或最小化。",true); return false; }
            resume(selected);
            return true;
        };
        answer.KeyDown += (s,e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; ApplyName(); } };
        answer.Focus();
        int i = 0;
        foreach (var candidate in result.Choices)
        {
            var target = candidate;
            var row = LinkRow((i+1) + "    " + target.ToString(), null, () =>
            {
                if (!TargetStillAvailable(target)) { Status("应用已关闭或最小化。",true); return; }
                resume(target);
            }, "UseApp" + (++i));
            row.ToolTip = target.ToString();
        }
    }

    // A permission echo does not contain a step or a control. Only the
    // original request goes to the window planner, which still has to ground it.
    static ListeningIntent DirectIntent(ListeningIntent intent, string words)
    {
        if (intent?.Kind != "ask" || !Planner.PermissionEcho(words, intent.Text)) return intent;
        TraceBook.Mark(TraceEvent.Reconsider);
        return new ListeningIntent("act");
    }
    // A chat reply needs only text. Local focus identity is never sent to the router.
    async Task DirectRequest(TextBox from, bool read = false, bool? preview = null, bool pointOnly = false, bool observe = false)
    {
        if (!ConsumerMode || InSheet || working || voiceCancel != null || room != null || closingPanel) return;
        var text = from.Text.Trim();
        if (!read && Emergency(text) != "")
        {
            CancelWindowTasks();
            Stop("已停止。");
            from.Clear();
            Answer("已停止", "当前没有继续执行的操作。", false, paused: true);
            return;
        }
        if (!read && prefs.ContainsSavedKey(text))
        {
            Status("要求中含有已配置的密钥，请删去后再发送。", true);
            return;
        }
        if (!read && !ModelReady)
        {
            if (!practiceOnly && companion?.IsVisible == true) RevealPanel();
            OpenModelSetup();
            return;
        }
        if (!read && text.Length == 0) { from.Focus(); return; }
        if (!read && !CanSubmitSpeech(from)) return;
        var model = prefs.Options();
        bool main = from == input;
        var selected = picker.SelectedItem as Target;
        var focus = SafeFocus();
        var route = TurnRoute;
        var id = ++revision;
        using var cancel = current = new CancellationTokenSource();
        var token = cancel.Token;
        bool Valid() => id == revision && !token.IsCancellationRequested && !closingPanel && !InSheet &&
            selected == picker.SelectedItem && from.Text.Trim() == text && route == TurnRoute &&
            (main || companion?.IsVisible == true);
        bool guided = pointOnly || Guided;
        bool continued = followArmed && Fits(priorTurn);
        bool reference = FollowPoint.Parse(text) != FollowPoint.Request.None && Fits(pointerTurn);
        var question = read ? null : PendingQuestion(model);
        var questionText = question == null ? null : clarifyQuestion;
        var history = question != null ? (questionText == null ? new[] { question } :
            new[] { question, "Assistant asked: " + questionText }) :
            continued ? PriorWindowContext(priorTurn) : Array.Empty<string>();
        HideResult();
        routingText = true;
        Busy(true);
        B("Stop").Content = UiText.Text("停止任务");
        Status(read ? "正在定位应用" : "等待模型理解要求");
        ListeningIntent intent = null;
        Resolution result = null;
        AppReceipt application = null;
        try
        {
            intent = read || preview == true || reference ? new ListeningIntent("act") :
                await TextDecision(model, text, history, false, token);
            if (!Valid()) return;
            intent = DirectIntent(intent, text);
            if (!read && !guided && !observe && preview != true && !reference && !continued &&
                intent.Kind == "act" && SubmitGroup(text, focus, accepted: () =>
                {
                    if (from.Text.Trim() == text) from.Clear();
                    ClearFollowup();
                    ForgetQuestion();
                })) return;
            if (intent.Kind == "act" || intent.Kind == "guide" || intent.Kind == "follow")
            {
                bool viewOnly = read || guided || intent.Kind == "guide" || preview == true || observe;
                if (!read && !reference)
                {
                    void Changed(object sender, System.Windows.Controls.TextChangedEventArgs args)
                    {
                        if (from.Text.Trim() != text) cancel.Cancel();
                    }
                    from.TextChanged += Changed;
                    try
                    {
                        application = await ApplicationAction(text, intent.App, viewOnly, s => Status(s), Valid, token);
                        if (!Valid()) return;
                    }
                    finally { from.TextChanged -= Changed; }
                }
                if (application == null)
                {
                    var keep = !read && (reference || continued || intent.Kind == "follow") ? selected : null;
                    result = await Task.Run(() => ResolveRequest(read ? "" : text, intent.App, focus, keep), token);
                    if (!viewOnly && !reference && Valid())
                        await RestoreNamedWindow(result, text, Valid, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (Valid())
            {
                var message = ex is InvalidOperationException && !string.IsNullOrWhiteSpace(ex.Message) ?
                    ex.Message : "请检查模型连接或稍后再试。";
                Answer("这次没能理解要求", message, false, true, true);
                Status(message, true);
            }
            return;
        }
        finally
        {
            if (current == cancel)
            {
                routingText = false;
                current = null;
                Busy(false);
            }
        }
        if (!Valid()) return;
        ForgetQuestion();
        if (application != null)
        {
            ClearFollowup();
            if (application.Sent && from.Text.Trim() == text) from.Clear();
            Status(application.Title);
            Answer(application.Title, application.Text, false, !application.Sent);
            return;
        }
        if (intent.Kind == "answer" || intent.Kind == "ask")
        {
            if (intent.Kind == "ask") RememberQuestion(text,model,intent.Text);
            if (from.Text.Trim() == text) from.Clear();
            Answer(intent.Kind == "ask" ? "再确认一下" : "回复", intent.Text, false, content: true,
                activity: intent.Kind == "ask" ? Pulse.Stage.Waiting : Pulse.Stage.Reply);
            if (W.IsActive) from.Focus();
            return;
        }
        if (intent.Kind == "feature")
        {
            if (from.Text.Trim() == text && intent.Text != "save") from.Clear();
            await OpenFeature(intent.Text);
            return;
        }
        if (intent.Kind == "stop" || intent.Kind == "end" || intent.Kind == "mute")
        {
            Stop("已停止。");
            Answer("已停止", "当前没有继续执行的操作。", false, paused: true);
            return;
        }
        if (result == null) { Answer("请再说一次", "没有开始任务。", false, true); return; }
        async Task Start(Target app)
        {
            if (!Valid() || working || !TargetStillAvailable(app)) return;
            try { BindAutomatic(app); }
            catch (InvalidOperationException ex) { Status(ex.Message, true); return; }
            if (observe) { await Watch(true); return; }
            if (intent.Kind == "follow" && question == null && Fits(priorTurn)) ArmFollowup();
            bool guide = guided || intent.Kind == "guide";
            await Local(read, false, main ? null : text, guide ? true : (bool?)null,
                overrideEditor: main ? null : from, previewOnly: preview, routed: true, startVisual: intent.NeedsImage,
                clarification: intent.Kind == "follow" && question != null ? string.Join("\n", history) : null);
            if (!main && !statusProblem && from.Text.Trim() == text && hasAnswer) from.Clear();
        }
        if (result.Match == null)
        {
            OfferAlternatives(result, candidate => _ = Start(candidate));
            return;
        }
        await Start(result.Match);
    }

    static string LocalFeatureCommand(string text, bool modelReady)
    {
        string words = text.Trim().TrimEnd('。', '！', '.', '!').TrimEnd().ToLowerInvariant();
        return words switch
        {
            "打开 rceasycontrol 设置" or "打开rceasycontrol设置" => "settings",
            "查看 rceasycontrol 日志" or "查看rceasycontrol日志" => "logs",
            "打开设置" or "设置" when !modelReady => "settings",
            "查看详细日志" or "详细日志" when !modelReady => "logs",
            "软件更新" or "打开软件更新" when !modelReady => "update",
            "连接模型" or "切换模型" when !modelReady => "model",
            _ => null
        };
    }

    async Task OpenFeature(string feature)
    {
        if (working || InSheet || closingPanel) return;
        if (feature == "clear")
        {
            ClearMarks();
            if (room != null) RoomMessage(room, "已清除指引", room.Muted ? "可以继续打字。" : "可以继续说。");
            else TaskNotice("已清除指引", false);
            return;
        }
        if (feature == "tasks") { if (!practiceOnly) RevealPanel(); OpenTaskList(true); return; }
        if (room != null)
        {
            var oldRoom = room;
            EndRoom();
            await oldRoom.Releasing;
            if (room != null || closingPanel || InSheet || working) return;
        }
        if (!practiceOnly) RevealPanel();
        switch (feature)
        {
            case "settings": OpenOptions(); break;
            case "model": OpenModelSetup(); break;
            case "proxy": OpenProxyChoices(); break;
            case "voice": OpenVoiceChoices(); break;
            case "preferences": OpenControlChoices(); break;
            case "replies": OpenOutputChoices(); break;
            case "update": OpenUpdates(); break;
            case "connect": ConnectionPanel(); break;
            case "practice": await Local(false,true); break;
            case "library": Library(); break;
            case "save": SaveRecipe(); break;
            case "tools": SetBar(true); break;
            case "compact": SetCompact(!compact); break;
            case "companion": ToggleCompanion(); break;
            case "lesson": OpenLesson(); break;
            case "inspect": await Local(true,false); break;
            case "watch": await Watch(); break;
            case "preview": TaskOptions(); break;
            case "permissions": OpenOptions(); break;
            case "find": QuickFind(); break;
            case "diagnostics": Diagnostics(); break;
            case "logs": OpenLogPanel(); break;
        }
    }
}
