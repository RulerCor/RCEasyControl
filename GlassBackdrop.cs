using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

sealed class GlassBackdrop : IDisposable
{
    const int FirstBackdropBuild = 22621;
    const int NonClientRenderingPolicy = 2, ImmersiveDarkMode = 20, WindowCornerPreference = 33, SystemBackdropType = 38;
    const int BackdropNone = 1, BackdropTransient = 3;
    const int EnableNonClientRendering = 2, SquareCorners = 1, RoundCorners = 2;
    const uint ExcludeFromCapture = 0x11;
    const int SettingChange = 0x001A, SysColorChange = 0x0015, ThemeChanged = 0x031A;
    const int DwmCompositionChanged = 0x031E, DwmColorizationChanged = 0x0320;
    const int PowerBroadcast = 0x0218, SessionChange = 0x02B1;
    const int RemoteSession = 0x1000, RemoteControl = 0x2001;
    const int GetDisableOverlappedContent = 0x1040;
    const int SessionInfoEx = 25, SessionActive = 0, SessionUnlocked = 1;
    const uint NotifyName = 0x1, NotifyLastSet = 0x4, NotifyThreadAgnostic = 0x10000000;
    const string ThemesKey = @"Software\Microsoft\Windows\CurrentVersion\Themes";
    static readonly Guid BatterySaver = new Guid("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");
    static readonly Guid EnergySaver = new Guid("550E8400-E29B-41D4-A716-446655440000");
    static readonly Thickness FullFrame = new Thickness(-1);

    readonly Window window;
    readonly Action<bool> changed;
    readonly Func<bool> testPolicy;
    readonly Func<bool> windowAllowsGlass;
    readonly Func<IntPtr, int, int, bool> setAttribute;
    HwndSource source;
    WindowChrome chrome;
    Thickness originalFrame;
    Color originalTargetColor;
    IntPtr hwnd, powerNotification;
    uint sessionId;
    bool sessionKnown, sessionNotification;
    RegistryKey watchedKey;
    AutoResetEvent registryEvent;
    RegisteredWaitHandle registryWait;
    DispatcherOperation pendingRefresh;
    bool dark, highContrast, appliedDark, frameChanged, immersiveSet, backdropSet, renewFrame, disposed;
    bool? reported;

    // Attach on the window dispatcher before HWND creation. The callback owns the content tint.
    // It receives the first state at SourceInitialized and subsequent changes on that dispatcher.
    public GlassBackdrop(Window window, Action<bool> changed)
        : this(window, changed, null) { }

    // PrivateRun supplies policy values without opening the user's personalization key.
    internal GlassBackdrop(Window window, Action<bool> changed, Func<bool> testPolicy,
        Func<IntPtr, int, int, bool> setAttribute = null, Func<bool> windowAllowsGlass = null)
    {
        this.window = window ?? throw new ArgumentNullException(nameof(window));
        this.changed = changed ?? throw new ArgumentNullException(nameof(changed));
        this.testPolicy = testPolicy;
        this.setAttribute = setAttribute ?? SetDwmAttribute;
        this.windowAllowsGlass = windowAllowsGlass;
        window.VerifyAccess();
        window.SourceInitialized += SourceInitialized;
        window.Closed += WindowClosed;
    }

    internal static bool SupportsSystemBackdrop => Environment.OSVersion.Version.Build >= FirstBackdropBuild;

    internal static bool SetCorners(IntPtr handle, bool round) =>
        SupportsSystemBackdrop && SetDwmAttribute(handle, NonClientRenderingPolicy, EnableNonClientRendering) &&
        SetDwmAttribute(handle, WindowCornerPreference, round ? RoundCorners : SquareCorners);

    internal static bool ProtectFromCapture(IntPtr handle) =>
        SetWindowDisplayAffinity(handle, ExcludeFromCapture) && HasCaptureProtection(handle);

    internal static bool HasCaptureProtection(IntPtr handle) =>
        GetWindowDisplayAffinity(handle, out uint affinity) && affinity == ExcludeFromCapture;

    // Call after replacing the palette resources so a fallback sees the latest Paper brush.
    public void Refresh(bool dark, bool highContrast)
    {
        window.VerifyAccess();
        if (disposed) return;
        this.dark = dark;
        this.highContrast = highContrast;
        if (hwnd != IntPtr.Zero) Apply(false);
    }

    void SourceInitialized(object sender, EventArgs e)
    {
        window.SourceInitialized -= SourceInitialized;
        var handle = new WindowInteropHelper(window).Handle;
        var candidate = HwndSource.FromHwnd(handle);
        chrome = WindowChrome.GetWindowChrome(window);
        // For .NET Framework the executable's Windows 10 supportedOS manifest supplies the true build.
        if (!SupportsSystemBackdrop || window.AllowsTransparency ||
            window.WindowStyle != WindowStyle.None || chrome?.IsFrozen == true ||
            candidate?.CompositionTarget == null || candidate.UsesPerPixelOpacity)
        {
            Report(false);
            return;
        }

        hwnd = handle;
        source = candidate;
        originalFrame = chrome?.GlassFrameThickness ?? default(Thickness);
        originalTargetColor = source.CompositionTarget.BackgroundColor;
        source.AddHook(WindowMessage);
        window.Activated += WindowChanged;
        window.Deactivated += WindowChanged;
        window.IsVisibleChanged += VisibilityChanged;
        window.StateChanged += WindowChanged;
        if (testPolicy == null)
        {
            RenderCapability.TierChanged += WindowChanged;
            SystemParameters.StaticPropertyChanged += SystemParameterChanged;
            sessionKnown = ProcessIdToSessionId(GetCurrentProcessId(), out sessionId);
            sessionNotification = WTSRegisterSessionNotification(hwnd, 0); // NOTIFY_FOR_THIS_SESSION
            var powerSetting = Environment.OSVersion.Version.Build >= 26100 ? EnergySaver : BatterySaver;
            powerNotification = RegisterPowerSettingNotification(hwnd, ref powerSetting, 0);
            WatchTransparency();
        }
        Apply(false);
    }

    void Apply(bool renewFrame)
    {
        if (source.IsDisposed || source.CompositionTarget == null) return;
        bool enabled = false;
        try
        {
            if (!highContrast && (windowAllowsGlass?.Invoke() ?? true) && (testPolicy?.Invoke() ?? SystemAllowsGlass()) &&
                DwmIsCompositionEnabled(out bool composing) >= 0 && composing)
            {
                enabled = (reported == true && appliedDark == dark && !renewFrame) || ApplyNative();
            }
        }
        catch (Exception error) when (MissingNativeApi(error)) { }

        if (!enabled) Restore();
        Report(enabled);
    }

    bool ApplyNative()
    {
        // Dark mode allows DWM to honor the Windows dark theme. Windows supplies the Acrylic tint.
        if (!setAttribute(hwnd, ImmersiveDarkMode, dark ? 1 : 0)) return false;
        immersiveSet = true;
        if (!setAttribute(hwnd, SystemBackdropType, BackdropTransient)) return false;
        backdropSet = true;

        // An existing WindowChrome still owns the caption and resize borders. A plain float
        // keeps its client-area drag handler. Check the frame extension HRESULT in either case.
        frameChanged = true;
        chrome?.SetCurrentValue(WindowChrome.GlassFrameThicknessProperty, FullFrame);
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        if (DwmExtendFrameIntoClientArea(hwnd, ref margins) < 0) return false;
        source.CompositionTarget.BackgroundColor = Colors.Transparent;
        window.Background = Brushes.Transparent;
        appliedDark = dark;
        return true;
    }

    void Restore()
    {
        if (frameChanged)
        {
            window.SetResourceReference(Window.BackgroundProperty, "Paper");
            chrome?.SetCurrentValue(WindowChrome.GlassFrameThicknessProperty, originalFrame);
            var target = source?.IsDisposed == false ? source.CompositionTarget : null;
            if (target != null)
                target.BackgroundColor = originalTargetColor.A == 255 ? originalTargetColor : SystemColors.WindowColor;
        }

        if (source != null && !source.IsDisposed)
        {
            try
            {
                if (frameChanged && originalFrame == default(Thickness))
                {
                    // WindowChrome's zero-thickness branch sets its region but may leave DWM margins intact.
                    var margins = default(Margins);
                    DwmExtendFrameIntoClientArea(hwnd, ref margins);
                }
                if (backdropSet) setAttribute(hwnd, SystemBackdropType, BackdropNone);
                if (immersiveSet) setAttribute(hwnd, ImmersiveDarkMode, 0);
            }
            catch (Exception error) when (MissingNativeApi(error)) { }
        }
        frameChanged = immersiveSet = backdropSet = false;
    }

    bool SystemAllowsGlass() =>
        !SystemParameters.HighContrast && (RenderCapability.Tier >> 16) >= 2 &&
        RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly &&
        source.CompositionTarget.RenderMode != RenderMode.SoftwareOnly && SessionAllowsGlass() &&
        SystemParametersInfo(GetDisableOverlappedContent, 0, out int effectsDisabled, 0) && effectsDisabled == 0 &&
        GetSystemPowerStatus(out PowerStatus power) && power.Saver == 0 && TransparencyAllowed();

    bool SessionAllowsGlass()
    {
        if (!sessionKnown || sessionId == 0 || sessionId != WTSGetActiveConsoleSessionId() ||
            GetSystemMetrics(RemoteSession) != 0 || GetSystemMetrics(RemoteControl) != 0)
            return false;

        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, SessionInfoEx, out IntPtr info, out int size))
            return false;
        try
        {
            return info != IntPtr.Zero && size >= Marshal.SizeOf<SessionInfoHeader>() &&
                Marshal.PtrToStructure<SessionInfoHeader>(info).IsActiveAndUnlocked;
        }
        finally { WTSFreeMemory(info); }
    }

    static bool TransparencyAllowed()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(ThemesKey + @"\Personalize"))
            {
                var value = key?.GetValue("EnableTransparency", 1);
                return value == null || (value is int flag && flag == 1);
            }
        }
        catch (Exception error) when (RegistryUnavailable(error)) { return false; }
    }

    void WatchTransparency()
    {
        try
        {
            // Watch the parent so creating or replacing Personalize also triggers a reread.
            watchedKey = Registry.CurrentUser.OpenSubKey(ThemesKey);
            if (watchedKey == null) return;
            registryEvent = new AutoResetEvent(false);
            if (!ArmTransparencyWatch()) StopTransparencyWatch();
        }
        catch (Exception error) when (RegistryUnavailable(error)) { StopTransparencyWatch(); }
    }

    bool ArmTransparencyWatch()
    {
        if (RegNotifyChangeKeyValue(watchedKey.Handle, true, NotifyName | NotifyLastSet | NotifyThreadAgnostic,
            registryEvent.SafeWaitHandle, true) != 0) return false;
        registryWait = ThreadPool.RegisterWaitForSingleObject(registryEvent, (state, timedOut) =>
            window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(TransparencyChanged)),
            null, Timeout.Infinite, true);
        return true;
    }

    void TransparencyChanged()
    {
        if (disposed) return;
        registryWait?.Unregister(null);
        registryWait = null;
        try
        {
            if (!ArmTransparencyWatch()) StopTransparencyWatch();
        }
        catch (Exception error) when (RegistryUnavailable(error)) { StopTransparencyWatch(); }
        QueueRefresh();
    }

    void StopTransparencyWatch()
    {
        registryWait?.Unregister(null);
        watchedKey?.Dispose();
        registryEvent?.Dispose();
        registryWait = null;
        watchedKey = null;
        registryEvent = null;
    }

    void WindowChanged(object sender, EventArgs e) => QueueRefresh();

    void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue) QueueRefresh(true);
    }

    void SystemParameterChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) QueueRefresh();
    }

    IntPtr WindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case SettingChange:
            case SysColorChange:
            case PowerBroadcast:
            case SessionChange:
                QueueRefresh();
                break;
            case ThemeChanged:
            case DwmCompositionChanged:
            case DwmColorizationChanged:
                QueueRefresh(true);
                break;
        }
        return IntPtr.Zero;
    }

    void QueueRefresh(bool renew = false)
    {
        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => QueueRefresh(renew)));
            return;
        }
        if (disposed) return;
        renewFrame |= renew;
        if (pendingRefresh != null) return;
        // Let WPF's WindowChrome and system parameter handlers finish processing the message first.
        pendingRefresh = window.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            pendingRefresh = null;
            bool renewNow = renewFrame;
            renewFrame = false;
            if (!disposed) Apply(renewNow);
        }));
    }

    void Report(bool enabled)
    {
        if (reported == enabled) return;
        reported = enabled;
        changed(enabled);
    }

    void WindowClosed(object sender, EventArgs e) => DisposeCore(false);

    public void Dispose()
    {
        window.VerifyAccess();
        DisposeCore(true);
    }

    void DisposeCore(bool notify)
    {
        if (disposed) return;
        disposed = true;
        window.SourceInitialized -= SourceInitialized;
        window.Closed -= WindowClosed;
        window.Activated -= WindowChanged;
        window.Deactivated -= WindowChanged;
        window.IsVisibleChanged -= VisibilityChanged;
        window.StateChanged -= WindowChanged;
        RenderCapability.TierChanged -= WindowChanged;
        SystemParameters.StaticPropertyChanged -= SystemParameterChanged;
        pendingRefresh?.Abort();
        pendingRefresh = null;
        StopTransparencyWatch();
        if (powerNotification != IntPtr.Zero) UnregisterPowerSettingNotification(powerNotification);
        if (sessionNotification) WTSUnRegisterSessionNotification(hwnd);
        if (source != null && !source.IsDisposed) source.RemoveHook(WindowMessage);
        if (notify)
        {
            Restore();
            if (reported == true) Report(false);
        }
        source = null;
        hwnd = IntPtr.Zero;
    }

    static bool RegistryUnavailable(Exception error) =>
        error is SecurityException || error is UnauthorizedAccessException || error is IOException;

    static bool MissingNativeApi(Exception error) => error is DllNotFoundException || error is EntryPointNotFoundException;

    static bool SetDwmAttribute(IntPtr hwnd, int attribute, int value) =>
        DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) >= 0;

    [StructLayout(LayoutKind.Sequential)]
    struct Margins { public int Left, Right, Top, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus
    {
        public byte Ac, Battery, Percent, Saver;
        public uint Lifetime, FullLifetime;
    }

    // Prefix of WTSINFOEXW. Its level-1 union is aligned to eight bytes by LARGE_INTEGER.
    [StructLayout(LayoutKind.Explicit)]
    struct SessionInfoHeader
    {
        [FieldOffset(0)] public int Level;
        [FieldOffset(12)] public int State;
        [FieldOffset(16)] public int Flags;
        public bool IsActiveAndUnlocked => Level == 1 && State == SessionActive && Flags == SessionUnlocked;
    }

    [DllImport("dwmapi.dll")] static extern int DwmIsCompositionEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
    [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, uint flags);
    [DllImport("user32.dll")] static extern bool UnregisterPowerSettingNotification(IntPtr registration);
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr hwnd, uint flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int type, out IntPtr buffer, out int size);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr buffer);
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("advapi32.dll")] static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool watchSubtree,
        uint flags, SafeWaitHandle notification, bool asynchronous);
}

// The floating surfaces share one DWM frame and one content tint. Keep the HWND
// and WPF controls in place as Windows switches between Acrylic and a solid fill.
sealed class FloatingGlassSurface
{
    readonly Window window;
    readonly Border shell;
    readonly bool nativeFrame;
    readonly GlassBackdrop backdrop;
    readonly WindowChrome chrome;
    IntPtr hwnd;
    bool acrylic, cornersApplied;
    bool? rounded;

    internal FloatingGlassSurface(Window window, Border shell,
        bool allowNative = true, Func<bool> testPolicy = null)
    {
        this.window = window;
        this.shell = shell;
        nativeFrame = allowNative && GlassBackdrop.SupportsSystemBackdrop;
        window.AllowsTransparency = !nativeFrame;
        if (nativeFrame) window.SetResourceReference(Window.BackgroundProperty, "Paper");

        if (nativeFrame)
        {
            chrome = new WindowChrome
            {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8), GlassFrameThickness = new Thickness(1),
                UseAeroCaptionButtons = false
            };
            WindowChrome.SetWindowChrome(window, chrome);
            window.SourceInitialized += (sender, args) =>
            {
                hwnd = new WindowInteropHelper(window).Handle;
                ApplyCorners(SystemParameters.HighContrast);
            };
            backdrop = new GlassBackdrop(window, enabled =>
            {
                acrylic = enabled;
                Paint(SystemParameters.HighContrast);
            }, testPolicy, windowAllowsGlass: () => cornersApplied && GlassBackdrop.HasCaptureProtection(hwnd));
        }
        Refresh(SystemParameters.HighContrast);
    }

    internal void Refresh(bool contrast)
    {
        window.Resources["Paper"] = contrast ? SystemColors.WindowBrush : FloatingGlass.Paper;
        ApplyCorners(contrast);
        backdrop?.Refresh(true, contrast);
        Paint(contrast);
    }

    void ApplyCorners(bool contrast)
    {
        if (hwnd == IntPtr.Zero || rounded == !contrast) return;
        rounded = !contrast;
        cornersApplied = GlassBackdrop.SetCorners(hwnd, !contrast);
    }

    void Paint(bool contrast)
    {
        if (chrome != null)
        {
            chrome.CornerRadius = new CornerRadius(contrast ? 0 : 8);
            if (!acrylic)
                chrome.GlassFrameThickness = new Thickness(contrast ? 0 : 1);
        }
        shell.CornerRadius = new CornerRadius(contrast ? 0 : nativeFrame ? 8 : 14);
        shell.BorderBrush = contrast ? SystemColors.WindowTextBrush : FloatingGlass.Rim;
        if (acrylic && !contrast)
            shell.Background = FloatingGlass.AcrylicTint;
        else
            shell.SetResourceReference(Border.BackgroundProperty, "Paper");
    }
}
