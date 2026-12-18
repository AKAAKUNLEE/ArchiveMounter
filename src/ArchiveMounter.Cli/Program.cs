using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Mirror;

namespace ArchiveMounter.Cli
{
    /// <summary>
    /// ArchiveMounter 跨平台命令行（不依赖 Dokan、不弹窗），与 GUI 共用同一套 Core：
    /// <code>
    /// am info    &lt;archive&gt;                 格式 / 条目数 / 体积 / 可写性
    /// am list    &lt;archive&gt; [-r]            条目清单（-r 含目录）
    /// am extract &lt;archive&gt; &lt;output-dir&gt;   整体展开
    /// am verify  &lt;archive&gt;                 完整性校验（7z t）
    /// am mirror  &lt;archive&gt; [-o dir]        只读镜像（ISO/IMG/…) 另存为同名可写容器
    /// am version                           版本信息
    /// </code>
    /// 退出码：0 成功 / 1 参数错误 / 2 执行失败。
    /// </summary>
    internal static class Program
    {
        private const string ProductName = "ArchiveMounter";

        private static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

            if (args == null || args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            string cmd = args[0].TrimStart('-').TrimStart('/').ToLowerInvariant();
            if (cmd == "h" || cmd == "help" || cmd == "?")
            {
                PrintUsage();
                return 0;
            }
            if (cmd == "version" || cmd == "v")
            {
                PrintVersion();
                return 0;
            }

            var rest = args.Skip(1).ToArray();
            string password = TakeOption(ref rest, "-p", "--password");
            string dataDir = TakeOption(ref rest, "-d", "--data-dir");
            string enginePath = TakeOption(ref rest, "--engine");
            bool recursive = HasFlag(rest, "-r", "--recursive");
            string outDir = TakeOption(ref rest, "-o", "--out");

            var engine = new SevenZipEngine(ResolveEngine(enginePath, dataDir));
            if (!engine.Available)
            {
                Console.Error.WriteLine("错误：未找到 7-Zip 引擎（" + EngineExeName + "）。");
                Console.Error.WriteLine("  查找过的位置：" + string.Join(" → ", EngineCandidates(enginePath, dataDir)));
                Console.Error.WriteLine("  用 --engine <path> 或环境变量 AM_7Z 指定。");
                return 2;
            }

            try
            {
                var pos = Positionals(rest);
                switch (cmd)
                {
                    case "info": return RunInfo(engine, At(pos, 0), password);
                    case "list":
                    case "ls": return RunList(engine, At(pos, 0), password, recursive);
                    case "extract":
                    case "x": return RunExtract(engine, At(pos, 0), At(pos, 1), password);
                    case "verify":
                    case "t": return RunVerify(engine, At(pos, 0), password);
                    case "mirror":
                    case "view": return RunMirror(engine, At(pos, 0), outDir, dataDir);
                    default:
                        Console.Error.WriteLine("未知命令：" + args[0]);
                        PrintUsage();
                        return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("失败：" + ex.Message);
                return 2;
            }
        }

        // ------------------------------------------------------------ 命令实现

        private static int RunInfo(SevenZipEngine engine, string archive, string password)
        {
            if (string.IsNullOrEmpty(archive)) return Missing("<archive>");
            if (!File.Exists(archive))
            {
                Console.Error.WriteLine("归档不存在：" + archive);
                return 1;
            }
            var idx = ArchiveIndex.Load(Path.GetFullPath(archive), engine, password);
            long packed = SafeLength(idx.ArchivePath);

            Console.WriteLine("文件      " + idx.ArchivePath);
            Console.WriteLine("格式      " + ArchiveFormats.Badge(idx.Kind) + " · " + ArchiveFormats.Describe(idx.Kind));
            Console.WriteLine("条目      " + idx.FileCount + " 个文件 / " + idx.DirectoryCount + " 个目录");
            Console.WriteLine("原始大小  " + PathUtil.FormatSize(idx.TotalSize));
            Console.WriteLine("容器大小  " + PathUtil.FormatSize(packed) +
                              (idx.TotalSize > 0 && packed > 0 ? "（压缩比 " + (packed * 100.0 / idx.TotalSize).ToString("0.0") + "%）" : string.Empty));
            Console.WriteLine("索引来源  " + idx.Source);
            Console.WriteLine("可原地写  " + (ArchiveFormats.CanUpdateInPlace(idx.Kind) ? "是" : "否（可导出新包；镜像可另存可写视图）"));
            if (idx.PasswordRequired || idx.Encrypted) Console.WriteLine("加密      是（需密码）");
            if (!string.IsNullOrEmpty(idx.Warning)) Console.WriteLine("提示      " + idx.Warning);
            return 0;
        }

        private static int RunList(SevenZipEngine engine, string archive, string password, bool withDirs)
        {
            if (string.IsNullOrEmpty(archive)) return Missing("<archive>");
            var idx = ArchiveIndex.Load(archive, engine, password);

            var rows = new List<ArchiveEntry>();
            if (withDirs) rows.AddRange(idx.Directories);
            rows.AddRange(idx.Files);
            rows.Sort((a, b) => string.CompareOrdinal(a.PathKey, b.PathKey));

            foreach (var e in rows)
            {
                Console.WriteLine((e.IsDirectory ? "d" : (e.EncryptedFlag ? "e" : "-")) + " " +
                                  e.ModifiedLocal.ToString("yyyy-MM-dd HH:mm") + " " +
                                  (e.IsDirectory ? "<dir>" : e.Size.ToString()).PadLeft(14) + "  " +
                                  e.PathKey);
            }
            Console.WriteLine("-- 共 " + idx.FileCount + " 个文件，合计 " + PathUtil.FormatSize(idx.TotalSize));
            return 0;
        }

        private static int RunExtract(SevenZipEngine engine, string archive, string outputDir, string password)
        {
            if (string.IsNullOrEmpty(archive) || string.IsNullOrEmpty(outputDir))
            {
                Console.Error.WriteLine("用法： am extract <archive> <output-dir>");
                return 1;
            }
            string src = Path.GetFullPath(archive);
            string dst = Path.GetFullPath(outputDir);
            if (!File.Exists(src))
            {
                Console.Error.WriteLine("归档不存在：" + src);
                return 1;
            }
            // 显式传调用者当前目录：Core 默认把 7z 子进程 cwd 设为引擎目录，相对路径会失效。
            var r = engine.RunAsync("x -y -bd" + PasswordArg(password) + " -o" + SevenZipEngine.Q(dst) + " " + SevenZipEngine.Q(src),
                                    System.Threading.CancellationToken.None, Environment.CurrentDirectory)
                           .GetAwaiter().GetResult();
            if (!r.Success)
            {
                Console.Error.WriteLine("解包失败：" + r.Message);
                return 2;
            }
            Console.WriteLine("已展开到 " + dst);
            return 0;
        }

        private static int RunVerify(SevenZipEngine engine, string archive, string password)
        {
            if (string.IsNullOrEmpty(archive)) return Missing("<archive>");
            string full = Path.GetFullPath(archive);
            if (!File.Exists(full))
            {
                Console.Error.WriteLine("归档不存在：" + full);
                return 1;
            }
            var r = engine.RunAsync("t -bd" + PasswordArg(password) + " " + SevenZipEngine.Q(full),
                                    System.Threading.CancellationToken.None, Environment.CurrentDirectory)
                           .GetAwaiter().GetResult();
            if (r.Success)
            {
                Console.WriteLine("校验通过：" + Path.GetFileName(full));
                return 0;
            }
            Console.Error.WriteLine("校验失败：" + r.Message);
            return 2;
        }

        /// <summary>与 Core 内一致：空密码不输出裸 -p（否则 7z 会交互等待输入）。</summary>
        private static string PasswordArg(string password)
        {
            return string.IsNullOrEmpty(password) ? string.Empty : " -p" + SevenZipEngine.Q(password);
        }

        private static int RunMirror(SevenZipEngine engine, string archive, string outDir, string dataDir)
        {
            if (string.IsNullOrEmpty(archive)) return Missing("<archive>");
            if (!ArchiveImageSupport.IsImage(archive))
            {
                Console.Error.WriteLine("不是镜像文件（ISO/UDF/IMG/DMG/VHD/VHDX…）：" + Path.GetFileName(archive));
                return 2;
            }
            if (!File.Exists(archive))
            {
                Console.Error.WriteLine("镜像不存在：" + archive);
                return 1;
            }

            string workspace = string.IsNullOrEmpty(outDir)
                ? Path.Combine(ResolveDataDir(dataDir), "mirrors")
                : Path.GetFullPath(outDir);
            Directory.CreateDirectory(workspace);
            Console.WriteLine("工作区    " + workspace);

            var store = new MirrorStore(workspace);
            var gen = store.ConvertAsync(archive, engine, false, default, m => Console.WriteLine("  " + m))
                           .GetAwaiter().GetResult();
            if (gen == null || string.IsNullOrEmpty(gen.Path) || !File.Exists(gen.Path))
            {
                Console.Error.WriteLine("生成可写视图失败（见工作区日志）。");
                return 2;
            }
            Console.WriteLine("可写容器  " + gen.Path);
            Console.WriteLine("          " + PathUtil.FormatSize(gen.Size) + "；后续改动写入该容器，原镜像保持不变。");
            return 0;
        }

        // ------------------------------------------------------------ 路径

        private static string ResolveDataDir(string dataDir)
        {
            if (!string.IsNullOrEmpty(dataDir)) return Path.GetFullPath(dataDir);
            string env = Environment.GetEnvironmentVariable("AM_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ArchiveMounter");
        }

        private static string EngineExeName
        {
            get { return OperatingSystem.IsWindows() ? "7z.exe" : "7zz"; }
        }

        /// <summary>
        /// 引擎查找顺序：--engine / AM_7Z → 程序目录 → 程序目录 tools/7zip → 数据目录 toolchains/7zip
        /// → 系统安装位置（Windows: Program Files\7-Zip；Unix: /usr/bin、/usr/local/bin、Homebrew）。
        /// </summary>
        private static IEnumerable<string> EngineCandidates(string explicitPath, string dataDir)
        {
            var list = new List<string>();
            string env = Environment.GetEnvironmentVariable("AM_7Z");

            if (!string.IsNullOrWhiteSpace(explicitPath)) list.Add(explicitPath);
            if (!string.IsNullOrWhiteSpace(env)) list.Add(env);

            string app = AppContext.BaseDirectory;
            list.Add(Path.Combine(app, EngineExeName));
            list.Add(Path.Combine(app, "7z.exe"));
            list.Add(Path.Combine(app, "tools", "7zip", EngineExeName));
            list.Add(Path.Combine(ResolveDataDir(dataDir), "toolchains", "7zip", EngineExeName));

            if (OperatingSystem.IsWindows())
            {
                list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"));
                list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"));
            }
            else
            {
                list.Add("/usr/bin/7zz");
                list.Add("/usr/local/bin/7zz");
                list.Add("/opt/homebrew/bin/7zz");
                list.Add("/usr/lib/p7zip/7z");
                list.Add("/usr/bin/7z");
                list.Add("/usr/local/bin/7z");
            }
            return list;
        }

        private static string ResolveEngine(string explicitPath, string dataDir)
        {
            foreach (var c in EngineCandidates(explicitPath, dataDir))
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return Path.GetFullPath(c);
                }
                catch { }
            }
            return null;
        }

        private static long SafeLength(string path)
        {
            try { return new FileInfo(path).Length; } catch { return 0; }
        }

        // ------------------------------------------------------------ 参数解析

        private static void PrintVersion()
        {
            var v = typeof(Program).Assembly.GetName().Version;
            string os = System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim();
            string arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString();
            Console.WriteLine(ProductName + " CLI " + (v == null ? "1.0.0" : v.ToString(3)) + "（" + os + " / " + arch + "）");
        }

        private static void PrintUsage()
        {
            PrintVersion();
            Console.WriteLine();
            Console.WriteLine("用法： am <命令> <archive> [选项]");
            Console.WriteLine();
            Console.WriteLine("命令：");
            Console.WriteLine("  info     <archive>                  格式 / 条目数 / 体积 / 可写性");
            Console.WriteLine("  list     <archive> [-r]             条目清单（-r 含目录）");
            Console.WriteLine("  extract  <archive> <output-dir>     整体展开到目录");
            Console.WriteLine("  verify   <archive>                  完整性校验（7z t）");
            Console.WriteLine("  mirror   <archive> [-o dir]         镜像另存为同名可写容器（zip）");
            Console.WriteLine("  version                             版本信息");
            Console.WriteLine();
            Console.WriteLine("选项：");
            Console.WriteLine("  -p, --password <pwd>   归档密码");
            Console.WriteLine("  -d, --data-dir <dir>   数据目录（默认 %LOCALAPPDATA%/ArchiveMounter 或 $AM_DATA_DIR）");
            Console.WriteLine("      --engine <path>    指定 7z 可执行文件（等价于环境变量 AM_7Z）");
            Console.WriteLine("  -o, --out <dir>        mirror 工作区目录");
            Console.WriteLine("  -r, --recursive        list 时含目录条目");
            Console.WriteLine();
            Console.WriteLine("平台说明：Windows 图形版提供 Dokan 盘符挂载；本命令行在 Windows / Linux / macOS");
            Console.WriteLine("          提供浏览、展开、校验、镜像另存，全程不改动原归档。");
        }

        private static int Missing(string what)
        {
            Console.Error.WriteLine("缺少参数：" + what);
            PrintUsage();
            return 1;
        }

        private static string TakeOption(ref string[] args, params string[] names)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.IsNullOrEmpty(a)) continue;
                for (int n = 0; n < names.Length; n++)
                {
                    string name = names[n];
                    if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) return null;
                        string v = args[i + 1];
                        args = Remove(args, i, 2);
                        return v;
                    }
                    if (a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = a.Substring(name.Length + 1);
                        args = Remove(args, i, 1);
                        return v;
                    }
                }
            }
            return null;
        }

        private static bool HasFlag(string[] args, params string[] names)
        {
            foreach (var a in args)
            {
                if (string.IsNullOrEmpty(a)) continue;
                foreach (var n in names)
                    if (string.Equals(a, n, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// 按“第一个开关之前的参数都是位置参数”的惯例取位置参数：
        /// 这样 <c>am verify a.zip --engine x</c> 与 <c>am verify --engine x a.zip</c> 都能正确解析。
        /// </summary>
        private static string[] Positionals(string[] args)
        {
            var list = new List<string>();
            foreach (var raw in args)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string a = raw.Trim().Trim('"');
                if (a.Length > 1 && (a[0] == '-' || a[0] == '/')) break;
                list.Add(a);
            }
            return list.ToArray();
        }

        private static string[] Remove(string[] src, int start, int count)
        {
            var list = new List<string>(src);
            list.RemoveRange(start, Math.Min(count, list.Count - start));
            return list.ToArray();
        }

        private static string At(string[] list, int index)
        {
            return list != null && index < list.Length ? list[index] : null;
        }
    }
}
