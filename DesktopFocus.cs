using System;
using System.Threading;
using System.Threading.Tasks;

sealed partial class PanelUI
{
    static bool BackgroundRequested(string text) => ForegroundTurn.BackgroundRequested(text);

    // This factory belongs to the GUI. The MCP/SDK Session never acquires a
    // foreground turn unless the local user has submitted interactive work.
    internal Func<Session,Target,bool,CancellationToken,Task<ForegroundTurnResult>> RequestForeground;
    void PreferForeground(Session scope, bool directUserTask)
    {
        if (scope == null || scope.Strict || !directUserTask || !ConsumerMode || mcp ||
            RequestForeground == null) return;
        var acquire = RequestForeground;
        var target = scope.Target;
        scope.EnterForeground = async (direct, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (scope.MayDispatch != null && !scope.MayDispatch()) throw new OperationCanceledException(token);
            var pendingTurn = acquire(scope, target, false, token);
            if (!pendingTurn.IsCompleted) scope.Progress?.Invoke("前台 · 正在切换到目标窗口");
            var result = await pendingTurn.ConfigureAwait(false);
            var turn = result.Turn;
            try
            {
                token.ThrowIfCancellationRequested();
                if (!scope.Active || scope.MayDispatch != null && !scope.MayDispatch())
                    throw new OperationCanceledException(token);
                if (result.Status == ForegroundTurnStatus.Ready && turn != null)
                {
                    scope.Progress?.Invoke("前台 · 已定位目标窗口");
                    return new Session.DispatchPermit(turn, () =>
                    {
                        token.ThrowIfCancellationRequested();
                        var state = turn.Check(scope, target);
                        if (state != ForegroundTurnStatus.Ready) throw FocusError(state);
                    });
                }
                if (direct && result.CanUseDirectedFallback)
                {
                    scope.Progress?.Invoke("后台 · 无法切换，改用目标控件");
                    turn?.Dispose();
                    return new Session.DispatchPermit(null, () =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!scope.Active || !SameAppWindow(scope.Target,target)) throw new OperationCanceledException(token);
                    });
                }
                throw FocusError(result.Status);
            }
            catch { turn?.Dispose(); throw; }
        };
    }

    static Exception FocusError(ForegroundTurnStatus reason) => reason switch
    {
        ForegroundTurnStatus.ForegroundChanged or ForegroundTurnStatus.UserInput =>
            new InvalidOperationException("检测到手动操作或焦点变化，已暂停。"),
        ForegroundTurnStatus.ActivationUnconfirmed =>
            new InvalidOperationException("暂时无法确认前台窗口。请核对后再继续。"),
        ForegroundTurnStatus.ActivationDenied or ForegroundTurnStatus.ActivationUnavailable =>
            new InvalidOperationException("此动作需要前台。请切到目标应用再继续。"),
        ForegroundTurnStatus.Cancelled or ForegroundTurnStatus.Disposed => new OperationCanceledException(),
        _ => new InvalidOperationException("目标窗口已变化，已停止后续操作。")
    };
}
