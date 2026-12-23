using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Setup
{
    sealed class Locations
    {
        internal readonly string Root, Control, Start, Desktop, PinnedFolder, TestRoot, TestHive;
        internal string App
        {
            get
            {
                return Path.Combine(Root, Installer.AppName);
            }
        }
        internal string Uninstaller
        {
            get
            {
                return Path.Combine(Root, Installer.UninstallName);
            }
        }
        internal string UninstallCommand
        {
            get
            {
                return Program.Quote(Uninstaller) + " --uninstall" + (TestRoot == null ? "" : " --test-root " + Program.Quote(TestRoot));
            }
        }

        internal Locations(string testRoot)
        {
            string local = SafeFiles.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            string production = Path.Combine(local, "Programs", Installer.Product);
            if (testRoot == null)
            {
                Root = production;
                Start = Path.Combine(SafeFiles.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.Programs,
                    Environment.SpecialFolderOption.DoNotVerify)),
                    Installer.Product + ".lnk");
                Desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory,
                    Environment.SpecialFolderOption.DoNotVerify),
                    Installer.Product + ".lnk");
                PinnedFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");
            }
            else
            {
                TestRoot = SafeFiles.LocalPath(testRoot);
                if (SafeFiles.Contains(TestRoot, production) || SafeFiles.Contains(production, TestRoot))
                    throw new SetupProblem("请选择一个已存在的专用测试目录。");
                string isolated = Path.Combine(TestRoot, "RCEasyControl-Isolated");
                Root = Path.Combine(isolated, "LocalAppData", "Programs", Installer.Product);
                Start = Path.Combine(isolated, "StartMenu", "Programs", Installer.Product + ".lnk");
                Desktop = Path.Combine(isolated, "Desktop", Installer.Product + ".lnk");
                PinnedFolder = Path.Combine(isolated, "TaskBar");
                TestHive = Path.Combine(isolated, "Uninstall.xml");
            }
            SafeFiles.CheckUninstallerPath(Uninstaller);
            if (TestRoot != null && !SafeFiles.DirectoryExists(TestRoot))
                throw new SetupProblem("请选择一个已存在的专用测试目录。");
            Control = Path.Combine(Root, ".setup");
        }
    }

    sealed class Registration
    {
        internal readonly bool Start, Desktop;
        internal readonly string Version;

        internal Registration(bool start, bool desktop, string version)
        {
            Start = start;
            Desktop = desktop;
            Version = version;
        }

        internal XElement Save(string name)
        {
            return new XElement(name, new XAttribute("start", Start), new XAttribute("desktop", Desktop),
                new XAttribute("version", Version ?? ""));
        }

        internal static Registration Read(XElement element)
        {
            if (element == null || element.HasElements)
                throw new SetupProblem("安装集成记录无效。");
            string version = (string)element.Attribute("version");
            return new Registration((bool)element.Attribute("start"), (bool)element.Attribute("desktop"),
                String.IsNullOrEmpty(version) ? null : Installer.ValidateVersion(version));
        }
    }

    sealed class Integration
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RCEasyControl";
        const string OwnerValue = "RCEasyControlSetupOwner";
        const int Absent = 0, Owned = 1, Foreign = 2;
        readonly Locations locations;
        const uint ShellItemUpdated = 0x2000, ShellPath = 5;
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern void SHChangeNotify(uint eventId, uint flags, string path, IntPtr unused);

        string IconPath
        {
            get
            {
                string brand = Path.Combine(locations.Root, Installer.BrandIconName);
                return SafeFiles.FileExists(brand) ? brand : locations.App;
            }
        }
        string Owner
        {
            get
            {
                return Installer.Owner + "|" + locations.Root;
            }
        }
        string Description
        {
            get
            {
                return "RCEasyControl · " + Installer.Owner;
            }
        }

        internal Integration(Locations locations)
        {
            this.locations = locations;
        }

        internal bool HasDesktopShortcut()
        {
            return InspectLink(locations.Desktop, false) == Owned;
        }

        internal Registration Inspect(bool needStart, bool needDesktop, bool recovering = false)
        {
            int start = InspectLink(locations.Start, needStart);
            int desktop = InspectLink(locations.Desktop, needDesktop);
            return new Registration(start == Owned, desktop == Owned, ReadRegistration(recovering));
        }

        int InspectLink(string path, bool required)
        {
            // A disabled desktop shortcut never needs to follow a redirected directory.
            if (!required)
            {
                try
                {
                    return InspectLink(path, true);
                }
                catch (SetupProblem) { return Foreign; }
                catch (IOException) { return Foreign; }
                catch (UnauthorizedAccessException) { return Foreign; }
                catch (COMException) { return Foreign; }
            }
            path = SafeFiles.LocalPath(path);
            SafeFiles.CheckShellPath(path);
            if (!SafeFiles.FileExists(path))
                return Absent;
            bool matches;
            try
            {
                matches = WithLink(path, link =>
                    SafeFiles.Same((string)link.TargetPath, locations.App) &&
                    (string)link.Arguments == "" && (string)link.Description == Description);
            }
            catch (COMException) { matches = false; }
            if (!matches)
                throw new SetupProblem("同名快捷方式已被占用。\n" + path);
            return Owned;
        }

        static T WithLink<T>(string path, Func<dynamic, T> action)
        {
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            object shortcut = null;
            try
            {
                shortcut = ((dynamic)shell).CreateShortcut(path);
                return action(shortcut);
            }
            finally
            {
                if (shortcut != null)
                    Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
            }
        }

        void SetLink(string path, bool create)
        {
            int existing = InspectLink(path, create);
            if (!create)
            {
                if (existing == Owned)
                    SafeFiles.RemoveFile(SafeFiles.LocalPath(path));
                return;
            }
            WriteLink(path, existing == Owned, IconPath);
        }

        void WriteLink(string path, bool replace, string icon)
        {
            path = SafeFiles.LocalPath(path);
            string iconLocation = icon + ",0";
            if (replace && WithLink(path, link => SafeFiles.Same((string)link.IconLocation, iconLocation)))
            {
                SHChangeNotify(ShellItemUpdated, ShellPath, path, IntPtr.Zero);
                return;
            }
            string parent = Path.GetDirectoryName(path);
            SafeFiles.MakeDirectory(parent);
            // Keep the staging path as short as the final .lnk on the same volume.
            string temporary = Path.Combine(parent, "~" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".lnk");
            try
            {
                if (SafeFiles.FileExists(temporary))
                    throw new SetupProblem("快捷方式暂存路径已被占用。");
                if (replace)
                    File.Copy(SafeFiles.IoPath(path), SafeFiles.IoPath(temporary));
                WithLink(temporary, link =>
                {
                    if (!replace)
                    {
                        link.TargetPath = locations.App;
                        link.WorkingDirectory = locations.Root;
                        link.Description = Description;
                    }
                    link.IconLocation = iconLocation;
                    link.Save();
                    return true;
                });
                SafeFiles.Move(temporary, path, replace);
                SHChangeNotify(ShellItemUpdated, ShellPath, path, IntPtr.Zero);
            }
            finally { SafeFiles.RemoveFile(temporary); }
        }

        static bool ShellUnavailable(Exception error) => error is SetupProblem || error is IOException ||
            error is UnauthorizedAccessException || error is COMException || error is Win32Exception;

        void RefreshPinnedIcons()
        {
            try
            {
                string folder = SafeFiles.LocalPath(locations.PinnedFolder);
                if (!SafeFiles.DirectoryExists(folder)) return;
                string icon = IconPath;
                foreach (string entry in Directory.EnumerateFiles(SafeFiles.IoPath(folder), "*.lnk"))
                {
                    string path = Path.Combine(folder, Path.GetFileName(entry));
                    try
                    {
                        SafeFiles.CheckShellPath(path);
                        if (SafeFiles.FileExists(path) && WithLink(path, link =>
                            SafeFiles.Same((string)link.TargetPath, locations.App) && (string)link.Arguments == ""))
                            WriteLink(path, true, icon);
                    }
                    catch (Exception error) when (ShellUnavailable(error)) { /* A pin can disappear while Explorer is refreshing it. */ }
                }
            }
            catch (Exception error) when (ShellUnavailable(error)) { /* Pins are optional shell state. */ }
        }

        Dictionary<string, string> Values(string version)
        {
            return new Dictionary<string, string>
            {
                { OwnerValue, Owner },
                { "DisplayName", Installer.Product },
                { "DisplayVersion", version },
                { "DisplayIcon", Program.Quote(IconPath) + ",0" },
                { "InstallLocation", locations.Root },
                { "UninstallString", locations.UninstallCommand },
                { "QuietUninstallString", locations.UninstallCommand + " --quiet" }
            };
        }

        static RegistryKey OpenHive()
        {
            return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        }

        void CheckKey(RegistryKey entry, bool recovering)
        {
            if (entry.GetSubKeyNames().Length != 0 ||
                entry.GetValueNames().Any(name => !Values("").ContainsKey(name) && name != "NoModify" && name != "NoRepair"))
                throw new SetupProblem("当前用户的卸载项包含未知内容。");
            if (recovering && entry.ValueCount == 0)
                return;
            if (!SafeFiles.Same(entry.GetValue(OwnerValue) as string, Owner))
                throw new SetupProblem("当前用户的同名卸载项已被占用。");
        }

        string ReadRegistration(bool recovering)
        {
            if (locations.TestHive != null)
            {
                if (!SafeFiles.FileExists(locations.TestHive))
                    return null;
                XElement values = SafeFiles.ReadXml(locations.TestHive).Root;
                if (values == null || values.Name != "RCEasyControl" ||
                    !SafeFiles.Same((string)values.Element(OwnerValue), Owner))
                    throw new SetupProblem("隔离卸载项已被占用。");
                return Installer.ValidateVersion((string)values.Element("DisplayVersion"));
            }
            using (RegistryKey hive = OpenHive())
            using (RegistryKey entry = hive.OpenSubKey(Key))
            {
                if (entry == null)
                    return null;
                CheckKey(entry, recovering);
                string version = entry.GetValue("DisplayVersion") as string;
                return recovering && version == null ? null : Installer.ValidateVersion(version);
            }
        }

        internal void Apply(Registration registration, bool recovering, string work)
        {
            SetLink(locations.Start, registration.Start);
            SetLink(locations.Desktop, registration.Desktop);
            if (registration.Version != null)
            {
                SHChangeNotify(ShellItemUpdated, ShellPath, locations.App, IntPtr.Zero);
                RefreshPinnedIcons();
            }
            if (locations.TestHive != null)
            {
                ReadRegistration(recovering);
                if (registration.Version == null)
                {
                    SafeFiles.RemoveFile(locations.TestHive);
                    return;
                }
                string state = Path.Combine(work, "registration.xml");
                SafeFiles.RemoveFile(state);
                SafeFiles.WriteXml(state, new XElement("RCEasyControl",
                    Values(registration.Version).Select(pair => new XElement(pair.Key, pair.Value)),
                    new XElement("NoModify", 1), new XElement("NoRepair", 1)));
                SafeFiles.ReplaceFile(state, locations.TestHive);
                return;
            }

            using (RegistryKey hive = OpenHive())
            {
                using (RegistryKey present = hive.OpenSubKey(Key))
                    if (present != null)
                        CheckKey(present, recovering);
                if (registration.Version == null)
                {
                    hive.DeleteSubKey(Key, false);
                    return;
                }
                using (RegistryKey entry = hive.CreateSubKey(Key))
                {
                    entry.SetValue(OwnerValue, Owner, RegistryValueKind.String);
                    foreach (var pair in Values(registration.Version))
                        if (pair.Key != OwnerValue)
                            entry.SetValue(pair.Key, pair.Value, RegistryValueKind.String);
                    entry.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    entry.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    entry.Flush();
                }
            }
        }
    }
}
