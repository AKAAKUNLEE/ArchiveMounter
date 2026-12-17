using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Live
{
    /// <summary>索引层诊断：只加载索引并打印文件/目录/子节点，不涉及 Dokan。</summary>
    internal static class IndexProbe
    {
        internal static async Task<int> RunAsync(string[] args)
        {
            string root = Path.Combine(AppContext.BaseDirectory, "idx-data");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.CreateDirectory(root);
            FileLog.Init(Path.Combine(root, "logs"), LogLevel.Debug);

            string enginePath = SevenZipEngine.Detect(null, true,
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")));
            var engine = new SevenZipEngine(enginePath);

            string payload = Path.Combine(root, "payload");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, "a.txt"), "A");
            File.WriteAllText(Path.Combine(payload, "b.txt"), "B");
            Directory.CreateDirectory(Path.Combine(payload, "d1"));
            File.WriteAllText(Path.Combine(payload, "d1", "c.txt"), "C");

            string zip = Path.Combine(root, "p.zip");
            var ra = await engine.RunAsync("a -tzip -y -bd " + SevenZipEngine.Q(zip) + " " + SevenZipEngine.Q(Path.Combine(payload, "*")));
            Console.WriteLine("打包: " + ra.Success);

            var lr = await engine.ListWithResultAsync(zip, null);
            Console.WriteLine("=== 原始 stdout ===");
            Console.WriteLine(lr.StdOut);

            var raw = SevenZipEngine.ParseSlt(lr.StdOut);
            Console.WriteLine("=== ParseSlt (" + raw.Count + ") ===");
            foreach (var e in raw)
                Console.WriteLine("  dir=" + e.IsDirectory + " key=[" + e.PathKey + "] path=[" + e.InsidePath + "] attr=" + e.Attributes);

            var idx = ArchiveIndex.Load(zip, engine);
            Console.WriteLine("=== ArchiveIndex source=" + idx.Source + " files=" + idx.FileCount + " dirs=" + idx.DirectoryCount + " ===");
            foreach (var d in idx.Directories) Console.WriteLine("  [D] key=[" + d.PathKey + "]");
            foreach (var f in idx.Files) Console.WriteLine("  [F] key=[" + f.PathKey + "] parent=[" + PathUtil.Parent(f.PathKey) + "]");

            var snap = ArchiveSnapshot.Build(idx, null, null);
            Console.WriteLine("=== 快照树 ===");
            Console.WriteLine(snap.DumpTree());
            Console.WriteLine("根子项: " + string.Join(" | ", snap.ListChildren(string.Empty).Select(x => x.PathKey)));
            return 0;
        }
    }
}
