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
        var r = Rect.Intersect(Bounds, i.bounds);
        if (r.IsEmpty)
            return Rect.Empty;
        double sx = View.image.PixelWidth / Bounds.Width, sy = View.image.PixelHeight / Bounds.Height;
        return new Rect((r.X - Bounds.X) * sx, (r.Y - Bounds.Y) * sy, r.Width * sx, r.Height * sy);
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
        Changed = View.items.Where(x => !before.Contains(Key(x))).Take(12).Select(x => x.ToString()).ToArray();
    }
    static string Key(Item i) => i.rid + "\n" + i.op + "\n" + i.name + i.ValueLabel;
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
sealed class Session
{
    public readonly Target Target;
    public readonly bool Strict, Picture, Ocr, Points;
    public readonly string Language;
    readonly CancellationTokenSource revoke = new CancellationTokenSource();
    readonly object gate = new object();
    Frame last;
    int version;
    Operation pending;
    string unverified;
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
            Token.ThrowIfCancellationRequested();
            lock (owner.gate)
            {
                if (owner.version != version || owner.pending != this)
                    throw new OperationCanceledException(Token);
            }
        }
        internal Frame Publish(Frame f, Frame old)
        {
            lock (owner.gate)
            {
                Check();
                f.Compare(old);
                owner.last = f;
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
    public Frame Last
    {
        get
        {
            lock (gate)
                return last;
        }
    }
    public CancellationToken Token => revoke.Token;
    public bool Active => !revoke.IsCancellationRequested;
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
    public Session(Target target, bool strict, bool picture, bool ocr, bool points, string language = "")
    {
        Target = target;
        Strict = strict;
        Picture = picture;
        Ocr = picture && ocr;
        Points = picture && points;
        Language = language;
    }
    [DllImport("RCEasyControl.Capture.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    static extern void RcReleaseCapture();
    int ended;
    public void End()
    {
        if (Interlocked.Exchange(ref ended, 1) != 0)
            return;
        revoke.Cancel();
        Invalidate();
        if (Picture)
            _ = Task.Run(() => { try { GraphicsBridge.Reset(Target.H); RcReleaseCapture(); } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { } });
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
        Token.ThrowIfCancellationRequested();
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
            var sw = Stopwatch.StartNew();
            var f = new Frame { View = Desktop.Scan(Target, image, ct, Points && allowPoint, Active) };
            Check(ct);
            f.MarkPosition();
            f.PointGrant = image && allowPoint && Points && PilotPointer.Bind(f.View);
            if (ocr)
                f.Text = LocalOcr.Read(f.View.image, Language, ct);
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
    public async Task<Frame> Act(Frame expected, Step step, PointAction point, bool image, Func<Review, Task<bool>> ask, CancellationToken ct, bool? readOcr = null, bool allowPoint = true)
    {
        using (var op = new Operation(this, expected, true, ct))
        {
            var f = await ActCore(op, expected, step, point, image, ask, readOcr ?? (image && Ocr), allowPoint).ConfigureAwait(false);
            return op.Publish(f, expected);
        }
    }
    public async Task<Frame> Batch(Frame expected, Step[] steps, bool image, bool ocr, bool allowPoint, Func<Review, Task<bool>> ask, CancellationToken ct)
    {
        using (var op = new Operation(this, expected, true, ct))
        {
            Desktop.Require(Strict && ask != null && expected.View.target == Target, "批量操作需要仅后台模式和一次明确确认。");
            Desktop.Require(!image || Picture, "窗口画面尚未授权。");
            Desktop.Require(!ocr || image && Ocr, "未授权文字识别。");
            Desktop.Require(steps != null && steps.Length >= 2 && steps.Length <= 12, "批量操作需 2 到 12 步。");
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var original = new List<Item>();
            var approved = new List<Step>();
            var lines = new List<string>();
            foreach (var step in steps)
            {
                var s = new Step { id = step.id, op = step.op, text = step.text };
                var item = Desktop.Resolve(expected.View, s);
                Desktop.Require(item.direct && item.radio == null && item.richClass == null && !Runbook.IsRisk(item.nativeName ?? item.name) && identities.Add(item.rid),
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
            if (!await ask(review).ConfigureAwait(false))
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
                    frame = await ActCore(op, frame, action, null, final && image, null, final && ocr, final && allowPoint).ConfigureAwait(false);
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
    async Task<Frame> ActCore(Operation op, Frame expected, Step step, PointAction point, bool image, Func<Review, Task<bool>> ask, bool readOcr, bool allowPoint)
    {
        op.Check();
        var ct = op.Token;
        var v = expected.View;
        Desktop.Require(v.target == Target && (step == null) != (point == null), "请求超出窗口范围。");
        Desktop.Require(!image || Picture, "窗口画面尚未授权。");
        Desktop.Require(readOcr != true || image && Ocr, "未授权文字识别。");
        Item i = null;
        Review review;
        if (point != null)
        {
            Desktop.Require(Points && expected.PointGrant && v.image != null && ask != null, "画面操作需要画面授权和逐次确认。");
            await Task.Run(() => PilotPointer.Validate(v, point), ct).ConfigureAwait(false);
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
            i = Desktop.Resolve(v, step);
            Desktop.Require(!Strict || i.direct, "此控件可能切到前台，后台模式已停止。可取消勾选「仅后台操作」，或使用已授权的画面操作。");
            if (ask == null)
                Desktop.Require(Strict && i.direct && i.radio == null && i.richClass == null, "非定向操作需要逐步确认。");
            review = new Review
            {
                Snapshot = expected,
                Control = i,
                Title = "确认控件操作",
                Message = Target + "\n\n" + step.Describe(i),
                Warning = i.radio != null ? "选择单选按钮可能清除同组已有选择。若结果不明确，请重新读取。" : i.richClass != null ? "将替换整份富文本内容，原有格式可能丢失。请先保存需要保留的内容，再确认本次替换。" : i.direct ? "定向发送至选定窗口，目标应用仍可能弹出新窗口。" : "辅助功能可能使目标窗口切换到前台。"
            };
        }
        Check(ct);
        if (ask != null && !await ask(review).ConfigureAwait(false))
            throw new OperationCanceledException();
        op.Check();
        var before = Native.GetForegroundWindow();
        var clock = Stopwatch.StartNew();
        await Task.Run(() =>
        {
            // The target can complete a synchronous message even after cancellation.
            // Keep an uncertainty flag until we also have a fresh observation.
            lock (gate)
            {
                op.Check();
                unverified = ActionName(step, point);
            }
            if (point != null)
                PilotPointer.Apply(v, point, ct);
            else
                Desktop.Apply(v, step, ct, Strict);
        }, ct).ConfigureAwait(false);
        Check(ct);
        // Synchronous window messages already have a receipt. UIA providers can post asynchronously.
        if (i == null || !i.direct)
            await Task.Delay(40, ct).ConfigureAwait(false);
        try
        {
            var f = await ReadFresh(image, readOcr, ct, allowPoint).ConfigureAwait(false);
            f.FocusChanged = before != Target.H && Native.GetForegroundWindow() == Target.H;
            f.Elapsed = clock.ElapsedMilliseconds;
            lock (gate)
            {
                op.Check();
                unverified = null;
            }
            return f;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { throw new Exception("操作已发出，无法核实结果。请勿重复提交。" + e.Message); }
    }
}
