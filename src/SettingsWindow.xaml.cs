using System.Collections.Generic;
using System.Windows;
using NTEServerSwitch.Core;
using NTEServerSwitch.Themes;

namespace NTEServerSwitch
{
    /// <summary>
    /// 设置窗口（复刻上游 v1.2.3 并适配双主题）：管理「要缓存哪些区服的 SDK 资源」。
    /// 点确定才写盘，取消不会改动内存里的配置。
    /// </summary>
    public partial class SettingsWindow : Window
    {
        private readonly AppConfig _config;

        public SettingsWindow(AppConfig config, bool firstRun)
        {
            InitializeComponent();
            _config = config;

            if (firstRun)
            {
                Title = "选择要缓存的资源";
                TitleText.Text = "选择要缓存的资源";
                IntroText.Text = "第一次运行，先确认一下要缓存哪些区服。" +
                                 "勾选的会在「更新资源缓存」时下载，切换时直接覆盖游戏文件；" +
                                 "没勾选的不占硬盘。以后随时可以在左侧「资源缓存设置」里修改。";
            }

            OfficialCheckBox.IsChecked = _config.IsEnabled(ServerChannel.Official);
            BilibiliCheckBox.IsChecked = _config.IsEnabled(ServerChannel.Bilibili);
            GlobalCheckBox.IsChecked = _config.IsEnabled(ServerChannel.Global);
            TaiwanCheckBox.IsChecked = _config.IsEnabled(ServerChannel.Taiwan);

            Loaded += delegate { ThemeManager.ApplyToWindow(this); };
        }

        /// <summary>确定并且确实改了勾选才为 true，调用方据此决定要不要重新同步资源。</summary>
        public bool Changed { get; private set; }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            var channels = new List<ChannelId>();
            if (OfficialCheckBox.IsChecked == true)
            {
                channels.Add(ChannelId.Official);
            }
            if (BilibiliCheckBox.IsChecked == true)
            {
                channels.Add(ChannelId.Bilibili);
            }
            if (GlobalCheckBox.IsChecked == true)
            {
                channels.Add(ChannelId.Global);
            }
            if (TaiwanCheckBox.IsChecked == true)
            {
                channels.Add(ChannelId.Taiwan);
            }

            if (channels.Count < 2)
            {
                HintText.Text = "至少要勾选两个区服：缓存的是区服之间的差异文件，只勾一个没法对比。";
                return;
            }

            HintText.Text = string.Empty;
            Changed = _config.SetEnabledChannels(channels);
            DialogResult = true;
        }
    }
}
