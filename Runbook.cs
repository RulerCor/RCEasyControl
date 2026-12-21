using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Globalization;
using System.Diagnostics;
using System.Threading.Tasks;

// A task contains only operations on the selected surface. There is no shell, file or URL verb.
sealed class Instruction
{
    public string kind, operand, source;
    public int duration;
    public PointAction pointer;
    static readonly Regex PointLine = new Regex(@"^(点击|双击|滚动|拖动|click|double|scroll|drag)\s+@(\d+)[,，]\s*(\d+)(?:\s+(-?\d+)|\s+(?:到|to)\s+@(\d+)[,，]\s*(\d+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex WaitLine = new Regex(@"^(等待出现|等待消失|核对|wait for|wait gone|verify)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex EnterLine = new Regex(@"^(?:set|type)\s+(?:(#\d+|「[^」]+」)\s+)?(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex NameLine = new Regex(@"^(click|press|toggle|select)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public bool Changes => kind == "control" || kind == "point";
    public static Instruction[] Compile(string text)
    {
        Desktop.Require(!string.IsNullOrWhiteSpace(text) && text.Length <= 8000, "请输入任务，最多 8000 字符。");
        var instructions = new List<Instruction>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line == "")
                continue;
            try
            {
                instructions.Add(Parse(line));
            }
            catch (Exception e) { throw new Exception("第 " + (i + 1) + " 行，" + e.Message); }
        }
        var plan = instructions.ToArray();
        Desktop.Require(plan.Length >= 1 && plan.Length <= 32, "一次任务最多 32 行。");
        Desktop.Require(plan.Sum(x => x.kind == "delay" ? x.duration : 0) <= 30000, "一次任务的暂停时间最多 30 秒。");
        return plan;
    }
    static int Int(string s)
    {
        int x;
        Desktop.Require(int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out x), "坐标或时长不正确。");
        return x;
    }
    static Instruction Parse(string line)
    {
        Desktop.Require(line.IndexOf('\0') < 0 && line.Length <= 2200, "指令含无效字符或过长。");
        var cmd = new Instruction { source = line };
        var pause = Regex.Match(line, @"^(暂停|pause)\s+(\d+)(?:\s*ms)?$", RegexOptions.IgnoreCase);
        if (pause.Success)
        {
            cmd.kind = "delay";
            cmd.duration = Int(pause.Groups[2].Value);
            Desktop.Require(cmd.duration > 0 && cmd.duration <= 10000, "单次暂停应在 1 到 10000 毫秒之间。");
            return cmd;
        }
        var adjust = Desktop.Adjustment.Match(line);
        if (adjust.Success)
        {
            Desktop.AdjustmentOp(adjust);
            cmd.kind = "control";
            return cmd;
        }
        var wait = WaitLine.Match(line);
        if (wait.Success)
        {
            string verb = wait.Groups[1].Value.ToLowerInvariant();
            cmd.kind = verb == "等待消失" || verb == "wait gone" ? "gone" : verb == "核对" || verb == "verify" ? "verify" : "wait";
            cmd.duration = cmd.kind == "verify" ? 0 : 6000;
            cmd.operand = wait.Groups[2].Value.Trim().Trim('「', '」').Trim();
            Desktop.Require(cmd.operand.Length > 0 && cmd.operand.Length <= 200, "核对文字应在 1 到 200 字符之间。");
            return cmd;
        }
        var m = PointLine.Match(line);
        if (m.Success)
        {
            string verb = m.Groups[1].Value.ToLowerInvariant();
            string op = verb == "点击" ? "click" : verb == "双击" ? "double" : verb == "滚动" ? "scroll" : verb == "拖动" ? "drag" : verb;
            var pt = new PointAction { op = op, x = Int(m.Groups[2].Value), y = Int(m.Groups[3].Value) };
            Desktop.Require((op == "scroll") == m.Groups[4].Success && (op == "drag") == m.Groups[5].Success, "滚动需要格数，拖动需要终点。");
            if (op == "scroll")
            {
                pt.delta = Int(m.Groups[4].Value);
                Desktop.Require(pt.delta >= -10 && pt.delta <= 10 && pt.delta != 0, "滚动格数可取正负 1 到 10。");
            }
            if (op == "drag")
            {
                pt.endX = Int(m.Groups[5].Value);
                pt.endY = Int(m.Groups[6].Value);
            }
            cmd.kind = "point";
            cmd.pointer = pt;
            return cmd;
        }
        Desktop.Require(!Regex.IsMatch(line, @"^(?:点击|双击|滚动|拖动|click|double|scroll|drag)\s*[@＠]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "画面坐标格式不正确。示例  点击 @120,80");
        var enter = EnterLine.Match(line);
        var click = NameLine.Match(line);
        if (enter.Success)
            cmd.source = (enter.Groups[1].Success ? "在 " + enter.Groups[1].Value + " " : "") + "输入 " + enter.Groups[2].Value;
        else if (click.Success)
        {
            var verb = click.Groups[1].Value.ToLowerInvariant();
            cmd.source = (verb == "toggle" ? "切换 " : verb == "select" ? "选择 " : verb == "press" ? "按下 " : "点击 ") + click.Groups[2].Value;
        }
        Desktop.Require(Regex.IsMatch(cmd.source, @"^(?:在\s*(?:#\d+|「[^」]+」)\s*)?(?:输入|填写|点击|单击|选择|切换|按下)\s*\S.*$"), "无法解析指令。使用「查看语法」查阅示例，或切换至模型任务。");
        var parts = Regex.Match(cmd.source, @"^(?:在\s*(#\d+|「[^」]+」)\s*)?(输入|填写|点击|单击|选择|切换|按下)\s*(.+)$");
        bool set = parts.Groups[2].Value == "输入" || parts.Groups[2].Value == "填写";
        string argument = parts.Groups[3].Value.Trim();
        Desktop.Require(!parts.Groups[1].Success || set, "在指定控件中只支持填写文字。");
        Desktop.Require(set ? argument.Length <= 2000 : argument.Trim('「', '」').Trim().Length > 0, "输入过长或控件名为空。");
        cmd.kind = "control";
        return cmd;
    }
    public static string PointSummary(PointAction action)
    {
        string name = action.op == "click" ? "点击" : action.op == "double" ? "双击" : action.op == "drag" ? "拖动" : "滚动";
        return name + "  (" + action.x + ", " + action.y + ")" + (action.op == "drag" ? " → (" + action.endX + ", " + action.endY + ")" : action.op == "scroll" ? "  " + action.delta + " 格" : "");
    }
}

sealed class Review
{
    public string Title, Message, Warning;
    public Frame Snapshot;
    public Item Control;
    public PointAction Pointer;
}

sealed class Runbook
{
    public Session Scope;
    public Action<string> Note;
    public Action<string> Phase;
    public Action<Frame> Show;
    public Func<Review, Task<bool>> Ask;
    public Action<Frame, Item, PointAction> Highlight;
    public string TaskText;
    public bool Demo, ReadOnly, Dry;
    public ModelOptions Model;
    public int ModelLimit = 12;
    public string Final;
    public int Steps;
    public bool Verified, CanBatch = true;
    readonly Dictionary<int, Item> approved = new Dictionary<int, Item>();
    static string ItemSummary(Item i) => i.op == "set" ? "填写 #" + i.id + " " + i.name : i.ToString();
    internal static bool IsRisk(string s) => Regex.IsMatch((s ?? "").Normalize(System.Text.NormalizationForm.FormKC).Replace("_", " "), @"付款|购买|支付|订单|汇款|转账|删除|移除|清空|发送|发表|发布|共享|分享|下载|上传|下单|注销|订阅|确定|同意|允许|开通|充值|签署|授权|密钥|口令|密码|验证码|安装|卸载|运行|提交|确认|保存|重置|格式化|关闭|退出|登录|\b(pay|buy|send|submit|publish|confirm|approve|accept|authorize|order|checkout|sign out|upload|download|subscribe|uninstall|logout|allow|share|install|delete|remove|erase|post|purchase|transfer|password|reset|run|apply|save|sign in|login|close)\b", RegexOptions.IgnoreCase);
    async Task Preflight(Instruction[] script, Frame first, CancellationToken ct)
    {
        if (!CanBatch || Dry || Demo || !Scope.Strict || script.Count(x => x.Changes) < 2 || script.Count(x => x.Changes) > 12 || script.Any(x => x.kind == "point"))
            return;
        var checkedItems = new Dictionary<int, Item>();
        var list = new List<string>();
        for (int k = 0; k < script.Length; k++)
        {
            if (script[k].kind != "control")
                continue;
            Step s;
            try
            {
                s = Desktop.Parse(first.View, script[k].source);
            }
            catch { return; }
            var i = Desktop.Resolve(first.View, s);
            if (!i.direct || i.radio != null || i.richClass != null || IsRisk(i.nativeName ?? i.name) || checkedItems.Values.Any(x => x.rid == i.rid))
                return;
            checkedItems.Add(k, i);
            list.Add((k + 1) + "    " + s.Describe(i));
        }
        ct.ThrowIfCancellationRequested();
        if (!await Ask(new Review
        {
            Title = "确认本次后台操作",
            Message = Scope.Target + "\n\n" + string.Join("\n\n", list),
            Warning = "只执行列出的控件操作。窗口、控件或投递方式改变时停止。应用自身仍可能弹出新窗口。"
        }))
            throw new OperationCanceledException();
        foreach (var p in checkedItems)
            approved.Add(p.Key, p.Value);
    }
    internal static bool PreviousMatch(Item a, Item b) => a != null && b != null && a.id == b.id && a.direct && b.direct && Desktop.SameItem(a, b);
    async Task<Frame> Read(bool image, CancellationToken ct)
    {
        Phase("读取窗口");
        var f = await Scope.Read(image, image && Scope.Ocr, ct);
        ct.ThrowIfCancellationRequested();
        Show(f);
        return f;
    }
    public async Task Start(CancellationToken ct)
    {
        using (await WindowQueue.Enter(Scope.Target, Phase, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            Scope.Token.ThrowIfCancellationRequested();
            await StartCore(ct).ConfigureAwait(false);
        }
    }
    async Task StartCore(CancellationToken ct)
    {
        if (ReadOnly)
        {
            var seen = await Read(Scope.Picture, ct);
            Note("已读取 " + seen.View.items.Count + " 项控件，耗时 " + seen.Elapsed + " ms。");
            Final = "已读取";
            return;
        }
        var ai = Model != null;
        var script = ai ? null : Instruction.Compile(TaskText);
        if (ai)
        {
            var host = Planner.Endpoint(Model).GetLeftPart(UriPartial.Authority);
            Desktop.Require(!string.IsNullOrWhiteSpace(Model.Model), "请在设置中填写模型名称。");
            if (!await Ask(new Review
            {
                Title = "允许模型读取此窗口？",
                Message = "目标  " + Scope.Target + "\n服务  " + host + "\n模型  " + Model.Model + "\n\n本次将发送任务、已执行的操作摘要、控件名称" + (Scope.Picture ? "、单窗口画面" : "") + (Scope.Ocr ? "、识别文字" : "") + "。" + (Scope.Points ? "模型可提出画面操作，执行前会标出落点并单独确认。" : ""),
                Warning = (Dry ? "演练也会调用模型。" : "最多 " + ModelLimit + " 轮，真实动作逐次确认。") + "请先检查窗口内容，避免发送隐私信息。"
            }))
                throw new OperationCanceledException();
        }
        else if (script.Any(x => x.kind == "point"))
            Desktop.Require(Scope.Points && Scope.Picture, "请先启用窗口画面和画面操作。");
        var history = new List<string>();
        var first = await Read(ai ? Scope.Picture : Scope.Ocr || script[0].kind == "point", ct);
        if (!ai)
            await Preflight(script, first, ct);
        Frame frame = first;
        int count = ai ? ModelLimit : script.Length;
        string prior = null;
        for (int index = 0; index < count; index++)
        {
            ct.ThrowIfCancellationRequested();
            Phase((ai ? "规划 " : "指令 ") + (index + 1) + " / " + count);
            var cmd = ai ? null : script[index];
            if (!ai && (cmd.kind == "delay" || cmd.kind == "wait" || cmd.kind == "gone" || cmd.kind == "verify"))
            {
                if (Dry)
                {
                    Note("演练   " + cmd.source);
                    continue;
                }
                if (cmd.kind == "delay")
                {
                    await Task.Delay(cmd.duration, ct);
                    frame = await Read(Scope.Ocr || Scope.Picture && index == count - 1, ct);
                }
                else
                {
                    frame = await Scope.WaitText(cmd.operand, cmd.kind == "gone", cmd.duration, frame, ct);
                    ct.ThrowIfCancellationRequested();
                    Show(frame);
                    Note((cmd.kind == "gone" ? "已消失   " : "已核对   ") + cmd.operand);
                    Verified = true;
                }
                continue;
            }
            Step step = null;
            Item item = null;
            var point = ai ? null : cmd.pointer;
            if (ai)
            {
                Phase("等待模型  " + (index + 1) + " / " + count);
                var planner = new ModelOptions
                {
                    Url = Model.Url,
                    Model = Model.Model,
                    Responses = Model.Responses,
                    Key = Model.Key,
                    AllowPoint = Scope.Points && frame.PointGrant,
                    BackgroundOnly = Scope.Strict
                };
                step = await Planner.Next(TaskText, frame.View, history, ct, planner, frame.OcrSummary());
                ct.ThrowIfCancellationRequested();
                if (step.op == "done" || step.op == "stop")
                {
                    Note("模型反馈   " + step.text);
                    Final = step.op == "done" ? "模型报告完成" : "模型已暂停";
                    return;
                }
                string attempt = step.op + ":" + step.id + ":" + step.text;
                Desktop.Require(prior != attempt, "模型重复请求同一动作。已暂停，请检查上一步结果。");
                prior = attempt;
                if (step.op == "point")
                {
                    Desktop.Require(Scope.Points && frame.PointGrant, "未允许模型使用画面操作。");
                    point = Planner.Gesture(step, frame.View);
                    step = null;
                }
            }
            else if (point == null)
                step = Desktop.Parse(frame.View, cmd.source);
            if (point != null && frame.View.image == null)
                frame = await Read(true, ct);
            if (point == null)
                item = Desktop.ResolveSnapshot(frame.View, step);
            else
                await Task.Run(() => PilotPointer.Validate(frame.View, point), ct);
            string summary = item != null ? ItemSummary(item) : Instruction.PointSummary(point);
            if (Dry)
            {
                Note("演练   " + summary + (item != null && !item.direct ? (Scope.Strict ? "   当前模式会拒绝" : "   可能切至前台") : ""));
                Highlight(frame, item, point);
                if (ai)
                {
                    Note("已生成下一步，未执行。");
                    break;
                }
                continue;
            }
            Item bound;
            if (approved.TryGetValue(index, out bound))
                Desktop.Require(PreviousMatch(bound, item), "确认时的控件已变化，已取消后续操作。");
            bool skip = Demo || bound != null;
            Verified = false;
            Highlight(frame, item, point);
            Phase("等待操作  " + (index + 1) + " / " + count);
            bool full = Scope.Picture && !Demo && (ai || Scope.Ocr || index == count - 1 || script[index + 1].kind == "point");
            frame = await Scope.Act(frame, step, point, full, skip ? (Func<Review, Task<bool>>)null : Ask, ct);
            ct.ThrowIfCancellationRequested();
            Steps++;
            Note(summary + "   ·   " + frame.Elapsed + " ms");
            history.Add(summary);
            Show(frame);
            if (frame.FocusChanged)
            {
                Note("目标窗口已切到前台。请检查应用是否打开了弹窗。");
                if (index + 1 < count)
                {
                    Final = "已暂停";
                    return;
                }
            }
        }
        if (ai && !Dry)
        {
            Final = "已到规划上限";
            return;
        }
        if (!Dry && Scope.Picture && frame.View.image == null)
        {
            try
            {
                frame = await Read(true, ct);
            }
            catch (CaptureUnavailable) when (Demo && Verified)
            {
                ct.ThrowIfCancellationRequested();
                Note("此环境无法预览，已通过练习窗口的控件核对结果。");
            }
        }
        Final = Dry ? "演练结束" : Verified ? "已核对结果" : "步骤已执行";
    }
}
