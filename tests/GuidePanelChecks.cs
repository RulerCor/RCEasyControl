using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

internal static class GuidePanelChecks
{
    const string Locate = "查询按钮在哪";
    const string Follow = "改成帮我点它";
    const string DesktopPrefix = "RCEasyControl-RangeChecks-";
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.SequenceEqual(new[] { "--ink-geometry" }))
        {
            InkGeometry();
            Console.WriteLine("通过  纯内存删除热区定位及边界");
            return 0;
        }
        if (args.Length != 0 || !IsPrivateDesktop())
        {
            Console.Error.WriteLine("请用 PrivateRun 在隔离桌面运行。");
            return 2;
        }
        foreach (string key in new[] { "URL", "MODEL", "KEY", "RESPONSES" })
            Environment.SetEnvironmentVariable("RCEASYCONTROL_" + key, null, EnvironmentVariableTarget.Process);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Console.Error.WriteLine(e.Exception);
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            var cases = new (string Name, Func<Rig, Task> Run)[]
            {
                ("重名显式选择与无图面板引导", Duplicates),
                ("指代重新观察、操作复核和拒绝", ReferenceReview),
                ("切换目标后丢弃晚到结果", rig => LateRead(rig, r => r.Select(r.Second), "目标已切换")),
                ("撤销画面授权后丢弃晚到结果", rig => LateRead(rig, r => r.Picture = false, "已撤销画面授权")),
                ("会话撤销后丢弃晚到结果", rig => LateRead(rig, r => r.Panel.CheckScope.End(), "已取消")),
                ("会话撤销后丢弃晚到错误", rig => LateRead(rig, r => r.Panel.CheckScope.End(), "已取消", lateError:true)),
                ("停止后丢弃晚到结果", rig => LateRead(rig, r => r.Click("Stop"), "已停止")),
                ("选择确认和已排队的提示遇到停止或切换", LateChoice),
                ("画笔、箭头、框、指针、便签和撤销", Brush),
                ("预览悬停、单笔删除与坐标操作隔离", DeleteHover),
                ("键盘菜单、重叠笔迹、旧菜单与投影撤下", DeleteMenu),
                ("高清局部坐标及画面变化", Detail),
                ("实际图层的上屏、焦点丢失、移动与清理", Projection),
                ("控件引导投影及显示后的撤权", ControlProjection),
                ("投影读取中撤权及画面失配", ProjectionRace),
                ("并行面板的观察与选择隔离", ParallelPanels),
            };
            int passed = 0;
            foreach (var check in cases)
            {
                try
                {
                    using (var rig = new Rig())
                        await check.Run(rig);
                    Console.WriteLine("通过  " + check.Name);
                    passed++;
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("失败  " + check.Name + "\n" + error);
                }
            }
            Console.WriteLine("GuidePanelChecks {0}/{1}", passed, cases.Length);
            app.Shutdown(passed == cases.Length ? 0 : 1);
        }));
        return app.Run();
    }

    static async Task Duplicates(Rig rig)
    {
        int foregroundReads = 0;
        rig.Panel.CheckForeground = () => { foregroundReads++; return rig.First.Target.H; };
        var run = rig.Guide(Locate);
        var options = await Choices(rig);
        Require(options.Items.Count == 2 && !rig.Button("Accept").IsEnabled && rig.Panel.CheckBinding == null,
            "重名控件必须等待选择。");
        var entries = options.Items.Cast<ListBoxItem>().ToArray();
        var candidates = entries.Select(x => (LocalGuide.Candidate)x.Tag).ToArray();
        Require(candidates.Select(x => x.ControlId).Distinct().Count() == 2 &&
            candidates.Select(x => x.ScreenBounds).Distinct().Count() == 2 &&
            entries.All(x => ((TextBlock)x.Content).Text.Contains("查询")), "两项有独立编号和位置。");
        rig.Click("Decline");
        await Within(run, "关闭重名选择");
        Require(rig.Panel.CheckBinding == null && rig.Panel.CheckMarker == null, "取消选择后无绑定。");

        var chosen = await SelectDuplicate(rig);
        Require(rig.Status.Contains("面板控件列表") && rig.Panel.CheckSelectedId == chosen.ControlId &&
            rig.Panel.CheckMarker.id == chosen.ControlId && rig.Panel.CheckBinding?.Confirmed.ControlId == chosen.ControlId,
            "无图时选中面板里的确切一项。");
        await Within(rig.Guide("贴便签"), "无图便签回退");
        Require(rig.Status.Contains("面板控件列表") && !rig.Panel.CheckSheet &&
            !rig.Panel.CheckDrawing && rig.Panel.CheckFrame.View.image == null && VisibleLayers() == 0 &&
            foregroundReads == 0 && rig.First.Clicks == 0, "无图引导仅更新面板。");
    }

    static async Task ReferenceReview(Rig rig)
    {
        rig.Click("Companion");
        UseCompatibleRoute(rig);
        await Within(rig.Follow(), "无指代的操作");
        Require(rig.Status.Contains("请先选中") && !rig.Panel.CheckSheet && rig.First.Clicks == 0,
            "没有经选择的位置时拒绝指代操作。");

        await SelectDuplicate(rig, fromCompanion: true);
        rig.First.Lower.Content = "另一按钮";
        rig.First.Window.UpdateLayout();
        await Within(rig.Follow(), "按新观察拒绝旧指代");
        Require(rig.Status.Contains("原位置已变化") && !rig.Panel.CheckSheet && rig.First.Clicks == 0,
            "名称已改变的旧引用不能落在另一个同名按钮上。");
        rig.First.Lower.Content = "查询";
        rig.First.Window.UpdateLayout();
        rig.Panel.Get<RadioButton>("Automatic").IsChecked = true;
        var chosen = await SelectDuplicate(rig, fromCompanion: true);
        var decline = rig.Follow();
        await Review(rig, chosen.ControlId.Value);
        rig.Click("Decline");
        await Within(decline, "拒绝操作");
        Require(rig.First.Clicks == 0 && !rig.Panel.CheckSheet && rig.Panel.CheckScope == null, "拒绝后没有发送操作。");

        chosen = await SelectDuplicate(rig, fromCompanion: true);
        var stopped = rig.Follow();
        await Review(rig, chosen.ControlId.Value);
        rig.Click("Accept");
        rig.Click("Stop");
        await Within(stopped, "确认与停止同一调度回合");
        Require(rig.First.Clicks == 0 && rig.Panel.CheckBinding == null && rig.Status.Contains("已停止"),
            "确认回调尚未继续时，停止使其失效。");

        UseCompatibleRoute(rig);
        chosen = await SelectDuplicate(rig, fromCompanion: true);
        var accepted = rig.Follow();
        await Review(rig, chosen.ControlId.Value);
        rig.Click("Accept");
        await Within(accepted, "确认后的练习按钮操作");
        Require(rig.First.UpperClicks == 0 && rig.First.LowerClicks == 1 && rig.Second.Clicks == 0 &&
            rig.Status.Contains("重新读取窗口") && rig.Panel.CheckBinding == null,
            "仅在明确确认后调用本进程练习窗的所选控件，并重新读取。");
    }

    static void UseCompatibleRoute(Rig rig)
    {
        rig.Panel.Get<RadioButton>("Silent").IsChecked = true;
        rig.Panel.Get<CheckBox>("Strict").IsChecked = false;
    }

    static async Task Review(Rig rig, int id)
    {
        await Until(() => rig.Panel.CheckSheet, "操作复核出现", rig);
        Require(rig.SheetTitle.Contains("确认控件操作") && rig.Button("Accept").IsEnabled &&
            rig.Body.Children.OfType<TextBlock>().Any(x => x.Text.Contains("执行 #" + id + " ")) &&
            rig.First.Clicks == 0, "复核展示正确编号，操作尚未送达。");
    }

    static async Task<ListBox> Choices(Rig rig)
    {
        await Until(() => rig.Panel.CheckSheet, "等待重名选择", rig);
        Require(rig.SheetTitle == "选择要标记的位置", "应出现位置选择。");
        return rig.Body.Children.OfType<ListBox>().Single();
    }

    static async Task<LocalGuide.Candidate> SelectDuplicate(Rig rig, bool fromCompanion = false)
    {
        var run = fromCompanion ? rig.Panel.CheckFollow(Locate, true) : rig.Guide(Locate);
        var options = await Choices(rig);
        var chosen = options.Items.Cast<ListBoxItem>().OrderBy(x => ((LocalGuide.Candidate)x.Tag).ScreenBounds.Top).Last();
        options.SelectedItem = chosen;
        rig.Click("Accept");
        await Within(run, "接受位置选择");
        return (LocalGuide.Candidate)chosen.Tag;
    }

    static async Task LateRead(Rig rig, Action<Rig> cancel, string expected, bool lateError = false)
    {
        rig.Picture = true;
        var gate = rig.HoldNextRead();
        var run = rig.Guide(Locate);
        await Within(gate.Started.Task, "读取进入排队状态");
        var scope = rig.Panel.CheckScope;
        cancel(rig);
        if (lateError)
            gate.Release.TrySetException(new InvalidOperationException("过期读取错误"));
        else
            gate.Release.TrySetResult(true);
        await Within(run, "旧读取返回");
        Require(scope != null && !scope.Active && gate.Token.IsCancellationRequested &&
            rig.Status.Contains(expected) && rig.Panel.CheckFrame == null && rig.Panel.CheckBinding == null &&
            !rig.Panel.CheckLog.Contains("过期读取错误") && !rig.Panel.CheckSheet &&
            !rig.Panel.CheckDrawing && !rig.Panel.CheckBusy && VisibleLayers() == 0,
            "过期结果未更新面板或打开图层。当前状态为 " + rig.Status);
    }

    static async Task LateChoice(Rig rig)
    {
        var run = rig.Guide(Locate);
        var options = await Choices(rig);
        options.SelectedIndex = 1;
        rig.Click("Accept");
        rig.Click("Stop");
        await Within(run, "接受后紧接停止");
        Require(rig.Status.Contains("已停止") && rig.Panel.CheckBinding == null &&
            rig.Panel.CheckMarker == null && !rig.Panel.CheckSheet, "停止后已排队的选择没有落到界面。");

        var old = rig.Image(rig.First);
        rig.Picture = true;
        var callback = rig.Panel.CheckQueueGuide(old, "旧目标排队提示");
        rig.Select(rig.Second);
        rig.Select(rig.First);
        await Within(callback, "切换目标后运行已排队提示");
        Require(!await callback && rig.Panel.CheckFrame == null && !rig.Panel.CheckLog.Contains("旧目标排队提示") &&
            VisibleLayers() == 0, "切回原窗口也不会复活排队提示。");
    }

    static async Task Brush(Rig rig)
    {
        rig.ShowImage();
        var fit = rig.Panel.CheckFit;
        rig.Panel.CheckStart("Pen");
        Require(!rig.Panel.CheckBegin(new Point(fit.Right, fit.Top + fit.Height / 2)), "拒绝图像右边界。");
        Require(rig.Layer.Children.Count == 0, "越界未留下预览标记。");

        await rig.Stroke("Pen", new Point(50, 70), new Point(85, 90), new Point(112, 77));
        var pen = rig.Layer.Children.OfType<Polyline>().Single();
        Require(pen.Points.Count == 3 && Near(pen.Points[1], rig.Panel.CheckCanvasPoint(85, 90)), "自由笔保留中间点及像素中心。");
        await rig.Stroke("Arrow", new Point(90, 100), new Point(131, 119));
        await rig.Stroke("Box", new Point(158, 115), new Point(122, 85));
        await rig.Stroke("Pointer", new Point(94, 140));
        Require(rig.Panel.CheckMarks == 4 && rig.Layer.Children.OfType<Polygon>().Count() == 1 &&
            rig.Layer.Children.OfType<Rectangle>().Count() == 1 && rig.Layer.Children.OfType<Ellipse>().Count() == 1,
            "箭头三角、反向矩形和单点指针在面板呈现。");

        var note = rig.Stroke("Note", new Point(rig.Panel.CheckFrame.View.image.PixelWidth - 1, 130));
        Require(rig.Panel.CheckSheet && !rig.Button("Accept").IsEnabled, "空白便签等待确认。");
        var editor = rig.Body.Children.OfType<TextBox>().Single();
        Require(editor.MaxLength == 36, "便签输入上限为 36 个字符。");
        editor.Text = "  查看此处  ";
        rig.Click("Accept");
        await Within(note, "提交便签");
        var label = rig.Layer.Children.OfType<TextBlock>().Single();
        Require(label.Text == "查看此处" && Canvas.GetLeft(label) + label.DesiredSize.Width <= fit.Right + 0.1 &&
            rig.Panel.CheckMarks == 5, "便签裁齐并贴在预览内。");

        var stale = rig.Stroke("Note", new Point(65, 78));
        rig.Body.Children.OfType<TextBox>().Single().Text = "待丢弃";
        rig.Click("Accept");
        rig.Panel.Stop("已停止练习");
        await Within(stale, "停止后的便签");
        Require(rig.Panel.CheckMarks == 5 && rig.Layer.Children.OfType<TextBlock>().Single().Text == "查看此处",
            "停止前排队的便签未追加。");
        await Within(rig.Guide("撤回上一笔"), "撤回");
        Require(rig.Panel.CheckMarks == 4 && !rig.Layer.Children.OfType<TextBlock>().Any(), "只撤回最新便签。");
        await Within(rig.Guide("清除所有标记"), "清除标记");
        Require(rig.Panel.CheckMarks == 0 && rig.Layer.Children.Count == 0 && VisibleLayers() == 0, "清空所有预览笔迹。");
    }

    static void InkGeometry()
    {
        var fit = new Rect(80, 40, 200, 140);
        Require(PanelUI.CheckInkDeleteHitBox(new Rect(120, 90, 1, 1), fit) == new Rect(108, 78, 24, 24), "按钮围住左上角。");
        Require(PanelUI.CheckInkDeleteHitBox(new Rect(76, 33, 24, 24), fit) == new Rect(80, 40, 24, 24), "超出画面的左上角收回到画面内。");
        Require(PanelUI.CheckInkDeleteHitBox(new Rect(276, 176, 1, 1), fit) == new Rect(256, 156, 24, 24), "右下边缘的按钮仍可完整命中。");
        Require(PanelUI.CheckInkDeleteHitBox(new Rect(8, 8, 1, 1), new Rect(0, 0, 23, 70)).IsEmpty, "极窄画面使用工具菜单。");
    }

    static Point Center(Rect r) => new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);

    static async Task DeleteHover(Rig rig)
    {
        rig.ShowImage();
        await rig.Stroke("Pen", new Point(85, 90), new Point(50, 70), new Point(100, 100));
        await rig.Stroke("Box", new Point(184, 140), new Point(145, 104));
        await rig.Stroke("Pointer", new Point(235, 148));
        var panel = rig.Panel;
        panel.Get<CheckBox>("Points").IsChecked = true;
        panel.CheckFrame.PointGrant = true;
        var hotspot = Center(panel.CheckInkDeleteBoxes[1]);
        var outside = new Point(panel.CheckFit.Right - 4, panel.CheckFit.Top + 4);
        Require(Near(Center(panel.CheckInkDeleteBoxes[0]), panel.CheckCanvasPoint(50, 70) - new Vector(1.5, 1.5)), "画笔使用全笔路径的左上角。");
        Require(Near(hotspot, panel.CheckCanvasPoint(145, 104)), "反向矩形使用显示边界的左上角。");
        Require(!panel.CheckPressInkDelete(hotspot), "未显示 × 时，不能在隐形热区删除。");
        panel.CheckHoverInkDelete(hotspot);
        var badge = rig.Layer.Children.OfType<Border>().Single();
        Require(!rig.Layer.IsHitTestVisible && !badge.IsHitTestVisible, "× 的显示层仍是纯绘制层。");
        Require(panel.CheckInkDeleteActivation(hotspot) == 3 && panel.CheckInkDeleteActivation(outside) == 0,
            "仅点击 × 返回 MA_NOACTIVATE，其他位置沿用面板激活方式。");
        Require(panel.CheckConsumesInkDeleteRelease(hotspot) && panel.CheckMarks == 3, "无按下事件的松手被接管且不删除。");
        Require(panel.CheckPressInkDelete(hotspot) && panel.CheckConsumesInkDeleteRelease(outside), "从 × 拖开仍接管整个手势。");
        panel.CheckReleaseInkDelete(outside);
        Require(panel.CheckMarks == 3, "拖到按钮之外松手取消删除。");

        panel.CheckHoverInkDelete(hotspot);
        Require(panel.CheckPressInkDelete(hotspot), "悬停后可按下中间标注的删除入口。");
        panel.CheckReleaseInkDelete(hotspot);
        Require(panel.CheckMarks == 2 && rig.Layer.Children.OfType<Polyline>().Count() == 1 &&
            rig.Layer.Children.OfType<Ellipse>().Count() == 1 && !rig.Layer.Children.OfType<Rectangle>().Any(), "只删除中间的矩形框。");
        Require(panel.Get<TextBox>("Input").Text.Length == 0 && rig.First.Clicks == 0, "没有生成像素指令或触发目标按钮。");

        hotspot = Center(panel.CheckInkDeleteBoxes[0]);
        panel.CheckHoverInkDelete(hotspot);
        Require(panel.CheckPressInkDelete(hotspot), "新手势可以选中剩余笔迹。");
        rig.ShowImage();
        await rig.Stroke("Pointer", new Point(50, 70));
        Require(panel.CheckConsumesInkDeleteRelease(hotspot), "替换画面后旧手势的松手仍被接管。");
        panel.CheckReleaseInkDelete(hotspot);
        Require(panel.CheckMarks == 1, "旧手势不能删除新画面上的笔迹。");
    }

    static async Task DeleteMenu(Rig rig)
    {
        rig.ShowImage();
        var panel = rig.Panel;
        await rig.Stroke("Pointer", new Point(130, 125));
        await rig.Stroke("Pointer", new Point(130, 125));
        await rig.Stroke("Arrow", new Point(140, 145), new Point(196, 164));
        var hotspot = Center(panel.CheckInkDeleteBoxes[0]);
        panel.CheckHoverInkDelete(hotspot);
        Require(panel.CheckInkDeleteHoverIndex == 1, "相同热区选择后绘制的一笔。");
        var menu = panel.CheckInkDeleteMenu();
        var first = (MenuItem)menu.Items[0];
        var label = AutomationProperties.GetName(first);
        Require(menu.IsEnabled && menu.Items.Count == 3 && label.Contains("第 1 笔") && label.Contains("指针") &&
            label.Contains("横向") && AutomationProperties.GetHelpText(rig.Button("Actions")).Contains("方向键"), "菜单用序号、类型和位置区分笔迹。");
        rig.First.Activate();
        await Within(panel.CheckProject(), "在目标上显示三笔标注");
        Require(VisibleLayers() > 0 && GetActiveWindow() == rig.First.Target.H, "投影显示且目标保持激活。");
        first.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, first));
        Require(panel.CheckMarks == 2 && VisibleLayers() == 0 && GetActiveWindow() == rig.First.Target.H && rig.First.Clicks == 0,
            "菜单删除单笔并撤下旧投影，保持目标激活。");
        first.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, first));
        Require(panel.CheckMarks == 2, "旧菜单项不能误删重新编号的笔迹。");
        await Within(rig.Guide("撤回上一笔"), "删除之后撤回");
        Require(panel.CheckMarks == 1 && rig.Layer.Children.OfType<Ellipse>().Count() == 1, "撤回仍删除剩余的最后一笔。");
        await Within(rig.Guide("清除所有标记"), "删除之后清空");
        panel.CheckHoverInkDelete(hotspot);
        Require(panel.CheckMarks == 0 && !panel.CheckInkDeleteMenu().IsEnabled && rig.Layer.Children.Count == 0, "清空后隐藏删除入口。");
    }

    static async Task Detail(Rig rig)
    {
        rig.Scale = 2;
        rig.ShowImage();
        await rig.Stroke("Pointer", new Point(84, 78));
        // 用未预选工具的相同入口模拟 Shift 拖动，反向拖动含首尾像素。
        await Within(rig.Stroke("None", new Point(91, 88), new Point(40, 52)), "合成图高清局部");
        Require(rig.LastSelection == new Int32Rect(40, 52, 52, 37) && rig.DetailReads == 1, "框选包含两个端点。");
        var frame = rig.Panel.CheckFrame;
        var expected = Session.RegionOf(rig.FullForDetail, new Int32Rect(40, 52, 52, 37));
        Require(expected.Width >= 104 && expected.Height >= 74 && frame.View.crop == expected &&
            frame.View.image.PixelWidth == expected.Width && frame.View.image.PixelHeight == expected.Height &&
            rig.Status.Contains("Ctrl + R") && rig.Panel.CheckMarks == 0, "局部使用源像素，清除完整画面上的旧笔迹。");
        Require(Pixel(frame.View.image, 0, 0) == Rig.Pattern(expected.X, expected.Y), "高清局部首像素来自合成源图对应位置。");
        rig.Panel.CheckStart("Pen");
        Require(!rig.Panel.CheckBegin(new Point(10, 10)) && rig.Status.Contains("完整窗口"), "局部不可作为画笔的完整投影画面。");

        rig.ShowImage();
        rig.ChangedPixels = true;
        await Within(rig.Stroke("Detail", new Point(35, 45), new Point(85, 89)), "变化区域拒绝旧选区");
        Require(rig.DetailReads == 1 && rig.Panel.CheckFrame.View.crop == Int32Rect.Empty &&
            rig.Panel.CheckFrame.Difference?.Changed == true && rig.Layer.Children.OfType<Rectangle>().Count() == 1 &&
            rig.Status.Contains("重新框选"), "变化后更新全图并标记变化区域。");
    }

    static async Task Projection(Rig rig)
    {
        rig.ShowImage();
        await rig.Stroke("Box", new Point(90, 94), new Point(147, 142));
        await rig.Stroke("Arrow", new Point(110, 154), new Point(178, 121));
        rig.Second.Activate();
        var show = rig.Panel.CheckProject();
        Require(rig.Status.Contains("切回目标窗口") && VisibleLayers() == 0, "未激活目标时只保留预览。");
        rig.First.Activate();
        await Within(show, "在真实 WPF 窗口上显示图层");
        Require(rig.Status.Contains("显示 2 处标记") && VisibleLayers() > 0 && rig.Panel.CheckMarks == 2, "实际创建并显示 WPF 投影图层。");
        Require(GetActiveWindow() == rig.First.Target.H && rig.First.Clicks == 0, "投影不会激活其他窗或触发目标按钮。");
        rig.Second.Activate();
        await Until(() => VisibleLayers() == 0 && !rig.Panel.CheckDrawing, "失焦清理图层", rig);
        Require(rig.Panel.CheckMarks == 2, "失焦后面板笔迹仍在。");
        rig.First.Activate();
        await Within(rig.Panel.CheckProject(), "再次投影");
        Require(VisibleLayers() > 0, "显式重投影成功。");
        rig.First.Window.Left += 18;
        await Until(() => VisibleLayers() == 0 && !rig.Panel.CheckDrawing && !rig.Panel.CheckDrawingTimer &&
            !rig.Panel.CheckPolling, "移动练习窗后释放图层和面板轮询", rig);

        rig.ShowImage();
        await rig.Stroke("Pointer", new Point(120, 125));
        await Within(rig.Panel.CheckProject(), "移动后的新观察");
        Require(VisibleLayers() > 0, "新观察投影存在。");
        rig.Select(rig.Second);
        Require(VisibleLayers() == 0 && rig.Panel.CheckMarks == 0 && rig.Panel.CheckFrame == null,
            "换目标同步撤下图层及旧预览。");

        rig.Select(rig.First);
        rig.ShowImage();
        await rig.Stroke("Pointer", new Point(130, 115));
        await Within(rig.Panel.CheckProject(), "停止前投影");
        Require(VisibleLayers() > 0, "视觉层在停止前存在。");
        rig.Panel.Stop("已停止练习");
        Require(VisibleLayers() == 0 && !rig.Panel.CheckDrawing && !rig.Panel.CheckDrawingTimer, "停止立即收回图层和计时器。");
    }

    static async Task ProjectionRace(Rig rig)
    {
        rig.ShowImage();
        rig.First.Activate();
        await rig.Stroke("Pointer", new Point(100, 108));
        var gate = rig.HoldNextRead();
        var run = rig.Panel.CheckProject();
        await Within(gate.Started.Task, "投影已开始核对新画面");
        rig.Picture = false;
        gate.Release.TrySetResult(true);
        await Within(run, "撤权后的投影核对返回");
        Require(rig.Status.Contains("已撤销画面授权") && rig.Panel.CheckFrame == null &&
            VisibleLayers() == 0 && !rig.Panel.CheckDrawing && !rig.Panel.CheckDrawingTimer, "晚到帧不会通过撤权边界。");

        rig.ShowImage();
        await rig.Stroke("Pointer", new Point(100, 108));
        rig.ChangedPixels = true;
        await Within(rig.Panel.CheckProject(), "新旧画面不一致");
        Require(rig.Status.Contains("画面内容或焦点已变化") && rig.Panel.CheckMarks == 1 &&
            VisibleLayers() == 0 && !rig.Panel.CheckDrawing, "画面变化拒绝投影，并保留面板笔迹。");
    }

    static async Task ControlProjection(Rig rig)
    {
        rig.Picture = true;
        rig.First.Activate();
        var chosen = await SelectDuplicate(rig);
        Require(rig.Panel.CheckMarker?.id == chosen.ControlId && rig.Layer.Children.OfType<Rectangle>().Count() == 1 &&
            rig.Status.Contains("已在目标窗口标出位置") && VisibleLayers() > 0 && rig.First.Clicks == 0,
            "真实 WPF 控件经 UI 自动化复核后显示指引。状态为 " + rig.Status);
        rig.Picture = false;
        Require(rig.Status.Contains("已撤销画面授权") && rig.Panel.CheckFrame == null && rig.Panel.CheckBinding == null &&
            VisibleLayers() == 0 && !rig.Panel.CheckDrawing && !rig.Panel.CheckDrawingTimer,
            "撤权立即清除指引、画面和引用。");
    }

    static async Task ParallelPanels(Rig left)
    {
        using var right = new Rig();
        var leftGate = left.HoldNextRead();
        var rightGate = right.HoldNextRead();
        var leftRun = left.Guide(Locate);
        var rightRun = right.Guide(Locate);
        await Within(Task.WhenAll(leftGate.Started.Task, rightGate.Started.Task), "两个面板分别等待自己的读取");
        left.Click("Stop");
        rightGate.Release.TrySetResult(true);
        var options = await Choices(right);
        options.SelectedIndex = 1;
        right.Click("Accept");
        await Within(rightRun, "并行面板完成选择");
        leftGate.Release.TrySetResult(true);
        await Within(leftRun, "已停止面板的结果晚到");
        Require(left.Status.Contains("已停止") && left.Panel.CheckFrame == null && left.Panel.CheckBinding == null &&
            right.Status.Contains("面板控件列表") && right.Panel.CheckBinding != null &&
            right.Panel.CheckFrame.View.target == right.First.Target && VisibleLayers() == 0,
            "停止一个面板不会清掉另一个面板的有效选择，晚到结果也不会串窗。");
    }

    static void Require(bool pass, string message)
    {
        if (!pass)
            throw new InvalidOperationException(message);
    }

    static bool Near(Point a, Point b) => (a - b).Length < 0.02;

    static async Task Within(Task work, string description)
    {
        if (await Task.WhenAny(work, Task.Delay(Deadline)) != work)
            throw new TimeoutException(description);
        await work;
    }

    static async Task Until(Func<bool> ready, string description, Rig rig)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.Elapsed > Deadline)
                throw new TimeoutException(description + "。状态为 " + rig.Status);
            await Task.Delay(15);
        }
    }

    static byte Pixel(BitmapSource image, int x, int y)
    {
        var data = new byte[4];
        image.CopyPixels(new Int32Rect(x, y, 1, 1), data, 4, 0);
        return data[0];
    }

    static bool IsPrivateDesktop()
    {
        var name = new StringBuilder(128);
        return GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
            name.ToString().StartsWith(DesktopPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(DesktopPrefix.Length), "N", out _);
    }

    static int VisibleLayers()
    {
        int count = 0;
        EnumThreadWindows(GetCurrentThreadId(), (h, _) =>
        {
            if (Native.IsWindowVisible(h) && HwndSource.FromHwnd(h)?.RootVisual is DrawingVisual)
                count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    sealed class ReadGate
    {
        internal readonly TaskCompletionSource<bool> Started = NewSignal(), Release = NewSignal();
        internal CancellationToken Token;
        static TaskCompletionSource<bool> NewSignal() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Practice First = new Practice("引导练习甲", 45), Second = new Practice("引导练习乙", 600);
        internal readonly PanelUI Panel;
        readonly List<ReadGate> gates = new List<ReadGate>();
        readonly string storeDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "guide-fixture-" + Guid.NewGuid().ToString("N"));
        ReadGate nextRead;
        internal int Scale = 1, DetailReads;
        internal bool ChangedPixels;
        internal Int32Rect LastSelection;
        internal Frame FullForDetail;

        internal Rig()
        {
            Panel = new PanelUI(false, new LocalStore(storeDirectory), deferEnumeration: true,
                windows: () => new List<Target> { First.Target, Second.Target });
            Panel.CheckWire(Read, ReadDetail, GetActiveWindow);
            Panel.W.ShowActivated = Panel.W.ShowInTaskbar = false;
            Panel.W.WindowStartupLocation = WindowStartupLocation.Manual;
            Panel.W.Left = -12000;
            Panel.W.Top = -12000;
            Panel.W.Show();
            Panel.Get<ComboBox>("Picker").ItemsSource = new[] { First.Target, Second.Target };
            Select(First);
        }

        internal bool Picture
        {
            get => Panel.Get<CheckBox>("Picture").IsChecked == true;
            set => Panel.Get<CheckBox>("Picture").IsChecked = value;
        }
        internal string Status => Panel.Get<TextBlock>("State").Text;
        internal string SheetTitle => Panel.Get<TextBlock>("SheetTitle").Text;
        internal StackPanel Body => Panel.Get<StackPanel>("SheetBody");
        internal Canvas Layer => Panel.Get<Canvas>("Overlay");
        internal Button Button(string name) => Panel.Get<Button>(name);
        internal void Click(string name)
        {
            var button = Button(name);
            Require(button.IsEnabled, "按钮应可用 " + name);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent, button));
        }

        internal void Select(Practice target) => Panel.Get<ComboBox>("Picker").SelectedItem = target.Target;
        internal Task Guide(string text)
        {
            Panel.Get<RadioButton>("Guide").IsChecked = true;
            return Panel.Local(false, false, text);
        }
        internal Task Follow() => Panel.CheckFollow(GuidePanelChecks.Follow);

        internal ReadGate HoldNextRead()
        {
            nextRead = new ReadGate();
            gates.Add(nextRead);
            return nextRead;
        }

        async Task<Frame> Read(Session scope, bool picture, bool ocr, CancellationToken token, bool point)
        {
            Require(!ocr && !point, "合成画面仅用于观察。");
            var gate = nextRead;
            nextRead = null;
            var observation = await scope.Read(false, false, token, false);
            if (picture)
            {
                Require(scope.Picture, "测试只向画面已授权的会话提供合成图片。");
                Image(scope.Target == First.Target ? First : Second, observation);
            }
            if (gate != null)
            {
                // 刻意延迟完成通知，模拟图像或控件结果排队时权限变化。
                gate.Token = token;
                gate.Started.TrySetResult(true);
                await gate.Release.Task;
            }
            return observation;
        }

        Task<Frame> ReadDetail(Session scope, Frame expected, Int32Rect selection, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Require(scope.Picture && scope.Match(expected.View.token) == expected, "局部读取需匹配当前会话观察。");
            DetailReads++;
            LastSelection = selection;
            FullForDetail = expected;
            var crop = Session.RegionOf(expected, selection);
            var raw = Bitmap(expected.View.sourceWidth, expected.View.sourceHeight, 1, false);
            var image = new CroppedBitmap(raw, crop);
            image.Freeze();
            return Task.FromResult(new Frame
            {
                Bounds = expected.Bounds,
                View = new View
                {
                    target = scope.Target,
                    image = image,
                    crop = crop,
                    sourceWidth = raw.PixelWidth,
                    sourceHeight = raw.PixelHeight
                }
            });
        }

        internal Frame Image(Practice practice, Frame frame = null)
        {
            var bounds = practice.Bounds;
            int width = (int)bounds.Width, height = (int)bounds.Height;
            frame = frame ?? new Frame { View = new View { target = practice.Target } };
            frame.Bounds = bounds;
            frame.View.sourceWidth = width;
            frame.View.sourceHeight = height;
            frame.View.image = Bitmap(width / Scale, height / Scale, Scale, ChangedPixels);
            return frame;
        }

        internal void ShowImage()
        {
            Picture = true;
            Panel.CheckPresent(Image(First));
            Panel.W.UpdateLayout();
            Require(!Panel.CheckFit.IsEmpty, "练习面板已完成预览布局。");
        }

        internal async Task Stroke(string brush, params Point[] pixels)
        {
            if (brush != "None")
                Panel.CheckStart(brush);
            Point at(Point p) => Panel.CheckCanvasPoint(p.X, p.Y);
            Require(Panel.CheckBegin(at(pixels[0])), "在预览内开始画笔 " + brush);
            foreach (var pixel in pixels.Skip(1).Take(pixels.Length - 2))
                Panel.CheckMove(at(pixel));
            await Panel.CheckFinish(at(pixels.Last()));
        }

        internal static byte Pattern(int x, int y) => (byte)((x * 7 + y * 11) % 170);
        static BitmapSource Bitmap(int width, int height, int scale, bool changed)
        {
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int offset = (y * width + x) * 4;
                    byte color = changed && x >= 50 && x < 65 && y >= 58 && y < 72 ? (byte)255 : Pattern(x * scale, y * scale);
                    pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = color;
                    pixels[offset + 3] = 255;
                }
            var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            image.Freeze();
            return image;
        }

        public void Dispose()
        {
            foreach (var gate in gates)
                gate.Release.TrySetResult(true);
            Panel.W.Close();
            Second.Dispose();
            First.Dispose();
            Require(!Directory.Exists(storeDirectory) && VisibleLayers() == 0, "练习结束后无设置或残留投影。");
        }
    }

    sealed class Practice : IDisposable
    {
        internal readonly Window Window;
        internal readonly Target Target;
        internal readonly Button Upper, Lower;
        internal int UpperClicks, LowerClicks;
        internal int Clicks => UpperClicks + LowerClicks;

        internal Practice(string title, double left)
        {
            var content = new Canvas { Background = Brushes.LightGray };
            Upper = AddButton(content, "上方查询", 50, () => UpperClicks++);
            Lower = AddButton(content, "下方查询", 130, () => LowerClicks++);
            Window = new Window
            {
                Title = title,
                Content = content,
                Width = 470,
                Height = 330,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = left,
                Top = 50,
                ShowActivated = false,
                ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize
            };
            Window.Show();
            Window.UpdateLayout();
            int process = Process.GetCurrentProcess().Id;
            Target = new Target { H = new WindowInteropHelper(Window).Handle, Title = title, Pid = process, Start = Native.Start(process) };
        }

        static Button AddButton(Canvas root, string automationId, double top, Action count)
        {
            var button = new Button { Content = "查询", Width = 100, Height = 34 };
            AutomationProperties.SetAutomationId(button, automationId);
            Canvas.SetLeft(button, 35);
            Canvas.SetTop(button, top);
            button.Click += (_, __) => count();
            root.Children.Add(button);
            return button;
        }

        internal Rect Bounds
        {
            get
            {
                Require(DwmGetWindowAttribute(Target.H, 9, out Box b, 16) == 0 && b.Right > b.Left && b.Bottom > b.Top, "练习窗有合法的可见边界。");
                return new Rect(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top);
            }
        }

        internal void Activate()
        {
            SetActiveWindow(Target.H);
            Require(GetActiveWindow() == Target.H, "激活隔离桌面上的练习窗。");
        }
        public void Dispose() => Window.Close();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        internal int Left, Top, Right, Bottom;
    }
    delegate bool Visit(IntPtr hwnd, IntPtr state);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
    [DllImport("user32")] static extern bool EnumThreadWindows(uint id, Visit visit, IntPtr state);
    [DllImport("user32")] static extern IntPtr GetActiveWindow();
    [DllImport("user32")] static extern IntPtr SetActiveWindow(IntPtr hwnd);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Box value, int length);
}

sealed partial class PanelUI
{
    Func<Session, bool, bool, CancellationToken, bool, Task<Frame>> panelFixtureRead;
    Func<Session, Frame, Int32Rect, CancellationToken, Task<Frame>> panelFixtureDetail;

    partial void SupplyGuideFrame(Session scope, bool picture, bool ocr, CancellationToken token, bool points, ref Task<Frame> result)
        => result = panelFixtureRead?.Invoke(scope, picture, ocr, token, points);
    partial void SupplyGuideDetail(Session scope, Frame expected, Int32Rect region, CancellationToken token, ref Task<Frame> result)
        => result = panelFixtureDetail?.Invoke(scope, expected, region, token);

    internal void CheckWire(Func<Session, bool, bool, CancellationToken, bool, Task<Frame>> read,
        Func<Session, Frame, Int32Rect, CancellationToken, Task<Frame>> detail, Func<IntPtr> foreground)
    {
        panelFixtureRead = read;
        panelFixtureDetail = detail;
        guideForeground = foreground;
        prefs.ReadStages = false;
        prefs.ReduceMotion = true;
        VoiceFactory = () => throw new InvalidOperationException("测试禁止访问话筒。");
        FlowFactory = () => throw new InvalidOperationException("测试禁止访问话筒。");
    }

    internal Func<IntPtr> CheckForeground
    {
        set => guideForeground = value;
    }
    internal Session CheckScope => task;
    internal LocalGuide.Binding CheckBinding => RecentGuide;
    internal Item CheckMarker => marker;
    internal int? CheckSelectedId => (list.SelectedItem as Row)?.Control?.id;
    internal Frame CheckFrame => displayed;
    internal bool CheckSheet => InSheet;
    internal bool CheckBusy => working;
    internal bool CheckDrawing => drawing != null;
    internal bool CheckDrawingTimer => drawCheck.IsEnabled;
    internal bool CheckPolling => poll.IsEnabled;
    internal string CheckLog => log.Text;
    internal int CheckMarks => strokes.Count;
    internal static Rect CheckInkDeleteHitBox(Rect mark, Rect fit) => InkDeleteHitBox(mark, fit);
    internal Rect[] CheckInkDeleteBoxes => inkDeleteTargets.Select(x => x.Bounds).ToArray();
    internal int CheckInkDeleteHoverIndex => strokes.IndexOf(inkDeleteHover);
    internal void CheckHoverInkDelete(Point at) => HoverInkDelete(at);
    internal bool CheckPressInkDelete(Point at) => PressInkDelete(at);
    internal int CheckInkDeleteActivation(Point at) => InkDeleteActivation(at);
    internal bool CheckConsumesInkDeleteRelease(Point at) => ConsumesInkDeleteRelease(at);
    internal void CheckReleaseInkDelete(Point at) => ReleaseInkDelete(at);
    internal MenuItem CheckInkDeleteMenu() => InkDeleteMenu();
    internal Rect CheckFit => Fit(overlay, displayed.View.image);
    internal Point CheckCanvasPoint(double x, double y)
    {
        var fit = CheckFit;
        var image = displayed.View.image;
        return new Point(fit.X + (x + 0.5) * fit.Width / image.PixelWidth, fit.Y + (y + 0.5) * fit.Height / image.PixelHeight);
    }
    internal void CheckPresent(Frame f) => Present(f);
    internal void CheckStart(string name) => StartTool((BrushTool)Enum.Parse(typeof(BrushTool), name));
    internal bool CheckBegin(Point at) => BeginRegion(at);
    internal void CheckMove(Point at)
    {
        if (GetPixel(at, out var pixel))
            ExtendPath(pixel);
    }
    internal Task CheckFinish(Point at) => FinishRegion(at);
    internal Task CheckProject() => ProjectInk();
    internal Task CheckFollow(string text, bool guide = false)
    {
        phrase.Text = text;
        return SubmitTalk(guide);
    }
    internal async Task<bool> CheckQueueGuide(Frame f, string caption)
    {
        bool shown = false;
        await ReadTool(f.View.target, "正在准备排队提示", async (_, id, token) =>
        {
            await W.Dispatcher.InvokeAsync(() => ShowGuide(id, f, null, null, caption, token), DispatcherPriority.ApplicationIdle).Task.Unwrap();
            shown = true;
        });
        return shown;
    }
}
