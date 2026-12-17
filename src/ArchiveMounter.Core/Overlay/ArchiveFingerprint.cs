using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ArchiveMounter.Core.Overlay
{
    /// <summary>
    /// 归档指纹：路径 + 大小 + 最后写入时间。任一变化即视为“原包已被外部替换”，
    /// 用于 spool 缓存失效与改动区归属判定（避免把 A 包的改动套到 B 包上）。
    /// </summary>
    public static class ArchiveFingerprint
    {
        /// <summary>
        /// 路径稳定短哈希（只含规范化路径，不含大小/mtime）。
        /// <para>用于会话目录命名：回写会改变原包大小与 mtime，若目录名含指纹，
        /// 回写后新会话就会落到新目录、看不见历史改动。指纹必须单独存进会话元数据。</para>
        /// </summary>
        public static string PathHash(string archivePath)
        {
            try
            {
                string full = System.IO.Path.GetFullPath(archivePath ?? string.Empty).ToLowerInvariant();
                using (var md5 = MD5.Create())
                {
                    var hash = md5.ComputeHash(Encoding.UTF8.GetBytes("path|" + full));
                    var sb = new StringBuilder(10);
                    for (int i = 0; i < 5; i++) sb.Append(hash[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch
            {
                return "0000000000";
            }
        }

        /// <summary>稳定短哈希（路径 + 大小 + mtime），仅用于「原包是否被外部改动」判定，不可用于目录命名。</summary>
        public static string ShortHash(string archivePath)
        {
            string sig = Signature(archivePath);
            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(sig));
                var sb = new StringBuilder(10);
                for (int i = 0; i < 5; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>指纹串（含大小与 mtime 秒），用于比对原包是否变化。</summary>
        public static string Signature(string archivePath)
        {
            try
            {
                var fi = new FileInfo(archivePath);
                if (!fi.Exists) return "missing|" + (archivePath ?? string.Empty);
                long ticks = fi.LastWriteTimeUtc.Ticks / TimeSpan.TicksPerSecond;
                return (archivePath ?? string.Empty).ToLowerInvariant() + "|" + fi.Length + "|" + ticks;
            }
            catch
            {
                return "error|" + (archivePath ?? string.Empty);
            }
        }

        /// <summary>与上次记录的指纹是否一致。</summary>
        public static bool Matches(string archivePath, string previousSignature)
        {
            return string.Equals(Signature(archivePath), previousSignature, StringComparison.OrdinalIgnoreCase);
        }
    }
}
