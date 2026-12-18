using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Mirror;
using ArchiveMounter.Core.Mount;
using ArchiveMounter.Core.Vfs;
using ArchiveMounter.Core.Writeback;

namespace ArchiveMounter.App.Services
{
    /// <summary>
    /// 应用层编排：打开归档 → 建会话 → 起 Dokan 挂载线程 → 卸载时回写。
    /// <para>不变式：一个服务实例同一时刻只承载一个挂载；Dokan.Mount 必须在独立线程阻塞运行。</para>
    /// </summary>
    public sealed class MountService : IDisposable
    {
        private readonly object _gate = new object();
        private CancellationTokenSource _cts;
        private Task _mountTask;
        private AutoFlusher _autoFlusher;

        public SessionManager Session { get; private set; }
        public DokanArchiveOperations Operations { get; private set; }
        public char DriveLetter { get; private set; }
        public bool IsMounted { get { return DriveLetter != '\0'; } }

        /// <summary>自动回写策略引擎（挂载期间非 null）。</summary>
        public AutoFlusher AutoFlusher { get { return _autoFlusher; } }

        /// <summary>当前归档是否支持原地回写（false 时 UI 应提示导出）。</summary>
        public bool CanWriteBack { get; private set; }
        public string WriteBackReason { get; private set; }

        public event EventHandler<string> StatusChanged;
        public event EventHandler Exited;
        public event EventHandler<FlushProgress> FlushProgress;

        private void Report(string msg)
        {
            FileLog.Info(msg);
            var h = StatusChanged;
            if (h == null) return;
            try { h(this, msg); } catch { }
        }

        private static bool IsDriveUsed(char c)
        {
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                    if (char.ToUpperInvariant(d.Name[0]) == c) return true;
            }
            catch { }
            return false;
        }

        /// <summary>解析设置的保留盘符（"Z;Y" → ['Z','Y']）。</summary>
        public static List<char> ParseReserved(AppSettings settings)
        {
            var list = new List<char>();
            if (settings == null || string.IsNullOrWhiteSpace(settings.ReservedDrives)) return list;
            foreach (var part in settings.ReservedDrives.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                char c = DriveLetters.Normalize(part);
                if (c != '\0' && !list.Contains(c)) list.Add(c);
            }
            return list;
        }

        /// <summary>挑选盘符：优先用户设置的盘符，被占用/保留则回退自动挑选。</summary>
        public static char? PickDriveLetter(AppSettings settings, out string note)
        {
            note = null;
            var reserved = ParseReserved(settings);
            char want = settings == null ? '\0' : DriveLetters.Normalize(settings.LastMountDrive);
            if (want != '\0')
            {
                if (reserved.Contains(want))
                {
                    note = "设置中的盘符 " + want + ": 在保留列表中，改用自动挑选";
                }
                else if (!IsDriveUsed(want))
                {
                    note = "使用设置中的盘符 " + want + ":";
                    return want;
                }
                else
                {
                    note = "设置中的盘符 " + want + ": 已被占用，改用自动挑选";
                }
            }
            var free = DokanMounter.FindFreeDriveLetter(reserved);
            if (free == null && reserved.Count > 0)
            {
                note = (note == null ? string.Empty : note + "；") + "排除保留盘符后无可用盘符，已回退全范围挑选";
                free = DokanMounter.FindFreeDriveLetter();
            }
            return free;
        }

        /// <summary>打开归档并挂载。返回挂载后的盘符；失败抛异常。</summary>
        public async Task<char> MountAsync(string archivePath, AppPaths paths, SevenZipEngine engine,
            AppSettings settings, OpenChoice choice, bool writable, string password = null)
        {
            if (IsMounted) throw new InvalidOperationException("已有挂载在进行中");

            var probe = DokanMounter.Probe();
            if (!probe.Available) throw new InvalidOperationException(probe.Message);

            string note;
            var letter = PickDriveLetter(settings, out note);
            if (note != null) Report(note);
            if (letter == null) throw new InvalidOperationException("没有可用的空闲盘符（C-Z 已占满）");

            // ---------- 镜像另存工作区 ----------
            // 只读镜像（ISO/UDF/IMG/DMG/VHD…）先找到/生成同名的可写视图，
            // 之后的挂载与回写都基于视图，原镜像字节永不改动。
            string mountTarget = archivePath;
            string imageSource = null;
            bool autoWritable = false;
            if (settings == null || settings.MirrorEnabled)
            {
                var store = GetMirrorStore(paths, settings);
                _lastMirrorStore = store;
                if (store != null && ArchiveImageSupport.IsImage(archivePath))
                {
                    mountTarget = await PrepareMirrorViewAsync(store, archivePath, engine, settings, paths).ConfigureAwait(true);
                    if (!string.Equals(mountTarget, archivePath, StringComparison.OrdinalIgnoreCase))
                    {
                        imageSource = archivePath;
                        autoWritable = true;
                        Report("已切到同名可写视图: " + Path.GetFileName(mountTarget) + "（源镜像只读保留）");
                    }
                }
            }

            Report("正在打开归档: " + Path.GetFileName(mountTarget));
            var session = await SessionManager.OpenAsync(mountTarget, paths.DataDir, paths.SessionsDir,
                engine, settings, choice, password).ConfigureAwait(true);

            MirrorImageSource = imageSource;
            MirrorContainerKey = _lastMirrorStore == null || imageSource == null ? null : _lastMirrorStore.ContainerDir(imageSource);
            if (imageSource != null && session.Flush != null)
                session.Flush.Rehost(mountTarget, imageSource);

            // 只读保护默认生效；用户勾选“可写”才放开
            if (writable || autoWritable) session.Writable = true;

            string mountPoint = letter.Value + ":";
            Operations = new DokanArchiveOperations(session.FileSystem);
            _cts = new CancellationTokenSource();

            // 自动回写策略接线（FlushPolicy / IdleFlushSeconds / FlushBytesThreshold）
            _autoFlusher = new AutoFlusher(session.FileSystem.Journal, session.Flush, settings,
                () => session.FileSystem != null && session.FileSystem.Writable);
            _autoFlusher.Flushed += OnAutoFlushed;
            session.Flush.Progress += OnFlushProgress;

            await session.BeginMountAsync(mountPoint).ConfigureAwait(true);
            DriveLetter = letter.Value;
            Session = session;
            if (settings != null) settings.LastMountDrive = letter.Value.ToString();

            var ops = Operations;
            var token = _cts.Token;
            bool readOnly = session.FileSystem.Writable == false;

            // Dokan.Mount 阻塞：放到独立前台线程，避免占用线程池线程导致卸载时饥饿。
            var tcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var th = new Thread(() =>
            {
                Exception err = null;
                try
                {
                    err = DokanMounter.MountBlocking(ops, letter.Value, mountPoint, readOnly,
                        () => Report("已挂载 " + mountPoint + (readOnly ? "（只读保护）" : "（可写）")), token);
                }
                catch (Exception ex) { err = ex; }
                finally { tcs.TrySetResult(err); }
            });
            th.IsBackground = true;
            th.Name = "DokanMount-" + mountPoint;
            th.Start();
            _mountTask = tcs.Task;

            // 格式能力在工作区/卸载前就告知 UI：ISO/RAR 无法原地回写，
            // 必须走「记录改动 + 导出新包」，不能等卸载后才报错。
            string wbReason;
            CanWriteBack = session.Flush.CanWriteBack(out wbReason);
            WriteBackReason = wbReason;
            if (!CanWriteBack)
            {
                Report(imageSource != null
                    ? "镜像已改用只读视图（超限未复制数据），改动仍需「导出新包」: " + wbReason
                    : "该格式不支持原地回写，改动将通过「导出新包」落地: " + wbReason);
            }

            if (settings != null && settings.AutoOpenOnMount) OpenInExplorer(letter.Value);
            return letter.Value;
        }

        /// <summary>当前挂载的源镜像路径（非镜像或未转换时为 null）。</summary>
        public string MirrorImageSource { get; private set; }

        /// <summary>镜像工作区目录（用于卸载归零）。</summary>
        public string MirrorContainerKey { get; private set; }

        /// <summary>本次挂载是否有镜像视图生效。</summary>
        public bool UsingMirrorView { get { return MirrorImageSource != null; } }

        /// <summary>创建的镜像工作区（由 UI 持有，独立于单个挂载会话）。</summary>
        public static MirrorStore GetMirrorStore(AppPaths paths, AppSettings settings)
        {
            if (paths == null) return null;
            string root = string.IsNullOrWhiteSpace(paths.MirrorDir)
                ? Path.Combine(paths.DataDir, "mirrors")
                : paths.MirrorDir;
            var store = new MirrorStore(root);
            if (settings != null)
            {
                store.KeepGenerations = Math.Max(1, Math.Min(3, settings.MirrorKeepCount));
                store.PreferredFormat = string.Equals(settings.MirrorFormat, ".7z", StringComparison.OrdinalIgnoreCase)
                    ? ".7z" : ".zip";
                store.LargeFileThreshold = Math.Max(0, settings.MirrorConvertThresholdMb) * 1024L * 1024L;
                store.ConvertSizeLimit = settings.MirrorConvertLimitMb <= 0
                    ? 0
                    : settings.MirrorConvertLimitMb * 1024L * 1024L;
            }
            return store;
        }

        /// <summary>
        /// 取镜像的同名可写视图（没有则按需生成）。返回实际应挂载的路径：
        /// <list type="bullet">
        /// <item>已有视图且源镜像未变 → 直接用；</item>
        /// <item>大文件（≥ 阈值）→ 首次挂载即预转，首写不必等；</item>
        /// <item>超过转换上限 → 生成只读视图（不复制全量数据，改动走“导出”）；</item>
        /// <item>小文件 → 本次仍挂原镜像，首次保存时再另存。</item>
        /// </list>
        /// </summary>
        private async Task<string> PrepareMirrorViewAsync(MirrorStore store, string imagePath,
            SevenZipEngine engine, AppSettings settings, AppPaths paths)
        {
            try
            {
                string existing = store.ViewPathFor(imagePath);
                if (existing != null && !store.IsStale(imagePath))
                {
                    Report("命中已有同名视图: " + Path.GetFileName(existing));
                    return existing;
                }

                var plan = store.Plan(imagePath);
                bool readOnlyView = plan.ExceedsLimit;
                bool needNow = readOnlyView || plan.WorthConverting;
                if (!needNow) return imagePath;

                Report(readOnlyView
                    ? "镜像超限，生成只读视图（不复制数据）…"
                    : "大镜像预转换（" + PathUtil.FormatSize(plan.SourceSize) + "）…");

                var gen = await store.ConvertAsync(imagePath, engine, readOnlyView, CancellationToken.None,
                    m => Report(m)).ConfigureAwait(true);
                Report("视图就绪: " + Path.GetFileName(gen.Path) + " (" + PathUtil.FormatSize(gen.Size) + ")" +
                       (readOnlyView ? " · 只读" : " · 可写"));
                return gen.Path;
            }
            catch (Exception ex)
            {
                // 视图生成失败不能阻断挂载：退回原镜像，改动仍可通过“导出”落地。
                FileLog.Warn("镜像视图生成失败，回退到原镜像: " + ex.Message);
                Report("镜像视图生成失败，改以只读方式挂载原镜像: " + ex.Message);
                return imagePath;
            }
        }

        private void OnAutoFlushed(object sender, FlushResult r)
        {
            var h = FlushProgress;
            if (h == null) return;
            try
            {
                h(this, new FlushProgress
                {
                    Stage = r == null || r.Success ? FlushStage.Done : FlushStage.Failed,
                    TotalEntries = r == null ? 0 : r.FlushedChanges,
                    DoneEntries = r == null ? 0 : r.FlushedChanges,
                    Message = r == null ? "自动回写：无需回写"
                        : r.Success ? "自动回写完成：" + r.FlushedChanges + " 项"
                        : "自动回写失败：" + r.Message
                });
            }
            catch { }
        }

        private void OnFlushProgress(object sender, FlushProgress p)
        {
            var h = FlushProgress;
            if (h == null) return;
            try { h(sender, p); } catch { }
        }

        /// <summary>归零：内部无改动残留时删除该镜像的全部档位。</summary>
        private int RetireMirrorIfSettled(string imagePath)
        {
            if (string.IsNullOrEmpty(imagePath) || _lastMirrorStore == null) return 0;
            return _lastMirrorStore.Retire(imagePath);
        }

        private MirrorStore _lastMirrorStore;

        /// <summary>由 UI 定时器驱动自动回写判定。</summary>
        public void TickAutoFlush()
        {
            var f = _autoFlusher;
            if (f == null) return;
            try { f.Tick(); } catch (Exception ex) { FileLog.Warn("自动回写判定异常: " + ex.Message); }
        }

        /// <summary>卸载：先解挂（打断 Dokan 循环），再回写并清理会话。</summary>
        public async Task<FlushResult> UnmountAsync(bool flushPending = true)
        {
            var session = Session;
            var letter = DriveLetter;
            if (session == null || letter == '\0')
                return new FlushResult { Success = true, NothingToDo = true, Message = "当前无挂载" };

            Report("正在卸载 " + letter + ":");
            try { if (_cts != null) _cts.Cancel(); } catch { }
            DokanMounter.TryUnmount(letter);

            var task = _mountTask;
            if (task != null)
            {
                try { await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(true); }
                catch { }
            }

            var flusher = _autoFlusher;
            if (flusher != null) { try { flusher.Dispose(); } catch { } }

            FlushResult result = null;
            try
            {
                result = await session.UnmountAsync(flushPending).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                FileLog.Warn("卸载回写异常: " + ex.Message);
                result = new FlushResult { Success = false, Message = "回写异常: " + ex.Message };
            }
            finally
            {
                try { session.Flush.Progress -= OnFlushProgress; } catch { }
                session.MarkUnmounted();
                DriveLetter = '\0';
                Operations = null;
                _mountTask = null;
                _autoFlusher = null;
                MirrorImageSource = null;
                MirrorContainerKey = null;
                var old = Interlocked.Exchange(ref _cts, null);
                if (old != null) old.Dispose();
                var h = Exited;
                if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
            }

            // 会话交还给调用方做善后（导出/丢弃），最后再释放；
            // 降级场景的「导出新包」要直接复用这个会话的 overlay 与 journal。
            Session = null;
            LastUnmountResult = result;
            PendingSession = result == null || result.Success ? null : session;
            bool settled = PendingSession == null;
            if (PendingSession == null) { try { session.Dispose(); } catch { } }

            // 镜像工作区归零：改动已全部落地（或本来就无改动）的镜像不留任何副本。
            if (settled && MirrorImageSource != null)
            {
                try
                {
                    int retired = RetireMirrorIfSettled(MirrorImageSource);
                    if (retired > 0) Report("镜像工作区已归零（删除 " + retired + " 档，源镜像未被改动）");
                }
                catch (Exception ex) { FileLog.Warn("镜像工作区归零失败: " + ex.Message); }
            }

            Report(result != null && result.Success
                ? "已卸载 · " + (result.NothingToDo ? "无改动" : "回写 " + result.FlushedChanges + " 项")
                : "已卸载 · 回写未完成: " + (result == null ? "未知" : result.Message));
            return result;
        }

        /// <summary>最近一次卸载的回写结果（降级/失败时用于补救提示）。</summary>
        public FlushResult LastUnmountResult { get; private set; }

        /// <summary>卸载后遗留的会话（改动待导出/丢弃）；为 null 表示已彻底收尾。</summary>
        public SessionManager PendingSession { get; private set; }

        /// <summary>卸载后对仍未落地的改动执行「导出新包」并结束遗留会话。</summary>
        public async Task<FlushResult> ExportPendingAsync(string targetArchive, CancellationToken ct = default)
        {
            var session = PendingSession;
            if (session == null) return new FlushResult { Success = false, Message = "没有待导出的改动" };
            var r = await session.Flush.ExportAsync(targetArchive, ct).ConfigureAwait(true);
            if (r != null && r.Success) ClosePendingSession();
            return r;
        }

        /// <summary>丢弃遗留会话的改动并释放会话。</summary>
        public int DiscardPending()
        {
            var session = PendingSession;
            if (session == null) return 0;
            int n = session.FileSystem.Journal.PendingWriteBack().Count;
            session.FileSystem.Journal.Clear();
            session.FileSystem.Overlay.ClearAll();
            ClosePendingSession();
            return n;
        }

        /// <summary>释放遗留会话（不触碰原包）。</summary>
        public void ClosePendingSession()
        {
            var session = PendingSession;
            PendingSession = null;
            LastUnmountResult = null;
            if (session == null) return;
            try { session.Dispose(); } catch { }
        }

        /// <summary>回写待处理改动（挂载中，不卸载）。</summary>
        public async Task<FlushResult> FlushNowAsync(CancellationToken ct = default)
        {
            var session = Session;
            if (session == null) return new FlushResult { Success = false, Message = "当前无挂载" };
            return await session.Flush.FlushAsync(null, ct).ConfigureAwait(true);
        }

        /// <summary>丢弃改动区里的全部改动（不触碰原包）。</summary>
        public int DiscardChanges()
        {
            var session = Session;
            if (session == null) return 0;
            int n = session.FileSystem.Journal.PendingWriteBack().Count;
            session.FileSystem.Journal.Clear();
            session.FileSystem.Overlay.ClearAll();
            session.FileSystem.Reload();
            Report("已丢弃 " + n + " 项改动（原包未改动）");
            return n;
        }

        public static void OpenInExplorer(char letter)
        {
            try { System.Diagnostics.Process.Start("explorer.exe", letter + ":\\"); } catch { }
        }

        public void Dispose()
        {
            try { if (_autoFlusher != null) _autoFlusher.Dispose(); } catch { }
            try { if (_cts != null) _cts.Cancel(); } catch { }
            try { if (_cts != null) _cts.Dispose(); } catch { }
            try { if (Session != null) Session.Dispose(); } catch { }
            try { if (PendingSession != null) PendingSession.Dispose(); } catch { }
        }
    }
}
