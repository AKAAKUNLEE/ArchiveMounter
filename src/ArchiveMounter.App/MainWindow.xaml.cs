using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ArchiveMounter.App.Services;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;
using ArchiveMounter.Core.Mount;
using ArchiveMounter.Core.Vfs;
using ArchiveMounter.Core.Writeback;
using Microsoft.Win32;

namespace ArchiveMounter.App
{
    public partial class MainWindow : Window
    {
        private readonly MountService _mount = new MountService();
        private readonly ObservableCollection<string> _log = new ObservableCollection<string>();
        private readonly ObservableCollection<LibraryRow> _rows = new ObservableCollection<LibraryRow>();
        private LibraryStore _library;
        private DispatcherTimer _statsTimer;
        private string _pendingPassword;
        private string _startupArchive;
        private TrayIcon _tray;
        private bool _reallyClosing;
        private bool _trayHintShown;
        private bool _startupMount;

        public MainWindow(string startupArchive = null, bool mountImmediately = false)
        {
            InitializeComponent();
            _startupArchive = startupArchive;
            _startupMount = mountImmediately;
            Loaded += OnLoaded;
            Closing += OnClosing;
            Closed += OnClosed;
            DragOver += OnDragOver;
            Drop += OnDrop;
            StateChanged += OnWindowStateChanged;

            LogList.ItemsSource = _log;
            LibraryList.ItemsSource = _rows;
            _mount.StatusChanged += (s, m) => RunOnUi(() => AppendLog(m));
            _mount.FlushProgress += (s, p) => RunOnUi(() => OnFlushProgress(p));
            _mount.Exited += (s, e) => RunOnUi(() => { UpdateUiState(); UpdateTray(); });
        }

        // ------------------------------------------------------------ 生命周期

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                var paths = App.Paths;
                _library = new LibraryStore(paths.DataDir);
                _library.PruneMissing();
                RefreshLibrary();

                PathText.Text = "data: " + paths.DataDir;
                string engine = App.Engine != null && App.Engine.Available
                    ? "7z: " + Path.GetFileName(App.Engine.ExePath)
                    : "7z: 未找到";
                EngineText.Text = engine;

                var probe = DokanMounter.Probe();
                DokanText.Text = probe.Available ? "Dokan: 就绪" : "Dokan: 未安装";
                DokanText.Foreground = probe.Available
                    ? (System.Windows.Media.Brush)FindResource("B.Text.Muted")
                    : (System.Windows.Media.Brush)FindResource("B.Danger");
                if (!probe.Available)
                {
                    MountButton.IsEnabled = false;
                    AppendLog(probe.Message);
                }
                AppendLog("就绪 · " + probe.Message);

                // 残留会话清理：上次异常退出遗留的心跳 + 挂载点
                CleanupStaleSessions(probe.Available);

                _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _statsTimer.Tick += (s2, e2) => { UpdateStats(); _mount.TickAutoFlush(); };
                _statsTimer.Start();

                InitTray();

                if (!string.IsNullOrEmpty(_startupArchive) && File.Exists(_startupArchive))
                {
                    string startup = _startupArchive;
                    bool autoMount = _startupMount;
                    _startupArchive = null;
                    _startupMount = false;
                    await AddArchiveAsync(startup);
                    // 默认（资源管理器双击）即挂载；--tray 后台启动时需显式 --mount 才挂载，避免开机自启打扰
                    if (autoMount) await MountSelectedAsync();
                }

                UpdateStats();
                UpdateUiState();
                UpdateTray();
            }
            catch (Exception ex)
            {
                AppendLog("初始化失败: " + ex.Message);
            }
        }

        private void CleanupStaleSessions(bool dokanReady)
        {
            try
            {
                var stale = SessionManager.CleanupStale(App.Paths.SessionsDir);
                if (stale.Count == 0) return;
                foreach (var rec in stale)
                {
                    AppendLog("发现残留会话: " + rec.Id + " (" + Path.GetFileName(rec.ArchivePath) +
                              (string.IsNullOrEmpty(rec.DriveLetter) ? string.Empty : " · " + rec.DriveLetter) + ")");
                    if (dokanReady && !string.IsNullOrEmpty(rec.DriveLetter))
                    {
                        char c = rec.DriveLetter[0];
                        if (DokanMounter.TryUnmount(c)) AppendLog("已清理残留挂载点 " + c + ":");
                    }
                }
            }
            catch (Exception ex)
            {
                FileLog.Warn("清理残留会话失败: " + ex.Message);
            }
        }

        private void OnClosing(object sender, CancelEventArgs e)
        {
            // 关闭按钮 → 最小化到托盘（有挂载时优先保挂载不断）
            var settings = App.Settings;
            if (!_reallyClosing && _tray != null && settings != null && settings.MinimizeToTray)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            if (!_mount.IsMounted) return;
            if (settings != null && !settings.FlushOnExit)
            {
                // 用户选择“直接退出”：改动保留在改动区，下次打开可继续
                AppendLog("按设置直接退出，改动保留在改动区");
                return;
            }
            var answer = MessageBox.Show(this,
                "当前有挂载中的归档（" + _mount.DriveLetter + ":）。\n退出前是否卸载并回写改动？\n\n" +
                "选“否”直接退出：改动保留在本地改动区，下次打开可继续。",
                "退出前回写", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (answer == MessageBoxResult.No) return;

            e.Cancel = true;
            RunOnUiAsync(async () =>
            {
                await UnmountAsync();
                _reallyClosing = true;
                Close();
            });
        }

        private void OnClosed(object sender, EventArgs e)
        {
            try { if (_statsTimer != null) _statsTimer.Stop(); } catch { }
            if (_tray != null) { try { _tray.Dispose(); } catch { } _tray = null; }
            _mount.Dispose();
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            if (WindowState != WindowState.Minimized) return;
            var settings = App.Settings;
            if (_tray != null && settings != null && settings.MinimizeToTray)
                HideToTray();
        }

        // ------------------------------------------------------------ 托盘

        /// <summary>--tray 启动前调用：让窗口首次显示不留残影。</summary>
        public void PrepareTrayStart()
        {
            WindowState = WindowState.Minimized;
            ShowInTaskbar = false;
        }

        public void HideToTray()
        {
            try
            {
                Hide();
                ShowInTaskbar = false;
            }
            catch { }
            if (!_trayHintShown && _tray != null)
            {
                _trayHintShown = true;
                _tray.ShowBalloon("ArchiveMounter 仍在运行",
                    "点托盘图标可还原窗口；右键可挂载/卸载/退出。", System.Windows.Forms.ToolTipIcon.Info);
            }
        }

        public void RestoreFromTray()
        {
            try
            {
                ShowInTaskbar = true;
                Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                Topmost = true;
                Topmost = false;
                Focus();
            }
            catch { }
        }

        private void InitTray()
        {
            if (_tray != null) return;
            _tray = new TrayIcon("ArchiveMounter",
                "退出 ArchiveMounter",
                OnTrayExit,
                RestoreFromTray);
            _tray.SetAction("show", "显示主窗口", RestoreFromTray);
            _tray.SetAction("settings", "设置…", () =>
            {
                RestoreFromTray();
                OnOpenSettings(null, null);
            });
            UpdateTray();
        }

        private void UpdateTray()
        {
            if (_tray == null) return;
            bool mounted = _mount.IsMounted;
            string status = mounted
                ? _mount.DriveLetter + ": " + (_mount.Session != null && _mount.Session.Writable ? "可写" : "只读")
                : "空闲";
            _tray.SetStatus(status, mounted);

            _tray.SetAction("toggle", mounted ? "卸载 " + _mount.DriveLetter + ":" : "挂载所选归档",
                () => RunOnUi(() =>
                {
                    RestoreFromTray();
                    if (_mount.IsMounted) OnUnmountClick(null, null);
                    else OnMountClick(null, null);
                }));

            if (mounted)
            {
                _tray.SetAction("open", "在资源管理器中打开 " + _mount.DriveLetter + ":",
                    () => MountService.OpenInExplorer(_mount.DriveLetter));
                _tray.SetAction("flush", "立即回写改动", () => OnFlushClick(null, null));
            }
        }

        private void OnTrayExit()
        {
            RunOnUi(() =>
            {
                _reallyClosing = true;
                Close();
            });
        }

        // ------------------------------------------------------------ 归档库

        private sealed class LibraryRow
        {
            public string ArchivePath { get; set; }
            public string DisplayName { get; set; }
            public string Format { get; set; }
            public string SizeText { get; set; }
            public string EntryText { get; set; }
            public string PendingText { get; set; }
            public Visibility PendingVisibility { get; set; }
        }

        private void RefreshLibrary()
        {
            string selected = null;
            var cur = LibraryList.SelectedItem as LibraryRow;
            if (cur != null) selected = cur.ArchivePath;

            _rows.Clear();
            foreach (var it in _library.Items.OrderByDescending(x => x.LastOpenedAt))
            {
                var summary = SafeInspect(it.ArchivePath);
                _rows.Add(new LibraryRow
                {
                    ArchivePath = it.ArchivePath,
                    DisplayName = it.DisplayName,
                    Format = string.IsNullOrEmpty(it.Format) ? "?" : it.Format.ToUpperInvariant(),
                    SizeText = PathUtil.FormatSize(it.SizeBytes),
                    EntryText = it.EntryCount > 0 ? it.EntryCount + " 项" : "未索引",
                    PendingText = summary != null && summary.HasChanges ? summary.PendingCount + " 改动" : string.Empty,
                    PendingVisibility = summary != null && summary.HasChanges ? Visibility.Visible : Visibility.Collapsed
                });
            }
            EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (selected != null) SelectArchive(selected);
        }

        private static ChangeJournalSummary SafeInspect(string archivePath)
        {
            try { return SessionManager.Inspect(App.Paths.DataDir, archivePath); }
            catch { return null; }
        }

        private async void OnAddArchive(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择压缩包",
                Filter = ArchiveFormats.OpenDialogFilter,
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) != true) return;
            await AddArchiveAsync(dlg.FileName);
        }

        private async Task AddArchiveAsync(string path)
        {
            try
            {
                AppendLog("正在索引: " + Path.GetFileName(path));
                var index = await LoadIndexWithPasswordAsync(path).ConfigureAwait(true);
                if (index == null) { AppendLog("已取消：未提供正确密码"); return; }

                _library.Upsert(path, index.Kind.ToString(), new FileInfo(path).Length, index.FileCount);
                RefreshLibrary();
                SelectArchive(path);
                AppendLog("已加入归档库: " + Path.GetFileName(path) + " · " + index.FileCount + " 项 · " + index.Source);
            }
            catch (Exception ex)
            {
                AppendLog("索引失败: " + ex.Message);
                MessageBox.Show(this, "无法读取该压缩包:\n" + ex.Message, "ArchiveMounter",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>索引归档；遇到加密归档弹密码框重试（最多 3 次）。用户取消返回 null。</summary>
        private async Task<ArchiveIndex> LoadIndexWithPasswordAsync(string path)
        {
            string password = _pendingPassword;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return await ArchiveIndex.LoadAsync(path, App.Engine, password).ConfigureAwait(true);
                }
                catch (ArchivePasswordRequiredException)
                {
                    string entered = PromptDialog.Ask(this, "需要密码",
                        "“" + Path.GetFileName(path) + "”是加密压缩包，请输入密码：", password);
                    if (entered == null) return null;
                    password = entered;
                }
            }
            throw new InvalidOperationException("密码错误或该压缩包无法解密");
        }

        private void OnRemoveArchive(object sender, RoutedEventArgs e)
        {
            var row = LibraryList.SelectedItem as LibraryRow;
            if (row == null) return;
            if (_mount.IsMounted)
            {
                MessageBox.Show(this, "请先卸载当前归档。", "ArchiveMounter",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _library.Remove(row.ArchivePath);
            RefreshLibrary();
            ClearSessionPanel();
        }

        private void OnContextReveal(object sender, RoutedEventArgs e)
        {
            var row = LibraryList.SelectedItem as LibraryRow;
            if (row == null) return;
            try
            {
                if (File.Exists(row.ArchivePath))
                    Process.Start("explorer.exe", "/select,\"" + row.ArchivePath + "\"");
                else
                    MessageBox.Show(this, "原压缩包已不存在：\n" + row.ArchivePath, "ArchiveMounter",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex) { AppendLog("打开失败: " + ex.Message); }
        }

        private async void OnContextMount(object sender, RoutedEventArgs e)
        {
            if (_mount.IsMounted) return;
            await MountSelectedAsync();
        }

        private void OnContextChanges(object sender, RoutedEventArgs e)
        {
            if (_mount.IsMounted) { OnShowChanges(sender, e); return; }
            var row = LibraryList.SelectedItem as LibraryRow;
            if (row == null) return;
            var summary = SafeInspect(row.ArchivePath);
            MessageBox.Show(this,
                summary == null ? "无法读取改动状态" : summary.Describe(),
                "改动明细 · " + Path.GetFileName(row.ArchivePath),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OnContextBackups(object sender, RoutedEventArgs e)
        {
            if (_mount.IsMounted) { OnShowBackups(sender, e); return; }
            var row = LibraryList.SelectedItem as LibraryRow;
            if (row == null) return;
            var bm = new BackupManager(App.Paths.BackupsDir,
                App.Settings == null ? 2 : Math.Max(0, App.Settings.BackupKeepCount));
            new BackupsWindow(row.ArchivePath, bm) { Owner = this }.ShowDialog();
        }

        private void OnLibrarySelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var row = LibraryList.SelectedItem as LibraryRow;
            if (row != null) ShowSessionPreview(row.ArchivePath);
        }

        private async void OnLibraryDoubleClick(object sender, MouseButtonEventArgs e)
        {
            var row = LibraryList.SelectedItem as LibraryRow;
            if (row == null || _mount.IsMounted) return;
            await MountSelectedAsync();
        }

        private void SelectArchive(string path)
        {
            var row = _rows.FirstOrDefault(r =>
                string.Equals(r.ArchivePath, path, StringComparison.OrdinalIgnoreCase));
            if (row != null) LibraryList.SelectedItem = row;
        }

        private void ShowSessionPanel(string title, string meta)
        {
            SessionTitle.Text = title;
            SessionMeta.Text = meta;
        }

        private void ClearSessionPanel()
        {
            ShowSessionPanel("未选择归档", "—");
            ChangeSummary.Text = "无待处理改动";
            ChangeDetail.Text = string.Empty;
            ChangesButton.IsEnabled = false;
            BackupsButton.IsEnabled = false;
        }

        private void ShowSessionPreview(string archivePath)
        {
            if (_mount.IsMounted)
            {
                ShowSessionPanel(Path.GetFileName(_mount.Session == null ? archivePath : _mount.Session.ArchivePath),
                    "挂载中 " + _mount.DriveLetter + ":");
                return;
            }
            var summary = SafeInspect(archivePath);
            long size = 0;
            try { size = new FileInfo(archivePath).Length; } catch { }
            string meta = PathUtil.FormatSize(size) + " · " +
                          (summary == null ? "改动状态未知" : summary.Describe());
            ShowSessionPanel(Path.GetFileName(archivePath), meta);
            ChangeSummary.Text = summary != null && summary.HasChanges ? "有历史改动待回写" : "无待处理改动";
            ChangeDetail.Text = summary != null && summary.HasChanges
                ? summary.Describe() + "（双击挂载时会询问是否加载改动）"
                : summary == null ? "无法读取改动状态" : string.Empty;
            ChangesButton.IsEnabled = summary != null && summary.HasChanges;
            BackupsButton.IsEnabled = true;
        }

        // ------------------------------------------------------------ 拖放

        private void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private async void OnDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            foreach (var f in files ?? Array.Empty<string>())
            {
                if (Directory.Exists(f)) continue;
                if (!ArchiveFormats.IsSupported(f))
                {
                    AppendLog("跳过不支持的文件: " + Path.GetFileName(f));
                    continue;
                }
                if (_mount.IsMounted)
                {
                    AppendLog("挂载中，暂不添加新归档: " + Path.GetFileName(f));
                    continue;
                }
                await AddArchiveAsync(f);
            }
        }

        // ------------------------------------------------------------ 挂载控制

        private async void OnMountClick(object sender, RoutedEventArgs e)
        {
            if (_mount.IsMounted)
            {
                await UnmountAsync();
                return;
            }
            await MountSelectedAsync();
        }

        private async Task MountSelectedAsync()
        {
            var row = LibraryList.SelectedItem as LibraryRow;
            if (row == null)
            {
                MessageBox.Show(this, "请先在归档库中选择一个压缩包。", "ArchiveMounter",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await MountAsync(row.ArchivePath);
        }

        private async Task MountAsync(string archivePath)
        {
            bool writable = WriteToggle.IsChecked == true;
            MountButton.IsEnabled = false;
            try
            {
                var choice = OpenChoice.LoadWithChanges;
                var summary = SafeInspect(archivePath);
                if (summary != null && summary.HasChanges)
                {
                    var answer = MessageBox.Show(this,
                        "该归档存在未回写的改动：\n" + summary.Describe() + "\n\n是否加载改动后的版本？\n" +
                        "（选择“否”将加载原始包，改动仍会保留，可随时恢复）",
                        "发现历史改动", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    choice = answer == MessageBoxResult.Yes ? OpenChoice.LoadWithChanges : OpenChoice.LoadOriginal;
                }

                if (writable)
                {
                    var confirm = MessageBox.Show(this,
                        "可写模式下，任何修改都会在卸载时写回原压缩包（会先自动备份）。\n\n" +
                        "建议先在只读模式下确认内容。是否继续以可写模式挂载？",
                        "确认可写挂载", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                    if (confirm != MessageBoxResult.OK) return;
                }

                char drive = await _mount.MountAsync(archivePath, App.Paths, App.Engine, App.Settings,
                    choice, writable, _pendingPassword);

                var it = _library.Items.FirstOrDefault(x =>
                    string.Equals(x.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase));
                if (it != null) { it.LastOpenedAt = DateTime.Now; _library.Save(); }

                AppendLog("挂载成功: " + archivePath + " -> " + drive + ":" + (writable ? "（可写）" : "（只读）"));
                ShowSessionPanel(Path.GetFileName(archivePath), "挂载中 " + drive + ":");
                UpdateUiState();
            }
            catch (ArchivePasswordRequiredException)
            {
                string entered = PromptDialog.Ask(this, "需要密码",
                    "“" + Path.GetFileName(archivePath) + "”是加密压缩包，请输入密码：", _pendingPassword);
                if (entered != null)
                {
                    _pendingPassword = entered;
                    MountButton.IsEnabled = true;
                    await MountAsync(archivePath);
                    return;
                }
                AppendLog("已取消挂载：未提供密码");
            }
            catch (Exception ex)
            {
                AppendLog("挂载失败: " + ex.Message);
                MessageBox.Show(this, "挂载失败:\n" + ex.Message, "ArchiveMounter",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (!_mount.IsMounted) MountButton.IsEnabled = true;
                UpdateUiState();
            }
        }

        private async void OnUnmountClick(object sender, RoutedEventArgs e)
        {
            await UnmountAsync();
        }

        private async Task UnmountAsync()
        {
            if (!_mount.IsMounted) return;
            UnmountButton.IsEnabled = false;
            try
            {
                var result = await _mount.UnmountAsync();
                if (result != null && !result.Success)
                {
                    MessageBox.Show(this,
                        "卸载完成，但回写未成功：\n" + result.Message +
                        "\n\n改动仍保留在本地改动区，下次打开可选择重试。",
                        "回写未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else if (result != null && !result.NothingToDo)
                {
                    string extra = result.RolledBack ? "（已回滚）" : string.Empty;
                    if (!string.IsNullOrEmpty(result.DegradedReason)) extra += "（" + result.DegradedReason + "）";
                    AppendLog("回写完成: " + result.FlushedChanges + " 项 / " +
                              PathUtil.FormatSize(result.FlushedBytes) + " · " +
                              result.Elapsed.TotalSeconds.ToString("0.0") + "s " + extra);
                }
            }
            catch (Exception ex)
            {
                AppendLog("卸载异常: " + ex.Message);
            }
            finally
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
                RefreshLibrary();
                UpdateUiState();
            }
        }

        private async void OnFlushClick(object sender, RoutedEventArgs e)
        {
            FlushButton.IsEnabled = false;
            try
            {
                AppendLog("开始回写改动…");
                var r = await _mount.FlushNowAsync();
                if (r.Success)
                    AppendLog(r.NothingToDo ? "无需回写" : "回写完成: " + r.FlushedChanges + " 项 / " +
                             PathUtil.FormatSize(r.FlushedBytes));
                else
                    AppendLog("回写失败: " + r.Message);
            }
            catch (Exception ex) { AppendLog("回写异常: " + ex.Message); }
            finally { UpdateStats(); UpdateUiState(); }
        }

        private void OnFlushProgress(FlushProgress p)
        {
            if (p == null) return;
            bool final = p.Stage == FlushStage.Done || p.Stage == FlushStage.Failed ||
                         p.Stage == FlushStage.Cancelled || p.Stage == FlushStage.RollingBack;
            if (final && string.IsNullOrEmpty(p.Message))
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
                return;
            }
            ProgressPanel.Visibility = Visibility.Visible;
            int pct = 0;
            if (p.TotalEntries > 0) pct = (int)Math.Round(100.0 * p.DoneEntries / p.TotalEntries);
            else if (p.TotalBytes > 0) pct = (int)Math.Round(100.0 * p.DoneBytes / p.TotalBytes);
            if (final && p.Stage == FlushStage.Done) pct = 100;
            FlushProgressBar.Value = Math.Max(0, Math.Min(100, pct));
            string stage = p.Stage.ToString();
            FlushProgressText.Text = stage + (p.TotalEntries > 0
                ? " " + p.DoneEntries + "/" + p.TotalEntries
                : string.Empty) + (string.IsNullOrEmpty(p.Message) ? string.Empty : " · " + p.Message);
            StatusRight.Text = FlushProgressText.Text;
            if (final) AppendLog("回写阶段: " + FlushProgressText.Text);
        }

        private async void OnWriteToggleChanged(object sender, RoutedEventArgs e)
        {
            if (!_mount.IsMounted || _mount.Session == null) return;
            bool want = WriteToggle.IsChecked == true;
            if (want)
            {
                var ok = MessageBox.Show(this,
                    "切换到可写模式后，修改将在卸载时写回原压缩包。是否继续？",
                    "切换为可写", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (ok != MessageBoxResult.OK)
                {
                    WriteToggle.IsChecked = false;
                    return;
                }
                try
                {
                    var r = await _mount.Session.SwitchToWritableAsync();
                    if (r != null && !r.Success) AppendLog("切换可写后回写失败: " + r.Message);
                    AppendLog("已切换为可写模式");
                }
                catch (Exception ex) { AppendLog("切换失败: " + ex.Message); }
            }
            else
            {
                _mount.Session.SwitchToReadOnly();
                AppendLog("已切换为只读保护模式（已有改动保留在改动区）");
            }
            UpdateUiState();
        }

        private void OnOpenDrive(object sender, RoutedEventArgs e)
        {
            if (!_mount.IsMounted) return;
            MountService.OpenInExplorer(_mount.DriveLetter);
        }

        // ------------------------------------------------------------ 改动 / 备份 / 设置

        private async void OnShowChanges(object sender, RoutedEventArgs e)
        {
            var session = _mount.Session;
            if (session == null) return;
            System.Collections.Generic.List<ArchiveMounter.Core.Overlay.ChangeRecord> records;
            int count;
            long bytes;
            try
            {
                var journal = session.FileSystem.Journal;
                records = journal.PendingWriteBack();
                count = records.Count;
                bytes = journal.PendingBytes();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "读取改动失败:\n" + ex.Message, "ArchiveMounter",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var win = new ChangesWindow { Owner = this };
            win.Bind(Path.GetFileName(session.ArchivePath) + " · 待回写 " + count + " 项 · " + PathUtil.FormatSize(bytes),
                records, canExport: true, canDiscard: session.Writable);
            bool? r = win.ShowDialog();

            if (win.DiscardRequested)
            {
                int n = _mount.DiscardChanges();
                AppendLog("已丢弃 " + n + " 项改动");
                RefreshLibrary();
                UpdateStats();
                return;
            }
            if (!string.IsNullOrEmpty(win.ExportTarget))
            {
                try
                {
                    AppendLog("正在导出为新压缩包: " + win.ExportTarget);
                    var res = await session.Flush.ExportAsync(win.ExportTarget);
                    AppendLog(res.Success
                        ? "导出完成: " + win.ExportTarget
                        : "导出失败: " + res.Message);
                }
                catch (Exception ex) { AppendLog("导出异常: " + ex.Message); }
            }
            if (r == null) return;
        }

        private void OnShowBackups(object sender, RoutedEventArgs e)
        {
            string archivePath = _mount.Session != null
                ? _mount.Session.ArchivePath
                : (LibraryList.SelectedItem as LibraryRow) == null
                    ? null
                    : ((LibraryRow)LibraryList.SelectedItem).ArchivePath;
            if (string.IsNullOrEmpty(archivePath)) return;
            var bm = _mount.Session != null && _mount.Session.Backups != null
                ? _mount.Session.Backups
                : new BackupManager(App.Paths.BackupsDir,
                    App.Settings == null ? 2 : Math.Max(0, App.Settings.BackupKeepCount));
            new BackupsWindow(archivePath, bm) { Owner = this }.ShowDialog();
        }

        private void OnOpenSettings(object sender, RoutedEventArgs e)
        {
            var win = new SettingsWindow(App.Settings, App.Engine, BuildStorageSummary) { Owner = this };
            if (win.ShowDialog() != true) return;
            AppendLog("设置已保存（回写策略将在下次挂载时生效）");
            if (_mount.AutoFlusher != null) _mount.AutoFlusher.Apply(App.Settings);
            UpdateStats();
            UpdateUiState();
        }

        private string BuildStorageSummary()
        {
            string storage = "数据目录: " + App.Paths.DataDir;
            try
            {
                long size = 0;
                if (Directory.Exists(App.Paths.DataDir))
                {
                    foreach (var f in Directory.EnumerateFiles(App.Paths.DataDir, "*", SearchOption.AllDirectories))
                    {
                        try { size += new FileInfo(f).Length; } catch { }
                    }
                }
                storage += "  ·  当前占用 " + PathUtil.FormatSize(size);
            }
            catch { }
            return storage;
        }

        private void OnOpenLogDir(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = App.Paths.LogDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", dir);
            }
            catch (Exception ex) { AppendLog("打开日志目录失败: " + ex.Message); }
        }

        private void OnClearLog(object sender, RoutedEventArgs e)
        {
            _log.Clear();
            AppendLog("日志已清空（磁盘日志仍保留在 data\\logs）");
        }

        // ------------------------------------------------------------ UI 状态

        private void UpdateUiState()
        {
            bool mounted = _mount.IsMounted;
            MountButton.Content = mounted ? "卸载" : "挂载";
            MountButton.Style = (Style)FindResource(mounted ? "Btn.Base" : "Btn.Primary");
            MountButton.IsEnabled = mounted || DokanMounter.Probe().Available;
            UnmountButton.IsEnabled = mounted;
            AddButton.IsEnabled = !mounted;
            RemoveButton.IsEnabled = !mounted;
            ChangesButton.IsEnabled = mounted ? _mount.Session != null : ((LibraryList.SelectedItem as LibraryRow) != null);
            BackupsButton.IsEnabled = mounted ? _mount.Session != null : ((LibraryList.SelectedItem as LibraryRow) != null);
            WriteToggle.IsEnabled = !mounted || _mount.Session != null;
            if (mounted && _mount.Session != null)
                WriteToggle.IsChecked = _mount.Session.Writable;

            MountBadge.Visibility = mounted ? Visibility.Visible : Visibility.Collapsed;
            if (mounted)
            {
                MountBadgeText.Text = _mount.DriveLetter + ": · " +
                                      (_mount.Session != null && _mount.Session.Writable ? "可写" : "只读");
                MountDot.Fill = (System.Windows.Media.Brush)FindResource(
                    _mount.Session != null && _mount.Session.Writable ? "B.Warn" : "B.Ok");
                ShowSessionPanel(Path.GetFileName(_mount.Session.ArchivePath),
                    "挂载中 " + _mount.DriveLetter + ": · " + _mount.Session.FileSystem.DescribeStats());
                StatusRight.Text = "已挂载 " + _mount.DriveLetter + ":";
            }
            else
            {
                StatusRight.Text = "空闲";
            }
            UpdateStats();
            UpdateTray();
        }

        private void UpdateStats()
        {
            var session = _mount.Session;
            if (session == null)
            {
                FlushButton.IsEnabled = false;
                return;
            }
            try
            {
                var journal = session.FileSystem.Journal;
                int pending = journal.PendingWriteBack().Count;
                long bytes = journal.PendingBytes();
                string auto = _mount.AutoFlusher == null ? string.Empty : DescribeAutoFlush();
                if (pending == 0)
                {
                    ChangeSummary.Text = "无待处理改动";
                    ChangeDetail.Text = session.FileSystem.DescribeStats() + auto;
                    FlushButton.IsEnabled = false;
                }
                else
                {
                    ChangeSummary.Text = "待回写 " + pending + " 项 · " + PathUtil.FormatSize(bytes);
                    ChangeDetail.Text = session.FileSystem.DescribeStats() + auto;
                    FlushButton.IsEnabled = session.Writable;
                }
            }
            catch (Exception ex)
            {
                ChangeDetail.Text = "统计失败: " + ex.Message;
            }
        }

        private string DescribeAutoFlush()
        {
            var f = _mount.AutoFlusher;
            if (f == null) return string.Empty;
            if (!string.IsNullOrEmpty(f.LastError)) return "  ·  自动回写失败: " + f.LastError;
            switch (f.Policy)
            {
                case IdleFlushPolicy.OnUnmount:
                    return "  ·  回写策略: 仅卸载时";
                case IdleFlushPolicy.Immediate:
                    return "  ·  回写策略: 立即";
                default:
                    return "  ·  回写策略: 空闲 " + f.IdleSeconds + "s / 阈值 " +
                           PathUtil.FormatSize(f.BytesThreshold);
            }
        }

        private void AppendLog(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
            _log.Add(line);
            while (_log.Count > 500) _log.RemoveAt(0);
            try { LogScroll.ScrollToEnd(); } catch { }
        }

        private void RunOnUi(Action action)
        {
            if (Dispatcher.CheckAccess()) action();
            else Dispatcher.BeginInvoke(action);
        }

        private void RunOnUiAsync(Func<Task> action)
        {
            Dispatcher.BeginInvoke(new Action(async () => { try { await action(); } catch { } }));
        }
    }
}
