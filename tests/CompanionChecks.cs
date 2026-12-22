using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

internal static class CompanionChecks
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var name = new StringBuilder(128);
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) ||
            !name.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("仅可在 PrivateRun 创建的隔离桌面运行。");
            return 2;
        }
        foreach (string suffix in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + suffix, null, EnvironmentVariableTarget.Process);

        bool focusedOnly = args.Contains("--rehearsal");
        if (focusedOnly)
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, error) =>
        {
            Console.Error.WriteLine(error.Exception);
            error.Handled = true;
            app.Shutdown(1);
        };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            var focused = new (string name, Func<Rig, Task> run)[]
            {
                ("多宽度演练提示、草稿演练及两个实跑入口", RehearsalAndApproval),
                ("演练入口按模式、草稿与连接状态限制", RehearsalGuards),
                ("模拟停听、尾句超时、故障及重试", VoiceRecovery)
            };
            var existing = new (string name, Func<Rig, Task> run)[]
            {
                ("浮窗、模式和实时授权退回", PanelAndModes),
                ("快捷键预选、快速撤销和并行草稿隔离", ShortcutPick),
                ("连续听写、撤回、音量、尾句和草稿按钮", ContinuousDraft),
                ("真实控件预查、重复、改口和收尾", ReadOnlyPreview),
                ("主窗隐藏后浮窗预查", HiddenMainPreview),
                ("主窗听写、浮窗按钮与识别器释放", DictationReleasesMic),
                ("两窗口争用、关闭、失焦和切换目标", WindowIsolation),
                ("启动等待期间取消", CancelDuringStartup),
                ("已生成但尚未交给界面的重听结果", CancelQueuedReplay),
                ("正常重听及收起后的朗读清理", ReplayAndHide),
                ("本地任务改方向、重新提交及语音改口", ChangeDirection),
                ("控件操作确认和拒绝", DeclineControl),
                ("模拟识别失败后重开", FailureRecovery)
            };
            var cases = focusedOnly ? focused : existing.Concat(focused).ToArray();
            int passed = 0;
            foreach (var check in cases)
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    using (var rig = new Rig())
                        await check.run(rig);
                    passed++;
                    Console.WriteLine("通过 {0}（{1} ms）", check.name, watch.ElapsedMilliseconds);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("失败 " + check.name + "\n" + error);
                }
            }
            Console.WriteLine("CompanionChecks {0}/{1}", passed, cases.Length);
            app.Shutdown(passed == cases.Length ? 0 : 1);
        }));
        return app.Run();
    }

    static async Task RehearsalAndApproval(Rig rig)
    {
        var panel = rig.Open();
        var window = panel.CheckCompanion;
        var editor = panel.CheckPhrase;
        var dry = panel.Get<CheckBox>("Dry");
        var shade = panel.Get<Grid>("Shade");
        var rehearse = panel.CheckButton("TalkRehearse");
        var notice = panel.CheckRunNotice;
        int approvals = 0;
        shade.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) approvals++; };
        double wideHeight = 0;
        foreach (double width in new[] { 436.0, 320.0, 260.0 })
        {
            window.Width = width;
            await Drain();
            window.UpdateLayout();
            Must(notice.IsVisible && notice.Text.Contains("帮我做") && notice.Text.Contains("Ctrl + Enter") &&
                notice.Text.Contains("确认实际操作") && notice.Text.Contains("仅演练"), "操作前没有完整的实跑说明");
            var bounds = notice.TransformToAncestor((Visual)window.Content)
                .TransformBounds(new Rect(notice.RenderSize));
            var buttonBounds = rehearse.TransformToAncestor((Visual)window.Content)
                .TransformBounds(new Rect(rehearse.RenderSize));
            var host = (FrameworkElement)window.Content;
            notice.Measure(new Size(notice.ActualWidth + notice.Margin.Left + notice.Margin.Right, double.PositiveInfinity));
            Must(bounds.Left >= 0 && bounds.Right <= host.ActualWidth && bounds.Top >= 0 &&
                bounds.Bottom <= buttonBounds.Top && buttonBounds.Bottom <= host.ActualHeight &&
                notice.DesiredSize.Height <= notice.ActualHeight + notice.Margin.Top + notice.Margin.Bottom + 1,
                "浮窗说明被裁切或盖住按钮，宽度 " + width);
            if (width == 436)
                wideHeight = notice.ActualHeight;
            if (width == 260)
                Must(notice.ActualHeight > wideHeight, "窄浮窗说明没有换行");
        }

        const string draft = "把目的地填成杭州，点一下查询，等到出现已查询杭州";
        editor.Text = draft;
        panel.Get<TextBox>("Input").Text = "主面板草稿";
        Click(rehearse);
        Must(panel.CheckWorking && !rehearse.IsEnabled, "任务开始后仍可发起演练");
        await Until(() => !panel.CheckWorking, "演练结束");
        Must(panel.CheckState.Contains("演练结束") && panel.CheckReply.Contains("杭州") &&
            panel.CheckReply.Contains("查询") && approvals == 0 && !panel.CheckInSheet &&
            editor.Text == draft && panel.Get<TextBox>("Input").Text == "主面板草稿" && dry.IsChecked == true &&
            rig.Primary.Clicks == 0 && rig.Primary.Value == "初始值", "演练未保留草稿、出现审批或改变了目标窗口");

        panel.Get<RadioButton>("Automatic").IsChecked = true;
        editor.Text = "点击 查询";
        for (int index = 0; index < 2; index++)
        {
            if (index == 0)
                Click(panel.CheckButton("TalkAction"));
            else
                Must(Keys(window, Key.Enter, control: true), "Ctrl + Enter 未响应");
            await Until(() => panel.CheckInSheet || !panel.CheckWorking, "实跑审批");
            Must(panel.CheckInSheet, "实跑未打开审批，状态为 " + panel.CheckState);
            Must(approvals == index + 1 && panel.Get<Button>("Accept").IsEnabled && !rehearse.IsEnabled &&
                rig.Primary.Clicks == 0 && rig.Primary.Value == "初始值", "实际操作未等审批或审批中仍可演练");
            Click(panel.Get<Button>("Decline"));
            await Until(() => !panel.CheckWorking, "拒绝实际操作");
            Must(editor.Text == "点击 查询" && dry.IsChecked == true && rig.Primary.Clicks == 0, "拒绝后改变了草稿、开关或目标");
        }
    }

    static Task RehearsalGuards(Rig rig)
    {
        var panel = rig.Panel();
        Click(panel.Get<Button>("Companion"));
        var rehearse = panel.CheckButton("TalkRehearse");
        var editor = panel.CheckPhrase;
        editor.Text = "点击 查询";
        Must(!rehearse.IsEnabled, "无目标仍可演练");
        rig.Select(panel);
        Must(!rehearse.IsEnabled, "空稿仍可演练");
        editor.Text = "帮我点它";
        Must(!rehearse.IsEnabled, "指代稿仍可演练");
        editor.Text = "点击 查询";
        Must(rehearse.IsEnabled, "普通本地草稿无法演练");
        panel.Get<RadioButton>("Model").IsChecked = true;
        Must(!rehearse.IsEnabled, "模型模式仍可演练");
        panel.Get<RadioButton>("Local").IsChecked = true;
        panel.Get<RadioButton>("Guide").IsChecked = true;
        Must(!rehearse.IsEnabled, "引导模式仍可演练");
        panel.Get<RadioButton>("Silent").IsChecked = true;
        var dry = panel.Get<CheckBox>("Dry");
        dry.IsChecked = false;
        Must(!rehearse.IsEnabled && !panel.CheckRunNotice.IsVisible, "取消仅演练未同步到浮窗");
        dry.IsChecked = true;
        Must(rehearse.IsEnabled && panel.CheckRunNotice.IsVisible, "重新勾选仅演练未同步到浮窗");
        using var connection = new CancellationTokenSource();
        panel.CheckSetLive(connection);
        try
        {
            Must(!rehearse.IsVisible && !rehearse.IsEnabled && !panel.CheckRunNotice.IsVisible &&
                Equals(panel.CheckButton("TalkAction").Content, "发送指令"), "实时模式仍显示本地演练入口");
            rehearse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Must(panel.CheckLive && !connection.IsCancellationRequested && panel.CheckTask == null &&
                editor.Text == "点击 查询", "演练入口改变了实时连接或草稿");
        }
        finally { panel.CheckSetLive(null); }
        Must(rehearse.IsEnabled && panel.CheckRunNotice.IsVisible, "退出实时状态后未恢复演练入口");
        return Task.CompletedTask;
    }

    static async Task VoiceRecovery(Rig rig)
    {
        var panel = rig.Open();
        var editor = panel.CheckPhrase;
        var mic = panel.CheckButton("TalkMic");
        var rehearse = panel.CheckButton("TalkRehearse");
        editor.Text = "核对 查询";
        var stopped = rig.AttachFlow(panel);
        Click(mic);
        await Within(stopped.Started.Task, "开始模拟听写");
        Must(!rehearse.IsEnabled, "听写中仍可演练");
        stopped.Segment("点击 查询");
        Click(panel.CheckButton("TalkStop"));
        await Until(() => !panel.CheckListening, "停听后释放");
        Must(panel.CheckState.Contains("已停止听写") && panel.CheckState.Contains("重新听写") &&
            panel.CheckDraft == "" && editor.Text == "核对 查询" && mic.IsEnabled && rehearse.IsEnabled,
            "停听后未丢弃本轮片段、损坏旧稿或无法重试");

        var spokenStop = rig.AttachFlow(panel);
        Click(mic);
        await Within(spokenStop.Started.Task, "开始模拟语音停听");
        spokenStop.Segment("点击 查询");
        spokenStop.Segment("停止听写");
        await Until(() => !panel.CheckListening, "语音停听后释放");
        Must(panel.CheckState.Contains("已停止听写") && panel.CheckState.Contains("已转写的片段") &&
            panel.CheckDraft == "点击 查询" && editor.Text == "核对 查询" && !rehearse.IsEnabled,
            "语音停听未保留已转写片段或错误写入草稿");
        Click(panel.CheckButton("DiscardDraft"));

        foreach (bool hasSegment in new[] { false, true })
        {
            Action expire = null;
            var capture = rig.AttachFlow(panel, schedule: (delay, tick) =>
            {
                if (delay == VoiceFlow.FinishLimit)
                    expire = tick;
                return new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
            });
            Click(mic);
            await Within(capture.Started.Task, "开始模拟超时会话");
            if (hasSegment)
                capture.Segment("点击 查询");
            Click(mic);
            Must(panel.CheckState.Contains("等待最后一句"), "结束听写时缺少尾句提示");
            await Within(capture.Finishing.Task, "等待尾句的计时已启动");
            Must(expire != null, "未设置收尾超时");
            expire();
            await Until(() => !panel.CheckListening, "尾句超时后释放");
            Must(panel.CheckState.Contains("转写超时") && editor.Text == "核对 查询" &&
                capture.Disposals == 1, "超时提示、设备释放或原草稿错误");
            if (hasSegment)
            {
                Must(panel.CheckDraft == "点击 查询" && !mic.IsEnabled && !rehearse.IsEnabled &&
                    panel.CheckState.Contains("已转写的片段"), "超时没有保留片段或仍可提交");
                Click(panel.CheckButton("KeepDraft"));
                Must(!rehearse.IsEnabled, "待核实的语音原话仍可演练");
                editor.Text = "点击 筛选";
                Must(rehearse.IsEnabled, "编辑并消除语音歧义后仍无法演练");
                editor.Text = "核对 查询";
            }
            else
                Must(panel.CheckDraft == "" && panel.CheckState.Contains("重新听写") && mic.IsEnabled,
                    "无尾句片段时未给出重试入口");
        }

        var failed = rig.AttachFlow(panel);
        Click(mic);
        await Within(failed.Started.Task, "模拟识别故障");
        failed.Segment("保留已转写的片段");
        failed.End(new InvalidOperationException("模拟异常私密细节"));
        await Until(() => !panel.CheckListening, "识别故障后释放");
        Must(panel.CheckState.Contains("语音识别失败") && panel.CheckState.Contains("麦克风权限") &&
            !panel.CheckState.Contains("模拟异常私密细节") && panel.CheckDraft == "保留已转写的片段" && !mic.IsEnabled,
            "识别故障未保留片段、缺少恢复提示或暴露异常");
        Click(panel.CheckButton("DiscardDraft"));
        panel.FlowFactory = () => throw new InvalidOperationException("模拟启动私密细节");
        Click(mic);
        Must(!panel.CheckListening && panel.CheckState.Contains("重新听写") &&
            !panel.CheckState.Contains("模拟启动私密细节") && mic.IsEnabled && editor.Text == "核对 查询",
            "启动故障暴露异常或锁定了浮窗");
        var retry = rig.AttachFlow(panel);
        Click(mic);
        await Within(retry.Started.Task, "识别故障后重试");
        retry.Segment("重试已收到文字");
        retry.End();
        await Until(() => !panel.CheckListening, "重试后释放");
        Must(panel.CheckDraft == "重试已收到文字" && retry.Disposals == 1,
            "重新听写未得到新片段或混入上一轮的文字");
    }

    static async Task PanelAndModes(Rig rig)
    {
        var panel = rig.Panel();
        Keys(panel.W, Key.F9, repeat: true);
        Must(panel.CheckCompanion == null, "重复 F9 打开了浮窗");
        Must(Keys(panel.W, Key.F9), "主窗未处理 F9");
        var win = panel.CheckCompanion;
        await Drain();
        Must(win.IsVisible && !win.ShowActivated && !win.IsActive, "浮窗必须可见且保持非激活");
        Must(!panel.CheckButton("TalkMic").IsEnabled && !panel.CheckButton("TalkAction").IsEnabled, "未选择目标仍可听写或提交");
        rig.Select(panel);
        Must(panel.CheckTitle.StartsWith("本地"), "未显示本地模式");
        panel.Get<RadioButton>("Model").IsChecked = true;
        Must(panel.CheckTitle.StartsWith("模型"), "切换模型后仍显示旧模式");
        panel.Get<RadioButton>("Local").IsChecked = true;
        Must(panel.CheckTitle.StartsWith("本地"), "切回本地后仍显示旧模式");
        panel.Get<RadioButton>("Guide").IsChecked = true;
        Must(panel.Get<Button>("Run").Content.ToString() == "指给我看", "引导路由未切换");
        panel.CheckPhrase.Text = "保留的指令";
        Click(panel.CheckButton("Live"));
        Must(panel.CheckInSheet && !panel.Get<Button>("Accept").IsEnabled &&
            panel.Get<TextBlock>("SheetTitle").Text == "实时协作" && !win.Topmost &&
            !panel.CheckButton("TalkMic").IsEnabled && !panel.CheckButton("Live").IsEnabled &&
            !panel.CheckButton("TalkAction").IsEnabled, "实时授权未等待核对");
        Click(panel.Get<Button>("Decline"));
        Must(!panel.CheckInSheet && win.Topmost && panel.CheckPhrase.Text == "保留的指令" &&
            !panel.CheckLive, "退出授权改变了草稿或连接状态");
        Click(panel.CheckButton("Live"));
        Must(panel.CheckInSheet && panel.CheckButton("TalkStop").IsEnabled, "待授权期间未提供停止入口");
        Click(panel.CheckButton("TalkStop"));
        Must(!panel.CheckInSheet && !panel.CheckLive && win.Topmost, "停止后仍保留待授权页");
        Click(panel.CheckButton("HideCompanion"));
        Must(!win.IsVisible, "收起未隐藏浮窗");
        Click(panel.Get<Button>("Companion"));
        Must(panel.CheckCompanion == win && win.IsVisible && panel.CheckPhrase.Text == "保留的指令", "重开丢失输入");
    }

    static async Task ShortcutPick(Rig rig)
    {
        var first = rig.Panel();
        var t = rig.Primary.Target;
        var other = rig.NewTarget().Target;
        var b = rig.Panel();
        var pending = Signal();
        var go = Signal();
        var matching = first.PickForTest(t.H, h =>
        {
            pending.TrySetResult(true);
            go.Task.Wait(2000);
            return t;
        }, () => t.H);
        await Within(pending.Task, "正在匹配快捷键目标");
        Must(first.CloseForTest(), "第二次键入未撤销查找");
        go.TrySetResult(true);
        await matching;
        Must(first.CheckCompanion == null && first.Get<ComboBox>("Picker").SelectedItem == null, "迟到结果仍弹出浮窗");
        await first.PickForTest(t.H, h => t, () => other.H);
        Must(first.CheckCompanion == null, "用户换窗后仍预选旧目标");
        first.Get<CheckBox>("Picture").IsChecked = true;
        first.Get<CheckBox>("Dry").IsChecked = false;
        first.Get<RadioButton>("Model").IsChecked = true;
        await first.PickForTest(t.H, h => t, () => t.H);
        Must(first.Get<ComboBox>("Picker").SelectedItem == t && first.CheckCompanion.IsVisible &&
            first.Get<CheckBox>("Picture").IsChecked == false && first.Get<CheckBox>("Dry").IsChecked == true &&
            first.Get<RadioButton>("Local").IsChecked == true && first.Get<RadioButton>("Silent").IsChecked == true,
            "快捷键预选未恢复安全状态");
        first.CheckPhrase.Text = "请保留原先的草稿";
        Must(first.CloseForTest() && !first.CheckCompanion.IsVisible, "再次按键未收起浮窗");
        await first.PickForTest(other.H, h => other, () => other.H);
        Must(b.CheckCompanion.IsVisible && b.Get<ComboBox>("Picker").SelectedItem == other &&
            first.Get<ComboBox>("Picker").SelectedItem == t && first.CheckPhrase.Text == "请保留原先的草稿" &&
            b.CheckPhrase.Text == "" && b.CheckTask == null && !b.CheckListening && !b.CheckLive &&
            !first.CheckListening && first.CheckTask == null && rig.Primary.Clicks == 0,
            "不同窗口之间转移了草稿或触发了未授权活动");
        Must(b.CloseForTest(), "未收起第二个浮窗");
        await b.PickForTest(t.H, h => t, () => t.H);
        Must(first.CheckCompanion.IsVisible && first.CheckPhrase.Text == "请保留原先的草稿",
            "同一目标未恢复原有协作草稿");
    }

    static async Task ContinuousDraft(Rig rig)
    {
        var panel = rig.Open();
        var capture = rig.AttachFlow(panel);
        panel.CheckPhrase.Text = new string('甲', panel.CheckPhrase.MaxLength - 1);
        Must(!Keys(panel.CheckCompanion, Key.F8, repeat: true) && capture.Opens == 0, "重复 F8 启动了识别");
        Must(Keys(panel.CheckCompanion, Key.F8), "浮窗未响应 F8");
        await Within(capture.Started.Task, "启动连续识别");
        Must(panel.CheckPhrase.IsReadOnly && !panel.CheckButton("TalkAction").IsEnabled &&
            !panel.CheckButton("TalkGuide").IsEnabled && !panel.CheckButton("Live").IsEnabled &&
            panel.CheckButton("TalkStop").IsEnabled, "听写期间仍可提交或未提供停止");
        await Task.Run(() => capture.Segment("第一句"));
        await Until(() =>
        {
            capture.Meter.Report(74);
            return panel.CheckSpeech.Contains("74%") && panel.CheckSpeech.Contains("第一句");
        }, "音量与首句");
        capture.Segment("需要撤回");
        await Until(() => panel.CheckSpeech.Contains("需要撤回"), "第二句可见");
        capture.Segment("撤回上一句。");
        await Until(() => !panel.CheckSpeech.Contains("需要撤回") && panel.CheckSpeech.Contains("第一句"), "撤回");
        Click(panel.CheckButton("TalkMic"));
        await Within(capture.Finishing.Task, "整理尾句");
        await Task.Run(() => { capture.Segment("保留尾句"); capture.End(); capture.Segment("迟到的句子"); });
        await Until(() => !panel.CheckListening, "连续识别结束");
        Must(capture.Disposals == 1 && panel.CheckDraft == "第一句" + Environment.NewLine + "保留尾句", "尾句、撤回或设备释放状态错误");
        Must(!panel.CheckPhrase.IsReadOnly && !panel.CheckButton("TalkMic").IsEnabled &&
            !panel.CheckButton("TalkAction").IsEnabled && panel.CheckButton("KeepDraft").IsVisible, "待核对草稿未阻止提交");
        Click(panel.CheckButton("KeepDraft"));
        Must(panel.CheckPhrase.Text.Length == panel.CheckPhrase.MaxLength - 1 && panel.CheckDraft.Length > 0 &&
            panel.CheckState.Contains("输入过长"), "超过输入上限后丢失草稿");
        panel.CheckPhrase.Text = "前文";
        Click(panel.CheckButton("KeepDraft"));
        Must(panel.CheckPhrase.Text == "前文" + Environment.NewLine + "第一句" + Environment.NewLine + "保留尾句" &&
            panel.CheckDraft == "" && !panel.CheckSpeechVisible && panel.CheckButton("TalkAction").IsEnabled, "加入草稿未恢复浮窗");
        Must(panel.CheckTask == null && panel.Shared == null && rig.Primary.Clicks == 0, "听写自行进入执行路径");
    }

    static async Task ReadOnlyPreview(Rig rig)
    {
        var panel = rig.Open(preview: true);
        using (var deadline = new CancellationTokenSource(2000))
        {
            var view = await Task.Run(() => Desktop.Scan(rig.Primary.Target, false, deadline.Token));
            Must(view.items.Any(item => item.name == "查询" && item.op == "press") &&
                view.items.Count(item => item.name == "方案" && item.op == "press") == 2,
                "自建 WPF 窗口未投影预期控件");
        }
        var capture = rig.AttachFlow(panel);
        Click(panel.CheckButton("TalkMic"));
        await Within(capture.Started.Task, "预查会话");
        capture.Segment("点击查询");
        await Until(() => panel.CheckSpeech.Contains("查询   ·   尚未操作"), "查询控件预查");
        Must(panel.CheckTask == null && panel.Shared == null && panel.CheckPhrase.Text == "" &&
            !panel.CheckInSheet && rig.Primary.Clicks == 0 && rig.Primary.Value == "初始值", "预查改变了目标或进入审批");
        capture.Segment("点击查询");
        await Until(() => !panel.CheckSpeech.Contains("候选") && panel.CheckSpeech.Contains("点击查询  点击查询"), "重复候选撤回");
        await Task.Delay(IntentLead.UnknownStabilityMs + 120);
        Must(!panel.CheckSpeech.Contains("候选"), "重复候选重新出现");
        capture.Segment("不要点击查询");
        await Until(() => panel.CheckSpeech.Contains("不要点击查询"), "否定改口");
        Must(!panel.CheckSpeech.Contains("尚未操作"), "否定改口仍显示旧候选");
        capture.Segment("点击方案");
        await Until(() => panel.CheckSpeech.Contains("有重名控件"), "两个真实同名按钮仍需选择");
        capture.Segment("填写目的地");
        await Until(() => panel.CheckSpeech.Contains("目的地   ·   尚未操作"), "填写预查");
        capture.Segment("点击筛选");
        await Until(() => panel.CheckSpeech.Contains("筛选   ·   尚未操作"), "新位置预查");
        Click(panel.CheckButton("TalkMic"));
        await Within(capture.Finishing.Task, "预查后结束识别");
        await Until(() => !panel.CheckSpeech.Contains("候选"), "尾句转写仍显示旧候选", 500);
        capture.End();
        await Until(() => !panel.CheckListening, "预查会话清理");
        Click(panel.CheckButton("DiscardDraft"));
        Must(panel.CheckDraft == "" && !panel.CheckSpeechVisible && panel.CheckPhrase.Text == "" &&
            panel.CheckButton("TalkMic").IsEnabled && rig.Primary.Clicks == 0, "丢弃草稿未清空语音状态");
    }

    static async Task HiddenMainPreview(Rig rig)
    {
        var panel = rig.Open(preview: true);
        panel.W.Hide();
        var capture = rig.AttachFlow(panel);
        Click(panel.CheckButton("TalkMic"));
        await Within(capture.Started.Task, "仅浮窗可见时启动语音");
        capture.Segment("看看有哪些控件");
        await Until(() => panel.CheckSpeech.Contains("只读预查") && panel.CheckSpeech.Contains("个控件"), "主窗隐藏后的只读预查");
        Click(panel.CheckButton("TalkStop"));
        await Until(() => !panel.CheckListening, "停止预查");
        Must(!panel.W.IsVisible && panel.CheckCompanion.IsVisible && !panel.CheckSpeechVisible &&
            panel.CheckDraft == "" && panel.CheckTask == null, "停止预查改变了主窗显示或保留了语音");
    }

    static async Task DictationReleasesMic(Rig rig)
    {
        var a = rig.Open(preview: true);
        var b = rig.Open();
        var oneShot = rig.AttachOneShot(a);
        var second = rig.AttachFlow(b);
        a.CheckPhrase.Text = "浮窗指令原样保留";
        Click(a.Get<Button>("Mic"));
        await Within(oneShot.Started.Task, "主窗听写已开启");
        Must(a.CheckPhrase.IsReadOnly && !a.CheckButton("TalkMic").IsEnabled, "听写未锁定浮窗");
        oneShot.Partial("点击查询");
        await Until(() => a.Get<TextBlock>("VoiceIntent").Text.Contains("候选"), "主窗语音预查");
        Must(Keys(a.W, Key.Escape), "主面板未处理听写取消");
        await Within(oneShot.Cancelling.Task, "识别器收到取消");
        oneShot.Partial("迟到的改口");
        await Within(oneShot.InDisposal.Task, "识别器开始释放");
        await Drain();
        if (b.CheckButton("TalkMic").IsEnabled)
            Click(b.CheckButton("TalkMic"));
        await Drain();
        Must(second.Opens == 0 && a.CheckDictating, "主窗识别器尚在释放，另一任务已经获得输入");
        oneShot.Release.TrySetResult(true);
        await Until(() => !a.CheckDictating, "主窗听写释放");
        Must(a.CheckPhrase.Text == "浮窗指令原样保留" && !a.CheckPhrase.IsReadOnly &&
            a.CheckButton("TalkMic").IsEnabled && a.Get<TextBox>("Input").Text == "" &&
            a.Get<TextBlock>("VoiceIntent").Text == "", "主窗取消后浮窗仍锁定或残留语音");
        Click(b.CheckButton("TalkMic"));
        await Within(second.Started.Task, "其他窗口获得语音输入");
        second.End();
        await Until(() => !b.CheckListening, "另一窗口释放语音输入");

        var completed = rig.AttachOneShot(a);
        completed.Release.TrySetResult(true);
        a.Get<RadioButton>("Model").IsChecked = true;
        Click(a.Get<Button>("Mic"));
        await Within(completed.Started.Task, "模型模式听写开启");
        completed.End("把目的地填成上海，点一下查询");
        await Until(() => !a.CheckDictating, "模型模式听写完成");
        Must(a.Get<TextBox>("Input").Text == "把目的地填成上海，点一下查询" &&
            a.CheckState.Contains("尚未发送") && !a.CheckPhrase.IsReadOnly &&
            a.CheckTask == null && !a.CheckLive, "模型听写改写原话或进入远程任务");
    }

    static async Task WindowIsolation(Rig rig)
    {
        var a = rig.Open(preview: true);
        var b = rig.Open();
        var first = rig.AttachFlow(a, holdRelease: true);
        var second = rig.AttachFlow(b);
        a.CheckPhrase.Text = "甲的输入";
        b.CheckPhrase.Text = "乙的输入";
        Click(a.CheckButton("TalkMic"));
        await Within(first.Started.Task, "第一个浮窗启动");
        first.Segment("点击查询");
        await Until(() => a.CheckSpeech.Contains("候选"), "第一个浮窗候选");
        if (b.CheckButton("TalkMic").IsEnabled)
            Click(b.CheckButton("TalkMic"));
        Must(second.Opens == 0 && b.CheckPhrase.Text == "乙的输入", "第二窗口误获输入或草稿被覆盖");
        b.CheckPhrase.Text = "等待出现 不存在的内容";
        Click(b.CheckButton("TalkAction"));
        await Until(() => b.CheckTask != null && b.CheckWorking, "第一窗口听写时第二窗口执行本地读取");
        if (b.CheckButton("TalkMic").IsEnabled)
            Click(b.CheckButton("TalkMic"));
        Must(b.CheckTask != null && b.CheckTask.Active && a.CheckListening && second.Opens == 0,
            "语音通道占用时，改口请求打断了正在进行的读取");
        Click(b.CheckButton("TalkStop"));
        Must(a.CheckListening && !b.CheckWorking, "停止第二窗口影响了第一窗口的语音");
        b.CheckPhrase.Text = "乙的输入";
        a.W.Close();
        await Within(first.Stopping.Task, "关闭窗口停止识别");
        first.Segment("重听上一句");
        if (b.CheckButton("TalkMic").IsEnabled)
            Click(b.CheckButton("TalkMic"));
        Must(second.Opens == 0, "关闭中的会话过早释放输入");
        first.Release.TrySetResult(true);
        await Until(() => !a.CheckListening, "已关闭窗口释放语音");
        Must(a.CheckCompanion == null && a.CheckPhrase.Text == "" && a.CheckDraft == "" &&
            first.Disposals == 1, "关闭后仍保留浮窗或草稿");
        Click(b.CheckButton("TalkMic"));
        await Within(second.Started.Task, "第二个浮窗重新开始");
        second.Segment("离开后不保留");
        await Until(() => b.CheckSpeech.Contains("离开后不保留"), "失焦前的稳定草稿");
        typeof(Window).GetMethod("OnDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(b.CheckCompanion, new object[] { EventArgs.Empty });
        second.Segment("重听上一句");
        await Until(() => !b.CheckListening, "失焦释放输入");
        Must(b.CheckDraft == "" && b.CheckPhrase.Text == "乙的输入" && b.CheckState.Contains("离开浮窗") &&
            rig.SpokenCount == 0, "失焦保留了语音草稿或触发迟到重听");
        var third = rig.AttachFlow(b);
        Click(b.CheckButton("TalkMic"));
        await Within(third.Started.Task, "切换目标前开启语音");
        third.Segment("旧窗口的语音");
        var other = rig.NewTarget();
        b.Get<ComboBox>("Picker").ItemsSource = new[] { rig.Primary.Target, other.Target };
        b.Get<ComboBox>("Picker").SelectedItem = other.Target;
        third.Segment("重听上一句");
        await Until(() => !b.CheckListening, "切换目标释放会话");
        Must(b.CheckTitle.Contains(other.Target.Title) && b.CheckDraft == "" && b.CheckPhrase.Text == "" &&
            rig.SpokenCount == 0, "切换目标保留了旧窗口语音或指令");
    }

    static async Task CancelDuringStartup(Rig rig)
    {
        var panel = rig.Open();
        var before = rig.Narrate(panel, "已有的本地朗读");
        await Within(before.Speaking.Task, "启动模拟朗读");
        var capture = rig.AttachFlow(panel);
        Click(panel.CheckButton("TalkMic"));
        Must(panel.CheckListening, "未进入语音启动阶段");
        try
        {
            Must(Keys(panel.CheckCompanion, Key.Escape), "启动时 Escape 未处理");
        }
        finally { before.Release.TrySetResult(true); }
        await Until(() => !panel.CheckListening, "取消等待中的听写");
        Must(capture.Opens == 0 && panel.CheckDraft == "" && !panel.CheckSpeechVisible, "已经取消但仍打开识别器");
    }

    static async Task CancelQueuedReplay(Rig rig)
    {
        var panel = rig.Open();
        var capture = rig.AttachFlow(panel);
        Click(panel.CheckButton("TalkMic"));
        await Within(capture.Started.Task, "迟到重听会话");
        var result = panel.CheckFlowResult;
        // 后台先完成结果，UI 线程在消费结果之前处理 Escape。
        capture.Segment("这句不应播放");
        capture.Segment("重听上一句");
        Must(result.Wait(Deadline) && result.Result.End == VoiceFlowEnd.Replay, "未产生排队等待的重听结果");
        Must(Keys(panel.CheckCompanion, Key.Escape), "排队重听时 Escape 未处理");
        capture.Segment("迟到的片段");
        await Until(() => !panel.CheckListening, "取消排队重听");
        await Drain();
        Must(panel.CheckDraft == "" && !panel.CheckSpeechVisible && rig.SpokenCount == 0, "取消后仍发布草稿或播放");
    }

    static async Task ReplayAndHide(Rig rig)
    {
        var panel = rig.Open();
        var capture = rig.AttachFlow(panel);
        var replay = rig.QueueNarrator();
        replay.Release.TrySetResult(true);
        Click(panel.CheckButton("TalkMic"));
        await Within(capture.Started.Task, "重听会话");
        capture.Segment("重听只读这一句话");
        capture.Segment("重听上一句");
        await Within(replay.Speaking.Task, "收到模拟重听");
        Must(replay.Text == "重听只读这一句话" && capture.Disposals == 1 && !panel.CheckListening &&
            panel.CheckDraft == replay.Text, "重听时设备未释放、读错内容或丢失待核对草稿");
        Must(Keys(panel.CheckCompanion, Key.F9), "浮窗收起快捷键未处理");
        await Within(replay.Cancelled.Task, "收起通知朗读器取消");
        await Within(replay.Disposed.Task, "重听释放");
        Must(!panel.CheckCompanion.IsVisible && panel.CheckDraft == replay.Text && rig.SpokenCount == 1, "收起后丢失稳定草稿或重复朗读");
    }

    static async Task ChangeDirection(Rig rig)
    {
        var panel = rig.Open();
        panel.CheckPhrase.Text = "等待出现 不存在的内容";
        Click(panel.CheckButton("TalkAction"));
        await Until(() => panel.CheckWorking && panel.CheckTask != null, "旧任务开始");
        var old = panel.CheckTask;
        panel.CheckPhrase.Text = "核对 查询";
        Must(panel.CheckButton("TalkAction").Content.ToString() == "改方向" &&
            Keys(panel.CheckCompanion, Key.Enter, control: true), "浮窗快捷键未打断");
        await Until(() => !panel.CheckWorking, "打断旧任务");
        Must(!old.Active && panel.CheckTask == null && panel.CheckPhrase.Text == "核对 查询" &&
            panel.CheckState.Contains("保留新要求") && rig.Primary.Clicks == 0, "新要求丢失或直接执行");
        Click(panel.CheckButton("TalkAction"));
        await Until(() => !panel.CheckWorking, "重新提交本地只读任务");
        Must(panel.CheckReply.Contains("已核对") && rig.Primary.Clicks == 0, "读回没有显示在浮窗");
        panel.CheckPhrase.Text = "等待出现 不存在的内容";
        Click(panel.CheckButton("TalkAction"));
        await Until(() => panel.CheckWorking && panel.CheckTask != null, "第二个旧任务开始");
        old = panel.CheckTask;
        var capture = rig.AttachFlow(panel);
        Must(panel.CheckButton("TalkMic").Content.ToString() == "改口说话", "未切换为语音改口");
        Click(panel.CheckButton("TalkMic"));
        await Within(capture.Started.Task, "语音打断旧任务");
        Must(!old.Active && panel.CheckTask == null, "语音改口后旧任务仍有效");
        capture.Segment("保留新要求");
        Click(panel.CheckButton("TalkStop"));
        await Until(() => !panel.CheckListening, "停止语音");
        Must(panel.CheckDraft == "" && !panel.CheckWorking && panel.CheckPhrase.Text == "等待出现 不存在的内容" &&
            panel.CheckTask == null && rig.Primary.Clicks == 0, "停止后保留未确认语音或启动旧指令");
    }

    static async Task FailureRecovery(Rig rig)
    {
        var panel = rig.Open();
        var broken = rig.AttachFlow(panel);
        Click(panel.CheckButton("TalkMic"));
        await Within(broken.Started.Task, "故障会话");
        broken.End(new InvalidOperationException("自建识别失败"));
        await Until(() => !panel.CheckListening, "识别失败恢复");
        Must(panel.CheckState.Contains("语音识别失败") && !panel.CheckPhrase.IsReadOnly &&
            panel.CheckButton("TalkMic").IsEnabled && broken.Disposals == 1, "识别失败留下锁定状态");
        var next = rig.AttachFlow(panel);
        Click(panel.CheckButton("TalkMic"));
        await Within(next.Started.Task, "故障后重新开始");
        next.Segment("新草稿");
        next.Segment("结束语音协作");
        await Until(() => !panel.CheckListening, "语音结束口令");
        Must(panel.CheckDraft == "新草稿" && next.Disposals == 1, "新会话混入前一会话的数据");
    }

    static async Task DeclineControl(Rig rig)
    {
        var panel = rig.Open();
        panel.Get<RadioButton>("Automatic").IsChecked = true;
        panel.CheckPhrase.Text = "点击 查询";
        Click(panel.CheckButton("TalkAction"));
        await Until(() => panel.CheckInSheet, "控件操作没有出现确认框，状态为 " + panel.CheckState);
        Must(panel.Get<TextBlock>("SheetTitle").Text.Contains("确认控件操作") &&
            panel.Get<Button>("Accept").IsEnabled && panel.CheckButton("TalkReview").Content.ToString() == "去确认" &&
            !panel.CheckCompanion.Topmost && rig.Primary.Clicks == 0 && rig.Primary.Value == "初始值",
            "授权前改变了目标或未显示核对入口");
        Click(panel.Get<Button>("Decline"));
        await Until(() => !panel.CheckWorking, "拒绝后回到浮窗");
        Must(!panel.CheckInSheet && panel.CheckCompanion.Topmost && panel.CheckPhrase.Text == "点击 查询" &&
            panel.CheckTask == null && rig.Primary.Clicks == 0, "拒绝后仍执行或留下了授权");
        Must(panel.Get<CheckBox>("Dry").IsChecked == true && panel.Get<RadioButton>("Automatic").IsChecked == true,
            "浮窗单次执行改变了主面板的演练和路由设置");
    }

    internal static void Must(bool ok, string failure)
    {
        if (!ok)
            throw new InvalidOperationException(failure);
    }

    static async Task Within(Task operation, string description)
    {
        if (await Task.WhenAny(operation, Task.Delay(Deadline)) != operation)
            throw new TimeoutException(description);
        await operation;
    }

    static async Task Until(Func<bool> condition, string description, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException(description);
            await Task.Delay(12);
        }
    }

    static Task Drain() => Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    static void Click(Button control)
    {
        Must(control.IsEnabled && control.IsVisible, control.Name + " 不可点击");
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static bool Keys(Window win, Key key, bool repeat = false, bool control = false)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var input = InputManager.Current;
        var field = typeof(InputManager).GetField("_primaryKeyboardDevice", flags);
        var previous = input.PrimaryKeyboardDevice;
        var device = new RoutedKeyboard(input, control);
        var source = PresentationSource.FromVisual(win);
        Must(source != null, "路由键事件需要真实的 WPF HWND");
        field.SetValue(input, device);
        try
        {
            var args = new KeyEventArgs(device, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            if (repeat)
                typeof(KeyEventArgs).GetMethod("SetRepeat", flags).Invoke(args, new object[] { true });
            win.RaiseEvent(args);
            return args.Handled;
        }
        finally { field.SetValue(input, previous); }
    }

    sealed class RoutedKeyboard : KeyboardDevice
    {
        readonly bool control;
        internal RoutedKeyboard(InputManager input, bool control) : base(input) { this.control = control; }
        protected override KeyStates GetKeyStatesFromSystem(Key key) =>
            control && key == Key.LeftCtrl ? KeyStates.Down : KeyStates.None;
    }

    static TaskCompletionSource<bool> Signal() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    sealed class Rig : IDisposable
    {
        readonly List<PanelUI> panels = new List<PanelUI>();
        readonly List<TargetWindow> targets = new List<TargetWindow>();
        readonly List<Capture> captures = new List<Capture>();
        readonly List<OneShot> oneShots = new List<OneShot>();
        readonly Queue<FakeNarration> narrations = new Queue<FakeNarration>();
        readonly List<FakeNarration> createdNarrations = new List<FakeNarration>();
        readonly NarrationCoordinator narrator;
        readonly LocalStore store = new LocalStore(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture-" + Guid.NewGuid().ToString("N")));
        int spokenCount;
        internal int SpokenCount => Volatile.Read(ref spokenCount);
        internal TargetWindow Primary
        {
            get;
        }

        internal Rig()
        {
            Primary = NewTarget();
            narrator = new NarrationCoordinator(() =>
            {
                lock (narrations)
                    return narrations.Count == 0 ? new FakeNarration(CountSpeech, autoFinish: true) : narrations.Dequeue();
            });
        }

        void CountSpeech() => Interlocked.Increment(ref spokenCount);

        internal FakeNarration QueueNarrator()
        {
            var engine = new FakeNarration(CountSpeech);
            lock (narrations)
            {
                narrations.Enqueue(engine);
                createdNarrations.Add(engine);
            }
            return engine;
        }

        internal FakeNarration Narrate(PanelUI panel, string words)
        {
            var engine = QueueNarrator();
            _ = panel.CheckSpeaker.ReadSelectionAsync(words, NarrationSelectionSource.LocalReadAction, NarrationPrivacy.ReviewedNonSensitive);
            return engine;
        }

        internal TargetWindow NewTarget()
        {
            var target = new TargetWindow("练习窗口 " + (targets.Count + 1), 42 + targets.Count * 42);
            targets.Add(target);
            return target;
        }

        internal PanelUI Panel(bool preview = false)
        {
            var panel = new PanelUI(false, store, true, () => new List<Target> { Primary.Target });
            panels.Add(panel);
            panel.CheckWire(narrator, preview);
            panel.W.ShowActivated = panel.W.ShowInTaskbar = false;
            panel.W.WindowStartupLocation = WindowStartupLocation.Manual;
            panel.W.Left = -15000;
            panel.W.Top = -11000;
            panel.W.Show();
            Must(!panel.W.IsActive, "主面板意外激活");
            return panel;
        }

        internal void Select(PanelUI panel)
        {
            var picker = panel.Get<ComboBox>("Picker");
            picker.ItemsSource = new[] { Primary.Target };
            picker.SelectedItem = Primary.Target;
        }

        internal PanelUI Open(bool preview = false)
        {
            var panel = Panel(preview);
            Select(panel);
            Click(panel.Get<Button>("Companion"));
            return panel;
        }

        internal Capture AttachFlow(PanelUI panel, bool holdRelease = false,
            Func<TimeSpan, Action, IDisposable> schedule = null)
        {
            var capture = new Capture();
            captures.Add(capture);
            if (!holdRelease)
                capture.Release.TrySetResult(true);
            panel.FlowFactory = () => new VoiceFlow(_ => { Interlocked.Increment(ref capture.Opens); return capture; },
                schedule ?? ((delay, tick) => new Timer(_ => tick(), null, delay, Timeout.InfiniteTimeSpan)));
            return capture;
        }

        internal OneShot AttachOneShot(PanelUI panel)
        {
            var shot = new OneShot();
            oneShots.Add(shot);
            panel.VoiceFactory = () => new PilotVoice(_ => shot, TimeSpan.FromSeconds(20));
            return shot;
        }

        public void Dispose()
        {
            foreach (var capture in captures)
                capture.Release.TrySetResult(true);
            foreach (var shot in oneShots)
                shot.Release.TrySetResult(true);
            foreach (var engine in createdNarrations)
                engine.Release.TrySetResult(true);
            foreach (var panel in panels)
                if (PanelUI.CheckOpen(panel))
                    panel.W.Close();
            foreach (var target in targets)
                target.Window.Close();
            var frame = new DispatcherFrame();
            var watch = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(12) };
            timer.Tick += (_, __) =>
            {
                if (panels.All(panel => panel.CheckClean) || watch.Elapsed >= Deadline)
                    frame.Continue = false;
            };
            timer.Start();
            try
            {
                Dispatcher.PushFrame(frame);
            }
            finally { timer.Stop(); }
            Must(panels.All(panel => panel.CheckClean), "测试结束后仍有会话、输入占用、计时器或浮窗");
        }
    }

    sealed class Capture : PilotVoice.IContinuousRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = Signal();
        internal readonly TaskCompletionSource<bool> Finishing = Signal();
        internal readonly TaskCompletionSource<bool> Stopping = Signal();
        internal readonly TaskCompletionSource<bool> Release = Signal();
        internal int Opens, Disposals;
        private Action<string> segment;
        private Action<Exception> complete;
        public PilotVoice.InputMeter Meter
        {
            get; set;
        }

        public bool StartContinuous(Action<string> onSegment, Func<bool> canStart, Action<Exception> completed)
        {
            if (!canStart())
                return false;
            segment = onSegment;
            complete = completed;
            Started.TrySetResult(true);
            return true;
        }

        internal void Segment(string text) => segment(text);
        internal void End(Exception error = null) => complete(error);
        public void Finish() => Finishing.TrySetResult(true);
        public Task StopContinuousAsync()
        {
            Stopping.TrySetResult(true);
            return Release.Task;
        }
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    sealed class OneShot : PilotVoice.IRecognitionSession
    {
        internal readonly TaskCompletionSource<bool> Started = Signal();
        internal readonly TaskCompletionSource<bool> Cancelling = Signal();
        internal readonly TaskCompletionSource<bool> InDisposal = Signal();
        internal readonly TaskCompletionSource<bool> Release = Signal();
        Action<string> partial;
        Action<string, Exception> complete;

        public bool Start(bool hold, Action<string> onPartial, string[] hints, Func<bool> canStart, Action<string, Exception> completed)
        {
            if (!canStart())
                return false;
            partial = onPartial;
            complete = completed;
            Started.TrySetResult(true);
            return true;
        }

        internal void Partial(string text) => partial(text);
        internal void End(string text) => complete(text, null);
        public void Finish() => End("");
        public void Cancel()
        {
            Cancelling.TrySetResult(true);
            End("迟到终稿");
        }

        public void Dispose()
        {
            InDisposal.TrySetResult(true);
            Must(Release.Task.Wait(Deadline), "模拟识别器等待释放超时");
        }
    }

    sealed class FakeNarration : INarrationEngine
    {
        internal readonly TaskCompletionSource<bool> Speaking = Signal();
        internal readonly TaskCompletionSource<bool> Cancelled = Signal();
        internal readonly TaskCompletionSource<bool> Disposed = Signal();
        internal readonly TaskCompletionSource<bool> Release = Signal();
        internal string Text;
        readonly Action count;
        readonly bool autoFinish;

        internal FakeNarration(Action count, bool autoFinish = false)
        {
            this.count = count;
            this.autoFinish = autoFinish;
        }
        public bool Prepare(NarrationSettings settings) => true;
        public void Speak(string text, Action<NarrationResult> done)
        {
            Text = text;
            count();
            Speaking.TrySetResult(true);
            if (autoFinish)
                done(NarrationResult.Completed);
        }
        public void Cancel() => Cancelled.TrySetResult(true);
        public void Dispose()
        {
            if (!autoFinish)
                Must(Release.Task.Wait(Deadline), "模拟朗读器等待释放超时");
            Disposed.TrySetResult(true);
        }
    }

    internal sealed class TargetWindow
    {
        internal readonly Window Window;
        internal readonly Target Target;
        readonly TextBox field;
        internal int Clicks
        {
            get; private set;
        }
        internal string Value => field.Text;

        internal TargetWindow(string title, double offset)
        {
            var body = new StackPanel { Margin = new Thickness(12) };
            field = new TextBox { Text = "初始值", Height = 28 };
            System.Windows.Automation.AutomationProperties.SetName(field, "目的地");
            body.Children.Add(field);
            foreach (string label in new[] { "查询", "筛选", "方案", "方案" })
            {
                var button = new Button { Content = label, Height = 32 };
                button.Click += (_, __) => Clicks++;
                body.Children.Add(button);
            }

            Window = new Window
            {
                Title = title,
                Width = 300,
                Height = 235,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = offset,
                Top = offset,
                Content = body
            };
            Window.Show();
            Window.UpdateLayout();
            Must(!Window.IsActive, "自建目标意外激活");
            int pid = Process.GetCurrentProcess().Id;
            Target = new Target { H = new WindowInteropHelper(Window).Handle, Pid = pid, Start = Native.Start(pid), Exe = "自建测试", Title = title };
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int length, out int needed);
}

sealed partial class PanelUI
{
    internal Task PickForTest(IntPtr h, Func<IntPtr, Target> get, Func<IntPtr> active) => OpenAtShortcut(h, get, active);
    internal bool CloseForTest() => CloseShortcut();
    internal Window CheckCompanion => companion;
    internal TextBox CheckPhrase => phrase;
    internal string CheckTitle => talkTitle.Text;
    internal string CheckState => T("State").Text;
    internal TextBlock CheckRunNotice => talkRunNotice;
    internal void CheckSetLive(CancellationTokenSource connection)
    {
        liveCancel = connection;
        RefreshCompanion();
    }
    internal string CheckSpeech => talkSpeech.Text;
    internal bool CheckSpeechVisible => talkSpeech.IsVisible;
    internal string CheckReply => reply.Text;
    internal string CheckDraft => draftSpeech;
    internal bool CheckInSheet => InSheet;
    internal bool CheckLive => liveCancel != null;
    internal bool CheckListening => flow != null;
    internal bool CheckDictating => voiceCancel != null;
    internal bool CheckWorking => working;
    internal Session CheckTask => task;
    internal Narrator CheckSpeaker => speaker;
    internal static bool CheckOpen(PanelUI panel) => desks.Contains(panel);
    internal bool CheckClean => !CheckOpen(this) && companion == null && flow == null && voiceCancel == null &&
        liveCancel == null && talkReplay == null && heldPoll == null && recording != this && !poll.IsEnabled && !working && task == null;

    internal Task<VoiceFlowResult> CheckFlowResult =>
        ((TaskCompletionSource<VoiceFlowResult>)typeof(VoiceFlow)
            .GetField("completion", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(flow)).Task;

    internal Button CheckButton(string name)
    {
        if (name == "TalkMic")
            return talkMic;
        if (name == "TalkAction")
            return talkAct;
        if (name == "TalkRehearse")
            return talkRehearse;
        if (name == "TalkGuide")
            return talkHintButton;
        if (name == "TalkStop")
            return talkStop;
        if (name == "TalkReview")
            return talkReview;
        if (name == "Live")
            return talkLink;
        if (name == "DiscardDraft")
            return talkDiscard;
        if (name == "KeepDraft")
            return (Button)draftActions.Children[0];
        var border = (Border)companion.Content;
        var root = (DockPanel)border.Child;
        var bar = (DockPanel)root.Children[0];
        return bar.Children.OfType<Button>().Single(button => button.Name == name);
    }

    internal void CheckWire(NarrationCoordinator coordinator, bool preview)
    {
        typeof(PanelUI).GetField("speaker", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(this, new Narrator(coordinator));
        prefs.ReadStages = false;
        prefs.VoicePreview = preview;
        prefs.ReduceMotion = true;
        FlowFactory = () => throw new InvalidOperationException("测试必须注入连续语音识别");
        VoiceFactory = () => throw new InvalidOperationException("测试必须注入单次语音识别");
        C("Picture").IsChecked = false;
    }
}
