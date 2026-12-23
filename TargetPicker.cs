using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Input;

// Drag from the selector. Normal WPF mouse capture ends on release, Esc or capture loss.
sealed partial class PanelUI
{
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    bool selecting;
    void InstallTargetPicker()
    {
        var button = B("TargetDrag");
        button.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (working || InSheet || selecting)
                return;
            e.Handled = true;
            if (!button.CaptureMouse())
                return;
            selecting = true;
            Status("拖到目标窗口后松开。按 Esc 取消。");
        };
        button.PreviewMouseLeftButtonUp += async (s, e) =>
        {
            if (!selecting)
                return;
            e.Handled = true;
            var hasPoint = Native.GetCursorPos(out var location);
            var h = hasPoint ? Native.GetAncestor(WindowFromPoint(location), 2) : IntPtr.Zero;
            selecting = false;
            button.ReleaseMouseCapture();
            if (working || InSheet || h == IntPtr.Zero)
            {
                Status("没有选择窗口。");
                return;
            }
            await CompleteTargetPick(h);
        };
        button.LostMouseCapture += (s, e) => { if (selecting) CancelTargetPicker(); };
        button.Click += (s, e) => { if (!selecting && !working && !InSheet) { picker.Focus(); picker.IsDropDownOpen = true; } };
    }

    async Task CompleteTargetPick(IntPtr handle)
    {
        var local = revision;
        await Refresh();
        if (working || InSheet || local != revision)
            return;
        var matched = picker.Items.OfType<Target>().FirstOrDefault(t => t.H == handle);
        if (matched == null)
        {
            Status("请把准星拖到另一个应用的窗口上再松开。", true);
            return;
        }
        automaticTarget = null;
        picker.SelectedItem = matched;
        if (ConsumerMode) UpdateModelFace();
        Status("已选择 {0} 作为目标窗口。", false, matched.Exe);
    }
    void CancelTargetPicker()
    {
        selecting = false;
        B("TargetDrag").ReleaseMouseCapture();
        Status("已取消选择。");
    }
}
