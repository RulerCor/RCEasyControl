using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;

// 仅通过 PrivateRun 运行。夹具回执使用编号和计数，报告不输出窗口内容或系统身份。
static partial class CompatibilityChecks
{
    const string Title = "后台兼容性夹具";
    const string BeforeText = "夹具初始正文";
    const string AfterText = "夹具替换正文\n第二行";
    const string A = "夹具甲", B = "夹具乙", BranchChild = "甲的子节点";
    const string ComboA = "下拉甲", ComboB = "下拉乙";
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly CancellationToken None = CancellationToken.None;
    static readonly List<string[]> Rows = new List<string[]>();
    static readonly WindowProcedure NativeHostProcedure = DefWindowProc;
    static int failures;

    static partial void RunDirectListMode(string[] args, ref int? exit);
    static partial void MakeDirectListFixture(FixtureView view, string family, ref bool handled);

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            RequirePrivateDesktop();
            if (args.Length == 2 && args[0] == "--fixture")
            {
                int exit = 0;
                var ui = new Thread(() =>
                {
                    try
                    {
                        RunFixture(args[1]);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine(error is CheckFailure ? error.Message : "夹具界面错误：" + error.GetType().Name);
                        exit = 1;
                    }
                });
                ui.SetApartmentState(ApartmentState.STA);
                ui.Start();
                ui.Join();
                return exit;
            }
            int? extraExit = null;
            RunDirectListMode(args, ref extraExit);
            if (extraExit.HasValue)
                return extraExit.Value;
            Check(args.Length == 0, "参数无效");
            Rows.Add(new[] { "用例", "夹具", "读取路径", "控件类型", "同名项目数", "发布动作", "操作路径", "模式", "实际结果",
                "确认次数", "独立状态回执", "哨兵焦点保持", "目标激活增量", "目标焦点事件增量",
                "目标线程获焦前后", "产品报告进入前台", "夹具鼠标移动消息增量", "夹具其他鼠标消息增量", "其他鼠标消息编号及发送标志", "夹具按键消息增量", "UIA提供者模式",
                "读取毫秒", "操作及回读毫秒", "判定" });
            try
            {
                using (var sentinel = new Fixture("焦点"))
                {
                    foreach (var family in new[] { "经典WinForms", "Win32", "WinForms", "WPF" })
                        using (var target = new Fixture(family))
                            RunFamily(sentinel, target);
                }
            }
            finally
            {
                File.WriteAllLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "compatibility.csv"),
                    Rows.Select(row => string.Join(",", row.Select(Csv))), new UTF8Encoding(true));
            }
            Console.WriteLine("兼容性矩阵共 {0} 行，{1} 行未通过。", Rows.Count - 1, failures);
            return failures == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error is CheckFailure ? error.Message : "测试运行器错误：" + error.GetType().Name);
            return 1;
        }
    }

    static string Csv(string text) => "\"" + (text ?? "").Replace("\"", "\"\"") + "\"";
    static string Number(long value) => value.ToString(Invariant);

    // 回执依次记录正文、组合框、树的选择、列表、滑杆、画布、按钮、密码框可见性和树的展开状态。
    // 独立记录窗口激活、控件焦点和窗口收到的鼠标消息。
    enum Field
    {
        Rich, Combo, Tree, List, Range, Canvas, Button, Password, Branch, Activation, Focus, Move, Mouse, LastMouse, MouseSendFlags, Key, Focused
    }

    sealed class Sample
    {
        internal readonly int[] Values;
        internal Sample(string line)
        {
            Values = line.Split(' ').Select(value => int.Parse(value, Invariant)).ToArray();
            Check(Values.Length == (int)Field.Focused + 1, "夹具回执长度无效");
        }
        internal int this[Field field] => Values[(int)field];
        internal bool Matches(Sample before, Field? changed, int value) =>
            Enumerable.Range(0, (int)Field.Activation).All(i =>
                Values[i] == ((Field)i == changed ? value : before.Values[i]));
    }

    sealed class Result
    {
        internal string Read = "", Kind = "", Matches = "", Op = "", Route = "", Outcome = "", Receipt = "", Sentinel = "",
            Activations = "", FocusEvents = "", TargetFocus = "", Foreground = "", Move = "", Mouse = "", MouseDetail = "",
            Key = "", Pattern = "", ReadTime = "", Time = "";
        internal int Approvals;

        internal void Observe(Sample before, Sample after, Sample sentinelBefore, Sample sentinelAfter,
            Field? changed, int value, Frame returned, bool allowFocusChange = false, bool allowButtonRelease = false)
        {
            Receipt = after.Matches(before, changed, value)
                ? changed.HasValue ? Number(before[changed.Value]) + "→" + Number(value) : "全部状态不变"
                : "状态与预期不符";
            int activations = after[Field.Activation] - before[Field.Activation];
            int focusEvents = after[Field.Focus] - before[Field.Focus];
            bool sentinelStable = sentinelBefore[Field.Focused] == 1 && sentinelAfter[Field.Focused] == 1 &&
                sentinelBefore[Field.Focus] == sentinelAfter[Field.Focus] &&
                sentinelBefore[Field.Activation] == sentinelAfter[Field.Activation];
            Sentinel = sentinelStable ? "是" : sentinelBefore[Field.Focused] == 1 ? "否" : "无基线";
            Activations = Number(activations);
            FocusEvents = Number(focusEvents);
            TargetFocus = Number(before[Field.Focused]) + "→" + Number(after[Field.Focused]);
            Foreground = returned == null ? "" : returned.FocusChanged ? "是" : "否";
            int Delta(Field field) => after[field] - before[field] + sentinelAfter[field] - sentinelBefore[field];
            Move = Number(Delta(Field.Move));
            Mouse = Number(Delta(Field.Mouse));
            if (after[Field.Mouse] != before[Field.Mouse])
                MouseDetail = "0x" + after[Field.LastMouse].ToString("X4", Invariant) + "/" + Number(after[Field.MouseSendFlags]);
            Key = Number(Delta(Field.Key));
            Check(after.Matches(before, changed, value), "独立状态回执不符 " + string.Join("，",
                Enumerable.Range(0, (int)Field.Activation)
                    .Where(i => after.Values[i] != ((Field)i == changed ? value : before.Values[i]))
                    .Select(i => ((Field)i).ToString() + " " + before.Values[i] + "→" + after.Values[i])));
            if (!allowFocusChange)
            {
                Check(activations == 0 && focusEvents == 0 && before[Field.Focused] == after[Field.Focused] &&
                    returned?.FocusChanged != true, "目标焦点有变化");
                Check(sentinelBefore[Field.Focused] == 1 && sentinelStable, "哨兵未保持焦点");
            }
            bool release = allowButtonRelease && after[Field.Mouse] - before[Field.Mouse] == 1 &&
                sentinelBefore[Field.Mouse] == sentinelAfter[Field.Mouse] && after[Field.LastMouse] == 0x0202 && after[Field.MouseSendFlags] == 0;
            Check(Delta(Field.Move) == 0 && (Delta(Field.Mouse) == 0 || release), "夹具收到非预期鼠标消息");
            Check(Delta(Field.Key) == 0, "夹具收到按键消息");
        }
    }

    static void RunFamily(Fixture sentinel, Fixture target)
    {
        using (var sessions = new Sessions(target.Target))
        {
            if (target.Family == "经典WinForms")
            {
                ActCase(sentinel, target, sessions.Strict, "普通按钮", "按下", "Button", "press", Field.Button, 1, "", "定向");
                return;
            }
            if (target.Family == "WinForms")
            {
                ActCase(sentinel, target, sessions.Strict, "普通按钮", "按下", "Button", "press", Field.Button, 1, "", "定向");
                Rejection(sentinel, target, sessions.Strict, "拒绝确认", "拒绝确认", 1, frame => Click(frame), approve: false);
                Rejection(sentinel, target, sessions.Strict, "旧观察失效", "观察失效", 0, frame => Click(frame), refresh: true);
                Row(target, "画面权限", "仅后台", result =>
                {
                    var before = target.Read();
                    var other = sentinel.Read();
                    Expect(() => sessions.Strict.Read(true, false, None).GetAwaiter().GetResult(), "窗口画面尚未授权");
                    result.Outcome = "未授权画面";
                    result.Observe(before, target.Read(), other, sentinel.Read(), null, 0, null);
                });
                Row(target, "授权结束", "仅后台", result =>
                {
                    var before = target.Read();
                    var other = sentinel.Read();
                    var revoked = new Session(target.Target, true, false, false, false);
                    Frame frame;
                    try
                    {
                        frame = Read(revoked);
                    }
                    finally { revoked.End(); }
                    var action = Click(frame);
                    Describe(result, frame, frame.View.items.Single(item => item.id == action.id));
                    Expect(() => revoked.Act(frame, action, null, false, _ =>
                    {
                        result.Approvals++;
                        return Task.FromResult(true);
                    }, None).GetAwaiter().GetResult(), "取消");
                    Expect(() => Read(revoked), "取消");
                    result.Outcome = "已撤销，读取和操作取消";
                    result.Observe(before, target.Read(), other, sentinel.Read(), null, 0, null);
                    Check(result.Approvals == 0, "撤销后仍进入操作确认");
                });
            }

            ActCase(sentinel, target, sessions.Strict, "富文本替换", target.Family == "Win32" ? "富文本编辑框" : "富文本",
                null, "set", Field.Rich, 1, AfterText, target.Family == "Win32" ? "定向" : "无动作");
            Rejection(sentinel, target, sessions.Strict, "后台拒绝展开组合框", "已按仅后台要求暂停", 0,
                frame => ExpansionStep(frame, "ComboBox", null, "展开"));
            Rejection(sentinel, target, sessions.Strict, "后台拒绝收起树节点", "已按仅后台要求暂停", 0,
                frame => ExpansionStep(frame, "TreeItem", A, "收起"));
            ExpansionCase(sentinel, target, sessions.Compatible, "ComboBox", null, "展开", Field.Combo, 0, 10);
            ExpansionCase(sentinel, target, sessions.Compatible, "ComboBox", null, "收起", Field.Combo, 10, 0);
            ExpansionCase(sentinel, target, sessions.Compatible, "TreeItem", A, "展开", Field.Branch, 0, 1);
            ExpansionCase(sentinel, target, sessions.Compatible, "TreeItem", A, "收起", Field.Branch, 1, 0);
            if (target.Family == "WPF")
                ExpansionRunbook(sentinel, target, sessions.Compatible);
            ActCase(sentinel, target, sessions.Strict, "选择树节点", B, "TreeItem",
                "select", Field.Tree, 1, "", "辅助功能");
            ActCase(sentinel, target, sessions.Compatible, "选择树节点", B, "TreeItem",
                "select", Field.Tree, 1, "", "辅助功能");
            ActCase(sentinel, target, sessions.Strict, "选择列表项", B, null,
                "select", Field.List, 1, "", "辅助功能");
            ActCase(sentinel, target, sessions.Compatible, "选择列表项", B, null,
                "select", Field.List, 1, "", "辅助功能");
            ActCase(sentinel, target, sessions.Strict, "调整滑杆", null, "Slider",
                "range", Field.Range, 70, "70", "辅助功能");
            ActCase(sentinel, target, sessions.Compatible, "调整滑杆", null, "Slider",
                "range", Field.Range, 70, "70", "辅助功能");

            try
            {
                Check(target.Ask("open-combo") == "ok", "无法展开夹具组合框");
                OpenComboCase(sentinel, target, sessions.Compatible);
            }
            finally { target.Ask("close-combo"); }

            if (target.Family == "WPF")
            {
                ExpansionGuards(sentinel, target, sessions.Compatible);
                ExpansionSelectionChange(sentinel, target, sessions.Compatible);
                AutomaticPreview(sentinel, target, "Slider");
                AutomaticPreview(sentinel, target, "TreeItem");
                AutomaticPreview(sentinel, target, "Expansion");
                ActCase(sentinel, target, sessions.Compatible, "自绘画布", "画布内部按钮", null,
                    "press", Field.Canvas, 1, "", "未识别");
                ActCase(sentinel, target, sessions.Compatible, "自绘区旁的语义按钮", "语义按钮", "Button",
                    "press", Field.Button, 1, "", "辅助功能");
                Rejection(sentinel, target, sessions.Compatible, "确认时出现密码框", "密码保护", 1,
                    frame => ExpansionStep(frame, "TreeItem", A, "展开"), introducePassword: true);
            }
            else
                target.Ask("password");

            Row(target, "含密码框的窗口", "仅后台", result =>
            {
                var before = target.Read();
                var other = sentinel.Read();
                Check(before[Field.Password] == 1, "密码夹具尚未显示");
                Expect(() => Read(sessions.Strict), Desktop.Password);
                result.Outcome = "整窗拒绝读取";
                result.Observe(before, target.Read(), other, sentinel.Read(), null, 0, null);
            });
        }
    }

    static Step ExpansionStep(Frame frame, string kind, string name, string verb, bool named = false)
    {
        var item = frame.View.items.Single(i => i.kind == kind && (name == null || i.ExpansionName == name));
        string selector = named ? "「" + item.ExpansionName + "」" : "#" + Number(item.id);
        var command = Instruction.Compile(verb + " " + selector).Single();
        var action = Desktop.Parse(frame.View, command.source);
        Check(action.id == item.id && action.ExpansionVerb == verb, "指令识别了其他动作或控件");
        return action;
    }

    static void ExpansionCase(Fixture sentinel, Fixture target, Session session, string kind, string name, string verb,
        Field field, int initial, int desired)
    {
        Row(target, (field == Field.Branch ? "树节点" : "组合框") + verb + (initial == desired ? "（已达到）" : ""), "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            Check(before[field] == initial, "夹具初始状态不符");
            var frame = Read(session);
            var step = ExpansionStep(frame, kind, name, verb, named: verb == "收起");
            var item = frame.View.items.Single(i => i.id == step.id);
            Describe(result, frame, item);
            result.Op = step.op;
            result.Route = "辅助功能";
            result.Pattern = ProviderPatterns(item);
            Check(result.Pattern.Contains("ExpandCollapse") && !item.IsDirect(step.op), "展开能力或路由不符");
            Check(item.expansion == (initial == 0 ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded), "初次读取的状态不符");
            var clock = Stopwatch.StartNew();
            var returned = session.Act(frame, step, null, false, review =>
            {
                result.Approvals++;
                Check(review.Control == item && review.Snapshot == frame && review.Message.Contains(verb + " #" + item.id) &&
                    review.Message.Contains(item.ExpansionLabel) && review.Warning.Contains("辅助功能"), "缺少动作、状态或风险确认");
                return Task.FromResult(true);
            }, None).GetAwaiter().GetResult();
            result.Time = Number(clock.ElapsedMilliseconds);
            Check(result.Approvals == 1 && session.Last == returned && session.StopWarning == null && returned.View.token != frame.View.token,
                "确认与读回绑定不符");
            var readBack = returned.View.items.Single(i => i.rid == item.rid);
            Check(readBack.op == item.op && readBack.expansion == step.ExpectedExpansion, "主动作或读回的状态不符");
            if (initial != desired)
                Check(returned.Changed.Any(change => change.Contains(readBack.ExpansionLabel)), "本地状态变更缺少回读记录");
            result.Outcome = initial == desired ? "状态已核实" : "已执行并核实";
            // 两处标准 Win32 控件在 UIA 调用期间收到过单个 WM_LBUTTONUP。仍校验按下、移动、按键和哨兵消息。
            bool allowButtonRelease = target.Family == "Win32" &&
                (field == Field.Combo && step.op == "collapse" || field == Field.Branch && step.op == "expand");
            result.Observe(before, target.Wait(field, desired), other, sentinel.Read(), field, desired, returned,
                allowFocusChange: true, allowButtonRelease: allowButtonRelease);
        });
    }

    static void ExpansionGuards(Fixture sentinel, Fixture target, Session session)
    {
        Rejection(sentinel, target, session, "拒绝展开确认", "拒绝确认", 1,
            frame => ExpansionStep(frame, "TreeItem", A, "展开"), approve: false);
        Rejection(sentinel, target, session, "旧观察不能展开", "观察失效", 0,
            frame => ExpansionStep(frame, "TreeItem", A, "展开"), refresh: true);
        ExpansionCase(sentinel, target, session, "TreeItem", A, "收起", Field.Branch, 0, 0);
        Row(target, "展开目标与权限检查", "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            var frame = Read(session);
            var leaf = frame.View.items.Single(i => i.kind == "TreeItem" && i.ExpansionName == B);
            Check(!leaf.expansion.HasValue, "叶节点被发布为可展开");
            Expect(() => Desktop.Parse(frame.View, "展开 #" + leaf.id), "没找到支持展开或收起");
            var step = ExpansionStep(frame, "TreeItem", A, "展开");
            var original = frame.View.items.Single(i => i.id == step.id);
            var collision = new View { items = new List<Item> { original, new Item { id = 99, name = A, expansion = original.expansion } } };
            Expect(() => Desktop.Parse(collision, "展开 " + A), "匹配到多个控件");
            step.text = "多余参数";
            Expect(() => Desktop.ResolveSnapshot(frame.View, step), "无需输入内容");
            step.text = "";
            Expect(() => session.Act(frame, step, null, false, null, None).GetAwaiter().GetResult(), "需要逐步确认");
            result.Outcome = "已拒绝无效目标及未确认动作";
            result.Observe(before, target.Read(), other, sentinel.Read(), null, 0, null);
        });
        Row(target, "确认后复核展开状态", "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            var frame = Read(session);
            var step = ExpansionStep(frame, "TreeItem", A, "展开");
            try
            {
                Expect(() => session.Act(frame, step, null, false, _ =>
                {
                    result.Approvals++;
                    Check(target.Ask("open-branch") == "ok", "无法改变夹具树状态");
                    return Task.FromResult(true);
                }, None).GetAwaiter().GetResult(), "界面有变动");
                Check(result.Approvals == 1 && session.StopWarning == null && session.Last == null,
                    "复核拒绝后留下投递标记或旧观察");
                result.Outcome = "取消投递";
                result.Observe(before, target.Read(), other, sentinel.Read(), Field.Branch, 1, null);
            }
            finally { target.Ask("close-branch"); }
        });
    }

    static void ExpansionSelectionChange(Fixture sentinel, Fixture target, Session session)
    {
        Row(target, "展开触发选择变动后停止脚本", "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            Check(before[Field.Tree] == 1 && before[Field.Branch] == 0, "选择变动初始状态不符");
            Check(target.Ask("select-on-expand") == "ok", "无法设置展开联动");
            try
            {
                var task = new Runbook
                {
                    Scope = session,
                    TaskText = "展开 " + A + "\n点击 语义按钮",
                    Note = _ => { },
                    Phase = _ => { },
                    Show = _ => { },
                    Highlight = (_, __, ___) => { },
                    Ask = review =>
                    {
                        result.Approvals++;
                        Check(review.Warning.Contains("选中项变化") && review.Message.Contains("展开"), "缺少展开选择变动提示");
                        return Task.FromResult(true);
                    }
                };
                Expect(() => task.Start(None).GetAwaiter().GetResult(), "树的选中项已变化");
                var after = target.Read();
                Check(result.Approvals == 1 && after[Field.Branch] == 1 && after[Field.Tree] == 0 &&
                    session.StopWarning != null && session.Last == null, "检测选择变动后未暂停并撤销旧观察");
                var expanded = new Sample(string.Join(" ", before.Values.Select((v, k) => k == (int)Field.Branch ? 1 : v)));
                result.Observe(expanded, after, other, sentinel.Read(), Field.Tree, 0, null, allowFocusChange: true);
                result.Receipt = "展开 0→1，原选择 1→0，后续点击 0 次";
                result.Outcome = "已投递，选择改变，停止后续操作";
            }
            finally { target.Ask("close-branch"); }
        });
    }

    static void ExpansionRunbook(Fixture sentinel, Fixture target, Session session)
    {
        Row(target, "树节点脚本展开、核对、收起", "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            var task = new Runbook
            {
                Scope = session,
                TaskText = "展开 " + A + "\n核对 " + BranchChild + "\n收起 " + A,
                Note = _ => { },
                Phase = _ => { },
                Show = _ => { },
                Highlight = (_, __, ___) => { },
                Ask = review =>
                {
                    result.Approvals++;
                    string verb = result.Approvals == 1 ? "展开" : "收起";
                    Check(review.Message.Contains(verb + " #") && review.Control.ExpansionName == A,
                        "脚本的逐步确认绑定不符");
                    return Task.FromResult(true);
                }
            };
            task.Start(None).GetAwaiter().GetResult();
            Check(task.Steps == 2 && result.Approvals == 2 && session.Last != null && !session.Last.Has(BranchChild),
                "脚本未依序执行并读回");
            result.Outcome = "已分别确认和核实";
            result.Observe(before, target.Read(), other, sentinel.Read(), null, 0, session.Last, allowFocusChange: true);
        });
    }

    static void AutomaticPreview(Fixture sentinel, Fixture target, string kind)
    {
        Row(target, kind == "Expansion" ? "展开树节点的前台提示" : kind == "TreeItem" ? "选择树节点的前台提示" : "自动模式前台提示", "自动", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            var automatic = new Session(target.Target, false, false, false, false, mode: InputPolicy.Automatic);
            try
            {
                var frame = Read(automatic);
                var item = kind == "Expansion" ? frame.View.items.Single(control => control.kind == "TreeItem" && control.ExpansionName == A) :
                    frame.View.items.First(control => control.kind == kind);
                Describe(result, frame, item);
                var action = kind == "Expansion" ? ExpansionStep(frame, "TreeItem", A, "展开") :
                    Desktop.Parse(frame.View, kind == "TreeItem" ?
                    "选择 #" + Number(item.id) : "调节 #" + Number(item.id) + " 40");
                Expect(() => automatic.Act(frame, action, null, false, review =>
                {
                    result.Approvals++;
                    Check(review.Control == item && review.Snapshot == frame && review.Title.Contains("前台") &&
                        review.Warning.Contains("松开键鼠"), "缺少前台协作确认提示");
                    return Task.FromResult(false);
                }, None).GetAwaiter().GetResult(), "拒绝确认");
                result.Outcome = "提示前台协作，拒绝确认";
                result.Observe(before, target.Read(), other, sentinel.Read(), null, 0, null);
                Check(result.Approvals == 1, "自动模式确认次数不符");
            }
            finally { automatic.End(); }
        });
    }

    static void OpenComboCase(Fixture sentinel, Fixture target, Session session)
    {
        Row(target, "选择已展开的下拉项", "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            Check(before[Field.Combo] == 10, "夹具组合框未保持展开");
            var frame = Read(session);
            Check(!frame.View.truncated && !frame.View.classic, "下拉项读取路径不符");
            var items = frame.View.items.Where(item => item.name == ComboB).ToArray();
            var selectable = items.Where(item => item.op == "select").ToArray();
            var selection = selectable.Length == 1 ? selectable[0] : null;
            Describe(result, frame, selection ?? items.FirstOrDefault());
            result.Matches = Number(items.Length);
            result.Kind = string.Join("、", items.Select(item => item.kind).Distinct().OrderBy(kind => kind, StringComparer.Ordinal));
            const string command = "选择 「" + ComboB + "」";
            if (selection == null)
            {
                if (selectable.Length > 1)
                    result.Route = "多个同名选择动作";
                Expect(() => Desktop.Parse(frame.View, command), selectable.Length > 1 ? "匹配到多个控件" : "没找到可操作");
                result.Outcome = items.Length == 0 ? "未投影，无语义操作" : "按名选择被拒绝";
                var rejected = target.Read();
                Check(rejected[Field.Combo] % 10 == 0, "拒绝后下拉项发生变化");
                result.Observe(before, rejected, other, sentinel.Read(), Field.Combo, rejected[Field.Combo], null,
                    allowFocusChange: rejected[Field.Combo] == 0);
                return;
            }

            var action = Desktop.Parse(frame.View, command);
            Check(selection.id == action.id, "下拉项动作目标不符");
            var clock = Stopwatch.StartNew();
            Frame returned;
            try
            {
                returned = session.Act(frame, action, null, false, review =>
                {
                    result.Approvals++;
                    Check(review.Control == selection && review.Snapshot == frame, "下拉项确认绑定不符");
                    return Task.FromResult(true);
                }, None).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error.GetType() == typeof(Exception) &&
                (error.Message == "界面有变动，已取消本步。请重新观察。" ||
                 error.Message == "窗口或控件已变化，请重新读取窗口。"))
            {
                // 弹层的项目身份会在读取和投递的复核之间变化。校验产品已取消，并且未选择另一项。
                var rejected = target.Read();
                result.Time = Number(clock.ElapsedMilliseconds);
                result.Outcome = "复核发现界面变动，已取消";
                Check(result.Approvals == 1 && rejected[Field.Combo] % 10 == 0, "取消后的确认或下拉项状态不符");
                result.Observe(before, rejected, other, sentinel.Read(), Field.Combo, rejected[Field.Combo], null,
                    allowFocusChange: true);
                return;
            }
            var after = target.Wait(Field.Combo, 1, 11);
            result.Time = Number(clock.ElapsedMilliseconds);
            Check(after[Field.Combo] == 1 || after[Field.Combo] == 11, "下拉项未选中");
            Check(result.Approvals == 1 && session.Last == returned && returned.View.token != frame.View.token, "下拉项回读不符");
            result.Outcome = "已执行并核实";
            result.Observe(before, after, other, sentinel.Read(), Field.Combo, after[Field.Combo], returned,
                allowFocusChange: !selection.direct);
            result.Pattern = ProviderPatterns(selection);
        });
    }

    sealed class Sessions : IDisposable
    {
        internal readonly Session Strict, Compatible;
        internal Sessions(Target target)
        {
            Strict = new Session(target, true, false, false, false);
            Compatible = new Session(target, false, false, false, false);
        }
        public void Dispose()
        {
            Strict.End();
            Compatible.End();
        }
    }

    static void Row(Fixture target, string id, string mode, Action<Result> check)
    {
        var result = new Result();
        string verdict = "通过";
        try
        {
            RequirePrivateDesktop();
            check(result);
        }
        catch (Exception error)
        {
            failures++;
            verdict = error is CheckFailure ? error.Message : "异常：" + error.GetType().Name;
            Console.WriteLine("{0} / {1} / {2}：{3}", target.Family, id, mode, verdict);
        }
        Rows.Add(new[] { id, target.Family, result.Read, result.Kind, result.Matches, result.Op, result.Route, mode,
            result.Outcome, Number(result.Approvals), result.Receipt, result.Sentinel, result.Activations,
            result.FocusEvents, result.TargetFocus, result.Foreground, result.Move, result.Mouse, result.MouseDetail, result.Key, result.Pattern,
            result.ReadTime, result.Time, verdict });
    }

    static Frame Read(Session session) => session.Read(false, false, None).GetAwaiter().GetResult();

    static void Describe(Result result, Frame frame, Item item)
    {
        result.Read = frame.View.classic ? "经典窗体" : "UIA";
        result.ReadTime = Number(frame.Elapsed);
        result.Kind = item?.kind ?? "";
        result.Op = item?.op ?? "";
        result.Route = item == null ? "未识别" : string.IsNullOrEmpty(item.op) ? "无动作" : item.direct ? "定向" : "辅助功能";
    }

    static string ProviderPatterns(Item item)
    {
        if (item?.node == null)
            return "";
        var patterns = item.node.GetSupportedPatterns();
        return string.Join("、", new[]
        {
            TextPattern.Pattern, ValuePattern.Pattern, ExpandCollapsePattern.Pattern, SelectionItemPattern.Pattern,
            RangeValuePattern.Pattern, InvokePattern.Pattern
        }.Where(patterns.Contains).Select(pattern => pattern.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "")));
    }

    static void ActCase(Fixture sentinel, Fixture target, Session session, string id, string name, string kind,
        string verb, Field field, int value, string text, string expectedRoute)
    {
        Row(target, id, session.Strict ? "仅后台" : "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            var frame = Read(session);
            var candidates = frame.View.items.Where(item =>
                (kind == null || item.kind == kind) &&
                (name == null || item.name == name ||
                 verb == "select" && item.name == name + " [已选]") &&
                (field != Field.List || item.kind == "ListItem" || item.kind == "DataItem")).ToArray();
            Check(candidates.Length <= 1, "投影匹配到多个控件");
            var item = candidates.SingleOrDefault();
            Describe(result, frame, item);
            if (name != null)
                result.Matches = Number(candidates.Length);
            if (target.Family == "经典WinForms")
                Check(frame.View.classic, "未走经典窗体读取");
            else
                Check(!frame.View.classic, "混合控件窗体未走 UIA 读取");
            Check(!frame.View.truncated, "控件树被截断");
            Check(result.Route == expectedRoute, "路径与预期不符");
            if (item == null)
            {
                Expect(() => Desktop.Parse(frame.View, "点击 「" + name + "」"), "没找到可操作");
                result.Outcome = "未投影，无语义操作";
                result.Observe(before, target.Read(), other, sentinel.Read(), null, 0, null);
                return;
            }
            var step = verb == "select" && item.op == "select" ? Desktop.Parse(frame.View, "选择 #" + Number(item.id)) :
                new Step { id = item.id, op = verb, text = text };
            var clock = Stopwatch.StartNew();
            Frame returned = null;
            string denial = result.Route == "无动作" ? "不匹配" :
                session.Strict && !item.direct ? "已按仅后台要求暂停" : null;
            Func<Frame> apply = () => session.Act(frame, step, null, false, review =>
            {
                result.Approvals++;
                Check(review.Snapshot == frame && review.Control == item, "确认绑定不符");
                if (field == Field.Rich)
                    Check(review.Warning.Contains("格式"), "缺少富文本格式提示");
                return Task.FromResult(true);
            }, None).GetAwaiter().GetResult();
            Sample after;
            if (denial != null)
            {
                Expect(() => apply(), denial);
                result.Outcome = result.Route == "无动作" ? "已读取，动作拒绝" : "仅后台拒绝辅助功能";
                after = target.Read();
            }
            else
            {
                Check(item.op == verb, "发布动作与预期不符");
                Check(before[field] != value, "操作前已是目标值");
                returned = apply();
                Check(session.Last == returned && returned.View.token != frame.View.token, "缺少新观察回执");
                after = target.Wait(field, value);
                if (verb == "select")
                    Check(returned.View.items.Any(control => control.rid == item.rid && control.name == name + " [已选]"),
                        "操作后读取缺少该项的已选状态");
                result.Outcome = "已执行并核实";
            }
            result.Time = Number(clock.ElapsedMilliseconds);
            result.Observe(before, after, other, sentinel.Read(), denial == null ? field : (Field?)null, value, returned,
                allowFocusChange: returned != null && !item.direct);
            Check(result.Approvals == (denial == null ? 1 : 0), "确认次数不符");
            result.Pattern = ProviderPatterns(item);
        });
    }

    static Step Click(Frame frame, string name = "按下") =>
        new Step { id = frame.View.items.Single(item => item.name == name && item.op == "press").id, op = "press" };

    static void Rejection(Fixture sentinel, Fixture target, Session session, string id, string reason,
        int approvals, Func<Frame, Step> step, bool approve = true, bool refresh = false, bool introducePassword = false)
    {
        Row(target, id, session.Strict ? "仅后台" : "兼容", result =>
        {
            var before = target.Read();
            var other = sentinel.Read();
            var frame = Read(session);
            var action = step(frame);
            Describe(result, frame, frame.View.items.Single(item => item.id == action.id));
            if (refresh)
                Read(session);
            Expect(() => session.Act(frame, action, null, false, _ =>
            {
                result.Approvals++;
                if (introducePassword)
                    target.Ask("password");
                return Task.FromResult(approve);
            }, None).GetAwaiter().GetResult(), reason);
            result.Outcome = reason;
            result.Observe(before, target.Read(), other, sentinel.Read(), introducePassword ? Field.Password : (Field?)null, 1, null);
            Check(result.Approvals == approvals, "确认次数不符");
        });
    }

    static void Expect(Action action, string reason)
    {
        try
        {
            action();
        }
        catch (OperationCanceledException) when (reason == "拒绝确认" || reason == "取消") { return; }
        catch (Exception error) when (!(error is CheckFailure) && error.Message.Contains(
            reason == "观察失效" ? "重新读取" : reason == "密码保护" ? Desktop.Password : reason))
        {
            return;
        }
        throw new CheckFailure("预期拒绝未发生：" + reason);
    }

    sealed class CheckFailure : Exception
    {
        internal CheckFailure(string message) : base(message) { }
    }
    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new CheckFailure(message);
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly string Family;
        internal readonly Target Target;

        internal Fixture(string family)
        {
            Family = family;
            child = Process.Start(new ProcessStartInfo(typeof(CompatibilityChecks).Assembly.Location, "--fixture " + family)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            });
            try
            {
                var hwnd = new IntPtr(long.Parse(Line(), Invariant));
                Target = new Target { H = hwnd, Pid = child.Id, Start = Native.Start(child.Id), Title = Title, Exe = "CompatibilityChecks" };
                Target.Check();
            }
            catch { Dispose(); throw; }
        }

        string Line()
        {
            var line = child.StandardOutput.ReadLineAsync();
            Check(line.Wait(8000) && line.Result != null, "夹具没有按时回复");
            return line.Result;
        }

        internal string Ask(string command)
        {
            child.StandardInput.WriteLine(command);
            child.StandardInput.Flush();
            return Line();
        }

        internal Sample Read() => new Sample(Ask("read"));

        internal Sample Wait(Field field, int value, int? alternate = null)
        {
            var timer = Stopwatch.StartNew();
            Sample receipt;
            do
            {
                receipt = Read();
                if (receipt[field] == value || receipt[field] == alternate)
                    return receipt;
                Thread.Sleep(20);
            } while (timer.ElapsedMilliseconds < 850);
            return receipt;
        }

        public void Dispose()
        {
            using (child)
            {
                if (child.HasExited)
                    return;
                child.StandardInput.Close();
                if (!child.WaitForExit(1500))
                {
                    child.Kill();
                    child.WaitForExit(1500);
                }
            }
        }
    }


    sealed class FixtureView
    {
        internal IntPtr Handle;
        internal int Activations, FocusEvents, MouseMoves, MouseMessages, LastMouseMessage, MouseSendFlags, KeyMessages, Clicks;
        internal Func<int>[] ReadState;
        internal Func<bool> HasFocus = () => GetFocus() != IntPtr.Zero;
        internal Action ShowPassword;
        internal Action<bool> ShowCombo;
        internal Func<string, string> ListCommand = null;
        internal Action<bool> ShowBranch;
        internal bool SelectOnExpand;
        readonly List<WindowMonitor> monitors = new List<WindowMonitor>();

        internal void Monitor(params IntPtr[] handles)
        {
            foreach (var handle in handles)
                monitors.Add(new WindowMonitor(handle, this));
        }

        internal string Receipt()
        {
            var values = ReadState.Select(read => read()).Concat(new[]
            {
                Activations, FocusEvents, MouseMoves, MouseMessages, LastMouseMessage, MouseSendFlags, KeyMessages, HasFocus() ? 1 : 0
            });
            return string.Join(" ", values.Select(value => Number(value)));
        }
    }

    sealed class WindowMonitor : Forms.NativeWindow
    {
        readonly FixtureView view;
        internal WindowMonitor(IntPtr handle, FixtureView view)
        {
            this.view = view;
            AssignHandle(handle);
        }
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0x0006 && (message.WParam.ToInt64() & 0xffff) != 0)
                view.Activations++;
            if (message.Msg == 0x0007 || message.Msg == 0x0008)
                view.FocusEvents++;
            if (message.Msg == 0x0200)
                view.MouseMoves++;
            if (message.Msg >= 0x0201 && message.Msg <= 0x020e)
            {
                view.MouseMessages++;
                view.LastMouseMessage = message.Msg;
                view.MouseSendFlags = InSendMessageEx(IntPtr.Zero);
            }
            if (message.Msg >= 0x0100 && message.Msg <= 0x0109)
                view.KeyMessages++;
            base.WndProc(ref message);
        }
    }

    static void RunFixture(string family)
    {
        RequirePrivateDesktop();
        var dispatcher = Dispatcher.CurrentDispatcher;
        var fixture = new FixtureView();
        switch (family)
        {
            case "焦点":
                MakeSentinel(fixture);
                break;
            case "经典WinForms":
                MakeSimpleForms(fixture);
                break;
            case "Win32":
                MakeWin32(fixture);
                break;
            case "WinForms":
                MakeForms(fixture);
                break;
            case "WPF":
                MakeWpf(fixture);
                break;
            default:
                bool handled = false;
                MakeDirectListFixture(fixture, family, ref handled);
                Check(handled, "未知夹具");
                break;
        }
        Console.WriteLine(Number(fixture.Handle.ToInt64()));
        var pipe = new Thread(() =>
        {
            try
            {
                string command;
                while ((command = Console.ReadLine()) != null)
                {
                    string request = command;
                    Console.WriteLine(dispatcher.Invoke(() =>
                    {
                        RequirePrivateDesktop();
                        if (request == "password")
                        {
                            fixture.ShowPassword();
                            return "ok";
                        }
                        if (request == "open-combo" || request == "close-combo")
                        {
                            fixture.ShowCombo(request == "open-combo");
                            return "ok";
                        }
                        if (request == "open-branch" || request == "close-branch")
                        {
                            fixture.ShowBranch(request == "open-branch");
                            return "ok";
                        }
                        if (request == "select-on-expand")
                        {
                            fixture.SelectOnExpand = true;
                            return "ok";
                        }
                        if (request == "read")
                            return fixture.Receipt();
                        Check(fixture.ListCommand != null, "未知夹具指令");
                        return fixture.ListCommand(request);
                    }, DispatcherPriority.Background));
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error is CheckFailure ? error.Message : "夹具通信错误：" + error.GetType().Name);
            }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        })
        {
            IsBackground = true
        };
        pipe.Start();
        Dispatcher.Run();
        GC.KeepAlive(fixture);
    }

    sealed class FixtureForm : Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    static FixtureForm FormWindow() => new FixtureForm
    {
        Text = Title,
        StartPosition = Forms.FormStartPosition.Manual,
        Location = new Point(30, 30),
        ClientSize = new Size(540, 365)
    };

    static void MakeSentinel(FixtureView view)
    {
        var host = FormWindow();
        var field = new Forms.TextBox { Text = "焦点哨兵", Width = 180 };
        host.Controls.Add(field);
        host.Show();
        view.Handle = host.Handle;
        view.Monitor(host.Handle, field.Handle);
        // 只为同一隔离桌面、同一自建线程的控件建立焦点基线。
        SetActiveWindow(host.Handle);
        SetFocus(field.Handle);
        view.HasFocus = () => GetFocus() == field.Handle;
        view.ReadState = Enumerable.Repeat<Func<int>>(() => 0, (int)Field.Activation).ToArray();
    }

    static int TextState(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (text == BeforeText)
            return 0;
        if (text == AfterText)
            return 1;
        return 2;
    }

    static void MakeSimpleForms(FixtureView view)
    {
        var form = FormWindow();
        var button = new Forms.Button { Text = "按下", Bounds = new Rectangle(15, 12, 120, 28) };
        button.Click += (_, __) => view.Clicks++;
        form.Controls.Add(button);
        form.Show();
        view.Handle = form.Handle;
        view.Monitor(form.Handle, button.Handle);
        view.ReadState = new Func<int>[]
        {
            () => 0, () => 0, () => 0, () => 0, () => 0, () => 0, () => view.Clicks, () => 0, () => 0
        };
    }

    static void MakeForms(FixtureView view)
    {
        Forms.Application.EnableVisualStyles();
        var form = FormWindow();
        var rich = new Forms.RichTextBox { AccessibleName = "富文本", Bounds = new Rectangle(15, 12, 246, 96), Text = BeforeText };
        rich.SelectAll();
        using (var bold = new Font(rich.Font, FontStyle.Bold))
            rich.SelectionFont = bold;
        rich.Select(0, 0);
        var combo = new Forms.ComboBox
        {
            AccessibleName = "组合框",
            DropDownStyle = Forms.ComboBoxStyle.DropDownList,
            Bounds = new Rectangle(15, 123, 246, 28)
        };
        combo.Items.AddRange(new object[] { ComboA, ComboB });
        combo.SelectedIndex = 0;
        var tree = new Forms.TreeView { AccessibleName = "树", Bounds = new Rectangle(15, 160, 246, 116) };
        var branch = tree.Nodes.Add(A);
        branch.Nodes.Add(BranchChild);
        var leaf = tree.Nodes.Add(B);
        tree.SelectedNode = branch;
        var list = new Forms.ListView
        {
            AccessibleName = "浏览列表",
            View = Forms.View.Details,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = false,
            Bounds = new Rectangle(280, 12, 245, 140)
        };
        list.Columns.Add("项目", 205);
        var first = list.Items.Add(A);
        var second = list.Items.Add(B);
        first.Selected = true;
        var slider = new Forms.TrackBar
        {
            AccessibleName = "滑杆",
            Minimum = 0,
            Maximum = 100,
            Value = 30,
            Bounds = new Rectangle(280, 164, 240, 44)
        };
        var action = new Forms.Button { Text = "按下", Bounds = new Rectangle(280, 221, 120, 28) };
        action.Click += (_, __) => view.Clicks++;
        form.Controls.AddRange(new Forms.Control[] { rich, combo, tree, list, slider, action });
        form.Show();
        view.Handle = form.Handle;
        view.Monitor(form.Handle, rich.Handle, combo.Handle, tree.Handle, list.Handle, slider.Handle, action.Handle);
        view.ShowCombo = open => combo.DroppedDown = open;
        bool password = false;
        view.ShowPassword = () =>
        {
            var secret = new Forms.TextBox
            {
                UseSystemPasswordChar = true,
                Text = "fixture-dummy",
                Bounds = new Rectangle(280, 272, 160, 26)
            };
            form.Controls.Add(secret);
            password = secret.Visible && secret.IsHandleCreated;
        };
        view.ReadState = new Func<int>[]
        {
            () => TextState(rich.Text), () => combo.SelectedIndex + (combo.DroppedDown ? 10 : 0), () => tree.SelectedNode == leaf ? 1 : 0,
            () => second.Selected ? 1 : 0, () => slider.Value, () => 0, () => view.Clicks, () => password ? 1 : 0,
            () => branch.IsExpanded ? 1 : 0
        };
    }

    static T Name<T>(T control, string name) where T : Wpf.DependencyObject
    {
        AutomationProperties.SetName(control, name);
        return control;
    }

    sealed class BrowserCanvas : Wpf.FrameworkElement
    {
        static readonly Wpf.Media.Brush Toolbar = Wpf.Media.Brushes.DarkSlateGray;
        internal int Clicks;
        protected override void OnRender(Wpf.Media.DrawingContext context)
        {
            context.DrawRoundedRectangle(Wpf.Media.Brushes.WhiteSmoke, null, new Wpf.Rect(0, 0, 215, 75), 4, 4);
            context.DrawRectangle(Toolbar, null, new Wpf.Rect(0, 0, 215, 18));
            context.DrawRoundedRectangle(Wpf.Media.Brushes.SteelBlue, null, new Wpf.Rect(16, 31, 105, 29), 4, 4);
            var caption = new Wpf.Media.FormattedText("画布内部按钮", Invariant, Wpf.FlowDirection.LeftToRight,
                new Wpf.Media.Typeface("Microsoft YaHei UI"), 12, Wpf.Media.Brushes.White,
                Wpf.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip);
            context.DrawText(caption, new Wpf.Point(27, 36));
        }

        protected override void OnMouseLeftButtonDown(Wpf.Input.MouseButtonEventArgs args)
        {
            Clicks++;
            base.OnMouseLeftButtonDown(args);
        }
    }

    static void MakeWpf(FixtureView view)
    {
        var rich = Name(new Controls.RichTextBox { Height = 70 }, "富文本");
        rich.Document.Blocks.Clear();
        rich.Document.Blocks.Add(new Wpf.Documents.Paragraph(new Wpf.Documents.Bold(new Wpf.Documents.Run(BeforeText))));
        var combo = Name(new Controls.ComboBox { Height = 26 }, "组合框");
        combo.Items.Add(ComboA);
        combo.Items.Add(ComboB);
        combo.SelectedIndex = 0;
        var tree = Name(new Controls.TreeView { Height = 72 }, "树");
        var branch = new Controls.TreeViewItem { Header = A, IsSelected = true };
        branch.Expanded += (_, __) => { if (view.SelectOnExpand) branch.IsSelected = true; };
        branch.Items.Add(new Controls.TreeViewItem { Header = BranchChild });
        tree.Items.Add(branch);
        var leaf = new Controls.TreeViewItem { Header = B };
        tree.Items.Add(leaf);
        var list = Name(new Controls.ListView { Height = 72 }, "浏览列表");
        list.Items.Add(A);
        list.Items.Add(B);
        list.SelectedIndex = 0;
        var slider = Name(new Controls.Slider { Minimum = 0, Maximum = 100, Value = 30, Height = 29 }, "滑杆");
        var canvas = new BrowserCanvas { Width = 215, Height = 75, HorizontalAlignment = Wpf.HorizontalAlignment.Left };
        var button = new Controls.Button { Content = "语义按钮", Height = 28 };
        button.Click += (_, __) => view.Clicks++;
        var left = new Controls.StackPanel { Width = 245, Margin = new Wpf.Thickness(12) };
        foreach (var control in new Wpf.UIElement[] { rich, combo, tree, list, slider })
            left.Children.Add(control);
        var right = new Controls.StackPanel { Width = 215, Margin = new Wpf.Thickness(12) };
        right.Children.Add(canvas);
        right.Children.Add(button);
        var root = new Controls.StackPanel { Orientation = Controls.Orientation.Horizontal };
        root.Children.Add(left);
        root.Children.Add(right);
        root.AddHandler(Wpf.Input.Keyboard.GotKeyboardFocusEvent,
            new Wpf.Input.KeyboardFocusChangedEventHandler((_, __) => view.FocusEvents++), true);
        var window = new Wpf.Window
        {
            Title = Title,
            Content = root,
            Width = 565,
            Height = 365,
            ShowActivated = false,
            Left = 30,
            Top = 30,
            WindowStartupLocation = Wpf.WindowStartupLocation.Manual,
            ShowInTaskbar = false
        };
        window.Show();
        window.UpdateLayout();
        view.Handle = new WindowInteropHelper(window).Handle;
        view.Monitor(view.Handle);
        view.ShowCombo = open => combo.IsDropDownOpen = open;
        view.ShowBranch = open => { branch.IsExpanded = open; window.UpdateLayout(); };
        bool password = false;
        view.ShowPassword = () =>
        {
            var secret = Name(new Controls.PasswordBox { Password = "fixture-dummy", Height = 30 }, "密码");
            right.Children.Add(secret);
            window.UpdateLayout();
            password = secret.IsVisible;
        };
        view.ReadState = new Func<int>[]
        {
            () => TextState(new Wpf.Documents.TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text.TrimEnd('\r', '\n')),
            () => combo.SelectedIndex + (combo.IsDropDownOpen ? 10 : 0), () => leaf.IsSelected ? 1 : 0,
            () => list.SelectedIndex, () => (int)slider.Value, () => canvas.Clicks, () => view.Clicks, () => password ? 1 : 0,
            () => branch.IsExpanded ? 1 : 0
        };
    }

    static void MakeWin32(FixtureView view)
    {
        var common = new CommonControls { Size = 8, Classes = 0x000C };
        Check(InitCommonControlsEx(ref common) && LoadLibrary("Msftedit.dll") != IntPtr.Zero, "无法加载标准控件");
        var module = GetModuleHandle(null);
        const string hostClass = "RCEasyControlCompatibilityFixture";
        var windowClass = new WindowClass
        {
            Procedure = NativeHostProcedure,
            Module = module,
            Brush = new IntPtr(6),
            Name = hostClass
        };
        Check(RegisterClass(ref windowClass) != 0, "无法注册 Win32 夹具窗口");
        var host = CreateWindowEx(0, hostClass, Title, 0x02CF0000, 30, 30, 550, 355,
            IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        Check(host != IntPtr.Zero, "无法创建 Win32 夹具窗口");
        view.Handle = host;
        IntPtr Child(string cls, string title, int style, int x, int y, int width, int height, int id)
        {
            var hwnd = CreateWindowEx(0, cls, title, 0x50000000 | style, x, y, width, height,
                host, new IntPtr(id), module, IntPtr.Zero);
            Check(hwnd != IntPtr.Zero, "无法创建标准 Win32 控件：" + cls);
            return hwnd;
        }
        var rich = Child("RICHEDIT50W", BeforeText, 0x00810004, 12, 10, 232, 78, 101);
        var combo = Child("COMBOBOX", "", 0x00010003, 12, 101, 232, 160, 102);
        var tree = Child("SysTreeView32", "", 0x00810007, 12, 139, 232, 112, 103);
        var list = Child("LISTBOX", "", 0x00810001, 259, 10, 237, 114, 104);
        var slider = Child("msctls_trackbar32", "", 0x00010000, 259, 139, 237, 40, 105);
        SendText(combo, 0x0143, IntPtr.Zero, ComboA);
        SendText(combo, 0x0143, IntPtr.Zero, ComboB);
        Send(combo, 0x014e, IntPtr.Zero, IntPtr.Zero);
        SendText(list, 0x0180, IntPtr.Zero, A);
        SendText(list, 0x0180, IntPtr.Zero, B);
        Send(list, 0x0186, IntPtr.Zero, IntPtr.Zero);
        var first = AddTreeItem(tree, A);
        AddTreeItem(tree, BranchChild, first);
        var second = AddTreeItem(tree, B);
        Send(tree, 0x110b, new IntPtr(9), first);
        Send(slider, 0x0405, new IntPtr(1), new IntPtr(30));
        Native.ShowWindow(host, 4); // SW_SHOWNOACTIVATE
        view.Monitor(host, rich, combo, tree, list, slider);
        view.ShowCombo = open => Send(combo, 0x014f, new IntPtr(open ? 1 : 0), IntPtr.Zero);
        bool password = false;
        view.ShowPassword = () =>
        {
            var secret = Child("EDIT", "fixture-dummy", 0x00810020, 259, 211, 220, 28, 106);
            password = Native.IsWindowVisible(secret);
        };
        view.ReadState = new Func<int>[]
        {
            () =>
            {
                var text = new StringBuilder(100);
                GetWindowText(rich, text, text.Capacity);
                return TextState(text.ToString());
            },
            () => Send(combo, 0x0147, IntPtr.Zero, IntPtr.Zero).ToInt32() +
                (Send(combo, 0x0157, IntPtr.Zero, IntPtr.Zero) == IntPtr.Zero ? 0 : 10),
            () => Send(tree, 0x110a, new IntPtr(9), IntPtr.Zero) == second ? 1 : 0,
            () => Send(list, 0x0188, IntPtr.Zero, IntPtr.Zero).ToInt32(),
            () => Send(slider, 0x0400, IntPtr.Zero, IntPtr.Zero).ToInt32(),
            () => 0, () => 0, () => password ? 1 : 0,
            () => (Send(tree, 0x1127, first, new IntPtr(0x0020)).ToInt32() & 0x0020) != 0 ? 1 : 0
        };
    }

    static IntPtr AddTreeItem(IntPtr tree, string name, IntPtr parent = default(IntPtr))
    {
        var text = Marshal.StringToHGlobalUni(name);
        try
        {
            var item = new TreeInsert
            {
                Parent = parent == IntPtr.Zero ? new IntPtr(-65536) : parent,
                After = new IntPtr(-65534),
                Mask = 1,
                Text = text
            };
            IntPtr node = InsertTree(tree, 0x1132, IntPtr.Zero, ref item);
            Check(node != IntPtr.Zero, "无法插入标准树节点");
            return node;
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    internal static void RequirePrivateDesktop()
    {
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        Check(GetDesktopName(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _) &&
            GetDesktopFlag(desktop, 6, out int receivesInput, sizeof(int), out _) && receivesInput == 0,
            "必须通过 PrivateRun 在不接收真实输入的隔离桌面运行");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CommonControls
    {
        internal int Size, Classes;
    }

    delegate IntPtr WindowProcedure(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WindowClass
    {
        internal uint Style;
        internal WindowProcedure Procedure;
        internal int ClassExtra, WindowExtra;
        internal IntPtr Module, Icon, Cursor, Brush;
        internal string Menu, Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TreeInsert
    {
        internal IntPtr Parent, After;
        internal uint Mask;
        internal IntPtr Item;
        internal uint State, StateMask;
        internal IntPtr Text;
        internal int TextCapacity, Image, SelectedImage, Children;
        internal IntPtr Data;
    }

    [DllImport("comctl32.dll")] static extern bool InitCommonControlsEx(ref CommonControls controls);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")] static extern IntPtr GetFocus();
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr SetActiveWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int InSendMessageEx(IntPtr reserved);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DefWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(int extendedStyle, string cls, string title, int style, int x, int y,
        int width, int height, IntPtr parent, IntPtr id, IntPtr module, IntPtr args);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern IntPtr Send(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    static extern IntPtr SendText(IntPtr hwnd, int message, IntPtr wParam, string text);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern IntPtr InsertTree(IntPtr hwnd, int message, IntPtr wParam, ref TreeInsert item);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    static extern bool GetDesktopName(IntPtr desktop, int index, StringBuilder value, int size, out int needed);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetDesktopFlag(IntPtr desktop, int index, out int value, int size, out int needed);
}
