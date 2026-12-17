using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.App.Services
{
    /// <summary>开机自启（HKCU\...\Run）与文件关联（HKCU\Software\Classes）的可逆注册。</summary>
    /// <remarks>
    /// 便携原则：只写 HKCU，绝不写 HKLM / 不改系统级 ProgId；卸载/移除时精确删除自己写入的键，
    /// 若 ProgId 已被别的程序占用则不接管。
    /// </remarks>
    public static class PortableIntegration
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "ArchiveMounter";
        private const string ProgId = "ArchiveMounter.Archive";
        private const string AppKeyPath = @"Software\ArchiveMounter";

        public static string ExePath
        {
            get
            {
                try
                {
                    string p = Process.GetCurrentProcess().MainModule.FileName;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                }
                catch { }
                return Path.Combine(AppContext.BaseDirectory, "ArchiveMounter.exe");
            }
        }

        // ---------------------------------------------------------------- 开机自启

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    string v = key.GetValue(RunValueName) as string;
                    return !string.IsNullOrEmpty(v);
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("读取自启状态失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>开启自启：写 --tray 让启动后直接驻留托盘，不弹主窗。</summary>
        public static bool SetAutoStart(bool enable, out string error)
        {
            error = null;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true))
                {
                    if (key == null) { error = "无法打开 HKCU Run 键"; return false; }
                    if (enable)
                    {
                        string cmd = "\"" + ExePath + "\" --tray";
                        key.SetValue(RunValueName, cmd, RegistryValueKind.String);
                    }
                    else
                    {
                        key.DeleteValue(RunValueName, false);
                    }
                }
                FileLog.Info("开机自启 " + (enable ? "已开启" : "已关闭"));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                FileLog.Warn("设置自启失败: " + ex.Message);
                return false;
            }
        }

        // ---------------------------------------------------------------- 文件关联

        /// <summary>本程序声明支持关联的扩展名（与 7z 列目录能力对齐，去掉少见的）。</summary>
        public static readonly string[] AssocExtensions =
        {
            ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2",
            ".xz", ".txz", ".zst", ".lz", ".lzma", ".cab", ".iso", ".wim", ".001"
        };

        /// <summary>该扩展名当前默认打开程序（HKCU 优先，其次 HKCR），读不到返回 null。</summary>
        public static string GetAssociation(string ext)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\" +
                                                                ext + @"\UserChoice", false))
                {
                    var pid = k == null ? null : k.GetValue("ProgId") as string;
                    if (!string.IsNullOrEmpty(pid)) return pid;
                }
            }
            catch { }
            try
            {
                using (var k = Registry.ClassesRoot.OpenSubKey(ext, false))
                {
                    return k == null ? null : k.GetValue(string.Empty) as string;
                }
            }
            catch { }
            return null;
        }

        public static bool IsAssociatedWithMe(string ext)
        {
            string pid = GetAssociation(ext);
            return string.Equals(pid, ProgId, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>注册文件关联（只写 HKCU\Software\Classes，无需管理员）。</summary>
        public static bool RegisterFileAssociations(IEnumerable<string> extensions, out string error)
        {
            error = null;
            var exts = (extensions ?? AssocExtensions).Select(NormalizeExt).Where(e => e.Length > 1).Distinct().ToArray();
            if (exts.Length == 0) { error = "没有需要关联的扩展名"; return false; }
            try
            {
                string exe = ExePath;

                // ProgId 本身：图标 + 打开命令
                using (var pid = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId, true))
                {
                    pid.SetValue(string.Empty, "压缩包 (ArchiveMounter)");
                    pid.SetValue("FriendlyTypeName", "压缩包");
                    using (var icon = pid.CreateSubKey("DefaultIcon"))
                        icon.SetValue(string.Empty, "\"" + exe + "\",0");
                    using (var cmd = pid.CreateSubKey(@"shell\open\command"))
                        cmd.SetValue(string.Empty, "\"" + exe + "\" \"%1\"");
                    using (var dm = pid.CreateSubKey(@"shell\mount"))
                    {
                        dm.SetValue(string.Empty, "用 ArchiveMounter 挂载");
                        using (var cmd = dm.CreateSubKey("command"))
                            cmd.SetValue(string.Empty, "\"" + exe + "\" --mount \"%1\"");
                    }
                }

                // 应用注册（默认程序面板可见）
                using (var app = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\ArchiveMounter.exe", true))
                {
                    app.SetValue("FriendlyAppName", "ArchiveMounter");
                    using (var cmd = app.CreateSubKey(@"shell\open\command"))
                        cmd.SetValue(string.Empty, "\"" + exe + "\" \"%1\"");
                }

                // 扩展名 → ProgId；同时写 OpenWithProgids 让“打开方式”列表出现
                foreach (var ext in exts)
                {
                    using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext, true))
                    {
                        string cur = k.GetValue(string.Empty) as string;
                        // 已有第三方默认关联时只在 OpenWithProgids 里登记，不强抢默认
                        if (string.IsNullOrEmpty(cur) || string.Equals(cur, ProgId, StringComparison.OrdinalIgnoreCase))
                            k.SetValue(string.Empty, ProgId);
                        using (var ow = k.CreateSubKey("OpenWithProgids"))
                            ow.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
                    }
                }

                // 记录我们改过哪些扩展名，移除时精确回滚
                using (var key = Registry.CurrentUser.CreateSubKey(AppKeyPath, true))
                {
                    if (key != null)
                        key.SetValue("AssociatedExtensions", string.Join(";", exts), RegistryValueKind.String);
                }

                // 通知 shell 刷新关联（部分系统需要广播；失败不影响结果）
                NotifyShell();
                FileLog.Info("已注册文件关联: " + string.Join(" ", exts));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                FileLog.Warn("注册文件关联失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>移除本程序写入的关联（不触碰别的程序占用的默认值）。</summary>
        public static bool RemoveFileAssociations(out string error)
        {
            error = null;
            try
            {
                string[] exts = AssocExtensions;
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, false))
                    {
                        var saved = key == null ? null : key.GetValue("AssociatedExtensions") as string;
                        if (!string.IsNullOrEmpty(saved))
                            exts = saved.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(NormalizeExt).Where(e => e.Length > 1).ToArray();
                    }
                }
                catch { }

                foreach (var ext in exts)
                {
                    try
                    {
                        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + ext, true))
                        {
                            if (k == null) continue;
                            if (string.Equals(k.GetValue(string.Empty) as string, ProgId, StringComparison.OrdinalIgnoreCase))
                                k.DeleteValue(string.Empty, false);
                            using (var ow = k.OpenSubKey("OpenWithProgids", true))
                                if (ow != null) ow.DeleteValue(ProgId, false);
                        }
                    }
                    catch (Exception ex) { FileLog.Warn("回滚关联 " + ext + " 失败: " + ex.Message); }
                }

                TryDeleteTree(@"Software\Classes\" + ProgId);
                TryDeleteTree(@"Software\Classes\Applications\ArchiveMounter.exe");
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(AppKeyPath, true))
                        if (key != null) key.DeleteValue("AssociatedExtensions", false);
                }
                catch { }

                NotifyShell();
                FileLog.Info("已移除文件关联");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                FileLog.Warn("移除文件关联失败: " + ex.Message);
                return false;
            }
        }

        public static int AssociatedCount()
        {
            try
            {
                return AssocExtensions.Count(IsAssociatedWithMe);
            }
            catch { return 0; }
        }

        private static void TryDeleteTree(string subKey)
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(subKey, false); }
            catch (Exception ex) { FileLog.Warn("删除注册表键 " + subKey + " 失败: " + ex.Message); }
        }

        private static string NormalizeExt(string ext)
        {
            if (string.IsNullOrWhiteSpace(ext)) return string.Empty;
            string e = ext.Trim().ToLowerInvariant();
            if (!e.StartsWith(".")) e = "." + e;
            return e;
        }

        // 广播 SHCNE_ASSOCCHANGED = 0x08000000
        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);

        private static void NotifyShell()
        {
            try { SHChangeNotify(0x08000000, 0x1000, IntPtr.Zero, IntPtr.Zero); }
            catch { }
        }
    }
}
