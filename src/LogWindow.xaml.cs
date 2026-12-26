using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using Microsoft.Win32;
using NTEServerSwitch.Core;
using NTEServerSwitch.Themes;

namespace NTEServerSwitch
{
    public partial class LogWindow : Window
    {
        private readonly LogService _log = LogService.Instance;
        private readonly ICollectionView _view;
        private bool _allowClose;

        public LogWindow()
        {
            InitializeComponent();
            ThemeManager.ApplyToWindow(this);

            _view = CollectionViewSource.GetDefaultView(_log.Entries);
            _view.Filter = MatchFilter;
            LogList.ItemsSource = _view;
            UpdateCount();

            _log.Entries.CollectionChanged += OnEntriesChanged;
            Closing += OnClosing;
            Closed += delegate { _log.Entries.CollectionChanged -= OnEntriesChanged; };
        }

        public void ForceClose()
        {
            _allowClose = true;
            Close();
        }

        private bool MatchFilter(object item)
        {
            string keyword = FilterTextBox?.Text?.Trim();
            if (string.IsNullOrEmpty(keyword))
            {
                return true;
            }
            var entry = item as LogEntry;
            if (entry == null)
            {
                return false;
            }
            return (entry.Message?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0
                   || (entry.LevelText?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;
        }

        private void FilterTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            FilterPlaceholder.Visibility = string.IsNullOrEmpty(FilterTextBox.Text)
                                               ? Visibility.Visible
                                               : Visibility.Collapsed;
            _view.Refresh();
            UpdateCount();
        }

        private void OnClosing(object sender, CancelEventArgs e)
        {
            if (_allowClose)
            {
                return;
            }
            e.Cancel = true;
            Hide();
        }

        private void OnEntriesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            UpdateCount();
            ScrollToEnd();
        }

        private void UpdateCount()
        {
            CountText.Text = "共 " + _log.Entries.Count + " 条记录 · 文件：" +
                             (_log.FilePath ?? "未初始化");
        }

        private void ScrollToEnd()
        {
            int count = LogList.Items.Count;
            if (count == 0)
            {
                return;
            }
            try
            {
                LogList.ScrollIntoView(LogList.Items[count - 1]);
            }
            catch
            {
                // 视图尚未生成时忽略。
            }
        }

        private void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "导出日志",
                Filter = "日志文件 (*.log)|*.log|文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
                FileName = "异环切服器日志-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log",
                InitialDirectory = AppPaths.LogDirectory
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            if (_log.ExportTo(dialog.FileName))
            {
                ModernMessageBox.Show(this, "日志已导出到：\n" + dialog.FileName, "导出成功",
                                MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                ModernMessageBox.Show(this, "导出失败，请检查目标路径是否可写。", "导出失败",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            var builder = new StringBuilder();
            foreach (LogEntry entry in _log.Entries)
            {
                builder.AppendLine(entry.ToLine());
            }

            if (builder.Length == 0)
            {
                ModernMessageBox.Show(this, "当前没有日志。", "提示",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                Clipboard.SetText(builder.ToString());
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(this, "复制到剪贴板失败：" + ex.Message, "复制失败",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        {
            string directory = AppPaths.LogDirectory;
            try
            {
                Directory.CreateDirectory(directory);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + directory + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(this, "打开日志目录失败：" + ex.Message, "打开失败",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            _log.Clear();
            UpdateCount();
        }
    }
}
