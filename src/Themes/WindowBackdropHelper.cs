using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace NTEServerSwitch.Themes
{
    /// <summary>
    /// 适配 Windows 10/11 原生 DWM 标题栏深浅色、圆角与标题栏配色（失败静默降级）。
    /// </summary>
    public static class WindowBackdropHelper
    {
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaUseImmersiveDarkModeLegacy = 19;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwaCaptionColor = 35;
        private const int DwmwaTextColor = 36;
        private const int DwmwcpRound = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static void Apply(Window window, bool isDark)
        {
            if (window == null || !OperatingSystem.IsWindows())
            {
                return;
            }

            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                int darkFlag = isDark ? 1 : 0;
                int hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkFlag, sizeof(int));
                if (hr != 0)
                {
                    DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref darkFlag, sizeof(int));
                }

                int corner = DwmwcpRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));

                // Windows 11 标题栏颜色同步为应用背景色
                Color caption = isDark ? Color.FromRgb(0x0D, 0x0F, 0x15) : Color.FromRgb(0xEB, 0xF0, 0xF6);
                Color text = isDark ? Color.FromRgb(0xF1, 0xF5, 0xF9) : Color.FromRgb(0x0F, 0x17, 0x2A);

                int captionRef = ToColorRef(caption);
                int textRef = ToColorRef(text);
                DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionRef, sizeof(int));
                DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textRef, sizeof(int));
            }
            catch
            {
                // 低版本 Windows 不支持上述属性时忽略即可。
            }
        }

        private static int ToColorRef(Color c)
        {
            return c.R | (c.G << 8) | (c.B << 16);
        }
    }
}
