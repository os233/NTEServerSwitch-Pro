using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace NTEServerSwitch.Core
{
    /// <summary>一次自动探测到的《异环》客户端安装。</summary>
    public sealed class DetectedInstall
    {
        public string GameRoot { get; set; }

        public string LauncherRoot { get; set; }

        public ServerChannel Channel { get; set; }

        public string Source { get; set; }
    }

    /// <summary>
    /// 在安装目录里定位真正的「启动器目录」，并支持自动发现本机多套客户端安装。
    /// 官服 / B服 是 NTELauncher，国际服是 NTEGlobalLauncher 或 NTEGlobal，台服是 NTETWLauncher 或 NTETW；
    /// 内部结构完全一样（Config/Config.ini + UserData + 一堆 exe）。
    /// </summary>
    public static class GameInstall
    {
        public const string ConfigFileName = "Config.ini";

        public const string ConfigRelativePath = "/Config/Config.ini";

        private static readonly string[] KnownLauncherFolders =
        {
            "NTELauncher",
            "NTEGlobalLauncher",
            "NTEGlobal",
            "NTETWLauncher",
            "NTETW"
        };

        private static readonly string[] RegistryUninstallRoots =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        private static readonly string[] PriorityUninstallKeys =
        {
            "YH",
            "NTEGlobal",
            "NTETW"
        };

        public static string ConfigPath(string launcherRoot)
        {
            return string.IsNullOrEmpty(launcherRoot)
                       ? string.Empty
                       : Path.Combine(launcherRoot, "Config", ConfigFileName);
        }

        public static string UserDataPath(string launcherRoot)
        {
            return string.IsNullOrEmpty(launcherRoot)
                       ? string.Empty
                       : Path.Combine(launcherRoot, "UserData");
        }

        public static bool IsLauncherRoot(string directory)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }
            try
            {
                return File.Exists(ConfigPath(directory));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>把用户选择或注册表里的路径归一到安装根目录（找不到有效配置则返回空串）。</summary>
        public static string NormalizeGamePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string candidate;
            try
            {
                candidate = Path.GetFullPath(path.Trim().Trim('"'))
                                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return string.Empty;
            }

            // 如果用户直接选中了启动器子目录（NTELauncher / NTEGlobal / NTEGlobalLauncher / NTETWLauncher…）
            if (IsLauncherRoot(candidate))
            {
                string parent = Path.GetDirectoryName(candidate);
                if (!string.IsNullOrEmpty(parent) &&
                    (ServerChannel.FromLauncherFolder(Path.GetFileName(candidate)) != null || HasRootLauncherExe(parent)))
                {
                    if (FindLauncherRoot(parent) != null)
                    {
                        return parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                }
                return candidate;
            }

            if (FindLauncherRoot(candidate) != null)
            {
                return candidate;
            }

            return string.Empty;
        }

        /// <summary>找不到返回 null。</summary>
        public static string FindLauncherRoot(string gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot))
            {
                return null;
            }
            string root = gameRoot.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // 用户可能直接选到了 NTELauncher / NTEGlobal / NTEGlobalLauncher 这一层
            if (IsLauncherRoot(root))
            {
                return root;
            }

            foreach (string folder in KnownLauncherFolders)
            {
                string candidate = Path.Combine(root, folder);
                if (IsLauncherRoot(candidate))
                {
                    return candidate;
                }
            }

            try
            {
                if (!Directory.Exists(root))
                {
                    return null;
                }
                foreach (string directory in Directory.GetDirectories(root))
                {
                    if (IsLauncherRoot(directory))
                    {
                        return directory;
                    }
                }
            }
            catch (Exception)
            {
                // 没权限就当找不到。
            }
            return null;
        }

        /// <summary>按本地 Config.ini 判断当前装的是哪个区；认不出来返回 null。</summary>
        public static ServerChannel DetectChannel(string launcherRoot)
        {
            IniFile ini = ReadConfig(launcherRoot);
            if (ini == null)
            {
                return null;
            }
            ServerChannel channel = ServerChannel.FromBranch(ini.Get("UPDATE_CONFIG", "Branch"));
            if (channel != null)
            {
                return channel;
            }
            channel = ServerChannel.FromLauncherFolder(ini.Get("Gplauncher", "Name"));
            if (channel != null)
            {
                return channel;
            }
            channel = ServerChannel.FromLauncherFolder(ini.Get("General", "Launcher"));
            if (channel != null)
            {
                return channel;
            }
            return string.IsNullOrEmpty(launcherRoot)
                       ? null
                       : ServerChannel.FromLauncherFolder(Path.GetFileName(launcherRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        }

        public static IniFile ReadConfig(string launcherRoot)
        {
            string path = ConfigPath(launcherRoot);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return null;
            }
            try
            {
                return IniFile.Parse(TextFile.Read(path).Text);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 自动发现本机所有《异环》客户端安装：注册表（64位/32位/当前用户）→ 已发现目录的同级目录 → 磁盘根目录及常见游戏目录浅扫。
        /// 全程纯只读。
        /// </summary>
        public static List<DetectedInstall> DiscoverInstallations()
        {
            var results = new List<DetectedInstall>();
            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) 注册表（优先 YH / NTEGlobal / NTETW，再按 DisplayName 扫）
            ScanRegistryHive(Registry.LocalMachine, results, seenRoots);
            ScanRegistryHive(Registry.CurrentUser, results, seenRoots);

            // 2) 对已发现目录的父目录做同级扫描（如 E:\Neverness To Everness 旁边的 E:\Neverness To Everness CN）
            var parentDirs = results
                .Select(r => Path.GetDirectoryName(r.GameRoot))
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string parent in parentDirs)
            {
                ScanChildDirectories(parent, "同级目录探测", results, seenRoots);
            }

            // 3) 固定磁盘根目录与常见一级目录浅层探测
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    {
                        continue;
                    }
                    string driveRoot = drive.RootDirectory.FullName;
                    ScanChildDirectories(driveRoot, "磁盘探测", results, seenRoots);

                    foreach (string sub in new[] { "Games", "Game", "Program Files", "Program Files (x86)" })
                    {
                        string container = Path.Combine(driveRoot, sub);
                        if (Directory.Exists(container))
                        {
                            ScanChildDirectories(container, "磁盘探测", results, seenRoots);
                        }
                    }
                }
            }
            catch
            {
                // 忽略驱动器访问异常。
            }

            results.Sort((a, b) =>
            {
                int chCompare = ((int)(a.Channel?.Id ?? ChannelId.Official)).CompareTo((int)(b.Channel?.Id ?? ChannelId.Official));
                if (chCompare != 0)
                {
                    return chCompare;
                }
                return string.Compare(a.GameRoot, b.GameRoot, StringComparison.OrdinalIgnoreCase);
            });

            return results;
        }

        private static void ScanRegistryHive(RegistryKey hive, List<DetectedInstall> results, HashSet<string> seenRoots)
        {
            foreach (string rootPath in RegistryUninstallRoots)
            {
                try
                {
                    using (RegistryKey uninstall = hive.OpenSubKey(rootPath))
                    {
                        if (uninstall == null)
                        {
                            continue;
                        }

                        // 先查已知键名
                        foreach (string keyName in PriorityUninstallKeys)
                        {
                            using (RegistryKey sub = uninstall.OpenSubKey(keyName))
                            {
                                TryAddFromRegistryKey(sub, "注册表(" + keyName + ")", results, seenRoots);
                            }
                        }

                        // 再按 DisplayName 扫描
                        foreach (string subName in uninstall.GetSubKeyNames())
                        {
                            try
                            {
                                using (RegistryKey sub = uninstall.OpenSubKey(subName))
                                {
                                    if (sub == null)
                                    {
                                        continue;
                                    }
                                    string displayName = sub.GetValue("DisplayName") as string;
                                    if (!LooksLikeNteName(displayName))
                                    {
                                        continue;
                                    }
                                    TryAddFromRegistryKey(sub, "注册表(" + displayName + ")", results, seenRoots);
                                }
                            }
                            catch
                            {
                                // 忽略单个无权限子键。
                            }
                        }
                    }
                }
                catch
                {
                    // 忽略无权限注册表分支。
                }
            }
        }

        private static void TryAddFromRegistryKey(RegistryKey key, string source, List<DetectedInstall> results, HashSet<string> seenRoots)
        {
            if (key == null)
            {
                return;
            }
            string location = key.GetValue("InstallLocation") as string;
            TryAddInstall(location, source, results, seenRoots);
        }

        private static void ScanChildDirectories(string parent, string source, List<DetectedInstall> results, HashSet<string> seenRoots)
        {
            try
            {
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                {
                    return;
                }
                foreach (string child in Directory.GetDirectories(parent))
                {
                    string name = Path.GetFileName(child);
                    if (!LooksLikeNteName(name))
                    {
                        continue;
                    }
                    TryAddInstall(child, source, results, seenRoots);
                }
            }
            catch
            {
                // 无权限目录跳过。
            }
        }

        private static void TryAddInstall(string rawPath, string source, List<DetectedInstall> results, HashSet<string> seenRoots)
        {
            string normalized = NormalizeGamePath(rawPath);
            if (string.IsNullOrEmpty(normalized))
            {
                return;
            }
            if (!seenRoots.Add(normalized))
            {
                return;
            }
            string launcherRoot = FindLauncherRoot(normalized);
            if (string.IsNullOrEmpty(launcherRoot))
            {
                return;
            }
            results.Add(new DetectedInstall
            {
                GameRoot = normalized,
                LauncherRoot = launcherRoot,
                Channel = DetectChannel(launcherRoot),
                Source = source
            });
        }

        private static bool LooksLikeNteName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }
            return name.IndexOf("Neverness", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("异环", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("NTE", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasRootLauncherExe(string directory)
        {
            try
            {
                foreach (string exe in GameLauncher.ExecutableNames)
                {
                    if (File.Exists(Path.Combine(directory, exe)))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // 忽略。
            }
            return false;
        }
    }
}
