using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Overlay;

namespace ArchiveMounter.Core.Mirror
{
    /// <summary>镜像仓库中的一个“档”（一次转换/另存的结果）。</summary>
    public class MirrorGeneration
    {
        /// <summary>档序号，1 最大（最新）。</summary>
        public int Slot { get; set; }
        /// <summary>视图文件绝对路径（.zip / .7z）。</summary>
        public string Path { get; set; }
        public string Format { get; set; }
        public long Size { get; set; }
        public DateTime Created { get; set; }
        /// <summary>生成该档时的源镜像大小+mtime 签名（源镜像变了就说明过期）。</summary>
        public string SourceSignature { get; set; }
        /// <summary>是否由“超大镜像只读视图”生成（体积节省，不代表真转换）。</summary>
        public bool ReadOnlyView { get; set; }
    }

    /// <summary>mirror.tsv 中的一行。</summary>
    public class MirrorManifest
    {
        public string SourcePath { get; set; }
        public string SourceSignature { get; set; }
        public string ViewPath { get; set; }
        public string Format { get; set; }
        public bool ReadOnlyView { get; set; }
        public DateTime Created { get; set; }

        internal static readonly string[] Header =
        {
            "source", "signature", "view", "format", "mode", "created"
        };

        internal string ToTsv()
        {
            return string.Join("\t", new[]
            {
                SourcePath ?? string.Empty,
                SourceSignature ?? string.Empty,
                ViewPath ?? string.Empty,
                Format ?? string.Empty,
                ReadOnlyView ? "view" : "writable",
                Created.ToString("o")
            });
        }

        internal static MirrorManifest FromTsv(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            var f = line.Split('\t');
            if (f.Length < 6) return null;
            DateTime t;
            if (!DateTime.TryParse(f[5], out t)) t = DateTime.MinValue;
            return new MirrorManifest
            {
                SourcePath = f[0],
                SourceSignature = f[1],
                ViewPath = f[2],
                Format = f[3],
                ReadOnlyView = string.Equals(f[4], "view", StringComparison.OrdinalIgnoreCase),
                Created = t
            };
        }
    }

    /// <summary>
    /// 镜像改造仓库：把“可读不可写”的镜像（ISO/UDF/IMG/DMG/VHD…）迁到一个
    /// <b>同名</b>的可读可写容器（zip/7z）上，实现「镜像不降级、但能原地改」。
    /// <para>磁盘布局（全部放在便携 data 目录内，绝不改动用户磁盘上的原镜像）：</para>
    /// <code>
    /// &lt;root&gt;\&lt;镜像名&gt;-&lt;老路径哈希&gt;\
    ///     mirror.tsv            当前生效视图（source / signature / view / mode）
    ///     v1.zip|v1.7z          档 1（最新）
    ///     v2.zip|v2.7z          档 2
    ///     v3.zip|v3.7z          档 3（最老）
    /// </code>
    /// <para>三条与需求一一对应的不变式：</para>
    /// <list type="bullet">
    /// <item><b>另存同名</b>：视图与镜像同名（install.iso → install.zip），不是 -已改动 之类的新名字；</item>
    /// <item><b>最多 3 档</b>：新档写入前先淘汰 v3，保证任何时刻磁盘上最多 3 份；</item>
    /// <item><b>归零</b>：session 关掉即调 <see cref="Retire"/>——没有任何待写改动的镜像，其全部档位被删除，仓库回到 0 档。</item>
    /// </list>
    /// <para>注意：不使用“把源文件改名为 .bak”的做法。镜像改名会让引导器、脚本、种子校验对不上，
    /// 且用户拿到的是一只坏掉的 ISO；仓库档位在语义上等价于 bak，还支持回滚与归零。</para>
    /// </summary>
    public class MirrorStore
    {
        public const int MaxGenerations = 3;
        private const string ManifestName = "mirror.tsv";

        private readonly string _root;
        private readonly object _gate = new object();

        public string Root => _root;
        public int KeepGenerations { get; set; } = MaxGenerations;
        /// <summary>超过该大小的镜像不再转可写包，只给只读视图。</summary>
        public long ConvertSizeLimit { get; set; } = 4L * 1024 * 1024 * 1024;
        /// <summary>视为“大文件”的下限（决定首挂是否预转）。</summary>
        public long LargeFileThreshold { get; set; } = 256L * 1024 * 1024;
        /// <summary>视图写成 zip 还是 7z；zip 可被 Windows 资源管理器直接打开。</summary>
        public string PreferredFormat { get; set; } = ".zip";

        public MirrorStore(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("root");
            _root = root;
            try { Directory.CreateDirectory(_root); } catch { }
        }

        // ------------------------------------------------------------ 路径

        public static string SafeName(string path)
        {
            return PathUtil.SafeFileName(Path.GetFileNameWithoutExtension(path ?? string.Empty), "image");
        }

        public string ContainerDir(string imagePath)
        {
            return Path.Combine(_root, SafeName(imagePath) + "-" + ArchiveFingerprint.PathHash(imagePath));
        }

        /// <summary>该镜像当前生效的视图文件（无则 null）。</summary>
        public string ViewPathFor(string imagePath)
        {
            var d = ContainerDir(imagePath);
            var m = ReadManifest(d);
            if (m == null || string.IsNullOrWhiteSpace(m.ViewPath)) return null;
            string full = Path.IsPathRooted(m.ViewPath) ? m.ViewPath : Path.Combine(d, m.ViewPath);
            return File.Exists(full) ? full : null;
        }

        public MirrorManifest ReadManifestFor(string imagePath)
        {
            return ReadManifest(ContainerDir(imagePath));
        }

        /// <summary>该镜像是否已有视图（不论是否过期）。</summary>
        public bool HasView(string imagePath)
        {
            return ViewPathFor(imagePath) != null;
        }

        /// <summary>档位列表（1..3，档 1 最新）。</summary>
        public List<MirrorGeneration> ListGenerations(string imagePath)
        {
            var list = new List<MirrorGeneration>();
            string d = ContainerDir(imagePath);
            if (!Directory.Exists(d)) return list;
            foreach (var f in Directory.GetFiles(d, "v*.*"))
            {
                string name = Path.GetFileNameWithoutExtension(f);
                int slot;
                if (name == null || name.Length < 2 || name[0] != 'v') continue;
                if (!int.TryParse(name.Substring(1), out slot)) continue;
                FileInfo fi;
                try { fi = new FileInfo(f); } catch { continue; }
                list.Add(new MirrorGeneration
                {
                    Slot = slot,
                    Path = f,
                    Format = Path.GetExtension(f),
                    Size = fi.Length,
                    Created = fi.LastWriteTime
                });
            }
            list.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            return list;
        }

        public int GenerationCount(string imagePath)
        {
            string d = ContainerDir(imagePath);
            if (!Directory.Exists(d)) return 0;
            int n = 0;
            foreach (var f in Directory.GetFiles(d, "v*.*"))
            {
                string name = Path.GetFileNameWithoutExtension(f);
                int slot;
                if (name != null && name.Length > 1 && name[0] == 'v' && int.TryParse(name.Substring(1), out slot)) n++;
            }
            return n;
        }

        /// <summary>档位数是否落在 KeepGenerations 之内（自检用）。</summary>
        public bool TrimKeepValid(string imagePath)
        {
            return GenerationCount(imagePath) <= Math.Max(1, KeepGenerations);
        }

        // ------------------------------------------------------------ 转换

        /// <summary>判定是否应做“预先转换”（大文件）。</summary>
        public bool ShouldPreConvert(string imagePath, long sizeBytes)
        {
            return sizeBytes >= LargeFileThreshold;
        }

        /// <summary>是否超出转换上限（超大镜像：只做只读视图，省磁盘）。</summary>
        public bool ExceedsConvertLimit(long sizeBytes)
        {
            return ConvertSizeLimit > 0 && sizeBytes > ConvertSizeLimit;
        }

        /// <summary>转换建议：返回 (需要转换, 目标格式)。</summary>
        public MirrorConvertPlan Plan(string imagePath)
        {
            long size = 0;
            try { size = new FileInfo(imagePath).Length; } catch { }
            var plan = new MirrorConvertPlan
            {
                SourcePath = imagePath,
                SourceSize = size,
                ExceedsLimit = ExceedsConvertLimit(size)
            };
            bool image = ArchiveImageSupport.IsImage(imagePath);
            plan.ImageLike = image;
            plan.WorthConverting = image && size >= LargeFileThreshold;
            plan.Format = PreferredFormat;
            string reason;
            if (!image)
            {
                plan.WorthConverting = false;
                reason = "不是镜像格式，无需转换";
            }
            else if (plan.ExceedsLimit)
            {
                plan.WorthConverting = false;
                reason = "镜像 " + PathUtil.FormatSize(size) + " 超过转换上限 " + PathUtil.FormatSize(ConvertSizeLimit) +
                         "，挂载时使用只读视图（不落第二份全量数据）";
            }
            else if (!plan.WorthConverting)
            {
                reason = "镜像 " + PathUtil.FormatSize(size) + " 未超过 " + PathUtil.FormatSize(LargeFileThreshold) +
                         "，首次改动时再按需另存";
            }
            else
            {
                reason = "镜像 " + PathUtil.FormatSize(size) + " 超过 " + PathUtil.FormatSize(LargeFileThreshold) +
                         "，挂载前预先转换为可读可写 " + (PreferredFormat == ".zip" ? "zip" : "7z");
            }
            plan.Reason = reason;
            return plan;
        }

        /// <summary>
        /// 生成新档（新档 1，旧档号 +1，超出 keep 的删除），并切换 mirror.tsv 指向新档。
        /// <para>mode=writable 时会真正把镜像内容展开后重新打包（产物可写）；
        /// mode=view 时只记录指向镜像本身的只读视图（几乎不占磁盘）。</para>
        /// </summary>
        public async Task<MirrorGeneration> ConvertAsync(
            string imagePath,
            SevenZipEngine engine,
            bool readOnlyView,
            CancellationToken ct = default,
            Action<string> progress = null)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) throw new ArgumentNullException("imagePath");
            if (!File.Exists(imagePath)) throw new FileNotFoundException("镜像不存在: " + imagePath);

            var info = new FileInfo(imagePath);
            string dir = ContainerDir(imagePath);
            lock (_gate) Directory.CreateDirectory(dir);

            string signature = ArchiveFingerprint.Signature(imagePath);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string format = "zip";
            string newName = "v1." + format;
            string newPath = Path.Combine(dir, newName);
            string tmp = Path.Combine(dir, "v1." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp");

            var sw = Stopwatch.StartNew();
            if (readOnlyView)
            {
                // 只读视图：镜像本身就是容器（7z 能列 ISO），不需要复制内容。
                File.WriteAllText(tmp, imagePath, new UTF8Encoding(false));
            }
            else
            {
                await BuildWritableViewAsync(imagePath, tmp, engine, ct, progress).ConfigureAwait(false);
            }
            if (ct.IsCancellationRequested) { try { File.Delete(tmp); } catch { } ct.ThrowIfCancellationRequested(); }

            lock (_gate)
            {
                // 先把临时文件挪进“非档位名”，否则 ShiftGenerations 的 "v*.*" 模式会把 v1.xxxxx.tmp 也当成档位搬走。
                string staged = Path.Combine(dir, "staging-" + Guid.NewGuid().ToString("N").Substring(0, 6) + "." + format);
                try
                {
                    File.Move(tmp, staged);

                    ShiftGenerations(dir);

                    // 旧档里可能有另一种格式的同号文件（v1.7z），一并清掉避免残留
                    foreach (var stale in Directory.GetFiles(dir, "v1.*"))
                    {
                        if (string.Equals(stale, newPath, StringComparison.OrdinalIgnoreCase)) continue;
                        try { File.Delete(stale); } catch { }
                    }

                    if (File.Exists(newPath)) File.Delete(newPath);
                    File.Move(staged, newPath);

                    var gen = new MirrorGeneration
                    {
                        Slot = 1,
                        Path = newPath,
                        Format = Path.GetExtension(newPath),
                        Size = new FileInfo(newPath).Length,
                        Created = DateTime.Now,
                        SourceSignature = signature,
                        ReadOnlyView = readOnlyView
                    };

                    WriteManifest(dir, new MirrorManifest
                    {
                        SourcePath = Path.GetFullPath(imagePath),
                        SourceSignature = signature,
                        ViewPath = Path.GetFileName(newPath),
                        Format = format,
                        ReadOnlyView = readOnlyView,
                        Created = DateTime.Now
                    });

                    Trim(dir);

                    FileLog.Info("镜像视图已生成: " + newName + " (" +
                                 (readOnlyView ? "只读视图" : "可写包") + ", " +
                                 PathUtil.FormatSize(gen.Size) + ", " + sw.ElapsedMilliseconds + "ms) <- " + imagePath);
                    return gen;
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    try
                    {
                        foreach (var s in Directory.GetFiles(dir, "staging-*.*"))
                            File.Delete(s);
                    }
                    catch { }
                }
            }
        }

        /// <summary>把镜像展开后重打包为可写容器（zip/7z）。</summary>
        private static async Task BuildWritableViewAsync(
            string imagePath, string outPath, SevenZipEngine engine, CancellationToken ct, Action<string> progress)
        {
            string fmt = Path.GetExtension(outPath).Trim('.').ToLowerInvariant();
            string contentDir = Path.Combine(Path.GetTempPath(), "am-mirror-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(contentDir);
            try
            {
                if (progress != null) progress("正在展开镜像…");
                if (engine != null && engine.Available)
                {
                    await engine.ExtractAllAsync(imagePath, contentDir, null, ct).ConfigureAwait(false);
                }
                else
                {
                    ExtractAllWithSharpCompress(imagePath, contentDir);
                }
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();

                if (progress != null) progress("正在打包可写容器…");
                if (fmt == "7z")
                {
                    string args = "a -y -bd -t7z " + SevenZipEngine.Q(outPath) + " " +
                                  SevenZipEngine.Q(Path.Combine(contentDir, "*"));
                    var r = await engine.RunAsync(args, ct).ConfigureAwait(false);
                    if (!r.Success || !File.Exists(outPath)) throw new IOException("打包 7z 失败: " + r.Message);
                }
                else
                {
                    ZipFile.CreateFromDirectory(contentDir, outPath, CompressionLevel.Optimal, false);
                }
            }
            finally
            {
                try { Directory.Delete(contentDir, true); } catch { }
            }
        }

        private static void ExtractAllWithSharpCompress(string archivePath, string outDir)
        {
            using (var fs = File.OpenRead(archivePath))
            using (var reader = global::SharpCompress.Readers.ReaderFactory.OpenReader(fs,
                new global::SharpCompress.Readers.ReaderOptions { LeaveStreamOpen = false }))
            {
                while (reader.MoveToNextEntry())
                {
                    var e = reader.Entry;
                    string rel = PathUtil.Normalize(e.Key ?? string.Empty);
                    if (string.IsNullOrEmpty(rel)) continue;
                    string dst = PathUtil.ToLocal(outDir, rel, !e.IsDirectory);
                    if (e.IsDirectory) { Directory.CreateDirectory(dst); continue; }
                    using (var o = File.Create(dst)) reader.WriteEntryTo(o);
                }
            }
        }

        // ------------------------------------------------------------ 档位与归零

        /// <summary>档号后移：v2→v3、v1→v2，之后再写新 v1。超出 keep 的在 Trim 里删。</summary>
        private static void ShiftGenerations(string dir)
        {
            // 从大号往小号移，避免覆盖；先删掉最老的越界档
            foreach (var f in Directory.GetFiles(dir, "v*.*").OrderByDescending(ParseSlot))
            {
                int slot = ParseSlot(f);
                if (slot <= 0) continue;
                string target = Path.Combine(dir, "v" + (slot + 1) + Path.GetExtension(f));
                if (File.Exists(target)) continue;
                try { File.Move(f, target); } catch (Exception ex) { FileLog.Warn("轮转档位失败 " + f + ": " + ex.Message); }
            }
        }

        private static int ParseSlot(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            int slot;
            if (name == null || name.Length < 2 || name[0] != 'v') return 0;
            return int.TryParse(name.Substring(1), out slot) ? slot : 0;
        }

        /// <summary>按 keep 裁剪旧档（keep 默认 3）。</summary>
        public void Trim(string dir)
        {
            int keep = Math.Max(1, KeepGenerations);
            foreach (var f in Directory.GetFiles(dir, "v*.*").OrderByDescending(ParseSlot))
            {
                if (ParseSlot(f) <= keep) continue;
                try { File.Delete(f); FileLog.Debug("镜像仓库淘汰旧档 " + Path.GetFileName(f)); }
                catch (Exception ex) { FileLog.Warn("删除旧档失败 " + f + ": " + ex.Message); }
            }
        }

        /// <summary>
        /// 归零：没有任何待写改动的镜像，其档位全部删除（文档不留镜像副本）。
        /// </summary>
        /// <returns>被删除的档数。</returns>
        public int Retire(string imagePath)
        {
            string dir;
            try { dir = ContainerDir(imagePath); } catch { return 0; }
            if (!Directory.Exists(dir)) return 0;
            int n = 0;
            lock (_gate)
            {
                foreach (var f in Directory.GetFiles(dir, "v*.*"))
                {
                    try { File.Delete(f); n++; } catch (Exception ex) { FileLog.Warn("归零删除失败 " + f + ": " + ex.Message); }
                }
                try { File.Delete(Path.Combine(dir, ManifestName)); } catch { }
                try { Directory.Delete(dir, false); } catch { }
            }
            if (n > 0) FileLog.Info("镜像仓库归零: " + Path.GetFileName(imagePath) + " 删除 " + n + " 档");
            return n;
        }

        /// <summary>仓库占用总字节。</summary>
        public long TotalBytes()
        {
            long total = 0;
            if (!Directory.Exists(_root)) return 0;
            try
            {
                foreach (var f in Directory.GetFiles(_root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (string.Equals(Path.GetFileName(f), ManifestName, StringComparison.OrdinalIgnoreCase)) continue;
                        total += new FileInfo(f).Length;
                    }
                    catch { }
                }
            }
            catch { }
            return total;
        }

        /// <summary>枚举仓库内所有条目（镜像名 / 视图 / 档数 / 是否只读视图）。</summary>
        public List<MirrorContainer> Enumerate()
        {
            var list = new List<MirrorContainer>();
            if (!Directory.Exists(_root)) return list;
            foreach (var dir in Directory.GetDirectories(_root))
            {
                var m = ReadManifest(dir);
                var gens = new List<MirrorGeneration>();
                long bytes = 0;
                foreach (var f in Directory.GetFiles(dir, "v*.*"))
                {
                    long len = 0;
                    try { len = new FileInfo(f).Length; } catch { }
                    bytes += len;
                    gens.Add(new MirrorGeneration
                    {
                        Slot = ParseSlot(f),
                        Path = f,
                        Format = Path.GetExtension(f),
                        Size = len,
                        Created = File.GetLastWriteTime(f)
                    });
                }
                gens.Sort((a, b) => a.Slot.CompareTo(b.Slot));
                list.Add(new MirrorContainer
                {
                    Key = Path.GetFileName(dir),
                    Directory = dir,
                    SourcePath = m == null ? string.Empty : m.SourcePath,
                    ViewPath = m == null ? string.Empty : (Path.IsPathRooted(m.ViewPath) ? m.ViewPath : Path.Combine(dir, m.ViewPath)),
                    ReadOnlyView = m != null && m.ReadOnlyView,
                    Created = m == null ? DateTime.MinValue : m.Created,
                    Generations = gens,
                    TotalBytes = bytes
                });
            }
            list.Sort((a, b) => b.Created.CompareTo(a.Created));
            return list;
        }

        // ------------------------------------------------------------ mirror.tsv

        private static string ManifestPath(string dir) { return Path.Combine(dir, ManifestName); }

        private MirrorManifest ReadManifest(string dir)
        {
            try
            {
                string p = ManifestPath(dir);
                if (!File.Exists(p)) return null;
                foreach (var line in File.ReadAllLines(p, new UTF8Encoding(false)))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (line.StartsWith("source\t", StringComparison.OrdinalIgnoreCase)) continue;
                    var m = MirrorManifest.FromTsv(line);
                    if (m != null) return m;
                }
            }
            catch (Exception ex) { FileLog.Warn("读取 mirror.tsv 失败: " + ex.Message); }
            return null;
        }

        private static void WriteManifest(string dir, MirrorManifest m)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string p = ManifestPath(dir);
                string tmp = p + ".tmp";
                var sb = new StringBuilder();
                sb.AppendLine(string.Join("\t", MirrorManifest.Header));
                sb.AppendLine(m.ToTsv());
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(p)) File.Replace(tmp, p, null);
                else File.Move(tmp, p);
            }
            catch (Exception ex) { FileLog.Warn("写 mirror.tsv 失败: " + ex.Message); }
        }

        /// <summary>源镜像改动后视图过期判定（大小+mtime 变化）。</summary>
        public bool IsStale(string imagePath)
        {
            var m = ReadManifestFor(imagePath);
            if (m == null) return false;
            string now;
            try { now = ArchiveFingerprint.Signature(imagePath); } catch { return false; }
            return !string.Equals(now, m.SourceSignature, StringComparison.Ordinal);
        }
    }

    public class MirrorConvertPlan
    {
        public string SourcePath { get; set; }
        public long SourceSize { get; set; }
        public bool ImageLike { get; set; }
        public bool WorthConverting { get; set; }
        public bool ExceedsLimit { get; set; }
        public string Format { get; set; }
        public string Reason { get; set; }
    }

    public class MirrorContainer
    {
        public string Key { get; set; }
        public string Directory { get; set; }
        public string SourcePath { get; set; }
        public string ViewPath { get; set; }
        public bool ReadOnlyView { get; set; }
        public DateTime Created { get; set; }
        public long TotalBytes { get; set; }
        public List<MirrorGeneration> Generations { get; set; }

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(SourcePath)) return Path.GetFileName(SourcePath);
                return Key ?? string.Empty;
            }
        }
    }

    /// <summary>镜像格式判定（供 MirrorStore 与 UI 共用，纯扩展名判定）。</summary>
    public static class ArchiveImageSupport
    {
        private static readonly string[] ImageExtensions =
        {
            ".iso", ".img", ".udf", ".dmg", ".vhd", ".vhdx", ".vdi", ".vmdk", ".qcow", ".qcow2",
            ".nrg", ".mdf", ".mdx", ".b5i", ".b6i", ".isz", ".daa", ".uif", ".cdi", ".ccd",
            ".dmgpart", ".toast", ".sparseimage", ".sparsebundle"
        };

        public static bool IsImage(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return Array.IndexOf(ImageExtensions, ext) >= 0;
        }
    }

}
