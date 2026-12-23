using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Generic;
using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

sealed class Recipe
{
    public string Name, Script;
    public bool Model;
    public override string ToString() => Name;
}

// A profile contains only connection information. Window permissions, prompts,
// pending actions, receipts and task history never travel with a saved model.
sealed class SavedModel
{
    public string Url = "", Model = "", FastModel = "", Mode = "", Key = "", Id = "";
    public bool Responses, Remember, ChooseFastModel, AskForKey;
    internal string EffectiveModel => ChooseFastModel && !string.IsNullOrWhiteSpace(FastModel) ? FastModel : Model;

    internal static SavedModel From(Preferences p) => new SavedModel
    {
        Id = p.ConnectionId ?? "", Url = p.Url ?? "", Model = p.Model ?? "", FastModel = p.FastModel ?? "", Mode = p.Mode ?? "",
        Responses = p.Responses, ChooseFastModel = p.ChooseFastModel,
        Remember = p.Remember, Key = p.Remember ? p.Key ?? "" : "",
        AskForKey = !p.Remember && (p.AskForKey || !string.IsNullOrEmpty(p.Key))
    };

    internal SavedModel Copy() => (SavedModel)MemberwiseClone();
    internal bool Same(SavedModel other) => other != null && Url == other.Url && Responses == other.Responses &&
        EffectiveModel == other.EffectiveModel && Mode == other.Mode;
    internal void Apply(Preferences p)
    {
        p.ConnectionId = Id;
        p.Url = Url;
        p.Model = Model;
        p.FastModel = FastModel;
        p.Mode = Mode;
        p.ChooseFastModel = ChooseFastModel;
        p.Responses = Responses;
        p.Remember = Remember;
        p.Key = Remember ? Key : "";
        p.AskForKey = AskForKey;
        p.SaveModel = true;
    }
    internal bool WellFormed() =>
        Id != null && (Id.Length == 0 || Guid.TryParseExact(Id, "N", out _)) &&
        Url != null && Url.Length > 0 && Url.Length <= 2048 && Model != null && Model.Length <= 180 &&
        FastModel != null && FastModel.Length <= 180 && !string.IsNullOrWhiteSpace(EffectiveModel) &&
        Mode != null && Mode.Length <= 40 && Key != null && Key.Length <= 4096 &&
        (Remember || Key.Length == 0) && !(AskForKey && Remember) &&
        !Url.Any(char.IsControl) && !EffectiveModel.Any(char.IsControl) && !Mode.Any(char.IsControl);
}

sealed class Preferences
{
    public string Url = "", Model = "", Key = "", Language = "", Voice = "";
    public bool Responses, Remember, ReduceMotion, SaveModel, OneReview = true;
    public int Rounds = 12;
    public int ListeningBudget;
    public bool LocalSpeechOnly;
    internal static readonly int[] ListeningBudgets = { 0, 20, 50, 100, 200 };
    public string Directions = "", FastModel = "", Speaker = "", PanelKey = "";
    public bool QuickCompanion, HideBubbles, PrivateBubbles, DisableUpdateCheck, CheckPortable;
    public string Mode = "", InterfaceLanguage = "";
    public int VoiceWarmSeconds = StreamingVoice.DefaultRetentionSeconds;
    public bool ChooseFastModel, ReadStages, VoicePreview;
    public int Pace, CaptionTone, SpeechRate, SpeechVolume = 75;
    public List<Recipe> Recipes = new List<Recipe>();
    public List<string> ProxyProviders = new List<string>();

    // An explicit "use once" after a failed write must not mutate even the
    // previously saved proxy choice on a later unrelated preferences save.
    internal bool? TemporaryProxy;
    internal bool UsesSystemProxy(string endpoint)
    {
        if (TemporaryProxy.HasValue && ModelCatalog.ProxyKey(endpoint) == ModelCatalog.ProxyKey(Url))
            return TemporaryProxy.Value;
        return ProxyProviders.Count != 0 && ProxyProviders.Contains(ModelCatalog.ProxyKey(endpoint));
    }

    internal bool UsesRealtimeSystemProxy(Uri endpoint)
    {
        const string suffix = "/realtime";
        if (ProxyProviders.Count == 0 || endpoint?.Scheme != "wss" ||
            !endpoint.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var service = new UriBuilder(endpoint) {
            Scheme = Uri.UriSchemeHttps, Port = endpoint.Port,
            Path = endpoint.AbsolutePath.Substring(0, endpoint.AbsolutePath.Length - suffix.Length) + "/responses"
        };
        return UsesSystemProxy(service.Uri.AbsoluteUri);
    }

    internal void SetSystemProxy(string endpoint, bool enabled)
    {
        string key = ModelCatalog.ProxyKey(endpoint);
        if (key.Length == 0)
            throw new InvalidOperationException("请先填写服务商的接口地址。");
        if (TemporaryProxy.HasValue && key == ModelCatalog.ProxyKey(Url)) TemporaryProxy = null;
        if (!enabled) ProxyProviders.Remove(key);
        else if (!ProxyProviders.Contains(key)) ProxyProviders.Add(key);
    }

    // A temporary endpoint must not leave a route behind in the local store.
    internal void TrimProxyProviders()
    {
        if (ProxyProviders.Count == 0) return;
        var keep = new HashSet<string>(ModelCatalog.All.Where(p => p.Id != "custom").Select(p => p.Id));
        foreach (var model in Choices()) keep.Add(ModelCatalog.ProxyKey(model.Url));
        if (!string.IsNullOrEmpty(Url)) keep.Add(ModelCatalog.ProxyKey(Url));
        ProxyProviders.RemoveAll(key => string.IsNullOrEmpty(key) || !keep.Contains(key));
    }
    // Keep the active connection in its original fields for existing installations.
    // Only inactive saved choices are stored here. A temporary choice stays in memory.
    public List<SavedModel> SavedModels = new List<SavedModel>();
    public bool AskForKey;
    public string ConnectionId = "";
    // A task window can keep using its own profile when another window changes
    // the launch default. Unrelated edits must keep the other window's default.
    internal bool PinnedChoice;
    internal void KeepCurrentChoice(Preferences current)
    {
        var stored = SavedDefault();
        var candidate = SavedModel.From(current);
        bool temporary = current.SessionSelection && !current.PinnedChoice;
        var entry = Choices().FirstOrDefault(e => e.Same(candidate));
        bool matches = entry != null && entry.Id == candidate.Id && entry.Key == candidate.Key &&
            entry.Remember == candidate.Remember && entry.AskForKey == candidate.AskForKey;
        if (!temporary && matches && stored != null && stored.Same(entry))
        {
            if (!Remember) Key = current.Key;
            return;
        }
        var persisted = stored == null ? null : new Preferences();
        if (persisted != null) stored.Apply(persisted);
        if (temporary || matches) CopyConnection(current);
        else ClearSelection();
        PinnedChoice = matches && !temporary;
        SessionSelection = !PinnedChoice;
        OtherConnection = persisted;
    }
    internal bool ContainsSavedKey(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        bool Matches(string key) => !string.IsNullOrEmpty(key) && (text == key || key.Length >= 8 && text.Contains(key));
        return Matches(Key) || Matches(OtherConnection?.Key) || SavedModels.Any(m => Matches(m.Key));
    }
    internal void RestoreStoredChoice()
    {
        if (!PinnedChoice && !(SessionSelection && !SaveModel)) return;
        if (OtherConnection != null) CopyConnection(OtherConnection);
        else ClearSelection();
    }

    internal const int ModelLimit = 48;
    internal SavedModel SavedDefault()
    {
        var active = PinnedChoice ? OtherConnection : SaveModel ? this : SessionSelection ? OtherConnection : null;
        if (active?.SaveModel != true || string.IsNullOrWhiteSpace(active.Url)) return null;
        var model = SavedModel.From(active);
        return model.WellFormed() ? model : null;
    }
    internal List<SavedModel> Choices()
    {
        var list = new List<SavedModel>();
        var selected = SavedDefault();
        if (selected != null) list.Add(selected);
        foreach (var item in SavedModels)
            if (!list.Any(existing => existing.Same(item))) list.Add(item.Copy());
        return list;
    }
    internal void UseOnceAfterFailure(Preferences previous, bool useSystemProxy)
    {
        // Keep every saved copy, including a different key for this exact model.
        // The retry belongs to this window only. No disk access, even on a full drive.
        var original = previous.SavedDefault();
        OtherConnection = null;
        if (original != null)
        {
            OtherConnection = new Preferences();
            original.Apply(OtherConnection);
        }
        SavedModels = previous.SavedModels.Select(entry => entry.Copy()).ToList();
        ProxyProviders = previous.ProxyProviders.ToList();
        ConnectionId = Guid.NewGuid().ToString("N");
        PinnedChoice = SaveModel = Remember = AskForKey = false;
        SessionSelection = true;
        TemporaryProxy = useSystemProxy;
    }
    internal void RememberChoice(Preferences previous)
    {
        TemporaryProxy = null;
        PinnedChoice = false;
        AskForKey = !Remember && !string.IsNullOrEmpty(Key);
        var incoming = SavedModel.From(this);
        var existing = previous.Choices().FirstOrDefault(incoming.Same);
        ConnectionId = existing != null && !string.IsNullOrEmpty(existing.Id) &&
            existing.Key == incoming.Key && existing.Remember == incoming.Remember && !incoming.AskForKey
            ? existing.Id : Guid.NewGuid().ToString("N");
        SavedModels = previous.Choices().Where(item => !incoming.Same(item)).ToList();
        SessionSelection = !SaveModel;
        OtherConnection = null;
        if (SaveModel)
        {
            if (SavedModels.Count >= ModelLimit)
                throw new InvalidOperationException("最多保存 48 个模型。请先移除一个不用的模型。");
            return;
        }
        // Trying another model for this session must not replace the saved default.
        // Reducing retention for the same profile removes that profile from disk.
        var old = previous.SavedDefault();
        if (old == null || old.Same(incoming)) return;
        OtherConnection = new Preferences();
        old.Apply(OtherConnection);
        SavedModels.RemoveAll(item => old.Same(item));
    }
    internal void RemoveChoice(SavedModel item)
    {
        SavedModels.RemoveAll(other => item.Same(other));
        if (PinnedChoice && item.Same(SavedModel.From(this)))
        {
            var keep = OtherConnection;
            ClearSelection();
            OtherConnection = keep;
            return;
        }
        if (item.Same(SavedDefault()))
        {
            OtherConnection = null;
            if (SaveModel && !PinnedChoice) ClearSelection();
        }
    }
    internal void ClearSelection()
    {
        TemporaryProxy = null;
        PinnedChoice = false;
        ConnectionId = Url = Key = Model = FastModel = Mode = "";
        Responses = Remember = ChooseFastModel = SaveModel = AskForKey = false;
        SessionSelection = true;
        OtherConnection = null;
    }
    // The revision travels with the edited snapshot and is outside the persisted schema.
    internal string StoreRevision;
    // A session-only choice stays in this panel. If another instance saves a
    // connection, unrelated edits here must not erase or adopt that connection.
    internal bool SessionSelection;
    internal Preferences OtherConnection;
    internal void CopyConnection(Preferences value)
    {
        TemporaryProxy = value.TemporaryProxy;
        ConnectionId = value.ConnectionId;
        Url = value.Url;
        Key = value.Key;
        Model = value.Model;
        Responses = value.Responses;
        SaveModel = value.SaveModel;
        Remember = value.Remember;
        AskForKey = value.AskForKey;
        Mode = value.Mode;
        ChooseFastModel = value.ChooseFastModel;
        FastModel = value.FastModel;
    }
    public ModelOptions Options() => new ModelOptions
    {
        Url = Url,
        Model = ChooseFastModel && !string.IsNullOrWhiteSpace(FastModel) ? FastModel : Model,
        Key = Key,
        Mode = Mode,
        Responses = Responses,
        Directions = Directions,
        UseSystemProxy = UsesSystemProxy(Url)
    };
    public Preferences Copy() => new Preferences
    {
        Url = Url,
        Model = Model,
        Key = Key,
        Mode = Mode,
        Responses = Responses,
        Remember = Remember,
        SaveModel = SaveModel,
        ReduceMotion = ReduceMotion,
        InterfaceLanguage = InterfaceLanguage,
        Language = Language,
        Voice = Voice,
        VoiceWarmSeconds = VoiceWarmSeconds,
        OneReview = OneReview,
        Rounds = Rounds,
        ListeningBudget = ListeningBudget,
        LocalSpeechOnly = LocalSpeechOnly,
        TemporaryProxy = TemporaryProxy,
        Directions = Directions,
        FastModel = FastModel,
        ChooseFastModel = ChooseFastModel,
        Speaker = Speaker,
        ReadStages = ReadStages,
        VoicePreview = VoicePreview,
        PanelKey = PanelKey,
        QuickCompanion = QuickCompanion,
        HideBubbles = HideBubbles,
        PrivateBubbles = PrivateBubbles,
        DisableUpdateCheck = DisableUpdateCheck,
        CheckPortable = CheckPortable,
        Pace = Pace,
        CaptionTone = CaptionTone,
        SpeechRate = SpeechRate,
        SpeechVolume = SpeechVolume,
        Recipes = Recipes?.ToList(),
        ProxyProviders = ProxyProviders?.ToList(),
        SavedModels = SavedModels?.Select(item => item?.Copy()).ToList(),
        AskForKey = AskForKey,
        ConnectionId = ConnectionId,
        PinnedChoice = PinnedChoice,
        SessionSelection = SessionSelection,
        OtherConnection = OtherConnection?.Copy(),
        StoreRevision = StoreRevision
    };
}

sealed class LocalStore
{
    const int MaxBytes = 1024 * 1024, MaxRecipes = 40, MaxScriptLength = 8000;
    static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    readonly string root;
    string FileName => Path.Combine(root, "preferences.bin");
    string BackupFile => FileName + ".bak";
    string OlderBackupFile => BackupFile + ".1";
    const uint MoveReplaceExisting = 1, MoveWriteThrough = 8;
    const uint GenericWrite = 0x40000000, DeleteAccess = 0x10000, WriteThrough = 0x80000000;
    const int FileRenameInfoEx = 22, RenameReplaceExisting = 1, RenamePosixSemantics = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string existing, string destination, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, byte[] information, uint size);

    sealed class Snapshot
    {
        public readonly Preferences Value;
        public readonly byte[] Blob;
        public Snapshot(Preferences value, byte[] blob)
        {
            Value = value;
            Blob = blob;
        }
    }

    internal LocalStore(string directory = null)
    {
        root = Path.GetFullPath(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RCEasyControl"));
    }

    // Merely trying the portable app should not create a preferences folder or lock file.
    // Save re-reads the revision while holding the lock, including after an empty first read.
    bool StoreExists()
    {
        try
        {
            if ((File.GetAttributes(root) & FileAttributes.Directory) == 0)
                throw new IOException(SettingsPathCollision);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public Preferences Load(out bool failed)
    {
        using var trace = TraceBook.Begin(TraceEvent.SettingsLoad);
        failed = false;
        var p = new Preferences();
        try
        {
            if (StoreExists())
                using (AcquireLock())
                {
                    var main = Read(FileName, out bool mainExists, allowUnavailable: true);
                    var selected = main;
                    if (selected == null)
                    {
                        bool olderExists = false;
                        selected = Read(BackupFile, out bool newestExists, allowUnavailable: true)
                            ?? Read(OlderBackupFile, out olderExists, allowUnavailable: true);
                        failed = selected == null && (mainExists || newestExists || olderExists);
                    }
                    if (selected != null)
                    {
                        p = selected.Value;
                        p.StoreRevision = Revision(selected.Blob);
                        if (main == null)
                        {
                            TraceBook.Mark(TraceEvent.SettingsBackup);
                            p.SaveModel = false;
                            p.SavedModels.Clear();
                        }
                        ApplyRetention(p);
                    }
                }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            TraceBook.Mark(TraceEvent.SettingsLoad, failure: ex);
            failed = true;
        }
        if (failed) TraceBook.Mark(TraceEvent.SettingsFallback);

        if (!p.SaveModel && p.SavedModels.Count == 0)
        {
            p.Url = Env("URL");
            p.Model = Env("MODEL");
            p.Key = Env("KEY");
            p.Responses = Env("RESPONSES") == "1" || string.Equals(Env("RESPONSES"), "true", StringComparison.OrdinalIgnoreCase);
        }
        return p;
    }

    public void Save(Preferences p)
    {
        if (p == null)
            throw new ArgumentNullException(nameof(p));
        using var journal = TraceBook.Begin(TraceEvent.SettingsSave, (p.SavedModels?.Count ?? 0) + (p.SaveModel ? 1 : 0));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        TraceEvent stage = TraceEvent.CopyChoice;
        void At(TraceEvent step)
        {
            stage = step;
            TraceBook.Mark(step, ms: watch.ElapsedMilliseconds);
        }
        try
        {
            At(TraceEvent.CopyChoice);
            var copy = p.Copy();
            copy.RestoreStoredChoice();
            ApplyRetention(copy);
            byte[] blob = Encode(copy, At);
            string revision = Revision(blob);
            using (AcquireLock(At))
            {
                At(TraceEvent.ReadPrimary);
                var main = Read(FileName, out _);
                At(TraceEvent.ReadBackups);
                var newest = Read(BackupFile, out _, allowUnavailable: main != null);
                var older = main != null && newest != null ? null : Read(OlderBackupFile, out _, allowUnavailable: main != null);
                var current = main ?? newest ?? older;
                At(TraceEvent.CompareRevision);
                if (copy.StoreRevision != (current == null ? null : Revision(current.Blob)))
                {
                    stage = TraceEvent.SaveConflict;
                    throw new InvalidOperationException(SettingsRevisionChanged);
                }

                WriteAtomically(FileName, blob, At);
                p.StoreRevision = revision;
                // The primary is durable. An unavailable recovery copy must not turn
                // a committed save into a failed save or block a valid settings file.
                bool rotate = main != null && newest != null;
                UpdateBackup(OlderBackupFile, rotate ? newest : older, rotate, TraceEvent.RotateOlder, TraceEvent.OlderBackupDeferred);
                UpdateBackup(BackupFile, main ?? newest, main != null, TraceEvent.RotateBackup, TraceEvent.BackupDeferred);
            }
            At(TraceEvent.Saved);
        }
        catch (Exception ex)
        {
            TraceBook.Mark(stage, failure: ex, ms: watch.ElapsedMilliseconds);
            ex.Data[typeof(LocalStore)] = stage;
            throw;
        }
    }

    static string Env(string name) => Environment.GetEnvironmentVariable("RCEASYCONTROL_" + name) ?? "";

    static void ApplyRetention(Preferences p)
    {
        if (!p.SaveModel)
        {
            p.ConnectionId = p.Url = p.Model = p.FastModel = p.Mode = "";
            p.ChooseFastModel = false;
            p.Responses = p.Remember = p.AskForKey = false;
        }
        if (!p.Remember)
            p.Key = "";
        p.TrimProxyProviders();
    }

    static void Validate(Preferences p)
    {
        if (p?.SavedModels == null || p.SavedModels.Count + (p.SaveModel ? 1 : 0) > Preferences.ModelLimit)
            throw new InvalidDataException("本机模型列表无效。");
        for (int i = 0; i < p.SavedModels.Count; ++i)
        {
            var entry = p.SavedModels[i];
            if (entry == null || !entry.WellFormed() || p.SavedModels.Take(i).Any(entry.Same))
                throw new InvalidDataException("本机模型记录无效。");
        }
        if (p.ProxyProviders == null || p.ProxyProviders.Count > Preferences.ModelLimit + ModelCatalog.All.Length ||
            p.ProxyProviders.Any(key => string.IsNullOrEmpty(key) || key.Length > 64) ||
            p.ProxyProviders.Distinct().Count() != p.ProxyProviders.Count)
            throw new InvalidDataException("模型服务代理设置无效。");
        if (p.Recipes == null)
            throw new InvalidDataException("任务库格式无效。");
        if (Array.IndexOf(Preferences.ListeningBudgets, p.ListeningBudget) < 0)
            throw new InvalidDataException("持续对话的请求上限无效。");
        if (!StreamingVoice.ValidRetention(p.VoiceWarmSeconds))
            throw new InvalidDataException("增强语音保温时间无效。");
        if (p.Pace < 0 || p.Pace > 2 || p.CaptionTone < 0 || p.CaptionTone > 3 ||
            p.SpeechRate < -10 || p.SpeechRate > 10 || p.SpeechVolume < 0 || p.SpeechVolume > 100 ||
            (p.Mode?.Length ?? 0) > 40 || (p.Directions?.Length ?? 0) > 1600 || (p.FastModel?.Length ?? 0) > 180 ||
            (p.Speaker?.Length ?? 0) > 256 || (p.PanelKey?.Length ?? 0) > 80)
            throw new InvalidDataException("协作偏好格式无效。");
        if (p.Recipes.Count > MaxRecipes)
            throw new InvalidDataException("最多保存 40 项任务。");
        foreach (var recipe in p.Recipes)
        {
            if (recipe == null || string.IsNullOrWhiteSpace(recipe.Name) || recipe.Script == null)
                throw new InvalidDataException("任务名称或内容无效。");
            if (recipe.Script.Length > MaxScriptLength)
                throw new InvalidDataException("每项任务最多 8000 字符。");
        }
    }

    static void ValidateSize(long size)
    {
        if (size <= 0 || size > MaxBytes)
            throw new InvalidDataException("设置文件大小超出范围。任务库最多占用 1 MiB。");
    }

    static byte[] Encode(Preferences p, Action<TraceEvent> step = null)
    {
        step?.Invoke(TraceEvent.Validate);
        Validate(p);
        step?.Invoke(TraceEvent.Encode);
        byte[] plain = Utf8.GetBytes(Json.Dump(p));
        try
        {
            ValidateSize(plain.Length);
            step?.Invoke(TraceEvent.Encrypt);
            byte[] blob = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            ValidateSize(blob.Length);
            return blob;
        }
        finally { Array.Clear(plain, 0, plain.Length); }
    }

    static FileStream OpenForRead(string path)
    {
        for (int retry=0; ; ++retry)
        {
            try { return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            catch (IOException e) when (retry < 3 && ((e.HResult & 0xffff) == 32 || (e.HResult & 0xffff) == 33))
            {
                TraceBook.Mark(TraceEvent.RetryRead, retry + 1, e);
                Thread.Sleep(20 << retry);
            }
        }
    }

    static Snapshot Read(string path, out bool exists, bool allowUnavailable = false)
    {
        exists = true;
        try
        {
            byte[] blob;
            using (var reader = new BinaryReader(OpenForRead(path)))
            {
                long length = reader.BaseStream.Length;
                ValidateSize(length);
                blob = reader.ReadBytes((int)length);
                if (blob.Length != length)
                    throw new EndOfStreamException();
            }
            byte[] plain = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            try
            {
                ValidateSize(plain.Length);
                var p = Json.Codec().Deserialize<Preferences>(Utf8.GetString(plain));
                Validate(p);
                return new Snapshot(p, blob);
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }
        catch (FileNotFoundException) { exists = false; }
        catch (Exception error) when (error is InvalidDataException || error is EndOfStreamException ||
            allowUnavailable && (error is IOException || error is UnauthorizedAccessException) ||
            error is CryptographicException || error is ArgumentException || error is InvalidOperationException ||
            error is FormatException || error is OverflowException)
        {
            TraceBook.Mark(TraceEvent.DataRecovery, failure: error);
        }
        return null;
    }

    static string Revision(byte[] blob)
    {
        using (var hash = SHA256.Create())
            return Convert.ToBase64String(hash.ComputeHash(blob));
    }

    void UpdateBackup(string path, Snapshot snapshot, bool replace, TraceEvent started, TraceEvent deferred)
    {
        if (snapshot == null) return;
        var p = snapshot.Value;
        if (!replace && string.IsNullOrEmpty(p.ConnectionId) && p.SavedModels.Count == 0 && !p.AskForKey && !p.SaveModel && !p.Remember && !p.Responses &&
            string.IsNullOrEmpty(p.Url) && string.IsNullOrEmpty(p.Model) && string.IsNullOrEmpty(p.Key))
            return;
        // Backups preserve tasks and local preferences without retaining model credentials.
        p.SaveModel = false;
        p.SavedModels.Clear();
        ApplyRetention(p);
        TraceBook.Mark(started);
        try { WriteAtomically(path, Encode(p)); }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
            error is CryptographicException || error is InvalidDataException || error is System.Security.SecurityException)
        {
            TraceBook.Mark(deferred, failure: error);
        }
    }

    internal const string SettingsPathCollision = "The settings path conflicts with an existing file.";
    internal const string SettingsRevisionChanged = "Another instance updated local settings or tasks. Reopen the app before saving.";

    FileStream AcquireLock(Action<TraceEvent> step = null)
    {
        step?.Invoke(TraceEvent.CreateFolder);
        Directory.CreateDirectory(root);
        step?.Invoke(TraceEvent.TakeLock);
        string path = Path.Combine(root, "preferences.lock");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32 || (error.HResult & 0xffff) == 33)
            {
                TraceBook.Mark(TraceEvent.SettingsLockRetry, attempt + 1, error, elapsed.ElapsedMilliseconds);
                if (attempt == 10)
                    throw new IOException("The settings writer lock is busy.", error);
                Thread.Sleep(25);
            }
        }
    }

    // Opening with DELETE access checks sharing permissions without changing either file.
    static int ProbeRenameAccess(string path)
    {
        using var handle = CreateFile(path, DeleteAccess, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        return handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
    }

    static IOException FileError(string message, int code) =>
        new IOException(message, unchecked((int)(0x80070000u | (uint)code)));

    static byte[] RenameInformation(string path)
    {
        // FILE_RENAME_INFO: flags, aligned null root handle, byte length and UTF-16 name.
        byte[] name = Encoding.Unicode.GetBytes(path);
        int lengthOffset = 2 * IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(int);
        var information = new byte[nameOffset + name.Length + sizeof(char)];
        Buffer.BlockCopy(BitConverter.GetBytes(RenameReplaceExisting | RenamePosixSemantics), 0, information, 0, sizeof(int));
        Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, information, lengthOffset, sizeof(int));
        Buffer.BlockCopy(name, 0, information, nameOffset, name.Length);
        return information;
    }

    static bool RetryCommit(int code) => code is 5 or 32 or 33 or 1175;
    static bool RenameUnsupported(int code) => code is 1 or 50 or 87 or 120;

    static int Commit(Func<bool> rename, bool primary)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int attempt = 1; ; attempt++)
        {
            if (rename()) return 0;
            int code = Marshal.GetLastWin32Error();
            if (primary)
                TraceBook.Mark(TraceEvent.SettingsCommitRetry, attempt,
                    FileError("Windows could not replace the settings file.", code), watch.ElapsedMilliseconds);
            if (!primary || attempt == 5 || !RetryCommit(code)) return code;
            Thread.Sleep(20 * attempt);
        }
    }

    void WriteAtomically(string path, byte[] blob, Action<TraceEvent> step = null)
    {
        // Do not let an abandoned or locked .tmp file block all later saves.
        string staging = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false, primary = step != null;
        try
        {
            step?.Invoke(TraceEvent.StageWrite);
            int code;
            using (var handle = CreateFile(staging, GenericWrite | DeleteAccess, FileShare.None,
                IntPtr.Zero, FileMode.CreateNew, WriteThrough, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                    throw FileError("Windows could not create the settings staging file.", Marshal.GetLastWin32Error());
                created = true;
                using var file = new FileStream(handle, FileAccess.Write);
                file.Write(blob, 0, blob.Length);
                file.Flush(true);
                step?.Invoke(TraceEvent.CommitFile);
                var information = RenameInformation(path);
                // Keep the original handle through the commit. POSIX replacement
                // leaves readers that share DELETE attached to the previous bytes.
                code = Commit(() => SetFileInformationByHandle(handle, FileRenameInfoEx, information,
                    (uint)information.Length), primary);
            }
            if (RenameUnsupported(code))
            {
                if (primary) TraceBook.Mark(TraceEvent.SettingsCommitFallback, code);
                code = Commit(() => MoveFileEx(staging, path, MoveReplaceExisting | MoveWriteThrough), primary);
            }
            if (code == 0) return;
            var failure = FileError("Windows could not replace the settings file.", code);
            if (primary && RetryCommit(code))
            {
                int sourceAccess = ProbeRenameAccess(staging);
                int destinationAccess = ProbeRenameAccess(path);
                TraceBook.Mark(TraceEvent.SettingsCommitSource, sourceAccess);
                TraceBook.Mark(TraceEvent.SettingsCommitDestination, destinationAccess);
                if (sourceAccess is 32 or 33 || destinationAccess is 32 or 33)
                    failure.Data[TraceEvent.SettingsCommitDestination] = true;
            }
            throw failure;
        }
        catch
        {
            try
            {
                if (created) File.Delete(staging);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
