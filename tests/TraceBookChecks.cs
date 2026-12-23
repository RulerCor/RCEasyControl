using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

static class TraceBookChecks
{
    const int FileSignature = 0x31474352;
    const int RowBytes = 40;
    const int ExpectedCapacity = 1024;
    const int HistoricalValue = 81701;
    const int NewValue = 81702;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    static readonly Regex ReportRow = new Regex(
        @"^(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})  (?<run>[0-9A-F]{8})/(?<group>\d+)  " +
        @"(?<version>\d+\.\d+\.\d+)  [^\r\n]+ \[(?<event>\w+)\](?:  n=(?<value>-?\d+))?" +
        @"(?:  (?<ms>\d+) ms)?(?:  (?<failure>\w+) 0x(?<error>[0-9A-F]{8})(?: / 0x(?<cause>[0-9A-F]{8}))?)?$",
        RegexOptions.CultureInvariant);

    sealed class Row
    {
        internal long Utc;
        internal int Run, Group, Version, Value, Milliseconds, Error, Cause;
        internal TraceEvent Event;
        internal string Failure;
    }

    sealed class UninspectableException : Exception
    {
        internal UninspectableException(Exception inner) : base("synthetic", inner) { }
        public override string Message => throw new InvalidOperationException("Message accessor was called");
        public override string StackTrace => throw new InvalidOperationException("StackTrace accessor was called");
        public override string ToString() => throw new InvalidOperationException("ToString was called");
    }

    static int Main(string[] args)
    {
        var checks = new (string Name, Action<string> Run)[]
        {
            ("privacy", Privacy), ("english-preview", EnglishPreview), ("grouping", Grouping), ("capacity", Capacity),
            ("concurrency", Concurrency), ("restart-write", RestartWrite), ("restart-read", RestartRead),
            ("same-process-restart", SameProcessRestart), ("corruption", Corruption),
            ("invalid-event-write", InvalidEventWrite), ("invalid-event-read", InvalidEventRead),
            ("occupied-write", OccupiedWrite), ("occupied-start", OccupiedStart),
            ("clear", Clear), ("occupied-clear", OccupiedClear), ("occupied-clear-stop", OccupiedClearStop),
            ("occupied-clear-restart", OccupiedClearRestart),
            ("access-denied", AccessDenied), ("performance", Performance)
        };

        if (args.Length == 2 && Guid.TryParseExact(args[1], "N", out var childId))
        {
            var check = checks.SingleOrDefault(candidate => candidate.Name == args[0]);
            string folder = ScratchPath(childId);
            if (check.Run == null || !Directory.Exists(folder)) return 2;
            try
            {
                check.Run(folder);
                Console.WriteLine("PASS " + check.Name);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL " + check.Name + " " + error.Message);
                return 1;
            }
            finally { TraceBook.Stop(); }
        }
        if (args.Length != 0) return 2;

        int passed = 0, failed = 0;
        foreach (var check in checks)
        {
            if (check.Name == "restart-read" || check.Name == "invalid-event-read" || check.Name == "occupied-clear-restart") continue;
            Guid id = Guid.NewGuid();
            string folder = ScratchPath(id);
            Directory.CreateDirectory(folder);
            try
            {
                Count(RunChild(check.Name, id), ref passed, ref failed);
                if (check.Name == "restart-write") Count(RunChild("restart-read", id), ref passed, ref failed);
                if (check.Name == "invalid-event-write") Count(RunChild("invalid-event-read", id), ref passed, ref failed);
                if (check.Name == "occupied-clear-stop") Count(RunChild("occupied-clear-restart", id), ref passed, ref failed);
            }
            finally { Directory.Delete(folder, true); }
        }
        Console.WriteLine($"TraceBookChecks {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    static string ScratchPath(Guid id) => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tracebook-" + id.ToString("N"));
    static string LogPath(string folder) => Path.Combine(folder, "recent.events");

    static int RunChild(string name, Guid id)
    {
        using (var process = Process.Start(new ProcessStartInfo
        {
            FileName = typeof(TraceBookChecks).Assembly.Location,
            Arguments = name + " " + id.ToString("N"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            bool exited = process.WaitForExit(30000);
            if (!exited)
            {
                process.Kill();
                process.WaitForExit();
                Console.Error.WriteLine("FAIL " + name + " exceeded 30 s");
            }
            Console.Write(output.GetAwaiter().GetResult());
            Console.Error.Write(errors.GetAwaiter().GetResult());
            return exited ? process.ExitCode : 1;
        }
    }

    static void Count(int exitCode, ref int passed, ref int failed)
    {
        if (exitCode == 0) passed++;
        else failed++;
    }

    static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    static void Eventually(Func<bool> condition, string reason)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            if (condition()) return;
            Thread.Sleep(20);
        } while (clock.Elapsed < TimeSpan.FromSeconds(8));
        throw new InvalidOperationException(reason);
    }

    static Row[] ReadReport(int limit = ExpectedCapacity, bool latestFirst = false) => ParseReport(TraceBook.Report(limit, latestFirst));

    static Row[] ParseReport(string report)
    {
        string[] lines = report.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Require(lines.Length >= 2 && lines[0].Contains("Detailed log") && lines[1].Contains("Session/group"), "missing report headers");
        return lines.Skip(2).Select(line =>
        {
            var match = ReportRow.Match(line);
            Require(match.Success, "report row has unexpected fields or syntax");
            var version = Version.Parse(match.Groups["version"].Value);
            return new Row
            {
                Utc = DateTime.ParseExact(match.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss.fff", Invariant).Ticks,
                Run = Hex(match.Groups["run"]), Group = Decimal(match.Groups["group"]),
                Version = version.Major * 1000000 + version.Minor * 1000 + version.Build,
                Event = (TraceEvent)Enum.Parse(typeof(TraceEvent), match.Groups["event"].Value),
                Value = Decimal(match.Groups["value"]), Milliseconds = Decimal(match.Groups["ms"]),
                Failure = match.Groups["failure"].Value, Error = Hex(match.Groups["error"]), Cause = Hex(match.Groups["cause"])
            };
        }).ToArray();
    }

    static int Decimal(Group number) => number.Success ? int.Parse(number.Value, NumberStyles.Integer, Invariant) : 0;
    static int Hex(Group number) => number.Success ? int.Parse(number.Value, NumberStyles.HexNumber, Invariant) : 0;

    static byte[] ReadLog(string folder)
    {
        using var stream = new FileStream(LogPath(folder), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    static Row[] ParseFile(byte[] bytes)
    {
        using var input = new BinaryReader(new MemoryStream(bytes));
        Require(bytes.Length >= 8 && input.ReadInt32() == FileSignature, "invalid journal header");
        int count = input.ReadInt32();
        Require(count >= 0 && count <= ExpectedCapacity && bytes.Length == 8 + count * RowBytes, "invalid journal length/count");
        var rows = new Row[count];
        for (int i = 0; i < count; i++)
        {
            rows[i] = new Row
            {
                Utc = input.ReadInt64(), Run = input.ReadInt32(), Group = input.ReadInt32(), Version = input.ReadInt32(),
                Event = (TraceEvent)input.ReadUInt16(), Failure = input.ReadUInt16().ToString(Invariant),
                Value = input.ReadInt32(), Milliseconds = input.ReadInt32(), Error = input.ReadInt32(), Cause = input.ReadInt32()
            };
        }
        return rows;
    }

    static byte[] Fixture(int value = HistoricalValue)
    {
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream);
        output.Write(FileSignature);
        output.Write(1);
        output.Write(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks);
        output.Write(0x12345678);
        output.Write(17);
        output.Write(1002003);
        output.Write((ushort)TraceEvent.SettingsLoad);
        output.Write((ushort)0);
        output.Write(value);
        output.Write(0);
        output.Write(0);
        output.Write(0);
        return stream.ToArray();
    }

    static bool Has(Row[] rows, int value) => rows.Any(row => row.Value == value);
    static bool NoStages(string folder) => !Directory.EnumerateFiles(folder, "recent.events.*.tmp").Any();

    static void EnglishPreview(string folder)
    {
        UiText.Select(UiText.Chinese);
        Require(TraceBook.Preview(10, false) == "No log entries yet." &&
            TraceBook.Preview(10, true) == "No issues recorded.", "English log placeholder changed with the interface");
        TraceBook.Mark(TraceEvent.SettingsCommitRetry, 1, new IOException("文件占用"));
        TraceBook.Mark(TraceEvent.LiveDown);
        var preview = TraceBook.Preview(10, false);
        var report = TraceBook.Report();
        Require(preview.Contains("Settings file replacement failed") &&
            preview.Contains("Fell back to local transcription") && !Regex.IsMatch(preview + report, @"\p{IsCJKUnifiedIdeographs}"),
            "Preview or export contained localized diagnostic text");
        UiText.Select(UiText.English);
        Require(preview == TraceBook.Preview(10, false) && report == TraceBook.Report(),
            "Changing the interface language changed diagnostic text");
    }

    static void Privacy(string folder)
    {
        var secrets = new[]
        {
            "fake-token-9c9121", "https://synthetic.invalid/private-endpoint", @"Q:\synthetic\private-path", "虚构语音原文470",
            "fake-request-body-221b", "fake-private-title-bdec", "fake-private-source-0c18", "fake-help-link-0771"
        };
        var inner = new IOException(secrets[2] + secrets[3], unchecked((int)0x81234567));
        var error = new InvalidOperationException(secrets[0] + secrets[1], inner)
        {
            Source = secrets[6], HelpLink = secrets[7]
        };
        error.Data[secrets[4]] = secrets[5];
        TraceBook.Start(folder);
        TraceBook.Mark(TraceEvent.ServiceError, int.MinValue, error, long.MaxValue);
        TraceBook.Mark(TraceEvent.UiError, int.MaxValue, new UninspectableException(inner), long.MinValue);
        try { throw new TimeoutException(secrets[4]); }
        catch (TimeoutException thrown) { TraceBook.Mark(TraceEvent.TurnFailure, 71, thrown, 9); }
        TraceBook.Mark(TraceEvent.SettingsCommitSource);
        TraceBook.Mark(TraceEvent.SettingsCommitDestination, 32);
        TraceBook.Flush();

        byte[] raw = ReadLog(folder);
        string report = TraceBook.Report();
        foreach (string secret in secrets.Concat(new[] { nameof(Privacy), nameof(UninspectableException), folder }))
        {
            Require(!report.Contains(secret), "free-form text reached report");
            foreach (Encoding encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
                Require(!Contains(raw, encoding.GetBytes(secret)), "free-form text reached binary journal");
        }

        var live = ParseReport(report);
        var disk = ParseFile(raw);
        Require(live.Length == 6 && disk.Length == 6, "anonymization dropped or added events");
        Require(report.Contains("[SettingsCommitSource]  n=0") && report.Contains("[SettingsCommitDestination]  n=32"),
            "rename probes must distinguish allowed access from a sharing violation");
        var failure = live.Single(row => row.Event == TraceEvent.ServiceError);
        Require(failure.Value == int.MinValue && failure.Milliseconds == int.MaxValue && failure.Failure == "State" &&
            failure.Error == error.HResult && failure.Cause == inner.HResult, "expected only fixed class, HRESULTs, numeric value and clamped elapsed");
        var uninspectable = live.Single(row => row.Event == TraceEvent.UiError);
        Require(uninspectable.Value == int.MaxValue && uninspectable.Milliseconds == 0 && uninspectable.Failure == "Other" &&
            uninspectable.Cause == inner.HResult, "unexpected formatting of opaque exception or negative elapsed");
        Require(live.Single(row => row.Event == TraceEvent.TurnFailure).Failure == "Timeout", "timeout classification changed");
        Require(live.Zip(disk, (a, b) => a.Event == b.Event && a.Value == b.Value && a.Run == b.Run && a.Group == b.Group &&
            a.Version == b.Version && a.Milliseconds == b.Milliseconds && a.Error == b.Error && a.Cause == b.Cause).All(match => match),
            "binary metadata and rendered metadata disagree");
        Require(disk[1].Failure == "5" && disk[2].Failure == "11" && disk[3].Failure == "9", "binary failure categories changed");
        Require(NoStages(folder), "successful flush left staging files");
    }

    static bool Contains(byte[] bytes, byte[] needle)
    {
        for (int offset = 0; offset <= bytes.Length - needle.Length; offset++)
            if (bytes.Skip(offset).Take(needle.Length).SequenceEqual(needle)) return true;
        return false;
    }

    static void Grouping(string folder) => GroupAcrossAwait(folder).GetAwaiter().GetResult();

    static async Task GroupAcrossAwait(string folder)
    {
        TraceBook.Start(folder);
        TraceBook.Mark(TraceEvent.SettingsLoad, 11);
        using (TraceBook.Begin(TraceEvent.TaskStart, 21))
        {
            await Task.Run(() => TraceBook.Mark(TraceEvent.Plan, 22));
            using (TraceBook.Begin(TraceEvent.ModelAsk, 31))
            {
                await Task.Yield();
                TraceBook.Mark(TraceEvent.ModelAnswer, 32);
            }
            TraceBook.Mark(TraceEvent.Done, 23);
        }
        TraceBook.Mark(TraceEvent.Exit, 12);
        var rows = ReadReport().Where(row => row.Event != TraceEvent.Start).ToArray();
        Require(rows.Select(row => row.Value).SequenceEqual(new[] { 11, 21, 22, 31, 32, 23, 12 }), "unexpected event order across scope and await");
        int outer = rows[1].Group, inner = rows[3].Group;
        Require(outer > 0 && inner > 0 && inner != outer && rows.Select(row => row.Group)
            .SequenceEqual(new[] { 0, outer, outer, inner, inner, outer, 0 }), "scope did not flow or restore correctly");
        Require(rows.Select(row => row.Run).Distinct().Count() == 1, "same process produced multiple run IDs");
        var assembly = typeof(TraceBook).Assembly.GetName().Version;
        Require(rows.All(row => row.Version == assembly.Major * 1000000 + assembly.Minor * 1000 + assembly.Build), "incorrect version rendering");
    }

    static void Capacity(string folder)
    {
        Require(TraceBook.Capacity == ExpectedCapacity, "journal capacity changed");
        TraceBook.Start(folder);
        for (int n = 1; n < ExpectedCapacity; n++) TraceBook.Mark(TraceEvent.Receipt, n);
        Require(ReadReport().Length == ExpectedCapacity && ReadReport()[0].Event == TraceEvent.Start, "capacity boundary dropped an event early");
        for (int n = ExpectedCapacity; n <= ExpectedCapacity + 33; n++) TraceBook.Mark(TraceEvent.Receipt, n);
        int[] expected = Enumerable.Range(34, ExpectedCapacity).ToArray();
        Require(ReadReport(int.MaxValue).Select(row => row.Value).SequenceEqual(expected), "journal did not retain precisely the newest 1024 rows");
        Require(ReadReport(3).Select(row => row.Value).SequenceEqual(expected.Skip(ExpectedCapacity - 3)), "short report selected the wrong rows");
        Require(ReadReport(3, true).Select(row => row.Value).SequenceEqual(expected.Reverse().Take(3)), "latest-first report selected the wrong rows");
        Require(ReadReport(0).Length == 0 && ReadReport(int.MinValue, true).Length == 0, "nonpositive report limit exposed rows");
        TraceBook.Flush();
        var disk = ReadLog(folder);
        Require(disk.Length == 40968 && ParseFile(disk).Select(row => row.Value).SequenceEqual(expected), "disk capacity or ordering changed");
    }

    static void Concurrency(string folder)
    {
        const int workers = 8, marks = 80;
        TraceBook.Start(folder);
        using var halfway = new CountdownEvent(workers);
        using var resume = new Barrier(workers + 2);
        int checkpointCount = 1 + workers * (marks / 2 + 1);
        void Resume() => Require(resume.SignalAndWait(TimeSpan.FromSeconds(5)), "concurrency workers failed to rendezvous");

        var writers = Enumerable.Range(1, workers).Select(worker => LongRunning(() =>
        {
            using (TraceBook.Begin(TraceEvent.TaskStart, worker * 1000))
                for (int i = 1; i <= marks; i++)
                {
                    TraceBook.Mark(TraceEvent.Plan, worker * 1000 + i);
                    if (i == marks / 2)
                    {
                        halfway.Signal();
                        Resume();
                    }
                    if (i % 8 == 0) Thread.Yield();
                }
        })).ToArray();
        var reader = LongRunning(() =>
        {
            Require(halfway.Wait(TimeSpan.FromSeconds(5)), "writers did not reach the report checkpoint");
            Require(ReadReport().Length == checkpointCount, "mid-write report missed events");
            Resume();
            for (int i = 0; i < 20; i++)
            {
                var snapshot = ReadReport().Where(row => row.Event != TraceEvent.Start).ToArray();
                Require(snapshot.Select(row => row.Value).Distinct().Count() == snapshot.Length, "report snapshot duplicated a marker");
            }
        });
        var flusher = LongRunning(() =>
        {
            Require(halfway.Wait(TimeSpan.FromSeconds(5)), "writers did not reach the disk checkpoint");
            TraceBook.Flush();
            Require(ParseFile(ReadLog(folder)).Length == checkpointCount, "mid-write flush missed events");
            Resume();
            for (int i = 0; i < 20; i++)
            {
                TraceBook.Flush();
                ParseFile(ReadLog(folder));
            }
        });
        Require(Task.WaitAll(writers.Concat(new[] { reader, flusher }).ToArray(), TimeSpan.FromSeconds(15)), "concurrency workers failed to drain");
        var final = ReadReport();
        Require(final.Length == 1 + workers * (marks + 1), "concurrent Mark lost or duplicated rows");
        var groups = final.Where(row => row.Event != TraceEvent.Start).GroupBy(row => row.Value / 1000).ToArray();
        Require(groups.Length == workers && groups.Select(group => group.First().Group).Distinct().Count() == workers,
            "concurrent scopes did not remain distinct");
        foreach (var group in groups)
            Require(group.All(row => row.Group == group.First().Group && row.Group > 0) &&
                group.Select(row => row.Value).SequenceEqual(Enumerable.Range(group.Key * 1000, marks + 1)), "concurrent scope lost its group or local order");
        TraceBook.Flush();
        Require(ParseFile(ReadLog(folder)).Select(row => row.Value).SequenceEqual(final.Select(row => row.Value)), "final flush missed the latest revision");
        Require(NoStages(folder), "concurrent flushes left staging files");

        TraceBook.Clear();
        Parallel.For(1, workers + 1, worker =>
        {
            for (int i = 1; i <= 400; i++) TraceBook.Mark(TraceEvent.Plan, worker * 1000 + i);
        });
        var saturated = ReadReport();
        Require(saturated.Length == ExpectedCapacity && saturated.Select(row => row.Value).Distinct().Count() == ExpectedCapacity,
            "concurrent eviction exceeded capacity or duplicated rows");
        foreach (var group in saturated.GroupBy(row => row.Value / 1000))
            Require(group.Select(row => row.Value).SequenceEqual(Enumerable.Range(group.Key * 1000 + 401 - group.Count(), group.Count())),
                "concurrent eviction did not retain a per-writer suffix");
        TraceBook.Flush();
        Require(ParseFile(ReadLog(folder)).Select(row => row.Value).SequenceEqual(saturated.Select(row => row.Value)), "full concurrent queue was not persisted in order");
    }

    static Task LongRunning(Action action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    static void RestartWrite(string folder)
    {
        TraceBook.Start(folder);
        using (TraceBook.Begin(TraceEvent.TaskStart, 401))
            TraceBook.Mark(TraceEvent.Done, 402, new IOException("synthetic"), 23);
        TraceBook.Stop();
        var rows = ParseFile(ReadLog(folder));
        Require(rows.Length == 3 && rows[1].Group > 0 && rows[1].Group == rows[2].Group, "Stop did not flush grouped history");
    }

    static void RestartRead(string folder)
    {
        var saved = ParseFile(ReadLog(folder));
        var last = saved.Last();
        TraceBook.Mark(TraceEvent.SettingsLoad, 403);
        TraceBook.Start(folder);
        using (TraceBook.Begin(TraceEvent.TaskStart, 404)) TraceBook.Mark(TraceEvent.Done, 405);
        TraceBook.Start(Path.Combine(folder, "ignored-second-start"));
        var live = ReadReport();
        Require(live.Select(row => row.Event).SequenceEqual(new[] { TraceEvent.Start, TraceEvent.TaskStart, TraceEvent.Done,
            TraceEvent.SettingsLoad, TraceEvent.Start, TraceEvent.TaskStart, TraceEvent.Done }), "restart merge order or idempotent Start changed");
        Require(live[2].Run == last.Run && live[2].Group == last.Group && live[2].Value == last.Value && live[2].Version == last.Version &&
            live[2].Milliseconds == 23 && live[2].Failure == "IO" && live[2].Error == last.Error, "restart changed saved metadata");
        Require(live[3].Run != last.Run && live.Skip(3).All(row => row.Run == live[3].Run) && live[3].Group == 0 &&
            live[5].Group > 0 && live[6].Group == live[5].Group, "restart grouping did not retain separate run IDs");
        TraceBook.Stop();
        Require(ParseFile(ReadLog(folder)).Length == 7 && !Directory.Exists(Path.Combine(folder, "ignored-second-start")), "restart persisted to the wrong folder or lost rows");
    }

    static void SameProcessRestart(string folder)
    {
        TraceBook.Start(folder);
        TraceBook.Mark(TraceEvent.SettingsLoad, HistoricalValue);
        TraceBook.Stop();
        TraceBook.Start(folder);
        int copies = ReadReport().Count(row => row.Value == HistoricalValue);
        Require(copies == 1, $"Stop/Start retained {copies} copies of one historical event");
    }

    static void Corruption(string folder)
    {
        byte[] valid = Fixture();
        byte[] mixed = valid.Concat(Fixture(HistoricalValue + 3).Skip(8)).ToArray();
        mixed[4] = 2;
        mixed[28 + RowBytes] = 255;
        var corrupt = new (string Name, byte[] Bytes)[]
        {
            ("short header", new byte[7]), ("signature", SetByte(valid, 0, 0)),
            ("negative count", valid.Take(4).Concat(new byte[] { 255, 255, 255, 255 }).ToArray()),
            ("truncated row", valid.Take(valid.Length - 1).ToArray()), ("trailing byte", valid.Concat(new byte[1]).ToArray()),
            ("oversized file", new byte[8 + ExpectedCapacity * RowBytes + 1]),
            ("unknown event", SetByte(valid, 28, 255)), ("unknown failure class", SetByte(valid, 30, 255)),
            ("invalid UTC ticks", SetByte(valid, 15, 255)), ("negative elapsed", SetByte(valid, 39, 255)),
            ("valid prefix and corrupt final row", mixed)
        };
        foreach (var sample in corrupt)
        {
            string isolated = Directory.CreateDirectory(Path.Combine(folder, sample.Name)).FullName;
            File.WriteAllBytes(LogPath(isolated), sample.Bytes);
            TraceBook.Mark(TraceEvent.ReadPrimary, NewValue);
            TraceBook.Start(isolated);
            Require(TraceBook.MemoryOnly && ReadReport().Length == 2 && !Has(ReadReport(), HistoricalValue), sample.Name + " was accepted or cleared new entries");
            TraceBook.Flush();
            Require(!TraceBook.MemoryOnly && NoStages(isolated) && ParseFile(ReadLog(isolated)).Any(row => row.Value == NewValue),
                sample.Name + " did not recover to a valid journal");
            TraceBook.Clear();
            TraceBook.Stop();
        }
        Console.WriteLine("  corrupted file variants: " + corrupt.Length);
    }

    static byte[] SetByte(byte[] original, int index, byte value)
    {
        var copy = (byte[])original.Clone();
        copy[index] = value;
        return copy;
    }

    static void InvalidEventWrite(string folder)
    {
        TraceBook.Start(folder);
        TraceBook.Mark(TraceEvent.SettingsLoad, HistoricalValue);
        try { TraceBook.Mark((TraceEvent)ushort.MaxValue, 91900); }
        catch (ArgumentException) { }
        TraceBook.Mark(TraceEvent.SettingsSave, NewValue);
        TraceBook.Stop();
        Require(Has(ParseFile(ReadLog(folder)), HistoricalValue) && Has(ParseFile(ReadLog(folder)), NewValue), "undefined event prevented valid rows from flushing");
    }

    static void InvalidEventRead(string folder)
    {
        TraceBook.Start(folder);
        var rows = ReadReport();
        Require(Has(rows, HistoricalValue) && Has(rows, NewValue), "one undefined TraceEvent caused restart to discard valid surrounding events");
    }

    static FileStream LockLog(string folder) => new FileStream(LogPath(folder), FileMode.Open, FileAccess.Read, FileShare.None);

    static void OccupiedWrite(string folder)
    {
        TraceBook.Start(folder);
        TraceBook.Mark(TraceEvent.SettingsLoad, HistoricalValue);
        TraceBook.Flush();
        byte[] original = ReadLog(folder);
        using (var occupied = LockLog(folder))
        {
            TraceBook.Mark(TraceEvent.SettingsSave, NewValue);
            TraceBook.Flush();
            Require(TraceBook.MemoryOnly && Has(ReadReport(), NewValue) && NoStages(folder), "blocked replacement lost in-memory data or staging cleanup");
            using var copy = new MemoryStream();
            occupied.CopyTo(copy);
            Require(copy.ToArray().SequenceEqual(original), "failed replacement changed the existing journal");
        }
        Eventually(() => !TraceBook.MemoryOnly, "timer failed to recover after file unlock");
        var disk = ParseFile(ReadLog(folder));
        Require(Has(disk, HistoricalValue) && Has(disk, NewValue) && NoStages(folder), "retry lost previously saved or buffered rows");
    }

    static void OccupiedStart(string folder)
    {
        File.WriteAllBytes(LogPath(folder), Fixture());
        using (LockLog(folder))
        {
            TraceBook.Start(folder);
            TraceBook.Mark(TraceEvent.SettingsSave, NewValue);
            Require(TraceBook.MemoryOnly && Has(ReadReport(), NewValue), "locked startup did not continue in memory");
            TraceBook.Flush();
            Require(TraceBook.MemoryOnly && NoStages(folder), "locked startup unexpectedly replaced the file or left a stage");
        }
        TraceBook.Flush();
        var disk = ParseFile(ReadLog(folder));
        Require(!TraceBook.MemoryOnly && Has(disk, NewValue), "unlocked startup path did not resume writes");
        Require(Has(disk, HistoricalValue), "a valid but startup-locked journal was overwritten after unlock without reloading its history");
    }

    static void Clear(string folder)
    {
        string sibling = Path.Combine(folder, "unrelated.events");
        File.WriteAllText(sibling, "synthetic sentinel");
        TraceBook.Start(folder);
        TraceBook.Mark(TraceEvent.SettingsLoad, HistoricalValue);
        TraceBook.Flush();
        TraceBook.Clear();
        Require(ReadReport().Length == 0 && !File.Exists(LogPath(folder)) && NoStages(folder), "Clear did not remove memory and disk history");
        Require(File.ReadAllText(sibling) == "synthetic sentinel", "Clear touched an unrelated file");
        TraceBook.Mark(TraceEvent.SettingsSave, NewValue);
        TraceBook.Stop();
        var disk = ParseFile(ReadLog(folder));
        Require(disk.Length == 1 && disk[0].Value == NewValue, "cleared rows resurrected on later writes");
    }

    static void OccupiedClear(string folder)
    {
        File.WriteAllBytes(LogPath(folder), Fixture());
        TraceBook.Start(folder);
        using (LockLog(folder))
        {
            TraceBook.Clear();
            Require(ReadReport().Length == 0 && TraceBook.MemoryOnly && File.Exists(LogPath(folder)), "locked Clear did not retain a pending disk deletion");
        }
        Eventually(() => !TraceBook.MemoryOnly && !File.Exists(LogPath(folder)), "timer did not finish Clear after unlock");
        Require(ReadReport().Length == 0 && NoStages(folder), "completed Clear retained in-memory or staged history");
    }

    static void OccupiedClearStop(string folder)
    {
        File.WriteAllBytes(LogPath(folder), Fixture());
        TraceBook.Start(folder);
        using (LockLog(folder))
        {
            TraceBook.Clear();
            Require(ReadReport().Length == 0 && TraceBook.MemoryOnly, "locked Clear did not clear the in-process view");
            TraceBook.Stop();
        }
    }

    static void OccupiedClearRestart(string folder)
    {
        TraceBook.Start(folder);
        Require(!Has(ReadReport(), HistoricalValue), "history reappeared after Clear followed by Stop while deletion was blocked");
    }

    static void AccessDenied(string folder)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, "no-add-file"));
        var original = directory.GetAccessControl(AccessControlSections.Access);
        var restricted = directory.GetAccessControl(AccessControlSections.Access);
        using var identity = WindowsIdentity.GetCurrent();
        restricted.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.CreateFiles, AccessControlType.Deny));
        directory.SetAccessControl(restricted);
        try
        {
            bool denied = false;
            try { using (File.Create(Path.Combine(directory.FullName, "probe"))) { } }
            catch (UnauthorizedAccessException) { denied = true; }
            Require(denied, "test ACL did not actually deny file creation");

            TraceBook.Start(directory.FullName);
            TraceBook.Mark(TraceEvent.SettingsSave, NewValue);
            TraceBook.Flush();
            Require(TraceBook.MemoryOnly && Has(ReadReport(), NewValue) && !Directory.EnumerateFiles(directory.FullName).Any(),
                "access-denied flush did not preserve memory or left files behind");
        }
        finally
        {
            var restore = directory.GetAccessControl(AccessControlSections.Access);
            restore.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            directory.SetAccessControl(restore);
        }
        TraceBook.Flush();
        Require(!TraceBook.MemoryOnly && Has(ParseFile(ReadLog(directory.FullName)), NewValue) && NoStages(directory.FullName),
            "restored access did not persist buffered rows");
    }

    static void Performance(string folder)
    {
        const int iterations = 100000, samples = 5, reports = 25;
        TraceBook.Start(folder);
        TraceBook.Mark(TraceEvent.SettingsLoad, HistoricalValue);
        TraceBook.Flush();
        void MarkBatch(int count)
        {
            for (int n = 1; n <= count; n++) TraceBook.Mark(TraceEvent.Receipt, n);
        }

        MarkBatch(iterations);
        TraceBook.Report();
        var markTimes = new double[samples];
        var reportTimes = new double[samples];
        using (LockLog(folder))
        {
            TraceBook.Flush();
            Require(TraceBook.MemoryOnly, "performance sample did not exercise an unavailable destination");
            for (int sample = 0; sample < samples; sample++)
            {
                var clock = Stopwatch.StartNew();
                MarkBatch(iterations);
                markTimes[sample] = clock.Elapsed.TotalMilliseconds;
                clock.Restart();
                for (int i = 0; i < reports; i++) TraceBook.Report();
                reportTimes[sample] = clock.Elapsed.TotalMilliseconds / reports;
            }
        }
        Array.Sort(markTimes);
        Array.Sort(reportTimes);
        Console.WriteLine(FormattableString.Invariant($"  Mark/100,000 median {markTimes[2]:F2} ms, max {markTimes[4]:F2} ms. Full report median {reportTimes[2]:F2} ms, max {reportTimes[4]:F2} ms."));
        Require(markTimes[2] < 1000 && reportTimes[2] < 100, "coarse latency budget exceeded");
        TraceBook.Flush();
        Require(!TraceBook.MemoryOnly && ParseFile(ReadLog(folder)).Length == ExpectedCapacity, "performance run lost bounded journal or failed to recover");
    }
}
