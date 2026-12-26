using System;
using System.Windows;

namespace NTEServerSwitch.Themes
{
    public static class ThemeManager
    {
        private const string DarkUri = "pack://application:,,,/src/Themes/DarkTheme.xaml";
        private const string LightUri = "pack://application:,,,/src/Themes/LightTheme.xaml";

        private static bool _isDark = true;

        public static bool IsDark
        {
            get { return _isDark; }
        }

        public static string CurrentThemeName
        {
            get { return _isDark ? "Dark" : "Light"; }
        }

        public static void Apply(string themeName)
        {
            bool dark = !string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
            _isDark = dark;

            Application app = Application.Current;
            if (app == null)
            {
                return;
            }

            var dictionaries = app.Resources.MergedDictionaries;
            for (int i = dictionaries.Count - 1; i >= 0; i--)
            {
                string src = dictionaries[i].Source?.OriginalString ?? string.Empty;
                if (src.IndexOf("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    src.IndexOf("LightTheme.xaml", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    dictionaries.RemoveAt(i);
                }
            }

            var target = new ResourceDictionary
            {
                Source = new Uri(dark ? DarkUri : LightUri, UriKind.Absolute)
            };
            dictionaries.Insert(0, target);

            foreach (Window window in app.Windows)
            {
                WindowBackdropHelper.Apply(window, dark);
            }
        }

        public static void ApplyToWindow(Window window)
        {
            if (window == null)
            {
                return;
            }
            window.SourceInitialized += (sender, args) => WindowBackdropHelper.Apply(window, _isDark);
            WindowBackdropHelper.Apply(window, _isDark);
        }
    }
}
