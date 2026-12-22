using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Drawing.Color;
using Forms = System.Windows.Forms;

// Use PrivateRun.exe, or explicitly opt in to pixels-input on the input desktop.
// The fixture pipe only carries readiness and post-action audit data.
static class ReactionBench
{
    const string CaptureMode = "RCEASYCONTROL_CAPTURE";
    const string TargetTitle = "后台响应测试";
    const int Width = 376, Height = 138, StampBits = 10;
    const int StampX = 16, StampY = 20, StampPitch = 11;
    const int NoActivateToolWindow = 0x08000080;
    const int Topmost = 0x00000008;
    const string Header = "round,phase,pair,order,mode,frame_route,read_attempts,approvals,expected,selected,received,bm_clicks,clicks,correct,readback_ok,qpc_hz,paint_qpc,identified_qpc,receipt_qpc,click_qpc,readback_qpc,identify_ms,receipt_ms,click_ms,readback_ms,status,detail";
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly IntPtr HwndBottom = new IntPtr(1);
    static readonly string[] Names = { "采集", "核对", "归档", "提交" };
    static readonly Color Dark = Color.FromArgb(35, 44, 48);
    static readonly Color Idle = Color.FromArgb(64, 77, 82);
    static readonly Color Highlight = Color.FromArgb(255, 186, 62);
    static readonly Color Zero = Color.FromArgb(51, 137, 223);
    static readonly Color One = Color.FromArgb(232, 82, 164);

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            string mode = args.FirstOrDefault();
            bool input = mode == "pixels-input" || mode == "--fixture-input";
            Require(DesktopAllowed(input), input ? "画面试跑需要当前输入桌面。" :
                "必须通过 PrivateRun.exe 在未接收真实输入的隔离桌面运行。");
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            if (args.Length == 1 && (mode == "--fixture" || mode == "--fixture-input"))
            {
                Require(Console.IsInputRedirected && Console.IsOutputRedirected && Console.ReadLine() == "start",
                    "夹具须由基准通过专用管道启动。");
                Exception failure = null;
                var ui = new Thread(() =>
                {
                    try
                    {
                        RunFixture(input);
                    }
                    catch (Exception e) { failure = e; }
                });
                ui.SetApartmentState(ApartmentState.STA);
                ui.Start();
                ui.Join();
                if (failure != null)
                    throw failure;
                return 0;
            }

            int pairs = 8, warmup = 2;
            if (args.Length == 0 || args.Length > 3 || (mode != "labels" && mode != "pixels" && mode != "pixels-input") ||
                (args.Length >= 2 && (!Number(args[1], out pairs) || pairs < 1 || pairs > 250)) ||
                (args.Length == 3 && (!Number(args[2], out warmup) || warmup < 1 || warmup > 10)))
            {
                Console.Error.WriteLine("用法：隔离桌面用 labels 或 pixels，输入桌面用 pixels-input。");
                Console.Error.WriteLine("可追加采样配对数 1–250 和预热配对数 1–10。");
                return 2;
            }
            return Run(mode, input, pairs, warmup);
        }
        catch (BenchError e)
        {
            Console.Error.WriteLine("失败。{0}", e.Message);
            return 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("失败。异常类型 {0}。", Unwrap(e).GetType().Name);
            return 1;
        }
    }

    static bool DesktopAllowed(bool input)
    {
        const string prefix = "RCEasyControl-RangeChecks-";
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        if (desktop == IntPtr.Zero || !GetDesktopInput(desktop, 6, out int receivesInput, sizeof(int), out _) ||
            (receivesInput != 0) != input)
            return false;
        if (input)
            return true;
        var name = new StringBuilder(256);
        int size = name.Capacity * sizeof(char);
        return GetDesktopName(desktop, 2, name, size, out _) &&
            name.ToString().StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.ToString().Substring(prefix.Length), "N", out _);
    }

    static int Run(string recognition, bool input, int pairs, int warmup)
    {
        bool pixels = recognition != "labels";
        string file = "reaction-" + recognition + "-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".csv";
        var rows = new List<Sample>();
        bool unavailable = false;
        bool stopped = false;
        using (var output = new StreamWriter(new FileStream(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, file),
            FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(true))
        {
            AutoFlush = true
        })
        using (var fixture = new FixtureProcess(input))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(72)))
        {
            output.WriteLine(Header);
            Console.WriteLine("识别 {0}，CSV {1}，QPC 频率 {2}。", recognition, file, Stopwatch.Frequency);
            long origin = Stopwatch.GetTimestamp();
            var session = new Session(fixture.Target, strict: true, picture: pixels, ocr: false, points: false);
            try
            {
                for (int pair = 0; pair < 1 + warmup + pairs && !stopped && !unavailable; pair++)
                {
                    string phase = pair == 0 ? "first" : pair <= warmup ? "warmup" : "sample";
                    bool pairUnavailable = false;
                    for (int order = 0; order < 2; order++)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        string mode = (pair + order) % 2 == 0 ? "standard" : "auto";
                        Environment.SetEnvironmentVariable(CaptureMode, mode, EnvironmentVariableTarget.Process);
                        var row = Measure(session, fixture, pixels, pair, order, phase, mode, deadline.Token);
                        rows.Add(row);
                        output.WriteLine(row.Csv(origin));
                        pairUnavailable |= row.Status == "capture_unavailable";
                        // An attempted action with an uncertain result must never spill into the next round.
                        stopped = row.Status == "action_error" || row.Status == "receipt_uncertain";
                        if (stopped)
                            break;
                    }
                    unavailable = pairUnavailable;
                }
                fixture.Finish();
            }
            finally
            {
                session.End();
                Report(rows);
            }
        }
        if (stopped || rows.Any(row => !row.Correct || !row.ReadbackOk))
        {
            if (unavailable && !stopped && rows.All(row => row.Status == "ok" || row.Status == "capture_unavailable"))
            {
                Console.WriteLine("当前测试桌面未能完成窗口取景。CSV 已保留本次观测。");
                return 3;
            }
            return 1;
        }
        return 0;
    }

    static Sample Measure(Session session, FixtureProcess fixture, bool pixels, int pair, int order,
        string phase, string mode, CancellationToken token)
    {
        int round = pair * 2 + order + 1;
        var row = new Sample { Round = round, Pair = pair, Order = order + 1, Phase = phase, Mode = mode };
        row.Paint = fixture.Draw(round);
        Frame result = null;
        bool acting = false;
        try
        {
            Frame observation = null;
            Item selected = null;
            for (int attempt = 0; attempt < 3 && selected == null; attempt++)
            {
                Require(fixture.IsCovered(), "读取前的夹具所有权、桌面状态或遮挡校验失败。");
                row.Reads++;
                observation = session.Read(pixels, false, token, allowPoint: false).GetAwaiter().GetResult();
                Require(observation.View.target == fixture.Target && !observation.View.truncated, "产品返回的观察超出夹具范围。");
                row.Route = pixels ? observation.View.frameRoute.ToString(Invariant) : "controls";
                selected = pixels ? SelectPixels(observation, round) : SelectLabel(observation, round);
                if (selected == null && attempt < 2)
                    Task.Delay(8, token).GetAwaiter().GetResult();
            }
            if (selected != null)
            {
                row.Identified = Stopwatch.GetTimestamp();
                row.Selected = Array.FindIndex(Names, name => selected.name == name || selected.name == ActiveName(round, name));
                Require(row.Selected >= 0, "观察中的语义标签不属于夹具。");
                var step = new Step { id = selected.id, op = "press" };
                acting = true;
                result = session.Act(observation, step, null, false, review =>
                {
                    row.Approvals++;
                    return Task.FromResult(row.Approvals == 1 && session.Strict && review.Snapshot == observation &&
                        review.Control == selected && review.Control.direct && review.Pointer == null &&
                        fixture.Target == review.Snapshot.View.target && fixture.IsCovered());
                }, token, readOcr: false, allowPoint: false).GetAwaiter().GetResult();
                row.ReadBack = Stopwatch.GetTimestamp();
            }
            else
                row.Status = "marker_unrecognized";
        }
        catch (CaptureUnavailable e) when (pixels && !acting)
        {
            row.Status = "capture_unavailable";
            var hr = Regex.Match(e.Message, @"0x[0-9A-Fa-f]{8}");
            row.Detail = hr.Success ? hr.Value : nameof(CaptureUnavailable);
        }
        catch (Exception e)
        {
            row.Status = acting ? "action_error" : "read_error";
            row.Detail = Unwrap(e).GetType().Name;
        }
        fixture.Audit(row);
        bool delivered = row.Approvals == 1 && row.Messages == 1 && row.Clicks == 1 &&
            row.Received == row.Selected && row.Identified >= row.Paint && row.Receipt >= row.Identified &&
            row.Click >= row.Receipt;
        row.Correct = delivered && row.Received == row.Expected;
        row.ReadbackOk = row.Correct && result != null && !result.FocusChanged &&
            row.ReadBack >= row.Click && result.View.target == fixture.Target && !result.View.truncated &&
            result.View.items.Count(item => item.name == ReceiptName(round, row.Received, true)) == 1;
        if (row.Status == null)
            row.Status = !delivered ? "receipt_uncertain" : !row.Correct ? "wrong_target" :
                !row.ReadbackOk ? "readback_mismatch" : "ok";
        return row;
    }

    static Item SelectLabel(Frame frame, int round)
    {
        var buttons = Candidates(frame).ToArray();
        if (buttons.Length != Names.Length)
            return null;
        var matches = buttons.Where(i => Names.Any(name => i.name == ActiveName(round, name))).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    static Item SelectPixels(Frame frame, int round)
    {
        BitmapSource image = frame.View.image;
        if (image == null || image.PixelWidth != Width || image.PixelHeight != Height || image.Format != PixelFormats.Bgra32)
            return null;
        var pixels = new byte[36];
        for (int i = 0; i < StampBits; i++)
            if (!Swatch(image, StampX + i * StampPitch, StampY, (round & (1 << i)) == 0 ? Zero : One, pixels))
                return null;
        var buttons = Candidates(frame).ToArray();
        if (buttons.Length != Names.Length)
            return null;
        var selected = new List<Item>();
        foreach (var button in buttons)
        {
            var rect = frame.PixelRect(button);
            if (rect.IsEmpty)
                return null;
            int x = (int)Math.Round(rect.Left) + 8, y = (int)Math.Round(rect.Top) + 8;
            if (Swatch(image, x, y, Highlight, pixels))
                selected.Add(button);
            else if (!Swatch(image, x, y, Idle, pixels))
                return null;
        }
        return selected.Count == 1 ? selected[0] : null;
    }

    static IEnumerable<Item> Candidates(Frame frame) => frame.View.items.Where(i => i.direct && i.op == "press");

    static bool Swatch(BitmapSource image, int x, int y, Color color, byte[] pixels)
    {
        if (x < 1 || y < 1 || x >= image.PixelWidth - 1 || y >= image.PixelHeight - 1)
            return false;
        image.CopyPixels(new System.Windows.Int32Rect(x - 1, y - 1, 3, 3), pixels, 12, 0);
        for (int i = 0; i < pixels.Length; i += 4)
            if (Math.Abs(pixels[i] - color.B) > 6 || Math.Abs(pixels[i + 1] - color.G) > 6 ||
                Math.Abs(pixels[i + 2] - color.R) > 6)
                return false;
        return true;
    }

    sealed class Sample
    {
        internal string Phase, Mode, Route = "", Status, Detail = "";
        internal int Round, Pair, Order, Reads, Approvals, Expected, Selected = -1, Received = -1, Messages, Clicks;
        internal long Paint, Identified, Receipt, Click, ReadBack;
        internal bool Correct, ReadbackOk;

        internal string Csv(long origin) => string.Join(",", new[] {
            S(Round), Phase, S(Pair), S(Order), Mode, Route, S(Reads), S(Approvals), Name(Expected),
            Name(Selected), Name(Received), S(Messages), S(Clicks), Correct ? "1" : "0", ReadbackOk ? "1" : "0",
            S(Stopwatch.Frequency), Tick(Paint, origin), Tick(Identified, origin), Tick(Receipt, origin),
            Tick(Click, origin), Tick(ReadBack, origin),
            Delta(Identified), Delta(Receipt), Delta(Click), Delta(ReadBack), Status, Detail
        });
        static string Name(int index) => index >= 0 ? Names[index] : "";
        static string Tick(long ticks, long origin) => ticks > 0 ? S(ticks - origin) : "";
        string Delta(long ticks) => ticks >= Paint ? Ms(ticks - Paint).ToString("F4", Invariant) : "";
    }

    static void Report(List<Sample> rows)
    {
        foreach (var group in rows.GroupBy(r => new { r.Phase, r.Mode }))
        {
            int total = group.Count(), correct = group.Count(r => r.Correct), back = group.Count(r => r.ReadbackOk);
            string phase = group.Key.Phase == "first" ? "首次" : group.Key.Phase == "warmup" ? "预热" : "采样";
            Console.WriteLine("{0} {1}，正确 {2}/{3}（{4:P1}），回读 {5}/{3}。",
                phase, group.Key.Mode, correct, total, (double)correct / total, back);
            foreach (var route in group.GroupBy(r => r.Route))
            {
                string routeName = route.Key == "" ? "无观察" : route.Key == "0" ? "标准 WGC" :
                    route.Key == "controls" ? "控件" : "可选组件 " + route.Key;
                ReportTimes(routeName, "收件", route.Where(r => r.Correct).Select(r => r.Receipt - r.Paint));
                ReportTimes(routeName, "回读", route.Where(r => r.ReadbackOk).Select(r => r.ReadBack - r.Paint));
            }
            foreach (var failure in group.Where(r => r.Status != "ok").GroupBy(r => r.Status + " " + r.Detail))
                Console.WriteLine("  {0} × {1}", failure.Key.TrimEnd(), failure.Count());
        }
    }

    static void ReportTimes(string route, string endpoint, IEnumerable<long> durations)
    {
        var sorted = durations.OrderBy(t => t).ToArray();
        if (sorted.Length == 0)
            return;
        Console.WriteLine("  {0} {1} N={2}，P50/P95/P99 {3:F2}/{4:F2}/{5:F2} ms。",
            route, endpoint, sorted.Length, Rank(sorted, 50), Rank(sorted, 95), Rank(sorted, 99));
    }

    static double Rank(long[] sorted, int p) => Ms(sorted[(p * sorted.Length + 99) / 100 - 1]);
    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    static string S(long value) => value.ToString(Invariant);
    static bool Number(string text, out int value) => int.TryParse(text, NumberStyles.None, Invariant, out value);
    static long Qpc(string text) => long.Parse(text, NumberStyles.None, Invariant);
    static string ActiveName(int round, string name) => name + " · 高亮 " + S(round);
    static string ReceiptName(int round, int index, bool correct) => "回执 " + S(round) + " · " + Names[index] + (correct ? " · 正确" : " · 错误");

    sealed class FixtureProcess : IDisposable
    {
        readonly Process child;
        readonly IntPtr cover;
        readonly bool input;
        internal readonly Target Target;

        internal FixtureProcess(bool input)
        {
            this.input = input;
            string command = input ? "--fixture-input" : "--fixture";
            child = Process.Start(new ProcessStartInfo(typeof(ReactionBench).Assembly.Location, command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            });
            try
            {
                child.StandardInput.WriteLine("start");
                var fields = Reply("ready", 4);
                var handle = new IntPtr(Qpc(fields[1]));
                cover = new IntPtr(Qpc(fields[2]));
                Require(Stopwatch.IsHighResolution && Qpc(fields[3]) == Stopwatch.Frequency && Owns(handle, child.Id) && Owns(cover, child.Id) &&
                    handle != cover, "夹具窗口或时钟校验失败。");
                Target = new Target
                {
                    H = handle,
                    Pid = child.Id,
                    Start = child.StartTime.ToUniversalTime().Ticks,
                    Title = TargetTitle,
                    Exe = "ReactionBench"
                };
                Target.Check();
                Require(IsCovered(), "夹具初始遮挡校验失败。");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        string[] Reply(string type, int count)
        {
            var read = child.StandardOutput.ReadLineAsync();
            Require(read.Wait(4500), "夹具管道响应超时。");
            string[] fields = read.GetAwaiter().GetResult()?.Split(' ');
            Require(fields != null && fields.Length == count && fields[0] == type, "夹具管道返回无效或覆盖校验失败。");
            return fields;
        }

        internal long Draw(int round)
        {
            child.StandardInput.WriteLine("draw " + S(round));
            var fields = Reply("painted", 3);
            Require(fields[1] == S(round) && IsCovered(), "夹具绘制轮次或遮挡校验失败。");
            long tick = Qpc(fields[2]);
            Require(tick > 0 && tick <= Stopwatch.GetTimestamp(), "夹具绘制时钟无效。");
            return tick;
        }

        internal void Audit(Sample row)
        {
            child.StandardInput.WriteLine("audit " + S(row.Round));
            var fields = Reply("audit", 8);
            Require(fields[1] == S(row.Round) && IsCovered(), "夹具验收轮次或遮挡校验失败。");
            row.Expected = int.Parse(fields[2], Invariant);
            row.Received = int.Parse(fields[3], Invariant);
            row.Messages = int.Parse(fields[4], Invariant);
            row.Clicks = int.Parse(fields[5], Invariant);
            row.Receipt = Qpc(fields[6]);
            row.Click = Qpc(fields[7]);
            Require(row.Expected >= 0 && row.Expected < Names.Length && row.Received >= -1 && row.Received < Names.Length,
                "夹具返回了无效的按钮编号。");
        }

        internal bool IsCovered() => DesktopAllowed(input) &&
            Owns(Target.H, child.Id) && Owns(cover, child.Id) && Covered(Target.H, cover, input);

        internal void Finish()
        {
            child.StandardInput.Close();
            Require(child.WaitForExit(3000) && child.ExitCode == 0, "夹具退出时未通过最终状态校验。");
        }

        public void Dispose()
        {
            try
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(1500))
                {
                    child.Kill();
                    child.WaitForExit(1500);
                }
            }
            finally { child.Dispose(); }
        }
    }

    static void RunFixture(bool input)
    {
        Require(DesktopAllowed(input), "无法在指定桌面启动夹具。");
        Forms.Application.EnableVisualStyles();
        Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException);
        Rectangle area = Forms.Screen.PrimaryScreen.WorkingArea;
        Require(area.Width >= Width + 32 && area.Height >= Height + 32,
            "夹具无法完全放入显示区域。");
        var bounds = new Rectangle(area.Right - Width - 16, area.Bottom - Height - 16, Width, Height);
        using (var target = new QuietWindow(TargetTitle, Dark, bounds))
        using (var cover = new QuietWindow("覆盖测试窗", Color.FromArgb(72, 26, 80), bounds))
        using (var random = RandomNumberGenerator.Create())
        {
            var fixture = new Surface(target, cover, random, input);
            Task server = null;
            // Assign the final Z-order while both HWNDs are hidden.
            target.ShowBelow = cover.Handle;
            Place(cover.Handle, cover.ShowBelow);
            Place(target.Handle, target.ShowBelow);
            cover.Show();
            target.Shown += (_, __) =>
            {
                Place(cover.Handle, HwndBottom);
                Place(target.Handle, HwndBottom);
                fixture.Verify();
                Console.WriteLine("ready {0} {1} {2}", S(target.Handle.ToInt64()), S(cover.Handle.ToInt64()), S(Stopwatch.Frequency));
                server = Task.Run(() =>
                {
                    try
                    {
                        string line;
                        while ((line = Console.ReadLine()) != null)
                        {
                            string request = line;
                            Console.WriteLine(target.Invoke(new Func<string>(() => fixture.Command(request))));
                        }
                        target.Invoke((Action)fixture.Verify);
                    }
                    finally { target.BeginInvoke((Action)target.Close); }
                });
            };
            Forms.Application.Run(target);
            server?.GetAwaiter().GetResult();
        }
    }

    sealed class Surface
    {
        readonly QuietWindow target, cover;
        readonly RandomNumberGenerator random;
        readonly bool input;
        readonly byte[] entropy = new byte[1];
        readonly ReplyButton[] buttons;
        readonly Forms.Label label;
        int round, paintedRound, active, messages, clicks, received;
        long receipt, click;
        bool pending, stray;

        internal Surface(QuietWindow target, QuietWindow cover, RandomNumberGenerator random, bool input)
        {
            this.target = target;
            this.cover = cover;
            this.random = random;
            this.input = input;
            buttons = Names.Select((name, i) =>
            {
                var button = new ReplyButton(() => Receive(i), () => Clicked(i))
                {
                    Text = name,
                    Bounds = new Rectangle(12 + i * 90, 40, 82, 39),
                    FlatStyle = Forms.FlatStyle.Flat,
                    UseVisualStyleBackColor = false,
                    BackColor = Idle,
                    ForeColor = Color.White,
                    TabStop = false
                };
                button.FlatAppearance.BorderSize = 0;
                return button;
            }).ToArray();
            target.Controls.AddRange(buttons);
            label = new Forms.Label { Text = "等待新一轮", Bounds = new Rectangle(12, 94, 350, 30), ForeColor = Color.White };
            target.Controls.Add(label);
            target.Paint += (_, e) =>
            {
                using (var zero = new SolidBrush(Zero))
                using (var one = new SolidBrush(One))
                    for (int i = 0; i < StampBits; i++)
                        e.Graphics.FillRectangle((round & (1 << i)) == 0 ? zero : one,
                            StampX - 3 + i * StampPitch, StampY - 3, 7, 7);
                paintedRound = round;
            };
        }

        internal void Verify()
        {
            Require(DesktopAllowed(input), "夹具所在桌面已改变输入状态。");
            Require(!target.ActivatedUnexpectedly && !cover.ActivatedUnexpectedly, "夹具窗口意外激活。");
            Require(!stray, "夹具收到意外点击。");
            Require(Covered(target.Handle, cover.Handle, input), "夹具窗口样式、可见性、底层排序或遮挡尺寸校验失败。");
        }

        internal string Command(string request)
        {
            Verify();
            string[] parts = request.Split(' ');
            Require(parts.Length == 2 && Number(parts[1], out _) && parts[1].Length <= 4,
                "夹具命令无效。");
            int id = int.Parse(parts[1], Invariant);
            if (parts[0] == "draw")
            {
                Require(!pending && id == round + 1 && id < (1 << StampBits), "夹具绘制轮次无效。");
                random.GetBytes(entropy);
                Thread.Sleep(8 + (entropy[0] & 15)); // Untimed, independent reveal jitter.
                random.GetBytes(entropy);
                round = id;
                active = entropy[0] & (Names.Length - 1);
                received = -1;
                messages = clicks = 0;
                receipt = click = 0;
                pending = true;
                label.Text = "等待回执 " + S(round);
                for (int i = 0; i < buttons.Length; i++)
                {
                    bool chosen = i == active;
                    buttons[i].Painted = false;
                    buttons[i].Text = chosen ? ActiveName(round, Names[i]) : Names[i];
                    buttons[i].ForeColor = chosen ? Dark : Color.White;
                    buttons[i].BackColor = chosen ? Highlight : Idle;
                }
                target.Refresh();
                foreach (var button in buttons)
                    button.Update();
                Require(paintedRound == round && buttons.All(button => button.Painted) && GdiFlush(),
                    "夹具未完成本轮绘制。");
                long paint = Stopwatch.GetTimestamp();
                Verify();
                return "painted " + S(round) + " " + S(paint);
            }
            Require(parts[0] == "audit" && pending && id == round, "夹具验收轮次无效。");
            pending = false;
            return string.Join(" ", new[] { "audit", S(round), S(active), S(received), S(messages), S(clicks), S(receipt), S(click) });
        }

        void Receive(int index)
        {
            long tick = Stopwatch.GetTimestamp();
            if (!pending)
                stray = true;
            if (++messages == 1)
            {
                receipt = tick;
                received = index;
            }
        }

        void Clicked(int index)
        {
            long tick = Stopwatch.GetTimestamp();
            if (!pending || received != index || messages != 1)
                stray = true;
            if (++clicks == 1)
                click = tick;
            label.Text = ReceiptName(round, index, index == active && !stray && clicks == 1);
        }
    }

    sealed class ReplyButton : Forms.Button
    {
        readonly Action received, clicked;
        internal bool Painted;

        internal ReplyButton(Action received, Action clicked)
        {
            this.received = received;
            this.clicked = clicked;
        }
        protected override void OnPaint(Forms.PaintEventArgs e)
        {
            base.OnPaint(e);
            Painted = true;
        }
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0x00F5) // BM_CLICK, delivered by Session.Act.
                received();
            base.WndProc(ref message);
        }
        protected override void OnClick(EventArgs e)
        {
            clicked();
            base.OnClick(e);
        }
    }

    sealed class QuietWindow : Forms.Form
    {
        internal bool ActivatedUnexpectedly;
        internal IntPtr ShowBelow = HwndBottom;
        internal QuietWindow(string title, Color color, Rectangle bounds)
        {
            Text = title;
            BackColor = color;
            AutoScaleMode = Forms.AutoScaleMode.None;
            FormBorderStyle = Forms.FormBorderStyle.None;
            StartPosition = Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
            Bounds = bounds;
        }
        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= NoActivateToolWindow;
                return parameters;
            }
        }
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0x0084 || message.Msg == 0x0021) // WM_NCHITTEST / WM_MOUSEACTIVATE
            {
                message.Result = new IntPtr(message.Msg == 0x0084 ? -1 : 3); // HTTRANSPARENT / MA_NOACTIVATE
                return;
            }
            if (message.Msg == 0x0006 && (message.WParam.ToInt64() & 0xffff) != 0)
                ActivatedUnexpectedly = true;
            base.WndProc(ref message);
            if (message.Msg == 0x0046 && message.LParam != IntPtr.Zero) // WM_WINDOWPOSCHANGING
            {
                var position = Marshal.PtrToStructure<WindowPosition>(message.LParam);
                if ((position.Flags & 0x0040) != 0) // SWP_SHOWWINDOW
                {
                    position.After = ShowBelow;
                    position.Flags = (position.Flags & ~0x0004u) | 0x0010u; // Clear NOZORDER, set NOACTIVATE.
                    Marshal.StructureToPtr(position, message.LParam, false);
                }
            }
        }
    }

    static void Place(IntPtr window, IntPtr after)
    {
        const uint flags = 0x0001 | 0x0002 | 0x0010 | 0x0200; // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER
        Require(SetWindowPos(window, after, 0, 0, 0, 0, flags), "夹具无法置于最底层。");
    }

    static bool Owns(IntPtr window, int pid) => window != IntPtr.Zero &&
        Native.GetWindowThreadProcessId(window, out int owner) != 0 && owner == pid && Native.GetAncestor(window, 2) == window;

    static bool Covered(IntPtr target, IntPtr cover, bool input) =>
        Native.IsWindowVisible(target) && Native.IsWindowVisible(cover) && !Native.IsIconic(target) && !Native.IsIconic(cover) &&
        (GetWindowLong(target, -20) & (NoActivateToolWindow | Topmost)) == NoActivateToolWindow &&
        (GetWindowLong(cover, -20) & (NoActivateToolWindow | Topmost)) == NoActivateToolWindow &&
        // On the input desktop verify the fixture order without inspecting lower windows.
        GetWindow(cover, 2) == target && (input || GetWindow(target, 2) == IntPtr.Zero) &&
        GetWindowRect(target, out Box a) && GetWindowRect(cover, out Box b) &&
        a.Right - a.Left == Width && a.Bottom - a.Top == Height &&
        b.Left <= a.Left && b.Top <= a.Top && b.Right >= a.Right && b.Bottom >= a.Bottom;

    static Exception Unwrap(Exception e) => e.GetBaseException();
    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new BenchError(message);
    }
    sealed class BenchError : Exception
    {
        internal BenchError(string message) : base(message) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        internal int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct WindowPosition
    {
        internal IntPtr Window, After;
        internal int X, Y, Width, Height;
        internal uint Flags;
    }
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")]
    static extern bool GetDesktopInput(IntPtr handle, int index, out int value, int length, out int required);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool GetDesktopName(IntPtr handle, int index, StringBuilder value, int length, out int required);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Box rectangle);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
}
