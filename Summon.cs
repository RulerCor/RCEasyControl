using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

sealed partial class PanelUI
{
    long summonGeneration;
    bool awaitingTarget;
    bool BusyForShortcut => room != null || working || selecting || flow != null || liveCancel != null || liveAuthorizing ||
        voiceCancel != null || installingVoice || drawing != null;
    bool EmptyForShortcut => !BusyForShortcut && !InSheet && picker.SelectedItem == null &&
        string.IsNullOrWhiteSpace(input.Text) && string.IsNullOrWhiteSpace(phrase?.Text) &&
        draftSpeech.Length == 0 && displayed == null;

    // Only the user's configured shortcut enters this path. Query metadata of
    // the foreground application. No control tree, screen or audio is read.
    static Target ForegroundCandidate(IntPtr window)
    {
        if (window == IntPtr.Zero || Native.GetWindowThreadProcessId(window, out int pid) == 0 || pid <= 0)
            return null;
        try { return Native.Identity(window); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    void Summon()
    {
        if (mcp || practiceOnly)
            return;
        if (room != null)
        {
            if (InSheet) RevealReview(); else room.Bar?.ToggleInput();
            return;
        }
        if (ConsumerMode && (working || MoreWork))
        {
            RevealPanel();
            OpenTaskList(true);
            return;
        }
        if (CloseShortcut())
            return;
        if (InSheet || installingVoice)
        {
            RevealPanel();
            return;
        }
        var h = Native.GetForegroundWindow();
        _ = OpenAtShortcut(h, ForegroundCandidate, Native.GetForegroundWindow);
    }

    bool CloseShortcut()
    {
        ++summonGeneration;
        if (awaitingTarget)
        {
            awaitingTarget = false;
            return true;
        }
        if (installingVoice)
            return false;
        if (companion?.IsVisible != true && !BusyForShortcut)
            return false;
        if (BusyForShortcut)
        {
            CancelVoice();
            Stop("已停止本任务。请核对已送达的动作。");
        }
        HideCompanion();
        return true;
    }

    async Task OpenAtShortcut(IntPtr hwnd, Func<IntPtr, Target> find, Func<IntPtr> foreground)
    {
        if (mcp || InSheet || BusyForShortcut)
            return;
        long generation = ++summonGeneration, run = revision;
        var pick = picker.SelectedItem;
        awaitingTarget = true;
        try
        {
            Target candidate = await Task.Run(() => find(hwnd));
            if (!desks.Contains(this) || generation != summonGeneration || run != revision ||
                picker.SelectedItem != pick || InSheet || BusyForShortcut || companion?.IsVisible == true)
                return;
            if (foreground() != hwnd)
                return;
            if (candidate == null || candidate.H != hwnd)
            {
                Status("当前应用没有可选择的普通窗口。请手动选择目标。", true);
                if (!practiceOnly)
                    RevealPanel();
                return;
            }
            candidate.Check();
            bool Match(PanelUI p) => p.picker.SelectedItem is Target t && candidate.H == t.H &&
                candidate.Pid == t.Pid && candidate.Start == t.Start;
            PanelUI host = Match(this) ? this : desks.FirstOrDefault(p => Match(p) && !p.BusyForShortcut && !p.InSheet);
            if (host == null)
            {
                host = EmptyForShortcut ? this : desks.FirstOrDefault(p => p.EmptyForShortcut && p.companion?.IsVisible != true);
                if (host == null && ConsumerMode)
                {
                    if (!practiceOnly) RevealPanel();
                    OpenTaskList(true);
                    return;
                }
                if (host == null)
                    host = NewPanel(false, candidate);
                else
                    host.SelectForShortcut(candidate);
            }
            if (host == null)
            {
                Status("六个任务窗口都有内容。请先选择一个任务，或关闭不再需要的窗口。", true);
                if (!practiceOnly)
                    RevealPanel();
                return;
            }
            if (!practiceOnly)
                tray?.MakePrimary(host);
            host.Status("已选中 " + candidate.Exe + "。可以输入要求或按 F8 说话。");
            if (host.companion?.IsVisible != true)
                host.ToggleCompanion();
            else if (!practiceOnly)
            {
                host.companion.Activate();
                host.phrase.Focus();
            }
        }
        catch (Exception)
        {
            if (generation == summonGeneration && revision == run && desks.Contains(this))
                Status("无法匹配刚才的窗口。请在主面板手动选择。", true);
        }
        finally { if (generation == summonGeneration) awaitingTarget = false; }
    }

    void SelectForShortcut(Target candidate)
    {
        // A new workspace gets fresh capabilities but never inherits consent.
        ++listVersion;
        R("Silent").IsChecked = true;
        R(ConsumerMode ? "Model" : "Local").IsChecked = true;
        C("Picture").IsChecked = ConsumerMode;
        C("Ocr").IsChecked = C("Points").IsChecked = ConsumerMode;
        C("Dry").IsChecked = !ConsumerMode;
        picker.ItemsSource = new[] { candidate };
        picker.SelectedItem = candidate;
        Visible("Prompt", false);
    }
}
