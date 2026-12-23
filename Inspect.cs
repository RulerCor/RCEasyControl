using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Shapes;
using System.Windows.Input;
using System.Linq;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

sealed partial class PanelUI
{
    static readonly DependencyProperty DirectIndicatorProperty =
        DependencyProperty.RegisterAttached("InspectDirectIndicator", typeof(Brush), typeof(PanelUI));
    static readonly DependencyProperty AccessibleIndicatorProperty =
        DependencyProperty.RegisterAttached("InspectAccessibleIndicator", typeof(Brush), typeof(PanelUI));

    sealed class Row : DependencyObject
    {
        internal static readonly DependencyProperty IndicatorProperty =
            DependencyProperty.Register(nameof(Indicator), typeof(Brush), typeof(Row));
        public Item Control;
        public OcrLine Line;
        public string Label;
        public Visibility Meta => Control == null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility Actionable => string.IsNullOrEmpty(Control?.op) && Control?.expansion == null ? Visibility.Collapsed : Visibility.Visible;
        public string Caption => Control == null ? Label : string.IsNullOrEmpty(Control.name) ? "未命名控件" :
            Control.name + Control.ValueLabel + (Control.expansion.HasValue ? " · " + Control.ExpansionLabel : "");
        public string Number => Control == null ? "" : "#" + Control.id;
        public string Verb => Control?.op == "set" ? "填写" : Control?.op == "select" ? "选择" : Control?.op == "toggle" ? "切换" : Control?.op == "press" ? "点击" : Control?.op == "range" ? "调节" : Control?.op == "scroll" ? "滚动" : Control?.expansion == System.Windows.Automation.ExpandCollapseState.Expanded ? "收起" : Control?.expansion != null ? "展开" : "文本";
        public string Route => Control?.direct == true ? "后台" : "辅助功能";
        public Brush Indicator => (Brush)GetValue(IndicatorProperty);
        public string Details => Label;
        public override string ToString() => Label;
    }
    Item marker;
    PointAction point;
    OcrLine word;
    bool itemsMode => R("ItemsTab").IsChecked == true;
    bool ocrMode => R("OcrTab").IsChecked == true;
    bool motion => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast && !prefs.ReduceMotion;
    void ResetSurface()
    {
        RevokeSpeechChoice();
        EndRegion();
        strokes.Clear();
        displayed = null;
        preview.Source = null;
        overlay.Children.Clear();
        marker = null;
        point = null;
        word = null;
        Visible("Stage", true);
        Visible("Display", false);
        Visible("Empty", true);
        Visible("Details", false);
        Get<Grid>("Inspector").RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        Get<RowDefinition>("LowerRow").Height = new GridLength(0);
        list.ItemsSource = null;
        filter.Clear();
        log.Clear();
        R("ItemsTab").IsChecked = true;
        if (mcp)
        {
            T("EmptyTitle").Text = UiText.Text("只共享你选中的窗口");
            T("EmptyBody").Text = UiText.Text("客户端请求访问。授权前不会采集画面或读取目标控件。");
        }
        T("Detail").Text = UiText.Text("双击 Esc 停止");
        if (ConsumerMode) SetDetails(false);
    }
    void ShowDetails(bool image)
    {
        if (ConsumerMode && (!working || inspectRequested && !runningModel) || mcp && W.ActualWidth >= 844) SetDetails(true);
        Visible("Empty", false);
        Visible("Display", image);
        Visible("Stage", image);
        Visible("Details", true);
        var grid = Get<Grid>("Inspector");
        grid.RowDefinitions[0].Height = image ? new GridLength(1.24, GridUnitType.Star) : new GridLength(0);
        grid.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
    }
    void Present(Frame f)
    {
        if (displayed == f)
            return;
        RevokeSpeechChoice();
        EndRegion();
        strokes.Clear();
        bool first = displayed == null;
        displayed = f;
        preview.Source = f.View.image;
        marker = null;
        point = null;
        word = null;
        ShowDetails(f.View.image != null);
        T("Detail").Text = compact ? UiText.Text("双击 Esc 停止") :
            f.View.crop != Int32Rect.Empty ? UiText.Text("局部画面   ·   Ctrl + R 返回完整窗口") :
            f.View.token == null && f.View.image != null ? UiText.Format("实时预览   ·   帧间隔 {0} ms     双击 Esc 停止", f.Elapsed) :
            UiText.Format("{0} 项可后台操作   ·   {1} ms     双击 Esc 停止", f.View.items.Count(i => i.direct), f.Elapsed);
        R("ItemsTab").Content = UiText.Format("控件  {0}", f.View.items.Count);
        R("OcrTab").Content = f.Text.Length > 0 ? UiText.Format("识别文字  {0}", f.Text.Length) : UiText.Text("识别文字");
        R("OcrTab").IsEnabled = f.Text.Length > 0;
        if (ocrMode && f.Text.Length == 0)
            R("ItemsTab").IsChecked = true;
        if (f.View.truncated)
            Note("窗口列表过长，只显示部分控件。");
        if (first && f.View.items.Count == 0 && f.Text.Length == 0)
        {
            Note("未找到标准控件。可以打开画面和文字识别再试。");
            R("LogTab").IsChecked = true;
        }
        if (first && f.View.items.Count == 0 && f.Text.Length > 0)
            R("OcrTab").IsChecked = true;
        Browse();
        DrawMarker();
        if (first && motion)
            Get<DockPanel>("Details").BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.45, 1, TimeSpan.FromMilliseconds(150)));
        if (f.Changed.Length > 0)
            Note("界面变化   " + string.Join("    ", f.Changed.Take(3)));
        if (f.FocusChanged)
            Status("目标应用已切到前台。", true);
    }
    void Browse()
    {
        var trace = R("LogTab").IsChecked == true;
        Visible("Log", trace);
        Visible("Browse", !trace);
        Visible("AddAction", !trace && !mcp);
        Visible("CopyText", !itemsMode);
        if (!trace)
            Populate();
        if (trace)
            log.ScrollToEnd();
    }
    void Populate()
    {
        if (displayed == null)
        {
            list.ItemsSource = null;
            return;
        }
        string search = filter.Text.Trim();
        list.SetResourceReference(DirectIndicatorProperty, "Signal");
        list.SetResourceReference(AccessibleIndicatorProperty, "Success");
        var rows = ocrMode
            ? displayed.Text.Select(x => new Row { Line = x, Label = x.text })
            : displayed.View.items.Select(x =>
            {
                var row = new Row
                {
                    Control = x,
                    Label = x.ToString() +
                        (x.expansion.HasValue ? (x.op == "" ? " · " : " · 展开/收起 · ") + x.ExpansionLabel : "") +
                        (x.op == "" && !x.expansion.HasValue ? "" : x.direct ? "    ·  后台" : "    ·  辅助功能")
                };
                BindingOperations.SetBinding(row, Row.IndicatorProperty, new Binding
                {
                    Source = list,
                    Path = new PropertyPath("(0)", x.direct ? DirectIndicatorProperty : AccessibleIndicatorProperty),
                    Mode = BindingMode.OneWay
                });
                return row;
            });
        list.ItemsSource = rows.Where(x => search.Length == 0 || x.Label.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        B("AddAction").IsEnabled = false;
        if (search.Length == 0)
            filter.ToolTip = UiText.Text("按名称或 #编号筛选");
    }
    void SelectRow()
    {
        var row = list.SelectedItem as Row;
        B("AddAction").IsEnabled = !working && voiceCancel == null && row != null;
        if (row == null)
            return;
        marker = row.Control;
        word = row.Line;
        point = null;
        DrawMarker();
        if (row.Actionable == Visibility.Visible && !row.Control.direct && Is("Strict"))
            Status("当前控件需要辅助功能，后台模式将暂停。");
    }
    void Insert()
    {
        if (working || mcp || voiceCancel != null || InSheet || displayed == null)
            return;
        var row = list.SelectedItem as Row;
        if (row == null)
            return;
        if (ConsumerMode)
        {
            string label = row.Line?.text ?? row.Control?.name;
            if (string.IsNullOrWhiteSpace(label))
                Status("没有可引用的名称，请直接描述这个位置。", true);
            else Append("「" + label + "」");
            return;
        }
        if (row.Line != null)
        {
            Append("核对 " + row.Line.text);
            return;
        }
        Item item = row.Control;
        if (item == null)
            return;
        if (!item.expansion.HasValue)
        {
            InsertControl(item, item.op);
            return;
        }
        var snapshot = displayed;
        var menu = CanvasMenu(B("AddAction"), PlacementMode.Bottom);
        void Option(string caption, string action)
        {
            var option = new MenuItem { Header = caption, IsEnabled = !Step.IsExpansion(action) || !snapshot.View.truncated };
            option.Click += (_, __) =>
            {
                if (displayed == snapshot && !working && !mcp && voiceCancel == null && !InSheet)
                    InsertControl(item, action);
            };
            menu.Items.Add(option);
        }
        if (!string.IsNullOrEmpty(item.op))
            Option(row.Verb, item.op);
        Option("展开", "expand");
        Option("收起", "collapse");
        menu.IsOpen = true;
    }
    void InsertControl(Item item, string action)
    {
        if (Step.IsExpansion(action))
        {
            string name = item.ExpansionName;
            string selector = !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(new[] { '「', '」', '\n', '\r' }) < 0 &&
                displayed.View.items.Count(x => x.Supports(action) && string.Equals(x.ExpansionName, name, StringComparison.OrdinalIgnoreCase)) == 1
                ? "「" + name + "」" : "#" + item.id;
            Append((action == "expand" ? "展开 " : "收起 ") + selector);
            return;
        }
        string key = "#" + item.id;
        if (item.op == "select")
            key = Desktop.SelectionKey(displayed.View, item);
        else if (!string.IsNullOrWhiteSpace(item.name) && item.name.IndexOfAny(new[] { '「', '」', '\n', '\r' }) < 0 && !item.name.StartsWith("#") && !item.name.StartsWith("@"))
        {
            var label = item.name.Split(new[] { " [" }, StringSplitOptions.None)[0];
            if (label.Trim().Length > 0 && displayed.View.items.Count(x => x.op == item.op && x.name.Split(new[] { " [" }, StringSplitOptions.None)[0].Equals(label, StringComparison.OrdinalIgnoreCase)) == 1)
                key = "「" + label + "」";
        }
        if (item.Numeric)
        {
            Append((item.op == "range" ? "调节 " : "滚动到 ") + key + " ");
            Status("请填入目标数值，允许范围 " + item.minimum + " 至 " + item.maximum + "。");
            return;
        }
        Append(item.op == "set" ? "在 " + key + " 输入 " : item.op == "" ? "核对 " + item.name :
            (item.op == "toggle" ? "切换 " : item.op == "select" ? "选择 " : "按下 ") + key);
    }
    void Append(string line)
    {
        if (voiceCancel != null || input.IsReadOnly)
            return;
        R(ConsumerMode ? "Model" : "Local").IsChecked = true;
        if (input.Text.Length + line.Length + 2 > input.MaxLength)
        {
            Status("任务内容过长，请先缩短再引用。", true);
            return;
        }
        if (input.Text.Length > 0 && !input.Text.EndsWith("\n"))
            input.AppendText(Environment.NewLine);
        input.AppendText(line.Replace('\r', ' ').Replace('\n', ' '));
        input.CaretIndex = input.Text.Length;
        input.ScrollToEnd();
        input.Focus();
        Status("已加入任务，尚未执行。");
    }
    void CopyResult()
    {
        if (displayed == null && log.Text.Length == 0)
            return;
        try
        {
            string text = ocrMode && displayed != null ? string.Join(Environment.NewLine, list.Items.Cast<Row>().Select(x => x.Label)) : log.Text;
            if (!string.IsNullOrWhiteSpace(text))
            {
                Clipboard.SetText(text);
                Status("已复制到剪贴板。");
            }
        }
        catch { Status("剪贴板忙，请重试。", true); }
    }
    void PickPoint(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || tool != BrushTool.None || Keyboard.Modifiers == ModifierKeys.Shift || working || mcp || voiceCancel != null || InSheet || !Is("Points") || displayed?.View.image == null)
            return;
        if (!displayed.PointGrant)
        {
            Status("此画面尚未通过坐标校验。请启用画面操作并重新读取。", true);
            return;
        }
        var p = e.GetPosition(overlay);
        var r = Fit(overlay, displayed.View.image);
        if (r.IsEmpty || !r.Contains(p) || p.X >= r.Right || p.Y >= r.Bottom)
            return;
        point = new PointAction { op = "click", x = (int)((p.X - r.X) / r.Width * displayed.View.image.PixelWidth), y = (int)((p.Y - r.Y) / r.Height * displayed.View.image.PixelHeight) };
        marker = null;
        word = null;
        DrawMarker();
        Append(ConsumerMode ? "请查看画面中横向 " + point.x + "、纵向 " + point.y + " 像素附近的内容" : "点击 @" + point.x + "," + point.y);
    }
    void Mark(Frame f, Item item, PointAction action)
    {
        if (displayed != f)
            Present(f);
        marker = item;
        point = action;
        word = null;
        DrawMarker();
    }
    static Rect Fit(Canvas canvas, BitmapSource img)
    {
        if (canvas.ActualWidth < 1 || canvas.ActualHeight < 1)
            return Rect.Empty;
        double scale = Math.Min(canvas.ActualWidth / img.PixelWidth, canvas.ActualHeight / img.PixelHeight);
        double w = img.PixelWidth * scale, h = img.PixelHeight * scale;
        return new Rect((canvas.ActualWidth - w) / 2, (canvas.ActualHeight - h) / 2, w, h);
    }
    void DrawMarker()
    {
        DrawOn(overlay, displayed, marker, point, word);
        DrawInk();
    }
    void DrawOn(Canvas canvas, Frame f, Item item, PointAction action, OcrLine ocr,
        bool review = false, bool animatePointer = false)
    {
        canvas.Children.Clear();
        if (f?.View.image == null)
            return;
        var img = f.View.image;
        var rect = Fit(canvas, img);
        if (rect.IsEmpty)
            return;
        double scale = rect.Width / img.PixelWidth;
        if (action != null)
        {
            double x = rect.X + action.x * scale, y = rect.Y + action.y * scale;
            if (action.op == "drag")
            {
                var line = new Line { X1 = x, Y1 = y, X2 = rect.X + action.endX * scale, Y2 = rect.Y + action.endY * scale, StrokeThickness = 3 };
                MarkStroke(line);
                canvas.Children.Add(line);
                var end = new Ellipse { Width = 16, Height = 16, StrokeThickness = 2 };
                end.SetResourceReference(Shape.FillProperty, "Signal");
                end.SetResourceReference(Shape.StrokeProperty, "Paper");
                Canvas.SetLeft(end, line.X2 - 8);
                Canvas.SetTop(end, line.Y2 - 8);
                canvas.Children.Add(end);
            }
            var ring = new Ellipse { Width = 26, Height = 26, StrokeThickness = 3 };
            MarkStroke(ring);
            Canvas.SetLeft(ring, x - 13);
            Canvas.SetTop(ring, y - 13);
            canvas.Children.Add(ring);
            var centre = new Ellipse { Width = 7, Height = 7, StrokeThickness = 1.5 };
            centre.SetResourceReference(Shape.FillProperty, "Paper");
            centre.SetResourceReference(Shape.StrokeProperty, "Ink");
            Canvas.SetLeft(centre, x - 3.5);
            Canvas.SetTop(centre, y - 3.5);
            canvas.Children.Add(centre);
            if (showVisualPointer)
                VisualPointer.Add(canvas, rect, img, action, review, animatePointer && motion);
            return;
        }
        var b = ocr == null ? f.PixelRect(item) : new Rect(ocr.x, ocr.y, ocr.width, ocr.height);
        if (b.IsEmpty)
            return;
        var outline = new Rectangle { Width = Math.Max(10, b.Width * scale + 6), Height = Math.Max(10, b.Height * scale + 6), StrokeThickness = 2.5 };
        MarkStroke(outline);
        Canvas.SetLeft(outline, rect.X + b.Left * scale - 3);
        Canvas.SetTop(outline, rect.Y + b.Top * scale - 3);
        canvas.Children.Add(outline);
        if (motion)
            outline.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.45, 1, TimeSpan.FromMilliseconds(100)));
    }

    static void MarkStroke(Shape shape, string resource = "Signal", bool filled = false)
    {
        shape.SetResourceReference(filled ? Shape.FillProperty : Shape.StrokeProperty, resource);
        // A tight outline lets the selected mark color survive light, dark and matching source pixels.
        shape.SetResourceReference(FrameworkElement.TagProperty, "Paper");
        var edge = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 3, Opacity = 1 };
        BindingOperations.SetBinding(edge, DropShadowEffect.ColorProperty, new Binding("Tag.Color") { Source = shape });
        shape.Effect = edge;
    }
}
