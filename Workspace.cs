using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

sealed partial class PanelUI
{
    // Local panels share the dispatcher. WindowQueue holds the target while background
    // reads and operations run on worker threads.
    static readonly List<PanelUI> desks = new List<PanelUI>();
    const int Limit = 6;
    static int nextDesk;
    int deskId;
    void InstallWorkspace()
    {
        if (mcp)
            return;
        deskId = ++nextDesk;
        desks.Add(this);
        UpdateWorkspaces();
        InstallTaskArea();
        Click("Parallel", () =>
        {
            if (ConsumerMode) { OpenTaskList(true); return; }
            if (room == null) TaskList();
            else if (NewPanel(false) == null) Status("最多可同时打开六个任务窗口。");
        });
        W.Closed += (s, e) => { desks.Remove(this); UpdateWorkspaces(); };
    }
    static void UpdateWorkspaces()
    {
        foreach (var d in desks)
        {
            d.B("Parallel").Content = UiText.Text("并行任务") + (desks.Count == 1 ? "" : "  " + desks.Count);
            d.W.Title = desks.Count == 1 ? "RCEasyControl" : "RCEasyControl   ·   " + UiText.Choose("Task ", "任务 ") + d.deskId;
            if (!d.compact)
                d.T("Mode").Text = desks.Count == 1 ? "" : UiText.Choose("Task ", "任务 ") + d.deskId;
        }
    }
    PanelUI NewPanel(bool copy, Target suggested = null)
    {
        if (mcp || desks.Count >= Limit || InSheet || voiceCancel != null)
            return null;
        var other = new PanelUI(false, store, practiceOnly, enumerate, ConsumerMode);
        if (ConsumerMode)
        {
            // Session-only credentials follow an explicit new workspace, never a grant.
            if (other.prefs.StoreRevision == prefs.StoreRevision)
                other.prefs = prefs.Copy();
            else if (prefs.SaveModel || prefs.SessionSelection)
                other.prefs.KeepCurrentChoice(prefs);
            other.UpdateModelFace();
        }
        // A new task never silently inherits a grant or permission to execute.
        if (copy)
        {
            other.input.Text = input.Text;
            other.R(ConsumerMode || R("Model").IsChecked == true ? "Model" : "Local").IsChecked = true;
        }
        var area = SystemParameters.WorkArea;
        double width = Math.Min(other.W.Width, area.Width - 28), height = Math.Min(other.W.Height, area.Height - 28);
        other.W.WindowStartupLocation = WindowStartupLocation.Manual;
        other.W.Left = Math.Max(area.Left, Math.Min(W.Left + 34, area.Right - width));
        other.W.Top = Math.Max(area.Top, Math.Min(W.Top + 28, area.Bottom - height));
        if (practiceOnly)
        {
            other.W.ShowActivated = false;
            other.W.ShowInTaskbar = false;
            other.W.Left = -15000;
            other.W.Top = -10000;
        }
        if (suggested != null)
        {
            other.W.ShowActivated = false;
            other.SelectForShortcut(suggested);
            if (!practiceOnly)
                other.W.WindowState = WindowState.Minimized;
        }
        other.W.Show();
        return other;
    }
    void TaskList()
    {
        if (mcp || InSheet || voiceCancel != null)
            return;
        BeginSheet("并行任务", "新建任务窗口", () => { Dismiss(); NewPanel(false); });
        Line("可同时打开 6 个任务窗口。不同目标并行执行，同一目标按顺序执行。每个任务独立授权。");
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        var snapshots = new List<Action>();
        var previous = afterDismiss;
        afterDismiss = () => { refresh.Stop(); previous?.Invoke(); };
        foreach (var d in desks.ToArray())
        {
            var row = new DockPanel { Margin = new Thickness(0, 16, 0, 0), LastChildFill = true };
            var info = new StackPanel();
            var heading = new TextBlock { FontWeight = FontWeights.Bold, FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis };
            var progress = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 8, 0) };
            info.Children.Add(heading);
            info.Children.Add(progress);
            var go = new Button { Content = d == this ? "返回" : "查看", MinWidth = 72, Margin = new Thickness(8, 0, 0, 0) };
            go.Click += (s, e) =>
            {
                Dismiss();
                if (!desks.Contains(d))
                    return;
                if (!d.W.IsVisible)
                    d.W.Show();
                if (d.W.WindowState == WindowState.Minimized)
                    d.W.WindowState = WindowState.Normal;
                d.W.Activate();
            };
            DockPanel.SetDock(go, Dock.Right);
            row.Children.Add(go);
            var stop = new Button { Content = "停止", Foreground = Brushes.Firebrick };
            stop.Click += (s, e) => { if (d.working) d.Stop("已停止，已发送的操作无法撤销。"); };
            DockPanel.SetDock(stop, Dock.Right);
            row.Children.Add(stop);
            row.Children.Add(info);
            Body.Children.Add(row);
            snapshots.Add(() =>
            {
                bool present = desks.Contains(d);
                heading.Text = UiText.Format("任务 {0}   {1}", d.deskId, d.picker.SelectedItem?.ToString() ?? UiText.Text("未选择窗口"));
                progress.Text = present ? d.T("State").Text : UiText.Text("已关闭");
                stop.Visibility = present && d.working ? Visibility.Visible : Visibility.Collapsed;
                go.IsEnabled = present;
            });
        }
        Action update = () =>
        {
            foreach (var a in snapshots)
                a();
            B("Accept").IsEnabled = desks.Count < Limit;
        };
        update();
        refresh.Tick += (s, e) => update();
        refresh.Start();
        if (!string.IsNullOrWhiteSpace(input.Text) && desks.Count < Limit)
        {
            var duplicate = new Button { Content = "在新窗口中复用当前草稿", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 24, 0, 0) };
            duplicate.Click += (s, e) => { Dismiss(); NewPanel(true); };
            Body.Children.Add(duplicate);
        }
        Line("Ctrl + N 新建任务窗口。连按两次 Esc 可停止运行中的任务。", false);
        if (desks.Count >= Limit)
            Line("已达到窗口上限。关闭一个任务窗口后可继续新建。");
    }
}
