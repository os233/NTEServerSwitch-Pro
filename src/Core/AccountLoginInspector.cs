using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NTEServerSwitch.Core
{
    /// <summary>
    /// 纯只读检测指定游戏目录当前登录的账号元数据（绝不修改游戏目录，绝不泄露令牌原文）。
    /// </summary>
    public static class AccountLoginInspector
    {
        private const int MaxLogTailBytes = 512 * 1024;
        private const long MaxAuthFileBytes = 10 * 1024 * 1024;
        private const long MaxCacheLogFileBytes = 5 * 1024 * 1024;

        private static readonly Regex DigitsOnlyRegex = new Regex(@"^\d+$", RegexOptions.Compiled);
        private static readonly Regex HexCacheFileRegex = new Regex(@"^[0-9a-fA-F]{10,}$", RegexOptions.Compiled);
        private static readonly Regex GlobalUsernameKeyRegex = new Regex(@"^(\d+)_username$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex[] LogUidPatterns =
        {
            new Regex(@"onGlobalLoginFinished\]\s*user login finished,\s*uid:(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"onGlobalTokenLogin\]\s*perf global token login finished:\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\[auto login\]\s*uid:(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"delayNotifyLoginSuccess,\s*\d+_(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"onNotifyLoginSuccess\]\s*notify\s*\d+_(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"onLoginSuccess\]\s*user login success,\s*\d+_(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase)
        };

        private static readonly Regex RoleInfoRegex =
            new Regex(@"CHDGamePlayerMgr::setRoleInfo\]\s*(\{[^\r\n]+\})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool IsDigitsOnly(string text)
        {
            return !string.IsNullOrEmpty(text) && DigitsOnlyRegex.IsMatch(text);
        }

        public static bool IsManagedHexCacheFile(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(Path.GetExtension(fileName)))
            {
                return false;
            }
            return HexCacheFileRegex.IsMatch(fileName);
        }

        public static LiveLoginInfo Inspect(string gameRoot, ServerChannel channel, AccountStoreData store = null)
        {
            var info = new LiveLoginInfo
            {
                GameRoot = gameRoot ?? string.Empty
            };

            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            if (string.IsNullOrEmpty(launcherRoot) || !Directory.Exists(launcherRoot))
            {
                return info;
            }

            string userDataRoot = GameInstall.UserDataPath(launcherRoot);
            info.HasValidDirectory = Directory.Exists(userDataRoot);
            info.LauncherRoot = launcherRoot;
            info.UserDataRoot = userDataRoot;

            if (!info.HasValidDirectory)
            {
                return info;
            }

            string configPath = Path.Combine(userDataRoot, "Config", "Config.ini");
            var knownUids = new List<string>();
            string userSectionFingerprint = string.Empty;
            bool hasConfigAuth = false;

            if (File.Exists(configPath))
            {
                try
                {
                    TextDocument doc = TextFile.Read(configPath);
                    IniFile ini = IniFile.Parse(doc.Text);
                    ParseUserSections(ini, info, knownUids, out hasConfigAuth, out userSectionFingerprint);
                }
                catch
                {
                    // 读取失败按无信息处理，绝不崩溃。
                }
            }

            // 先统计受管认证文件是否存在；无任何线上认证凭据时绝不从历史残留日志伪造当前登录态
            bool hasAuthFiles;
            int fileCount;
            long totalBytes;
            ComputeAuthFilesPresence(userDataRoot, out hasAuthFiles, out fileCount, out totalBytes);

            info.AuthFileCount = fileCount;
            info.AuthFileBytes = totalBytes;
            info.HasAuthState = hasConfigAuth || hasAuthFiles;

            if (info.HasAuthState)
            {
                // 扫描本渠道对应日志文件（只读尾部，严禁跨区读他服日志）补充活跃 UID 与角色信息
                ScanGameLogs(userDataRoot, channel, info);

                // 若配置中没有明确活跃 UID，且已知列表仅有 1 个，用它兜底
                if (string.IsNullOrEmpty(info.DetectedUid) && knownUids.Count == 1)
                {
                    info.DetectedUid = knownUids[0];
                }

                // 如果之前因未找到活跃 UID 而漏掉联系方式，按最终 DetectedUid 再补读一次
                if (string.IsNullOrEmpty(info.ContactHint) && !string.IsNullOrEmpty(info.DetectedUid) && File.Exists(configPath))
                {
                    try
                    {
                        IniFile ini = IniFile.Parse(TextFile.Read(configPath).Text);
                        info.ContactHint = ini.Get(info.DetectedUid, "ContactInfo") ?? string.Empty;
                        info.LoginType = string.IsNullOrEmpty(info.LoginType) ? (ini.Get(info.DetectedUid, "LoginType") ?? string.Empty) : info.LoginType;
                        string decodedNick = EncodingUtil.TryDecodeHexUtf8(ini.Get(info.DetectedUid, "NickName"));
                        if (!string.IsNullOrEmpty(decodedNick) && !string.Equals(decodedNick, info.DetectedUid, StringComparison.OrdinalIgnoreCase))
                        {
                            info.NickNameHint = decodedNick;
                        }
                    }
                    catch
                    {
                        // 忽略。
                    }
                }
            }

            info.KnownUids = knownUids;

            // 计算 SHA-256 指纹
            string fingerprint = info.HasAuthState
                                     ? ComputeFingerprint(userDataRoot, channel, userSectionFingerprint, info.DetectedUid,
                                                          out hasAuthFiles, out fileCount, out totalBytes)
                                     : string.Empty;

            info.AuthFileCount = fileCount;
            info.AuthFileBytes = totalBytes;
            info.Fingerprint = fingerprint;

            if (store != null && channel != null && info.HasAuthState)
            {
                MatchSavedAccount(info, channel, store);
            }

            return info;
        }

        private static void ParseUserSections(
            IniFile ini,
            LiveLoginInfo info,
            List<string> knownUids,
            out bool hasConfigAuth,
            out string fingerprintPart)
        {
            hasConfigAuth = false;
            var fpLines = new List<string>();
            var seenUids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string currentSection = null;
            foreach (IniLine line in ini.Lines)
            {
                if (line.Kind == IniLineKind.Section)
                {
                    currentSection = line.SectionName;
                    if (string.Equals(currentSection, "User", StringComparison.OrdinalIgnoreCase) || IsDigitsOnly(currentSection))
                    {
                        fpLines.Add("[" + currentSection + "]");
                        if (IsDigitsOnly(currentSection) && seenUids.Add(currentSection))
                        {
                            knownUids.Add(currentSection);
                        }
                    }
                    continue;
                }

                if (line.Kind != IniLineKind.Entry || currentSection == null)
                {
                    continue;
                }

                if (string.Equals(currentSection, "User", StringComparison.OrdinalIgnoreCase))
                {
                    hasConfigAuth = true;
                    fpLines.Add(line.Key.Trim() + "=" + (line.Value ?? string.Empty).Trim());

                    if (string.Equals(line.Key, "openIndex_0", StringComparison.OrdinalIgnoreCase) &&
                        IsDigitsOnly((line.Value ?? string.Empty).Trim()))
                    {
                        string uid = line.Value.Trim();
                        info.DetectedUid = uid;
                        if (seenUids.Add(uid))
                        {
                            knownUids.Add(uid);
                        }
                    }
                    else
                    {
                        Match globalMatch = GlobalUsernameKeyRegex.Match(line.Key);
                        if (globalMatch.Success)
                        {
                            string uid = globalMatch.Groups[1].Value;
                            if (seenUids.Add(uid))
                            {
                                knownUids.Add(uid);
                            }
                        }
                    }
                }
                else if (IsDigitsOnly(currentSection))
                {
                    hasConfigAuth = true;
                    fpLines.Add(line.Key.Trim() + "=" + (line.Value ?? string.Empty).Trim());

                    if (string.Equals(currentSection, info.DetectedUid, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(line.Key, "ContactInfo", StringComparison.OrdinalIgnoreCase))
                        {
                            info.ContactHint = line.Value ?? string.Empty;
                        }
                        else if (string.Equals(line.Key, "LoginType", StringComparison.OrdinalIgnoreCase))
                        {
                            info.LoginType = line.Value ?? string.Empty;
                        }
                        else if (string.Equals(line.Key, "NickName", StringComparison.OrdinalIgnoreCase))
                        {
                            string decoded = EncodingUtil.TryDecodeHexUtf8(line.Value);
                            if (!string.IsNullOrEmpty(decoded) &&
                                !string.Equals(decoded, info.DetectedUid, StringComparison.OrdinalIgnoreCase))
                            {
                                info.NickNameHint = decoded;
                            }
                        }
                    }
                }
            }

            fpLines.Sort(StringComparer.Ordinal);
            fingerprintPart = string.Join("\n", fpLines);
        }

        private static void ScanGameLogs(string userDataRoot, ServerChannel channel, LiveLoginInfo info)
        {
            string logDir = Path.Combine(userDataRoot, "Log");
            if (!Directory.Exists(logDir))
            {
                return;
            }

            var candidateFiles = new List<string>();
            // 严格按渠道只读对应启动器日志，避免共用目录时把国服日志误判给国际服/台服
            string[] preferredBases;
            if (channel != null && channel.Id == ChannelId.Global)
            {
                preferredBases = new[] { "NTEGlobalGame.log" };
            }
            else if (channel != null && channel.Id == ChannelId.Taiwan)
            {
                preferredBases = new[] { "NTETWGame.log" };
            }
            else if (channel != null && (channel.Id == ChannelId.Official || channel.Id == ChannelId.Bilibili))
            {
                preferredBases = new[] { "NTEGame.log" };
            }
            else
            {
                preferredBases = new[] { "NTEGame.log", "NTEGlobalGame.log", "NTETWGame.log" };
            }

            foreach (string name in preferredBases)
            {
                string primary = Path.Combine(logDir, name);
                if (File.Exists(primary))
                {
                    candidateFiles.Add(primary);
                }
                for (int i = 1; i <= 2; i++)
                {
                    string bak = primary + ".bak" + i;
                    if (File.Exists(bak))
                    {
                        candidateFiles.Add(bak);
                    }
                }
            }

            string logActiveUid = string.Empty;
            string targetRoleUid = info.DetectedUid;
            bool foundRole = false;

            foreach (string file in candidateFiles)
            {
                string content = ReadLogTail(file);
                if (string.IsNullOrEmpty(content))
                {
                    continue;
                }

                // 仅在尚未从最新日志找到活跃 UID 时更新
                if (string.IsNullOrEmpty(logActiveUid))
                {
                    string uidFromLog = FindLastUidInLog(content);
                    if (!string.IsNullOrEmpty(uidFromLog))
                    {
                        logActiveUid = uidFromLog;
                        if (string.IsNullOrEmpty(targetRoleUid))
                        {
                            targetRoleUid = uidFromLog;
                        }
                        if (string.IsNullOrEmpty(info.DetectedUid))
                        {
                            info.DetectedUid = uidFromLog;
                        }
                    }
                }

                if (!foundRole)
                {
                    string roleName;
                    string roleLevel;
                    string roleId;
                    string serverName;
                    if (FindLastRoleInfo(content, targetRoleUid, out roleName, out roleLevel, out roleId, out serverName))
                    {
                        info.RoleName = roleName;
                        info.RoleLevel = roleLevel;
                        info.RoleId = roleId;
                        info.ServerName = serverName;
                        foundRole = true;
                    }
                }

                if (!string.IsNullOrEmpty(logActiveUid) && foundRole)
                {
                    break;
                }
            }

            // 如果配置里没有 openIndex_0（如国际服），日志里的最新登录 UID 优先级最高
            if (!string.IsNullOrEmpty(logActiveUid) &&
                (channel == null || channel.Id == ChannelId.Global || channel.Id == ChannelId.Taiwan || string.IsNullOrEmpty(info.DetectedUid)))
            {
                info.DetectedUid = logActiveUid;
            }
        }

        private static string ReadLogTail(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = stream.Length;
                    if (len <= 0)
                    {
                        return string.Empty;
                    }
                    int readCount = (int)Math.Min(len, MaxLogTailBytes);
                    long startOffset = len - readCount;
                    stream.Seek(startOffset, SeekOrigin.Begin);

                    byte[] buffer = new byte[readCount];
                    int totalRead = 0;
                    while (totalRead < readCount)
                    {
                        int n = stream.Read(buffer, totalRead, readCount - totalRead);
                        if (n <= 0)
                        {
                            break;
                        }
                        totalRead += n;
                    }

                    int sliceStart = 0;
                    if (startOffset > 0)
                    {
                        // 跳到首个换行符后，避免截断多字节 GBK/UTF-8 字符
                        int nl = Array.IndexOf(buffer, (byte)'\n', 0, totalRead);
                        if (nl >= 0 && nl + 1 < totalRead)
                        {
                            sliceStart = nl + 1;
                        }
                    }

                    if (sliceStart > 0 || totalRead != buffer.Length)
                    {
                        int sliceLen = totalRead - sliceStart;
                        byte[] slice = new byte[sliceLen];
                        Buffer.BlockCopy(buffer, sliceStart, slice, 0, sliceLen);
                        return EncodingUtil.DecodeUtf8OrGbk(slice);
                    }
                    return EncodingUtil.DecodeUtf8OrGbk(buffer);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string FindLastUidInLog(string text)
        {
            int bestIndex = -1;
            string bestUid = string.Empty;

            foreach (Regex pattern in LogUidPatterns)
            {
                MatchCollection matches = pattern.Matches(text);
                if (matches.Count == 0)
                {
                    continue;
                }
                Match last = matches[matches.Count - 1];
                if (last.Index >= bestIndex && last.Groups.Count > 1)
                {
                    bestIndex = last.Index;
                    bestUid = last.Groups[1].Value;
                }
            }

            return bestUid;
        }

        private static bool FindLastRoleInfo(
            string text,
            string targetUid,
            out string roleName,
            out string roleLevel,
            out string roleId,
            out string serverName)
        {
            roleName = string.Empty;
            roleLevel = string.Empty;
            roleId = string.Empty;
            serverName = string.Empty;

            MatchCollection matches = RoleInfoRegex.Matches(text);
            for (int i = matches.Count - 1; i >= 0; i--)
            {
                string json = matches[i].Groups[1].Value;
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        JsonElement root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string uid = ReadJsonString(root, "uid");
                        if (string.IsNullOrEmpty(uid))
                        {
                            continue;
                        }

                        if (!string.IsNullOrEmpty(targetUid) && !UidMatches(uid, targetUid))
                        {
                            continue;
                        }

                        string candidateRoleName = ReadJsonString(root, "roleName");
                        string candidateLevel = ReadJsonString(root, "level");
                        string candidateRoleId = ReadJsonString(root, "roleId");
                        string candidateServerName = ReadJsonString(root, "serverName");

                        bool meaningfulName = !string.IsNullOrEmpty(candidateRoleName)
                                              && !string.Equals(candidateRoleName, uid, StringComparison.OrdinalIgnoreCase)
                                              && (string.IsNullOrEmpty(targetUid) || !string.Equals(candidateRoleName, targetUid, StringComparison.OrdinalIgnoreCase));

                        bool meaningfulRoleId = !string.IsNullOrEmpty(candidateRoleId)
                                                && !string.Equals(candidateRoleId, uid, StringComparison.OrdinalIgnoreCase);

                        if (!meaningfulName && string.IsNullOrEmpty(candidateLevel) && !meaningfulRoleId)
                        {
                            continue;
                        }

                        roleName = meaningfulName ? candidateRoleName : string.Empty;
                        roleLevel = candidateLevel;
                        roleId = meaningfulRoleId ? candidateRoleId : string.Empty;
                        serverName = candidateServerName;
                        return true;
                    }
                }
                catch
                {
                    // 跳过截断或非标准 JSON 行。
                }
            }

            return false;
        }

        private static bool UidMatches(string logUid, string targetUid)
        {
            if (string.Equals(logUid, targetUid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return logUid.EndsWith("_" + targetUid, StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadJsonString(JsonElement obj, string propertyName)
        {
            JsonElement prop;
            if (!obj.TryGetProperty(propertyName, out prop))
            {
                return string.Empty;
            }
            if (prop.ValueKind == JsonValueKind.String)
            {
                return (prop.GetString() ?? string.Empty).Trim();
            }
            if (prop.ValueKind == JsonValueKind.Number)
            {
                return prop.GetRawText();
            }
            return string.Empty;
        }

        private static void ComputeAuthFilesPresence(
            string userDataRoot,
            out bool hasAuthFiles,
            out int fileCount,
            out long totalBytes)
        {
            hasAuthFiles = false;
            fileCount = 0;
            totalBytes = 0;

            string cacheDir = Path.Combine(userDataRoot, "cache");
            if (Directory.Exists(cacheDir))
            {
                try
                {
                    foreach (string file in Directory.GetFiles(cacheDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        string name = Path.GetFileName(file);
                        if (!name.StartsWith("player_v", StringComparison.OrdinalIgnoreCase) &&
                            !IsManagedHexCacheFile(name))
                        {
                            continue;
                        }
                        var fi = new FileInfo(file);
                        if (fi.Exists && fi.Length > 0 && fi.Length <= MaxAuthFileBytes)
                        {
                            hasAuthFiles = true;
                            fileCount++;
                            totalBytes += fi.Length;
                        }
                    }
                }
                catch
                {
                }
            }

            foreach (string cefDir in EnumerateCefDirs(userDataRoot))
            {
                foreach (string rel in EnumerateManagedCefRelativePaths(cefDir))
                {
                    string full = Path.Combine(cefDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    try
                    {
                        var fi = new FileInfo(full);
                        if (fi.Exists && fi.Length > 0 && fi.Length <= MaxAuthFileBytes)
                        {
                            fileCount++;
                            totalBytes += fi.Length;
                            if (rel.EndsWith("Cookies", StringComparison.OrdinalIgnoreCase))
                            {
                                hasAuthFiles = true;
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static string ComputeFingerprint(
            string userDataRoot,
            ServerChannel channel,
            string userSectionFingerprint,
            string detectedUid,
            out bool hasAuthFiles,
            out int fileCount,
            out long totalBytes)
        {
            hasAuthFiles = false;
            fileCount = 0;
            totalBytes = 0;

            using (var sha = SHA256.Create())
            {
                FeedString(sha, "ch:" + (channel?.CacheFolderName ?? string.Empty) + "\n");
                FeedString(sha, "uid:" + (detectedUid ?? string.Empty) + "\n");
                FeedString(sha, userSectionFingerprint ?? string.Empty);

                string cacheDir = Path.Combine(userDataRoot, "cache");
                if (Directory.Exists(cacheDir))
                {
                    string[] topFiles;
                    try
                    {
                        topFiles = Directory.GetFiles(cacheDir, "*", SearchOption.TopDirectoryOnly);
                        Array.Sort(topFiles, StringComparer.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        topFiles = Array.Empty<string>();
                    }

                    foreach (string file in topFiles)
                    {
                        string name = Path.GetFileName(file);
                        bool isPlayer = name.StartsWith("player_v", StringComparison.OrdinalIgnoreCase);
                        bool isHex = IsManagedHexCacheFile(name);
                        if (!isPlayer && !isHex)
                        {
                            continue;
                        }
                        if (AccumulateFile(sha, file, "cache/" + name, MaxAuthFileBytes, ref totalBytes))
                        {
                            fileCount++;
                            hasAuthFiles = true;
                        }
                    }

                    string cacheLogDir = Path.Combine(cacheDir, "log");
                    if (Directory.Exists(cacheLogDir))
                    {
                        foreach (string file in SafeEnumerateFiles(cacheLogDir))
                        {
                            string rel = "cache/log/" + file.Substring(cacheLogDir.Length).TrimStart('\\', '/').Replace('\\', '/');
                            if (AccumulateFile(sha, file, rel, MaxCacheLogFileBytes, ref totalBytes))
                            {
                                fileCount++;
                            }
                        }
                    }
                }

                // CEF 认证文件纳入数量与字节统计；仅在非零字节时纳入指纹
                foreach (string cefDir in EnumerateCefDirs(userDataRoot))
                {
                    string cefName = Path.GetFileName(cefDir);
                    foreach (string rel in EnumerateManagedCefRelativePaths(cefDir))
                    {
                        string full = Path.Combine(cefDir, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (AccumulateFile(sha, full, "cef/" + cefName + "/" + rel, MaxAuthFileBytes, ref totalBytes))
                        {
                            fileCount++;
                            if (rel.EndsWith("Cookies", StringComparison.OrdinalIgnoreCase))
                            {
                                hasAuthFiles = true;
                            }
                        }
                    }
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return Convert.ToHexString(sha.Hash).ToLowerInvariant();
            }
        }

        internal static IEnumerable<string> EnumerateCefDirs(string userDataRoot)
        {
            string[] dirs;
            try
            {
                if (!Directory.Exists(userDataRoot))
                {
                    yield break;
                }
                dirs = Directory.GetDirectories(userDataRoot, "cef_cache_*", SearchOption.TopDirectoryOnly);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                yield break;
            }

            foreach (string d in dirs)
            {
                yield return d;
            }
        }

        internal static List<string> EnumerateManagedCefRelativePaths(string cefDir)
        {
            var relPaths = new List<string>();
            if (string.IsNullOrEmpty(cefDir) || !Directory.Exists(cefDir))
            {
                return relPaths;
            }

            string[] singleFiles =
            {
                "Local State",
                "Default/Network/Cookies",
                "Default/Network/Cookies-journal"
            };

            foreach (string rel in singleFiles)
            {
                string full = Path.Combine(cefDir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full))
                {
                    relPaths.Add(rel);
                }
            }

            string[] subDirs =
            {
                "Default/Local Storage/leveldb",
                "Default/Session Storage"
            };

            foreach (string subRel in subDirs)
            {
                string fullDir = Path.Combine(cefDir, subRel.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(fullDir))
                {
                    continue;
                }
                try
                {
                    string[] files = Directory.GetFiles(fullDir, "*", SearchOption.TopDirectoryOnly);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string f in files)
                    {
                        string name = Path.GetFileName(f);
                        if (string.Equals(name, "LOCK", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var fi = new FileInfo(f);
                        if (fi.Exists && fi.Length <= MaxAuthFileBytes)
                        {
                            relPaths.Add(subRel + "/" + name);
                        }
                    }
                }
                catch
                {
                    // 忽略无权限文件。
                }
            }

            return relPaths;
        }

        internal static IEnumerable<string> SafeEnumerateFiles(string directory)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                yield break;
            }

            foreach (string f in files)
            {
                yield return f;
            }
        }

        private static bool AccumulateFile(SHA256 sha, string path, string key, long maxBytes, ref long totalBytes)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length > maxBytes)
                {
                    return false;
                }
                totalBytes += fi.Length;
                FeedString(sha, "\nfile:" + key + ":" + fi.Length + "\n");
                byte[] buffer = new byte[8192];
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        sha.TransformBlock(buffer, 0, read, null, 0);
                    }
                }
                return fi.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static void FeedString(SHA256 sha, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }

        private static void MatchSavedAccount(LiveLoginInfo info, ServerChannel channel, AccountStoreData store)
        {
            List<AccountRecord> channelAccounts = store.Accounts
                .Where(a => string.Equals(a.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (channelAccounts.Count == 0)
            {
                return;
            }

            // 1) 指纹精确匹配
            if (!string.IsNullOrEmpty(info.Fingerprint))
            {
                AccountRecord exact = channelAccounts.FirstOrDefault(a =>
                    string.Equals(a.Fingerprint, info.Fingerprint, StringComparison.OrdinalIgnoreCase));
                if (exact != null)
                {
                    info.MatchedAccountId = exact.Id;
                    info.MatchedAccountAlias = exact.Alias;
                    info.MatchedByFingerprint = true;
                    return;
                }
            }

            // 2) 上次激活记录 + UID 一致（或在线未解析出 UID）
            string activeId;
            if (store.ActiveAccountByChannel != null &&
                store.ActiveAccountByChannel.TryGetValue(channel.CacheFolderName, out activeId) &&
                !string.IsNullOrEmpty(activeId))
            {
                AccountRecord active = channelAccounts.FirstOrDefault(a =>
                    string.Equals(a.Id, activeId, StringComparison.OrdinalIgnoreCase));
                if (active != null)
                {
                    bool uidOk = string.IsNullOrEmpty(info.DetectedUid)
                                 || string.IsNullOrEmpty(active.DetectedUid)
                                 || string.Equals(active.DetectedUid, info.DetectedUid, StringComparison.OrdinalIgnoreCase);
                    if (uidOk)
                    {
                        info.MatchedAccountId = active.Id;
                        info.MatchedAccountAlias = active.Alias;
                        return;
                    }
                }
            }

            // 3) UID 唯一匹配
            if (!string.IsNullOrEmpty(info.DetectedUid))
            {
                List<AccountRecord> uidMatches = channelAccounts
                    .Where(a => string.Equals(a.DetectedUid, info.DetectedUid, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (uidMatches.Count == 1)
                {
                    info.MatchedAccountId = uidMatches[0].Id;
                    info.MatchedAccountAlias = uidMatches[0].Alias;
                }
            }
        }
    }
}
