using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArchiveMounter.App.Services;
using ArchiveMounter.Core.Config;

namespace ArchiveMounter.AppSmoke
{
    /// <summary>
    /// App 层（不依赖 Dokan 驱动）回归：盘符策略 / 命令行解析 / 设置持久化 / 随包引擎同步。
    /// 只验证纯逻辑，绝不触碰真实注册表（文件关联与自启由人工验证）。
    /// </summary>
    internal static class Program
    {
        private static int _pass;
        private static int _fail;
        private static readonly List<string> _failures = new List<string>();

        private static void Check(bool cond, string name, string detail = null)
        {
            if (cond) { _pass++; return; }
            _fail++;
            _failures.Add(name + (string.IsNullOrEmpty(detail) ? string.Empty : " :: " + detail));
            Console.WriteLine("FAIL  " + name + (string.IsNullOrEmpty(detail) ? string.Empty : " :: " + detail));
        }

        private static int Main()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("=== ArchiveMounter App 层冒烟 ===");

            DriveLetterTests();
            CommandLineTests();
            SettingsTests();
            BundledEngineTests();

            Console.WriteLine();
            Console.WriteLine("结果: " + _pass + " 通过 / " + _fail + " 失败");
            if (_fail > 0)
            {
                Console.WriteLine("失败项:");
                foreach (var f in _failures) Console.WriteLine("  - " + f);
                return 1;
            }
            return 0;
        }

        // ------------------------------------------------------------ 盘符策略

        private static void DriveLetterTests()
        {
            Console.WriteLine("[1] 盘符策略");

            Check(DriveLetters.Normalize("z") == 'Z', "Normalize 小写");
            Check(DriveLetters.Normalize("Z:") == 'Z', "Normalize 带冒号");
            Check(DriveLetters.Normalize(" z:\\ ") == 'Z', "Normalize 带反斜杠与空格");
            Check(DriveLetters.Normalize("ZZ") == '\0', "Normalize 非法多字符");
            Check(DriveLetters.Normalize("1") == '\0', "Normalize 非字母");
            Check(DriveLetters.Normalize("") == '\0', "Normalize 空串");
            Check(DriveLetters.Normalize(null) == '\0', "Normalize null");

            var used = DriveLetters.Used();
            Check(used.Count > 0, "系统至少有一个盘符");
            Check(used.Contains('C'), "C: 一定存在（系统盘）");

            var candidates = DriveLetters.Candidates().ToList();
            Check(candidates.First() == 'D' && candidates.Last() == 'Z', "候选范围 D..Z");
            Check(!candidates.Contains('C'), "候选不含 C:");

            // 保留盘符必须被 Free 排除
            var reserved = new List<char> { 'Z', 'Y' };
            var free = DriveLetters.Free(reserved);
            Check(!free.Contains('Z') && !free.Contains('Y'), "Free 排除保留盘符");
            Check(free.All(c => !used.Contains(c)), "Free 结果全部未被占用");

            // 占用的盘符必须被判为不可用
            char busy = used.First(c => c >= 'C' && c <= 'Z');
            Check(!DriveLetters.IsFree(busy), "IsFree 拒绝已占用盘符 " + busy);
            Check(!DriveLetters.IsFree('C'), "IsFree 拒绝 C:");
            Check(!DriveLetters.IsFree('Z', new[] { 'Z' }), "IsFree 尊重保留列表");

            // Dokan 兜底
            var auto = ArchiveMounter.Core.Vfs.DokanMounter.FindFreeDriveLetter(reserved);
            Check(auto == null || (!reserved.Contains(auto.Value) && !used.Contains(auto.Value)),
                "DokanMounter 自动挑选避开保留与占用", auto == null ? "null" : auto.ToString());

            // 设置解析
            var st = new AppSettings { ReservedDrives = "z; y ,q" };
            var parsed = MountService.ParseReserved(st);
            Check(parsed.Count == 3 && parsed.Contains('Z') && parsed.Contains('Y') && parsed.Contains('Q'),
                "ParseReserved 支持多种分隔符", string.Join(",", parsed));
            Check(MountService.ParseReserved(new AppSettings { ReservedDrives = "" }).Count == 0,
                "ParseReserved 空串返回空");
            Check(MountService.ParseReserved(null).Count == 0, "ParseReserved null 安全");

            // 首选盘符被保留时不得选中
            var st2 = new AppSettings { LastMountDrive = "Z", ReservedDrives = "Z" };
            string note;
            var picked = MountService.PickDriveLetter(st2, out note);
            Check(picked != 'Z', "首选盘符与保留冲突时不选 Z", note);
            Check(note != null && note.Contains("保留"), "冲突时给出说明", note);

            // 首选盘符被占用时回退
            var st3 = new AppSettings { LastMountDrive = busy.ToString(), ReservedDrives = "" };
            var picked3 = MountService.PickDriveLetter(st3, out note);
            Check(picked3 != busy, "首选盘符被占用时回退", note);
        }

        // ------------------------------------------------------------ 命令行

        private static void CommandLineTests()
        {
            Console.WriteLine("[2] 命令行解析");

            string here = Path.Combine(Path.GetTempPath(), "am-cli-test.zip");
            File.WriteAllText(here, "x");

            var a = CommandLine.Parse(new[] { here });
            Check(a.ArchivePath == here, "裸路径");
            Check(!a.MountImmediately && !a.StartInTray, "裸路径不带开关");

            var b = CommandLine.Parse(new[] { "--mount", here });
            Check(b.MountImmediately && b.ArchivePath == here, "--mount 识别");

            var c = CommandLine.Parse(new[] { "--tray" });
            Check(c.StartInTray && c.ArchivePath == null, "--tray 无路径");

            var d = CommandLine.Parse(new[] { "/mount", "\"" + here + "\"", "--readonly" });
            Check(d.MountImmediately && d.ForceReadOnly && d.ArchivePath == here, "斜杠开关 + 引号路径");

            var e = CommandLine.Parse(new[] { "--MOUNT", "--TRAY", here });
            Check(e.MountImmediately && e.StartInTray, "开关大小写不敏感");

            var f = CommandLine.Parse(new[] { @"C:\no-such-file-xyz.zip", here });
            Check(f.ArchivePath == here, "跳过不存在的路径取下一个");

            var g = CommandLine.Parse(new[] { here, here });
            Check(g.ArchivePath == here, "重复路径只取第一个");

            var h = CommandLine.Parse(null);
            Check(h.ArchivePath == null && !h.StartInTray, "null 参数安全");
            Check(CommandLine.Parse(Array.Empty<string>()).ArchivePath == null, "空数组安全");

            Check(CommandLine.Parse(new[] { "--unknown", here }).ArchivePath == here, "未知开关被忽略");

            try { File.Delete(here); } catch { }
        }

        // ------------------------------------------------------------ 设置

        private static void SettingsTests()
        {
            Console.WriteLine("[3] 设置持久化");

            string dir = Path.Combine(Path.GetTempPath(), "am-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "settings.json");
            try
            {
                var s = new AppSettings
                {
                    ReservedDrives = "Z;Y",
                    MinimizeToTray = false,
                    FlushOnExit = false,
                    FlushPolicy = IdleFlushPolicy.Immediate,
                    FlushBytesThreshold = 12345,
                    IdleFlushSeconds = 42,
                    BackupKeepCount = 7,
                    SpoolCacheMb = 256,
                    LastMountDrive = "M"
                };
                // AppSettings.FilePath 是私有 setter，必须用工厂方法绑定写入路径
                var bound = AppSettings.CreateDefault(file);
                bound.ReservedDrives = s.ReservedDrives;
                bound.MinimizeToTray = s.MinimizeToTray;
                bound.FlushOnExit = s.FlushOnExit;
                bound.FlushPolicy = s.FlushPolicy;
                bound.FlushBytesThreshold = s.FlushBytesThreshold;
                bound.IdleFlushSeconds = s.IdleFlushSeconds;
                bound.BackupKeepCount = s.BackupKeepCount;
                bound.SpoolCacheMb = s.SpoolCacheMb;
                bound.LastMountDrive = s.LastMountDrive;
                bound.Save();
                Check(File.Exists(file), "settings.json 已写出");

                var back = AppSettings.Load(file);
                Check(back.ReservedDrives == "Z;Y", "ReservedDrives 往返");
                Check(back.MinimizeToTray == false, "MinimizeToTray 往返");
                Check(back.FlushOnExit == false, "FlushOnExit 往返");
                Check(back.FlushPolicy == IdleFlushPolicy.Immediate, "FlushPolicy 往返");
                Check(back.FlushBytesThreshold == 12345, "FlushBytesThreshold 往返");
                Check(back.IdleFlushSeconds == 42, "IdleFlushSeconds 往返");
                Check(back.BackupKeepCount == 7, "BackupKeepCount 往返");
                Check(back.SpoolCacheMb == 256, "SpoolCacheMb 往返");
                Check(back.LastMountDrive == "M", "LastMountDrive 往返");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }

            // 默认值必须与产品约定一致
            var dflt = new AppSettings();
            Check(dflt.ReservedDrives == "Z;Y", "默认保留 Z;Y");
            Check(dflt.MinimizeToTray, "默认最小化到托盘");
            Check(dflt.FlushOnExit, "默认退出前回写");
            Check(dflt.WritableByDefault == false, "默认只读挂载");
            Check(dflt.BackupKeepCount == 2, "默认备份保留 2 份", dflt.BackupKeepCount.ToString());
        }

        // ------------------------------------------------------------ 随包引擎

        private static void BundledEngineTests()
        {
            Console.WriteLine("[4] 随包 7-Zip 定位");

            string root = Path.Combine(Path.GetTempPath(), "am-bundle-" + Guid.NewGuid().ToString("N"));
            string tools = Path.Combine(root, @"tools\7zip");
            Directory.CreateDirectory(tools);
            try
            {
                // 没有引擎时返回 null（不抛异常）
                Check(BundledEngine.LocateEngineRoot(root, root) == null, "缺少 7z.exe 时返回 null");

                File.WriteAllText(Path.Combine(tools, "7z.exe"), "fake-exe");
                File.WriteAllText(Path.Combine(tools, "7z.dll"), "fake-dll");
                var got = BundledEngine.LocateEngineRoot(root, root);
                Check(got != null, "存在 7z.exe 时返回路径", got);
                Check(got == tools, "优先命中 tools\\7zip", got);

                // 二次调用应为幂等（只定位、不复制）
                Check(BundledEngine.LocateEngineRoot(root, root) == got, "重复定位结果稳定");
                Check(!File.Exists(Path.Combine(root, "7z.exe")), "不再向程序目录复制引擎");

                // 扁平布局兼容：<app>\tools\7z.exe
                string root2 = Path.Combine(Path.GetTempPath(), "am-bundle2-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(root2, "tools"));
                File.WriteAllText(Path.Combine(root2, @"tools\7z.exe"), "flat");
                Check(BundledEngine.LocateEngineRoot(null, root2) != null, "兼容 tools\\7z.exe 扁平布局");
                try { Directory.Delete(root2, true); } catch { }

                // 便携布局：数据目录下 toolchains\7zip（AM_DATA_DIR=<包根>\data）
                string pack = Path.Combine(Path.GetTempPath(), "am-bundle3-" + Guid.NewGuid().ToString("N"));
                string data = Path.Combine(pack, "data");
                string appDir = Path.Combine(pack, "versions", "1.0.0");
                string dataTools = Path.Combine(data, BundledEngine.ToolsDataRelative);
                Directory.CreateDirectory(appDir);
                Directory.CreateDirectory(dataTools);
                File.WriteAllText(Path.Combine(dataTools, "7z.exe"), "portable-exe");
                File.WriteAllText(Path.Combine(dataTools, "7z.dll"), "portable-dll");
                Check(BundledEngine.LocateEngineRoot(data, appDir) == dataTools, "命中 data\\toolchains\\7zip");
                try { Directory.Delete(pack, true); } catch { }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }

            // 文件关联能力自检（只读，不写注册表）
            Check(PortableIntegration.AssocExtensions.Contains(".zip"), "关联列表含 .zip");
            Check(PortableIntegration.AssocExtensions.Contains(".7z"), "关联列表含 .7z");
            Check(PortableIntegration.AssocExtensions.Contains(".rar"), "关联列表含 .rar");
            Check(PortableIntegration.AssocExtensions.All(x => x.StartsWith(".")), "关联列表全部带点前缀");
            Check(PortableIntegration.ExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
                "ExePath 指向可执行文件", PortableIntegration.ExePath);
            int n2 = PortableIntegration.AssociatedCount();
            Check(n2 >= 0 && n2 <= PortableIntegration.AssocExtensions.Length, "AssociatedCount 在合理区间", n2.ToString());
        }
    }
}
