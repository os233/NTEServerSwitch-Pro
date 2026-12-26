using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NTEServerSwitch.Core
{
    /// <summary>
    /// 用户配置（复刻上游 v1.2.3），存在 exe 旁边的 AppConfig.json（绿色版，跟着程序走）。
    /// 目前管辖：勾选了哪些区服的 SDK 资源要缓存。
    /// 差异文件是两份清单比对出来的，所以至少要勾两个区服才有意义。
    /// </summary>
    public sealed class AppConfig
    {
        public const int CurrentSchemaVersion = 1;

        /// <summary>默认只缓存官服和B服：全新目录不默认占国际服/台服硬盘空间。</summary>
        private static readonly ChannelId[] DefaultChannels = { ChannelId.Official, ChannelId.Bilibili };

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = true
        };

        private readonly LogService _log = LogService.Instance;

        private List<ChannelId> _enabled = new List<ChannelId>();

        /// <summary>本次是不是第一次运行（AppConfig.json 还不存在且无已有缓存）。启动时据此弹设置窗口。</summary>
        [JsonIgnore]
        public bool IsFirstRun { get; private set; }

        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        /// <summary>要缓存资源的区服，取值是 ChannelId 的名字（Official / Bilibili / Global / Taiwan）。</summary>
        [JsonPropertyName("cacheChannels")]
        public List<string> CacheChannels { get; set; } = new List<string>();

        /// <summary>读配置；文件不存在时先探测已有 sdkres 缓存（老用户平滑升级不误删），否则按默认值初始化。</summary>
        public static AppConfig Load(string configPath = null, string cacheStatePath = null)
        {
            var config = new AppConfig();
            string path = string.IsNullOrEmpty(configPath) ? AppPaths.ConfigFilePath : configPath;
            string statePath = string.IsNullOrEmpty(cacheStatePath) ? AppPaths.StateFilePath : cacheStatePath;
            bool exists = File.Exists(path);
            List<string> raw = null;

            if (exists)
            {
                try
                {
                    AppConfig loaded = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path, Encoding.UTF8),
                                                                          JsonOptions);
                    if (loaded != null)
                    {
                        raw = loaded.CacheChannels;
                    }
                }
                catch (Exception ex)
                {
                    LogService.Instance.Warn("读取 AppConfig.json 失败，本次改用默认设置：" + ex.Message);
                }
            }

            List<ChannelId> channels = ParseChannels(raw);
            bool migratedFromExistingCache = false;

            if (!exists)
            {
                List<ChannelId> existing = DetectCachedChannels(statePath);
                if (existing.Count >= 2)
                {
                    channels = existing;
                    migratedFromExistingCache = true;
                }
            }

            if (channels.Count < 2)
            {
                if (exists && raw != null)
                {
                    LogService.Instance.Warn("AppConfig.json 里勾选的区服少于两个，已恢复默认（官服 + B服）。");
                }
                channels = new List<ChannelId>(DefaultChannels);
            }

            config._enabled = OrderByChannel(channels);
            config.IsFirstRun = !exists && !migratedFromExistingCache;
            if (!exists)
            {
                config.Save(path);
                if (migratedFromExistingCache)
                {
                    LogService.Instance.Info("检测到已有资源缓存，已自动保留勾选：" + config.Describe() + "。");
                }
            }
            LogService.Instance.Info("缓存资源设置：" + config.Describe() + "。");
            return config;
        }

        /// <summary>探测磁盘 state.json 中已缓存的区服（至少 2 个才视为可平滑迁移）。</summary>
        private static List<ChannelId> DetectCachedChannels(string statePath)
        {
            var result = new List<ChannelId>();
            try
            {
                if (string.IsNullOrEmpty(statePath) || !File.Exists(statePath))
                {
                    return result;
                }
                CacheState state = JsonSerializer.Deserialize<CacheState>(File.ReadAllText(statePath, Encoding.UTF8), JsonOptions);
                if (state?.Channels == null)
                {
                    return result;
                }
                foreach (ServerChannel ch in ServerChannel.All)
                {
                    ChannelCacheState cs = state.GetChannel(ch);
                    if (cs != null && cs.HasFiles)
                    {
                        result.Add(ch.Id);
                    }
                }
            }
            catch
            {
            }
            return result;
        }

        /// <summary>只保留合法的区服，重复的丢掉；顺序不对也没关系。</summary>
        public static List<ChannelId> ParseChannels(List<string> raw)
        {
            var result = new List<ChannelId>();
            if (raw == null)
            {
                return result;
            }
            foreach (string name in raw)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }
                ChannelId id;
                if (!Enum.TryParse(name.Trim(), true, out id) || !Enum.IsDefined(typeof(ChannelId), id))
                {
                    LogService.Instance.Warn("AppConfig.json 里有认不出的区服：" + name);
                    continue;
                }
                if (!result.Contains(id))
                {
                    result.Add(id);
                }
            }
            return result;
        }

        /// <summary>按界面上的固定顺序排好（官服、B服、国际服、台服），写出来的 json 才不会忽前忽后。</summary>
        public static List<ChannelId> OrderByChannel(IEnumerable<ChannelId> ids)
        {
            var wanted = new List<ChannelId>(ids ?? new List<ChannelId>());
            var result = new List<ChannelId>();
            foreach (ServerChannel channel in ServerChannel.All)
            {
                if (wanted.Contains(channel.Id))
                {
                    result.Add(channel.Id);
                }
            }
            return result;
        }

        public bool IsEnabled(ServerChannel channel)
        {
            return channel != null && _enabled.Contains(channel.Id);
        }

        /// <summary>当前勾选的区服，按界面顺序返回。</summary>
        public List<ServerChannel> EnabledChannels()
        {
            var result = new List<ServerChannel>();
            foreach (ServerChannel channel in ServerChannel.All)
            {
                if (_enabled.Contains(channel.Id))
                {
                    result.Add(channel);
                }
            }
            return result;
        }

        /// <summary>改勾选并立刻写盘；返回是否真的变了（没变就不重写文件）。</summary>
        public bool SetEnabledChannels(IEnumerable<ChannelId> ids, string configPath = null)
        {
            List<ChannelId> ordered = OrderByChannel(ids);
            bool changed = ordered.Count != _enabled.Count;
            if (!changed)
            {
                foreach (ChannelId id in ordered)
                {
                    if (!_enabled.Contains(id))
                    {
                        changed = true;
                        break;
                    }
                }
            }

            _enabled = ordered;
            if (changed)
            {
                Save(configPath);
            }
            return changed;
        }

        public string Describe()
        {
            var names = new List<string>();
            foreach (ServerChannel channel in EnabledChannels())
            {
                names.Add(channel.DisplayName);
            }
            return names.Count == 0 ? "（未勾选）" : string.Join("、", names);
        }

        public void Save(string configPath = null)
        {
            try
            {
                var output = new AppConfig();
                foreach (ChannelId id in _enabled)
                {
                    output.CacheChannels.Add(id.ToString());
                }

                string path = string.IsNullOrEmpty(configPath) ? AppPaths.ConfigFilePath : configPath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string json = JsonSerializer.Serialize(output, JsonOptions);
                string temp = path + ".nswtmp";
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                File.Move(temp, path, true);
                _log.Info("已保存 AppConfig.json：" + Describe());
            }
            catch (Exception ex)
            {
                _log.Warn("保存 AppConfig.json 失败：" + ex.Message);
            }
        }
    }
}
