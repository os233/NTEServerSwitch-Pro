using System;
using System.Runtime.InteropServices;
using System.Text;

namespace NTEServerSwitch.Core
{
    /// <summary>
    /// 零依赖编码辅助：严格 UTF-8 优先，失败回退 Windows GBK/CP936；
    /// 并支持解码 Config.ini 里的十六进制 UTF-8 昵称。
    /// </summary>
    public static class EncodingUtil
    {
        private const uint CodePageGbk = 936;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int MultiByteToWideChar(
            uint codePage,
            uint dwFlags,
            byte[] lpMultiByteStr,
            int cbMultiByte,
            char[] lpWideCharStr,
            int cchWideChar);

        public static string DecodeUtf8OrGbk(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return string.Empty;
            }

            int offset = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                offset = 3;
            }

            try
            {
                return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
            }
            catch (DecoderFallbackException)
            {
                // 非合法 UTF-8，回退 GBK (CP936)。
            }

            if (OperatingSystem.IsWindows())
            {
                string gbk = TryDecodeWithCodePage(bytes, CodePageGbk);
                if (gbk != null)
                {
                    return gbk;
                }
            }

            return Encoding.Latin1.GetString(bytes, offset, bytes.Length - offset);
        }

        public static string TryDecodeHexUtf8(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex))
            {
                return string.Empty;
            }

            string clean = hex.Trim();
            if (clean.StartsWith("HEX", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean.Substring(3);
            }
            if (clean.Length == 0 || (clean.Length % 2) != 0)
            {
                return string.Empty;
            }

            byte[] bytes = new byte[clean.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                if (!byte.TryParse(clean.Substring(i * 2, 2), System.Globalization.NumberStyles.HexNumber,
                                   System.Globalization.CultureInfo.InvariantCulture, out bytes[i]))
                {
                    return string.Empty;
                }
            }

            string decoded = DecodeUtf8OrGbk(bytes);
            if (string.IsNullOrWhiteSpace(decoded))
            {
                return string.Empty;
            }

            foreach (char c in decoded)
            {
                if (char.IsControl(c))
                {
                    return string.Empty;
                }
            }

            return decoded.Trim();
        }

        private static string TryDecodeWithCodePage(byte[] bytes, uint codePage)
        {
            try
            {
                int needed = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, null, 0);
                if (needed <= 0)
                {
                    return null;
                }
                char[] chars = new char[needed];
                int written = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, chars, chars.Length);
                if (written <= 0)
                {
                    return null;
                }
                return new string(chars, 0, written);
            }
            catch
            {
                return null;
            }
        }
    }
}
