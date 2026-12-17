using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Writeback;

namespace ArchiveMounter.App
{
    /// <summary>备份列表 + 回滚 + 清理（把 BackupManager.List/Restore/Purge/TotalBytes 接到界面）。</summary>
    public partial class BackupsWindow : Window
    {
        private readonly ObservableCollection<BackupRow> _rows = new ObservableCollection<BackupRow>();
        private readonly string _archivePath;
        private readonly BackupManager _backups;

        public BackupsWindow(string archivePath, BackupManager backups)
        {
            InitializeComponent();
            _archivePath = archivePath;
            _backups = backups;
            List.ItemsSource = _rows;
            List.SelectionChanged += (s, e) => RestoreButton.IsEnabled = List.SelectedItem is BackupRow;
            Refresh();
        }

        private void Refresh()
        {
            _rows.Clear();
            var list = _backups == null ? new List<BackupRecord>() : _backups.List(_archivePath);
            foreach (var b in list)
            {
                _rows.Add(new BackupRow
                {
                    Name = Path.GetFileName(b.BackupPath),
                    SizeText = PathUtil.FormatSize(b.Size),
                    TimeText = b.Time.ToString("yyyy-MM-dd HH:mm"),
                    Record = b
                });
            }
            HeaderText.Text = "备份与恢复 · " + Path.GetFileName(_archivePath);
            SummaryText.Text = list.Count == 0
                ? "该归档暂无备份（首次回写前会自动创建）"
                : list.Count + " 份备份 · 全部备份共占 " + PathUtil.FormatSize(_backups.TotalBytes()) +
                  " · 保留 " + (_backups.KeepCount == 0 ? "不限" : _backups.KeepCount + " 份");
            PurgeButton.IsEnabled = _rows.Count > 0;
            RestoreButton.IsEnabled = false;
        }

        private void OnRestore(object sender, RoutedEventArgs e)
        {
            var row = List.SelectedItem as BackupRow;
            if (row == null) return;
            var ok = MessageBox.Show(this,
                "将用备份 " + row.Name + " 覆盖原压缩包：\n" + _archivePath +
                "\n\n当前原包的内容会丢失（备份本身保留）。请先卸载归档再执行。是否继续？",
                "还原备份", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (ok != MessageBoxResult.OK) return;
            bool done = _backups.Restore(row.Record);
            MessageBox.Show(this, done ? "已用备份还原原包。" : "还原失败，详见日志。", "ArchiveMounter",
                MessageBoxButton.OK, done ? MessageBoxImage.Information : MessageBoxImage.Error);
            Refresh();
        }

        private void OnOpenFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = _backups == null ? null : _backups.Root;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                {
                    MessageBox.Show(this, "备份目录尚不存在。", "ArchiveMounter",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                Process.Start("explorer.exe", dir);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "ArchiveMounter", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void OnPurge(object sender, RoutedEventArgs e)
        {
            var ok = MessageBox.Show(this,
                "将删除该归档的全部备份文件，释放磁盘空间。此操作不可撤销，是否继续？",
                "清理备份", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (ok != MessageBoxResult.OK) return;
            _backups.Purge(_archivePath);
            Refresh();
        }

        private sealed class BackupRow
        {
            public string Name { get; set; }
            public string SizeText { get; set; }
            public string TimeText { get; set; }
            public BackupRecord Record { get; set; }
        }
    }
}
