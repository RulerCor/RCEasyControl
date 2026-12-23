using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using ScaleTransform = System.Windows.Media.ScaleTransform;

// Compile with Pointer.cs and Desktop.cs using /main:PointerChecks. The fixture is a separate process of this executable.
static class PointerChecks
{
    const int FixtureCommand = 0x8053, FixturePoint = 0x8054, FixtureLogicalPoint = 0x8055;
    const int Move = 0x0200, Down = 0x0201, Up = 0x0202, Double = 0x0203, Wheel = 0x020A, Cancel = 0x001F;
    const int Shift = 1, Repaint = 2, GrowFrame = 3, Disable = 4, Enable = 5, ShowSecret = 6, HideSecret = 7;
    const int SlowDown = 8, NormalDown = 9, CloseFixture = 10, Affinity = 11, NoAffinity = 12, SlowHit = 13, NormalHit = 14;
    const int CaptionHit = 15, MakeLayered = 16, MakeTransparent = 17, ActivateFixture = 18;
    const int Near = 0, Far = 1, Other = 2;
    static readonly System.Drawing.Point[] ClientPoints = {
        new System.Drawing.Point(75, 70), new System.Drawing.Point(330, 175), new System.Drawing.Point(510, 70)
    };
    static readonly List<long> actionTimes = new List<long>();
    static int stableForeground, stableCursor;

    [MTAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 2 && (args[0] == "--fixture" || args[0] == "--fixture-unaware"))
        {
            var awareness = new IntPtr(args[0] == "--fixture" ? -4 : -1);
            var thread = new Thread(() =>
            {
                Require(SetThreadDpiAwarenessContext(awareness) != IntPtr.Zero, "fixture DPI context");
                Application.EnableVisualStyles();
                Application.Run(new Fixture(args[1]));
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return 0;
        }
        try
        {
            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            var output = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pointer-checks-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(output);
            using (var fixture = new FixtureProcess(output, false))
                Exercise(fixture);
            using (var fixture = new FixtureProcess(output, true))
                CheckUnaware(fixture);
            using (var fixture = new FixtureProcess(output, false))
                CheckLayered(fixture);
            long[] elapsed = actionTimes.OrderBy(t => t).ToArray();
            Require(stableForeground > 0 && stableCursor > 0, "no stable desktop samples during pointer actions");
            Console.WriteLine("PASS: RCEasyControl pointer, {0} successful actions, Apply min/median/max {1}/{2}/{3} ms.",
                elapsed.Length, elapsed.First(), elapsed[elapsed.Length / 2], elapsed.Last());
            Console.WriteLine("Stable desktop observations across {0} actions: foreground {1}, cursor {2}.", elapsed.Length, stableForeground, stableCursor);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static void CheckLayered(FixtureProcess fixture)
    {
        fixture.Command(MakeLayered);
        var view = fixture.Observe();
        var click = fixture.Coordinates(view, "click", Near);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Validate(view, click), "切到前台"));
        PilotPointer.Validate(view, click, foreground: true);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None,
            foreground: true), "前台"));
        fixture.Command(ActivateFixture);
        Require(SpinWait.SpinUntil(() => Native.GetForegroundWindow() == view.target.H, 1500), "layered fixture foreground");
        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        PilotPointer.Validate(view, click, foreground: true);
        int offset = fixture.Count;
        PilotPointer.Apply(view, click, CancellationToken.None, foreground: true);
        Sequence(fixture.Since(offset), Down, Up);
        fixture.Command(MakeTransparent);
        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Validate(view, click, foreground: true), "无法可靠定位"));
        Console.WriteLine("PASS: layered child accepts a verified foreground click and refuses background or transparent input.");
    }

    static void Exercise(FixtureProcess fixture)
    {
        var view = fixture.Observe();
        var click = fixture.Coordinates(view, "click", Near);
        fixture.ExpectEmpty(() =>
        {
            Refuse(() => PilotPointer.Validate(view, null), "缺少");
            Refuse(() => PilotPointer.Validate(view, new PointAction { op = "unknown" }), "不支持");
            Refuse(() => PilotPointer.Validate(view, new PointAction { op = "click", x = -1, y = click.y }), "截图范围");
            Refuse(() => PilotPointer.Validate(view, new PointAction { op = "click", x = view.image.PixelWidth, y = click.y }), "截图范围");
            Refuse(() => PilotPointer.Validate(view, new PointAction { op = "click", x = click.x, y = 0 }), "客户端");
            var scroll = fixture.Coordinates(view, "scroll", Near);
            scroll.delta = 0;
            Refuse(() => PilotPointer.Validate(view, scroll), "滚轮格数");
            scroll.delta = 274;
            Refuse(() => PilotPointer.Validate(view, scroll), "滚轮格数");
            var drag = fixture.Coordinates(view, "drag", Near, Near);
            Refuse(() => PilotPointer.Validate(view, drag), "不同");
            drag = fixture.Coordinates(view, "drag", Near, Other);
            Refuse(() => PilotPointer.Validate(view, drag), "同一个");
            using (var stop = new CancellationTokenSource())
            {
                stop.Cancel();
                Refuse(() => PilotPointer.Apply(view, click, stop.Token), "已停止");
            }
            Exception wrongApartment = null;
            var sta = new Thread(() =>
            {
                try
                {
                    PilotPointer.Validate(view, click);
                }
                catch (Exception e) { wrongApartment = e; }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            Require(wrongApartment != null && wrongApartment.Message.Contains("MTA"), "STA guard");
        });

        int offset = fixture.Count;
        PilotPointer.Validate(view, click);
        var mutated = fixture.Coordinates(view, "click", Far);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, mutated, CancellationToken.None), "重新确认"));
        Apply(view, click);
        var records = fixture.Since(offset);
        Sequence(records, Down, Up);
        ExpectPoint(records[0], ClientPoints[Near], 1);
        ExpectPoint(records[1], ClientPoints[Near], 0);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "已用于操作"));

        offset = fixture.Count;
        view = fixture.Observe();
        Apply(view, fixture.Coordinates(view, "double", Near));
        records = fixture.Since(offset);
        Sequence(records, Down, Up, Double, Up);
        ExpectPoint(records[2], ClientPoints[Near], 1);

        foreach (int delta in new[] { 2, -3 })
        {
            offset = fixture.Count;
            view = fixture.Observe();
            var scroll = fixture.Coordinates(view, "scroll", Near);
            scroll.delta = delta;
            Apply(view, scroll);
            records = fixture.Since(offset);
            Sequence(records, Wheel);
            ExpectPoint(records[0], fixture.LogicalPoint(Near), delta * 120 << 16);
        }

        offset = fixture.Count;
        view = fixture.Observe();
        var path = fixture.Coordinates(view, "drag", Near, Far);
        Apply(view, path);
        records = fixture.Since(offset);
        Require(records.Length >= 4 && records[0].Message == Down && records.Last().Message == Up &&
            records.Skip(1).Take(records.Length - 2).All(r => r.Message == Move && r.Flags == 1), "drag sequence");
        ExpectPoint(records[0], ClientPoints[Near], 1);
        ExpectPoint(records.Last(), ClientPoints[Far], 0);
        Console.WriteLine("PASS: child-local click/double/drag, signed screen-space wheel, background recipient.");

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        view.created = DateTime.UtcNow.AddMinutes(-2);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Validate(view, click), "已过期"));

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        PilotPointer.Validate(view, click);
        fixture.Command(Shift);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "几何"));

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        PilotPointer.Validate(view, click);
        fixture.Command(Repaint);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "画面已改变"));

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        fixture.Command(Disable);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Validate(view, click), "禁用"));
        fixture.Command(Enable);

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        fixture.Command(ShowSecret);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "隐私"));
        fixture.Command(HideSecret);

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        if (fixture.Command(Affinity) != IntPtr.Zero)
        {
            fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Validate(view, click), "截图保护"));
            fixture.Command(NoAffinity);
            Console.WriteLine("PASS: capture-excluded fixture was rejected.");
        }
        else
        {
            Console.WriteLine("SKIP: fixture display-affinity API declined.");
        }
        Console.WriteLine("PASS: stale frame, moved frame, changed patch, disabled child and new password control.");

        offset = fixture.Count;
        view = fixture.Observe();
        path = fixture.Coordinates(view, "drag", Near, Far);
        using (var stop = new CancellationTokenSource())
        {
            var pending = Task.Run(() => PilotPointer.Apply(view, path, stop.Token));
            try
            {
                Require(SpinWait.SpinUntil(() => fixture.Since(offset).Any(r => r.Message == Down) || pending.IsCompleted, 6000),
                    "drag did not start");
            }
            finally { stop.Cancel(); }
            Refuse(() => pending.GetAwaiter().GetResult(), "已停止");
        }
        records = fixture.Since(offset);
        Require(records[0].Message == Down && records[records.Length - 2].Message == Cancel && records.Last().Message == Up,
            "cancel followed by bounded release");

        offset = fixture.Count;
        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        fixture.Command(SlowDown);
        Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "未获确认");
        fixture.Command(NormalDown);
        records = fixture.Since(offset);
        Sequence(records, Down, Cancel, Up);

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        fixture.Command(SlowHit);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "命中检查超时"));
        fixture.Command(NormalHit);
        fixture.Command(CaptionHit);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "非客户端区域"));
        fixture.Command(NormalHit);
        Console.WriteLine("PASS: cancellation during drag, bounded timeout and cleanup after an ambiguous down, no action after a failed hit test.");

        view = fixture.Observe();
        click = fixture.Coordinates(view, "click", Near);
        fixture.Command(GrowFrame);
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Validate(view, click), "DWM"));
        offset = fixture.Count;
        view = fixture.Observe();
        Require(view.image is TransformedBitmap || GraphicsBridge.TryOriginal(view.image, out var full) &&
            full.PixelWidth > view.image.PixelWidth, "合成窗口未覆盖 WGC 缩放。");
        Apply(view, fixture.Coordinates(view, "click", Near));
        records = fixture.Since(offset);
        Sequence(records, Down, Up);
        ExpectPoint(records[0], ClientPoints[Near], 1);
        Console.WriteLine("PASS: downsampled WGC frame maps back to physical pixels and child coordinates (monitor DPI {0}).", GetDpiForWindow(view.target.H));

        fixture.Stop();
        fixture.ExpectEmpty(() => Refuse(() => PilotPointer.Apply(view, click, CancellationToken.None), "进程"));
    }

    static void CheckUnaware(FixtureProcess fixture)
    {
        int offset = fixture.Count;
        var view = fixture.Observe();
        Require(GetDpiForWindow(view.target.H) == 96, "DPI-unaware fixture did not use 96 logical DPI");
        var scroll = fixture.Coordinates(view, "scroll", Near);
        scroll.delta = -1;
        Apply(view, scroll);
        var records = fixture.Since(offset);
        Sequence(records, Wheel);
        ExpectPoint(records[0], fixture.LogicalPoint(Near), -120 << 16);
        Console.WriteLine("PASS: DPI-unaware target at current monitor scaling (fixture DPI {0}).", GetDpiForWindow(view.target.H));
    }

    static void Apply(View view, PointAction action)
    {
        PilotPointer.Validate(view, action);
        var foreground = Native.GetForegroundWindow();
        Require(foreground != view.target.H, "fixture should start in the background");
        System.Drawing.Point cursor;
        Require(Native.GetCursorPos(out cursor), "cursor baseline");
        var timer = Stopwatch.StartNew();
        PilotPointer.Apply(view, action, CancellationToken.None);
        actionTimes.Add(timer.ElapsedMilliseconds);
        System.Drawing.Point after;
        var foregroundAfter = Native.GetForegroundWindow();
        Require(foregroundAfter != view.target.H, "background fixture took foreground");
        Require(Native.GetCursorPos(out after), "cursor sample after action");
        if (foregroundAfter == foreground)
            stableForeground++;
        if (cursor == after)
            stableCursor++;
    }

    static void Refuse(Action action, string expected)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            if (e.Message.Contains(expected))
                return;
            throw new InvalidOperationException("Expected refusal containing “" + expected + "”.", e);
        }
        throw new InvalidOperationException("Expected refusal containing “" + expected + "”.");
    }

    static void Sequence(Record[] records, params int[] messages)
    {
        Require(records.All(r => r.Receiver == "primary") && records.Select(r => r.Message).SequenceEqual(messages),
            "received " + string.Join(",", records.Select(r => r.Receiver + ":" + r.Message.ToString("X", CultureInfo.InvariantCulture))));
    }

    static void ExpectPoint(Record actual, System.Drawing.Point expected, int flags)
    {
        Require(Math.Abs(actual.Point.X - expected.X) <= 1 && Math.Abs(actual.Point.Y - expected.Y) <= 1 && actual.Flags == flags,
            "coordinates/flags: received " + actual.Point + "/" + actual.Flags + ", expected " + expected + "/" + flags);
    }

    static void Require(bool success, string check)
    {
        if (!success)
            throw new InvalidOperationException("Pointer check failed: " + check);
    }

    sealed class FixtureProcess : IDisposable
    {
        readonly Process process;
        readonly string log;
        readonly Target target;

        public FixtureProcess(string folder, bool unaware)
        {
            log = Path.Combine(folder, unaware ? "unaware.log" : "aware.log");
            File.WriteAllText(log, "");
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                (unaware ? "--fixture-unaware" : "--fixture") + " \"" + log + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            process = Process.Start(start);
            try
            {
                IntPtr hwnd = IntPtr.Zero;
                Require(SpinWait.SpinUntil(() =>
                {
                    process.Refresh();
                    if (process.HasExited)
                        return true;
                    hwnd = process.MainWindowHandle;
                    return hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd);
                }, 5000) && !process.HasExited, "fixture startup");
                target = new Target { H = hwnd, Pid = process.Id, Start = Native.Start(process.Id), Title = "RCEasyControl pointer practice", Exe = "PointerChecks" };
                Thread.Sleep(100);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public View Observe() => Desktop.Scan(target, true, CancellationToken.None);

        public PointAction Coordinates(View view, string op, int first, int end = Near)
        {
            Box frame;
            Require(DwmGetWindowAttribute(target.H, 9, out frame, Marshal.SizeOf(typeof(Box))) == 0, "fixture DWM frame");
            var a = Unpack(Send(FixturePoint, first));
            var b = Unpack(Send(FixturePoint, end));
            var transformed = view.image as TransformedBitmap;
            double scale = transformed == null ? 1 : ((ScaleTransform)transformed.Transform).ScaleX;
            double sy = scale;
            if (GraphicsBridge.TryOriginal(view.image, out var pixels))
            {
                scale = view.image.PixelWidth / (double)pixels.PixelWidth;
                sy = view.image.PixelHeight / (double)pixels.PixelHeight;
            }
            return new PointAction
            {
                op = op,
                x = (int)((a.X - frame.Left) * scale),
                y = (int)((a.Y - frame.Top) * sy),
                endX = (int)((b.X - frame.Left) * scale),
                endY = (int)((b.Y - frame.Top) * sy)
            };
        }

        public System.Drawing.Point LogicalPoint(int index) => Unpack(Send(FixtureLogicalPoint, index));
        public IntPtr Command(int command) => Send(FixtureCommand, command);
        public int Count => ReadRecords().Length;
        public Record[] Since(int offset) => ReadRecords().Skip(offset).ToArray();

        public void ExpectEmpty(Action check)
        {
            int start = Count;
            check();
            Require(Count == start, "unexpected pointer message after rejection");
        }

        Record[] ReadRecords()
        {
            using (var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream))
            {
                return reader.ReadToEnd().Split('\n').Where(line => line.Trim().Length != 0).Select(line => new Record(line.Trim())).ToArray();
            }
        }

        IntPtr Send(int message, int parameter)
        {
            int pid;
            Require(!process.HasExited && Native.GetWindowThreadProcessId(target.H, out pid) != 0 && pid == process.Id,
                "fixture HWND no longer belongs to spawned process");
            IntPtr result;
            Require(SendMessageTimeout(target.H, message, new IntPtr(parameter), IntPtr.Zero, 0x23, 1200, out result) != IntPtr.Zero,
                "fixture command timed out");
            return result;
        }

        public void Stop()
        {
            if (process.HasExited)
                return;
            Command(CloseFixture);
            Require(process.WaitForExit(2500), "fixture did not close");
        }

        public void Dispose()
        {
            if (!process.HasExited)
            {
                try
                {
                    if (target != null)
                        Stop();
                }
                finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(2500); } }
            }
            process.Dispose();
        }
    }

    sealed class Fixture : Form
    {
        readonly string log;
        readonly Surface primary;
        TextBox secret;

        public Fixture(string log)
        {
            this.log = log;
            Text = "RCEasyControl pointer practice";
            StartPosition = FormStartPosition.Manual;
            Location = new System.Drawing.Point(Screen.PrimaryScreen.WorkingArea.Left + 48, Screen.PrimaryScreen.WorkingArea.Top + 48);
            ClientSize = new Size(700, 400);
            BackColor = Color.FromArgb(46, 64, 79);
            primary = new Surface(log, "primary") { Bounds = new Rectangle(30, 42, 410, 250) };
            var other = new Surface(log, "other") { Bounds = new Rectangle(475, 42, 150, 250) };
            Controls.Add(primary);
            Controls.Add(other);
        }

        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == FixturePoint || m.Msg == FixtureLogicalPoint)
            {
                int index = m.WParam.ToInt32();
                var point = index == Other ? PointToScreen(new System.Drawing.Point(530, 112)) : primary.PointToScreen(ClientPoints[index]);
                if (m.Msg == FixturePoint)
                    Require(LogicalToPhysicalPointForPerMonitorDPI(Handle, ref point), "fixture pixel projection");
                m.Result = new IntPtr((point.Y << 16) | (point.X & 0xFFFF));
                return;
            }
            if (m.Msg == FixtureCommand)
            {
                switch (m.WParam.ToInt32())
                {
                    case Shift:
                        SetWindowPos(Handle, IntPtr.Zero, Left + 20, Top + 10, 0, 0, 0x15);
                        break;
                    case Repaint:
                        primary.Changed = !primary.Changed;
                        primary.Refresh();
                        DwmFlush();
                        break;
                    case GrowFrame:
                        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 1600, Height, 0x16);
                        DwmFlush();
                        break;
                    case Disable:
                        primary.Enabled = false;
                        break;
                    case Enable:
                        primary.Enabled = true;
                        break;
                    case ShowSecret:
                        secret = new TextBox { UseSystemPasswordChar = true, Bounds = new Rectangle(45, 330, 170, 24) };
                        Controls.Add(secret);
                        break;
                    case HideSecret:
                        secret.Dispose();
                        secret = null;
                        break;
                    case SlowDown:
                        primary.DownDelay = 215;
                        break;
                    case NormalDown:
                        primary.DownDelay = 0;
                        break;
                    case SlowHit:
                        primary.HitDelay = 215;
                        break;
                    case NormalHit:
                        primary.HitDelay = 0;
                        primary.IsCaption = false;
                        break;
                    case CaptionHit:
                        primary.IsCaption = true;
                        break;
                    case MakeLayered:
                        SetWindowLongW(primary.Handle, -20, GetWindowLongW(primary.Handle, -20) | 0x80000);
                        Require(SetLayeredWindowAttributes(primary.Handle, 0, 255, 2), "fixture layer setup");
                        primary.Refresh();
                        DwmFlush();
                        break;
                    case MakeTransparent:
                        SetWindowLongW(primary.Handle, -20, GetWindowLongW(primary.Handle, -20) | 0x20);
                        break;
                    case ActivateFixture:
                        SetForegroundWindow(Handle);
                        break;
                    case CloseFixture:
                        BeginInvoke((Action)Close);
                        break;
                    case Affinity:
                        m.Result = SetWindowDisplayAffinity(Handle, 0x11) ? new IntPtr(1) : IntPtr.Zero;
                        return;
                    case NoAffinity:
                        SetWindowDisplayAffinity(Handle, 0);
                        break;
                }
                m.Result = new IntPtr(1);
                return;
            }
            if (IsPointerMessage(m.Msg))
            {
                Log(log, "root", m);
                return;
            }
            base.WndProc(ref m);
        }
    }

    sealed class Surface : Control
    {
        readonly string log, receiver;
        public bool Changed, IsCaption;
        public int DownDelay, HitDelay;

        public Surface(string log, string receiver)
        {
            this.log = log;
            this.receiver = receiver;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var result = base.CreateParams;
                result.ClassStyle |= 8;
                return result;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Changed ? Color.FromArgb(94, 35, 58) : Color.FromArgb(27, 90, 109));
            e.Graphics.FillRectangle(Brushes.Cornsilk, new Rectangle(62, 55, 72, 42));
            e.Graphics.FillRectangle(Changed ? Brushes.DarkOrange : Brushes.DodgerBlue, new Rectangle(66, 61, 22, 23));
            e.Graphics.FillRectangle(Brushes.LightGreen, new Rectangle(310, 152, 58, 44));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084)
            {
                if (HitDelay > 0)
                    Thread.Sleep(HitDelay);
                if (IsCaption)
                {
                    m.Result = new IntPtr(2);
                    return;
                }
            }
            if (IsPointerMessage(m.Msg))
            {
                Log(log, receiver, m);
                if (m.Msg == Down && DownDelay > 0)
                    Thread.Sleep(DownDelay);
                return;
            }
            base.WndProc(ref m);
        }
    }

    static bool IsPointerMessage(int message) => message == Move || message == Down || message == Up ||
        message == Double || message == Wheel || message == Cancel;

    static void Log(string path, string receiver, Message message)
    {
        // Only record the fixture's diagnostic traffic. Real ambient hover messages have no button bit.
        if (message.Msg == Move && (message.WParam.ToInt32() & 1) == 0)
            return;
        if (path == null)
            return;
        var point = Unpack(message.LParam);
        File.AppendAllText(path, string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4}\n",
            receiver, message.Msg, message.WParam.ToInt32(), point.X, point.Y));
    }

    sealed class Record
    {
        public readonly string Receiver;
        public readonly int Message, Flags;
        public readonly System.Drawing.Point Point;
        public Record(string line)
        {
            var columns = line.Split(',');
            Receiver = columns[0];
            Message = int.Parse(columns[1], CultureInfo.InvariantCulture);
            Flags = int.Parse(columns[2], CultureInfo.InvariantCulture);
            Point = new System.Drawing.Point(int.Parse(columns[3], CultureInfo.InvariantCulture), int.Parse(columns[4], CultureInfo.InvariantCulture));
        }
    }

    static System.Drawing.Point Unpack(IntPtr value)
    {
        int bits = unchecked((int)value.ToInt64());
        return new System.Drawing.Point(unchecked((short)(bits & 0xFFFF)), unchecked((short)(bits >> 16)));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;
    }
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out Box value, int size);
    [DllImport("dwmapi")] static extern int DwmFlush();
    [DllImport("user32")] static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] static extern bool LogicalToPhysicalPointForPerMonitorDPI(IntPtr window, ref System.Drawing.Point point);
    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32")] static extern int SetWindowLongW(IntPtr window, int index, int value);
    [DllImport("user32")] static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr window, IntPtr insert, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, int message,
        IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
