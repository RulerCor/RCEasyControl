using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

internal sealed class ActivityJournal
{
    internal enum TaskKind
    {
        Runbook, Read, Control, Watch, Dictation, VoiceCommand, Other
    }
    internal enum PhaseKind
    {
        Step, QueueWait, Read, Control, ReadBack, Model, Consent, Voice, Graphics, Recognition
    }

    static readonly (string English, string Chinese)[] TaskLabels =
    {
        ("Runbook", "任务脚本"), ("Read", "读取"), ("Control actions", "控件操作"), ("Observation", "观察"),
        ("Dictation", "听写"), ("Voice commands", "语音指令"), ("Other", "其他")
    };
    static readonly (string English, string Chinese)[] PhaseLabels =
    {
        ("Step", "步骤"), ("Queue wait", "队列等待"), ("Read", "读取"), ("Control execution", "控件执行"),
        ("Readback", "回读"), ("Model", "模型"), ("Approval", "同意确认"), ("Voice", "语音"),
        ("Graphics", "图形"), ("Recognition", "识别")
    };

    internal const int HistoryLimit = 256;
    internal const int ActiveLimit = 64;
    internal const int PhaseSampleLimit = 128;
    internal const int MinP50Samples = 5;
    internal const int MinP95Samples = 20;
    internal const int MinP99Samples = 100;

    readonly object gate = new object();
    readonly Func<long> timestamp;
    readonly Entry[] active;
    readonly Entry[] history;
    readonly SampleWindow[,] phaseWindows;
    int activeCount, historyCount, nextHistory;
    long nextId, skippedTasks;

    internal ActivityJournal() : this(HistoryLimit, ActiveLimit, PhaseSampleLimit) { }

    // 测试可缩小容量并注入以 Stopwatch.Frequency 为单位的单调时钟。
    internal ActivityJournal(int historyCapacity, int activeCapacity, int phaseSampleCapacity, Func<long> timestamp = null)
    {
        if (historyCapacity < 1 || historyCapacity > HistoryLimit)
            throw new ArgumentOutOfRangeException(nameof(historyCapacity));
        if (activeCapacity < 1 || activeCapacity > ActiveLimit)
            throw new ArgumentOutOfRangeException(nameof(activeCapacity));
        if (phaseSampleCapacity < 1 || phaseSampleCapacity > PhaseSampleLimit)
            throw new ArgumentOutOfRangeException(nameof(phaseSampleCapacity));

        this.timestamp = timestamp ?? Stopwatch.GetTimestamp;
        active = CreateEntries(activeCapacity);
        history = CreateEntries(historyCapacity);
        phaseWindows = new SampleWindow[TaskLabels.Length, PhaseLabels.Length];
        for (int kind = 0; kind < TaskLabels.Length; kind++)
            for (int phase = 0; phase < PhaseLabels.Length; phase++)
                phaseWindows[kind, phase] = new SampleWindow(phaseSampleCapacity);
    }

    internal TaskRun BeginTask(TaskKind kind)
    {
        if ((uint)kind >= TaskLabels.Length)
            throw new ArgumentOutOfRangeException(nameof(kind));

        lock (gate)
        {
            if (activeCount == active.Length)
            {
                skippedTasks = Add(skippedTasks, 1);
                return default;
            }

            int slot = 0;
            while (active[slot].Id != 0)
                slot++;

            var entry = active[slot];
            entry.TimeTicks = timestamp();
            entry.Kind = kind;
            entry.Id = checked(++nextId);
            activeCount++;
            return new TaskRun(this, slot, entry.Id);
        }
    }

    internal readonly struct TaskRun : IDisposable
    {
        readonly ActivityJournal owner;
        readonly int slot;
        internal long Id
        {
            get;
        }

        internal TaskRun(ActivityJournal owner, int slot, long id)
        {
            this.owner = owner;
            this.slot = slot;
            Id = id;
        }

        internal bool RecordPhase(PhaseKind phase, TimeSpan elapsed, bool succeeded) =>
            owner != null && owner.RecordPhase(slot, Id, phase, elapsed, succeeded);

        internal bool Complete(bool succeeded) => owner != null && owner.Complete(slot, Id, succeeded);

        public void Dispose() => Complete(false);
    }

    bool RecordPhase(int slot, long id, PhaseKind phase, TimeSpan elapsed, bool succeeded)
    {
        if ((uint)phase >= PhaseLabels.Length)
            throw new ArgumentOutOfRangeException(nameof(phase));
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));

        lock (gate)
        {
            var entry = active[slot];
            if (entry.Id != id)
                return false;

            entry.Phases[(int)phase].Record(elapsed.Ticks, succeeded);
            phaseWindows[(int)entry.Kind, (int)phase].Add(new Sample(elapsed.Ticks, succeeded));
            return true;
        }
    }

    bool Complete(int slot, long id, bool succeeded)
    {
        lock (gate)
        {
            var entry = active[slot];
            if (entry.Id != id)
                return false;

            long now = timestamp();
            var completed = history[nextHistory];
            completed.Id = entry.Id;
            completed.Kind = entry.Kind;
            completed.TimeTicks = ElapsedTicks(entry.TimeTicks, now);
            completed.Succeeded = succeeded;
            Array.Copy(entry.Phases, completed.Phases, entry.Phases.Length);
            nextHistory = (nextHistory + 1) % history.Length;
            if (historyCount < history.Length)
                historyCount++;

            Array.Clear(entry.Phases, 0, entry.Phases.Length);
            entry.Id = 0;
            entry.TimeTicks = 0;
            activeCount--;
            return true;
        }
    }

    internal Snapshot GetSnapshot()
    {
        TaskSummary[] tasks;
        var phaseSamples = new Sample[TaskLabels.Length, PhaseLabels.Length][];
        int pending;
        long skipped;
        lock (gate)
        {
            pending = activeCount;
            skipped = skippedTasks;
            tasks = new TaskSummary[historyCount];
            for (int i = 0; i < tasks.Length; i++)
            {
                int index = (nextHistory + history.Length - 1 - i) % history.Length;
                var entry = history[index];
                var phases = new List<PhaseSummary>();
                for (int phase = 0; phase < entry.Phases.Length; phase++)
                {
                    var total = entry.Phases[phase];
                    if (total.Succeeded != 0 || total.Failed != 0)
                        phases.Add(new PhaseSummary((PhaseKind)phase, total));
                }
                tasks[i] = new TaskSummary(entry.Id, entry.Kind, entry.TimeTicks, entry.Succeeded, phases);
            }

            for (int kind = 0; kind < TaskLabels.Length; kind++)
                for (int phase = 0; phase < PhaseLabels.Length; phase++)
                    phaseSamples[kind, phase] = phaseWindows[kind, phase].Copy();
        }

        var taskSamples = new List<Sample>[TaskLabels.Length];
        foreach (var task in tasks)
        {
            int kind = (int)task.Kind;
            if (taskSamples[kind] == null)
                taskSamples[kind] = new List<Sample>();
            taskSamples[kind].Add(new Sample(task.Elapsed.Ticks, task.Succeeded));
        }

        var groups = new List<TaskStatistics>();
        for (int kind = 0; kind < TaskLabels.Length; kind++)
        {
            var phases = new List<PhaseStatistics>();
            for (int phase = 0; phase < PhaseLabels.Length; phase++)
            {
                var samples = phaseSamples[kind, phase];
                if (samples.Length != 0)
                    phases.Add(new PhaseStatistics((PhaseKind)phase, new LatencyStatistics(samples)));
            }
            if (taskSamples[kind] != null || phases.Count != 0)
            {
                var total = taskSamples[kind] == null ? default : new LatencyStatistics(taskSamples[kind].ToArray());
                groups.Add(new TaskStatistics((TaskKind)kind, total, phases));
            }
        }
        return new Snapshot(tasks, groups, pending, skipped);
    }

    internal sealed class Snapshot
    {
        internal IReadOnlyList<TaskSummary> Tasks
        {
            get;
        }
        internal IReadOnlyList<TaskStatistics> Groups
        {
            get;
        }
        internal int ActiveTasks
        {
            get;
        }
        internal long SkippedTasks
        {
            get;
        }

        internal Snapshot(TaskSummary[] tasks, List<TaskStatistics> groups, int activeTasks, long skippedTasks)
        {
            Tasks = Array.AsReadOnly(tasks);
            Groups = groups.AsReadOnly();
            ActiveTasks = activeTasks;
            SkippedTasks = skippedTasks;
        }

        internal string ToSummaryText()
        {
            var text = new StringBuilder();
            text.AppendLine("Task timing summary (milliseconds)");
            text.AppendFormat(CultureInfo.InvariantCulture, "Retained finished tasks {0}, in progress {1}, skipped at capacity {2}",
                Tasks.Count, ActiveTasks, SkippedTasks).AppendLine();
            text.AppendLine("Task samples come from retained history. Phase samples include recent reports by task type and phase, including tasks in progress.");
            text.AppendFormat(CultureInfo.InvariantCulture,
                "Samples include successes and failures. P50, P95, and P99 require {0}, {1}, and {2} samples respectively. — means insufficient samples.",
                MinP50Samples, MinP95Samples, MinP99Samples).AppendLine();
            foreach (var group in Groups)
            {
                text.AppendLine(TaskLabels[(int)group.Kind].English);
                AppendStatistics(text, "Total task time", group.Total);
                foreach (var phase in group.Phases)
                    AppendStatistics(text, PhaseLabels[(int)phase.Kind].English, phase.Latency);
            }
            return text.ToString();
        }

        static void AppendStatistics(StringBuilder text, string label, LatencyStatistics stats)
        {
            text.AppendFormat(CultureInfo.InvariantCulture,
                "  {0} samples {1}, succeeded {2}, failed {3}, P50 {4}, P95 {5}, P99 {6}",
                label, stats.Count, stats.Succeeded, stats.Failed, Milliseconds(stats.P50), Milliseconds(stats.P95), Milliseconds(stats.P99))
                .AppendLine();
        }

        static string Milliseconds(TimeSpan? elapsed) =>
            elapsed.HasValue ? elapsed.Value.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture) : "—";
    }

    internal static string TaskLabel(TaskKind kind) => UiText.Choose(TaskLabels[(int)kind].English, TaskLabels[(int)kind].Chinese);
    internal static string PhaseLabel(PhaseKind kind) => UiText.Choose(PhaseLabels[(int)kind].English, PhaseLabels[(int)kind].Chinese);

    internal sealed class TaskSummary
    {
        internal long Id
        {
            get;
        }
        internal TaskKind Kind
        {
            get;
        }
        internal TimeSpan Elapsed
        {
            get;
        }
        internal bool Succeeded
        {
            get;
        }
        internal IReadOnlyList<PhaseSummary> Phases
        {
            get;
        }

        internal TaskSummary(long id, TaskKind kind, long ticks, bool succeeded, List<PhaseSummary> phases)
        {
            Id = id;
            Kind = kind;
            Elapsed = TimeSpan.FromTicks(ticks);
            Succeeded = succeeded;
            Phases = phases.AsReadOnly();
        }
    }

    internal readonly struct PhaseSummary
    {
        internal PhaseKind Kind
        {
            get;
        }
        internal long Count => Add(Succeeded, Failed);
        internal long Succeeded
        {
            get;
        }
        internal long Failed
        {
            get;
        }
        internal TimeSpan Total
        {
            get;
        }

        internal PhaseSummary(PhaseKind kind, PhaseTotals total)
        {
            Kind = kind;
            Succeeded = total.Succeeded;
            Failed = total.Failed;
            Total = TimeSpan.FromTicks(total.Ticks);
        }
    }

    internal sealed class TaskStatistics
    {
        internal TaskKind Kind
        {
            get;
        }
        internal LatencyStatistics Total
        {
            get;
        }
        internal IReadOnlyList<PhaseStatistics> Phases
        {
            get;
        }

        internal TaskStatistics(TaskKind kind, LatencyStatistics total, List<PhaseStatistics> phases)
        {
            Kind = kind;
            Total = total;
            Phases = phases.AsReadOnly();
        }
    }

    internal readonly struct PhaseStatistics
    {
        internal PhaseKind Kind
        {
            get;
        }
        internal LatencyStatistics Latency
        {
            get;
        }

        internal PhaseStatistics(PhaseKind kind, LatencyStatistics latency)
        {
            Kind = kind;
            Latency = latency;
        }
    }

    internal readonly struct LatencyStatistics
    {
        internal int Count
        {
            get;
        }
        internal int Succeeded
        {
            get;
        }
        internal int Failed => Count - Succeeded;
        internal TimeSpan? P50
        {
            get;
        }
        internal TimeSpan? P95
        {
            get;
        }
        internal TimeSpan? P99
        {
            get;
        }

        internal LatencyStatistics(Sample[] samples)
        {
            Count = samples.Length;
            int succeeded = 0;
            foreach (var sample in samples)
                if (sample.Succeeded)
                    succeeded++;
            Succeeded = succeeded;

            if (Count >= MinP50Samples)
                Array.Sort(samples, (a, b) => a.Ticks.CompareTo(b.Ticks));
            P50 = Percentile(samples, 50, MinP50Samples);
            P95 = Percentile(samples, 95, MinP95Samples);
            P99 = Percentile(samples, 99, MinP99Samples);
        }

        static TimeSpan? Percentile(Sample[] sorted, int percentile, int minimum)
        {
            if (sorted.Length < minimum)
                return null;
            int rank = (sorted.Length * percentile + 99) / 100;
            return TimeSpan.FromTicks(sorted[rank - 1].Ticks);
        }
    }

    sealed class Entry
    {
        internal readonly PhaseTotals[] Phases = new PhaseTotals[PhaseLabels.Length];
        internal long Id, TimeTicks; // 进行中保存起点，已结束保存耗时。
        internal TaskKind Kind;
        internal bool Succeeded;
    }

    internal struct PhaseTotals
    {
        internal long Succeeded, Failed, Ticks;

        internal void Record(long ticks, bool succeeded)
        {
            if (succeeded)
                Succeeded = Add(Succeeded, 1);
            else
                Failed = Add(Failed, 1);
            Ticks = Add(Ticks, ticks);
        }
    }

    internal readonly struct Sample
    {
        internal readonly long Ticks;
        internal readonly bool Succeeded;

        internal Sample(long ticks, bool succeeded)
        {
            Ticks = ticks;
            Succeeded = succeeded;
        }
    }

    sealed class SampleWindow
    {
        readonly Sample[] samples;
        int next, count;

        internal SampleWindow(int capacity) => samples = new Sample[capacity];

        internal void Add(Sample sample)
        {
            samples[next] = sample;
            next = (next + 1) % samples.Length;
            if (count < samples.Length)
                count++;
        }

        internal Sample[] Copy()
        {
            if (count == 0)
                return Array.Empty<Sample>();
            var copy = new Sample[count];
            Array.Copy(samples, copy, count);
            return copy;
        }
    }

    static Entry[] CreateEntries(int capacity)
    {
        var entries = new Entry[capacity];
        for (int i = 0; i < entries.Length; i++)
            entries[i] = new Entry();
        return entries;
    }

    static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

    static long ElapsedTicks(long start, long end)
    {
        if (end <= start)
            return 0;
        double ticks = (end - (double)start) * TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        return ticks >= long.MaxValue ? long.MaxValue : (long)ticks;
    }
}
