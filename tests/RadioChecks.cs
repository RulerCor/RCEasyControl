using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Forms = System.Windows.Forms;

// Build RadioChecks and the existing PrivateRun with build.ps1 -ManagedOnly -TestMain <name>
// -TestSources tests/<name>.cs. Run PrivateRun.exe RadioChecks.exe. No desktop switch is needed.
static class RadioChecks
{
    const string FormsA = "Forms A", FormsB = "Forms B", FormsDisabled = "Forms disabled";
    const string ManualA = "Manual A", ManualB = "Manual B", Ignored = "Manual without handler";
    const string AutoA = "Auto A", AutoB = "Auto B", OtherAuto = "Other auto";
    const string OwnerDrawn = "Owner drawn", MixedAuto = "Mixed auto", DisabledChild = "Disabled child";
    const int Group = 0x20000, Disabled = 0x08000000, Radio = 4, AutoRadio = 9;
    const int GetCheck = 0xF0, SetCheck = 0xF1, CommandMessage = 0x111;
    static readonly CancellationToken NoCancel = CancellationToken.None;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var desktop = new StringBuilder(256);
            Check(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop,
                desktop.Capacity * sizeof(char), out _) &&
                desktop.ToString().StartsWith("RCEasyControl-RangeChecks-", StringComparison.Ordinal),
                "Launch RadioChecks through the existing PrivateRun.exe.");
            if (args.Length == 1 && (args[0] == "forms" || args[0] == "forms-themed" || args[0] == "mixed"))
            {
                Exception failure = null;
                var thread = new Thread(() =>
                {
                    try
                    {
                        RunFixture(formsOnly: args[0] != "mixed", themed: args[0] != "forms");
                    }
                    catch (Exception error) { failure = error; }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                thread.Join();
                if (failure != null)
                    throw failure;
            }
            else
            {
                Check(args.Length == 0, "Usage: PrivateRun.exe RadioChecks.exe");
                using (var fixture = new Fixture("forms"))
                    TestForms(fixture, "System WinForms without visual styles");
                using (var fixture = new Fixture("forms-themed"))
                    TestForms(fixture, "System WinForms with visual styles");
                using (var fixture = new Fixture("mixed"))
                    TestMixed(fixture);
                Console.WriteLine("PASS RadioChecks");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void TestForms(Fixture fixture, string path)
    {
        var session = NewSession(fixture);
        try
        {
            var frame = Read(session);
            Check(frame.View.classic, "System WinForms radios should keep the classic MSAA route.");
            Check(Find(frame, FormsA).name.EndsWith(" [已选]", StringComparison.Ordinal), "Classic selected-state label");
            Check(Desktop.Direct(frame.View, StepFor(frame, FormsB)), "Desktop.Direct for a system WinForms radio");
            RejectUnavailable(session, FormsDisabled);
            var before = fixture.Get("cover");
            Check(before.Covered && before.Focus != IntPtr.Zero, "Fixture must be covered with live child focus.");
            var after = before;
            var times = new List<long>();
            for (int i = 0; i < 8; i++)
            {
                string next = i % 2 == 0 ? FormsB : FormsA;
                string previous = i % 2 == 0 ? FormsA : FormsB;
                frame = Read(session);
                var clock = Stopwatch.StartNew();
                var afterFrame = Select(session, frame, next);
                times.Add(clock.ElapsedMilliseconds);
                after = fixture.Get();
                after.KeptFocus(before);
                Check(after.Checked(next) && !after.Checked(previous) &&
                    after.Events.SequenceEqual(new[] { "notify:" + next, "change:" + previous, "change:" + next, "click:" + next }),
                    "WinForms notification, CheckedChanged and Click receipt: " + string.Join(",", after.Events));
                Check(Find(afterFrame, next).name.EndsWith(" [已选]", StringComparison.Ordinal), "WinForms refreshed selected state");
            }
            Select(session, Read(session), FormsA);
            fixture.Get().Unchanged(after);
            Report(path + " with full occlusion", times);
        }
        finally { session.End(); }
    }

    static void TestMixed(Fixture fixture)
    {
        var session = NewSession(fixture);
        try
        {
            var frame = Read(session);
            Check(!frame.View.classic, "Nested and owner-drawn controls should use the UIA projection.");
            RejectUnavailable(session, OwnerDrawn, accessible: true);
            RejectUnavailable(session, MixedAuto, accessible: true);
            RejectUnavailable(session, DisabledChild);

            var before = fixture.Get("cover");
            Check(before.Covered && before.Focus != IntPtr.Zero, "Fully covered native fixture with focus on its guard");
            Check(Native.IsWindowVisible(fixture.Outside) && !Native.Owns(fixture.Target, fixture.Outside) &&
                !Native.CanDirect(fixture.Target, fixture.Outside, ControlType.RadioButton, "select"),
                "A visible radio in another top-level window of the same process is out of scope.");
            Select(session, Read(session), ManualB);
            var after = fixture.Get();
            after.KeptFocus(before);
            Check(after.Checked(ManualB) && !after.Checked(ManualA) && after.Checked(AutoA) &&
                after.Events.SequenceEqual(new[] { "notify:" + ManualB }),
                "Manual radio must notify its own parent exactly once.");
            Select(session, Read(session), ManualB);
            fixture.Get().Unchanged(after);

            // The application owns a manual radio's state. A notification with no
            // selection receipt is an error and must not cause a retry.
            Reject(() => Select(session, Read(session), Ignored), "无法核实");
            var ignored = fixture.Get();
            ignored.KeptFocus(after);
            Check(!ignored.Checked(Ignored) && ignored.Events.SequenceEqual(new[] { "notify:" + Ignored }),
                "Ignored manual selection must report an ambiguous outcome after one notification.");

            Select(session, Read(session), AutoB);
            var focusedAuto = fixture.Get();
            focusedAuto.KeptFocus(after);
            Check(focusedAuto.Checked(AutoB) && !focusedAuto.Checked(AutoA) && focusedAuto.Checked(OtherAuto) &&
                focusedAuto.Events.SequenceEqual(new[] { "notify:" + AutoB + ":selected" }), "Auto radio with focus on another child");

            before = fixture.Get("blur");
            Check(before.Covered && before.Focus != after.Focus,
                "Expected a covered target with focus outside it during native auto selection.");
            var times = new List<long>();
            for (int i = 0; i < 8; i++)
            {
                string next = i % 2 == 0 ? AutoA : AutoB;
                string previous = i % 2 == 0 ? AutoB : AutoA;
                frame = Read(session);
                var clock = Stopwatch.StartNew();
                Select(session, frame, next);
                times.Add(clock.ElapsedMilliseconds);
                after = fixture.Get();
                after.KeptFocus(before);
                Check(after.Checked(next) && !after.Checked(previous) && after.Checked(OtherAuto) && after.Checked(ManualB) &&
                    after.Events.SequenceEqual(new[] { "notify:" + next + ":selected" }),
                    "Auto selection must be exclusive, limited to its group, and complete before the parent event.");
            }
            Select(session, Read(session), AutoB);
            fixture.Get().Unchanged(after);
            Report("Native auto group while covered and unfocused", times);

            frame = Read(session);
            var inconsistent = StepFor(frame, AutoB);
            after = fixture.Get("multiple");
            bool asked = false;
            Reject(() => Act(session, frame, inconsistent, _ => { asked = true; return true; }), "无法核实");
            Check(!asked, "An inconsistent auto group reached confirmation.");
            fixture.Get().Unchanged(after);
            fixture.Get("restore");

            frame = Read(session);
            var stale = StepFor(frame, ManualA);
            after = fixture.Get("disable");
            Reject(() => Act(session, frame, stale, _ => { asked = true; return true; }), "变动");
            Check(!asked, "A radio disabled since observation reached confirmation.");
            fixture.Get().Unchanged(after);
            fixture.Get("enable");

            frame = Read(session);
            stale = StepFor(frame, ManualA);
            Reject(() => Act(session, frame, stale, _ =>
            {
                after = fixture.Get("replace");
                return true;
            }), "变动");
            fixture.Get().Unchanged(after);

            frame = Read(session);
            stale = StepFor(frame, AutoA);
            Reject(() => Act(session, frame, stale, _ =>
            {
                after = fixture.Get("regroup");
                return true;
            }), "变动");
            fixture.Get().Unchanged(after);
            frame = Read(session);
            Check(!Desktop.Direct(frame.View, StepFor(frame, OwnerDrawn)), "Owner-drawn radio must retain its accessibility route.");
            Console.WriteLine("PASS parent and group scope, disabled, replaced, regrouped, unsupported, notifications, no-op, focus");
        }
        finally { session.End(); }
    }

    static Session NewSession(Fixture fixture) => new Session(fixture.Target, true, false, false, false);
    static Frame Read(Session session) => session.Read(false, false, NoCancel).GetAwaiter().GetResult();
    static Item Find(Frame frame, string name) =>
        frame.View.items.Single(i => i.name == name || i.name == name + " [已选]");
    static Step StepFor(Frame frame, string name) => Desktop.Parse(frame.View, "选择 #" + Find(frame, name).id);

    static Frame Act(Session session, Frame frame, Step step, Func<Review, bool> confirm) =>
        session.Act(frame, step, null, false, review => Task.FromResult(confirm(review)), NoCancel).GetAwaiter().GetResult();

    static Frame Select(Session session, Frame frame, string name)
    {
        var item = Find(frame, name);
        Check(item.kind == "RadioButton" && item.direct && item.op == "select", "Missing native select for " + name);
        bool confirmed = false;
        var after = Act(session, frame, StepFor(frame, name), review =>
        {
            Check(!confirmed && review.Control == item && review.Snapshot == frame, "Review identity for " + name);
            return confirmed = true;
        });
        Check(confirmed && !after.FocusChanged, "Review or foreground changed for " + name);
        return after;
    }

    static void RejectUnavailable(Session session, string name, bool accessible = false)
    {
        var frame = Read(session);
        var item = Find(frame, name);
        Check(!item.direct && (!accessible || item.op == "select"), "Unexpected route for " + name);
        bool asked = false;
        Reject(() => Act(session, frame, new Step { op = "select", id = item.id }, _ => { asked = true; return true; }),
            item.op == "select" ? "已按仅后台要求暂停" : "不匹配");
        Check(!asked, "Unavailable strict action reached confirmation for " + name);
    }

    static void Report(string path, List<long> times)
    {
        times.Sort();
        Console.WriteLine("PASS {0}, n={1}, Session.Act min/median/max {2}/{3:F1}/{4} ms", path,
            times.Count, times.First(), (times[times.Count / 2 - 1] + times[times.Count / 2]) / 2.0, times.Last());
    }

    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }
    static void Reject(Action operation, string reason)
    {
        try
        {
            operation();
        }
        catch (Exception error) when (error.GetType() == typeof(Exception) && error.Message.Contains(reason)) { return; }
        throw new InvalidOperationException("Expected product rejection " + reason);
    }

    sealed class Receipt
    {
        internal readonly IntPtr Focus, Active, Capture;
        internal readonly bool Covered;
        internal readonly string States;
        internal readonly string[] Events;

        internal Receipt(string line)
        {
            var parts = line.Split('|');
            Check(parts.Length == 6, "Invalid fixture receipt: " + line);
            Focus = Handle(parts[0]);
            Active = Handle(parts[1]);
            Capture = Handle(parts[2]);
            Covered = parts[3] == "1";
            States = parts[4];
            Events = parts[5].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        }

        internal bool Checked(string name) => States.Split(',').Contains(name);
        internal void KeptFocus(Receipt before)
        {
            Check(Focus == before.Focus && Active == before.Active && Capture == before.Capture && Covered == before.Covered,
                "Fixture focus, activation, capture or occlusion changed.");
            Check(!Events.Any(e => e.StartsWith("input:", StringComparison.Ordinal)), "Unexpected input or focus event: " + string.Join(",", Events));
        }
        internal void Unchanged(Receipt before)
        {
            KeptFocus(before);
            Check(States == before.States && Events.Length == 0, "Unexpected selection or event: " + string.Join(",", Events));
        }
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        internal readonly Target Target;
        internal readonly IntPtr Outside;

        internal Fixture(string mode)
        {
            using (var self = Process.GetCurrentProcess())
            {
                child = Process.Start(new ProcessStartInfo(self.MainModule.FileName, mode)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true
                });
            }
            try
            {
                var handles = Line().Split(' ');
                Check(handles.Length == 2, "Invalid fixture startup receipt.");
                Target = new Target { H = Handle(handles[0]), Pid = child.Id, Start = Native.Start(child.Id), Title = "Radio fixture", Exe = "RadioChecks" };
                Outside = Handle(handles[1]);
                Target.Check();
            }
            catch { Dispose(); throw; }
        }
        string Line()
        {
            var line = child.StandardOutput.ReadLineAsync();
            Check(line.Wait(6000) && line.Result != null, "No fixture reply.");
            return line.Result;
        }
        internal Receipt Get(string command = "state")
        {
            child.StandardInput.WriteLine(command);
            return new Receipt(Line());
        }
        public void Dispose()
        {
            using (child)
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(1500))
                {
                    child.Kill();
                    child.WaitForExit(1500);
                }
            }
        }
    }

    static IntPtr Handle(string value) => new IntPtr(long.Parse(value, Invariant));
    static bool Checked(IntPtr child) => SendMessage(child, GetCheck, IntPtr.Zero, IntPtr.Zero) == new IntPtr(1);
    static void SetChecked(IntPtr child, bool value) => SendMessage(child, SetCheck, value ? new IntPtr(1) : IntPtr.Zero, IntPtr.Zero);

    static void RunFixture(bool formsOnly, bool themed)
    {
        if (themed)
            Forms.Application.EnableVisualStyles();
        using (var root = new TestForm(false))
        using (var cover = new TestForm(true))
        {
            var pos = new Rectangle(24, 24, 520, 280);
            root.Bounds = cover.Bounds = pos;
            root.Text = "Radio fixture";
            var guard = new Forms.TextBox { Left = 8, Top = 8, Text = "Focus guard" };
            var coverGuard = new Forms.TextBox { Left = 8, Top = 8, Text = "Cover guard" };
            root.Controls.Add(guard);
            cover.Controls.Add(coverGuard);
            var windows = new Dictionary<string, IntPtr>();
            var managed = new Dictionary<string, Forms.RadioButton>();
            var events = new List<string>();
            var childAudits = new List<Audit>();
            void Hook(IntPtr h, Action<Forms.Message> inspect) => childAudits.Add(new Audit(h, inspect));
            void Guard(IntPtr h) => Hook(h, m =>
            {
                if (m.Msg == 7 || m.Msg == 8 || m.Msg == 0x215 || (m.Msg >= 0x200 && m.Msg <= 0x20E) ||
                    (m.Msg >= 0x100 && m.Msg <= 0x109))
                    events.Add("input:" + m.Msg.ToString("X", Invariant));
            });
            void AddManaged(string name, int top, Forms.FlatStyle style, bool selected = false, bool enabled = true)
            {
                var radio = new Forms.RadioButton
                {
                    Text = name,
                    Width = 140,
                    Left = 8,
                    Top = top,
                    FlatStyle = style,
                    Checked = selected,
                    Enabled = enabled
                };
                root.Controls.Add(radio);
                windows.Add(name, radio.Handle);
                managed.Add(name, radio);
                radio.Click += (_, __) => events.Add("click:" + name);
                radio.CheckedChanged += (_, __) => events.Add("change:" + name);
                Guard(radio.Handle);
            }
            IntPtr AddNative(Forms.Control parent, string name, int id, int style, int top)
            {
                var child = CreateWindowEx(0, "Button", name, 0x50010000 | style, 8, top, 160, 24,
                    parent.Handle, new IntPtr(id), IntPtr.Zero, IntPtr.Zero);
                Check(child != IntPtr.Zero, "CreateWindowEx for " + name);
                Guard(child);
                return child;
            }
            var panel = new Forms.Panel { Bounds = new Rectangle(200, 0, 290, 200) };
            if (formsOnly)
            {
                AddManaged(FormsA, 36, Forms.FlatStyle.System, selected: true);
                AddManaged(FormsB, 64, Forms.FlatStyle.System);
                AddManaged(FormsDisabled, 92, Forms.FlatStyle.System, enabled: false);
            }
            else
            {
                root.Controls.Add(panel);
                var disabledPanel = new Forms.Panel { Bounds = new Rectangle(200, 202, 290, 60), Enabled = false };
                root.Controls.Add(disabledPanel);
                AddManaged(OwnerDrawn, 154, Forms.FlatStyle.Standard);
                windows[ManualA] = AddNative(root, ManualA, 101, Group | Radio, 42);
                windows[ManualB] = AddNative(root, ManualB, 102, Radio, 70);
                windows[Ignored] = AddNative(root, Ignored, 103, Group | Radio, 98);
                windows[AutoA] = AddNative(panel, AutoA, 101, Group | AutoRadio, 36);
                windows[AutoB] = AddNative(panel, AutoB, 102, AutoRadio, 64);
                windows[OtherAuto] = AddNative(panel, OtherAuto, 103, Group | AutoRadio, 92);
                windows[MixedAuto] = AddNative(panel, MixedAuto, 104, Group | AutoRadio, 120);
                AddNative(panel, "Unrelated push button", 105, 0, 148);
                windows[DisabledChild] = AddNative(disabledPanel, DisabledChild, 101, Group | AutoRadio, 8);
                foreach (var name in new[] { ManualA, AutoA, OtherAuto })
                    SetChecked(windows[name], true);
            }
            IntPtr outside = AddNative(cover, "Outside radio", 102, Group | AutoRadio, 65);
            Guard(guard.Handle);
            Guard(coverGuard.Handle);
            void Command(Forms.Message message, bool nested)
            {
                if (message.Msg != CommandMessage || (message.WParam.ToInt64() >> 16) != 0)
                    return;
                string name = windows.FirstOrDefault(pair => pair.Value == message.LParam).Key;
                if (name == null)
                    return;
                Check((GetDlgCtrlID(message.LParam) & 0xFFFF) == (int)message.WParam, "BN_CLICKED has an incorrect child id.");
                Check(nested == (name == AutoA || name == AutoB), "BN_CLICKED reached the wrong parent.");
                if (name == ManualA || name == ManualB)
                {
                    SetChecked(windows[ManualA], name == ManualA);
                    SetChecked(windows[ManualB], name == ManualB);
                }
                events.Add("notify:" + name + (nested && Checked(message.LParam) ? ":selected" : ""));
            }
            Hook(root.Handle, m => Command(m, false));
            if (!formsOnly)
                Hook(panel.Handle, m => Command(m, true));
            string Reply(string request)
            {
                if (request != "state")
                    events.Clear();
                switch (request)
                {
                    case "state":
                        break;
                    case "cover":
                        cover.Show();
                        SetActiveWindow(root.Handle);
                        SetFocus(guard.Handle);
                        Check(GetFocus() == guard.Handle, "Could not focus the covered target's guard.");
                        break;
                    case "blur":
                        SetActiveWindow(cover.Handle);
                        SetFocus(coverGuard.Handle);
                        Check(GetFocus() == coverGuard.Handle, "Could not focus the fixture cover guard.");
                        break;
                    case "disable":
                        EnableWindow(windows[ManualA], false);
                        break;
                    case "enable":
                        EnableWindow(windows[ManualA], true);
                        break;
                    case "multiple":
                        SetChecked(windows[AutoA], true);
                        break;
                    case "restore":
                        SetChecked(windows[AutoA], false);
                        break;
                    case "replace":
                        Check(DestroyWindow(windows[ManualA]), "Destroy the old radio HWND.");
                        windows[ManualA] = AddNative(root, ManualA, 101, Group | Radio, 42);
                        break;
                    case "regroup":
                        var child = windows[AutoB];
                        SetWindowLong(child, -16, GetWindowLong(child, -16) | Group);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown fixture command.");
                }
                string changes = string.Join(",", events);
                events.Clear();
                var sample = new Point(pos.Left + (formsOnly ? 28 : 228), pos.Top + 78);
                bool covered = cover.Visible && Native.GetAncestor(WindowFromPoint(sample), 2) == cover.Handle;
                var selected = windows.Where(pair => managed.TryGetValue(pair.Key, out var radio) ? radio.Checked : Checked(pair.Value));
                return string.Join("|", GetFocus().ToInt64(), GetActiveWindow().ToInt64(), GetCapture().ToInt64(),
                    covered ? "1" : "0", string.Join(",", selected.Select(pair => pair.Key)), changes);
            }
            root.Shown += (_, __) =>
            {
                SetActiveWindow(root.Handle);
                guard.Focus();
                events.Clear();
                Console.WriteLine("{0} {1}", root.Handle.ToInt64(), outside.ToInt64());
                _ = Task.Run(() =>
                {
                    try
                    {
                        string request;
                        while ((request = Console.ReadLine()) != null)
                        {
                            string captured = request;
                            Console.WriteLine(root.Invoke(new Func<string>(() => Reply(captured))));
                        }
                    }
                    catch (Exception error) { Console.WriteLine("Fixture error: " + error.GetBaseException().Message); }
                    finally { if (!root.IsDisposed) root.BeginInvoke(new Action(root.Close)); }
                });
            };
            Forms.Application.Run(root);
            GC.KeepAlive(childAudits);
        }
    }

    sealed class TestForm : Forms.Form
    {
        readonly bool cover;
        internal TestForm(bool cover)
        {
            this.cover = cover;
            AutoScaleMode = Forms.AutoScaleMode.None;
            FormBorderStyle = Forms.FormBorderStyle.None;
            StartPosition = Forms.FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = cover;
        }
        protected override bool ShowWithoutActivation => cover;
    }

    sealed class Audit : Forms.NativeWindow
    {
        readonly Action<Forms.Message> inspect;
        internal Audit(IntPtr h, Action<Forms.Message> inspect)
        {
            this.inspect = inspect;
            AssignHandle(h);
        }
        protected override void WndProc(ref Forms.Message message)
        {
            inspect(message);
            base.WndProc(ref message);
        }
    }

    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr h, int index,
        StringBuilder value, int length, out int needed);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr id, IntPtr instance, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32")] static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32")] static extern bool EnableWindow(IntPtr h, bool enable);
    [DllImport("user32")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetFocus();
    [DllImport("user32")] static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetActiveWindow();
    [DllImport("user32")] static extern IntPtr SetActiveWindow(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetCapture();
    [DllImport("user32")] static extern IntPtr WindowFromPoint(Point point);
}
