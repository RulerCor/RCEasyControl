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
    internal bool ModelAccess, CanOfferRoutine, Reusable;
    internal bool AllowRoutine { get; set; }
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
    internal Func<Frame, Item, PointAction, string, CancellationToken, Task> PointOut;
    internal FollowPoint Suggested { get; private set; }
    internal bool Indicated { get; private set; }
    internal FollowPoint Referent;
    internal FollowPoint.Request ReferenceRequest;
    public string TaskText;
    public bool Demo, ReadOnly, Dry;
    public ModelOptions Model;
    internal bool Consumer;
    // Present only for a local text/voice submission. Bound to one target and
    // model. Called at queue handoff and again with the actual dispatch frame.
    internal Func<Review, Task<bool>> CheckSubmission;
    internal bool StartVisual;
    internal string OriginalRequest;
    internal Func<bool> StillAllowed;
    internal Action ReserveRequest;
    void CheckDeadline(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (StillAllowed != null && !StillAllowed())
            throw new OperationCanceledException("当前授权已结束。");
    }
    // A page label or a model response alone is not a user request to carry
    // out an external effect. Never convert those into a click-through dialog.
    static readonly string[] Consequences = {
        @"删除|移除|清空|销毁|格式化|\b(delete|remove|erase|wipe|format)\b",
        @"转账|付款|支付|汇款|下单|购买|充值|订阅|\b(pay|buy|checkout|purchase|subscribe|transfer)\b",
        @"发送|发给|提交|发表|投递|发布|上传|共享|分享|\b(send|submit|publish|post|upload|share)\b",
        @"卸载|安装|\b(install|uninstall)\b"
    };
    static void RequireRequestedEffect(string request, Item item, Step step)
    {
        // An explicit "only read" or "do not change" applies to every mutation,
        // including a pointer gesture with no control label.
        string words = (request ?? "").Normalize(System.Text.NormalizationForm.FormKC);
        const RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
        // “勾选「只看直达」” names a checkbox. Only skip the label's leading “只”;
        // an independent “只看” or “不要修改” still applies to the full request.
        string limits = Regex.Replace(words, @"((?<!不|别|勿|禁止|不要|不用|不可|不许|不必|无需)(?:勾选|选中)(?:[ \t]*[「“""])?)只(?=看)", "$1",
            options, TimeSpan.FromMilliseconds(80));
        if (Regex.IsMatch(limits, @"(?:只|仅)(?:需要?|用|要|允许|帮我|给我)?(?:查看|看一?下|看|读取|读出?|告诉我|说明|解释|分析|描述|回答|总结|核对)|(?:不(?:要|用|可|必|许)|禁止|别|勿)(?:做任何|做|进行)?(?:修改|改动|更改|变更|写入|输入|覆盖|操作|点击)|\b(?:read[- ]only|(?:only|just) (?:read|tell|describe|explain|inspect|summarize)|(?:do not|don't|never) (?:modify|change|edit|click|write|type))\b",
            options, TimeSpan.FromMilliseconds(80)))
            throw new InvalidOperationException("这一步超出了你说的范围，已停止。");
        if (item == null || step == null || (step.op != "press" && step.op != "toggle")) return;
        var label = ((item.nativeName ?? "") + " " + item.name).Normalize(System.Text.NormalizationForm.FormKC);
        foreach (var pattern in Consequences)
        {
            if (!Regex.IsMatch(label, pattern, options)) continue;
            if (!Regex.IsMatch(words, pattern, options) ||
                Regex.IsMatch(words, @"(?:不(?:要|用|可|能|许|必)?|别|禁止|勿|never\b|do not\b|don't\b)\s*(?:" + pattern + ")", options))
                throw new InvalidOperationException("这一步超出了你说的范围，已停止。");
        }
    }
    internal static Instruction[] ExplicitSteps(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 1000) return null;
        // A trailing request to read back a result does not grant any additional action.
        raw = Regex.Replace(raw.Trim(), @"[,，]\s*(?:然后|再|并)?(?:根据(?:窗口|页面)?结果)?(?:告诉我|回复我|读给我听)(?:结果)?[。！!]?\z", "",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));
        if (IsRisk(raw) ||
            Regex.IsMatch(raw, @"不|别|勿|停止|取消|改成|换成|还是|哪里|在哪|什么|如何|能否|只看|告诉|如果|假如|[?？]|\b(no|never|don't|not|cancel|stop|rather|instead|if|which|where|how)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return null;
        try
        {
            if (!Spoken.TryConvert(raw, out var source)) return null;
            var steps = Instruction.Compile(source);
            return steps.Length <= 6 && steps.All(s => s.kind == "control") ? steps : null;
        }
        catch { return null; }
    }
    internal static bool SameAsRequested(View view, Instruction[] instructions, int index, Item candidate, Step step)
    {
        if (view == null || view.truncated || instructions == null || index < 0 || index >= instructions.Length || candidate == null) return false;
        try
        {
            var exact = Desktop.Parse(view, instructions[index].source);
            return exact.op == step.op && (step.op != "set" || exact.text == step.text) &&
                PreviousMatch(Desktop.ResolveSnapshot(view,exact),candidate);
        }
        catch { return false; }
    }
    internal string Reply { get; private set; }
    internal bool FollowUp { get; private set; }
    internal bool Paused { get; private set; }
    internal static bool RoutineCandidate(Item item, Step step, string task)
    {
        if (item == null || step == null || string.IsNullOrWhiteSpace(task) || task.Length > 1000 ||
            IsRisk(task) || !item.IsDirect(step.op) || item.radio != null || item.richClass != null ||
            item.hwnd == IntPtr.Zero || item.op != step.op || string.IsNullOrEmpty(item.rid)) return false;
        var label = (item.nativeName ?? item.name ?? "").Trim();
        if (label.Length == 0 || label.Length > 28 || IsRisk(label)) return false;
        // This list bounds an explicit grant. It never infers an action from user text.
        if (step.op == "press" && item.kind == "Button")
            return Regex.IsMatch(label, @"\A(?:查询|查找|搜索|筛选|过滤|预览|放大|缩小|下一页|上一页|Search|Find|Filter|Preview|Zoom in|Zoom out|Next page|Previous page)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return step.op == "set" && item.kind == "Edit" && !string.IsNullOrWhiteSpace(step.text) &&
            step.text.Length <= 96 && task.Contains(step.text) && !IsRisk(step.text) &&
            Regex.IsMatch(label, @"\A(?:目的地|出发地|城市|地点|查询|关键字|关键词|查找|搜索|搜索框|筛选|Destination|Origin|City|Location|Search|Find|Filter|Query|Keywords?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            Regex.IsMatch(step.text, @"\A[\p{L}\p{M}\p{Nd} .·-]{1,96}\z", RegexOptions.CultureInvariant);
    }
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
    async Task<Frame> Read(bool image, CancellationToken ct, bool allowPoint = true)
    {
        Phase("读取窗口");
        var f = await Scope.Read(image, image && Scope.Ocr, ct, allowPoint);
        ct.ThrowIfCancellationRequested();
        Show(f);
        return f;
    }
    public async Task Start(CancellationToken ct)
    {
        using var trace = TraceBook.Begin(TraceEvent.TaskStart, ReadOnly ? 1 : Guide != null ? 2 : 3);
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
            try
            {
                await StartCore(ct).ConfigureAwait(false);
                bool success = Final != "已暂停" && Final != "模型已暂停" && Final != "已到规划上限";
                activity.Complete(success);
                TraceBook.Mark(success ? TraceEvent.Done : FollowUp ? TraceEvent.AwaitingInput : TraceEvent.TaskFailure,
                    Steps, ms: queued.ElapsedMilliseconds);
            }
            catch (Exception error)
            {
                TraceBook.Mark(error is OperationCanceledException ? TraceEvent.Cancelled : TraceEvent.TaskFailure,
                    Steps, error, queued.ElapsedMilliseconds);
                throw;
            }
        }
    }
    Task<bool> Consent(Review review) => Ledger.Measure(Scope.Activity, ActivityJournal.PhaseKind.Consent, () => Ask(review));
    async Task StartCore(CancellationToken ct)
    {
        if (Consumer && !Demo && (Model != null || ReadOnly)) Scope.OptionalPicture = true;
        if (ReadOnly)
        {
            var seen = await Read(Scope.Picture, ct);
            if (seen.View.mixedProcesses) Note("窗口含其他进程的内容，已跳过画面，仅显示本窗口控件。");
            Note("已读取 " + seen.View.items.Count + " 项控件，耗时 " + seen.Elapsed + " ms。");
            Final = "已读取";
            return;
        }
        var ai = Model != null;
        bool adaptive = ai && Consumer && !Demo && Scope.Picture && Scope.Ocr && Scope.Points;
        bool visual = Scope.Picture && (!adaptive || StartVisual);
        var script = ai ? null : Instruction.Compile(TaskText);
        bool submitted = ai && Consumer && CheckSubmission != null;
        var explicitSteps = !submitted && ai && Consumer && !Dry && (PriorUserRequests == null || PriorUserRequests.Count == 0)
            ? ExplicitSteps(OriginalRequest) : null;
        bool runRoutine = false;
        bool usedRoutine = false;
        var automaticTargets = new HashSet<string>(StringComparer.Ordinal);
        if (submitted)
        {
            Planner.Endpoint(Model);
            Desktop.Require(!string.IsNullOrWhiteSpace(Model.Model), "请先选择模型。");
            if (!await CheckSubmission(null).ConfigureAwait(false)) throw new OperationCanceledException();
            CheckDeadline(ct);
        }
        else if (ai)
        {
            var host = Planner.Endpoint(Model).GetLeftPart(UriPartial.Authority);
            Desktop.Require(!string.IsNullOrWhiteSpace(Model.Model), "请在设置中填写模型名称。");
            bool reusableScope = Consumer && !Dry && Scope.BackgroundFirst && (adaptive || !visual && !Scope.Ocr && !Scope.Points);
            string shared = "本次将发送任务、已执行的操作摘要、控件名称" +
                (!adaptive && Scope.Picture ? "、单窗口画面" : "") + (!adaptive && Scope.Ocr ? "、识别文字" : "") +
                (string.IsNullOrWhiteSpace(Model.Directions) ? "" : "、自定义偏好") + "。";
            if (adaptive)
                shared += StartVisual ? "本次也会发送选定窗口的画面和识别出的文字。" :
                    "任务需要时，也会发送选定窗口的画面和识别出的文字。";
            var access = new Review
            {
                ModelAccess = Consumer,
                CanOfferRoutine = reusableScope && !visual && explicitSteps != null,
                Reusable = reusableScope && Guide == null && (PriorUserRequests == null || PriorUserRequests.Count == 0),
                Title = Consumer ? (Dry ? "允许模型查看窗口？" : "允许查看窗口并开始任务？") : "允许模型读取此窗口？",
                Message = "目标  " + Scope.Target + "\n服务  " + host + "\n模型  " + Model.Model +
                    (string.IsNullOrEmpty(Model.Mode) ? "" : " · " + ModelCatalog.ModeName(Model.Mode) + "\n" + ModelCatalog.ModeHint(Model.Mode)) +
                    "\n\n" + shared + (Guide != null ? "仅引导，不代替你操作。" :
                    Scope.Points ? "画面操作会标出落点，执行前单独确认。" : "") +
                    (Scope.Policy == InputPolicy.Automatic ? "优先在后台完成，需要切到前台时会另行询问。" : "") + ModelTextReview,
                Warning = (Dry ? "仅预览也会调用模型。" : "最多 " + ModelLimit + " 轮。" + (Consumer ? "" : "真实动作逐次确认。")) +
                    "请避开含有隐私的窗口。模型服务可能收费。"
            };
            if (Consumer)
            {
                string provider = Model.Model + "   ·   " + host;
                if (!string.IsNullOrEmpty(Model.Mode)) provider += "\n" + ModelCatalog.ModeName(Model.Mode) + "  " + ModelCatalog.ModeHint(Model.Mode);
                var parts = "任务、操作摘要和控件名称" + (string.IsNullOrWhiteSpace(Model.Directions) ? "" : "、自定义偏好");
                if (Scope.Picture)
                    parts += (adaptive && !StartVisual ? "，必要时包括" : "，包括") + "此窗口画面" + (Scope.Ocr ? "和识别文字" : "");
                access.Message = Scope.Target + "\n" + provider + ModelTextReview + "\n\n发送" + parts + "。";
                access.Warning = (Dry ? "只提供建议，不执行操作。" : Scope.Policy == InputPolicy.Automatic ?
                    "优先后台操作。切到前台或点击画面前会再问你。" : Scope.Points ?
                    "点击画面前会再问你。" : "") + "模型服务可能收费。";
            }
            if (!await Consent(access)) throw new OperationCanceledException();
            CheckDeadline(ct);
            runRoutine = access.CanOfferRoutine && access.AllowRoutine;
        }
        else if (script.Any(x => x.kind == "point"))
            Desktop.Require(Scope.Points && Scope.Picture, "请先启用窗口画面和画面操作。");
        if (!ai && script.Any(x => x.kind == "change"))
            Desktop.Require(Scope.Picture, "等待画面变化前，请勾选「附带画面」。");
        if (adaptive)
        {
            await Scope.CheckDirection(ct).ConfigureAwait(false);
            CheckDeadline(ct);
        }
        var history = PriorUserRequests?.ToList() ?? new List<string>();
        var first = await Read(ai ? visual : Scope.Ocr || script[0].NeedsImage || Guide != null && Scope.Picture, ct);
        if (!ai)
            await Preflight(script, first, ct);
        Frame frame = first;
        Item referenced = null;
        bool? desired = FollowPoint.Desired(ReferenceRequest);
        bool constrained = ai && !Dry && ReferenceRequest != FollowPoint.Request.None;
        if (constrained)
        {
            Desktop.Require(Referent != null && ReferenceRequest != FollowPoint.Request.Unclear,
                "请先让我指出一个明确的按钮或开关，再告诉我要怎么操作。");
            Desktop.Require(Referent.IsSwitch == desired.HasValue, "请说明要点击哪个按钮，或要打开、关闭哪个开关。");
            referenced = Referent.Revalidate(first.View, DateTime.UtcNow);
        }
        int count = ai ? ModelLimit : script.Length;
        string prior = null;
        bool explainedLimit = false, reconsidered = false, retryWithControls = false;
        async Task<Frame> ReadAfterMiss()
        {
            retryWithControls = true;
            const string reason = "画面落点未通过核对，操作未发出。请根据现有控件重新规划，找不到可用控件时说明原因。";
            history.Add(reason);
            Note(reason);
            prior = null;
            TraceBook.Mark(TraceEvent.RetryRead);
            return await Read(visual, ct, false).ConfigureAwait(false);
        }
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
                if (frame.View.mixedProcesses && !explainedLimit && Scope.Picture)
                {
                    Note("窗口含其他进程的内容，已跳过画面，仅使用本窗口控件。");
                    explainedLimit = true;
                }
                if (frame.View.controlsOnly && frame.View.items.Count == 0)
                {
                    TraceBook.Mark(TraceEvent.NoControls);
                    Reply = "这个窗口没有提供可读取的控件，也无法单独取得画面。请打开要操作的具体页面。";
                    Note(Reply);
                    Paused = true;
                    Final = "已暂停";
                    return;
                }
                Phase("等待模型  " + (index + 1) + " / " + count);
                var planner = new ModelOptions
                {
                    Url = Model.Url,
                    UseSystemProxy = Model.UseSystemProxy,
                    Model = Model.Model,
                    Responses = Model.Responses,
                    Mode = Model.Mode,
                    Key = Model.Key,
                    GuideOnly = Guide != null,
                    ResolvePermissionQuestion = reconsidered,
                    CanPointOut = PointOut != null && !constrained,
                    CanRequestView = adaptive && !visual && !frame.View.controlsOnly && !usedRoutine && !constrained && index + 1 < count,
                    ReferentId = referenced?.id ?? 0,
                    Directions = Model.Directions,
                    AllowPoint = Scope.Points && frame.PointGrant && !retryWithControls,
                    BackgroundOnly = Scope.Strict
                };
                if (PriorUserRequests?.Count > 0)
                    Desktop.Require(Scope.IsValid(), "窗口或授权已失效，请重新选择。");
                await Scope.CheckDirection(ct).ConfigureAwait(false);
                CheckDeadline(ct);
                ReserveRequest?.Invoke();
                TraceBook.Mark(TraceEvent.Plan, index+1);
                step = await Ledger.Measure(Scope.Activity, ActivityJournal.PhaseKind.Model,
                    () => Planner.Next(TaskText, frame.View, history, ct, planner, frame.OcrSummary()));
                await Scope.CheckDirection(ct).ConfigureAwait(false);
                CheckDeadline(ct);
                if (step.op == "view")
                {
                    Desktop.Require(planner.CanRequestView && ReferenceEquals(Scope.Match(frame.View.token), frame),
                        "本轮无法重新读取窗口画面。");
                    visual = true;
                    runRoutine = false;
                    frame = await Read(true, ct);
                    prior = null;
                    continue;
                }
                if (step.op == "guide")
                {
                    var indicate = Guide ?? PointOut;
                    Desktop.Require(indicate != null && (Dry || Consumer), "此请求不支持显示指引。");
                    var selected = frame.View.items.Single(i => i.id == step.id);
                    Reply = step.text;
                    Note(step.text);
                    Highlight(frame, selected, null);
                    await indicate(frame, selected, null, step.text, ct).ConfigureAwait(false);
                    Indicated = true;
                    if (Consumer && !frame.View.truncated) Suggested = FollowPoint.Bind(frame,selected,out _);
                    Final = "已给出引导";
                    ModelTurnCompleted = true;
                    return;
                }
                if (step.op == "ask")
                {
                    TraceBook.Mark(TraceEvent.ModelAsk);
                    if (submitted && !reconsidered && index + 1 < count && !constrained &&
                        Planner.PermissionEcho(OriginalRequest, step.text))
                    {
                        // An observation may have resolved the question while the
                        // model was thinking. Never replay an earlier operation.
                        reconsidered = true;
                        TraceBook.Mark(TraceEvent.Reconsider);
                        frame = await Read(visual, ct);
                        continue;
                    }
                }
                if (step.op == "done" || step.op == "stop" || step.op == "ask")
                {
                    Reply = step.op == "stop" && frame.View.mixedProcesses && Scope.Picture ?
                        "窗口含其他进程的内容，只能读取本窗口的控件。\n" + step.text : step.text;
                    FollowUp = step.op == "ask";
                    Paused = step.op != "done";
                    Note("模型反馈   " + step.text);
                    Final = step.op == "done" ? "模型报告完成" : "模型已暂停";
                    ModelTurnCompleted = step.op == "done" || FollowUp;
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
            if (constrained)
            {
                Desktop.Require(point == null && step != null && step.id == referenced.id &&
                    step.op == (desired.HasValue ? "toggle" : "press"), "模型选中的动作与刚才指示的控件不一致，已停止。");
                Referent.Revalidate(frame.View, DateTime.UtcNow);
                if (desired.HasValue && referenced.checkState == desired)
                {
                    Reply = desired.Value ? "当前已勾选，无需操作。" : "当前未勾选，无需操作。";
                    Final = "已核对状态";
                    Verified = ModelTurnCompleted = true;
                    return;
                }
            }
            if (point != null && frame.View.image == null)
                frame = await Read(true, ct);
            if (point == null)
                item = Desktop.ResolveSnapshot(frame.View, step);
            else if (Dry)
                await Task.Run(() => PilotPointer.Validate(frame.View, point, Scope.ForegroundPoints), ct);
            string summary = item != null ? step.Summary(item) : Instruction.PointSummary(point);
            if (Dry)
            {
                Reply = summary;
                Note((Consumer ? "下一步   " : "演练   ") + summary + (item != null && !item.IsDirect(step.op) ? (Scope.Strict ? "   当前模式会拒绝" : "   可能切至前台") : ""));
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
            bool full = !Demo && (ai ? visual : Scope.Picture && (Scope.Ocr || index == count - 1 || script[index + 1].NeedsImage));
            var ask = skip ? null : submitted ? CheckSubmission : Ask;
            if (submitted)
            {
                RequireRequestedEffect(OriginalRequest, item, step);
                Phase("正在操作  " + summary);
            }
            if (ask != null && ai && !constrained && runRoutine && index < 6 && point == null &&
                RoutineCandidate(item, step, OriginalRequest) && SameAsRequested(frame.View, explicitSteps, index, item, step) &&
                automaticTargets.Add(item.rid) &&
                (step.op != "set" || Native.EmptyEditor(Scope.Target, item.hwnd)))
            {
                step.EmptyOnly = step.op == "set";
                // Once an action uses the routine grant, the rest of this task stays controls-only.
                usedRoutine = true;
                // Keep Session's privacy, receipt, identity and cancellation checks.
                ask = request => Task.FromResult((StillAllowed == null || StillAllowed()) && request.Control != null && PreviousMatch(item, request.Control) &&
                    request.Control.hwnd == item.hwnd && !ct.IsCancellationRequested);
                Phase("正在操作  " + summary);
            }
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
            if (ai) CheckDeadline(ct);
            if (constrained)
            {
                frame = await Scope.Act(frame, step, null, full, review =>
                {
                    review.Message += "\n\n刚才指示的控件  " + referenced.name;
                    return ask(review);
                }, ct, verifyObservation: view => Referent.RevalidateForDispatch(view, DateTime.UtcNow), checkAfter: desired);
            }
            else
            {
                try { frame = await Scope.Act(frame, step, point, full, ask, ct); }
                catch (PilotPointer.PointerFailure) when (point != null && submitted && !retryWithControls && index + 1 < count)
                {
                    frame = await ReadAfterMiss();
                    continue;
                }
            }
            ct.ThrowIfCancellationRequested();
            Steps++;
            Note(summary + "   ·   " + frame.Elapsed + " ms");
            history.Add(summary);
            Show(frame);
            if (constrained)
            {
                Reply = desired.HasValue ? (desired.Value ? "已读回勾选状态。" : "已读回未勾选状态。") :
                    "已向「" + referenced.name + "」发出点击，并重新读取窗口。";
                if (frame.FocusChanged) Reply += "目标窗口切到了前台，请核对结果。";
                Final = "已重新读取窗口";
                Verified = desired.HasValue;
                ModelTurnCompleted = true;
                return;
            }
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
            Paused = true;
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
        Final = Dry ? Consumer ? "已预览，未执行" : "演练结束" : Verified ? "已核对结果" : "步骤已执行";
    }
}
