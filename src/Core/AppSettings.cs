using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NTEServerSwitch.Core
{
    public sealed class AppSettings
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = true
        };

        [JsonPropertyName("theme")]
        public string Theme { get; set; } = "Dark";

        [JsonPropertyName("selectedChannel")]
        public string SelectedChannel { get; set; } = ServerChannel.Official.CacheFolderName;

        [JsonPropertyName("channelPaths")]
        public Dictionary<string, string> ChannelPaths { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("autoSyncActiveAccountBeforeSwitch")]
        public bool AutoSyncActiveAccountBeforeSwitch { get; set; } = true;

        [JsonPropertyName("minimizeOnLaunch")]
        public bool MinimizeOnLaunch { get; set; } = true;

        public static AppSettings Load(string path = null)
        {
            string filePath = string.IsNullOrEmpty(path) ? AppPaths.SettingsFilePath : path;
            try
            {
                if (!File.Exists(filePath))
                {
                    return new AppSettings();
                }
                string json = File.ReadAllText(filePath, Encoding.UTF8);
                AppSettings loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded == null)
                {
                    return new AppSettings();
                }
                loaded.Normalize();
                return loaded;
            }
            catch
            {
                return new AppSettings();
            }
        }

        public void Save(string path = null)
        {
            Normalize();
            string filePath = string.IsNullOrEmpty(path) ? AppPaths.SettingsFilePath : path;
            string directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            string tempPath = filePath + ".nswtmp";
            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, filePath, true);
        }

        public string GetPath(ServerChannel channel)
        {
            if (channel == null || ChannelPaths == null)
            {
                return string.Empty;
            }
            string value;
            return ChannelPaths.TryGetValue(channel.CacheFolderName, out value)
                       ? NormalizePathString(value)
                       : string.Empty;
        }

        public void SetPath(ServerChannel channel, string path)
        {
            if (channel == null)
            {
                return;
            }
            if (ChannelPaths == null)
            {
                ChannelPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            string clean = NormalizePathString(path);
            if (string.IsNullOrEmpty(clean))
            {
                ChannelPaths.Remove(channel.CacheFolderName);
            }
            else
            {
                ChannelPaths[channel.CacheFolderName] = clean;
            }
        }

        public static bool IsOverseasChannel(ServerChannel channel)
        {
            return channel != null && (channel.Id == ChannelId.Global || channel.Id == ChannelId.Taiwan);
        }

        /// <summary>将同系服务器绑定到同一个游戏目录（官服↔B服共用国服资源；国际服↔台服共用海外资源）。</summary>
        public void BindSameFamilyChannelsToPath(ServerChannel source, string path)
        {
            string clean = NormalizePathString(path);
            if (source == null || string.IsNullOrEmpty(clean))
            {
                return;
            }
            bool overseas = IsOverseasChannel(source);
            foreach (ServerChannel channel in ServerChannel.All)
            {
                if (IsOverseasChannel(channel) == overseas)
                {
                    SetPath(channel, clean);
                }
            }
        }

        /// <summary>将四个服务器全部绑定到同一个游戏目录（保留旧接口，跨区服资源可能不兼容）。</summary>
        public void BindAllChannelsToPath(string path)
        {
            string clean = NormalizePathString(path);
            if (string.IsNullOrEmpty(clean))
            {
                return;
            }
            foreach (ServerChannel channel in ServerChannel.All)
            {
                SetPath(channel, clean);
            }
        }

        public ServerChannel GetSelectedChannel()
        {
            return ServerChannel.FromCacheFolder(SelectedChannel);
        }

        /// <summary>
        /// 把自动发现结果写入各渠道路径映射。
        /// 国服目录同时绑定给官服与B服；若整机仅 1 套安装，未绑定的渠道也回退到该共享目录。
        /// </summary>
        public int ApplyAutoDiscovery(IReadOnlyList<DetectedInstall> installs, bool overwriteExisting)
        {
            if (installs == null || installs.Count == 0)
            {
                return 0;
            }

            string cnPath = installs
                .FirstOrDefault(i => i.Channel != null && (i.Channel.Id == ChannelId.Official || i.Channel.Id == ChannelId.Bilibili))
                ?.GameRoot;
            string globalPath = installs
                .FirstOrDefault(i => i.Channel != null && i.Channel.Id == ChannelId.Global)
                ?.GameRoot;
            string taiwanPath = installs
                .FirstOrDefault(i => i.Channel != null && i.Channel.Id == ChannelId.Taiwan)
                ?.GameRoot;

            int updated = 0;

            if (!string.IsNullOrEmpty(cnPath))
            {
                updated += AssignIfNeeded(ServerChannel.Official, cnPath, overwriteExisting);
                updated += AssignIfNeeded(ServerChannel.Bilibili, cnPath, overwriteExisting);
            }
            if (!string.IsNullOrEmpty(globalPath))
            {
                updated += AssignIfNeeded(ServerChannel.Global, globalPath, overwriteExisting);
            }
            if (!string.IsNullOrEmpty(taiwanPath))
            {
                updated += AssignIfNeeded(ServerChannel.Taiwan, taiwanPath, overwriteExisting);
            }

            // 仅有一套客户端时保持上游单目录四服切换体验。
            if (installs.Count == 1)
            {
                string single = installs[0].GameRoot;
                foreach (ServerChannel channel in ServerChannel.All)
                {
                    updated += AssignIfNeeded(channel, single, false);
                }
            }

            // 确保当前选中渠道有有效路径
            if (string.IsNullOrEmpty(GetValidPath(GetSelectedChannel())))
            {
                ServerChannel firstReady = ServerChannel.All.FirstOrDefault(c => !string.IsNullOrEmpty(GetValidPath(c)));
                if (firstReady != null)
                {
                    SelectedChannel = firstReady.CacheFolderName;
                }
            }

            return updated;
        }

        public string GetValidPath(ServerChannel channel)
        {
            string path = GetPath(channel);
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }
            return GameInstall.FindLauncherRoot(path) != null ? path : string.Empty;
        }

        /// <summary>返回给导航栏使用的目录归属短标签：独立目录 / 当前区服 / 共用国服 / 共用资源 / 未配置。</summary>
        public string GetDirectoryBadge(ServerChannel channel)
        {
            string path = GetValidPath(channel);
            if (string.IsNullOrEmpty(path))
            {
                return "未配置";
            }

            var samePathChannels = ServerChannel.All
                .Where(c => string.Equals(GetValidPath(c), path, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (samePathChannels.Count <= 1)
            {
                return "独立目录";
            }

            string launcherRoot = GameInstall.FindLauncherRoot(path);
            ServerChannel actual = GameInstall.DetectChannel(launcherRoot);
            if (actual != null && actual.Id == channel.Id)
            {
                return "当前区服";
            }

            bool allMainland = samePathChannels.All(c => c.Id == ChannelId.Official || c.Id == ChannelId.Bilibili);
            return allMainland ? "共用国服" : "共用资源";
        }

        private int AssignIfNeeded(ServerChannel channel, string newPath, bool overwriteExisting)
        {
            string current = GetPath(channel);
            bool currentValid = !string.IsNullOrEmpty(current) && GameInstall.FindLauncherRoot(current) != null;
            if (currentValid && !overwriteExisting)
            {
                return 0;
            }
            string normalizedNew = NormalizePathString(newPath);
            if (string.Equals(current, normalizedNew, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
            SetPath(channel, normalizedNew);
            return 1;
        }

        private void Normalize()
        {
            if (!string.Equals(Theme, "Light", StringComparison.OrdinalIgnoreCase))
            {
                Theme = "Dark";
            }
            else
            {
                Theme = "Light";
            }

            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (ChannelPaths != null)
            {
                foreach (KeyValuePair<string, string> pair in ChannelPaths)
                {
                    string clean = NormalizePathString(pair.Value);
                    if (!string.IsNullOrEmpty(clean))
                    {
                        normalized[pair.Key] = clean;
                    }
                }
            }
            ChannelPaths = normalized;

            SelectedChannel = ServerChannel.FromCacheFolder(SelectedChannel).CacheFolderName;
        }

        private static string NormalizePathString(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }
            return value.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
