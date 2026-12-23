using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Windows;
using System.Runtime.InteropServices;

sealed class Frame
{
    public View View;
    public OcrLine[] Text = new OcrLine[0];
    public long Elapsed;
    internal VisualDelta.Result Difference;
    public bool FocusChanged, PointGrant;
    public int Added, Removed;
    public Rect Bounds;
    public string[] Changed = new string[0];
    internal string PreviousToken
    {
        get; private set;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int left, top, right, bottom;
    }
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out Box rect, int l);
    public void MarkPosition()
    {
        Box r;
        if (View.image != null && DwmGetWindowAttribute(View.target.H, 9, out r, 16) == 0 && r.right > r.left && r.bottom > r.top)
            Bounds = new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top);
    }
    public Rect PixelRect(Item i)
    {
        if (i == null || View.image == null || Bounds.Width <= 0 || Bounds.Height <= 0 || i.bounds.IsEmpty)
            return Rect.Empty;
        Rect area = Bounds;
        if (View.crop != Int32Rect.Empty)
        {
            var box = View.crop;
            double cx = Bounds.Width / View.sourceWidth, cy = Bounds.Height / View.sourceHeight;
            area = new Rect(Bounds.X + box.X * cx, Bounds.Y + box.Y * cy, box.Width * cx, box.Height * cy);
        }
        var r = Rect.Intersect(area, i.bounds);
        if (r.IsEmpty)
            return Rect.Empty;
        double sx = View.image.PixelWidth / area.Width, sy = View.image.PixelHeight / area.Height;
        return new Rect((r.X - area.X) * sx, (r.Y - area.Y) * sy, r.Width * sx, r.Height * sy);
    }
    public void Compare(Frame old)
    {
        PreviousToken = old?.View.token;
        if (old == null)
            return;
        var before = new HashSet<string>(old.View.items.Select(Key));
        var after = new HashSet<string>(View.items.Select(Key));
        Added = after.Count(x => !before.Contains(x));
        Removed = before.Count(x => !after.Contains(x));
        Changed = View.items.Where(x => !before.Contains(Key(x))).Take(12)
            .Select(x => x + (x.expansion.HasValue ? " · " + x.ExpansionLabel : "")).ToArray();
    }
    static string Key(Item i) => i.rid + "\n" + i.op + "\n" + i.name + i.ValueLabel + "\n" + i.ExpansionLabel;
    public bool Has(string fragment) => View.items.Any(i => Contains(i.name, fragment)) || Text.Any(i => Contains(i.text, fragment));
    static bool Contains(string s, string fragment) => s != null && s.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
    public string OcrSummary()
    {
        var labels = new HashSet<string>(View.items.Select(x => x.name), StringComparer.OrdinalIgnoreCase);
        var buffer = new StringBuilder();
        foreach (var line in Text)
        {
            if (buffer.Length >= 3000)
                break;
            if (!string.IsNullOrWhiteSpace(line.text) && labels.Add(line.text))
                buffer.AppendLine(line.text);
        }
        return buffer.ToString();
    }
    static string Route(Item i, bool strict) => i.op == "" ? "read" : i.direct ? "background" : strict ? "unavailable" : "accessibility";
    object ItemData(Item i, bool strict)
    {
        var b = PixelRect(i);
        return new
        {
            i.id,
            i.name,
            i.kind,
            i.op,
            limits = i.Numeric ? new[] { i.minimum, i.maximum, i.position } : null,
            route = Route(i, strict),
            rect = b.IsEmpty ? null : new[] { (int)b.X, (int)b.Y, (int)Math.Ceiling(b.Width), (int)Math.Ceiling(b.Height) }
        };
    }
    static bool SameControl(Item old, Item current, bool strict) =>
        old.rid == current.rid && old.name == current.name && old.kind == current.kind && old.op == current.op &&
        Route(old, strict) == Route(current, strict) && (!current.Numeric ||
            (old.minimum == current.minimum && old.maximum == current.maximum && old.position == current.position));

    object DeltaData(Frame previous, bool strict)
    {
        // IDs are positions in the current projection. A reused ID replaces the old
        // slot, even when the two controls happen to have the same visible label.
        var oldById = previous.View.items.ToDictionary(i => i.id);
        var items = new List<object>();
        foreach (var i in View.items)
        {
            Item old;
            if (!oldById.TryGetValue(i.id, out old) || !SameControl(old, i, strict))
                items.Add(ItemData(i, strict));
            oldById.Remove(i.id);
        }
        return new
        {
            token = View.token,
            delta = true,
            items,
            removed_ids = oldById.Keys.OrderBy(id => id).ToArray(),
            controls_total = View.items.Count,
            truncated = false,
            background_only = strict,
            elapsed_ms = Elapsed
        };
    }
    public object Data(bool strict, bool points, string filter, bool onlyActive, Frame previous = null)
    {
        if (previous != null)
            return DeltaData(previous, strict);
        var items = View.items.Where(i => (!onlyActive || i.op != "") && (string.IsNullOrEmpty(filter) || Contains(i.name, filter)))
            .Select(i => ItemData(i, strict)).ToArray();
        return new
        {
            token = View.token,
            items,
            controls_total = View.items.Count,
            truncated = View.truncated,
            background_only = strict,
            width = View.image?.PixelWidth ?? 0,
            height = View.image?.PixelHeight ?? 0,
            source_region = View.crop == Int32Rect.Empty ? null : new[] { View.crop.X, View.crop.Y, View.crop.Width, View.crop.Height },
            changed_region = Difference == null ? null : new[] { Difference.Bounds.X, Difference.Bounds.Y, Difference.Bounds.Width, Difference.Bounds.Height },
            changed_pixels = Difference?.ChangedPixels,
            point_allowed = points && PointGrant && View.image != null,
            ocr = Text.Take(120),
            ocr_truncated = Text.Length > 120,
            added = Added,
            removed = Removed,
            elapsed_ms = Elapsed,
            target_became_foreground = FocusChanged
        };
    }
}

// One controller exists for each explicit grant. No capture runs outside an operation.
sealed partial class Session
{
    public readonly Target Target;
    public readonly bool Strict, Picture, Ocr, Points;
    internal bool OptionalPicture { get; set; }
    bool controlsOnly;
    // Automatic always prefers a direct background action. Any foreground fallback
    // is separately reviewed and uses an exclusive, interruptible input lease.
    internal bool BackgroundFirst => Strict || Policy == InputPolicy.Automatic;
    public readonly string Language;
    readonly CancellationTokenSource revoke = new CancellationTokenSource();
    readonly IDisposable pictureGrant;
    readonly object gate = new object();
    Frame last;
    int version;
    Operation pending;
    string unverified;
    int completedActions;
    internal int CompletedActions => Volatile.Read(ref completedActions);

    // These optional hooks belong to one grant. Rendering never blocks or authorizes input.
    internal Action<Frame, Item, PointAction, bool> OperationFeedback { get; set; }
    internal Action<Frame, Item, PointAction> OperationReadBack { get; set; }
    void ReportReadBack(Frame frame, Item control, PointAction point)
    {
        try { OperationReadBack?.Invoke(frame, control, point); }
        catch (Exception) { } // Feedback is best effort after a real observation.
    }
    internal Func<CancellationToken, Task> WaitForDirection { get; set; }
    internal Func<bool> MayDispatch { get; set; }
    // Set only for interactive, explicitly submitted desktop work. A permit
    // covers a single dispatch, never a provider call, a readback or a dialog.
    internal sealed class DispatchPermit : IDisposable
    {
        IDisposable owner;
        readonly Action check;
        internal DispatchPermit(IDisposable owner, Action check)
        {
            this.owner = owner;
            this.check = check ?? throw new ArgumentNullException(nameof(check));
        }
        internal void Verify() => check();
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Dispose();
    }
    internal Func<bool,CancellationToken,Task<DispatchPermit>> EnterForeground { get; set; }
    internal bool ForegroundPoints => !Strict && EnterForeground != null;
    internal Task CheckDirection(CancellationToken token) => WaitForDirection?.Invoke(token) ?? Task.CompletedTask;
    void ReportOperation(Frame frame, Item control, PointAction point, bool sent)
    {
        try { OperationFeedback?.Invoke(frame, control, point, sent); }
        catch (Exception) { } // Closing an indicator cannot turn a delivered operation into a retry.
    }
    internal string StopWarning
    {
        get
        {
            lock (gate)
                return unverified == null ? null : "已停止后续步骤。刚才的" + unverified + "结果未核实，请先重新读取，勿重复操作。";
        }
    }
    static string ActionName(Step step, PointAction point)
    {
        if (point != null)
            return "画面操作";
        switch (step.op)
        {
            case "set":
                return "填写";
            case "press":
                return "点击";
            case "toggle":
                return "切换";
            case "select":
                return "选择";
            case "expand":
            case "collapse":
                return step.ExpansionVerb;
            default:
                return "调节";
        }
    }

    // At most one scan, wait or approval can be in flight for a grant.
    sealed class Operation : IDisposable
    {
        readonly Session owner;
        readonly int version;
        readonly CancellationTokenSource cancel;
        internal readonly Frame Previous;
        internal readonly CancellationToken Token;
        internal Operation(Session owner, Frame expected, bool requireFrame, CancellationToken external)
        {
            this.owner = owner;
            lock (owner.gate)
            {
                owner.Check(external);
                Desktop.Require(owner.pending == null, "已有操作正在执行，请等待或停止。");
                Previous = owner.last;
                if (requireFrame)
                    Desktop.Require(expected != null && Previous == expected, "本次观察已使用，请重新读取。");
                cancel = CancellationTokenSource.CreateLinkedTokenSource(external, owner.Token);
                Token = cancel.Token;
                version = owner.version;
                owner.last = null;
                owner.pending = this;
            }
        }
        internal void Check()
        {
            lock (owner.gate)
            {
                Token.ThrowIfCancellationRequested();
                if (!owner.Active || owner.version != version || owner.pending != this)
                    throw new OperationCanceledException(Token);
            }
        }
        internal Frame Publish(Frame f, Frame old)
        {
            lock (owner.gate)
            {
                Check();
                f.Compare(old);
                Token.ThrowIfCancellationRequested();
                owner.last = f;
                return f;
            }
        }
        internal Frame FinishAction(Frame f, Frame old, bool publish, Action verify = null)
        {
            if (publish)
                f.Compare(old);
            lock (owner.gate)
            {
                Check();
                verify?.Invoke();
                Check();
                if (publish)
                    owner.last = f;
                owner.unverified = null;
                return f;
            }
        }
        internal void Cancel()
        {
            try
            {
                cancel.Cancel();
            }
            catch (ObjectDisposedException) { }
        }
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (owner.pending == this)
                    owner.pending = null;
            }
            cancel.Dispose();
        }
    }
    // Act consumes Last when it acquires the operation. Match the exact
    // consumed frame, not a later observation or an arbitrary UI snapshot.
    internal bool IsActingOn(Frame snapshot)
    {
        lock (gate)
            return Active && snapshot != null && pending != null && pending.Previous == snapshot &&
                !pending.Token.IsCancellationRequested;
    }
    public Frame Last
    {
        get
        {
            lock (gate)
                return last;
        }
    }
    public CancellationToken Token => revoke.Token;
    public bool Active => Volatile.Read(ref ended) == 0;
    public bool IsValid()
    {
        if (!Active)
            return false;
        try
        {
            Target.Check();
            return Active;
        }
        catch { End(); return false; }
    }
    public Session(Target target, bool strict, bool picture, bool ocr, bool points, string language = "", InputPolicy? mode = null)
    {
        Target = target;
        Policy = strict ? InputPolicy.Background : mode ?? InputPolicy.Compatible;
        Strict = Policy == InputPolicy.Background;
        Picture = picture;
        Ocr = picture && ocr;
        Points = picture && points;
        Language = language;
        if (Picture)
            pictureGrant = GraphicsBridge.Lifetime.Retain(target.H);
    }
    int ended;
    public void End()
    {
        lock (gate)
        {
            if (ended != 0)
                return;
            Volatile.Write(ref ended, 1);
            last = null;
            version++;
        }
        try
        {
            revoke.Cancel();
        }
        finally { pictureGrant?.Dispose(); }
    }
    public void Invalidate()
    {
        Operation active;
        lock (gate)
        {
            last = null;
            version++;
            active = pending;
        }
        active?.Cancel();
    }
    void Check(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Active)
            throw new OperationCanceledException(Token);
    }
    public Frame Match(string token)
    {
        lock (gate)
        {
            var f = last;
            Desktop.Require(Active && f != null && f.View.token == token && DateTime.UtcNow - f.View.created < TimeSpan.FromMinutes(2), "观察已失效，请重新读取。");
            return f;
        }
    }
    async Task<Frame> ReadFresh(bool image, bool ocr, CancellationToken ct, bool allowPoint = true)
    {
        Check(ct);
        Desktop.Require(!image || Picture, "窗口画面尚未授权。");
        Desktop.Require(!ocr || Ocr && image, "文字识别尚未授权。");
        return await Task.Run(() =>
        {
            Check(ct);
            var sw = Stopwatch.StartNew();
            // Retry observation only. An action has its own receipt, and must
            // never be replayed if the window changes during readback.
            View view;
            bool optional = OptionalPicture && Picture;
            if (optional && controlsOnly) image = false;
            try
            {
                view = Desktop.Scan(Target, image, ct, Points && allowPoint, Active, optionalPicture: optional);
            }
            catch (CaptureUnavailable) when (optional && image)
            {
                Check(ct);
                Target.Check();
                view = Desktop.Scan(Target, false, ct);
                view.controlsOnly = true;
            }
            if (optional && (controlsOnly || view.controlsOnly))
            {
                view.controlsOnly = true;
                if (!controlsOnly) TraceBook.Mark(view.mixedProcesses ? TraceEvent.MixedWindow : TraceEvent.NoPicture);
                if (!controlsOnly) Progress?.Invoke(view.mixedProcesses ?
                    "窗口含其他进程的内容，已跳过画面，使用本窗口控件。" : "画面暂不可用，已改用窗口控件。");
                controlsOnly = true;
                image = ocr = false;
            }
            var f = new Frame { View = view };
            TraceBook.Mark(TraceEvent.ReadControls, view.items.Count, ms: sw.ElapsedMilliseconds);
            if (image) TraceBook.Mark(TraceEvent.ReadPicture, (int)view.frameRoute, ms: sw.ElapsedMilliseconds);
            Activity.RecordPhase(ActivityJournal.PhaseKind.Read, sw.Elapsed, true);
            if (image && f.View.frameRoute != 0)
                Activity.RecordPhase(ActivityJournal.PhaseKind.Graphics, TimeSpan.FromTicks(f.View.copyUs * 10L), true);
            Check(ct);
            f.MarkPosition();
            f.PointGrant = image && allowPoint && Points && PilotPointer.Bind(f.View, ForegroundPoints);
            if (ocr)
            {
                var decode = Stopwatch.StartNew();
                f.Text = LocalOcr.Read(f.View.image, Language, ct);
                Activity.RecordPhase(ActivityJournal.PhaseKind.Recognition, decode.Elapsed, true);
            }
            Target.Check();
            Check(ct);
            f.Elapsed = sw.ElapsedMilliseconds;
            return f;
        }, ct).ConfigureAwait(false);
    }
    public async Task<Frame> Read(bool image, bool ocr, CancellationToken ct, bool allowPoint = true)
    {
        using (var op = new Operation(this, null, false, ct))
        {
            var fresh = await ReadFresh(image, ocr, op.Token, allowPoint).ConfigureAwait(false);
            return op.Publish(fresh, op.Previous);
        }
    }
    // 定位只读检查保留实时轮次的原始观察和操作核对令牌。
    internal Task<Frame> ReadGuideControls(CancellationToken ct) => ReadFresh(false, false, ct, false);

    public async Task<Frame> WaitText(string fragment, bool absent, int timeout, Frame initial, CancellationToken ct, bool? includeOcr = null)
    {
        Desktop.Require(!string.IsNullOrWhiteSpace(fragment) && fragment.Length <= 200, "请指定 1 到 200 个字符。");
        using (var op = new Operation(this, initial, initial != null, ct))
        {
            var watch = Stopwatch.StartNew();
            bool vision = includeOcr ?? Ocr;
            using var signals = !vision && timeout > 0 && TargetSignals.Enabled ? new TargetSignals(Target, op.Token) : null;
            int delay = 50;
            for (; ; )
            {
                op.Check();
                var f = await ReadFresh(vision, vision, op.Token, includeOcr == null).ConfigureAwait(false);
                if (f.Has(fragment) != absent)
                {
                    Desktop.Require(!absent || !f.View.truncated, "控件列表不完整，无法确认文字已消失。");
                    return op.Publish(f, op.Previous);
                }
                if (watch.ElapsedMilliseconds >= timeout)
                    throw new Exception(absent ? "仍能看到指定文字。" : "未找到指定文字。");
                int pause = (int)Math.Min(delay, Math.Max(1, timeout - watch.ElapsedMilliseconds));
                await (signals == null ? Task.Delay(pause, op.Token) : signals.WaitAsync(pause)).ConfigureAwait(false);
                delay = Math.Min(400, delay * 2);
            }
        }
    }
    public async Task<Frame> Act(Frame expected, Step step, PointAction point, bool image, Func<Review, Task<bool>> ask,
        CancellationToken ct, bool? readOcr = null, bool allowPoint = true, Func<View, Item> verifyObservation = null,
        bool? checkAfter = null)
    {
        using (var op = new Operation(this, expected, true, ct))
        {
            return await ActCore(op, expected, step, point, image, ask, readOcr ?? (image && Ocr), allowPoint, true,
                verifyObservation, checkAfter).ConfigureAwait(false);
        }
    }
    public async Task<Frame> Batch(Frame expected, Step[] steps, bool image, bool ocr, bool allowPoint, Func<Review, Task<bool>> ask, CancellationToken ct)
    {
        using (var op = new Operation(this, expected, true, ct))
        {
            Desktop.Require(BackgroundFirst && ask != null && expected.View.target == Target, "批量操作仅支持后台控件，并且需要明确确认。");
            Desktop.Require(!image || Picture, "窗口画面尚未授权。");
            Desktop.Require(!ocr || image && Ocr, "未授权文字识别。");
            Desktop.Require(steps != null && steps.Length >= 2 && steps.Length <= 12, "批量操作需 2 到 12 步。");
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var original = new List<Item>();
            var approved = new List<Step>();
            var lines = new List<string>();
            foreach (var step in steps)
            {
                var s = step.Snapshot();
                var item = Desktop.Resolve(expected.View, s);
                Desktop.Require(item.IsDirect(s.op) && item.radio == null && item.richClass == null && !Runbook.IsRisk(item.nativeName ?? item.name) && identities.Add(item.rid),
                    "批量请求只能包含不同的低风险后台控件。其他操作请逐项确认。");
                lines.Add((lines.Count + 1) + "    " + s.Describe(item));
                approved.Add(s);
                original.Add(item);
            }
            op.Check();
            var review = new Review
            {
                Title = "确认 " + steps.Length + " 步后台操作",
                Message = Target + "\n\n" + string.Join("\n\n", lines),
                Warning = "仅执行本次列出的操作。控件改变或目标切至前台时停止，已执行的步骤无法自动撤回。"
            };
            await Task.Run(() => Desktop.CheckPrivacy(Target, op.Token, forConfirmation: true), op.Token).ConfigureAwait(false);
            op.Check();
            if (!await Ledger.Measure(Activity, ActivityJournal.PhaseKind.Consent, () => ask(review)).ConfigureAwait(false))
                throw new OperationCanceledException();
            op.Check();
            var clock = Stopwatch.StartNew();
            Frame frame = expected;
            int completed = 0;
            try
            {
                for (int n = 0; n < approved.Count; n++)
                {
                    op.Check();
                    var action = approved[n];
                    var item = Desktop.Resolve(frame.View, action);
                    Desktop.Require(Runbook.PreviousMatch(original[n], item), "确认时的控件已变化，已取消后续操作。");
                    var final = n == approved.Count - 1;
                    frame = await ActCore(op, frame, action, null, final && image, null, final && ocr, final && allowPoint, false).ConfigureAwait(false);
                    completed++;
                    Desktop.Require(final || !frame.FocusChanged, "目标已切换到前台，后续操作已停止。");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { throw new Exception("批量操作停止，已核查 " + completed + " 步。请检查结果，切勿重复提交。" + e.Message); }
            frame.Elapsed = clock.ElapsedMilliseconds;
            return op.Publish(frame, expected);
        }
    }
    async Task<Frame> ActCore(Operation op, Frame expected, Step step, PointAction point, bool image,
        Func<Review, Task<bool>> ask, bool readOcr, bool allowPoint, bool publish, Func<View, Item> verifyObservation = null,
        bool? checkAfter = null)
    {
        op.Check();
        var ct = op.Token;
        var v = expected.View;
        Desktop.Require(v.target == Target && (step == null) != (point == null), "请求超出窗口范围。");
        Desktop.Require(verifyObservation == null || ask != null &&
            (checkAfter.HasValue ? step?.op == "toggle" : step?.op == "press"), "指代点击需要独立确认。");
        Desktop.Require(!checkAfter.HasValue || verifyObservation != null, "开关操作需要指定已核对的位置。");
        Desktop.Require(!image || Picture, "窗口画面尚未授权。");
        Desktop.Require(readOcr != true || image && Ocr, "未授权文字识别。");
        var switchTarget = checkAfter.HasValue ? (Target.H, Target.Pid, Target.Start) : default;
        Item i = null;
        bool direct = point != null;
        // Only Batch calls ActCore without publishing intermediate observations.
        // Its single review covers direct actions only, regardless of policy.
        bool directOnly = Strict || !publish;
        Review review;
        if (point != null)
        {
            Desktop.Require(Points && expected.PointGrant && v.image != null && ask != null, "画面操作需要画面授权和逐次确认。");
            await Task.Run(() => PilotPointer.Validate(v, point, ForegroundPoints), ct).ConfigureAwait(false);
            review = new Review
            {
                Snapshot = expected,
                Pointer = point,
                Title = "确认画面操作",
                Message = Target + "\n\n" + Instruction.PointSummary(point),
                Warning = "请核对图中标记。操作将投递到目标窗口，应用可能弹出新窗口。"
            };
        }
        else
        {
            step = step.Snapshot();
            i = Desktop.Resolve(v, step);
            if (checkAfter.HasValue)
                Desktop.Require(FollowPoint.AllowedSwitch(v, i) && i.checkState != checkAfter, "开关状态或指定位置已经改变。");
            direct = i.IsDirect(step.op);
            Desktop.Require(!directOnly || direct, "这个控件需要切到前台，已按仅后台要求暂停。");
            if (ask == null)
                Desktop.Require(directOnly && direct && i.radio == null && i.richClass == null, "非定向操作需要逐步确认。");
            review = new Review
            {
                Snapshot = expected,
                Control = i,
                Title = "确认控件操作",
                Message = Target + "\n\n" + step.Describe(i),
                Warning = direct && i.radio != null ? "选择单选按钮可能清除同组已有选择。若结果不明确，请重新读取。" :
                    i.SelectionRow && step.op == "select" ? "辅助功能将使此项成为组内唯一选中项，可能清除同组已有选择，并使目标窗口切换到前台。" :
                    i.kind == "TreeItem" && Step.IsExpansion(step.op) ? "辅助功能可能使窗口切到前台，并改变当前选择。检测到选中项变化时会停止后续操作。" :
                    direct && i.richClass != null ? "将替换整份富文本内容，原有格式可能丢失。请先保存需要保留的内容，再确认本次替换。" : direct ? "定向发送至选定窗口，目标应用仍可能弹出新窗口。" : "辅助功能可能使目标窗口切换到前台。"
            };
        }
        if (checkAfter.HasValue)
        {
            review.Message += checkAfter.Value ? "\n\n当前未勾选，目标为勾选。" : "\n\n当前已勾选，目标为取消勾选。";
            const string switchWarning = "本次只切换一次。请不要同时修改目标。只核对勾选状态，应用内设置是否保存请另行确认。";
            if (direct)
                review.Warning = switchWarning;
            else
            {
                verifyObservation(v);
                review.Warning += "\n" + switchWarning + "\n辅助功能无法判断复选框是否支持三态。切换后可能出现半选，此时会停止，请手动核对。";
            }
        }
        Check(ct);
        var turn = publish && !Strict && ask != null ? EnterForeground : null;
        bool foreground = turn == null && NeedsForeground(direct);
        Desktop.Require(!checkAfter.HasValue || direct || foreground || turn != null, "这个复选框需要切到前台后单独确认。");
        if (foreground)
        {
            Desktop.Require(ask != null, "前台协作需要单独确认。");
            review.Title += " · 前台";
            review.Warning = "允许后请在 15 秒内切到选定窗口，松开键鼠并保持静止 1.2 秒。再次操作键鼠会暂停。" + review.Warning;
        }
        if (ask != null && step != null)
        {
            await Task.Run(() => Desktop.CheckPrivacy(Target, ct, forConfirmation: true), ct).ConfigureAwait(false);
            op.Check();
        }
        await CheckDirection(ct).ConfigureAwait(false);
        op.Check();
        if (ask != null && !await Ledger.Measure(Activity, ActivityJournal.PhaseKind.Consent, () => ask(review)).ConfigureAwait(false))
            throw new OperationCanceledException();
        op.Check();
        using var lease = foreground ? await AcquireForeground(ct).ConfigureAwait(false) : null;
        op.Check();
        await CheckDirection(ct).ConfigureAwait(false);
        op.Check();
        using var permit = turn == null ? null :
            await turn(direct && point == null, ct).ConfigureAwait(false);
        op.Check();
        // New speech or a stop may have arrived while this request waited for focus.
        // Never wait for another voice turn with the desktop reserved.
        if (MayDispatch != null && !MayDispatch()) throw new OperationCanceledException(ct);
        permit?.Verify();
        ReportOperation(expected, i, point, false);
        var before = Native.GetForegroundWindow();
        var clock = Stopwatch.StartNew();
        bool attempted = false, delivered = false;
        void VerifyLease()
        {
            if (lease != null)
                Desktop.Require(lease.TryUse(Target), LeaseMessage(lease.Status.Reason));
        }
        void BeforeDispatch()
        {
            lock (gate)
            {
                op.Check();
                VerifyLease();
                permit?.Verify();
                op.Check();
                if (MayDispatch != null && !MayDispatch()) throw new OperationCanceledException(ct);
                unverified = ActionName(step, point);
                attempted = true;
            }
        }
        void PrepareWpfToggle()
        {
            // This check may reject the foreground lease. No action has been sent yet.
            op.Check();
            VerifyLease();
            permit?.Verify();
            op.Check();
        }
        try
        {
            await Task.Run(() =>
            {
                if (point != null)
                    PilotPointer.Apply(v, point, ct, BeforeDispatch,
                        Pace == ActionPace.Fast ? 5 : Pace == ActionPace.Deliberate ? 24 : 12, turn != null);
                else if (checkAfter.HasValue && i.wpfCheckBox)
                    Desktop.Apply(v, step, ct, directOnly, PrepareWpfToggle, verifyObservation, BeforeDispatch);
                else
                    Desktop.Apply(v, step, ct, directOnly, BeforeDispatch, verifyObservation);
            }, ct).ConfigureAwait(false);
            permit?.Dispose();
            delivered = attempted;
            if (delivered) TraceBook.Mark(TraceEvent.Dispatch, point != null ? 3 : direct ? 1 : 2, ms: clock.ElapsedMilliseconds);
            if (delivered) ReportOperation(expected, i, point, true);
            Activity.RecordPhase(ActivityJournal.PhaseKind.Control, clock.Elapsed, true);
            op.Check();
            VerifyLease();
            if (lease != null && delivered)
                Progress?.Invoke("操作已投递，正在核对结果。");
            // 同步窗口消息已有回执，UIA 提供者仍可能在队列中处理操作。
            if (point != null || !direct)
                await Task.Delay(Pace == ActionPace.Fast ? 16 : 40, ct).ConfigureAwait(false);
            var f = await Ledger.Measure(Activity, ActivityJournal.PhaseKind.ReadBack,
                () => ReadFresh(image, readOcr, ct, allowPoint)).ConfigureAwait(false);
            if (checkAfter.HasValue)
            {
                Desktop.Require((Target.H, Target.Pid, Target.Start) == switchTarget, "回读时目标窗口身份已变化。请核对目标窗口。");
                FollowPoint.CheckReceipt(v, f.View, i, checkAfter.Value);
            }
            if (step != null && Step.IsExpansion(step.op))
                Desktop.CheckExpansion(v, f.View, i, step);
            if (step?.op == "select" && i.SelectionRow)
                Desktop.Require(f.View.items.Any(row => row.selected == true && Desktop.SameItem(i, row, selectionReceipt: true)),
                    "回读时无法确认指定项目仍处于选中状态。");
            f.FocusChanged = Native.FocusMovedToTarget(Target, before);
            f.Elapsed = clock.ElapsedMilliseconds;
            var result = op.FinishAction(f, expected, publish, VerifyLease);
            Interlocked.Increment(ref completedActions);
            if (delivered) ReportReadBack(expected, i, point);
            TraceBook.Mark(TraceEvent.Receipt, ms: clock.ElapsedMilliseconds);
            Activity.RecordPhase(ActivityJournal.PhaseKind.Step, clock.Elapsed, true);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (attempted)
        {
            var message = delivered ? "操作已发出，无法核实结果。请先重新读取，勿重复操作。" : StopWarning;
            throw new Exception(message + e.Message, e);
        }
    }
}
