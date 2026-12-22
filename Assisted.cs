using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

enum InputPolicy
{
    Background, Compatible, Automatic, Foreground
}
enum ActionPace
{
    Balanced, Deliberate, Fast
}

sealed partial class Session
{
    internal readonly InputPolicy Policy;
    internal ActionPace Pace
    {
        get; set;
    }
    internal Action<string> Progress
    {
        get; set;
    }
    internal ActivityJournal.TaskRun Activity
    {
        get; set;
    }
    internal bool NeedsForeground(bool direct) => Policy == InputPolicy.Foreground || Policy == InputPolicy.Automatic && !direct;

    partial void FixtureLease(CancellationToken operation, ref bool? claimed, ref ControlLease lease);

    internal static string LeaseMessage(ControlLeaseStop reason)
    {
        switch (reason)
        {
            case ControlLeaseStop.UserInput:
            case ControlLeaseStop.ForegroundLost:
            case ControlLeaseStop.TargetInactive:
                return "检测到手动接管或焦点变化，已暂停。请核对结果。";
            case ControlLeaseStop.WaitExpired:
            case ControlLeaseStop.ManualSwitchRequired:
                return "未等到切换窗口，本步已暂停。";
            case ControlLeaseStop.DesktopUnavailable:
                return "无法确认当前桌面，已停止前台协作。";
            default:
                return "前台授权已失效，请重新核对窗口和操作。";
        }
    }

    async Task<ControlLease> AcquireForeground(CancellationToken ct)
    {
        bool? claimed = null;
        ControlLease lease = null;
        FixtureLease(ct, ref claimed, ref lease);
        Desktop.Require(claimed ?? ControlLease.TryBegin(this, ct, out lease), "已有其他前台任务，请先完成或停止它。");
        try
        {
            string shown = null;
            while (!lease.Ready.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                var status = lease.Status;
                var message = status.Phase == ControlLeasePhase.WaitingForTarget ? "请切到选定窗口 · " +
                    Math.Max(1, (status.RemainingMilliseconds + 999) / 1000) + " 秒" :
                    status.Phase == ControlLeasePhase.WaitingForRelease ? "请松开键鼠，等待操作" : "保持静止，准备操作";
                if (message != shown)
                {
                    Progress?.Invoke(message);
                    shown = message;
                }
                await Task.WhenAny(lease.Ready, Task.Delay(120, ct)).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            Desktop.Require(await lease.Ready.ConfigureAwait(false), LeaseMessage(lease.Status.Reason));
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal async Task<Frame> EditKeys(Frame expected, int id, string keys, Func<Review, Task<bool>> ask,
        bool image, bool ocr, CancellationToken cancel)
    {
        using (var op = new Operation(this, expected, true, cancel))
        {
            var ct = op.Token;
            string chord = TargetKeys.Normalize(keys);
            Desktop.Require(ask != null && expected.View.target == Target && TargetKeys.IsEditKey(chord) &&
                Policy != InputPolicy.Foreground, "此按键仅支持后台编辑框，需逐次确认。");
            Desktop.Require(!image || Picture, "未授权画面。");
            Desktop.Require(!ocr || image && Ocr, "未授权文字识别。");
            var e = Desktop.ResolveSnapshot(expected.View, new Step { id = id, op = "set", text = " " });
            Desktop.Require(e.direct && e.kind == "Edit" && e.richClass == null, "需要可后台定位的标准编辑框。");
            var check = new Review
            {
                Title = "确认编辑框选区",
                Snapshot = expected,
                Control = e,
                Message = Target + "\n\n" + e + "    " + chord,
                Warning = "只调整当前编辑框的选区或插入点。不会读取或发送剪贴板内容。"
            };
            if (!await Ledger.Measure(Activity, ActivityJournal.PhaseKind.Consent, () => ask(check)).ConfigureAwait(false))
                throw new OperationCanceledException();
            op.Check();
            await CheckDirection(ct).ConfigureAwait(false);
            op.Check();
            using var permit = Strict || EnterForeground == null ? null :
                await EnterForeground(true, ct).ConfigureAwait(false);
            op.Check();
            if (MayDispatch != null && !MayDispatch()) throw new OperationCanceledException(ct);
            permit?.Verify();
            ReportOperation(expected, e, null, false);
            var before = Native.GetForegroundWindow();
            var clock = Stopwatch.StartNew();
            await Task.Run(() => TargetKeys.EditSelection(expected, id, chord, ct, beforeDispatch: () =>
            {
                lock (gate)
                {
                    op.Check();
                    permit?.Verify();
                    if (MayDispatch != null && !MayDispatch()) throw new OperationCanceledException(ct);
                    unverified = "选区调整";
                }
            }), ct).ConfigureAwait(false);
            permit?.Dispose();
            ReportOperation(expected, e, null, true);
            op.Check();
            var f = await ReadFresh(image, ocr, ct, false).ConfigureAwait(false);
            f.FocusChanged = before != Target.H && Native.GetForegroundWindow() == Target.H;
            f.Elapsed = clock.ElapsedMilliseconds;
            var result = op.FinishAction(f, expected, true);
            ReportReadBack(expected, e, null);
            return result;
        }
    }
}
