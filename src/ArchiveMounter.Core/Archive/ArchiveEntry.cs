using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ArchiveMounter.Core.Archive
{
    public class ArchiveEntry
    {
        public string InsidePath { get; set; }
        public string PathKey { get; set; }
        public bool IsDirectory { get; set; }
        public long Size { get; set; }
        public long PackedSize { get; set; }

        /// <summary>修改时间（统一 UTC 语义，便于与 Dokan 对齐）。</summary>
        public DateTime ModifiedUtc { get; set; }
        public DateTime CreatedUtc { get; set; }

        public uint Attributes { get; set; } = 0x20;
        public string Crc { get; set; }
        public string AttributesRaw { get; set; }
        public bool IsDirectoryFlag { get; set; }
        public bool EncryptedFlag { get; set; }

        /// <summary>本地时区的修改时间（界面展示用）。</summary>
        public DateTime ModifiedLocal
        {
            get
            {
                if (ModifiedUtc == default(DateTime)) return new DateTime(1980, 1, 1);
                if (ModifiedUtc.Kind == DateTimeKind.Utc) return ModifiedUtc.ToLocalTime();
                return DateTime.SpecifyKind(ModifiedUtc, DateTimeKind.Local);
            }
        }

        public override string ToString()
        {
            return PathKey + (IsDirectory ? " (dir)" : " (" + Size + ")");
        }
    }

    public enum ArchiveFormatKind
    {
        Zip,
        SevenZip,
        Rar,
        Tar,
        GZip,
        BZip2,
        Xz,
        Iso,
        Other
    }

    /// <summary>
    /// 归档头部特征探测：用于在索引全空时区分“加密”“非归档”“损坏”，给出准确提示。
    /// 只读前 8 字节 + 尾部少量字节，不依赖 7z 甚至 SharpCompress。
    /// </summary>
    public static class ArchiveHeaderProbe
    {
        private static readonly byte[] SevenZipSignature = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };

        /// <summary>ZIP 本地文件头/中央目录中是否带加密标志位（bit0）。</summary>
        public static bool LooksEncrypted(string archivePath)
        {
            try
            {
                if (!File.Exists(archivePath)) return false;
                var kind = ArchiveFormats.Detect(archivePath);
                if (kind == ArchiveFormatKind.SevenZip) return SevenZipHeaderEncrypted(archivePath);
                if (kind == ArchiveFormatKind.Zip) return ZipHeaderEncrypted(archivePath);
                if (kind == ArchiveFormatKind.Rar) return RarHeaderEncrypted(archivePath);
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 按签名（而非扩展名）探测是否加密：用于 zip 头加密（7z 常常连条目都列不出）
        /// 与扩展名被改名的场景。
        /// </summary>
        public static bool LooksEncryptedBySignature(string archivePath)
        {
            try
            {
                if (!File.Exists(archivePath)) return false;
                using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 8) return false;
                    var b = new byte[8];
                    int n = fs.Read(b, 0, 8);
                    if (n < 8) return false;
                    fs.Position = 0;
                    if (b[0] == 0x50 && b[1] == 0x4B) return ZipHeaderEncrypted(archivePath);
                    if (b[0] == 0x37 && b[1] == 0x7A && b[2] == 0xBC && b[3] == 0xAF) return SevenZipHeaderEncrypted(archivePath);
                }
            }
            catch { }
            return false;
        }

        private static bool SevenZipHeaderEncrypted(string path)
        {
            // 7z 签名头 32 字节：NextHeaderOffset(8) NextHeaderSize(8) NextHeaderCRC(4)
            // 加密包头（kEncodedHeader）无法在不提供密码的情况下解出；这里只做启发式：
            // 有 7z 签名但 7z 列表失败 → 极可能是加密包头。
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < 32) return false;
                var head = new byte[6];
                if (fs.Read(head, 0, 6) != 6) return false;
                for (int i = 0; i < 6; i++) if (head[i] != SevenZipSignature[i]) return false;
                return true;
            }
        }

        private static bool ZipHeaderEncrypted(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var buf = new byte[30];
                long pos = 0;
                int scanned = 0;
                while (pos + 30 <= fs.Length && scanned < 256)
                {
                    fs.Position = pos;
                    if (fs.Read(buf, 0, 30) != 30) return false;
                    // 本地文件头签名 0x04034b50
                    if (buf[0] == 0x50 && buf[1] == 0x4B && buf[2] == 0x03 && buf[3] == 0x04)
                    {
                        // 通用标志位 bit0 = 加密
                        ushort flags = (ushort)(buf[6] | (buf[7] << 8));
                        if ((flags & 0x0001) != 0) return true;
                        uint compSize = BitConverter.ToUInt32(buf, 18);
                        ushort nameLen = (ushort)(buf[26] | (buf[27] << 8));
                        ushort extraLen = (ushort)(buf[28] | (buf[29] << 8));
                        if (compSize == 0) return false; // 流式写出的 zip 无尺寸，无法继续遍历
                        long next = pos + 30 + nameLen + extraLen + compSize;
                        if (next <= pos) return false;
                        pos = next;
                        scanned++;
                        continue;
                    }
                    // 中央目录 0x02014b50：走它更快，且顺着条目串能覆盖全部条目
                    if (buf[0] == 0x50 && buf[1] == 0x4B && buf[2] == 0x01 && buf[3] == 0x02)
                        return ScanCentralDirectory(fs);
                    pos++;
                }
            }
            return false;
        }

        /// <summary>
        /// 顺着中央目录条目串扫描：README/许可等未加密条目常排在前面，
        /// 只看第一个本地头会漏掉后面的加密条目，因此必须遍历全部中央目录条目。
        /// </summary>
        private static bool ScanCentralDirectory(FileStream fs)
        {
            var h = new byte[46];
            long pos = fs.Position;
            for (int i = 0; i < 4096; i++)
            {
                if (pos + 46 > fs.Length) return false;
                fs.Position = pos;
                if (fs.Read(h, 0, 46) != 46) return false;
                // 中央目录文件头签名 0x02014b50
                if (!(h[0] == 0x50 && h[1] == 0x4B && h[2] == 0x01 && h[3] == 0x02)) return false;
                ushort flags = (ushort)(h[8] | (h[9] << 8));
                if ((flags & 0x0001) != 0) return true;
                ushort nameLen = (ushort)(h[28] | (h[29] << 8));
                ushort extraLen = (ushort)(h[30] | (h[31] << 8));
                ushort commentLen = (ushort)(h[32] | (h[33] << 8));
                long next = pos + 46 + nameLen + extraLen + commentLen;
                if (next <= pos) return false;
                pos = next;
            }
            return false;
        }

        private static bool RarHeaderEncrypted(string path)
        {
            // RAR4 签名 Rar!\x1A\x07\x00 / RAR5 Rar!\x1A\x07\x01\x00
            // RAR5 头加密标志在加密头区块的 type=4；这里仅做粗判：有签名且文件非空 → 交由 7z 判断
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < 8) return false;
                var b = new byte[8];
                if (fs.Read(b, 0, 8) != 8) return false;
                return b[0] == 0x52 && b[1] == 0x61 && b[2] == 0x72 && b[3] == 0x21;
            }
        }

        /// <summary>是否为已知归档签名（用于“非归档文件”提示）。</summary>
        public static bool HasKnownSignature(string archivePath)
        {
            try
            {
                using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 4) return false;
                    var b = new byte[8];
                    int n = fs.Read(b, 0, 8);
                    if (n < 2) return false;
                    if (b[0] == 0x50 && b[1] == 0x4B) return true;                        // zip/jar/apk
                    if (b[0] == 0x37 && b[1] == 0x7A && b[2] == 0xBC && b[3] == 0xAF) return true; // 7z
                    if (b[0] == 0x52 && b[1] == 0x61 && b[2] == 0x72 && b[3] == 0x21) return true; // rar
                    if (b[0] == 0x1F && b[1] == 0x8B) return true;                        // gzip
                    if (b[0] == 0x42 && b[1] == 0x5A && b[2] == 0x68) return true;        // bzip2
                    if (b[0] == 0xFD && b[1] == 0x37 && b[2] == 0x7A && b[3] == 0x58) return true; // xz
                    if (n >= 6 && b[2] == 0x2D && b[3] == 0x6C && b[4] == 0x68) return true;       // lzh
                    if (n >= 8 && Encoding.ASCII.GetString(b, 0, 5) == "MSCF\x00") return true;    // cab
                }
            }
            catch { }
            return false;
        }
    }

    public static class ArchiveFormats
    {
        private static readonly string[] StreamExtensions = { ".gz", ".gzip", ".bz2", ".bzip2", ".xz", ".lzma" };

        /// <summary>按扩展名识别容器类型（多重扩展名优先长后缀）。</summary>
        public static ArchiveFormatKind Detect(string path)
        {
            string name = (path ?? string.Empty).ToLowerInvariant();
            if (name.EndsWith(".tar.gz", StringComparison.Ordinal) ||
                name.EndsWith(".tar.bz2", StringComparison.Ordinal) ||
                name.EndsWith(".tar.xz", StringComparison.Ordinal) ||
                name.EndsWith(".tar.zst", StringComparison.Ordinal) ||
                name.EndsWith(".tgz", StringComparison.Ordinal) ||
                name.EndsWith(".tbz2", StringComparison.Ordinal) ||
                name.EndsWith(".tbz", StringComparison.Ordinal) ||
                name.EndsWith(".txz", StringComparison.Ordinal)) return ArchiveFormatKind.Tar;

            if (name.EndsWith(".zip", StringComparison.Ordinal) ||
                name.EndsWith(".zipx", StringComparison.Ordinal) ||
                name.EndsWith(".jar", StringComparison.Ordinal) ||
                name.EndsWith(".apk", StringComparison.Ordinal) ||
                name.EndsWith(".nupkg", StringComparison.Ordinal) ||
                name.EndsWith(".docx", StringComparison.Ordinal) ||
                name.EndsWith(".xlsx", StringComparison.Ordinal) ||
                name.EndsWith(".pptx", StringComparison.Ordinal) ||
                name.EndsWith(".cbz", StringComparison.Ordinal) ||
                name.EndsWith(".epub", StringComparison.Ordinal)) return ArchiveFormatKind.Zip;

            if (name.EndsWith(".7z", StringComparison.Ordinal)) return ArchiveFormatKind.SevenZip;
            if (name.EndsWith(".rar", StringComparison.Ordinal) ||
                name.EndsWith(".r00", StringComparison.Ordinal) ||
                name.EndsWith(".cbr", StringComparison.Ordinal)) return ArchiveFormatKind.Rar;
            if (name.EndsWith(".tar", StringComparison.Ordinal)) return ArchiveFormatKind.Tar;
            if (name.EndsWith(".gz", StringComparison.Ordinal) || name.EndsWith(".gzip", StringComparison.Ordinal)) return ArchiveFormatKind.GZip;
            if (name.EndsWith(".bz2", StringComparison.Ordinal) || name.EndsWith(".bzip2", StringComparison.Ordinal)) return ArchiveFormatKind.BZip2;
            if (name.EndsWith(".xz", StringComparison.Ordinal) || name.EndsWith(".lzma", StringComparison.Ordinal)) return ArchiveFormatKind.Xz;
            if (name.EndsWith(".iso", StringComparison.Ordinal) || name.EndsWith(".img", StringComparison.Ordinal)) return ArchiveFormatKind.Iso;
            return ArchiveFormatKind.Other;
        }

        /// <summary>文件对话框过滤器（含 Office/电子书等 zip 家族容器）。</summary>
        public const string OpenDialogFilter =
            "压缩包 (*.zip;*.7z;*.rar;*.tar;*.tar.gz;*.tgz;*.gz;*.bz2;*.xz;*.iso)|" +
            "*.zip;*.7z;*.rar;*.tar;*.tar.gz;*.tgz;*.tar.bz2;*.tar.xz;*.gz;*.bz2;*.xz;*.iso;*.cbz;*.cbr;*.epub;*.jar;*.apk;*.zipx|" +
            "所有文件 (*.*)|*.*";

        /// <summary>是否为本工具支持的容器类型（扩展名判定，不读文件头）。</summary>
        public static bool IsSupported(string path)
        {
            var k = Detect(path);
            return k != ArchiveFormatKind.Other;
        }

        public static string Badge(ArchiveFormatKind k)
        {
            switch (k)
            {
                case ArchiveFormatKind.Zip: return "ZIP";
                case ArchiveFormatKind.SevenZip: return "7Z";
                case ArchiveFormatKind.Rar: return "RAR";
                case ArchiveFormatKind.Tar: return "TAR";
                case ArchiveFormatKind.GZip: return "GZ";
                case ArchiveFormatKind.BZip2: return "BZ2";
                case ArchiveFormatKind.Xz: return "XZ";
                case ArchiveFormatKind.Iso: return "ISO";
                default: return "ARC";
            }
        }

        /// <summary>7-Zip 可增量回写的容器格式（RAR/ISO 等不可原地修改）。</summary>
        public static bool CanUpdateInPlace(ArchiveFormatKind k)
        {
            return k == ArchiveFormatKind.Zip || k == ArchiveFormatKind.SevenZip || k == ArchiveFormatKind.Tar;
        }

        public static bool IsSolidFormat(ArchiveFormatKind k)
        {
            // 7z 默认固实；只影响“全量展开策略”的选择
            return k == ArchiveFormatKind.SevenZip || k == ArchiveFormatKind.Rar;
        }

        public static string Describe(ArchiveFormatKind k)
        {
            switch (k)
            {
                case ArchiveFormatKind.Zip: return "ZIP · 支持增量回写";
                case ArchiveFormatKind.SevenZip: return "7z · 支持增量回写";
                case ArchiveFormatKind.Rar: return "RAR · 只读容器（可导出新包）";
                case ArchiveFormatKind.Tar: return "TAR · 支持追加写入";
                case ArchiveFormatKind.Iso: return "ISO · 只读容器";
                default: return Badge(k) + " · 只读容器";
            }
        }

        /// <summary>单文件流格式（gz/bz2/xz）解出一层后通常是单个无名流。</summary>
        public static bool IsSingleStream(ArchiveFormatKind k)
        {
            return k == ArchiveFormatKind.GZip || k == ArchiveFormatKind.BZip2 || k == ArchiveFormatKind.Xz;
        }

        /// <summary>
        /// 单文件流归档的内层建议名：去掉压缩扩展名，例如 app.log.gz → app.log。
        /// 返回 null 表示不是单流格式。
        /// </summary>
        public static string SuggestInnerName(ArchiveFormatKind k, string archivePath)
        {
            if (!IsSingleStream(k)) return null;
            string fileName = Path.GetFileName(archivePath ?? string.Empty);
            if (string.IsNullOrEmpty(fileName)) return "content.bin";
            foreach (var ext in StreamExtensions)
            {
                if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    string baseName = fileName.Substring(0, fileName.Length - ext.Length);
                    return string.IsNullOrEmpty(baseName) ? "content.bin" : baseName;
                }
            }
            return fileName + ".out";
        }
    }
}
