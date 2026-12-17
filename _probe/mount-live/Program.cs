using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Mount;
using ArchiveMounter.Core.Vfs;

namespace ArchiveMounter.Live
{
    /// <summary>
    /// 真实 Dokan 挂载端到端验证：挂出盘符 → 用普通 File/Directory API 读写 → 卸载 → 校验改动。
    /// 用法：dotnet run --project _probe\mount-live -c Debug
    /// </summary>
    internal static class Program
    {
        private static int _pass;
        private static int _fail;

        private static void Check(bool ok, string name, string detail = null)
        {
            if (ok) { _pass++; Console.WriteLine("  PASS  " + name); }
            else { _fail++; Console.WriteLine("  FAIL  " + name + (detail == null ? "" : "  -> " + detail)); }
        }

        private static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length > 0 && args[0] == "probe") return await Probe.RunAsync(args);
            if (args.Length > 0 && args[0] == "index") return await IndexProbe.RunAsync(args);
            var sw = Stopwatch.StartNew();

            string root = Path.Combine(AppContext.BaseDirectory, "live-data");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.CreateDirectory(root);
            FileLog.Init(Path.Combine(root, "logs"), LogLevel.Debug);

            var probe = DokanMounter.Probe();
            Console.WriteLine("[0] " + probe.Message);
            Check(probe.Available, "Dokan 驱动可用", probe.Message);
            if (!probe.Available) return 2;

            string enginePath = args.Length > 0
                ? args[0]
                : SevenZipEngine.Detect(null, true,
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")));
            Check(enginePath != null, "定位 7z.exe", enginePath);
            if (enginePath == null) return 2;
            var engine = new SevenZipEngine(enginePath);

            // 造归档
            string payload = Path.Combine(root, "payload");
            Directory.CreateDirectory(Path.Combine(payload, "docs", "sub"));
            Directory.CreateDirectory(Path.Combine(payload, "中文 目录"));
            File.WriteAllText(Path.Combine(payload, "根文件.txt"), "root-file-content", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(payload, "docs", "readme.md"), new string('A', 5000), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(payload, "docs", "sub", "deep.txt"), "deep", new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(payload, "docs", "blob.bin"), Enumerable.Range(0, 70000).Select(i => (byte)(i * 31)).ToArray());
            File.WriteAllText(Path.Combine(payload, "中文 目录", "说明 文件.txt"), "中文内容", new UTF8Encoding(false));

            string zipPath = Path.Combine(root, "live.zip");
            var ra = await engine.RunAsync("a -tzip -y -bd " + SevenZipEngine.Q(zipPath) + " " + SevenZipEngine.Q(Path.Combine(payload, "*")));
            Check(ra.Success, "创建测试 zip", ra.Message);

            var settings = new AppSettings();
            string dataRoot = Path.Combine(root, "appdata");
            string sessionsDir = Path.Combine(dataRoot, "sessions");
            Directory.CreateDirectory(sessionsDir);

            var session = await SessionManager.OpenAsync(zipPath, dataRoot, sessionsDir, engine, settings, OpenChoice.LoadWithChanges);
            Check(session != null, "打开会话");
            // 与 App 的 MountService 一致：只有显式开启才可写，否则写类回调一律 AccessDenied
            session.Writable = true;

            char? letter = DokanMounter.FindFreeDriveLetter();
            Check(letter.HasValue, "找到空闲盘符", letter.ToString());
            if (!letter.HasValue) return 2;
            string mountPoint = letter.Value + ":\\";
            Console.WriteLine("      挂载点 " + mountPoint);

            var ops = new DokanArchiveOperations(session.FileSystem);
            var cts = new CancellationTokenSource();
            Exception mountErr = null;
            var mounted = new ManualResetEventSlim(false);
            var th = new Thread(() =>
            {
                mountErr = DokanMounter.MountBlocking(ops, letter.Value, mountPoint, false,
                    () => mounted.Set(), cts.Token);
            });
            th.IsBackground = true;
            th.Start();

            if (!mounted.Wait(TimeSpan.FromSeconds(20)))
            {
                Check(false, "挂载建立");
                return 3;
            }
            // 给驱动一点时间完成挂载
            await Task.Delay(1200);
            Check(Directory.Exists(mountPoint), "盘符可见", mountPoint);

            try
            {
                // ---------- 读 ----------
                Console.WriteLine("[1] 读取");
                var rootItems = Directory.GetFileSystemEntries(mountPoint);
                Check(rootItems.Length >= 3, "根目录列举", string.Join(" | ", rootItems.Select(Path.GetFileName)));
                Check(rootItems.Any(p => Path.GetFileName(p) == "根文件.txt"), "中文文件名可见");

                string readme = Path.Combine(mountPoint, "docs", "readme.md");
                Check(File.Exists(readme), "深层文件可见");
                string text = File.ReadAllText(readme);
                Check(text.Length == 5000 && text.All(c => c == 'A'), "文件内容正确", text.Length.ToString());

                string blob = Path.Combine(mountPoint, "docs", "blob.bin");
                var bytes = File.ReadAllBytes(blob);
                var expect = Enumerable.Range(0, 70000).Select(i => (byte)(i * 31)).ToArray();
                Check(bytes.Length == 70000 && bytes.SequenceEqual(expect), "二进制文件字节完全一致", bytes.Length.ToString());

                var fi = new FileInfo(blob);
                Check(fi.Length == 70000, "文件长度正确", fi.Length.ToString());

                string cn = Path.Combine(mountPoint, "中文 目录", "说明 文件.txt");
                Check(File.Exists(cn) && File.ReadAllText(cn) == "中文内容", "中文路径读写");

                // 分段读取（大偏移）
                using (var fs = new FileStream(blob, FileMode.Open, FileAccess.Read))
                {
                    fs.Seek(50000, SeekOrigin.Begin);
                    var buf = new byte[100];
                    int n = fs.Read(buf, 0, 100);
                    Check(n == 100 && buf[0] == expect[50000], "Seek 后读取", n.ToString());
                }

                // ---------- 写 ----------
                Console.WriteLine("[2] 写入");
                string newFile = Path.Combine(mountPoint, "新文件.txt");
                File.WriteAllText(newFile, "hello-dokan-2", new UTF8Encoding(false));
                Check(File.Exists(newFile), "新建文件");
                Check(File.ReadAllText(newFile) == "hello-dokan-2", "回读新文件");
                Check(session.FileSystem.Exists("新文件.txt"), "改动已落到 overlay");

                File.AppendAllText(newFile, "-appended");
                Check(File.ReadAllText(newFile) == "hello-dokan-2-appended", "追加写入");

                File.Move(newFile, Path.Combine(mountPoint, "重命名.txt"));
                Check(File.Exists(Path.Combine(mountPoint, "重命名.txt")) && !File.Exists(newFile), "重命名");

                string sub = Path.Combine(mountPoint, "新目录");
                Directory.CreateDirectory(sub);
                Check(Directory.Exists(sub), "创建目录");
                File.WriteAllText(Path.Combine(sub, "inner.txt"), "inner");
                Check(File.ReadAllText(Path.Combine(sub, "inner.txt")) == "inner", "目录内写文件");

                File.Delete(Path.Combine(sub, "inner.txt"));
                Check(!File.Exists(Path.Combine(sub, "inner.txt")), "删除文件");

                // 覆盖已有归档文件
                File.WriteAllText(readme, "REPLACED");
                Check(File.ReadAllText(readme) == "REPLACED", "覆盖归档内文件");

                // ---------- 挂载点信息 ----------
                Console.WriteLine("[3] 卷信息");
                var di = new DriveInfo(letter.Value.ToString());
                Check(di.IsReady, "驱动器就绪");
                Check(di.TotalSize > 0, "卷容量可读", di.TotalSize.ToString());
                Check(session.FileSystem.Journal.EffectiveCount > 0, "有未回写改动记录",
                    session.FileSystem.Journal.EffectiveCount.ToString());
            }
            catch (Exception ex)
            {
                Check(false, "挂载操作阶段异常", ex.GetType().Name + ": " + ex.Message);
            }

            // ---------- 卸载 ----------
            Console.WriteLine("[4] 卸载");
            cts.Cancel();
            bool joined = th.Join(TimeSpan.FromSeconds(20));
            Check(joined, "挂载线程已退出", joined ? "ok" : "超时");
            Check(mountErr == null, "挂载无异常", mountErr == null ? "ok" : mountErr.Message);
            await Task.Delay(500);
            Check(!Directory.Exists(mountPoint), "盘符已消失", mountPoint);

            session.MarkUnmounted();
            session.Dispose();

            Console.WriteLine();
            Console.WriteLine("结果: " + _pass + " 通过 / " + _fail + " 失败  用时 " + sw.ElapsedMilliseconds + "ms");
            return _fail == 0 ? 0 : 1;
        }
    }
}
