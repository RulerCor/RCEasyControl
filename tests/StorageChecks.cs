using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// Build with -ManagedOnly -TestMain StorageChecks -TestSources tests/StorageChecks.cs.
// Run with --store-root <existing scratch directory>. No desktop session is required.
static class StorageChecks
{
    const string ModelKey = "fixture-key-for-storage-checks";
    const string EnvironmentKey = "fixture-key-from-process";
    const int WorkerConflict = 17, DeadlineMs = 10000;

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 3 && args[0] == "--writer")
                return Writer(args[1], args[2]);
            if (args.Length != 2 || args[0] != "--store-root" || !Directory.Exists(args[1]))
            {
                Console.Error.WriteLine("Usage: StorageChecks.exe --store-root <existing scratch directory>");
                return 2;
            }
            Environment.SetEnvironmentVariable("RCEASYCONTROL_KEY", EnvironmentKey);
            Environment.SetEnvironmentVariable("RCEASYCONTROL_URL", "https://fixture.example.invalid");
            Environment.SetEnvironmentVariable("RCEASYCONTROL_MODEL", "fixture-model");
            Environment.SetEnvironmentVariable("RCEASYCONTROL_RESPONSES", "true");

            string scratch = Path.GetFullPath(args[1]);
            Action<string>[] checks = { FirstUse, Recovery, Retention, SavedConnections, Validation, Legacy,
                BusyOlderBackup, ReadOnlyBackups, ReplaceWithOpenReader, ReplaceFailure, ConcurrentSaves };
            foreach (var check in checks)
            {
                string root = Path.Combine(scratch, "storage-checks-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                var timer = Stopwatch.StartNew();
                try
                {
                    check(root);
                    Console.WriteLine("PASS {0} ({1} ms)", check.Method.Name, timer.ElapsedMilliseconds);
                }
                finally { Directory.Delete(root, true); }
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static string Primary(string root) => Path.Combine(root, "preferences.bin");
    static string Newest(string root) => Primary(root) + ".bak";
    static string Older(string root) => Newest(root) + ".1";
    static Recipe RecipeNamed(string name) => new Recipe { Name = name, Script = "pause 1" };

    static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }

    static void SaveTask(LocalStore store, Preferences prefs, string name)
    {
        prefs.Recipes.Add(RecipeNamed(name));
        store.Save(prefs);
    }

    static Preferences Read(LocalStore store, params string[] tasks)
    {
        var p = store.Load(out bool failed);
        Require(!failed && p.Recipes.Select(r => r.Name).SequenceEqual(tasks), "Unexpected task library.");
        return p;
    }

    static void FirstUse(string root)
    {
        var fresh = Path.Combine(root, "portable");
        var store = new LocalStore(fresh);
        var loaded = Read(store);
        var concurrent = Read(store);
        Require(!Directory.Exists(fresh) && loaded.Key == EnvironmentKey && loaded.Responses, "First read wrote to disk or lost environment defaults");
        SaveTask(store, loaded, "one");
        Reject<InvalidOperationException>(() => SaveTask(store, concurrent, "stale"));
        Read(new LocalStore(fresh), "one");
        var conflict = Path.Combine(root, "busy-file");
        File.WriteAllText(conflict, "fixture");
        var def = new LocalStore(conflict).Load(out bool failed);
        Require(failed && def.Recipes.Count == 0 && File.ReadAllText(conflict) == "fixture", "Invalid directory was not reported");
    }

    static void Recovery(string root)
    {
        var store = new LocalStore(root);
        var prefs = Read(store);
        SaveTask(store, prefs, "first");
        SaveTask(store, prefs, "second");
        SaveTask(store, prefs, "third");

        using (File.Open(Primary(root), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var backup = Read(new LocalStore(root), "first", "second");
            Reject<IOException>(() => store.Save(backup));
        }
        File.WriteAllBytes(Primary(root), new byte[] { 1, 2, 3 });
        Read(new LocalStore(root), "first", "second");
        File.Delete(Primary(root));
        Read(new LocalStore(root), "first", "second");

        // A decryptable backup with an invalid task structure must be skipped.
        File.WriteAllBytes(Newest(root), Protect("{\"Recipes\":null}"));
        using (var stream = File.Create(Primary(root)))
            stream.SetLength(1024L * 1024 + 1);
        var recovered = Read(store, "first");
        SaveTask(store, recovered, "rebuilt");
        Read(new LocalStore(root), "first", "rebuilt");
        File.WriteAllBytes(Primary(root), new byte[] { 1 });
        Read(new LocalStore(root), "first");

        File.Delete(Older(root));
        Require(store.Load(out bool failed).Recipes.Count == 0 && failed, "Unrecoverable store did not signal fallback.");
        SaveTask(store, new Preferences(), "reset");
        Read(new LocalStore(root), "reset");
    }

    static void Retention(string root)
    {
        var store = new LocalStore(root);
        var p = new Preferences
        {
            SaveModel = true,
            Remember = true,
            Key = ModelKey,
            Model = "saved-model",
            LocalSpeechOnly = true,
            Url = "https://stored.example.invalid",
            Responses = true,
            Voice = "en-US"
        };
        SaveTask(store, p, "first");
        SaveTask(store, p, "second");
        SaveTask(store, p, "third");
        Require(p.Copy().LocalSpeechOnly && Read(store, "first", "second", "third").LocalSpeechOnly,
            "Local speech preference lost when cloning or saving.");
        Require(Read(store, "first", "second", "third").Key == ModelKey, "Opt-in key did not round-trip.");
        Require(!File.ReadAllBytes(Primary(root)).ContainsSequence(Encoding.UTF8.GetBytes(ModelKey)),
            "The primary contains a plaintext key.");
        CheckBackup(Newest(root), 2);
        CheckBackup(Older(root), 1);

        // Include existing backups with retention enabled to exercise both cleanup paths.
        File.WriteAllBytes(Older(root), Protect(Json.Dump(p)));
        File.WriteAllBytes(Newest(root), new byte[] { 1 });
        p.Remember = false;
        store.Save(p);
        var main = Decode(Primary(root));
        Require(main.Key == "" && main.SaveModel && main.Model == p.Model, "Disabling key retention changed retained endpoint settings.");
        CheckBackup(Newest(root), 3);
        CheckBackup(Older(root), 3);
        Require(!File.Exists(Primary(root) + ".tmp"), "Saving left a staging file behind.");

        File.Delete(Primary(root));
        var restored = Read(store, "first", "second", "third");
        Require(!restored.Remember && !restored.SaveModel && restored.Key == EnvironmentKey && restored.Voice == "en-US",
            "Recovery revived retained model configuration or lost a local preference.");
    }

    static void SavedConnections(string root)
    {
        var store = new LocalStore(root);
        const string alpha = "https://one.example.invalid/v1/chat/completions";
        const string beta = "https://two.example.invalid/v1/chat/completions";
        const string firstKey = "fixture-alpha-model-key", secondKey = "fixture-beta-model-key";
        File.WriteAllBytes(Primary(root), Protect("{\"Url\":\"" + alpha +
            "\",\"Model\":\"legacy\",\"Key\":\"" + firstKey + "\",\"SaveModel\":true,\"Remember\":true}"));
        var old = store.Load(out bool failed);
        Require(!failed && old.Choices().Single().Key == firstKey, "Single-connection upgrade did not preserve the legacy active profile.");
        Preferences Configure(Preferences before, string url, string name, string key, bool remember, bool save)
        {
            var after = before.Copy();
            after.Url = url;
            after.Model = name;
            after.Key = key;
            after.Remember = remember;
            after.SaveModel = save;
            after.RememberChoice(before);
            return after;
        }
        var other = Configure(old, beta, "legacy", secondKey, true, true);
        store.Save(other);
        var entries = Read(store).Choices();
        Require(entries.Count == 2 && entries[0].Key == secondKey && entries[1].Key == firstKey,
            "Same model ID on two endpoints must keep independent credentials.");
        var detached = other.Copy();
        detached.SavedModels[0].Key = "unused";
        Require(other.SavedModels[0].Key == firstKey, "Two panels shared a mutable model entry.");
        foreach (var secret in new[] { firstKey, secondKey })
            Require(!File.ReadAllBytes(Primary(root)).ContainsSequence(Encoding.UTF8.GetBytes(secret)),
                "A saved credential is readable on disk.");
        var secondPanel = Read(store);
        secondPanel.KeepCurrentChoice(old);
        Require(secondPanel.PinnedChoice && secondPanel.Url == alpha && secondPanel.Key == firstKey,
            "A parallel task must keep its selected provider.");
        secondPanel.ReduceMotion = true;
        store.Save(secondPanel);
        Require(Read(store).Url == beta && Read(store).Key == secondKey && Read(store).Choices().Count == 2,
            "An unrelated write from another task changed the startup provider.");
        var once = Configure(secondPanel, "https://session.example.invalid/v1", "temp", "fixture-temporary-key", false, false);
        store.Save(once);
        Require(once.SessionSelection && once.Key == "fixture-temporary-key" &&
            Read(store).Url == beta && Read(store).Choices().Count == 2 &&
            !Json.Dump(Decode(Primary(root))).Contains("fixture-temporary-key"), "Temporary settings escaped their session.");
        once.RemoveChoice(once.Choices().Single(c => c.Url == alpha));
        store.Save(once);
        Require(once.Key == "fixture-temporary-key" && Read(store).Choices().Single().Key == secondKey,
            "Deletion while using a session-only provider did not persist.");
        var noKey = Configure(once, beta, "legacy", secondKey, false, true);
        store.Save(noKey);
        var requireKey = Read(store);
        Require(requireKey.Choices().Single().AskForKey && requireKey.Key == "" &&
            !Json.Dump(requireKey).Contains(secondKey), "The key was retained after opting out.");
        var current = Configure(requireKey, alpha, "third", firstKey, true, true);
        store.Save(current);
        current.RemoveChoice(current.Choices().First());
        store.Save(current);
        var none = Read(store);
        Require(!none.SaveModel && none.Key.Length == 0 && none.Choices().Single().Url == beta,
            "Removing the current model must not silently enable another profile.");
        CheckBackup(Newest(root), 0);
        CheckBackup(Older(root), 0);
        var invalid = none.Copy();
        invalid.SavedModels[0].Key = "fixture-unexpected-key";
        Reject<InvalidDataException>(() => store.Save(invalid));
        invalid = none.Copy();
        invalid.SavedModels.Add(invalid.SavedModels.Single().Copy());
        Reject<InvalidDataException>(() => store.Save(invalid));
        invalid = none.Copy();
        invalid.SavedModels = null;
        Reject<InvalidDataException>(() => store.Save(invalid));
        invalid = none.Copy();
        invalid.SavedModels.Add(null);
        Reject<InvalidDataException>(() => store.Save(invalid));
        var many = none;
        for (int i = 1; i < Preferences.ModelLimit; i++)
            many = Configure(many, alpha, "sample-" + i, firstKey, true, true);
        store.Save(many);
        Require(Read(store).Choices().Count == Preferences.ModelLimit, "Saved model capacity did not round-trip.");
        Reject<InvalidOperationException>(() => Configure(many, alpha, "overflow", firstKey, true, true));
        var last = Configure(many, alpha, many.Model, firstKey, true, true);
        store.Save(last);
        Require(Read(store).Choices().Count == Preferences.ModelLimit, "Re-saving the active model should not consume a slot.");
        File.WriteAllBytes(Primary(root), new byte[] { 0 });
        var fallback = Read(store);
        Require(fallback.Choices().Count == 0 && fallback.Key == EnvironmentKey, "Backup recovery restored saved model data.");
    }

    static bool ContainsSequence(this byte[] blob, byte[] text)
    {
        for (int i = 0; i <= blob.Length - text.Length; i++)
        {
            int j = 0;
            while (j < text.Length && blob[i + j] == text[j])
                j++;
            if (j == text.Length)
                return true;
        }
        return false;
    }

    static void CheckBackup(string path, int count)
    {
        var found = Decode(path);
        Require(found.Recipes.Count == count && !found.SaveModel && !found.Remember && !found.Responses &&
            found.Model == "" && found.Url == "" && found.Key == "" && found.ConnectionId == "" &&
            found.SavedModels.Count == 0 && !found.AskForKey, "Backup retained model settings or lost tasks.");
    }

    static void Validation(string root)
    {
        var store = new LocalStore(root);
        var prefs = Read(store);
        string maxScript = new string('a', 8000);
        for (int i = 0; i < 40; i++)
            prefs.Recipes.Add(new Recipe { Name = i.ToString(), Script = maxScript });
        store.Save(prefs);
        var loaded = Read(store, prefs.Recipes.Select(r => r.Name).ToArray());
        Require(loaded.Recipes.All(r => r.Script == maxScript), "Recipe length boundary did not round-trip.");
        var original = File.ReadAllBytes(Primary(root));

        var many = prefs.Copy();
        many.Recipes.Add(RecipeNamed("one too many"));
        Reject<InvalidDataException>(() => store.Save(many));
        Reject<InvalidDataException>(() => store.Save(new Preferences { Recipes = null }));
        foreach (var invalid in new[]{null,new Recipe{Name=" ",Script=""},new Recipe{Name="null script"},
            new Recipe{Name="too long",Script=maxScript+"a"}})
        {
            var next = prefs.Copy();
            next.Recipes[0] = invalid;
            Reject<InvalidDataException>(() => store.Save(next));
        }
        // JSON escaping can exceed the file budget even when each script meets its character limit.
        var tooLarge = prefs.Copy();
        string escaped = new string('\u0001', 8000);
        tooLarge.Recipes = prefs.Recipes.Select(r => new Recipe { Name = r.Name, Script = escaped }).ToList();
        Reject<InvalidDataException>(() => store.Save(tooLarge));
        Require(File.ReadAllBytes(Primary(root)).SequenceEqual(original) && !File.Exists(Newest(root)),
            "Invalid save changed the persisted library.");
    }

    static byte[] Protect(string json) => ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser);

    static Preferences Decode(string path)
    {
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            string json = Encoding.UTF8.GetString(plain);
            Require(!json.Contains("StoreRevision"), "The revision leaked into the persisted schema.");
            return Json.Codec().Deserialize<Preferences>(json);
        }
        finally { Array.Clear(plain, 0, plain.Length); }
    }

    static void Legacy(string root)
    {
        File.WriteAllBytes(Primary(root), Protect("{\"Recipes\":[{\"Name\":\"legacy\",\"Script\":\"pause 1\"}]}"));
        var store = new LocalStore(root);
        var loaded = Read(store, "legacy");
        Require(loaded.Key == EnvironmentKey && loaded.OneReview && loaded.Rounds == 12, "Legacy defaults changed.");
        SaveTask(store, loaded, "updated");
        Require(Decode(Primary(root)).Recipes.Count == 2, "Updated primary is incompatible with the original schema.");
        CheckBackup(Newest(root), 1);
    }

    static void ReplaceWithOpenReader(string root)
    {
        var store = new LocalStore(root);
        var old = new Preferences();
        SaveTask(store, old, "committed");
        var previous = File.ReadAllBytes(Primary(root));
        var update = old.Copy();
        using (var reader = File.Open(Primary(root), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            SaveTask(store, update, "new");
            using var oldBytes = new MemoryStream();
            reader.CopyTo(oldBytes);
            Require(oldBytes.ToArray().SequenceEqual(previous), "An open reader saw a partial or overwritten snapshot.");
            Read(new LocalStore(root), "committed", "new");
        }
        Reject<InvalidOperationException>(() => store.Save(old));
        CheckBackup(Newest(root), 1);
        Require(!Directory.EnumerateFiles(root, "*.tmp").Any(), "Successful replacement left a staging file behind.");
    }

    static void ReplaceFailure(string root)
    {
        var store = new LocalStore(root);
        var old = new Preferences();
        SaveTask(store, old, "committed");
        var original = File.ReadAllBytes(Primary(root));
        string revision = old.StoreRevision;
        var update = old.Copy();
        update.Recipes.Add(RecipeNamed("pending"));
        using (File.Open(Primary(root), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Reject<IOException>(() => store.Save(update));
            Read(store, "committed");
        }
        Require(!File.Exists(Newest(root)), "Failed primary write rotated a backup.");
        Require(File.ReadAllBytes(Primary(root)).SequenceEqual(original) && update.StoreRevision == revision,
            "Failed replacement changed the persisted snapshot or caller revision.");
        Require(!Directory.EnumerateFiles(root, "*.tmp").Any(), "Failed replacement left a staging file behind.");
        store.Save(update);
        Read(store, "committed", "pending");
    }

    static void BusyOlderBackup(string root)
    {
        var store = new LocalStore(root);
        var original = new Preferences { SaveModel = true, Remember = true, Key = ModelKey,
            Model = "original", Url = "https://stored.example.invalid/v1/responses", Responses = true };
        SaveTask(store, original, "first");
        SaveTask(store, original, "second");
        SaveTask(store, original, "third");
        var older = File.ReadAllBytes(Older(root));

        var changed = original.Copy();
        changed.Model = "changed";
        changed.RememberChoice(original);
        using (File.Open(Older(root), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.Save(changed);
            Require(Read(store, "first", "second", "third").Model == "changed",
                "A locked older backup stopped the model choice from persisting.");
            CheckBackup(Newest(root), 3);
        }
        Require(File.ReadAllBytes(Older(root)).SequenceEqual(older), "The locked backup changed.");
        Require(Read(store, "first", "second", "third").Choices().Count == 2, "A saved profile was lost.");

        var attributes = File.GetAttributes(Older(root));
        File.SetAttributes(Older(root), attributes | FileAttributes.ReadOnly);
        try { store.Save(changed); }
        finally { File.SetAttributes(Older(root), attributes); }
        Require(TraceBook.Report().Contains("[OlderBackupDeferred]"), "The deferred backup was not logged.");
        Require(File.ReadAllBytes(Older(root)).SequenceEqual(older), "The read-only backup changed.");

        SaveTask(store, changed, "fourth");
        CheckBackup(Older(root), 3);
        CheckBackup(Newest(root), 3);
        Read(store, "first", "second", "third", "fourth");
        Require(!Directory.EnumerateFiles(root, "preferences.bin.*.tmp").Any(),
            "Backup failure left a staging file behind.");
    }

    static void ReadOnlyBackups(string root)
    {
        var store = new LocalStore(root);
        var prefs = Read(store);
        SaveTask(store, prefs, "first");
        SaveTask(store, prefs, "second");
        SaveTask(store, prefs, "third");
        string[] backups = { Newest(root), Older(root) };
        var before = backups.Select(File.ReadAllBytes).ToArray();
        var attributes = backups.Select(File.GetAttributes).ToArray();
        try
        {
            for (int i = 0; i < backups.Length; i++)
                File.SetAttributes(backups[i], attributes[i] | FileAttributes.ReadOnly);
            SaveTask(store, prefs, "fourth");
            Read(new LocalStore(root), "first", "second", "third", "fourth");
        }
        finally
        {
            for (int i = 0; i < backups.Length; i++)
                File.SetAttributes(backups[i], attributes[i]);
        }
        for (int i = 0; i < backups.Length; i++)
            Require(File.ReadAllBytes(backups[i]).SequenceEqual(before[i]), "A read-only backup was overwritten.");
        SaveTask(store, prefs, "fifth");
        CheckBackup(Newest(root), 4);
        CheckBackup(Older(root), 2);
    }

    static void ConcurrentSaves(string root)
    {
        var store = new LocalStore(root);
        SaveTask(store, new Preferences(), "existing");
        var stale = Read(store, "existing");
        using (var first = StartWriter(root, "writer-a"))
        using (var second = StartWriter(root, "writer-b"))
        {
            try
            {
                WaitUntil(() => File.Exists(Path.Combine(root, "writer-a.ready")) && File.Exists(Path.Combine(root, "writer-b.ready")));
                File.WriteAllText(Path.Combine(root, "go"), "");
                Require(first.WaitForExit(DeadlineMs) && second.WaitForExit(DeadlineMs), "A writer did not exit.");
                Require(new[] { first.ExitCode, second.ExitCode }.OrderBy(code => code).SequenceEqual(new[] { 0, WorkerConflict }),
                    "Concurrent writers did not produce one success and one conflict.");
                string winner = first.ExitCode == 0 ? "writer-a" : "writer-b";
                var latest = Read(store, "existing", winner);
                Reject<InvalidOperationException>(() => SaveTask(store, stale, "stale"));
                Reject<InvalidOperationException>(() => SaveTask(new LocalStore(root), new Preferences(), "unloaded"));
                SaveTask(store, latest.Copy(), "retry");
                Read(new LocalStore(root), "existing", winner, "retry");
            }
            finally
            {
                StopWriter(first);
                StopWriter(second);
            }
        }
    }

    static Process StartWriter(string root, string label) => Process.Start(new ProcessStartInfo(
        Assembly.GetExecutingAssembly().Location, "--writer \"" + root + "\" " + label)
    {
        UseShellExecute = false,
        CreateNoWindow = true
    });

    static void StopWriter(Process child)
    {
        if (child.HasExited)
            return;
        child.Kill();
        child.WaitForExit(DeadlineMs);
    }

    static void WaitUntil(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Require(clock.ElapsedMilliseconds < DeadlineMs, "Timed out waiting for the storage check.");
            Thread.Sleep(10);
        }
    }

    static int Writer(string root, string label)
    {
        var store = new LocalStore(root);
        var loaded = Read(store, "existing");
        File.WriteAllText(Path.Combine(root, label + ".ready"), "");
        WaitUntil(() => File.Exists(Path.Combine(root, "go")));
        try
        {
            SaveTask(store, loaded, label);
            return 0;
        }
        catch (InvalidOperationException) { return WorkerConflict; }
    }
}
