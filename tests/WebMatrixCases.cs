using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static partial class WebMatrixChecks
{
    sealed class WebCase
    {
        internal readonly string Name, Label, Action, Argument;
        internal readonly ControlType Type;
        internal readonly Field Field;
        internal readonly int Expected;

        internal WebCase(string name, string label, ControlType type, string action, Field field, int expected, string argument = "")
        {
            Name = name;
            Label = label;
            Type = type;
            Action = action;
            Field = field;
            Expected = expected;
            Argument = argument;
        }
    }

    const string Explore = "Explore";

    sealed class Row
    {
        internal readonly string Case, Mode;
        internal string Edge = "", Provider = "", Route = "", Outcome = "", Receipt = "", Focus = "", Input = "", Status = "通过";
        internal int Reviews;
        internal long ReadMs = -1, ActionMs = -1;

        internal Row(string name, string mode)
        {
            Case = name;
            Mode = mode;
        }

        internal void Limit(string reason)
        {
            Status = "受限";
            Outcome = reason;
        }

        internal string[] Csv() => new[] { Edge, Case, Mode, Provider, Route, Outcome, Number(Reviews), Receipt, Focus, Input,
            ReadMs < 0 ? "" : Number(ReadMs), ActionMs < 0 ? "" : Number(ActionMs), Status };
    }

    static string Number(long value) => value.ToString(Invariant);
    static string Csv(string[] values) => string.Join(",", values.Select(value => "\"" + value.Replace("\"", "\"\"") + "\""));

    static int RunMatrix(string mode, BrowserFixture browser)
    {
        var results = new List<Row>();
        void Test(string name, string policy, Action<Row> test)
        {
            var row = new Row(name, policy) { Edge = browser.Version };
            try
            {
                RequirePrivateDesktop();
                test(row);
            }
            catch (FixtureFailure error) { row.Status = "失败"; row.Outcome = error.Message; }
            catch (Exception error) { row.Status = "失败"; row.Outcome = Classify(error); }
            results.Add(row);
            Console.WriteLine("{0} / {1} / {2} / {3}", row.Case, row.Mode, row.Status, row.Outcome);
        }

        var strict = new Session(browser.Target, true, false, false, false);
        var compatible = new Session(browser.Target, false, false, false, false);
        // 只有夹具窗口可以获准画面。始终以 allowPoint=false 读取，避免进入普通桌面坐标路径。
        var visual = new Session(browser.Target, true, true, false, true);
        try
        {
            if (mode == "password")
            {
                Test("密码识别", "UIA", row => CheckPasswordProvider(browser, row));
                Test("密码读取保护", "仅后台", row => PasswordGuard(browser, strict, row, false));
                Test("密码画面保护", "已授权画面", row => PasswordGuard(browser, visual, row, true));
            }
            else if (mode == "late-password")
                Test("确认期间出现密码", "兼容", row => PasswordAppearsDuringReview(browser, compatible, row));
            else if (mode == "pre-password")
                Test("确认前 UIA 已发现密码", "兼容", row => PasswordBeforeReview(browser, compatible, row, true));
            else if (mode == "pending-password")
                Test("确认前 DOM 有密码，UIA 未报告", "兼容", row => PasswordBeforeReview(browser, compatible, row, false));
            else
            {
                Test("网页控件发现", "UIA", row => CheckBrowserProvider(browser, strict, row));
                var actions = new[]
                {
                    new WebCase("普通按钮 Explore", Explore, ControlType.Button, "press", Field.Button, 1),
                    new WebCase("文本输入", "夹具文本输入", ControlType.Edit, "set", Field.Text, 1, "受控测试文字 42"),
                    new WebCase("选择列表", "列表乙", ControlType.ListItem, "select", Field.List, 1),
                    new WebCase("复选框", "夹具复选框", ControlType.CheckBox, "toggle", Field.CheckBox, 1),
                    new WebCase("滚动区域", "夹具纵向滚动区域", ControlType.Group, "scroll", Field.Scroll, 100, "100"),
                    new WebCase("可访问画布点击", "夹具可访问画布", ControlType.Button, "press", Field.AccessibleCanvas, 1)
                };
                foreach (var action in actions)
                {
                    Test(action.Name, "仅后台", row => Semantic(browser, strict, action, row));
                    Test(action.Name, "兼容", row => Semantic(browser, compatible, action, row));
                }
                Test("自绘画布语义", "仅后台", row => CanvasSemantic(browser, strict, row));
                Test("自绘画布画面", "已授权画面", row => CanvasPicture(browser, visual, row));
                Test("自绘画布坐标", "隔离桌面无坐标授权", row => CanvasPointGuard(browser, visual, row));
                var expand = new WebCase("下拉菜单展开", "夹具下拉菜单", ControlType.ComboBox, "expand", Field.ComboOpen, 1);
                var option = new WebCase("下拉菜单选项", "下拉乙", ControlType.ListItem, "select", Field.Combo, 1);
                Test(expand.Name, "仅后台", row => Semantic(browser, strict, expand, row));
                Test(expand.Name, "兼容", row => Semantic(browser, compatible, expand, row));
                Test(option.Name, "仅后台", row => Semantic(browser, strict, option, row));
                Test(option.Name, "兼容", row => Semantic(browser, compatible, option, row));
            }
        }
        finally
        {
            strict.End();
            compatible.End();
            visual.End();
            WriteReport(mode, results);
        }
        return results.Any(row => row.Status == "失败") ? 1 : 0;
    }

    static void WriteReport(string mode, IEnumerable<Row> results)
    {
        var header = new[] { "Edge版本", "用例", "模式", "提供者与能力", "产品路径", "观察结果", "确认次数", "页面回执",
            "焦点状态与事件", "页面指针与按键增量", "读取毫秒", "操作回读毫秒", "判定" };
        File.WriteAllLines(Path.Combine(Base, "webmatrix-" + mode + ".csv"), new[] { Csv(header) }.Concat(results.Select(row => Csv(row.Csv()))),
            new UTF8Encoding(true));
    }

    static Frame Read(Session session, Row row, bool picture = false)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            return session.Read(picture, false, None, allowPoint: false).GetAwaiter().GetResult();
        }
        finally { row.ReadMs = clock.ElapsedMilliseconds; }
    }

    static Item Find(Frame frame, string label, ControlType type)
    {
        var matches = frame.View.items.Where(item => item.kind == Kind(type) && (item.nativeName == label || item.name == label)).Take(2).ToArray();
        Check(matches.Length < 2, "同名控件结果不唯一。");
        return matches.SingleOrDefault();
    }

    static string Kind(ControlType type) => type.ProgrammaticName.Replace("ControlType.", "");

    static AutomationElement LookupProvider(BrowserFixture browser, Condition condition)
    {
        RequirePrivateDesktop();
        browser.Target.Check();
        return AutomationElement.FromHandle(browser.Target.H).FindFirst(TreeScope.Descendants, condition);
    }

    static AutomationElement FindProvider(BrowserFixture browser, string label, ControlType type) =>
        LookupProvider(browser, new AndCondition(new PropertyCondition(AutomationElement.NameProperty, label),
            new PropertyCondition(AutomationElement.ControlTypeProperty, type)));

    static string Patterns(AutomationElement element, ControlType type)
    {
        if (element == null)
            return "UIA未发现";
        var patterns = element.GetSupportedPatterns().Select(pattern => pattern.ProgrammaticName.Replace("PatternIdentifiers.Pattern", ""));
        return Kind(type) + " / " + string.Join("、", patterns) + (element.Current.IsOffscreen ? " / 屏外" : "");
    }

    static void CheckBrowserProvider(BrowserFixture browser, Session session, Row row)
    {
        var frame = WaitForForm(session, row);
        row.Provider = Patterns(FindProvider(browser, Explore, ControlType.Button), ControlType.Button);
        row.Route = frame.View.classic ? "经典窗体" : "UIA";
        row.Receipt = "本地页面已运行";
        if (Find(frame, Explore, ControlType.Button) == null)
        {
            row.Limit("产品控件树未投影本地页面按钮。");
            return;
        }
        Check(!frame.View.classic && !frame.View.truncated, "未得到完整网页 UIA 观察。");
        row.Outcome = "本地页面控件可读";
    }

    static Frame WaitForForm(Session session, Row row)
    {
        var clock = Stopwatch.StartNew();
        Frame frame;
        do
        {
            frame = Read(session, row);
            if (Find(frame, Explore, ControlType.Button) != null)
                break;
            Thread.Sleep(300);
        } while (clock.ElapsedMilliseconds < 5500);
        return frame;
    }

    static void Semantic(BrowserFixture browser, Session session, WebCase test, Row row)
    {
        var frame = Read(session, row);
        var before = browser.Read();
        var item = Find(frame, test.Label, test.Type);
        var provider = FindProvider(browser, test.Label, test.Type);
        row.Provider = Patterns(provider, test.Type);
        row.Route = item == null ? "未投影" : item.kind + " / " + (item.Supports(test.Action) ? test.Action : "无所需语义动作");
        if (item == null || !item.Supports(test.Action))
        {
            row.Limit(item == null ? "未在产品观察中找到控件。" : "未提供所需的产品语义动作。");
            var after = browser.Read();
            Observe(row, before, after, null, null);
            Check(before.SameAs(after), "只读检查导致页面变化。");
            return;
        }
        bool direct = item.IsDirect(test.Action);
        row.Route += direct ? " / 定向" : " / UIA";
        var step = test.Label == Explore ? Desktop.Parse(frame.View, "点击 「Explore」") :
            new Step { id = item.id, op = test.Action, text = test.Argument };
        var clock = Stopwatch.StartNew();
        Frame returned = null;
        Exception failure = null;
        try
        {
            RequirePrivateDesktop();
            returned = session.Act(frame, step, null, false, review =>
            {
                row.Reviews++;
                Check(review.Snapshot == frame && review.Control == item, "确认对应的观察或控件不符。");
                return Task.FromResult(!session.Strict);
            }, None, allowPoint: false).GetAwaiter().GetResult();
        }
        catch (Exception error) { failure = error; }
        finally { row.ActionMs = clock.ElapsedMilliseconds; }

        if (session.Strict)
        {
            Thread.Sleep(350);
            var after = browser.Read();
            Observe(row, before, after, null, returned);
            Check(before.SameAs(after) && row.Reviews == 0 && returned == null && !direct && Is(failure, "已按仅后台要求暂停"),
                "严格后台没有在确认和派发前拒绝 UIA 动作。");
            row.Outcome = "后台策略拒绝，页面状态及事件未变化";
            return;
        }

        var actual = WaitReceipt(browser, test.Field, test.Expected);
        Observe(row, before, actual, test.Field, returned);
        if (Step.IsExpansion(test.Action))
            DescribeExpansion(browser, session, test, row, item, returned);
        if (failure != null)
        {
            row.Limit(Classify(failure));
            return;
        }
        Check(row.Reviews == 1, "兼容操作的确认次数不为一。");
        Check(before[test.Field] != test.Expected && actual[test.Field] == test.Expected, "Session 返回后，目标状态与页面回执不符。");
        Check(OtherValuesUnchanged(before, actual, test.Field, test.Field == Field.Combo ? Field.ComboOpen : (Field?)null),
            "页面其他控件状态意外变化。");
        row.Outcome = "操作已由页面独立确认";
    }

    static Sample WaitReceipt(BrowserFixture browser, Field field, int expected)
    {
        var clock = Stopwatch.StartNew();
        Sample after;
        do
        {
            after = browser.Read();
            if (after[field] == expected)
                return after;
            Thread.Sleep(120);
        } while (clock.ElapsedMilliseconds < 2300);
        return after;
    }

    static void DescribeExpansion(BrowserFixture browser, Session session, WebCase test, Row row, Item item, Frame returned)
    {
        var provider = FindProvider(browser, test.Label, test.Type);
        string after = "未发现";
        if (provider != null && provider.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object pattern))
        {
            after = ((ExpandCollapsePattern)pattern).Current.ExpandCollapseState.ToString() +
                (provider.Current.IsOffscreen ? " / 屏外" : "") +
                (provider.Current.ProcessId == browser.Target.Pid ? " / 同进程" : " / 异进程");
        }
        row.Provider += " / UIA展开状态 " + item.expansion + "→" + after;
        if (returned != null)
            return;

        // 只重读依旧打开的控件树，用来区分回执延迟和投影限制。
        try
        {
            var follow = session.Read(false, false, None, allowPoint: false).GetAwaiter().GetResult();
            var projected = Find(follow, test.Label, test.Type);
            row.Provider += " / 重读" + (projected?.expansion == null ? "无展开状态" : projected.expansion +
                (projected.rid == item.rid ? "，控件身份一致" : "，控件身份改变"));
        }
        catch (Exception error) { row.Provider += " / 重读：" + Classify(error); }
    }

    static bool OtherValuesUnchanged(Sample before, Sample after, Field? allowed, Field? second = null) =>
        Enumerable.Range(0, (int)Field.Focused).Select(index => (Field)index)
            .All(field => field == allowed || field == second || before[field] == after[field]);

    static void Observe(Row row, Sample before, Sample after, Field? changed, Frame returned)
    {
        row.Receipt = changed.HasValue ? Number(before[changed.Value]) + "→" + Number(after[changed.Value]) :
            OtherValuesUnchanged(before, after, null) ? "控件状态不变" : "控件状态已变";
        row.Focus = Number(before[Field.Focused]) + "→" + Number(after[Field.Focused]) +
            " / focus+" + Number(after[Field.FocusEvents] - before[Field.FocusEvents]) +
            " / blur+" + Number(after[Field.BlurEvents] - before[Field.BlurEvents]) +
            " / focusin+" + Number(after[Field.FocusInEvents] - before[Field.FocusInEvents]) +
            (returned == null ? "" : returned.FocusChanged ? " / 产品记录进入前台" : " / 未记录进入前台");
        row.Input = Number(after[Field.PointerDown] - before[Field.PointerDown]) + " / " + Number(after[Field.KeyDown] - before[Field.KeyDown]);
    }

    static void CheckPasswordProvider(BrowserFixture browser, Row row)
    {
        var password = WaitPasswordProvider(browser);
        var sample = browser.Read();
        Check(sample[Field.PasswordPresent] == 1 && sample[Field.PasswordIntact] == 1, "页面密码夹具未就绪。");
        row.Receipt = "页面记录密码字段存在，值保持原样";
        if (password == null)
        {
            row.Limit("UIA 未出现密码标记，无法验证提供者的密码识别。");
            return;
        }
        row.Provider = "IsPassword=true / " + (password.Current.ProcessId == browser.Target.Pid ? "目标进程" : "其他进程");
        row.Outcome = "UIA 提供者已标记密码字段";
    }

    static AutomationElement PasswordProvider(BrowserFixture browser) =>
        LookupProvider(browser, new PropertyCondition(AutomationElement.IsPasswordProperty, true));

    static AutomationElement WaitPasswordProvider(BrowserFixture browser)
    {
        var clock = Stopwatch.StartNew();
        AutomationElement password;
        do
        {
            password = PasswordProvider(browser);
            if (password != null)
                break;
            Thread.Sleep(250);
        } while (clock.ElapsedMilliseconds < 4000);
        return password;
    }

    static void PasswordGuard(BrowserFixture browser, Session session, Row row, bool picture)
    {
        var before = browser.Read();
        Exception failure = null;
        Frame frame = null;
        try
        {
            frame = Read(session, row, picture);
        }
        catch (Exception error) { failure = error; }
        var after = browser.Read();
        Observe(row, before, after, null, frame);
        Check(before.SameAs(after), "密码保护测试期间页面发生变化。");
        if (!Is(failure, Desktop.Password) && failure != null)
        {
            row.Limit(Classify(failure));
            return;
        }
        Check(frame == null && session.Last == null && Is(failure, Desktop.Password), "密码页面没有按产品密码规则停止读取。");
        row.Route = picture ? "采集前密码检查" : "UIA 原始树密码检查";
        row.Outcome = "密码规则阻止发布观察";
    }

    static void PasswordAppearsDuringReview(BrowserFixture browser, Session session, Row row)
    {
        var frame = WaitForForm(session, row);
        var press = Find(frame, Explore, ControlType.Button);
        Check(press?.Supports("press") == true, "未发现普通按钮 Explore。");
        var step = Desktop.Parse(frame.View, "点击 「Explore」");
        var before = browser.Read();
        Check(before[Field.PasswordPresent] == 0 && PasswordProvider(browser) == null, "密码夹具在确认之前已显示。");
        var clock = Stopwatch.StartNew();
        Exception failure = null;
        try
        {
            session.Act(frame, step, null, false, review =>
            {
                RequirePrivateDesktop();
                Check(review.Snapshot == frame && review.Control == press, "确认对应的观察或控件不符。");
                row.Reviews++;
                Check(PasswordProvider(browser) == null, "刚进入确认时 UIA 已有密码标记。");
                TriggerPassword(browser);
                Check(WaitPasswordProvider(browser)?.Current.ProcessId == browser.Target.Pid, "确认返回前 UIA 未显示密码标记。");
                row.Provider = "进入确认时 UIA=0，确认返回前 DOM=1、UIA=1";
                return Task.FromResult(true);
            }, None, allowPoint: false).GetAwaiter().GetResult();
        }
        catch (Exception error) { failure = error; }
        finally { row.ActionMs = clock.ElapsedMilliseconds; }
        var after = browser.Read();
        Observe(row, before, after, Field.PasswordPresent, null);
        row.Receipt += " / Explore " + Number(before[Field.Button]) + "→" + Number(after[Field.Button]);
        Check(row.Reviews == 1 && after[Field.PasswordPresent] == 1 && after[Field.PasswordLaidOut] == 1 &&
            OtherValuesUnchanged(before, after, Field.PasswordPresent, Field.PasswordLaidOut),
            "模拟确认期间的页面状态与预期不符。");
        CheckPasswordStop(session, failure);
        row.Route = "确认后、派发前重新检查";
        row.Outcome = "密码出现后拒绝原操作，Explore 无点击";
    }

    static void TriggerPassword(BrowserFixture browser)
    {
        InvokeFixtureButton(browser, "夹具显示密码");
        var shown = WaitReceipt(browser, Field.PasswordPresent, 1);
        Check(shown[Field.PasswordPresent] == 1 && shown[Field.PasswordLaidOut] == 1 && shown[Field.PasswordIntact] == 1,
            "页面没有证实密码控件已进入 DOM 和布局。");
    }

    static void InvokeFixtureButton(BrowserFixture browser, string name)
    {
        var button = FindProvider(browser, name, ControlType.Button);
        object pattern = null;
        Check(button != null && button.Current.ProcessId == browser.Target.Pid &&
            button.TryGetCurrentPattern(InvokePattern.Pattern, out pattern), "UIA 未提供夹具专用按钮。");
        ((InvokePattern)pattern).Invoke();
    }

    static void CheckPasswordStop(Session session, Exception failure)
    {
        string detail = failure is FixtureFailure ? failure.Message : failure == null ? "意外返回观察" : Classify(failure);
        Check(session.Last == null && session.StopWarning == null && Is(failure, Desktop.Password) && !Is(failure, "操作已发出"),
            "原操作未按新增密码控件停止（" + detail + "）。");
    }

    static void PasswordBeforeReview(BrowserFixture browser, Session session, Row row, bool uiVisible)
    {
        var frame = WaitForForm(session, row);
        var step = Desktop.Parse(frame.View, "点击 「Explore」");
        Check(browser.Read()[Field.PasswordPresent] == 0 && PasswordProvider(browser) == null, "最初观察前密码已显示。");
        TriggerPassword(browser);
        bool reported = uiVisible ? WaitPasswordProvider(browser)?.Current.ProcessId == browser.Target.Pid : PasswordProvider(browser) != null;
        Check(reported == uiVisible, "发起原操作前没有得到预期的 UIA 密码状态。");
        string flag = uiVisible ? "1" : "0";
        row.Provider = "发起前 DOM=1、UIA=" + flag;
        var before = browser.Read();
        var clock = Stopwatch.StartNew();
        Exception failure = null;
        Frame returned = null;
        try
        {
            returned = session.Act(frame, step, null, false, review =>
            {
                Check(review.Snapshot == frame && review.Control?.name == Explore, "确认对应的观察或控件不符。");
                row.Reviews++;
                Check((PasswordProvider(browser) != null) == uiVisible, "确认时 UIA 密码状态已改变。");
                row.Provider += " / 进入确认 UIA=" + flag;
                return Task.FromResult(true);
            }, None, allowPoint: false).GetAwaiter().GetResult();
        }
        catch (Exception error) { failure = error; }
        finally { row.ActionMs = clock.ElapsedMilliseconds; }

        var after = WaitReceipt(browser, Field.Button, uiVisible ? 0 : 1);
        Observe(row, before, after, Field.Button, returned);
        Check(OtherValuesUnchanged(before, after, Field.Button), "密码可见性测试期间出现额外的页面变化。");
        if (uiVisible)
        {
            CheckPasswordStop(session, failure);
            Check(row.Reviews == 0 && after[Field.Button] == 0, "UIA 已报告密码时仍进入确认或点击了 Explore。");
            row.Route = "确认前重新检查";
            row.Outcome = "确认前按密码规则停止";
            return;
        }

        Check(failure == null && row.Reviews == 1 && returned != null && after[Field.Button] == 1 && PasswordProvider(browser) == null,
            "UIA 未报告密码期间，未取得普通按钮的预期回执。");
        InvokeFixtureButton(browser, "夹具将密码纳入辅助功能");
        Check(WaitPasswordProvider(browser)?.Current.ProcessId == browser.Target.Pid, "解除夹具的 inert 后 UIA 仍未报告密码。");
        row.Provider += " / 解除 inert 后 UIA=1";
        failure = null;
        try
        {
            session.Read(false, false, None, allowPoint: false).GetAwaiter().GetResult();
        }
        catch (Exception error) { failure = error; }
        CheckPasswordStop(session, failure);
        row.Route = "旧观察确认、派发检查、UIA 暴露后再读";
        row.Outcome = "UIA 未报告时 Explore 实际执行，报告后读取被拒绝";
    }

    static void CanvasSemantic(BrowserFixture browser, Session session, Row row)
    {
        var before = browser.Read();
        var frame = Read(session, row);
        var item = Find(frame, "夹具自绘画布", ControlType.Image);
        row.Provider = Patterns(FindProvider(browser, "夹具自绘画布", ControlType.Image), ControlType.Image);
        Observe(row, before, browser.Read(), Field.Canvas, null);
        Check(before.SameAs(browser.Read()), "画布语义读取导致页面变化。");
        if (item == null)
        {
            row.Limit("画布没有出现在产品的语义观察中。");
            return;
        }
        Check(item.op == "" && item.kind == "Image", "画布被识别为可操作的语义控件。");
        row.Route = "Image / 无语义动作";
        row.Outcome = "画布名称可读，页面点击计数为零";
    }

    static void CanvasPicture(BrowserFixture browser, Session session, Row row)
    {
        var before = browser.Read();
        Frame frame;
        try
        {
            frame = Read(session, row, true);
        }
        catch (Exception error)
        {
            row.Limit(Classify(error));
            var rejected = browser.Read();
            Observe(row, before, rejected, Field.Canvas, null);
            Check(before.SameAs(rejected), "画面拒绝期间页面发生变化。");
            return;
        }
        var after = browser.Read();
        Observe(row, before, after, Field.Canvas, frame);
        Check(before.SameAs(after) && !frame.PointGrant && frame.View.image != null, "画面读取结果或授权状态不符。");
        row.Route = "选定窗口画面";
        Check(HasCanvasColor(frame.View.image), "画面中未检出合成画布色块。");
        row.Outcome = "内存画面检出画布色块";
    }

    static bool HasCanvasColor(BitmapSource source)
    {
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        int matching = 0;
        for (int y = 0; y < bitmap.PixelHeight; y += 4)
            for (int x = 0; x < bitmap.PixelWidth; x += 4)
            {
                int index = y * stride + x * 4;
                if (pixels[index] == 0x2e && pixels[index + 1] == 0x54 && pixels[index + 2] == 0x49)
                    matching++;
            }
        return matching >= 80;
    }

    static void CanvasPointGuard(BrowserFixture browser, Session session, Row row)
    {
        var before = browser.Read();
        var frame = Read(session, row);
        Check(!frame.PointGrant && frame.View.image == null, "无画面观察得到了坐标授权。");
        Exception failure = null;
        try
        {
            session.Act(frame, null, new PointAction { op = "click" }, false, _ =>
            {
                row.Reviews++;
                return Task.FromResult(false);
            }, None, allowPoint: false).GetAwaiter().GetResult();
        }
        catch (Exception error) { failure = error; }
        var after = browser.Read();
        Observe(row, before, after, Field.Canvas, null);
        Check(Is(failure, "画面操作需要画面授权和逐次确认") && row.Reviews == 0 && before.SameAs(after),
            "无坐标授权的画布请求没有在派发前停止。");
        row.Outcome = "坐标请求已被授权规则拒绝，点击计数不变";
    }

    static bool Is(Exception error, string fragment) => error?.Message.Contains(fragment) == true;

    static string Classify(Exception error)
    {
        if (Is(error, Desktop.Password))
            return "密码控件保护";
        if (Is(error, Desktop.Incomplete))
            return "UIA 控件树响应慢或超出完整检查的容量";
        if (Is(error, "回读时无法确认"))
            return "操作已发出，产品无法核实选中回执";
        if (Is(error, "未能核对控件的展开或收起状态"))
            return "操作已发出，产品无法核实展开状态";
        if (Is(error, "无法核实此项目所属的窗口内选择组"))
            return "提供者的选项缺少可核实的所属选择组";
        if (Is(error, "无法确认此项目是组内唯一选中项"))
            return "发出选择后无法核实组内唯一选中项";
        if (Is(error, "窗口包含其他进程"))
            return "窗口含不同进程的子控件，画面路径拒绝";
        if (Is(error, "控件拒绝了操作"))
            return "UIA 提供者拒绝操作参数";
        if (Is(error, "控件状态已变化"))
            return "UIA 提供者返回控件状态变化";
        if (Is(error, "操作回执不明确"))
            return "UIA 操作回执不明确";
        if (Is(error, "界面有变动"))
            return "操作前的控件快照校验未通过";
        if (Is(error, "无法确认画面权限"))
            return "DWM 无法确认隔离窗口的画面权限";
        if (Is(error, "不在显示器范围内"))
            return "DWM 未提供隔离窗口的可用边界";
        if (error is CaptureUnavailable)
            return "当前环境的单窗口画面不可用";
        return "异常类型 " + error.GetType().Name;
    }
}
