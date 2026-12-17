using System;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Overlay;
using ArchiveMounter.Core.Writeback;

namespace ArchiveMounter.Core.Config
{
    /// <summary>
    /// 自动回写策略引擎：把 <see cref="IdleFlushPolicy"/> / <see cref="AppSettings.IdleFlushSeconds"/> /
    /// <see cref="AppSettings.FlushBytesThreshold"/> 真正接线。
    /// <para>不变式：</para>
    /// <list type="bullet">
    /// <item>同一时刻最多一次自动回写（<see cref="_running"/>），且必须尊重 <see cref="FlushCoordinator.IsBusy"/>；</item>
    /// <item>只读模式下永不触发（改动只留在改动区）；</item>
    /// <item>自动回写失败不抛异常、不重试轰炸：记录原因并把 <see cref="LastError"/> 交给 UI 展示；</item>
    /// <item><see cref="IdleFlushPolicy.OnUnmount"/> / <see cref="IdleFlushPolicy.Immediate"/> 也在此收敛，调用方只需 <see cref="Tick"/>。</item>
    /// </list>
    /// </summary>
    public sealed class AutoFlusher : IDisposable
    {
        private readonly object _gate = new object();
        private readonly ChangeJournal _journal;
        private readonly FlushCoordinator _flush;
        private readonly Func<bool> _writable;
        private DateTime _lastActivity = DateTime.MinValue;
        private int _pendingAtLastCheck;
        private bool _running;
        private bool _disposed;

        /// <summary>策略参数（可从设置面板热更新）。</summary>
        public IdleFlushPolicy Policy { get; set; }
        public int IdleSeconds { get; set; }
        public long BytesThreshold { get; set; }

        /// <summary>最近一次自动回写失败的原因；成功后清空。</summary>
        public string LastError { get; private set; }

        /// <summary>是否曾经自动回写过（UI 用来提示"空闲自动回写已生效"）。</summary>
        public bool HasFlushed { get; private set; }

        /// <summary>自动回写完成（参数为结果，可能为 null 表示无需回写）。</summary>
        public event EventHandler<FlushResult> Flushed;

        public AutoFlusher(ChangeJournal journal, FlushCoordinator flush, AppSettings settings,
            Func<bool> writable = null)
        {
            if (journal == null) throw new ArgumentNullException("journal");
            if (flush == null) throw new ArgumentNullException("flush");
            _journal = journal;
            _flush = flush;
            _writable = writable ?? (() => true);
            Apply(settings);
        }

        /// <summary>用设置对象刷新策略参数。</summary>
        public void Apply(AppSettings settings)
        {
            if (settings == null) return;
            lock (_gate)
            {
                Policy = settings.FlushPolicy;
                IdleSeconds = Math.Max(1, settings.IdleFlushSeconds);
                BytesThreshold = Math.Max(0, settings.FlushBytesThreshold);
            }
        }

        /// <summary>通知"有改动发生"，用于重置空闲计时（Dokan 回调不必直接调用，Tick 内部会自行判断）。</summary>
        public void Touch()
        {
            lock (_gate) _lastActivity = DateTime.UtcNow;
        }

        /// <summary>
        /// 由 UI 定时器（建议 1~2 s）驱动。返回本次是否触发了回写（异步发起即返回 true）。
        /// </summary>
        public bool Tick()
        {
            if (_disposed) return false;
            if (!_writable()) return false;

            IdleFlushPolicy policy;
            int idleSec;
            long threshold;
            lock (_gate)
            {
                if (_running) return false;
                policy = Policy;
                idleSec = IdleSeconds;
                threshold = BytesThreshold;
            }
            if (policy == IdleFlushPolicy.OnUnmount) return false;
            if (_flush.IsBusy) return false;

            int pending = 0;
            long bytes = 0;
            try
            {
                pending = _journal.PendingWriteBack().Count;
                bytes = _journal.PendingBytes();
            }
            catch (Exception ex)
            {
                FileLog.Warn("自动回写统计失败: " + ex.Message);
                return false;
            }

            if (pending == 0)
            {
                _pendingAtLastCheck = 0;
                return false;
            }

            if (policy == IdleFlushPolicy.Immediate)
            {
                return StartAsync(0);
            }

            // Idle：阈值先兜底（大改动不等空闲），否则等空闲窗口
            if (threshold > 0 && bytes >= threshold)
            {
                FileLog.Info("自动回写触发：改动 " + FormatSize(bytes) + " 已达阈值");
                return StartAsync(0);
            }

            DateTime last;
            lock (_gate)
            {
                if (pending != _pendingAtLastCheck)
                {
                    _pendingAtLastCheck = pending;
                    _lastActivity = DateTime.UtcNow;
                    return false;
                }
                last = _lastActivity;
            }
            if ((DateTime.UtcNow - last).TotalSeconds < idleSec) return false;

            FileLog.Info("自动回写触发：空闲 " + idleSec + "s，待回写 " + pending + " 项");
            return StartAsync(idleSec);
        }

        private bool StartAsync(int idle)
        {
            lock (_gate)
            {
                if (_running) return false;
                _running = true;
            }
            Task.Run(async () =>
            {
                FlushResult r = null;
                try
                {
                    r = await _flush.FlushAsync(null, CancellationToken.None).ConfigureAwait(false);
                    if (r != null && r.Success && !r.NothingToDo)
                    {
                        HasFlushed = true;
                        LastError = null;
                        FileLog.Info("自动回写完成: " + r.FlushedChanges + " 项");
                    }
                    else if (r != null && !r.Success)
                    {
                        LastError = string.IsNullOrEmpty(r.Message) ? "自动回写失败" : r.Message;
                        FileLog.Warn("自动回写失败: " + LastError);
                    }
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    FileLog.Warn("自动回写异常: " + ex.Message);
                }
                finally
                {
                    lock (_gate)
                    {
                        _running = false;
                        _pendingAtLastCheck = 0;
                        _lastActivity = DateTime.UtcNow;
                    }
                    var h = Flushed;
                    if (h != null) { try { h(this, r); } catch { } }
                }
            });
            return true;
        }

        private static string FormatSize(long b)
        {
            if (b >= 1024L * 1024 * 1024) return (b / 1024.0 / 1024 / 1024).ToString("0.0") + " GB";
            if (b >= 1024L * 1024) return (b / 1024.0 / 1024).ToString("0.0") + " MB";
            if (b >= 1024) return (b / 1024.0).ToString("0.0") + " KB";
            return b + " B";
        }

        public void Dispose()
        {
            _disposed = true;
        }
    }
}
