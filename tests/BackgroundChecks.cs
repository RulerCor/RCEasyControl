using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Color = System.Drawing.Color;

// Build with build.ps1 -TestMain BackgroundChecks -TestSources tests/BackgroundChecks.cs
// Run on the input desktop. Exit 0 = pass, 1 = failure, 2 = usage, 3 = desktop interference.
// --screenshot <new PNG path> implies --require-capture. All captured content is fixture-owned.
static class BackgroundChecks
{
    const int Rounds = 25, MaxPairs = 32, Width = 248, Height = 120, PartialWidth = 154;
    const int SetText = 0x000C, ButtonClick = 0x00F5, NoActivate = 0x0010, NoOwnerZOrder = 0x0200;
    const int NoMove = 0x0002, NoSize = 0x0001, NoZOrder = 0x0004;
    const string ButtonName = "Measure", CheckName = "Marker", ResultPrefix = "Measured ";
    static readonly Rectangle LeftSwatch = new Rectangle(13, 93, 38, 18);
    static readonly Rectangle RightSwatch = new Rectangle(194, 93, 38, 18);
    static readonly Color LeftColor = Color.FromArgb(37, 185, 104);
    static readonly Color OnColor = Color.FromArgb(242, 188, 56);
    static readonly Color OffColor = Color.FromArgb(61, 126, 228);
    static readonly Color CoverColor = Color.FromArgb(226, 51, 152);
    static readonly Point[] ControlCenters = { new Point(72, 19), new Point(72, 47), new Point(72, 76) };

    enum Coverage
    {
        Open, Partial, Full
    }

    sealed class DesktopInterference : Exception
    {
        internal DesktopInterference(string message) : base(message) { }
    }

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        try
        {
            if (args.Length == 3 && args[0] == "--fixture")
            {
                Require(Console.ReadLine() == "show", "Missing fixture startup command.");
                int x = int.Parse(args[1], CultureInfo.InvariantCulture);
                int y = int.Parse(args[2], CultureInfo.InvariantCulture);
                var ui = new Thread(() =>
                {
                    try
                    {
                        RunFixture(new Point(x, y));
                    }
                    catch (Exception error) { Console.WriteLine("error " + error.Message); }
                });
                ui.SetApartmentState(ApartmentState.STA);
                ui.Start();
                ui.Join();
                return 0;
            }
            bool requireCapture = false;
            string screenshot = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--require-capture" && !requireCapture)
                    requireCapture = true;
                else if (args[i] == "--screenshot" && screenshot == null && i + 1 < args.Length)
                    screenshot = Path.GetFullPath(args[++i]);
                else
                {
                    Console.Error.WriteLine("Usage: BackgroundChecks.exe [--require-capture] [--screenshot <new PNG path>]");
                    return 2;
                }
            }
            if (screenshot != null)
            {
                Require(Directory.Exists(Path.GetDirectoryName(screenshot)) && !File.Exists(screenshot),
                    "The screenshot needs an existing directory and a new filename.");
            }
            CheckInputDesktop();
            byte[] png = Run(requireCapture || screenshot != null, screenshot != null);
            if (screenshot != null)
            {
                using (var file = new FileStream(screenshot, FileMode.CreateNew, FileAccess.Write))
                    file.Write(png, 0, png.Length);
            }
            Console.WriteLine("PASS background window checks");
            return 0;
        }
        catch (DesktopInterference error)
        {
            Console.Error.WriteLine("INCONCLUSIVE " + error.Message);
            return 3;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL " + error);
            return 1;
        }
    }

    // Other applications can own a topmost surface in one corner. Try another
    // position only before the first check. During the benchmark any external
    // interference still invalidates the trial.
    static FixtureProcess StartUnobscured(Process parent)
    {
        foreach (var location in Corners())
        {
            var attempt = new FixtureProcess(parent, location);
            try
            {
                Require(DwmFlush() == 0, "DWM could not synchronize fixture startup.");
                attempt.VerifyCover(Coverage.Open);
                return attempt;
            }
            catch (DesktopInterference)
            {
                attempt.Dispose();
                Console.WriteLine("Fixture corner unavailable before start. Trying another location.");
            }
            catch
            {
                attempt.Dispose();
                throw;
            }
        }
        throw new DesktopInterference("No unobscured test corner clear of the cursor.");
    }

    static byte[] Run(bool requireCapture, bool keepPng)
    {
        using (var self = Process.GetCurrentProcess())
        using (var fixture = StartUnobscured(self))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var desktop = fixture.Monitor;
            var session = new Session(fixture.Target, strict: true, picture: true, ocr: false, points: false);
            var token = deadline.Token;
            var expected = new ExpectedState();
            try
            {
                desktop.Mark();
                fixture.VerifyCover(Coverage.Open);
                fixture.VerifyState("", expected);
                foreach (var mode in new[] { Coverage.Partial, Coverage.Full })
                {
                    fixture.PlaceCover(mode);
                    RunCovered(mode, session, fixture, expected, desktop, self, token);
                }
                byte[] png = Capture(session, fixture, expected, desktop, token, requireCapture, keepPng);
                CheckMinimized(session, fixture, expected, desktop, token);
                CheckInputDesktop();
                var finish = desktop.Mark();
                Console.WriteLine("Desktop samples {0}, external foreground transitions {1}, cursor transitions {2}, unavailable readings {3}.",
                    finish.Samples, finish.Foreground, finish.Cursor, finish.Unavailable);
                return png;
            }
            finally
            {
                session.End();
            }
        }
    }

    sealed class ExpectedState
    {
        internal string Text = "", Result = "";
        internal bool Checked;
        internal int Serial;
    }

    static void RunCovered(Coverage mode, Session session, FixtureProcess fixture, ExpectedState expected,
        DesktopMonitor desktop, Process self, CancellationToken token)
    {
        string stage = mode.ToString();
        fixture.VerifyCover(mode);
        // One warm-up pair exercises both routes before timing.
        RunBatch(mode, false, session, fixture, expected, desktop, token);
        RunBatch(mode, true, session, fixture, expected, desktop, token);
        var two = new List<double>();
        var three = new List<double>();
        var runnerStart = new Footprint(self);
        var targetStart = new Footprint(fixture.Process);
        var watch = Stopwatch.StartNew();
        var previous = desktop.Mark();
        int outside = 0;
        for (int pair = 0; pair < MaxPairs && two.Count < Rounds; pair++)
        {
            double a = RunBatch(mode, false, session, fixture, expected, desktop, token);
            double b = RunBatch(mode, true, session, fixture, expected, desktop, token);
            var now = desktop.Mark();
            if (now.AmbientChanged(previous))
            {
                outside++;
                two.Clear();
                three.Clear();
                runnerStart = new Footprint(self);
                targetStart = new Footprint(fixture.Process);
                watch.Restart();
            }
            else
            {
                two.Add(a);
                three.Add(b);
            }
            previous = now;
        }
        if (two.Count != Rounds)
            throw new DesktopInterference(stage + " has only " + two.Count + " consecutive stable pairs after " +
                MaxPairs + " pairs. " + outside + " pairs had external foreground, cursor or missing readings.");
        double wall = watch.Elapsed.TotalMilliseconds;
        Console.WriteLine("PASS {0} cover, {1} consecutive stable pairs, {2} environmentally unstable pairs.",
            stage, two.Count, outside);
        ReportLatency(stage + " 2-step", two);
        ReportLatency(stage + " 3-step", three);
        ReportFootprint("runner", runnerStart, new Footprint(self), wall);
        ReportFootprint("fixture (target and cover)", targetStart, new Footprint(fixture.Process), wall);
    }

    static double RunBatch(Coverage mode, bool toggle, Session session, FixtureProcess fixture,
        ExpectedState expected, DesktopMonitor desktop, CancellationToken token)
    {
        fixture.VerifyCover(mode);
        desktop.Mark();
        var observed = session.Read(false, false, token).GetAwaiter().GetResult();
        string payload = "Check " + (++expected.Serial).ToString("D4", CultureInfo.InvariantCulture);
        var steps = Steps(observed, payload, toggle);
        int confirmations = 0;
        var time = Stopwatch.StartNew();
        var result = session.Batch(observed, steps, false, false, false, review =>
        {
            desktop.Mark();
            confirmations++;
            return Task.FromResult(true);
        }, token).GetAwaiter().GetResult();
        double ms = time.Elapsed.TotalMilliseconds;
        desktop.Mark();
        expected.Text = payload;
        expected.Result = ResultPrefix + payload;
        if (toggle)
            expected.Checked = !expected.Checked;
        fixture.VerifyState(toggle ? "EeBbTt" : "EeBb", expected);
        fixture.VerifyCover(mode);
        Require(confirmations == 1 && !result.FocusChanged && result.Has(expected.Result),
            mode + " batch " + expected.Serial + " returned an invalid product observation.");
        return ms;
    }

    static Step[] Steps(Frame frame, string text, bool toggle)
    {
        Item edit = frame.View.items.Single(i => i.op == "set");
        Item button = frame.View.items.Single(i => i.op == "press" && i.name == ButtonName);
        Item check = frame.View.items.Single(i => i.op == "toggle" && i.name.StartsWith(CheckName + " ", StringComparison.Ordinal));
        Require(edit.direct && button.direct && check.direct, "Fixture controls lack directed message routes.");
        var steps = new List<Step> {
            new Step { id = edit.id, op = edit.op, text = text },
            new Step { id = button.id, op = button.op }
        };
        if (toggle)
            steps.Add(new Step { id = check.id, op = check.op });
        return steps.ToArray();
    }

    static byte[] Capture(Session session, FixtureProcess fixture, ExpectedState expected, DesktopMonitor desktop,
        CancellationToken token, bool required, bool keepPng)
    {
        fixture.PlaceCover(Coverage.Open);
        fixture.VerifyCover(Coverage.Open);
        Frame exposed;
        try
        {
            exposed = session.Read(true, false, token, allowPoint: false).GetAwaiter().GetResult();
        }
        catch (Exception error) when (!required &&
            (error.Message.StartsWith("缺少单窗口画面组件", StringComparison.Ordinal) ||
             error.Message.StartsWith("无法取得单窗口画面 (0x", StringComparison.Ordinal)))
        {
            Console.WriteLine("SKIP WGC did not capture even the exposed fixture. " + error.Message);
            return null;
        }
        VerifyImage(exposed, fixture, expected.Checked);
        fixture.PlaceCover(Coverage.Full);
        fixture.VerifyCover(Coverage.Full);
        // Change the right swatch while covered. An old exposed frame cannot pass both pixel checks.
        RunBatch(Coverage.Full, true, session, fixture, expected, desktop, token);
        var before = desktop.Mark();
        var timer = Stopwatch.StartNew();
        var covered = session.Read(true, false, token, allowPoint: false).GetAwaiter().GetResult();
        double ms = timer.Elapsed.TotalMilliseconds;
        fixture.VerifyCover(Coverage.Full);
        VerifyImage(covered, fixture, expected.Checked);
        if (desktop.Mark().AmbientChanged(before))
            throw new DesktopInterference("Foreground or cursor readings changed during covered capture.");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "PASS full-cover WGC {0}x{1}, two target swatches including changed state, {2:F2} ms.",
            covered.View.image.PixelWidth, covered.View.image.PixelHeight, ms));
        return keepPng ? Native.Encode(covered.View.image, png: true) : null;
    }

    static void VerifyImage(Frame frame, FixtureProcess fixture, bool checkedState)
    {
        var image = frame.View.image;
        Require(image != null && image.IsFrozen && image.Format == PixelFormats.Bgra32 &&
            image.PixelWidth == Width && image.PixelHeight == Height &&
            frame.Bounds.X == fixture.Location.X && frame.Bounds.Y == fixture.Location.Y &&
            frame.Bounds.Width == Width && frame.Bounds.Height == Height, "Capture geometry or format differs from the fixture.");
        CheckSwatch(image, LeftSwatch, LeftColor);
        CheckSwatch(image, RightSwatch, checkedState ? OnColor : OffColor);
    }

    static void CheckSwatch(BitmapSource image, Rectangle swatch, Color expected)
    {
        var center = Center(swatch);
        var pixels = new byte[36];
        image.CopyPixels(new System.Windows.Int32Rect(center.X - 1, center.Y - 1, 3, 3), pixels, 12, 0);
        const int tolerance = 12;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Require(Math.Abs(pixels[i] - expected.B) <= tolerance && Math.Abs(pixels[i + 1] - expected.G) <= tolerance &&
                Math.Abs(pixels[i + 2] - expected.R) <= tolerance,
                "Window capture lacks the expected fixture swatch or returned occluder pixels.");
        }
    }

    static void CheckMinimized(Session session, FixtureProcess fixture, ExpectedState expected,
        DesktopMonitor desktop, CancellationToken token)
    {
        fixture.PlaceCover(Coverage.Open);
        var initial = session.Read(false, false, token).GetAwaiter().GetResult();
        var stale = Steps(initial, "Minimized test", true);
        desktop.Mark();
        fixture.Command("minimize");
        Require(Native.IsIconic(fixture.Target.H), "Fixture did not minimize.");
        RejectMinimized(() => session.Batch(initial, stale, false, false, false, _ => Task.FromResult(true), token)
            .GetAwaiter().GetResult());
        RejectMinimized(() => session.Read(false, false, token).GetAwaiter().GetResult());
        Require(Native.IsIconic(fixture.Target.H), "An operation restored the minimized fixture.");
        fixture.VerifyState("", expected);
        desktop.Mark();
        Console.WriteLine("PASS minimized fixture rejects batch and read, zero delivered actions");
    }

    static void RejectMinimized(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error.Message.Contains("最小化")) { return; }
        throw new InvalidOperationException("Expected the minimized-window rejection.");
    }

    readonly struct Footprint
    {
        internal readonly double CpuMs;
        internal readonly long WorkingSet, Private;
        internal Footprint(Process p)
        {
            p.Refresh();
            CpuMs = p.TotalProcessorTime.TotalMilliseconds;
            WorkingSet = p.WorkingSet64;
            Private = p.PrivateMemorySize64;
        }
    }

    static void ReportFootprint(string role, Footprint start, Footprint end, double wallMs)
    {
        const double mib = 1024 * 1024;
        double cpu = end.CpuMs - start.CpuMs;
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "  {0} CPU {1:F1} ms / {2:F1} ms wall ({3:F1}% of one core), working set {4:F1} -> {5:F1} MiB, private {6:F1} -> {7:F1} MiB",
            role, cpu, wallMs, 100 * cpu / wallMs, start.WorkingSet / mib, end.WorkingSet / mib, start.Private / mib, end.Private / mib));
    }

    static void ReportLatency(string name, List<double> values)
    {
        values.Sort();
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0}: P50 {1:F2} ms, P95 {2:F2} ms",
            name, values[(int)Math.Ceiling(.50 * values.Count) - 1], values[(int)Math.Ceiling(.95 * values.Count) - 1]));
    }

    readonly struct Readings
    {
        internal readonly int Samples, Foreground, Cursor, Unavailable;
        internal Readings(int samples, int foreground, int cursor, int unavailable)
        {
            Samples = samples;
            Foreground = foreground;
            Cursor = cursor;
            Unavailable = unavailable;
        }
        internal bool AmbientChanged(Readings previous) =>
            Foreground != previous.Foreground || Cursor != previous.Cursor || Unavailable != previous.Unavailable;
    }

    // Read-only and sampled. Never records handles or cursor coordinates outside this monitor.
    sealed class DesktopMonitor : IDisposable
    {
        readonly object gate = new object();
        readonly ManualResetEventSlim stop = new ManualResetEventSlim();
        readonly Thread sampler;
        readonly int fixturePid;
        IntPtr foreground;
        Point cursor;
        bool cursorKnown, fixtureActivated;
        int samples, foregroundChanges, cursorChanges, unavailable;

        internal DesktopMonitor(int fixturePid)
        {
            this.fixturePid = fixturePid;
            sampler = new Thread(() =>
            {
                do
                {
                    lock (gate)
                        Sample();
                } while (!stop.Wait(5));
            })
            {
                IsBackground = true
            };
            sampler.Start();
        }

        void Sample()
        {
            var current = Native.GetForegroundWindow();
            if (current == IntPtr.Zero)
                unavailable++;
            else
            {
                if (foreground != IntPtr.Zero && foreground != current)
                    foregroundChanges++;
                if (current != foreground && Owner(current) == fixturePid)
                    fixtureActivated = true;
            }
            foreground = current;
            bool known = Native.GetCursorPos(out var position);
            if (!known)
                unavailable++;
            else if (cursorKnown && cursor != position)
                cursorChanges++;
            cursor = position;
            cursorKnown = known;
            samples++;
        }

        internal Readings Mark()
        {
            lock (gate)
            {
                Sample();
                Require(!fixtureActivated, "A window owned by the fixture process obtained the foreground.");
                return new Readings(samples, foregroundChanges, cursorChanges, unavailable);
            }
        }

        public void Dispose()
        {
            stop.Set();
            sampler.Join();
            stop.Dispose();
        }
    }

    sealed class FixtureProcess : IDisposable
    {
        internal readonly Process Process;
        internal readonly Target Target;
        internal readonly Point Location;
        internal readonly DesktopMonitor Monitor;
        readonly IntPtr cover;

        internal FixtureProcess(Process parent, Point location)
        {
            Location = location;
            var options = new ProcessStartInfo(parent.MainModule.FileName,
                string.Format(CultureInfo.InvariantCulture, "--fixture {0} {1}", location.X, location.Y))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            };
            Process = Process.Start(options);
            try
            {
                Require(Process.Id != parent.Id && Process.SessionId == parent.SessionId, "Fixture must use a separate process in the same session.");
                Monitor = new DesktopMonitor(Process.Id);
                Monitor.Mark();
                var ready = Exchange("show").Split(' ');
                Require(ready.Length == 3 && ready[0] == "ready", "Fixture readiness response was invalid.");
                var window = new IntPtr(long.Parse(ready[1], CultureInfo.InvariantCulture));
                cover = new IntPtr(long.Parse(ready[2], CultureInfo.InvariantCulture));
                Require(window != cover && Owner(window) == Process.Id && Owner(cover) == Process.Id, "Fixture HWND ownership mismatch.");
                Target = new Target
                {
                    H = window,
                    Pid = Process.Id,
                    Start = Native.Start(Process.Id),
                    Title = "RCEasyControl background fixture",
                    Exe = nameof(BackgroundChecks)
                };
                Target.Check();
                Monitor.Mark();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        string ReadLine()
        {
            var read = Process.StandardOutput.ReadLineAsync();
            Require(read.Wait(5000), "Fixture response timed out.");
            string reply = read.GetAwaiter().GetResult();
            Require(reply != null && !reply.StartsWith("error ", StringComparison.Ordinal), reply ?? "Fixture pipe closed.");
            return reply;
        }

        string Exchange(string command)
        {
            Process.StandardInput.WriteLine(command);
            return ReadLine();
        }

        internal void Command(string command)
        {
            Require(Exchange(command) == "ok", "Fixture rejected " + command + ".");
        }

        internal void PlaceCover(Coverage mode)
        {
            Command(mode.ToString());
            // Wait for presentation once at each geometry transition, not in the timed batch.
            Require(DwmFlush() == 0, "DWM could not synchronize fixture presentation.");
        }

        internal void VerifyState(string audit, ExpectedState expected)
        {
            string reply = Exchange("state");
            string wanted = audit + "|" + expected.Text + "|" + expected.Result + "|" + (expected.Checked ? "1" : "0");
            Require(reply == wanted, "Fixture receipt mismatch. Expected " + wanted + ", got " + reply + ".");
        }

        internal void VerifyCover(Coverage mode)
        {
            var target = BoundsOf(Target.H);
            Require(target == new Rectangle(Location, new Size(Width, Height)), "Target moved or changed size.");
            bool visible = Native.IsWindowVisible(cover);
            Require(visible == (mode != Coverage.Open), "Cover visibility differs from the test case.");
            if (visible)
            {
                var overlay = BoundsOf(cover);
                int width = mode == Coverage.Partial ? PartialWidth : Width;
                Require(Rectangle.Intersect(target, overlay) == new Rectangle(Location, new Size(width, Height)),
                    "Target and cover do not intersect as requested.");
            }
            var left = visible ? cover : Target.H;
            var right = mode == Coverage.Full ? cover : Target.H;
            foreach (var point in ControlCenters)
                VerifyHit(point, left);
            VerifyHit(Center(LeftSwatch), left);
            VerifyHit(Center(RightSwatch), right);
            foreach (int y in new[] { 5, Height - 6 })
            {
                VerifyHit(new Point(5, y), left);
                VerifyHit(new Point(Width - 6, y), right);
            }
        }

        void VerifyHit(Point relative, IntPtr expected)
        {
            relative.Offset(Location);
            var hit = Native.GetAncestor(WindowFromPoint(relative), 2);
            if (hit == expected)
                return;
            if (hit != Target.H && hit != cover)
                throw new DesktopInterference("Another surface obscured the fixture or the input desktop changed.");
            throw new InvalidOperationException("Fixture hit-test order differs from its intended coverage.");
        }

        public void Dispose()
        {
            try
            {
                Process.StandardInput.Close();
                if (!Process.WaitForExit(1500))
                {
                    Process.Kill();
                    Process.WaitForExit(1500);
                }
            }
            finally
            {
                Monitor?.Dispose();
                Process.Dispose();
            }
        }
    }

    static void RunFixture(Point location)
    {
        CheckInputDesktop();
        Forms.Application.EnableVisualStyles();
        Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException);
        var audit = new StringBuilder();
        using (var target = new TargetForm())
        using (var cover = new QuietForm { BackColor = CoverColor })
        using (var lifetime = new Forms.Timer { Interval = 36000 })
        {
            target.Text = "RCEasyControl background fixture";
            cover.Text = "RCEasyControl background checks cover";
            target.Bounds = new Rectangle(location, new Size(Width, Height));
            cover.Bounds = new Rectangle(location, new Size(PartialWidth, Height));
            var edit = new AuditedEdit { AccessibleName = "Sample value", Bounds = new Rectangle(8, 8, 128, 24) };
            var button = new AuditedButton { Text = ButtonName, Bounds = new Rectangle(8, 35, 128, 25) };
            var check = new AuditedCheck { Text = CheckName, Bounds = new Rectangle(8, 64, 128, 24) };
            var result = new Forms.Label { ForeColor = Color.White, AutoSize = false, Bounds = new Rectangle(159, 8, 85, 64) };
            target.Controls.AddRange(new Forms.Control[] { edit, button, check, result });
            target.Shown += (shown, args) =>
            {
                edit.Received = () => audit.Append('E');
                button.Received = () => audit.Append('B');
                check.Received = () => audit.Append('T');
                edit.TextChanged += (sender, e) => audit.Append('e');
                button.Click += (sender, e) =>
                {
                    audit.Append('b');
                    result.Text = ResultPrefix + edit.Text;
                };
                check.CheckedChanged += (sender, e) =>
                {
                    audit.Append('t');
                    target.MarkerOn = check.Checked;
                    target.Invalidate(RightSwatch);
                };
                lifetime.Start();
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "ready {0} {1}", target.Handle.ToInt64(), cover.Handle.ToInt64()));
                _ = Task.Run(() => ServeFixture(target, command =>
                {
                    Require(!target.SawForeground && !cover.SawForeground, "A fixture window obtained the foreground.");
                    switch (command)
                    {
                        case "state":
                            target.Update();
                            string state = audit + "|" + edit.Text + "|" + result.Text + "|" + (check.Checked ? "1" : "0");
                            audit.Clear();
                            return state;
                        case "Open":
                            cover.Hide();
                            break;
                        case "Partial":
                        case "Full":
                            int width = command == "Partial" ? PartialWidth : Width;
                            Require(SetWindowPos(cover.Handle, IntPtr.Zero, location.X, location.Y, width, Height,
                                NoActivate | NoOwnerZOrder | NoZOrder), "Could not size the fixture cover.");
                            if (!cover.Visible)
                                cover.Show();
                            // Reorder only the fixture HWNDs within their ordinary Z-order band.
                            Require(SetWindowPos(target.Handle, cover.Handle, 0, 0, 0, 0,
                                NoActivate | NoOwnerZOrder | NoMove | NoSize), "Could not place the target behind the cover.");
                            cover.Update();
                            break;
                        case "minimize":
                            Native.ShowWindow(target.Handle, 7); // SW_SHOWMINNOACTIVE
                            break;
                        default:
                            return "error Unknown fixture command.";
                    }
                    target.Update();
                    return "ok";
                }));
            };
            lifetime.Tick += (_, __) => target.Close();
            Forms.Application.Run(target);
        }
    }

    static void ServeFixture(Forms.Form target, Func<string, string> command)
    {
        try
        {
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                string request = line;
                Console.WriteLine(target.Invoke(new Func<string>(() => command(request))));
            }
        }
        catch (Exception error)
        {
            Console.WriteLine("error " + error.GetBaseException().Message);
        }
        finally
        {
            if (!target.IsDisposed)
                target.BeginInvoke((Action)target.Close);
        }
    }

    class QuietForm : Forms.Form
    {
        internal bool SawForeground;
        internal QuietForm()
        {
            AutoScaleMode = Forms.AutoScaleMode.None;
            FormBorderStyle = Forms.FormBorderStyle.None;
            StartPosition = Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
        }
        protected override bool ShowWithoutActivation => true;
        protected override void WndProc(ref Forms.Message message)
        {
            // The actual foreground read supplements sampling at the controller.
            if ((message.Msg == 0x0006 || message.Msg == 0x001C) && Native.GetForegroundWindow() == message.HWnd)
                SawForeground = true;
            base.WndProc(ref message);
        }
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return parameters;
            }
        }
    }

    sealed class TargetForm : QuietForm
    {
        internal bool MarkerOn;
        internal TargetForm()
        {
            BackColor = Color.FromArgb(22, 25, 38);
            DoubleBuffered = true;
        }
        protected override void OnPaint(Forms.PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var left = new SolidBrush(LeftColor))
            using (var right = new SolidBrush(MarkerOn ? OnColor : OffColor))
            {
                e.Graphics.FillRectangle(left, LeftSwatch);
                e.Graphics.FillRectangle(right, RightSwatch);
            }
        }
    }

    sealed class AuditedEdit : Forms.TextBox
    {
        internal Action Received;
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == SetText)
                Received?.Invoke();
            base.WndProc(ref message);
        }
    }

    sealed class AuditedButton : Forms.Button
    {
        internal Action Received;
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == ButtonClick)
                Received?.Invoke();
            base.WndProc(ref message);
        }
    }

    sealed class AuditedCheck : Forms.CheckBox
    {
        internal Action Received;
        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == ButtonClick)
                Received?.Invoke();
            base.WndProc(ref message);
        }
    }

    static IEnumerable<Point> Corners()
    {
        var work = Forms.Screen.PrimaryScreen.WorkingArea;
        const int inset = 12;
        Require(work.Width >= Width + 2 * inset && work.Height >= Height + 2 * inset, "The work area is too small.");
        if (!Native.GetCursorPos(out var cursor))
            throw new DesktopInterference("Cursor position is unavailable.");
        foreach (int y in new[] { work.Bottom - Height - inset, work.Top + inset })
        {
            foreach (int x in new[] { work.Right - Width - inset, work.Left + inset })
            {
                var rect = new Rectangle(x, y, Width, Height);
                if (!Rectangle.Inflate(rect, inset, inset).Contains(cursor))
                    yield return rect.Location;
            }
        }
    }

    static Point Center(Rectangle r) => new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);

    static Rectangle BoundsOf(IntPtr hwnd)
    {
        Require(GetWindowRect(hwnd, out var r), "Could not read fixture window geometry.");
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    static int Owner(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out int pid);
        return pid;
    }

    static void CheckInputDesktop()
    {
        using (var self = Process.GetCurrentProcess())
        {
            if (!Environment.UserInteractive || self.SessionId == 0)
                throw new DesktopInterference("An interactive Windows session is required.");
        }
        var input = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (input == IntPtr.Zero)
            throw new DesktopInterference("The input desktop is unavailable.");
        try
        {
            string current = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
            if (!string.Equals(current, DesktopName(input), StringComparison.OrdinalIgnoreCase))
                throw new DesktopInterference("The runner and fixtures must use the current input desktop.");
        }
        finally
        {
            CloseDesktop(input);
        }
    }

    static string DesktopName(IntPtr desktop)
    {
        var name = new StringBuilder(256);
        if (!GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _))
            throw new DesktopInterference("Desktop identity cannot be read.");
        return name.ToString();
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WinRect
    {
        internal int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out WinRect rect);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int width, int height, int flags);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder data, int size, out int needed);
}
