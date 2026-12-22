using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;

static class TrayChecks
{
    static readonly TrayHotkey FirstKey = new TrayHotkey(ModifierKeys.Control | ModifierKeys.Alt, Key.R);
    static readonly TrayHotkey SecondKey = new TrayHotkey(ModifierKeys.Control | ModifierKeys.Shift, Key.F8);

    [STAThread]
    static int Main()
    {
        try
        {
            Check(Validation, "默认关闭和保留键");
            Check(Conflict, "冲突保留原键和保存顺序");
            Check(SaveFailure, "保存失败时撤销候选键");
            Check(DelayedHotkeys, "旧热键消息和跨线程派发");
            Check(Ownership, "多窗口主控移交");
            Check(Menu, "菜单状态和回调");
            Check(StopAll, "停止全部任务");
            Check(Exit, "退出和资源清理");
            Check(Shutdown, "Dispatcher 退出时清理");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Check(Action check, string name)
    {
        check();
        Console.WriteLine("通过 " + name);
    }

    static void Validation()
    {
        using (var test = new Fixture())
        {
            Require(test.Tray.Hotkey == null && test.Backend.Attempts == 0, "启动时注册了快捷键。");
            var empty = test.Backend.Menu();
            Require(!empty.HasPanel && !empty.Panel.CanToggle && !empty.CanStopAll &&
                !empty.Panel.CanOpenSettings && !empty.Panel.CanOpenFeedback && empty.CanExit, "空窗口菜单状态错误。");
            test.Backend.Click(TrayCommand.TogglePanel);
            test.Backend.Click(TrayCommand.Settings);
            test.Backend.Click(TrayCommand.Feedback);
            test.Backend.Click(TrayCommand.Mute);
            test.Backend.Click(TrayCommand.StopAll);
            test.Drain();
            Require(test.Mutes.Count == 0, "没有窗口时执行了静音。");

            Reject(test, new TrayHotkey(ModifierKeys.Control | ModifierKeys.Alt, Key.Space), "按住说话");
            Reject(test, new TrayHotkey(ModifierKeys.None, Key.F8), "按住说话");
            Reject(test, new TrayHotkey(ModifierKeys.Control, Key.F12), "保留");
            Reject(test, new TrayHotkey(ModifierKeys.None, Key.R), "组合");
            Reject(test, new TrayHotkey(ModifierKeys.Control, Key.LeftShift), "主键");
            Reject(test, new TrayHotkey(ModifierKeys.Control, (Key)int.MaxValue), "主键");
            Reject(test, new TrayHotkey((ModifierKeys)16, Key.R), "组合");
            Require(test.Backend.Attempts == 0, "把无效按键提交给后端。");
            Apply(test, SecondKey);
            Require(test.Backend.Attempts == 1, "带修饰键的 F8 未能作为独立组合键。");
        }
    }

    static void Conflict()
    {
        using (var test = new Fixture())
        {
            var panel = test.Panel();
            test.Backend.NextError = 1409;
            Reject(test, FirstKey, "已被占用");
            Require(test.Tray.Hotkey == null && test.Backend.Active == 0, "初次注册冲突后启用了按键。");
            test.Backend.NextError = 5;
            Reject(test, FirstKey, "错误 5");
            Apply(test, FirstKey);
            var first = test.Backend.Last;
            int attempts = test.Backend.Attempts;
            int writes = 0;
            Apply(test, FirstKey, () => writes++);
            Require(test.Backend.Attempts == attempts && writes == 1, "相同快捷键被重复注册或跳过保存。");

            test.Backend.NextError = 1409;
            Reject(test, SecondKey, "已被占用");
            Require(Nullable.Equals(test.Tray.Hotkey, FirstKey) && !first.Disposed && test.Backend.Active == 1,
                "冲突后丢失了原快捷键。");
            first.Fire();
            test.Drain();
            Require(!panel.IsOpen, "冲突后原快捷键失效。");

            Apply(test, SecondKey, () =>
            {
                Require(test.Backend.Active == 2 && !first.Disposed && Nullable.Equals(test.Tray.Hotkey, FirstKey),
                    "保存前原快捷键已被提前释放或替换。");
                writes++;
            });
            Require(writes == 2 && first.Disposed && test.Backend.Active == 1, "更换成功后未释放旧注册。");
            test.Backend.Last.Fire();
            test.Drain();
            Require(panel.IsOpen, "更换成功后新快捷键失效。");
        }
    }

    static void SaveFailure()
    {
        using (var test = new Fixture())
        {
            Apply(test, FirstKey);
            var first = test.Backend.Last;
            Action fail = () => throw new IOException("测试存储错误");
            Require(!test.Tray.TrySetHotkey(SecondKey, out string error, fail) && error.Contains("保存失败"),
                "更换时没有报告保存失败。");
            Require(test.Backend.Last.Disposed && !first.Disposed && test.Backend.Active == 1 &&
                Nullable.Equals(test.Tray.Hotkey, FirstKey), "保存失败后未恢复到原注册。");
            Require(!test.Tray.TrySetHotkey(null, out error, fail) && !first.Disposed && error.Contains("保存失败"),
                "禁用保存失败后释放了原注册。");
            Apply(test, null);
            Require(first.Disposed && test.Backend.Active == 0, "禁用后仍持有快捷键。");
            Apply(test, SecondKey);
        }
    }

    static void DelayedHotkeys()
    {
        using (var test = new Fixture())
        {
            var panel = test.Panel();
            Apply(test, FirstKey);
            var first = test.Backend.Last;
            first.Fire();
            Apply(test, SecondKey);
            var second = test.Backend.Last;
            Apply(test, FirstKey);
            first.Fire();
            second.Fire();
            test.Drain();
            Require(panel.Toggles == 0, "处理了已释放快捷键的迟到消息。");

            var worker = new Thread(test.Backend.Last.Fire) { IsBackground = true };
            worker.Start();
            Require(worker.Join(2000), "后台回调未返回。");
            Require(panel.Toggles == 0, "从后台线程直接执行了窗口回调。");
            test.Drain();
            Require(panel.Toggles == 1 && !panel.IsOpen, "Dispatcher 未执行后台回调。");

            test.Backend.Last.Fire();
            Apply(test, null);
            test.Drain();
            Require(panel.Toggles == 1, "禁用后仍执行了排队的快捷键回调。");
        }
    }

    static void Ownership()
    {
        using (var test = new Fixture())
        {
            var first = test.Panel();
            var second = test.Panel();
            var third = test.Panel();
            test.Tray.Attach(first);
            Require(ReferenceEquals(test.Tray.Primary, first), "新窗口抢占了未移交的主控。");
            Apply(test, FirstKey);
            test.Tray.MakePrimary(second);
            test.Tray.MakePrimary(third);
            test.Backend.Last.Fire();
            test.Tray.Detach(third);
            test.Tray.MakePrimary(third);
            test.Drain();
            Require(ReferenceEquals(test.Tray.Primary, second) && !second.IsOpen && first.IsOpen && third.IsOpen,
                "主控关闭后未向最近激活的存活窗口移交。");

            test.Tray.Detach(second);
            test.Backend.Click(TrayCommand.TogglePanel);
            test.Drain();
            Require(ReferenceEquals(test.Tray.Primary, first) && !first.IsOpen && test.Backend.Active == 1 &&
                test.Backend.Attempts == 1, "移交时窗口动作错误或重复注册了热键。");
            test.Tray.Detach(first);
            test.Backend.Last.Fire();
            test.Drain();
            Require(test.Tray.Primary == null && first.Toggles == 1, "已关闭窗口仍收到快捷键回调。");
        }
    }

    static void Menu()
    {
        using (var test = new Fixture())
        {
            var panel = test.Panel();
            Require(test.Backend.Menu().ToggleText == "收起面板", "可见窗口菜单文案错误。");
            test.Click(TrayCommand.TogglePanel);
            Require(!panel.IsOpen && test.Backend.Menu().ToggleText == "打开面板", "收起后菜单未切换。");
            test.Click(TrayCommand.Settings);
            Require(panel.IsOpen && panel.SettingsOpened == 1, "设置未唤出主控窗口。");
            test.Click(TrayCommand.TogglePanel);
            test.Click(TrayCommand.Feedback);
            Require(panel.IsOpen && panel.FeedbackOpened == 1, "反馈说明未唤出主控窗口。");
            int opens = panel.Toggles;
            test.Click(TrayCommand.Settings);
            Require(panel.SettingsOpened == 2 && panel.Toggles == opens + 1, "设置未激活已经可见的面板。");

            test.Backend.Click(TrayCommand.Settings);
            test.Backend.Click(TrayCommand.Feedback);
            test.Backend.Click(TrayCommand.TogglePanel);
            panel.CanOpenSheets = panel.CanToggle = false;
            Require(!test.Backend.Menu().Panel.CanOpenFeedback && !test.Backend.Menu().Panel.CanOpenSettings &&
                !test.Backend.Menu().Panel.CanToggle, "窗口忙时菜单仍可用。");
            test.Drain();
            Require(panel.SettingsOpened == 2 && panel.FeedbackOpened == 1 && panel.IsOpen, "执行了已禁用的命令。");

            test.Click(TrayCommand.Mute);
            Require(test.Tray.MicrophoneMuted && test.Backend.Menu().MicrophoneMuted &&
                test.Mutes.Count == 1 && test.Mutes[0], "静音状态或回调错误。");
            test.Click(TrayCommand.Mute);
            Require(!test.Tray.MicrophoneMuted && !test.Backend.Menu().MicrophoneMuted &&
                test.Mutes.Count == 2 && !test.Mutes[1], "解除静音状态或回调错误。");
        }
    }

    static void StopAll()
    {
        using (var test = new Fixture())
        {
            var first = test.Panel();
            var hidden = test.Panel();
            var idle = test.Panel();
            var closed = test.Panel();
            hidden.IsOpen = false;
            hidden.CanStop = true;
            Require(test.Backend.Menu().CanStopAll, "主控空闲时忽略了其他窗口的运行状态。");
            closed.CanStop = first.CanStop = true;
            first.OnStop = () => test.Tray.Detach(closed);
            Require(test.Backend.Menu().CanStopAll, "运行中的任务未启用停止全部。");
            test.Click(TrayCommand.StopAll);
            Require(first.Stops == 1 && hidden.Stops == 1 && idle.Stops == 0 && closed.Stops == 0,
                "停止全部遗漏隐藏任务或操作了空闲、已关闭的窗口。");
            Require(!test.Backend.Menu().CanStopAll, "任务结束后仍启用停止全部。");
            test.Click(TrayCommand.StopAll);
            Require(first.Stops == 1 && hidden.Stops == 1, "空闲窗口重复执行了停止。");
        }
    }

    static void Exit()
    {
        using (var test = new Fixture())
        {
            var panel = test.Panel();
            Apply(test, FirstKey);
            var click = test.Backend.Invoke;
            var registration = test.Backend.Last;
            click(TrayCommand.Exit);
            click(TrayCommand.Exit);
            registration.Fire();
            test.Drain();
            Require(test.Exits == 1 && panel.IsOpen && !test.Backend.Menu().CanExit &&
                !test.Backend.Menu().HasPanel, "退出期间重复执行退出或操作窗口。");
            test.Tray.Dispose();
            click(TrayCommand.TogglePanel);
            registration.Fire();
            test.Drain();
            Require(panel.IsOpen && test.Backend.Disposals == 1 && test.Backend.Active == 0 &&
                test.Tray.Primary == null && test.Tray.Hotkey == null, "释放后仍处理命令或持有资源。");
            test.Tray.Dispose();
            Require(test.Backend.Disposals == 1, "重复释放了托盘资源。");
        }
    }

    static void Shutdown()
    {
        using (var test = new Fixture())
        {
            Apply(test, FirstKey);
            test.Dispatcher.InvokeShutdown();
            Require(test.Backend.Disposals == 1 && test.Backend.Active == 0 && test.Tray.Hotkey == null,
                "Dispatcher 退出时遗留托盘资源或热键。");
        }
    }

    static void Apply(Fixture test, TrayHotkey? key, Action save = null)
    {
        Require(test.Tray.TrySetHotkey(key, out string error, save), "更改热键失败：" + error);
        Require(error == null && Nullable.Equals(test.Tray.Hotkey, key), "应用后显示的快捷键错误。");
    }

    static void Reject(Fixture test, TrayHotkey? key, string message)
    {
        Require(!test.Tray.TrySetHotkey(key, out string error, () => throw new InvalidOperationException("不应保存")) &&
            error != null && error.Contains(message), "缺少预期的中文错误提示：" + message);
    }

    static void Require(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }

    sealed class Fixture : IDisposable
    {
        internal readonly Dispatcher Dispatcher = Dispatcher.CurrentDispatcher;
        internal readonly FakeBackend Backend = new FakeBackend();
        internal readonly TrayCommands Tray;
        internal readonly List<bool> Mutes = new List<bool>();
        internal int Exits;

        internal Fixture()
        {
            Tray = new TrayCommands(Dispatcher, muted =>
            {
                Dispatcher.VerifyAccess();
                Require(Tray.MicrophoneMuted == muted, "静音回调先于状态更新。");
                Mutes.Add(muted);
            }, () =>
            {
                Dispatcher.VerifyAccess();
                Exits++;
            }, Backend);
        }

        internal FakePanel Panel()
        {
            var panel = new FakePanel(Dispatcher);
            Tray.Attach(panel);
            return panel;
        }

        internal void Click(TrayCommand command)
        {
            Backend.Click(command);
            Drain();
        }

        internal void Drain()
        {
            var frame = new DispatcherFrame();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        public void Dispose() => Tray.Dispose();
    }

    sealed class FakePanel : ITrayPanel
    {
        readonly Dispatcher dispatcher;
        internal bool IsOpen = true, CanToggle = true, CanStop, CanOpenSheets = true;
        internal int Toggles, Stops, SettingsOpened, FeedbackOpened;
        internal Action OnStop;

        internal FakePanel(Dispatcher dispatcher)
        {
            this.dispatcher = dispatcher;
        }

        public TrayPanelState ReadTrayState()
        {
            dispatcher.VerifyAccess();
            return new TrayPanelState(IsOpen, CanToggle, CanStop, CanOpenSheets, CanOpenSheets);
        }

        public void SetTrayOpen(bool open)
        {
            dispatcher.VerifyAccess();
            IsOpen = open;
            Toggles++;
        }
        public void StopFromTray()
        {
            dispatcher.VerifyAccess();
            CanStop = false;
            Stops++;
            OnStop?.Invoke();
        }
        public void OpenTraySettings()
        {
            dispatcher.VerifyAccess();
            Require(IsOpen, "设置窗口被隐藏。");
            SettingsOpened++;
        }
        public void OpenTrayFeedback()
        {
            dispatcher.VerifyAccess();
            Require(IsOpen, "反馈窗口被隐藏。");
            FeedbackOpened++;
        }
    }

    sealed class FakeBackend : ITrayBackend
    {
        internal Func<TrayMenuState> Menu;
        internal Action<TrayCommand> Invoke;
        internal int Attempts, Active, NextError, Disposals;
        internal FakeRegistration Last;

        public void Start(Func<TrayMenuState> menu, Action<TrayCommand> invoke)
        {
            Menu = menu;
            Invoke = invoke;
        }
        internal void Click(TrayCommand command) => Invoke(command);

        public bool TryRegister(TrayHotkey key, Action pressed, out IDisposable registration, out int error)
        {
            Attempts++;
            error = NextError;
            NextError = 0;
            registration = null;
            if (error != 0)
                return false;
            Last = new FakeRegistration(pressed, () => Active--);
            registration = Last;
            Active++;
            return true;
        }

        public void Dispose()
        {
            Disposals++;
            Menu = null;
            Invoke = null;
        }
    }

    sealed class FakeRegistration : IDisposable
    {
        readonly Action press, release;
        internal bool Disposed;

        internal FakeRegistration(Action press, Action release)
        {
            this.press = press;
            this.release = release;
        }
        internal void Fire() => press();
        public void Dispose()
        {
            Require(!Disposed, "重复释放了快捷键。");
            Disposed = true;
            release();
        }
    }
}
