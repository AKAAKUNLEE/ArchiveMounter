using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.App.Services
{
    /// <summary>归档库持久化（data\library.json），仅保存用户显式添加过的包。</summary>
    public sealed class LibraryStore
    {
        private readonly string _file;
        private readonly object _gate = new object();
        private LibraryFile _data = new LibraryFile();

        public LibraryStore(string dataDir)
        {
            _file = Path.Combine(dataDir, "library.json");
            Load();
        }

        public IReadOnlyList<LibraryEntry> Items
        {
            get { lock (_gate) return _data.Items.ToList(); }
        }

        public void Load()
        {
            lock (_gate)
            {
                try
                {
                    if (!File.Exists(_file)) { _data = new LibraryFile(); return; }
                    var txt = File.ReadAllText(_file);
                    _data = JsonSerializer.Deserialize<LibraryFile>(txt,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new LibraryFile();
                    if (_data.Items == null) _data.Items = new List<LibraryEntry>();
                }
                catch (Exception ex)
                {
                    FileLog.Warn("读取归档库失败: " + ex.Message);
                    _data = new LibraryFile();
                }
            }
        }

        public void Save()
        {
            lock (_gate)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_file);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = _file + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(_data,
                        new JsonSerializerOptions { WriteIndented = true }));
                    if (File.Exists(_file)) File.Replace(tmp, _file, null);
                    else File.Move(tmp, _file);
                }
                catch (Exception ex)
                {
                    FileLog.Warn("保存归档库失败: " + ex.Message);
                }
            }
        }

        /// <summary>加入一条（同路径去重，存在则刷新元信息）。</summary>
        public LibraryEntry Upsert(string archivePath, string format, long size, int entryCount)
        {
            lock (_gate)
            {
                string full = Path.GetFullPath(archivePath);
                var e = _data.Items.FirstOrDefault(x =>
                    string.Equals(x.ArchivePath, full, StringComparison.OrdinalIgnoreCase));
                if (e == null)
                {
                    e = new LibraryEntry { ArchivePath = full, AddedAt = DateTime.Now };
                    _data.Items.Add(e);
                }
                e.DisplayName = Path.GetFileName(full);
                e.Format = format;
                e.SizeBytes = size;
                e.EntryCount = entryCount;
                e.LastOpenedAt = DateTime.Now;
                Save();
                return e;
            }
        }

        public void Remove(string archivePath)
        {
            lock (_gate)
            {
                _data.Items.RemoveAll(x =>
                    string.Equals(x.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase));
                Save();
            }
        }

        /// <summary>剔除磁盘上已不存在的条目。</summary>
        public int PruneMissing()
        {
            lock (_gate)
            {
                int n = _data.Items.RemoveAll(x => !File.Exists(x.ArchivePath));
                if (n > 0) Save();
                return n;
            }
        }
    }
}
