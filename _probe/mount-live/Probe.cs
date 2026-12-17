using System;
using System.Collections.Generic;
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
using DokanNet;
using FileAccess = DokanNet.FileAccess;

namespace ArchiveMounter.Live
{
    /// <summary>
    /// 最小挂载探针：挂载演示目录 → 等待外部探测 → 打印每次回调的 NtStatus。
    /// 用法：dotnet run --project _probe\mount-live -c Debug -- probe
    /// </summary>
    internal static class Probe
    {
        internal static async Task<int> RunAsync(string[] args)
        {
            string root = Path.Combine(AppContext.BaseDirectory, "probe-data");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.CreateDirectory(root);
            FileLog.Init(Path.Combine(root, "logs"), LogLevel.Debug);

            var probe = DokanMounter.Probe();
            Console.WriteLine("[" + probe.Message + "]");
            if (!probe.Available) return 2;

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
            await engine.RunAsync("a -tzip -y -bd " + SevenZipEngine.Q(zip) + " " + SevenZipEngine.Q(Path.Combine(payload, "*")));

            string dataRoot = Path.Combine(root, "appdata");
            Directory.CreateDirectory(Path.Combine(dataRoot, "sessions"));
            var session = await SessionManager.OpenAsync(zip, dataRoot, Path.Combine(dataRoot, "sessions"),
                engine, new AppSettings(), OpenChoice.LoadWithChanges);
            Console.WriteLine("快照树:\n" + session.FileSystem.Snapshot.DumpTree());

            var ops = new TracingOperations(session.FileSystem);
            char letter = 'L';
            string mp = letter + ":\\";
            var cts = new CancellationTokenSource();
            var mounted = new ManualResetEventSlim();
            Exception err = null;
            var th = new Thread(() =>
            {
                err = DokanMounter.MountBlocking(ops, letter, mp, false, () => mounted.Set(), cts.Token);
            });
            th.IsBackground = true;
            th.Start();
            if (!mounted.Wait(TimeSpan.FromSeconds(20))) { Console.WriteLine("挂载超时"); return 3; }
            await Task.Delay(800);

            Console.WriteLine("=== 已挂载 " + mp + "，开始探测 ===");
            try
            {
                var items = Directory.GetFileSystemEntries(mp);
                Console.WriteLine("根列举 (" + items.Length + "): " + string.Join(" | ", items.Select(Path.GetFileName)));
            }
            catch (Exception ex) { Console.WriteLine("根列举异常 " + ex.GetType().Name + ": " + ex.Message); }

            try
            {
                File.WriteAllText(Path.Combine(mp, "new.txt"), "hello");
                Console.WriteLine("写入成功: " + File.ReadAllText(Path.Combine(mp, "new.txt")));
            }
            catch (Exception ex) { Console.WriteLine("写入异常 " + ex.GetType().Name + ": " + ex.Message); }

            Console.WriteLine("=== 回调轨迹 ===");
            foreach (var line in ops.Trace) Console.WriteLine("  " + line);

            cts.Cancel();
            th.Join(TimeSpan.FromSeconds(15));
            Console.WriteLine("挂载异常: " + (err == null ? "无" : err.Message));
            return 0;
        }

        /// <summary>包一层记录每次回调参数与返回状态。</summary>
        private sealed class TracingOperations : IDokanOperations
        {
            private readonly DokanArchiveOperations _inner;
            public readonly List<string> Trace = new List<string>();

            public TracingOperations(ArchiveFileSystem fs) { _inner = new DokanArchiveOperations(fs); }

            private void T(string name, string extra, NtStatus st)
            {
                lock (Trace) Trace.Add(name + "(" + extra + ") -> " + st);
            }

            public NtStatus CreateFile(string fileName, FileAccess access, FileShare share, FileMode mode, FileOptions options, FileAttributes attributes, IDokanFileInfo info)
            {
                var st = _inner.CreateFile(fileName, access, share, mode, options, attributes, info);
                T("CreateFile", fileName + ", " + access + ", " + mode + ", attr=" + attributes, st);
                return st;
            }
            public void Cleanup(string fileName, IDokanFileInfo info) { T("Cleanup", fileName, NtStatus.Success); _inner.Cleanup(fileName, info); }
            public void CloseFile(string fileName, IDokanFileInfo info) { T("CloseFile", fileName, NtStatus.Success); _inner.CloseFile(fileName, info); }
            public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
            {
                var st = _inner.ReadFile(fileName, buffer, out bytesRead, offset, info);
                T("ReadFile", fileName + ", " + offset + ", " + buffer.Length, st);
                return st;
            }
            public NtStatus WriteFile(string fileName, byte[] buffer, out int bytesWritten, long offset, IDokanFileInfo info)
            {
                var st = _inner.WriteFile(fileName, buffer, out bytesWritten, offset, info);
                T("WriteFile", fileName + ", " + offset + ", " + buffer.Length, st);
                return st;
            }
            public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
            {
                var st = _inner.GetFileInformation(fileName, out fileInfo, info);
                T("GetFileInformation", fileName, st);
                return st;
            }
            public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info)
            {
                var st = _inner.FindFiles(fileName, out files, info);
                T("FindFiles", fileName + " -> " + (files == null ? 0 : files.Count), st);
                return st;
            }
            public NtStatus FindFilesWithPattern(string fileName, string searchPattern, out IList<FileInformation> files, IDokanFileInfo info)
            {
                var st = _inner.FindFilesWithPattern(fileName, searchPattern, out files, info);
                T("FindFilesWithPattern", fileName + " / " + searchPattern + " -> " + (files == null ? 0 : files.Count), st);
                return st;
            }
            public NtStatus GetDiskFreeSpace(out long freeBytesAvailable, out long totalNumberOfBytes, out long totalNumberOfFreeBytes, IDokanFileInfo info)
                => _inner.GetDiskFreeSpace(out freeBytesAvailable, out totalNumberOfBytes, out totalNumberOfFreeBytes, info);
            public NtStatus GetVolumeInformation(out string volumeLabel, out FileSystemFeatures features, out string fileSystemName, out uint maximumComponentLength, IDokanFileInfo info)
                => _inner.GetVolumeInformation(out volumeLabel, out features, out fileSystemName, out maximumComponentLength, info);
            public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info) { var st = _inner.SetFileAttributes(fileName, attributes, info); T("SetFileAttributes", fileName + ", " + attributes, st); return st; }
            public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime, DateTime? lastWriteTime, IDokanFileInfo info) { var st = _inner.SetFileTime(fileName, creationTime, lastAccessTime, lastWriteTime, info); T("SetFileTime", fileName, st); return st; }
            public NtStatus DeleteFile(string fileName, IDokanFileInfo info) { var st = _inner.DeleteFile(fileName, info); T("DeleteFile", fileName, st); return st; }
            public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info) { var st = _inner.DeleteDirectory(fileName, info); T("DeleteDirectory", fileName, st); return st; }
            public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info) { var st = _inner.MoveFile(oldName, newName, replace, info); T("MoveFile", oldName + " -> " + newName + ", replace=" + replace, st); return st; }
            public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info) { var st = _inner.SetEndOfFile(fileName, length, info); T("SetEndOfFile", fileName + ", " + length, st); return st; }
            public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info) { var st = _inner.SetAllocationSize(fileName, length, info); T("SetAllocationSize", fileName + ", " + length, st); return st; }
            public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info) => _inner.FlushFileBuffers(fileName, info);
            public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info) => _inner.LockFile(fileName, offset, length, info);
            public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info) => _inner.UnlockFile(fileName, offset, length, info);
            public NtStatus GetFileSecurity(string fileName, out System.Security.AccessControl.FileSystemSecurity security, System.Security.AccessControl.AccessControlSections sections, IDokanFileInfo info)
                => _inner.GetFileSecurity(fileName, out security, sections, info);
            public NtStatus SetFileSecurity(string fileName, System.Security.AccessControl.FileSystemSecurity security, System.Security.AccessControl.AccessControlSections sections, IDokanFileInfo info)
                => _inner.SetFileSecurity(fileName, security, sections, info);
            public NtStatus Mounted(string mountPoint, IDokanFileInfo info) => _inner.Mounted(mountPoint, info);
            public NtStatus Unmounted(IDokanFileInfo info) => _inner.Unmounted(info);
            public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info) => _inner.FindStreams(fileName, out streams, info);
        }
    }
}
