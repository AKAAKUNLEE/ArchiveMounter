using System;
using System.IO;

namespace ArchiveMounter.App.Services
{
    /// <summary>
    /// 命令行解析：`ArchiveMounter.exe [--mount] [--tray] [--readonly] &lt;归档路径&gt;`
    /// <para>兼容资源管理器“打开方式”直接把路径塞进来的形式（可能带引号、可能是相对路径）。</para>
    /// </summary>
    public sealed class CommandLine
    {
        /// <summary>第一个存在的归档文件路径；没有则 null。</summary>
        public string ArchivePath { get; private set; }

        /// <summary>启动后直接挂载（--mount），否则只加入归档库。</summary>
        public bool MountImmediately { get; private set; }

        /// <summary>启动后驻留托盘（--tray，用于开机自启）。</summary>
        public bool StartInTray { get; private set; }

        /// <summary>强制只读挂载（--readonly）。</summary>
        public bool ForceReadOnly { get; private set; }

        public static CommandLine Parse(string[] args)
        {
            var result = new CommandLine();
            if (args == null || args.Length == 0) return result;

            foreach (var raw in args)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string a = raw.Trim();
                if (a.Length > 1 && (a[0] == '-' || a[0] == '/'))
                {
                    string flag = a.TrimStart('-', '/').Trim();
                    if (flag.Equals("mount", StringComparison.OrdinalIgnoreCase)) { result.MountImmediately = true; continue; }
                    if (flag.Equals("tray", StringComparison.OrdinalIgnoreCase)) { result.StartInTray = true; continue; }
                    if (flag.Equals("readonly", StringComparison.OrdinalIgnoreCase)) { result.ForceReadOnly = true; continue; }
                    continue;
                }

                if (result.ArchivePath != null) continue;
                string p = a.Trim().Trim('"').TrimEnd('\\');
                try
                {
                    if (File.Exists(p)) result.ArchivePath = Path.GetFullPath(p);
                    else
                    {
                        string abs = Path.Combine(AppContext.BaseDirectory, p);
                        if (File.Exists(abs)) result.ArchivePath = Path.GetFullPath(abs);
                    }
                }
                catch { }
            }
            return result;
        }

        public override string ToString()
        {
            return "archive=" + (ArchivePath ?? "<none>") +
                   " mount=" + (MountImmediately ? "1" : "0") +
                   " tray=" + (StartInTray ? "1" : "0") +
                   " readonly=" + (ForceReadOnly ? "1" : "0");
        }
    }
}
