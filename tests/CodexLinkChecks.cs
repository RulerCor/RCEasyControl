using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Status = CodexLink.Status;

internal static class CodexLinkChecks
{
    private const string RootPrefix = "native-codex-";
    private const string Worker = "--isolated-worker";
    private const string InstallName = "Apps & (窗伴) %CD% !";
    private const string MutexName = @"Local\RCEasyControl.ConnectCodex";
    private const string ModeVariable = "RCE_CODEXLINK_TEST_MODE";
    private const string Other = "[mcp_servers.qa_sibling]\ncommand = 'fixture-sibling.exe'\nargs = ['--retained']\n";
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly string Self = Assembly.GetEntryAssembly().Location;

    private sealed class CheckFailure : Exception
    {
        internal CheckFailure(string message) : base(message) { }
    }

    internal static int Main(string[] args)
    {
        try
        {
            if (Path.GetFileName(Self) == "codex.exe")
                return RunFakeCli();
            if (args.Length == 1 && args[0] == Worker)
                return RunChecks(IsolatedRoot());
            if (args.Length != 0 && (args.Length != 2 || args[0] != "--codex-exe"))
                throw new CheckFailure("Usage: CodexLinkChecks.exe [--codex-exe <absolute installed codex.exe>]");
            return StartWorker(args.Length == 0 ? null : args[1]);
        }
        catch (CheckFailure error) { Console.Error.WriteLine("FAIL " + error.Message); }
        catch (Exception error) { Console.Error.WriteLine("FAIL test infrastructure (" + error.GetType().Name + ")"); }
        return 1;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new CheckFailure(message);
    }

    private static int StartWorker(string cli)
    {
        if (cli != null)
        {
            Require(cli.Length > 3 && cli[1] == ':' && cli[2] == '\\' &&
                string.Equals(Path.GetFileName(cli), "codex.exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(cli), "--codex-exe requires an absolute installed codex.exe path");
            cli = Path.GetFullPath(cli);
        }

        string root = Path.Combine(Path.GetDirectoryName(Self), RootPrefix + Guid.NewGuid().ToString("N"));
        string install = Path.Combine(root, InstallName);
        string home = Path.Combine(root, "codex-home");
        string profile = Path.Combine(root, "profile");
        string data = Path.Combine(root, "appdata");
        string temp = Path.Combine(root, "temp");
        foreach (string directory in new[] { install, home, profile, data, temp })
            Directory.CreateDirectory(directory);

        string exe = Path.Combine(install, "RCEasyControl.exe");
        File.Copy(Self, exe);
        // A cwd-only, intentionally wrong codex.exe must never be selected.
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(install, "codex.exe"));

        var start = new ProcessStartInfo(exe, Worker)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = install
        };
        start.EnvironmentVariables.Clear();
        foreach (string name in new[] { "SystemRoot", "SystemDrive", "WINDIR", "ProgramFiles", "ProgramFiles(x86)" })
        {
            string value = Environment.GetEnvironmentVariable(name);
            if (value != null)
                start.EnvironmentVariables[name] = value;
        }
        start.EnvironmentVariables["CODEX_HOME"] = home;
        start.EnvironmentVariables["USERPROFILE"] = profile;
        start.EnvironmentVariables["HOME"] = profile;
        start.EnvironmentVariables["APPDATA"] = data;
        start.EnvironmentVariables["LOCALAPPDATA"] = data;
        start.EnvironmentVariables["PROGRAMDATA"] = data;
        start.EnvironmentVariables["TEMP"] = temp;
        start.EnvironmentVariables["TMP"] = temp;
        start.EnvironmentVariables["NO_COLOR"] = "1";
        string path = cli != null ? Path.GetDirectoryName(cli) : Environment.GetEnvironmentVariable("PATH");
        start.EnvironmentVariables["PATH"] = ".;" + install + ";" + path + ";" + Environment.SystemDirectory;
        if (cli != null)
            start.EnvironmentVariables["RCE_CODEXLINK_TEST_CLI"] = cli;

        using (Process child = Process.Start(start))
        {
            // These are the worker's own fixed test messages. CLI output never reaches these streams.
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            if (child.WaitForExit(90000))
            {
                Console.Write(output.GetAwaiter().GetResult());
                Console.Error.Write(errors.GetAwaiter().GetResult());
                return child.ExitCode;
            }
            try
            {
                child.Kill();
            }
            catch (InvalidOperationException) { }
            throw new CheckFailure("isolated worker timed out");
        }
    }

    private static string IsolatedRoot()
    {
        string directory = Path.GetDirectoryName(Self);
        string root = Path.GetDirectoryName(directory);
        string name = Path.GetFileName(root);
        Require(name.StartsWith(RootPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.Substring(RootPrefix.Length), "N", out _) &&
            Environment.GetEnvironmentVariable("CODEX_HOME") == Path.Combine(root, "codex-home") &&
            Environment.GetEnvironmentVariable("USERPROFILE") == Path.Combine(root, "profile") &&
            Environment.GetEnvironmentVariable("TEMP") == Path.Combine(root, "temp"),
            "worker must run with the freshly created isolated environment");
        foreach (string folder in new[] { root, Path.Combine(root, "codex-home") })
            Require((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0, "test home cannot be a junction");
        return root;
    }

    private static CodexLink.Result Check() => CodexLink.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();

    private static CodexLink.Result Change(CodexLink.Result expected, bool connect) =>
        CodexLink.ChangeAsync(expected, connect, CancellationToken.None).GetAwaiter().GetResult();

    private static void Expect(CodexLink.Result actual, Status state, bool changed = false)
    {
        Require(actual.State == state && actual.Changed == changed,
            "expected " + state + (changed ? " (changed)" : "") + ", got " + actual.State +
            (actual.Changed ? " (changed)" : ""));
    }

    private static string Toml(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string Server(string app, string args = "['--mcp']") =>
        "\n[mcp_servers.rceasycontrol]\ncommand = " + Toml(app) + "\nargs = " + args + "\n";

    private static int RunChecks(string root)
    {
        Require(Path.GetDirectoryName(Self) == Path.Combine(root, InstallName) &&
            Path.GetFileName(Self) == "RCEasyControl.exe", "worker executable is outside the test installation");
        string config = Path.Combine(root, "codex-home", "config.toml");
        var clock = Stopwatch.StartNew();
        CodexLink.Result empty = Check();
        long checkMs = clock.ElapsedMilliseconds;
        Expect(empty, Status.Missing);
        Require(Path.IsPathRooted(empty.Path) && File.Exists(empty.Path) &&
            !empty.Path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase), "native CLI discovery failed");
        string explicitCli = Environment.GetEnvironmentVariable("RCE_CODEXLINK_TEST_CLI");
        if (explicitCli != null)
            Require(string.Equals(explicitCli, empty.Path, StringComparison.OrdinalIgnoreCase), "explicit native CLI was skipped");
        Require(!File.Exists(config), "read-only check created config.toml");
        Expect(Change(CodexLink.Result.Preview(Status.Missing, empty.Path), true), Status.Unknown);
        Require(!File.Exists(config), "preview authorized a write");

        File.WriteAllText(config, Other, Utf8);
        clock.Restart();
        CodexLink.Result added = Change(empty, true);
        long addMs = clock.ElapsedMilliseconds;
        Expect(added, Status.Connected, true);
        string connected = File.ReadAllText(config);
        Require((connected.Contains(Toml(Self)) || connected.Contains("'" + Self + "'")) &&
            connected.Contains("--mcp"), "launcher argv was not stored verbatim");
        Require(connected.Contains("qa_sibling") && connected.Contains("--retained"), "add lost the sibling server");
        Expect(Change(added, false), Status.Unknown);
        Expect(Change(Check(), true), Status.Connected);
        Require(File.ReadAllText(config) == connected, "duplicate connect changed config");
        clock.Restart();
        Expect(Change(Check(), false), Status.Missing, true);
        long removeMs = clock.ElapsedMilliseconds;
        Expect(Check(), Status.Missing);
        string removed = File.ReadAllText(config);
        Require(removed.Contains("qa_sibling") && removed.Contains("fixture-sibling.exe") && removed.Contains("--retained"),
            "remove lost sibling configuration");
        Expect(Change(empty, true), Status.Unknown);
        Require(File.ReadAllText(config) == removed, "replaying a consumed check changed config");
        Console.WriteLine("PASS real CLI check, add, recheck, duplicate, remove, sibling preservation and preview isolation");
        Console.WriteLine("Real CLI elapsed ms, empty check {0}, add {1}, check and remove {2}", checkMs, addMs, removeMs);

        string matching = Other + Server(Self);
        string stalePath = Path.Combine(root, "another-copy.exe");
        foreach (string fixture in new[]
        {
            Other + Server(stalePath),
            Other + Server(Self.ToUpperInvariant()),
            Other + Server(Self, "['--mcp', '--extra']"),
            matching + "env = { QA_VALUE = 'fixture-secret' }\n",
            matching + "env_vars = ['QA_VALUE']\n",
            matching + "cwd = " + Toml(root) + "\n",
            Other + "\n[mcp_servers.rceasycontrol]\nurl = 'https://example.invalid/mcp'\n"
        })
        {
            File.WriteAllText(config, matching, Utf8);
            CodexLink.Result before = Check();
            Expect(before, Status.Connected);
            File.WriteAllText(config, fixture, Utf8);
            Expect(Check(), Status.Conflict);
            Expect(Change(before, false), Status.Conflict);
            Require(File.ReadAllText(config) == fixture, "a conflicting entry was changed");
        }

        File.WriteAllText(config, Other, Utf8);
        CodexLink.Result beforeAdd = Check();
        string conflict = Other + Server(stalePath);
        File.WriteAllText(config, conflict, Utf8);
        Expect(Change(beforeAdd, true), Status.Conflict);
        Require(File.ReadAllText(config) == conflict, "stale connect replaced a conflict");

        File.WriteAllText(config, matching, Utf8);
        CodexLink.Result beforeOptions = Check();
        string options = matching + "tool_timeout_sec = 121\n";
        File.WriteAllText(config, options, Utf8);
        Expect(Change(beforeOptions, false), Status.Connected);
        Require(File.ReadAllText(config) == options, "a changed registration snapshot authorized removal");

        string disabled = matching + "enabled = false\n";
        File.WriteAllText(config, disabled, Utf8);
        Expect(Check(), Status.Disabled);
        Expect(Change(Check(), true), Status.Disabled);
        Require(File.ReadAllText(config) == disabled, "connect changed explicit disablement");
        Expect(Change(Check(), false), Status.Missing, true);
        string malformed = "[mcp_servers.unfinished\n";
        File.WriteAllText(config, malformed, Utf8);
        Expect(Check(), Status.Unknown);
        Require(File.ReadAllText(config) == malformed, "malformed config was changed");
        Console.WriteLine("PASS conflict variants, stale connect and remove, disabled entry and invalid configuration");

        File.WriteAllText(config, Other, Utf8);
        CodexLink.Result pending = Check();
        using (var mutex = new Mutex(false, MutexName))
        {
            Require(mutex.WaitOne(0), "fixture could not take the Connect-Codex.cmd mutex");
            try
            {
                Expect(Check(), Status.Busy);
                Expect(Change(pending, true), Status.Busy);
                Require(File.ReadAllText(config) == Other, "a busy operation wrote config");
            }
            finally { mutex.ReleaseMutex(); }
        }

        string home = Environment.GetEnvironmentVariable("CODEX_HOME");
        string anotherHome = Directory.CreateDirectory(Path.Combine(root, "other-home")).FullName;
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", anotherHome);
            Expect(Change(pending, true), Status.Missing);
            Require(!File.Exists(Path.Combine(anotherHome, "config.toml")), "a different CODEX_HOME reused a check");
        }
        finally { Environment.SetEnvironmentVariable("CODEX_HOME", home); }
        Require(File.ReadAllText(config) == Other, "competing change wrote original config");
        Console.WriteLine("PASS shared mutex and binding to the checked CODEX_HOME");

        string path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", Environment.SystemDirectory);
            CodexLink.Result msix = Check();
            if (msix.State == Status.MissingCli)
                Console.WriteLine("SKIP MSIX fallback, package unavailable");
            else
            {
                Expect(msix, Status.Missing);
                Require(msix.Path.EndsWith(@"\app\resources\codex.exe", StringComparison.OrdinalIgnoreCase),
                    "unexpected CLI selected with no Codex on PATH");
                Console.WriteLine("PASS native MSIX discovery with no Codex on PATH");
            }
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }

        CheckProcessLimits(root);
        return 0;
    }

    private static void CheckProcessLimits(string root)
    {
        string cliDirectory = Directory.CreateDirectory(Path.Combine(root, "fake-cli")).FullName;
        File.Copy(Self, Path.Combine(cliDirectory, "codex.exe"));
        string originalPath = Environment.GetEnvironmentVariable("PATH");
        string marker = Path.Combine(root, "fake-started");
        try
        {
            Environment.SetEnvironmentVariable("PATH", cliDirectory);
            foreach (string mode in new[] { "stdout", "stderr", "timeout" })
            {
                File.Delete(marker);
                Environment.SetEnvironmentVariable(ModeVariable, mode);
                var clock = Stopwatch.StartNew();
                Expect(Check(), Status.Unknown);
                long elapsed = clock.ElapsedMilliseconds;
                Require(mode == "timeout" ? elapsed >= 7500 && elapsed < 11000 : elapsed < 7000,
                    mode + " limit did not terminate the CLI on schedule");
                AssertFakeExited(marker);
            }

            File.Delete(marker);
            using (var cancellation = new CancellationTokenSource())
            {
                var check = CodexLink.CheckAsync(cancellation.Token);
                Require(SpinWait.SpinUntil(() => File.Exists(marker), 3000), "fake CLI did not start for cancellation");
                cancellation.Cancel();
                try
                {
                    check.GetAwaiter().GetResult();
                    throw new CheckFailure("in-flight cancellation did not cancel the task");
                }
                catch (OperationCanceledException) { }
                AssertFakeExited(marker);
            }
            Console.WriteLine("PASS stdout and stderr caps, deadline, in-flight cancellation and CLI cleanup");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ModeVariable, null);
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    private static void AssertFakeExited(string marker)
    {
        Require(int.TryParse(File.ReadAllText(marker), out int pid), "fake CLI did not record its process ID");
        try
        {
            using (Process child = Process.GetProcessById(pid))
                Require(child.HasExited, "fake CLI was left running");
        }
        catch (ArgumentException) { /* Its PID is already gone. */ }
    }

    private static int RunFakeCli()
    {
        string root = IsolatedRoot();
        Require(Path.GetDirectoryName(Self) == Path.Combine(root, "fake-cli"), "invalid fake CLI location");
        using (Process me = Process.GetCurrentProcess())
        {
            string marker = Path.Combine(root, "fake-started");
            File.WriteAllText(marker + ".tmp", me.Id.ToString(), Utf8);
            File.Move(marker + ".tmp", marker);
        }
        string mode = Environment.GetEnvironmentVariable(ModeVariable);
        if (mode == "stdout")
            Console.Out.Write(new string('x', 72 * 1024));
        else if (mode == "stderr")
            Console.Error.Write(new string('x', 20 * 1024));
        else
            Require(mode == "timeout", "invalid fake CLI invocation");
        Thread.Sleep(20000);
        return 1;
    }
}
