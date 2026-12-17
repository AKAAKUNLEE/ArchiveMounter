using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ArchiveMounter.App.Services
{
    /// <summary>
    /// 盘符可用性判定：排除已占用盘符、以及 Dokan/Windows 会用到的保留盘符。
    /// <para>不变式：任何会写入注册表 RUN 值、或可能被系统当作特殊卷的盘符都不允许被选中，
    /// 否则挂载后可能出现“盘符跳动/打开失败”。</para>
    /// </summary>
    public static class DriveLetters
    {
        /// <summary>用户可选的盘符范围（D..Z，C 留给系统盘）。</summary>
        public static IEnumerable<char> Candidates()
        {
            for (char c = 'D'; c <= 'Z'; c++) yield return c;
        }

        /// <summary>当前系统已占用的盘符（含未就绪卷）。</summary>
        public static HashSet<char> Used()
        {
            var set = new HashSet<char>();
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (string.IsNullOrEmpty(d.Name)) continue;
                    set.Add(char.ToUpperInvariant(d.Name[0]));
                }
            }
            catch { }
            try
            {
                foreach (var c in Directory.GetLogicalDrives())
                {
                    if (!string.IsNullOrEmpty(c)) set.Add(char.ToUpperInvariant(c[0]));
                }
            }
            catch { }
            return set;
        }

        /// <summary>可用盘符列表（排除占用与保留）。</summary>
        public static List<char> Free(IEnumerable<char> reserved = null)
        {
            var used = Used();
            var res = new HashSet<char>(reserved ?? Enumerable.Empty<char>());
            return Candidates().Where(c => !used.Contains(c) && !res.Contains(c)).ToList();
        }

        public static bool IsFree(char c, IEnumerable<char> reserved = null)
        {
            c = char.ToUpperInvariant(c);
            if (c < 'D' || c > 'Z') return false;
            if (reserved != null && reserved.Select(char.ToUpperInvariant).Contains(c)) return false;
            return !Used().Contains(c);
        }

        /// <summary>把任意写法（"z"、"Z:"、"z:\\"）规范成单个大写字母，失败返回 '\0'。</summary>
        public static char Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return '\0';
            string s = text.Trim().Trim('"').TrimEnd('\\').TrimEnd(':').Trim();
            if (s.Length != 1) return '\0';
            char c = char.ToUpperInvariant(s[0]);
            return c >= 'A' && c <= 'Z' ? c : '\0';
        }

        /// <summary>给设置页用的一行描述。</summary>
        public static string Describe(char c)
        {
            if (c == '\0') return "自动挑选（推荐）";
            string text = c + ":";
            return IsFree(c) ? text + "（空闲）" : text + "（已占用）";
        }
    }
}
