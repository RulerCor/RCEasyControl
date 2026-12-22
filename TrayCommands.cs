using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

internal readonly struct TrayHotkey : IEquatable<TrayHotkey>
{
    internal readonly ModifierKeys Modifiers;
    internal readonly Key MainKey;

    internal TrayHotkey(ModifierKeys modifiers, Key mainKey)
    {
        Modifiers = modifiers;
        MainKey = mainKey;
    }

    internal int VirtualKey => KeyInterop.VirtualKeyFromKey(MainKey);

    internal string Validate()
    {
        const ModifierKeys voice = ModifierKeys.Control | ModifierKeys.Alt;
        const ModifierKeys supported = voice | ModifierKeys.Shift | ModifierKeys.Windows;
        if ((MainKey == Key.F8 && Modifiers == ModifierKeys.None) || (MainKey == Key.Space && Modifiers == voice))
            return "这个快捷键已用于按住说话，请选择其他组合键。";
        if (MainKey == Key.F12)
            return "F12 由 Windows 保留，请选择其他按键。";
        if (Modifiers == ModifierKeys.None || (Modifiers & ~supported) != 0)
            return "请选择一个组合键，包含 Ctrl、Alt、Shift 或 Windows 键以及一个普通按键。";
        int key = VirtualKey;
        if (key == 0 || (key >= 0x10 && key <= 0x12) || (key >= 0xA0 && key <= 0xA5) || key == 0x5B || key == 0x5C)
            return "请选择一个普通按键作为快捷键的主键。";
        return null;
    }

    public bool Equals(TrayHotkey other) => Modifiers == other.Modifiers && MainKey == other.MainKey;
    public override bool Equals(object other) => other is TrayHotkey key && Equals(key);
    public override int GetHashCode() => ((int)Modifiers << 16) ^ (int)MainKey;
}

internal enum TrayCommand
{
    TogglePanel, Mute, StopAll, Settings, Feedback, Exit
}

internal readonly struct TrayPanelState
{
    internal readonly bool IsOpen, CanToggle, CanStop;
    readonly bool canOpenSettings, canOpenFeedback;

    internal TrayPanelState(bool isOpen, bool canToggle, bool canStop, bool canOpenSettings, bool canOpenFeedback)
    {
        IsOpen = isOpen;
        CanToggle = canToggle;
        CanStop = canStop;
        this.canOpenSettings = canOpenSettings;
        this.canOpenFeedback = canOpenFeedback;
    }

    internal bool CanOpenSettings => canOpenSettings && (IsOpen || CanToggle);
    internal bool CanOpenFeedback => canOpenFeedback && (IsOpen || CanToggle);
}

internal interface ITrayPanel
{
    TrayPanelState ReadTrayState();
    void SetTrayOpen(bool open);
    void StopFromTray();
    void OpenTraySettings();
    void OpenTrayFeedback();
}

internal readonly struct TrayMenuState
{
    internal readonly bool HasPanel, MicrophoneMuted, CanStopAll, CanExit;
    internal readonly TrayPanelState Panel;

    internal TrayMenuState(bool hasPanel, bool microphoneMuted, bool canStopAll, bool canExit, TrayPanelState panel)
    {
        HasPanel = hasPanel;
        MicrophoneMuted = microphoneMuted;
        CanStopAll = canStopAll;
        CanExit = canExit;
        Panel = panel;
    }

    internal string ToggleText => Panel.IsOpen ? "收起面板" : "打开面板";
}

internal interface ITrayBackend : IDisposable
{
    void Start(Func<TrayMenuState> readMenu, Action<TrayCommand> invoke);
    bool TryRegister(TrayHotkey hotkey, Action pressed, out IDisposable registration, out int error);
}

internal sealed class TrayCommands : IDisposable
{
    readonly Dispatcher dispatcher;
    readonly ITrayBackend backend;
    readonly Action<bool> onMicrophoneMuted;
    readonly Action exit;
    readonly List<ITrayPanel> panels = new List<ITrayPanel>();
    IDisposable registration;
    internal Func<ITrayPanel, bool> ShortcutOverride;
    object hotkeyToken;
    TrayHotkey? hotkey;
    bool muted, applyingHotkey, exiting, disposed;

    internal TrayCommands(Dispatcher dispatcher, Action<bool> onMicrophoneMuted, Action exit)
        : this(dispatcher, onMicrophoneMuted, exit, new WindowsTrayBackend()) { }

    internal TrayCommands(Dispatcher dispatcher, Action<bool> onMicrophoneMuted, Action exit, ITrayBackend backend)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        this.onMicrophoneMuted = onMicrophoneMuted ?? throw new ArgumentNullException(nameof(onMicrophoneMuted));
        this.exit = exit ?? throw new ArgumentNullException(nameof(exit));
        dispatcher.VerifyAccess();
        if (dispatcher.HasShutdownStarted)
            throw new InvalidOperationException("面板界面正在退出。");
        try
        {
            backend.Start(ReadMenu, command => Post(() => Execute(command)));
            dispatcher.ShutdownStarted += OnShutdown;
        }
        catch
        {
            backend.Dispose();
            throw;
        }
    }

    internal ITrayPanel Primary
    {
        get
        {
            dispatcher.VerifyAccess();
            return panels.Count == 0 ? null : panels[0];
        }
    }

    internal TrayHotkey? Hotkey
    {
        get
        {
            dispatcher.VerifyAccess();
            return hotkey;
        }
    }

    internal bool MicrophoneMuted
    {
        get
        {
            dispatcher.VerifyAccess();
            return muted;
        }
    }

    int IndexOf(ITrayPanel panel) => panels.FindIndex(p => ReferenceEquals(p, panel));

    internal void Attach(ITrayPanel panel)
    {
        dispatcher.VerifyAccess();
        if (panel == null)
            throw new ArgumentNullException(nameof(panel));
        if (!disposed && !exiting && IndexOf(panel) < 0)
            panels.Add(panel);
    }

    internal void MakePrimary(ITrayPanel panel)
    {
        dispatcher.VerifyAccess();
        int index = IndexOf(panel);
        if (index > 0 && !exiting)
        {
            panels.RemoveAt(index);
            panels.Insert(0, panel);
        }
    }

    internal void Detach(ITrayPanel panel)
    {
        dispatcher.VerifyAccess();
        int index = IndexOf(panel);
        if (index >= 0)
            panels.RemoveAt(index);
    }

    // 保存回调在 WPF 线程同步执行。失败时释放临时候选，继续使用当前注册。
    internal bool TrySetHotkey(TrayHotkey? requested, out string error, Action save = null)
    {
        dispatcher.VerifyAccess();
        if (disposed || exiting || applyingHotkey)
        {
            error = "暂时无法更改面板快捷键。";
            return false;
        }
        error = requested?.Validate();
        if (error != null)
            return false;

        applyingHotkey = true;
        IDisposable candidate = null;
        try
        {
            bool changed = !Nullable.Equals(hotkey, requested);
            object token = null;
            if (changed && requested.HasValue)
            {
                token = new object();
                if (!backend.TryRegister(requested.Value, () => Post(() =>
                    {
                        if (ReferenceEquals(hotkeyToken, token) && !disposed && !exiting &&
                            (ShortcutOverride == null || !ShortcutOverride(Primary)))
                            Execute(TrayCommand.TogglePanel);
                    }), out candidate, out int code))
                {
                    error = code == 1409 ? "这个组合键已被占用，请选择其他组合键。"
                        : "Windows 无法注册面板快捷键（错误 " + code + "）。请更换组合键后重试。";
                    return false;
                }
            }
            try
            {
                save?.Invoke();
            }
            catch (Exception)
            {
                error = "设置保存失败，请检查存储后重试。";
                return false;
            }
            if (disposed || exiting)
            {
                error = "面板正在退出。";
                return false;
            }
            if (changed)
            {
                var previous = registration;
                registration = candidate;
                candidate = null;
                hotkey = requested;
                hotkeyToken = token;
                previous?.Dispose();
            }
            return true;
        }
        finally
        {
            try
            {
                candidate?.Dispose();
            }
            finally { applyingHotkey = false; }
        }
    }

    void Post(Action action)
    {
        dispatcher.BeginInvoke(DispatcherPriority.Input, action);
    }

    TrayMenuState ReadMenu()
    {
        dispatcher.VerifyAccess();
        if (disposed || exiting)
            return default;
        var panel = Primary;
        if (panel == null)
            return new TrayMenuState(false, muted, false, true, default);
        var state = panel.ReadTrayState();
        bool canStop = state.CanStop || panels.Exists(p => p != panel && p.ReadTrayState().CanStop);
        return new TrayMenuState(true, muted, canStop, true, state);
    }

    internal void ToggleMute()
    {
        dispatcher.VerifyAccess();
        Execute(TrayCommand.Mute);
    }
    void Execute(TrayCommand command)
    {
        if (disposed || exiting)
            return;
        if (command == TrayCommand.Exit)
        {
            exiting = true;
            try
            {
                exit();
            }
            catch { exiting = false; throw; }
            return;
        }
        if (command == TrayCommand.StopAll)
        {
            StopAll();
            return;
        }
        var panel = Primary;
        if (panel == null)
            return;
        if (command == TrayCommand.Mute)
        {
            muted = !muted;
            onMicrophoneMuted(muted);
            return;
        }
        var state = panel.ReadTrayState();
        if (command == TrayCommand.TogglePanel)
        {
            if (state.CanToggle)
                panel.SetTrayOpen(!state.IsOpen);
            return;
        }
        if (command == TrayCommand.Settings && state.CanOpenSettings)
            OpenSheet(panel, panel.OpenTraySettings);
        if (command == TrayCommand.Feedback && state.CanOpenFeedback)
            OpenSheet(panel, panel.OpenTrayFeedback);
    }

    void OpenSheet(ITrayPanel panel, Action open)
    {
        panel.SetTrayOpen(true);
        if (IndexOf(panel) < 0 || exiting)
            return;
        open();
    }

    void StopAll()
    {
        List<Exception> errors = null;
        foreach (var panel in panels.ToArray())
        {
            if (IndexOf(panel) < 0)
                continue;
            try
            {
                if (panel.ReadTrayState().CanStop)
                    panel.StopFromTray();
            }
            catch (Exception error)
            {
                if (errors == null)
                    errors = new List<Exception>();
                errors.Add(error);
            }
        }
        if (errors != null)
            throw new AggregateException("部分任务未能停止。", errors);
    }

    void OnShutdown(object sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (disposed)
            return;
        disposed = true;
        dispatcher.ShutdownStarted -= OnShutdown;
        panels.Clear();
        var previous = registration;
        registration = null;
        hotkey = null;
        hotkeyToken = null;
        try
        {
            previous?.Dispose();
        }
        finally { backend.Dispose(); }
    }
}

internal sealed class WindowsTrayBackend : ITrayBackend
{
    Forms.NotifyIcon tray;
    Forms.ContextMenuStrip menu;
    Icon icon;

    public void Start(Func<TrayMenuState> readMenu, Action<TrayCommand> invoke)
    {
        menu = new Forms.ContextMenuStrip();
        var toggle = Add("打开面板", TrayCommand.TogglePanel, invoke);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var mute = Add("麦克风静音", TrayCommand.Mute, invoke);
        var stop = Add("停止全部", TrayCommand.StopAll, invoke);
        var settings = Add("设置", TrayCommand.Settings, invoke);
        var feedback = Add("反馈说明", TrayCommand.Feedback, invoke);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var exit = Add("退出", TrayCommand.Exit, invoke);
        menu.Opening += (sender, args) =>
        {
            var state = readMenu();
            toggle.Text = state.ToggleText;
            toggle.Enabled = state.Panel.CanToggle;
            mute.Enabled = state.HasPanel;
            mute.Checked = state.MicrophoneMuted;
            stop.Enabled = state.CanStopAll;
            settings.Enabled = state.Panel.CanOpenSettings;
            feedback.Enabled = state.Panel.CanOpenFeedback;
            exit.Enabled = state.CanExit;
        };
        try
        {
            icon = Icon.ExtractAssociatedIcon(typeof(TrayCommands).Assembly.Location);
        }
        catch (Exception error) when (error is ArgumentException || error is IOException)
        {
            // 网络路径或不可读取的图标资源使用系统应用图标。
        }
        tray = new Forms.NotifyIcon();
        tray.Text = "RCEasyControl";
        tray.Icon = icon ?? SystemIcons.Application;
        tray.ContextMenuStrip = menu;
        tray.MouseDoubleClick += (sender, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                invoke(TrayCommand.TogglePanel);
        };
        tray.Visible = true;
    }

    Forms.ToolStripMenuItem Add(string text, TrayCommand command, Action<TrayCommand> invoke)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (sender, args) => invoke(command);
        menu.Items.Add(item);
        return item;
    }

    public bool TryRegister(TrayHotkey hotkey, Action pressed, out IDisposable registration, out int error)
    {
        registration = null;
        WindowsHotkey candidate = null;
        try
        {
            candidate = new WindowsHotkey(pressed);
            if (!candidate.Register(hotkey, out error))
                return false;
            registration = candidate;
            candidate = null;
            return true;
        }
        catch (Win32Exception problem)
        {
            error = problem.NativeErrorCode;
            return false;
        }
        finally { candidate?.Dispose(); }
    }

    public void Dispose()
    {
        try
        {
            if (tray != null)
            {
                tray.Dispose();
                tray = null;
            }
        }
        finally
        {
            try
            {
                menu?.Dispose();
            }
            finally
            {
                menu = null;
                icon?.Dispose();
                icon = null;
            }
        }
    }

    sealed class WindowsHotkey : IDisposable
    {
        const int MessageHotkey = 0x0312, HotkeyId = 1;
        const uint NoRepeat = 0x4000;
        readonly HwndSourceHook hook;
        readonly Action pressed;
        HwndSource source;
        bool registered;

        internal WindowsHotkey(Action pressed)
        {
            this.pressed = pressed;
            hook = ReadMessage;
            // 每次注册持有自己的消息窗口。关闭窗口同时移除消息接收端。
            source = new HwndSource(new HwndSourceParameters("RCEasyControl 面板快捷键")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE
                WindowStyle = 0,
                HwndSourceHook = hook
            });
        }

        internal bool Register(TrayHotkey key, out int error)
        {
            // WPF 的 ModifierKeys 位值与 Win32 的 MOD_* 一致。
            registered = RegisterHotKey(source.Handle, HotkeyId, (uint)key.Modifiers | NoRepeat, (uint)key.VirtualKey);
            error = registered ? 0 : Marshal.GetLastWin32Error();
            return registered;
        }

        IntPtr ReadMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (registered && message == MessageHotkey && wParam == new IntPtr(HotkeyId))
            {
                handled = true;
                pressed();
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            var window = source;
            source = null;
            if (window == null)
                return;
            if (registered && !window.IsDisposed)
                UnregisterHotKey(window.Handle, HotkeyId);
            registered = false;
            window.Dispose();
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnregisterHotKey(IntPtr window, int id);
    }
}
