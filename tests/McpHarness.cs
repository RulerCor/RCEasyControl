using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

// Test entry point for build.ps1 -TestMain McpHarness -TestSources tests/McpHarness.cs.
// Stdout belongs to the MCP server. Stderr carries test events for mcp-checks.cjs.
static class McpHarness
{
    static readonly object EventGate = new object();
    const string InitialInput = "private practice placeholder";
    const string Baseline = "Waiting baseline";
    const string NewLabel = "Scheduled practice label";
    const string RenameInput = "rename practice control";

    [MTAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        try
        {
            if (args.Length > 0 && args[0] == "--practice-fixture")
                return RunPractice(args.Contains("--publish-label"), args.Contains("--indirect-fixture"),
                    args.Contains("--batch-many"));

            var valid = new[] { "--deny-grant", "--hold-grant", "--deny-review", "--hold-review",
                "--hold-action-report", "--close-on-review", "--no-image", "--ocr", "--runbook",
                "--runbook-risk", "--session-race", "--publish-label", "--indirect-fixture", "--batch-many" };
            Check(args.All(valid.Contains), "Unknown harness option.");
            using (var fixture = new Fixture(args.Contains("--runbook-risk") || args.Contains("--publish-label"),
                args.Contains("--indirect-fixture"), args.Contains("--batch-many")))
            {
                if (args.Contains("--runbook"))
                    CheckRunbook(fixture).GetAwaiter().GetResult();
                else if (args.Contains("--runbook-risk"))
                    CheckRiskReview(fixture).GetAwaiter().GetResult();
                else if (args.Contains("--session-race"))
                    CheckSessionRace(fixture).GetAwaiter().GetResult();
                else
                    new Mcp(new Host(fixture, args)).Serve();
            }
            Event(new
            {
                kind = "exit"
            });
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static void Event(object data)
    {
        lock (EventGate)
            Console.Error.WriteLine("fixture " + Json.Dump(data));
    }

    sealed class PracticeForm : Forms.Form
    {
        public readonly Forms.TextBox Input = new Forms.TextBox
        {
            AccessibleName = "Practice input",
            Text = InitialInput,
            Left = 12,
            Top = 14,
            Width = 178
        };
        readonly Forms.Button increment = new Forms.Button
        {
            Text = "Increment",
            Left = 208,
            Top = 12,
            Width = 130
        };
        readonly Forms.Label result = new Forms.Label
        {
            Text = "Ready count 0",
            Left = 12,
            Top = 85,
            AutoSize = true
        };
        readonly Forms.Label status = new Forms.Label
        {
            Text = Baseline,
            Left = 12,
            Top = 115,
            AutoSize = true
        };
        readonly Forms.Timer timer = new Forms.Timer { Interval = 600 };

        public int Count
        {
            get; private set;
        }

        public PracticeForm(bool publishLabel, bool batchMany)
        {
            Text = "RCEasyControl MCP practice";
            ClientSize = new Size(354, 150);
            FormBorderStyle = Forms.FormBorderStyle.FixedToolWindow;
            StartPosition = Forms.FormStartPosition.Manual;
            Location = new Point(38, 50);
            var schedule = new Forms.Button { Text = "Schedule label", Left = 12, Top = 50, Width = 118 };
            var inactive = new Forms.Button { Text = "Inactive", Enabled = false, Left = 136, Top = 50 };
            var risk = new Forms.Button { Text = publishLabel ? "Publish sample" : "Submit sample", Left = 218, Top = 50, Width = 120 };
            Controls.AddRange(new Forms.Control[] { Input, increment, schedule, inactive, risk, result, status });
            increment.Click += (s, e) => Advance("Increment");
            risk.Click += (s, e) => Advance(risk.Text);
            Input.TextChanged += (s, e) =>
            {
                Event(new
                {
                    kind = "input-changed"
                });
                if (Input.Text == RenameInput)
                    increment.Text = "Renamed counter";
            };
            schedule.Click += (s, e) =>
            {
                Event(new
                {
                    kind = "schedule"
                });
                timer.Start();
            };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                status.Text = NewLabel;
                Event(new
                {
                    kind = "label-changed"
                });
            };
            if (batchMany)
            {
                ClientSize = new Size(354, 252);
                for (int i = 0; i < 13; i++)
                {
                    string name = "Batch " + (i + 1).ToString("00");
                    var button = new Forms.Button
                    {
                        Text = name,
                        Width = 80,
                        Left = 12 + i % 4 * 84,
                        Top = 145 + i / 4 * 25
                    };
                    button.Click += (s, e) => Advance(name);
                    Controls.Add(button);
                }
            }
            Disposed += (s, e) => timer.Dispose();
        }

        void Advance(string control)
        {
            Count++;
            result.Text = "Result " + Count + " " + Input.Text;
            Event(new
            {
                kind = "mutation",
                control,
                count = Count
            });
        }

        protected override bool ShowWithoutActivation => true;
        protected override Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle &= ~0x00040000; // WS_EX_APPWINDOW
                return parameters;
            }
        }
    }

    // The child owns the UI pump. Its stdin is a private lifetime/state channel.
    // This also exercises the pointer preflight that requires a different process.
    static int RunPractice(bool publishLabel, bool indirect, bool batchMany)
    {
        int status = 0;
        var ui = new Thread(() =>
        {
            if (indirect)
            {
                RunIndirectPractice();
                return;
            }
            using (var form = new PracticeForm(publishLabel, batchMany))
            {
                form.Shown += (s, e) => form.BeginInvoke((Action)(() =>
                {
                    Console.WriteLine(form.Handle.ToInt64());
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            while (Console.ReadLine() == "state")
                            {
                                var state = form.Invoke((Func<object>)(() => new { count = form.Count, input = form.Input.Text }));
                                Console.WriteLine(Json.Dump(state));
                            }
                        }
                        catch (Exception error)
                        {
                            status = 1;
                            Console.Error.WriteLine(error);
                        }
                        finally
                        {
                            if (!form.IsDisposed)
                                form.BeginInvoke((Action)form.Close);
                        }
                    });
                }));
                Forms.Application.Run(form);
            }
        })
        {
            Name = "MCP practice UI"
        };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        return status;
    }

    static void RunIndirectPractice()
    {
        var panel = new System.Windows.Controls.StackPanel { Margin = new System.Windows.Thickness(12) };
        foreach (var label in new[] { "Indirect first", "Indirect second" })
        {
            var button = new System.Windows.Controls.Button { Content = label, Height = 30 };
            button.Click += (s, e) => Event(new { kind = "mutation", control = label });
            panel.Children.Add(button);
        }
        var window = new System.Windows.Window
        {
            Title = "RCEasyControl MCP practice",
            Width = 310,
            Height = 140,
            Left = 38,
            Top = 50,
            Content = panel,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Loaded += (s, e) =>
        {
            Console.WriteLine(new System.Windows.Interop.WindowInteropHelper(window).Handle.ToInt64());
            _ = Task.Run(() =>
            {
                Console.ReadLine();
                window.Dispatcher.BeginInvoke((Action)window.Close);
            });
        };
        new System.Windows.Application().Run(window);
    }

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        public readonly Target Target;

        public Fixture(bool publishLabel, bool indirect, bool batchMany)
        {
            string executable;
            using (var process = Process.GetCurrentProcess())
                executable = process.MainModule.FileName;
            string args = "--practice-fixture" + (publishLabel ? " --publish-label" : "") +
                (indirect ? " --indirect-fixture" : "") + (batchMany ? " --batch-many" : "");
            var info = new ProcessStartInfo(executable, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false, true)
            };
            child = Process.Start(info);
            try
            {
                var ready = child.StandardOutput.ReadLineAsync();
                Check(ready.Wait(8000), "Practice window startup timed out.");
                long hwnd;
                Check(long.TryParse(ready.Result, out hwnd) && hwnd != 0, "Practice child did not report a window.");
                Target = new Target
                {
                    H = new IntPtr(hwnd),
                    Pid = child.Id,
                    Start = child.StartTime.ToUniversalTime().Ticks,
                    Title = "RCEasyControl MCP practice",
                    Exe = "McpHarness"
                };
                CheckOwned(Target);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void CheckOwned(Target target)
        {
            int owner;
            Check(ReferenceEquals(target, Target) && !child.HasExited && target.Pid == child.Id && target.H != IntPtr.Zero &&
                Native.GetWindowThreadProcessId(target.H, out owner) != 0 && owner == child.Id,
                "The target must be the practice window created by this harness.");
            target.Check();
        }

        public Session Grant(bool picture = true, bool ocr = false)
        {
            CheckOwned(Target);
            return new Session(Target, strict: true, picture: picture, ocr: ocr, points: picture);
        }

        Dictionary<string, object> State()
        {
            child.StandardInput.WriteLine("state");
            var reply = child.StandardOutput.ReadLineAsync();
            Check(reply.Wait(3000) && reply.Result != null, "Practice state request timed out.");
            return Json.Codec().Deserialize<Dictionary<string, object>>(reply.Result);
        }

        public int Count => (int)State()["count"];
        public string Input => (string)State()["input"];

        public void Close()
        {
            if (child.HasExited)
                return;
            child.StandardInput.Close();
            if (!child.WaitForExit(4000))
            {
                child.Kill();
                child.WaitForExit(3000);
                throw new InvalidOperationException("Practice window shutdown timed out.");
            }
            Check(child.ExitCode == 0, "Practice window exited with code " + child.ExitCode);
        }

        public void Dispose()
        {
            try
            {
                Close();
            }
            finally { child.Dispose(); }
        }
    }

    sealed class Host : IWindowHost
    {
        readonly Fixture fixture;
        readonly string[] args;
        readonly object gate = new object();
        Session current;
        CancellationToken reviewedAction;

        public Host(Fixture fixture, string[] args)
        {
            this.fixture = fixture;
            this.args = args;
        }

        public Session Current
        {
            get
            {
                lock (gate)
                    return current;
            }
        }

        public async Task<Session> Grant(CancellationToken ct)
        {
            Event(new
            {
                kind = "grant"
            });
            if (args.Contains("--hold-grant"))
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            if (args.Contains("--deny-grant"))
                return null;
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                var next = fixture.Grant(!args.Contains("--no-image"), args.Contains("--ocr"));
                current?.End();
                return current = next;
            }
        }

        public async Task<bool> Review(Session scope, Review action, CancellationToken ct)
        {
            Check(ReferenceEquals(scope, Current) && (action.Snapshot == null ||
                ReferenceEquals(scope.Target, action.Snapshot.View.target)),
                "Review scope differs from the current grant.");
            fixture.CheckOwned(scope.Target);
            Event(new
            {
                kind = "review",
                name = action.Control?.name,
                gesture = action.Pointer?.op,
                token = action.Snapshot?.View.token,
                message = action.Message
            });
            if (args.Contains("--hold-review"))
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            if (args.Contains("--close-on-review"))
                fixture.Close();
            ct.ThrowIfCancellationRequested();
            if (args.Contains("--hold-action-report"))
                reviewedAction = ct;
            return !args.Contains("--deny-review");
        }

        public void Report(Session scope, Frame frame, string message)
        {
            if (!ReferenceEquals(scope, Current) || !scope.Active)
                return;
            fixture.CheckOwned(frame.View.target);
            Event(new
            {
                kind = "report",
                token = frame.View.token,
                image = frame.View.image != null
            });
            if (reviewedAction.CanBeCanceled)
            {
                // Report is after dispatch and readback, so the test can cancel at that exact boundary.
                var ct = reviewedAction;
                reviewedAction = CancellationToken.None;
                Check(ct.WaitHandle.WaitOne(5000), "Expected cancellation after action readback.");
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                var previous = current;
                current = null;
                previous?.End();
                Event(new
                {
                    kind = "stop",
                    hadGrant = previous != null,
                    revoked = previous == null || !previous.Active && previous.Last == null
                });
            }
        }
    }

    static Runbook NewRunbook(Session scope, string task, Func<Review, Task<bool>> ask)
    {
        return new Runbook
        {
            Scope = scope,
            TaskText = task,
            Ask = ask,
            Note = _ => { },
            Phase = _ => { },
            Show = _ => { },
            Highlight = (_, __, ___) => { }
        };
    }

    static async Task CheckRunbook(Fixture fixture)
    {
        Check(Instruction.Compile("pause 1 ms\n等待消失 「旧文字」\ndrag @2,3 to @8,9")
            .Select(command => command.kind).SequenceEqual(new[] { "delay", "gone", "point" }),
            "Runbook bilingual grammar and point syntax.");
        foreach (string invalid in new[] { "open practice", "pause 0", "scroll @2,3 0", "drag @2,3",
            "verify " + new string('x', 201), string.Join("\n", Enumerable.Repeat("pause 10000", 4)),
            string.Join("\n", Enumerable.Repeat("pause 1", 33)) })
            await Reject(() => Task.FromResult(Instruction.Compile(invalid)), null, "Invalid runbook was accepted: " + invalid);

        var scope = fixture.Grant(false);
        var reviews = new List<Review>();
        Func<Review, Task<bool>> approve = review =>
        {
            reviews.Add(review);
            return Task.FromResult(true);
        };
        const string task = "set 「Practice input」 回归\npress Increment\nverify Result 1 回归";
        try
        {
            var readOnly = NewRunbook(scope, "unused", approve);
            readOnly.ReadOnly = true;
            await readOnly.Start(scope.Token);
            Check(readOnly.Steps == 0 && scope.Last.Has("Waiting baseline") && reviews.Count == 0, "Read-only runbook.");

            var dry = NewRunbook(scope, task, approve);
            int highlighted = 0;
            dry.Highlight = (_, __, ___) => highlighted++;
            dry.Dry = true;
            await dry.Start(scope.Token);
            Check(dry.Steps == 0 && highlighted == 2 && reviews.Count == 0 &&
                fixture.Count == 0 && fixture.Input == InitialInput, "Dry run changed the fixture or requested approval.");

            var refused = NewRunbook(scope, "press Increment", _ => Task.FromResult(false));
            await Reject(() => refused.Start(scope.Token), null, "Denied runbook completed.", cancelled: true);
            Check(fixture.Count == 0 && refused.Steps == 0, "Denied runbook changed the fixture.");

            var batch = NewRunbook(scope, task, approve);
            Frame latest = null;
            batch.Show = frame => latest = frame;
            await batch.Start(scope.Token);
            Check(reviews.Count == 1 && reviews[0].Message.Contains("Practice input") &&
                reviews[0].Message.Contains("Increment") && reviews[0].Message.Contains("回归"),
                "Batch review did not show the exact fixture operations.");
            Check(batch.Steps == 2 && batch.Verified && latest.Has("Result 1 回归") && fixture.Count == 1,
                "Batch execution did not verify the resulting frame.");

            reviews.Clear();
            var individual = NewRunbook(scope, "press Increment\npress Submit sample", approve);
            await individual.Start(scope.Token);
            Check(reviews.Select(review => review.Control?.name).SequenceEqual(new[] { "Increment", "Submit sample" }) &&
                individual.Steps == 2 && fixture.Count == 3, "Risk-named control lost its individual review.");

            var snapshot = await scope.Read(false, false, scope.Token);
            var id = snapshot.View.items.Single(item => item.name == "Increment").id;
            reviews.Clear();
            var changed = NewRunbook(scope, "set " + RenameInput + "\npress #" + id, approve);
            await Reject(() => changed.Start(scope.Token), "控件已变化", "Batch accepted a changed control.");
            Check(reviews.Count == 1 && changed.Steps == 1 && fixture.Count == 3 &&
                scope.Last.Has("Renamed counter"), "Batch should stop after the first action renamed the second control.");

            Event(new
            {
                kind = "runbook-checked"
            });
        }
        finally { scope.End(); }
    }

    static async Task CheckRiskReview(Fixture fixture)
    {
        var scope = fixture.Grant(false);
        var confirmed = new List<string>();
        // The publish-labelled control only increments the local practice counter.
        // Deny it individually and check that no batch can deliver it as a side effect.
        var runbook = NewRunbook(scope, "press Increment\npress Publish sample", review =>
        {
            confirmed.Add(review.Control?.name ?? "(batch)");
            return Task.FromResult(review.Control?.name != "Publish sample");
        });
        try
        {
            try
            {
                await runbook.Start(scope.Token);
            }
            catch (OperationCanceledException) { }
            Check(confirmed.SequenceEqual(new[] { "Increment", "Publish sample" }) && fixture.Count == 1,
                "Publish sample required its own review. Reviews: " + string.Join(", ", confirmed) +
                "; fixture commits: " + fixture.Count);
            Event(new
            {
                kind = "runbook-risk-checked"
            });
        }
        finally { scope.End(); }
    }

    static async Task CheckSessionRace(Fixture fixture)
    {
        var scope = fixture.Grant(false);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var timeout = new CancellationTokenSource(7500))
        using (var registration = timeout.Token.Register(() => approval.TrySetCanceled()))
        {
            try
            {
                var original = await scope.Read(false, false, timeout.Token);
                original.View.created = DateTime.UtcNow.AddMinutes(-3);
                await Reject(() => Task.FromResult(scope.Match(original.View.token)), "失效", "Expired token was accepted.");
                original = await scope.Read(false, false, timeout.Token);
                var step = Desktop.Parse(original.View, "点击 Increment");
                var first = scope.Act(original, step, null, false, _ =>
                {
                    entered.TrySetResult(true);
                    return approval.Task;
                }, timeout.Token);
                Check(await Task.WhenAny(entered.Task, first) == entered.Task, "First confirmation failed to start.");

                int extraReviews = 0;
                await Reject(() => scope.Act(original, step, null, false, _ =>
                {
                    extraReviews++;
                    return Task.FromResult(false);
                }, timeout.Token), null, "The same observation admitted a second action.");
                Check(extraReviews == 0 && fixture.Count == 0, "Reused frame reached confirmation or changed the fixture.");

                var reread = scope.Read(false, false, timeout.Token);
                if (await Task.WhenAny(reread, Task.Delay(500)) == reread && reread.Status == TaskStatus.RanToCompletion)
                {
                    var fresh = await reread;
                    var second = scope.Act(fresh, Desktop.Parse(fresh.View, "点击 Increment"), null, false,
                        _ => Task.FromResult(true), timeout.Token);
                    await Task.WhenAny(second, Task.Delay(500));
                    approval.TrySetResult(true);
                    await ObserveCompletion(second);
                }
                else
                    approval.TrySetResult(true);
                await ObserveCompletion(first);
                await ObserveCompletion(reread);

                Check(fixture.Count == 1,
                    "Expected one commit while a confirmation was pending; actual commits: " + fixture.Count +
                    ". A fresh Read allowed an overlapping Act to commit before the older approval completed.");
                Event(new
                {
                    kind = "session-checked"
                });
            }
            finally
            {
                approval.TrySetResult(false);
                scope.End();
            }
        }
    }

    static async Task ObserveCompletion(Task work)
    {
        try
        {
            await work;
        }
        catch (Exception error) { Event(new { kind = "session-rejected", message = error.Message }); }
    }

    static async Task Reject(Func<Task> operation, string messagePart, string failure, bool cancelled = false)
    {
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            Check(!cancelled || error is OperationCanceledException, "Expected cancellation: " + error.Message);
            Check(messagePart == null || error.Message.Contains(messagePart), "Unexpected error: " + error.Message);
            return;
        }
        throw new InvalidOperationException(failure);
    }
}
