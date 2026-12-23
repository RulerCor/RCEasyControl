using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

sealed partial class PanelUI
{
    void OpenLogPanel()
    {
        if (mcp || working || InSheet || closingPanel) return;
        BeginSheet("详细日志", "完成", BackSheet);
        Visible("Decline", false);
        AddTracePanel(Body, false);
    }

    Expander ErrorTrace()
    {
        var details = new Expander {
            Header = PreferenceText("查看详细日志", 15, true), Visibility = Visibility.Collapsed,
            MinHeight = 44, Margin = new Thickness(0, 6, 0, 4)
        };
        AutomationProperties.SetName(details, UiText.Text("查看详细日志"));
        AutomationProperties.SetAutomationId(details, "ErrorTrace");
        details.Expanded += (s,e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, details)) return;
            var parent = new StackPanel();
            AddTracePanel(parent, true);
            details.Content = parent;
        };
        Body.Children.Add(details);
        return details;
    }

    void AddTracePanel(StackPanel parent, bool compact)
    {
        var notice = PreferenceText("");
        notice.Margin = new Thickness(0, 0, 0, 8);
        var feedback = PreferenceText("", 15, true);
        feedback.Visibility = Visibility.Collapsed;
        feedback.Margin = new Thickness(0, 5, 0, 0);
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(feedback, "TraceFeedback");
        var preview = new TextBox {
            AcceptsReturn = true, IsReadOnly = true, IsUndoEnabled = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.Wrap, MinLines = 4, MaxHeight = compact ? 164 : 248,
            FontSize = 15, Padding = new Thickness(12, 9, 12, 9), VerticalContentAlignment = VerticalAlignment.Top
        };
        PreferenceBrush(preview, Control.BackgroundProperty, "Field", "Paper");
        AutomationProperties.SetName(preview, UiText.Text("详细日志，最新记录在前"));
        AutomationProperties.SetAutomationId(preview, "TracePreview");
        var view = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        var transfer = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        var actions = compact ? view : transfer;
        bool onlyIssues = false;
        Button copy = null, export = null;
        const string copyLabel = "复制全部", exportLabel = "导出文本";
        void Reset(Button button, string label)
        {
            button.Tag = null;
            button.Content = UiText.Text(label);
        }
        void Refresh()
        {
            Reset(copy, copyLabel);
            Reset(export, exportLabel);
            preview.Text = TraceBook.Preview(compact ? 50 : TraceBook.Capacity, onlyIssues);
            preview.ScrollToHome();
            string storage = TraceBook.MemoryOnly ? UiText.Text("日志暂存在内存，退出前可复制或导出。") :
                UiText.Text("本机保留最近 1,024 条记录。");
            notice.Text = onlyIssues ? (TraceBook.MemoryOnly ? storage + "\n" : "") +
                UiText.Text("只显示异常。复制和导出包含全部记录。") : storage;
        }
        async Task Acknowledge(Button button, string idle, string done)
        {
            object receipt = new object();
            button.Tag = receipt;
            button.Content = UiText.Text(done);
            await Task.Delay(1600);
            if (button.IsLoaded && ReferenceEquals(button.Tag, receipt)) Reset(button, idle);
        }
        if (!compact)
        {
            var filter = PreferenceButton("只看异常", "TraceIssues", (sender, e) =>
            {
                onlyIssues = !onlyIssues;
                ((Button)sender).Content = UiText.Text(onlyIssues ? "查看全部" : "只看异常");
                Refresh();
            });
            filter.MinWidth = 92;
            view.Children.Add(filter);
        }
        var refresh = PreferenceButton("刷新", "TraceRefresh", async (sender, e) =>
        {
            Refresh();
            await Acknowledge((Button)sender, "刷新", "已刷新");
        });
        refresh.MinWidth = 76;
        view.Children.Add(refresh);
        copy = PreferenceButton(copyLabel, "TraceCopy", async (sender, e) =>
        {
            var button = (Button)sender;
            Reset(button, copyLabel);
            button.IsEnabled = false;
            try
            {
                var data = new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.UnicodeText, TraceBook.Report());
                for (int attempt = 0; ; attempt++)
                {
                    try { System.Windows.Forms.Clipboard.SetDataObject(data, true, 0, 0); break; }
                    catch (ExternalException) when (attempt < 4 && button.IsLoaded) { await Task.Delay(100); }
                }
            }
            catch (ExternalException)
            {
                PreferenceStatus(feedback, "剪贴板暂时不可用，可以导出文本文件。", true);
                feedback.BringIntoView();
                return;
            }
            finally { button.IsEnabled = true; }
            PreferenceStatus(feedback, "");
            await Acknowledge(button, copyLabel, "已复制");
        });
        copy.MinWidth = 92;
        actions.Children.Add(copy);
        export = PreferenceButton(exportLabel, "TraceExport", async (sender, e) =>
        {
            Reset((Button)sender, exportLabel);
            try
            {
                var dialog = new SaveFileDialog { Title = UiText.Text("导出详细日志"), AddExtension = true,
                    Filter = UiText.Text("文本文件 (*.txt)|*.txt"), DefaultExt = ".txt", OverwritePrompt = true,
                    FileName = "RCEasyControl-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt" };
                if (dialog.ShowDialog(W) != true) return;
                File.WriteAllText(dialog.FileName, TraceBook.Report(), new UTF8Encoding(true));
            }
            catch { PreferenceStatus(feedback, "未能导出，请换一个保存位置或复制日志。", true); return; }
            PreferenceStatus(feedback, "");
            await Acknowledge((Button)sender, exportLabel, "已导出");
        });
        export.MinWidth = 92;
        actions.Children.Add(export);
        parent.Children.Add(notice);
        if (compact)
        {
            view.Margin = new Thickness(0, 5, 0, 0);
            parent.Children.Add(preview);
        }
        parent.Children.Add(view);
        if (!compact) parent.Children.Add(transfer);
        parent.Children.Add(feedback);
        if (!compact)
        {
            var confirmation = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
            var warning = PreferenceText("清空本机日志后无法恢复。", 15, true);
            confirmation.Children.Add(warning);
            var choices = new WrapPanel();
            confirmation.Children.Add(choices);
            var cancel = PreferenceButton("保留日志", "TraceClearCancel", (sender, e) =>
                confirmation.Visibility = Visibility.Collapsed);
            var clear = PreferenceButton("清空日志", "TraceClear", (sender, e) =>
            {
                confirmation.Visibility = Visibility.Visible;
                confirmation.BringIntoView();
                cancel.Focus();
            });
            clear.SetResourceReference(Control.ForegroundProperty, "Error");
            cancel.Click += (sender, e) => clear.Focus();
            choices.Children.Add(cancel);
            var confirm = PreferenceButton("确认清空", "TraceClearConfirm", (sender, e) =>
            {
                TraceBook.Clear();
                Refresh();
                confirmation.Visibility = Visibility.Collapsed;
                PreferenceStatus(feedback, TraceBook.MemoryOnly ? "内存记录已清空。暂时无法确认本机文件的状态。" : "",
                    TraceBook.MemoryOnly);
                clear.Focus();
            });
            confirm.SetResourceReference(Control.ForegroundProperty, "Error");
            choices.Children.Add(confirm);
            transfer.Children.Add(clear);
            parent.Children.Add(confirmation);
        }
        if (!compact) parent.Children.Add(preview);
        var privacy = PreferenceText("日志记录步骤、耗时和错误码。密钥、接口地址、任务原文、语音及画面不会写入。", 14);
        privacy.Margin = new Thickness(0, 7, 0, 0);
        parent.Children.Add(privacy);
        Refresh();
    }
}
