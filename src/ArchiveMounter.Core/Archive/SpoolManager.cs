using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Archive
{
    /// <summary>
    /// 条目惰性展开缓存：把归档条目解到 spool 目录，按字节 LRU 淘汰。
    /// <para>设计要点：</para>
    /// <list type="bullet">
    /// <item>归档条目无随机偏移读（固实块尤其不可寻址），因此首次读取需整条目展开；</item>
    /// <item>以“归档指纹(大小+mtime)+条目大小+CRC”作为缓存校验，归档回写后自动失效；</item>
    /// <item>同一键的并发读取只展开一次（按键 <see cref="SemaphoreSlim"/>，不阻塞线程池）。</item>
    /// </list>
    /// </summary>
    public class SpoolManager
    {
        private class CacheItem
        {
            public string Key;
            public string LocalPath;
            public long Size;
            public DateTime LastUse;
            public string Stamp;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, CacheItem> _items = new Dictionary<string, CacheItem>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SemaphoreSlim> _locks = new Dictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _order = new LinkedList<string>();
        private readonly string _spoolDir;
        private readonly SevenZipEngine _engine;
        private long _maxBytes;
        private long _usedBytes;

        public string SpoolDirectory => _spoolDir;
        public long UsedBytes { get { lock (_gate) return _usedBytes; } }
        public long MaxBytes { get { lock (_gate) return _maxBytes; } }
        public int CachedEntryCount { get { lock (_gate) return _items.Count; } }

        public SpoolManager(string spoolDir, long maxBytes, SevenZipEngine engine)
        {
            _spoolDir = spoolDir;
            _maxBytes = Math.Max(32L * 1024 * 1024, maxBytes);
            _engine = engine;
            try
            {
                if (Directory.Exists(spoolDir)) Directory.Delete(spoolDir, true);
            }
            catch { }
            Directory.CreateDirectory(spoolDir);
        }

        /// <summary>spool 实体文件名：稳定哈希，规避非法字符与超长路径。</summary>
        private string PathFor(string key)
        {
            string lowered = key.ToLowerInvariant();
            ulong h = 14695981039346656037UL;
            foreach (char c in lowered)
            {
                h ^= (byte)(c & 0xFF);
                h *= 1099511628211UL;
                h ^= (byte)((c >> 8) & 0xFF);
                h *= 1099511628211UL;
            }
            return Path.Combine(_spoolDir, h.ToString("x16") + ".bin");
        }

        private static string StampOf(string archivePath, ArchiveEntry entry)
        {
            long size = 0;
            long ticks = 0;
            try
            {
                var fi = new FileInfo(archivePath);
                if (fi.Exists) { size = fi.Length; ticks = fi.LastWriteTimeUtc.Ticks; }
            }
            catch { }
            return size.ToString() + ":" + ticks.ToString() + ":" + entry.Size.ToString() + ":" + (entry.Crc ?? string.Empty);
        }

        private SemaphoreSlim LockFor(string key)
        {
            lock (_gate)
            {
                SemaphoreSlim s;
                if (!_locks.TryGetValue(key, out s))
                {
                    s = new SemaphoreSlim(1, 1);
                    _locks[key] = s;
                }
                return s;
            }
        }

        /// <summary>同步取得条目实体文件（Dokan 同步回调用）。</summary>
        public string Materialize(string archivePath, ArchiveEntry entry, string password)
        {
            return MaterializeAsync(archivePath, entry, password, CancellationToken.None).GetAwaiter().GetResult().Path;
        }

        /// <summary>异步取得条目实体文件（必要时解压）。</summary>
        public async Task<MaterializedFile> MaterializeAsync(string archivePath, ArchiveEntry entry, string password, CancellationToken ct)
        {
            if (entry == null) throw new ArgumentNullException("entry");
            string key = entry.PathKey ?? PathUtil.Key(entry.InsidePath);
            string stamp = StampOf(archivePath, entry);

            lock (_gate)
            {
                CacheItem hit;
                if (_items.TryGetValue(key, out hit) && hit.Stamp == stamp && File.Exists(hit.LocalPath))
                {
                    _order.Remove(key);
                    _order.AddFirst(key);
                    hit.LastUse = DateTime.UtcNow;
                    return new MaterializedFile(hit.LocalPath, hit.Size, true);
                }
            }

            var gate = LockFor(key);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 双重检查：可能已被其它线程展开
                lock (_gate)
                {
                    CacheItem hit;
                    if (_items.TryGetValue(key, out hit) && hit.Stamp == stamp && File.Exists(hit.LocalPath))
                    {
                        _order.Remove(key);
                        _order.AddFirst(key);
                        hit.LastUse = DateTime.UtcNow;
                        return new MaterializedFile(hit.LocalPath, hit.Size, true);
                    }
                }

                string local = PathFor(key);
                string tmp = local + ".tmp";
                var sw = Stopwatch.StartNew();
                try
                {
                    if (_engine != null && _engine.Available)
                    {
                        await _engine.ExtractEntryAsync(archivePath, entry.InsidePath, tmp, password, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        ExtractWithSharpCompress(archivePath, entry, password, tmp);
                    }
                    if (File.Exists(local)) File.Delete(local);
                    File.Move(tmp, local);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }

                long size = 0;
                try { size = new FileInfo(local).Length; } catch { }
                FileLog.Debug("spool 展开 " + entry.InsidePath + " -> " + PathUtil.FormatSize(size) + " 用时 " + sw.ElapsedMilliseconds + "ms");

                lock (_gate)
                {
                    var item = new CacheItem
                    {
                        Key = key,
                        LocalPath = local,
                        Size = size,
                        LastUse = DateTime.UtcNow,
                        Stamp = stamp
                    };
                    CacheItem old;
                    if (_items.TryGetValue(key, out old)) _usedBytes -= old.Size;
                    _items[key] = item;
                    _order.Remove(key);
                    _order.AddFirst(key);
                    _usedBytes += size;
                    EvictLocked();
                }
                return new MaterializedFile(local, size, false);
            }
            finally
            {
                gate.Release();
            }
        }

        private static void ExtractWithSharpCompress(string archivePath, ArchiveEntry entry, string password, string outFile)
        {
            using (var fs = File.OpenRead(archivePath))
            using (var reader = global::SharpCompress.Readers.ReaderFactory.OpenReader(fs,
                new global::SharpCompress.Readers.ReaderOptions { Password = password, LeaveStreamOpen = false }))
            {
                while (reader.MoveToNextEntry())
                {
                    var e = reader.Entry;
                    if (e.IsDirectory) continue;
                    if (!string.Equals(PathUtil.Key(e.Key), entry.PathKey, StringComparison.OrdinalIgnoreCase)) continue;
                    string dir = Path.GetDirectoryName(outFile);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    using (var outFs = File.Create(outFile))
                    {
                        reader.WriteEntryTo(outFs);
                    }
                    return;
                }
            }
            throw new FileNotFoundException("归档中找不到条目: " + entry.InsidePath);
        }

        private void EvictLocked()
        {
            while (_usedBytes > _maxBytes && _order.Count > 0)
            {
                string victim = _order.Last.Value;
                _order.RemoveLast();
                CacheItem it;
                if (!_items.TryGetValue(victim, out it)) continue;
                _items.Remove(victim);
                _usedBytes -= it.Size;
                try { if (File.Exists(it.LocalPath)) File.Delete(it.LocalPath); } catch { }
            }
        }

        public void Invalidate(string key)
        {
            lock (_gate)
            {
                CacheItem it;
                if (!_items.TryGetValue(key, out it)) return;
                _items.Remove(key);
                _order.Remove(key);
                _usedBytes -= it.Size;
                try { if (File.Exists(it.LocalPath)) File.Delete(it.LocalPath); } catch { }
            }
        }

        /// <summary>归档被回写后整体失效。</summary>
        public void InvalidateAll()
        {
            lock (_gate)
            {
                foreach (var it in _items.Values)
                {
                    try { if (File.Exists(it.LocalPath)) File.Delete(it.LocalPath); } catch { }
                }
                _items.Clear();
                _order.Clear();
                _usedBytes = 0;
            }
        }

        public void Clear() => InvalidateAll();

        /// <summary>调整缓存上限（MB）并立即按需淘汰。</summary>
        public void Compact(int keepMb)
        {
            lock (_gate)
            {
                _maxBytes = Math.Max(32L * 1024 * 1024, keepMb * 1024L * 1024L);
                EvictLocked();
            }
        }
    }

    public struct MaterializedFile
    {
        public readonly string Path;
        public readonly long Size;
        public readonly bool CacheHit;

        public MaterializedFile(string path, long size, bool cacheHit)
        {
            Path = path;
            Size = size;
            CacheHit = cacheHit;
        }
    }
}
