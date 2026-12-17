using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Writeback
{
    /// <summary>一次回写前备份的描述。</summary>
    public class BackupRecord
    {
        public string ArchivePath { get; set; }
        public string BackupPath { get; set; }
        public long Size { get; set; }
        public DateTime Time { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// 回写前备份 + 失败回滚 + 保留数轮转。
    /// <para>布局：&lt;root&gt;\&lt;归档名&gt;\&lt;时间戳&gt;-&lt;序号&gt;.bak，同目录 index.tsv 记录元信息。</para>
    /// <para>回滚策略：先写 restore.tmp 再原子替换，避免回滚本身把原包写坏；若原包正被占用，退化为直接覆盖写。</para>
    /// </summary>
    public class BackupManager
    {
        private const string IndexName = "index.tsv";
        private readonly string _root;
        private readonly object _gate = new object();
        private int _keepCount;

        public string Root => _root;

        /// <summary>保留份数（0 表示不限制）。</summary>
        public int KeepCount
        {
            get { lock (_gate) return _keepCount; }
            set { lock (_gate) _keepCount = Math.Max(0, value); }
        }

        public BackupManager(string root, int keepCount = 2)
        {
            _root = root;
            _keepCount = Math.Max(0, keepCount);
            try { Directory.CreateDirectory(_root); } catch { }
        }

        private string DirFor(string archivePath)
        {
            string name = PathUtil.SafeFileName(Path.GetFileNameWithoutExtension(archivePath));
            return Path.Combine(_root, name);
        }

        /// <summary>
        /// 创建一份备份。返回 null 表示调用方要求跳过备份（文件不存在等）。
        /// </summary>
        public BackupRecord Create(string archivePath, string reason = null)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return null;
            if (!File.Exists(archivePath))
            {
                FileLog.Warn("备份跳过：归档不存在 " + archivePath);
                return null;
            }

            string dir = DirFor(archivePath);
            Directory.CreateDirectory(dir);

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string target = Path.Combine(dir, stamp + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".bak");

            // 归档可能被 7z 打开无共享写（此时抛异常由调用方决定是否继续回写）
            long size;
            using (var src = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024))
            {
                src.CopyTo(dst, 1024 * 1024);
                dst.Flush(true);
                size = dst.Length;
            }

            var rec = new BackupRecord
            {
                ArchivePath = archivePath,
                BackupPath = target,
                Size = size,
                Time = DateTime.Now,
                Reason = reason
            };

            lock (_gate)
            {
                AppendIndex(rec);
                Rotate(archivePath);
            }
            FileLog.Info("已备份归档 " + PathUtil.FormatSize(size) + " -> " + target);
            return rec;
        }

        private void AppendIndex(BackupRecord rec)
        {
            try
            {
                string line = rec.Time.ToString("o") + "\t" + rec.Size.ToString() + "\t" +
                              (rec.Reason ?? string.Empty).Replace('\t', ' ') + "\t" + Path.GetFileName(rec.BackupPath) + "\n";
                File.AppendAllText(Path.Combine(Path.GetDirectoryName(rec.BackupPath), IndexName), line);
            }
            catch (Exception ex)
            {
                FileLog.Warn("写备份索引失败: " + ex.Message);
            }
        }

        /// <summary>列出某归档的历史备份（新→旧）。</summary>
        public List<BackupRecord> List(string archivePath)
        {
            var result = new List<BackupRecord>();
            string dir;
            try { dir = DirFor(archivePath); } catch { return result; }
            if (!Directory.Exists(dir)) return result;
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*.bak"))
                {
                    FileInfo fi;
                    try { fi = new FileInfo(f); } catch { continue; }
                    result.Add(new BackupRecord
                    {
                        ArchivePath = archivePath,
                        BackupPath = f,
                        Size = fi.Length,
                        Time = fi.LastWriteTime
                    });
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("枚举备份失败: " + ex.Message);
            }
            result.Sort((a, b) => b.Time.CompareTo(a.Time));
            return result;
        }

        /// <summary>按保留数裁剪旧备份（最新的 KeepCount 份保留）。</summary>
        public void Rotate(string archivePath)
        {
            if (_keepCount <= 0) return;
            var list = List(archivePath);
            for (int i = _keepCount; i < list.Count; i++)
            {
                try
                {
                    File.Delete(list[i].BackupPath);
                    FileLog.Debug("轮转删除旧备份 " + Path.GetFileName(list[i].BackupPath));
                }
                catch (Exception ex)
                {
                    FileLog.Warn("删除旧备份失败: " + ex.Message);
                }
            }
        }

        /// <summary>滚动到全局最新备份。</summary>
        public BackupRecord Latest(string archivePath)
        {
            var list = List(archivePath);
            return list.Count == 0 ? null : list[0];
        }

        /// <summary>
        /// 用备份覆盖回原归档（失败回滚）。返回原归档是否已恢复。
        /// </summary>
        public bool Restore(BackupRecord rec)
        {
            if (rec == null || string.IsNullOrEmpty(rec.BackupPath) || !File.Exists(rec.BackupPath)) return false;
            string dst = rec.ArchivePath;
            string tmp = dst + ".restore.tmp";
            try
            {
                // 先复制到临时文件再原子替换：回滚中途崩溃也不会留下半个归档
                File.Copy(rec.BackupPath, tmp, true);
                if (File.Exists(dst)) File.Replace(tmp, dst, null);
                else File.Move(tmp, dst);
                FileLog.Info("已从备份回滚归档: " + Path.GetFileName(rec.BackupPath) + " -> " + dst);
                return true;
            }
            catch (Exception ex)
            {
                FileLog.Warn("原子回滚失败，尝试直接覆盖: " + ex.Message);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                try
                {
                    File.Copy(rec.BackupPath, dst, true);
                    FileLog.Info("已直接覆盖回滚归档: " + dst);
                    return true;
                }
                catch (Exception ex2)
                {
                    FileLog.Error("回滚失败（需人工介入）: " + dst, ex2);
                    return false;
                }
            }
        }

        /// <summary>清理某归档的全部备份（用户选择“丢弃改动并还原原始”后调用）。</summary>
        public void Purge(string archivePath)
        {
            string dir;
            try { dir = DirFor(archivePath); } catch { return; }
            if (!Directory.Exists(dir)) return;
            try { Directory.Delete(dir, true); } catch (Exception ex) { FileLog.Warn("清理备份目录失败: " + ex.Message); }
        }

        /// <summary>备份占用总字节（设置面板展示）。</summary>
        public long TotalBytes()
        {
            long total = 0;
            if (!Directory.Exists(_root)) return 0;
            try
            {
                foreach (var f in Directory.GetFiles(_root, "*.bak", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return total;
        }
    }
}
