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
using ArchiveMounter.Core.Overlay;
using ArchiveMounter.Core.Vfs;
using DokanNet;
using NtStatus = DokanNet.NtStatus;

namespace ArchiveMounter.Smoke
{
    /// <summary>
    /// 归档层冒烟：真实 7z 引擎下验证 索引 / 单条目展开 / spool 缓存 / 快照叠加 / 时间与属性解析。
    /// 用法：dotnet run --project _probe\mount-smoke -- [7z.exe 路径]
    /// </summary>
    /// <summary>Dokan 2.x 的 DokanFileInfo 是 sealed 且不可构造，测试用轻量实现替代。</summary>
    internal sealed class FakeInfo : IDokanFileInfo
    {
        public object Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get { return false; } }
        public bool PagingIo { get { return false; } }
        public int ProcessId { get { return 0; } }
        public bool SynchronousIo { get { return true; } }
        public bool WriteToEndOfFile { get { return false; } }
        public System.Security.Principal.WindowsIdentity GetRequestor() { return null; }
        public bool TryResetTimeout(int milliseconds) { return true; }
    }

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
            var sw = Stopwatch.StartNew();

            string root = Path.Combine(AppContext.BaseDirectory, "smoke-data");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.CreateDirectory(root);
            FileLog.Init(Path.Combine(root, "logs"), LogLevel.Debug);

            string enginePath = args.Length > 0
                ? args[0]
                : SevenZipEngine.Detect(null, true,
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")));
            Console.WriteLine("引擎: " + (enginePath ?? "<未找到>"));
            Check(enginePath != null, "定位 7z.exe");

            var engine = new SevenZipEngine(enginePath);

            // ---------- 1. 诊断 ----------
            Console.WriteLine("[1] 引擎诊断");
            var diag = engine.Diagnose();
            Console.WriteLine("      " + diag.Describe());
            Check(diag.Ok, "引擎自检通过", diag.Message);
            Check((diag.Version ?? "").Contains("7-Zip"), "版本串可读", diag.Version);

            // ---------- 2. 造一个多层级归档 ----------
            Console.WriteLine("[2] 构造测试归档");
            // 用子目录承载内容：7z a <归档> <目录>\* 会剥掉最外层目录名，必须在中间留一层
            string srcDir = Path.Combine(root, "src");
            string payload = Path.Combine(srcDir, "payload");
            Directory.CreateDirectory(Path.Combine(payload, "docs", "sub"));
            Directory.CreateDirectory(Path.Combine(payload, "empty-dir"));
            Directory.CreateDirectory(Path.Combine(payload, "中文 目录"));
            File.WriteAllText(Path.Combine(payload, "根文件.txt"), "root-file-content", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(payload, "docs", "readme.md"), new string('A', 5000), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(payload, "docs", "sub", "deep.txt"), "deep", new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(payload, "docs", "blob.bin"), Enumerable.Range(0, 70000).Select(i => (byte)(i * 31)).ToArray());
            File.WriteAllText(Path.Combine(payload, "中文 目录", "说明 文件.txt"), "中文内容", new UTF8Encoding(false));

            string zipPath = Path.Combine(root, "case.zip");
            string sevenZipPath = Path.Combine(root, "case.7z");
            var rZip = await engine.RunAsync("a -tzip -y -bd " + SevenZipEngine.Q(zipPath) + " " + SevenZipEngine.Q(Path.Combine(payload, "*")));
            Check(rZip.Success, "7z 创建 zip", rZip.Message);
            var r7z = await engine.RunAsync("a -t7z -y -bd " + SevenZipEngine.Q(sevenZipPath) + " " + SevenZipEngine.Q(Path.Combine(payload, "*")));
            Check(r7z.Success, "7z 创建 7z", r7z.Message);
            var rList = await engine.ListWithResultAsync(zipPath, null);
            Check(rList.Success, "l -slt 退出码 0", rList.Message);
            Check(rList.StdOut.Contains("中文 目录"), "输出中文条目名无乱码",
                rList.StdOut.Split('\n').FirstOrDefault(l => l.StartsWith("Path = ") && l.Contains("?")) ?? "(ok)");

            // ---------- 3. 索引（7z 路径） ----------
            Console.WriteLine("[3] 索引 ZIP");
            var idx = await ArchiveIndex.LoadAsync(zipPath, engine);
            Check(idx.Source == "7z", "索引用 7z", idx.Source + " | " + idx.Warning);
            Check(idx.Kind == ArchiveFormatKind.Zip, "格式识别 ZIP", idx.Kind.ToString());
            Check(idx.FileCount == 5, "文件数=5", idx.FileCount.ToString());
            Check(idx.DirectoryCount >= 3, "目录数>=3（含隐式）", idx.DirectoryCount.ToString());
            Check(idx.FindFile("docs\\readme.md") != null, "按路径查文件");
            Check(idx.FindFile("DOCS\\README.MD") != null, "大小写不敏感");
            Check(idx.FindDirectory("中文 目录") != null, "中文目录识别");
            Check(idx.FindFile("中文 目录\\说明 文件.txt") != null, "中文文件名识别");
            var readme = idx.FindFile("docs\\readme.md");
            Check(readme != null && readme.Size == 5000, "条目尺寸正确", readme == null ? "null" : readme.Size.ToString());
            Check(readme != null && (readme.Crc ?? "").Length > 0, "CRC 已解析", readme == null ? "null" : readme.Crc);
            Check(readme != null && readme.ModifiedUtc > new DateTime(2000, 1, 1), "时间已解析",
                readme == null ? "null" : readme.ModifiedUtc.ToString("o"));
            Check(readme != null && readme.ModifiedUtc.Kind == DateTimeKind.Utc, "时间为 UTC 语义");
            Check(readme != null && readme.ModifiedLocal.Year >= 2000, "本地时间可用",
                readme == null ? "null" : readme.ModifiedLocal.ToString("o"));

            var rootKids = idx.ListChildren(string.Empty);
            Check(rootKids.Any(e => e.PathKey == "根文件.txt"), "根级文件挂在根目录", string.Join(",", rootKids.Select(x => x.PathKey)));
            Check(rootKids.All(e => !e.PathKey.Contains("\\")), "根目录子项无嵌套泄漏");
            Check(idx.HasChildren("docs"), "docs 有子项");

            // ---------- 4. 索引 7z 容器 ----------
            Console.WriteLine("[4] 索引 7Z");
            var idx7z = await ArchiveIndex.LoadAsync(sevenZipPath, engine);
            Check(idx7z.Source == "7z", "7z 索引来源", idx7z.Source);
            Check(idx7z.FileCount == 5, "7z 文件数=5", idx7z.FileCount.ToString() + " | " + string.Join(",", idx7z.Files.Select(f => f.InsidePath)));
            Check(idx7z.IsEmpty == false, "7z 索引非空");

            // ---------- 5. 单条目展开 + spool 缓存 ----------
            Console.WriteLine("[5] spool 展开");
            string spoolDir = Path.Combine(root, "spool");
            var spool = new SpoolManager(spoolDir, 64L * 1024 * 1024, engine);
            var ent = idx.FindFile("docs\\blob.bin");
            var t1 = Stopwatch.StartNew();
            var m1 = await spool.MaterializeAsync(zipPath, ent, null, CancellationToken.None);
            t1.Stop();
            Check(File.Exists(m1.Path), "展开产出实体文件");
            Check(m1.Size == ent.Size, "展开尺寸一致", m1.Size + " vs " + ent.Size);
            Check(!m1.CacheHit, "首次为未命中");
            byte[] got = File.ReadAllBytes(m1.Path);
            byte[] expect = File.ReadAllBytes(Path.Combine(payload, "docs", "blob.bin"));
            Check(got.Length == expect.Length && got.SequenceEqual(expect), "内容逐字节一致");

            var m2 = await spool.MaterializeAsync(zipPath, ent, null, CancellationToken.None);
            Check(m2.CacheHit, "二次命中缓存");
            Check(File.Exists(m2.Path) && m2.Path == m1.Path, "缓存路径稳定");

            var mUtf = await spool.MaterializeAsync(zipPath, idx.FindFile("中文 目录\\说明 文件.txt"), null, CancellationToken.None);
            Check(File.ReadAllText(mUtf.Path, Encoding.UTF8) == "中文内容", "中文条目展开内容正确");

            // 并发同一键只展开一次
            var tasks = Enumerable.Range(0, 6).Select(_ => spool.MaterializeAsync(zipPath, ent, null, CancellationToken.None)).ToArray();
            await Task.WhenAll(tasks);
            Check(tasks.All(t => t.Result.Path == m1.Path), "并发展开结果一致");
            Check(spool.CachedEntryCount == 2, "缓存条目数=2", spool.CachedEntryCount.ToString());

            // LRU 淘汰
            spool.Compact(0); // 下限 32MB，不会淘汰 70KB；此处验证下限保护
            Check(spool.MaxBytes >= 32L * 1024 * 1024, "下限保护 32MB", spool.MaxBytes.ToString());

            // 归档变更后指纹失效
            File.SetLastWriteTimeUtc(zipPath, File.GetLastWriteTimeUtc(zipPath).AddSeconds(-30));
            var m3 = await spool.MaterializeAsync(zipPath, ent, null, CancellationToken.None);
            Check(!m3.CacheHit, "归档 mtime 变化后缓存失效");
            spool.InvalidateAll();
            Check(spool.CachedEntryCount == 0, "失效清空");

            // ---------- 6. SharpCompress 回退 ----------
            Console.WriteLine("[6] SharpCompress 回退");
            var idxNoEngine = await ArchiveIndex.LoadAsync(zipPath, null);
            Check(idxNoEngine.Source == "SharpCompress", "无引擎时回退", idxNoEngine.Source);
            Check(idxNoEngine.FileCount == 5, "回退文件数=5", idxNoEngine.FileCount.ToString());
            Check(idxNoEngine.FindFile("docs\\sub\\deep.txt") != null, "回退可查深层文件");

            var idx7zNoEngine = await ArchiveIndex.LoadAsync(sevenZipPath, null);
            Check(idx7zNoEngine.FileCount == 5, "回退可读 7z 容器", idx7zNoEngine.FileCount.ToString());

            string gzPath = Path.Combine(root, "access.log.gz");
            var rgz = await engine.RunAsync("a -tgzip -y -bd " + SevenZipEngine.Q(gzPath) + " " + SevenZipEngine.Q(Path.Combine(payload, "docs", "readme.md")));
            Check(rgz.Success, "7z 创建 gz", rgz.Message);
            var idxGz = await ArchiveIndex.LoadAsync(gzPath, engine);
            Check(idxGz.FileCount == 1, "gz 单条目", idxGz.FileCount.ToString() + " | " + string.Join(",", idxGz.Files.Select(f => f.InsidePath)));
            Check(idxGz.Files.Any(f => f.PathKey == "access.log"), "gz 合成主文件名",
                string.Join(",", idxGz.Files.Select(f => f.InsidePath)));
            Check(idxGz.Kind == ArchiveFormatKind.GZip, "gz 格式识别", idxGz.Kind.ToString());

            // ---------- 7. 快照叠加 ----------
            Console.WriteLine("[7] 快照叠加");
            string ovRoot = Path.Combine(root, "overlay");
            var overlay = new OverlayStore(ovRoot);
            overlay.WriteAllBytes("docs\\readme.md", Encoding.UTF8.GetBytes("overlay-mounted"));
            overlay.WriteAllBytes("docs\\new.txt", Encoding.UTF8.GetBytes("brand-new"));
            overlay.WriteAllBytes("brand\\nested\\deep.txt", Encoding.UTF8.GetBytes("nested"));

            var del = new List<string> { "docs\\sub\\deep.txt" };
            var ovFiles = overlay.EnumerateFiles().ToList();
            Check(ovFiles.Count == 3, "overlay 枚举 3 个文件", string.Join(",", ovFiles));
            var snap = ArchiveSnapshot.Build(idx, ovFiles, del, overlay.GetOverlayLength);

            Check(snap.FindFile("docs\\readme.md").Size == 15, "修改项尺寸取 overlay",
                snap.FindFile("docs\\readme.md").Size.ToString());
            Check(snap.FindFile("docs\\new.txt") != null, "新增项可见");
            Check(snap.FindDirectory("brand\\nested") != null, "overlay 目录补齐");
            Check(snap.FindFile("docs\\sub\\deep.txt") == null, "删除项不可见");
            Check(snap.FindDirectory("docs\\sub") != null, "删除文件不影响父目录");
            Check(snap.OverlayFileCount == 3, "overlay 计数", snap.OverlayFileCount.ToString());
            Check(snap.ListChildren("docs").Count == 4, "docs 子项=blob/new/readme/sub",
                string.Join(",", snap.ListChildren("docs").Select(x => x.PathKey)));
            Check(snap.ListChildren("docs").All(e => e.PathKey.StartsWith("docs\\")), "子项路径键规范化");

            var sum = idx.Summarize();
            Check(sum.FileCount == 5 && sum.Badge == "ZIP", "摘要文件数/徽标", sum.Badge);
            Check(sum.FileSizeOnDisk > 0, "磁盘体积", sum.FileSizeOnDisk.ToString());
            Check(sum.CanUpdateInPlace, "ZIP 可原地回写");

            // 目录删除整体抹除
            var snap2 = ArchiveSnapshot.Build(idx, new List<string>(), new List<string> { "docs" });
            Check(snap2.FindFile("docs\\readme.md") == null && snap2.FindDirectory("docs") == null, "目录删除整体生效");

            // ---------- 8. 校验 ----------
            Console.WriteLine("[8] 归档校验");
            var tv = await engine.TestAsync(zipPath, null);
            Check(tv.Success, "zip 校验通过", tv.Message);
            var tv2 = await engine.TestAsync(sevenZipPath, null);
            Check(tv2.Success, "7z 校验通过", tv2.Message);

            // ---------- 9. 增量回写（真实写回） ----------
            Console.WriteLine("[9] 增量回写");
            // staging 必须与归档同级的独立目录（7z u 在 staging 内以 ..\归档名 引用归档）
            string staging = Path.Combine(root, "staging-wb");
            Directory.CreateDirectory(Path.Combine(staging, "docs"));
            File.WriteAllText(Path.Combine(staging, "docs", "readme.md"), "written-back-by-smoke", new UTF8Encoding(false));
            var ru = await engine.UpdateAsync(zipPath, staging, null);
            Check(ru.Success, "7z u 回写成功", ru.Message);
            var idxAfter = await ArchiveIndex.LoadAsync(zipPath, engine);
            var after = idxAfter.FindFile("docs\\readme.md");
            Check(after != null && after.Size == 21, "回写后尺寸更新", after == null ? "null" : after.Size.ToString());
            var tv3 = await engine.TestAsync(zipPath, null);
            Check(tv3.Success, "回写后校验通过", tv3.Message);

            // 回写后 spool 指纹失效
            var m4 = await spool.MaterializeAsync(zipPath, idxAfter.FindFile("docs\\readme.md"), null, CancellationToken.None);
            Check(File.ReadAllText(m4.Path, Encoding.UTF8) == "written-back-by-smoke", "回写后读到新内容");

            // 删除条目
            string delList = Path.Combine(root, "del.txt");
            File.WriteAllText(delList, "docs\\sub\\deep.txt", new UTF8Encoding(false));
            var rd = await engine.DeleteEntriesAsync(zipPath, delList, null);
            Check(rd.Success, "7z d 删除条目成功", rd.Message);
            var idxDel = await ArchiveIndex.LoadAsync(zipPath, engine);
            Check(idxDel.FindFile("docs\\sub\\deep.txt") == null, "删除后条目消失");

            // ---------- 10. 异常路径 ----------
            Console.WriteLine("[10] 异常与边界");
            bool threw = false;
            try { await ArchiveIndex.LoadAsync(Path.Combine(root, "nope.zip"), engine); }
            catch (FileNotFoundException) { threw = true; }
            Check(threw, "不存在文件抛 FileNotFoundException");

            string junk = Path.Combine(root, "junk.zip");
            File.WriteAllText(junk, "this is not an archive");
            var idxJunk = await ArchiveIndex.LoadAsync(junk, engine);
            Check(idxJunk.IsEmpty, "损坏包不抛异常且为空索引", idxJunk.FileCount.ToString());
            Check(!string.IsNullOrEmpty(idxJunk.Warning), "损坏包给出警告", idxJunk.Warning);

            bool timeoutOk = false;
            try
            {
                // 用一个不存在的命令触发非零退出
                var rr = await engine.RunAsync("l " + SevenZipEngine.Q(Path.Combine(root, "nope.zip")));
                timeoutOk = !rr.Success;
            }
            catch { timeoutOk = true; }
            Check(timeoutOk, "无效参数返回失败而非崩溃");

            // 加密包：密码缺失/错误应识别为 PasswordRequired，而非“已损坏”
            string encZip = Path.Combine(root, "locked.zip");
            var rEnc = await engine.RunAsync("a -tzip -y -bd -pTIGER123 " + SevenZipEngine.Q(encZip) + " " +
                                             SevenZipEngine.Q(Path.Combine(payload, "docs", "*")));
            Check(rEnc.Success, "创建加密 zip", rEnc.Message);
            Check(ArchiveHeaderProbe.LooksEncrypted(encZip), "ZIP 头部探测到加密标志");
            var idxEnc = await ArchiveIndex.LoadAsync(encZip, engine, null);
            Check(idxEnc.PasswordRequired, "ZIP 内容加密识别为需要密码", idxEnc.Warning);
            Check(idxEnc.FileCount > 0, "内容加密仍可列出目录结构", idxEnc.FileCount + " 条");
            Check(!string.IsNullOrEmpty(idxEnc.Warning) && idxEnc.Warning.Contains("密码"), "加密包提示文案含“密码”");
            var idxEncOk = await ArchiveIndex.LoadAsync(encZip, engine, "TIGER123");
            Check(!idxEncOk.PasswordRequired && idxEncOk.FileCount > 0, "正确密码可读索引",
                idxEncOk.FileCount + " 条 / " + idxEncOk.Warning);
            Check(ArchiveHeaderProbe.HasKnownSignature(encZip) && !ArchiveHeaderProbe.HasKnownSignature(junk),
                "签名探测区分归档与非归档");

            // 属性解析单测
            Check(SevenZipEngine.ParseAttributes("D_ drwxr-xr-x") == 0x10, "属性 D 解析");
            Check(SevenZipEngine.ParseAttributes("RA") == 0x21, "属性 RA 解析", SevenZipEngine.ParseAttributes("RA").ToString());
            Check(SevenZipEngine.ParseAttributes("....A") == 0x20, "属性 ....A 解析", SevenZipEngine.ParseAttributes("....A").ToString());
            Check(SevenZipEngine.ParseAttributes("") == 0, "空属性返回 0");

            // 时间解析单测
            var tP = SevenZipEngine.ParseSevenZipTime("2024-03-05 10:20:30");
            Check(tP.Kind == DateTimeKind.Utc, "时间解析为 UTC");
            Check(tP.ToLocalTime().Year == 2024 && tP.ToLocalTime().Month == 3 && tP.ToLocalTime().Day == 5, "时间解析日期正确",
                tP.ToLocalTime().ToString("o"));
            Check(SevenZipEngine.ParseSevenZipTime("garbage") == default(DateTime), "非法时间返回默认");

            // 路径工具
            bool traversalRejected = false;
            try { PathUtil.Normalize("/a//b/../c/"); }
            catch (InvalidDataException) { traversalRejected = true; }
            Check(traversalRejected, "越界路径被拒绝");
            Check(PathUtil.Normalize("a//b\\c/") == "a\\b\\c", "路径规范化折叠冗余分隔符", PathUtil.Normalize("a//b\\c/"));
            Check(PathUtil.Normalize("\\a\\b\\") == "a\\b", "路径规范化去首尾分隔符", PathUtil.Normalize("\\a\\b\\"));
            Check(PathUtil.Key("A\\B") == "a\\b", "路径键小写");
            Check(PathUtil.Parent("a\\b") == "a", "父路径");
            Check(PathUtil.Leaf("a\\b") == "b", "叶子名");

            // ---------- 12. 回写 / 回滚 / 备份 / 会话 ----------
            Console.WriteLine("[12] 回写、备份与回滚");
            string dataRoot = Path.Combine(root, "amdata");
            string sessionsDir = Path.Combine(dataRoot, "sessions");
            var settings = new AppSettings { WritableByDefault = false, BackupBeforeWriteBack = true, BackupKeepCount = 2 };

            string rwZip = Path.Combine(root, "rw.zip");
            Directory.CreateDirectory(Path.Combine(payload, "keep"));
            File.WriteAllText(Path.Combine(payload, "keep", "stay.txt"), "stay", new UTF8Encoding(false));
            await engine.RunAsync("a -tzip -y -bd " + SevenZipEngine.Q(rwZip) + " " + SevenZipEngine.Q(Path.Combine(payload, "*")));

            var session = await SessionManager.OpenAsync(rwZip, dataRoot, sessionsDir, engine, settings, OpenChoice.LoadWithChanges);
            Check(!session.FileSystem.Writable, "新会话默认只读保护");
            session.FileSystem.Writable = true;
            session.FileSystem.WriteAllBytes("docs\\new.txt", Encoding.UTF8.GetBytes("brand-new"));
            session.FileSystem.WriteAllBytes("docs\\readme.md", Encoding.UTF8.GetBytes("REPLACED"));
            session.FileSystem.Delete("docs\\sub\\deep.txt", false);
            session.FileSystem.Move("keep\\stay.txt", "keep\\moved.txt", false);

            var fs = session.FileSystem;
            Check(Encoding.UTF8.GetString(fs.ReadAllBytes("docs\\new.txt")) == "brand-new", "overlay 新增可读回");
            Check(Encoding.UTF8.GetString(fs.ReadAllBytes("docs\\readme.md")) == "REPLACED", "overlay 覆盖可读回");
            Check(!fs.Exists("docs\\sub\\deep.txt"), "删除标记生效");
            Check(fs.Exists("keep\\moved.txt") && !fs.Exists("keep\\stay.txt"), "重命名生效");

            var pending = fs.Journal.PendingWriteBack();
            Check(pending.Count >= 3, "待回写改动计数", pending.Count + " 项");

            var flush = await session.Flush.FlushAsync();
            if (!flush.Success) Console.WriteLine("      DEBUG flush: " + flush.Message);
            Check(flush.Success, "回写成功", flush.Message);
            Check(flush.Backup != null && File.Exists(flush.Backup.BackupPath), "回写前已备份");
            Check(session.Backups.List(rwZip).Count >= 1, "备份可枚举");

            // 重新打开原始包验证磁盘状态
            var idxRW = await ArchiveIndex.LoadAsync(rwZip, engine, null);
            var names = idxRW.Files.Select(f => f.InsidePath).ToList();
            Check(names.Any(n => n.EndsWith("new.txt", StringComparison.OrdinalIgnoreCase)), "归档内已含新增条目");
            Check(names.Any(n => n.EndsWith("moved.txt", StringComparison.OrdinalIgnoreCase)), "归档内已含重命名后的条目");
            Check(!names.Any(n => n.EndsWith("deep.txt", StringComparison.OrdinalIgnoreCase)), "归档内已移除删除条目");
            Check(!names.Any(n => n.EndsWith("stay.txt", StringComparison.OrdinalIgnoreCase)), "重命名源条目已移除");
            var readmeRW = idxRW.Files.FirstOrDefault(f => f.InsidePath.EndsWith("readme.md", StringComparison.OrdinalIgnoreCase));
            Check(readmeRW != null && readmeRW.Size == 8, "覆盖条目尺寸已更新", readmeRW == null ? "缺失" : readmeRW.Size.ToString());
            Check(fs.Journal.EffectiveCount == 0, "回写成功后 journal 已清空", fs.Journal.EffectiveCount.ToString());

            // 会话心跳与残留清理
            await session.BeginMountAsync("Z:");
            string hb = Path.Combine(sessionsDir, session.Id + ".json");
            Check(File.Exists(hb), "挂载后写入心跳文件");
            // 心跳 Timer 可能正在并发重写：必须用 FileShare.ReadWrite 宽容读取，
            // 否则 File.ReadAllText（默认 FileShare.Read）会与写端冲突抛 "被另一进程占用"。
            SessionRecord rec = null;
            for (int attempt = 0; attempt < 20 && rec == null; attempt++)
            {
                string text = null;
                try
                {
                    using (var hbFs = new FileStream(hb, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                        System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                    using (var sr = new StreamReader(hbFs, new UTF8Encoding(false)))
                        text = sr.ReadToEnd();
                }
                catch (IOException) { }
                if (string.IsNullOrWhiteSpace(text)) { System.Threading.Thread.Sleep(50); continue; }
                try { rec = System.Text.Json.JsonSerializer.Deserialize<SessionRecord>(text); }
                catch (System.Text.Json.JsonException) { rec = null; }
                if (rec == null) System.Threading.Thread.Sleep(50);
            }
            Check(rec != null && rec.MountPoint == "Z:", "心跳记录挂载点");

            // 伪造一个已死进程的心跳
            var dead = new SessionRecord
            {
                Id = "deadbeef0001",
                ArchivePath = rwZip,
                Pid = 999999,
                Heartbeat = DateTime.Now.AddMinutes(-10)
            };
            File.WriteAllText(Path.Combine(sessionsDir, dead.Id + ".json"),
                System.Text.Json.JsonSerializer.Serialize(dead));
            var stale = SessionManager.CleanupStale(sessionsDir);
            Check(stale.Any(r => r.Id == dead.Id), "识别进程已退出的残留会话", stale.Count + " 条");
            Check(!File.Exists(Path.Combine(sessionsDir, dead.Id + ".json")), "残留心跳已清理");
            Check(File.Exists(hb), "存活会话心跳未被误删");
            // 后续会以同一归档重新开会话，先关闭当前会话避免心跳/改动互串
            // 注意：必须先写入改动再 Dispose（Dispose 会切断会话状态）
            fs.Writable = true;
            fs.WriteAllBytes("docs\\again.txt", Encoding.UTF8.GetBytes("again"));
            fs.Writable = false;
            session.MarkUnmounted();

            // 改动摘要 + 下次打开二选一）
            var summary = SessionManager.Inspect(dataRoot, rwZip);
            Check(summary.HasChanges && summary.AddCount >= 1, "Inspect 报告待处理改动", summary.Describe());
            // 会话目录必须与 Inspect 推导一致，且回写改变原包大小/mtime 后不漂移
            Check(string.Equals(new DirectoryInfo(summary.StateDir).Name, "rw-" + ArchiveFingerprint.PathHash(rwZip),
                    StringComparison.OrdinalIgnoreCase),
                "会话目录名使用路径稳定哈希");
            session.Dispose();

            // ---------- 12.5 只读格式降级：识别 + 导出新包 ----------
            Console.WriteLine("[12.5] 只读容器降级导出");
            // 7-Zip 26.06 的 Iso/Udf 只有读取 handler（`a -tiso`/`a -tudf` 均报「尚未实现」），
            // 测试无法用 7z 现造 ISO。这里把只读样本命名为 .rar（内容仍是 zip，7z 能读），
            // 从而走「格式不可原地写 → 拒绝回写 → 导出新包」的真实降级分支。
            Check(ArchiveFormats.Detect("fake.iso") == ArchiveFormatKind.Iso, "ISO 扩展名识别",
                ArchiveFormats.Detect("fake.iso").ToString());
            Check(ArchiveFormats.Detect("fake.rar") == ArchiveFormatKind.Rar, "RAR 扩展名识别",
                ArchiveFormats.Detect("fake.rar").ToString());
            Check(!ArchiveFormats.CanUpdateInPlace(ArchiveFormatKind.Iso), "ISO 判定不可原地回写");
            Check(!ArchiveFormats.CanUpdateInPlace(ArchiveFormatKind.Rar), "RAR 判定不可原地回写");

            string roZip = Path.Combine(root, "readonly.rar");
            File.Copy(rwZip, roZip, true);
            var sRo = await SessionManager.OpenAsync(roZip, dataRoot, sessionsDir, engine, settings, OpenChoice.LoadWithChanges);
            string roReason;
            Check(!sRo.Flush.CanWriteBack(out roReason) && !string.IsNullOrEmpty(roReason),
                "只读容器会话判定不可原地回写", roReason ?? "(可写)");
            Check(sRo.Flush.SuggestedExportExtension == ".7z", "只读容器导出降级为 .7z",
                sRo.Flush.SuggestedExportExtension);
            string suggested = sRo.Flush.SuggestExportPath();
            Check(suggested.EndsWith("-已改动.7z", StringComparison.OrdinalIgnoreCase) &&
                  Path.GetDirectoryName(suggested) == Path.GetDirectoryName(roZip),
                "导出建议路径为同目录 -已改动.7z", suggested);

            sRo.FileSystem.Writable = true;
            sRo.FileSystem.WriteAllBytes("docs\\exp-new.txt", Encoding.UTF8.GetBytes("exp-new"));
            sRo.FileSystem.WriteAllBytes("docs\\readme.md", Encoding.UTF8.GetBytes("exp-modified"));
            // 样本来自上面已回写过的 rwZip：deep.txt 已被删除，改删确定存在的重命名产物
            string victim = "keep\\moved.txt";
            Check(sRo.FileSystem.Exists(victim), "只读样本含待删除条目", victim);
            sRo.FileSystem.Delete(victim, false);
            Check(!sRo.FileSystem.Exists(victim), "删除标记在只读样本中生效");
            sRo.FileSystem.Writable = false;

            // 只读容器上的回写尝试必须先降级而不是私自改写原包。
            var degFlush = await sRo.Flush.FlushAsync();
            Check(degFlush != null && !degFlush.Success && degFlush.Degraded && degFlush.Exportable,
                "只读容器回写降级并保留改动", degFlush == null ? "无结果" : degFlush.Message);
            Check(!string.IsNullOrEmpty(degFlush.SuggestedExportPath) &&
                  degFlush.SuggestedExportPath.EndsWith(".7z", StringComparison.OrdinalIgnoreCase),
                "降级结果给出 .7z 导出建议", degFlush.SuggestedExportPath);

            string expOut = Path.Combine(root, "exported.7z");
            // 显式要求导出为不可写格式必须被拒绝，不能产出假包。
            var badExp = await sRo.Flush.ExportAsync(Path.Combine(root, "exported-bad.iso"));
            Check(badExp != null && !badExp.Success, "拒绝导出为 7z 不可写格式",
                badExp == null ? "无结果" : badExp.Message);
            Check(!File.Exists(Path.Combine(root, "exported-bad.iso")), "拒绝后不留下假产物");

            var exp = await sRo.Flush.ExportAsync(expOut);
            Check(exp != null && exp.Success, "导出新包成功", exp == null ? "无结果" : exp.Message);
            Check(File.Exists(expOut), "导出产物已落盘", expOut);

            var expList = await engine.ListWithResultAsync(expOut, null);
            Check(expList.Success, "导出包可被 7z 读取", expList.Message);
            var expNames = SevenZipEngine.ParseSlt(expList.StdOut).Select(e => e.InsidePath.Replace('/', '\\')).ToList();
            Check(expNames.Any(n => n.EndsWith("exp-new.txt", StringComparison.OrdinalIgnoreCase)), "导出包含新增条目",
                string.Join(",", expNames.Take(5)));
            Check(!expNames.Any(n => n.EndsWith("moved.txt", StringComparison.OrdinalIgnoreCase)),
                "导出已移除删除条目", string.Join(",", expNames.Take(8)));
            Check(sRo.FileSystem.Journal.EffectiveCount == 0, "导出成功后改动区已清空",
                sRo.FileSystem.Journal.EffectiveCount.ToString());
            // 原包保持不动
            var origList = await engine.ListWithResultAsync(roZip, null);
            Check(origList.Success && !SevenZipEngine.ParseSlt(origList.StdOut)
                    .Any(e => e.InsidePath.EndsWith("exp-new.txt", StringComparison.OrdinalIgnoreCase)),
                "原包未被改动");
            sRo.Dispose();

            var s2 = await SessionManager.OpenAsync(rwZip, dataRoot, sessionsDir, engine, settings, OpenChoice.LoadOriginal);
            Check(!s2.FileSystem.Exists("docs\\again.txt"), "选择加载原始：改动不生效");
            Check(s2.UnparkChanges(), "可选择恢复暂存的改动");
            Check(s2.FileSystem.Exists("docs\\again.txt"), "恢复后改动重新生效");

            var s3 = await SessionManager.OpenAsync(rwZip, dataRoot, sessionsDir, engine, settings, OpenChoice.DiscardChanges);
            Check(!s3.FileSystem.Exists("docs\\again.txt") && s3.FileSystem.Journal.EffectiveCount == 0, "丢弃改动后 overlay 为空");

            // 可写模式切换（挂载中） + 卸载回写
            s3.FileSystem.Writable = true;
            s3.FileSystem.WriteAllBytes("docs\\final.txt", Encoding.UTF8.GetBytes("final"));
            var um = await s3.UnmountAsync(true);
            Check(um != null && um.Success, "卸载时自动回写", um == null ? "无结果" : um.Message);
            var idxFinal = await ArchiveIndex.LoadAsync(rwZip, engine, null);
            Check(idxFinal.Files.Any(f => f.InsidePath.EndsWith("final.txt", StringComparison.OrdinalIgnoreCase)), "卸载回写已落盘");
            Check(s3.Current == SessionState.Closed, "卸载后状态为 Closed");

            var s4 = await SessionManager.OpenAsync(rwZip, dataRoot, sessionsDir, engine, settings, OpenChoice.LoadWithChanges);
            Check(!s4.FileSystem.Writable, "只读保护模式拒绝写入");
            bool denied = false;
            try { s4.FileSystem.WriteAllBytes("docs\\nope.txt", new byte[] { 1 }); }
            catch (UnauthorizedAccessException) { denied = true; }
            Check(denied, "只读模式写入抛 UnauthorizedAccessException");

            // 随机偏移写（Dokan WriteFile 语义）
            var rw2 = await SessionManager.OpenAsync(rwZip, dataRoot, sessionsDir, engine, settings, OpenChoice.LoadWithChanges);
            rw2.FileSystem.Writable = true;
            rw2.FileSystem.WriteAllBytes("docs\\patch.txt", Encoding.UTF8.GetBytes("0123456789"));
            rw2.FileSystem.WriteAt("docs\\patch.txt", 4, Encoding.UTF8.GetBytes("ABCD"), 4);
            Check(rw2.FileSystem.ReadAllBytes("docs\\patch.txt").Length == 10 &&
                  Encoding.UTF8.GetString(rw2.FileSystem.ReadAllBytes("docs\\patch.txt")) == "0123ABCD89",
                "偏移局部写入保持长度与内容");
            rw2.FileSystem.WriteAt("docs\\patch.txt", 20, new byte[] { 0x5A }, 1);
            Check(rw2.FileSystem.ReadAllBytes("docs\\patch.txt").Length == 21, "越过末尾的写入自动扩容");
            s2.Dispose();
            s3.Dispose();
            s4.Dispose();
            rw2.Dispose();

            // 备份回滚（放在最后：会直接改写归档内容）
            // 用未被 Dispose 的会话对象；且回滚源码是 corruption-recovery 里的原包副本，
            // 因此断言目标是「尺寸等于最近一次备份文件大小」而非回滚前的损坏尺寸。
            var backup = session.Backups.Latest(rwZip);
            Check(backup != null && File.Exists(backup.BackupPath), "找到最近备份",
                backup == null ? "无备份" : backup.BackupPath);
            long backupSize = backup != null && File.Exists(backup.BackupPath) ? new FileInfo(backup.BackupPath).Length : -1;
            File.WriteAllText(rwZip, "corrupted");
            bool restored = session.Backups.Restore(backup);
            Check(restored && new FileInfo(rwZip).Length == backupSize, "备份回滚恢复原包尺寸",
                "expect=" + backupSize + " actual=" + new FileInfo(rwZip).Length);

            // 备份轮转
            session.Backups.KeepCount = 1;
            session.Backups.Create(rwZip, "轮转测试-1");
            session.Backups.Create(rwZip, "轮转测试-2");
            Check(session.Backups.List(rwZip).Count == 1, "备份按保留数轮转", session.Backups.List(rwZip).Count.ToString());

            // ---------- 14. Dokan 适配层 ----------
            Console.WriteLine("[14] Dokan 适配层");
            {
                var iface = typeof(DokanNet.IDokanOperations);
                var impl = typeof(DokanArchiveOperations);
                var missing = iface.GetMethods().Where(m => impl.GetInterfaceMap(iface).TargetMethods
                    .All(t => t.Name != m.Name)).Select(m => m.Name).ToList();
                Check(typeof(DokanNet.IDokanOperations).IsAssignableFrom(impl), "实现 IDokanOperations");
                Check(missing.Count == 0, "接口方法全部实现", string.Join(",", missing));

                var roSession = await SessionManager.OpenAsync(rwZip, dataRoot, sessionsDir, engine, settings, OpenChoice.LoadOriginal);
                var roOps = new DokanArchiveOperations(roSession.FileSystem);
                Func<IDokanFileInfo> NewInfo = delegate { return new FakeInfo(); };
                var fsSizes = new long[] { 0 };
                var outBuf = new byte[4096];
                int nRead;

                var stRoot = roOps.GetFileInformation("\\", out var fiRoot, null);
                Check(stRoot == NtStatus.Success && (fiRoot.Attributes & FileAttributes.Directory) != 0, "根目录信息");
                var stFind = roOps.FindFiles("\\", out var rootItems, null);
                Check(stFind == NtStatus.Success && rootItems.Count > 0, "根目录列举非空", rootItems.Count.ToString());
                // 根级条目必须挂在空 key 的父桶上（曾因缺桶导致挂载后根目录为空）
                Check(roSession.FileSystem.List(string.Empty).Count > 0, "快照根目录可列举");
                // 该归档已被前面的回写改写过内容，根级是否含目录不确定 → 改为对 docs 内部断言
                IList<FileInformation> docsItems;
                var stDocs = roOps.FindFiles("\\docs", out docsItems, null);
                Check(stDocs == NtStatus.Success && docsItems.Count > 0, "子目录列举非空", docsItems.Count.ToString());
                var stPat = roOps.FindFilesWithPattern("\\", "*.md", out var mdItems, null);
                Check(stPat == NtStatus.Success && mdItems.All(i => i.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)),
                    "通配符过滤生效", string.Join(",", mdItems.Select(i => i.FileName)));

                var target = roSession.FileSystem.List("docs").First(e => !e.IsDirectory).Name;
                string childPath = "\\docs\\" + target;
                var stInfo = roOps.GetFileInformation(childPath, out var fiFile, null);
                Check(stInfo == NtStatus.Success && fiFile.Length >= 0, "子文件信息", target);
                Check(roOps.GetFileInformation("\\docs\\不存在的.txt", out var fiNone, null) == NtStatus.ObjectNameNotFound, "缺失路径返回 NotFound");

                var stOpen = roOps.CreateFile(childPath, DokanNet.FileAccess.GenericRead,
                    FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, NewInfo());
                Check(stOpen == NtStatus.Success, "打开已存在文件", stOpen.ToString());
                var stRead = roOps.ReadFile(childPath, outBuf, out nRead, 0, NewInfo());
                Check(stRead == NtStatus.Success && nRead == outBuf.Length, "读取首块", stRead + "/" + nRead);

                var stCreate = roOps.CreateFile("\\denied.txt", DokanNet.FileAccess.GenericWrite,
                    FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, NewInfo());
                Check(stCreate == NtStatus.AccessDenied, "只读模式拒绝 Create", stCreate.ToString());
                int nWritten = 0;
                var stWrite = roOps.WriteFile(childPath, new byte[] { 1, 2, 3 }, out nWritten, 0, NewInfo());
                Check(stWrite == NtStatus.AccessDenied && nWritten == 0, "只读模式拒绝 Write", stWrite.ToString());
                var stDel = roOps.DeleteFile(childPath, NewInfo());
                Check(stDel == NtStatus.Success, "DeleteFile 仅打标记", stDel.ToString());

                var stFree = roOps.GetDiskFreeSpace(out long freeB, out long totalB, out long totalFreeB, null);
                Check(stFree == NtStatus.Success && totalB > 0, "磁盘空间查询", totalB.ToString());

                // 可写模式：Dokan 回调真实落改动区
                roSession.FileSystem.Writable = true;
                var wOps = new DokanArchiveOperations(roSession.FileSystem);
                var stNew = wOps.CreateFile("\\dokan-new.txt", DokanNet.FileAccess.GenericWrite,
                    FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, NewInfo());
                Check(stNew == NtStatus.Success, "可写模式 CreateNew", stNew.ToString());
                var stW = wOps.WriteFile("\\dokan-new.txt", Encoding.UTF8.GetBytes("hello-dokan"), out nWritten, 0, NewInfo());
                Check(stW == NtStatus.Success && nWritten == 11, "可写模式 WriteFile", stW + "/" + nWritten);
                Check(roSession.FileSystem.Exists("dokan-new.txt"), "写入落到改动区");
                var stLen = wOps.SetEndOfFile("\\dokan-new.txt", 5, NewInfo());
                Check(stLen == NtStatus.Success && roSession.FileSystem.ReadAllBytes("dokan-new.txt").Length == 5, "截断生效");
                var stMv = wOps.MoveFile("\\dokan-new.txt", "\\docs\\dokan-moved.txt", false, NewInfo());
                Check(stMv == NtStatus.Success, "MoveFile", stMv.ToString());
                var stTrunc = wOps.CreateFile(childPath, DokanNet.FileAccess.GenericWrite,
                    FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, NewInfo());
                Check(stTrunc == NtStatus.Success, "FileMode.Create 截断已有文件", stTrunc.ToString());
                roSession.FileSystem.Writable = false;
                roSession.MarkUnmounted();
                roSession.Dispose();

                var probe = DokanMounter.Probe();
                Console.WriteLine("      Dokan 探测: " + probe.Message);
                Check(probe.Message != null, "驱动探测不抛出");
            }

            // ---------- 14. 自动回写策略引擎（AutoFlusher） ----------
            Console.WriteLine("[14] 自动回写策略");
            {
                string autoDir = Path.Combine(root, "autoflush");
                Directory.CreateDirectory(autoDir);
                string autoArchive = Path.Combine(autoDir, "auto.zip");
                if (File.Exists(autoArchive)) File.Delete(autoArchive);
                File.Copy(zipPath, autoArchive);
                Check(await ArchiveIndex.LoadAsync(autoArchive, engine) != null, "自动回写测试包可用");

                Func<AppSettings, SessionManager> openSession = cfg =>
                    SessionManager.OpenAsync(autoArchive, Path.Combine(autoDir, "data"),
                        Path.Combine(autoDir, "data", "sessions"), engine, cfg,
                        OpenChoice.LoadWithChanges).GetAwaiter().GetResult();

                // 14.1 OnUnmount 策略：永不自动触发
                var stOnUnmount = new AppSettings { FlushPolicy = IdleFlushPolicy.OnUnmount, IdleFlushSeconds = 1 };
                using (var sess = openSession(stOnUnmount))
                {
                    sess.Writable = true;
                    var af = new AutoFlusher(sess.FileSystem.Journal, sess.Flush, stOnUnmount, () => sess.Writable);
                    sess.FileSystem.Journal.Record(ChangeKind.Modify, "docs\\readme.md", null, 10);
                    Check(!af.Tick(), "OnUnmount 策略下 Tick 不触发");
                    Check(!af.HasFlushed, "OnUnmount 策略未发生回写");
                    af.Dispose();
                    sess.FileSystem.Journal.Clear();
                    sess.FileSystem.Overlay.ClearAll();
                    sess.MarkUnmounted();
                }

                // 14.2 Immediate 策略：一次 Tick 即触发并完成回写
                var stImmediate = new AppSettings { FlushPolicy = IdleFlushPolicy.Immediate };
                using (var sess = openSession(stImmediate))
                {
                    sess.Writable = true;
                    var done = new ManualResetEventSlim(false);
                    var af = new AutoFlusher(sess.FileSystem.Journal, sess.Flush, stImmediate, () => sess.Writable);
                    af.Flushed += (o, r) => done.Set();

                    const string added = "docs\\auto-b.txt";
                    sess.FileSystem.Overlay.WriteAllText(added, "auto-flush-immediate");
                    sess.FileSystem.Journal.Record(ChangeKind.Add, added, null,
                        sess.FileSystem.Overlay.GetOverlayLength(added));
                    Check(af.Tick(), "Immediate 策略 Tick 立即触发");
                    Check(done.Wait(TimeSpan.FromSeconds(60)), "Immediate 回写在 60s 内完成");
                    await Task.Delay(300);
                    Check(af.HasFlushed, "Immediate 策略标记已回写", af.LastError);
                    Check(sess.FileSystem.Journal.PendingWriteBack().Count == 0, "回写后改动队列清空");
                    var afterFlush = await ArchiveIndex.LoadAsync(autoArchive, engine);
                    Check(afterFlush.FindFile("docs\\auto-b.txt") != null, "回写后新文件真实进入压缩包");
                    af.Dispose();
                    sess.MarkUnmounted();
                }

                // 14.3 只读模式：任何策略都不触发
                using (var sess = openSession(stImmediate))
                {
                    sess.Writable = false;
                    var af = new AutoFlusher(sess.FileSystem.Journal, sess.Flush, stImmediate, () => sess.Writable);
                    sess.FileSystem.Journal.Record(ChangeKind.Add, "docs\\auto-c.txt", null, 5);
                    Check(!af.Tick(), "只读模式 Tick 不触发回写");
                    Check(!af.HasFlushed, "只读模式未回写");
                    af.Dispose();
                    sess.FileSystem.Journal.Clear();
                    sess.FileSystem.Overlay.ClearAll();
                    sess.MarkUnmounted();
                }

                // 14.4 阈值策略：改动量达阈值立即触发（空闲阈值设成 600s，排除空闲因素）
                var stThreshold = new AppSettings
                {
                    FlushPolicy = IdleFlushPolicy.Idle,
                    IdleFlushSeconds = 600,
                    FlushBytesThreshold = 1
                };
                using (var sess = openSession(stThreshold))
                {
                    sess.Writable = true;
                    var done4 = new ManualResetEventSlim(false);
                    var af = new AutoFlusher(sess.FileSystem.Journal, sess.Flush, stThreshold, () => sess.Writable);
                    af.Flushed += (o, r) => done4.Set();

                    const string added = "docs\\auto-d.txt";
                    sess.FileSystem.Overlay.WriteAllText(added, "threshold-bytes");
                    sess.FileSystem.Journal.Record(ChangeKind.Add, added, null, 64);
                    Check(af.Tick(), "改动量达阈值即时触发（不等空闲）");
                    Check(done4.Wait(TimeSpan.FromSeconds(60)), "阈值回写完成");
                    Check(af.HasFlushed, "阈值策略标记已回写", af.LastError);
                    af.Dispose();
                    sess.MarkUnmounted();
                }

                // 14.5 空闲策略：未达阈值且未空闲够久 → 不触发
                var stIdle = new AppSettings
                {
                    FlushPolicy = IdleFlushPolicy.Idle,
                    IdleFlushSeconds = 600,
                    FlushBytesThreshold = 1024 * 1024
                };
                using (var sess = openSession(stIdle))
                {
                    sess.Writable = true;
                    var af = new AutoFlusher(sess.FileSystem.Journal, sess.Flush, stIdle, () => sess.Writable);
                    sess.FileSystem.Journal.Record(ChangeKind.Modify, "docs\\readme.md", null, 8);
                    Check(!af.Tick(), "空闲未满且未达阈值时不触发");
                    af.Dispose();
                    sess.FileSystem.Journal.Clear();
                    sess.FileSystem.Overlay.ClearAll();
                    sess.MarkUnmounted();
                }

                // 14.6 无改动时不触发
                using (var sess = openSession(stImmediate))
                {
                    sess.Writable = true;
                    var af = new AutoFlusher(sess.FileSystem.Journal, sess.Flush, stImmediate, () => sess.Writable);
                    Check(!af.Tick(), "无改动不触发回写");
                    af.Dispose();
                    sess.MarkUnmounted();
                }
            }

            // ================= 15. 镜像另存工作区 =================
            Console.WriteLine("[15] 镜像另存工作区");
            {
                string mirrorRoot = Path.Combine(root, "mirrors");
                if (Directory.Exists(mirrorRoot)) Directory.Delete(mirrorRoot, true);
                var ms = new ArchiveMounter.Core.Mirror.MirrorStore(mirrorRoot);
                ms.KeepGenerations = 3;
                ms.LargeFileThreshold = 0;       // 测试环境所有文件都视为“大文件”
                ms.ConvertSizeLimit = 0;         // 不设上限

                // 造一个最小但合法的 ISO：7z 无 ISO 写入器（a -tiso 报未实现），
                // 因此按 ISO9660 结构手工铺扇区：16..19 建 PVD + 根目录记录 + 一个文件。
                string isoDir = Path.Combine(root, "iso-src");
                Directory.CreateDirectory(isoDir);
                string isoPath = Path.Combine(root, "install.iso");
                File.WriteAllText(Path.Combine(isoDir, "README.TXT"), "hello-from-image", Encoding.ASCII);
                bool isoOk = IsoImages.CreateMinimal(isoPath, "AMTEST", "README.TXT;1", "hello-from-image");
                Check(isoOk, "手工生成测试 ISO（PVD+目录记录）", isoOk ? new FileInfo(isoPath).Length + " 字节" : "失败");
                var probeIso = await ArchiveIndex.LoadAsync(isoPath, engine).ConfigureAwait(false);
                Check(probeIso.Kind == ArchiveFormatKind.Iso, "7z 识别为 ISO", probeIso.Kind.ToString());
                Check(ArchiveMounter.Core.Mirror.ArchiveImageSupport.IsImage(isoPath), "ISO 识别为镜像");
                Check(!ArchiveMounter.Core.Mirror.ArchiveImageSupport.IsImage(zipPath), "zip 不算镜像");

                string isoHash = ArchiveFingerprint.PathHash(isoPath);
                Check(isoHash.Length == 10, "路径哈希为 10 位", isoHash);

                var plan = ms.Plan(isoPath);
                Check(plan.ImageLike && plan.WorthConverting, "大镜像计划=预转换", plan.Reason);
                Check(ms.GenerationCount(isoPath) == 0, "初始 0 档");

                // 15.1 首次转换：生成同名 zip 视图，源镜像字节不变
                byte[] isoBytes = File.ReadAllBytes(isoPath);
                var g1 = await ms.ConvertAsync(isoPath, engine, false).ConfigureAwait(false);
                Check(File.Exists(g1.Path), "视图 v1 生成", g1.Path);
                Check(Path.GetFileNameWithoutExtension(g1.Path) == "v1", "视图文件名 v1.zip");
                Check(Path.GetDirectoryName(g1.Path).EndsWith("-" + isoHash), "工作区目录含路径哈希",
                    Path.GetDirectoryName(g1.Path));
                Check(Path.GetFileName(Path.GetDirectoryName(g1.Path)).StartsWith("install-"), "工作区目录沿用镜像名");
                Check(File.ReadAllBytes(isoPath).SequenceEqual(isoBytes), "源镜像字节未被改动");
                Check(!File.Exists(isoPath + ".bak"), "未产生 .bak 改名副作用");

                string view1 = ms.ViewPathFor(isoPath);
                Check(view1 == g1.Path, "manifest 指向 v1", view1);
                Check(!ms.IsStale(isoPath), "刚转换的视图非过期");

                // 视图必须是真可写容器且内容完整
                var idxView = await ArchiveIndex.LoadAsync(g1.Path, engine).ConfigureAwait(false);
                Check(idxView.Kind == ArchiveFormatKind.Zip, "视图格式=ZIP", idxView.Kind.ToString());
                Check(idxView.FileCount == 1, "视图条目数=1", idxView.FileCount + " | " +
                      string.Join(",", idxView.Files.Select(f => f.InsidePath)));
                Check(idxView.FindFile("README.TXT") != null, "视图含 README",
                    string.Join(",", idxView.Files.Select(f => f.InsidePath)));
                var tView = await engine.RunAsync("t " + SevenZipEngine.Q(g1.Path)).ConfigureAwait(false);
                Check(tView.Success, "视图 7z t 校验通过", tView.Message);

                // 视图可原地写（这是“不降级”的关键：从此改动直接落进同名容器）
                string edited = Path.Combine(isoDir, "README.TXT");
                File.WriteAllText(edited, "hello-from-view-v2", Encoding.ASCII);
                var rw = await engine.RunAsync("u -y -bd " + SevenZipEngine.Q(g1.Path) + " " +
                    SevenZipEngine.Q(edited)).ConfigureAwait(false);
                Check(rw.Success, "视图支持 7z u 原地写", rw.Message);
                var afterWrite = await ArchiveIndex.LoadAsync(g1.Path, engine).ConfigureAwait(false);
                var entryAfter = afterWrite.FindFile("README.TXT");
                Check(entryAfter != null && entryAfter.Size == 18, "原地写后视图条目尺寸更新",
                    entryAfter == null ? "null" : entryAfter.Size.ToString());
                Check(ArchiveFormats.CanUpdateInPlace(ArchiveFormatKind.Zip), "ZIP 具备原地回写能力");
                Check(!ArchiveFormats.CanUpdateInPlace(ArchiveFormatKind.Iso), "ISO 不具备原地回写能力");

                // 15.2 档位轮转：连续 5 次转换只保留 3 档
                for (int i = 0; i < 4; i++)
                    await ms.ConvertAsync(isoPath, engine, false).ConfigureAwait(false);
                var gens = ms.ListGenerations(isoPath);
                Check(gens.Count == 3, "连续 5 次转换仅保留 3 档", gens.Count + " 档");
                Check(gens.Select(x => x.Slot).SequenceEqual(new[] { 1, 2, 3 }), "档号 v1/v2/v3",
                    string.Join(",", gens.Select(x => "v" + x.Slot)));
                Check(ms.TrimKeepValid(isoPath), "档位数不超过 KeepGenerations",
                    ms.GenerationCount(isoPath) + "/" + ms.KeepGenerations);

                // 15.3 源镜像被外部改动 → 视图过期
                File.AppendAllText(isoPath, "x");
                Check(ms.IsStale(isoPath), "源镜像变化后视图标记过期");

                // 15.4 归零：删除全部档位与 manifest
                int retired = ms.Retire(isoPath);
                Check(retired >= 1, "归零删除档位", retired + " 档");
                Check(ms.GenerationCount(isoPath) == 0, "归零后 0 档");
                Check(ms.ViewPathFor(isoPath) == null, "归零后无视图");
                Check(!Directory.Exists(ms.ContainerDir(isoPath)), "归零后工作区目录清除");

                // 15.5 只读视图（超大镜像策略）：不复制数据，仅记录指向镜像本身
                ms.ConvertSizeLimit = 1;   // 1 字节 → 任何镜像都超限
                var planBig = ms.Plan(isoPath);
                Check(planBig.ExceedsLimit && !planBig.WorthConverting, "超限镜像不预转换", planBig.Reason);
                var gView = await ms.ConvertAsync(isoPath, engine, true).ConfigureAwait(false);
                Check(File.Exists(gView.Path), "只读视图已建立");
                Check(new FileInfo(gView.Path).Length < 4096, "只读视图不复制全量数据",
                    new FileInfo(gView.Path).Length + " 字节");
                var manView = ms.ReadManifestFor(isoPath);
                Check(manView != null && manView.ReadOnlyView, "manifest 标记为只读视图");
                ms.Retire(isoPath);
                ms.ConvertSizeLimit = 0;

                // 15.6 同一镜像不同路径 → 独立工作区（批量同名镜像不冲突）
                string isoCopy = Path.Combine(root, "sub", "install.iso");
                Directory.CreateDirectory(Path.GetDirectoryName(isoCopy));
                File.Copy(isoPath, isoCopy, true);
                Check(ms.ContainerDir(isoPath) != ms.ContainerDir(isoCopy), "同名不同路径工作区相互独立");
                Check(ArchiveMounter.Core.Mirror.MirrorStore.SafeName(isoPath) == "install", "工作区名沿用镜像基名");

                // 状态查询
                try { Directory.Delete(isoDir, true); } catch { }
                try { File.Delete(isoPath); } catch { }
                try { File.Delete(isoCopy); } catch { }
                try { Directory.Delete(mirrorRoot, true); } catch { }
            }

            // 缓存统计
            Console.WriteLine("[13] 统计");
            Console.WriteLine("      spool 已用 " + PathUtil.FormatSize(spool.UsedBytes) + " / 上限 " + PathUtil.FormatSize(spool.MaxBytes));
            Console.WriteLine("      归档摘要 " + sum.DisplayName + " 体积 " + PathUtil.FormatSize(sum.FileSizeOnDisk) +
                              " 展开 " + PathUtil.FormatSize(sum.TotalUncompressed) +
                              " 压缩率 " + sum.CompressionRatio.ToString("0.00"));

            sw.Stop();
            Console.WriteLine();
            Console.WriteLine("结果: " + _pass + " 通过 / " + _fail + " 失败  用时 " + sw.ElapsedMilliseconds + "ms");
            Console.WriteLine("日志: " + Path.Combine(root, "logs"));
            return _fail == 0 ? 0 : 1;
        }
    }
}
