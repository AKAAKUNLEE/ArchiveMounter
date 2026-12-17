using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Overlay
{
    /// <summary>
    /// 改动层物理存储：所有新增/修改的文件内容落在 overlay\files\，删除标记落在 whiteouts。
    /// 写入采用 *.tmp + File.Move 原子替换，保证崩溃后不出现半截文件。
    /// </summary>
    public class OverlayStore
    {
        private readonly string _root;
        private readonly string _filesDir;

        public string Root => _root;
        public string FilesDir => _filesDir;

        public OverlayStore(string root)
        {
            _root = root;
            _filesDir = Path.Combine(root, "files");
            Directory.CreateDirectory(_filesDir);
        }

        public string LocalPathFor(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return _filesDir;
            return PathUtil.ToLocal(_filesDir, normalized);
        }

        /// <summary>同 <see cref="LocalPathFor(string)"/>，可选补齐父目录（写入场景）。</summary>
        public string LocalPathFor(string normalized, bool createParent)
        {
            if (string.IsNullOrEmpty(normalized)) return _filesDir;
            return PathUtil.ToLocal(_filesDir, normalized, createParent);
        }

        public bool HasOverlayFile(string normalized)
        {
            try
            {
                var p = LocalPathFor(normalized);
                return File.Exists(p);
            }
            catch { return false; }
        }

        public long GetOverlayLength(string normalized)
        {
            try
            {
                var fi = new FileInfo(LocalPathFor(normalized));
                return fi.Exists ? fi.Length : -1;
            }
            catch { return -1; }
        }

        public DateTime GetOverlayWriteTime(string normalized)
        {
            try
            {
                var fi = new FileInfo(LocalPathFor(normalized));
                return fi.Exists ? fi.LastWriteTime : DateTime.Now;
            }
            catch { return DateTime.Now; }
        }

        /// <summary>以流方式写入（覆盖）。调用方负责长度变化通知。</summary>
        public FileStream OpenWrite(string normalized)
        {
            string p = PathUtil.ToLocal(_filesDir, normalized, true);
            return new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 64 * 1024, FileOptions.WriteThrough);
        }

        public Stream OpenRead(string normalized)
        {
            string p = PathUtil.ToLocal(_filesDir, normalized);
            return new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.None);
        }

        public void WriteAllText(string normalized, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            WriteAllBytes(normalized, bytes);
        }

        public void WriteAllBytes(string normalized, byte[] bytes)
        {
            string p = PathUtil.ToLocal(_filesDir, normalized, true);
            string tmp = p + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(p)) File.Delete(p);
            File.Move(tmp, p);
            SetAttributesSafe(p, FileAttributes.Normal);
        }

        public byte[] ReadAllBytesIfAny(string normalized)
        {
            try
            {
                string p = LocalPathFor(normalized);
                return File.Exists(p) ? File.ReadAllBytes(p) : null;
            }
            catch { return null; }
        }

        /// <summary>物理删除 overlay 中的文件（连同空目录清理）。</summary>
        public void RemovePhysical(string normalized)
        {
            try
            {
                string p = LocalPathFor(normalized);
                if (File.Exists(p)) File.Delete(p);
                CleanupEmptyDirs(Path.GetDirectoryName(p));
            }
            catch (Exception ex)
            {
                FileLog.Warn("删除 overlay 文件失败: " + ex.Message);
            }
        }

        /// <summary>删除 overlay 中某路径（文件或整个目录树）。</summary>
        public void RemovePhysicalTree(string normalized)
        {
            try
            {
                string p = LocalPathFor(normalized);
                if (File.Exists(p)) File.Delete(p);
                if (Directory.Exists(p)) Directory.Delete(p, true);
                CleanupEmptyDirs(Path.GetDirectoryName(p) ?? _filesDir);
            }
            catch (Exception ex)
            {
                FileLog.Warn("删除 overlay 目录失败: " + ex.Message);
            }
        }

        private void CleanupEmptyDirs(string dir)
        {
            try
            {
                string rootFull = Path.GetFullPath(_filesDir).TrimEnd('\\');
                while (!string.IsNullOrEmpty(dir))
                {
                    string full = Path.GetFullPath(dir).TrimEnd('\\');
                    if (string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase)) break;
                    if (!Directory.Exists(full)) { dir = Path.GetDirectoryName(full); continue; }
                    if (Directory.EnumerateFileSystemEntries(full).GetEnumerator().MoveNext()) break;
                    Directory.Delete(full);
                    dir = Path.GetDirectoryName(full);
                }
            }
            catch { }
        }

        /// <summary>枚举 overlay 内所有文件（相对路径，'\' 分隔）。</summary>
        public IEnumerable<string> EnumerateFiles()
        {
            if (!Directory.Exists(_filesDir)) yield break;
            var stack = new Stack<string>();
            stack.Push(_filesDir);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                string[] subs;
                string[] files;
                try
                {
                    subs = Directory.GetDirectories(cur);
                    files = Directory.GetFiles(cur);
                }
                catch { continue; }
                foreach (var s in subs) stack.Push(s);
                foreach (var f in files)
                {
                    if (f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    string rel = f.Substring(_filesDir.Length).TrimStart('\\');
                    yield return rel;
                }
            }
        }

        /// <summary>枚举 overlay 内所有目录（相对路径，'\' 分隔）。空目录也必须出现在快照里。</summary>
        public IEnumerable<string> EnumerateDirectories()
        {
            if (!Directory.Exists(_filesDir)) yield break;
            var stack = new Stack<string>();
            stack.Push(_filesDir);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                string[] subs;
                try { subs = Directory.GetDirectories(cur); }
                catch { continue; }
                foreach (var s in subs)
                {
                    stack.Push(s);
                    string rel = s.Substring(_filesDir.Length).TrimStart('\\');
                    if (rel.Length > 0) yield return rel;
                }
            }
        }

        public long TotalOverlayBytes()
        {
            long total = 0;
            foreach (var rel in EnumerateFiles())
            {
                try
                {
                    var fi = new FileInfo(Path.Combine(_filesDir, rel));
                    if (fi.Exists) total += fi.Length;
                }
                catch { }
            }
            return total;
        }

        public void ClearAll()
        {
            try
            {
                if (Directory.Exists(_filesDir)) Directory.Delete(_filesDir, true);
            }
            catch (Exception ex)
            {
                FileLog.Warn("清空 overlay 失败: " + ex.Message);
            }
            Directory.CreateDirectory(_filesDir);
        }

        public static void SetAttributesSafe(string path, FileAttributes attr)
        {
            try { File.SetAttributes(path, attr); } catch { }
        }
    }
}
