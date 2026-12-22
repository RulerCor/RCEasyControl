using System;
using System.Diagnostics;
using System.Threading.Tasks;

// Process-local timing only. Neither window names, speech nor user text enter this sink.
static class Ledger
{
    internal static readonly ActivityJournal Shared = new ActivityJournal();
    internal static void Record(ActivityJournal.TaskRun run, ActivityJournal.PhaseKind kind, Stopwatch watch, bool ok)
        => run.RecordPhase(kind, watch.Elapsed, ok);
    internal static async Task<T> Measure<T>(ActivityJournal.TaskRun run, ActivityJournal.PhaseKind kind, Func<Task<T>> operation)
    {
        var watch = Stopwatch.StartNew();
        bool success = false;
        try
        {
            T value = await operation().ConfigureAwait(false);
            success = true;
            return value;
        }
        finally { Record(run, kind, watch, success); }
    }
}
