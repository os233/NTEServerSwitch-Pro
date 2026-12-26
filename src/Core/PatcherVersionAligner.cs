using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Xml.Linq;

namespace NTEServerSwitch.Core
{
    public sealed class VersionAlignReport
    {
        public bool Aligned { get; set; }

        public string OldVersion { get; set; }

        public string NewVersion { get; set; }

        public string BranchName { get; set; }

        public string Message { get; set; }
    }

    /// <summary>
    /// 切服后自动对齐 PatcherSDK 的本地资源版本号（config.xml）与 UserData\Config\Config.ini 中的展示版本号，
    /// 避免共用 Client 目录时启动器误判「当前版本 > 最新版本」而一直显示「开始更新」。
    /// 任何异常仅记录警告，不阻断切服流程。
    /// </summary>
    public static class PatcherVersionAligner
    {
        private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(8);
        private static readonly LogService Log = LogService.Instance;

        public static VersionAlignReport Align(string launcherRoot, ServerChannel target, CancellationToken token)
        {
            var report = new VersionAlignReport();
            if (string.IsNullOrEmpty(launcherRoot) || target == null)
            {
                report.Message = "参数无效，跳过版本对齐。";
                return report;
            }

            try
            {
                string fhdConfigXml = Path.Combine(launcherRoot, "UserData", "Patcher", "PatcherSDK", "config.xml");
                if (!File.Exists(fhdConfigXml))
                {
                    report.Message = "未找到 PatcherSDK config.xml，跳过版本对齐。";
                    return report;
                }

                string patcherConfigDir = ResolvePatcherConfigDirectory(launcherRoot, target);
                string fhdJson = Path.Combine(patcherConfigDir, "fhd", "PatcherConfig.json");
                string rootJson = Path.Combine(patcherConfigDir, "PatcherConfig.json");
                string selectedJson = File.Exists(fhdJson) ? fhdJson : (File.Exists(rootJson) ? rootJson : null);
                if (string.IsNullOrEmpty(selectedJson))
                {
                    report.Message = "未找到 " + target.DisplayName + " 的 PatcherConfig.json，跳过版本对齐。";
                    Log.Warn(report.Message);
                    return report;
                }

                string branchName;
                List<string> baseUrls;
                if (!TryReadPatcherConfig(selectedJson, out branchName, out baseUrls))
                {
                    report.Message = "解析 " + target.DisplayName + " 的 PatcherConfig.json 失败，跳过版本对齐。";
                    Log.Warn(report.Message);
                    return report;
                }

                string remoteXmlText = FetchRemoteConfigXml(baseUrls, branchName, token);
                if (string.IsNullOrEmpty(remoteXmlText))
                {
                    report.Message = "未能拉取 " + target.DisplayName + " 线上版本配置，跳过版本对齐。";
                    Log.Warn(report.Message);
                    return report;
                }

                string oldVer;
                string newVer;
                bool updated = AlignConfigXmlFile(fhdConfigXml, remoteXmlText, branchName, out oldVer, out newVer);
                report.OldVersion = oldVer;
                report.NewVersion = newVer;
                report.BranchName = branchName;

                if (updated)
                {
                    string userDataIni = Path.Combine(GameInstall.UserDataPath(launcherRoot), "Config", "Config.ini");
                    AlignUserDataIniVersion(userDataIni, newVer);
                    TryAlignHdConfigIfPresent(launcherRoot, patcherConfigDir, branchName, token);

                    report.Aligned = true;
                    report.Message = string.Equals(oldVer, newVer, StringComparison.OrdinalIgnoreCase)
                        ? "版本已对齐：" + newVer
                        : "已对齐版本：" + (string.IsNullOrEmpty(oldVer) ? "未知" : oldVer) + " → " + newVer;
                    Log.Success(report.Message + "（分支 " + branchName + "）。");
                }
                else
                {
                    report.Message = "远端配置缺少版本号，跳过对齐。";
                }
                return report;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Message = "版本对齐异常（已忽略）：" + ex.Message;
                Log.Warn(report.Message);
                return report;
            }
        }

        /// <summary>纯逻辑方法：按远端 config.xml 原地更新本地 XML 文本中的版本相关字段，完整保留 RemoteContent 等节点。</summary>
        public static string AlignConfigXmlContent(
            string localXmlText,
            string remoteXmlText,
            string targetBranch,
            out string oldVersion,
            out string newVersion)
        {
            oldVersion = string.Empty;
            newVersion = string.Empty;
            if (string.IsNullOrWhiteSpace(localXmlText) || string.IsNullOrWhiteSpace(remoteXmlText))
            {
                return localXmlText;
            }

            XDocument localDoc = XDocument.Parse(localXmlText, LoadOptions.PreserveWhitespace);
            XDocument remoteDoc = XDocument.Parse(remoteXmlText, LoadOptions.None);

            XElement localRoot = localDoc.Root;
            XElement remoteRoot = remoteDoc.Root;
            if (localRoot == null || remoteRoot == null)
            {
                return localXmlText;
            }

            oldVersion = localRoot.Element("ResVersion")?.Value?.Trim() ?? string.Empty;
            newVersion = remoteRoot.Element("ResVersion")?.Value?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(newVersion))
            {
                return localXmlText;
            }

            if (!string.IsNullOrEmpty(targetBranch))
            {
                SetOrUpdateElement(localRoot, "LocalBranch", targetBranch);
            }
            SetOrUpdateElement(localRoot, "ResVersion", newVersion);
            CopyElementValueIfPresent(remoteRoot, localRoot, "ResSize");
            CopyElementValueIfPresent(remoteRoot, localRoot, "Hash");

            // 按 Tag 匹配更新 <BaseVerson>/<Res>
            XElement remoteBase = remoteRoot.Element("BaseVerson");
            XElement localBase = localRoot.Element("BaseVerson");
            if (remoteBase != null && localBase != null)
            {
                var remoteByTag = remoteBase.Elements("Res")
                    .Where(e => !string.IsNullOrEmpty((string)e.Attribute("Tag")))
                    .GroupBy(e => (string)e.Attribute("Tag"), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                foreach (XElement localRes in localBase.Elements("Res"))
                {
                    string tag = (string)localRes.Attribute("Tag");
                    if (string.IsNullOrEmpty(tag))
                    {
                        continue;
                    }
                    XElement match;
                    if (!remoteByTag.TryGetValue(tag, out match))
                    {
                        continue;
                    }
                    CopyAttributeIfPresent(match, localRes, "version");
                    CopyAttributeIfPresent(match, localRes, "section");
                    CopyAttributeIfPresent(match, localRes, "ResSize");
                }
            }

            // 更新 <Extra> 下的 diffHash / listHash
            XElement remoteExtra = remoteRoot.Element("Extra");
            XElement localExtra = localRoot.Element("Extra");
            if (remoteExtra != null && localExtra != null)
            {
                CopyElementValueIfPresent(remoteExtra, localExtra, "diffHash");
                CopyElementValueIfPresent(remoteExtra, localExtra, "listHash");
            }

            string body = localRoot.ToString(SaveOptions.DisableFormatting);
            string result = "<?xml version=\"1.0\" encoding=\"utf-8\" ?>\n" + body;
            result = result.Replace("\r\n", "\n").Replace("\r", "\n");
            if (!result.EndsWith("\n", StringComparison.Ordinal))
            {
                result += "\n";
            }
            return result;
        }

        /// <summary>纯逻辑方法：仅更新 UserData\Config\Config.ini 中已存在的 [Game_fhd] Version 与 [Game_hd] Version。</summary>
        public static bool AlignUserDataIniVersion(string userDataConfigIniPath, string targetVersion)
        {
            if (string.IsNullOrEmpty(userDataConfigIniPath) ||
                string.IsNullOrEmpty(targetVersion) ||
                !File.Exists(userDataConfigIniPath))
            {
                return false;
            }

            try
            {
                TextDocument doc = TextFile.Read(userDataConfigIniPath);
                IniFile ini = IniFile.Parse(doc.Text);
                bool changed = false;

                if (!string.IsNullOrEmpty(ini.Get("Game_fhd", "Version")))
                {
                    ini.Set("Game_fhd", "Version", targetVersion);
                    changed = true;
                }
                if (!string.IsNullOrEmpty(ini.Get("Game_hd", "Version")))
                {
                    ini.Set("Game_hd", "Version", targetVersion);
                    changed = true;
                }

                if (changed)
                {
                    doc.Text = ini.ToText();
                    TextFile.Write(userDataConfigIniPath, doc);
                }
                return changed;
            }
            catch (Exception ex)
            {
                Log.Warn("更新 UserData Config.ini 展示版本号失败（已忽略）：" + ex.Message);
                return false;
            }
        }

        public static bool AlignConfigXmlFile(
            string localXmlPath,
            string remoteXmlText,
            string targetBranch,
            out string oldVersion,
            out string newVersion)
        {
            oldVersion = string.Empty;
            newVersion = string.Empty;
            if (!File.Exists(localXmlPath))
            {
                return false;
            }

            string localXmlText = File.ReadAllText(localXmlPath, Encoding.UTF8);
            string aligned = AlignConfigXmlContent(localXmlText, remoteXmlText, targetBranch, out oldVersion, out newVersion);
            if (string.IsNullOrEmpty(newVersion))
            {
                return false;
            }

            string backupPath = localXmlPath + ".origin.bak";
            if (!File.Exists(backupPath))
            {
                File.Copy(localXmlPath, backupPath, false);
            }

            File.WriteAllText(localXmlPath, aligned, new UTF8Encoding(false));
            return true;
        }

        private static void TryAlignHdConfigIfPresent(string launcherRoot, string patcherConfigDir, string fhdBranch, CancellationToken token)
        {
            try
            {
                string hdXmlPath = Path.Combine(launcherRoot, "UserData", "Patcher", "hd", "PatcherSDK", "config.xml");
                if (!File.Exists(hdXmlPath))
                {
                    return;
                }

                string hdJsonPath = Path.Combine(patcherConfigDir, "hd", "PatcherConfig.json");
                if (!File.Exists(hdJsonPath))
                {
                    hdJsonPath = Path.Combine(patcherConfigDir, "PatcherConfig.json");
                }
                string branch;
                List<string> urls;
                if (!File.Exists(hdJsonPath) || !TryReadPatcherConfig(hdJsonPath, out branch, out urls))
                {
                    return;
                }

                if (string.Equals(branch, fhdBranch, StringComparison.OrdinalIgnoreCase))
                {
                    branch = branch.EndsWith("_FHD", StringComparison.OrdinalIgnoreCase)
                        ? branch.Substring(0, branch.Length - 4) + "_HD"
                        : branch + "_SD";
                }

                string remoteHd = FetchRemoteConfigXml(urls, branch, token);
                if (!string.IsNullOrEmpty(remoteHd))
                {
                    string oldHd, newHd;
                    AlignConfigXmlFile(hdXmlPath, remoteHd, branch, out oldHd, out newHd);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("对齐 HD PatcherSDK config.xml 失败（已忽略）：" + ex.Message);
            }
        }

        private static string ResolvePatcherConfigDirectory(string launcherRoot, ServerChannel target)
        {
            try
            {
                string configPath = GameInstall.ConfigPath(launcherRoot);
                if (File.Exists(configPath))
                {
                    TextDocument doc = TextFile.Read(configPath);
                    IniFile ini = IniFile.Parse(doc.Text);
                    string rel = ini.Get("Patcher", "configPath")?.Trim();
                    if (!string.IsNullOrEmpty(rel))
                    {
                        string combined = PathUtil.SafeCombine(launcherRoot, rel);
                        if (!string.IsNullOrEmpty(combined) && Directory.Exists(combined))
                        {
                            return combined;
                        }
                    }
                }
            }
            catch
            {
            }

            string appId = target.Id == ChannelId.Global ? "3000001"
                         : target.Id == ChannelId.Taiwan ? "2000013"
                         : "1289";
            return Path.Combine(launcherRoot, "ResFilesM", appId, "PatcherConfig");
        }

        private static bool TryReadPatcherConfig(string jsonPath, out string branchName, out List<string> baseUrls)
        {
            branchName = string.Empty;
            baseUrls = new List<string>();
            try
            {
                string json = File.ReadAllText(jsonPath, Encoding.UTF8);
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("branchName", out JsonElement branchEl))
                    {
                        branchName = branchEl.GetString()?.Trim() ?? string.Empty;
                    }
                    if (root.TryGetProperty("gameResUrl", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in urlEl.EnumerateArray())
                        {
                            string u = item.GetString()?.Trim().TrimEnd('/');
                            if (!string.IsNullOrEmpty(u))
                            {
                                baseUrls.Add(u);
                            }
                        }
                    }
                }
                return !string.IsNullOrEmpty(branchName) && baseUrls.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        private static string FetchRemoteConfigXml(List<string> baseUrls, string branchName, CancellationToken token)
        {
            using (var handler = new HttpClientHandler { UseProxy = true })
            using (var client = new HttpClient(handler) { Timeout = HttpTimeout })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("NTEServerSwitch/1.3");
                foreach (string baseUrl in baseUrls)
                {
                    token.ThrowIfCancellationRequested();
                    string url = baseUrl.TrimEnd('/') + "/" + branchName + "/Version/Windows/config.xml";
                    try
                    {
                        string xml = client.GetStringAsync(url, token).GetAwaiter().GetResult();
                        if (!string.IsNullOrWhiteSpace(xml) && xml.IndexOf("<ResVersion>", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return xml;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        Log.Warn("拉取版本配置超时：" + url);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("拉取版本配置失败：" + url + "（" + ex.Message + "）");
                    }
                }
            }
            return null;
        }

        private static void SetOrUpdateElement(XElement parent, string name, string value)
        {
            XElement el = parent.Element(name);
            if (el != null)
            {
                el.Value = value;
            }
        }

        private static void CopyElementValueIfPresent(XElement srcParent, XElement dstParent, string name)
        {
            XElement src = srcParent.Element(name);
            XElement dst = dstParent.Element(name);
            if (src != null && dst != null && !string.IsNullOrEmpty(src.Value))
            {
                dst.Value = src.Value.Trim();
            }
        }

        private static void CopyAttributeIfPresent(XElement src, XElement dst, string attrName)
        {
            XAttribute srcAttr = src.Attribute(attrName);
            XAttribute dstAttr = dst.Attribute(attrName);
            if (srcAttr != null && dstAttr != null && !string.IsNullOrEmpty(srcAttr.Value))
            {
                dstAttr.Value = srcAttr.Value;
            }
        }
    }
}
