#if AM_DOKAN
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DokanNet;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Vfs
{
    /// <summary>Dokan 驱动探测结果。</summary>
    public sealed class DokanProbe
    {
        public bool Available { get; set; }
        public int Version { get; set; }
        public int DriverVersion { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Dokan 挂载/卸载封装：探测驱动、挑选盘符、挂载与安全卸载。
    /// <para>DokanNet 2.x 形态：<see cref="Dokan"/> 为实例（构造函数加载 dokan2.dll），
    /// 挂载点/选项通过 <see cref="DokanInstanceBuilder"/> 配置，Build 返回 <see cref="DokanInstance"/>，
    /// 卸载通过 <see cref="Dokan.RemoveMountPoint(string)"/> 打断 <see cref="DokanInstance.WaitForFileSystemClosed(uint)"/>。</para>
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static class DokanMounter
    {
        /// <summary>探测本机 Dokan 驱动是否可用（不抛出）。</summary>
        public static DokanProbe Probe()
        {
            var p = new DokanProbe();
            try
            {
                using (var dokan = new Dokan(null))
                {
                    p.Version = dokan.Version;
                    p.DriverVersion = dokan.DriverVersion;
                    p.Available = p.DriverVersion > 0;
                    p.Message = p.Available
                        ? "Dokan v" + p.Version + " / 驱动 v" + p.DriverVersion
                        : "Dokan 驱动不可用（请安装 Dokan 2.0+ 驱动）";
                }
            }
            catch (Exception ex)
            {
                p.Available = false;
                p.Message = "Dokan 不可用: " + ex.Message;
            }
            return p;
        }

        /// <summary>
        /// 从 Z 往前找第一个空闲盘符，找不到返回 null。
        /// </summary>
        /// <param name="reserved">额外排除的盘符（如被 Dokan 快速挂载占用的 Z:/Y:）</param>
        public static char? FindFreeDriveLetter(IEnumerable<char> reserved = null)
        {
            try
            {
                var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToList();
                if (reserved != null) used.AddRange(reserved.Select(char.ToUpperInvariant));
                for (char c = 'Z'; c >= 'C'; c--)
                {
                    if (!used.Contains(c)) return c;
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("枚举盘符失败: " + ex.Message);
            }
            return null;
        }

        /// <summary>
        /// 挂载并阻塞直到卸载。返回 null 表示挂载过程无异常（正常退出），否则返回异常。
        /// </summary>
        /// <param name="operations">Dokan 回调实现（通常是 <see cref="DokanArchiveOperations"/>，也可用带诊断的包装）</param>
        public static Exception MountBlocking(IDokanOperations operations, char driveLetter, string mountPoint,
            bool readOnly, Action onMounted = null, CancellationToken ct = default)
        {
            var options = DokanOptions.FixedDrive;
            if (readOnly) options |= DokanOptions.WriteProtection;

            try
            {
                using (var dokan = new Dokan(null))
                using (var instance = new DokanInstanceBuilder(dokan)
                    .ConfigureOptions(o =>
                    {
                        o.Options = options;
                        o.MountPoint = mountPoint;
                        o.TimeOut = TimeSpan.FromSeconds(30);
                    })
                    .Build(operations))
                {
                    FileLog.Info("Dokan.Mount 已启动: " + mountPoint);
                    if (onMounted != null) onMounted();

                    using (ct.Register(() => { try { dokan.RemoveMountPoint(mountPoint); } catch { } }))
                    {
                        instance.WaitForFileSystemClosed(uint.MaxValue);
                    }
                }
                FileLog.Info("Dokan 文件系统已关闭: " + mountPoint);
                return null;
            }
            catch (DokanException ex)
            {
                FileLog.Warn("Dokan 挂载失败: " + ex.Message + " (" + ex.ErrorStatus + ")");
                return ex;
            }
            catch (Exception ex)
            {
                FileLog.Warn("Dokan 挂载异常: " + ex.GetType().Name + " " + ex.Message);
                return ex;
            }
        }

        /// <summary>尝试卸载指定盘符（忽略错误）。</summary>
        public static bool TryUnmount(char driveLetter)
        {
            return TryRemoveMountPoint(driveLetter + ":\\");
        }

        /// <summary>尝试移除挂载点（盘符形如 "Z:\" 或目录形式），忽略错误。</summary>
        public static bool TryRemoveMountPoint(string mountPoint)
        {
            if (string.IsNullOrEmpty(mountPoint)) return false;
            try
            {
                using (var dokan = new Dokan(null))
                {
                    return dokan.RemoveMountPoint(mountPoint);
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("Dokan 卸载失败 " + mountPoint + ": " + ex.Message);
                return false;
            }
        }
    }
}
#endif
