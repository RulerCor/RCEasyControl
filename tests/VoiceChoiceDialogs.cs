using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

internal static class VoiceChoiceDesktop
{
    private const string DesktopPrefix = "RCEasyControl-RangeChecks-";

    internal static bool IsPrivate()
    {
        IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
        var name = new StringBuilder(128);
        return desktop != IntPtr.Zero &&
            GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _) && // UOI_NAME
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _) &&
            GetUserObjectInformation(desktop, 6, out int receivesInput, sizeof(int), out _) && // UOI_IO
            receivesInput == 0;
    }

    internal static bool Owns(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).EnsureHandle();
        return handle != IntPtr.Zero && GetWindowThreadProcessId(handle, out uint pid) == GetCurrentThreadId() &&
            pid == GetCurrentProcessId();
    }

    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] private static extern uint GetCurrentProcessId();
    [DllImport("user32")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder value, int length, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", ExactSpelling = true)]
    private static extern bool GetUserObjectInformation(IntPtr desktop, int index, out int value, int length, out int needed);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
}

internal static class VoiceChoiceDialogs
{
    internal static Window ExpectedOwner;

    internal static void ChooseNegative(Window owner, string title, string label)
    {
        VoiceSettingsChoiceChecks.Require(VoiceChoiceDesktop.IsPrivate() && ExpectedOwner != null &&
            ReferenceEquals(owner, ExpectedOwner) && VoiceChoiceDesktop.Owns(owner),
            "Dialog must use the test-owned window on the non-input desktop.");
        var negative = new Button { Content = label, Padding = new Thickness(12, 4, 12, 4) };
        var dialog = new Window
        {
            Title = title,
            Owner = owner,
            Content = negative,
            SizeToContent = SizeToContent.WidthAndHeight,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        bool clicked = false;
        bool closed = false;
        Exception error = null;
        dialog.Closed += (_, __) => closed = true;
        negative.Click += (_, __) =>
        {
            clicked = true;
            dialog.DialogResult = false;
        };
        dialog.IsVisibleChanged += (_, __) =>
        {
            if (!dialog.IsVisible)
                return;
            dialog.Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)(() =>
            {
                try
                {
                    VoiceSettingsChoiceChecks.Require(VoiceChoiceDesktop.IsPrivate() && VoiceChoiceDesktop.Owns(dialog) &&
                        dialog.IsVisible && Window.GetWindow(negative) == dialog && negative.IsEnabled,
                        "Only the visible fixture's own negative button may be invoked.");
                    negative.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, negative));
                }
                catch (Exception failure)
                {
                    error = failure;
                    if (!closed)
                        dialog.Close();
                }
            }));
        };

        bool? result = dialog.ShowDialog();
        if (error != null)
            throw new InvalidOperationException("Fixture dialog failed.", error);
        VoiceSettingsChoiceChecks.Require(clicked && closed && result == false,
            "The fixture dialog did not return through its negative button.");
    }
}

// This focused build resolves both names to fixture types. The real file picker
// could load shell history and locations. The real message box can play a system sound.
internal sealed class OpenFileDialog
{
    internal static int Attempts { get; private set; }
    internal static int Cancellations { get; private set; }
    internal static int SelectionReads { get; private set; }
    internal string Title { get; set; }
    internal string Filter { get; set; }
    internal bool CheckFileExists { get; set; }
    internal bool Multiselect { get; set; }

    internal bool? ShowDialog(Window owner)
    {
        Attempts++;
        VoiceSettingsChoiceChecks.Require(CheckFileExists && Multiselect && Filter.Contains("*.tar.bz2;*.zip"),
            "Unexpected repair file-picker options.");
        VoiceChoiceDialogs.ChooseNegative(owner, Title, "取消");
        Cancellations++;
        return false;
    }

    internal string[] FileNames
    {
        get
        {
            SelectionReads++;
            throw new InvalidOperationException("Cancellation must not read the picker selection.");
        }
    }
}

internal static class MessageBox
{
    internal static int Attempts { get; private set; }
    internal static int Declines { get; private set; }

    internal static MessageBoxResult Show(Window owner, string message, string title, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxResult defaultResult)
    {
        Attempts++;
        VoiceSettingsChoiceChecks.Require(title == "备份并在线重装" && message.Contains(VoicePack.DirectoryPath) &&
            buttons == MessageBoxButton.YesNo && image == MessageBoxImage.Question && defaultResult == MessageBoxResult.No,
            "Expected an online repair confirmation with No as the default.");
        VoiceChoiceDialogs.ChooseNegative(owner, title, "否");
        Declines++;
        return MessageBoxResult.No;
    }
}
