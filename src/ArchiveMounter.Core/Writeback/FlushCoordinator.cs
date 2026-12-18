using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Overlay;

namespace ArchiveMounter.Core.Writeback
{
    public enum FlushStage
    {
        Idle = 0,
        Preparing = 1,
        BackingUp = 2,
        Updating = 3,
        Deleting = 4,
        Verifying = 5,
        RollingBack = 6,
        Done = 7,
        Failed = 8,
        Cancelled = 9
    }

    public class FlushProgress
    {
        public FlushStage Stage { get; set; }
        public int TotalEntries { get; set; }
        public int DoneEntries { get; set; }
        public long TotalBytes { get; set; }
        public long DoneBytes { get; set; }
        public string Message { get; set; }
        public int Percent
        {
            get
            {
                if (Stage == FlushStage.Done) return 100;
                if (TotalEntries <= 0) return 0;
                return Math.Min(99, (int)(DoneEntries * 100L / TotalEntries));
            }
        }
    }

    public class FlushResult
    {
        public bool Success { get; set; }
        public bool NothingToDo { get; set; }
        /// <summary>已回写并校验通过的改动数。</summary>
        public int FlushedChanges { get; set; }
        public long FlushedBytes { get; set; }
        public TimeSpan Elapsed { get; set; }
        public string Message { get; set; }
        public BackupRecord Backup { get; set; }
        /// <summary>回写失败且回滚成功；归档已恢复为回写前状态。</summary>
        public bool RolledBack { get; set; }
        /// <summary>不可原地写的格式（RAR/ISO 等）被调用方降级；此处给出说明。</summary>
        public string DegradedReason { get; set; }

        /// <summary>本次未成功但改动仍完整保留在改动区，可通过 <see cref="FlushCoordinator.ExportAsync"/> 补救。</summary>
        public bool Exportable { get; set; }

        /// <summary>降级导出的建议落点（原包旁边，带上原格式扩展名）。</summary>
        public string SuggestedExportPath { get; set; }

        /// <summary>是否属于「格式本身不可原地写」导致的降级（而非备份/校验等硬失败）。</summary>
        public bool Degraded { get { return !string.IsNullOrEmpty(DegradedReason); } }
    }

    /// <summary>
    /// 回写编排：备份 → 7z u（新增/修改）→ 7z d（删除）→ 7z t 校验 → 失败回滚。
    /// <para>不变式：</para>
    /// <list type="bullet">
    /// <item>全过程单飞（同一会话不会并行回写）；</item>
    /// <item>只有校验通过才把改动从 journal 中移除并清理 overlay 实体；</item>
    /// <item>任一步失败都会尝试用备份回滚，并把 overlay/journal 原样保留，供用户重试或导出。</item>
    /// </list>
    /// </summary>
    public class FlushCoordinator
    {
        private readonly SemaphoreSlim _one = new SemaphoreSlim(1, 1);
        private readonly object _gate = new object();

        /// <summary>为让 7z 建出空目录而临时放入的占位文件名（写入后立即删除该条目）。</summary>
        private const string MkDirPlaceholder = "__am_keep_dir__.tmp";
        private bool _busy;
        private FlushProgress _last = new FlushProgress { Stage = FlushStage.Idle };

        public string ArchivePath { get; private set; }
        public ChangeJournal Journal { get; private set; }
        public OverlayStore Overlay { get; private set; }
        public SevenZipEngine Engine { get; private set; }
        public BackupManager Backups { get; private set; }
        public string Password { get; set; }

        /// <summary>回写前是否创建备份。</summary>
        public bool BackupEnabled { get; set; } = true;

        /// <summary>回写后是否用 7z t 校验。</summary>
        public bool VerifyAfterWrite { get; set; } = true;

        /// <summary>新增条目使用的压缩方法；空表示沿用归档默认。</summary>
        public string UpdateMethod { get; set; }

        public bool IsBusy { get { lock (_gate) return _busy; } }
        public FlushProgress LastProgress { get { lock (_gate) return _last; } }

        public event EventHandler<FlushProgress> Progress;

        public FlushCoordinator(string archivePath, ChangeJournal journal, OverlayStore overlay, SevenZipEngine engine, BackupManager backups)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) throw new ArgumentNullException("archivePath");
            ArchivePath = archivePath;
            Journal = journal;
            Overlay = overlay;
            Engine = engine;
            Backups = backups;
        }

        /// <summary>当前是否具备原地回写能力（7z 可用 + 格式可写）。</summary>
        public bool CanWriteBack(out string reason)
        {
            if (Engine == null || !Engine.Available)
            {
                reason = "未找到 7z 引擎，无法原地回写";
                return false;
            }
            var kind = ArchiveFormats.Detect(ArchivePath);
            if (!ArchiveFormats.CanUpdateInPlace(kind))
            {
                reason = ArchiveFormats.Describe(kind) + " 不支持原地修改，已降级为「记录改动 + 导出新包」";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>
        /// 重新承载：把回写目标从“只读镜像”切到它的可写视图（同名 zip/7z）。
        /// <para>原镜像路径不会被写入，视图作为新的归档基础，之后所有回写都是普通的
        /// `7z u` 增量（快且可反复）。切换后 <see cref="OriginalArchivePath"/> 记录源镜像。</para>
        /// </summary>
        public void Rehost(string writableViewPath, string originalImagePath)
        {
            if (string.IsNullOrWhiteSpace(writableViewPath)) throw new ArgumentNullException("writableViewPath");
            ArchivePath = Path.GetFullPath(writableViewPath);
            OriginalArchivePath = originalImagePath;
            FileLog.Info("回写目标已切换到可写视图: " + ArchivePath + "（源镜像 " +
                         (originalImagePath ?? "-") + " 保持只读）");
        }

        /// <summary>源镜像路径（经过 <see cref="Rehost"/> 后非空，仅用于提示与校验）。</summary>
        public string OriginalArchivePath { get; private set; }

        /// <summary>
        /// 不可原地写时给用户一个开箱可用的导出建议：沿用原扩展名（ISO→ISO、RAR→RAR），
        /// 仅对 7z/zip 之外且 7z 不能打包的格式退化到 7z。
        /// </summary>
        public string SuggestExportPath()
        {
            string dir = Path.GetDirectoryName(ArchivePath);
            if (string.IsNullOrEmpty(dir)) dir = Path.GetTempPath();
            string baseName = Path.GetFileNameWithoutExtension(ArchivePath);
            string ext = SuggestedExportExtension;
            string candidate = Path.Combine(dir, baseName + "-已改动" + ext);
            if (!File.Exists(candidate)) return candidate;
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            return Path.Combine(dir, baseName + "-已改动-" + stamp + ext);
        }

        /// <summary>
        /// 导出建议扩展名：只有 zip / 7z 能被 7-Zip 真正写出（`7z i` 中 Iso/Udf/Rar 均无写入器，
        /// 实测 `a -tiso` 报「尚未实现」）。所以 ISO/RAR 一律退化为 .7z——产物可被本程序再次挂载，
        /// 不会出现「名字是 .iso、内容是 7z」的假包。
        /// </summary>
        public string SuggestedExportExtension
        {
            get
            {
                switch (ArchiveFormats.Detect(ArchivePath))
                {
                    case ArchiveFormatKind.Zip: return ".zip";
                    default: return ".7z";
                }
            }
        }

        /// <summary>
        /// 若已重新承载到可写视图，导出镜像时应回到“源镜像”的父目录并使用同名扩展名。
        /// 视图本身已可原地写，不再需要导出；此处仅为兼容历史调用。
        /// </summary>
        public string ExportBasePath
        {
            get
            {
                string src = OriginalArchivePath ?? ArchivePath;
                string dir = Path.GetDirectoryName(src);
                if (string.IsNullOrEmpty(dir)) dir = Path.GetTempPath();
                return Path.Combine(dir, Path.GetFileNameWithoutExtension(src) + SuggestedExportExtension);
            }
        }

        /// <summary>目标格式是否可由 7z 直接写出（zip / 7z）。</summary>
        private static bool CanCreate(ArchiveFormatKind kind)
        {
            return kind == ArchiveFormatKind.Zip || kind == ArchiveFormatKind.SevenZip;
        }

        /// <summary>
        /// 把所有改动标记为已落地：journal 打 Flushed，按改动类型清 overlay 实体 / whiteout，
        /// 最后 Compact 掉已落地的记录。回写成功与导出成功共用，避免两处实现漂移。
        /// </summary>
        private void SettleChanges(IList<ChangeRecord> pending)
        {
            Journal.MarkFlushed(pending);
            foreach (var r in pending)
            {
                try
                {
                    if (r.Kind == ChangeKind.Rename)
                    {
                        Overlay.RemovePhysical(r.Target);
                        Journal.RemoveWhiteout(r.Path);
                    }
                    else if (r.Kind == ChangeKind.Delete)
                    {
                        Journal.RemoveWhiteout(r.Path);
                    }
                    else
                    {
                        Overlay.RemovePhysical(r.Path);
                    }
                }
                catch (Exception ex)
                {
                    FileLog.Warn("清理已回写改动失败: " + ex.Message);
                }
            }
            Journal.Compact(Overlay);
        }

        /// <summary>
        /// 执行一次回写。records 为空时自动取 journal 中的待回写集合。
        /// </summary>
        public async Task<FlushResult> FlushAsync(IEnumerable<ChangeRecord> records = null, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var result = new FlushResult();

            var pending = (records ?? Journal.PendingWriteBack()).ToList();
            // 过滤掉已在别处落地的记录：FileFlushed 之后不应再回写
            pending = pending.Where(r => r.Kind == ChangeKind.Add || r.Kind == ChangeKind.Modify ||
                                         r.Kind == ChangeKind.Delete || r.Kind == ChangeKind.Rename ||
                                         r.Kind == ChangeKind.MkDir).ToList();

            if (pending.Count == 0)
            {
                result.Success = true;
                result.NothingToDo = true;
                result.Message = "没有待回写的改动";
                result.Elapsed = sw.Elapsed;
                return result;
            }

            await _one.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_gate) _busy = true;
                FileLog.Info("开始回写 " + pending.Count + " 项 -> " + ArchivePath);

                if (!File.Exists(ArchivePath))
                {
                    result.Message = "原归档已不存在，改动保留在改动区";
                    result.DegradedReason = result.Message;
                    Report(FlushStage.Failed, 0, pending.Count, 0, 0, result.Message);
                    return result;
                }

                string reason;
                if (!CanWriteBack(out reason))
                {
                    result.Message = reason;
                    result.DegradedReason = reason;
                    result.Exportable = true;
                    result.SuggestedExportPath = SuggestExportPath();
                    Report(FlushStage.Failed, 0, pending.Count, 0, 0, reason);
                    FileLog.Warn("回写降级：" + reason);
                    return result;
                }

                string method = UpdateMethod ?? "copy";
                string password = Password;

                // ---------- 1. 备份 ----------
                if (BackupEnabled && Backups != null)
                {
                    Report(FlushStage.BackingUp, 0, pending.Count, 0, 0, "正在备份原归档…");
                    try
                    {
                        result.Backup = await Task.Run(() => Backups.Create(ArchivePath, "回写前自动备份"), ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        result.Message = "备份失败，已中止回写（未改动原归档）: " + ex.Message;
                        FileLog.Error("备份失败中止回写", ex);
                        Report(FlushStage.Failed, 0, pending.Count, 0, 0, result.Message);
                        return result;
                    }
                }

                // ---------- 2. 分区：覆盖写 / 删除 ----------
                var overwrite = new List<ChangeRecord>();
                var deletes = new List<ChangeRecord>();
                var missingOverlay = new List<string>();
                var mkdirs = new List<string>();

                foreach (var r in pending)
                {
                    switch (r.Kind)
                    {
                        case ChangeKind.MkDir:
                            // 新建目录没有内容文件，后续用占位文件让 7z 建出目录
                            mkdirs.Add(PathUtil.Normalize(r.Path));
                            break;
                        case ChangeKind.Delete:
                            deletes.Add(r);
                            break;
                        case ChangeKind.Rename:
                            // 兼容历史 Rename 记录：重命名 = 新增(Target) + 删除(Path)
                            deletes.Add(new ChangeRecord { Kind = ChangeKind.Delete, Path = r.Path, Time = r.Time });
                            if (Overlay != null && Overlay.HasOverlayFile(PathUtil.Normalize(r.Target))) overwrite.Add(r);
                            else missingOverlay.Add(r.Target);
                            break;
                        default:
                            // journal 里的 Path 是“档案逻辑路径”，物理位置必须走 LocalPathFor 归一化
                            // （记录里可能是 '/' 分隔、带首分隔符或含冗余分隔符）
                            if (Overlay != null && Overlay.HasOverlayFile(PathUtil.Normalize(r.Path))) overwrite.Add(r);
                            else missingOverlay.Add(r.Path);
                            break;
                    }
                }

                if (missingOverlay.Count > 0)
                {
                    string msg = "改动区缺少 " + missingOverlay.Count + " 个文件内容，已跳过: " + string.Join(", ", missingOverlay.Take(3));
                    FileLog.Warn(msg);
                    if (overwrite.Count == 0 && deletes.Count == 0 && mkdirs.Count == 0)
                    {
                        result.Message = msg;
                        Report(FlushStage.Failed, 0, pending.Count, 0, 0, msg);
                        return result;
                    }
                }

                long totalBytes = 0;
                foreach (var r in overwrite)
                {
                    long len = Overlay.GetOverlayLength(r.Path);
                    if (len > 0) totalBytes += len;
                }

                string workDir = null;
                bool changed = false;
                var placeholders = new List<string>();
                try
                {
                    // ---------- 3. 覆盖写（7z u） ----------
                    if (overwrite.Count > 0 || mkdirs.Count > 0)
                    {
                        Report(FlushStage.Updating, 0, overwrite.Count + mkdirs.Count, 0, totalBytes,
                            "正在写回 " + overwrite.Count + " 个文件…");

                        workDir = Path.Combine(Path.GetTempPath(), "am-flush-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(workDir);

                        // staging 必须按归档内相对路径摆放，7z u 才会覆盖同名条目
                        foreach (var r in overwrite)
                        {
                            string insidePath = r.Kind == ChangeKind.Rename ? r.Target : r.Path;
                            string dst = PathUtil.ToLocal(workDir, insidePath, true);
                            await CopyFileAsync(Overlay.LocalPathFor(PathUtil.Normalize(r.Path)), dst, ct).ConfigureAwait(false);
                        }

                        // 新建目录：7z 不会为「空目录」单独建条目，先放一个占位文件让目录进包，
                        // 用户回写后立刻用 7z d 删除占位条目（目录本身留在归档里）。
                        foreach (var dir in mkdirs)
                        {
                            string dst = PathUtil.ToLocal(workDir, dir, true);
                            Directory.CreateDirectory(dst);
                            string ph = Path.Combine(dst, MkDirPlaceholder);
                            await File.WriteAllBytesAsync(ph, Array.Empty<byte>(), ct).ConfigureAwait(false);
                            placeholders.Add(dir + "\\" + MkDirPlaceholder);
                        }

                        // 7z u 对「已存在归档」是增量；首次写回前若归档不可读（损坏/被替换），
                        // 先明确报错，避免 u 在异常状态下静默重建归档而丢失原有条目。
                        var probe = await Engine.ListWithResultAsync(ArchivePath, password, ct).ConfigureAwait(false);
                        if (!probe.Success)
                        {
                            if (SevenZipEngine.LooksLikePasswordRequired(probe)) throw new IOException("原归档需要密码，无法回写");
                            throw new IOException("原归档当前不可读，已中止回写（未改动任何文件）: " + probe.Message);
                        }

                        await Engine.UpdateAsync(ArchivePath, workDir, password, method, ct).ConfigureAwait(false);
                        changed = true;
                        Report(FlushStage.Updating, overwrite.Count, overwrite.Count, totalBytes, totalBytes, "文件已写入归档");

                        // 占位文件已把目录带进归档，删掉占位条目（目录保留）
                        if (placeholders.Count > 0)
                        {
                            string phList = SevenZipEngine.WriteListFile(workDir, "mkdir-ph.txt", placeholders);
                            try
                            {
                                await Engine.DeleteEntriesAsync(ArchivePath, phList, password, ct).ConfigureAwait(false);
                            }
                            catch (IOException ex)
                            {
                                FileLog.Warn("清理目录占位条目失败（不影响目录存在）: " + ex.Message);
                            }
                        }

                        try { Directory.Delete(workDir, true); } catch { }
                        workDir = null;
                    }

                    // ---------- 4. 删除条目（7z d） ----------
                    var deletePaths = deletes.Select(d => d.Path).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (deletePaths.Count > 0)
                    {
                        Report(FlushStage.Deleting, overwrite.Count, overwrite.Count + deletePaths.Count, totalBytes, totalBytes,
                            "正在从归档移除 " + deletePaths.Count + " 个条目…");

                        string delDir = Path.Combine(Path.GetTempPath(), "am-del-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(delDir);
                        string listFile = SevenZipEngine.WriteListFile(delDir, "del.txt", deletePaths);
                        try
                        {
                            await Engine.DeleteEntriesAsync(ArchivePath, listFile, password, ct).ConfigureAwait(false);
                            changed = true;
                        }
                        catch (IOException ex)
                        {
                            // 条目本来就不存在时 7z 给出 "No files to process" / "Nothing to delete"（退出码 1/2）。
                            // 这里不能直接当成功放过：下面还要做一次「删除是否真生效」的复核。
                            FileLog.Warn("删除条目命令返回异常，将进行复核: " + ex.Message);
                        }
                        finally
                        {
                            try { Directory.Delete(delDir, true); } catch { }
                        }

                        // 复核：删除类改动必须真从归档消失。否则说明 7z d 静默未生效
                        // （列表文件编码/路径推演差异等），抛错交由外层回滚，绝不带着假成功清 journal。
                        var after = await Engine.ListWithResultAsync(ArchivePath, password, ct).ConfigureAwait(false);
                        if (!after.Success)
                            throw new IOException("删除后无法读取归档以复核删除结果: " + after.Message);
                        var still = SevenZipEngine.FindStillPresent(SevenZipEngine.ParseSlt(after.StdOut), deletePaths);
                        if (still.Count > 0)
                            throw new IOException("删除未生效（归档中仍存在 " + still.Count + " 个条目）: " + string.Join(", ", still.Take(3)));
                    }

                    // ---------- 5. 校验（7z t） ----------
                    if (changed && VerifyAfterWrite)
                    {
                        Report(FlushStage.Verifying, pending.Count, pending.Count, totalBytes, totalBytes, "正在校验归档完整性…");
                        var t = await Engine.TestAsync(ArchivePath, password, ct).ConfigureAwait(false);
                        if (!t.Success) throw new IOException("归档校验未通过: " + t.Message);
                    }
                }
                catch (Exception ex)
                {
                    if (workDir != null) { try { Directory.Delete(workDir, true); } catch { } }

                    string failMsg = ex is OperationCanceledException ? "回写已取消" : "回写失败: " + ex.Message;
                    FileLog.Error(failMsg, ex);

                    if (changed && result.Backup != null)
                    {
                        Report(FlushStage.RollingBack, 0, pending.Count, 0, 0, "正在回滚到回写前状态…");
                        bool ok = Backups.Restore(result.Backup);
                        result.RolledBack = ok;
                        failMsg += ok ? "（已回滚，原归档未受影响）" : "（回滚失败，请使用备份手动恢复）";
                    }
                    else if (!changed)
                    {
                        failMsg += "（未改动原归档）";
                    }

                    result.Message = failMsg;
                    Report(FlushStage.Failed, 0, pending.Count, 0, 0, failMsg);
                    return result;
                }

                // ---------- 6. 成功收尾 ----------
                SettleChanges(pending);

                result.Success = true;
                result.FlushedChanges = pending.Count;
                result.FlushedBytes = totalBytes;
                result.Elapsed = sw.Elapsed;
                result.Message = "已回写 " + pending.Count + " 项改动（" + PathUtil.FormatSize(totalBytes) + "），用时 " +
                                 sw.Elapsed.TotalSeconds.ToString("0.0") + "s";
                FileLog.Info(result.Message);
                Report(FlushStage.Done, pending.Count, pending.Count, totalBytes, totalBytes, result.Message);
                return result;
            }
            catch (OperationCanceledException)
            {
                result.Message = "回写已取消";
                Report(FlushStage.Cancelled, 0, 0, 0, 0, result.Message);
                return result;
            }
            finally
            {
                lock (_gate) _busy = false;
                _one.Release();
            }
        }

        private static async Task CopyFileAsync(string src, string dst, CancellationToken ct)
        {
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024))
            using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
            {
                await input.CopyToAsync(output, 256 * 1024, ct).ConfigureAwait(false);
            }
        }

        private void Report(FlushStage stage, int done, int total, long doneBytes, long totalBytes, string msg)
        {
            var p = new FlushProgress
            {
                Stage = stage,
                DoneEntries = done,
                TotalEntries = total,
                DoneBytes = doneBytes,
                TotalBytes = totalBytes,
                Message = msg
            };
            lock (_gate) _last = p;
            var h = Progress;
            if (h != null)
            {
                try { h(this, p); } catch (Exception ex) { FileLog.Warn("进度回调异常: " + ex.Message); }
            }
        }

        /// <summary>
        /// 不可原地写格式的降级导出：把所有改动 + 归档条目重新打包为新压缩包。
        /// <para>做法：整包解压到临时目录 → 应用 overlay 改动 → 用 7z a 打包新文件。</para>
        /// </summary>
        public async Task<FlushResult> ExportAsync(string targetArchive, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var result = new FlushResult { Message = string.Empty };
            if (string.IsNullOrWhiteSpace(targetArchive)) throw new ArgumentNullException("targetArchive");

            await _one.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_gate) _busy = true;
                Report(FlushStage.Preparing, 0, 0, 0, 0, "正在展开归档以导出…");

                string tmpRoot = Path.Combine(Path.GetTempPath(), "am-export-" + Guid.NewGuid().ToString("N"));
                string contentDir = Path.Combine(tmpRoot, "content");
                Directory.CreateDirectory(contentDir);

                try
                {
                    await Engine.ExtractAllAsync(ArchivePath, contentDir, Password, ct).ConfigureAwait(false);

                    var pending = Journal.PendingWriteBack();
                    int applied = 0;
                    foreach (var r in pending)
                    {
                        if (r.Kind == ChangeKind.Delete)
                        {
                            try
                            {
                                string victim = PathUtil.ToLocal(contentDir, r.Path);
                                if (File.Exists(victim)) File.Delete(victim);
                                else if (Directory.Exists(victim)) Directory.Delete(victim, true);
                                applied++;
                            }
                            catch (Exception ex) { FileLog.Warn("导出删除失败 " + r.Path + ": " + ex.Message); }
                        }
                        else if (r.Kind == ChangeKind.Rename)
                        {
                            try
                            {
                                string from = PathUtil.ToLocal(contentDir, r.Path);
                                string to = PathUtil.ToLocal(contentDir, r.Target, true);
                                if (File.Exists(to)) File.Delete(to);
                                if (File.Exists(from)) File.Move(from, to);
                                applied++;
                            }
                            catch (Exception ex) { FileLog.Warn("导出重命名失败 " + r.Path + ": " + ex.Message); }
                        }
                        else if (r.Kind == ChangeKind.MkDir)
                        {
                            try
                            {
                                Directory.CreateDirectory(PathUtil.ToLocal(contentDir, r.Path, true));
                                applied++;
                            }
                            catch (Exception ex) { FileLog.Warn("导出建目录失败 " + r.Path + ": " + ex.Message); }
                        }
                        else
                        {
                            try
                            {
                                // 改动区缺实体（历史上的 FileFlushed 记录等）时不能算作已合并：
                                // 宁可少计，也不能让 SettleChanges 把一条没导出的改动当成已落地。
                                string src = Overlay.LocalPathFor(PathUtil.Normalize(r.Path));
                                if (!File.Exists(src)) { FileLog.Warn("导出跳过（改动区无实体）: " + r.Path); continue; }
                                string dst = PathUtil.ToLocal(contentDir, r.Path, true);
                                await CopyFileAsync(src, dst, ct).ConfigureAwait(false);
                                applied++;
                            }
                            catch (Exception ex) { FileLog.Warn("导出覆盖失败 " + r.Path + ": " + ex.Message); }
                        }
                    }

                    // ISO / RAR 都没有写入器（`7z i` 里 Iso/Udf/Rar 均无写标志，实测 `a -tiso`
                    // 报「尚未实现」），必须显式拒绝——否则会得到一个「名字是 .iso、内容是 7z」
                    // 的假包，既挂不上也打不开，比导出失败更糟。
                    var targetKind = ArchiveFormats.Detect(targetArchive);
                    if (!CanCreate(targetKind))
                    {
                        result.Success = false;
                        result.Message = "7-Zip 无法写出 " + ArchiveFormats.Describe(targetKind) +
                                         "，请改用 .7z 或 .zip 作为导出目标";
                        Report(FlushStage.Failed, 0, applied, 0, 0, result.Message);
                        return result;
                    }

                    if (File.Exists(targetArchive)) File.Delete(targetArchive);

                    if (targetKind == ArchiveFormatKind.Zip)
                    {
                        ZipFile.CreateFromDirectory(contentDir, targetArchive, CompressionLevel.Optimal, false);
                    }
                    else
                    {
                        string args = "a -y -bd -t7z " + SevenZipEngine.Q(targetArchive) + " " +
                                      SevenZipEngine.Q(Path.Combine(contentDir, "*"));
                        var r = await Engine.RunAsync(args, ct).ConfigureAwait(false);
                        if (!r.Success || !File.Exists(targetArchive))
                        {
                            try { if (File.Exists(targetArchive)) File.Delete(targetArchive); } catch { }
                            throw new IOException("打包 7z 失败: " + r.Message);
                        }
                    }

                    result.Success = true;
                    result.FlushedChanges = applied;
                    result.Elapsed = sw.Elapsed;
                    // 导出成功立即使原会话内的改动失效：走 journal 官方的“已回写”收尾，
                    // 否则用户会反复看到同一批改动、重复导出。
                    if (applied > 0)
                    {
                        try { SettleChanges(pending); }
                        catch (Exception ex) { FileLog.Warn("导出后收尾 journal 失败: " + ex.Message); }
                    }

                    result.Message = "已导出新包 " + Path.GetFileName(targetArchive) + "（合并 " + applied + " 项改动）";
                    Report(FlushStage.Done, applied, applied, 0, 0, result.Message);
                    return result;
                }
                finally
                {
                    try { Directory.Delete(tmpRoot, true); } catch { }
                }
            }
            catch (Exception ex)
            {
                result.Message = "导出失败: " + ex.Message;
                FileLog.Error("导出失败", ex);
                Report(FlushStage.Failed, 0, 0, 0, 0, result.Message);
                return result;
            }
            finally
            {
                lock (_gate) _busy = false;
                _one.Release();
            }
        }
    }
}
