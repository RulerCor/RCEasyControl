using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class CodexLink
{
    internal enum Status
    {
        MissingCli, Missing, Connected, Disabled, Conflict, Busy, Unknown
    }

    internal sealed class Result
    {
        internal readonly Status State;
        internal readonly string Path;
        internal readonly bool Changed;

        private Result(Status state, string path, bool changed)
        {
            State = state;
            Path = path ?? string.Empty;
            Changed = changed;
        }

        // UI fixtures have no confirmation snapshot and cannot authorize a write.
        internal static Result Preview(Status state, string path, bool changed = false) =>
            new Result(state, path, changed);
    }

    private const string MutexName = @"Local\RCEasyControl.ConnectCodex";
    private const string HomeVariable = "CODEX_HOME";
    private const string MissingMessage = "Error: No MCP server named 'rceasycontrol' found.";
    private const int CommandTimeoutMs = 8000;
    private const int OutputLimit = 64 * 1024;
    private const int ErrorLimit = 16 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly ConditionalWeakTable<Result, Snapshot> Confirmations =
        new ConditionalWeakTable<Result, Snapshot>();

    private sealed class Snapshot
    {
        internal Status State;
        internal string Fingerprint;
        internal string AppPath;
        internal string CodexHome;
        internal string UserProfile;
        internal string Home;
    }

    internal static Task<Result> CheckAsync(CancellationToken ct) =>
        Task.Run(() => Run(null, false, false, ct), ct);

    internal static Task<Result> ChangeAsync(Result expected, bool connect, CancellationToken ct) =>
        Task.Run(() => Run(expected, true, connect, ct), ct);

    private static Result Run(Result expected, bool change, bool connect, CancellationToken ct)
    {
        string cli = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            Snapshot confirmed = null;
            if (change && (expected == null || !Confirmations.TryGetValue(expected, out confirmed)))
                return Result.Preview(Status.Unknown, null);

            cli = FindCli();
            ct.ThrowIfCancellationRequested();
            if (cli == null)
                return Result.Preview(Status.MissingCli, null);

            string app = Assembly.GetEntryAssembly()?.Location;
            if (!IsDriveAbsolute(app) || app.IndexOf('"') >= 0 || !string.Equals(Path.GetFileName(app), "RCEasyControl.exe",
                    StringComparison.OrdinalIgnoreCase))
                return Result.Preview(Status.Unknown, cli);

            var start = new ProcessStartInfo(cli)
            {
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // Keep all three CLI calls in this operation in the same environment.
            var environment = start.EnvironmentVariables;
            string home = environment[HomeVariable];
            if (string.IsNullOrEmpty(home))
                environment.Remove(HomeVariable);
            else
                environment[HomeVariable] = home = Path.GetFullPath(home);
            string profile = environment["USERPROFILE"];
            string defaultHome = environment["HOME"];

            using (var mutex = new Mutex(false, MutexName))
            {
                try
                {
                    if (!mutex.WaitOne(0))
                        return Result.Preview(Status.Busy, cli);
                }
                catch (AbandonedMutexException) { /* The lock is ours. Read the registration again. */ }

                // A Windows mutex is thread-owned. Keep the entire check/write/check on this worker.
                try
                {
                    Snapshot current = ReadRegistration(start, app, ct);
                    if (!change)
                    {
                        var result = Result.Preview(current.State, cli);
                        if (current.State == Status.Missing || IsMatch(current.State))
                        {
                            current.AppPath = app;
                            current.CodexHome = home;
                            current.UserProfile = profile;
                            current.Home = defaultHome;
                            Confirmations.Add(result, current);
                        }
                        return result;
                    }

                    // Consume the check after taking the lock. A pending confirmation can be used once.
                    if (!Confirmations.Remove(expected) || expected.Path != cli || confirmed.AppPath != app ||
                        confirmed.CodexHome != home || confirmed.UserProfile != profile || confirmed.Home != defaultHome ||
                        confirmed.State != current.State || confirmed.Fingerprint != current.Fingerprint)
                        return Result.Preview(current.State, cli);

                    if (connect ? current.State != Status.Missing : !IsMatch(current.State))
                        return Result.Preview(current.State, cli);
                    if (connect && !File.Exists(app))
                        return Result.Preview(Status.Unknown, cli);

                    // The absolute assembly path ends in .exe and cannot contain a literal quote.
                    string arguments = connect ? "mcp add rceasycontrol -- \"" + app + "\" --mcp" :
                        "mcp remove rceasycontrol";
                    Invocation write = Invoke(start, arguments, ct);
                    Snapshot after = ReadRegistration(start, app, ct);
                    Status desired = connect ? Status.Connected : Status.Missing;
                    return write != null && write.ExitCode == 0 && after.State == desired
                        ? Result.Preview(after.State, cli, true)
                        : Result.Preview(Status.Unknown, cli);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
        catch (Exception error) when (error is IOException || error is Win32Exception ||
            error is UnauthorizedAccessException || error is InvalidOperationException ||
            error is ArgumentException || error is SecurityException || error is NotSupportedException)
        {
            ct.ThrowIfCancellationRequested();
            return Result.Preview(Status.Unknown, cli);
        }
    }

    private static bool IsMatch(Status state) => state == Status.Connected || state == Status.Disabled;

    private static Snapshot ReadRegistration(ProcessStartInfo start, string app, CancellationToken ct)
    {
        Invocation result = Invoke(start, "mcp get --json rceasycontrol", ct);
        var snapshot = new Snapshot { State = Status.Unknown };
        if (result == null)
            return snapshot;

        string output = Utf8.GetString(result.Output).Trim();
        string error = Utf8.GetString(result.Error).Trim();
        if (result.ExitCode == 1 && output.Length == 0 && error == MissingMessage)
            snapshot.State = Status.Missing;
        if (result.ExitCode != 0 || output.Length == 0 || error.Length != 0)
            return snapshot;

        var parser = new JavaScriptSerializer { MaxJsonLength = OutputLimit, RecursionLimit = 16 };
        var entry = parser.DeserializeObject(output) as Dictionary<string, object>;
        if ((Get(entry, "name") as string) != "rceasycontrol" || !(Get(entry, "enabled") is bool enabled))
            return snapshot;

        var transport = Get(entry, "transport") as Dictionary<string, object>;
        var args = Get(transport, "args") as IList;
        object envVars = Get(transport, "env_vars");
        if ((Get(transport, "type") as string) != "stdio" || (Get(transport, "command") as string) != app ||
            args == null || args.Count != 1 || (args[0] as string) != "--mcp" ||
            Get(transport, "env") != null || Get(transport, "cwd") != null ||
            (envVars != null && (!(envVars is IList names) || names.Count != 0)))
        {
            snapshot.State = Status.Conflict;
            return snapshot;
        }

        snapshot.State = enabled ? Status.Connected : Status.Disabled;
        // Detect changes even when the launcher still matches, without retaining the configuration.
        using (var hash = SHA256.Create())
            snapshot.Fingerprint = Convert.ToBase64String(hash.ComputeHash(result.Output));
        return snapshot;
    }

    private static object Get(Dictionary<string, object> entry, string key) =>
        entry != null && entry.TryGetValue(key, out object value) ? value : null;

    private sealed class Invocation
    {
        internal int ExitCode;
        internal byte[] Output;
        internal byte[] Error;
    }

    private static Invocation Invoke(ProcessStartInfo start, string arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        start.Arguments = arguments;

        var clock = Stopwatch.StartNew();
        using (var process = new Process { StartInfo = start })
        {
            ct.ThrowIfCancellationRequested();
            if (!process.Start())
                return null;
            using (Stream stdoutStream = process.StandardOutput.BaseStream)
            using (Stream stderrStream = process.StandardError.BaseStream)
            {
                try
                {
                    process.StandardInput.Close();
                    Task<byte[]> stdout = ReadBoundedAsync(stdoutStream, OutputLimit);
                    Task<byte[]> stderr = ReadBoundedAsync(stderrStream, ErrorLimit);
                    int first = Task.WaitAny(new Task[] { stdout, stderr }, Remaining(clock), ct);
                    if (first < 0 || (first == 0 ? stdout : stderr).GetAwaiter().GetResult() == null)
                        return null;
                    Task<byte[]> second = first == 0 ? stderr : stdout;
                    if (Task.WaitAny(new Task[] { second }, Remaining(clock), ct) < 0 ||
                        second.GetAwaiter().GetResult() == null)
                        return null;

                    while (!process.WaitForExit(Math.Min(50, Remaining(clock))))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Remaining(clock) == 0)
                            return null;
                    }
                    ct.ThrowIfCancellationRequested();
                    return new Invocation { ExitCode = process.ExitCode, Output = stdout.Result, Error = stderr.Result };
                }
                finally
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill();
                            process.WaitForExit(1000);
                        }
                    }
                    catch (InvalidOperationException) { /* It exited between HasExited and Kill. */ }
                }
            }
        }
    }

    private static int Remaining(Stopwatch clock) => (int)Math.Max(0, CommandTimeoutMs - clock.ElapsedMilliseconds);

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit)
    {
        try
        {
            using (var bytes = new MemoryStream())
            {
                var buffer = new byte[4096];
                while (true)
                {
                    int count = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (count == 0)
                        return bytes.ToArray();
                    if (bytes.Length + count > limit)
                        return null;
                    bytes.Write(buffer, 0, count);
                }
            }
        }
        catch (IOException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    private static string FindCli()
    {
        string cwd = NormalizeDirectory(Environment.CurrentDirectory);
        string local = NormalizeDirectory(Environment.GetEnvironmentVariable("LOCALAPPDATA"));
        string aliases = local == null ? null : Path.Combine(local, @"Microsoft\WindowsApps");
        var candidates = new List<string>();
        foreach (string part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string directory = NormalizeDirectory(part.Trim().Trim('"'));
            if (directory == null || string.Equals(directory, cwd, StringComparison.OrdinalIgnoreCase) ||
                (aliases != null && (string.Equals(directory, aliases, StringComparison.OrdinalIgnoreCase) ||
                 directory.StartsWith(aliases + "\\", StringComparison.OrdinalIgnoreCase))))
                continue;

            string exe = Path.Combine(directory, "codex.exe");
            if (File.Exists(exe))
                return exe;
            if (File.Exists(Path.Combine(directory, "codex.cmd")))
                candidates.Add(directory);
        }

        foreach (string directory in candidates)
        {
            foreach (string npm in new[] { @"@openai\codex\node_modules\@openai\codex-win32-x64",
                @"@openai\codex-win32-x64", @"@openai\codex" })
            {
                string vendor = Path.Combine(directory, "node_modules", npm, @"vendor\x86_64-pc-windows-msvc");
                string exe = Path.Combine(vendor, @"bin\codex.exe");
                if (File.Exists(exe))
                    return exe;
                exe = Path.Combine(vendor, @"codex\codex.exe");
                if (File.Exists(exe))
                    return exe;
            }
        }

        if (local != null)
        {
            foreach (string relative in new[] { @"OpenAI\Codex\bin\codex.exe", @"Programs\Codex\resources\codex.exe" })
            {
                string exe = Path.Combine(local, relative);
                if (File.Exists(exe))
                    return exe;
            }
        }
        string user = NormalizeDirectory(Environment.GetEnvironmentVariable("USERPROFILE"));
        if (user != null)
        {
            string exe = Path.Combine(user, @".local\bin\codex.exe");
            if (File.Exists(exe))
                return exe;
        }
        return FindDesktopCli();
    }

    private static bool IsDriveAbsolute(string path) => path != null && path.Length >= 3 &&
        ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) &&
        path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private static string NormalizeDirectory(string path)
    {
        if (!IsDriveAbsolute(path))
            return null;
        try
        {
            string full = Path.GetFullPath(path);
            return full.Length == 3 ? full : full.TrimEnd('\\', '/');
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }

    private const string PackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
    private const int InsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count,
        [Out] IntPtr[] names, ref uint length, IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string fullName, ref uint length, StringBuilder path);

    private static string FindDesktopCli()
    {
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(PackageFamily, ref count, null, ref length, IntPtr.Zero) != InsufficientBuffer ||
            count == 0 || count > 256 || length == 0 || length > 32768)
            return null;

        var names = new IntPtr[count];
        IntPtr buffer = Marshal.AllocHGlobal((int)length * sizeof(char));
        try
        {
            if (GetPackagesByPackageFamily(PackageFamily, ref count, names, ref length, buffer) != 0)
                return null;
            Version newest = new Version();
            string choice = null;
            for (int i = 0; i < count; i++)
            {
                string fullName = Marshal.PtrToStringUni(names[i]);
                if (fullName == null)
                    continue;
                string[] fields = fullName.Split('_');
                if (fields.Length != 5 || fields[2] != "x64" || fields[3].Length != 0 ||
                    !Version.TryParse(fields[1], out Version version) || version < newest)
                    continue;

                uint pathLength = 0;
                if (GetPackagePathByFullName(fullName, ref pathLength, null) != InsufficientBuffer ||
                    pathLength == 0 || pathLength > 32768)
                    continue;
                var location = new StringBuilder((int)pathLength);
                if (GetPackagePathByFullName(fullName, ref pathLength, location) != 0)
                    continue;
                string directory = NormalizeDirectory(location.ToString());
                if (directory == null)
                    continue;
                string exe = Path.Combine(directory, @"app\resources\codex.exe");
                if (!File.Exists(exe))
                    continue;
                newest = version;
                choice = exe;
            }
            return choice;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
