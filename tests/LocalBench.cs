using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

static partial class LocalBench
{
    const string Caption = "基准输入";
    const string FixtureTitle = "本机基准练习窗";
    const string WaitMode = "RCEASYCONTROL_WAIT";
    const int NativeEdit = 0x8001, SetText = 0x000C, GetText = 0x000D;
    const int Warmups = 5;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly int[] Delays = { 92, 111, 137, 156 };
    static readonly Func<Review, Task<bool>> ApproveFixture = _ => Task.FromResult(true);

    enum Route
    {
        NativeEvent, Directed, Uia, RcReadback, RcNotify, RcSilent, RcPoll
    }

    sealed class BenchError : Exception
    {
        internal BenchError(string message) : base(message) { }
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new BenchError(message);
    }

    [MTAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length == 2 && args[0] == "display")
                return MeasureDisplays(Path.GetFullPath(args[1]));

            RequirePrivateDesktop();
            if (args.Length == 1 && args[0] == "--fixture")
            {
                RunFixture();
                return 0;
            }

            Require(args.Length == 3 && (args[0] == "immediate" || args[0] == "feedback"),
                "用法为 LocalBench.exe immediate|feedback 次数 输出目录，或 LocalBench.exe display 输出目录。");
            int rounds;
            Require(int.TryParse(args[1], NumberStyles.None, Invariant, out rounds) && rounds >= 1 && rounds <= 1000,
                "每组次数须为 1 至 1000。");
            Require(Stopwatch.IsHighResolution, "高精度计数器不可用。");
            return Run(args[0] == "feedback", rounds, Path.GetFullPath(args[2]));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("基准停止。{0}", ErrorText(error));
            return 1;
        }
    }

    static int Run(bool feedback, int rounds, string directory)
    {
        Route[] routes = feedback
            ? new[] { Route.RcNotify, Route.RcSilent, Route.RcPoll }
            : new[] { Route.NativeEvent, Route.Directed, Route.Uia, Route.RcReadback };
        string suite = feedback ? "feedback" : "immediate";
        Directory.CreateDirectory(directory);
        var samples = new List<Sample>();
        bool complete = false;
        int serial = 0;
        string oldMode = Environment.GetEnvironmentVariable(WaitMode);
        using (var raw = NewCsv(directory, suite + "-raw.csv"))
        using (var summary = NewCsv(directory, suite + "-summary.csv"))
        {
            Row(raw, "route", "phase", "round", "position", "trial_id", "delay_ms", "notify",
                "success", "read_stage", "error", "change_count", "notify_count", "activation_count", "focus_count",
                "qpc_frequency_hz", "observe_ticks", "action_return_ticks", "change_ticks", "publish_ticks",
                "verified_ticks", "publish_to_verify_ticks", "total_ticks", "spent_ticks");
            try
            {
                using (var fixture = new FixtureProcess())
                using (var uia = feedback ? null : new UiaClient())
                {
                    var session = new Session(fixture.Target, strict: true, picture: false, ocr: false, points: false);
                    try
                    {
                        foreach (bool warmup in new[] { true, false })
                        {
                            int count = warmup ? Warmups : rounds;
                            for (int round = 0; round < count; round++)
                            {
                                for (int position = 0; position < routes.Length; position++)
                                {
                                    var route = routes[(round + position) % routes.Length];
                                    var sample = new Sample
                                    {
                                        Route = route,
                                        Warmup = warmup,
                                        Round = round + 1,
                                        Position = position + 1,
                                        Id = ++serial,
                                        Delay = feedback ? Delays[round % Delays.Length] : 0,
                                        Notify = route == Route.RcNotify || route == Route.RcPoll
                                    };
                                    try
                                    {
                                        Trial(fixture, uia, session, sample);
                                    }
                                    catch (Exception error) { sample.Error = ErrorText(error); }
                                    samples.Add(sample);
                                    sample.Write(raw);
                                    raw.Flush();
                                    // After an uncertain write, a late delivery could be mistaken for the next trial.
                                    Require(sample.Receipt != null && sample.Receipt.Settled,
                                        route + " 第 " + sample.Round + " 轮未取得确定的夹具回执。" + sample.Error);
                                }
                            }
                        }
                        RequirePrivateDesktop();
                        complete = true;
                    }
                    finally { session.End(); }
                }
            }
            finally
            {
                WriteSummary(summary, routes, samples, rounds, complete);
                Environment.SetEnvironmentVariable(WaitMode, oldMode);
            }
        }
        return samples.All(s => s.Success) ? 0 : 1;
    }

    static void Trial(FixtureProcess fixture, UiaClient uia, Session session, Sample sample)
    {
        bool usesSession = sample.Route >= Route.RcReadback;
        if (sample.Delay != 0)
            Environment.SetEnvironmentVariable(WaitMode, sample.Route == Route.RcPoll ? "poll" : "notify");
        fixture.Prepare(sample);
        string expected = ResultText(sample.Id);
        string input = InputText(sample.Id);
        fixture.CheckIdentity();

        using (var timeout = new CancellationTokenSource(1800))
        {
            long start = Stopwatch.GetTimestamp();
            long action = start;
            UiaControls controls = null;
            try
            {
                Frame before = null;
                Step step = null;
                if (usesSession)
                {
                    before = session.Read(false, false, timeout.Token, allowPoint: false).GetAwaiter().GetResult();
                    var item = before.View.items.Single(i => i.op == "set" && i.name == Caption);
                    Require(item.direct, "夹具输入框没有定向消息路由。");
                    step = new Step { id = item.id, op = item.op, text = input };
                }
                else if (sample.Route == Route.Uia)
                    controls = uia.Open(fixture);

                if (usesSession || controls != null)
                {
                    action = Stopwatch.GetTimestamp();
                    sample.Observed = action - start;
                }
                if (usesSession)
                {
                    var frame = session.Act(before, step, null, false, ApproveFixture, timeout.Token,
                        readOcr: false, allowPoint: false).GetAwaiter().GetResult();
                    sample.Returned = Stopwatch.GetTimestamp() - action;
                    Require(!frame.FocusChanged, "产品报告夹具切至前台。");
                    sample.Stage = "act";
                    if (sample.Delay != 0 && !HasResult(frame, expected))
                    {
                        sample.Stage = "wait_text";
                        frame = session.WaitText(expected, false, 1400, frame, timeout.Token, includeOcr: false)
                            .GetAwaiter().GetResult();
                    }
                    Require(HasResult(frame, expected), "产品回读缺少本轮结果。");
                }
                else if (sample.Route == Route.NativeEvent)
                {
                    IntPtr receipt = Send(fixture.Target.H, NativeEdit);
                    sample.Returned = Stopwatch.GetTimestamp() - action;
                    sample.Stage = "event_reply";
                    Require(receipt.ToInt64() == sample.Id, "原生事件回执与本轮编号不符。");
                }
                else if (sample.Route == Route.Directed)
                {
                    Require(SendText(fixture.Edit, SetText, IntPtr.Zero, input, 0x22, 1200, out IntPtr reply) != IntPtr.Zero &&
                        reply != IntPtr.Zero, "输入框没有收到定向填写。");
                    sample.Returned = Stopwatch.GetTimestamp() - action;
                    sample.Stage = "wm_gettext";
                    Require(ReadLabel(fixture.Label) == expected, "定向消息回读缺少本轮结果。");
                }
                else
                {
                    controls.Write(input);
                    sample.Returned = Stopwatch.GetTimestamp() - action;
                    sample.Stage = "uia_name";
                    while (controls.Read() != expected)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        Thread.Sleep(1);
                    }
                }
                timeout.Token.ThrowIfCancellationRequested();
                long verified = Stopwatch.GetTimestamp();
                sample.Verified = verified - action;
                sample.Total = verified - start;
            }
            finally
            {
                sample.Spent = Stopwatch.GetTimestamp() - start;
                controls?.Dispose();
                sample.Receipt = fixture.ReadReceipt();
                if (sample.Receipt.Changed >= action)
                    sample.Changed = sample.Receipt.Changed - action;
                if (sample.Receipt.Published >= sample.Receipt.Changed && sample.Receipt.Published >= action)
                {
                    sample.Published = sample.Receipt.Published - action;
                    if (sample.Verified.HasValue)
                        sample.AfterPublish = sample.Verified.Value - sample.Published.Value;
                }
            }
        }

        Require(sample.Receipt.Settled && sample.Receipt.Id == sample.Id &&
            sample.Receipt.Input == input && sample.Receipt.Result == expected &&
            sample.Receipt.Notifications == (sample.Notify ? 1 : 0) &&
            sample.Changed.HasValue && sample.AfterPublish >= 0,
            "夹具回执的填写、发布时序、通知次数或结果不符。");
        sample.Success = true;
    }

    static bool HasResult(Frame frame, string expected) =>
        frame.View.items.Any(item => item.kind == "Text" && item.name == expected);

    static string ResultText(int id) => "基准结果 " + id.ToString("D6", Invariant);
    static string InputText(int id) => "待处理 " + id.ToString("D6", Invariant);

    static string ErrorText(Exception error)
    {
        if (error is BenchError)
            return error.Message;
        if (error is OperationCanceledException)
            return "超过本轮时限或已取消";
        // Framework exception messages can include local paths. Keep the type and error code only.
        return error.GetType().Name + " (0x" + error.HResult.ToString("X8", Invariant) + ")";
    }

    sealed class Sample
    {
        internal Route Route;
        internal int Round, Position, Id, Delay;
        internal bool Warmup, Notify, Success;
        internal string Stage, Error;
        internal long? Observed, Returned, Changed, Published, Verified, AfterPublish, Total, Spent;
        internal Receipt Receipt;

        internal void Write(StreamWriter csv) =>
            Row(csv, Route, Warmup ? "warmup" : "trial", Round, Position, Id, Delay, Notify ? 1 : 0,
                Success ? 1 : 0, Stage, Error, Receipt?.Changes, Receipt?.Notifications, Receipt?.Activations, Receipt?.Focus,
                Stopwatch.Frequency, Observed, Returned, Changed, Published, Verified, AfterPublish, Total, Spent);
    }

    static void WriteSummary(StreamWriter csv, Route[] routes, List<Sample> samples, int rounds, bool complete)
    {
        Row(csv, "route", "metric", "expected", "attempts", "successes", "success_pct", "metric_samples",
            "p50_ms", "p95_ms", "p99_ms", "suite_complete");
        var metrics = new Dictionary<string, Func<Sample, long?>>
        {
            ["observe"] = s => s.Observed,
            ["action_return"] = s => s.Returned,
            ["change"] = s => s.Changed,
            ["publish"] = s => s.Published,
            ["verified"] = s => s.Verified,
            ["publish_to_verify"] = s => s.AfterPublish,
            ["total"] = s => s.Total
        };
        foreach (var route in routes)
        {
            var attempts = samples.Where(s => !s.Warmup && s.Route == route).ToArray();
            var success = attempts.Where(s => s.Success).ToArray();
            string rate = attempts.Length == 0 ? "" : (100.0 * success.Length / attempts.Length).ToString("F2", Invariant);
            foreach (var metric in metrics)
            {
                var ticks = success.Select(metric.Value).Where(t => t.HasValue).Select(t => t.Value).OrderBy(t => t).ToArray();
                string p50 = Percentile(ticks, .50);
                string p95 = Percentile(ticks, .95);
                string p99 = Percentile(ticks, .99);
                Row(csv, route, metric.Key, rounds, attempts.Length, success.Length, rate, ticks.Length,
                    p50, p95, p99, complete ? 1 : 0);
                if (metric.Key == "verified")
                    Console.WriteLine("{0}　通过 {1}/{2}　回执或回读 P50/P95/P99 {3}/{4}/{5} 毫秒",
                        route, success.Length, attempts.Length, p50, p95, p99);
            }
        }
    }

    static string Percentile(long[] ticks, double fraction) => ticks.Length == 0 ? "" :
        (ticks[(int)Math.Ceiling(ticks.Length * fraction) - 1] * 1000.0 / Stopwatch.Frequency).ToString("F3", Invariant);

    static StreamWriter NewCsv(string directory, string name) =>
        new StreamWriter(new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(true));

    static void Row(StreamWriter writer, params object[] fields) =>
        writer.WriteLine(string.Join(",", fields.Select(field =>
        {
            string value = Convert.ToString(field, Invariant) ?? "";
            return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
        })));

    static IntPtr Send(IntPtr window, int message)
    {
        IntPtr answer;
        Require(SendMessageTimeout(window, message, IntPtr.Zero, IntPtr.Zero, 0x22, 1200, out answer) != IntPtr.Zero,
            "夹具窗口消息超时或发送失败。");
        return answer;
    }

    static string ReadLabel(IntPtr window)
    {
        var value = new StringBuilder(64);
        Require(ReadText(window, GetText, new IntPtr(value.Capacity), value, 0x22, 1200, out _) != IntPtr.Zero,
            "夹具标签消息超时或读取失败。");
        return value.ToString();
    }

    static void RequirePrivateDesktop()
    {
        string desktop = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
        const string prefix = "RCEasyControl-RangeChecks-";
        Require(desktop.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(desktop.Substring(prefix.Length), "N", out _), "窗口基准须由 PrivateRun 启动。");
        IntPtr input = OpenInputDesktop(0, false, 1);
        Require(input != IntPtr.Zero, "无法确认输入桌面。");
        try
        {
            Require(!string.Equals(DesktopName(input), desktop, StringComparison.OrdinalIgnoreCase),
                "夹具桌面属于输入桌面，测试停止。");
        }
        finally { CloseDesktop(input); }
    }

    static string DesktopName(IntPtr desktop)
    {
        var name = new StringBuilder(128);
        Require(desktop != IntPtr.Zero && GetUserObjectInformation(desktop, 2, name, 256, out _), "无法查询桌面身份。");
        return name.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, int message, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendText(IntPtr h, int message, IntPtr wp, string lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr ReadText(IntPtr h, int message, IntPtr wp, [Out] StringBuilder lp, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr desktop, int index, StringBuilder name, uint bytes, out uint needed);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}
