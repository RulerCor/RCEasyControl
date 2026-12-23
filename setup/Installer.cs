using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;

namespace Setup
{
    enum ActionKind
    {
        Install, Uninstall, Rollback
    }

    sealed class SetupStatus
    {
        internal string Current, Previous;
        internal bool Desktop;
    }

    sealed class Installer
    {
        internal const string Product = "RCEasyControl";
        internal const string AppName = "RCEasyControl.exe";
        internal const string BrandIconName = "RCEasyControl.Brand.ico";
        internal const string UninstallName = "RCEasyControl-Uninstall.exe";
        internal const string Owner = "RCEasyControl.Setup.3EB75F01-670D-42A3-9708-8F6EB854EBAC";
        const string Manifest = "manifest.xml";
        const string GraphicsName = "RCEasyControl.Graphics.dll";
        static readonly string[] RequiredPayload = { AppName, "RCEasyControl.Capture.dll" };
        static readonly string[] Payload = RequiredPayload.Concat(new[] { GraphicsName, BrandIconName,
            "README.md", "Connect-Codex.cmd", "THIRD-PARTY-NOTICES.txt" }).ToArray();
        static readonly string[] Managed = Payload.Concat(new[] { UninstallName }).ToArray();
        static readonly string[] ImageNames = { "before", "after", "older" };
        static readonly Assembly Bundle = Assembly.GetExecutingAssembly();
        internal static readonly string Version = Bundle.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
        internal static bool FromUninstallImage
        {
            get
            {
                return SafeFiles.Same(Path.GetFileName(Bundle.Location), UninstallName);
            }
        }

        readonly Locations locations;
        readonly Integration integration;
        readonly Image live, previous;
        string Control
        {
            get
            {
                return locations.Control;
            }
        }
        string Prep
        {
            get
            {
                return Path.Combine(Control, "prepare");
            }
        }
        string Pending
        {
            get
            {
                return Path.Combine(Control, "pending");
            }
        }
        string Done
        {
            get
            {
                return Path.Combine(Control, "done");
            }
        }

        internal Installer(Locations locations)
        {
            this.locations = locations;
            integration = new Integration(locations);
            live = new Image(locations.Root, Path.Combine(Control, "current.xml"));
            previous = Image.At(Path.Combine(Control, "previous"));
        }

        internal static string ValidateVersion(string version)
        {
            if (version == null || !Regex.IsMatch(version, @"\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z") ||
                version.Split('.').Any(part => Int32.Parse(part) > 65534))
                throw new SetupProblem("安装记录中的版本无效。");
            return version;
        }

        internal SetupStatus Status()
        {
            if (!OwnRoot(false))
                return new SetupStatus();
            return new SetupStatus
            {
                Current = live.Read().Version,
                Previous = previous.CompleteVersion(),
                Desktop = integration.HasDesktopShortcut()
            };
        }

        internal void Upgrade()
        {
            // The old application exits only after this verified package has started.
            // Never kill a running process or replace an unmanaged portable directory.
            var wait = Stopwatch.StartNew();
            for (;;)
            {
                try
                {
                    Run(ActionKind.Install, null, null, updateOnly: true);
                    return;
                }
                catch (SetupProblem problem) when (problem.ExitCode == 3 && wait.ElapsedMilliseconds < 12000)
                {
                    Thread.Sleep(175);
                }
            }
        }

        internal void Run(ActionKind action, bool? desktop, string fault, bool updateOnly = false)
        {
            if (action != ActionKind.Uninstall && FromUninstallImage)
                throw new SetupProblem("请从下载的安装包启动安装、更新或回滚。");
            string mutexName;
            using (var name = new MemoryStream(Encoding.UTF8.GetBytes(locations.Root.ToUpperInvariant())))
                mutexName = @"Global\RCEasyControl.Setup." + SafeFiles.Hash(name);
            using (var mutex = new Mutex(false, mutexName))
            {
                bool acquired;
                try
                {
                    acquired = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                    throw new SetupProblem("已有一个 RCEasyControl 安装操作正在进行。", 3);
                try
                {
                    RunLocked(action, desktop, fault, updateOnly);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        void RunLocked(ActionKind action, bool? desktop, string fault, bool updateOnly)
        {
            bool owned = OwnRoot(false);
            if (updateOnly && !owned)
                throw new SetupProblem("没有找到此用户的安装版本，请直接打开安装包。");
            if (!owned && action == ActionKind.Uninstall)
                return;
            if (!owned && action == ActionKind.Rollback)
                throw new SetupProblem("没有可回滚的版本。");

            EnsureStopped();
            if (owned)
            {
                CleanJournal(Prep);
                CleanJournal(Done);
                if (SafeFiles.DirectoryExists(Pending))
                    Recover();
                CleanRetired();
            }
            Receipt current = live.Read();
            Receipt older = previous.Read();
            if (updateOnly && (current.Version == null || new Version(Version) <= new Version(current.Version)))
                throw new SetupProblem("自动更新需要已安装的较早版本。");
            if (action == ActionKind.Install && current.Version != null &&
                new Version(Version) < new Version(current.Version))
                throw new SetupProblem("已安装较新版本。可以使用回滚操作恢复已保留的上一版。");
            if (action == ActionKind.Rollback && previous.CompleteVersion() == null)
                throw new SetupProblem("没有完整的上一版可回滚。");
            if (action == ActionKind.Uninstall && current.Version == null)
                return;

            bool hadGraphics = current.Files.ContainsKey(GraphicsName);
            bool wantsGraphics = action == ActionKind.Install
                ? Bundle.GetManifestResourceInfo("Payload." + GraphicsName) != null
                : action == ActionKind.Rollback && older.Files.ContainsKey(GraphicsName);
            if (hadGraphics)
                EnsureFileUnlocked(live.File(GraphicsName));
            live.CheckFiles(LiveFiles(hadGraphics || wantsGraphics), current);
            previous.Check(older);
            bool willInstall = action != ActionKind.Uninstall;
            Registration oldRegistration = integration.Inspect(willInstall, willInstall && desktop == true);
            Registration targetRegistration = willInstall
                ? new Registration(true, desktop ?? oldRegistration.Desktop, action == ActionKind.Rollback ? older.Version : Version)
                : new Registration(false, false, null);

            if (!owned)
                OwnRoot(true);
            SafeFiles.MakeDirectory(Prep);
            try
            {
                Image before = Image.At(Path.Combine(Prep, "before"));
                Image after = Image.At(Path.Combine(Prep, "after"));
                Image olderCopy = Image.At(Path.Combine(Prep, "older"));
                live.CopyTo(before, current);
                previous.CopyTo(olderCopy, older);
                if (action == ActionKind.Install)
                    Extract(after);
                if (action == ActionKind.Rollback)
                    previous.CopyTo(after, older);
                string nextPrevious = "older";
                if (action == ActionKind.Uninstall)
                    nextPrevious = "";
                if (action == ActionKind.Rollback || (current.Version != null && current.Version != targetRegistration.Version && willInstall))
                    nextPrevious = "before";
                SafeFiles.WriteXml(Path.Combine(Prep, "journal.xml"), new XElement("transaction",
                    new XAttribute("previous", nextPrevious), oldRegistration.Save("before"), targetRegistration.Save("after")));
                if (SafeFiles.DirectoryExists(Pending))
                    throw new SetupProblem("存在待恢复的安装操作。");
                Directory.Move(SafeFiles.IoPath(Prep), SafeFiles.IoPath(Pending));
                try
                {
                    ApplyJournal(false, fault);
                    FinishJournal();
                }
                catch
                {
                    // The committed state is identified by the directory rename.
                    if (SafeFiles.DirectoryExists(Pending))
                        Recover();
                    throw;
                }
            }
            finally { CleanJournal(Prep); }
        }

        bool OwnRoot(bool create)
        {
            bool rootExists = SafeFiles.DirectoryExists(locations.Root);
            string marker = Path.Combine(Control, "owner");
            if (SafeFiles.FileExists(marker))
            {
                string ownerFile = SafeFiles.IoPath(marker);
                if (new FileInfo(ownerFile).Length > 256 || File.ReadAllText(ownerFile) != Owner)
                    throw new SetupProblem("安装目录的所有权记录无效。\n" + locations.Root);
                return true;
            }
            if (rootExists && Directory.EnumerateFileSystemEntries(SafeFiles.IoPath(locations.Root)).Any())
                throw new SetupProblem("目标目录已有其他文件。\n" + locations.Root);
            if (!create)
                return false;
            SafeFiles.MakeDirectory(Control);
            SafeFiles.WriteText(marker, Owner);
            return true;
        }

        void EnsureStopped()
        {
            EnsureImageStopped(locations.App);
            EnsureImageStopped(locations.Uninstaller);
            foreach (string name in RequiredPayload)
                EnsureFileUnlocked(live.File(name));
        }

        static void EnsureFileUnlocked(string path)
        {
            if (!SafeFiles.FileExists(path))
                return;
            try
            {
                using (File.Open(SafeFiles.IoPath(path), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                }
            }
            catch (IOException error)
            {
                int code = error.HResult & 0xffff;
                if (code == 32 || code == 33)
                    throw Running();
                throw;
            }
        }

        static IEnumerable<string> LiveFiles(bool managesGraphics)
        {
            // A standard installation leaves an unrelated graphics DLL alone.
            return managesGraphics ? Managed : Managed.Where(name => name != GraphicsName);
        }

        static void EnsureImageStopped(string expected)
        {
            if (!SafeFiles.FileExists(expected) || SafeFiles.Same(Bundle.Location, expected))
                return;
            foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(expected)))
            {
                using (process)
                {
                    string image;
                    try
                    {
                        image = process.MainModule.FileName;
                    }
                    catch (Win32Exception) { continue; }
                    catch (InvalidOperationException) { continue; }
                    if (SafeFiles.Same(image, expected))
                        throw Running();
                }
            }
        }

        static SetupProblem Running()
        {
            return new SetupProblem("RCEasyControl 的程序文件正在使用。请关闭应用和其他安装窗口后重试。", 3);
        }

        void Extract(Image image)
        {
            SafeFiles.MakeDirectory(image.Directory);
            var receipt = new Receipt(Version);
            foreach (string name in Payload)
            {
                using (Stream input = Bundle.GetManifestResourceStream("Payload." + name))
                {
                    if (input == null)
                    {
                        if (RequiredPayload.Contains(name))
                            throw new SetupProblem($"Setup is missing {name}.", $"安装包缺少 {name}。");
                        continue;
                    }
                    string path = image.File(name);
                    SafeFiles.Write(path, input.CopyTo);
                    receipt.Files.Add(name, SafeFiles.Hash(path));
                }
            }
            string uninstaller = image.File(UninstallName);
            File.Copy(Bundle.Location, SafeFiles.IoPath(uninstaller));
            receipt.Files.Add(UninstallName, SafeFiles.Hash(uninstaller));
            receipt.Save(image.Record);
        }

        void Recover()
        {
            try
            {
                ApplyJournal(true, null);
                FinishJournal();
            }
            catch (Exception error)
            {
                throw new SetupProblem("上次安装操作的快照仍保留。请关闭 RCEasyControl，检查安装目录和权限后重试。\n" +
                    error.Message, 1);
            }
        }

        void ApplyJournal(bool restore, string fault)
        {
            XElement journal = SafeFiles.ReadXml(Path.Combine(Pending, "journal.xml")).Root;
            if (journal == null || journal.Name != "transaction")
                throw new SetupProblem("安装事务记录无效。");
            string nextPrevious = (string)journal.Attribute("previous");
            if (nextPrevious != "" && nextPrevious != "before" && nextPrevious != "older")
                throw new SetupProblem("安装事务中的回滚记录无效。");
            Image before = Image.At(Path.Combine(Pending, "before"));
            Image after = Image.At(Path.Combine(Pending, "after"));
            Image older = Image.At(Path.Combine(Pending, "older"));
            Image next = nextPrevious == "before" ? before : nextPrevious == "older" ? older : Image.Empty();
            Receipt oldReceipt = before.Read();
            Receipt newReceipt = after.Read();
            Receipt oldPrevious = older.Read();
            Receipt newPrevious = next.Read();
            bool managesGraphics = oldReceipt.Files.ContainsKey(GraphicsName) || newReceipt.Files.ContainsKey(GraphicsName);
            IEnumerable<string> liveFiles = LiveFiles(managesGraphics);
            if (managesGraphics)
                EnsureFileUnlocked(live.File(GraphicsName));
            before.Check(oldReceipt);
            after.Check(newReceipt);
            older.Check(oldPrevious);
            live.CheckFiles(liveFiles, oldReceipt, newReceipt);
            previous.Check(oldPrevious, newPrevious);
            live.CheckRecord(oldReceipt, newReceipt);
            previous.CheckRecord(oldPrevious, newPrevious);

            Registration registration = Registration.Read(journal.Element(restore ? "before" : "after"));
            integration.Inspect(registration.Start, registration.Desktop, restore);
            WriteImage(live, restore ? before : after, liveFiles, oldReceipt, newReceipt);
            WriteImage(previous, restore ? older : next, Managed, oldPrevious, newPrevious);
            if (fault == "after-files")
                throw new SetupProblem("隔离测试：写入文件后模拟失败。", 1);
            integration.Apply(registration, restore, Pending);
            if (fault == "interrupt")
            {
                // Force process termination only when explicitly requested in isolation.
                Process.GetCurrentProcess().Kill();
                Thread.Sleep(Timeout.Infinite);
            }
        }

        void WriteImage(Image destination, Image source, IEnumerable<string> names, params Receipt[] owners)
        {
            foreach (string name in names)
            {
                string target = destination.File(name);
                string input = source.HasFile(name) ? source.File(name) : null;
                string targetHash = destination.CheckFile(name, owners);
                if (input == null)
                {
                    if (targetHash == null)
                        continue;
                    if (SafeFiles.Same(target, Bundle.Location))
                        RetireUninstaller(target);
                    else
                        SafeFiles.RemoveFile(target);
                }
                else if (SafeFiles.Hash(input) != targetHash)
                    SafeFiles.ReplaceFile(input, target, Pending);
            }
            if (source.HasRecord())
                SafeFiles.ReplaceFile(source.Record, destination.Record, Pending);
            else
                SafeFiles.RemoveFile(destination.Record);
        }

        void CleanRetired()
        {
            if (!SafeFiles.DirectoryExists(Control))
                return;
            foreach (string entry in Directory.EnumerateFiles(SafeFiles.IoPath(Control), "retired-*.sha256"))
            {
                string record = Path.Combine(Control, Path.GetFileName(entry));
                string basename = Path.GetFileNameWithoutExtension(record);
                if (!Regex.IsMatch(basename, @"\Aretired-(?:[a-f0-9]{12}|[a-f0-9]{32})\z") || !SafeFiles.FileExists(record))
                    continue;
                string image = Path.Combine(Control, basename + ".exe");
                try
                {
                    string hash = SafeFiles.Hash(image);
                    if (hash != null)
                    {
                        string recordFile = SafeFiles.IoPath(record);
                        if (new FileInfo(recordFile).Length != 64 || File.ReadAllText(recordFile) != hash)
                            throw new SetupProblem("卸载暂存文件不属于 RCEasyControl。\n" + image);
                        SafeFiles.RemoveFile(image);
                    }
                    SafeFiles.RemoveFile(record);
                }
                catch (FileNotFoundException) { /* The earlier cleanup worker removed it. */ }
                catch (UnauthorizedAccessException)
                {
                    // An earlier process can still have the retired image mapped.
                }
            }
        }

        void RetireUninstaller(string target)
        {
            // Keep the cleanup worker's absolute paths within MAX_PATH even at the executable limit.
            string basename = "retired-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string image = basename + ".exe";
            string record = basename + ".sha256";
            SafeFiles.WriteText(Path.Combine(Control, record), SafeFiles.Hash(target));
            SafeFiles.Move(target, Path.Combine(Control, image), false);
            // Windows keeps the running image mapped after the rename. The hidden worker
            // retries briefly using only these generated relative filenames.
            SafeFiles.DirectoryExists(Control);
            string command = "/d /q /v:off /c \"for /l %n in (1,1,5) do @(del /q " + image + " >nul 2>nul & " +
                "if exist " + image + " (\"%RCEASYCONTROL_DELAY%\" -n 2 127.0.0.1 >nul 2>nul) else " +
                "(del /q " + record + " >nul 2>nul & exit /b 0))\"";
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), command)
            {
                WorkingDirectory = Control,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.EnvironmentVariables["RCEASYCONTROL_DELAY"] = Path.Combine(Environment.SystemDirectory, "PING.EXE");
            using (Process worker = Process.Start(start))
            {
            }
        }

        void FinishJournal()
        {
            Directory.Move(SafeFiles.IoPath(Pending), SafeFiles.IoPath(Done));
            try
            {
                CleanJournal(Done);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SetupProblem) { }
        }

        static void CleanJournal(string directory)
        {
            if (!SafeFiles.DirectoryExists(directory))
                return;
            var files = new[] { "journal.xml", "write.tmp", "registration.xml" };
            CheckContents(directory, ImageNames.Concat(files));
            foreach (string name in ImageNames)
            {
                string image = Path.Combine(directory, name);
                if (!SafeFiles.DirectoryExists(image))
                    continue;
                CheckContents(image, Managed.Concat(new[] { Manifest }));
                foreach (string file in Managed.Concat(new[] { Manifest }))
                    SafeFiles.RemoveFile(Path.Combine(image, file));
                Directory.Delete(SafeFiles.IoPath(image));
            }
            foreach (string name in files)
                SafeFiles.RemoveFile(Path.Combine(directory, name));
            Directory.Delete(SafeFiles.IoPath(directory));
        }

        static void CheckContents(string directory, IEnumerable<string> allowed)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(SafeFiles.IoPath(directory)))
            {
                string name = Path.GetFileName(entry);
                if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
                    throw new SetupProblem("安装状态目录包含未知文件。\n" + Path.Combine(directory, name));
            }
        }

        sealed class Image
        {
            internal readonly string Directory, Record;
            internal Image(string directory, string record)
            {
                Directory = directory;
                Record = record;
            }
            internal static Image At(string directory)
            {
                return new Image(directory, Path.Combine(directory, Manifest));
            }
            internal static Image Empty()
            {
                return new Image(null, null);
            }
            internal string File(string name)
            {
                return Path.Combine(Directory, name);
            }
            internal bool HasRecord()
            {
                return Record != null && SafeFiles.FileExists(Record);
            }
            internal bool HasFile(string name)
            {
                return Directory != null && SafeFiles.FileExists(File(name));
            }
            internal Receipt Read()
            {
                return HasRecord() ? Receipt.Read(Record) : new Receipt(null);
            }

            internal string CompleteVersion()
            {
                Receipt receipt = Read();
                Check(receipt);
                return receipt.Files.Keys.All(HasFile) ? receipt.Version : null;
            }

            internal void Check(params Receipt[] receipts)
            {
                if (Directory == null)
                    return;
                if (Path.GetFileName(Record) == Manifest && SafeFiles.DirectoryExists(Directory))
                    CheckContents(Directory, Managed.Concat(new[] { Manifest }));
                CheckFiles(Managed, receipts);
            }

            internal void CheckFiles(IEnumerable<string> names, params Receipt[] receipts)
            {
                foreach (string name in names)
                    CheckFile(name, receipts);
            }

            internal string CheckFile(string name, Receipt[] receipts)
            {
                string path = File(name);
                if (receipts.Any(receipt => receipt.Files.ContainsKey(name)))
                {
                    string hash = SafeFiles.Hash(path);
                    if (hash == null || receipts.Any(receipt => receipt.Matches(name, hash)))
                        return hash;
                }
                else if (!SafeFiles.FileExists(path))
                    return null;
                throw new SetupProblem("文件已被替换或同名文件已被占用。\n" + path);
            }

            internal void CheckRecord(Receipt first, Receipt second)
            {
                if (!HasRecord())
                    return;
                Receipt actual = Read();
                if (actual.Identity != first.Identity && actual.Identity != second.Identity)
                    throw new SetupProblem("安装记录已被替换。\n" + Record);
            }

            internal void CopyTo(Image destination, Receipt receipt)
            {
                if (receipt.Version == null)
                    return;
                SafeFiles.MakeDirectory(destination.Directory);
                foreach (string name in receipt.Files.Keys)
                    if (HasFile(name))
                        System.IO.File.Copy(SafeFiles.IoPath(File(name)), SafeFiles.IoPath(destination.File(name)));
                receipt.Save(destination.Record);
            }
        }

        sealed class Receipt
        {
            internal readonly string Version;
            internal readonly Dictionary<string, string> Files = new Dictionary<string, string>(StringComparer.Ordinal);
            internal Receipt(string version)
            {
                Version = version;
            }
            internal string Identity
            {
                get
                {
                    return Version + "|" + String.Join("|", Managed.Select(name => Files.ContainsKey(name) ? Files[name] : ""));
                }
            }
            internal bool Matches(string name, string hash)
            {
                string expected;
                return Files.TryGetValue(name, out expected) && expected == hash;
            }

            internal void Save(string path)
            {
                SafeFiles.WriteXml(path, new XElement("image", new XAttribute("product", Owner), new XAttribute("version", Version),
                    Managed.Where(Files.ContainsKey).Select(name =>
                        new XElement("file", new XAttribute("name", name), new XAttribute("sha256", Files[name])))));
            }

            internal static Receipt Read(string path)
            {
                XElement root = SafeFiles.ReadXml(path).Root;
                if (root == null || root.Name != "image" || (string)root.Attribute("product") != Owner)
                    throw new SetupProblem("安装文件清单无效。\n" + path);
                var receipt = new Receipt(ValidateVersion((string)root.Attribute("version")));
                foreach (XElement file in root.Elements())
                {
                    string name = (string)file.Attribute("name");
                    string hash = (string)file.Attribute("sha256");
                    if (file.Name != "file" || !Managed.Contains(name) || hash == null ||
                        !Regex.IsMatch(hash, @"\A[A-F0-9]{64}\z") || receipt.Files.ContainsKey(name))
                        throw new SetupProblem("安装文件清单包含无效条目。\n" + path);
                    receipt.Files.Add(name, hash);
                }
                if (!RequiredPayload.All(receipt.Files.ContainsKey) || !receipt.Files.ContainsKey(UninstallName))
                    throw new SetupProblem("安装文件清单不完整。\n" + path);
                return receipt;
            }
        }
    }
}
