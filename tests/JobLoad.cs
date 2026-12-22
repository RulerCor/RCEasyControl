using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Globalization;

// Only the six practice processes created by this benchmark can be targets.
internal static class JobLoad
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const int Jobs = 6;
    static readonly int[] Limits = { 1, 2, 3, 4, 6 };
    static readonly string[] Cities = { "上海", "杭州", "苏州", "南京", "武汉", "深圳" };
    static Process host;
    static long Stamp() => Stopwatch.GetTimestamp();
    static double Ms(long delta) => delta * 1000d / Stopwatch.Frequency;
    static string F(double n) => n.ToString("F5", Inv);
    static void Need(bool ok,string msg) { if(!ok) throw new InvalidDataException(msg); }

    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr handle,int index,StringBuilder value,int count,out int needed);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();

    static bool Isolated()
    {
        const string prefix="RCEasyControl-RangeChecks-";
        var s=new StringBuilder(256);
        return GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()),2,s,512,out _) &&
            s.ToString().StartsWith(prefix,StringComparison.Ordinal) &&
            Guid.TryParseExact(s.ToString().Substring(prefix.Length),"N",out _);
    }
    sealed class Work
    {
        public Runbook Job;
        public string Value;
        public int Reviews;
        public long Start, Review, End;
        public Work(Target t, int i, int cohort, int round, int position)
        {
            Value=Cities[i]+"-"+cohort.ToString("00", Inv)+(round+10).ToString("000", Inv)+position.ToString("0", Inv);
            Job=new Runbook {
                Scope=new Session(t,true,false,false,false),
                TaskText="在「目的地」输入 "+Value+"\n点击 查询\n核对 已查询 "+Value,
                Ask=r => {
                    Need(++Reviews==1 && r.Message.Contains(Value),"Approval target differs");
                    Review=Stamp();
                    return Task.FromResult(true);
                },
                Note=_=>{}, Show=_=>{}, Phase=_=>{}, Highlight=(f,it,p)=>{}
            };
        }
        public async Task Execute(SemaphoreSlim gate,Task go,CancellationToken ct)
        {
            await go.ConfigureAwait(false);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Start=Stamp();
                await Job.Start(ct).ConfigureAwait(false);
                End=Stamp();
            }
            finally { gate.Release(); }
        }
    }

    static async Task Batch(Target[] targets,int cap,int cohort,int round,int position,
        StreamWriter totals,StreamWriter times,CancellationToken ct)
    {
        using var slots=new SemaphoreSlim(cap,cap);
        var jobs=targets.Select((t,i)=>new Work(t,i,cohort,round,position)).ToArray();
        var go=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var all=Task.WhenAll(jobs.Select(j=>j.Execute(slots,go.Task,ct)));
            var cost=host.TotalProcessorTime;
            long start=Stamp();
            go.TrySetResult(true);
            await all.ConfigureAwait(false);
            long finished=Stamp();
            var used=host.TotalProcessorTime-cost;
            host.Refresh();
            var prefix=string.Join(",",new object[]{cohort,round<0?"warmup":"sample",round,position,cap});
            int overlap=jobs.Max(at=>jobs.Count(w=>w.Start<=at.Start && at.Start<w.End));
            Need(overlap>=1 && overlap<=cap,"Concurrency limit");
            for(int i=0;i<Jobs;i++)
            {
                var j=jobs[i];
                var r=j.Job.Scope.Last;
                Need(r!=null && r.View.classic && r.View.image==null && r.View.target==targets[i],"Control path");
                Need(j.Reviews==1 && j.Job.Steps==2 && j.Job.Verified && string.IsNullOrEmpty(j.Job.Scope.StopWarning),"Work not verified");
                Need(r.Has("已查询 "+j.Value) && !jobs.Any(other=>other!=j && r.Has("已查询 "+other.Value)),"Response mismatch");
                Need(start<=j.Start && j.Start<j.Review && j.Review<j.End && j.End<=finished,"Clock order");
                times.WriteLine(prefix+","+string.Join(",",new object[]{i+1,F(Ms(j.Start-start)),F(Ms(j.Review-j.Start)),F(Ms(j.End-j.Review)),F(Ms(j.End-j.Start)),
                    F(Ms(j.End-start)),j.Reviews,j.Job.Steps,1}));
            }
            var span=Ms(finished-start);
            totals.WriteLine(prefix+","+string.Join(",",new object[]{Jobs,overlap,F(span),F(used.TotalMilliseconds),F(host.WorkingSet64/(1024d*1024)),1}));
        }
        finally
        {
            foreach(var item in jobs) item.Job.Scope.End();
        }
    }
    static async Task Run(int cohort,int take)
    {
        var children=new List<Process>();
        using var quit=new CancellationTokenSource(TimeSpan.FromSeconds(73));
        var ct=quit.Token;
        using var total=new StreamWriter(new FileStream("batches.csv",FileMode.CreateNew),new UTF8Encoding(false)){AutoFlush=true};
        using var times=new StreamWriter(new FileStream("tasks.csv",FileMode.CreateNew),new UTF8Encoding(false)){AutoFlush=true};
        const string prefix="group,phase,round,position,cap,";
        total.WriteLine(prefix+"windows,peak_overlap,elapsed_ms,host_cpu_ms,ws_after_mib,verified");
        times.WriteLine(prefix+"window,admission_ms,review_ms,review_to_end_ms,active_ms,end_ms,approvals,steps,verified");
        try
        {
            for(int i=0;i<Jobs;i++) children.Add(Demo.Spawn());
            var targets=await Task.WhenAll(children.Select(p=>Task.Run(()=>Demo.Wait(p,ct))));
            Need(targets.Select(t=>t.H).Distinct().Count()==Jobs && targets.Select(t=>t.Pid).Distinct().Count()==Jobs,"Distinct windows");
            for(int round=-2;round<take;round++)
            {
                int r=round+100+cohort*2;
                for(int k=0;k<Limits.Length;k++)
                {
                    ct.ThrowIfCancellationRequested();
                    int offset=(r+(r/5%2==1?-k:k)+5)%5;
                    await Batch(targets,Limits[offset],cohort,round,k+1,total,times,ct);
                }
            }
        }
        finally
        {
            quit.Cancel();
            foreach(var child in children) Demo.Close(child);
            foreach(var child in children) {
                if(!child.WaitForExit(1800)) { child.Kill();child.WaitForExit(500); }
                child.Dispose();
            }
        }
    }
    [STAThread]
    static int Main(string[] args)
    {
        if(!Isolated())return 2;
        if(args.Length==1&&args[0]=="--practice")return Entry.Main(args);
        if(args.Length!=2 || !int.TryParse(args[0],out int group) || group<1 || group>99 ||
            !int.TryParse(args[1],out int n) || n<1 || n>30)return 2;
        try
        {
            host=Process.GetCurrentProcess();
            Run(group,n).GetAwaiter().GetResult();
            Console.WriteLine("PASS "+n+" samples per condition, six practice windows");
            return 0;
        }
        catch(Exception e){ Console.Error.WriteLine(e.GetType().Name+": "+e.Message);return 1; }
        finally {host?.Dispose();}
    }
}
