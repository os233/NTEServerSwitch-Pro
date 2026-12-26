using System;
using System.IO;

namespace NTEServerSwitch.Core
{
    /// <summary>
    /// 程序自身的目录约定。所有相对路径都相对 exe 所在目录（绿色版，可随意挪动）。
    /// </summary>
    public static class AppPaths
    {
        /// <summary>exe 所在目录，带尾部反斜杠。</summary>
        public static string BaseDirectory
        {
            get
            {
                string dir = AppContext.BaseDirectory;
                if (string.IsNullOrEmpty(dir))
                {
                    dir = AppDomain.CurrentDomain.BaseDirectory;
                }
                if (string.IsNullOrEmpty(dir))
                {
                    dir = Directory.GetCurrentDirectory();
                }
                return dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            }
        }

        /// <summary>渠道资源缓存根目录：&lt;exe目录&gt;\sdkres</summary>
        public static string CacheRoot
        {
            get { return Path.Combine(BaseDirectory, "sdkres"); }
        }

        /// <summary>日志目录：&lt;exe目录&gt;\logs</summary>
        public static string LogDirectory
        {
            get { return Path.Combine(BaseDirectory, "logs"); }
        }

        /// <summary>资源缓存区服配置文件（兼容上游 v1.2.3）：&lt;exe目录&gt;\AppConfig.json</summary>
        public static string ConfigFilePath
        {
            get { return Path.Combine(BaseDirectory, "AppConfig.json"); }
        }

        /// <summary>应用配置目录：&lt;exe目录&gt;\config</summary>
        public static string ConfigDirectory
        {
            get { return Path.Combine(BaseDirectory, "config"); }
        }

        /// <summary>应用设置文件：&lt;exe目录&gt;\config\settings.json</summary>
        public static string SettingsFilePath
        {
            get { return Path.Combine(ConfigDirectory, "settings.json"); }
        }

        /// <summary>账号快照根目录：&lt;exe目录&gt;\accounts</summary>
        public static string AccountsRoot
        {
            get { return Path.Combine(BaseDirectory, "accounts"); }
        }

        /// <summary>账号索引文件：&lt;exe目录&gt;\accounts\accounts.json</summary>
        public static string AccountsIndexPath
        {
            get { return Path.Combine(AccountsRoot, "accounts.json"); }
        }

        public static string StateFilePath
        {
            get { return Path.Combine(CacheRoot, "state.json"); }
        }

        public static string ChannelDirectory(ServerChannel channel)
        {
            return Path.Combine(CacheRoot, channel.CacheFolderName);
        }

        public static string ChannelFilesDirectory(ServerChannel channel)
        {
            return Path.Combine(ChannelDirectory(channel), "files");
        }

        public static string AccountChannelDirectory(ServerChannel channel)
        {
            return Path.Combine(AccountsRoot, channel.CacheFolderName);
        }

        public static string AccountSnapshotDirectory(ServerChannel channel, string accountId)
        {
            return Path.Combine(AccountChannelDirectory(channel), accountId);
        }

        public static string AccountBackupDirectory(ServerChannel channel)
        {
            return Path.Combine(AccountsRoot, "_backups", channel.CacheFolderName);
        }

        public static void EnsureDirectory(string path)
        {
            if (!string.IsNullOrEmpty(path))
            {
                Directory.CreateDirectory(path);
            }
        }
    }
}
