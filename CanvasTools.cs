using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;

sealed partial class PanelUI
{
    enum BrushTool
    {
        None, Detail, Watch, Box, Arrow, Pen, Note, Pointer
    }
    sealed class Ink
    {
        public BrushTool Tool;
        public Point[] Points;
        public string Caption;
    }
    readonly List<Ink> strokes = new List<Ink>();
    readonly List<Point> path = new List<Point>();
    BrushTool tool;
    Frame drawingOn;
    object canvasNote;
    [StructLayout(LayoutKind.Sequential)]
    struct Origin
    {
        public int x, y;
    }
    [DllImport("user32.dll", EntryPoint = "ClientToScreen")] static extern bool ClientOrigin(IntPtr hwnd, ref Origin p);
    bool CanvasReady => !working && !mcp && !InSheet && !selecting && voiceCancel == null && flow == null && liveCancel == null;
    bool FullPicture => displayed?.View.image != null && Is("Picture") && displayed.View.crop == Int32Rect.Empty &&
        picker.SelectedItem == displayed.View.target && displayed.View.token != null;
    ResourceDictionary canvasMenuTheme;

    static ResourceDictionary LoadCanvasMenuTheme() => (ResourceDictionary)XamlReader.Parse("""
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Style x:Key="CanvasMenuFrame" TargetType="Border">
            <Setter Property="Background" Value="{DynamicResource Surface}"/>
            <Setter Property="BorderBrush" Value="{DynamicResource Line}"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="CornerRadius" Value="10"/>
            <Setter Property="Padding" Value="5"/>
          </Style>
          <Style TargetType="ContextMenu">
            <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="ContextMenu">
                  <Border Style="{StaticResource CanvasMenuFrame}">
                    <ScrollViewer Focusable="False" VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
                      <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle"/>
                    </ScrollViewer>
                  </Border>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
          <Style TargetType="MenuItem">
            <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
            <Setter Property="Padding" Value="7,6,9,6"/>
            <Setter Property="MinHeight" Value="34"/>
            <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="MenuItem">
                  <Grid>
                    <Border x:Name="Row" Padding="{TemplateBinding Padding}" Background="Transparent"
                            BorderBrush="Transparent" BorderThickness="1" CornerRadius="7">
                      <Grid>
                        <Grid.ColumnDefinitions>
                          <ColumnDefinition Width="24"/>
                          <ColumnDefinition Width="*"/>
                          <ColumnDefinition Width="16"/>
                        </Grid.ColumnDefinitions>
                        <Path x:Name="Check" Data="M 0,5 L 4,9 L 12,1" Stroke="{DynamicResource Signal}" StrokeThickness="2"
                              VerticalAlignment="Center" Visibility="Collapsed"/>
                        <Path x:Name="Unavailable" Data="M 1,3 L 9,3" Stroke="{DynamicResource Secondary}" StrokeThickness="2"
                              VerticalAlignment="Center" Visibility="Collapsed"/>
                        <ContentPresenter Grid.Column="1" ContentSource="Header" RecognizesAccessKey="True" VerticalAlignment="Center"/>
                        <Path x:Name="Arrow" Grid.Column="2" Data="M 3,0 L 8,5 L 3,10" Stroke="{TemplateBinding Foreground}"
                              StrokeThickness="1.6" HorizontalAlignment="Right" VerticalAlignment="Center" Visibility="Collapsed"/>
                      </Grid>
                    </Border>
                    <Border x:Name="KeyFocus" IsHitTestVisible="False" BorderThickness="2"
                            BorderBrush="{DynamicResource Focus}" Visibility="Collapsed"/>
                    <Popup x:Name="PART_Popup" AllowsTransparency="True" Placement="Right" Focusable="False"
                           IsOpen="{TemplateBinding IsSubmenuOpen}" PlacementTarget="{Binding ElementName=Row}">
                      <Border Style="{StaticResource CanvasMenuFrame}">
                        <ScrollViewer Focusable="False" VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
                          <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle"/>
                        </ScrollViewer>
                      </Border>
                    </Popup>
                  </Grid>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsChecked" Value="True">
                      <Setter TargetName="Check" Property="Visibility" Value="Visible"/>
                    </Trigger>
                    <Trigger Property="Role" Value="SubmenuHeader">
                      <Setter TargetName="Arrow" Property="Visibility" Value="Visible"/>
                    </Trigger>
                    <Trigger Property="IsHighlighted" Value="True">
                      <Setter TargetName="Row" Property="Background" Value="{DynamicResource Tint}"/>
                      <Setter TargetName="Row" Property="BorderBrush" Value="{DynamicResource Signal}"/>
                    </Trigger>
                    <Trigger Property="IsKeyboardFocused" Value="True">
                      <Setter TargetName="KeyFocus" Property="Visibility" Value="Visible"/>
                    </Trigger>
                    <Trigger Property="IsEnabled" Value="False">
                      <Setter Property="Foreground" Value="{DynamicResource Secondary}"/>
                      <Setter TargetName="Check" Property="Visibility" Value="Collapsed"/>
                      <Setter TargetName="Unavailable" Property="Visibility" Value="Visible"/>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
          <Style TargetType="Separator">
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="Separator">
                  <Border Height="1" Margin="9,5" Background="{DynamicResource Line}"/>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
        </ResourceDictionary>
        """);

    ContextMenu CanvasMenu(FrameworkElement anchor, PlacementMode placement)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = anchor, Placement = placement, FontSize = 16, FontFamily = W.FontFamily,
            MaxHeight = Math.Max(1, SystemParameters.WorkArea.Height - 16),
            UseLayoutRounding = true
        };
        // Popup visuals live outside of the window's visual tree.
        menu.Resources.MergedDictionaries.Add(W.Resources);
        menu.Resources.MergedDictionaries.Add(canvasMenuTheme ??= LoadCanvasMenuTheme());
        return menu;
    }

    void SurfaceTools()
    {
        if (!CanvasReady)
            return;
        var menu = CanvasMenu(B("Actions"), preview.IsMouseOver ? PlacementMode.MousePoint : PlacementMode.Bottom);
        void Add(string title, Action action, bool enabled = true)
        {
            var opt = new MenuItem { Header = title, IsEnabled = enabled };
            opt.Click += (s, e) => { if (CanvasReady) action(); };
            menu.Items.Add(opt);
        }
        void Pick(string name, BrushTool brush) => Add(name, () => StartTool(brush), FullPicture);
        Add("在窗口中指示所选控件", () => _ = GuideSelected(), marker != null && displayed != null && displayed.View.crop == Int32Rect.Empty);
        Pick("框选高清局部    Shift + 拖动", BrushTool.Detail);
        Add("重新读取完整窗口", () => _ = Local(true, false), picker.SelectedItem != null);
        Add("等待窗口变化    10 秒", () => _ = WaitOrDetail(displayed, null, true), FullPicture);
        Pick("框选等待变化区域", BrushTool.Watch);
        menu.Items.Add(VisualPointerOption());
        menu.Items.Add(new Separator());
        Pick("指针", BrushTool.Pointer);
        Pick("箭头", BrushTool.Arrow);
        Pick("矩形框", BrushTool.Box);
        Pick("画笔", BrushTool.Pen);
        Pick("便签", BrushTool.Note);
        Add("在目标窗口显示标注", () => _ = ProjectInk(), strokes.Count > 0 && FullPicture);
        Add("撤回上一笔", UndoCanvas, strokes.Count > 0 || drawing != null);
        menu.Items.Add(InkDeleteMenu());
        Add("清除所有标记", ClearMarks);
        menu.Items.Add(new Separator());
        Add("朗读选中文字", () => _ = SpeakSelection());
        Add("停止朗读", () => _ = speaker.StopAsync());
        menu.IsOpen = true;
    }
    void StartTool(BrushTool next)
    {
        if (!FullPicture || !CanvasReady)
        {
            Status("请带画面重新读取完整窗口。", true);
            return;
        }
        EndRegion();
        tool = next;
        preview.Cursor = Cursors.Cross;
        Status(next == BrushTool.Note || next == BrushTool.Pointer ? "在画面中单击选点。Esc 退出。" : "在画面中拖动。Esc 退出。");
    }
    void InstallCanvasTools()
    {
        InstallDrawingGuard();
        InstallInkDelete();
        preview.MouseRightButtonUp += (s, e) => { if (CanvasReady) { e.Handled = true; SurfaceTools(); } };
        preview.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (PressInkDelete(e.GetPosition(overlay)))
            {
                e.Handled = true;
                preview.CaptureMouse();
                return;
            }
            if (tool == BrushTool.None && Keyboard.Modifiers != ModifierKeys.Shift)
                return;
            e.Handled = true;
            if (BeginRegion(e.GetPosition(overlay)) && !preview.CaptureMouse())
                EndRegion();
        };
        preview.PreviewMouseMove += (s, e) =>
        {
            if (drawingOn == null)
                HoverInkDelete(e.GetPosition(overlay));
            if (drawingOn == null || !preview.IsMouseCaptured)
                return;
            if (e.LeftButton != MouseButtonState.Pressed || !CanvasReady || drawingOn != displayed)
            {
                EndRegion();
                return;
            }
            if (GetPixel(e.GetPosition(overlay), out var px))
                ExtendPath(px);
        };
        preview.LostMouseCapture += (s, e) =>
        {
            inkDeletePressed = null;
            if (drawingOn != null)
                EndRegion();
        };
        preview.PreviewMouseLeftButtonUp += async (s, e) =>
        {
            var at = e.GetPosition(overlay);
            if (ConsumesInkDeleteRelease(at))
            {
                e.Handled = true;
                ReleaseInkDelete(at);
                return;
            }
            if (tool == BrushTool.None && drawingOn == null && Keyboard.Modifiers != ModifierKeys.Shift)
                return;
            e.Handled = true;
            await FinishRegion(at);
        };
    }
    bool BeginRegion(Point position)
    {
        if (!CanvasReady || !FullPicture)
        {
            EndRegion();
            Status("请重新读取完整窗口画面。", true);
            return false;
        }
        if (tool == BrushTool.None)
            StartTool(BrushTool.Detail);
        if (!GetPixel(position, out var px))
        {
            EndRegion();
            return false;
        }
        path.Clear();
        path.Add(px);
        drawingOn = displayed;
        return true;
    }
    async Task FinishRegion(Point position)
    {
        var f = drawingOn;
        if (f == null || !CanvasReady || f != displayed || !GetPixel(position, out var px))
        {
            EndRegion();
            return;
        }
        ExtendPath(px);
        var ink = new Ink { Tool = tool, Points = path.ToArray() };
        EndRegion();
        if (ink.Points.Length < 2 && ink.Tool != BrushTool.Pointer && ink.Tool != BrushTool.Note)
        {
            Status("请在画面中拖出一块区域。", true);
            return;
        }
        var b = new Rect(ink.Points[0], ink.Points.Last());
        if (ink.Tool == BrushTool.Detail || ink.Tool == BrushTool.Watch)
        {
            var box = new Int32Rect((int)b.X, (int)b.Y, (int)b.Width + 1, (int)b.Height + 1);
            if (box.Width < 2 || box.Height < 2)
            {
                Status("请框选一个较大的区域。", true);
                return;
            }
            await WaitOrDetail(f, box, ink.Tool == BrushTool.Watch);
            return;
        }
        if (ink.Tool == BrushTool.Box && (b.Width < 2 || b.Height < 2))
        {
            Status("请框选一个较大的区域。", true);
            return;
        }
        if (ink.Tool == BrushTool.Note)
        {
            var note = canvasNote = new object();
            try
            {
                ink.Caption = await GetNote(CancellationToken.None);
                if (canvasNote != note)
                    return;
            }
            catch (OperationCanceledException) { return; }
            finally { if (canvasNote == note) canvasNote = null; }
        }
        if (f != displayed || !FullPicture || !CanvasReady)
            return;
        if (strokes.Count >= 48)
        {
            Status("最多添加 48 个标记。请先撤回或清除。", true);
            return;
        }
        strokes.Add(ink);
        DrawMarker();
        Status("已标在预览中。可点左上角的 ×，或用「工具 → 删除指定标注」删除。");
    }
    void EndRegion()
    {
        CancelInkDelete();
        if (canvasNote != null)
        {
            canvasNote = null;
            Dismiss();
        }
        bool repaint = drawingOn != null;
        drawingOn = null;
        path.Clear();
        tool = BrushTool.None;
        if (preview.IsMouseCaptured)
            preview.ReleaseMouseCapture();
        preview.Cursor = Is("Points") && !mcp ? Cursors.Cross : Cursors.Arrow;
        if (repaint)
            DrawMarker();
    }
    bool GetPixel(Point at, out Point pixel)
    {
        pixel = default;
        if (displayed?.View.image == null)
            return false;
        var img = displayed.View.image;
        var b = Fit(overlay, img);
        if (b.IsEmpty || !b.Contains(at) || at.X >= b.Right || at.Y >= b.Bottom)
            return false;
        pixel = new Point(Math.Floor((at.X - b.X) * img.PixelWidth / b.Width), Math.Floor((at.Y - b.Y) * img.PixelHeight / b.Height));
        return pixel.X < img.PixelWidth && pixel.Y < img.PixelHeight;
    }
    void ExtendPath(Point px)
    {
        if (path.Count == 0 || path.Last() == px)
            return;
        if (tool == BrushTool.Pen && path.Count >= 512)
        {
            for (int i = 510; i > 0; i -= 2)
                path.RemoveAt(i);
        }
        else if (tool != BrushTool.Pen && path.Count > 1)
            path.RemoveAt(1);
        if (tool != BrushTool.Note && tool != BrushTool.Pointer && (tool == BrushTool.Pen || path[0] != px))
            path.Add(px);
        DrawMarker();
    }
    void UndoCanvas()
    {
        if (strokes.Count == 0)
        {
            ClearMarks();
            return;
        }
        ClearDrawing();
        strokes.RemoveAt(strokes.Count - 1);
        DrawMarker();
        Status("已撤回上一笔。");
    }
    void DrawInk()
    {
        CancelInkDelete();
        inkDeleteTargets.Clear();
        var img = displayed?.View.image;
        if (img == null)
            return;
        var fit = Fit(overlay, img);
        if (fit.IsEmpty)
            return;
        if (displayed.Difference?.Changed == true && marker == null && word == null && point == null)
        {
            var change = displayed.Difference.Bounds;
            Paint(new Ink { Tool = BrushTool.Box, Points = new[] { new Point(change.X, change.Y), new Point(change.X + change.Width - 1, change.Y + change.Height - 1) } }, "Success");
        }
        foreach (var ink in strokes)
            TrackInkDelete(ink, Paint(ink), fit);
        if (drawingOn != null && path.Count > 0)
            Paint(new Ink { Tool = tool, Points = path.ToArray() });
        Rect Paint(Ink ink, string color = "Signal")
        {
            var pts = ink.Points.Select(p => new Point(fit.X + (p.X + .5) * fit.Width / img.PixelWidth, fit.Y + (p.Y + .5) * fit.Height / img.PixelHeight)).ToArray();
            Point a = pts[0], b = pts.Last();
            void Place(UIElement el, double x, double y)
            {
                Canvas.SetLeft(el, x);
                Canvas.SetTop(el, y);
                overlay.Children.Add(el);
            }
            if (ink.Tool == BrushTool.Note && ink.Caption != null)
            {
                var label = new TextBlock
                {
                    Text = ink.Caption,
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Padding = new Thickness(12, 6, 10, 6), MaxWidth = fit.Width
                };
                switch (prefs.CaptionTone)
                {
                    case 1:
                        label.Background = Brushes.White;
                        label.Foreground = Brushes.Black;
                        break;
                    case 2:
                        label.Background = Brushes.Black;
                        label.Foreground = Brushes.Yellow;
                        break;
                    case 3:
                        label.Background = Brushes.MidnightBlue;
                        label.Foreground = Brushes.White;
                        break;
                    default:
                        label.SetResourceReference(TextBlock.BackgroundProperty, "Paper");
                        label.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                        break;
                }
                label.Measure(new Size(fit.Width, fit.Height));
                var bounds = new Rect(new Point(Math.Max(fit.Left, Math.Min(a.X, fit.Right - label.DesiredSize.Width)),
                    Math.Max(fit.Top, Math.Min(a.Y, fit.Bottom - label.DesiredSize.Height))), label.DesiredSize);
                Place(label, bounds.X, bounds.Y);
                return bounds;
            }
            if (pts.Length < 2 || ink.Tool == BrushTool.Pointer)
            {
                var pointer = new Ellipse { Width = 24, Height = 24, StrokeThickness = 3 };
                MarkStroke(pointer, color);
                Place(pointer, a.X - 12, a.Y - 12);
                return new Rect(a.X - 12, a.Y - 12, 24, 24);
            }
            if (ink.Tool == BrushTool.Arrow || ink.Tool == BrushTool.Pen)
            {
                var line = new Polyline { Points = new PointCollection(pts), StrokeThickness = 3, StrokeLineJoin = PenLineJoin.Round };
                MarkStroke(line, color);
                overlay.Children.Add(line);
                var bounds = new Rect(a, b);
                foreach (var p in pts)
                    bounds.Union(p);
                if (ink.Tool == BrushTool.Arrow && (b - a).Length > 0)
                {
                    var v = b - a;
                    v.Normalize();
                    var n = new Vector(-v.Y, v.X);
                    var left = b - v * 15 + n * 6;
                    var right = b - v * 15 - n * 6;
                    var arrow = new Polygon { Points = new PointCollection { b, left, right } };
                    MarkStroke(arrow, color, filled: true);
                    overlay.Children.Add(arrow);
                    bounds.Union(left);
                    bounds.Union(right);
                }
                bounds.Inflate(line.StrokeThickness / 2, line.StrokeThickness / 2);
                return bounds;
            }
            var box = new Rect(a, b);
            box.Width = Math.Max(3, box.Width);
            box.Height = Math.Max(3, box.Height);
            var outline = new Rectangle { Width = box.Width, Height = box.Height, StrokeThickness = 2.5 };
            MarkStroke(outline, color);
            Place(outline, box.Left, box.Top);
            return box;
        }
    }
    async Task GuideSelected()
    {
        var item = marker;
        if (item == null || displayed?.View.crop != Int32Rect.Empty)
            return;
        await TryLocalGuide(picker.SelectedItem as Target, "标记 #" + item.id);
    }
    static void SameArea(Frame old, Frame now)
    {
        Desktop.Require(old?.View.image != null && now?.View.image != null && old.View.target == now.View.target &&
            old.View.token != null && old.View.crop == Int32Rect.Empty && now.View.crop == Int32Rect.Empty &&
            old.Bounds == now.Bounds && old.Bounds.Width > 0 && old.Bounds.Height > 0 &&
            old.View.sourceWidth == now.View.sourceWidth && old.View.sourceHeight == now.View.sourceHeight &&
            old.View.image.PixelWidth == now.View.image.PixelWidth && old.View.image.PixelHeight == now.View.image.PixelHeight &&
            old.View.created <= now.View.created && DateTime.UtcNow - old.View.created < TimeSpan.FromMinutes(2),
            "窗口位置、大小、授权或画面已变化，请重新读取后再框选。");
    }
    partial void SupplyGuideDetail(Session scope, Frame expected, Int32Rect region, CancellationToken token,
        ref Task<Frame> result);
    Task<Frame> ReadGuideDetail(Session scope, Frame expected, Int32Rect region, CancellationToken token)
    {
        Task<Frame> result = null;
        SupplyGuideDetail(scope, expected, region, token, ref result);
        return result ?? scope.Detail(expected, region, scope.Ocr, token, readOriginalForOcr: scope.Ocr);
    }
    async Task WaitOrDetail(Frame old, Int32Rect? region, bool wait)
    {
        if (old == null || old != displayed || !FullPicture)
            return;
        await ReadTool(old.View.target, wait ? "正在等待画面变化" : "正在读取局部细节", async (scope, id, ct) =>
        {
            var fresh = await ReadGuideFrame(scope, true, false, ct, old.PointGrant);
            ct.ThrowIfCancellationRequested();
            SameArea(old, fresh);
            var delta = await Task.Run(() => VisualDelta.Compare(old.View.image, fresh.View.image, region, cancel: ct), ct);
            ct.ThrowIfCancellationRequested();
            if (delta.Changed)
            {
                fresh.Difference = delta;
                Present(fresh);
                Status(wait ? "已检测到变化并更新画面。" : "选区已经变化，请在新画面上重新框选。", !wait);
                return;
            }
            var f = wait ? await scope.WaitChange(fresh, region, 10000, ct) : await ReadGuideDetail(scope, fresh, region.Value, ct);
            ct.ThrowIfCancellationRequested();
            Present(f);
            Status(wait ? "已标出变化区域。" : "高清局部    " + f.View.image.PixelWidth + " × " + f.View.image.PixelHeight + "    按 Ctrl + R 返回完整窗口。");
        });
    }
    async Task DecorateControl(Session scope, long id, CancellationToken ct, Frame f, Item item, LocalGuide.Binding binding, string text)
    {
        var projection = await WaitForTarget(id, scope.Target, ct);
        if (projection == null)
        {
            Status("已保留面板预览。");
            return;
        }
        var next = await ReadGuideFrame(scope, scope.Picture, false, ct);
        ct.ThrowIfCancellationRequested();
        var bound = LocalGuide.Revalidate(LocalGuide.Capture(next, guideContext), binding, DateTime.UtcNow);
        Desktop.Require(bound != null && bound.ControlId == item.id && f.Bounds == next.Bounds && drawing == projection, "目标位置已改变，请重新标记。");
        var origin = new Origin();
        Desktop.Require(ClientOrigin(scope.Target.H, ref origin), "无法确定客户区位置。");
        var b = bound.ScreenBounds;
        b.Offset(-origin.x, -origin.y);
        Desktop.Require(projection.TryGetClientSize(out var size), "目标无法显示标记。");
        b.Intersect(new Rect(new Point(), size));
        Desktop.Require(!b.IsEmpty && b.Width > 2 && b.Height > 2, "目标位置不可见。");
        b.Inflate(-1, -1);
        Desktop.Require(text != null ? projection.AddNote(b.TopLeft, text) : projection.AddBox(b), "标记位置被遮挡或已改变。");
        Status("标注已显示，切换窗口后清除。");
    }
    async Task ProjectInk()
    {
        var old = displayed;
        if (!CanvasReady || !FullPicture || strokes.Count == 0)
            return;
        var marks = strokes.ToArray();
        await ReadTool(old.View.target, "正在核对标注", async (scope, id, ct) =>
        {
            var projection = await WaitForTarget(id, scope.Target, ct);
            if (projection == null)
            {
                Status("已保留面板标注。");
                return;
            }
            var f = await ReadGuideFrame(scope, true, false, ct, old.PointGrant);
            ct.ThrowIfCancellationRequested();
            SameArea(old, f);
            var b = f.Bounds;
            Desktop.Require(b.Width == f.View.sourceWidth && b.Height == f.View.sourceHeight, "无法确认像素比例，已保留面板标注。");
            var delta = await Task.Run(() => VisualDelta.Compare(old.View.image, f.View.image, cancel: ct), ct);
            ct.ThrowIfCancellationRequested();
            Desktop.Require(!delta.Changed && drawing == projection && guideForeground() == scope.Target.H, "画面内容或焦点已变化，请刷新后再标注。");
            var origin = new Origin();
            Desktop.Require(ClientOrigin(scope.Target.H, ref origin), "无法确定客户区位置。");
            Point Map(Point p) => new Point(b.X + Math.Floor((p.X + .5) * b.Width / f.View.image.PixelWidth) - origin.x,
                b.Y + Math.Floor((p.Y + .5) * b.Height / f.View.image.PixelHeight) - origin.y);
            foreach (var ink in marks)
            {
                ct.ThrowIfCancellationRequested();
                var q = ink.Points.Select(Map).ToArray();
                var ok = ink.Tool switch
                {
                    BrushTool.Arrow => projection.AddArrow(q[0], q.Last()),
                    BrushTool.Box => projection.AddBox(new Rect(q[0], q.Last())),
                    BrushTool.Pen => projection.AddStroke(q),
                    BrushTool.Note => projection.AddNote(q[0], ink.Caption),
                    BrushTool.Pointer => projection.AddPointer(q[0]),
                    _ => false
                };
                Desktop.Require(ok, "有标记落在标题栏、边框或遮挡区域，已撤下标注。");
            }
            Status("已在目标窗口显示 " + marks.Length + " 处标记。切换窗口会自动清除。");
        });
    }
}
