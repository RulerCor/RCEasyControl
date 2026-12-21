using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

// Test entry point for mcp-checks.cjs --delta-exe. Only grants the window created here.
static class DeltaChecks
{
    [MTAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        var supported = new[] { "steady", "updates", "structure", "oversized", "switch", "stop", "expired" };
        if (args.Length != 1 || !supported.Contains(args[0]))
            return 2;
        var ready = new TaskCompletionSource<PracticeWindow>();
        var ui = new Thread(() =>
        {
            try
            {
                using (var window = new PracticeWindow())
                {
                    window.Shown += (sender, e) => ready.TrySetResult(window);
                    Forms.Application.Run(window);
                }
            }
            catch (Exception error) { ready.TrySetException(error); }
        })
        {
            IsBackground = true,
            Name = "Delta practice UI"
        };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        try
        {
            if (!ready.Task.Wait(7000))
                throw new TimeoutException("Delta practice window did not open.");
            var fixture = ready.Task.GetAwaiter().GetResult();
            try
            {
                new Mcp(new Host(fixture, args[0])).Serve();
            }
            finally { fixture.BeginInvoke((Action)fixture.Close); }
            if (!ui.Join(4000))
                throw new TimeoutException("Delta practice window did not close.");
            Event(new
            {
                kind = "exit"
            });
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static void Event(object data) => Console.Error.WriteLine("fixture " + Json.Dump(data));

    sealed class PracticeWindow : Forms.Form
    {
        readonly Forms.Label status;
        readonly Forms.Button apply;
        Forms.Label added;
        public PracticeWindow()
        {
            Text = "RCEasyControl delta practice";
            ClientSize = new Size(800, 600);
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            Location = new Point(12, 12);
            apply = new Forms.Button { Text = "Apply practice change", Location = new Point(12, 12), Width = 160 };
            status = new Forms.Label { Text = "Revision 0", Location = new Point(190, 17), AutoSize = true };
            apply.Click += (sender, e) => status.Text = "Practice change applied";
            Controls.Add(apply);
            Controls.Add(status);
            AddRows(0, 84);
        }
        protected override bool ShowWithoutActivation => true;

        void AddRows(int first, int end)
        {
            SuspendLayout();
            for (int i = first; i < end; i++)
            {
                Controls.Add(new Forms.Label
                {
                    Text = "示例读数 " + i.ToString("D3") + " — practice reading",
                    Location = new Point(12 + i % 8 * 98, 47 + i / 8 * 16),
                    Width = 96,
                    Height = 16
                });
            }
            ResumeLayout();
        }
        public void Advance(string mode, int report)
        {
            if (mode == "updates")
                status.Text = "Revision " + report;
            if (mode == "structure")
            {
                if (report == 1)
                    Controls.SetChildIndex(apply, 2);
                if (report == 2)
                {
                    added = new Forms.Label { Text = "New practice row", Location = new Point(16, 575), AutoSize = true };
                    Controls.Add(added);
                }
                if (report == 3)
                    added.Dispose();
            }
            if (mode == "oversized" && report == 1)
                AddRows(84, 248);
        }
    }

    sealed class Host : IWindowHost
    {
        readonly PracticeWindow fixture;
        readonly string mode;
        readonly Target target;
        readonly object gate = new object();
        volatile Session current;
        Session retired;
        int reports;
        public Host(PracticeWindow fixture, string mode)
        {
            this.fixture = fixture;
            this.mode = mode;
            var handle = (IntPtr)fixture.Invoke((Func<IntPtr>)(() => fixture.Handle));
            using (var process = Process.GetCurrentProcess())
            {
                target = new Target
                {
                    H = handle,
                    Pid = process.Id,
                    Start = process.StartTime.ToUniversalTime().Ticks,
                    Exe = "DeltaChecks",
                    Title = "RCEasyControl delta practice"
                };
            }
            target.Check();
        }
        public Session Current => current;
        Session NewScope() => new Session(target, true, false, false, false);
        public Task<Session> Grant(CancellationToken ct)
        {
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                target.Check();
                if (current == null)
                    current = NewScope();
                return Task.FromResult(current);
            }
        }
        public Task<bool> Review(Session scope, Review action, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(scope == current && scope.Target == target && action.Control?.name == "Apply practice change");
        }
        public void Report(Session scope, Frame frame, string message)
        {
            Desktop.Require(scope == current && frame.View.target == target, "Report escaped the fixture scope.");
            int report = ++reports;
            fixture.Invoke((Action)(() => fixture.Advance(mode, report)));
            if (mode == "expired" && report == 1)
                frame.View.created = DateTime.UtcNow.AddMinutes(-3);
            Event(new
            {
                kind = "report",
                report
            });
            if (mode == "switch" && report == 2)
            {
                lock (gate)
                {
                    retired = current;
                    current = NewScope();
                }
            }
            if (mode == "stop" && report == 2 && !scope.Token.WaitHandle.WaitOne(7000))
                throw new TimeoutException("Expected stop during delta response.");
        }
        public void Stop()
        {
            lock (gate)
            {
                current?.End();
                current = null;
                retired?.End();
                retired = null;
            }
        }
    }
}
