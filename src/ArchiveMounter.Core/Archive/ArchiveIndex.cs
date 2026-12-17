using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Archive
{
    /// <summary>
    /// 归档条目索引：归档内路径键 -> 条目，另维护目录节点（隐式目录补齐）。
    /// 优先 7z l -slt（信息最全：CRC/属性/加密位），失败回退 SharpCompress（纯托管）。
    /// 同时为单文件流格式（gz/bz2/xz）合成隐式主文件名，避免挂载后只见一个光秃秃的文件名。
    /// </summary>
    public class ArchiveIndex
    {
        public string ArchivePath { get; private set; }
        public ArchiveFormatKind Kind { get; private set; }
        public bool Encrypted { get; private set; }
        public DateTime LoadedAt { get; private set; }

        /// <summary>索引来源：7z / SharpCompress / Empty。</summary>
        public string Source { get; private set; }

        /// <summary>回退原因（7z 失败信息），供诊断面板展示。</summary>
        public string Warning { get; private set; }

        /// <summary>归档已加密且当前密码无效/缺失；UI 应弹密码框而不是提示“已损坏”。</summary>
        public bool PasswordRequired { get; private set; }

        private readonly Dictionary<string, ArchiveEntry> _files = new Dictionary<string, ArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ArchiveEntry> _dirs = new Dictionary<string, ArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        public int FileCount => _files.Count;
        public int DirectoryCount => _dirs.Count;
        public int EntryCount => _files.Count + _dirs.Count;
        public long TotalSize => _files.Values.Sum(f => f.Size);
        public long TotalPackedSize => _files.Values.Sum(f => f.PackedSize);

        public IEnumerable<ArchiveEntry> Files => _files.Values;
        public IEnumerable<ArchiveEntry> Directories => _dirs.Values;

        private ArchiveIndex() { }

        /// <summary>同步加载（UI 线程外调用）。</summary>
        public static ArchiveIndex Load(string archivePath, SevenZipEngine engine, string password = null)
        {
            return LoadAsync(archivePath, engine, password, CancellationToken.None).GetAwaiter().GetResult();
        }

        /// <summary>异步加载，内部执行 7z/SharpCompress 索引。</summary>
        public static async Task<ArchiveIndex> LoadAsync(string archivePath, SevenZipEngine engine, string password = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) throw new ArgumentNullException("archivePath");
            if (!File.Exists(archivePath)) throw new FileNotFoundException("归档不存在: " + archivePath);

            var idx = new ArchiveIndex
            {
                ArchivePath = Path.GetFullPath(archivePath),
                Kind = ArchiveFormats.Detect(archivePath),
                LoadedAt = DateTime.Now
            };

            // 加密包头：SharpCompress 同样读不出条目，先记录下来供 UI 提示
            bool passwordRejected = false;
            // 7z 对 zip 只加密内容（不加密头）时仍能列出条目，需单独判定密码是否有效
            bool headerEncrypted = false;

            List<ArchiveEntry> entries = null;
            if (engine != null && engine.Available)
            {
                try
                {
                    var lr = await engine.ListWithResultAsync(idx.ArchivePath, password, ct).ConfigureAwait(false);
                    if (!lr.Success)
                    {
                        if (SevenZipEngine.LooksLikePasswordRequired(lr))
                        {
                            passwordRejected = true;
                            idx.Warning = "7z 索引失败: " + lr.Message.Trim();
                        }
                        else
                        {
                            idx.Warning = "7z 索引失败，回退 SharpCompress: " + lr.Message.Trim();
                        }
                        FileLog.Warn(idx.Warning);
                    }
                    else
                    {
                        entries = SevenZipEngine.ParseSlt(lr.StdOut);
                        idx.Source = "7z";
                        headerEncrypted = HasEncryptedEntries(entries);
                        FileLog.Info("7z 索引完成: " + entries.Count + " 条 " + Path.GetFileName(archivePath));
                    }
                }
                catch (ArchivePasswordRequiredException pex)
                {
                    passwordRejected = true;
                    idx.Warning = "7z 索引失败，回退 SharpCompress: " + pex.Message;
                    FileLog.Warn(idx.Warning);
                }
                catch (Exception ex)
                {
                    idx.Warning = "7z 索引失败，回退 SharpCompress: " + ex.Message;
                    FileLog.Warn(idx.Warning);
                }
            }

            if (entries == null || entries.Count == 0)
            {
                try
                {
                    entries = await Task.Run(() => SharpCompressLister.List(idx.ArchivePath, password), ct).ConfigureAwait(false);
                    idx.Source = "SharpCompress";
                    if (entries.Count > 0)
                    {
                        headerEncrypted = HasEncryptedEntries(entries);
                        FileLog.Info("SharpCompress 索引完成: " + entries.Count + " 条");
                    }
                }
                catch (Exception ex)
                {
                    // 非归档文件（或需要密码/已损坏）不能让 UI 崩溃：返回空索引 + 警告
                    entries = new List<ArchiveEntry>();
                    idx.Source = "Empty";
                    idx.Warning = (string.IsNullOrEmpty(idx.Warning) ? string.Empty : idx.Warning + " | ") +
                                  "无法识别归档格式: " + ex.Message;
                    FileLog.Warn(idx.Warning);
                }
            }

            if (entries.Count == 0)
            {
                if (passwordRejected || ArchiveHeaderProbe.LooksEncryptedBySignature(idx.ArchivePath))
                {
                    idx.PasswordRequired = true;
                    idx.Warning = "归档已加密，需要密码才能读取索引";
                }
                else if (string.IsNullOrEmpty(idx.Warning))
                {
                    idx.Warning = ArchiveHeaderProbe.HasKnownSignature(idx.ArchivePath)
                        ? "归档内容为空或全部条目不可读（可能已损坏）"
                        : "不是可识别的压缩包格式";
                }
                if (idx.PasswordRequired) FileLog.Warn(idx.Warning + ": " + Path.GetFileName(archivePath));
            }
            else if (headerEncrypted && string.IsNullOrEmpty(password))
            {
                // 条目名可读但内容加密：允许挂载浏览目录结构，读文件时再提示输入密码
                idx.PasswordRequired = true;
                idx.Warning = "归档内容已加密，读取文件需要密码（目录结构可见）";
            }

            idx.Build(entries);
            return idx;
        }

        /// <summary>条目中是否存在加密项（zip 内容加密时条目名仍可列出）。</summary>
        private static bool HasEncryptedEntries(List<ArchiveEntry> entries)
        {
            if (entries == null) return false;
            foreach (var e in entries)
            {
                if (e != null && e.EncryptedFlag && !e.IsDirectory) return true;
            }
            return false;
        }

        private void Build(List<ArchiveEntry> entries)
        {
            var normalized = new List<ArchiveEntry>(entries.Count);
            foreach (var raw in entries)
            {
                if (raw == null) continue;
                string inside;
                try { inside = PathUtil.Normalize(raw.InsidePath); }
                catch (Exception ex)
                {
                    FileLog.Warn("跳过非法条目 " + raw.InsidePath + ": " + ex.Message);
                    continue;
                }
                if (string.IsNullOrEmpty(inside)) continue;

                raw.InsidePath = inside;
                raw.PathKey = PathUtil.Key(inside);
                if (raw.EncryptedFlag) Encrypted = true;
                normalized.Add(raw);
            }

            // 单文件流格式：gz/bz2/xz 内层无名，按文件主名合成
            if (Kind == ArchiveFormatKind.GZip || Kind == ArchiveFormatKind.BZip2 || Kind == ArchiveFormatKind.Xz)
            {
                string suggested = ArchiveFormats.SuggestInnerName(Kind, ArchivePath);
                if (normalized.Count == 1 && !string.IsNullOrEmpty(suggested))
                {
                    var only = normalized[0];
                    if (!only.IsDirectory)
                    {
                        only.InsidePath = PathUtil.Normalize(suggested);
                        only.PathKey = PathUtil.Key(only.InsidePath);
                    }
                }
            }

            foreach (var e in normalized)
            {
                if (e.IsDirectory)
                {
                    _dirs[e.PathKey] = e;
                }
                else
                {
                    if (_dirs.ContainsKey(e.PathKey)) continue; // 同名目录优先
                    _files[e.PathKey] = e;
                }
                EnsureParents(e);
            }

            // 单文件流合成名可能带子目录，需再补齐一次
            foreach (var k in _files.Keys) EnsureParents(_files[k]);

            BuildChildren();
        }

        private void EnsureParents(ArchiveEntry e)
        {
            string parent = PathUtil.Parent(e.PathKey);
            while (!string.IsNullOrEmpty(parent) && !_dirs.ContainsKey(parent))
            {
                _dirs[parent] = new ArchiveEntry
                {
                    InsidePath = parent,
                    PathKey = parent,
                    IsDirectory = true,
                    ModifiedUtc = e.ModifiedUtc,
                    Attributes = 0x10
                };
                parent = PathUtil.Parent(parent);
            }
        }

        private void BuildChildren()
        {
            _children.Clear();
            foreach (var k in _dirs.Keys) _children[k] = new List<string>();
            foreach (var k in _dirs.Keys)
            {
                string p = PathUtil.Parent(k);
                if (string.IsNullOrEmpty(p)) continue;
                List<string> list;
                if (_children.TryGetValue(p, out list)) list.Add(k);
            }
            foreach (var k in _files.Keys)
            {
                string p = PathUtil.Parent(k);
                List<string> list;
                if (string.IsNullOrEmpty(p))
                {
                    // 根级文件：挂到根目录（空 key）
                    if (!_children.TryGetValue(string.Empty, out list))
                    {
                        list = new List<string>();
                        _children[string.Empty] = list;
                    }
                    list.Add(k);
                    continue;
                }
                if (_children.TryGetValue(p, out list)) list.Add(k);
            }
            foreach (var list in _children.Values) list.Sort(StringComparer.OrdinalIgnoreCase);
        }

        public ArchiveEntry FindFile(string normalized)
        {
            ArchiveEntry e;
            return _files.TryGetValue(PathUtil.Key(normalized), out e) ? e : null;
        }

        public ArchiveEntry FindDirectory(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return ArchiveSnapshot.RootEntry;
            ArchiveEntry e;
            return _dirs.TryGetValue(PathUtil.Key(normalized), out e) ? e : null;
        }

        public bool Exists(string normalized)
        {
            string key = PathUtil.Key(normalized);
            return _files.ContainsKey(key) || key.Length == 0 || _dirs.ContainsKey(key);
        }

        public List<ArchiveEntry> ListChildren(string normalizedDir)
        {
            var result = new List<ArchiveEntry>();
            string key = PathUtil.Key(normalizedDir);
            List<string> kids;
            if (!_children.TryGetValue(key, out kids)) return result;
            foreach (var k in kids)
            {
                ArchiveEntry f;
                if (_files.TryGetValue(k, out f)) { result.Add(f); continue; }
                ArchiveEntry d;
                if (_dirs.TryGetValue(k, out d)) result.Add(d);
            }
            return result;
        }

        /// <summary>目录是否有内容（含隐式子目录）。</summary>
        public bool HasChildren(string normalizedDir)
        {
            List<string> kids;
            return _children.TryGetValue(PathUtil.Key(normalizedDir), out kids) && kids.Count > 0;
        }

        public bool IsEmpty
        {
            get { return _files.Count == 0 && _dirs.Count == 0; }
        }
    }

    /// <summary>
    /// SharpCompress 回退索引器：纯托管，覆盖 ZIP/RAR/7z/TAR/GZip 等。
    /// 7z 缺失或损坏时作为兜底，代价是时间元信息精度较低。
    /// </summary>
    internal static class SharpCompressLister
    {
        public static List<ArchiveEntry> List(string archivePath, string password)
        {
            var list = new List<ArchiveEntry>();
            using (var stream = File.OpenRead(archivePath))
            {
                // 7z 在 SharpCompress 中是 Seekable 归档，用 ArchiveFactory 才能枚举成员
                if (LooksLikeSevenZip(archivePath))
                {
                    using (var arc = global::SharpCompress.Archives.ArchiveFactory.OpenArchive(stream,
                        new global::SharpCompress.Readers.ReaderOptions { Password = password, LeaveStreamOpen = false }))
                    {
                        foreach (var e in arc.Entries)
                        {
                            string p = (e.Key ?? string.Empty).Replace('/', '\\');
                            if (string.IsNullOrEmpty(p)) continue;
                            list.Add(new ArchiveEntry
                            {
                                InsidePath = p.TrimEnd('\\'),
                                PathKey = PathUtil.Key(p),
                                IsDirectory = e.IsDirectory,
                                Size = e.Size,
                                PackedSize = e.CompressedSize,
                                ModifiedUtc = e.LastModifiedTime.HasValue
                                    ? DateTime.SpecifyKind(e.LastModifiedTime.Value, DateTimeKind.Local).ToUniversalTime()
                                    : DateTime.Now,
                                CreatedUtc = e.CreatedTime.HasValue
                                    ? DateTime.SpecifyKind(e.CreatedTime.Value, DateTimeKind.Local).ToUniversalTime()
                                    : DateTime.Now,
                                Attributes = e.IsDirectory ? 0x10u : 0x20u,
                                IsDirectoryFlag = e.IsDirectory,
                                EncryptedFlag = e.IsEncrypted
                            });
                        }
                    }
                    return list;
                }

                using (var reader = global::SharpCompress.Readers.ReaderFactory.OpenReader(stream,
                    new global::SharpCompress.Readers.ReaderOptions { Password = password, LeaveStreamOpen = false }))
                {
                    // GZip/BZip2/XZ 等单条流格式不会给出 Key，需自行命名
                    bool singleStream = ArchiveFormats.IsSingleStream(ArchiveFormats.Detect(archivePath));
                    string fallbackName = ArchiveFormats.SuggestInnerName(ArchiveFormats.Detect(archivePath), archivePath);
                    int index = 0;
                    while (reader.MoveToNextEntry())
                    {
                        var e = reader.Entry;
                        string p = (e.Key ?? string.Empty).Replace('/', '\\').TrimEnd('\\');
                        if (string.IsNullOrEmpty(p))
                        {
                            if (singleStream && !e.IsDirectory)
                                p = string.IsNullOrEmpty(fallbackName) ? "content.bin" : fallbackName;
                            else if (!e.IsDirectory)
                                p = "entry-" + (++index) + ".bin";
                            else
                                continue;
                        }
                        list.Add(new ArchiveEntry
                        {
                            InsidePath = p,
                            PathKey = PathUtil.Key(p),
                            IsDirectory = e.IsDirectory,
                            Size = e.Size,
                            PackedSize = e.CompressedSize,
                            ModifiedUtc = e.LastModifiedTime.HasValue
                                ? DateTime.SpecifyKind(e.LastModifiedTime.Value, DateTimeKind.Local).ToUniversalTime()
                                : DateTime.Now,
                            CreatedUtc = e.CreatedTime.HasValue
                                ? DateTime.SpecifyKind(e.CreatedTime.Value, DateTimeKind.Local).ToUniversalTime()
                                : DateTime.Now,
                            Attributes = e.IsDirectory ? 0x10u : 0x20u,
                            IsDirectoryFlag = e.IsDirectory,
                            EncryptedFlag = e.IsEncrypted
                        });
                    }
                }
            }
            return list;
        }

        private static bool LooksLikeSevenZip(string path)
        {
            return path.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
        }
    }
}
