using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NTEServerSwitch.Core
{
    /// <summary>
    /// 按服务器严格隔离的账号快照保险库。
    /// 只操作 UserData\Config\Config.ini 中的账号节（[User] / 纯数字 UID 节 / Setting.autoLogin）
    /// 与受管认证缓存文件（cache\player_v* / cache\<hex> / cache\log / cef_cache_* 认证文件 / channelSdk 小文件），
    /// 绝不触碰客户端版本号、游戏本体、Log、Patcher、beiguo 或 wmcommunity。
    /// </summary>
    public sealed class AccountVaultService
    {
        private const string MetaFileName = "snapshot_meta.json";
        private const string UserSectionsFileName = "user_sections.ini";
        private const string ChannelStateFolderName = "_channel_state";
        private const int MaxKeepBackupsPerChannel = 5;
        private const long MaxCacheLogFileBytes = 5 * 1024 * 1024;
        private const long MaxChannelSdkFileBytes = 10 * 1024 * 1024;

        /// <summary>
        /// 仅在跨服切目录时按渠道隔离的 UserData\Config\Config.ini 键（绝对不碰 Version / LastVer / Setting）。
        /// </summary>
        private static readonly KeyValuePair<string, string[]>[] ManagedChannelSdkKeys =
        {
            new KeyValuePair<string, string[]>("GENERAL", new[] { "OneAppId", "PackageName", "channelAppId", "channelId" }),
            new KeyValuePair<string, string[]>("Game", new[] { "loginTypes", "dataPath", "cacheDataPath" }),
            new KeyValuePair<string, string[]>("Game_fhd", new[] { "loginTypes", "dataPath", "cacheDataPath", "loginType" }),
            new KeyValuePair<string, string[]>("Platform", new[] { "current" }),
            new KeyValuePair<string, string[]>("LOCALE", new[] { "LangCode" })
        };

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = true
        };

        private readonly string _accountsRoot;
        private readonly string _indexPath;
        private readonly LogService _log = LogService.Instance;

        public AccountVaultService(string accountsRoot = null)
        {
            _accountsRoot = string.IsNullOrEmpty(accountsRoot) ? AppPaths.AccountsRoot : accountsRoot;
            _indexPath = Path.Combine(_accountsRoot, "accounts.json");
        }

        public string AccountsRoot => _accountsRoot;

        public AccountStoreData LoadStore()
        {
            try
            {
                if (!File.Exists(_indexPath))
                {
                    return new AccountStoreData();
                }
                string json = File.ReadAllText(_indexPath, Encoding.UTF8);
                AccountStoreData store = JsonSerializer.Deserialize<AccountStoreData>(json, JsonOptions);
                if (store == null)
                {
                    return new AccountStoreData();
                }
                if (store.Accounts == null)
                {
                    store.Accounts = new List<AccountRecord>();
                }
                if (store.ActiveAccountByChannel == null)
                {
                    store.ActiveAccountByChannel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                return store;
            }
            catch (Exception ex)
            {
                _log.Warn("读取账号索引失败，将使用空列表：" + ex.Message);
                return new AccountStoreData();
            }
        }

        public void SaveStore(AccountStoreData store)
        {
            if (store == null)
            {
                return;
            }
            Directory.CreateDirectory(_accountsRoot);
            string tempPath = _indexPath + ".nswtmp";
            string json = JsonSerializer.Serialize(store, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, _indexPath, true);
        }

        public List<AccountRecord> GetAccounts(ServerChannel channel)
        {
            if (channel == null)
            {
                return new List<AccountRecord>();
            }
            AccountStoreData store = LoadStore();
            return store.Accounts
                .Where(a => string.Equals(a.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.LastUsedAt ?? string.Empty)
                .ThenByDescending(a => a.SavedAt ?? string.Empty)
                .ToList();
        }

        public bool HasBackup(ServerChannel channel)
        {
            if (channel == null)
            {
                return false;
            }
            return GetLatestBackupDirectory(channel) != null;
        }

        /// <summary>采集当前登录态并保存为本服务器的一条账号快照。</summary>
        public AccountOperationReport CaptureCurrentAccount(
            string gameRoot,
            ServerChannel channel,
            string alias,
            string note,
            string overwriteAccountId = null)
        {
            if (channel == null)
            {
                return Fail("服务器渠道无效。");
            }
            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            if (string.IsNullOrEmpty(launcherRoot))
            {
                return Fail("未找到有效的启动器目录。");
            }
            string userDataRoot = GameInstall.UserDataPath(launcherRoot);
            if (!Directory.Exists(userDataRoot))
            {
                return Fail("未找到 UserData 目录：" + userDataRoot);
            }

            AccountStoreData store = LoadStore();
            LiveLoginInfo live = AccountLoginInspector.Inspect(gameRoot, channel, store);
            if (!live.HasAuthState)
            {
                return Fail("当前未检测到可记录的登录态，请先启动游戏并完成一次登录。");
            }

            AccountRecord existing = null;
            if (!string.IsNullOrEmpty(overwriteAccountId))
            {
                existing = store.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Id, overwriteAccountId, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    return Fail("要覆盖更新的账号记录不存在。");
                }
                if (!string.Equals(existing.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail("禁止跨服务器覆盖账号快照。");
                }
            }

            string accountId = existing != null ? existing.Id : GenerateAccountId();
            string channelDir = Path.Combine(_accountsRoot, channel.CacheFolderName);
            Directory.CreateDirectory(channelDir);

            string finalDir = Path.Combine(channelDir, accountId);
            string stageDir = Path.Combine(channelDir, ".stage-" + Guid.NewGuid().ToString("N"));

            int fileCount;
            long totalBytes;
            try
            {
                CaptureUserDataToDirectory(userDataRoot, stageDir, channel, accountId, live.DetectedUid,
                                           out fileCount, out totalBytes);
                if (fileCount == 0)
                {
                    TryDeleteDirectory(stageDir);
                    return Fail("未采集到任何登录凭据文件。");
                }

                // 原子性替换快照目录（先备份旧目录，失败时可回滚）
                string oldTempDir = null;
                if (Directory.Exists(finalDir))
                {
                    oldTempDir = Path.Combine(channelDir, ".old-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(finalDir, oldTempDir);
                }
                try
                {
                    Directory.Move(stageDir, finalDir);
                }
                catch
                {
                    if (oldTempDir != null && Directory.Exists(oldTempDir) && !Directory.Exists(finalDir))
                    {
                        Directory.Move(oldTempDir, finalDir);
                    }
                    throw;
                }
                if (oldTempDir != null)
                {
                    TryDeleteDirectory(oldTempDir);
                }
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stageDir);
                _log.Error("采集 " + channel.DisplayName + " 账号快照失败：" + ex.Message);
                return Fail("采集账号快照失败：" + ex.Message);
            }

            string nowText = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            string finalAlias = (alias ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(finalAlias))
            {
                finalAlias = existing != null && !string.IsNullOrEmpty(existing.Alias)
                                 ? existing.Alias
                                 : BuildDefaultAlias(live);
            }

            AccountRecord record = existing ?? new AccountRecord
            {
                Id = accountId,
                Channel = channel.CacheFolderName
            };

            record.Alias = finalAlias;
            record.Note = (note ?? string.Empty).Trim();
            record.DetectedUid = !string.IsNullOrEmpty(live.DetectedUid) ? live.DetectedUid : record.DetectedUid;
            record.ContactHint = !string.IsNullOrEmpty(live.ContactHint) ? live.ContactHint : record.ContactHint;
            record.RoleName = !string.IsNullOrEmpty(live.RoleName) ? live.RoleName : record.RoleName;
            record.RoleLevel = !string.IsNullOrEmpty(live.RoleLevel) ? live.RoleLevel : record.RoleLevel;
            record.RoleId = !string.IsNullOrEmpty(live.RoleId) ? live.RoleId : record.RoleId;
            record.ServerName = !string.IsNullOrEmpty(live.ServerName) ? live.ServerName : record.ServerName;
            record.SavedAt = nowText;
            record.LastUsedAt = nowText;
            record.SnapshotFileCount = fileCount;
            record.SnapshotBytes = totalBytes;
            record.Fingerprint = live.Fingerprint;

            if (existing == null)
            {
                store.Accounts.Add(record);
            }
            store.ActiveAccountByChannel[channel.CacheFolderName] = record.Id;
            SaveStore(store);

            string verb = existing != null ? "已更新" : "已记录";
            _log.Success(verb + " " + channel.DisplayName + " 账号快照「" + record.Alias + "」（" + fileCount + " 个文件）。");

            return new AccountOperationReport
            {
                Success = true,
                Account = record,
                FilesAffected = fileCount,
                Message = verb + "「" + record.Alias + "」（" + fileCount + " 个文件 · " + PathUtil.FormatBytes(totalBytes) + "）。"
            };
        }

        /// <summary>切换到本服务器的某条已保存账号快照（严禁跨服）。</summary>
        public AccountOperationReport SwitchAccount(
            string gameRoot,
            ServerChannel channel,
            string accountId,
            bool autoSyncCurrent,
            bool checkProcessGuard = true)
        {
            if (channel == null)
            {
                return Fail("服务器渠道无效。");
            }
            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            if (string.IsNullOrEmpty(launcherRoot))
            {
                return Fail("未找到有效的启动器目录。");
            }
            string userDataRoot = GameInstall.UserDataPath(launcherRoot);
            if (!Directory.Exists(userDataRoot))
            {
                return Fail("未找到 UserData 目录：" + userDataRoot);
            }

            if (checkProcessGuard && ProcessGuard.AnyRunning(gameRoot))
            {
                return Fail("检测到《异环》或启动器仍在运行，请先关闭后再切换账号。");
            }

            AccountStoreData store = LoadStore();
            AccountRecord target = store.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                return Fail("目标账号记录不存在。");
            }
            if (!string.Equals(target.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase))
            {
                return Fail("禁止跨服务器切换：该账号属于 " + ServerChannel.FromCacheFolder(target.Channel).DisplayName +
                            "，当前选择为 " + channel.DisplayName + "。");
            }

            string snapshotDir = Path.Combine(_accountsRoot, channel.CacheFolderName, target.Id);
            if (!Directory.Exists(snapshotDir))
            {
                return Fail("账号快照目录缺失，请删除后重新记录。");
            }

            var report = new AccountOperationReport
            {
                Account = target
            };

            // 1) 切号前自动把当前在线账号的刷新令牌回写进旧快照（仅当匹配到同服的另一条已保存账号）
            if (autoSyncCurrent)
            {
                SyncActiveAccountSilently(gameRoot, userDataRoot, channel, store, target.Id, report);
            }

            // 2) 创建切前自动回滚备份
            string backupPath;
            try
            {
                backupPath = CreateBackup(userDataRoot, channel);
                report.BackupPath = backupPath;
            }
            catch (Exception ex)
            {
                return Fail("创建切前自动备份失败，已中止切换：" + ex.Message);
            }

            // 3) 还原目标快照
            try
            {
                int restored = RestoreDirectoryToUserData(snapshotDir, userDataRoot);
                report.FilesAffected = restored;
            }
            catch (Exception ex)
            {
                _log.Error("还原账号快照失败，尝试回滚：" + ex.Message);
                try
                {
                    RestoreDirectoryToUserData(backupPath, userDataRoot);
                }
                catch
                {
                    // 保留备份路径供用户手动恢复。
                }
                return Fail("切换账号失败，已尝试自动回滚：" + ex.Message);
            }

            // 4) 更新索引与指纹（若游戏未重登，确保当前态立刻命中目标账号）
            LiveLoginInfo afterLive = AccountLoginInspector.Inspect(gameRoot, channel, null);
            target.LastUsedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(afterLive.Fingerprint))
            {
                target.Fingerprint = afterLive.Fingerprint;
            }
            store.ActiveAccountByChannel[channel.CacheFolderName] = target.Id;
            SaveStore(store);

            report.Success = true;
            report.Message = "已切换到「" + target.Alias + "」" +
                             (report.SyncedPreviousAccount
                                  ? "（已自动同步旧账号「" + report.SyncedPreviousAlias + "」令牌）"
                                  : string.Empty) + "。";
            _log.Success(channel.DisplayName + " " + report.Message);
            return report;
        }

        /// <summary>
        /// 共用目录切服前调用：自动同步旧服已保存账号令牌，并把旧服当前登录态（即使未手动记录）
        /// 与渠道 SDK 键暂存到 _channel_state\&lt;outgoingChannel&gt;\，同时保留备份。
        /// </summary>
        public AccountOperationReport StashChannelStateBeforeServerSwitch(
            string gameRoot,
            ServerChannel outgoingChannel,
            bool autoSyncSavedAccount)
        {
            var report = new AccountOperationReport { Success = true };
            if (outgoingChannel == null || string.IsNullOrEmpty(gameRoot))
            {
                return report;
            }
            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            if (string.IsNullOrEmpty(launcherRoot))
            {
                return report;
            }
            string userDataRoot = GameInstall.UserDataPath(launcherRoot);
            if (!Directory.Exists(userDataRoot))
            {
                return report;
            }

            AccountStoreData store = LoadStore();
            if (autoSyncSavedAccount)
            {
                SyncActiveAccountSilently(gameRoot, userDataRoot, outgoingChannel, store, null, report);
                if (report.SyncedPreviousAccount)
                {
                    SaveStore(store);
                }
            }

            LiveLoginInfo live = AccountLoginInspector.Inspect(gameRoot, outgoingChannel, store);
            string channelStateDir = GetChannelStateDirectory(outgoingChannel);
            if (!live.HasAuthState)
            {
                TryDeleteDirectory(channelStateDir);
                return report;
            }

            try
            {
                report.BackupPath = CreateBackup(userDataRoot, outgoingChannel);

                string parentDir = Path.GetDirectoryName(channelStateDir);
                Directory.CreateDirectory(parentDir);
                string stageDir = Path.Combine(parentDir, ".stage-" + outgoingChannel.CacheFolderName + "-" + Guid.NewGuid().ToString("N"));
                int fileCount;
                long totalBytes;
                CaptureUserDataToDirectory(userDataRoot, stageDir, outgoingChannel, "channel-state", live.DetectedUid,
                                           out fileCount, out totalBytes);

                string oldTempDir = null;
                if (Directory.Exists(channelStateDir))
                {
                    oldTempDir = Path.Combine(parentDir, ".old-" + outgoingChannel.CacheFolderName + "-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(channelStateDir, oldTempDir);
                }
                Directory.Move(stageDir, channelStateDir);
                if (oldTempDir != null)
                {
                    TryDeleteDirectory(oldTempDir);
                }

                report.FilesAffected = fileCount;
                report.Message = "已暂存 " + outgoingChannel.DisplayName + " 登录态与渠道配置" +
                                 (report.SyncedPreviousAccount ? "（已同步「" + report.SyncedPreviousAlias + "」）" : string.Empty) + "。";
                _log.Info(report.Message);
            }
            catch (Exception ex)
            {
                _log.Warn("暂存 " + outgoingChannel.DisplayName + " 登录态失败：" + ex.Message);
                report.Success = false;
                report.Message = "暂存 " + outgoingChannel.DisplayName + " 登录态失败：" + ex.Message;
            }
            return report;
        }

        /// <summary>
        /// 共用目录切服完成后调用：严格隔离并激活目标服务器的登录态与渠道 SDK 键。
        /// 优先级：显式指定目标账号 → 目标服上次活跃账号 → 目标服通道暂存态 → 清空为干净初始态。
        /// </summary>
        public AccountOperationReport ActivateChannelStateAfterServerSwitch(
            string gameRoot,
            ServerChannel targetChannel,
            string explicitAccountId = null)
        {
            if (targetChannel == null)
            {
                return Fail("目标服务器无效。");
            }
            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            if (string.IsNullOrEmpty(launcherRoot))
            {
                return Fail("未找到有效的启动器目录。");
            }
            string userDataRoot = GameInstall.UserDataPath(launcherRoot);
            Directory.CreateDirectory(userDataRoot);

            AccountStoreData store = LoadStore();
            AccountRecord targetAccount = null;

            if (!string.IsNullOrEmpty(explicitAccountId))
            {
                targetAccount = store.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Id, explicitAccountId, StringComparison.OrdinalIgnoreCase));
                if (targetAccount == null)
                {
                    return Fail("目标账号记录不存在。");
                }
                if (!string.Equals(targetAccount.Channel, targetChannel.CacheFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail("禁止跨服务器激活账号快照。");
                }
            }
            else
            {
                string activeId;
                if (store.ActiveAccountByChannel.TryGetValue(targetChannel.CacheFolderName, out activeId) &&
                    !string.IsNullOrEmpty(activeId))
                {
                    targetAccount = store.Accounts.FirstOrDefault(a =>
                        string.Equals(a.Id, activeId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(a.Channel, targetChannel.CacheFolderName, StringComparison.OrdinalIgnoreCase));
                }
            }

            // 1) / 2) 还原已保存的目标服账号快照
            if (targetAccount != null)
            {
                string snapshotDir = Path.Combine(_accountsRoot, targetChannel.CacheFolderName, targetAccount.Id);
                if (Directory.Exists(snapshotDir))
                {
                    try
                    {
                        int restored = RestoreDirectoryToUserData(snapshotDir, userDataRoot, applyChannelSdkProps: true);
                        targetAccount.LastUsedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                        LiveLoginInfo afterLive = AccountLoginInspector.Inspect(gameRoot, targetChannel, null);
                        if (!string.IsNullOrEmpty(afterLive.Fingerprint))
                        {
                            targetAccount.Fingerprint = afterLive.Fingerprint;
                        }
                        store.ActiveAccountByChannel[targetChannel.CacheFolderName] = targetAccount.Id;
                        SaveStore(store);

                        string msg = "已激活 " + targetChannel.DisplayName + " 账号「" + targetAccount.Alias + "」。";
                        _log.Success(msg);
                        return new AccountOperationReport
                        {
                            Success = true,
                            Account = targetAccount,
                            FilesAffected = restored,
                            Message = msg
                        };
                    }
                    catch (Exception ex)
                    {
                        return Fail("激活 " + targetChannel.DisplayName + " 账号失败：" + ex.Message);
                    }
                }
                else if (!string.IsNullOrEmpty(explicitAccountId))
                {
                    return Fail("目标账号快照目录缺失。");
                }
            }

            // 3) 还原目标服上次暂存的未记录登录态
            string stashDir = GetChannelStateDirectory(targetChannel);
            if (Directory.Exists(stashDir))
            {
                try
                {
                    int restored = RestoreDirectoryToUserData(stashDir, userDataRoot, applyChannelSdkProps: true);
                    string msg = "已恢复 " + targetChannel.DisplayName + " 上次暂存的登录态。";
                    _log.Success(msg);
                    return new AccountOperationReport
                    {
                        Success = true,
                        FilesAffected = restored,
                        Message = msg
                    };
                }
                catch (Exception ex)
                {
                    return Fail("恢复 " + targetChannel.DisplayName + " 暂存登录态失败：" + ex.Message);
                }
            }

            // 4) 首次切入该目标服且无任何记录：彻底清空旧服登录态与旧渠道 SDK 键，避免串号
            try
            {
                ClearManagedAuthData(userDataRoot);
                ApplyChannelSdkPropsToLiveConfig(userDataRoot, null);
                string msg = targetChannel.DisplayName + " 暂无已保存账号，已隔离并清空登录态，启动即可登录。";
                _log.Info(msg);
                return new AccountOperationReport
                {
                    Success = true,
                    Message = msg
                };
            }
            catch (Exception ex)
            {
                return Fail("隔离清空 " + targetChannel.DisplayName + " 登录态失败：" + ex.Message);
            }
        }

        /// <summary>在共享目录执行跨服文件切换前，自动刷新当前原渠道活跃账号的最新令牌。</summary>
        public AccountOperationReport TrySyncActiveBeforeServerSwitch(string gameRoot, ServerChannel currentChannel)
        {
            return StashChannelStateBeforeServerSwitch(gameRoot, currentChannel, true);
        }

        /// <summary>备份当前登录态并清除受管账号凭据，方便干净登录第二个新号。</summary>
        public AccountOperationReport ClearLoginForNewAccount(
            string gameRoot,
            ServerChannel channel,
            bool checkProcessGuard = true)
        {
            if (channel == null)
            {
                return Fail("服务器渠道无效。");
            }
            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            if (string.IsNullOrEmpty(launcherRoot))
            {
                return Fail("未找到有效的启动器目录。");
            }
            string userDataRoot = GameInstall.UserDataPath(launcherRoot);
            if (!Directory.Exists(userDataRoot))
            {
                return Fail("未找到 UserData 目录：" + userDataRoot);
            }
            if (checkProcessGuard && ProcessGuard.AnyRunning(gameRoot))
            {
                return Fail("检测到《异环》或启动器仍在运行，请先关闭后再退出当前登录态。");
            }

            string backupPath;
            try
            {
                backupPath = CreateBackup(userDataRoot, channel);
            }
            catch (Exception ex)
            {
                return Fail("创建备份失败，已中止清理：" + ex.Message);
            }

            try
            {
                ClearManagedAuthData(userDataRoot);
            }
            catch (Exception ex)
            {
                _log.Error("清理登录态失败：" + ex.Message);
                return Fail("清理当前登录态失败：" + ex.Message + "（备份保留在 " + backupPath + "）");
            }

            AccountStoreData store = LoadStore();
            store.ActiveAccountByChannel.Remove(channel.CacheFolderName);
            SaveStore(store);

            _log.Success("已清理 " + channel.DisplayName + " 当前登录态并完成备份，请启动游戏登录新账号。");
            return new AccountOperationReport
            {
                Success = true,
                BackupPath = backupPath,
                Message = "已清空当前登录态（旧登录态已备份），启动游戏即可登录新账号。"
            };
        }

        /// <summary>恢复该服务器最近一次自动备份。</summary>
        public AccountOperationReport RestoreLatestBackup(
            string gameRoot,
            ServerChannel channel,
            bool checkProcessGuard = true)
        {
            if (channel == null)
            {
                return Fail("服务器渠道无效。");
            }
            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            if (string.IsNullOrEmpty(launcherRoot))
            {
                return Fail("未找到有效的启动器目录。");
            }
            string userDataRoot = GameInstall.UserDataPath(launcherRoot);
            if (!Directory.Exists(userDataRoot))
            {
                return Fail("未找到 UserData 目录：" + userDataRoot);
            }
            if (checkProcessGuard && ProcessGuard.AnyRunning(gameRoot))
            {
                return Fail("检测到《异环》或启动器仍在运行，请先关闭后再恢复备份。");
            }

            string latestBackup = GetLatestBackupDirectory(channel);
            if (string.IsNullOrEmpty(latestBackup))
            {
                return Fail(channel.DisplayName + " 还没有可恢复的自动备份。");
            }

            try
            {
                int restored = RestoreDirectoryToUserData(latestBackup, userDataRoot);
                _log.Success("已恢复 " + channel.DisplayName + " 最近备份（" + Path.GetFileName(latestBackup) + "）。");
                return new AccountOperationReport
                {
                    Success = true,
                    BackupPath = latestBackup,
                    FilesAffected = restored,
                    Message = "已恢复备份 " + Path.GetFileName(latestBackup) + "（" + restored + " 个文件）。"
                };
            }
            catch (Exception ex)
            {
                return Fail("恢复备份失败：" + ex.Message);
            }
        }

        public bool UpdateMetadata(string accountId, string alias, string note)
        {
            AccountStoreData store = LoadStore();
            AccountRecord record = store.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (record == null)
            {
                return false;
            }
            string cleanAlias = (alias ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(cleanAlias))
            {
                record.Alias = cleanAlias;
            }
            record.Note = (note ?? string.Empty).Trim();
            SaveStore(store);
            return true;
        }

        /// <summary>按传入 ID 顺序持久化指定区服的账号显示排序。</summary>
        public bool ReorderChannelAccounts(ServerChannel channel, IList<string> orderedAccountIds)
        {
            if (channel == null || orderedAccountIds == null || orderedAccountIds.Count == 0)
            {
                return false;
            }
            AccountStoreData store = LoadStore();
            var channelAccounts = store.Accounts
                .Where(a => string.Equals(a.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (channelAccounts.Count <= 1)
            {
                return false;
            }

            var indexMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < orderedAccountIds.Count; i++)
            {
                string id = orderedAccountIds[i];
                if (!string.IsNullOrEmpty(id) && !indexMap.ContainsKey(id))
                {
                    indexMap[id] = i;
                }
            }

            int nextOrder = indexMap.Count;
            bool changed = false;
            foreach (AccountRecord acc in channelAccounts
                .OrderBy(a => indexMap.ContainsKey(a.Id) ? indexMap[a.Id] : int.MaxValue)
                .ThenBy(a => a.SortOrder ?? int.MaxValue))
            {
                int targetOrder = indexMap.ContainsKey(acc.Id) ? indexMap[acc.Id] : nextOrder++;
                if (acc.SortOrder != targetOrder)
                {
                    acc.SortOrder = targetOrder;
                    changed = true;
                }
            }

            if (changed)
            {
                SaveStore(store);
            }
            return changed;
        }

        public bool DeleteAccount(string accountId)
        {
            AccountStoreData store = LoadStore();
            AccountRecord record = store.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (record == null)
            {
                return false;
            }

            store.Accounts.Remove(record);
            string activeId;
            if (store.ActiveAccountByChannel.TryGetValue(record.Channel, out activeId) &&
                string.Equals(activeId, record.Id, StringComparison.OrdinalIgnoreCase))
            {
                store.ActiveAccountByChannel.Remove(record.Channel);
            }
            SaveStore(store);

            string snapshotDir = Path.Combine(_accountsRoot, record.Channel, record.Id);
            TryDeleteDirectory(snapshotDir);
            _log.Info("已删除账号记录「" + record.Alias + "」。");
            return true;
        }

        private void SyncActiveAccountSilently(
            string gameRoot,
            string userDataRoot,
            ServerChannel channel,
            AccountStoreData store,
            string skipAccountId,
            AccountOperationReport report)
        {
            LiveLoginInfo currentLive = AccountLoginInspector.Inspect(gameRoot, channel, store);
            if (!currentLive.HasAuthState || string.IsNullOrEmpty(currentLive.MatchedAccountId))
            {
                return;
            }
            if (!string.IsNullOrEmpty(skipAccountId) &&
                string.Equals(currentLive.MatchedAccountId, skipAccountId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            AccountRecord prev = store.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, currentLive.MatchedAccountId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase));
            if (prev == null)
            {
                return;
            }

            // 指纹完全一致无需重复写盘
            if (!string.IsNullOrEmpty(prev.Fingerprint) &&
                string.Equals(prev.Fingerprint, currentLive.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string channelDir = Path.Combine(_accountsRoot, channel.CacheFolderName);
            string finalDir = Path.Combine(channelDir, prev.Id);
            string stageDir = Path.Combine(channelDir, ".sync-" + Guid.NewGuid().ToString("N"));
            try
            {
                int fileCount;
                long totalBytes;
                CaptureUserDataToDirectory(userDataRoot, stageDir, channel, prev.Id, currentLive.DetectedUid,
                                           out fileCount, out totalBytes);
                if (fileCount == 0)
                {
                    TryDeleteDirectory(stageDir);
                    return;
                }

                string oldTempDir = null;
                if (Directory.Exists(finalDir))
                {
                    oldTempDir = Path.Combine(channelDir, ".old-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(finalDir, oldTempDir);
                }
                Directory.Move(stageDir, finalDir);
                if (oldTempDir != null)
                {
                    TryDeleteDirectory(oldTempDir);
                }

                prev.SnapshotFileCount = fileCount;
                prev.SnapshotBytes = totalBytes;
                prev.Fingerprint = currentLive.Fingerprint;
                if (!string.IsNullOrEmpty(currentLive.RoleName))
                {
                    prev.RoleName = currentLive.RoleName;
                }
                if (!string.IsNullOrEmpty(currentLive.RoleLevel))
                {
                    prev.RoleLevel = currentLive.RoleLevel;
                }
                if (!string.IsNullOrEmpty(currentLive.RoleId))
                {
                    prev.RoleId = currentLive.RoleId;
                }
                if (!string.IsNullOrEmpty(currentLive.ContactHint))
                {
                    prev.ContactHint = currentLive.ContactHint;
                }
                prev.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                report.SyncedPreviousAccount = true;
                report.SyncedPreviousAlias = prev.Alias;
                _log.Info("切前已自动同步 " + channel.DisplayName + " 旧账号「" + prev.Alias + "」最新令牌。");
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stageDir);
                _log.Warn("切前同步旧账号「" + prev.Alias + "」失败，跳过同步：" + ex.Message);
            }
        }

        private string CreateBackup(string userDataRoot, ServerChannel channel)
        {
            string backupRoot = Path.Combine(_accountsRoot, "_backups", channel.CacheFolderName);
            Directory.CreateDirectory(backupRoot);

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string backupDir = Path.Combine(backupRoot, stamp);

            int count;
            long bytes;
            CaptureUserDataToDirectory(userDataRoot, backupDir, channel, "backup-" + stamp, string.Empty, out count, out bytes);

            // 仅保留最近 N 份备份
            try
            {
                string[] dirs = Directory.GetDirectories(backupRoot);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dirs.Length - MaxKeepBackupsPerChannel; i++)
                {
                    TryDeleteDirectory(dirs[i]);
                }
            }
            catch
            {
                // 清理旧备份失败不影响本次切换。
            }

            return backupDir;
        }

        private string GetLatestBackupDirectory(ServerChannel channel)
        {
            string backupRoot = Path.Combine(_accountsRoot, "_backups", channel.CacheFolderName);
            if (!Directory.Exists(backupRoot))
            {
                return null;
            }
            try
            {
                return Directory.GetDirectories(backupRoot)
                    .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private string GetChannelStateDirectory(ServerChannel channel)
        {
            return Path.Combine(_accountsRoot, ChannelStateFolderName, channel.CacheFolderName);
        }

        private static void CaptureUserDataToDirectory(
            string userDataRoot,
            string targetDir,
            ServerChannel channel,
            string accountId,
            string detectedUid,
            out int fileCount,
            out long totalBytes)
        {
            Directory.CreateDirectory(targetDir);
            fileCount = 0;
            totalBytes = 0;

            var meta = new SnapshotMeta
            {
                AccountId = accountId,
                Channel = channel.CacheFolderName,
                DetectedUid = detectedUid ?? string.Empty,
                CapturedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };

            // 1) UserData\Config\Config.ini 中的账号相关节 + [Setting] autoLogin + 跨服隔离渠道 SDK 键
            string configPath = Path.Combine(userDataRoot, "Config", "Config.ini");
            if (File.Exists(configPath))
            {
                TextDocument doc = TextFile.Read(configPath);
                IniFile ini = IniFile.Parse(doc.Text);
                meta.AutoLogin = ini.Get("Setting", "autoLogin");
                meta.ChannelSdkProps = ExtractChannelSdkProps(ini);

                string extracted = ExtractAccountSections(ini);
                string dstIni = Path.Combine(targetDir, UserSectionsFileName);
                File.WriteAllText(dstIni, extracted, new UTF8Encoding(false));
                fileCount++;
                totalBytes += new FileInfo(dstIni).Length;
            }

            // 2) UserData\cache\ 受管认证文件
            string cacheDir = Path.Combine(userDataRoot, "cache");
            if (Directory.Exists(cacheDir))
            {
                string dstCache = Path.Combine(targetDir, "cache");
                foreach (string file in Directory.GetFiles(cacheDir, "*", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (!name.StartsWith("player_v", StringComparison.OrdinalIgnoreCase) &&
                        !AccountLoginInspector.IsManagedHexCacheFile(name))
                    {
                        continue;
                    }
                    CopySharedFile(file, Path.Combine(dstCache, name), ref fileCount, ref totalBytes);
                }

                string cacheLogDir = Path.Combine(cacheDir, "log");
                if (Directory.Exists(cacheLogDir))
                {
                    foreach (string file in AccountLoginInspector.SafeEnumerateFiles(cacheLogDir))
                    {
                        var fi = new FileInfo(file);
                        if (!fi.Exists || fi.Length > MaxCacheLogFileBytes)
                        {
                            continue;
                        }
                        string rel = file.Substring(cacheLogDir.Length).TrimStart('\\', '/');
                        CopySharedFile(file, Path.Combine(dstCache, "log", rel), ref fileCount, ref totalBytes);
                    }
                }
            }

            // 3) UserData\cef_cache_*\ 认证文件（排除大体积 HTTP/GPU 缓存）
            foreach (string cefDir in AccountLoginInspector.EnumerateCefDirs(userDataRoot))
            {
                string cefName = Path.GetFileName(cefDir);
                List<string> relPaths = AccountLoginInspector.EnumerateManagedCefRelativePaths(cefDir);
                if (relPaths.Count == 0)
                {
                    continue;
                }
                meta.CefFolders.Add(cefName);
                string dstCef = Path.Combine(targetDir, "cef", cefName);
                foreach (string rel in relPaths)
                {
                    string src = Path.Combine(cefDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    string dst = Path.Combine(dstCef, rel.Replace('/', Path.DirectorySeparatorChar));
                    CopySharedFile(src, dst, ref fileCount, ref totalBytes);
                }
            }

            // 4) UserData\channelSdk\ 小文件（非日志，兼容渠道 SDK）
            string channelSdkDir = Path.Combine(userDataRoot, "channelSdk");
            if (Directory.Exists(channelSdkDir))
            {
                string dstSdk = Path.Combine(targetDir, "channel_sdk");
                foreach (string file in AccountLoginInspector.SafeEnumerateFiles(channelSdkDir))
                {
                    string ext = Path.GetExtension(file);
                    if (string.Equals(ext, ".log", StringComparison.OrdinalIgnoreCase) ||
                        file.IndexOf(".log.bak", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }
                    var fi = new FileInfo(file);
                    if (!fi.Exists || fi.Length > MaxChannelSdkFileBytes)
                    {
                        continue;
                    }
                    string rel = file.Substring(channelSdkDir.Length).TrimStart('\\', '/');
                    CopySharedFile(file, Path.Combine(dstSdk, rel), ref fileCount, ref totalBytes);
                }
            }

            string metaPath = Path.Combine(targetDir, MetaFileName);
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, JsonOptions), new UTF8Encoding(false));
        }

        private static int RestoreDirectoryToUserData(string snapshotDir, string userDataRoot, bool applyChannelSdkProps = false)
        {
            int affected = 0;
            SnapshotMeta meta = LoadSnapshotMeta(snapshotDir);

            // 1) 先清理线上受管认证文件（确保旧账号的 hex 令牌、LevelDB、Cookie 不残留）
            ClearManagedAuthFilesOnly(userDataRoot);

            // 2) 合并替换 UserData\Config\Config.ini 中的账号节（其他客户端配置节 100% 保留）
            string iniFragmentPath = Path.Combine(snapshotDir, UserSectionsFileName);
            string savedSections = File.Exists(iniFragmentPath) ? File.ReadAllText(iniFragmentPath, Encoding.UTF8) : string.Empty;
            ApplyAccountSectionsToLiveConfig(userDataRoot, savedSections, meta?.AutoLogin);
            if (applyChannelSdkProps)
            {
                ApplyChannelSdkPropsToLiveConfig(userDataRoot, meta?.ChannelSdkProps);
            }
            affected++;

            // 3) 还原 cache\
            string srcCache = Path.Combine(snapshotDir, "cache");
            if (Directory.Exists(srcCache))
            {
                string dstCache = Path.Combine(userDataRoot, "cache");
                Directory.CreateDirectory(dstCache);
                foreach (string file in AccountLoginInspector.SafeEnumerateFiles(srcCache))
                {
                    string rel = file.Substring(srcCache.Length).TrimStart('\\', '/');
                    string dst = SafeTargetCombine(dstCache, rel);
                    CopyReplace(file, dst);
                    affected++;
                }
            }

            // 4) 还原 cef\<cefDirName>\（LevelDB 与 Session Storage 目录已先清空，严禁合并）
            string srcCefRoot = Path.Combine(snapshotDir, "cef");
            if (Directory.Exists(srcCefRoot))
            {
                foreach (string srcCef in Directory.GetDirectories(srcCefRoot))
                {
                    string cefName = Path.GetFileName(srcCef);
                    string dstCef = Path.Combine(userDataRoot, cefName);
                    foreach (string file in AccountLoginInspector.SafeEnumerateFiles(srcCef))
                    {
                        string rel = file.Substring(srcCef.Length).TrimStart('\\', '/');
                        string dst = SafeTargetCombine(dstCef, rel);
                        CopyReplace(file, dst);
                        affected++;
                    }
                }
            }

            // 5) 还原 channel_sdk\
            string srcSdk = Path.Combine(snapshotDir, "channel_sdk");
            if (Directory.Exists(srcSdk))
            {
                string dstSdk = Path.Combine(userDataRoot, "channelSdk");
                foreach (string file in AccountLoginInspector.SafeEnumerateFiles(srcSdk))
                {
                    string rel = file.Substring(srcSdk.Length).TrimStart('\\', '/');
                    string dst = SafeTargetCombine(dstSdk, rel);
                    CopyReplace(file, dst);
                    affected++;
                }
            }

            return affected;
        }

        private static void ClearManagedAuthData(string userDataRoot)
        {
            ClearManagedAuthFilesOnly(userDataRoot);
            ApplyAccountSectionsToLiveConfig(userDataRoot, string.Empty, null);
        }

        private static void ClearManagedAuthFilesOnly(string userDataRoot)
        {
            string cacheDir = Path.Combine(userDataRoot, "cache");
            if (Directory.Exists(cacheDir))
            {
                foreach (string file in Directory.GetFiles(cacheDir, "*", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (name.StartsWith("player_v", StringComparison.OrdinalIgnoreCase) ||
                        AccountLoginInspector.IsManagedHexCacheFile(name))
                    {
                        File.Delete(file);
                    }
                }

                string cacheLogDir = Path.Combine(cacheDir, "log");
                if (Directory.Exists(cacheLogDir))
                {
                    TryClearDirectoryContents(cacheLogDir);
                }
            }

            foreach (string cefDir in AccountLoginInspector.EnumerateCefDirs(userDataRoot))
            {
                foreach (string rel in new[] { "Default/Network/Cookies", "Default/Network/Cookies-journal" })
                {
                    string full = Path.Combine(cefDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(full))
                    {
                        File.Delete(full);
                    }
                }

                foreach (string subRel in new[] { "Default/Local Storage/leveldb", "Default/Session Storage" })
                {
                    string fullSub = Path.Combine(cefDir, subRel.Replace('/', Path.DirectorySeparatorChar));
                    if (Directory.Exists(fullSub))
                    {
                        TryClearDirectoryContents(fullSub);
                    }
                }
            }

            string channelSdkDir = Path.Combine(userDataRoot, "channelSdk");
            if (Directory.Exists(channelSdkDir))
            {
                foreach (string file in AccountLoginInspector.SafeEnumerateFiles(channelSdkDir))
                {
                    string ext = Path.GetExtension(file);
                    if (string.Equals(ext, ".log", StringComparison.OrdinalIgnoreCase) ||
                        file.IndexOf(".log.bak", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length <= MaxChannelSdkFileBytes)
                    {
                        File.Delete(file);
                    }
                }
            }
        }

        private static string ExtractAccountSections(IniFile ini)
        {
            var sb = new StringBuilder();
            bool inManagedSection = false;
            foreach (IniLine line in ini.Lines)
            {
                if (line.Kind == IniLineKind.Section)
                {
                    inManagedSection = string.Equals(line.SectionName, "User", StringComparison.OrdinalIgnoreCase)
                                       || AccountLoginInspector.IsDigitsOnly(line.SectionName);
                    if (inManagedSection)
                    {
                        if (sb.Length > 0)
                        {
                            sb.Append(ini.DefaultNewLine);
                        }
                        sb.Append(line.Render());
                        sb.Append(string.IsNullOrEmpty(line.NewLine) ? ini.DefaultNewLine : line.NewLine);
                    }
                    continue;
                }

                if (inManagedSection && line.Kind != IniLineKind.Blank)
                {
                    sb.Append(line.Render());
                    sb.Append(string.IsNullOrEmpty(line.NewLine) ? ini.DefaultNewLine : line.NewLine);
                }
            }
            return sb.ToString();
        }

        private static void ApplyAccountSectionsToLiveConfig(string userDataRoot, string savedSections, string autoLoginValue)
        {
            string configPath = Path.Combine(userDataRoot, "Config", "Config.ini");
            TextDocument doc;
            if (File.Exists(configPath))
            {
                doc = TextFile.Read(configPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                doc = new TextDocument
                {
                    Text = string.Empty,
                    Encoding = new UTF8Encoding(false),
                    NewLine = "\r\n"
                };
            }

            IniFile ini = IniFile.Parse(doc.Text);

            // 收集所有待移除的账号节名（[User] 与纯数字 [<uid>]）
            var sectionsToRemove = new List<string>();
            foreach (IniLine line in ini.Lines)
            {
                if (line.Kind == IniLineKind.Section &&
                    (string.Equals(line.SectionName, "User", StringComparison.OrdinalIgnoreCase) ||
                     AccountLoginInspector.IsDigitsOnly(line.SectionName)))
                {
                    sectionsToRemove.Add(line.SectionName);
                }
            }
            foreach (string section in sectionsToRemove.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ini.RemoveSection(section);
            }

            if (autoLoginValue != null)
            {
                ini.Ensure("Setting", "autoLogin", autoLoginValue);
            }

            string baseText = ini.ToText().TrimEnd('\r', '\n');
            string nl = string.IsNullOrEmpty(doc.NewLine) ? "\r\n" : doc.NewLine;
            string fragment = (savedSections ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", nl).Trim('\r', '\n');

            if (string.IsNullOrEmpty(fragment))
            {
                doc.Text = string.IsNullOrEmpty(baseText) ? string.Empty : baseText + nl;
            }
            else if (string.IsNullOrEmpty(baseText))
            {
                doc.Text = fragment + nl;
            }
            else
            {
                doc.Text = baseText + nl + nl + fragment + nl;
            }

            TextFile.Write(configPath, doc);
        }

        private static Dictionary<string, Dictionary<string, string>> ExtractChannelSdkProps(IniFile ini)
        {
            var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string[]> entry in ManagedChannelSdkKeys)
            {
                string section = entry.Key;
                Dictionary<string, string> captured = null;
                foreach (string key in entry.Value)
                {
                    string value = ini.Get(section, key);
                    if (value == null)
                    {
                        continue;
                    }
                    if (captured == null)
                    {
                        captured = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    }
                    captured[key] = value;
                }
                if (captured != null && captured.Count > 0)
                {
                    result[section] = captured;
                }
            }
            return result;
        }

        private static void ApplyChannelSdkPropsToLiveConfig(
            string userDataRoot,
            Dictionary<string, Dictionary<string, string>> props)
        {
            string configPath = Path.Combine(userDataRoot, "Config", "Config.ini");
            TextDocument doc;
            if (File.Exists(configPath))
            {
                doc = TextFile.Read(configPath);
            }
            else if (props == null || props.Count == 0)
            {
                return;
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                doc = new TextDocument
                {
                    Text = string.Empty,
                    Encoding = new UTF8Encoding(false),
                    NewLine = "\r\n"
                };
            }

            IniFile ini = IniFile.Parse(doc.Text);

            // 先彻底移除上一服残留的受管渠道 SDK 键
            foreach (KeyValuePair<string, string[]> entry in ManagedChannelSdkKeys)
            {
                foreach (string key in entry.Value)
                {
                    ini.Remove(entry.Key, key);
                }
            }

            // 再写回目标渠道快照保存的渠道 SDK 键
            if (props != null)
            {
                foreach (KeyValuePair<string, string[]> entry in ManagedChannelSdkKeys)
                {
                    Dictionary<string, string> savedSection;
                    if (!props.TryGetValue(entry.Key, out savedSection) || savedSection == null)
                    {
                        continue;
                    }
                    foreach (string key in entry.Value)
                    {
                        string val;
                        if (savedSection.TryGetValue(key, out val) && val != null)
                        {
                            ini.Ensure(entry.Key, key, val);
                        }
                    }
                }
            }

            // 若 [Platform] 或 [LOCALE] 已清空则顺手去掉空节标题
            foreach (string optionalSection in new[] { "Platform", "LOCALE" })
            {
                if (!SectionHasEntries(ini, optionalSection))
                {
                    ini.RemoveSection(optionalSection);
                }
            }

            doc.Text = ini.ToText();
            TextFile.Write(configPath, doc);
        }

        private static bool SectionHasEntries(IniFile ini, string section)
        {
            string current = null;
            foreach (IniLine line in ini.Lines)
            {
                if (line.Kind == IniLineKind.Section)
                {
                    current = line.SectionName;
                    continue;
                }
                if (line.Kind == IniLineKind.Entry &&
                    string.Equals(current, section, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static SnapshotMeta LoadSnapshotMeta(string snapshotDir)
        {
            string metaPath = Path.Combine(snapshotDir, MetaFileName);
            if (!File.Exists(metaPath))
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize<SnapshotMeta>(File.ReadAllText(metaPath, Encoding.UTF8), JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        private static void CopySharedFile(string source, string destination, ref int fileCount, ref long totalBytes)
        {
            string dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                totalBytes += src.Length;
            }
            fileCount++;
        }

        private static void CopyReplace(string source, string destination)
        {
            string dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.Copy(source, destination, true);
        }

        private static string SafeTargetCombine(string root, string relative)
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                              + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("快照路径越界：" + relative);
            }
            return full;
        }

        private static void TryClearDirectoryContents(string directory)
        {
            foreach (string file in Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                File.Delete(file);
            }
            foreach (string sub in Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                Directory.Delete(sub, true);
            }
        }

        private static void TryDeleteDirectory(string directory)
        {
            try
            {
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                }
            }
            catch
            {
                // 清理失败不影响主流程。
            }
        }

        private static string GenerateAccountId()
        {
            return "acc-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "-" +
                   Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        private static string BuildDefaultAlias(LiveLoginInfo live)
        {
            if (!string.IsNullOrEmpty(live.RoleName))
            {
                return live.RoleName;
            }
            if (!string.IsNullOrEmpty(live.NickNameHint))
            {
                return live.NickNameHint;
            }
            if (!string.IsNullOrEmpty(live.DetectedUid))
            {
                return "账号 " + live.DetectedUid;
            }
            return "未命名账号 " + DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        private static AccountOperationReport Fail(string message)
        {
            return new AccountOperationReport
            {
                Success = false,
                Message = message ?? string.Empty
            };
        }
    }
}
