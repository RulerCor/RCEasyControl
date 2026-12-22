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
    public int duration, controlId;
    internal int DraftEnd;
    public PointAction pointer;
    static readonly Regex PointLine = new Regex(@"^(点击|双击|滚动|拖动|click|double|scroll|drag)\s+@(\d+)[,，]\s*(\d+)(?:\s+(-?\d+)|\s+(?:到|to)\s+@(\d+)[,，]\s*(\d+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex WaitLine = new Regex(@"^(等待出现|等待消失|核对|wait for|wait gone|verify)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex EnterLine = new Regex(@"^(?:set|type)\s+(?:(#\d+|「[^」]+」)\s+)?(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex NameLine = new Regex(@"^(click|press|toggle|select)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public bool Changes => kind == "control" || kind == "point" || kind == "keys";
    public bool NeedsImage => kind == "point" || kind == "change";
    public static Instruction[] Compile(string text)
    {
        Desktop.Require(!string.IsNullOrWhiteSpace(text) && text.Length <= 8000, "请输入任务，最多 8000 字符。");
        var instructions = new List<Instruction>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        // 行解析统一换行符。编辑定位仍按提交原文的索引计算。
        for (int i = 0, offset = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            int end = offset + lines[i].Length;
            offset = end + (end + 1 < text.Length && text[end] == '\r' && text[end + 1] == '\n' ? 2 : 1);
            if (line == "")
                continue;
            try
            {
                var instruction = Parse(line);
                instruction.DraftEnd = end - (lines[i].Length - lines[i].TrimEnd().Length);
                instructions.Add(instruction);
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
        var keys = Regex.Match(line, @"^(?:按键|keys)\s+#([0-9]+)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (keys.Success)
        {
            cmd.kind = "keys";
            cmd.operand = TargetKeys.Normalize(keys.Groups[2].Value);
            cmd.controlId = Int(keys.Groups[1].Value);
            Desktop.Require(cmd.controlId > 0 && cmd.controlId <= Desktop.MaxItems && TargetKeys.IsEditKey(cmd.operand),
                "请输入编辑框编号和支持的选区按键。");
            return cmd;
        }
        var change = Regex.Match(line, @"^(?:等待画面变化|wait change)(?:\s+([0-9]+)(?:\s*ms)?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (change.Success)
        {
            cmd.kind = "change";
            cmd.duration = change.Groups[1].Success ? Int(change.Groups[1].Value) : 4000;
            Desktop.Require(cmd.duration > 0 && cmd.duration <= 15000, "等待画面变化可设置 1 至 15000 毫秒。");
            return cmd;
        }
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
        var expansion = Desktop.ExpansionCommand.Match(line);
        if (expansion.Success)
        {
            Desktop.Require(expansion.Groups["number"].Success || !string.IsNullOrWhiteSpace(expansion.Groups["label"].Value), "控件名为空。");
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
    internal IReadOnlyList<LocalReviewRow> LocalRows;
    internal bool PriorActions;
}

internal sealed class LocalReviewRow
{
    internal readonly int Number, DraftEnd;
    internal readonly string Heading, Value;

    internal LocalReviewRow(int number, Instruction instruction, Step step, Item item)
    {
        Number = number;
        DraftEnd = instruction.DraftEnd;
        Value = step.op == "set" ? step.text : null;
        Heading = Value != null ? "替换 " + item + " 的全部内容" : step.Describe(item);
    }
}

sealed class Runbook
{
    public Session Scope;
    public Action<string> Note;
    public Action<string> Phase;
    public Action<Frame> Show;
    public Func<Review, Task<bool>> Ask;
    public Action<Frame, Item, PointAction> Highlight;
    public Func<Frame, Item, PointAction, string, CancellationToken, Task> Guide;
    public string TaskText;
    public bool Demo, ReadOnly, Dry;
    public ModelOptions Model;
    internal string ModelTextReview
    {
        get; set;
    }
    internal IReadOnlyList<string> PriorUserRequests
    {
        get; set;
    }
    internal bool ModelTurnCompleted
    {
        get; private set;
    }
    public int ModelLimit = 12;
    public string Final;
    public int Steps;
    public bool Verified, CanBatch = true;
    readonly Dictionary<int, Item> approved = new Dictionary<int, Item>();
    internal static bool IsRisk(string s) => Regex.IsMatch((s ?? "").Normalize(System.Text.NormalizationForm.FormKC).Replace("_", " "), @"付款|购买|支付|订单|汇款|转账|删除|移除|清空|发送|发表|发布|共享|分享|下载|上传|下单|注销|订阅|确定|同意|允许|开通|充值|签署|授权|密钥|口令|密码|验证码|安装|卸载|运行|提交|确认|保存|重置|格式化|关闭|退出|登录|\b(pay|buy|send|submit|publish|confirm|approve|accept|authorize|order|checkout|sign out|upload|download|subscribe|uninstall|logout|allow|share|install|delete|remove|erase|post|purchase|transfer|password|reset|run|apply|save|sign in|login|close)\b", RegexOptions.IgnoreCase);
    async Task Preflight(Instruction[] script, Frame first, CancellationToken ct)
    {
        if (!CanBatch || Dry || Demo || !Scope.Strict || script.Count(x => x.Changes) < 2 || script.Count(x => x.Changes) > 12 || script.Any(x => x.kind == "point" || x.kind == "keys" || x.kind == "change"))
            return;
        var checkedItems = new Dictionary<int, Item>();
        var list = new List<string>();
        var rows = new List<LocalReviewRow>();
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
            if (!i.IsDirect(s.op) || i.radio != null || i.richClass != null || IsRisk(i.nativeName ?? i.name) || checkedItems.Values.Any(x => x.rid == i.rid))
                return;
            checkedItems.Add(k, i);
            list.Add((k + 1) + "    " + s.Describe(i));
            rows.Add(new LocalReviewRow(k + 1, script[k], s, i));
        }
        ct.ThrowIfCancellationRequested();
        if (!await Consent(new Review
        {
            Title = "确认本次后台操作",
            Message = Scope.Target + "\n\n" + string.Join("\n\n", list),
            LocalRows = rows.Any(row => row.Value != null) ? rows : null,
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
        using var activity = Ledger.Shared.BeginTask(ReadOnly ? ActivityJournal.TaskKind.Read : ActivityJournal.TaskKind.Runbook);
        if (Guide != null)
            Dry = true;
        Scope.Progress = Phase;
        Scope.Activity = activity;
        var queued = Stopwatch.StartNew();
        using (await WindowQueue.Enter(Scope.Target, Phase, ct).ConfigureAwait(false))
        {
            activity.RecordPhase(ActivityJournal.PhaseKind.QueueWait, queued.Elapsed, true);
            ct.ThrowIfCancellationRequested();
            Scope.Token.ThrowIfCancellationRequested();
            await StartCore(ct).ConfigureAwait(false);
            activity.Complete(Final != "已暂停" && Final != "模型已暂停" && Final != "已到规划上限");
        }
    }
    Task<bool> Consent(Review review) => Ledger.Measure(Scope.Activity, ActivityJournal.PhaseKind.Consent, () => Ask(review));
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
            if (!await Consent(new Review
            {
                Title = "允许模型读取此窗口？",
                Message = "目标  " + Scope.Target + "\n服务  " + host + "\n模型  " + Model.Model + "\n\n本次将发送任务、已执行的操作摘要、控件名称" + (Scope.Picture ? "、单窗口画面" : "") + (Scope.Ocr ? "、识别文字" : "") + (string.IsNullOrWhiteSpace(Model.Directions) ? "" : "、自定义偏好") + "。" + (Guide != null ? "仅引导，不代替你操作。" : Scope.Points ? "模型可提出画面操作，执行前会标出落点并单独确认。" : "") + ModelTextReview,
                Warning = (Dry ? "演练也会调用模型。" : "最多 " + ModelLimit + " 轮，真实动作逐次确认。") + "请先检查窗口内容，避免发送隐私信息。"
            }))
                throw new OperationCanceledException();
        }
        else if (script.Any(x => x.kind == "point"))
            Desktop.Require(Scope.Points && Scope.Picture, "请先启用窗口画面和画面操作。");
        if (!ai && script.Any(x => x.kind == "change"))
            Desktop.Require(Scope.Picture, "等待画面变化前，请勾选「附带画面」。");
        var history = PriorUserRequests?.ToList() ?? new List<string>();
        var first = await Read(ai ? Scope.Picture : Scope.Ocr || script[0].NeedsImage || Guide != null && Scope.Picture, ct);
        if (!ai)
            await Preflight(script, first, ct);
        Frame frame = first;
        int count = ai ? ModelLimit : script.Length;
        string prior = null;
        for (int index = 0; index < count; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (index > 0 && !Dry && !Demo && Scope.Pace == ActionPace.Deliberate)
                await Task.Delay(540, ct).ConfigureAwait(false);
            Phase((ai ? "规划 " : "指令 ") + (index + 1) + " / " + count);
            var cmd = ai ? null : script[index];
            if (!ai && cmd.kind == "keys")
            {
                var edit = Desktop.ResolveSnapshot(frame.View, new Step { op = "set", id = cmd.controlId, text = " " });
                Desktop.Require(edit.direct && edit.kind == "Edit", "该编号不是支持后台操作的编辑框。");
                Highlight(frame, edit, null);
                if (Dry)
                {
                    Note("演练   " + cmd.source);
                    if (Guide != null)
                    {
                        await Guide(frame, edit, null, cmd.operand, ct).ConfigureAwait(false);
                        break;
                    }
                    continue;
                }
                Verified = false;
                frame = await Scope.EditKeys(frame, cmd.controlId, cmd.operand, Ask, Scope.Picture, Scope.Ocr, ct);
                Steps++;
                Show(frame);
                Note("已核对选区   " + cmd.operand);
                if (frame.FocusChanged)
                {
                    Final = "已暂停";
                    return;
                }
                continue;
            }
            if (!ai && cmd.kind == "change")
            {
                if (Dry)
                {
                    Note("演练   " + cmd.source);
                    continue;
                }
                if (frame.View.image == null)
                    frame = await Read(true, ct);
                frame = await Scope.WaitChange(frame, null, cmd.duration, ct);
                Show(frame);
                Note("已观察到画面变化，仍需核对任务结果。");
                continue;
            }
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
                    GuideOnly = Guide != null,
                    Directions = Model.Directions,
                    AllowPoint = Scope.Points && frame.PointGrant,
                    BackgroundOnly = Scope.Strict
                };
                if (PriorUserRequests?.Count > 0)
                    Desktop.Require(Scope.IsValid(), "窗口或授权已失效，请重新选择。");
                step = await Ledger.Measure(Scope.Activity, ActivityJournal.PhaseKind.Model,
                    () => Planner.Next(TaskText, frame.View, history, ct, planner, frame.OcrSummary()));
                ct.ThrowIfCancellationRequested();
                if (step.op == "guide")
                {
                    Desktop.Require(Guide != null && Dry, "只允许在引导模式显示提示。");
                    var selected = frame.View.items.Single(i => i.id == step.id);
                    Note(step.text);
                    Highlight(frame, selected, null);
                    await Guide(frame, selected, null, step.text, ct).ConfigureAwait(false);
                    Final = "已给出引导";
                    ModelTurnCompleted = true;
                    return;
                }
                if (step.op == "done" || step.op == "stop")
                {
                    Note("模型反馈   " + step.text);
                    Final = step.op == "done" ? "模型报告完成" : "模型已暂停";
                    ModelTurnCompleted = step.op == "done";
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
            string summary = item != null ? step.Summary(item) : Instruction.PointSummary(point);
            if (Dry)
            {
                Note("演练   " + summary + (item != null && !item.IsDirect(step.op) ? (Scope.Strict ? "   当前模式会拒绝" : "   可能切至前台") : ""));
                Highlight(frame, item, point);
                if (Guide != null)
                {
                    await Guide(frame, item, point, summary, ct).ConfigureAwait(false);
                    Final = "已给出引导";
                    ModelTurnCompleted = ai;
                    return;
                }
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
            bool full = Scope.Picture && !Demo && (ai || Scope.Ocr || index == count - 1 || script[index + 1].NeedsImage);
            var ask = skip ? null : Ask;
            if (ask != null && !ai && step?.op == "set")
            {
                var row = new LocalReviewRow(index + 1, cmd, step, item);
                ask = review =>
                {
                    review.LocalRows = new[] { row };
                    review.PriorActions = Steps > 0;
                    return Ask(review);
                };
            }
            frame = await Scope.Act(frame, step, point, full, ask, ct);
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
