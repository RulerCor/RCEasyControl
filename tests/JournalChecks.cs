using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Journal = ActivityJournal;
using Phase = ActivityJournal.PhaseKind;
using Kind = ActivityJournal.TaskKind;

static class JournalChecks
{
    sealed class Clock
    {
        long ticks;
        internal long Read() => Interlocked.Read(ref ticks);
        internal void Advance(int seconds) => Interlocked.Add(ref ticks, Stopwatch.Frequency * seconds);
    }

    static readonly ParallelOptions ParallelLimit = new ParallelOptions { MaxDegreeOfParallelism = 4 };

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T) { return; }
        throw new InvalidOperationException("应拒绝无效参数或修改只读快照");
    }

    static Journal.TaskStatistics Group(Journal.Snapshot snapshot, Kind kind) => snapshot.Groups.Single(g => g.Kind == kind);
    static Journal.PhaseSummary Totals(Journal.TaskSummary task, Phase phase) => task.Phases.Single(p => p.Kind == phase);
    static Journal.LatencyStatistics Stats(Journal.TaskStatistics group, Phase phase) => group.Phases.Single(p => p.Kind == phase).Latency;

    static void ElapsedAndOutcomes()
    {
        var clock = new Clock();
        var journal = new Journal(8, 3, 10, clock.Read);
        var run = journal.BeginTask(Kind.Runbook);
        Require(run.RecordPhase(Phase.QueueWait, TimeSpan.FromMilliseconds(13), true), "记录排队");
        clock.Advance(1);
        var read = journal.BeginTask(Kind.Read);
        Require(run.RecordPhase(Phase.Step, TimeSpan.FromMilliseconds(11), true), "记录成功步骤");
        Require(run.RecordPhase(Phase.Step, TimeSpan.FromMilliseconds(7), false), "记录失败步骤");
        var before = journal.GetSnapshot();
        Require(before.ActiveTasks == 2 && before.Tasks.Count == 0, "进行中与历史一致");
        var pending = Group(before, Kind.Runbook);
        Require(pending.Total.Count == 0 && Stats(pending, Phase.Step).Count == 2, "进行中的任务已有阶段样本");

        clock.Advance(2);
        read.Dispose();
        clock.Advance(1);
        Require(run.Complete(true) && !run.Complete(false), "只允许第一次结束");
        Require(!run.RecordPhase(Phase.Step, TimeSpan.Zero, true), "结束后拒绝上报");

        var after = journal.GetSnapshot();
        Require(after.ActiveTasks == 0 && after.Tasks.Count == 2, "已结束任务进入历史");
        var task = after.Tasks[0];
        var step = Totals(task, Phase.Step);
        Require(task.Id == run.Id && task.Elapsed == TimeSpan.FromSeconds(4) && task.Succeeded, "任务总耗时与成功状态");
        Require(step.Count == 2 && step.Succeeded == 1 && step.Failed == 1 && step.Total == TimeSpan.FromMilliseconds(18), "步骤计数、失败次数与累计耗时");
        Require(Totals(task, Phase.QueueWait).Total == TimeSpan.FromMilliseconds(13), "队列耗时单独统计");
        Require(after.Tasks[1].Id == read.Id && after.Tasks[1].Elapsed == TimeSpan.FromSeconds(2) && !after.Tasks[1].Succeeded, "释放时结算失败任务");
        Require(before.ActiveTasks == 2 && before.Tasks.Count == 0 && pending.Total.Count == 0, "旧快照保持原有数据");
        Reject<NotSupportedException>(() => ((IList<Journal.TaskSummary>)after.Tasks)[0] = after.Tasks[1]);
        Reject<NotSupportedException>(() => ((IList<Journal.PhaseSummary>)task.Phases).Clear());

        var real = new Journal();
        using (var live = real.BeginTask(Kind.Dictation))
        {
            var phase = Stopwatch.StartNew();
            Thread.Sleep(12);
            phase.Stop();
            live.RecordPhase(Phase.Recognition, phase.Elapsed, true);
            live.Complete(true);
            var summary = real.GetSnapshot().Tasks.Single();
            Require(phase.Elapsed > TimeSpan.Zero && summary.Elapsed >= phase.Elapsed && Totals(summary, Phase.Recognition).Total == phase.Elapsed,
                "使用实际单调时钟计量任务和阶段");
        }
    }

    static void Percentiles()
    {
        var clock = new Clock();
        var journal = new Journal(128, 2, 128, clock.Read);
        var values = new List<int>();
        var boundaries = new[] { 1, 4, 5, 19, 20, 99, 100, 101, 110 };
        using (var unrelated = journal.BeginTask(Kind.Control))
        {
            unrelated.RecordPhase(Phase.Read, TimeSpan.FromSeconds(999), false);
            unrelated.Complete(false);
        }

        for (int i = 0; i < boundaries.Last(); i++)
        {
            // 乱序，并在第 108 项后重复部分样本。
            int seconds = (i * 37) % 107 + 1;
            values.Add(seconds);
            using (var run = journal.BeginTask(Kind.Runbook))
            {
                bool ok = i % 3 != 0;
                run.RecordPhase(Phase.Read, TimeSpan.FromSeconds(seconds), ok);
                run.RecordPhase(Phase.Model, TimeSpan.FromTicks(1), true);
                clock.Advance(seconds);
                run.Complete(ok);
            }

            if (!boundaries.Contains(values.Count))
                continue;

            var snapshot = journal.GetSnapshot();
            var group = Group(snapshot, Kind.Runbook);
            var sorted = values.OrderBy(x => x).ToArray();
            foreach (var stat in new[] { group.Total, Stats(group, Phase.Read) })
            {
                Require(stat.Count == values.Count && stat.Failed == i / 3 + 1 && stat.Succeeded + stat.Failed == stat.Count, "样本和结果分组");
                VerifyRank(stat.P50, sorted, 0.50, 5);
                VerifyRank(stat.P95, sorted, 0.95, 20);
                VerifyRank(stat.P99, sorted, 0.99, 100);
            }
            Require(Stats(Group(snapshot, Kind.Control), Phase.Read).Count == 1, "同一阶段按任务类别分开取样");
            if (values.Count >= 5)
                Require(Stats(group, Phase.Model).P50 == TimeSpan.FromTicks(1), "同一任务类别内阶段分别取样，保留计时精度");
        }
    }

    static void VerifyRank(TimeSpan? actual, int[] sortedSeconds, double quantile, int minimum)
    {
        if (sortedSeconds.Length < minimum)
        {
            Require(!actual.HasValue, "样本不足时隐藏百分位");
            return;
        }
        var expected = TimeSpan.FromSeconds(sortedSeconds[(int)Math.Ceiling(sortedSeconds.Length * quantile) - 1]);
        Require(actual == expected, "百分位使用最近秩且不插值，样本数 " + sortedSeconds.Length);
    }

    static void BoundsAndRollover()
    {
        var journal = new Journal(3, 2, 5);
        var first = journal.BeginTask(Kind.Read);
        var second = journal.BeginTask(Kind.Other);
        var skipped = journal.BeginTask(Kind.Control);
        Require(skipped.Id == 0 && !skipped.RecordPhase(Phase.Control, TimeSpan.Zero, true) && !skipped.Complete(true), "满载时返回可安全使用的空句柄");
        skipped.Dispose();
        first.Complete(true);
        second.Complete(false);
        var old = journal.GetSnapshot();

        long lastId = 0;
        for (int i = 1; i <= 8; i++)
        {
            var run = journal.BeginTask(Kind.Runbook);
            lastId = run.Id;
            Require(!first.Complete(false) && !first.RecordPhase(Phase.Read, TimeSpan.Zero, true), "旧句柄不能写入复用中的槽");
            run.RecordPhase(Phase.Read, TimeSpan.FromMilliseconds(i), i % 2 == 0);
            run.Complete(true);
        }

        var snapshot = journal.GetSnapshot();
        Require(snapshot.SkippedTasks == 1 && snapshot.ActiveTasks == 0, "满载计数保留");
        Require(snapshot.Tasks.Select(t => t.Id).SequenceEqual(new[] { lastId, lastId - 1, lastId - 2 }), "历史环覆盖最早结束的任务");
        var group = Group(snapshot, Kind.Runbook);
        var phase = Stats(group, Phase.Read);
        Require(group.Total.Count == 3 && phase.Count == 5 && phase.P50 == TimeSpan.FromMilliseconds(6) && phase.Succeeded == 3, "阶段环用于最近五次上报，保留口径独立于历史环");
        Require(snapshot.Tasks.All(t => Totals(t, Phase.Read).Count == 1), "复用槽时清空前一任务计数");
        Require(old.Tasks.Count == 2 && old.Tasks[0].Id == second.Id && old.Tasks[1].Id == first.Id, "历史覆盖后旧快照仍可读取");

        using (var run = journal.BeginTask(Kind.Other))
        {
            Reject<ArgumentOutOfRangeException>(() => run.RecordPhase((Phase)(-1), TimeSpan.Zero, true));
            Reject<ArgumentOutOfRangeException>(() => run.RecordPhase(Phase.Step, TimeSpan.FromTicks(-1), true));
            run.RecordPhase(Phase.Step, TimeSpan.MaxValue, false);
            run.RecordPhase(Phase.Step, TimeSpan.FromTicks(1), true);
            run.Complete(false);
        }
        var saturated = Totals(journal.GetSnapshot().Tasks[0], Phase.Step);
        Require(saturated.Count == 2 && saturated.Total == TimeSpan.MaxValue, "累计耗时饱和，计数继续");
        Reject<ArgumentOutOfRangeException>(() => journal.BeginTask((Kind)int.MaxValue));
        Reject<ArgumentOutOfRangeException>(() => new Journal(0, 1, 1));
        Reject<ArgumentOutOfRangeException>(() => new Journal(1, Journal.ActiveLimit + 1, 1));
        Reject<ArgumentOutOfRangeException>(() => new Journal(1, 1, Journal.PhaseSampleLimit + 1));
    }

    static void ConcurrentReporting()
    {
        var journal = new Journal();
        var shared = journal.BeginTask(Kind.Watch);
        Parallel.Invoke(ParallelLimit,
            () => Report(shared, true, 200),
            () => Report(shared, true, 200),
            () => Report(shared, false, 200),
            () =>
            {
                for (int i = 0; i < 32; i++)
                {
                    var snapshot = journal.GetSnapshot();
                    Require(snapshot.ActiveTasks == 1 && snapshot.Tasks.Count == 0, "并发读取的任务状态完整");
                    foreach (var group in snapshot.Groups)
                    {
                        var stats = Stats(group, Phase.Read);
                        Require(stats.Count <= Journal.PhaseSampleLimit && stats.Succeeded + stats.Failed == stats.Count, "并发读取的阶段样本边界");
                    }
                }
            });
        shared.Complete(true);
        var shot = journal.GetSnapshot();
        var totals = Totals(shot.Tasks.Single(), Phase.Read);
        Require(totals.Count == 600 && totals.Succeeded == 400 && totals.Failed == 200 && totals.Total == TimeSpan.FromMilliseconds(600), "并发上报无丢失");
        Require(Stats(Group(shot, Kind.Watch), Phase.Read).Count == Journal.PhaseSampleLimit, "同类阶段样本固定上限");

        var active = new Journal.TaskRun[Journal.ActiveLimit];
        Parallel.For(0, active.Length, ParallelLimit, i => active[i] = journal.BeginTask(Kind.Control));
        Require(active.Select(t => t.Id).Distinct().Count() == active.Length && active.All(t => t.Id != 0), "并发开始得到唯一任务序号");
        Require(journal.BeginTask(Kind.Control).Id == 0, "默认进行中上限");
        Parallel.ForEach(active, ParallelLimit, task => Require(task.Complete(true), "并发结算独立任务"));
        Parallel.For(0, Journal.HistoryLimit, ParallelLimit, i =>
        {
            using (var run = journal.BeginTask(Kind.Read))
            {
                run.RecordPhase(Phase.ReadBack, TimeSpan.Zero, true);
                Require(run.Complete(true), "环绕时并发完成");
            }
        });
        var rotated = journal.GetSnapshot();
        Require(rotated.ActiveTasks == 0 && rotated.SkippedTasks == 1 && rotated.Tasks.Count == Journal.HistoryLimit && rotated.Tasks.All(t => t.Kind == Kind.Read), "默认历史固定上限且保留最近完成的任务");
        Require(rotated.Tasks.Select(t => t.Id).Distinct().Count() == rotated.Tasks.Count, "历史环中任务唯一");
    }

    static void Report(Journal.TaskRun run, bool succeeded, int count)
    {
        for (int i = 0; i < count; i++)
            Require(run.RecordPhase(Phase.Read, TimeSpan.FromMilliseconds(1), succeeded), "进行中并发上报被接受");
    }

    static void CompletionRace()
    {
        var journal = new Journal(3, 1, 5);
        for (int i = 0; i < 64; i++)
        {
            var run = journal.BeginTask(Kind.Runbook);
            Require(run.RecordPhase(Phase.Step, TimeSpan.Zero, true), "竞态前的首个步骤");
            bool successWon = false, failureWon = false;
            int accepted = 1;
            Parallel.Invoke(ParallelLimit,
                () => successWon = run.Complete(true),
                () => failureWon = run.Complete(false),
                () =>
                {
                    for (int step = 0; step < 16; step++)
                        if (run.RecordPhase(Phase.Step, TimeSpan.FromMilliseconds(1), false))
                            accepted++;
                },
                () =>
                {
                    var observed = journal.GetSnapshot();
                    Require(observed.ActiveTasks + observed.Tasks.Count(t => t.Id == run.Id) == 1, "任务在快照中只处于一个生命周期状态");
                });
            var snapshot = journal.GetSnapshot();
            var latest = snapshot.Tasks[0];
            var stepTotals = Totals(latest, Phase.Step);
            Require(successWon != failureWon && latest.Succeeded == successWon && latest.Id == run.Id, "成功及失败结算竞态只接受一次");
            Require(snapshot.Tasks.Count(t => t.Id == run.Id) == 1 && snapshot.ActiveTasks == 0, "竞态只写一条历史并释放槽");
            Require(stepTotals.Count == accepted && stepTotals.Succeeded == 1 && stepTotals.Total == TimeSpan.FromMilliseconds(accepted - 1), "已接受的上报与历史一致");
        }
    }

    static void Export()
    {
        var journal = new Journal();
        var kinds = (Kind[])Enum.GetValues(typeof(Kind));
        var phases = (Phase[])Enum.GetValues(typeof(Phase));
        foreach (var kind in kinds)
        {
            using (var task = journal.BeginTask(kind))
            {
                foreach (var phase in phases)
                    task.RecordPhase(phase, TimeSpan.FromTicks(12500), true);
                for (int i = 0; i < 4; i++)
                    task.RecordPhase(Phase.Read, TimeSpan.FromTicks(12500), false);
                task.Complete(true);
            }
        }

        string summary;
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            summary = journal.GetSnapshot().ToSummaryText();
        }
        finally { Thread.CurrentThread.CurrentCulture = culture; }

        Require(summary.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries).Length == 4 + kinds.Length * (2 + phases.Length), "导出只包含固定的汇总行");
        UiText.Select(UiText.English);
        try
        {
            foreach (var kind in kinds)
                Require(summary.Contains(Environment.NewLine + Journal.TaskLabel(kind) + Environment.NewLine), "导出全部任务类别标签");
            foreach (var phase in phases)
                Require(summary.Contains("  " + Journal.PhaseLabel(phase) + " samples "), "导出全部阶段标签");
            Require(summary == journal.GetSnapshot().ToSummaryText(), "Timing summary language changed with the interface");
        }
        finally { UiText.Select(UiText.Chinese); }
        Require(summary.Contains("Read samples 5, succeeded 1, failed 4, P50 1.25, P95 —, P99 —"), "汇总含单位、成功失败、稳定小数和样本不足标记");
        Require(new Journal().GetSnapshot().ToSummaryText().Contains("finished tasks 0"), "空日志可导出");
    }

    static int Main()
    {
        try
        {
            ElapsedAndOutcomes();
            Console.WriteLine("通过 总耗时、阶段计数、结果与快照");
            Percentiles();
            Console.WriteLine("通过 同类分布、最近秩与样本门槛");
            BoundsAndRollover();
            Console.WriteLine("通过 容量、环覆盖与旧句柄");
            ConcurrentReporting();
            Console.WriteLine("通过 并发启动、上报、读取和结算");
            CompletionRace();
            Console.WriteLine("通过 上报和结束竞态");
            Export();
            Console.WriteLine("PASS English timing summary");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("失败 " + error.Message);
            return 1;
        }
    }
}
