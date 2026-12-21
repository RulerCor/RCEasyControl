using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

internal static class VoicePack
{
    private sealed class PackFile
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
    {
        cancel.ThrowIfCancellationRequested();
        zip = LocalPath(zip);
        destination = LocalPath(destination);
        progress?.Report(0);

        long total = 0;
        foreach (PackFile file in files)
            total += file.Length;
        int reported = 0;
        Action<long, int, int> report = (bytes, start, span) =>
        {
            int next = start + (int)(bytes * span / total);
            if (next <= reported)
                return;
            reported = next;
            progress?.Report(next);
        };

        var buffer = new byte[BufferSize];
        using (FileStream input = OpenZip(zip))
        using (var archive = new ZipArchive(input, ZipArchiveMode.Read, true))
        {
            ZipArchiveEntry[] entries = CheckArchive(archive, files, cancel);
            long bytes = 0;
            for (int i = 0; i < files.Length; i++)
            {
                using (Stream entry = entries[i].Open())
                    Transfer(entry, files[i], buffer, cancel, n => report(bytes += n, 0, 55), null);
            }

            // The ZIP handle denies writes and deletion across both passes.
            // Every byte that goes to disk comes from an entry already checked against the manifest.
            cancel.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(destination);
            using (var directories = new Lease())
            {
                // Windows opens the rename target's parent for write access during the commit.
                SafeFileHandle parentHandle = PinDirectories(parent, true, directories, true);
                using (SafeFileHandle guard = TryOpenDirectory(parent))
                {
                    if (guard == null)
                        throw new DirectoryNotFoundException("找不到语音包安装目录。");
                    using (SafeFileHandle existing = TryOpenDirectory(destination))
                    {
                        if (existing == null)
                            Publish(parent, parentHandle, guard, destination, files, entries, buffer, cancel, report);
                        else
                        {
                            using (var contents = new Lease())
                                VerifyContents(destination, files, contents, buffer, cancel, null);
                            cancel.ThrowIfCancellationRequested();
                        }
                    }
                }
            }
        }
        progress?.Report(100);
    }

    private static void Publish(string parent, SafeFileHandle parentHandle, SafeFileHandle guard, string destination,
        PackFile[] files, ZipArchiveEntry[] entries, byte[] buffer, CancellationToken cancel, Action<long, int, int> report)
    {
        string name = ".voice-import-" + Guid.NewGuid().ToString("N");
        string stagePath = Path.Combine(parent, name);
        using (SafeFileHandle stage = CreateStage(parentHandle, name))
        {
            var written = new List<string>();
            bool published = false;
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
                        written.Add(files[i].Name);
                        Transfer(entry, files[i], buffer, cancel, n => report(bytes += n, 55, 35), output);
                        output.Flush(true);
                    }
                }

                bytes = 0;
                using (var contents = new Lease())
                    VerifyContents(stagePath, files, contents, buffer, cancel, n => report(bytes += n, 90, 9));
                cancel.ThrowIfCancellationRequested();

                // The immutable version has one valid file set. Publish with a single no-replace
                // rename between the two pinned directories.
                guard.Dispose();
                Rename(stage, parentHandle, Path.GetFileName(destination));
                published = true;
            }
            finally
            {
                if (!published)
                    DiscardStage(stage, written);
            }
        }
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

    private static void VerifyContents(string root, PackFile[] files, Lease lease, byte[] buffer, CancellationToken cancel,
        Action<int> advance)
    {
        CheckDirectoryEntries(root, files);
        foreach (PackFile file in files)
        {
            cancel.ThrowIfCancellationRequested();
            FileStream stream = OpenFile(Path.Combine(root, file.Name), false);
            lease.Hold(stream);
            if (stream.Length != file.Length)
                throw new InvalidDataException("语音包文件大小不符：" + file.Name);
            if (buffer != null)
                Transfer(stream, file, buffer, cancel, advance, null);
        }
        if (buffer != null)
            CheckDirectoryEntries(root, files);
    }

    private static void CheckDirectoryEntries(string root, PackFile[] files)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (PackFile file in files)
            names.Add(file.Name);
        foreach (string path in Directory.EnumerateFileSystemEntries(root))
            if (!names.Remove(Path.GetFileName(path)))
                throw new InvalidDataException("语音包目录包含未允许的内容。");
        if (names.Count != 0)
            throw new InvalidDataException("语音包目录缺少必需文件。");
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

    private static string LocalPath(string path)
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
    private const uint ReadAttributes = 0x80, Traverse = 0x20, Delete = 0x10000, Synchronize = 0x100000;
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
            IntPtr.Zero, create ? CreateNew : OpenExisting, OpenReparsePoint | SequentialScan, IntPtr.Zero);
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

    private static void CheckHandle(SafeFileHandle handle, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out HandleInfo info))
            throw FileError("无法检查语音包路径。", Marshal.GetLastWin32Error());
        const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
        if (((FileAttributes)info.Attributes & mask) != (directory ? FileAttributes.Directory : 0) ||
            (!directory && info.Links != 1))
            throw new IOException("语音包路径必须指向普通目录或普通文件。");
    }

    // Create and pin the staging directory in a single operation. Its handle is also used for the rename.
    private static SafeFileHandle CreateStage(SafeFileHandle parent, string leaf)
    {
        const uint FileCreate = 2, DirectoryFile = 1;
        int status = OpenRelative(parent, leaf, FileCreate, DirectoryFile, out SafeFileHandle handle);
        if (status >= 0)
            return handle;
        handle?.Dispose();
        throw FileError("无法创建语音包暂存目录。", RtlNtStatusToDosError(status));
    }

    private static void DiscardStage(SafeFileHandle stage, List<string> written)
    {
        const int FileDispositionInfo = 4;
        const uint FileOpen = 1, NonDirectoryFile = 0x40;
        byte[] delete = { 1 };
        foreach (string name in written)
        {
            int status = OpenRelative(stage, name, FileOpen, NonDirectoryFile, out SafeFileHandle file);
            using (file)
            {
                if (status >= 0)
                    MarkForDeletion(file, FileDispositionInfo, delete, delete.Length);
            }
        }
        MarkForDeletion(stage, FileDispositionInfo, delete, delete.Length);
    }

    private static int OpenRelative(SafeFileHandle parent, string leaf, uint disposition, uint type, out SafeFileHandle handle)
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
            int status = NtCreateFile(out handle, Delete | ReadAttributes | Synchronize,
                ref attributes, out _, IntPtr.Zero, 0, ShareRead, disposition,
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
