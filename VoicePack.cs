using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

internal static class VoicePack
{
    internal enum State { Missing, Verified, Damaged, Unsafe, Busy, Unavailable }

    internal sealed class Inspection
    {
        internal readonly State Status;
        internal readonly string Detail;

        internal Inspection(State status, string detail = null)
        {
            Status = status;
            Detail = detail;
        }
    }

    internal sealed class RepairPlan
    {
        internal readonly string Destination, Detail;
        internal readonly PackFile[] Files;
        internal readonly string[] Snapshot;

        internal RepairPlan(string destination, string detail, PackFile[] files, string[] snapshot)
        {
            Destination = destination;
            Detail = detail;
            Files = files;
            Snapshot = snapshot;
        }
    }

    internal sealed class RepairFailure : IOException
    {
        internal readonly string OriginalPath, StagedPath;

        internal RepairFailure(string originalPath, string stagedPath, Exception cause)
            : base(stagedPath == null ? "替换失败，原语音包已移回。" : "替换和自动恢复均失败，请保留下方目录。", cause)
        {
            OriginalPath = originalPath;
            StagedPath = stagedPath;
        }
    }

    internal sealed class UnsafePathException : IOException
    {
        internal UnsafePathException() : base("语音包路径含有链接、特殊文件或类型不符的项目。") { }
    }

    internal sealed class PackFile
    {
        internal readonly string Name, Sha256;
        internal readonly long Length;

        internal PackFile(string name, long length, string sha256)
        {
            Name = name;
            Length = length;
            Sha256 = sha256;
        }
    }

    private static readonly PackFile[] Manifest =
    {
        new PackFile("onnxruntime.dll", 17799168, "7F66F939A881BAF4F46A2216496798EDF4A1429878B646D12674AA62F27D8A25"),
        new PackFile("onnxruntime_providers_shared.dll", 104960, "551D0E1FE4C227D8542314BA718D52F4379E0C7BFE729A37C59833A884E27B4D"),
        new PackFile("sherpa-onnx-c-api.dll", 5258240, "7040C4DF0B2EF8ACEED05E63E5ED97FC23377122B84A6B86798695F879DAC57E"),
        new PackFile("encoder.int8.onnx", 155278641, "68633DCED8B8891BE5B9309496CD939BBEBA9188F1C1774957196F11A491AA25"),
        new PackFile("decoder.onnx", 11309084, "A1CBC9EAC2D5E3FB6617A218C67AD6DAAA7F4E0FD225F08B2C22AB0413C8C257"),
        new PackFile("joiner.int8.onnx", 2581422, "AEDB7FA697B2AB43F20499826FFF7C997EEA7D67DB77BE97769AEEEB726E63B3"),
        new PackFile("tokens.txt", 58806, "B818A60878B9AAE978CBB8AD594ACBD403D76D1AF2E31EF4197C84E2DBDBA27C")
    };

    private const int BufferSize = 128 * 1024;
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    internal static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "RCEasyControl", "Voice", "zh-en-1");

    internal static bool Present
    {
        get
        {
            try
            {
                using (OpenPack(DirectoryPath, Manifest, false))
                    return true;
            }
            catch (Exception error) when (error is IOException || error is InvalidDataException ||
                error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException)
            {
                return false;
            }
        }
    }

    // Keep the lease until all path-based loads using this pack are complete.
    internal static IDisposable Verify(string root) => OpenPack(root, Manifest, true);

    internal static Task InstallAsync(string zip, string destination, IProgress<int> progress, CancellationToken cancel)
        => Task.Run(() => Install(zip, destination, progress, cancel, Manifest), cancel);

    internal static Task<Inspection> InspectAsync(string root, CancellationToken cancel)
        => Task.Run(() => Inspect(root, Manifest, cancel), cancel);

    internal static Task<RepairPlan> PrepareRepairAsync(CancellationToken cancel)
        => Task.Run(() => PrepareRepair(DirectoryPath, Manifest, cancel), cancel);

    internal static Task<string> InstallZipAsync(string zip, string destination, IProgress<int> progress,
        CancellationToken cancel, RepairPlan repair)
        => Task.Run(() => InstallCore(zip, destination, progress, cancel, repair?.Files ?? Manifest, repair), cancel);

    private const string BackupMarker = ".backup-";

    internal static Task<string[]> FindBackupsAsync(string root, CancellationToken cancel) => Task.Run(() =>
    {
        var paths = new List<string>();
        try
        {
            root = LocalPath(root);
            string parent = Path.GetDirectoryName(root);
            string prefix = Path.GetFileName(root) + BackupMarker;
            using var lease = new Lease();
            PinDirectories(parent, false, lease);
            foreach (string path in Directory.EnumerateDirectories(parent, prefix + "*"))
            {
                cancel.ThrowIfCancellationRequested();
                string leaf = Path.GetFileName(path);
                if (!leaf.StartsWith(prefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(leaf.Substring(prefix.Length), "N", out _))
                    continue;
                try
                {
                    using SafeFileHandle backup = TryOpenDirectory(path);
                    if (backup != null)
                        paths.Add(path);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        paths.Sort(StringComparer.Ordinal);
        return paths.ToArray();
    }, cancel);

    private static RepairPlan PrepareRepair(string destination, PackFile[] files, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        destination = LocalPath(destination);
        var drive = new DriveInfo(Path.GetPathRoot(destination));
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new InvalidOperationException("自动备份需要本机固定 NTFS 磁盘。请查看手动修复说明。");
        using var directories = new Lease();
        SafeFileHandle parent = PinDirectories(Path.GetDirectoryName(destination), false, directories, true);
        using SafeFileHandle original = OpenRepairDirectory(parent, Path.GetFileName(destination));
        using var contents = new Lease();
        string[] snapshot = ReadRepairSnapshot(destination, original, files, contents, cancel, out string damage);
        if (damage == null)
            throw new InvalidOperationException("语音包已通过校验，无需替换。");
        return new RepairPlan(destination, damage, files, snapshot);
    }

    internal static void RecheckRepair(RepairPlan plan, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var directories = new Lease();
        SafeFileHandle parent = PinDirectories(Path.GetDirectoryName(plan.Destination), false, directories, true);
        using SafeFileHandle original = OpenRepairDirectory(parent, Path.GetFileName(plan.Destination));
        using var contents = new Lease();
        CheckRepairSnapshot(plan.Destination, original, plan, contents, cancel);
    }

    private static void CheckRepairSnapshot(string path, SafeFileHandle directory, RepairPlan plan, Lease contents,
        CancellationToken cancel)
    {
        string[] snapshot = ReadRepairSnapshot(path, directory, plan.Files, contents, cancel, out string damage);
        if (damage == null || !plan.Snapshot.SequenceEqual(snapshot, StringComparer.Ordinal))
            throw new InvalidOperationException("确认后语音包目录发生变化。请重新核验和确认。");
    }

    private static string[] ReadRepairSnapshot(string path, SafeFileHandle directory, PackFile[] files, Lease contents,
        CancellationToken cancel, out string damage)
    {
        var physical = new StringBuilder(path.Length + 8);
        uint length = GetFinalPathNameByHandle(directory, physical, (uint)physical.Capacity, 0);
        if (length == 0 || length >= physical.Capacity ||
            !string.Equals(physical.ToString(), NativePath(path), StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(physical.ToString()) != Path.GetFileName(path))
            throw new UnsafePathException();

        var opened = new FileStream[files.Length];
        var snapshot = new string[files.Length + 1];
        damage = VerifyContents(path, files, contents, new byte[BufferSize], cancel, null, true, directory, opened);
        snapshot[0] = RepairFingerprint(directory, true);
        for (int i = 0; i < files.Length; i++)
            if (opened[i] != null)
                snapshot[i + 1] = RepairFingerprint(opened[i].SafeFileHandle, false);
        cancel.ThrowIfCancellationRequested();
        return snapshot;
    }

    private static Inspection Inspect(string root, PackFile[] files, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        try
        {
            root = LocalPath(root);
            using (var lease = new Lease())
            {
                try { PinDirectories(root, false, lease); }
                catch (DirectoryNotFoundException)
                {
                    cancel.ThrowIfCancellationRequested();
                    return new Inspection(State.Missing);
                }
                string damage = VerifyContents(root, files, lease, new byte[BufferSize], cancel, null, true);
                cancel.ThrowIfCancellationRequested();
                return damage == null ? new Inspection(State.Verified) : new Inspection(State.Damaged, damage);
            }
        }
        catch (Exception error) when (error is UnsafePathException || error is InvalidDataException || error is ArgumentException)
        {
            return new Inspection(State.Unsafe, error.Message);
        }
        catch (IOException error) when (IsBusy(error))
        {
            return new Inspection(State.Busy);
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is NotSupportedException)
        {
            return new Inspection(State.Unavailable);
        }
    }

    internal static bool IsBusy(IOException error) =>
        error.HResult == unchecked((int)0x80070020) || error.HResult == unchecked((int)0x80070021) ||
        error.InnerException is Win32Exception native && (native.NativeErrorCode == 32 || native.NativeErrorCode == 33);

    private static IDisposable OpenPack(string root, PackFile[] files, bool hash)
    {
        root = LocalPath(root);
        var lease = new Lease();
        try
        {
            PinDirectories(root, false, lease);
            VerifyContents(root, files, lease, hash ? new byte[BufferSize] : null, CancellationToken.None, null);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static void Install(string zip, string destination, IProgress<int> progress, CancellationToken cancel, PackFile[] files)
        => InstallCore(zip, destination, progress, cancel, files, null);

    private static string InstallCore(string zip, string destination, IProgress<int> progress, CancellationToken cancel,
        PackFile[] files, RepairPlan repair)
    {
        cancel.ThrowIfCancellationRequested();
        zip = LocalPath(zip);
        destination = LocalPath(destination);
        if (repair != null && destination != repair.Destination)
            throw new InvalidOperationException("语音包路径与确认时不同。请重新核验。");
        progress?.Report(0);

        long total = 0;
        foreach (PackFile file in files)
            total += file.Length;
        int reported = 0;
        void Report(int next)
        {
            if (next <= reported)
                return;
            reported = next;
            progress?.Report(next);
        }
        void ReportBytes(long bytes, int start, int span) => Report(start + (int)(bytes * span / total));

        string backupPath = null;
        var buffer = new byte[BufferSize];
        using (FileStream input = OpenZip(zip))
        using (var archive = new ZipArchive(input, ZipArchiveMode.Read, true))
        {
            ZipArchiveEntry[] entries = CheckArchive(archive, files, cancel);
            long bytes = 0;
            for (int i = 0; i < files.Length; i++)
            {
                using (Stream entry = entries[i].Open())
                    Transfer(entry, files[i], buffer, cancel, n => ReportBytes(bytes += n, 0, 55), null);
            }

            // The ZIP handle denies writes and deletion across both passes.
            // Every byte that goes to disk comes from an entry already checked against the manifest.
            cancel.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(destination);
            using (var directories = new Lease())
            {
                // Windows opens the rename target's parent for write access during the commit.
                SafeFileHandle parentHandle = PinDirectories(parent, repair == null, directories, true);
                using (SafeFileHandle guard = TryOpenDirectory(parent))
                {
                    if (guard == null)
                        throw new DirectoryNotFoundException("找不到语音包安装目录。");
                    if (repair != null)
                    {
                        backupPath = Publish(parent, parentHandle, guard, destination, files, entries, buffer, cancel,
                            ReportBytes, repair, Report);
                    }
                    else
                    {
                        using SafeFileHandle existing = TryOpenDirectory(destination);
                        if (existing == null)
                            Publish(parent, parentHandle, guard, destination, files, entries, buffer, cancel,
                                ReportBytes, null, Report);
                        else
                        {
                            using var contents = new Lease();
                            VerifyContents(destination, files, contents, buffer, cancel, null);
                            cancel.ThrowIfCancellationRequested();
                        }
                    }
                }
            }
        }
        progress?.Report(100);
        return backupPath;
    }

    private static string Publish(string parent, SafeFileHandle parentHandle, SafeFileHandle guard, string destination,
        PackFile[] files, ZipArchiveEntry[] entries, byte[] buffer, CancellationToken cancel, Action<long, int, int> report,
        RepairPlan repair, Action<int> phase)
    {
        string name = ".voice-import-" + Guid.NewGuid().ToString("N");
        string stagePath = Path.Combine(parent, name);
        using (SafeFileHandle stage = CreateStage(parentHandle, name))
        {
            var written = new Dictionary<string, HandleInfo>(StringComparer.Ordinal);
            bool keepStage = false;
            try
            {
                long bytes = 0;
                for (int i = 0; i < files.Length; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    string target = Path.Combine(stagePath, files[i].Name);
                    using (Stream entry = entries[i].Open())
                    using (FileStream output = OpenFile(target, true))
                    {
                        if (!GetFileInformationByHandle(output.SafeFileHandle, out HandleInfo identity))
                            throw FileError("无法记录语音包暂存文件。", Marshal.GetLastWin32Error());
                        written.Add(files[i].Name, identity);
                        Transfer(entry, files[i], buffer, cancel, n => report(bytes += n, 55, 35), output);
                        output.Flush(true);
                    }
                }

                bytes = 0;
                using var contents = new Lease();
                var stagedFiles = repair == null ? null : new FileStream[files.Length];
                VerifyContents(stagePath, files, contents, buffer, cancel,
                    n => report(bytes += n, 90, repair == null ? 9 : 6),
                    repairDirectory: repair == null ? null : stage, exclusiveFiles: stagedFiles);
                cancel.ThrowIfCancellationRequested();

                string backup = null;
                if (repair == null)
                {
                    contents.Dispose();
                    guard.Dispose();
                    Rename(stage, parentHandle, Path.GetFileName(destination));
                }
                else
                {
                    void CheckStage()
                    {
                        RepairFingerprint(stage, true);
                        for (int i = 0; i < files.Length; i++)
                        {
                            SafeFileHandle file = stagedFiles[i].SafeFileHandle;
                            RepairFingerprint(file, false);
                            if (!GetFileInformationByHandle(file, out HandleInfo actual) ||
                                !SameIdentity(actual, written[files[i].Name]))
                                throw new IOException("语音包暂存文件发生变化。");
                        }
                        CheckDirectoryEntries(stagePath, files, cancel, false, stage);
                    }

                    backup = CommitRepair(parentHandle, guard, stage, stagePath, contents, CheckStage, repair, cancel, phase);
                }
                keepStage = true;
                return backup;
            }
            catch (RepairFailure error) when (error.StagedPath != null)
            {
                keepStage = true;
                throw;
            }
            finally
            {
                if (!keepStage)
                    DiscardStage(stage, written);
            }
        }
    }

    private static string CommitRepair(SafeFileHandle parent, SafeFileHandle guard, SafeFileHandle stage, string stagePath,
        Lease stagedContents, Action checkStage, RepairPlan repair, CancellationToken cancel, Action<int> phase)
    {
        string leaf = Path.GetFileName(repair.Destination);
        string backupLeaf = leaf + BackupMarker + Guid.NewGuid().ToString("N");
        string backupPath = Path.Combine(Path.GetDirectoryName(repair.Destination), backupLeaf);
        phase(97);
        using SafeFileHandle original = OpenRepairDirectory(parent, leaf);
        using (var originalContents = new Lease())
        {
            CheckRepairSnapshot(repair.Destination, original, repair, originalContents, cancel);
            checkStage();
        }
        cancel.ThrowIfCancellationRequested();

        // NTFS requires child handles to close before renaming a directory. Keep the directory
        // handle pinned, then recheck the moved tree before publishing the replacement.
        guard.Dispose();
        Rename(original, parent, backupLeaf);
        try
        {
            phase(98);
            using var backupContents = new Lease();
            CheckRepairSnapshot(backupPath, original, repair, backupContents, cancel);
            phase(99);
            checkStage();
            var missing = CheckDirectoryEntries(backupPath, repair.Files, cancel, true, original);
            for (int i = 0; i < repair.Files.Length; i++)
                if (missing.Contains(repair.Files[i].Name) != (repair.Snapshot[i + 1] == null))
                    throw new IOException("备份目录在切换前发生变化。");
            cancel.ThrowIfCancellationRequested();
            stagedContents.Dispose();
            Rename(stage, parent, leaf);
        }
        catch (Exception error)
        {
            try { Rename(original, parent, leaf); }
            catch (IOException rollback)
            {
                throw new RepairFailure(backupPath, stagePath, new AggregateException(error, rollback));
            }
            if (error is OperationCanceledException)
                throw;
            throw new RepairFailure(repair.Destination, null, error);
        }
        return backupPath;
    }

    private static FileStream OpenZip(string zip)
    {
        using (var ancestors = new Lease())
        {
            PinDirectories(Path.GetDirectoryName(zip), false, ancestors);
            return OpenFile(zip, false);
        }
    }

    private static ZipArchiveEntry[] CheckArchive(ZipArchive archive, PackFile[] files, CancellationToken cancel)
    {
        var required = new ZipArchiveEntry[files.Length];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            string name = entry.FullName;
            bool directory = name == "licenses/";
            int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            int dosType = entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint);
            if (!names.Add(name) || (unixType != 0 && unixType != (directory ? 0x4000 : 0x8000)) ||
                (dosType != 0 && (!directory || dosType != (int)FileAttributes.Directory)))
                throw new InvalidDataException("语音包 ZIP 包含重复条目或特殊文件。");

            int index = Array.FindIndex(files, file => file.Name == name);
            if (index >= 0)
            {
                if (entry.Length != files[index].Length)
                    throw new InvalidDataException("语音包文件大小不符：" + files[index].Name);
                required[index] = entry;
            }
            else if (!IsDocumentation(entry, directory))
            {
                throw new InvalidDataException("语音包 ZIP 包含未允许的条目。");
            }
        }
        foreach (ZipArchiveEntry entry in required)
            if (entry == null)
                throw new InvalidDataException("语音包 ZIP 缺少必需文件。");
        return required;
    }

    private static bool IsDocumentation(ZipArchiveEntry entry, bool directory)
    {
        string name = entry.FullName;
        if (directory)
            return entry.Length == 0;
        if (name == "README.md" || name == "THIRD-PARTY-NOTICES.txt")
            return true;
        const string prefix = "licenses/";
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string leaf = name.Substring(prefix.Length);
        return ValidComponent(leaf) &&
            (leaf.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
    }

    private static string VerifyContents(string root, PackFile[] files, Lease lease, byte[] buffer, CancellationToken cancel,
        Action<int> advance, bool diagnose = false, SafeFileHandle repairDirectory = null, FileStream[] exclusiveFiles = null)
    {
        var missing = CheckDirectoryEntries(root, files, cancel, diagnose, repairDirectory);
        string damage = null;
        for (int i = 0; i < files.Length; i++)
        {
            PackFile file = files[i];
            cancel.ThrowIfCancellationRequested();
            if (missing.Contains(file.Name))
            {
                damage = damage ?? ("语音包缺少文件 " + file.Name);
                continue;
            }
            FileStream stream = repairDirectory == null ? OpenFile(Path.Combine(root, file.Name), false) :
                OpenRepairMember(repairDirectory, file.Name);
            lease.Hold(stream);
            if (exclusiveFiles != null)
                exclusiveFiles[i] = stream;
            try
            {
                if (stream.Length != file.Length)
                    throw new InvalidDataException("语音包文件大小不符：" + file.Name);
                if (buffer != null)
                    Transfer(stream, file, buffer, cancel, advance, null);
            }
            catch (InvalidDataException error) when (diagnose)
            {
                damage = damage ?? error.Message;
            }
        }
        if (buffer != null && !missing.SetEquals(CheckDirectoryEntries(root, files, cancel, diagnose, repairDirectory)))
            throw new IOException("核验期间语音包目录发生变化。");
        return damage;
    }

    private static HashSet<string> CheckDirectoryEntries(string root, PackFile[] files, CancellationToken cancel, bool allowMissing,
        SafeFileHandle repairDirectory = null)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (PackFile file in files)
            names.Add(file.Name);
        IEnumerable<string> entries = repairDirectory == null ? Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName) :
            ReadDirectoryNames(repairDirectory);
        foreach (string name in entries)
        {
            cancel.ThrowIfCancellationRequested();
            if (!names.Remove(name))
                throw new InvalidDataException("语音包目录包含未允许的内容。");
        }
        if (!allowMissing && names.Count != 0)
            throw new InvalidDataException("语音包目录缺少必需文件。");
        return names;
    }

    private static IEnumerable<string> ReadDirectoryNames(SafeFileHandle directory)
    {
        // FILE_FULL_DIR_INFO ends in a variable-length UTF-16 file name.
        const int FileFullDirectoryInfo = 14, FileFullDirectoryRestartInfo = 15, ErrorNoMoreFiles = 18;
        const int NameLengthOffset = 60, NameOffset = 68;
        var buffer = new byte[4096];
        int infoClass = FileFullDirectoryRestartInfo;
        while (GetFileInfoBuffer(directory, infoClass, buffer, (uint)buffer.Length))
        {
            infoClass = FileFullDirectoryInfo;
            int offset = 0;
            while (true)
            {
                int next = BitConverter.ToInt32(buffer, offset);
                int length = BitConverter.ToInt32(buffer, offset + NameLengthOffset);
                if (length < 2 || (length & 1) != 0 || length > buffer.Length - offset - NameOffset)
                    throw new UnsafePathException();
                string name = Encoding.Unicode.GetString(buffer, offset + NameOffset, length);
                if (name != "." && name != "..")
                    yield return name;
                if (next == 0)
                    break;
                if (next < NameOffset + length || next > buffer.Length - offset - NameOffset)
                    throw new UnsafePathException();
                offset += next;
            }
        }
        int error = Marshal.GetLastWin32Error();
        if (error != ErrorNoMoreFiles)
            throw FileError("无法读取待备份目录的条目。", error);
    }

    private static void Transfer(Stream input, PackFile file, byte[] buffer, CancellationToken cancel,
        Action<int> advance, Stream output)
    {
        using (SHA256 hash = output == null ? SHA256.Create() : null)
        {
            long remaining = file.Length;
            while (remaining > 0)
            {
                cancel.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (count == 0)
                    throw new InvalidDataException("语音包文件被截断：" + file.Name);
                if (output == null)
                    hash.TransformBlock(buffer, 0, count, null, 0);
                else
                    output.Write(buffer, 0, count);
                remaining -= count;
                advance?.Invoke(count);
            }
            if (input.ReadByte() != -1)
                throw new InvalidDataException("语音包文件超过规定大小：" + file.Name);
            if (hash == null)
                return;
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            string result = BitConverter.ToString(hash.Hash).Replace("-", "");
            if (result != file.Sha256)
                throw new InvalidDataException("语音包文件 SHA-256 不符：" + file.Name);
        }
    }

    internal static string LocalPath(string path)
    {
        if (path == null)
            throw new ArgumentNullException(nameof(path));
        if (path.Length < 4 || !((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) ||
            path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
            throw new ArgumentException("语音包需要本机磁盘上的绝对路径。", nameof(path));
        foreach (string part in path.Substring(3).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            if (!ValidComponent(part))
                throw new ArgumentException("语音包路径包含不受支持的名称。", nameof(path));
        string full = Path.GetFullPath(path).TrimEnd('\\');
        string drive = Path.GetPathRoot(full);
        if (full.Length <= drive.Length || drive.Length != 3)
            throw new ArgumentException("语音包需要本机磁盘上的专用路径。", nameof(path));
        DriveType type = new DriveInfo(drive).DriveType;
        if (type != DriveType.Fixed && type != DriveType.Removable && type != DriveType.CDRom && type != DriveType.Ram)
            throw new ArgumentException("语音包需要本机磁盘上的路径。", nameof(path));
        // A SUBST-style mapping can hide parent components from the reparse-point checks.
        var mapping = new StringBuilder(1024);
        if (QueryDosDevice(drive.Substring(0, 2), mapping, mapping.Capacity) == 0 ||
            !mapping.ToString().StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("语音包需要直接使用本机磁盘的盘符。", nameof(path));
        return full;
    }

    private static bool ValidComponent(string name)
    {
        if (name.Length == 0 || name.Length > 255 || name.IndexOfAny(InvalidNameChars) >= 0 ||
            name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
            return false;
        string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" || stem == "CONIN$" || stem == "CONOUT$")
            return false;
        return stem.Length != 4 || (!stem.StartsWith("COM", StringComparison.Ordinal) &&
            !stem.StartsWith("LPT", StringComparison.Ordinal)) || "0123456789¹²³".IndexOf(stem[3]) < 0;
    }

    private sealed class Lease : IDisposable
    {
        private List<IDisposable> handles = new List<IDisposable>();

        internal void Hold(IDisposable handle) => handles.Add(handle);

        public void Dispose()
        {
            List<IDisposable> current = Interlocked.Exchange(ref handles, null);
            if (current == null)
                return;
            for (int i = current.Count - 1; i >= 0; i--)
                current[i].Dispose();
        }
    }

    private const uint ShareRead = 1, ShareWrite = 2, OpenExisting = 3, CreateNew = 1;
    private const uint ReadData = 1, ReadAttributes = 0x80, Traverse = 0x20, Delete = 0x10000, Synchronize = 0x100000;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;

    private static SafeFileHandle PinDirectories(string path, bool create, Lease lease, bool shareLeafWrites = false)
    {
        string current = Path.GetPathRoot(path);
        string[] parts = path.Substring(current.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
        SafeFileHandle handle = TryOpenDirectory(current, shareLeafWrites && parts.Length == 0);
        if (handle == null)
            throw new DirectoryNotFoundException("找不到语音包所在的磁盘。");
        lease.Hold(handle);
        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            bool shareWrites = shareLeafWrites && i == parts.Length - 1;
            handle = TryOpenDirectory(current, shareWrites);
            if (handle == null && create)
            {
                if (!CreateDirectory(NativePath(current), IntPtr.Zero))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 183)
                        throw FileError("无法创建语音包目录。", error);
                }
                handle = TryOpenDirectory(current, shareWrites);
            }
            if (handle == null)
                throw new DirectoryNotFoundException("找不到语音包目录。");
            lease.Hold(handle);
        }
        return handle;
    }

    private static SafeFileHandle TryOpenDirectory(string path, bool shareWrites = false)
    {
        SafeFileHandle handle = CreateFile(NativePath(path), Traverse | ReadAttributes, shareWrites ? ShareRead | ShareWrite : ShareRead, IntPtr.Zero,
            OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == 2 || error == 3)
                return null;
            throw FileError("无法打开语音包目录。", error);
        }
        try
        {
            CheckHandle(handle, true);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static FileStream OpenFile(string path, bool create)
    {
        const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, SequentialScan = 0x08000000;
        SafeFileHandle handle = CreateFile(NativePath(path), create ? GenericWrite : GenericRead, create ? 0u : ShareRead,
            IntPtr.Zero, create ? CreateNew : OpenExisting, OpenReparsePoint | SequentialScan | (create ? 0u : BackupSemantics), IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
                throw FileError("无法打开语音包文件。", Marshal.GetLastWin32Error());
            CheckHandle(handle, false);
            return new FileStream(handle, create ? FileAccess.Write : FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static HandleInfo CheckHandle(SafeFileHandle handle, bool directory, bool repair = false)
    {
        if (!GetFileInformationByHandle(handle, out HandleInfo info))
            throw FileError("无法检查语音包路径。", Marshal.GetLastWin32Error());
        const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
        if (((FileAttributes)info.Attributes & mask) != (directory ? FileAttributes.Directory : 0) ||
            (!directory && info.Links != 1) || (repair && (info.Attributes & 0x00441000) != 0)) // offline or recall-on-access
            throw new UnsafePathException();
        return info;
    }

    private static SafeFileHandle OpenRepairDirectory(SafeFileHandle parent, string leaf)
    {
        const uint FileOpen = 1, DirectoryFile = 1;
        int status = OpenRelative(parent, leaf, FileOpen, DirectoryFile, out SafeFileHandle handle,
            Delete | ReadData | ReadAttributes | Synchronize, 0);
        try
        {
            if (status < 0)
                throw FileError("无法打开待备份的语音包目录。", RtlNtStatusToDosError(status));
            CheckHandle(handle, true, true);
            return handle;
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    private static FileStream OpenRepairMember(SafeFileHandle directory, string name)
    {
        const uint FileOpen = 1, NonDirectoryFile = 0x40;
        int status = OpenRelative(directory, name, FileOpen, NonDirectoryFile, out SafeFileHandle handle,
            ReadData | ReadAttributes | Synchronize, 0);
        try
        {
            if (status < 0)
                throw FileError("无法打开待备份的语音包文件。", RtlNtStatusToDosError(status));
            CheckHandle(handle, false, true);
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    private static string RepairFingerprint(SafeFileHandle handle, bool directory)
    {
        HandleInfo info = CheckHandle(handle, directory, true);
        if (info.IndexHigh == 0 && info.IndexLow == 0)
            throw new UnsafePathException();

        const int FileStreamInfo = 7, ErrorHandleEof = 38;
        var streams = new byte[4096];
        if (!GetFileInfoBuffer(handle, FileStreamInfo, streams, (uint)streams.Length))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorHandleEof || !directory)
                throw FileError("无法确认语音包没有附加数据流。", error);
        }
        else if (directory || BitConverter.ToUInt32(streams, 0) != 0 || BitConverter.ToInt32(streams, 4) != 14 ||
            Encoding.Unicode.GetString(streams, 24, 14) != "::$DATA")
        {
            throw new UnsafePathException();
        }

        string identity = FormattableString.Invariant($"{info.Volume}/{info.IndexHigh}/{info.IndexLow}/{info.Attributes}/{info.Created.dwHighDateTime}/{info.Created.dwLowDateTime}");
        if (directory)
            return identity;
        const int FileBasicInfo = 0;
        if (!GetBasicInfo(handle, FileBasicInfo, out BasicInfo basic, (uint)Marshal.SizeOf<BasicInfo>()))
            throw FileError("无法读取语音包文件的变更时间。", Marshal.GetLastWin32Error());
        return identity + FormattableString.Invariant($"/{info.SizeHigh}/{info.SizeLow}/{basic.ChangeTime}/{basic.LastWriteTime}");
    }

    // Create and pin the staging directory in a single operation. Its handle is also used for the rename.
    private static SafeFileHandle CreateStage(SafeFileHandle parent, string leaf)
    {
        const uint FileCreate = 2, DirectoryFile = 1;
        int status = OpenRelative(parent, leaf, FileCreate, DirectoryFile, out SafeFileHandle handle,
            Delete | ReadData | ReadAttributes | Synchronize);
        if (status >= 0)
            return handle;
        handle?.Dispose();
        throw FileError("无法创建语音包暂存目录。", RtlNtStatusToDosError(status));
    }

    private static void DiscardStage(SafeFileHandle stage, Dictionary<string, HandleInfo> written)
    {
        const int FileDispositionInfo = 4;
        const uint FileOpen = 1, NonDirectoryFile = 0x40;
        byte[] delete = { 1 };
        foreach (var item in written)
        {
            int status = OpenRelative(stage, item.Key, FileOpen, NonDirectoryFile, out SafeFileHandle file);
            using (file)
            {
                const FileAttributes unsafeAttributes = FileAttributes.Device | FileAttributes.ReparsePoint | FileAttributes.Directory;
                HandleInfo original = item.Value;
                // A stage name can outlive the file we created at that name.
                if (status >= 0 && GetFileInformationByHandle(file, out HandleInfo actual) &&
                    SameIdentity(actual, original) && actual.Links == 1 &&
                    ((FileAttributes)actual.Attributes & unsafeAttributes) == 0)
                    MarkForDeletion(file, FileDispositionInfo, delete, delete.Length);
            }
        }
        MarkForDeletion(stage, FileDispositionInfo, delete, delete.Length);
    }

    private static bool SameIdentity(HandleInfo current, HandleInfo original) =>
        (original.IndexHigh != 0 || original.IndexLow != 0) && current.Volume == original.Volume &&
        current.IndexHigh == original.IndexHigh && current.IndexLow == original.IndexLow &&
        current.Created.dwHighDateTime == original.Created.dwHighDateTime &&
        current.Created.dwLowDateTime == original.Created.dwLowDateTime;

    private static int OpenRelative(SafeFileHandle parent, string leaf, uint disposition, uint type, out SafeFileHandle handle,
        uint access = Delete | ReadAttributes | Synchronize, uint share = ShareRead)
    {
        IntPtr text = Marshal.StringToHGlobalUni(leaf);
        IntPtr name = IntPtr.Zero;
        try
        {
            name = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UnicodeString)));
            Marshal.StructureToPtr(new UnicodeString
            {
                Length = (ushort)(leaf.Length * 2),
                Capacity = (ushort)((leaf.Length + 1) * 2),
                Buffer = text
            }, name, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf(typeof(ObjectAttributes)),
                Root = parent.DangerousGetHandle(),
                Name = name,
                Flags = 0x1040 // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            };
            const uint SynchronousIo = 0x20;
            int status = NtCreateFile(out handle, access,
                ref attributes, out _, IntPtr.Zero, 0, share, disposition,
                type | SynchronousIo | OpenReparsePoint, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            return status;
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(text);
        }
    }

    private static void Rename(SafeFileHandle handle, SafeFileHandle parent, string name)
    {
        // FILE_RENAME_INFO has a variable-length UTF-16 name following DWORD FileNameLength.
        int lengthOffset = IntPtr.Size * 2;
        int nameOffset = lengthOffset + sizeof(int);
        int nameBytes = name.Length * sizeof(char);
        int structSize = nameOffset + nameBytes + sizeof(char);
        IntPtr data = Marshal.AllocHGlobal(structSize);
        try
        {
            Marshal.WriteIntPtr(data, 0, IntPtr.Zero);
            Marshal.WriteIntPtr(data, IntPtr.Size, parent.DangerousGetHandle());
            Marshal.WriteInt32(data, lengthOffset, nameBytes);
            Marshal.Copy((name + '\0').ToCharArray(), 0, IntPtr.Add(data, nameOffset), name.Length + 1);
            const int FileRenameInformation = 10;
            int status = NtSetInformationFile(handle, out _, data, structSize, FileRenameInformation);
            GC.KeepAlive(parent);
            if (status < 0)
                throw FileError("无法发布语音包目录。", RtlNtStatusToDosError(status));
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    private static string NativePath(string path) => @"\\?\" + path;

    private static IOException FileError(string message, int error) => new IOException(message, new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, Capacity;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr Root, Name;
        public uint Flags;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus
    {
        public IntPtr Status, Information;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, IntPtr security);

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string device, StringBuilder target, int capacity);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInfoBuffer(SafeFileHandle file, int infoClass, [Out] byte[] info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetBasicInfo(SafeFileHandle file, int infoClass, out BasicInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true)]
    private static extern bool MarkForDeletion(SafeFileHandle handle, int type, byte[] info, int size);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatus status, IntPtr allocationSize, uint fileAttributes, uint share, uint disposition,
        uint options, IntPtr eaBuffer, uint eaLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatus status, IntPtr info, int size, int type);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(int status);
}
