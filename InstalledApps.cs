using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Core;
using Windows.Management.Deployment;

internal static class InstalledApps
{
    internal enum Result { Unavailable, Ambiguous, Started, Uncertain, Canceled }

    const string Tencent = "Tencent Technology (Shenzhen) Company Limited";
    const string TencentCompact = "Tencent Technology(Shenzhen) Company Limited";
    const string Microsoft = "Microsoft Corporation";
    const string Notepad = "Microsoft.WindowsNotepad_8wekyb3d8bbwe";
    const string Calculator = "Microsoft.WindowsCalculator_8wekyb3d8bbwe";
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static readonly string[] WeChatPaths = { @"Tencent\Weixin\Weixin.exe", @"Tencent\WeChat\WeChat.exe" };
    static readonly string[] WeComPaths = { @"WXWork\WXWork.exe", @"Tencent\WXWork\WXWork.exe" };
    static readonly string[] QqPaths = { @"Tencent\QQNT\QQ.exe", @"Tencent\QQ\Bin\QQ.exe" };
    static readonly string[] EdgePaths = { @"Microsoft\Edge\Application\msedge.exe" };

    // The injection seam is per call. A prepared launch owns any handles needed
    // to keep the validated image and its path stable until dispatch completes.
    internal interface IPlatform
    {
        bool IsUnelevated { get; }
        string ProgramFiles(bool x86);
        Launch Inspect(string path, CancellationToken token);
        Launch FindPackagedApp(string family, CancellationToken token);
    }

    internal sealed class Launch : IDisposable
    {
        readonly Func<Result> dispatch;
        readonly Action release;
        internal readonly string Publisher;
        internal readonly string Organization;
        internal readonly string OriginalFilename;

        internal Launch(Func<Result> dispatch, Action release = null, string publisher = null,
            string organization = null, string originalFilename = null)
        {
            this.dispatch = dispatch;
            this.release = release;
            Publisher = publisher;
            Organization = organization;
            OriginalFilename = originalFilename;
        }

        internal Result Send(CancellationToken token)
        {
            // Commit on this thread. No queue, await, retry, or second endpoint
            // follows this final cancellation check.
            if (token.IsCancellationRequested) return Result.Canceled;
            try { return dispatch(); }
            catch (Exception error) when (error is OperationCanceledException || ExpectedFailure(error))
            {
                return Result.Uncertain;
            }
        }

        public void Dispose() => release?.Invoke();
    }

    internal static Task<Result> OpenAsync(string name, CancellationToken token) =>
        OpenAsync(name, token, WindowsPlatform.Instance);

    internal static Task<Result> OpenAsync(string name, CancellationToken token, IPlatform platform)
    {
        if (token.IsCancellationRequested) return Task.FromResult(Result.Canceled);
        string key = NormalizeName(name);
        switch (key.ToLowerInvariant())
        {
            case "微信": case "wechat": case "weixin":
                return OpenDesktopAsync(platform, WeChatPaths, Tencent, token);
            case "企业微信": case "企業微信": case "wecom": case "wechatwork": case "wxwork":
                return OpenDesktopAsync(platform, WeComPaths, Tencent, token);
            case "qq": case "腾讯qq": case "騰訊qq": case "qqnt":
                return OpenDesktopAsync(platform, QqPaths, Tencent, token);
            case "edge": case "msedge": case "microsoftedge": case "edge浏览器": case "edge瀏覽器":
            case "微软edge": case "微軟edge":
                return OpenDesktopAsync(platform, EdgePaths, Microsoft, token);
            case "记事本": case "記事本": case "notepad": case "windowsnotepad":
                return OpenPackagedAsync(platform, Notepad, token);
            case "计算器": case "計算器": case "計算機": case "calculator": case "windowscalculator":
                return OpenPackagedAsync(platform, Calculator, token);
            default:
                return Task.FromResult(WithCancellation(Result.Unavailable, token));
        }
    }

    static string NormalizeName(string name)
    {
        if (name == null || name.Length > 64) return "";
        try { return name.Trim().Normalize(NormalizationForm.FormKC).Replace(" ", ""); }
        catch (ArgumentException) { return ""; }
    }

    static Task<Result> OpenDesktopAsync(IPlatform platform, string[] paths, string publisher, CancellationToken token) =>
        Task.Run(() => ResolveAndSend(platform, () => DesktopLaunches(platform, paths, publisher, token), token));

    static Task<Result> OpenPackagedAsync(IPlatform platform, string family, CancellationToken token) =>
        Task.Run(() => ResolveAndSend(platform, () => PackagedLaunches(platform, family, token), token));

    static Result ResolveAndSend(IPlatform platform, Func<IEnumerable<Launch>> resolve, CancellationToken token)
    {
        Launch selected = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!platform.IsUnelevated) return WithCancellation(Result.Unavailable, token);
            foreach (Launch candidate in resolve())
            {
                if (selected != null)
                {
                    candidate.Dispose();
                    return WithCancellation(Result.Ambiguous, token);
                }
                selected = candidate;
                token.ThrowIfCancellationRequested();
            }
            return selected == null ? WithCancellation(Result.Unavailable, token) : selected.Send(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Result.Canceled; }
        catch (Exception error) when (ExpectedFailure(error)) { return WithCancellation(Result.Unavailable, token); }
        finally { selected?.Dispose(); }
    }

    static IEnumerable<Launch> PackagedLaunches(IPlatform platform, string family, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Launch candidate = platform.FindPackagedApp(family, token);
        if (candidate != null) yield return candidate;
    }

    static IEnumerable<Launch> DesktopLaunches(IPlatform platform, string[] relatives, string publisher, CancellationToken token)
    {
        var visited = new HashSet<string>(Names);
        foreach (bool x86 in new[] { false, true })
        {
            token.ThrowIfCancellationRequested();
            string root = CanonicalLocalDirectory(platform.ProgramFiles(x86));
            if (root == null) continue;
            foreach (string relative in relatives)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(root, relative);
                if (!visited.Add(path)) continue;
                Launch candidate = platform.Inspect(path, token);
                if (candidate == null) continue;
                if (IsPublisher(candidate.Publisher, publisher) && IsPublisher(candidate.Organization, publisher) &&
                    Names.Equals(candidate.OriginalFilename, Path.GetFileName(relative)))
                    yield return candidate;
                else
                    candidate.Dispose();
            }
        }
    }

    static bool IsPublisher(string actual, string expected) =>
        Names.Equals(actual, expected) || (expected == Tencent && Names.Equals(actual, TencentCompact));

    static string CanonicalLocalDirectory(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length <= 3 || path[1] != ':' || path[2] != '\\' ||
            (path[0] < 'A' || path[0] > 'Z') && (path[0] < 'a' || path[0] > 'z'))
            return null;
        string fullPath = Path.GetFullPath(path).TrimEnd('\\');
        return fullPath.Length > 3 && Names.Equals(path.TrimEnd('\\'), fullPath) ? fullPath : null;
    }

    static Result WithCancellation(Result result, CancellationToken token) =>
        token.IsCancellationRequested ? Result.Canceled : result;

    static bool ExpectedFailure(Exception error) =>
        error is IOException || error is UnauthorizedAccessException || error is SecurityException ||
        error is ExternalException || error is InvalidOperationException || error is ArgumentException ||
        error is NotSupportedException || error is TypeLoadException || error is EntryPointNotFoundException;

    static readonly HashSet<string> TrustedWriters = new HashSet<string>(StringComparer.Ordinal)
    {
        "S-1-5-18", "S-1-5-32-544", // SYSTEM and local Administrators
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" // TrustedInstaller
    };

    internal static bool HasProtectedAcl(RawSecurityDescriptor descriptor, bool driveRoot)
    {
        // On a default Windows volume, ordinary users can create siblings at
        // its root. They still may not delete the pinned Program Files child
        // or change the root's metadata. Directories below it must be read-only.
        const int mutation = 0x100D0150; // all, write DAC/owner, delete/child, write attributes/EA
        const int create = 0x40000006;  // generic write, add/write file, add directory/append
        if (descriptor?.Owner == null || !TrustedWriters.Contains(descriptor.Owner.Value) ||
            descriptor.DiscretionaryAcl == null) return false;
        int forbidden = driveRoot ? mutation | 0x40000000 : mutation | create;
        foreach (GenericAce ace in descriptor.DiscretionaryAcl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (!(ace is QualifiedAce access)) return false;
            if (access.AceQualifier == AceQualifier.AccessAllowed && (access.AccessMask & forbidden) != 0 &&
                !TrustedWriters.Contains(access.SecurityIdentifier.Value))
                return false;
        }
        return true;
    }

    sealed class WindowsPlatform : IPlatform
    {
        internal static readonly WindowsPlatform Instance = new WindowsPlatform();
        static readonly Guid ProgramFiles64Id = new Guid("905e63b6-c1bf-494e-b29c-65b732d3d21a");
        static readonly Guid ProgramFiles86Id = new Guid("7c5a40ef-a0fb-4bfc-874a-c0f2e0b9fa8e");
        static readonly Guid VerifyFileSignature = new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

        public bool IsUnelevated
        {
            get
            {
                if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out SafeAccessTokenHandle token)) return false;
                using (token)
                    return GetTokenInformation(token, 20, out uint elevation, sizeof(uint), out _) && elevation == 0;
            }
        }

        public string ProgramFiles(bool x86)
        {
            Guid folder = x86 ? ProgramFiles86Id : ProgramFiles64Id;
            // KF_FLAG_DEFAULT_PATH | KF_FLAG_DONT_VERIFY
            int status = SHGetKnownFolderPath(ref folder, 0x4400, IntPtr.Zero, out IntPtr path);
            try { return status == 0 ? Marshal.PtrToStringUni(path) : null; }
            finally { Marshal.FreeCoTaskMem(path); }
        }

        public Launch FindPackagedApp(string family, CancellationToken token)
        {
            AppListEntry selected = null;
            string modelId = family + "!App";
            foreach (Package package in new PackageManager().FindPackagesForUser("", family))
            {
                token.ThrowIfCancellationRequested();
                if (package.IsFramework || package.IsResourcePackage || package.IsBundle) continue;
                if (!Names.Equals(package.Id.FamilyName, family) ||
                    (package.SignatureKind != PackageSignatureKind.Store && package.SignatureKind != PackageSignatureKind.System))
                    return null;
                foreach (AppListEntry entry in package.GetAppListEntriesAsync().AsTask(token).GetAwaiter().GetResult())
                {
                    token.ThrowIfCancellationRequested();
                    if (!Names.Equals(entry.AppUserModelId, modelId)) continue;
                    if (selected != null) return null;
                    selected = entry;
                }
            }
            return selected == null ? null : new Launch(() =>
                selected.LaunchAsync().AsTask().GetAwaiter().GetResult() ? Result.Started : Result.Uncertain);
        }

        public Launch Inspect(string path, CancellationToken token)
        {
            var pins = new List<SafeFileHandle>();
            bool keepPins = false;
            try
            {
                string drive = Path.GetPathRoot(path);
                if (GetDriveType(drive) != 3) return null; // DRIVE_FIXED
                string current = drive;
                if (!Pin(current, true, true, pins)) return null;
                string[] segments = path.Substring(drive.Length).Split('\\');
                for (int i = 0; i < segments.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    current = Path.Combine(current, segments[i]);
                    if (!Pin(current, i < segments.Length - 1, false, pins)) return null;
                }
                SafeFileHandle image = pins[pins.Count - 1];
                var finalPath = new StringBuilder(path.Length + 8);
                uint length = GetFinalPathNameByHandle(image, finalPath, (uint)finalPath.Capacity, 0);
                if (length == 0 || length >= finalPath.Capacity || !Names.Equals(finalPath.ToString(), @"\\?\" + path))
                    return null;

                token.ThrowIfCancellationRequested();
                if (!Signer(path, image, out string publisher, out string organization)) return null;
                token.ThrowIfCancellationRequested();
                string originalFilename = OriginalFilename(path);
                string directory = Path.GetDirectoryName(path);
                var commandLine = new StringBuilder("\"" + path + "\"");
                var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
                var candidate = new Launch(() =>
                {
                    if (!CreateProcess(path, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                        directory, ref startup, out ProcessInformation process))
                        return Result.Unavailable;
                    CloseHandle(process.Thread);
                    CloseHandle(process.Process);
                    return Result.Started;
                }, () => Unpin(pins), publisher, organization, originalFilename);
                keepPins = true;
                return candidate;
            }
            finally
            {
                if (!keepPins) Unpin(pins);
            }
        }

        static bool Pin(string path, bool directory, bool driveRoot, List<SafeFileHandle> pins)
        {
            const uint readAttributesAndControl = 0x00020080, genericRead = 0x80000000;
            const uint openReparsePointAndBackupSemantics = 0x02200000;
            SafeFileHandle file = CreateFile(path, directory ? readAttributesAndControl : genericRead,
                directory ? 3u : 1u, IntPtr.Zero, 3, openReparsePointAndBackupSemantics, IntPtr.Zero);
            pins.Add(file);
            if (file.IsInvalid || !GetFileInformationByHandleEx(file, 9, out AttributeTag info, 8) ||
                (info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory)
                return false;

            // SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION.
            uint status = GetSecurityInfo(file, 1, 5, out _, out _, out _, out _, out IntPtr descriptor);
            try
            {
                if (status != 0 || descriptor == IntPtr.Zero) return false;
                var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                return HasProtectedAcl(new RawSecurityDescriptor(bytes, 0), driveRoot);
            }
            finally
            {
                if (descriptor != IntPtr.Zero) LocalFree(descriptor);
            }
        }

        static void Unpin(List<SafeFileHandle> pins)
        {
            for (int i = pins.Count - 1; i >= 0; i--) pins[i].Dispose();
        }

        static bool Signer(string path, SafeFileHandle image, out string publisher, out string organization)
        {
            publisher = organization = null;
            IntPtr nativePath = Marshal.StringToCoTaskMemUni(path);
            IntPtr filePointer = IntPtr.Zero;
            try
            {
                var file = new TrustFile
                {
                    Size = (uint)Marshal.SizeOf<TrustFile>(),
                    Path = nativePath,
                    File = image.DangerousGetHandle()
                };
                filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
                Marshal.StructureToPtr(file, filePointer, false);
                var data = new TrustData
                {
                    Size = (uint)Marshal.SizeOf<TrustData>(),
                    UiChoice = 2, // WTD_UI_NONE
                    UnionChoice = 1, // WTD_CHOICE_FILE
                    File = filePointer,
                    StateAction = 1, // WTD_STATEACTION_VERIFY
                    // Cache-only retrieval, no online revocation, disable MD2/MD4.
                    Flags = 0x3010
                };
                Guid policy = VerifyFileSignature;
                try
                {
                    if (WinVerifyTrust(new IntPtr(-1), ref policy, ref data) != 0 || data.State == IntPtr.Zero)
                        return false;
                    IntPtr provider = WTHelperProvDataFromStateData(data.State);
                    if (provider == IntPtr.Zero) return false;
                    IntPtr signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                    if (signer == IntPtr.Zero) return false;
                    IntPtr leaf = WTHelperGetProvCertFromChain(signer, 0);
                    if (leaf == IntPtr.Zero) return false;
                    IntPtr context = Marshal.PtrToStructure<ProviderCertificate>(leaf).Context;
                    if (context == IntPtr.Zero) return false;
                    publisher = SubjectAttribute(context, "2.5.4.3");
                    organization = SubjectAttribute(context, "2.5.4.10");
                    return publisher != null && organization != null;
                }
                finally
                {
                    if (data.State != IntPtr.Zero)
                    {
                        data.StateAction = 2; // WTD_STATEACTION_CLOSE
                        WinVerifyTrust(new IntPtr(-1), ref policy, ref data);
                    }
                }
            }
            finally
            {
                if (filePointer != IntPtr.Zero) Marshal.FreeHGlobal(filePointer);
                Marshal.FreeCoTaskMem(nativePath);
            }
        }

        static string SubjectAttribute(IntPtr certificate, string oid)
        {
            var value = new StringBuilder(256);
            uint length = CertGetNameString(certificate, 3, 0, oid, value, (uint)value.Capacity);
            return length > 1 && length < value.Capacity ? value.ToString() : null;
        }

        static string OriginalFilename(string path)
        {
            const uint neutral = 2; // FILE_VER_GET_NEUTRAL, read from the signed image.
            uint size = GetFileVersionInfoSizeEx(neutral, path, out _);
            if (size == 0 || size > 1024 * 1024) return null;
            IntPtr version = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!GetFileVersionInfoEx(neutral, path, 0, size, version) ||
                    !VerQueryValue(version, @"\VarFileInfo\Translation", out IntPtr translations, out uint bytes) ||
                    bytes < 4 || bytes > size) return null;
                string original = null;
                for (int offset = 0; offset + 4 <= bytes; offset += 4)
                {
                    ushort language = (ushort)Marshal.ReadInt16(translations, offset);
                    ushort codePage = (ushort)Marshal.ReadInt16(translations, offset + 2);
                    string key = @"\StringFileInfo\" + language.ToString("X4") + codePage.ToString("X4") + @"\OriginalFilename";
                    if (!VerQueryValue(version, key, out IntPtr text, out uint chars) || chars <= 1 || chars > 260)
                        continue;
                    string name = Marshal.PtrToStringUni(text, (int)chars - 1);
                    if (original != null && !Names.Equals(original, name)) return null;
                    original = name;
                }
                return original;
            }
            finally { Marshal.FreeHGlobal(version); }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct AttributeTag { internal uint Attributes, Tag; }

        [StructLayout(LayoutKind.Sequential)]
        struct TrustFile
        {
            internal uint Size;
            internal IntPtr Path, File, KnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct TrustData
        {
            internal uint Size;
            internal IntPtr PolicyData, SipData;
            internal uint UiChoice, RevocationChecks, UnionChoice;
            internal IntPtr File;
            internal uint StateAction;
            internal IntPtr State, Url;
            internal uint Flags, UiContext;
            internal IntPtr SignatureSettings;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProviderCertificate { internal uint Size; internal IntPtr Context; }

        [StructLayout(LayoutKind.Sequential)]
        struct StartupInfo
        {
            internal uint Size;
            internal IntPtr Reserved, Desktop, Title;
            internal uint X, Y, Width, Height, Columns, Rows, FillAttributes, Flags;
            internal ushort ShowWindow, ReservedSize;
            internal IntPtr ReservedData, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInformation
        {
            internal IntPtr Process, Thread;
            internal uint ProcessId, ThreadId;
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processSecurity,
            IntPtr threadSecurity, bool inheritHandles, uint flags, IntPtr environment, string directory,
            ref StartupInfo startup, out ProcessInformation child);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll")]
        static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll")]
        static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
            out uint information, uint length, out uint size);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("shell32.dll", ExactSpelling = true)]
        static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern uint GetDriveType(string path);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll")]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
            out AttributeTag information, uint size);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll")]
        static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information,
            out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll")]
        static extern int GetSecurityDescriptorLength(IntPtr descriptor);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr allocation);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("wintrust.dll", ExactSpelling = true)]
        static extern int WinVerifyTrust(IntPtr window, ref Guid policy, ref TrustData data);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("wintrust.dll", ExactSpelling = true)]
        static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("wintrust.dll", ExactSpelling = true)]
        static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, bool counterSigner, uint counterIndex);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("wintrust.dll", ExactSpelling = true)]
        static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("crypt32.dll", EntryPoint = "CertGetNameStringW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern uint CertGetNameString(IntPtr certificate, uint type, uint flags,
            [MarshalAs(UnmanagedType.LPStr)] string oid, StringBuilder name, uint size);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("version.dll", EntryPoint = "GetFileVersionInfoSizeExW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern uint GetFileVersionInfoSizeEx(uint flags, string path, out uint handle);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("version.dll", EntryPoint = "GetFileVersionInfoExW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern bool GetFileVersionInfoEx(uint flags, string path, uint handle, uint size, IntPtr data);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("version.dll", EntryPoint = "VerQueryValueW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern bool VerQueryValue(IntPtr data, string key, out IntPtr value, out uint size);
    }
}
