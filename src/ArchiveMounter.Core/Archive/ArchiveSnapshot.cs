using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Archive
{
    /// <summary>
    /// 归档摘要：归档库卡片与挂载会话头部所需的元信息。
    /// 由 <see cref="ArchiveIndex"/> 计算，不做物理 IO。
    /// </summary>
    public class ArchiveSummary
    {
        public string ArchivePath { get; set; }
        public string DisplayName { get; set; }
        public ArchiveFormatKind Kind { get; set; }
        public string Badge { get; set; }
        public long FileSizeOnDisk { get; set; }
        public long TotalUncompressed { get; set; }
        public int FileCount { get; set; }
        public int DirectoryCount { get; set; }
        public bool Encrypted { get; set; }
        public bool CanUpdateInPlace { get; set; }
        public bool IsSolid { get; set; }
        public DateTime ArchiveLastWriteTime { get; set; }
        public DateTime IndexedAt { get; set; }

        /// <summary>压缩率（未压缩/磁盘），空包返回 1。</summary>
        public double CompressionRatio
        {
            get
            {
                if (FileSizeOnDisk <= 0) return 1.0;
                return (double)TotalUncompressed / FileSizeOnDisk;
            }
        }
    }

    public static class ArchiveIndexExtensions
    {
        public static ArchiveSummary Summarize(this ArchiveIndex index, string displayName = null)
        {
            if (index == null) return null;
            string path = index.ArchivePath;
            long onDisk = 0;
            DateTime mtime = DateTime.MinValue;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists) { onDisk = fi.Length; mtime = fi.LastWriteTime; }
            }
            catch { }

            return new ArchiveSummary
            {
                ArchivePath = path,
                DisplayName = string.IsNullOrEmpty(displayName) ? Path.GetFileName(path) : displayName,
                Kind = index.Kind,
                Badge = ArchiveFormats.Badge(index.Kind),
                FileSizeOnDisk = onDisk,
                TotalUncompressed = index.TotalSize,
                FileCount = index.FileCount,
                DirectoryCount = index.DirectoryCount,
                Encrypted = index.Encrypted,
                CanUpdateInPlace = ArchiveFormats.CanUpdateInPlace(index.Kind),
                IsSolid = ArchiveFormats.IsSolidFormat(index.Kind),
                ArchiveLastWriteTime = mtime,
                IndexedAt = index.LoadedAt
            };
        }
    }

    /// <summary>
    /// 索引快照：物理归档 + 可选 overlay 改动层叠加后的统一只读视图。
    /// 读路径解析顺序：删除标记 → overlay 实体 → 归档条目 → 不存在。
    /// </summary>
    public class ArchiveSnapshot
    {
        private readonly Dictionary<string, ArchiveEntry> _files;
        private readonly Dictionary<string, ArchiveEntry> _dirs;
        private readonly Dictionary<string, List<string>> _children;

        public ArchiveIndex Base { get; private set; }
        public string ArchivePath => Base.ArchivePath;
        public int PhysicalFileCount { get; private set; }
        public int OverlayFileCount { get; private set; }
        public int DeletedCount { get; private set; }

        public IEnumerable<ArchiveEntry> Files => _files.Values;
        public IEnumerable<ArchiveEntry> Directories => _dirs.Values;
        public int FileCount => _files.Count;
        public int DirectoryCount => _dirs.Count;
        public long TotalSize => _files.Values.Sum(f => f.Size);

        private ArchiveSnapshot()
        {
            _files = new Dictionary<string, ArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            _dirs = new Dictionary<string, ArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            _children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 构建快照。
        /// </summary>
        /// <param name="index">物理归档索引</param>
        /// <param name="overlayFiles">overlay 中的相对路径（'\' 分隔）</param>
        /// <param name="deleted">删除标记（任意大小写，内部转 key）</param>
        /// <param name="overlaySize">取 overlay 文件大小的回调，用于展示</param>
        public static ArchiveSnapshot Build(
            ArchiveIndex index,
            IEnumerable<string> overlayFiles,
            IEnumerable<string> deleted,
            Func<string, long> overlaySize = null,
            IEnumerable<string> overlayDirs = null)
        {
            if (index == null) throw new ArgumentNullException("index");

            var snap = new ArchiveSnapshot
            {
                Base = index,
                PhysicalFileCount = index.FileCount
            };

            // 1) 拷贝物理索引（目录 + 文件）
            foreach (var d in index.Directories) snap._dirs[d.PathKey] = d;
            foreach (var f in index.Files) snap._files[f.PathKey] = f;

            // 2) 删除标记
            var del = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (deleted != null)
            {
                foreach (var d in deleted)
                {
                    if (string.IsNullOrEmpty(d)) continue;
                    del.Add(PathUtil.Key(d));
                }
            }
            snap.DeletedCount = del.Count;
            foreach (var k in del)
            {
                snap._files.Remove(k);
                if (k.Length == 0) continue;
                // 前缀删除：覆盖目录整体删除
                string prefix = k + "\\";
                foreach (var fk in snap._files.Keys.Where(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    snap._files.Remove(fk);
                foreach (var dk in snap._dirs.Keys.Where(x => x.Equals(k, StringComparison.OrdinalIgnoreCase) ||
                                                             x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    snap._dirs.Remove(dk);
            }

            // 3) overlay 实体
            if (overlayFiles != null)
            {
                foreach (var rel in overlayFiles)
                {
                    string norm;
                    try { norm = PathUtil.Normalize(rel); }
                    catch { continue; }
                    if (norm.Length == 0) continue;
                    string key = PathUtil.Key(norm);
                    long size = 0;
                    if (overlaySize != null)
                    {
                        try { size = overlaySize(norm); } catch { }
                        if (size < 0) size = 0;
                    }
                    snap._files[key] = new ArchiveEntry
                    {
                        InsidePath = norm,
                        PathKey = key,
                        IsDirectory = false,
                        Size = size,
                        PackedSize = size,
                        ModifiedUtc = DateTime.Now,
                        CreatedUtc = DateTime.Now,
                        Attributes = 0x20
                    };
                    snap.OverlayFileCount++;

                    // 补齐上级目录
                    string parent = PathUtil.Parent(norm);
                    while (!string.IsNullOrEmpty(parent))
                    {
                        string pk = PathUtil.Key(parent);
                        if (snap._dirs.ContainsKey(pk)) break;
                        snap._dirs[pk] = new ArchiveEntry
                        {
                            InsidePath = parent,
                            PathKey = pk,
                            IsDirectory = true,
                            ModifiedUtc = DateTime.Now,
                            Attributes = 0x10
                        };
                        parent = PathUtil.Parent(parent);
                    }
                }
            }

            // 4) overlay 目录（空目录不会由文件补齐，必须显式加入，否则挂载后看不到新建的空文件夹）
            if (overlayDirs != null)
            {
                foreach (var rel in overlayDirs)
                {
                    string norm;
                    try { norm = PathUtil.Normalize(rel); }
                    catch { continue; }
                    if (norm.Length == 0) continue;
                    string key = PathUtil.Key(norm);
                    if (del.Contains(key)) continue;
                    if (!snap._dirs.ContainsKey(key))
                    {
                        snap._dirs[key] = new ArchiveEntry
                        {
                            InsidePath = norm,
                            PathKey = key,
                            IsDirectory = true,
                            ModifiedUtc = DateTime.Now,
                            Attributes = 0x10
                        };
                    }
                    // 补齐上级目录
                    string parent = PathUtil.Parent(norm);
                    while (!string.IsNullOrEmpty(parent))
                    {
                        string pk = PathUtil.Key(parent);
                        if (snap._dirs.ContainsKey(pk)) break;
                        snap._dirs[pk] = new ArchiveEntry
                        {
                            InsidePath = parent,
                            PathKey = pk,
                            IsDirectory = true,
                            ModifiedUtc = DateTime.Now,
                            Attributes = 0x10
                        };
                        parent = PathUtil.Parent(parent);
                    }
                }
            }

            snap.RebuildChildren();
            return snap;
        }

        private void RebuildChildren()
        {
            _children.Clear();
            // 根目录 key 恒为空串：索引里的隐式/显式根目录不一定带空 key，这里必须显式建桶，
            // 否则所有顶级文件与顶级目录都会因为找不到父桶而丢失（挂载后根目录为空）。
            _children[string.Empty] = new List<string>();
            foreach (var dk in _dirs.Keys)
            {
                if (dk.Length == 0) continue;
                if (!_children.ContainsKey(dk)) _children[dk] = new List<string>();
            }
            var pending = new List<string>();
            foreach (var fk in _files.Keys)
            {
                string p = PathUtil.Parent(fk);
                List<string> list;
                if (_children.TryGetValue(p, out list)) list.Add(fk);
                else pending.Add(fk);
            }
            foreach (var dk in _dirs.Keys)
            {
                string p = PathUtil.Parent(dk);
                List<string> list;
                if (!_children.TryGetValue(p, out list)) continue;
                list.Add(dk);
            }
            foreach (var list in _children.Values) list.Sort(StringComparer.OrdinalIgnoreCase);
            if (pending.Count > 0) FileLog.Debug("快照存在无父目录条目 " + pending.Count + " 个");
        }

        public ArchiveEntry FindFile(string normalized)
        {
            ArchiveEntry e;
            return _files.TryGetValue(PathUtil.Key(normalized), out e) ? e : null;
        }

        public ArchiveEntry FindDirectory(string normalized)
        {
            string key = PathUtil.Key(normalized);
            if (key.Length == 0) return RootEntry;
            ArchiveEntry e;
            return _dirs.TryGetValue(key, out e) ? e : null;
        }

        public static ArchiveEntry RootEntry
        {
            get { return new ArchiveEntry { InsidePath = string.Empty, PathKey = string.Empty, IsDirectory = true, Attributes = 0x10 }; }
        }

        public bool Exists(string normalized)
        {
            string key = PathUtil.Key(normalized);
            return _files.ContainsKey(key) || (key.Length == 0) || _dirs.ContainsKey(key);
        }

        public List<ArchiveEntry> ListChildren(string normalizedDir)
        {
            var result = new List<ArchiveEntry>();
            List<string> kids;
            if (!_children.TryGetValue(PathUtil.Key(normalizedDir), out kids)) return result;
            foreach (var k in kids)
            {
                ArchiveEntry f;
                if (_files.TryGetValue(k, out f)) { result.Add(f); continue; }
                ArchiveEntry d;
                if (_dirs.TryGetValue(k, out d)) result.Add(d);
            }
            return result;
        }

        /// <summary>祖先链路径（不含自己，末尾为根目录空串）。</summary>
        public static IEnumerable<string> AncestorsOf(string normalized)
        {
            string cur = PathUtil.Parent(normalized);
            while (true)
            {
                yield return cur;
                if (cur.Length == 0) yield break;
                cur = PathUtil.Parent(cur);
            }
        }

        /// <summary>导出为文本树，用于诊断与冒烟断言。</summary>
        public string DumpTree(int maxEntries = 2000)
        {
            var sb = new StringBuilder();
            int n = 0;
            DumpDir(string.Empty, 0, sb, ref n, maxEntries);
            return sb.ToString();
        }

        private void DumpDir(string dir, int depth, StringBuilder sb, ref int n, int maxEntries)
        {
            foreach (var child in ListChildren(dir))
            {
                if (n++ >= maxEntries) return;
                sb.Append(new string(' ', depth * 2));
                sb.Append(child.IsDirectory ? "[D] " : "[F] ");
                sb.Append(PathUtil.Leaf(child.PathKey));
                if (!child.IsDirectory) sb.Append("  ").Append(child.Size);
                sb.Append('\n');
                if (child.IsDirectory) DumpDir(child.PathKey, depth + 1, sb, ref n, maxEntries);
            }
        }
    }
}
