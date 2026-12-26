using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using NTEServerSwitch.Core;
using NTEServerSwitch.Themes;

namespace NTEServerSwitch
{
    public partial class AboutWindow : Window
    {
        public AboutWindow()
        {
            InitializeComponent();
            ThemeManager.ApplyToWindow(this);
            VersionText.Text = "版本 " + UpdateChecker.CurrentVersionFullText;
        }

        private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = e.Uri.AbsoluteUri,
                UseShellExecute = true
            });
            e.Handled = true;
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
