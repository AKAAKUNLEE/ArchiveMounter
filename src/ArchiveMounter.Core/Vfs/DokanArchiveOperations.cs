#if AM_DOKAN
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using DokanNet;
using FileAccess = DokanNet.FileAccess;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Overlay;

namespace ArchiveMounter.Core.Vfs
{
    /// <summary>
    /// Dokan 回调适配：把 <see cref="ArchiveFileSystem"/> 的统一 API 映射到 Dokan 协议。
    /// <para>只读保护：Writable=false 时写类回调一律返回 <see cref="NtStatus.AccessDenied"/>，原包永不被改。</para>
    /// <para>路径约定：Dokan 传入 '\\' 开头绝对路径，统一转为归档内相对路径（去前导 '\\'）。</para>
    /// </summary>
    public sealed class DokanArchiveOperations : IDokanOperations
    {
        private readonly ArchiveFileSystem _fs;
        private readonly object _writeGate = new object();

        public DokanArchiveOperations(ArchiveFileSystem fs)
        {
            _fs = fs ?? throw new ArgumentNullException("fs");
        }

        private static string Rel(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            try { return PathUtil.Normalize(path); }
            catch (InvalidDataException) { return null; }
        }

        private static bool IsRoot(string rel)
        {
            return string.IsNullOrEmpty(rel);
        }

        /// <summary>
        /// 判断“这次 CreateFile 是想建目录”。实测 Dokan 2.x 的请求特征：
        ///   建目录(.NET CreateDirectory) = CreateNew + attr=Normal + access=ReadData,Synchronize（无任何写权限）；
        ///   建文件                      = Create/CreateNew + access 含 GenericWrite/WriteData。
        /// attr 的 Directory 位在实际调用中不出现，Normal 位文件目录都会带，二者都不能单独作判据；
        /// GenericWrite 是组合授权位，含 GenericWrite 即说明是文件写入，必须优先排除。
        /// </summary>
        private static bool WantsDirectory(FileAccess access, FileAttributes attributes, FileMode mode)
        {
            if ((attributes & FileAttributes.Directory) != 0) return true;

            const FileAccess anyWrite = FileAccess.WriteData | FileAccess.AppendData |
                                        FileAccess.GenericWrite | FileAccess.GenericAll | FileAccess.WriteAttributes;
            bool noWriteIntent = (access & anyWrite) == 0;
            // 只有“要创建”且完全没有写意图时才可能是目录；Open 不存在的路径由调用方报 NotFound。
            bool createLike = mode == FileMode.CreateNew || mode == FileMode.OpenOrCreate;
            return noWriteIntent && createLike;
        }


        private static NtStatus FromException(Exception ex)
        {
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException) return NtStatus.ObjectNameNotFound;
            if (ex is UnauthorizedAccessException) return NtStatus.AccessDenied;
            // 普通 IO 故障不是“磁盘满”，映射成 DiskFull 会让调用方拿到误导性的“空间不足”。
            if (ex is IOException) return NtStatus.InternalError;
            FileLog.Warn("Dokan 回调异常: " + ex.GetType().Name + " " + ex.Message);
            return NtStatus.InternalError;
        }

        // ------------------------------------------------------------ 创建 / 打开

        public NtStatus CreateFile(string fileName, FileAccess access, FileShare share, FileMode mode,
            FileOptions options, FileAttributes attributes, IDokanFileInfo info)
        {
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            FileLog.Debug("CreateFile " + fileName + " mode=" + mode + " attr=" + attributes + " access=" + access);
            try
            {
                var entry = _fs.GetEntry(rel);
                // 已存在时以磁盘上的真实类型为准，忽略调用方声明的 attributes。
                bool targetDir = entry != null ? entry.IsDirectory : WantsDirectory(access, attributes, mode);

                if (targetDir)
                {
                    if (info != null) info.IsDirectory = true;
                    if (entry != null && !entry.IsDirectory) return NtStatus.NotADirectory;

                    switch (mode)
                    {
                        case FileMode.CreateNew:
                            if (entry != null) return NtStatus.ObjectNameCollision;
                            return CreateNew(rel, true);
                        case FileMode.Create:
                        case FileMode.OpenOrCreate:
                            if (entry != null) return NtStatus.Success;
                            if (IsRoot(rel)) return NtStatus.Success;
                            if (!_fs.Writable) return NtStatus.AccessDenied;
                            return CreateNew(rel, true);
                        case FileMode.Open:
                            // 根目录恒存在
                            if (entry != null || IsRoot(rel)) return NtStatus.Success;
                            return NtStatus.ObjectPathNotFound;
                        default:
                            return NtStatus.AccessDenied;
                    }
                }

                if (entry != null && entry.IsDirectory) return NtStatus.NotADirectory;

                switch (mode)
                {
                    case FileMode.CreateNew:
                        if (entry != null) return NtStatus.ObjectNameCollision;
                        return CreateNew(rel, false);
                    case FileMode.Create:
                        if (entry != null) return Truncate(rel);
                        return CreateNew(rel, false);
                    case FileMode.Open:
                        if (entry == null) return NtStatus.ObjectNameNotFound;
                        return NtStatus.Success;
                    case FileMode.OpenOrCreate:
                        if (entry == null) return CreateNew(rel, false);
                        return NtStatus.Success;
                    case FileMode.Truncate:
                        if (entry == null) return NtStatus.ObjectNameNotFound;
                        return Truncate(rel);
                    default:
                        return NtStatus.InvalidParameter;
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                FileLog.Warn("CreateFile 拒绝 " + fileName + " mode=" + mode + " attr=" + attributes + ": " + ex.Message);
                return NtStatus.AccessDenied;
            }
            catch (Exception ex)
            {
                FileLog.Warn("CreateFile 异常 " + fileName + " mode=" + mode + ": " + ex.GetType().Name + " " + ex.Message);
                return FromException(ex);
            }
        }

        private NtStatus CreateNew(string rel, bool isDir)
        {
            lock (_writeGate)
            {
                EnsureWritable();
                if (isDir) { _fs.CreateDirectory(rel); return NtStatus.Success; }
                using (var s = _fs.OpenWrite(rel)) { }
                _fs.CompleteStreamWrite(rel, 0);
                return NtStatus.Success;
            }
        }

        private NtStatus Truncate(string rel)
        {
            lock (_writeGate)
            {
                EnsureWritable();
                _fs.WriteAllBytes(rel, Array.Empty<byte>());
                return NtStatus.Success;
            }
        }

        // ------------------------------------------------------------ 清理 / 关闭

        public void Cleanup(string fileName, IDokanFileInfo info)
        {
            // Dokan 要求：DeleteOnClose 时在此真正删除。删除标记在写入前已记录，此处无需再做。
            if (info != null && info.DeletePending)
            {
                string rel = Rel(fileName);
                if (rel == null || IsRoot(rel)) return;
                try
                {
                    var entry = _fs.GetEntry(rel);
                    if (entry != null) _fs.Delete(rel, entry.IsDirectory);
                }
                catch (Exception ex)
                {
                    FileLog.Warn("Cleanup 删除失败 " + fileName + ": " + ex.Message);
                }
            }
        }

        public void CloseFile(string fileName, IDokanFileInfo info)
        {
            // 无持久化资源：关闭句柄无需额外动作。
        }

        // ------------------------------------------------------------ 读

        public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
        {
            bytesRead = 0;
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            try
            {
                using (var s = _fs.OpenRead(rel))
                {
                    if (offset > 0) s.Seek(offset, SeekOrigin.Begin);
                    int n = s.Read(buffer, 0, buffer.Length);
                    bytesRead = n;
                    return n >= 0 ? NtStatus.Success : NtStatus.EndOfFile;
                }
            }
            catch (FileNotFoundException) { return NtStatus.ObjectNameNotFound; }
            catch (UnauthorizedAccessException) { return NtStatus.AccessDenied; }
            catch (Exception ex) { return FromException(ex); }
        }

        public NtStatus WriteFile(string fileName, byte[] buffer, out int bytesWritten, long offset, IDokanFileInfo info)
        {
            bytesWritten = 0;
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            lock (_writeGate)
            {
                try
                {
                    EnsureWritable();
                    _fs.WriteAt(rel, offset, buffer, buffer.Length);
                    bytesWritten = buffer.Length;
                    return NtStatus.Success;
                }
                catch (UnauthorizedAccessException) { return NtStatus.AccessDenied; }
                catch (Exception ex) { return FromException(ex); }
            }
        }

        // ------------------------------------------------------------ 元数据

        public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
        {
            fileInfo = new FileInformation();
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            var entry = _fs.GetEntry(rel);
            if (entry == null) return IsRoot(rel) ? FillRoot(out fileInfo) : NtStatus.ObjectNameNotFound;

            fileInfo.FileName = entry.Name;
            fileInfo.Attributes = ToAttributes(entry);
            fileInfo.Length = entry.IsDirectory ? 0 : Math.Max(0, entry.Size);
            fileInfo.CreationTime = ToDateTime(entry.ModifiedUtc);
            fileInfo.LastAccessTime = ToDateTime(entry.ModifiedUtc);
            fileInfo.LastWriteTime = ToDateTime(entry.ModifiedUtc);
            return NtStatus.Success;
        }

        private NtStatus FillRoot(out FileInformation fileInfo)
        {
            fileInfo = new FileInformation();
            fileInfo.FileName = string.Empty;
            fileInfo.Attributes = FileAttributes.Directory;
            fileInfo.Length = 0;
            fileInfo.CreationTime = DateTime.Now;
            fileInfo.LastAccessTime = DateTime.Now;
            fileInfo.LastWriteTime = DateTime.Now;
            return NtStatus.Success;
        }

        private static FileAttributes ToAttributes(VfsEntry e)
        {
            var a = e.IsDirectory ? FileAttributes.Directory : FileAttributes.Archive;
            if (!e.IsDirectory && (e.Attributes & 0x01) != 0) a |= FileAttributes.ReadOnly;
            return a;
        }

        private static DateTime? ToDateTime(DateTime utc)
        {
            return utc == DateTime.MinValue ? (DateTime?)null : utc.ToLocalTime();
        }

        public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info)
        {
            files = new List<FileInformation>();
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            var dir = _fs.GetEntry(rel);
            if (dir == null) return IsRoot(rel) ? NtStatus.Success : NtStatus.ObjectNameNotFound;
            if (!dir.IsDirectory) return NtStatus.NotADirectory;
            foreach (var e in _fs.List(rel))
                files.Add(ToFileInformation(e));
            return NtStatus.Success;
        }

        private static FileInformation ToFileInformation(VfsEntry e)
        {
            return new FileInformation
            {
                FileName = e.Name,
                Attributes = ToAttributes(e),
                Length = e.IsDirectory ? 0 : Math.Max(0, e.Size),
                CreationTime = ToDateTime(e.ModifiedUtc),
                LastAccessTime = ToDateTime(e.ModifiedUtc),
                LastWriteTime = ToDateTime(e.ModifiedUtc)
            };
        }

        public NtStatus FindFilesWithPattern(string fileName, string searchPattern, out IList<FileInformation> files, IDokanFileInfo info)
        {
            files = new List<FileInformation>();
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            foreach (var e in _fs.List(rel))
            {
                if (searchPattern != null && !DokanHelper.DokanIsNameInExpression(searchPattern, e.Name, true))
                    continue;
                files.Add(ToFileInformation(e));
            }
            return NtStatus.Success;
        }

        public NtStatus GetDiskFreeSpace(out long freeBytesAvailable, out long totalNumberOfBytes,
            out long totalNumberOfFreeBytes, IDokanFileInfo info)
        {
            freeBytesAvailable = 0;
            totalNumberOfBytes = 0;
            totalNumberOfFreeBytes = 0;
            try
            {
                var drive = Path.GetPathRoot(_fs.ArchivePath);
                if (!string.IsNullOrEmpty(drive) && Directory.Exists(drive))
                {
                    var drv = new DriveInfo(drive);
                    totalNumberOfBytes = drv.TotalSize;
                    totalNumberOfFreeBytes = drv.AvailableFreeSpace;
                    freeBytesAvailable = drv.AvailableFreeSpace;
                }
                return NtStatus.Success;
            }
            catch (Exception ex) { return FromException(ex); }
        }

        public NtStatus GetVolumeInformation(out string volumeLabel, out FileSystemFeatures features,
            out string fileSystemName, out uint maximumComponentLength, IDokanFileInfo info)
        {
            volumeLabel = "Archive";
            features = FileSystemFeatures.CaseSensitiveSearch | FileSystemFeatures.CasePreservedNames |
                       FileSystemFeatures.UnicodeOnDisk;
            fileSystemName = "NTFS";
            maximumComponentLength = 255;
            return NtStatus.Success;
        }

        // ------------------------------------------------------------ 写类回调（属性/时间/删除/移动/结尾）

        public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info)
        {
            // 归档不可变源不支持属性修改；只读保护直接拒绝。
            EnsureWritableSafe();
            return NtStatus.Success;
        }

        public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime,
            DateTime? lastWriteTime, IDokanFileInfo info)
        {
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            EnsureWritableSafe();
            _fs.SetTimes(rel,
                creationTime.HasValue ? creationTime.Value.ToUniversalTime() : (DateTime?)null,
                lastWriteTime.HasValue ? lastWriteTime.Value.ToUniversalTime() : (DateTime?)null,
                lastAccessTime.HasValue ? lastAccessTime.Value.ToUniversalTime() : (DateTime?)null);
            return NtStatus.Success;
        }

        public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
        {
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            if (info != null) info.DeletePending = true;
            return NtStatus.Success;
        }

        public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
        {
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            var entry = _fs.GetEntry(rel);
            if (entry == null) return NtStatus.ObjectNameNotFound;
            if (entry.IsDirectory && _fs.List(rel).Count > 0) return NtStatus.DirectoryNotEmpty;
            if (info != null) info.DeletePending = true;
            return NtStatus.Success;
        }

        public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
        {
            string src = Rel(oldName);
            string dst = Rel(newName);
            if (src == null || dst == null) return NtStatus.ObjectNameInvalid;
            lock (_writeGate)
            {
                try
                {
                    EnsureWritable();
                    _fs.Move(src, dst, replace);
                    return NtStatus.Success;
                }
                catch (UnauthorizedAccessException) { return NtStatus.AccessDenied; }
                catch (IOException) { return NtStatus.ObjectNameCollision; }
                catch (Exception ex) { return FromException(ex); }
            }
        }

        public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info)
        {
            string rel = Rel(fileName);
            if (rel == null) return NtStatus.ObjectNameInvalid;
            lock (_writeGate)
            {
                try
                {
                    EnsureWritable();
                    _fs.SetLength(rel, length);
                    return NtStatus.Success;
                }
                catch (UnauthorizedAccessException) { return NtStatus.AccessDenied; }
                catch (Exception ex) { return FromException(ex); }
            }
        }

        public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info)
        {
            // 与 SetEndOfFile 同义（NTFS 语义近似）。
            return SetEndOfFile(fileName, length, info);
        }

        public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
        {
            return NtStatus.Success;
        }

        // ------------------------------------------------------------ 锁（无共享锁语义，直接成功）

        public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info)
        {
            return NtStatus.Success;
        }

        public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info)
        {
            return NtStatus.Success;
        }

        // ------------------------------------------------------------ 安全（不实现 ACL，返回成功）

        public NtStatus GetFileSecurity(string fileName, out FileSystemSecurity security,
            AccessControlSections sections, IDokanFileInfo info)
        {
            security = null;
            return NtStatus.NotImplemented;
        }

        public NtStatus SetFileSecurity(string fileName, FileSystemSecurity security,
            AccessControlSections sections, IDokanFileInfo info)
        {
            EnsureWritableSafe();
            return NtStatus.NotImplemented;
        }

        // ------------------------------------------------------------ 生命周期

        public NtStatus Mounted(string mountPoint, IDokanFileInfo info)
        {
            FileLog.Info("Dokan 挂载完成: " + mountPoint);
            return NtStatus.Success;
        }

        public NtStatus Unmounted(IDokanFileInfo info)
        {
            FileLog.Info("Dokan 卸载完成");
            return NtStatus.Success;
        }

        // ------------------------------------------------------------ 数据流（备用流不支持）

        public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info)
        {
            streams = new List<FileInformation>();
            return NtStatus.NotImplemented;
        }

        // ------------------------------------------------------------ 私有工具

        private void EnsureWritable()
        {
            if (!_fs.Writable)
                throw new UnauthorizedAccessException("当前为只读保护模式，修改不会写回原包");
        }

        private void EnsureWritableSafe()
        {
            if (!_fs.Writable)
                FileLog.Warn("Dokan 写回调被拒绝（只读保护模式）");
        }
    }
}
#endif
