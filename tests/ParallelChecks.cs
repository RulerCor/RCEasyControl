using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

static class ParallelChecks
{
    static readonly CancellationToken None = CancellationToken.None;
    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
    static async Task Limit(Task task, int ms = 15000)
    {
        if (await Task.WhenAny(task, Task.Delay(ms)) != task)
            throw new Exception("Deadline exceeded");
        await task;
    }
    static TaskCompletionSource<bool> Gate() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    static Runbook Job(Target t, string city, Func<Review, Task<bool>> ask, Action<string> phase = null) => new Runbook
    {
        Scope = new Session(t, true, false, false, false),
        TaskText = "在「目的地」输入 " + city + "\n点击 查询\n核对 已查询 " + city,
        Ask = ask,
        Note = s => { },
        Show = f => { },
        Phase = phase ?? (_ => { }),
        Highlight = (f, i, p) => { }
    };
    static async Task Run()
    {
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(55)))
        {
            var ct = stop.Token;
            var children = new List<Process>();
            var jobs = new List<Runbook>();
            try
            {
                for (int i = 0; i < 4; i++)
                    children.Add(Demo.Spawn());
                var targets = await Task.WhenAll(children.Select(child => Task.Run(() => Demo.Wait(child, ct))));
                Check(targets.Select(t => t.H).Distinct().Count() == 4, "four unique process-bound targets");
                string[] cities = { "上海", "杭州", "苏州", "南京" };
                var held = Gate();
                var all = Gate();
                int ready = 0;
                for (int k = 0; k < 4; k++)
                {
                    int index = k;
                    jobs.Add(Job(targets[k], cities[k], review =>
                    {
                        if (!review.Message.Contains(cities[index]))
                            throw new Exception("Mixed approval body");
                        if (Interlocked.Increment(ref ready) == 4)
                            all.SetResult(true);
                        return held.Task;
                    }));
                }
                var pending = jobs.Select(j => j.Start(ct)).ToArray();
                await Limit(all.Task);
                Check(ready == 4 && pending.All(p => !p.IsCompleted), "all four approvals can remain pending independently");
                var now = Stopwatch.StartNew();
                held.TrySetResult(true);
                await Limit(Task.WhenAll(pending));
                Check(jobs.All(job => job.Verified && job.Steps == 2), "four concurrent two-step tasks and result verification, " + now.ElapsedMilliseconds + " ms");
                for (int k = 0; k < 4; k++)
                {
                    var f = jobs[k].Scope.Last;
                    Check(f.Has("已查询 " + cities[k]) && !cities.Where((_, i) => i != k).Any(x => f.Has("已查询 " + x)), "no cross-window write in task " + (k + 1));
                }
                var first = Gate();
                var release = Gate();
                var waiting = Gate();
                var a = Job(targets[0], "深圳", _ => { first.TrySetResult(true); return release.Task; });
                var b = Job(targets[0], "重庆", _ => Task.FromResult(true), s => { if (s == WindowQueue.Waiting) waiting.TrySetResult(true); });
                var c = Job(targets[0], "北京", _ => throw new Exception("Cancelled task entered review"));
                jobs.AddRange(new[] { a, b, c });
                var active = a.Start(ct);
                await Limit(first.Task);
                var next = b.Start(ct);
                await Limit(waiting.Task);
                using (var cancelled = new CancellationTokenSource())
                {
                    var late = c.Start(cancelled.Token);
                    cancelled.Cancel();
                    try
                    {
                        await Limit(late, 2000);
                    }
                    catch (OperationCanceledException) { }
                    Check(late.IsCanceled && !next.IsCompleted && b.Scope.Last == null, "cancelling a queued job preserves the preceding jobs");
                }
                release.TrySetResult(true);
                await Limit(Task.WhenAll(active, next));
                Check(a.Scope.Last.Has("已查询 深圳") && b.Scope.Last.Has("已查询 重庆") && c.Scope.Last == null, "same-window submissions preserve order");
                var frames = await Task.WhenAll(jobs.Take(4).Select(job => Task.Run(async () =>
                {
                    using (var cancel = new CancellationTokenSource(12000))
                    {
                        var s = new Session(job.Scope.Target, true, true, false, false);
                        try
                        {
                            return await s.Read(true, false, cancel.Token);
                        }
                        finally { s.End(); }
                    }
                })));
                Check(frames.Select(f => f.View.target.H).Distinct().Count() == 4 && frames.All(f => f.View.image != null && f.View.image.IsFrozen), "four simultaneous independent picture reads");
            }
            finally
            {
                stop.Cancel();
                foreach (var job in jobs)
                    job.Scope.End();
                foreach (var child in children)
                {
                    Demo.Close(child);
                    if (!child.WaitForExit(2200))
                    {
                        child.Kill();
                        child.WaitForExit();
                    }
                    child.Dispose();
                }
            }
        }
    }
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--practice")
            return Entry.Main(args);
        try
        {
            Run().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
