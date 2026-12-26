using System;
using System.Windows;
using System.Windows.Media;
using NTEServerSwitch.Themes;

namespace NTEServerSwitch
{
    public partial class ModernMessageBox : Window
    {
        private readonly MessageBoxButton _button;
        private MessageBoxResult _result = MessageBoxResult.None;
        private bool _answered;

        public MessageBoxResult Result => _result;

        public ModernMessageBox(string message, string title, MessageBoxButton button, MessageBoxImage icon)
        {
            InitializeComponent();
            _button = button;

            Title = string.IsNullOrWhiteSpace(title) ? "提示" : title;
            TitleText.Text = Title;
            MessageText.Text = message ?? string.Empty;

            ApplyIconStyle(icon);
            ConfigureButtons(button, icon);

            Loaded += delegate { ThemeManager.ApplyToWindow(this); };
            Closing += delegate
            {
                if (!_answered)
                {
                    _result = GetDismissResult(_button);
                }
            };
        }

        public static MessageBoxResult Show(
            Window owner,
            string message,
            string title = "提示",
            MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None)
        {
            var dialog = new ModernMessageBox(message, title, button, icon);
            if (owner != null && owner.IsLoaded)
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dialog.ShowInTaskbar = true;
            }
            dialog.ShowDialog();
            return dialog.Result;
        }

        public static MessageBoxResult Show(
            string message,
            string title = "提示",
            MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None)
        {
            Window owner = Application.Current?.MainWindow;
            return Show(owner, message, title, button, icon);
        }

        private void ApplyIconStyle(MessageBoxImage icon)
        {
            string iconKey = "IconInfo";
            string bgKey = "AccentSoftBrush";
            string borderKey = "AccentBorderBrush";
            string fgKey = "AccentBrush";

            switch (icon)
            {
                case MessageBoxImage.Question:
                    iconKey = "IconQuestion";
                    bgKey = "AccentSoftBrush";
                    borderKey = "AccentBorderBrush";
                    fgKey = "AccentBrush";
                    break;
                case MessageBoxImage.Warning:
                    iconKey = "IconWarning";
                    bgKey = "WarningSoftBrush";
                    borderKey = "WarningBorderBrush";
                    fgKey = "WarningTextBrush";
                    break;
                case MessageBoxImage.Error:
                    iconKey = "IconError";
                    bgKey = "DangerSoftBrush";
                    borderKey = "DangerBorderBrush";
                    fgKey = "DangerTextBrush";
                    break;
                case MessageBoxImage.Information:
                default:
                    iconKey = "IconInfo";
                    bgKey = "AccentSoftBrush";
                    borderKey = "AccentBorderBrush";
                    fgKey = "AccentBrush";
                    break;
            }

            IconBadge.Background = TryFindResource(bgKey) as Brush ?? Brushes.Transparent;
            IconBadge.BorderBrush = TryFindResource(borderKey) as Brush ?? Brushes.Transparent;
            IconPath.Fill = TryFindResource(fgKey) as Brush ?? Brushes.White;
            IconPath.Data = TryFindResource(iconKey) as Geometry;
        }

        private void ConfigureButtons(MessageBoxButton button, MessageBoxImage icon)
        {
            switch (button)
            {
                case MessageBoxButton.YesNo:
                    SecondaryActionButton.Visibility = Visibility.Visible;
                    SecondaryActionButton.Content = "否";
                    PrimaryActionButton.Content = "是";
                    break;
                case MessageBoxButton.OKCancel:
                    SecondaryActionButton.Visibility = Visibility.Visible;
                    SecondaryActionButton.Content = "取消";
                    PrimaryActionButton.Content = "确定";
                    break;
                case MessageBoxButton.YesNoCancel:
                    SecondaryActionButton.Visibility = Visibility.Visible;
                    SecondaryActionButton.Content = "否";
                    PrimaryActionButton.Content = "是";
                    break;
                case MessageBoxButton.OK:
                default:
                    SecondaryActionButton.Visibility = Visibility.Collapsed;
                    PrimaryActionButton.Content = "确定";
                    break;
            }

            if (icon == MessageBoxImage.Error)
            {
                if (TryFindResource("DangerButton") is Style dangerStyle)
                {
                    PrimaryActionButton.Style = dangerStyle;
                }
            }
        }

        private void PrimaryActionButton_Click(object sender, RoutedEventArgs e)
        {
            _answered = true;
            _result = (_button == MessageBoxButton.YesNo || _button == MessageBoxButton.YesNoCancel)
                ? MessageBoxResult.Yes
                : MessageBoxResult.OK;
            DialogResult = true;
        }

        private void SecondaryActionButton_Click(object sender, RoutedEventArgs e)
        {
            _answered = true;
            _result = _button == MessageBoxButton.OKCancel
                ? MessageBoxResult.Cancel
                : MessageBoxResult.No;
            DialogResult = false;
        }

        private static MessageBoxResult GetDismissResult(MessageBoxButton button)
        {
            switch (button)
            {
                case MessageBoxButton.YesNo:
                    return MessageBoxResult.No;
                case MessageBoxButton.OKCancel:
                case MessageBoxButton.YesNoCancel:
                    return MessageBoxResult.Cancel;
                case MessageBoxButton.OK:
                default:
                    return MessageBoxResult.OK;
            }
        }
    }
}
