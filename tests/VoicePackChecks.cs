using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

internal static class VoicePackChecks
{
    private static readonly string[] Names =
    {
        "onnxruntime.dll", "onnxruntime_providers_shared.dll", "sherpa-onnx-c-api.dll",
        "encoder.int8.onnx", "decoder.onnx", "joiner.int8.onnx", "tokens.txt"
    };
    private static readonly BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly MethodInfo FixtureInstall = typeof(VoicePack).GetMethod("Install", PrivateStatic);
    private static readonly MethodInfo FixtureOpen = typeof(VoicePack).GetMethod("OpenPack", PrivateStatic);
    private static readonly MethodInfo FixtureInspect = typeof(VoicePack).GetMethod("Inspect", PrivateStatic);
    private static readonly Dictionary<string, byte[]> Payload = Names.ToDictionary(
        name => name, name => Encoding.UTF8.GetBytes("Offline voice pack check: " + name + "\n"));

    private static int Main(string[] args)
    {
        if (args.Length > 1)
        {
            Console.Error.WriteLine("Usage: VoicePackChecks.exe [path-to-real-pack.zip]");
            return 2;
        }
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "语音测试 " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var timer = Stopwatch.StartNew();
            Array manifest = FixtureManifest();
            string zip = Path.Combine(root, "本地 语音包.zip");
            WriteZip(zip, archive =>
            {
                Add(archive, "licenses/", Array.Empty<byte>(), 0x41ED0010);
                Add(archive, "licenses/组件 许可.txt");
                Add(archive, "licenses/runtime.md");
                Add(archive, "README.md");
                Add(archive, "THIRD-PARTY-NOTICES.txt");
            });

            CheckZipRejections(root, zip, manifest);
            CheckInstallAndLease(root, zip, manifest);
            CheckRollback(root, zip, manifest);
            CheckFilesystemLinks(root, zip, manifest);
            CheckConcurrentInstalls(root, zip, manifest);
            CheckInspectionAndManualRecovery(root, zip, manifest);
            CheckInstallExclusion(root, zip);
            CheckRollbackPreservesForeignFile(root, zip, manifest);
            Console.WriteLine("PASS: offline ZIP, hash, exactness, locking, rollback, links and concurrency ({0:F2} s).",
                timer.Elapsed.TotalSeconds);
            if (args.Length == 1)
                CheckRealPack(root, Path.GetFullPath(args[0]));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void CheckZipRejections(string root, string fixtureZip, Array manifest)
    {
        string zip = Path.Combine(root, "bad.zip");
        string destination = Path.Combine(root, "untouched", "pack");
        File.WriteAllText(zip, "invalid ZIP");
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        byte[] truncated = File.ReadAllBytes(fixtureZip);
        File.WriteAllBytes(zip, truncated.Take(truncated.Length - 16).ToArray());
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));

        // Same length as the pinned fixture, with one changed byte.
        byte[] changed = (byte[])Payload[Names[0]].Clone();
        changed[0] ^= 1;
        WriteZip(zip, null, Names[0], changed);
        Expect<InvalidDataException>(() => Install(zip, destination, manifest), "SHA-256");
        WriteZip(zip, null, Names[0], Array.Empty<byte>());
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        WriteZip(zip, null, Names[0], null);
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));

        foreach (string name in new[]
        {
            Names[0], "ONNXRUNTIME.DLL", "README.MD", "tokens.txt.", "tokens.txt ", "tokens.txt:side",
            "../outside.dll", "/absolute.txt", "C:/absolute.txt", "licenses/../bad.txt", "licenses//file.txt",
            "licenses\\file.txt", "licenses/sub/file.md", "licenses/file.txt:side", "licenses/NUL.txt",
            "licenses/file.txt.", "licenses/file.zip", "licenses/extra/",
            "unexpected.dll"
        })
        {
            WriteZip(zip, archive => Add(archive, name));
            Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        }
        WriteZip(zip, archive => { Add(archive, "licenses/a.txt"); Add(archive, "licenses/A.txt"); });
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        WriteZip(zip, archive => Add(archive, "licenses/", new byte[] { 1 }));
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        foreach (int attributes in new[] { unchecked((int)0xA1FF0000), 0x1000 << 16, 0x0400, 0x10 })
        {
            WriteZip(zip, archive => Add(archive, "licenses/link.txt", null, attributes));
            Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        }

        // The shipping entry point still rejects the tiny fixture's binaries.
        Expect<InvalidDataException>(() => VoicePack.InstallAsync(fixtureZip, destination, null,
            CancellationToken.None).GetAwaiter().GetResult());
        Expect<ArgumentException>(() => Install("relative.zip", destination, manifest));
        Expect<ArgumentException>(() => Install(fixtureZip, @"\\server\share\pack", manifest));
        Expect<ArgumentException>(() => Install(fixtureZip, Path.Combine(root, "..", "pack"), manifest));
        Expect<ArgumentException>(() => Install(fixtureZip, destination + ":stream", manifest));
        using (FileStream writer = File.Open(fixtureZip, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            Expect<IOException>(() => Install(fixtureZip, destination, manifest));
        Require(!Directory.Exists(Path.GetDirectoryName(destination)), "Rejection created the destination parent.");
        Require(!File.Exists(Path.Combine(root, "outside.dll")), "An entry escaped the installation directory.");
    }

    private static void CheckInstallAndLease(string root, string zip, Array manifest)
    {
        string destination = Path.Combine(root, "安装 目录", "语音 包");
        var reports = new List<int>();
        Install(zip, destination, manifest, new ProgressSink(reports.Add));
        CheckProgress(reports);
        CheckEntries(destination);
        Require(File.Exists(zip), "Import removed the original archive.");

        string file = Path.Combine(destination, Names[0]);
        var lease = Open(destination, manifest);
        try
        {
            CheckLocks(destination);
            Install(zip, destination, manifest);
            Require(File.ReadAllBytes(file).SequenceEqual(Payload[Names[0]]), "Reimport changed the valid pack.");
        }
        finally { lease.Dispose(); }
        lease.Dispose();
        using (File.Open(file, FileMode.Open, FileAccess.Write, FileShare.None))
        {
        }
        using (Open(destination, manifest, false))
        {
        }

        string unexpected = Path.Combine(destination, "extra.txt");
        File.WriteAllText(unexpected, "keep");
        Expect<InvalidDataException>(() => Open(destination, manifest));
        Expect<InvalidDataException>(() => Open(destination, manifest, false));
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        Require(File.ReadAllText(unexpected) == "keep", "Import overwrote an unknown file.");
        File.Delete(unexpected);
        File.Delete(file);
        Expect<InvalidDataException>(() => Open(destination, manifest));
        Directory.CreateDirectory(file);
        Expect<IOException>(() => Open(destination, manifest));
        Directory.Delete(file);
        string alias = Path.Combine(destination, Names[0].ToUpperInvariant());
        File.WriteAllBytes(alias, Payload[Names[0]]);
        Expect<InvalidDataException>(() => Open(destination, manifest));
        File.Delete(alias);
        byte[] changed = (byte[])Payload[Names[0]].Clone();
        changed[0] ^= 1;
        File.WriteAllBytes(file, changed);
        using (Open(destination, manifest, false))
        {
        }
        Expect<InvalidDataException>(() => Open(destination, manifest), "SHA-256");
        Expect<InvalidDataException>(() => Install(zip, destination, manifest), "SHA-256");
        Require(File.ReadAllBytes(file).SequenceEqual(changed), "Import overwrote changed bytes.");
        File.WriteAllBytes(file, Payload[Names[0]]);
        using (Open(destination, manifest))
        {
        }
        NoStagingDirectories(Path.GetDirectoryName(destination));
    }

    private static void CheckRollback(string root, string zip, Array manifest)
    {
        string parent = Path.Combine(root, "rollback");
        string destination = Path.Combine(parent, "pack");
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            Expect<OperationCanceledException>(() => VoicePack.InstallAsync(zip, destination, null, cancel.Token)
                .GetAwaiter().GetResult());
        }
        using (var cancel = new CancellationTokenSource())
        {
            Expect<OperationCanceledException>(() => Install(zip, destination, manifest,
                new ProgressSink(value => { if (value >= 55) cancel.Cancel(); }), cancel.Token));
            Require(!Directory.Exists(parent), "Cancellation during ZIP verification created directories.");
        }
        foreach (int threshold in new[] { 65, 99 })
        {
            using (var cancel = new CancellationTokenSource())
            {
                var reports = new List<int>();
                Expect<OperationCanceledException>(() => Install(zip, destination, manifest,
                    new ProgressSink(value =>
                    {
                        reports.Add(value);
                        if (value >= threshold)
                            cancel.Cancel();
                    }), cancel.Token));
                Require(!reports.Contains(100), "Cancellation was reported as a completed import.");
            }
            Require(!Directory.Exists(destination), "Cancellation published a directory.");
            NoStagingDirectories(parent);
        }
        Expect<InvalidOperationException>(() => Install(zip, destination, manifest, new ProgressSink(value =>
        {
            if (value >= 90)
                throw new InvalidOperationException("Interrupted progress callback.");
        })));
        Require(!Directory.Exists(destination), "An exception published a directory.");
        NoStagingDirectories(parent);

        string unknown = Path.Combine(destination, "keep.txt");
        Expect<IOException>(() => Install(zip, destination, manifest, new ProgressSink(value =>
        {
            if (value < 90 || Directory.Exists(destination))
                return;
            Directory.CreateDirectory(destination);
            File.WriteAllText(unknown, "a competing writer");
        })));
        Require(File.ReadAllText(unknown) == "a competing writer", "The final rename overwrote a concurrent writer.");
        NoStagingDirectories(parent);

        string fileDestination = Path.Combine(parent, "file instead of directory");
        File.WriteAllText(fileDestination, "another file");
        Expect<IOException>(() => Install(zip, fileDestination, manifest));
        Require(File.ReadAllText(fileDestination) == "another file", "Import overwrote an unknown destination file.");
    }

    private static void CheckFilesystemLinks(string root, string zip, Array manifest)
    {
        if (new DriveInfo(Path.GetPathRoot(root)).DriveFormat != "NTFS")
        {
            Console.WriteLine("SKIP: NTFS link fixtures require an NTFS scratch drive.");
            return;
        }
        string target = Path.Combine(root, "junction target");
        string link = Path.Combine(root, "junction");
        Directory.CreateDirectory(target);
        File.Copy(zip, Path.Combine(target, "input.zip"));
        MakeJunction(link, target);
        try
        {
            Expect<IOException>(() => Install(zip, Path.Combine(link, "pack"), manifest));
            Expect<IOException>(() => Install(zip, link, manifest));
            Expect<IOException>(() => Install(Path.Combine(link, "input.zip"), Path.Combine(root, "pack"), manifest));
            Expect<IOException>(() => Open(link, manifest));
            Require(Directory.GetFileSystemEntries(target).Length == 1, "Import wrote through a junction.");
        }
        finally { Directory.Delete(link); }

        string destination = Path.Combine(root, "link-checks");
        Install(zip, destination, manifest);
        string file = Path.Combine(destination, Names[0]);
        string other = Path.Combine(target, Names[0]);
        File.Move(file, other);
        Require(CreateHardLink(file, other, IntPtr.Zero), "Could not create the hard link fixture.");
        Expect<IOException>(() => Open(destination, manifest));
        Expect<IOException>(() => Install(zip, destination, manifest));
        Require(File.ReadAllBytes(other).SequenceEqual(Payload[Names[0]]), "The hard link target was modified.");
    }

    private static void CheckConcurrentInstalls(string root, string zip, Array manifest)
    {
        string destination = Path.Combine(root, "competing imports", "pack");
        using (var staged = new Barrier(2))
        {
            Func<bool> import = () =>
            {
                try
                {
                    Install(zip, destination, manifest, new ProgressSink(value =>
                    {
                        if (value == 90)
                            Require(staged.SignalAndWait(TimeSpan.FromSeconds(10)), "Concurrent imports did not both stage.");
                    }));
                    return true;
                }
                catch (IOException) { return false; }
            };
            Task<bool> first = Task.Run(import);
            Task<bool> second = Task.Run(import);
            Task.WaitAll(first, second);
            Require(first.Result != second.Result, "Exactly one staged import should win the race.");
        }
        NoStagingDirectories(Path.GetDirectoryName(destination));
        CheckEntries(destination);
        using (Open(destination, manifest))
        {
        }
    }

    private static void CheckInspectionAndManualRecovery(string root, string zip, Array manifest)
    {
        string destination = Path.Combine(root, "repair", "pack");
        string backup = destination + ".backup";
        string file = Path.Combine(destination, Names[0]);
        string last = Path.Combine(destination, Names.Last());
        string extra = Path.Combine(destination, "keep.txt");
        VoicePack.Inspection Inspect() =>
            (VoicePack.Inspection)Invoke(FixtureInspect, destination, manifest, CancellationToken.None);

        Require(Inspect().Status == VoicePack.State.Missing && !Directory.Exists(Path.GetDirectoryName(destination)),
            "Inspecting an absent pack wrote to disk.");
        Install(zip, destination, manifest);
        Require(Inspect().Status == VoicePack.State.Verified, "A valid pack did not verify.");
        byte[] damaged = (byte[])Payload[Names[0]].Clone();
        damaged[0] ^= 1;
        File.WriteAllBytes(file, damaged);
        var result = Inspect();
        Require(result.Status == VoicePack.State.Damaged && result.Detail.Contains("SHA-256") &&
            result.Detail.Contains(Names[0]), "Same-size corruption lacked a hash diagnosis.");

        using (File.Open(last, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            Require(Inspect().Status == VoicePack.State.Busy, "An earlier hash mismatch masked a file in use.");
        File.WriteAllText(extra, "keep");
        Require(Inspect().Status == VoicePack.State.Unsafe, "An unexpected entry was classified as repairable.");
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        Require(File.ReadAllText(extra) == "keep", "An unexpected file was changed.");
        File.Delete(extra);

        File.Delete(last);
        Directory.CreateDirectory(last);
        Require(Inspect().Status == VoicePack.State.Unsafe, "A directory under an expected file name was accepted.");
        Directory.Delete(last);
        if (new DriveInfo(Path.GetPathRoot(root)).DriveFormat == "NTFS")
        {
            string target = Path.Combine(root, "diagnosis junction target");
            Directory.CreateDirectory(target);
            MakeJunction(last, target);
            try
            {
                Require(Inspect().Status == VoicePack.State.Unsafe, "A reparse point was mistaken for ordinary damage.");
                Require(!Directory.EnumerateFileSystemEntries(target).Any(), "Inspection wrote to the junction target.");
            }
            finally { Directory.Delete(last); }
        }
        File.WriteAllBytes(file, Payload[Names[0]]);
        result = Inspect();
        Require(result.Status == VoicePack.State.Damaged && result.Detail.Contains(Names.Last()),
            "Missing files lacked a diagnosis.");
        File.WriteAllBytes(last, Array.Empty<byte>());
        result = Inspect();
        Require(result.Status == VoicePack.State.Damaged && result.Detail.Contains("大小"), "Wrong size lacked a diagnosis.");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Expect<OperationCanceledException>(() => Invoke(FixtureInspect, destination, manifest, cancelled.Token));
        }
        Expect<InvalidDataException>(() => Install(zip, destination, manifest));
        Require(File.ReadAllBytes(last).Length == 0 && !Directory.Exists(backup),
            "Read-only inspection or a normal install moved or replaced the original.");

        // Simulate the user's rename and recovery, including a cancelled reinstall.
        Directory.Move(destination, backup);
        using (var cancel = new CancellationTokenSource())
        {
            var progress = new ProgressSink(value => { if (value >= 90) cancel.Cancel(); });
            Expect<OperationCanceledException>(() => Install(zip, destination, manifest, progress, cancel.Token));
        }
        Require(Inspect().Status == VoicePack.State.Missing && File.ReadAllBytes(Path.Combine(backup, Names.Last())).Length == 0,
            "A cancelled reinstall changed the backup or published the new pack.");
        Install(zip, destination, manifest);
        Require(Inspect().Status == VoicePack.State.Verified && Directory.Exists(backup), "Reinstall lost the original.");
        Directory.Move(destination, destination + ".new");
        Directory.Move(backup, destination);
        Require(File.ReadAllBytes(last).Length == 0 && Inspect().Status == VoicePack.State.Damaged,
            "Manual recovery did not restore the original contents.");
        NoStagingDirectories(Path.GetDirectoryName(destination));
        Console.WriteLine("PASS: explicit SHA-256 diagnosis, safe stop and manual recovery.");
    }

    private static void CheckInstallExclusion(string root, string zip)
    {
        string destination = Path.Combine(root, "source gate");
        using (var entered = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        using (var cancel = new CancellationTokenSource())
        {
            var progress = new ProgressSink(value =>
            {
                if (value != 0)
                    return;
                entered.Set();
                Require(release.Wait(TimeSpan.FromSeconds(5)), "Holding the first install timed out.");
            });
            string[] selection = { zip };
            Task first = VoiceSources.InstallAsync(selection, destination, progress, cancel.Token);
            try
            {
                Require(entered.Wait(TimeSpan.FromSeconds(5)), "The first install never entered source handling.");
                Expect<InvalidOperationException>(() => VoiceSources.InstallAsync(selection, destination.ToUpperInvariant(),
                    null, CancellationToken.None).GetAwaiter().GetResult(), "另一个程序");
            }
            finally
            {
                cancel.Cancel();
                release.Set();
                Expect<OperationCanceledException>(() => first.GetAwaiter().GetResult());
            }
            Expect<InvalidDataException>(() => VoiceSources.InstallAsync(selection, destination,
                null, CancellationToken.None).GetAwaiter().GetResult());
        }
        Require(!Directory.Exists(destination), "A rejected import created the target.");
        Console.WriteLine("PASS: competing imports stop, and cancellation releases the install slot.");
    }

    private static void CheckRollbackPreservesForeignFile(string root, string zip, Array manifest)
    {
        string parent = Path.Combine(root, "foreign");
        string destination = Path.Combine(parent, "pack");
        string replacement = null;
        using (var cancel = new CancellationTokenSource())
        {
            var progress = new ProgressSink(value =>
            {
                if (value != 90)
                    return;
                string stage = Directory.EnumerateDirectories(parent, ".voice-import-*").Single();
                replacement = Path.Combine(stage, Names[0]);
                File.Delete(replacement);
                File.WriteAllText(replacement, "foreign data");
                cancel.Cancel();
            });
            Expect<OperationCanceledException>(() => Install(zip, destination, manifest, progress, cancel.Token));
        }
        Require(!Directory.Exists(destination) && File.ReadAllText(replacement) == "foreign data",
            "Cancellation deleted a replacement file it did not create.");
        Console.WriteLine("PASS: rollback preserved a foreign replacement in staging.");
    }

    private static void CheckRealPack(string root, string zip)
    {
        string destination = Path.Combine(root, "真实语音包", "zh-en-1");
        var reports = new List<int>();
        var timer = Stopwatch.StartNew();
        VoicePack.InstallAsync(zip, destination, new ProgressSink(reports.Add), CancellationToken.None).GetAwaiter().GetResult();
        double installed = timer.Elapsed.TotalSeconds;
        CheckProgress(reports);
        CheckEntries(destination);
        timer.Restart();
        using (VoicePack.Verify(destination))
        {
            Console.WriteLine("PASS: real pack import {0:F2} s, locked verification {1:F2} s.",
                installed, timer.Elapsed.TotalSeconds);
            CheckLocks(destination);
        }
        NoStagingDirectories(Path.GetDirectoryName(destination));
        Require(File.Exists(zip), "Import removed the original real archive.");
    }

    private static void CheckEntries(string destination)
    {
        string[] actual = Directory.EnumerateFileSystemEntries(destination).Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Require(actual.SequenceEqual(Names.OrderBy(name => name, StringComparer.Ordinal)),
            "The installed file set differs from the seven pinned files.");
    }

    private static void CheckLocks(string destination)
    {
        foreach (string name in Names)
        {
            string path = Path.Combine(destination, name);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
            }
            Expect<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
            Expect<IOException>(() => File.Delete(path));
        }
        Expect<IOException>(() => Directory.Move(destination, destination + "-moved"));
    }

    private static void CheckProgress(List<int> reports)
    {
        Require(reports.Count >= 2 && reports[0] == 0 && reports[reports.Count - 1] == 100 &&
            reports.SequenceEqual(reports.Distinct().OrderBy(value => value)), "Progress was not increasing from 0 to 100.");
    }

    private static void NoStagingDirectories(string parent)
    {
        Require(!Directory.EnumerateFileSystemEntries(parent, ".voice-import-*").Any(),
            "A staging directory remained after the import.");
    }

    // Use the production helpers with independent tiny pins in this test executable.
    // No test path changes the production manifest or the public entry points.
    private static Array FixtureManifest()
    {
        Type type = typeof(VoicePack).GetNestedType("PackFile", BindingFlags.NonPublic);
        ConstructorInfo constructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, new[] { typeof(string), typeof(long), typeof(string) }, null);
        Array manifest = Array.CreateInstance(type, Names.Length);
        using (SHA256 sha = SHA256.Create())
        {
            for (int i = 0; i < Names.Length; i++)
            {
                string name = Names[i];
                byte[] bytes = Payload[name];
                string digest = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
                manifest.SetValue(constructor.Invoke(new object[] { name, (long)bytes.Length, digest }), i);
            }
        }
        return manifest;
    }

    private static void Install(string zip, string destination, Array manifest, IProgress<int> progress = null,
        CancellationToken cancel = default(CancellationToken))
        => Invoke(FixtureInstall, zip, destination, progress, cancel, manifest);

    private static IDisposable Open(string path, Array manifest, bool hash = true)
        => (IDisposable)Invoke(FixtureOpen, path, manifest, hash);

    private static object Invoke(MethodInfo method, params object[] args)
    {
        try
        {
            return method.Invoke(null, args);
        }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static void WriteZip(string path, Action<ZipArchive> extras, string replace = null, byte[] replacement = null)
    {
        using (var output = File.Create(path))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (string name in Names)
            {
                if (name != replace)
                    Add(archive, name, Payload[name]);
                else if (replacement != null)
                    Add(archive, name, replacement);
            }
            extras?.Invoke(archive);
        }
    }

    private static void Add(ZipArchive archive, string name, byte[] bytes = null, int attributes = 0)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        entry.ExternalAttributes = attributes;
        if (bytes == null)
            bytes = Encoding.UTF8.GetBytes("Fixture text.\n");
        using (Stream stream = entry.Open())
            stream.Write(bytes, 0, bytes.Length);
    }

    internal static void MakeJunction(string link, string target)
    {
        Directory.CreateDirectory(link);
        using (var handle = CreateFile(link, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero))
        using (var data = new MemoryStream())
        using (var writer = new BinaryWriter(data))
        {
            byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
            byte[] print = Encoding.Unicode.GetBytes(target);
            writer.Write(0xA0000003u); // IO_REPARSE_TAG_MOUNT_POINT
            writer.Write((ushort)(substitute.Length + print.Length + 12));
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)substitute.Length);
            writer.Write((ushort)(substitute.Length + 2));
            writer.Write((ushort)print.Length);
            writer.Write(substitute);
            writer.Write((ushort)0);
            writer.Write(print);
            writer.Write((ushort)0);
            byte[] bytes = data.ToArray();
            Require(!handle.IsInvalid && DeviceIoControl(handle, 0x000900A4, bytes, bytes.Length,
                IntPtr.Zero, 0, out _, IntPtr.Zero), "Could not create the junction fixture (" + Marshal.GetLastWin32Error() + ").");
        }
    }

    private static void Expect<T>(Action action, string messageFragment = null) where T : Exception
    {
        try
        {
            action();
        }
        catch (T error) when (messageFragment == null || error.Message.Contains(messageFragment)) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class ProgressSink : IProgress<int>
    {
        private readonly Action<int> report;
        internal ProgressSink(Action<int> report)
        {
            this.report = report;
        }
        public void Report(int value) => report(value);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr securityAttributes);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        IntPtr output, int outputSize, out uint returned, IntPtr overlapped);
}
