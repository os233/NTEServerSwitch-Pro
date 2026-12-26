using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NTEServerSwitch.Core
{
    public sealed class AccountRecord
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("channel")]
        public string Channel { get; set; } = string.Empty;

        [JsonPropertyName("alias")]
        public string Alias { get; set; } = string.Empty;

        [JsonPropertyName("detectedUid")]
        public string DetectedUid { get; set; } = string.Empty;

        [JsonPropertyName("contactHint")]
        public string ContactHint { get; set; } = string.Empty;

        [JsonPropertyName("roleName")]
        public string RoleName { get; set; } = string.Empty;

        [JsonPropertyName("roleLevel")]
        public string RoleLevel { get; set; } = string.Empty;

        [JsonPropertyName("roleId")]
        public string RoleId { get; set; } = string.Empty;

        [JsonPropertyName("serverName")]
        public string ServerName { get; set; } = string.Empty;

        [JsonPropertyName("note")]
        public string Note { get; set; } = string.Empty;

        [JsonPropertyName("savedAt")]
        public string SavedAt { get; set; } = string.Empty;

        [JsonPropertyName("lastUsedAt")]
        public string LastUsedAt { get; set; } = string.Empty;

        [JsonPropertyName("snapshotFileCount")]
        public int SnapshotFileCount { get; set; }

        [JsonPropertyName("snapshotBytes")]
        public long SnapshotBytes { get; set; }

        [JsonPropertyName("fingerprint")]
        public string Fingerprint { get; set; } = string.Empty;

        [JsonPropertyName("sortOrder")]
        public int? SortOrder { get; set; }
    }

    public sealed class AccountStoreData
    {
        public const int CurrentVersion = 1;

        [JsonPropertyName("version")]
        public int Version { get; set; } = CurrentVersion;

        [JsonPropertyName("accounts")]
        public List<AccountRecord> Accounts { get; set; } = new List<AccountRecord>();

        [JsonPropertyName("activeAccountByChannel")]
        public Dictionary<string, string> ActiveAccountByChannel { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class LiveLoginInfo
    {
        public bool HasValidDirectory { get; set; }

        public bool HasAuthState { get; set; }

        public string GameRoot { get; set; } = string.Empty;

        public string LauncherRoot { get; set; } = string.Empty;

        public string UserDataRoot { get; set; } = string.Empty;

        public string DetectedUid { get; set; } = string.Empty;

        public string LoginType { get; set; } = string.Empty;

        public string ContactHint { get; set; } = string.Empty;

        public string NickNameHint { get; set; } = string.Empty;

        public string RoleName { get; set; } = string.Empty;

        public string RoleLevel { get; set; } = string.Empty;

        public string RoleId { get; set; } = string.Empty;

        public string ServerName { get; set; } = string.Empty;

        public List<string> KnownUids { get; set; } = new List<string>();

        public string Fingerprint { get; set; } = string.Empty;

        public int AuthFileCount { get; set; }

        public long AuthFileBytes { get; set; }

        public string MatchedAccountId { get; set; } = string.Empty;

        public string MatchedAccountAlias { get; set; } = string.Empty;

        public bool MatchedByFingerprint { get; set; }

        public string SummaryText
        {
            get
            {
                if (!HasValidDirectory)
                {
                    return "未配置有效游戏目录";
                }
                if (!HasAuthState)
                {
                    return "当前未检测到已登录账号";
                }
                string primary = !string.IsNullOrEmpty(RoleName)
                                     ? RoleName + (string.IsNullOrEmpty(RoleLevel) ? string.Empty : " Lv." + RoleLevel)
                                     : (!string.IsNullOrEmpty(DetectedUid) ? "UID " + DetectedUid : "已检测到登录态");
                if (!string.IsNullOrEmpty(DetectedUid) && !string.IsNullOrEmpty(RoleName))
                {
                    primary += " · UID " + DetectedUid;
                }
                if (!string.IsNullOrEmpty(ContactHint))
                {
                    primary += " · " + ContactHint;
                }
                return primary;
            }
        }
    }

    public sealed class AccountOperationReport
    {
        public bool Success { get; set; }

        public string Message { get; set; } = string.Empty;

        public AccountRecord Account { get; set; }

        public bool SyncedPreviousAccount { get; set; }

        public string SyncedPreviousAlias { get; set; } = string.Empty;

        public string BackupPath { get; set; } = string.Empty;

        public int FilesAffected { get; set; }
    }

    internal sealed class SnapshotMeta
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("accountId")]
        public string AccountId { get; set; } = string.Empty;

        [JsonPropertyName("channel")]
        public string Channel { get; set; } = string.Empty;

        [JsonPropertyName("detectedUid")]
        public string DetectedUid { get; set; } = string.Empty;

        [JsonPropertyName("autoLogin")]
        public string AutoLogin { get; set; }

        [JsonPropertyName("capturedAtUtc")]
        public string CapturedAtUtc { get; set; } = string.Empty;

        [JsonPropertyName("cefFolders")]
        public List<string> CefFolders { get; set; } = new List<string>();

        [JsonPropertyName("channelSdkProps")]
        public Dictionary<string, Dictionary<string, string>> ChannelSdkProps { get; set; } =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    }
}
