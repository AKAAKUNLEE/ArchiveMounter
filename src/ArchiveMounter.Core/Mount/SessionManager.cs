using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Overlay;
using ArchiveMounter.Core.Vfs;
using ArchiveMounter.Core.Writeback;

namespace ArchiveMounter.Core.Mount
{
    public enum SessionState
    {
        Idle = 0,
        Mounting = 1,
        Mounted = 2,
        Draining = 3,
        Flushing = 4,
        Unmounting = 5,
        Closed = 6,
        Error = 7
    }

    /// <summary>“下次打开”二选一的用户决策。</summary>
    public enum OpenChoice
    {
        /// <summary>加载改动后的版本（默认，保留 overlay）。</summary>
        LoadWithChanges = 0,
        /// <summary>暂时加载原始包（overlay 保留可随时恢复）。</summary>
        LoadOriginal = 1,
        /// <summary>丢弃全部改动与备份。</summary>
        DiscardChanges = 2
    }

    /// <summary>持久化到 sessions\&lt;id&gt;.json 的会话心跳。</summary>
    public class SessionRecord
    {
        public string Id { get; set; }
        public string ArchivePath { get; set; }
        public string DataRoot { get; set; }
        public string DriveLetter { get; set; }
        public string MountPoint { get; set; }
        public bool Writable { get; set; }
        public int Pid { get; set; }
        public DateTime Started { get; set; }
        public DateTime Heartbeat { get; set; }
    }

    /// <summary>
    /// 会话编排：状态机 + 心跳文件 + 残留挂载清理 + 打开时决策。
    /// <para>状态迁移都是单向且串行的（<see cref="_stateGate"/>），Dokan 回调只需读 <see cref="Current"/>。</para>
    /// </summary>
    public class SessionManager : IDisposable
    {
        private readonly SemaphoreSlim _stateGate = new SemaphoreSlim(1, 1);
        private readonly object _gate = new object();
        private readonly string _sessionsDir;
        private SessionState _state = SessionState.Idle;
        private Timer _heartbeat;
        private volatile bool _disposed;

        public string Id { get; private set; }
        public string ArchivePath { get; private set; }
        public string DataRoot { get; private set; }
        public string DriveLetter { get; set; }
        public string MountPoint { get; set; }

        public ArchiveFileSystem FileSystem { get; private set; }
        public FlushCoordinator Flush { get; private set; }
        public BackupManager Backups { get; set; }
        public SevenZipEngine Engine { get; private set; }
        public AppSettings Settings { get; set; }

        /// <summary>挂载是否可写（可读可写模式）。</summary>
        public bool Writable
        {
            get { return FileSystem != null && FileSystem.Writable; }
            set { if (FileSystem != null) FileSystem.Writable = value; }
        }

        public SessionState Current
        {
            get { lock (_gate) return _state; }
        }

        public event EventHandler<SessionState> StateChanged;
        public event EventHandler<string> Warning;

        private SessionManager()
        {
            _sessionsDir = string.Empty;
        }

        public SessionManager(string dataRoot, string sessionsDir)
        {
            DataRoot = dataRoot;
            _sessionsDir = sessionsDir;
            Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            try { Directory.CreateDirectory(_sessionsDir); } catch { }
        }

        // ------------------------------------------------------------ 打开会话

        /// <summary>
        /// 打开归档并构建会话（不挂载驱动）。choice 决定是否应用历史改动。
        /// </summary>
        public static async Task<SessionManager> OpenAsync(
            string archivePath,
            string dataRoot,
            string sessionsDir,
            SevenZipEngine engine,
            AppSettings settings,
            OpenChoice choice = OpenChoice.LoadWithChanges,
            string password = null,
            CancellationToken ct = default)
        {
            if (!File.Exists(archivePath)) throw new FileNotFoundException("归档不存在: " + archivePath, archivePath);

            var mgr = new SessionManager(dataRoot, sessionsDir);
            mgr.ArchivePath = Path.GetFullPath(archivePath);
            mgr.DataRoot = dataRoot;
            mgr.Engine = engine;
            mgr.Settings = settings;

            string key = BuildKey(mgr.ArchivePath);
            string stateDir = Path.Combine(dataRoot, "sessions", key);
            Directory.CreateDirectory(stateDir);

            // 记录打开时原包指纹：回写会改大小/mtime，指纹只作「外部改动」判定，不参与目录命名。
            try
            {
                File.WriteAllText(Path.Combine(stateDir, "session.meta"),
                    ArchiveFingerprint.Signature(mgr.ArchivePath) + Environment.NewLine +
                    mgr.ArchivePath + Environment.NewLine +
                    DateTime.UtcNow.ToString("o"));
            }
            catch (Exception ex) { FileLog.Warn("写会话元数据失败: " + ex.Message); }

            var overlay = new OverlayStore(Path.Combine(stateDir, "overlay"));
            var journal = new ChangeJournal(stateDir);

            switch (choice)
            {
                case OpenChoice.DiscardChanges:
                    journal.Clear();
                    overlay.ClearAll();
                    FileLog.Info("已丢弃历史改动: " + key);
                    break;
                case OpenChoice.LoadOriginal:
                    // 不删除改动，只是本次运行不加载（journal 先备份为 .parked，可恢复）
                    mgr.ParkChanges(stateDir, journal, overlay);
                    break;
                default:
                    journal.Load();
                    break;
            }

            int keep = settings == null ? 2 : Math.Max(0, settings.BackupKeepCount);
            mgr.Backups = new BackupManager(Path.Combine(dataRoot, "backups"), keep);

            var index = await ArchiveIndex.LoadAsync(mgr.ArchivePath, engine, password, ct).ConfigureAwait(false);

            int cacheMb = settings == null ? 512 : Math.Max(32, settings.SpoolCacheMb);
            var spool = new SpoolManager(Path.Combine(dataRoot, "spool"), cacheMb, engine);

            mgr.FileSystem = new ArchiveFileSystem(mgr.ArchivePath, index, overlay, journal, spool, engine);
            mgr.FileSystem.Password = password;
            // 默认进入只读保护模式：原包永不改动
            mgr.FileSystem.Writable = choice == OpenChoice.DiscardChanges && settings != null && settings.WritableByDefault;

            mgr.Flush = new FlushCoordinator(mgr.ArchivePath, journal, overlay, engine, mgr.Backups)
            {
                Password = password,
                BackupEnabled = settings == null || settings.BackupBeforeWriteBack,
                VerifyAfterWrite = true
            };

            mgr.SetState(SessionState.Idle);
            FileLog.Info("会话已打开: " + mgr.ArchivePath + " (" + index.Source + ", " + index.FileCount + " 文件)");
            return mgr;
        }

        /// <summary>把当前改动“暂存”起来（选择加载原始时），可随时恢复。</summary>
        private void ParkChanges(string stateDir, ChangeJournal journal, OverlayStore overlay)
        {
            try
            {
                string park = Path.Combine(stateDir, "parked-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(park);
                string j = Path.Combine(stateDir, "journal.tsv");
                string w = Path.Combine(stateDir, "whiteouts.tsv");
                if (File.Exists(j)) File.Move(j, Path.Combine(park, "journal.tsv"));
                if (File.Exists(w)) File.Move(w, Path.Combine(park, "whiteouts.tsv"));
                // overlay 实体必须一起移走：Exists() 只要看到 overlay 文件就判定存在，
                // 只移走 journal 会让“加载原始包”仍然看到改动后的内容。
                string files = overlay.FilesDir;
                if (Directory.Exists(files) && Directory.EnumerateFileSystemEntries(files).Any())
                    Directory.Move(files, Path.Combine(park, "files"));
                Directory.CreateDirectory(files);
                // 内存状态必须与磁盘同步清空，否则本次会话仍把旧改动算作生效。
                journal.Clear();
                FileLog.Info("改动已暂存至 " + park + "（含 overlay 实体）");
            }
            catch (Exception ex)
            {
                FileLog.Warn("暂存改动失败: " + ex.Message);
            }
        }

        /// <summary>会话目录名：纯路径稳定哈希（回写改变大小/mtime 后仍指向同一目录）。</summary>
        private static string BuildKey(string archivePath)
        {
            return PathUtil.SafeFileName(Path.GetFileNameWithoutExtension(archivePath)) + "-" +
                   ArchiveFingerprint.PathHash(archivePath);
        }

        /// <summary>恢复此前暂存的改动（匹配最近一次暂存目录）。</summary>
        public bool UnparkChanges()
        {
            string stateDir = Path.Combine(DataRoot, "sessions", BuildKey(ArchivePath));
            if (!Directory.Exists(stateDir)) return false;
            var latest = Directory.GetDirectories(stateDir, "parked-*").OrderByDescending(d => d).FirstOrDefault();
            if (latest == null) return false;
            try
            {
                string j = Path.Combine(latest, "journal.tsv");
                if (File.Exists(j)) File.Copy(j, Path.Combine(stateDir, "journal.tsv"), true);
                string w = Path.Combine(latest, "whiteouts.tsv");
                if (File.Exists(w)) File.Copy(w, Path.Combine(stateDir, "whiteouts.tsv"), true);
                // overlay 实体一并搬回当前会话目录
                string parkedFiles = Path.Combine(latest, "files");
                string liveFiles = FileSystem.Overlay.FilesDir;
                if (Directory.Exists(parkedFiles))
                {
                    if (Directory.Exists(liveFiles)) Directory.Delete(liveFiles, true);
                    Directory.Move(parkedFiles, liveFiles);
                }
                FileSystem.Reload();
                FileLog.Info("已恢复暂存的改动: " + latest);
                return true;
            }
            catch (Exception ex)
            {
                FileLog.Warn("恢复暂存改动失败: " + ex.Message);
                return false;
            }
        }

        private void SetState(SessionState s)
        {
            SessionState old;
            lock (_gate)
            {
                if (_state == s) return;
                old = _state;
                _state = s;
            }
            var h = StateChanged;
            if (h != null) { try { h(this, s); } catch (Exception ex) { FileLog.Warn("状态回调异常: " + ex.Message); } }
            FileLog.Info("会话状态: " + old + " -> " + s);
        }

        // ------------------------------------------------------------ 挂载 / 卸载

        /// <summary>标记进入挂载（真正挂载驱动由 App 层调用 Dokan；此处负责心跳与状态）。</summary>
        public async Task BeginMountAsync(string driveLetter, CancellationToken ct = default)
        {
            await _stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Current == SessionState.Mounted) return;
                SetState(SessionState.Mounting);
                DriveLetter = driveLetter;
                MountPoint = driveLetter;
                WriteRecord();
                StartHeartbeat();
                SetState(SessionState.Mounted);
            }
            finally { _stateGate.Release(); }
        }

        public void MarkUnmounted()
        {
            StopHeartbeat();
            DeleteRecord();
            SetState(SessionState.Closed);
        }

        /// <summary>
        /// 卸载流程：停止接受写入 → 回写（可写模式）→ 释放挂载点 → 清理心跳。
        /// </summary>
        public async Task<FlushResult> UnmountAsync(bool flushPending = true, CancellationToken ct = default)
        {
            await _stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                SetState(SessionState.Draining);
                FlushResult r = null;
                if (flushPending && FileSystem != null && FileSystem.Journal.EffectiveCount > 0)
                {
                    SetState(SessionState.Flushing);
                    r = await Flush.FlushAsync(null, ct).ConfigureAwait(false);
                }
                SetState(SessionState.Unmounting);
                StopHeartbeat();
                DeleteRecord();
                SetState(SessionState.Closed);
                return r;
            }
            finally { _stateGate.Release(); }
        }

        /// <summary>挂载中切换到可写模式：立即回写已有改动（用户已二次确认）。</summary>
        public async Task<FlushResult> SwitchToWritableAsync(CancellationToken ct = default)
        {
            await _stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (FileSystem != null) FileSystem.Writable = true;
                if (FileSystem != null && FileSystem.Journal.EffectiveCount > 0)
                {
                    SetState(SessionState.Flushing);
                    var r = await Flush.FlushAsync(null, ct).ConfigureAwait(false);
                    SetState(Current == SessionState.Closed ? SessionState.Closed : SessionState.Mounted);
                    return r;
                }
                return new FlushResult { Success = true, NothingToDo = true, Message = "已切换为可读可写模式" };
            }
            finally { _stateGate.Release(); }
        }

        /// <summary>切回只读保护：停止后续回写，已有改动保留在改动区。</summary>
        public void SwitchToReadOnly()
        {
            if (FileSystem != null) FileSystem.Writable = false;
            FileLog.Info("已切换为只读保护模式，改动仅保留在改动区");
        }

        // ------------------------------------------------------------ 心跳与残留清理

        private void StartHeartbeat()
        {
            StopHeartbeat();
            _heartbeat = new Timer(_ => { try { WriteRecord(); } catch { } }, null, 0, 5000);
        }

        private void StopHeartbeat()
        {
            var t = Interlocked.Exchange(ref _heartbeat, null);
            if (t != null) { try { t.Dispose(); } catch { } }
        }

        public SessionRecord Snapshot()
        {
            return new SessionRecord
            {
                Id = Id,
                ArchivePath = ArchivePath,
                DataRoot = DataRoot,
                DriveLetter = DriveLetter,
                MountPoint = MountPoint,
                Writable = Writable,
                Pid = Process.GetCurrentProcess().Id,
                Started = DateTime.Now,
                Heartbeat = DateTime.Now
            };
        }

        private void WriteRecord()
        {
            try
            {
                var rec = Snapshot();
                string path = Path.Combine(_sessionsDir, Id + ".json");
                var json = JsonSerializer.Serialize(rec, new JsonSerializerOptions { WriteIndented = true });

                // 直接覆盖写：.tmp + File.Replace 在「心跳 Timer 回调」与「BeginMount/CleanupStale 读删」
                // 并发时，极易因目标文件被另一线程短暂占用而抛 "无法删除要被替换的文件"。
                // 心跳是幂等的状态快照（非事务数据），用 FileShare.Read 独占覆盖写即可，既避免 .tmp 残留，
                // 又让 CleanupStale 的 File.ReadAllText 能共享读到完整内容。
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
                using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
                {
                    w.Write(json);
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("写会话心跳失败: " + ex.Message);
            }
        }

        private void DeleteRecord()
        {
            try
            {
                string path = Path.Combine(_sessionsDir, Id + ".json");
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        /// <summary>清理残留会话（进程已退出）：删除心跳并清挂载点。</summary>
        public static List<SessionRecord> CleanupStale(string sessionsDir)
        {
            var stale = new List<SessionRecord>();
            if (!Directory.Exists(sessionsDir)) return stale;
            int self = Process.GetCurrentProcess().Id;
            foreach (var f in Directory.GetFiles(sessionsDir, "*.json"))
            {
                SessionRecord rec = null;
                try
                {
                    // 用 FileShare.ReadWrite 打开：避免与正在写入该心跳的 Timer 回调相互阻塞
                    // （File.ReadAllText 默认 FileShare.Read 会与 FileMode.Create/FileShare.Read 写冲突）。
                    using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs, new UTF8Encoding(false)))
                    {
                        string text = sr.ReadToEnd();
                        if (!string.IsNullOrWhiteSpace(text))
                            rec = JsonSerializer.Deserialize<SessionRecord>(text);
                    }
                }
                catch (Exception ex)
                {
                    FileLog.Warn("解析残留会话失败（将删除）: " + Path.GetFileName(f) + " " + ex.Message);
                }

                if (rec == null)
                {
                    try { File.Delete(f); } catch { }
                    continue;
                }

                // 判定存活：进程存在且心跳在 90s 内（自身永远视为存活，不被清理）
                bool alive = false;
                if (rec.Pid > 0)
                {
                    if (rec.Pid == self) alive = true;
                    else
                    {
                        try { alive = !Process.GetProcessById(rec.Pid).HasExited; } catch { alive = false; }
                    }
                }
                if (alive && DateTime.Now - rec.Heartbeat < TimeSpan.FromSeconds(90)) continue;

                stale.Add(rec);
                try { File.Delete(f); } catch { }
                FileLog.Info("清理残留会话: " + rec.Id + " (" + rec.ArchivePath + ")");
            }
            return stale;
        }

        /// <summary>某归档是否存在待写回的历史改动（用于“下次打开”提示）。</summary>
        public static ChangeJournalSummary Inspect(string dataRoot, string archivePath)
        {
            string key = BuildKey(Path.GetFullPath(archivePath));
            string stateDir = Path.Combine(dataRoot, "sessions", key);
            var summary = new ChangeJournalSummary { StateDir = stateDir };

            string j = Path.Combine(stateDir, "journal.tsv");
            if (!File.Exists(j)) return summary;

            var journal = new ChangeJournal(stateDir);
            try { journal.Load(); } catch { }
            var pending = journal.PendingWriteBack();
            summary.HasChanges = pending.Count > 0;
            summary.PendingCount = pending.Count;
            summary.PendingBytes = journal.PendingBytes();
            summary.AddCount = pending.Count(p => p.Kind == ChangeKind.Add);
            summary.ModifyCount = pending.Count(p => p.Kind == ChangeKind.Modify);
            summary.DeleteCount = pending.Count(p => p.Kind == ChangeKind.Delete || p.Kind == ChangeKind.RmDir);
            summary.RenameCount = pending.Count(p => p.Kind == ChangeKind.Rename);
            summary.LastChange = pending.Count == 0 ? (DateTime?)null : pending.Max(p => p.Time);
            return summary;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopHeartbeat();
            DeleteRecord();
            try { _stateGate.Dispose(); } catch { }
            if (FileSystem != null) FileSystem.Writable = false;
        }
    }

    public class ChangeJournalSummary
    {
        public string StateDir { get; set; }
        public bool HasChanges { get; set; }
        public int PendingCount { get; set; }
        public long PendingBytes { get; set; }
        public int AddCount { get; set; }
        public int ModifyCount { get; set; }
        public int DeleteCount { get; set; }
        public int RenameCount { get; set; }
        public DateTime? LastChange { get; set; }

        public string Describe()
        {
            if (!HasChanges) return "无待处理改动";
            return "新增 " + AddCount + " / 修改 " + ModifyCount + " / 删除 " + DeleteCount +
                   (RenameCount > 0 ? " / 重命名 " + RenameCount : string.Empty) +
                   "，共 " + PathUtil.FormatSize(PendingBytes);
        }
    }
}
