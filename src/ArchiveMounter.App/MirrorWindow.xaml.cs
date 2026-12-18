using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Mirror;

namespace ArchiveMounter.App
{
    /// <summary>镜像工作区管理：查看每个镜像的档位、打开视图目录、手动归零。</summary>
    public partial class MirrorWindow : Window
    {
        private readonly MirrorStore _store;
        private List<MirrorContainer> _items = new List<MirrorContainer>();

        public MirrorWindow(MirrorStore store)
        {
            InitializeComponent();
            _store = store;
            Refresh();
        }

        private void Refresh()
        {
            _items = _store.Enumerate();
            var rows = new List<Row>();
            foreach (var c in _items)
            {
                rows.Add(new Row
                {
                    Name = c.DisplayName + (c.ReadOnlyView ? "（只读视图）" : string.Empty),
                    SlotText = c.Generations.Count + " / " + _store.KeepGenerations + " 档",
                    SizeText = PathUtil.FormatSize(c.TotalBytes),
                    TimeText = c.Created == DateTime.MinValue ? "-" : c.Created.ToString("yyyy-MM-dd HH:mm"),
                    Container = c
                });
            }
            List.ItemsSource = rows;
            SummaryText.Text = rows.Count == 0
                ? "当前没有任何镜像工作区。镜像改动全部落地后会自动归零，不留副本。"
                : "共 " + rows.Count + " 个镜像工作区，占用 " + PathUtil.FormatSize(_store.TotalBytes()) +
                  "。每个镜像最多保留 " + _store.KeepGenerations + " 档，改动落地后自动归零。";
            DetailText.Text = string.Empty;
            OpenViewButton.IsEnabled = false;
            RetireButton.IsEnabled = false;
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var row = List.SelectedItem as Row;
            if (row == null)
            {
                DetailText.Text = string.Empty;
                OpenViewButton.IsEnabled = false;
                RetireButton.IsEnabled = false;
                return;
            }
            var c = row.Container;
            var lines = new List<string>();
            lines.Add("源镜像：" + (string.IsNullOrEmpty(c.SourcePath) ? "（未记录）" : c.SourcePath));
            lines.Add("视图：" + (string.IsNullOrEmpty(c.ViewPath) ? "（无）" : c.ViewPath));
            if (c.Generations.Count > 0)
            {
                lines.Add("档位：" + string.Join("  ", c.Generations.Select(g =>
                    "v" + g.Slot + " " + g.Format + " " + PathUtil.FormatSize(g.Size))));
            }
            if (c.ReadOnlyView) lines.Add("说明：该镜像是只读视图（未复制数据），改动需通过「导出新包」落地。");
            DetailText.Text = string.Join(Environment.NewLine, lines);
            OpenViewButton.IsEnabled = !string.IsNullOrEmpty(c.ViewPath) && File.Exists(c.ViewPath);
            RetireButton.IsEnabled = true;
        }

        private void OnOpenView(object sender, RoutedEventArgs e)
        {
            var row = List.SelectedItem as Row;
            if (row == null) return;
            try
            {
                string dir = Path.GetDirectoryName(row.Container.ViewPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "打开目录失败"); }
        }

        private void OnRetire(object sender, RoutedEventArgs e)
        {
            var row = List.SelectedItem as Row;
            if (row == null) return;
            if (row.Container.ReadOnlyView)
            {
                // 只读视图不含数据，直接删即可
            }
            else if (MessageBox.Show(this,
                "将删除该镜像的全部工作区档位。若视图里有尚未导出的改动，这些改动会一并丢失。\n\n继续吗？",
                "归零确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            {
                return;
            }

            int n = 0;
            if (!string.IsNullOrEmpty(row.Container.SourcePath))
                n = _store.Retire(row.Container.SourcePath);
            if (n == 0)
            {
                // 源镜像不可用时按目录直接清
                try
                {
                    foreach (var f in Directory.GetFiles(row.Container.Directory, "v*.*"))
                    {
                        File.Delete(f); n++;
                    }
                    foreach (var f in Directory.GetFiles(row.Container.Directory, "mirror.tsv*"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
                catch { }
            }
            MessageBox.Show(this, "已删除 " + n + " 档", "镜像工作区", MessageBoxButton.OK, MessageBoxImage.Information);
            Refresh();
        }

        private void OnRetireAll(object sender, RoutedEventArgs e)
        {
            if (_items.Count == 0) return;
            if (MessageBox.Show(this,
                "将删除全部 " + _items.Count + " 个镜像工作区（含未导出的改动）。\n\n继续吗？",
                "全部归零", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

            int total = 0;
            foreach (var c in _items)
            {
                if (!string.IsNullOrEmpty(c.SourcePath)) total += _store.Retire(c.SourcePath);
                else
                {
                    try
                    {
                        foreach (var f in Directory.GetFiles(c.Directory, "v*.*")) { File.Delete(f); total++; }
                        try { Directory.Delete(c.Directory, true); } catch { }
                    }
                    catch { }
                }
            }
            MessageBox.Show(this, "已删除 " + total + " 档", "镜像工作区", MessageBoxButton.OK, MessageBoxImage.Information);
            Refresh();
        }

        private sealed class Row
        {
            public string Name { get; set; }
            public string SlotText { get; set; }
            public string SizeText { get; set; }
            public string TimeText { get; set; }
            public MirrorContainer Container { get; set; }
        }
    }
}
