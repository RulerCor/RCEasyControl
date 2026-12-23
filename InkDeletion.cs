using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

sealed partial class PanelUI
{
    const double InkDeleteSize = 24;
    const int MouseActivateMessage = 0x0021, LeftDownInClient = (0x0201 << 16) | 1, MouseNoActivate = 3;
    readonly List<(Ink Stroke, Rect Bounds)> inkDeleteTargets = new List<(Ink, Rect)>();
    Border inkDeleteBadge;
    Ink inkDeleteHover, inkDeletePressed;
    Rect inkDeleteBounds;
    bool inkDeleteGesture;

    bool CanDeleteInk => CanvasReady && FullPicture && tool == BrushTool.None && drawingOn == null && strokes.Count > 0;

    void InstallInkDelete()
    {
        if (mcp)
            return;
        preview.MouseLeave += (s, e) => { if (!preview.IsMouseCaptured) CancelInkDelete(); };
        preview.IsVisibleChanged += (s, e) => { if (!preview.IsVisible) CancelInkDelete(); };
        W.Deactivated += (s, e) => CancelInkDelete();
        W.SourceInitialized += (s, e) =>
            HwndSource.FromHwnd(new WindowInteropHelper(W).Handle)?.AddHook(InkDeleteWindowMessage);
        var actions = B("Actions");
        actions.IsEnabledChanged += (s, e) => { if (!actions.IsEnabled) CancelInkDelete(); };
        actions.ToolTip = UiText.Text("放大局部、等待变化、指引、朗读与标注。可用方向键选择「删除指定标注」。");
        AutomationProperties.SetHelpText(actions, UiText.Text("按空格打开工具菜单。用方向键进入「删除指定标注」，选择一笔并按回车。"));
    }

    IntPtr InkDeleteWindowMessage(IntPtr hwnd, int message, IntPtr parent, IntPtr cause, ref bool handled)
    {
        if (message != MouseActivateMessage || cause.ToInt64() != LeftDownInClient ||
            inkDeleteHover == null || !preview.IsVisible || !Native.GetCursorPos(out var screen))
            return IntPtr.Zero;

        // 只处理预览 × 的鼠标激活。让按下继续交给 WPF 接管，保留当前前台窗口。
        int result = InkDeleteActivation(overlay.PointFromScreen(new Point(screen.X, screen.Y)));
        if (result != 0)
            handled = true;
        return new IntPtr(result);
    }

    int InkDeleteActivation(Point at) => HitInkDelete(at) ? MouseNoActivate : 0;

    void TrackInkDelete(Ink ink, Rect mark, Rect fit)
    {
        var bounds = InkDeleteHitBox(mark, fit);
        if (!bounds.IsEmpty)
            inkDeleteTargets.Add((ink, bounds));
    }

    static Rect InkDeleteHitBox(Rect mark, Rect fit)
    {
        if (fit.Width < InkDeleteSize || fit.Height < InkDeleteSize)
            return Rect.Empty;
        double half = InkDeleteSize / 2;
        double x = Math.Max(fit.Left, Math.Min(mark.Left - half, fit.Right - InkDeleteSize));
        double y = Math.Max(fit.Top, Math.Min(mark.Top - half, fit.Bottom - InkDeleteSize));
        return new Rect(x, y, InkDeleteSize, InkDeleteSize);
    }

    void HoverInkDelete(Point at)
    {
        if (inkDeletePressed != null)
            return;
        if (CanDeleteInk)
        {
            for (int i = inkDeleteTargets.Count - 1; i >= 0; i--)
            {
                var target = inkDeleteTargets[i];
                if (!target.Bounds.Contains(at))
                    continue;
                ShowInkDelete(target.Stroke, target.Bounds);
                return;
            }
        }
        HideInkDelete();
    }

    void ShowInkDelete(Ink ink, Rect bounds)
    {
        if (inkDeleteHover == ink && inkDeleteBounds == bounds)
            return;
        if (inkDeleteBadge == null)
        {
            inkDeleteBadge = new Border
            {
                Width = InkDeleteSize,
                Height = InkDeleteSize,
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "×",
                    FontSize = 17,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }
        inkDeleteBadge.Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : ColorOf("Paper");
        inkDeleteBadge.BorderBrush = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : ColorOf("Ink");
        ((TextBlock)inkDeleteBadge.Child).Foreground = inkDeleteBadge.BorderBrush;
        Canvas.SetLeft(inkDeleteBadge, bounds.Left);
        Canvas.SetTop(inkDeleteBadge, bounds.Top);
        if (inkDeleteHover == null)
            overlay.Children.Add(inkDeleteBadge);
        inkDeleteHover = ink;
        inkDeleteBounds = bounds;
        preview.Cursor = Cursors.Hand;
    }

    void HideInkDelete()
    {
        if (inkDeleteHover == null)
            return;
        overlay.Children.Remove(inkDeleteBadge);
        inkDeleteHover = null;
        preview.Cursor = tool != BrushTool.None || Is("Points") && !mcp ? Cursors.Cross : Cursors.Arrow;
    }

    void CancelInkDelete()
    {
        // 保留按下的手势归属，取消后松手也不能落到画面坐标工具。
        inkDeletePressed = null;
        HideInkDelete();
    }

    bool HitInkDelete(Point at) => inkDeleteHover != null && inkDeleteBounds.Contains(at);
    bool ConsumesInkDeleteRelease(Point at) => inkDeleteGesture || drawingOn == null && HitInkDelete(at);

    bool PressInkDelete(Point at)
    {
        inkDeleteGesture = HitInkDelete(at);
        inkDeletePressed = inkDeleteGesture && CanDeleteInk ? inkDeleteHover : null;
        return inkDeleteGesture;
    }

    void ReleaseInkDelete(Point at)
    {
        var ink = HitInkDelete(at) && inkDeletePressed == inkDeleteHover ? inkDeletePressed : null;
        bool captured = inkDeleteGesture && preview.IsMouseCaptured;
        inkDeleteGesture = false;
        inkDeletePressed = null;
        if (captured)
            preview.ReleaseMouseCapture();
        HideInkDelete();
        if (ink != null)
            RemoveInk(ink);
    }

    MenuItem InkDeleteMenu()
    {
        var menu = new MenuItem { Header = "删除指定标注", IsEnabled = CanDeleteInk };
        if (!menu.IsEnabled)
            return menu;
        var img = displayed.View.image;
        for (int i = 0; i < strokes.Count; i++)
        {
            var ink = strokes[i];
            var name = InkToolName(ink.Tool);
            var location = $"横向 {ink.Points.Min(p => p.X) / img.PixelWidth:P0}，纵向 {ink.Points.Min(p => p.Y) / img.PixelHeight:P0}";
            var title = $"第 {i + 1} 笔 · {name} · {location}";
            if (ink.Tool == BrushTool.Note)
                title += " · " + ink.Caption.Replace('\n', ' ').Replace('\r', ' ');
            var option = new MenuItem { Header = new TextBlock { Text = title, MaxWidth = 440, TextTrimming = TextTrimming.CharacterEllipsis } };
            AutomationProperties.SetName(option, title);
            option.GotKeyboardFocus += (s, e) =>
            {
                if (!CanDeleteInk)
                    return;
                foreach (var target in inkDeleteTargets)
                    if (target.Stroke == ink)
                        ShowInkDelete(ink, target.Bounds);
            };
            option.LostKeyboardFocus += (s, e) => { if (inkDeleteHover == ink) HideInkDelete(); };
            option.Click += (s, e) => RemoveInk(ink);
            menu.Items.Add(option);
        }
        menu.SubmenuClosed += (s, e) => HideInkDelete();
        return menu;
    }

    static string InkToolName(BrushTool brush) => brush switch
    {
        BrushTool.Arrow => "箭头",
        BrushTool.Box => "矩形框",
        BrushTool.Pen => "画笔",
        BrushTool.Note => "便签",
        BrushTool.Pointer => "指针",
        _ => "标注"
    };

    void RemoveInk(Ink ink)
    {
        if (!CanDeleteInk)
            return;
        int index = strokes.IndexOf(ink);
        if (index < 0)
            return;
        ClearDrawing();
        strokes.RemoveAt(index);
        DrawMarker();
        Status($"已删除第 {index + 1} 笔{InkToolName(ink.Tool)}。");
    }
}
