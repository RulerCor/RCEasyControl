using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

sealed partial class PanelUI
{
    sealed class TaskRow
    {
        internal Border Root;
        internal Button Toggle, End;
        internal TextBlock Label, Caption, Icon;
        internal StackPanel Detail, Choices;
        internal TextBox Text;
        internal bool Expanded;
        internal string Status;
    }
    readonly Dictionary<WindowTask,TaskRow> taskRows = new Dictionary<WindowTask,TaskRow>();
    ResidentBar groupBar;
    TextBox nextInput;
    bool composingNext;

    void InstallTaskArea()
    {
        if (!ConsumerMode) return;
        nextInput = Get<TextBox>("NextInput");
        Click("SendNext", SendNext);
        Click("OpenTasks", () => OpenTaskList(false));
        Click("StopEvery", StopEverythingHere);
        Click("HideFinished", () =>
        {
            foreach (var job in windowTasks.Where(x => x.Done).ToArray()) RemoveTaskRow(job);
            multiOpen = MoreWork;
            RefreshTaskArea();
            FocusTaskInput();
        });
        nextInput.TextChanged += (s,e) =>
        {
            Visible("NextHint",nextInput.Text.Length == 0);
            B("SendNext").IsEnabled = !string.IsNullOrWhiteSpace(nextInput.Text);
            TaskNotice("");
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(nextInput,(s,e) => composingNext = true);
        TextCompositionManager.AddPreviewTextInputHandler(nextInput,(s,e) =>
        {
            composingNext = false;
            if (!working) ReturnNextDraft();
        });
        nextInput.LostKeyboardFocus += (s,e) =>
        {
            composingNext = false;
            if (!working) ReturnNextDraft();
        };
        nextInput.PreviewKeyDown += (s,e) =>
        {
            if (e.Key != Key.Enter || composingNext || isComposing || InSheet ||
                Keyboard.Modifiers != ModifierKeys.None && Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            if (!e.IsRepeat) SendNext();
        };
        W.Closed += (s,e) =>
        {
            CancelWindowTasks();
            groupBar?.Dispose();
            groupBar = null;
            windowTasks.Clear();
            taskRows.Clear();
        };
    }
    void StopEverythingHere()
    {
        if (room != null) RoomCommand(room,"stop");
        else
        {
            CancelWindowTasks();
            if (working) Stop("已停止后续操作。已发出的动作无法撤回。");
        }
        TaskNotice("已停止后续操作。已发出的动作无法撤回。");
    }
    int noticeGeneration;
    async void TaskNotice(string message, bool problem = true)
    {
        if (!ConsumerMode || closingPanel) return;
        int generation = ++noticeGeneration;
        T("QueueNotice").SetResourceReference(TextBlock.ForegroundProperty,problem ? "Error" : "Link");
        T("QueueNotice").Text = message;
        Visible("QueueNotice", !string.IsNullOrEmpty(message));
        if (problem || string.IsNullOrEmpty(message)) return;
        await Task.Delay(4000);
        if (!closingPanel && noticeGeneration == generation) Visible("QueueNotice",false);
    }
    void FocusTaskInput()
    {
        if (InSheet || closingPanel || !ConsumerMode) return;
        TextBox target = CanAddWhileRunning ? nextInput : input;
        if (target.IsEnabled && W.IsActive) target.Focus();
    }
    void OpenTaskList(bool fromShortcut)
    {
        if (InSheet || !ConsumerMode || voiceCancel != null || closingPanel) return;
        SetBar(false);
        multiOpen = fromShortcut || !multiOpen || !windowTasks.Any();
        RefreshTaskArea();
        if (fromShortcut && !working && !string.IsNullOrEmpty(input.Text)) input.SelectAll();
        FocusTaskInput();
    }
    void SendNext()
    {
        if (closingPanel || !CanAddWhileRunning || InSheet || composingNext) return;
        string text = nextInput.Text.Trim();
        if (text.Length == 0) return;
        if (!string.IsNullOrEmpty(Emergency(text)))
        {
            nextInput.Clear();
            StopEverythingHere();
            return;
        }
        if (prefs.ContainsSavedKey(text)) { TaskNotice("请移除要求中的密钥。"); return; }
        if (QueueWindowTasks(new[] { text }, SafeFocus(), room))
        {
            nextInput.Clear();
            FocusTaskInput();
        }
    }
    void ReturnNextDraft()
    {
        // The router can hand off to the window runner within one dispatcher turn.
        // Keep the user's unsubmitted next command intact across that handoff.
        if (nextInput == null || closingPanel || working) return;
        W.Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() =>
        {
            if (closingPanel || working || composingNext || InSheet) return;
            if (nextInput.Text.Length > 0)
            {
                var start = nextInput.SelectionStart;
                var length = nextInput.SelectionLength;
                input.Text = nextInput.Text;
                input.Select(start,length);
                nextInput.Clear();
            }
            Visible("NextEditor",false);
        }));
    }
    static string ActiveTaskCount(int count) =>
        UiText.Choose(count + (count == 1 ? " active task" : " active tasks"), count + " 项任务进行中");

    void RefreshTaskArea()
    {
        if (!ConsumerMode || nextInput == null || initializing || closingPanel) return;
        bool any = windowTasks.Count > 0;
        int count = RunningCount;
        bool activeList = multiOpen && (any || !working);
        Visible("OpenTasks",any);
        B("OpenTasks").Content = UiText.Text("任务") + (MoreWork ? "  " + count : "");
        B("OpenTasks").ToolTip = UiText.Text(activeList ? "收起任务" : "查看任务");
        Visible("WorkTray",activeList);
        Visible("ComposerTitle", !activeList && !working && !hasAnswer && !statusProblem && voiceCancel == null && room == null);
        Visible("WorkEmpty",!any);
        T("WorkCount").Text = count == 0 ? UiText.Text(any ? "最近任务" : "并行任务") :
            ActiveTaskCount(count);
        Visible("StopEvery",count > 1);
        Visible("HideFinished",windowTasks.Any(x => x.Done));
        Visible("NextEditor",CanAddWhileRunning || composingNext);
        if (!CanAddWhileRunning && !working) ReturnNextDraft();
        bool another = CanAddWhileRunning || composingNext;
        Visible("Options",!another);
        Visible("Editor",!another);
        Visible("RunArea",!another);
        Visible("More",!another && !working && voiceCancel == null && room == null);
        Visible("SelectionStrip",!working && voiceCancel == null && room == null);
        Visible("Composer", !working || another || voiceCancel != null);
        ShowActivity();
        if (!MoreWork || room != null || taskBar != null)
        {
            try { groupBar?.Dispose(); } catch { }
            groupBar = null;
            if (!working && room == null) indicatorSlot = -1;
        }
        else ShowParallelActivity(windowTasks.LastOrDefault(x => x.Running));
    }
    void ShowParallelActivity(WindowTask job)
    {
        if (closingPanel || job == null || job.Done) return;
        string state = UiText.Text(job.State);
        string text = string.IsNullOrEmpty(job.Application) ? state : job.Application + "  " + state;
        if (room != null)
        {
            if (room == job.Conversation && !room.Holding && !room.NewSpeech && room.Deciding == null && !InSheet)
                RoomMessage(room, ActiveTaskCount(RunningCount),text);
            return;
        }
        if (!W.IsLoaded || prefs.HideBubbles || practiceOnly) return;
        try
        {
            if (taskBar == null && groupBar == null)
            {
                groupBar = new ResidentBar(W, () => { }, StopEverythingHere, () =>
                {
                    if (InSheet) RevealReview();
                    else { RevealPanel(); multiOpen = true; RefreshTaskArea(); }
                }, value => false, taskOnly:true, slot: ReserveIndicator());
                groupBar.Show("RCEasyControl",!motion);
            }
            var bar = taskBar ?? groupBar;
            bar?.Update(ActiveTaskCount(RunningCount),prefs.PrivateBubbles ? UiText.Text("打开主面板查看进度") : text,false,true,false);
        }
        catch { groupBar?.Dispose(); groupBar = null; }
    }

    void AddTaskRow(WindowTask job)
    {
        var row = new TaskRow();
        taskRows.Add(job,row);
        var line = new DockPanel();
        row.End = new Button { Content = UiText.Text("停止"), MinWidth = 62, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5,0,0,0), Style = (Style)W.FindResource("Ghost") };
        row.End.Click += (s,e) =>
        {
            if (job.Done) { RemoveTaskRow(job); RefreshTaskArea(); }
            else CancelTask(job);
        };
        AutomationProperties.SetAutomationId(row.End, "TaskStop" + job.Id);
        DockPanel.SetDock(row.End, Dock.Right);
        line.Children.Add(row.End);
        var description = new DockPanel();
        row.Icon = new TextBlock { Width = 32, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            VerticalAlignment = VerticalAlignment.Center, FontSize = 19, Margin = new Thickness(0,0,3,0) };
        DockPanel.SetDock(row.Icon,Dock.Left);
        description.Children.Add(row.Icon);
        var info = new StackPanel();
        row.Label = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis };
        row.Caption = new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap, MaxHeight = 50,
            Margin = new Thickness(0,3,0,0), TextTrimming = TextTrimming.CharacterEllipsis };
        info.Children.Add(row.Label);
        info.Children.Add(row.Caption);
        description.Children.Add(info);
        row.Toggle = new Button { Content = description, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10,7,10,7), Background = Brushes.Transparent, Style = (Style)W.FindResource("RowButton") };
        row.Toggle.Click += (s,e) =>
        {
            row.Expanded = !row.Expanded;
            UpdateTaskRow(job);
            if (row.Expanded) Settle(row.Detail,-3,130);
        };
        AutomationProperties.SetAutomationId(row.Toggle, "TaskDetails" + job.Id);
        line.Children.Add(row.Toggle);
        row.Detail = new StackPanel { Margin = new Thickness(46,3,8,7), Visibility = Visibility.Collapsed };
        row.Text = new TextBox { TextWrapping = TextWrapping.Wrap, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            IsReadOnly = true, MaxHeight = 148, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0,2,2,2), FontSize = 15 };
        AutomationProperties.SetName(row.Text,UiText.Text("任务内容和结果"));
        row.Detail.Children.Add(row.Text);
        row.Choices = new StackPanel { Margin = new Thickness(28,0,2,0) };
        var stack = new StackPanel();
        stack.Children.Add(line);
        stack.Children.Add(row.Choices);
        stack.Children.Add(row.Detail);
        row.Root = new Border { BorderThickness = new Thickness(0,0,0,1), Child = stack, Padding = new Thickness(0,4,0,5) };
        row.Root.SetResourceReference(Border.BackgroundProperty, "Paper");
        row.Root.SetResourceReference(Border.BorderBrushProperty, "Divider");
        Get<StackPanel>("WorkList").Children.Add(row.Root);
        UpdateTaskRow(job);
        Settle(row.Root,5,165);
    }
    void UpdateTaskRow(WindowTask job)
    {
        if (closingPanel || !taskRows.TryGetValue(job,out var row)) return;
        string label = !string.IsNullOrEmpty(job.Target?.Title) ? job.Target.Title :
            !string.IsNullOrWhiteSpace(job.Application) ? job.Application : UiText.Choose("Task ", "任务 ") + job.Id;
        bool pending = !job.Done && job.Cancellation.IsCancellationRequested;
        row.Icon.Text = job.Done ? job.Problem ? "\uE7BA" : job.State == "已停止" ? "\uE71A" : "\uE73E" :
            job.Choices != null ? "\uE897" : job.Background ? "\uE8A0" : "\uE7C3";
        row.Icon.SetResourceReference(TextBlock.ForegroundProperty, job.Problem ? "Error" : job.Done ? "Ink" : "Link");
        row.Label.Text = label;
        string status = job.State + (job.Done && !string.IsNullOrEmpty(job.Result) ? "  " + job.Result : "");
        if (row.Status != status)
        {
            row.Status = status;
            row.Caption.Text = UiText.Text(job.State) + (job.Done && !string.IsNullOrEmpty(job.Result) ? "  " + job.Result : "");
            Settle(row.Caption, 2, 130);
        }
        row.Caption.SetResourceReference(TextBlock.ForegroundProperty, job.Problem ? "Error" : "Secondary");
        row.End.Content = UiText.Text(job.Done ? "移除" : "停止");
        row.End.IsEnabled = !pending;
        row.End.SetResourceReference(Control.ForegroundProperty, job.Done ? "Link" : "Error");
        AutomationProperties.SetName(row.End, UiText.Choose(job.Done ? "Remove " : "Stop ", job.Done ? "移除 " : "停止 ") + label);
        AutomationProperties.SetName(row.Toggle,label + UiText.Choose(", ", "，") + status +
            UiText.Choose(row.Expanded ? ", collapse" : ", expand", row.Expanded ? "，收起" : "，展开"));
        row.Detail.Visibility = row.Expanded ? Visibility.Visible : Visibility.Collapsed;
        if (row.Expanded)
        {
            string body = label + "\n" + job.Words + (job.Done ? "\n\n" + job.Result : "");
            if (row.Text.Text != body) row.Text.Text = body;
        }
        if (job.Choices == null || pending) row.Choices.Children.Clear();
        else if (row.Choices.Children.Count == 0)
            foreach (var candidate in job.Choices)
            {
                var select = new Button { Content = new TextBlock { Text = candidate.ToString(), TextWrapping = TextWrapping.Wrap },
                    HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,3,0,3) };
                select.Click += (s,e) =>
                {
                    if (CanContinue(job) && job.Selection?.TrySetResult(candidate) == true) row.Choices.Children.Clear();
                };
                row.Choices.Children.Add(select);
            }
    }
    void RemoveTaskRow(WindowTask job)
    {
        if (!job.Done) return;
        if (taskRows.TryGetValue(job,out var row)) Get<StackPanel>("WorkList").Children.Remove(row.Root);
        taskRows.Remove(job);
        windowTasks.Remove(job);
    }
}
