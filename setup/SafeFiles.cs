using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace Setup
{
    sealed class SetupProblem : Exception
    {
        internal readonly int ExitCode;
        readonly string chinese;

        internal SetupProblem(string message, int exitCode = 4)
            : this(EnglishMessage(message), message, exitCode) { }

        internal SetupProblem(string english, string chinese, int exitCode = 4) : base(english)
        {
            this.chinese = chinese;
            ExitCode = exitCode;
        }

        internal string DisplayMessage => UiText.Choose(Message, chinese);

        static string EnglishMessage(string message)
        {
            int details = message.IndexOf('\n');
            return details < 0 ? UiText.EnglishText(message) :
                UiText.EnglishText(message.Substring(0, details)) + message.Substring(details);
        }
    }

    static class SafeFiles
    {
        const int MaxShellPath = 259;
        // Reserve room for the CLR's companion .config lookup during process startup.
        const int MaxManagedImagePath = MaxShellPath - 7;
        static readonly HashSet<string> DeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AUX", "CON", "NUL", "PRN", "CONIN$", "CONOUT$"
        };

        [StructLayout(LayoutKind.Sequential)]
        struct HandleInfo
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool MoveFileEx(string existing, string destination, uint flags);

        internal static string LocalPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':' ||
                (path[2] != '\\' && path[2] != '/'))
                throw new SetupProblem("需要本机固定磁盘上的绝对路径。");
            foreach (string component in path.Substring(3).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (component.Length > 255)
                    throw new SetupProblem("路径中的单个文件或目录名称超过 255 个字符。请缩短名称。\n" + path);
                if (component.EndsWith(".", StringComparison.Ordinal) || component.EndsWith(" ", StringComparison.Ordinal) ||
                    component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDeviceName(component))
                    throw new SetupProblem("路径包含不受支持的名称。");
            }
            string full = Path.GetFullPath(path);
            string drive = Path.GetPathRoot(full);
            full = full.TrimEnd('\\');
            if (full.Length <= drive.Length || new DriveInfo(drive).DriveType != DriveType.Fixed)
                throw new SetupProblem("需要本机固定磁盘上的专用目录。");
            return full;
        }

        static bool IsDeviceName(string component)
        {
            int dot = component.IndexOf('.');
            string name = (dot < 0 ? component : component.Substring(0, dot)).TrimEnd(' ');
            return DeviceNames.Contains(name) || (name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                "0123456789\u00b9\u00b2\u00b3".IndexOf(name[3]) >= 0);
        }

        internal static void CheckShellPath(string path)
        {
            if (path.Length > MaxShellPath)
                throw new SetupProblem("快捷方式路径超过 Windows Shell 支持的 259 个字符。请缩短相关目录路径。\n" + path);
        }

        internal static void CheckUninstallerPath(string path)
        {
            if (path.Length > MaxManagedImagePath)
                throw new SetupProblem("卸载程序的路径超过 252 个字符，.NET Framework 可能无法启动它。请缩短用户目录或隔离测试目录路径。\n" + path);
        }

        // Prefix canonical local paths at the I/O boundary so setup works with the default Windows path policy.
        internal static string IoPath(string path)
        {
            return @"\\?\" + path;
        }

        internal static bool Same(string first, string second)
        {
            return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Contains(string directory, string path)
        {
            return Same(directory, path) || path.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase);
        }

        static FileAttributes? Attributes(string path)
        {
            try
            {
                return File.GetAttributes(IoPath(path));
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        internal static bool DirectoryExists(string path)
        {
            string parent = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(parent))
                DirectoryExists(parent);
            FileAttributes? attributes = Attributes(path);
            if (attributes == null)
                return false;
            if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device))
                != FileAttributes.Directory)
                throw new SetupProblem("安装路径包含非普通目录或链接。\n" + path);
            return true;
        }

        internal static bool FileExists(string path)
        {
            DirectoryExists(Path.GetDirectoryName(path));
            FileAttributes? attributes = Attributes(path);
            if (attributes == null)
                return false;
            if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new SetupProblem("安装路径包含非普通文件或链接。\n" + path);

            const uint ReadAttributes = 0x80;
            const uint OpenReparsePoint = 0x00200000;
            using (SafeFileHandle handle = CreateFile(IoPath(path), ReadAttributes, 7, IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                HandleInfo info;
                if (!GetFileInformationByHandle(handle, out info))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (info.Links != 1 ||
                    ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new SetupProblem("安装路径包含硬链接或其他非普通文件。\n" + path);
            }
            return true;
        }

        internal static void MakeDirectory(string path)
        {
            if (!DirectoryExists(path))
                Directory.CreateDirectory(IoPath(path));
            DirectoryExists(path);
        }

        internal static void RemoveFile(string path)
        {
            if (FileExists(path))
                File.Delete(IoPath(path));
        }

        internal static void Move(string source, string target, bool replace)
        {
            if (!FileExists(source))
                throw new FileNotFoundException("找不到暂存文件。", source);
            FileExists(target);
            if (!MoveFileEx(IoPath(source), IoPath(target), replace ? 9u : 8u))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        internal static void ReplaceFile(string source, string destination, string work = null)
        {
            if (!FileExists(source))
                throw new FileNotFoundException("找不到暂存文件。", source);
            string parent = Path.GetDirectoryName(destination);
            bool replacing = FileExists(destination);
            MakeDirectory(parent);
            string temporary = work == null
                ? Path.Combine(parent, ".rceasycontrol-" + Guid.NewGuid().ToString("N") + ".tmp")
                : Path.Combine(work, "write.tmp");
            if (work != null)
                RemoveFile(temporary);
            try
            {
                Write(temporary, output =>
                {
                    using (FileStream input = File.OpenRead(IoPath(source)))
                        input.CopyTo(output);
                });
                Move(temporary, destination, replacing);
            }
            finally { RemoveFile(temporary); }
        }

        internal static void Write(string path, Action<FileStream> writer)
        {
            if (FileExists(path))
                throw new SetupProblem("暂存文件已存在。\n" + path);
            using (var output = new FileStream(IoPath(path), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writer(output);
                output.Flush(true);
            }
        }

        internal static void WriteText(string path, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Write(path, stream => stream.Write(bytes, 0, bytes.Length));
        }

        internal static XDocument ReadXml(string path)
        {
            if (!FileExists(path))
                throw new SetupProblem("安装记录缺失。\n" + path);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 32768 };
            using (FileStream input = File.OpenRead(IoPath(path)))
            using (XmlReader reader = XmlReader.Create(input, settings))
                return XDocument.Load(reader);
        }

        internal static void WriteXml(string path, XElement element)
        {
            Write(path, stream => element.Save(stream));
        }

        internal static string Hash(string path)
        {
            if (!FileExists(path))
                return null;
            using (FileStream input = File.OpenRead(IoPath(path)))
                return Hash(input);
        }

        internal static string Hash(Stream input)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
        }
    }
}
