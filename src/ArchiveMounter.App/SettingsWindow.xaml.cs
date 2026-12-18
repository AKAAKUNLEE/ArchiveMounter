using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using ArchiveMounter.App.Services;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.App
{
    /// <summary>设置面板：把 AppSettings 的全部字段接到界面，保存后立即生效（内存 + settings.json）。</summary>
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly ArchiveMounter.Core.Archive.SevenZipEngine _engine;
        private readonly Func<string> _storageSummary;

        public SettingsWindow(AppSettings settings, ArchiveMounter.Core.Archive.SevenZipEngine engine,
            Func<string> storageSummary = null)
        {
            InitializeComponent();
            _settings = settings;
            _engine = engine;
            _storageSummary = storageSummary;
            FillDrives();
            FillEnums();
            LoadValues();
            StorageText.Text = _storageSummary == null ? string.Empty : _storageSummary();
            UpdateAssocStatus();
        }

        private void FillDrives()
        {
            DriveCombo.Items.Add(new DriveItem { Letter = '\0', Text = "自动挑选（推荐）" });
            var used = DriveLetters.Used();
            var reserved = MountService.ParseReserved(_settings);
            foreach (var c in DriveLetters.Candidates())
            {
                string text = c + ":";
                if (reserved.Contains(c)) text += "（保留）";
                else if (!used.Contains(c)) text += "（空闲）";
                else text += "（已占用）";
                DriveCombo.Items.Add(new DriveItem { Letter = c, Text = text });
            }
        }

        private void FillEnums()
        {
            PolicyCombo.Items.Add(new PolicyItem { Value = IdleFlushPolicy.Idle, Text = "空闲时自动回写（推荐）" });
            PolicyCombo.Items.Add(new PolicyItem { Value = IdleFlushPolicy.OnUnmount, Text = "仅卸载时回写" });
            PolicyCombo.Items.Add(new PolicyItem { Value = IdleFlushPolicy.Immediate, Text = "每次改动立即回写（较慢）" });

            LogLevelCombo.Items.Add("Debug");
            LogLevelCombo.Items.Add("Info");
            LogLevelCombo.Items.Add("Warn");
            LogLevelCombo.Items.Add("Error");

            MirrorFormatCombo.Items.Add(".zip（资源管理器可直接打开）");
            MirrorFormatCombo.Items.Add(".7z（体积更小）");
        }

        private void LoadValues()
        {
            char want = '\0';
            if (!string.IsNullOrWhiteSpace(_settings.LastMountDrive))
            {
                string s = _settings.LastMountDrive.Trim().TrimEnd(':');
                if (s.Length == 1) want = char.ToUpperInvariant(s[0]);
            }
            DriveCombo.SelectedIndex = 0;
            foreach (DriveItem it in DriveCombo.Items)
            {
                if (it.Letter == want) { DriveCombo.SelectedItem = it; break; }
            }

            AutoOpenCheck.IsChecked = _settings.AutoOpenOnMount;
            WritableDefaultCheck.IsChecked = _settings.WritableByDefault;

            foreach (PolicyItem it in PolicyCombo.Items)
            {
                if (it.Value == _settings.FlushPolicy) { PolicyCombo.SelectedItem = it; break; }
            }
            IdleSecondsBox.Text = _settings.IdleFlushSeconds.ToString(CultureInfo.InvariantCulture);
            ThresholdBox.Text = (_settings.FlushBytesThreshold / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture);
            BackupCheck.IsChecked = _settings.BackupBeforeWriteBack;
            KeepBox.Text = _settings.BackupKeepCount.ToString(CultureInfo.InvariantCulture);

            CacheBox.Text = _settings.SpoolCacheMb.ToString(CultureInfo.InvariantCulture);
            LogLevelCombo.SelectedIndex = (int)_settings.LogLevel;
            EngineText.Text = DescribeEngine();

            MirrorEnabledCheck.IsChecked = _settings.MirrorEnabled;
            MirrorKeepBox.Text = _settings.MirrorKeepCount.ToString(CultureInfo.InvariantCulture);
            MirrorFormatCombo.SelectedIndex = string.Equals(_settings.MirrorFormat, ".7z", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            MirrorThresholdBox.Text = _settings.MirrorConvertThresholdMb.ToString(CultureInfo.InvariantCulture);
            MirrorLimitBox.Text = _settings.MirrorConvertLimitMb.ToString(CultureInfo.InvariantCulture);
            RefreshMirrorUsage();

            ReservedBox.Text = _settings.ReservedDrives ?? string.Empty;
            MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
            FlushOnExitCheck.IsChecked = _settings.FlushOnExit;
            AssocBox.Text = _settings.AssocExtensions ?? string.Empty;
            try { AutoStartCheck.IsChecked = PortableIntegration.IsAutoStartEnabled(); } catch { }
        }

        private void UpdateAssocStatus()
        {
            try
            {
                int n = PortableIntegration.AssociatedCount();
                AssocStatusText.Text = n == 0
                    ? "当前未注册任何关联"
                    : "已关联 " + n + " 种扩展名（以系统“默认应用”为准）";
            }
            catch (Exception ex) { AssocStatusText.Text = "读取关联状态失败: " + ex.Message; }
        }

        private string[] ExtensionsFromBox()
        {
            string raw = (AssocBox.Text ?? string.Empty).Trim();
            if (raw.Length == 0) return PortableIntegration.AssocExtensions;
            return raw.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private void OnRegisterAssoc(object sender, RoutedEventArgs e)
        {
            string err;
            if (PortableIntegration.RegisterFileAssociations(ExtensionsFromBox(), out err))
                AssocStatusText.Text = "已写入 HKCU，若未立即生效可注销一次或在“默认应用”里确认";
            else
                Warn("注册文件关联失败: " + err);
            UpdateAssocStatus();
        }

        private void OnRemoveAssoc(object sender, RoutedEventArgs e)
        {
            string err;
            if (!PortableIntegration.RemoveFileAssociations(out err))
                Warn("移除文件关联失败: " + err);
            UpdateAssocStatus();
        }

        private string DescribeEngine()
        {
            if (_engine == null) return "未初始化";
            try
            {
                return "7z.exe: " + _engine.ExePath + Environment.NewLine +
                       "版本: " + (_engine.Available ? _engine.VersionQuick() : "不可用");
            }
            catch (Exception ex) { return "读取引擎信息失败: " + ex.Message; }
        }

        private void OnDiagnose(object sender, RoutedEventArgs e)
        {
            if (_engine == null) return;
            string text;
            try
            {
                text = "7z.exe: " + _engine.ExePath + Environment.NewLine +
                       "存在: " + (_engine.Available ? "是" : "否") + Environment.NewLine +
                       "版本: " + _engine.VersionQuick() + Environment.NewLine +
                       "同目录 7z.dll: " + (File.Exists(Path.Combine(
                           Path.GetDirectoryName(_engine.ExePath) ?? string.Empty, "7z.dll")) ? "存在" : "缺失（仅影响自解压/部分编解码）");
            }
            catch (Exception ex) { text = "诊断失败: " + ex.Message; }
            MessageBox.Show(this, text, "7-Zip 引擎诊断",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OnSave(object sender, RoutedEventArgs e)
        {
            int idle, keep, cache;
            double thr;
            if (!int.TryParse(IdleSecondsBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out idle) || idle < 1)
            {
                Warn("空闲回写等待必须是 ≥1 的整数秒"); return;
            }
            if (!double.TryParse(ThresholdBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out thr) || thr < 0)
            {
                Warn("改动量阈值必须是非负数字（MB）"); return;
            }
            if (!int.TryParse(KeepBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out keep) || keep < 1)
            {
                Warn("备份保留份数必须是 ≥1 的整数"); return;
            }
            if (!int.TryParse(CacheBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out cache) || cache < 64)
            {
                Warn("缓存上限必须 ≥64 MB"); return;
            }

            var drive = DriveCombo.SelectedItem as DriveItem;
            _settings.LastMountDrive = drive == null || drive.Letter == '\0' ? string.Empty : drive.Letter.ToString();
            _settings.AutoOpenOnMount = AutoOpenCheck.IsChecked == true;
            _settings.WritableByDefault = WritableDefaultCheck.IsChecked == true;

            var policy = PolicyCombo.SelectedItem as PolicyItem;
            _settings.FlushPolicy = policy == null ? IdleFlushPolicy.Idle : policy.Value;
            _settings.IdleFlushSeconds = idle;
            _settings.FlushBytesThreshold = (long)(thr * 1024 * 1024);
            _settings.BackupBeforeWriteBack = BackupCheck.IsChecked == true;
            _settings.BackupKeepCount = keep;

            _settings.SpoolCacheMb = cache;
            _settings.LogLevel = (LogLevel)Math.Max(0, LogLevelCombo.SelectedIndex);
            FileLog.SetLevel(_settings.LogLevel);

            // 镜像另存工作区
            int mirrorKeep;
            if (!int.TryParse(MirrorKeepBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out mirrorKeep) ||
                mirrorKeep < 1 || mirrorKeep > 3)
            {
                Warn("镜像保留档位必须是 1~3 的整数"); return;
            }
            int mirrorThreshold;
            if (!int.TryParse(MirrorThresholdBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out mirrorThreshold) ||
                mirrorThreshold < 0)
            {
                Warn("预转换阈值必须是非负整数（MB）"); return;
            }
            int mirrorLimit;
            if (!int.TryParse(MirrorLimitBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out mirrorLimit) ||
                mirrorLimit < 0)
            {
                Warn("转换上限必须是非负整数（MB，0 表示不限制）"); return;
            }
            _settings.MirrorEnabled = MirrorEnabledCheck.IsChecked == true;
            _settings.MirrorKeepCount = mirrorKeep;
            _settings.MirrorFormat = MirrorFormatCombo.SelectedIndex == 1 ? ".7z" : ".zip";
            _settings.MirrorConvertThresholdMb = mirrorThreshold;
            _settings.MirrorConvertLimitMb = mirrorLimit;

            // 保留盘符：逐项规范化，非法项丢弃并提示
            var reserved = new List<char>();
            foreach (var part in (ReservedBox.Text ?? string.Empty)
                .Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                char c = DriveLetters.Normalize(part);
                if (c == '\0') { Warn("保留盘符中的“" + part + "”不是合法盘符，已忽略"); continue; }
                if (!reserved.Contains(c)) reserved.Add(c);
            }
            var chosen = DriveCombo.SelectedItem as DriveItem;
            if (chosen != null && chosen.Letter != '\0' && reserved.Contains(chosen.Letter))
            {
                Warn("首选盘符 " + chosen.Letter + ": 同时在保留列表中，请二者择一");
                return;
            }
            _settings.ReservedDrives = string.Join(";", reserved);
            _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
            _settings.FlushOnExit = FlushOnExitCheck.IsChecked == true;
            _settings.AssocExtensions = string.Join(";", ExtensionsFromBox().Select(x => x.Trim()).Where(x => x.Length > 0));

            // 开机自启：状态变化时才动注册表
            bool wantAutoStart = AutoStartCheck.IsChecked == true;
            if (wantAutoStart != PortableIntegration.IsAutoStartEnabled())
            {
                string err;
                if (!PortableIntegration.SetAutoStart(wantAutoStart, out err))
                    Warn("开机自启设置失败（不影响其它设置）: " + err);
            }

            _settings.Save();

            DialogResult = true;
        }

        private void RefreshMirrorUsage()
        {
            try
            {
                var store = MountService.GetMirrorStore(App.Paths, _settings);
                if (store == null) { MirrorUsageText.Text = string.Empty; return; }
                int n = store.Enumerate().Count;
                MirrorUsageText.Text = n == 0
                    ? "当前无镜像工作区（0 档）"
                    : n + " 个镜像工作区，共占用 " + ArchiveMounter.Core.Archive.PathUtil.FormatSize(store.TotalBytes());
            }
            catch (Exception ex) { MirrorUsageText.Text = "读取工作区失败: " + ex.Message; }
        }

        private void OnManageMirrors(object sender, RoutedEventArgs e)
        {
            var store = MountService.GetMirrorStore(App.Paths, _settings);
            if (store == null) return;
            var w = new MirrorWindow(store) { Owner = this };
            w.ShowDialog();
            RefreshMirrorUsage();
        }

        private void Warn(string msg)
        {
            MessageBox.Show(this, msg, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private sealed class DriveItem
        {
            public char Letter { get; set; }
            public string Text { get; set; }
            public override string ToString() { return Text; }
        }

        private sealed class PolicyItem
        {
            public IdleFlushPolicy Value { get; set; }
            public string Text { get; set; }
            public override string ToString() { return Text; }
        }
    }
}
