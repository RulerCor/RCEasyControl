using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;

internal static class VoiceOfflineRepairChecks
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private const string DamagedMember = "tokens.txt";
    private static readonly CancellationToken NoCancel = CancellationToken.None;
    private static readonly VoicePack.PackFile[] Manifest = (VoicePack.PackFile[])typeof(VoicePack)
        .GetField("Manifest", Hidden).GetValue(null);
    private static readonly MethodInfo Preview = typeof(VoicePack).GetMethod("PrepareRepair", Hidden);

    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: VoiceOfflineRepairChecks.exe <runtime archive> <model archive>");
            return 2;
        }

        try
        {
            Run(args.Select(Path.GetFullPath).ToArray());
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Run(string[] sources)
    {
        Require(!string.Equals(sources[0], sources[1], StringComparison.OrdinalIgnoreCase), "Select two distinct archives.");
        using var runtime = File.Open(sources[0], FileMode.Open, FileAccess.Read, FileShare.Read);
        using var model = File.Open(sources[1], FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(runtime.Length < model.Length, "Pass the runtime archive first and the model archive second.");

        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "check-" + Guid.NewGuid().ToString("N"));
        string scratch = Path.Combine(root, "scratch"), packs = Path.Combine(root, "packs");
        string target = Path.Combine(packs, "zh-en-1");
        string goodBackup = target + ".backup-" + Guid.NewGuid().ToString("N");
        string officialZip = Path.Combine(root, "verified.zip");
        string member = Path.Combine(target, DamagedMember);
        string oldTemp = Environment.GetEnvironmentVariable("TEMP");
        string oldTmp = Environment.GetEnvironmentVariable("TMP");
        try
        {
            Directory.CreateDirectory(scratch);
            Directory.CreateDirectory(packs);
            Environment.SetEnvironmentVariable("TEMP", scratch);
            Environment.SetEnvironmentVariable("TMP", scratch);
            Require(string.Equals(Path.GetTempPath().TrimEnd('\\'), scratch, StringComparison.OrdinalIgnoreCase),
                "Could not route the repair staging directory into this check's scratch directory.");

            Check("official offline install and healthy repair refusal", () =>
            {
                VoiceSources.InstallAsync(sources, target, new ProgressSink(value =>
                {
                    if (value == 100)
                        File.Copy(Directory.GetFiles(scratch, "voice.zip", SearchOption.AllDirectories).Single(), officialZip);
                }), NoCancel, null, scratch).GetAwaiter().GetResult();
                RequireState(target, VoicePack.State.Verified);
                Expect<InvalidOperationException>(() => Plan(target), "无需替换");
                RequireLayout(scratch, packs, target);
                RequireBackups(target);
            });

            // Retain a known-good prior backup for the documented manual restore procedure.
            Directory.CreateDirectory(goodBackup);
            foreach (var file in Manifest)
                File.Copy(Path.Combine(target, file.Name), Path.Combine(goodBackup, file.Name));
            byte[] damagedBytes = File.ReadAllBytes(member);
            damagedBytes[0] ^= 1;
            File.WriteAllBytes(member, damagedBytes);
            string damagedHash = HashBytes(damagedBytes);
            void RequireUnchanged()
            {
                RequireDamagedBytes(target, damagedHash);
                RequireLayout(scratch, packs, target, goodBackup);
                RequireBackups(target, goodBackup);
            }

            Check("declining confirmation leaves the real pack and prior backup in place", () =>
            {
                RequireState(target, VoicePack.State.Damaged);
                var declined = Plan(target);
                Require(declined.Destination == target && declined.Detail.Contains("SHA-256") &&
                    declined.Detail.Contains(DamagedMember), "Expected a same-size corruption diagnosis for the selected pack.");
                // The UI returns after No. Exercise the real preview without submitting a replacement.
                RequireUnchanged();
            });

            Check("a stale confirmation is rejected before the source import starts", () =>
            {
                var stale = Plan(target);
                damagedBytes[0] ^= 2;
                File.WriteAllBytes(member, damagedBytes);
                damagedHash = HashBytes(damagedBytes);
                Expect<InvalidOperationException>(() => Repair(sources, stale,
                    _ => throw new Exception("Stale confirmation started source import.")), "发生变化");
                RequireUnchanged();
            });

            var confirmed = Plan(target);
            Check("a truncated official input preserves the original and allows retry", () =>
            {
                string incomplete = Path.Combine(root, "incomplete.tar.bz2");
                const int prefixSize = 64 * 1024;
                using var reader = new BinaryReader(model, System.Text.Encoding.UTF8, leaveOpen: true);
                byte[] prefix = reader.ReadBytes(prefixSize);
                Require(prefix.Length == prefixSize, "Could not read a model archive prefix.");
                File.WriteAllBytes(incomplete, prefix);
                Expect<InvalidDataException>(() => Repair(new[] { sources[0], incomplete }, confirmed, value =>
                    Require(value < 30, "Incomplete pair reached archive extraction.")), "完整");
                RequireUnchanged();
            });

            Check("cancelling official extraction cleans partial staging and preserves the original", () =>
            {
                using var cancel = new CancellationTokenSource();
                bool extracting = false;
                Expect<OperationCanceledException>(() => Repair(sources, confirmed, value =>
                {
                    // Local archive verification ends at 30, and pack installation starts at 70.
                    if (value <= 30 || value >= 70)
                        return;
                    extracting = Directory.GetFiles(scratch, "voice.zip", SearchOption.AllDirectories).Length == 1;
                    cancel.Cancel();
                }, cancel.Token));
                Require(extracting, "Cancellation did not occur while the official archives were being assembled.");
                RequireUnchanged();
            });

            Check("cancelling after the old pack is renamed rolls back the real pack", () =>
            {
                using var cancel = new CancellationTokenSource();
                bool moved = false;
                // The ZIP captured from the official archives exposes unscaled commit progress.
                Expect<OperationCanceledException>(() => Repair(new[] { officialZip }, confirmed, value =>
                {
                    if (value != 98)
                        return;
                    moved = !Directory.Exists(target) && Directory.GetDirectories(packs, "zh-en-1.backup-*").Length == 2;
                    cancel.Cancel();
                }, cancel.Token));
                Require(moved, "Cancellation did not reach the old-pack rename.");
                RequireUnchanged();
            });

            string damagedBackup = null;
            Check("retry with both official archives replaces the pack and preserves both backups", () =>
            {
                // Reverse the selection order for the actual replacement.
                damagedBackup = Repair(new[] { sources[1], sources[0] }, confirmed);
                Require(damagedBackup != null && damagedBackup != goodBackup, "Repair did not return a new backup path.");
                RequireState(target, VoicePack.State.Verified);
                RequireDamagedBytes(damagedBackup, damagedHash);
                RequireState(goodBackup, VoicePack.State.Verified);
                RequireLayout(scratch, packs, target, goodBackup, damagedBackup);
                RequireBackups(target, goodBackup, damagedBackup);
            });

            Check("the discovered official backup can be restored with the documented rename procedure", () =>
            {
                string parked = Path.Combine(packs, "replacement-kept");
                Directory.Move(target, parked);
                RequireState(target, VoicePack.State.Missing);
                string backupToRestore = RequireBackups(target, goodBackup, damagedBackup).Single(path => path == goodBackup);
                Directory.Move(backupToRestore, target);
                RequireState(target, VoicePack.State.Verified);
                RequireState(parked, VoicePack.State.Verified);
                RequireDamagedBytes(damagedBackup, damagedHash);
                RequireLayout(scratch, packs, target, parked, damagedBackup);
                RequireBackups(target, damagedBackup);
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", oldTemp);
            Environment.SetEnvironmentVariable("TMP", oldTmp);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static VoicePack.RepairPlan Plan(string target)
    {
        // Like the synthetic checks, pass an explicit destination to the real planner.
        try { return (VoicePack.RepairPlan)Preview.Invoke(null, new object[] { target, Manifest, NoCancel }); }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static string Repair(string[] sources, VoicePack.RepairPlan plan, Action<int> report = null,
        CancellationToken cancel = default) => VoiceSources.RepairAsync(sources, plan,
            report == null ? null : new ProgressSink(report), cancel).GetAwaiter().GetResult();

    private static void RequireState(string path, VoicePack.State expected)
    {
        var state = VoicePack.InspectAsync(path, NoCancel).GetAwaiter().GetResult();
        Require(state.Status == expected, $"Expected {expected}, got {state.Status}. {state.Detail}");
    }

    private static void RequireDamagedBytes(string path, string damagedHash)
    {
        RequirePaths(Directory.GetFileSystemEntries(path).Select(Path.GetFileName).ToArray(),
            Manifest.Select(file => file.Name).ToArray(), "Unexpected pack members");
        foreach (var file in Manifest)
        {
            string expected = file.Name == DamagedMember ? damagedHash : file.Sha256;
            using var stream = File.OpenRead(Path.Combine(path, file.Name));
            using var sha = SHA256.Create();
            Require(Hex(sha.ComputeHash(stream)) == expected, "Unexpected bytes in " + file.Name);
        }
    }

    private static string HashBytes(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(bytes));
    }

    private static string Hex(byte[] hash) => BitConverter.ToString(hash).Replace("-", "");

    private static void RequireLayout(string scratch, string packs, params string[] expected)
    {
        RequirePaths(Directory.GetFileSystemEntries(scratch), Array.Empty<string>(), "Source staging was left behind");
        RequirePaths(Directory.GetFileSystemEntries(packs), expected, "Unexpected pack or installation staging directories");
    }

    private static string[] RequireBackups(string target, params string[] expected)
    {
        string[] paths = VoicePack.FindBackupsAsync(target, NoCancel).GetAwaiter().GetResult();
        RequirePaths(paths, expected, "Backup discovery mismatch");
        return paths;
    }

    private static void RequirePaths(string[] actual, string[] expected, string message) =>
        Require(actual.OrderBy(path => path, StringComparer.Ordinal).SequenceEqual(
            expected.OrderBy(path => path, StringComparer.Ordinal), StringComparer.Ordinal),
            message + " (found " + string.Join(", ", actual.Select(Path.GetFileName)) + ").");

    private static void Check(string name, Action test)
    {
        Console.WriteLine("RUN  " + name);
        test();
        Console.WriteLine("PASS " + name);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void Expect<T>(Action test, string message = null) where T : Exception
    {
        try { test(); }
        catch (T error)
        {
            Require(message == null || error.Message.Contains(message), "Unexpected failure: " + error.Message);
            return;
        }
        throw new Exception("Expected " + typeof(T).Name + ".");
    }

    private sealed class ProgressSink : IProgress<int>
    {
        private readonly Action<int> report;

        internal ProgressSink(Action<int> report) { this.report = report; }

        public void Report(int value) => report(value);
    }
}
