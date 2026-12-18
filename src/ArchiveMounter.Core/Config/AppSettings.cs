using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Config
{
    public enum IdleFlushPolicy
    {
        /// <summary>改动落地后空闲 N 秒触发回写</summary>
        Idle = 0,
        /// <summary>仅卸载时回写</summary>
        OnUnmount = 1,
        /// <summary>每次改动立即回写（实验性，步骤最碎）</summary>
        Immediate = 2
    }

    public class AppSettings
    {
        public string SevenZipPath { get; set; } = string.Empty;
        public bool PreferBundledSevenZip { get; set; } = true;

        public int IdleFlushSeconds { get; set; } = 8;
        public IdleFlushPolicy FlushPolicy { get; set; } = IdleFlushPolicy.Idle;
        public long FlushBytesThreshold { get; set; } = 64L * 1024 * 1024;
        public bool BackupBeforeWriteBack { get; set; } = true;
        public int BackupKeepCount { get; set; } = 2;

        // -------------------------------------------------------------- 镜像仓库
        //
        // “不降级镜像”策略：只读镜像（ISO/UDF/IMG/DMG/VHD…）在首次改动时自动另存为<b>同名</b>
        // 可读可写容器（zip/7z），后续改动直接写进容器；镜像本身永不改名、永不被覆盖。

        /// <summary>是否启用镜像另存工作区（关闭后镜像仍只能“改动 + 导出”）。</summary>
        public bool MirrorEnabled { get; set; } = true;

        /// <summary>镜像工作区档位数上限（1~3，默认 3）。</summary>
        public int MirrorKeepCount { get; set; } = 3;

        /// <summary>工作区容器格式：.zip（Windows 可直接打开）或 .7z（更小）。</summary>
        public string MirrorFormat { get; set; } = ".zip";

        /// <summary>超过该大小（MB）的镜像在挂载后<b>预先</b>转成可写容器，避免首写等待。</summary>
        public int MirrorConvertThresholdMb { get; set; } = 256;

        /// <summary>超过该大小（MB）的镜像不再复制成可写容器，改用只读视图（0 = 不限制）。</summary>
        public int MirrorConvertLimitMb { get; set; } = 4096;


        public int SpoolCacheMb { get; set; } = 512;
        public bool UseDokan { get; set; } = true;
        public string LastMountDrive { get; set; } = string.Empty;

        /// <summary>新打开的归档是否直接进入可读可写模式（默认 false = 只读保护）。</summary>
        public bool WritableByDefault { get; set; } = false;

        /// <summary>挂载后是否自动用资源管理器打开盘符（默认 false）。</summary>
        public bool AutoOpenOnMount { get; set; } = false;

        /// <summary>关闭窗口时若有挂载：true=先卸载回写，false=直接退出（改动保留在改动区）。</summary>
        public bool FlushOnExit { get; set; } = true;

        /// <summary>点关闭按钮时最小化到托盘而不是退出（默认 true）。</summary>
        public bool MinimizeToTray { get; set; } = true;

        /// <summary>自动挑选盘符时避开的盘符，形如 "Z;Y"。Dokan 快速挂载/历史遗留盘符常占这两位。</summary>
        public string ReservedDrives { get; set; } = "Z;Y";

        /// <summary>注册文件关联时使用的扩展名（分号分隔，空=内置默认列表）。</summary>
        public string AssocExtensions { get; set; } = string.Empty;

        public LogLevel LogLevel { get; set; } = LogLevel.Info;

        [JsonIgnore]
        public string FilePath { get; private set; }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        /// <summary>新建一份绑定到指定路径的默认设置（不会读盘），便于测试与首次运行。</summary>
        public static AppSettings CreateDefault(string path)
        {
            return new AppSettings { FilePath = path };
        }

        public static AppSettings Load(string path)
        {
            AppSettings s = null;
            try
            {
                if (File.Exists(path))
                {
                    s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOpts);
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("读取设置失败，使用默认值: " + ex.Message);
            }
            if (s == null) s = new AppSettings();
            s.FilePath = path;
            return s;
        }

        public void Save()
        {
            try
            {
                string dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch (Exception ex)
            {
                FileLog.Error("保存设置失败", ex);
            }
        }
    }

    /// <summary>
    /// 归档库中持久化的一条记录。
    /// </summary>
    public class LibraryEntry
    {
        public string ArchivePath { get; set; }
        public string DisplayName { get; set; }
        public string Format { get; set; }
        public long SizeBytes { get; set; }
        public int EntryCount { get; set; }
        public bool Writable { get; set; }
        public bool ReadOnlyMode { get; set; } = true;
        public DateTime AddedAt { get; set; } = DateTime.Now;
        public DateTime LastOpenedAt { get; set; } = DateTime.Now;
    }

    public class LibraryFile
    {
        public List<LibraryEntry> Items { get; set; } = new List<LibraryEntry>();
    }
}
