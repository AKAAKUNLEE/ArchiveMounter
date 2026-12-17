using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Overlay;

namespace ArchiveMounter.App
{
    /// <summary>改动明细窗口：展示 journal 中的待回写改动，并提供「导出新包 / 丢弃改动」。</summary>
    public partial class ChangesWindow : Window
    {
        private readonly ObservableCollection<ChangeRow> _rows = new ObservableCollection<ChangeRow>();

        /// <summary>用户请求导出到某路径（由主窗口执行，避免窗口耦合会话）。</summary>
        public string ExportTarget { get; private set; }

        /// <summary>用户请求丢弃全部改动。</summary>
        public bool DiscardRequested { get; private set; }

        public ChangesWindow()
        {
            InitializeComponent();
            List.ItemsSource = _rows;
        }

        public void Bind(string title, IList<ChangeRecord> records, bool canExport, bool canDiscard)
        {
            HeaderText.Text = title;
            _rows.Clear();
            long total = 0;
            foreach (var r in records.OrderByDescending(x => x.Time))
            {
                total += r.Size;
                _rows.Add(new ChangeRow
                {
                    KindText = r.KindText,
                    Path = string.IsNullOrEmpty(r.Target) ? r.Path : r.Path + " → " + r.Target,
                    SizeText = r.Size > 0 ? PathUtil.FormatSize(r.Size) : "—",
                    TimeText = r.Time.ToString("MM-dd HH:mm:ss")
                });
            }
            SummaryText.Text = records.Count == 0
                ? "没有待回写的改动"
                : records.Count + " 项 · 共 " + PathUtil.FormatSize(total) +
                  "（改动先落在本地改动区，卸载时才写回原包）";
            ExportButton.IsEnabled = canExport && records.Count > 0;
            DiscardButton.IsEnabled = canDiscard && records.Count > 0;
        }

        private void OnExport(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "把改动导出为新压缩包",
                Filter = "7z 压缩包|*.7z|Zip 压缩包|*.zip",
                FileName = "export.7z",
                OverwritePrompt = true
            };
            if (dlg.ShowDialog(this) != true) return;
            ExportTarget = dlg.FileName;
            DialogResult = true;
        }

        private void OnDiscard(object sender, RoutedEventArgs e)
        {
            var ok = MessageBox.Show(this,
                "将丢弃改动区里的全部改动，原压缩包不受影响。此操作不可撤销，是否继续？",
                "丢弃改动", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (ok != MessageBoxResult.OK) return;
            DiscardRequested = true;
            DialogResult = true;
        }

        private sealed class ChangeRow
        {
            public string KindText { get; set; }
            public string Path { get; set; }
            public string SizeText { get; set; }
            public string TimeText { get; set; }
        }
    }
}
