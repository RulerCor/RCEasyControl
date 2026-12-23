using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// No free-form strings, exception messages, paths or serialized request objects
// enter the journal. Numeric records are rendered through fixed labels on export.
internal enum TraceEvent
{
    Start = 1, Exit, UiError, SettingsLoad, SettingsBackup, SettingsFallback, SettingsSave,
    CopyChoice, Validate, Encode, Encrypt, CreateFolder, TakeLock, ReadPrimary, ReadBackups,
    CompareRevision, RotateOlder, RotateBackup, StageWrite, CommitFile, Saved, TryOnce, ApplyChoice,
    CheckChoice, Catalog, HttpDirect, HttpProxy, HttpResponse, ServiceError, ModelRoute,
    TargetName, TargetFocus, TargetMissing, TargetAmbiguous, TargetRestored, TaskStart, ReadControls,
    ReadPicture, MixedWindow, NoPicture, Plan, Reconsider, ModelAsk, Dispatch, Receipt,
    Done, Cancelled, TaskFailure, VoiceStart, VoiceReady, VoiceLost, VoiceRetry, VoicePaused,
    VoiceStop, LocalText, GoogleLive, OpenAiLive, LiveReady, AudioStart, LiveResult,
    LiveDown, StopLocal, Correction, VoiceWarmup, VoiceCold, VoiceFailure,
    LiveSetup, LiveCommit, LiveRead, LivePreview, VoiceLimit, AwaitingInput, RecheckTarget,
    RetryRead, SwitchModel, SaveConflict, DataRecovery, DeviceStall, UiApplyFailure,
    LiveServiceError, VoiceRelease, NoControls, SelectionChanged, TaskRoute, TurnFailure, ModelAnswer,
    SurfaceIntent, IconInvoked, SurfaceMiss, SurfaceAmbiguous, SurfaceUncertain, LaunchRequested,
    ActivateWindow, RestoreRequest, RestoreTimeout, TargetChanged, OlderBackupDeferred, BackupDeferred,
    PointStyle, VoicePcm, VoiceSignal, VoiceQuiet, SpeechOnset, VoiceInputFailure,
    SettingsLockRetry, SettingsCommitRetry, SettingsCommitSource, SettingsCommitDestination,
    SettingsCommitFallback, LiveConnect, LiveSetupSent, LiveProxyStatus, LiveUpgradeStatus, VoiceContextRoute,
    VoiceQuietPeak, VoiceWorkerTimeout
}

internal static class TraceBook
{
    internal const int Capacity = 1024;
    const int Signature = 0x31474352;
    const int RecordBytes = 40;
    static readonly object gate = new object(), files = new object();
    static readonly Queue<Row> rows = new Queue<Row>(Capacity);
    static readonly AsyncLocal<int> current = new AsyncLocal<int>();
    static readonly int run = Guid.NewGuid().GetHashCode() & 0x7fffffff;
    static int next;
    static long revision, flushed;
    static string path;
    static Timer writer;
    static volatile bool unavailable;
    static bool waitingForHistory, pendingClear;
    static int writing;
    static readonly Version Version = typeof(TraceBook).Assembly.GetName().Version;
    static readonly int version = Version.Major * 1000000 + Version.Minor * 1000 + Version.Build;
    enum Failure { None, IO, Access, Format, Validation, State, Crypto, Windows, Network, Timeout, Cancel, Other }

    struct Row
    {
        internal long Utc;
        internal int Run, Id, Value, Elapsed, Error, Cause, Version;
        internal TraceEvent Event;
        internal Failure Failure;
        internal void Write(BinaryWriter output)
        {
            output.Write(Utc); output.Write(Run); output.Write(Id); output.Write(Version);
            output.Write((ushort)Event); output.Write((ushort)Failure);
            output.Write(Value); output.Write(Elapsed); output.Write(Error); output.Write(Cause);
        }
        internal static Row Read(BinaryReader input)
        {
            var row = new Row { Utc = input.ReadInt64(), Run = input.ReadInt32(), Id = input.ReadInt32(),
                Version = input.ReadInt32(), Event = (TraceEvent)input.ReadUInt16(), Failure = (Failure)input.ReadUInt16(),
                Value = input.ReadInt32(), Elapsed = input.ReadInt32(), Error = input.ReadInt32(), Cause = input.ReadInt32() };
            if (row.Utc < 621355968000000000L || row.Utc > DateTime.MaxValue.Ticks ||
                row.Run < 0 || row.Id < 0 || row.Version < 0 || row.Elapsed < 0 ||
                !Enum.IsDefined(typeof(TraceEvent), row.Event) || !Enum.IsDefined(typeof(Failure), row.Failure))
                throw new InvalidDataException();
            return row;
        }
    }

    internal sealed class Scope : IDisposable
    {
        readonly int previous = current.Value;
        internal Scope() { current.Value = Interlocked.Increment(ref next) & 0x7fffffff; }
        public void Dispose() { current.Value = previous; }
    }
    internal static Scope Begin(TraceEvent mark, int value = 0)
    {
        var scope = new Scope();
        Mark(mark, value);
        return scope;
    }
    internal static bool MemoryOnly => path == null || unavailable;
    static Failure Classify(Exception e) => e switch
    {
        null => Failure.None,
        OperationCanceledException _ => Failure.Cancel,
        UnauthorizedAccessException _ => Failure.Access,
        SecurityException _ => Failure.Access,
        InvalidDataException _ => Failure.Validation,
        CryptographicException _ => Failure.Crypto,
        IOException _ => Failure.IO,
        TimeoutException _ => Failure.Timeout,
        System.Net.Http.HttpRequestException _ => Failure.Network,
        System.Net.WebException _ => Failure.Network,
        System.Net.WebSockets.WebSocketException _ => Failure.Network,
        COMException _ => Failure.Windows,
        System.ComponentModel.Win32Exception _ => Failure.Windows,
        FormatException _ => Failure.Format,
        ArgumentException _ => Failure.Format,
        InvalidOperationException _ => Failure.State,
        _ => Failure.Other
    };

    internal static void Mark(TraceEvent what, int value = 0, Exception failure = null, long ms = 0)
    {
        if (what < TraceEvent.Start || what > TraceEvent.VoiceContextRoute) return;
        var row = new Row { Utc = DateTime.UtcNow.Ticks, Run = run, Id = current.Value, Event = what, Version = version,
            Elapsed = (int)Math.Max(0, Math.Min(int.MaxValue, ms)), Value = value, Failure = Classify(failure),
            Error = failure?.HResult ?? 0, Cause = failure?.InnerException?.HResult ?? 0 };
        lock (gate)
        {
            if (rows.Count == Capacity) rows.Dequeue();
            rows.Enqueue(row);
            ++revision;
        }
    }

    static void LoadHistory()
    {
        waitingForHistory = false;
        if (pendingClear) return;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var input = new BinaryReader(stream);
            if (stream.Length < 8 || stream.Length > 8 + Capacity * RecordBytes ||
                input.ReadInt32() != Signature) throw new InvalidDataException();
            int count = input.ReadInt32();
            if (count < 0 || count > Capacity || stream.Length != 8 + count * RecordBytes) throw new InvalidDataException();
            var saved = new Row[count];
            for (int i=0; i<count; ++i) saved[i] = Row.Read(input);
            lock (gate)
            {
                var all = saved.Concat(rows).ToArray();
                rows.Clear();
                foreach (var r in all.Skip(Math.Max(0, all.Length - Capacity))) rows.Enqueue(r);
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException)
        {
            unavailable = true;
        }
        catch
        {
            unavailable = waitingForHistory = true;
        }
    }

    internal static void Start(string folder)
    {
        lock (files)
        {
            if (writer != null) return;
            unavailable = pendingClear = waitingForHistory = false;
            try
            {
                path = Path.Combine(Path.GetFullPath(folder), "recent.events");
                // A locked file may outlive the process which cleared it. Do
                // not re-import records awaiting a deferred deletion.
                pendingClear = File.Exists(path + ".cleared");
                LoadHistory();
            }
            catch { unavailable = true; }
            Mark(TraceEvent.Start, Environment.OSVersion.Version.Build);
            writer = new Timer(_ =>
            {
                if (Interlocked.Exchange(ref writing, 1) != 0) return;
                try { Flush(); } finally { Volatile.Write(ref writing, 0); }
            }, null, 1200, 2500);
        }
    }

    // A slow or unavailable preferences volume never blocks an input callback.
    internal static void Flush()
    {
        lock (files)
        {
            if (path == null) return;
            if (waitingForHistory)
            {
                LoadHistory();
                if (waitingForHistory) return;
            }
            long seq;
            Row[] snapshot;
            lock (gate)
            {
                if (revision == flushed) return;
                seq = revision;
                snapshot = rows.ToArray();
            }
            string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (snapshot.Length == 0)
                {
                    File.Delete(path);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var output = new BinaryWriter(new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                    {
                        output.Write(Signature); output.Write(snapshot.Length);
                        foreach (var row in snapshot) row.Write(output);
                    }
                    if (File.Exists(path)) File.Replace(stage, path, null, true);
                    else File.Move(stage, path);
                }
                if (pendingClear)
                {
                    File.Delete(path + ".cleared");
                    pendingClear = false;
                }
                flushed = seq;
                unavailable = false;
            }
            catch
            {
                unavailable = true;
                if (pendingClear)
                {
                    try
                    {
                        using var marker = new FileStream(path + ".cleared", FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
                    }
                    catch { }
                }
                try { File.Delete(stage); } catch { }
            }
        }
    }
    internal static void Stop()
    {
        lock (files)
        {
            writer?.Dispose();
            writer = null;
            Flush();
            if (path != null && !unavailable)
                lock (gate) { rows.Clear(); revision = flushed = 0; }
            path = null;
        }
    }
    internal static void Clear()
    {
        lock (files)
        {
            waitingForHistory = false;
            pendingClear = path != null;
            lock (gate) { rows.Clear(); ++revision; }
            Flush();
        }
    }

    static bool IsRenameProbe(TraceEvent what) =>
        what == TraceEvent.SettingsCommitSource || what == TraceEvent.SettingsCommitDestination;

    static string EnglishLogLabel(TraceEvent what) => what switch
    {
        TraceEvent.SettingsLockRetry => "Settings writer lock failed · attempt",
        TraceEvent.SettingsCommitRetry => "Settings file replacement failed · attempt",
        TraceEvent.SettingsCommitSource => "Staging file delete access · Win32 result",
        TraceEvent.SettingsCommitDestination => "Destination file delete access · Win32 result",
        TraceEvent.SettingsCommitFallback => "Handle replacement unavailable · Win32 result",
        TraceEvent.LiveConnect => "Opening realtime WebSocket",
        TraceEvent.LiveSetup => "Waiting for realtime session setup",
        TraceEvent.LiveSetupSent => "Waiting for realtime session confirmation",
        TraceEvent.LiveReady => "Realtime session ready",
        TraceEvent.LiveDown => "Fell back to local transcription",
        TraceEvent.LiveProxyStatus => "Realtime proxy CONNECT · HTTP status",
        TraceEvent.LiveUpgradeStatus => "Realtime WebSocket upgrade · HTTP status",
        TraceEvent.VoiceSignal => "First microphone signal · level (0–100)",
        TraceEvent.VoiceQuiet => "No speech onset · received PCM (1=yes)",
        TraceEvent.VoiceQuietPeak => "Peak microphone level before no-speech warning (0–100)",
        TraceEvent.SpeechOnset => "Speech onset · 1=PCM, 2=weak PCM, 3=local recognizer",
        TraceEvent.VoiceWorkerTimeout => "Enhanced speech worker timed out · 1=initialization, 2=decoding",
        TraceEvent.VoiceContextRoute => "Realtime intent rechecked with context · 1=clarification, 2=continuation",
        TraceEvent.TurnFailure => "Speech routing failed · 1=service envelope, 2=intent schema, 3=ungrounded app, 4=invalid typed intent",
        _ => what.ToString()
    };

    internal static string Label(TraceEvent what) => UiText.IsEnglish ? EnglishLogLabel(what) : what switch
    {
        TraceEvent.Start => "启动 · 系统版本",
        TraceEvent.Exit => "关闭",
        TraceEvent.UiError => "界面异常",
        TraceEvent.SettingsLoad => "读取本机设置",
        TraceEvent.SettingsBackup => "使用备份",
        TraceEvent.SettingsFallback => "使用默认设置",
        TraceEvent.SettingsSave => "保存设置 · 模型数",
        TraceEvent.CopyChoice => "整理模型与偏好",
        TraceEvent.Validate => "检查设置",
        TraceEvent.Encode => "序列化设置",
        TraceEvent.Encrypt => "Windows 账户加密",
        TraceEvent.CreateFolder => "打开设置目录",
        TraceEvent.TakeLock => "锁定设置文件",
        TraceEvent.ReadPrimary => "读取主设置",
        TraceEvent.ReadBackups => "读取备份",
        TraceEvent.CompareRevision => "比对版本",
        TraceEvent.RotateOlder => "更新较早备份",
        TraceEvent.OlderBackupDeferred => "暂缓更新较早备份",
        TraceEvent.RotateBackup => "更新最近备份",
        TraceEvent.BackupDeferred => "暂缓更新最近备份",
        TraceEvent.StageWrite => "写入临时文件",
        TraceEvent.CommitFile => "替换设置文件",
        TraceEvent.SettingsLockRetry => "等待设置写入锁 · 尝试次数",
        TraceEvent.SettingsCommitRetry => "Windows 文件替换失败 · 尝试次数",
        TraceEvent.SettingsCommitSource => "临时文件的替换访问探测 · Windows 错误码",
        TraceEvent.SettingsCommitDestination => "主设置的替换访问探测 · Windows 错误码",
        TraceEvent.Saved => "加密保存成功",
        TraceEvent.TryOnce => "仅本次使用",
        TraceEvent.ApplyChoice => "应用模型设置",
        TraceEvent.CheckChoice => "检查服务参数",
        TraceEvent.SwitchModel => "切换模型",
        TraceEvent.SaveConflict => "另一实例已更新",
        TraceEvent.RetryRead => "文件占用后重读",
        TraceEvent.UiApplyFailure => "刷新面板失败",
        TraceEvent.Catalog => "获取模型列表",
        TraceEvent.HttpDirect => "请求 · 直连",
        TraceEvent.HttpProxy => "请求 · 系统代理",
        TraceEvent.HttpResponse => "HTTP 状态",
        TraceEvent.ServiceError => "服务请求失败",
        TraceEvent.ModelRoute => "模型理解要求",
        TraceEvent.TargetName => "按名称定位 · 匹配数",
        TraceEvent.TargetFocus => "沿用当前应用",
        TraceEvent.TargetMissing => "未匹配到应用",
        TraceEvent.TargetAmbiguous => "需要区分窗口",
        TraceEvent.TargetRestored => "已还原目标",
        TraceEvent.TaskStart => "开始任务",
        TraceEvent.ReadControls => "读取控件 · 数量",
        TraceEvent.ReadPicture => "获取画面 · 路径编号",
        TraceEvent.MixedWindow => "混合进程 · 仅用控件",
        TraceEvent.NoPicture => "画面不可用 · 仅用控件",
        TraceEvent.NoControls => "缺少可用控件",
        TraceEvent.Plan => "规划 · 轮次",
        TraceEvent.Reconsider => "消除重复确认",
        TraceEvent.ModelAsk => "模型需要补充信息",
        TraceEvent.ModelAnswer => "模型回复",
        TraceEvent.Dispatch => "投递操作",
        TraceEvent.Receipt => "动作回读",
        TraceEvent.Done => "任务完成 · 动作数",
        TraceEvent.Cancelled => "取消任务",
        TraceEvent.TaskFailure => "任务中断",
        TraceEvent.VoiceStart => "启动收音",
        TraceEvent.VoiceReady => "开始收音",
        TraceEvent.VoiceLost => "收音中断",
        TraceEvent.VoiceRetry => "恢复收音 · 次数",
        TraceEvent.VoicePaused => "已静音",
        TraceEvent.VoiceStop => "结束收音",
        TraceEvent.LocalText => "本机转写",
        TraceEvent.GoogleLive => "连接 Gemini Live",
        TraceEvent.OpenAiLive => "连接 OpenAI Realtime",
        TraceEvent.LiveReady => "实时连接就绪",
        TraceEvent.AudioStart => "开始传输语音",
        TraceEvent.LiveResult => "实时意图已返回",
        TraceEvent.LiveDown => "改回本机转写",
        TraceEvent.StopLocal => "本机停止口令",
        TraceEvent.Correction => "改口 · 暂停投递",
        TraceEvent.VoiceWarmup => "预热本机语音",
        TraceEvent.VoiceCold => "释放语音模型",
        TraceEvent.VoiceFailure => "本机识别器异常",
        TraceEvent.LiveSetup => "实时初始化",
        TraceEvent.LiveCommit => "提交本句",
        TraceEvent.LiveRead => "等待实时意图",
        TraceEvent.VoiceLimit => "达到请求上限",
        TraceEvent.AwaitingInput => "等待补充",
        TraceEvent.DeviceStall => "音频设备无数据",
        TraceEvent.LiveServiceError => "实时服务错误",
        TraceEvent.TurnFailure => "语音判断失败",
        TraceEvent.LivePreview => "语音预选应用",
        TraceEvent.RecheckTarget => "复查目标",
        TraceEvent.DataRecovery => "恢复本机设置",
        TraceEvent.VoiceRelease => "结束语音会话",
        TraceEvent.SelectionChanged => "应用选择已变化",
        TraceEvent.TaskRoute => "任务处理方式",
        TraceEvent.SurfaceIntent => "识别应用入口",
        TraceEvent.IconInvoked => "调用任务栏图标",
        TraceEvent.SurfaceMiss => "未匹配到应用入口",
        TraceEvent.SurfaceAmbiguous => "应用入口不唯一",
        TraceEvent.SurfaceUncertain => "已投递，结果待核对",
        TraceEvent.LaunchRequested => "请求启动应用",
        TraceEvent.ActivateWindow => "切换到应用",
        TraceEvent.RestoreRequest => "请求还原窗口",
        TraceEvent.RestoreTimeout => "等候还原超时",
        TraceEvent.TargetChanged => "目标身份已变化",
        TraceEvent.PointStyle => "落点受窗口样式限制 · 样式位",
        TraceEvent.VoicePcm => "收到首批麦克风采样",
        TraceEvent.VoiceSignal => "检测到麦克风信号 · 峰值",
        TraceEvent.VoiceQuiet => "暂未检测到声音 · 是否收到采样",
        TraceEvent.VoiceQuietPeak => "未检测到语音前的麦克风峰值（0–100）",
        TraceEvent.SpeechOnset => "检测到语音起句",
        TraceEvent.VoiceWorkerTimeout => "增强语音进程超时 · 1=初始化，2=解码",
        TraceEvent.VoiceInputFailure => "麦克风读取异常",
        _ => what.ToString()
    };
    static bool Issue(Row row) =>
        row.Failure != Failure.None && row.Failure != Failure.Cancel ||
        row.Event == TraceEvent.HttpResponse && row.Value >= 400 ||
        row.Event == TraceEvent.LiveProxyStatus && row.Value / 100 != 2 ||
        row.Event == TraceEvent.LiveUpgradeStatus && row.Value != 101 ||
        row.Event == TraceEvent.LiveDown || row.Event == TraceEvent.DeviceStall ||
        row.Event == TraceEvent.SurfaceUncertain || row.Event == TraceEvent.TargetMissing ||
        row.Event == TraceEvent.RestoreTimeout || row.Event == TraceEvent.SaveConflict ||
        row.Event == TraceEvent.VoiceLost || row.Event == TraceEvent.MixedWindow ||
        row.Event == TraceEvent.NoPicture || row.Event == TraceEvent.NoControls ||
        row.Event == TraceEvent.SettingsBackup || row.Event == TraceEvent.SettingsFallback ||
        row.Event == TraceEvent.TaskFailure || row.Event == TraceEvent.VoiceFailure ||
        row.Event == TraceEvent.SurfaceMiss || row.Event == TraceEvent.TargetChanged ||
        IsRenameProbe(row.Event) && row.Value != 0;
    // The narrow panel puts the stage and Windows code first. Copy and export
    // still carry the precise timestamp, version, session and call group.
    internal static string Preview(int limit, bool onlyIssues)
    {
        Row[] snapshot;
        lock (gate) snapshot = rows.ToArray();
        var output = new StringBuilder();
        int count = 0, lastDay = -1, lastVersion = -1;
        for (int i = snapshot.Length - 1; i >= 0 && count < limit; --i)
        {
            var row = snapshot[i];
            if (onlyIssues && !Issue(row)) continue;
            var local = new DateTime(row.Utc, DateTimeKind.Utc).ToLocalTime();
            int day = local.Year * 1000 + local.DayOfYear;
            if (day != lastDay || lastVersion != row.Version)
            {
                output.Append(local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    .Append("    RCEasyControl ").Append(row.Version/1000000).Append('.')
                    .Append(row.Version/1000%1000).Append('.').Append(row.Version%1000).AppendLine();
                lastDay = day;
                lastVersion = row.Version;
            }
            output.Append(local.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append("  ").Append(EnglishLogLabel(row.Event));
            if (row.Value != 0 || IsRenameProbe(row.Event)) output.Append("  ").Append(row.Value);
            if (row.Elapsed > 0) output.Append("  ").Append(row.Elapsed).Append(" ms");
            if (row.Failure != Failure.None)
            {
                output.Append("  0x").Append(row.Error.ToString("X8"));
                if (row.Cause != 0) output.Append(" / 0x").Append(row.Cause.ToString("X8"));
            }
            output.Append("  [").Append(row.Event).AppendLine("]");
            ++count;
        }
        return count == 0 ? (onlyIssues ? "No issues recorded." : "No log entries yet.") : output.ToString();
    }
    internal static string Report(int limit = Capacity, bool latestFirst = false)
    {
        Row[] snapshot;
        lock (gate) snapshot = rows.ToArray();
        var output = new StringBuilder();
        output.AppendLine("RCEasyControl  ·  Detailed log  ·  Local time");
        output.AppendLine("Time  Session/group  Version  Event  Value  Elapsed  Errors");
        var data = snapshot.Skip(Math.Max(0, snapshot.Length - Math.Max(0,limit)));
        if (latestFirst) data = data.Reverse();
        foreach (var row in data)
        {
            output.Append(new DateTime(row.Utc, DateTimeKind.Utc).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append("  ").Append(row.Run.ToString("X8")).Append('/').Append(row.Id).Append("  ")
                .Append(row.Version/1000000).Append('.').Append(row.Version/1000%1000).Append('.').Append(row.Version%1000)
                .Append("  ").Append(EnglishLogLabel(row.Event)).Append(" [").Append(row.Event).Append(']');
            if (row.Value != 0 || IsRenameProbe(row.Event)) output.Append("  n=").Append(row.Value);
            if (row.Elapsed != 0) output.Append("  ").Append(row.Elapsed).Append(" ms");
            if (row.Failure != Failure.None)
            {
                output.Append("  ").Append(row.Failure).Append(" 0x").Append(row.Error.ToString("X8"));
                if (row.Cause != 0) output.Append(" / 0x").Append(row.Cause.ToString("X8"));
            }
            output.AppendLine();
        }
        return output.ToString();
    }
}
