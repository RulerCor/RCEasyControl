using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

// Build with -TestMain RunbookChecks -TestSources tests/RunbookChecks.cs.
// Use an interactive desktop and pass --store-root <existing scratch directory>.
static class RunbookChecks
{
    const string DemoTitle = "RCEasyControl  ·  行程查询";
    const string FixtureTitle = "RCEasyControl Runbook Checks";
    const string Ready = "Ready fixture";
    const string Pending = "Pending fixture";
    const string AuditZero = "Audit writes=0 lookups=0 inspections=0 saves=0";
    const string AuditWrite = "Audit writes=1 lookups=0 inspections=0 saves=0";
    const int FixtureMessage = 0x8073;
    const int FixtureReceipt = 0x51;
    const int TestDeadlineMs = 5000;
    static readonly CancellationToken NoCancel = CancellationToken.None;

    enum Change
    {
        ScheduleReady = 1, ScheduleGone, BecomeReady, RenameLookupOnWrite
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--practice")
            return Entry.Main(args);
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Length == 1 && args[0] == "--runbook-fixture")
        {
            Forms.Application.EnableVisualStyles();
            using (var fixture = new PracticeForm())
                Forms.Application.Run(fixture);
            return 0;
        }
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length != 2 || args[0] != "--store-root" || !Directory.Exists(args[1]))
        {
            Console.Error.WriteLine("Usage: RunbookChecks.exe --store-root <existing scratch directory>");
            return 2;
        }
        // Resolve the supplied root before starting any checks. Never open the default LocalStore.
        string scratch = Path.GetFullPath(args[1]);
        return Task.Run(() => Run(scratch)).GetAwaiter().GetResult();
    }

    static async Task<int> Run(string scratch)
    {
        int passed = 0, failed = 0;
        var elapsed = Stopwatch.StartNew();
        async Task Case(string name, Func<Task> check)
        {
            var timer = Stopwatch.StartNew();
            try
            {
                await check();
                passed++;
                Console.WriteLine("PASS {0} ({1} ms)", name, timer.ElapsedMilliseconds);
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine("FAIL {0} ({1} ms)\n{2}", name, timer.ElapsedMilliseconds, error);
            }
        }

        await Case("compile supported instructions and enforce limits", () => Sync(CheckParser));
        await Case("product practice: native capture, ordered writes and result", CheckDemo);
        await Case("dry run and read-only leave the fixture untouched", () => WithFixture(CheckDry));
        await Case("batch approval binds ordered direct actions", () => WithFixture(CheckBatch));
        await Case("batch rejection leaves every action untouched", () => WithFixture(CheckBatchDenial));
        await Case("opt out of batch approval", () => WithFixture(CheckSingleReviews));
        await Case("sensitive label requires per-step approval; refusal stops later writes", () => WithFixture(CheckRiskDenial));
        await Case("stop during pause prevents later actions", () => WithFixture(CheckCancelPause));
        await Case("revoke while a review is open; late approval cannot write", () => WithFixture(CheckCancelReview));
        await Case("stop a pending text wait", () => WithFixture(CheckCancelWait));
        await Case("wait for appearance and disappearance before operating", () => WithFixture(CheckWait));
        await Case("failed verification blocks later writes", () => WithFixture(CheckFailedVerify));
        await Case("used, superseded, expired and revoked observations are rejected", () => WithFixture(CheckTokens));
        await Case("changed control invalidates the remaining batch approval", () => WithFixture(CheckBatchDrift));
        await Case("control and picture authorization are enforced", () => WithFixture(CheckAuthorization));
        await Case("API keys and recipes are encrypted, with key retention opt-in", () => Sync(() => WithStore(scratch, CheckEncryptedStore)));
        await Case("an unreadable empty library can be initialized again", () => Sync(() => WithStore(scratch, CheckResetStore)));

        await Case("malformed point syntax is rejected before earlier writes", () => WithFixture(CheckMalformedPoint));
        await Case("empty quoted condition is rejected before earlier writes", () => WithFixture(CheckEmptyCondition));
        await Case("explicit select cannot press an ordinary button", () => WithFixture(CheckVerb));
        await Case("verification checks the live window before allowing an action", () => WithFixture(CheckFreshVerification));
        await Case("invalidating an observation while review is open blocks dispatch", () => WithFixture(CheckInvalidateReview));
        await Case("a corrupt replacement can recover the previous task library", () => Sync(() => WithStore(scratch, CheckRecoverLibrary)));
        await Case("an invalid save leaves the previous library readable", () => Sync(() => WithStore(scratch, CheckInvalidSave)));

        Console.WriteLine("{0} passed, {1} failed ({2} ms)", passed, failed, elapsed.ElapsedMilliseconds);
        return failed == 0 ? 0 : 1;
    }

    static Task Sync(Action check)
    {
        check();
        return Task.CompletedTask;
    }

    static async Task WithFixture(Func<Fixture, Task> check)
    {
        string exe;
        using (var self = Process.GetCurrentProcess())
            exe = self.MainModule.FileName;
        using (var fixture = new Fixture(Process.Start(new ProcessStartInfo(exe, "--runbook-fixture") { UseShellExecute = false }), FixtureTitle))
            await check(fixture);
    }

    static void WithStore(string root, Action<string, LocalStore> check)
    {
        string directory = Path.Combine(root, "runbook-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            check(directory, new LocalStore(directory));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static Exception Failure(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) { return error; }
        throw new InvalidOperationException("Expected operation to fail.");
    }

    static async Task<Exception> FailureAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception error) { return error; }
        throw new InvalidOperationException("Expected operation to fail.");
    }

    static async Task Deadline(Task operation)
    {
        using (var stop = new CancellationTokenSource())
        {
            var timeout = Task.Delay(TestDeadlineMs, stop.Token);
            Require(await Task.WhenAny(operation, timeout) == operation, "Timed out waiting for the test operation.");
            stop.Cancel();
            await operation;
        }
    }

    static TaskCompletionSource<bool> Signal() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    static void CheckParser()
    {
        var plan = Instruction.Compile("\r\n在「目的地」输入 成都\nTYPE #7 苏州\r\nclick Lookup\npause 250 ms\nwait for 「Ready fixture」\n等待消失 Pending fixture\nverify Ready fixture\n滚动 @5， 6 -10\ndrag @8,9 to @10,11\n");
        Require(plan.Select(i => i.kind).SequenceEqual(new[] { "control", "control", "control", "delay", "wait", "gone", "verify", "point", "point" }), "Instruction order or kind changed.");
        Require(plan[1].source == "在 #7 输入 苏州" && plan[2].source == "点击 Lookup", "English aliases did not normalize to valid controls.");
        Require(plan[3].duration == 250 && plan[4].operand == Ready && plan[4].duration == 6000 && plan[6].duration == 0, "Condition or delay was decoded incorrectly.");
        Require(plan[7].pointer.delta == -10 && plan[8].pointer.endY == 11 && plan[8].Changes && !plan[4].Changes, "Point command or mutation classification is incorrect.");
        Require(Instruction.Compile(string.Join("\n", Enumerable.Repeat("pause 1", 32))).Length == 32, "32-line boundary rejected.");
        Require(Instruction.Compile("暂停 10000\n暂停 10000\n暂停 10000").Length == 3, "30-second boundary rejected.");
        var invalid = new[] { null, " \n", "open https://example.invalid", "输入 a\0b", "暂停 0", "pause 10001", "pause 999999999999", "等待出现", "verify " + new string('a', 201),
            "scroll @1,2 0", "scroll @1,2 11", "拖动 @1,2", "双击 @1,2 4", "click @999999999999,2", new string('a', 8001),
            string.Join("\n", Enumerable.Repeat("pause 1", 33)), "暂停 10000\n暂停 10000\n暂停 10000\n暂停 1" };
        for (int i = 0; i < invalid.Length; i++)
        {
            try
            {
                Instruction.Compile(invalid[i]);
            }
            catch (Exception) { continue; }
            throw new InvalidOperationException("Invalid instruction accepted at index " + i + ".");
        }
    }

    static Runbook Job(Session scope, string script, List<Review> reviews = null, List<Frame> frames = null)
    {
        return new Runbook
        {
            Scope = scope,
            TaskText = script,
            Ask = review => { reviews?.Add(review); return Task.FromResult(true); },
            Show = frame => frames?.Add(frame),
            Phase = _ => { },
            Note = _ => { },
            Highlight = (frame, item, point) => { }
        };
    }

    static async Task CheckDemo()
    {
        using (var fixture = new Fixture(Demo.Spawn(), DemoTitle))
        {
            var frames = new List<Frame>();
            var job = Job(fixture.Scope(picture: true), Demo.Script, frames: frames);
            job.Demo = true;
            job.Ask = _ => throw new InvalidOperationException("Product practice asked for an external confirmation.");
            await job.Start(NoCancel);
            Require(job.Steps == 2 && job.Verified && job.Final == "已核对结果", "Product practice did not verify two ordered actions.");
            Require(frames.First().Has("等待查询") && frames.Last().Has("已查询 上海"), "Practice never reached the expected live result.");
            Require(frames.Last().View.image != null && frames.Last().View.image.IsFrozen, "The selected practice window was not captured.");
        }
    }

    static async Task CheckDry(Fixture fixture)
    {
        var job = Job(fixture.Scope(), "输入 成都\n点击 Lookup\n等待出现 Missing fixture\n核对 Missing fixture\n暂停 10000");
        job.Dry = true;
        job.Ask = _ => throw new InvalidOperationException("Dry run asked for approval.");
        await Deadline(job.Start(NoCancel));
        Require(job.Steps == 0 && !job.Verified && job.Final == "演练结束", "Dry run claimed it wrote or verified live state.");
        var read = Job(fixture.Scope(), "unsupported task");
        read.ReadOnly = true;
        read.Ask = job.Ask;
        await read.Start(NoCancel);
        Require(read.Steps == 0 && read.Final == "已读取", "Read-only did not bypass task execution.");
        fixture.AssertAudit(AuditZero);
    }

    static async Task CheckBatch(Fixture fixture)
    {
        var reviews = new List<Review>();
        var frames = new List<Frame>();
        var job = Job(fixture.Scope(), "在「Destination」输入 苏州\n点击 Lookup\n核对 Looked up 苏州", reviews, frames);
        await job.Start(NoCancel);
        Require(reviews.Count == 1, "Expected one combined review, got " + reviews.Count + ".");
        var message = reviews[0].Message;
        int fill = message.IndexOf("苏州", StringComparison.Ordinal);
        Require(fill >= 0 && message.IndexOf("Lookup", fill, StringComparison.Ordinal) > fill, "Combined review did not show both writes in order.");
        Require(job.Steps == 2 && job.Verified && frames.Last().Has("Looked up 苏州"), "Lookup did not receive the preceding edit value.");
        Require(frames.Any(f => f.Added > 0 && f.Removed > 0 && f.Changed.Any(s => s.Contains("Looked up 苏州"))), "Frame differences did not track the new result.");
        fixture.AssertAudit("Audit writes=1 lookups=1 inspections=0 saves=0");
    }

    static async Task CheckBatchDenial(Fixture fixture)
    {
        var job = Job(fixture.Scope(), "输入 苏州\n点击 Lookup");
        int reviews = 0;
        job.Ask = review =>
        {
            reviews++;
            Require(review.Message.Contains("苏州") && review.Message.Contains("Lookup"), "The refusal was not for the combined review.");
            return Task.FromResult(false);
        };
        var error = await FailureAsync(() => job.Start(NoCancel));
        Require(error is OperationCanceledException && reviews == 1 && job.Steps == 0, "Declining the combined review did not cancel the task.");
        fixture.AssertAudit(AuditZero);
    }

    static async Task CheckSingleReviews(Fixture fixture)
    {
        var reviews = new List<Review>();
        var job = Job(fixture.Scope(), "输入 苏州\n点击 Lookup", reviews);
        job.CanBatch = false;
        await job.Start(NoCancel);
        Require(reviews.Select(r => r.Control?.op).SequenceEqual(new[] { "set", "press" }), "Disabling batch approval did not result in two ordered reviews.");
        fixture.AssertAudit("Audit writes=1 lookups=1 inspections=0 saves=0");
    }

    static async Task CheckRiskDenial(Fixture fixture)
    {
        var controls = new List<string>();
        var job = Job(fixture.Scope(), "输入 南京\n点击 保存预览\n点击 Lookup");
        job.Ask = review =>
        {
            controls.Add(review.Control?.name);
            return Task.FromResult(controls.Count == 1);
        };
        var error = await FailureAsync(() => job.Start(NoCancel));
        Require(error is OperationCanceledException && job.Steps == 1 && controls.SequenceEqual(new[] { "Destination", "保存预览" }), "Sensitive operation was bundled or a later command ran after refusal.");
        fixture.AssertAudit(AuditWrite);
    }

    static async Task CheckCancelPause(Fixture fixture)
    {
        using (var cancel = new CancellationTokenSource())
        {
            var atPause = Signal();
            var job = Job(fixture.Scope(), "输入 南京\n暂停 10000\n点击 Lookup");
            job.Phase = phase => { if (phase == "指令 2 / 3") atPause.TrySetResult(true); };
            var run = FailureAsync(() => job.Start(cancel.Token));
            try
            {
                await Deadline(atPause.Task);
            }
            finally
            {
                cancel.Cancel();
            }
            await Deadline(run);
            Require(await run is OperationCanceledException && job.Steps == 1, "Pause cancellation failed or a later write completed.");
            fixture.AssertAudit(AuditWrite);
        }
    }

    static async Task CheckCancelReview(Fixture fixture)
    {
        var scope = fixture.Scope();
        var entered = Signal();
        var approval = Signal();
        var job = Job(scope, "点击 Lookup");
        job.Ask = _ => { entered.TrySetResult(true); return approval.Task; };
        var run = FailureAsync(() => job.Start(NoCancel));
        try
        {
            await Deadline(entered.Task);
            scope.End();
        }
        finally
        {
            approval.TrySetResult(true);
        }
        await Deadline(run);
        Require(await run is OperationCanceledException && !scope.Active && scope.Last == null && job.Steps == 0, "Revoked review allowed a late write or republished its observation.");
        fixture.AssertAudit(AuditZero);
    }

    static async Task CheckCancelWait(Fixture fixture)
    {
        var scope = fixture.Scope();
        var frame = await scope.Read(false, false, NoCancel);
        var wait = FailureAsync(() => scope.WaitText("Missing fixture", false, 6000, frame, NoCancel));
        Require(!wait.IsCompleted, "Missing text did not enter a pending wait.");
        scope.End();
        await Deadline(wait);
        Require(await wait is OperationCanceledException && scope.Last == null, "Revoking the session did not cancel its text wait.");
        fixture.AssertAudit(AuditZero);
    }

    static async Task CheckWait(Fixture fixture)
    {
        var frames = new List<Frame>();
        var job = Job(fixture.Scope(), "等待出现 Ready fixture\n等待消失 Pending fixture\n核对 Ready fixture\n点击 Inspect\n核对 Inspection ready", frames: frames);
        job.Phase = phase =>
        {
            if (phase == "指令 1 / 5")
                fixture.Mutate(Change.ScheduleReady);
            if (phase == "指令 2 / 5")
                fixture.Mutate(Change.ScheduleGone);
        };
        await job.Start(NoCancel);
        Require(frames.First().Has(Pending) && !frames.First().Has(Ready), "The first observation did not precede the transition.");
        Require(frames[1].Has(Ready) && frames[1].Has(Pending), "Appearance did not wait for new text.");
        Require(frames[2].Has(Ready) && !frames[2].Has(Pending), "Disappearance did not wait for old text to be removed.");
        Require(frames.Last().Has(Ready) && !frames.Last().Has(Pending) && frames.Last().Has("Inspection ready"), "The live conditions did not precede the action.");
        Require(job.Steps == 1 && job.Verified && job.Final == "已核对结果", "Text conditions should not count as control writes.");
        fixture.AssertAudit("Audit writes=0 lookups=0 inspections=1 saves=0");
    }

    static async Task CheckFailedVerify(Fixture fixture)
    {
        var scope = fixture.Scope();
        var frame = await scope.Read(false, false, NoCancel);
        var wait = scope.WaitText(Pending, true, 150, frame, NoCancel);
        Require(!wait.IsCompleted, "Disappearance check did not wait for the timeout.");
        var timeout = await FailureAsync(() => wait);
        Require(timeout.Message.Contains("仍能看到"), "A visible condition did not time out.");
        var job = Job(scope, "verify Missing fixture\n点击 Inspect");
        var error = await FailureAsync(() => job.Start(NoCancel));
        Require(error.Message.Contains("未找到") && job.Steps == 0 && !job.Verified, "Missing text did not block execution.");
        fixture.AssertAudit(AuditZero);
    }

    static async Task CheckTokens(Fixture fixture)
    {
        var scope = fixture.Scope();
        var old = await scope.Read(false, false, NoCancel);
        Require(scope.Match(old.View.token) == old, "A fresh observation could not be matched.");
        var current = await scope.Read(false, false, NoCancel);
        Failure(() => scope.Match(old.View.token));
        var step = Desktop.Parse(current.View, "点击 Lookup");
        var updated = await scope.Act(current, step, null, false, _ => Task.FromResult(true), NoCancel);
        Failure(() => scope.Match(current.View.token));
        await FailureAsync(() => scope.Act(current, step, null, false, _ => Task.FromResult(true), NoCancel));
        updated.View.created = DateTime.UtcNow.AddMinutes(-3);
        Failure(() => scope.Match(updated.View.token));
        var fresh = await scope.Read(false, false, NoCancel);
        scope.Invalidate();
        Failure(() => scope.Match(fresh.View.token));
        fresh = await scope.Read(false, false, NoCancel);
        scope.End();
        Failure(() => scope.Match(fresh.View.token));
        Require(await FailureAsync(() => scope.Read(false, false, NoCancel)) is OperationCanceledException, "Revocation did not prevent a new read.");
        fixture.AssertAudit("Audit writes=0 lookups=1 inspections=0 saves=0");
    }

    static async Task CheckBatchDrift(Fixture fixture)
    {
        int id = fixture.Scan().items.Single(item => item.name == "Lookup").id;
        fixture.Mutate(Change.RenameLookupOnWrite);
        var reviews = new List<Review>();
        var job = Job(fixture.Scope(), "输入 南京\n点击 #" + id, reviews);
        var error = await FailureAsync(() => job.Start(NoCancel));
        Require(error.Message.Contains("确认时的控件已变化") && reviews.Count == 1 && job.Steps == 1, "The batch did not stop on the changed second control.");
        Require(fixture.Scan().items.Any(i => i.name == "Renamed lookup"), "Fixture did not produce the expected change.");
        fixture.AssertAudit(AuditWrite);
    }

    static async Task CheckAuthorization(Fixture fixture)
    {
        var scope = fixture.Scope();
        var job = Job(scope, "click @10,20");
        var error = await FailureAsync(() => job.Start(NoCancel));
        Require(error.Message.Contains("画面") && scope.Last == null && job.Steps == 0, "Coordinate request bypassed picture permission.");
        error = await FailureAsync(() => scope.Read(true, false, NoCancel));
        Require(error.Message.Contains("画面尚未授权"), "Read bypassed picture permission.");
        var frame = await scope.Read(false, false, NoCancel);
        var invalid = new Step { id = 999999, op = "press" };
        error = await FailureAsync(() => scope.Act(frame, invalid, null, false, _ => throw new InvalidOperationException("Invalid target reached review."), NoCancel));
        Require(error.Message.Contains("编号"), "Invalid control ID reached dispatch.");
        fixture.AssertAudit(AuditZero);
    }

    static async Task CheckMalformedPoint(Fixture fixture)
    {
        await CheckInvalidScript(fixture, "输入 南京\nclick @-1,2");
    }

    static async Task CheckEmptyCondition(Fixture fixture)
    {
        await CheckInvalidScript(fixture, "输入 南京\n核对 「 」");
    }

    static async Task CheckInvalidScript(Fixture fixture, string script)
    {
        var reviews = new List<Review>();
        var job = Job(fixture.Scope(), script, reviews);
        var error = await FailureAsync(() => job.Start(NoCancel));
        Require(job.Steps == 0 && reviews.Count == 0 && fixture.Has(AuditZero),
            "Invalid line reached execution after " + job.Steps + " write(s) and " + reviews.Count + " review(s): " + error.Message);
    }

    static async Task CheckVerb(Fixture fixture)
    {
        var job = Job(fixture.Scope(), "选择 Lookup");
        Exception error = null;
        try
        {
            await job.Start(NoCancel);
        }
        catch (Exception failure) { error = failure; }
        Require(fixture.Has(AuditZero) && job.Steps == 0 && (error != null || job.Final == "已暂停"),
            "A select instruction invoked the fixture's ordinary button: " + fixture.Audit());
    }

    static async Task CheckFreshVerification(Fixture fixture)
    {
        var job = Job(fixture.Scope(), "核对 Pending fixture\n点击 Inspect");
        job.Phase = phase => { if (phase == "指令 1 / 2") fixture.Mutate(Change.BecomeReady); };
        Exception error = null;
        try
        {
            await job.Start(NoCancel);
        }
        catch (Exception failure) { error = failure; }
        Require(fixture.Has(Ready) && !fixture.Has(Pending), "Fixture did not remove the condition text synchronously.");
        Require(job.Steps == 0 && fixture.Has(AuditZero) && (error != null || job.Final == "已暂停"),
            "Cached text satisfied a live verification after the condition disappeared: " + fixture.Audit());
    }

    static async Task CheckInvalidateReview(Fixture fixture)
    {
        var scope = fixture.Scope();
        var frame = await scope.Read(false, false, NoCancel);
        var step = Desktop.Parse(frame.View, "点击 Lookup");
        var entered = Signal();
        var approval = Signal();
        var act = scope.Act(frame, step, null, false, _ => { entered.TrySetResult(true); return approval.Task; }, NoCancel);
        try
        {
            await Deadline(entered.Task);
            scope.Invalidate();
        }
        finally
        {
            approval.TrySetResult(true);
        }
        try
        {
            await Deadline(act);
        }
        catch (Exception) when (act.IsFaulted || act.IsCanceled) { }
        Require(scope.Last == null && fixture.Has(AuditZero), "Invalidated review was dispatched or republished: " + fixture.Audit());
    }

    static void SetModelEnvironment(string suffix, string value)
    {
        Environment.SetEnvironmentVariable("RCEASYCONTROL_" + suffix, value, EnvironmentVariableTarget.Process);
    }

    static string StoreFile(string directory) => Path.Combine(directory, "preferences.bin");

    static Recipe LocalRecipe(string name) => new Recipe { Name = name, Script = Demo.Script };

    static void CheckEncryptedStore(string directory, LocalStore store)
    {
        const string envUrl = "https://environment.example.invalid/v1";
        const string envModel = "environment-fixture-model";
        const string envKey = "environment-fixture-key";
        // Use synthetic input in this test process without reading or modifying user-level data.
        SetModelEnvironment("URL", envUrl);
        SetModelEnvironment("MODEL", envModel);
        SetModelEnvironment("KEY", envKey);
        SetModelEnvironment("RESPONSES", "true");
        string key = "fixture-key-" + Guid.NewGuid().ToString("N");
        var prefs = new Preferences
        {
            SaveModel = true,
            Remember = true,
            Url = "https://stored.example.invalid/v1",
            Model = "stored-fixture-model",
            Key = key,
            Language = "zh-CN",
            Voice = "en-US",
            OneReview = false,
            ReduceMotion = true,
            Responses = true,
            Rounds = 17
        };
        prefs.Recipes.Add(LocalRecipe("离线查询"));
        prefs.Recipes.Add(new Recipe { Name = "模型草稿", Script = "确认测试草稿", Model = true });
        store.Save(prefs);
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            byte[] blob = File.ReadAllBytes(path);
            Require(!ContainsBytes(blob, Encoding.UTF8.GetBytes(key)) && !ContainsBytes(blob, Encoding.Unicode.GetBytes(key)) &&
                !ContainsBytes(blob, Encoding.BigEndianUnicode.GetBytes(key)) && !ContainsBytes(blob, Encoding.UTF8.GetBytes(prefs.Recipes[0].Script)),
                "Synthetic key or recipe is present in plaintext in " + Path.GetFileName(path) + ".");
        }
        var loaded = new LocalStore(directory).Load(out bool failed);
        Require(!failed && loaded.Key == key && loaded.Url == prefs.Url && loaded.Model == prefs.Model && loaded.Responses && loaded.Remember && loaded.SaveModel, "Opted-in encrypted model fields did not round-trip.");
        Require(!loaded.OneReview && loaded.ReduceMotion && loaded.Rounds == 17 && loaded.Language == "zh-CN" && loaded.Voice == "en-US", "Preferences did not round-trip.");
        Require(loaded.Recipes.Select(r => r.Name).SequenceEqual(prefs.Recipes.Select(r => r.Name)) && loaded.Recipes[0].Script == Demo.Script &&
            !loaded.Recipes[0].Model && loaded.Recipes[1].Model, "The ordered task library did not round-trip.");

        prefs.Remember = false;
        store.Save(prefs);
        var payload = ReadStoredPreferences(directory);
        Require(string.IsNullOrEmpty(payload.Key) && payload.SaveModel && payload.Url == prefs.Url, "Key material was retained without opt-in.");
        Require(new LocalStore(directory).Load(out failed).Key == "" && !failed, "Retained endpoint restored a discarded key.");

        prefs.SaveModel = false;
        store.Save(prefs);
        payload = ReadStoredPreferences(directory);
        Require(string.IsNullOrEmpty(payload.Url) && string.IsNullOrEmpty(payload.Model) && string.IsNullOrEmpty(payload.Key) && !payload.Responses,
            "Model configuration was serialized after disabling retention.");
        loaded = new LocalStore(directory).Load(out failed);
        Require(!failed && loaded.Url == envUrl && loaded.Model == envModel && loaded.Key == envKey && loaded.Responses && loaded.Recipes.Count == 2,
            "Synthetic process defaults or task library were lost.");
        Require(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "Successful replacement left staged files behind.");
    }

    static bool ContainsBytes(byte[] data, byte[] needle)
    {
        for (int offset = 0; offset <= data.Length - needle.Length; offset++)
        {
            int index = 0;
            while (index < needle.Length && data[offset + index] == needle[index])
                index++;
            if (index == needle.Length)
                return true;
        }
        return false;
    }

    static Preferences ReadStoredPreferences(string directory)
    {
        byte[] plaintext = ProtectedData.Unprotect(File.ReadAllBytes(StoreFile(directory)), null, DataProtectionScope.CurrentUser);
        try
        {
            return Json.Codec().Deserialize<Preferences>(Encoding.UTF8.GetString(plaintext));
        }
        finally { Array.Clear(plaintext, 0, plaintext.Length); }
    }

    static void CheckResetStore(string directory, LocalStore store)
    {
        Require(store.Load(out bool failed).Recipes.Count == 0 && !failed, "An absent store is not a clean first run.");
        File.WriteAllBytes(StoreFile(directory), new byte[] { 1, 2, 3 });
        Require(store.Load(out failed).Recipes.Count == 0 && failed, "An unreadable store did not signal fallback.");
        var prefs = new Preferences();
        prefs.Recipes.Add(LocalRecipe("重新保存"));
        store.Save(prefs);
        var rebuilt = ReadLibrary(directory, out failed);
        Require(!failed && rebuilt.Count == 1 && rebuilt[0].Name == "重新保存" && rebuilt[0].Script == Demo.Script, "The rebuilt library could not load.");
    }

    static List<Recipe> ReadLibrary(string directory, out bool failed) => new LocalStore(directory).Load(out failed).Recipes;

    static void CheckRecoverLibrary(string directory, LocalStore store)
    {
        var prefs = new Preferences();
        prefs.Recipes.Add(LocalRecipe("上次可用的离线任务"));
        store.Save(prefs);
        prefs.Recipes.Add(LocalRecipe("新任务"));
        store.Save(prefs);
        Require(ReadLibrary(directory, out bool failed).Count == 2 && !failed, "The replacement failed before fault injection.");
        File.WriteAllBytes(StoreFile(directory), new byte[] { 1, 2, 3 });
        var recovered = ReadLibrary(directory, out failed);
        Require(recovered.Any(r => r.Name == "上次可用的离线任务" && r.Script == Demo.Script),
            "Corrupting the newest file lost the last known good library (failed=" + failed + ", recipes=" + recovered.Count + ").");
    }

    static void CheckInvalidSave(string directory, LocalStore store)
    {
        var prefs = new Preferences();
        prefs.Recipes.Add(LocalRecipe("有效任务"));
        store.Save(prefs);
        var invalid = prefs.Copy();
        invalid.Recipes.Add(new Recipe { Name = "超过脚本长度", Script = new string('a', 8001) });
        bool rejected = false;
        try
        {
            store.Save(invalid);
        }
        catch (Exception) { rejected = true; }
        var recovered = ReadLibrary(directory, out bool failed);
        Require(rejected && !failed && recovered.Count == 1 && recovered[0].Name == "有效任务",
            "Save accepted a library that Load rejects and replaced valid data (rejected=" + rejected + ", failed=" + failed + ", recipes=" + recovered.Count + ").");
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    sealed class Fixture : IDisposable
    {
        readonly Process child;
        readonly Target target;

        internal Fixture(Process process, string title)
        {
            child = process ?? throw new InvalidOperationException("Could not start the practice process.");
            try
            {
                var ready = Stopwatch.StartNew();
                while (!child.HasExited && ready.ElapsedMilliseconds < 10000)
                {
                    child.Refresh();
                    var handle = child.MainWindowHandle;
                    int pid;
                    if (handle != IntPtr.Zero && Native.GetWindowThreadProcessId(handle, out pid) != 0 && pid == child.Id && child.MainWindowTitle == title)
                    {
                        target = new Target { H = handle, Pid = pid, Start = child.StartTime.ToUniversalTime().Ticks, Title = title, Exe = child.ProcessName };
                        target.Check();
                        return;
                    }
                    Thread.Sleep(25);
                }
                throw new InvalidOperationException("The matching child practice window did not open.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal Session Scope(bool picture = false) => new Session(target, true, picture, false, false);
        internal View Scan() => Desktop.Scan(target, false, NoCancel);
        internal bool Has(string label) => Scan().items.Any(i => i.name == label);
        internal string Audit() => Scan().items.Select(i => i.name).Single(i => i.StartsWith("Audit ", StringComparison.Ordinal));
        internal void AssertAudit(string expected)
        {
            string seen = Audit();
            Require(seen == expected, "Expected '" + expected + "', saw '" + seen + "'.");
        }

        internal void Mutate(Change change)
        {
            target.Check();
            IntPtr receipt;
            Require(SendMessageTimeout(target.H, FixtureMessage, (IntPtr)change, IntPtr.Zero, 0x22, 1500, out receipt) != IntPtr.Zero &&
                receipt == (IntPtr)FixtureReceipt, "The test fixture did not accept its state change.");
        }

        public void Dispose()
        {
            using (child)
            {
                if (child.HasExited)
                    return;
                child.CloseMainWindow();
                if (child.WaitForExit(2000))
                    return;
                try
                {
                    child.Kill();
                }
                catch (InvalidOperationException) { if (!child.HasExited) throw; }
                Require(child.WaitForExit(2000), "The child practice process did not exit.");
            }
        }
    }

    sealed class PracticeForm : Forms.Form
    {
        readonly Forms.Label condition = Label(Pending, 114), result = Label("No lookup", 143), audit = Label(AuditZero, 172);
        readonly Forms.TextBox field = new Forms.TextBox { AccessibleName = "Destination", Location = new Point(16, 17), Width = 350 };
        readonly Forms.Button lookup = Button("Lookup", 16);
        readonly Forms.Timer transition = new Forms.Timer { Interval = 250 };
        int writes, lookups, inspections, saves;
        bool renameLookup;
        string pendingCondition;

        protected override bool ShowWithoutActivation => true;

        internal PracticeForm()
        {
            Text = FixtureTitle;
            ClientSize = new Size(410, 208);
            StartPosition = Forms.FormStartPosition.Manual;
            Location = new Point(54, 104);
            AutoScaleMode = Forms.AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            var inspect = Button("Inspect", 134);
            var save = Button("保存预览", 252);
            Controls.AddRange(new Forms.Control[] { field, lookup, inspect, save, condition, result, audit });
            field.TextChanged += (sender, e) =>
            {
                writes++;
                if (renameLookup)
                    lookup.Text = "Renamed lookup";
                UpdateAudit();
            };
            lookup.Click += (sender, e) => { lookups++; result.Text = "Looked up " + field.Text; UpdateAudit(); };
            inspect.Click += (sender, e) => { inspections++; result.Text = condition.Text == Ready ? "Inspection ready" : "Inspection early"; UpdateAudit(); };
            save.Click += (sender, e) => { saves++; UpdateAudit(); };
            transition.Tick += (sender, e) => { transition.Stop(); condition.Text = pendingCondition; };
        }

        static Forms.Label Label(string text, int y) => new Forms.Label { Text = text, AutoSize = true, Location = new Point(16, y) };
        static Forms.Button Button(string text, int x) => new Forms.Button { Text = text, Location = new Point(x, 57), Size = new Size(112, 34) };

        void UpdateAudit() => audit.Text = $"Audit writes={writes} lookups={lookups} inspections={inspections} saves={saves}";

        void ScheduleCondition(string value)
        {
            pendingCondition = value;
            transition.Start();
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == FixtureMessage)
            {
                switch ((Change)message.WParam.ToInt32())
                {
                    case Change.ScheduleReady:
                        ScheduleCondition(Pending + " | " + Ready);
                        break;
                    case Change.ScheduleGone:
                        ScheduleCondition(Ready);
                        break;
                    case Change.BecomeReady:
                        condition.Text = Ready;
                        break;
                    case Change.RenameLookupOnWrite:
                        renameLookup = true;
                        break;
                    default:
                        return;
                }
                message.Result = (IntPtr)FixtureReceipt;
                return;
            }
            base.WndProc(ref message);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                transition.Dispose();
            base.Dispose(disposing);
        }
    }
}
