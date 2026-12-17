using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;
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

            Report("正在打开归档: " + Path.GetFileName(archivePath));
            var session = await SessionManager.OpenAsync(archivePath, paths.DataDir, paths.SessionsDir,
                engine, settings, choice, password).ConfigureAwait(true);

            // 只读保护默认生效；用户勾选“可写”才放开
            if (writable) session.Writable = true;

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

            CanWriteBack = true;
            WriteBackReason = null;

            if (settings != null && settings.AutoOpenOnMount) OpenInExplorer(letter.Value);
            return letter.Value;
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
                Session = null;
                Operations = null;
                _mountTask = null;
                _autoFlusher = null;
                var old = Interlocked.Exchange(ref _cts, null);
                if (old != null) old.Dispose();
                var h = Exited;
                if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
            }

            Report(result != null && result.Success
                ? "已卸载 · " + (result.NothingToDo ? "无改动" : "回写 " + result.FlushedChanges + " 项")
                : "已卸载 · 回写未完成: " + (result == null ? "未知" : result.Message));
            return result;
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
        }
    }
}
