using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.App.Services
{
    /// <summary>
    /// 托盘图标：菜单每次弹出前重建，避免状态过期。
    /// </summary>
    public sealed class TrayIcon : IDisposable
    {
        private readonly NotifyIcon _icon;
        private readonly Dictionary<string, Action> _actions = new Dictionary<string, Action>();
        private readonly Dictionary<string, string> _labels = new Dictionary<string, string>();
        private readonly List<string> _order = new List<string>();
        private readonly string _title;
        private string _status = "空闲";
        private Icon _idleIcon;
        private Icon _mountedIcon;

        /// <param name="title">提示气泡与菜单标题使用的名字</param>
        /// <param name="exitText">“退出”菜单项文本</param>
        /// <param name="onExit">退出回调（应负责真正 Shutdown）</param>
        /// <param name="doubleClick">双击托盘</param>
        public TrayIcon(string title, string exitText, Action onExit, Action doubleClick)
        {
            _title = string.IsNullOrWhiteSpace(title) ? "ArchiveMounter" : title;

            _icon = new NotifyIcon
            {
                Icon = LoadIcon(false),
                Text = _title,
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip()
            };
            _icon.ContextMenuStrip.Opening += (s, e) => RebuildMenu(exitText, onExit);
            _icon.DoubleClick += (s, e) => { if (doubleClick != null) doubleClick(); };
        }

        /// <summary>登记/覆盖一个菜单动作。调用顺序即菜单顺序。</summary>
        public void SetAction(string key, string text, Action action)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (!_labels.ContainsKey(key)) _order.Add(key);
            _labels[key] = text ?? key;
            _actions[key] = action;
        }

        public void RemoveAction(string key)
        {
            if (key == null) return;
            _order.Remove(key);
            _labels.Remove(key);
            _actions.Remove(key);
        }

        /// <summary>更新状态（会同时更新托盘提示与已登记的“状态行”）。</summary>
        public void SetStatus(string status, bool mounted = false)
        {
            _status = status ?? string.Empty;
            if (_icon == null) return;
            try
            {
                _icon.Text = Trim(_title + (_status.Length > 0 ? " · " + _status : string.Empty), 63);
                _icon.Icon = LoadIcon(mounted);
            }
            catch { }
        }

        public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
        {
            try { _icon.ShowBalloonTip(4000, title, text, icon); } catch { }
        }

        private void Invoke(string key)
        {
            Action a;
            if (!_actions.TryGetValue(key, out a) || a == null) return;
            try { a(); }
            catch (Exception ex) { FileLog.Warn("托盘动作 " + key + " 失败: " + ex.Message); }
        }

        private void RebuildMenu(string exitText, Action onExit)
        {
            var menu = _icon.ContextMenuStrip;
            if (menu == null) return;
            menu.Items.Clear();

            var head = new ToolStripMenuItem(_title + (_status.Length > 0 ? " · " + _status : string.Empty))
            { Enabled = false };
            menu.Items.Add(head);
            menu.Items.Add(new ToolStripSeparator());

            foreach (var key in _order)
            {
                string label;
                if (!_labels.TryGetValue(key, out label)) continue;
                if (label == "-") { menu.Items.Add(new ToolStripSeparator()); continue; }
                string captured = key;
                var item = new ToolStripMenuItem(label);
                item.Click += (s, e) => Invoke(captured);
                menu.Items.Add(item);
            }

            menu.Items.Add(new ToolStripSeparator());
            var exit = new ToolStripMenuItem(string.IsNullOrEmpty(exitText) ? "退出" : exitText);
            exit.Click += (s, e) => { if (onExit != null) onExit(); };
            menu.Items.Add(exit);
        }

        private static string Trim(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "ArchiveMounter";
            return s.Length <= max ? s : s.Substring(0, max - 1) + "…";
        }

        /// <summary>图标：优先使用随包的 app.ico / app-mounted.ico，缺失时用系统图标兜底。</summary>
        private Icon LoadIcon(bool mounted)
        {
            try
            {
                if (_idleIcon == null)
                {
                    string ico = Path.Combine(AppContext.BaseDirectory, "app.ico");
                    if (File.Exists(ico)) _idleIcon = new Icon(ico, 32, 32);
                }
                if (_mountedIcon == null)
                {
                    string ico = Path.Combine(AppContext.BaseDirectory, "app-mounted.ico");
                    if (File.Exists(ico)) _mountedIcon = new Icon(ico, 32, 32);
                }
                if (mounted && _mountedIcon != null) return _mountedIcon;
                if (_idleIcon != null) return _idleIcon;
                return SystemIcons.Application;
            }
            catch (Exception ex)
            {
                FileLog.Warn("加载托盘图标失败: " + ex.Message);
                return SystemIcons.Application;
            }
        }

        public void Dispose()
        {
            try
            {
                if (_icon != null)
                {
                    _icon.Visible = false;
                    if (_icon.ContextMenuStrip != null) _icon.ContextMenuStrip.Dispose();
                    _icon.Dispose();
                }
            }
            catch { }
            if (_idleIcon != null) { try { _idleIcon.Dispose(); } catch { } }
            if (_mountedIcon != null) { try { _mountedIcon.Dispose(); } catch { } }
            GC.SuppressFinalize(this);
        }
    }
}
