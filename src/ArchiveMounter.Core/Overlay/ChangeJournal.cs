using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Overlay
{
    public enum ChangeKind
    {
        Add = 0,
        Modify = 1,
        Delete = 2,
        Rename = 3,
        MkDir = 4,
        RmDir = 5
    }

    public class ChangeRecord
    {
        public ChangeKind Kind { get; set; }
        public string Path { get; set; }
        public string Target { get; set; }
        public DateTime Time { get; set; } = DateTime.Now;
        public long Size { get; set; }
        public bool Flushed { get; set; }
        public string Note { get; set; }

        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case ChangeKind.Add: return "新增";
                    case ChangeKind.Modify: return "修改";
                    case ChangeKind.Delete: return "删除";
                    case ChangeKind.Rename: return "重命名";
                    case ChangeKind.MkDir: return "新建目录";
                    case ChangeKind.RmDir: return "删除目录";
                    default: return Kind.ToString();
                }
            }
        }
    }

    /// <summary>
    /// 改动日志：TSV 追加写（崩溃只丢尾部半行），内存中按路径去重合并得到当前有效改动集。
    /// 同时维护删除集（whiteouts）与显式目录集。
    /// </summary>
    public class ChangeJournal
    {
        private readonly string _journalPath;
        private readonly string _whiteoutsPath;
        private readonly object _gate = new object();
        private readonly Dictionary<string, ChangeRecord> _effective = new Dictionary<string, ChangeRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _dirDeletes = new List<string>();
        private long _journalOffset;

        public string JournalPath => _journalPath;
        public IReadOnlyCollection<string> DeletedKeys => _deleted;
        public IReadOnlyCollection<string> ExplicitDirs => _dirs;

        public ChangeJournal(string root)
        {
            Directory.CreateDirectory(root);
            _journalPath = Path.Combine(root, "journal.tsv");
            _whiteoutsPath = Path.Combine(root, "whiteouts.tsv");
        }

        public static string Cut(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        public static string Uncut(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    if (n == 't') { sb.Append('\t'); i++; continue; }
                    if (n == 'r') { sb.Append('\r'); i++; continue; }
                    if (n == 'n') { sb.Append('\n'); i++; continue; }
                    if (n == '\\') { sb.Append('\\'); i++; continue; }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        public void Load()
        {
            lock (_gate)
            {
                _effective.Clear();
                _deleted.Clear();
                _dirs.Clear();
                _dirDeletes.Clear();
                _journalOffset = 0;

                if (File.Exists(_journalPath))
                {
                    foreach (var line in ReadCompleteLines(_journalPath))
                    {
                        var parts = line.Split('\t');
                        if (parts.Length < 4) continue;
                        ChangeKind kind;
                        if (!Enum.TryParse(parts[1], true, out kind)) continue;
                        DateTime ts;
                        if (!DateTime.TryParse(parts[0], out ts)) ts = DateTime.Now;
                        var rec = new ChangeRecord
                        {
                            Time = ts,
                            Kind = kind,
                            Path = Uncut(parts[2]),
                            Target = Uncut(parts[3])
                        };
                        Apply(rec);
                    }
                    try
                    {
                        var fi = new FileInfo(_journalPath);
                        _journalOffset = fi.Exists ? fi.Length : 0;
                    }
                    catch { }
                }

                if (File.Exists(_whiteoutsPath))
                {
                    foreach (var line in ReadCompleteLines(_whiteoutsPath))
                    {
                        var p = Uncut(line).Trim();
                        if (p.Length > 0) _deleted.Add(PathUtil.Key(p));
                    }
                }

                FileLog.Info("journal 载入：有效改动 " + _effective.Count + "，删除标记 " + _deleted.Count);
            }
        }

        private static IEnumerable<string> ReadCompleteLines(string path)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch { yield break; }
            string text = Encoding.UTF8.GetString(bytes);
            int lastNl = text.LastIndexOf('\n');
            if (lastNl < 0) yield break; // 无完整行
            text = text.Substring(0, lastNl);
            foreach (var l in text.Split('\n'))
            {
                var t = l.TrimEnd('\r');
                if (t.Length > 0) yield return t;
            }
        }

        private void Apply(ChangeRecord rec)
        {
            string key = PathUtil.Key(rec.Path);
            switch (rec.Kind)
            {
                case ChangeKind.Delete:
                    // 删除记录既要进删除集（供读路径白名单过滤），也要保留在 _effective
                    // 供 FlushCoordinator 做 7z d 回写；删除后不再读回该条目。
                    _deleted.Add(key);
                    _effective[key] = rec;
                    break;
                case ChangeKind.RmDir:
                    _effective.Remove(key);
                    _deleted.Add(key);
                    if (rec.Kind == ChangeKind.RmDir) _dirDeletes.Add(key);
                    _dirs.Remove(key);
                    break;
                case ChangeKind.MkDir:
                    _deleted.Remove(key);
                    _dirs.Add(key);
                    _effective[key] = rec;
                    break;
                case ChangeKind.Rename:
                    _effective.Remove(key);
                    _deleted.Add(key);
                    _deleted.Remove(PathUtil.Key(rec.Target));
                    _effective[PathUtil.Key(rec.Target)] = rec;
                    break;
                default:
                    _deleted.Remove(key);
                    _effective[key] = rec;
                    break;
            }
        }

        public ChangeRecord Record(ChangeKind kind, string path, string target = null, long size = 0, string note = null)
        {
            var rec = new ChangeRecord
            {
                Kind = kind,
                Path = path ?? string.Empty,
                Target = target ?? string.Empty,
                Size = size,
                Time = DateTime.Now,
                Note = note
            };
            lock (_gate)
            {
                Apply(rec);
                AppendLine(_journalPath, rec.Time.ToString("o") + "\t" + rec.Kind + "\t" + Cut(rec.Path) + "\t" + Cut(rec.Target));
            }
            return rec;
        }

        public void AddWhiteout(string path)
        {
            string key = PathUtil.Key(path);
            lock (_gate)
            {
                if (!_deleted.Add(key)) return;
                AppendLine(_whiteoutsPath, Cut(path));
            }
        }

        /// <summary>回写成功后撤销某条删除标记（whiteouts 为追加日志，内存集为准，下次 Compact 落盘）。</summary>
        public void RemoveWhiteout(string path)
        {
            string key = PathUtil.Key(path);
            lock (_gate) { _deleted.Remove(key); }
        }

        /// <summary>改动集里的删除项数量。</summary>
        public int DeletedCount
        {
            get { lock (_gate) return _deleted.Count; }
        }

        /// <summary>当前有效改动数（含目录类）。</summary>
        public int EffectiveCount
        {
            get { lock (_gate) return _effective.Count; }
        }

        private void AppendLine(string file, string line)
        {
            try
            {
                using (var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    var bytes = Encoding.UTF8.GetBytes(line + "\n");
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
            }
            catch (Exception ex)
            {
                FileLog.Error("写 journal 失败", ex);
            }
        }

        public bool IsDeleted(string normalized)
        {
            lock (_gate) { return _deleted.Contains(PathUtil.Key(normalized)); }
        }

        public bool IsExplicitDir(string normalized)
        {
            lock (_gate) { return _dirs.Contains(PathUtil.Key(normalized)); }
        }

        public List<ChangeRecord> EffectiveChanges()
        {
            lock (_gate) { return _effective.Values.OrderByDescending(r => r.Time).ToList(); }
        }

        /// <summary>仅返回需要回写的“内容类”改动（新增/修改/删除），排除目录类。</summary>
        public List<ChangeRecord> PendingWriteBack()
        {
            lock (_gate)
            {
                return _effective.Values
                    .Where(r => r.Kind == ChangeKind.Add || r.Kind == ChangeKind.Modify ||
                                r.Kind == ChangeKind.Delete || r.Kind == ChangeKind.Rename)
                    .OrderBy(r => r.Time)
                    .ToList();
            }
        }

        public long PendingBytes()
        {
            lock (_gate) { return _effective.Values.Where(r => r.Kind != ChangeKind.Delete).Sum(r => r.Size); }
        }

        /// <summary>压缩 journal（保留当前有效状态，重写为等价的精简记录）。</summary>
        public void Compact(OverlayStore store)
        {
            lock (_gate)
            {
                try
                {
                    string tmp = _journalPath + ".compact";
                    var sb = new StringBuilder();
                    foreach (var r in _effective.Values.OrderBy(r => r.Time))
                    {
                        sb.Append(r.Time.ToString("o")).Append('\t').Append(r.Kind).Append('\t')
                          .Append(Cut(r.Path)).Append('\t').Append(Cut(r.Target)).Append('\n');
                    }
                    File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(_journalPath)) File.Replace(tmp, _journalPath, null);
                    else File.Move(tmp, _journalPath);

                    string wtmp = _whiteoutsPath + ".compact";
                    var wsb = new StringBuilder();
                    foreach (var d in _deleted) wsb.Append(Cut(d)).Append('\n');
                    File.WriteAllText(wtmp, wsb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(_whiteoutsPath)) File.Replace(wtmp, _whiteoutsPath, null);
                    else File.Move(wtmp, _whiteoutsPath);
                    try { _journalOffset = new FileInfo(_journalPath).Length; } catch { }
                }
                catch (Exception ex)
                {
                    FileLog.Warn("journal 压缩失败: " + ex.Message);
                }
            }
        }

        /// <summary>把已成功回写的改动从有效集中移除（保留历史 TSV 供审计）。</summary>
        public void MarkFlushed(IEnumerable<ChangeRecord> records)
        {
            lock (_gate)
            {
                foreach (var r in records)
                {
                    string key = PathUtil.Key(r.Kind == ChangeKind.Rename ? r.Target : r.Path);
                    ChangeRecord cur;
                    if (_effective.TryGetValue(key, out cur) && ReferenceEquals(cur, r)) _effective.Remove(key);
                    else if (_effective.TryGetValue(PathUtil.Key(r.Path), out cur) && ReferenceEquals(cur, r)) _effective.Remove(PathUtil.Key(r.Path));
                }
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _effective.Clear();
                _deleted.Clear();
                _dirs.Clear();
                _dirDeletes.Clear();
                try { if (File.Exists(_journalPath)) File.Delete(_journalPath); } catch { }
                try { if (File.Exists(_whiteoutsPath)) File.Delete(_whiteoutsPath); } catch { }
                _journalOffset = 0;
            }
        }
    }
}
