using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Forms = System.Windows.Forms;

static partial class LocalBench
{
    sealed class Receipt
    {
        internal readonly int Id, Changes, Notifications, Activations, Focus;
        internal readonly long Changed, Published;
        internal readonly string Input, Result;
        internal bool Settled => Changes == 1 && Published > 0 && Activations == 0 && Focus == 0;

        internal Receipt(string line)
        {
            var fields = line.Split('\t');
            Require(fields.Length == 9, "夹具回执格式错误。");
            Id = int.Parse(fields[0], Invariant);
            Changes = int.Parse(fields[1], Invariant);
            Notifications = int.Parse(fields[2], Invariant);
            Activations = int.Parse(fields[3], Invariant);
            Focus = int.Parse(fields[4], Invariant);
            Changed = long.Parse(fields[5], Invariant);
            Published = long.Parse(fields[6], Invariant);
            Input = fields[7];
            Result = fields[8];
        }
    }

    sealed class FixtureProcess : IDisposable
    {
        readonly Process child;
        internal readonly Target Target;
        internal readonly IntPtr Edit, Label;

        internal FixtureProcess()
        {
            child = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--fixture")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            });
            try
            {
                string[] fields = ReadLine().Split('\t');
                Require(fields.Length == 3, "夹具未回报三个窗口句柄。");
                Target = new Target
                {
                    H = new IntPtr(long.Parse(fields[0], Invariant)),
                    Pid = child.Id,
                    Start = child.StartTime.ToUniversalTime().Ticks,
                    Title = FixtureTitle,
                    Exe = "LocalBench"
                };
                Edit = new IntPtr(long.Parse(fields[1], Invariant));
                Label = new IntPtr(long.Parse(fields[2], Invariant));
                CheckIdentity();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void CheckIdentity()
        {
            Target.Check();
            Require(Native.Owns(Target, Edit) && Native.Owns(Target, Label), "操作句柄不属于本轮夹具。");
        }

        internal void Prepare(Sample sample)
        {
            child.StandardInput.WriteLine(string.Format(Invariant, "prepare\t{0}\t{1}\t{2}",
                sample.Id, sample.Delay, sample.Notify ? 1 : 0));
            Require(ReadLine() == "ready", "夹具没有准备好。");
        }

        internal Receipt ReadReceipt()
        {
            child.StandardInput.WriteLine("receipt");
            return new Receipt(ReadLine());
        }

        string ReadLine()
        {
            var reply = child.StandardOutput.ReadLineAsync();
            Require(reply.Wait(2500), "等待夹具回执超时。");
            string line = reply.GetAwaiter().GetResult();
            Require(line != null, "夹具在回报前退出。");
            return line;
        }

        public void Dispose()
        {
            using (child)
            {
                if (child.HasExited)
                    return;
                child.StandardInput.Close();
                if (!child.WaitForExit(1800) && !child.HasExited)
                {
                    child.Kill();
                    child.WaitForExit(1800);
                }
            }
        }
    }

    static void RunFixture()
    {
        Exception error = null;
        var ui = new Thread(() =>
        {
            try
            {
                RequirePrivateDesktop();
                Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException);
                using (var form = new BenchForm())
                {
                    form.Show();
                    form.Serve();
                    Forms.Application.Run(form);
                }
            }
            catch (Exception problem) { error = problem; }
        })
        {
            IsBackground = true
        };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        if (error != null)
            throw error;
    }

    sealed class FocusEdit : Forms.TextBox
    {
        internal int FocusCount;

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 7)
                FocusCount++;
            base.WndProc(ref message);
        }
    }

    // Changing this fixture label's accessible name does not set Text or implicitly announce it.
    sealed class QuietLabel : Forms.Label
    {
        internal string Result = "待测";

        internal void SetResult(string value)
        {
            Result = value;
            Invalidate();
        }

        protected override void OnPaint(Forms.PaintEventArgs e) =>
            Forms.TextRenderer.DrawText(e.Graphics, Result, Font, ClientRectangle, ForeColor,
                Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.Left);

        protected override Forms.AccessibleObject CreateAccessibilityInstance() => new QuietAccessible(this);

        sealed class QuietAccessible : Forms.Control.ControlAccessibleObject
        {
            readonly QuietLabel label;
            internal QuietAccessible(QuietLabel label) : base(label) { this.label = label; }
            public override string Name
            {
                get => label.Result; set => base.Name = value;
            }
            public override Forms.AccessibleRole Role => Forms.AccessibleRole.StaticText;
        }
    }

    sealed class BenchForm : Forms.Form
    {
        readonly FocusEdit edit;
        readonly Forms.Label label;
        readonly QuietLabel delayed;
        readonly Forms.Timer timer;
        int serial, delay, changes, notifications, activations, focus;
        long changed, published;
        bool notify, armed;

        internal BenchForm()
        {
            Text = FixtureTitle;
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            Location = new Point(30, 30);
            ClientSize = new Size(310, 118);
            edit = new FocusEdit { AccessibleName = Caption, TabStop = false, Left = 12, Top = 12, Width = 180 };
            label = new Forms.Label { Text = "待测", Left = 12, Top = 44, Width = 280 };
            delayed = new QuietLabel { Left = 12, Top = 74, Width = 280 };
            Controls.AddRange(new Forms.Control[] { edit, label, delayed });
            timer = new Forms.Timer();
            timer.Tick += (_, __) =>
            {
                timer.Stop();
                Publish();
            };
            edit.TextChanged += (_, __) =>
            {
                if (!armed)
                    return;
                changes++;
                if (changes != 1 || edit.Text != InputText(serial))
                    return;
                changed = Stopwatch.GetTimestamp();
                if (delay == 0)
                    Publish();
                else
                {
                    timer.Interval = delay;
                    timer.Start();
                }
            };
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var settings = base.CreateParams;
                settings.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return settings;
            }
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 6 && (message.WParam.ToInt64() & 0xFFFF) != 0)
                activations++;
            if (message.Msg == 7)
                focus++;
            if (message.Msg == NativeEdit && delay == 0 && armed && changes == 0)
            {
                edit.Text = InputText(serial);
                message.Result = new IntPtr(published != 0 ? serial : 0);
                return;
            }
            base.WndProc(ref message);
        }

        void Publish()
        {
            if (delay == 0)
                label.Text = ResultText(serial);
            else
                delayed.SetResult(ResultText(serial));
            published = Stopwatch.GetTimestamp();
            if (notify)
            {
                NotifyWinEvent(0x800C, delayed.Handle, -4, 0);
                notifications++;
            }
        }

        internal void Serve()
        {
            Console.WriteLine(string.Format(Invariant, "{0}\t{1}\t{2}", Handle.ToInt64(),
                edit.Handle.ToInt64(), label.Handle.ToInt64()));
            new Thread(() =>
            {
                try
                {
                    for (string line; (line = Console.ReadLine()) != null;)
                        Console.WriteLine((string)Invoke(new Func<string>(() => Command(line))));
                }
                catch (Exception error) { Console.Error.WriteLine("夹具通信停止。" + ErrorText(error)); }
                finally
                {
                    try
                    {
                        BeginInvoke(new Action(Close));
                    }
                    catch (InvalidOperationException) { }
                }
            })
            {
                IsBackground = true
            }.Start();
        }

        string Command(string line)
        {
            if (line == "receipt")
                return string.Format(Invariant, "{0}\t{1}\t{2}\t{3}\t{4}\t{5}\t{6}\t{7}\t{8}",
                    serial, changes, notifications, activations, focus + edit.FocusCount, changed, published, edit.Text,
                    delay == 0 ? label.Text : delayed.Result);
            string[] request = line.Split('\t');
            Require(request.Length == 4 && request[0] == "prepare" && !timer.Enabled,
                "夹具命令格式错误或上轮尚未结束。");
            serial = int.Parse(request[1], Invariant);
            delay = int.Parse(request[2], Invariant);
            notify = request[3] == "1";
            armed = false;
            edit.Text = "";
            changes = notifications = 0;
            changed = published = 0;
            label.Text = "待测";
            delayed.SetResult("待测");
            armed = true;
            return "ready";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                timer?.Dispose();
            base.Dispose(disposing);
        }
    }

    [DllImport("user32.dll")] static extern void NotifyWinEvent(uint kind, IntPtr window, int objectId, int childId);
}
