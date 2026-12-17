using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ArchiveMounter.App
{
    /// <summary>
    /// 轻量单行输入对话框（加密归档的密码输入）。
    /// <para>密码明文永不落盘；调用方负责用完清空字符串引用。</para>
    /// </summary>
    public sealed class PromptDialog : Window
    {
        private readonly PasswordBox _box;
        private readonly CheckBox _show;

        private PromptDialog(string title, string prompt, string initial = null)
        {
            Title = title;
            Width = 420;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;

            var root = new StackPanel { Margin = new Thickness(20) };
            root.Children.Add(new TextBlock
            {
                Text = prompt,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });

            _box = new PasswordBox
            {
                Height = 30,
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 13
            };
            if (initial != null) _box.Password = initial;
            root.Children.Add(_box);

            var plain = new TextBox
            {
                Height = 30,
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 13,
                Visibility = Visibility.Collapsed,
                Text = initial ?? string.Empty
            };
            root.Children.Add(plain);

            _show = new CheckBox { Content = "显示密码", Margin = new Thickness(0, 8, 0, 0) };
            _show.Checked += (s, e) => { plain.Text = _box.Password; _box.Visibility = Visibility.Collapsed; plain.Visibility = Visibility.Visible; plain.Focus(); plain.CaretIndex = plain.Text.Length; };
            _show.Unchecked += (s, e) => { _box.Password = plain.Text; plain.Visibility = Visibility.Collapsed; _box.Visibility = Visibility.Visible; _box.Focus(); };
            root.Children.Add(_show);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0)
            };
            var ok = new Button { Content = "确定", Width = 84, Height = 30, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var cancel = new Button { Content = "取消", Width = 84, Height = 30, IsCancel = true };
            ok.Click += (s, e) => { Password = _show.IsChecked == true ? plain.Text : _box.Password; DialogResult = true; };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);

            Content = root;
            Loaded += (s, e) => { _box.Focus(); };
        }

        /// <summary>用户输入的密码；取消时为 null。</summary>
        public string Password { get; private set; }

        public static string Ask(Window owner, string title, string prompt, string initial = null)
        {
            var dlg = new PromptDialog(title, prompt, initial);
            if (owner != null && owner.IsLoaded) dlg.Owner = owner;
            return dlg.ShowDialog() == true ? dlg.Password : null;
        }
    }
}
