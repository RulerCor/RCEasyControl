using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

sealed partial class PanelUI
{
    // The isolated test workspace has no shell or application launch capability
    // unless its test supplies an in-memory platform explicitly.
    internal sealed class ApplicationPlatform
    {
        internal Action Verify = PilotPointer.CheckDesktop;
        internal Func<string,CancellationToken,bool,Task<TaskbarButtons.Result>> Icon = TaskbarButtons.InvokeAsync;
        internal Func<string,CancellationToken,Task<InstalledApps.Result>> Launch = InstalledApps.OpenAsync;
        internal Func<string,Target[]> Minimized = WindowActivation.Minimized;
        internal Func<Target,string,CancellationToken,Task<Target>> Restore = WindowActivation.Restore;
        internal Func<Target,string,CancellationToken,Task<bool>> Activate = WindowActivation.Activate;
    }
    internal ApplicationPlatform AppPlatform;
    sealed class AppReceipt
    {
        internal readonly string Title, Text;
        internal readonly bool Sent;
        internal AppReceipt(string title, string text, bool sent = false)
        {
            Title = title;
            Text = text;
            Sent = sent;
        }
    }

    static bool CanDispatch(ApplicationPlatform platform, Func<bool> valid, CancellationToken token)
    {
        if (platform == null || token.IsCancellationRequested || !valid()) return false;
        try { platform.Verify(); }
        catch (Exception ex) { TraceBook.Mark(TraceEvent.TargetChanged, failure: ex); return false; }
        return !token.IsCancellationRequested && valid();
    }

    async Task<AppReceipt> ApplicationAction(string text, string proposed, bool preview, Action<string> show,
        Func<bool> valid, CancellationToken token)
    {
        var request = AppRequest.Parse(text);
        if (request == null)
        {
            if (!AppRequest.ShellLocation(text, AppRequest.WindowName(text, proposed))) return null;
            TraceBook.Mark(TraceEvent.SurfaceMiss);
            return new AppReceipt("未操作系统图标", "请说出一个应用和要做的动作，例如“点任务栏上的微信”。");
        }
        var name = request.Name;
        var location = request.Location;
        string where = UiText.Text(location == AppRequest.Place.Tray ? "通知区域" : "任务栏");
        string caption = request.Icon ? UiText.Format("点击{0}的「{1}」", where, name) :
            UiText.Format(request.MayStart ? "打开「{0}」" : "切换到「{0}」", name);
        using var scope = TraceBook.Begin(TraceEvent.SurfaceIntent, (int)location);
        if (preview || BackgroundRequested(text))
            return new AppReceipt("只预览", UiText.Format("{0}。这会改变前台，尚未执行。", caption));
        var platform = AppPlatform;
        bool Ready() => CanDispatch(platform, valid, token);
        AppReceipt Changed() => new AppReceipt("已暂停", "应用或桌面状态已变化，已停止后续操作。");
        AppReceipt Multiple()
        {
            TraceBook.Mark(TraceEvent.SurfaceAmbiguous);
            return new AppReceipt("有多个匹配项", UiText.Format("找到了多个「{0}」。请说出要使用的窗口名。", name));
        }
        AppReceipt Uncertain()
        {
            TraceBook.Mark(TraceEvent.SurfaceUncertain);
            return new AppReceipt("请核对结果", UiText.Format("已请求{0}，未能确认结果。没有再次操作。", caption));
        }
        if (!Ready()) return Changed();
        show(caption);
        try
        {
            if (request.Icon)
            {
                TaskbarButtons.Result icon;
                using (await ForegroundTurn.ReserveAsync(token))
                {
                    if (!Ready()) return Changed();
                    icon = await platform.Icon(name, token, location == AppRequest.Place.Tray);
                }
                if (icon == TaskbarButtons.Result.Invoked)
                {
                    TraceBook.Mark(TraceEvent.IconInvoked);
                    return new AppReceipt("已调用图标", UiText.Format("已向{0}的「{1}」发送点击。", where, name), true);
                }
                if (icon == TaskbarButtons.Result.Uncertain) return Uncertain();
                if (icon == TaskbarButtons.Result.Ambiguous) return Multiple();
                if (icon != TaskbarButtons.Result.Unavailable || !Ready()) return Changed();
                if (location == AppRequest.Place.Tray)
                {
                    TraceBook.Mark(TraceEvent.SurfaceMiss);
                    return new AppReceipt("未找到可点击的图标", UiText.Format("通知区域中没有可操作的「{0}」。可以说“打开{0}”。", name));
                }
            }
            // A running window is preferable to starting a second instance.
            // Only fall through when the previous provider dispatched nothing.
            var matches = await Task.Run(() =>
            {
                var open = Candidates().Where(t => TargetResolver.SameApplication(t.Exe,name));
                return open.Concat(platform.Minimized(name)).GroupBy(t => t.H).Select(g => g.First()).ToArray();
            }, token);
            if (!Ready()) return Changed();
            if (matches.Length > 1) return Multiple();
            if (matches.Length == 1)
            {
                var item = matches[0];
                if (Native.IsIconic(item.H))
                {
                    item = await platform.Restore(item, name, token);
                    if (item == null) return Uncertain();
                    if (!Ready()) return Changed();
                }
                if (!TargetStillAvailable(item)) return Changed();
                if (!await platform.Activate(item, name, token))
                    return new AppReceipt("未能切到前台", UiText.Format("已找到「{0}」，Windows 未将它切到前台。", name));
                TraceBook.Mark(TraceEvent.ActivateWindow);
                return new AppReceipt("已切换", UiText.Format("已切换到「{0}」。", name), true);
            }
            if (request.MayStart)
            {
                show(UiText.Format("正在打开「{0}」", name));
                if (!Ready()) return Changed();
                InstalledApps.Result result;
                using (await ForegroundTurn.ReserveAsync(token))
                {
                    if (!Ready()) return Changed();
                    result = await platform.Launch(name,token);
                }
                if (result == InstalledApps.Result.Started)
                {
                    TraceBook.Mark(TraceEvent.LaunchRequested);
                    return new AppReceipt("已请求打开", UiText.Format("已向 Windows 发送启动「{0}」的请求。", name), true);
                }
                if (result == InstalledApps.Result.Uncertain) return Uncertain();
                if (result == InstalledApps.Result.Ambiguous) return Multiple();
                if (result != InstalledApps.Result.Unavailable) return Changed();
            }
            TraceBook.Mark(TraceEvent.SurfaceMiss);
            return new AppReceipt("未找到可用入口", request.Icon ?
                UiText.Format("任务栏上没有可操作的「{0}」图标，也没有匹配的窗口。可以说“打开{0}”。", name) :
                UiText.Format("没找到可用的「{0}」窗口或启动入口。请先打开应用。", name));
        }
        catch (OperationCanceledException) when (!valid() || token.IsCancellationRequested) { return Changed(); }
        catch (Exception error)
        {
            TraceBook.Mark(TraceEvent.SurfaceUncertain, failure: error);
            return Uncertain();
        }
    }

    // A request to work inside a named app can restore its sole ordinary
    // minimized window after intent is final. It never starts a new process.
    async Task RestoreNamedWindow(Resolution result, string words, Func<bool> valid, CancellationToken token)
    {
        var platform = AppPlatform;
        var name = result?.Name;
        if (result == null || result.Match != null || result.Choices != null || string.IsNullOrEmpty(name) ||
            !TargetResolver.RecognizedApp(name) || BackgroundRequested(words) ||
            !AppRequest.ExplicitLocation(words, name) || !CanDispatch(platform, valid, token)) return;
        var choices = await Task.Run(() => platform.Minimized(name),token);
        if (choices.Length != 1 || !CanDispatch(platform,valid,token)) return;
        var target = await platform.Restore(choices[0],name,token);
        if (target == null || !SameAppWindow(choices[0],target) || !valid() || !TargetStillAvailable(target)) return;
        var fresh = await Task.Run(() => TargetResolver.Match(Candidates(),name),token);
        if (!valid() || fresh.Length != 1 || !SameAppWindow(target,fresh[0]))
        {
            result.Message = "应用窗口已变化，请重新说出目标。";
            TraceBook.Mark(TraceEvent.TargetChanged);
            return;
        }
        result.Match = fresh[0];
        result.Message = null;
    }
}
