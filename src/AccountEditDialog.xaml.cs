using System;
using System.Windows;
using System.Windows.Media;
using NTEServerSwitch.Core;
using NTEServerSwitch.Themes;

namespace NTEServerSwitch
{
    public partial class AccountEditDialog : Window
    {
        public string AccountAlias { get; private set; } = string.Empty;

        public string AccountNote { get; private set; } = string.Empty;

        public bool ShouldOverwriteExisting
        {
            get { return DuplicatePanel.Visibility == Visibility.Visible && OverwriteRadio.IsChecked == true; }
        }

        public AccountEditDialog(
            ServerChannel channel,
            LiveLoginInfo liveInfo,
            bool isEditMode,
            string initialAlias,
            string initialNote,
            string duplicateAccountAlias = null)
        {
            InitializeComponent();
            ThemeManager.ApplyToWindow(this);

            Title = isEditMode ? "编辑账号信息" : "记录当前账号";
            TitleText.Text = isEditMode ? "编辑账号信息" : "记录当前账号";
            SaveButton.Content = isEditMode ? "保存修改" : "保存记录";

            Color accentColor = ParseColor(channel?.AccentColor ?? "#3B82F6");
            var accentBrush = new SolidColorBrush(accentColor);
            accentBrush.Freeze();
            var softBrush = new SolidColorBrush(Color.FromArgb(40, accentColor.R, accentColor.G, accentColor.B));
            softBrush.Freeze();

            ChannelDot.Fill = accentBrush;
            ChannelBadge.Background = softBrush;
            ChannelBadgeText.Foreground = accentBrush;
            ChannelBadgeText.Text = channel?.DisplayName ?? "未知";

            if (isEditMode || liveInfo == null)
            {
                LiveInfoPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                DetectedUidText.Text = string.IsNullOrEmpty(liveInfo.DetectedUid) ? "未识别（仍可正常保存快照）" : liveInfo.DetectedUid;
                string role = string.IsNullOrEmpty(liveInfo.RoleName)
                                  ? "未在近期日志中读到"
                                  : liveInfo.RoleName + (string.IsNullOrEmpty(liveInfo.RoleLevel) ? string.Empty : " Lv." + liveInfo.RoleLevel);
                DetectedRoleText.Text = role;
                DetectedContactText.Text = string.IsNullOrEmpty(liveInfo.ContactHint) ? "—" : liveInfo.ContactHint;
                DetectedSizeText.Text = liveInfo.AuthFileCount + " 个受管文件 · " + PathUtil.FormatBytes(liveInfo.AuthFileBytes);
            }

            if (!isEditMode && !string.IsNullOrEmpty(duplicateAccountAlias))
            {
                DuplicatePanel.Visibility = Visibility.Visible;
                DuplicateHintText.Text = "本服已有相同 UID 记录「" + duplicateAccountAlias + "」，请选择保存方式：";
            }

            AliasTextBox.Text = initialAlias ?? string.Empty;
            NoteTextBox.Text = initialNote ?? string.Empty;
            Loaded += delegate
            {
                AliasTextBox.Focus();
                AliasTextBox.SelectAll();
            };
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            string alias = AliasTextBox.Text.Trim();
            if (string.IsNullOrEmpty(alias))
            {
                ModernMessageBox.Show(this, "请输入账号备注名，方便切换时区分。", "提示",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                AliasTextBox.Focus();
                return;
            }

            AccountAlias = alias;
            AccountNote = NoteTextBox.Text.Trim();
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private static Color ParseColor(string hex)
        {
            try
            {
                return (Color)ColorConverter.ConvertFromString(hex);
            }
            catch
            {
                return Color.FromRgb(0x3B, 0x82, 0xF6);
            }
        }
    }
}
