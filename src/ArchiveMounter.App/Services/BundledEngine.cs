using System;
using System.IO;
using System.Linq;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.App.Services
{
    /// <summary>
    /// 便携包里的 7-Zip 引擎定位。
    /// </summary>
    /// <remarks>
    /// 搜索顺序（第一个命中即用，不再复制文件到程序目录——便携包可能放在只读介质或多用户共享）：
    /// <list type="number">
    /// <item>程序目录（含 7z.exe + 7z.dll，常规安装/自包含布局）</item>
    /// <item>程序目录侧 <c>tools\7zip</c></item>
    /// <item>数据目录侧 <c>toolchains\7zip</c>（便携包 <c>AM_DATA_DIR=&lt;包根&gt;\data</c> 时命中）</item>
    /// </list>
    /// 引擎根 = 7z.exe 所在目录（解码器靠同目录 7z.dll）。
    /// </remarks>
    public static class BundledEngine
    {
        public const string ToolsRelative = @"tools\7zip";

        /// <summary>数据目录（AM_DATA_DIR）下的工具链相对路径。</summary>
        public const string ToolsDataRelative = @"toolchains\7zip";

        /// <summary>引擎目录内需要校验存在的伴随文件（缺失只记日志，不阻止启动）。</summary>
        private static readonly string[] Companions = { "7z.dll", "7z.sfx" };

        /// <summary>
        /// 返回引擎根目录（含 7z.exe 的目录），找不到返回 null。
        /// </summary>
        /// <param name="dataDir">数据目录（可为 null）。</param>
        /// <param name="appDir">程序目录（默认 <see cref="AppContext.BaseDirectory"/>）。</param>
        public static string LocateEngineRoot(string dataDir, string appDir = null)
        {
            try
            {
                string app = string.IsNullOrEmpty(appDir) ? AppContext.BaseDirectory : appDir;

                foreach (var dir in EnumerateCandidates(app, dataDir))
                {
                    if (string.IsNullOrEmpty(dir)) continue;
                    string exe = Path.Combine(dir, "7z.exe");
                    if (!File.Exists(exe)) continue;

                    var missing = Companions
                        .Where(n => !File.Exists(Path.Combine(dir, n)))
                        .ToArray();
                    if (missing.Length > 0)
                        FileLog.Warn("7-Zip 引擎缺少伴随文件 " + string.Join(",", missing) + " (" + dir + ")");
                    else
                        FileLog.Info("使用 7-Zip 引擎: " + dir);

                    return dir;
                }
                return null;
            }
            catch (Exception ex)
            {
                FileLog.Warn("定位随包 7-Zip 失败: " + ex.Message);
                return null;
            }
        }

        private static System.Collections.Generic.IEnumerable<string> EnumerateCandidates(string app, string data)
        {
            yield return app;
            yield return Path.Combine(app, ToolsRelative);
            yield return Path.Combine(app, "tools");
            if (!string.IsNullOrEmpty(data))
            {
                yield return Path.Combine(data, ToolsDataRelative);
                yield return Path.Combine(data, "toolchains");
                yield return data;
            }
        }
    }
}
