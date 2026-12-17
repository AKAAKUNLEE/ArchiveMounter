using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Overlay;

namespace ArchiveMounter.Core.Vfs
{
    public enum VfsEntryKind
    {
        File = 0,
        Directory = 1
    }

    /// <summary>统一命名空间中的一个条目（归档 + overlay 叠加后）。</summary>
    public class VfsEntry
    {
        public string Path { get; set; }
        public string Name { get; set; }
        public bool IsDirectory { get; set; }
        public long Size { get; set; }
        public DateTime ModifiedUtc { get; set; }
        public uint Attributes { get; set; }

        /// <summary>内容来源：archive / overlay。</summary>
        public string Source { get; set; }

        /// <summary>对应归档条目（overlay 文件为 null）。</summary>
        public ArchiveEntry ArchiveEntry { get; set; }

        /// <summary>本地实体路径（overlay 文件直接可用；归档条目需 spool 展开）。</summary>
        public string LocalPath { get; set; }

        public VfsEntryKind Kind { get { return IsDirectory ? VfsEntryKind.Directory : VfsEntryKind.File; } }
        public bool FromOverlay { get { return string.Equals(Source, "overlay", StringComparison.OrdinalIgnoreCase); } }
    }

    /// <summary>
    /// 组合文件系统：对上层（Dokan / 目录镜像）提供统一 API，屏蔽归档与改动层的差异。
    /// <para>读解析顺序（关键不变式）：删除标记 → overlay 实体 → 归档条目 → 不存在。</para>
    /// <para>写路径：一律先落 overlay + journal，回写由 <see cref="Writeback.FlushCoordinator"/> 延迟合并。</para>
    /// </summary>
    public class ArchiveFileSystem
    {
        private readonly object _gate = new object();
        private readonly OverlayStore _overlay;
        private readonly ChangeJournal _journal;
        private readonly SpoolManager _spool;
        private readonly SevenZipEngine _engine;
        private readonly string _archivePath;
        private ArchiveIndex _index;
        private ArchiveSnapshot _snapshot;

        /// <summary>可写模式：false 时所有写操作抛 <see cref="UnauthorizedAccessException"/>。</summary>
        public bool Writable { get; set; }

        public bool PasswordRequired { get { return _index != null && _index.PasswordRequired; } }
        public string Password { get; set; }
        public ArchiveIndex Index { get { return _index; } }
        public ArchiveSnapshot Snapshot { get { return _snapshot; } }
        public ChangeJournal Journal { get { return _journal; } }
        public OverlayStore Overlay { get { return _overlay; } }
        public SpoolManager Spool { get { return _spool; } }
        public string ArchivePath { get { return _archivePath; } }
        public int OverlayCount { get { return _overlay == null ? 0 : _overlay.EnumerateFiles().Count(); } }

        public event EventHandler SnapshotChanged;

        public ArchiveFileSystem(string archivePath, ArchiveIndex index, OverlayStore overlay, ChangeJournal journal, SpoolManager spool, SevenZipEngine engine)
        {
            _archivePath = archivePath;
            _index = index;
            _overlay = overlay;
            _journal = journal;
            _spool = spool;
            _engine = engine;
            RebuildSnapshot();
        }

        /// <summary>按持久化状态重新加载改动层并重建快照（启动恢复场景）。</summary>
        public void Reload()
        {
            if (_journal != null) _journal.Load();
            RebuildSnapshot();
        }

        public void ReplaceIndex(ArchiveIndex index)
        {
            _index = index;
            RebuildSnapshot();
        }

        public void RebuildSnapshot()
        {
            lock (_gate)
            {
                if (_index == null)
                {
                    _snapshot = null;
                    return;
                }
                var overlayFiles = _overlay == null ? new List<string>() : _overlay.EnumerateFiles().ToList();
                var overlayDirs = _overlay == null ? new List<string>() : _overlay.EnumerateDirectories().ToList();
                var deleted = _journal == null ? new List<string>() : _journal.DeletedKeys.ToList();
                _snapshot = ArchiveSnapshot.Build(_index, overlayFiles, deleted,
                    p => _overlay == null ? 0 : _overlay.GetOverlayLength(p), overlayDirs);
            }
            RaiseChanged();
        }

        private void RaiseChanged()
        {
            var h = SnapshotChanged;
            if (h == null) return;
            try { h(this, EventArgs.Empty); } catch { }
        }

        private static string Norm(string path)
        {
            try { return PathUtil.Normalize(path); }
            catch (InvalidDataException) { return null; }
        }

        private static bool IsRoot(string normalized)
        {
            return string.IsNullOrEmpty(normalized);
        }

        // ---------------------------------------------------------------- 查询

        public bool Exists(string path)
        {
            var e = GetEntry(path);
            return e != null;
        }

        public VfsEntry GetEntry(string path)
        {
            string norm = Norm(path);
            if (norm == null) return null;
            var snap = _snapshot;
            if (snap == null) return null;

            if (IsRoot(norm)) return RootEntry();

            if (_journal != null && _journal.IsDeleted(norm))
            {
                // 删除标记优先：即便归档里有也视为不存在
                // 但 overlay 里若重新创建过（journal Apply 会清 _deleted），此处已是兜底
                if (!(_overlay != null && _overlay.HasOverlayFile(norm))) return null;
            }

            if (_overlay != null && _overlay.HasOverlayFile(norm))
            {
                long len = _overlay.GetOverlayLength(norm);
                return new VfsEntry
                {
                    Path = norm,
                    Name = PathUtil.Leaf(norm),
                    IsDirectory = false,
                    Size = len < 0 ? 0 : len,
                    ModifiedUtc = _overlay.GetOverlayWriteTime(norm).ToUniversalTime(),
                    Attributes = 0x20,
                    Source = "overlay",
                    LocalPath = _overlay.LocalPathFor(norm)
                };
            }

            var f = snap.FindFile(norm);
            if (f != null)
            {
                return new VfsEntry
                {
                    Path = f.InsidePath,
                    Name = PathUtil.Leaf(f.InsidePath),
                    IsDirectory = false,
                    Size = f.Size,
                    ModifiedUtc = f.ModifiedUtc,
                    Attributes = f.Attributes,
                    Source = "archive",
                    ArchiveEntry = f
                };
            }

            var d = snap.FindDirectory(norm);
            if (d != null)
            {
                return new VfsEntry
                {
                    Path = norm,
                    Name = PathUtil.Leaf(norm),
                    IsDirectory = true,
                    ModifiedUtc = d.ModifiedUtc,
                    Attributes = 0x10,
                    Source = "archive",
                    ArchiveEntry = d
                };
            }
            return null;
        }

        public VfsEntry RootEntry()
        {
            return new VfsEntry
            {
                Path = string.Empty,
                Name = string.Empty,
                IsDirectory = true,
                ModifiedUtc = _index != null ? _index.LoadedAt : DateTime.Now,
                Attributes = 0x10,
                Source = "archive"
            };
        }

        public List<VfsEntry> List(string directoryPath)
        {
            var result = new List<VfsEntry>();
            string norm = Norm(directoryPath);
            if (norm == null) return result;
            var snap = _snapshot;
            if (snap == null) return result;

            var dir = GetEntry(norm);
            if (dir == null || !dir.IsDirectory) return result;

            foreach (var child in snap.ListChildren(norm))
            {
                var e = GetEntry(child.InsidePath);
                if (e != null) result.Add(e);
            }
            return result;
        }

        // ---------------------------------------------------------------- 读

        /// <summary>
        /// 取得可随机访问的本地实体文件。overlay 直接返回；归档条目走 spool（必要时展开）。
        /// </summary>
        public string Materialize(string path, out VfsEntry entry)
        {
            entry = GetEntry(path);
            if (entry == null) throw new FileNotFoundException("文件不存在: " + path);
            if (entry.IsDirectory) throw new IOException("目标是目录: " + path);

            if (entry.FromOverlay) return entry.LocalPath;

            if (_spool == null) throw new InvalidOperationException("spool 未初始化，无法展开归档条目");
            var m = _spool.Materialize(_archivePath, entry.ArchiveEntry, Password);
            entry.LocalPath = m;
            return m;
        }

        public Stream OpenRead(string path)
        {
            VfsEntry e;
            string local = Materialize(path, out e);
            return new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024);
        }

        public byte[] ReadAllBytes(string path)
        {
            VfsEntry e;
            string local = Materialize(path, out e);
            return File.ReadAllBytes(local);
        }

        public long GetLength(string path)
        {
            var e = GetEntry(path);
            return e == null ? -1 : (e.IsDirectory ? 0 : e.Size);
        }

        // ---------------------------------------------------------------- 写

        /// <summary>按 Dokan 语义就地更新（WriteFile 有偏移时整文件读取再拼），保持读回一致。</summary>
        public void WriteAt(string path, long offset, byte[] buffer, int count)
        {
            string norm = Norm(path);
            if (norm == null) throw new IOException("非法路径: " + path);
            EnsureWritable(norm);
            if (count < 0 || count > buffer.Length) throw new ArgumentOutOfRangeException("count");

            bool inArchive = _snapshot != null && _snapshot.FindFile(norm) != null;

            if (offset <= 0 && !inArchive)
            {
                // 常见路径：整体覆盖写（新建或覆盖 overlay 文件）
                var slice = new byte[count];
                Buffer.BlockCopy(buffer, 0, slice, 0, count);
                WriteAllBytes(norm, slice);
                return;
            }

            // 随机偏移/部分覆盖：先取基线内容（overlay 或归档），扩到足够长度后写入区间
            byte[] baseline = inArchive ? ReadAllBytes(norm) : (_overlay.ReadAllBytesIfAny(norm) ?? Array.Empty<byte>());
            long need = offset + count;
            byte[] target = baseline;
            if (target.Length < need)
            {
                target = new byte[need];
                Buffer.BlockCopy(baseline, 0, target, 0, baseline.Length);
            }
            Buffer.BlockCopy(buffer, 0, target, (int)offset, count);
            WriteAllBytes(norm, target);
        }

        private void EnsureWritable(string path)
        {
            if (!Writable)
                throw new UnauthorizedAccessException("当前为只读保护模式，修改不会写回原包: " + path);
        }

        public void CreateDirectory(string path)
        {
            string norm = Norm(path);
            if (norm == null) throw new IOException("非法路径: " + path);
            EnsureWritable(norm);
            if (IsRoot(norm)) return;
            if (Exists(norm)) return;

            Directory.CreateDirectory(_overlay.LocalPathFor(norm, true));
            _journal.Record(ChangeKind.MkDir, norm);
            RebuildSnapshot();
        }

        public void WriteAllBytes(string path, byte[] content)
        {
            string norm = Norm(path);
            if (norm == null) throw new IOException("非法路径: " + path);
            if (IsRoot(norm)) throw new IOException("不能写入根目录");

            EnsureWritable(norm);
            var snapshotEntry = _snapshot == null ? null : _snapshot.FindFile(norm);

            _overlay.WriteAllBytes(norm, content ?? Array.Empty<byte>());

            ChangeKind kind = snapshotEntry != null ? ChangeKind.Modify : ChangeKind.Add;
            _journal.Record(kind, norm, null, content == null ? 0 : content.Length);
            RebuildSnapshot();
        }

        /// <summary>以流方式覆盖写入（Dokan WriteFile 用）。调用方需在关闭流后调用 <see cref="CompleteStreamWrite"/>。</summary>
        public Stream OpenWrite(string path)
        {
            string norm = Norm(path);
            if (norm == null) throw new IOException("非法路径: " + path);
            if (IsRoot(norm)) throw new IOException("不能写入根目录");
            EnsureWritable(norm);
            Directory.CreateDirectory(Path.GetDirectoryName(_overlay.LocalPathFor(norm, true)) ?? _overlay.FilesDir);
            return _overlay.OpenWrite(norm);
        }

        public void CompleteStreamWrite(string path, long length)
        {
            string norm = Norm(path);
            if (norm == null) return;
            bool existed = _snapshot != null && _snapshot.FindFile(norm) != null;
            var rec = _journal.Record(existed ? ChangeKind.Modify : ChangeKind.Add, norm, null, length);
            rec.Size = length;
            RebuildSnapshot();
        }

        public void AppendBytes(string path, byte[] chunk)
        {
            string norm = Norm(path);
            if (norm == null) throw new IOException("非法路径: " + path);
            EnsureWritable(norm);
            byte[] head = _overlay.ReadAllBytesIfAny(norm) ?? Array.Empty<byte>();
            var merged = new byte[head.Length + (chunk == null ? 0 : chunk.Length)];
            Buffer.BlockCopy(head, 0, merged, 0, head.Length);
            if (chunk != null) Buffer.BlockCopy(chunk, 0, merged, head.Length, chunk.Length);
            WriteAllBytes(norm, merged);
        }

        public void SetLength(string path, long length)
        {
            string norm = Norm(path);
            if (norm == null) throw new IOException("非法路径: " + path);
            EnsureWritable(norm);
            VfsEntry e;
            string local = Materialize(norm, out e);
            using (var fs = new FileStream(local, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                fs.SetLength(length);
            }
            bool existed = _snapshot != null && _snapshot.FindFile(norm) != null;
            _journal.Record(existed ? ChangeKind.Modify : ChangeKind.Add, norm, null, length);
            RebuildSnapshot();
        }

        public void Delete(string path, bool recursive)
        {
            string norm = Norm(path);
            if (norm == null) throw new IOException("非法路径: " + path);
            if (IsRoot(norm)) throw new IOException("不能删除根目录");
            EnsureWritable(norm);

            var entry = GetEntry(norm);
            if (entry == null) throw new FileNotFoundException("不存在: " + path);

            if (entry.IsDirectory)
            {
                var kids = List(norm);
                if (kids.Count > 0 && !recursive)
                    throw new IOException("目录非空: " + path);
                foreach (var k in kids) Delete(k.Path, true);

                _overlay.RemovePhysicalTree(norm);
                _journal.Record(ChangeKind.RmDir, norm);
            }
            else
            {
                _overlay.RemovePhysical(norm);
                bool inArchive = _snapshot != null && _snapshot.FindFile(norm) != null;
                if (inArchive)
                {
                    _journal.Record(ChangeKind.Delete, norm);
                    _journal.AddWhiteout(norm);
                }
                else
                {
                    // 仅是 overlay 新增的文件：撤销即可，不产生删除标记
                    _journal.Record(ChangeKind.Delete, norm);
                }
            }
            RebuildSnapshot();
        }

        public void Move(string from, string to, bool replace)
        {
            string src = Norm(from);
            string dst = Norm(to);
            if (src == null || dst == null) throw new IOException("非法路径: " + from + " -> " + to);
            if (IsRoot(src) || IsRoot(dst)) throw new IOException("不能移动根目录");
            EnsureWritable(src);

            var entry = GetEntry(src);
            if (entry == null) throw new FileNotFoundException("源不存在: " + from);
            if (entry.IsDirectory) throw new IOException("暂不支持重命名目录: " + from);

            if (!replace && GetEntry(dst) != null) throw new IOException("目标已存在: " + to);

            byte[] data = ReadAllBytes(src);
            _overlay.WriteAllBytes(dst, data);
            _overlay.RemovePhysical(src);

            // 语义：新路径立即生效（Modify/Add），旧路径记为删除标记。
            // 不用单条 Rename 记录——Rename 在 journal 里会“移动”记录键，无法同时保留删除标记。
            bool dstInArchive = _snapshot != null && _snapshot.FindFile(dst) != null;
            _journal.Record(dstInArchive ? ChangeKind.Modify : ChangeKind.Add, dst, null, data.Length,
                dstInArchive ? "覆盖归档同名条目" : null);
            if (_snapshot != null && _snapshot.FindFile(src) != null)
            {
                _journal.Record(ChangeKind.Delete, src);
                _journal.AddWhiteout(src);
            }
            else
            {
                // 源仅是 overlay 新增内容：撤销即可，不留删除标记
                _journal.Record(ChangeKind.Delete, src);
            }

            RebuildSnapshot();
        }

        public void SetTimes(string path, DateTime? created, DateTime? modified, DateTime? accessed)
        {
            string norm = Norm(path);
            if (norm == null) return;
            if (_overlay == null || !_overlay.HasOverlayFile(norm)) return; // 归档条目时间不改（不可变源）
            try
            {
                string local = _overlay.LocalPathFor(norm);
                if (modified.HasValue) File.SetLastWriteTimeUtc(local, modified.Value);
                if (created.HasValue) File.SetCreationTimeUtc(local, created.Value);
                if (accessed.HasValue) File.SetLastAccessTimeUtc(local, accessed.Value);
                RebuildSnapshot();
            }
            catch (Exception ex)
            {
                FileLog.Warn("设置时间失败 " + norm + ": " + ex.Message);
            }
        }

        /// <summary>统计：当前会话的未回写改动与体积（UI 角标）。</summary>
        public string DescribeStats()
        {
            if (_snapshot == null) return "未加载";
            return _snapshot.FileCount + " 个文件 / overlay " + OverlayCount +
                   (Writable ? " / 可写" : " / 只读");
        }
    }
}
