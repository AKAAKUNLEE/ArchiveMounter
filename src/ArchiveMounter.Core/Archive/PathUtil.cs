using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ArchiveMounter.Core.Archive
{
    /// <summary>
    /// 归档内路径规范化：统一为 '\' 分隔、无首尾分隔符、大小写不敏感键。
    /// 同时提供越界防护（不允许 '..' 逃逸）。
    /// </summary>
    public static class PathUtil
    {
        public static string Normalize(string p)
        {
            if (string.IsNullOrEmpty(p)) return string.Empty;
            string s = p.Replace('/', '\\').Trim();
            while (s.StartsWith("\\", StringComparison.Ordinal)) s = s.Substring(1);
            while (s.EndsWith("\\", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1);
            if (s.Length == 0) return string.Empty;

            var parts = s.Split('\\');
            var sb = new StringBuilder();
            foreach (var raw in parts)
            {
                var part = raw.Trim();
                if (part.Length == 0 || part == ".") continue;
                if (part == "..") throw new InvalidDataException("路径非法（包含上级引用）: " + p);
                if (sb.Length > 0) sb.Append('\\');
                sb.Append(part);
            }
            return sb.ToString();
        }

        /// <summary>大小写不敏感的查表键。</summary>
        public static string Key(string p)
        {
            if (string.IsNullOrEmpty(p)) return string.Empty;
            string n = p.Replace('/', '\\').Trim('\\');
            return n.ToLowerInvariant();
        }

        public static string Parent(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return string.Empty;
            int i = normalized.LastIndexOf('\\');
            return i < 0 ? string.Empty : normalized.Substring(0, i);
        }

        public static string Leaf(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return string.Empty;
            int i = normalized.LastIndexOf('\\');
            return i < 0 ? normalized : normalized.Substring(i + 1);
        }

        public static bool IsUnder(string child, string parent)
        {
            if (string.IsNullOrEmpty(parent)) return !string.IsNullOrEmpty(child);
            if (string.IsNullOrEmpty(child)) return false;
            return child.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>把归档内相对路径映射到本地根目录下的物理路径，并校验不越界。</summary>
        public static string ToLocal(string root, string normalized, bool createParent = false)
        {
            string full = Path.GetFullPath(Path.Combine(root, normalized ?? string.Empty));
            string rootFull = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(full.TrimEnd('\\'), rootFull.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("路径越界: " + normalized);
            }
            if (createParent)
            {
                string dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            return full;
        }

        public static string SafeFileName(string name, string fallback = "archive")
        {
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            var sb = new StringBuilder();
            char[] bad = Path.GetInvalidFileNameChars();
            foreach (var c in name)
            {
                sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            }
            string s = sb.ToString().Trim().TrimEnd('.');
            if (s.Length == 0) return fallback;
            if (s.Length > 80) s = s.Substring(0, 80);
            return s;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 0) return "-";
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0 ? ((long)v) + " B" : v.ToString(v >= 100 ? "0" : "0.0") + " " + units[u];
        }

        public static IEnumerable<string> Ancestors(string normalized)
        {
            string cur = normalized;
            while (!string.IsNullOrEmpty(cur))
            {
                yield return cur;
                cur = Parent(cur);
            }
        }
    }
}
