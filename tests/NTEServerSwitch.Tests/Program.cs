using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NTEServerSwitch.Core;

namespace NTEServerSwitch.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        [STAThread]
        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("=== NTEServerSwitch Tests ===");

            Run("ServerChannel.FromLauncherFolder aliases", TestServerChannelAliases);
            Run("EncodingUtil UTF-8 / GBK / Hex", TestEncodingUtil);
            Run("AppSettings auto-discovery modes", TestAppSettingsDiscovery);
            Run("AccountVault CN full lifecycle + auto-sync + LevelDB isolation", TestMockCnLifecycle);
            Run("AccountVault Global + strict cross-server isolation", TestMockGlobalAndIsolation);
            Run("Shared-directory 4-server UserData & SDK isolation", TestSharedDirectoryFourServerIsolation);
            Run("PatcherVersionAligner XML & INI alignment", TestPatcherVersionAlignerXmlAndIni);
            Run("AppConfig channel selection & migration", TestAppConfigChannelSelection);
            Run("Same-family directory binding isolation", TestSameFamilyDirectoryBinding);
            Run("CommandPaletteMatcher scoring & filtering", TestCommandPaletteMatcher);
            Run("AccountVault reorder persistence", TestAccountReorderPersistence);
            Run("Real local NTE installs read-only verification", TestRealLocalInstallsReadOnly);

            Console.WriteLine();
            Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static void AssertEqual(string actual, string expected, string message)
        {
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{message} (expected='{expected}', actual='{actual}')");
            }
        }

        private static void TestServerChannelAliases()
        {
            Assert(ServerChannel.FromLauncherFolder("NTELauncher")?.Id == ChannelId.Official, "NTELauncher -> Official");
            Assert(ServerChannel.FromLauncherFolder("NTEGlobalLauncher")?.Id == ChannelId.Global, "NTEGlobalLauncher -> Global");
            Assert(ServerChannel.FromLauncherFolder("NTEGlobal")?.Id == ChannelId.Global, "NTEGlobal -> Global");
            Assert(ServerChannel.FromLauncherFolder("NTEGlobal.exe")?.Id == ChannelId.Global, "NTEGlobal.exe -> Global");
            Assert(ServerChannel.FromLauncherFolder("NTETWLauncher")?.Id == ChannelId.Taiwan, "NTETWLauncher -> Taiwan");
            Assert(ServerChannel.FromLauncherFolder("NTETW")?.Id == ChannelId.Taiwan, "NTETW -> Taiwan");
        }

        private static void TestEncodingUtil()
        {
            string utf8Text = "异环测试角色";
            AssertEqual(EncodingUtil.DecodeUtf8OrGbk(Encoding.UTF8.GetBytes(utf8Text)), utf8Text, "UTF-8 decode");

            // "测试中文" in GBK: B2 E2 CA D4 D6 D0 CE C4
            byte[] gbkBytes = { 0xB2, 0xE2, 0xCA, 0xD4, 0xD6, 0xD0, 0xCE, 0xC4 };
            AssertEqual(EncodingUtil.DecodeUtf8OrGbk(gbkBytes), "测试中文", "GBK decode");

            AssertEqual(EncodingUtil.TryDecodeHexUtf8("313030303030303031"), "100000001", "Hex ASCII decode");
            AssertEqual(EncodingUtil.TryDecodeHexUtf8("not-hex!"), string.Empty, "Invalid hex returns empty");
        }

        private static void TestAppSettingsDiscovery()
        {
            string tempRoot = CreateTempDir();
            try
            {
                string cnRoot = Path.Combine(tempRoot, "NTE CN");
                string globalRoot = Path.Combine(tempRoot, "NTE Global");
                CreateMockInstall(cnRoot, "NTELauncher", "publish_ob", "NTELauncher");
                CreateMockInstall(globalRoot, "NTEGlobal", "publish_PC", "NTEGlobalLauncher");

                var installs = new List<DetectedInstall>
                {
                    new DetectedInstall { GameRoot = cnRoot, LauncherRoot = Path.Combine(cnRoot, "NTELauncher"), Channel = ServerChannel.Official },
                    new DetectedInstall { GameRoot = globalRoot, LauncherRoot = Path.Combine(globalRoot, "NTEGlobal"), Channel = ServerChannel.Global }
                };

                var settings = new AppSettings();
                int updated = settings.ApplyAutoDiscovery(installs, false);
                Assert(updated == 3, $"Expected 3 channel mappings updated, got {updated}");
                AssertEqual(settings.GetPath(ServerChannel.Official), cnRoot, "Official path");
                AssertEqual(settings.GetPath(ServerChannel.Bilibili), cnRoot, "Bilibili shares CN path");
                AssertEqual(settings.GetPath(ServerChannel.Global), globalRoot, "Global path");
                AssertEqual(settings.GetPath(ServerChannel.Taiwan), string.Empty, "Taiwan remains unbound");
                AssertEqual(settings.GetDirectoryBadge(ServerChannel.Global), "独立目录", "Global badge");
                AssertEqual(settings.GetDirectoryBadge(ServerChannel.Official), "当前区服", "Official badge");
                AssertEqual(settings.GetDirectoryBadge(ServerChannel.Bilibili), "共用国服", "Bilibili badge");
                AssertEqual(settings.GetDirectoryBadge(ServerChannel.Taiwan), "未配置", "Taiwan badge");

                string settingsPath = Path.Combine(tempRoot, "settings.json");
                settings.Theme = "Light";
                settings.Save(settingsPath);
                AppSettings reloaded = AppSettings.Load(settingsPath);
                AssertEqual(reloaded.Theme, "Light", "Persisted theme");
                AssertEqual(reloaded.GetPath(ServerChannel.Global), globalRoot, "Persisted Global path");
            }
            finally
            {
                CleanupTempDir(tempRoot);
            }
        }

        private static void TestMockCnLifecycle()
        {
            string tempRoot = CreateTempDir();
            try
            {
                string gameRoot = Path.Combine(tempRoot, "CN");
                string launcherRoot = CreateMockInstall(gameRoot, "NTELauncher", "publish_ob", "NTELauncher");
                string userData = Path.Combine(launcherRoot, "UserData");
                string vaultRoot = Path.Combine(tempRoot, "vault");
                var vault = new AccountVaultService(vaultRoot);

                // Write initial Account A state
                WriteText(Path.Combine(userData, "Config", "Config.ini"),
                    "[GENERAL]\r\npreVersion=1071216\r\n\r\n" +
                    "[Gplauncher]\r\nLastVer=1.0.7.1216\r\n\r\n" +
                    "[Setting]\r\nautoLogin=1\r\ndownLoadMaxSpeed=4096\r\n\r\n" +
                    "[Game_fhd]\r\nVersion=1.6.9\r\n\r\n" +
                    "[User]\r\nopenIndex_0=1001\r\nuser_t92=TOKEN_A_INITIAL\r\n\r\n" +
                    "[1001]\r\nContactInfo=138****0001\r\nNickName=31303031\r\nLoginType=92\r\n");

                WriteText(Path.Combine(userData, "cache", "player_v3_0"), "PLAYER_A_INITIAL");
                WriteText(Path.Combine(userData, "cache", "395f31303031"), "HEX_A");
                WriteText(Path.Combine(userData, "cache", "log", "0", "ZGVsa2V5"), "DEL_A");
                WriteText(Path.Combine(userData, "beiguo", "keep.bin"), "BEIGUO_KEEP");
                WriteText(Path.Combine(userData, "Patcher", "keep.xml"), "PATCHER_KEEP");
                WriteText(Path.Combine(userData, "Log", "NTEGame.log"),
                    "14:30:24.721 [1]: [DEBUG] [ ] [auto login] uid:1001\r\n" +
                    "14:30:43.067 [1]: [DEBUG] [CHDGamePlayerMgr::setRoleInfo] {\"uid\":\"9_1001\",\"roleName\":\"RoleA\",\"level\":\"60\",\"roleId\":\"90001\"}\r\n");

                AccountOperationReport saveA = vault.CaptureCurrentAccount(gameRoot, ServerChannel.Official, "主号A", "日常");
                Assert(saveA.Success, "Save A should succeed: " + saveA.Message);
                AssertEqual(saveA.Account.DetectedUid, "1001", "A UID");
                AssertEqual(saveA.Account.RoleName, "RoleA", "A RoleName");

                // Upgrade launcher version & switch to Account B with CEF auth files
                WriteText(Path.Combine(userData, "Config", "Config.ini"),
                    "[GENERAL]\r\npreVersion=1080001\r\n\r\n" +
                    "[Gplauncher]\r\nLastVer=1.1.0.0001\r\n\r\n" +
                    "[Setting]\r\nautoLogin=0\r\ndownLoadMaxSpeed=8192\r\n\r\n" +
                    "[Game_fhd]\r\nVersion=1.7.0\r\n\r\n" +
                    "[User]\r\nopenIndex_0=2002\r\nuser_t92=TOKEN_B\r\n\r\n" +
                    "[2002]\r\nContactInfo=139****0002\r\nNickName=32303032\r\nLoginType=92\r\n");

                File.Delete(Path.Combine(userData, "cache", "395f31303031"));
                WriteText(Path.Combine(userData, "cache", "player_v3_0"), "PLAYER_B");
                WriteText(Path.Combine(userData, "cache", "395f32303032"), "HEX_B");
                WriteText(Path.Combine(userData, "cache", "log", "0", "ZGVsa2V5"), "DEL_B");
                WriteText(Path.Combine(userData, "cef_cache_0", "Local State"), "LOCAL_STATE_B");
                WriteText(Path.Combine(userData, "cef_cache_0", "Default", "Network", "Cookies"), "COOKIES_B");
                WriteText(Path.Combine(userData, "cef_cache_0", "Default", "Local Storage", "leveldb", "000001.ldb"), "LEVELDB_B");
                WriteText(Path.Combine(userData, "cef_cache_0", "Default", "Session Storage", "000001.log"), "SESSION_B");
                WriteText(Path.Combine(userData, "Log", "NTEGame.log"),
                    "15:00:00.000 [1]: [DEBUG] [ ] [auto login] uid:2002\r\n" +
                    "15:00:01.000 [1]: [DEBUG] [CHDGamePlayerMgr::setRoleInfo] {\"uid\":\"9_2002\",\"roleName\":\"RoleB\",\"level\":\"35\",\"roleId\":\"90002\"}\r\n");

                AccountOperationReport saveB = vault.CaptureCurrentAccount(gameRoot, ServerChannel.Official, "小号B", "测试");
                Assert(saveB.Success, "Save B should succeed: " + saveB.Message);

                // Switch back to A
                AccountOperationReport swA = vault.SwitchAccount(gameRoot, ServerChannel.Official, saveA.Account.Id, true, false);
                Assert(swA.Success, "Switch to A should succeed: " + swA.Message);

                IniFile liveIni = IniFile.Parse(File.ReadAllText(Path.Combine(userData, "Config", "Config.ini")));
                AssertEqual(liveIni.Get("User", "openIndex_0"), "1001", "A openIndex restored");
                AssertEqual(liveIni.Get("User", "user_t92"), "TOKEN_A_INITIAL", "A token restored");
                AssertEqual(liveIni.Get("1001", "ContactInfo"), "138****0001", "A numeric section restored");
                Assert(liveIni.Get("2002", "ContactInfo") == null, "B numeric section removed");
                AssertEqual(liveIni.Get("Setting", "autoLogin"), "1", "A autoLogin restored");
                AssertEqual(liveIni.Get("Setting", "downLoadMaxSpeed"), "8192", "Non-account setting preserved");
                AssertEqual(liveIni.Get("Game_fhd", "Version"), "1.7.0", "Game_fhd Version NOT reverted");
                AssertEqual(liveIni.Get("Gplauncher", "LastVer"), "1.1.0.0001", "LastVer NOT reverted");
                Assert(File.Exists(Path.Combine(userData, "cache", "395f31303031")), "A hex file restored");
                Assert(!File.Exists(Path.Combine(userData, "cache", "395f32303032")), "B hex file removed");
                Assert(!File.Exists(Path.Combine(userData, "cef_cache_0", "Default", "Network", "Cookies")), "B Cookies cleared for A");
                Assert(!File.Exists(Path.Combine(userData, "cef_cache_0", "Default", "Local Storage", "leveldb", "000001.ldb")), "B LevelDB cleared for A");
                AssertEqual(File.ReadAllText(Path.Combine(userData, "beiguo", "keep.bin")), "BEIGUO_KEEP", "beiguo untouched");
                AssertEqual(File.ReadAllText(Path.Combine(userData, "Patcher", "keep.xml")), "PATCHER_KEEP", "Patcher untouched");

                // Simulate token renewal on A, switch to B (auto-sync), inject stale LevelDB file, switch back to A
                WriteText(Path.Combine(userData, "cache", "player_v3_0"), "PLAYER_A_REFRESHED");
                WriteText(Path.Combine(userData, "cef_cache_0", "Default", "Local Storage", "leveldb", "999999.ldb"), "STALE_LDB");

                AccountOperationReport swB = vault.SwitchAccount(gameRoot, ServerChannel.Official, saveB.Account.Id, true, false);
                Assert(swB.Success, "Switch to B should succeed: " + swB.Message);
                Assert(swB.SyncedPreviousAccount, "Previous account A should have been auto-synced");
                Assert(!File.Exists(Path.Combine(userData, "cef_cache_0", "Default", "Local Storage", "leveldb", "999999.ldb")), "Stale LevelDB file removed before restoring B");
                AssertEqual(File.ReadAllText(Path.Combine(userData, "cef_cache_0", "Default", "Local Storage", "leveldb", "000001.ldb")), "LEVELDB_B", "B LevelDB restored");

                AccountOperationReport swA2 = vault.SwitchAccount(gameRoot, ServerChannel.Official, saveA.Account.Id, true, false);
                Assert(swA2.Success, "Switch back to A should succeed");
                AssertEqual(File.ReadAllText(Path.Combine(userData, "cache", "player_v3_0")), "PLAYER_A_REFRESHED", "Refreshed A token preserved by auto-sync");

                // Clear login for new account + Restore backup
                AccountOperationReport clearRep = vault.ClearLoginForNewAccount(gameRoot, ServerChannel.Official, false);
                Assert(clearRep.Success, "ClearLoginForNewAccount should succeed");
                Assert(!File.Exists(Path.Combine(userData, "cache", "player_v3_0")), "player_v3_0 removed after clear");
                IniFile clearedIni = IniFile.Parse(File.ReadAllText(Path.Combine(userData, "Config", "Config.ini")));
                Assert(clearedIni.Get("User", "openIndex_0") == null, "User section cleared");
                AssertEqual(clearedIni.Get("Game_fhd", "Version"), "1.7.0", "Game_fhd Version still intact after clear");

                AccountOperationReport restoreRep = vault.RestoreLatestBackup(gameRoot, ServerChannel.Official, false);
                Assert(restoreRep.Success, "RestoreLatestBackup should succeed");
                AssertEqual(File.ReadAllText(Path.Combine(userData, "cache", "player_v3_0")), "PLAYER_A_REFRESHED", "Backup restored refreshed A token");
            }
            finally
            {
                CleanupTempDir(tempRoot);
            }
        }

        private static void TestMockGlobalAndIsolation()
        {
            string tempRoot = CreateTempDir();
            try
            {
                string cnRoot = Path.Combine(tempRoot, "CN");
                string globalRoot = Path.Combine(tempRoot, "Global");
                string cnLauncher = CreateMockInstall(cnRoot, "NTELauncher", "publish_ob", "NTELauncher");
                string glLauncher = CreateMockInstall(globalRoot, "NTEGlobal", "publish_PC", "NTEGlobalLauncher");
                string vaultRoot = Path.Combine(tempRoot, "vault");
                var vault = new AccountVaultService(vaultRoot);

                // Mock CN
                WriteText(Path.Combine(cnLauncher, "UserData", "Config", "Config.ini"),
                    "[User]\r\nopenIndex_0=1001\r\nuser_t92=CN_TOK\r\n");
                WriteText(Path.Combine(cnLauncher, "UserData", "cache", "player_v3_0"), "CN_PLAYER");
                AccountOperationReport cnSave = vault.CaptureCurrentAccount(cnRoot, ServerChannel.Official, "国服号", "");
                Assert(cnSave.Success, "CN save ok");

                // Mock Global
                WriteText(Path.Combine(glLauncher, "UserData", "Config", "Config.ini"),
                    "[Game]\r\nVersion_=1.6.4\r\n\r\n[User]\r\n100000001_username=GL_TOK\r\n");
                WriteText(Path.Combine(glLauncher, "UserData", "cache", "player_v3_0"), "GL_PLAYER");
                WriteText(Path.Combine(glLauncher, "UserData", "Log", "NTEGlobalGame.log"),
                    "19:14:14.100 [1]: [DEBUG] [QHDMobileGameMgr::onGlobalLoginFinished] user login finished, uid:100000001 token:*** msg:success\r\n" +
                    "19:14:30.000 [1]: [DEBUG] [CHDGamePlayerMgr::setRoleInfo] {\"uid\":\"100000001\",\"roleName\":\"GlobalHero\",\"level\":\"50\",\"roleId\":\"80001\"}\r\n");

                AccountOperationReport glSave = vault.CaptureCurrentAccount(globalRoot, ServerChannel.Global, "国际服号", "");
                Assert(glSave.Success, "Global save ok");
                AssertEqual(glSave.Account.DetectedUid, "100000001", "Global UID parsed");
                AssertEqual(glSave.Account.RoleName, "GlobalHero", "Global RoleName parsed");

                // Strict cross-server guards
                AccountOperationReport badSwitch = vault.SwitchAccount(cnRoot, ServerChannel.Official, glSave.Account.Id, true, false);
                Assert(!badSwitch.Success, "Cross-server switch must be blocked");

                AccountOperationReport badOverwrite = vault.CaptureCurrentAccount(globalRoot, ServerChannel.Global, "X", "", cnSave.Account.Id);
                Assert(!badOverwrite.Success, "Cross-server overwrite must be blocked");

                Assert(vault.GetAccounts(ServerChannel.Official).Count == 1, "Official has 1 account");
                Assert(vault.GetAccounts(ServerChannel.Global).Count == 1, "Global has 1 account");
                Assert(vault.GetAccounts(ServerChannel.Bilibili).Count == 0, "Bilibili has 0 accounts");
            }
            finally
            {
                CleanupTempDir(tempRoot);
            }
        }

        private static void TestSharedDirectoryFourServerIsolation()
        {
            string tempRoot = CreateTempDir();
            try
            {
                string cnRoot = Path.Combine(tempRoot, "CN");
                string glRoot = Path.Combine(tempRoot, "Global");
                string cnLauncher = CreateMockInstall(cnRoot, "NTELauncher", "publish_ob", "NTELauncher");
                string glLauncher = CreateMockInstall(glRoot, "NTEGlobal", "publish_PC", "NTEGlobalLauncher");
                string vaultRoot = Path.Combine(tempRoot, "vault");
                var vault = new AccountVaultService(vaultRoot);

                // 1) 在独立国际服目录先记录国际服账号 G1（含国际服专属渠道 SDK 键）
                string glUserData = Path.Combine(glLauncher, "UserData");
                WriteText(Path.Combine(glUserData, "Config", "Config.ini"),
                    "[GENERAL]\r\nOneAppId=3000001\r\nPackageName=com.hottagames.nte\r\nchannelAppId=3000001\r\nchannelId=1\r\n\r\n" +
                    "[Game]\r\nloginTypes=8,1,2\r\ndataPath=C:\\Mock\\Saved_Global\r\n\r\n" +
                    "[Platform]\r\ncurrent=US\r\n\r\n" +
                    "[LOCALE]\r\nLangCode=en\r\n\r\n" +
                    "[User]\r\n100000001_username=GL_SHARED_TOK\r\n");
                WriteText(Path.Combine(glUserData, "cache", "player_v3_0"), "GL_PLAYER_SHARED");
                WriteText(Path.Combine(glUserData, "Log", "NTEGlobalGame.log"),
                    "19:14:14.100 [1]: [DEBUG] [QHDMobileGameMgr::onGlobalLoginFinished] user login finished, uid:100000001 token:*** msg:success\r\n");

                AccountOperationReport glSave = vault.CaptureCurrentAccount(glRoot, ServerChannel.Global, "国际服主号", "");
                Assert(glSave.Success, "Global capture before delete should succeed");

                // 2) 删除独立国际服目录，四服共用国服资源目录
                Directory.Delete(glRoot, true);
                var settings = new AppSettings();
                settings.BindAllChannelsToPath(cnRoot);
                AssertEqual(settings.GetPath(ServerChannel.Global), cnRoot, "Global bound to shared CN dir");
                AssertEqual(settings.GetPath(ServerChannel.Taiwan), cnRoot, "Taiwan bound to shared CN dir");
                AssertEqual(settings.GetDirectoryBadge(ServerChannel.Official), "当前区服", "Official badge in shared dir");
                AssertEqual(settings.GetDirectoryBadge(ServerChannel.Global), "共用资源", "Global badge in shared dir");

                // 国服当前在线（故意不手动记录到账号列表，验证通道暂存态）
                string cnUserData = Path.Combine(cnLauncher, "UserData");
                WriteText(Path.Combine(cnUserData, "Config", "Config.ini"),
                    "[GENERAL]\r\nOneAppId=1289\r\nPackageName=10518\r\nchannelAppId=10392\r\nchannelId=9\r\n\r\n" +
                    "[Game]\r\nloginTypes=92\r\ndataPath=C:\\Mock\\Saved_CN\r\n\r\n" +
                    "[Game_fhd]\r\nVersion=1.6.9\r\nloginTypes=92\r\n\r\n" +
                    "[Setting]\r\ndownLoadMaxSpeed=4096\r\n\r\n" +
                    "[User]\r\nopenIndex_0=10086\r\nuser_t92=CN_UNSAVED_TOK\r\n\r\n" +
                    "[10086]\r\nContactInfo=138****8888\r\nLoginType=92\r\n");
                WriteText(Path.Combine(cnUserData, "cache", "player_v3_0"), "CN_UNSAVED_PLAYER");
                WriteText(Path.Combine(cnUserData, "cache", "395f3130303836"), "CN_HEX");
                WriteText(Path.Combine(cnUserData, "Log", "NTEGame.log"),
                    "14:30:24.721 [1]: [DEBUG] [ ] [auto login] uid:10086\r\n" +
                    "14:30:43.067 [1]: [DEBUG] [CHDGamePlayerMgr::setRoleInfo] {\"uid\":\"9_10086\",\"roleName\":\"CNHero\",\"level\":\"60\",\"roleId\":\"999\"}\r\n");

                // 3) 从国服切到国际服 G1
                AccountOperationReport stashCn = vault.StashChannelStateBeforeServerSwitch(cnRoot, ServerChannel.Official, true);
                Assert(stashCn.Success, "Stash CN state should succeed");

                AccountOperationReport actGl = vault.ActivateChannelStateAfterServerSwitch(cnRoot, ServerChannel.Global, glSave.Account.Id);
                Assert(actGl.Success, "Activate Global G1 should succeed: " + actGl.Message);

                IniFile afterGlIni = IniFile.Parse(File.ReadAllText(Path.Combine(cnUserData, "Config", "Config.ini")));
                AssertEqual(afterGlIni.Get("GENERAL", "OneAppId"), "3000001", "Global OneAppId applied");
                AssertEqual(afterGlIni.Get("Game", "loginTypes"), "8,1,2", "Global loginTypes applied");
                AssertEqual(afterGlIni.Get("Game", "dataPath"), @"C:\Mock\Saved_Global", "Global dataPath applied");
                AssertEqual(afterGlIni.Get("Platform", "current"), "US", "Global Platform applied");
                AssertEqual(afterGlIni.Get("LOCALE", "LangCode"), "en", "Global LangCode applied");
                AssertEqual(afterGlIni.Get("Game_fhd", "Version"), "1.6.9", "Game_fhd Version preserved across server switch");
                AssertEqual(afterGlIni.Get("Setting", "downLoadMaxSpeed"), "4096", "Setting preserved across server switch");
                Assert(afterGlIni.Get("User", "openIndex_0") == null, "CN openIndex removed");
                Assert(!File.Exists(Path.Combine(cnUserData, "cache", "395f3130303836")), "CN hex cache removed");
                AssertEqual(File.ReadAllText(Path.Combine(cnUserData, "cache", "player_v3_0")), "GL_PLAYER_SHARED", "Global player_v3_0 restored");

                // 验证跨渠道日志不串读（无 NTEGlobalGame.log 时绝不能误读 NTEGame.log 的 10086）
                LiveLoginInfo glLiveAfter = AccountLoginInspector.Inspect(cnRoot, ServerChannel.Global, vault.LoadStore());
                Assert(glLiveAfter.HasAuthState, "Global auth state active");
                Assert(glLiveAfter.DetectedUid != "10086", "Must NOT leak CN UID 10086 from NTEGame.log into Global!");

                // 4) 从国际服切到从未登录过的台服
                AccountOperationReport stashGl = vault.StashChannelStateBeforeServerSwitch(cnRoot, ServerChannel.Global, true);
                Assert(stashGl.Success, "Stash Global state should succeed");

                AccountOperationReport actTw = vault.ActivateChannelStateAfterServerSwitch(cnRoot, ServerChannel.Taiwan);
                Assert(actTw.Success, "Activate Taiwan clean state should succeed");

                IniFile afterTwIni = IniFile.Parse(File.ReadAllText(Path.Combine(cnUserData, "Config", "Config.ini")));
                Assert(afterTwIni.Get("GENERAL", "OneAppId") == null, "Old OneAppId stripped for clean Taiwan");
                Assert(afterTwIni.Get("Game", "loginTypes") == null, "Old loginTypes stripped for clean Taiwan");
                Assert(afterTwIni.Get("Platform", "current") == null, "Old Platform stripped for clean Taiwan");
                Assert(afterTwIni.Get("LOCALE", "LangCode") == null, "Old LangCode stripped for clean Taiwan");
                AssertEqual(afterTwIni.Get("Game_fhd", "Version"), "1.6.9", "Game_fhd Version still intact on Taiwan");
                LiveLoginInfo twLive = AccountLoginInspector.Inspect(cnRoot, ServerChannel.Taiwan, vault.LoadStore());
                Assert(!twLive.HasAuthState, "Clean Taiwan must have HasAuthState=false");
                AssertEqual(twLive.DetectedUid, string.Empty, "Clean Taiwan must NOT read CN/Global log UID");

                // 5) 切回官服：之前未手动记录的官服登录态与 SDK 键必须自动无损还原
                AccountOperationReport actCn = vault.ActivateChannelStateAfterServerSwitch(cnRoot, ServerChannel.Official);
                Assert(actCn.Success, "Restore stashed CN state should succeed");

                IniFile backCnIni = IniFile.Parse(File.ReadAllText(Path.Combine(cnUserData, "Config", "Config.ini")));
                AssertEqual(backCnIni.Get("GENERAL", "OneAppId"), "1289", "CN OneAppId restored");
                AssertEqual(backCnIni.Get("Game", "loginTypes"), "92", "CN loginTypes restored");
                AssertEqual(backCnIni.Get("Game", "dataPath"), @"C:\Mock\Saved_CN", "CN dataPath restored");
                AssertEqual(backCnIni.Get("User", "openIndex_0"), "10086", "CN unsaved openIndex restored");
                AssertEqual(backCnIni.Get("User", "user_t92"), "CN_UNSAVED_TOK", "CN unsaved token restored");
                Assert(File.Exists(Path.Combine(cnUserData, "cache", "395f3130303836")), "CN hex cache restored");
                AssertEqual(File.ReadAllText(Path.Combine(cnUserData, "cache", "player_v3_0")), "CN_UNSAVED_PLAYER", "CN player_v3_0 restored");
            }
            finally
            {
                CleanupTempDir(tempRoot);
            }
        }

        private static void TestPatcherVersionAlignerXmlAndIni()
        {
            string localXml = @"<?xml version=""1.0"" encoding=""utf-8"" ?>
<config>
    <LocalBranch>PC_160_FHD</LocalBranch>
    <ResVersion>1.6.9</ResVersion>
    <AppVersion>0.0</AppVersion>
    <UpdateResVersion>0.0</UpdateResVersion>
    <Tag>baseTag</Tag>
    <ResSize>56601559903</ResSize>
    <ResCount>335</ResCount>
    <BaseVerson appVersion=""0.0"">
        <Res section=""0.101"" version=""0.101.8"" Tag=""ManageResTag"" ResSize=""12594583192"" ResCount=""280"" />
        <Res section=""0.102"" version=""0.102.8"" Tag=""MoviesTag"" ResSize=""16587668160"" ResCount=""299"" />
    </BaseVerson>
    <Extra>
        <diffHash>1a3db97457c28a1a8e544fea3b25767b</diffHash>
        <listHash>96e783575397ef3a38afb7e010d56941</listHash>
        <speed>50</speed>
    </Extra>
    <Hash>e5906c</Hash>
    <RemoteContent>PRESERVE_ME_123456==</RemoteContent>
</config>";

            string remoteXml = @"<?xml version=""1.0"" ?>
<config>
    <AppVersion>0.0</AppVersion>
    <ResVersion>1.6.4</ResVersion>
    <ResSize>56865071845</ResSize>
    <Hash>a3240f</Hash>
    <BaseVerson appVersion=""0.0"">
        <Res section=""1.6"" version=""1.6.4"" Tag=""baseTag"" ResSize=""56865071845""/>
        <Res section=""0.101"" version=""0.101.4"" Tag=""ManageResTag"" ResSize=""12585979070""/>
        <Res section=""0.102"" version=""0.102.4"" Tag=""MoviesTag"" ResSize=""16587668160""/>
    </BaseVerson>
    <Extra>
        <diffHash>c0f24d4c5bc51f33eb7723eec0db2a50</diffHash>
        <listHash>0825bd23a4e0cc44c261e8c159a97f67</listHash>
    </Extra>
</config>";

            string oldVer, newVer;
            string aligned = PatcherVersionAligner.AlignConfigXmlContent(localXml, remoteXml, "PC_160", out oldVer, out newVer);
            AssertEqual(oldVer, "1.6.9", "Old ResVersion parsed");
            AssertEqual(newVer, "1.6.4", "New ResVersion parsed");
            Assert(aligned.Contains("<LocalBranch>PC_160</LocalBranch>"), "LocalBranch updated");
            Assert(aligned.Contains("<ResVersion>1.6.4</ResVersion>"), "ResVersion updated");
            Assert(aligned.Contains("<ResSize>56865071845</ResSize>"), "ResSize updated");
            Assert(aligned.Contains("<Hash>a3240f</Hash>"), "Hash updated");
            Assert(aligned.Contains("<ResCount>335</ResCount>"), "ResCount preserved");
            Assert(aligned.Contains("version=\"0.101.4\""), "ManageResTag version updated");
            Assert(aligned.Contains("ResSize=\"12585979070\""), "ManageResTag ResSize updated");
            Assert(aligned.Contains("version=\"0.102.4\""), "MoviesTag version updated");
            Assert(aligned.Contains("<diffHash>c0f24d4c5bc51f33eb7723eec0db2a50</diffHash>"), "diffHash updated");
            Assert(aligned.Contains("<listHash>0825bd23a4e0cc44c261e8c159a97f67</listHash>"), "listHash updated");
            Assert(aligned.Contains("<RemoteContent>PRESERVE_ME_123456==</RemoteContent>"), "RemoteContent preserved");
            Assert(aligned.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\" ?>\n"), "XML declaration matches TinyXML format");
            Assert(!aligned.Contains("\r"), "XML uses LF only");
            Assert(aligned.EndsWith("</config>\n"), "XML ends with trailing LF for TinyXML1");

            string tempDir = CreateTempDir();
            try
            {
                string xmlPath = Path.Combine(tempDir, "config.xml");
                WriteText(xmlPath, localXml);
                bool ok = PatcherVersionAligner.AlignConfigXmlFile(xmlPath, remoteXml, "PC_160", out oldVer, out newVer);
                Assert(ok, "AlignConfigXmlFile should return true");
                Assert(File.Exists(xmlPath + ".origin.bak"), "Origin backup created");
                Assert(File.ReadAllText(xmlPath + ".origin.bak").Contains("<ResVersion>1.6.9</ResVersion>"), "Backup preserves original");
                Assert(File.ReadAllText(xmlPath).Contains("<ResVersion>1.6.4</ResVersion>"), "Aligned file updated");

                string iniPath = Path.Combine(tempDir, "Config.ini");
                WriteText(iniPath, "[User]\r\nopenIndex_0=123\r\n\r\n[Game_fhd]\r\nVersion=1.6.9\r\nfirstLogin=0\r\n\r\n[Game_hd]\r\nVersion=1.6.9\r\n");
                bool iniChanged = PatcherVersionAligner.AlignUserDataIniVersion(iniPath, "1.6.4");
                Assert(iniChanged, "AlignUserDataIniVersion should report changed");
                IniFile parsed = IniFile.Parse(File.ReadAllText(iniPath));
                AssertEqual(parsed.Get("User", "openIndex_0"), "123", "User section untouched");
                AssertEqual(parsed.Get("Game_fhd", "Version"), "1.6.4", "Game_fhd Version updated");
                AssertEqual(parsed.Get("Game_fhd", "firstLogin"), "0", "Game_fhd other keys preserved");
                AssertEqual(parsed.Get("Game_hd", "Version"), "1.6.4", "Game_hd Version updated");
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        }

        private static void TestAppConfigChannelSelection()
        {
            string tempDir = CreateTempDir();
            try
            {
                string cfgPath = Path.Combine(tempDir, "AppConfig.json");
                string statePath = Path.Combine(tempDir, "state.json");

                // 1) 全新目录：默认官服 + B服，IsFirstRun=true
                AppConfig fresh = AppConfig.Load(cfgPath, statePath);
                Assert(fresh.IsFirstRun, "Fresh load should be first run");
                Assert(fresh.IsEnabled(ServerChannel.Official) && fresh.IsEnabled(ServerChannel.Bilibili), "Default enables Official + Bilibili");
                Assert(!fresh.IsEnabled(ServerChannel.Global), "Default does not enable Global");

                // 2) 去重、忽略非法项、按固定顺序排列
                List<ChannelId> parsed = AppConfig.ParseChannels(new List<string> { "taiwan", "INVALID", "global", "taiwan" });
                List<ChannelId> ordered = AppConfig.OrderByChannel(parsed);
                Assert(ordered.Count == 2 && ordered[0] == ChannelId.Global && ordered[1] == ChannelId.Taiwan, "Ordered Global then Taiwan");

                // 3) 修改保存后重新加载：IsFirstRun=false 且变更判断准确
                bool changed = fresh.SetEnabledChannels(new[] { ChannelId.Taiwan, ChannelId.Official }, cfgPath);
                Assert(changed, "Changing selection reports changed=true");
                bool changedAgain = fresh.SetEnabledChannels(new[] { ChannelId.Official, ChannelId.Taiwan }, cfgPath);
                Assert(!changedAgain, "Same set in different order reports changed=false");

                AppConfig reloaded = AppConfig.Load(cfgPath, statePath);
                Assert(!reloaded.IsFirstRun, "Reloaded config is not first run");
                Assert(reloaded.IsEnabled(ServerChannel.Official) && reloaded.IsEnabled(ServerChannel.Taiwan), "Reloaded selection preserved");
                Assert(!reloaded.IsEnabled(ServerChannel.Bilibili), "Reloaded Bilibili disabled");

                // 4) 少于 2 个区服回退默认
                WriteText(cfgPath, "{ \"schemaVersion\": 1, \"cacheChannels\": [\"Official\"] }");
                AppConfig fallback = AppConfig.Load(cfgPath, statePath);
                Assert(fallback.EnabledChannels().Count == 2 && fallback.IsEnabled(ServerChannel.Bilibili), "Less than 2 falls back to default");

                // 5) 已有 4 服缓存平滑迁移：不误删缓存且 IsFirstRun=false
                string cfg2 = Path.Combine(tempDir, "AppConfig2.json");
                WriteText(statePath, "{ \"schemaVersion\": 1, \"channels\": { \"official\": { \"files\": [{\"path\":\"/a\",\"size\":1}] }, \"global\": { \"files\": [{\"path\":\"/b\",\"size\":1}] }, \"taiwan\": { \"files\": [{\"path\":\"/c\",\"size\":1}] } } }");
                AppConfig migrated = AppConfig.Load(cfg2, statePath);
                Assert(!migrated.IsFirstRun, "Migrated from existing cache should not prompt first run");
                Assert(migrated.EnabledChannels().Count == 3 && migrated.IsEnabled(ServerChannel.Global) && migrated.IsEnabled(ServerChannel.Taiwan), "Existing cached channels preserved");
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        }

        private static void TestSameFamilyDirectoryBinding()
        {
            var settings = new AppSettings();
            settings.SetPath(ServerChannel.Official, @"E:\NTE_CN");
            settings.SetPath(ServerChannel.Global, @"E:\NTE_Global");

            settings.BindSameFamilyChannelsToPath(ServerChannel.Official, @"E:\NTE_CN");
            AssertEqual(settings.GetPath(ServerChannel.Official), @"E:\NTE_CN", "Official bound to CN");
            AssertEqual(settings.GetPath(ServerChannel.Bilibili), @"E:\NTE_CN", "Bilibili bound to CN");
            AssertEqual(settings.GetPath(ServerChannel.Global), @"E:\NTE_Global", "Global untouched by CN bind");
            AssertEqual(settings.GetPath(ServerChannel.Taiwan), string.Empty, "Taiwan untouched by CN bind");

            settings.BindSameFamilyChannelsToPath(ServerChannel.Global, @"E:\NTE_Overseas");
            AssertEqual(settings.GetPath(ServerChannel.Global), @"E:\NTE_Overseas", "Global bound to Overseas");
            AssertEqual(settings.GetPath(ServerChannel.Taiwan), @"E:\NTE_Overseas", "Taiwan bound to Overseas");
            AssertEqual(settings.GetPath(ServerChannel.Official), @"E:\NTE_CN", "Official untouched by Overseas bind");
            AssertEqual(settings.GetPath(ServerChannel.Bilibili), @"E:\NTE_CN", "Bilibili untouched by Overseas bind");
        }

        private static void TestCommandPaletteMatcher()
        {
            Assert(CommandPaletteMatcher.ScoreMatch("", "切换到 官服") > 0, "Empty query matches everything");
            int exact = CommandPaletteMatcher.ScoreMatch("官服", "官服", "切换到 官服");
            int sub = CommandPaletteMatcher.ScoreMatch("官服", "切换到 官服", "");
            int uid = CommandPaletteMatcher.ScoreMatch("100000001", "国际服主号", "UID 100000001");
            int multi = CommandPaletteMatcher.ScoreMatch("国际 日志", "国际服日志工具", "打开");
            int fuzzy = CommandPaletteMatcher.ScoreMatch("gh", "github release", "");
            int miss = CommandPaletteMatcher.ScoreMatch("台服", "切换到 官服", "UID 123");

            Assert(exact > sub, "Exact title match ranks higher than substring");
            Assert(uid > 0, "UID match succeeds");
            Assert(multi > 0, "Multi-token match succeeds");
            Assert(fuzzy > 0, "Subsequence fuzzy match succeeds for ASCII >= 2");
            Assert(miss < 0, "Non-matching query returns negative");
        }

        private static void TestAccountReorderPersistence()
        {
            string tempRoot = CreateTempDir();
            try
            {
                var vault = new AccountVaultService(Path.Combine(tempRoot, "accounts"));
                var store = new AccountStoreData
                {
                    Accounts = new List<AccountRecord>
                    {
                        new AccountRecord { Id = "a1", Channel = "official", Alias = "号1" },
                        new AccountRecord { Id = "a2", Channel = "official", Alias = "号2" },
                        new AccountRecord { Id = "a3", Channel = "official", Alias = "号3" },
                        new AccountRecord { Id = "g1", Channel = "global", Alias = "国际1" }
                    }
                };
                vault.SaveStore(store);

                bool changed = vault.ReorderChannelAccounts(ServerChannel.Official, new[] { "a3", "a1", "a2" });
                Assert(changed, "Reorder should report changed");

                AccountStoreData reloaded = vault.LoadStore();
                Assert(reloaded.Accounts.First(a => a.Id == "a3").SortOrder == 0, "a3 should be index 0");
                Assert(reloaded.Accounts.First(a => a.Id == "a1").SortOrder == 1, "a1 should be index 1");
                Assert(reloaded.Accounts.First(a => a.Id == "a2").SortOrder == 2, "a2 should be index 2");
                Assert(reloaded.Accounts.First(a => a.Id == "g1").SortOrder == null, "global account untouched");

                bool changedAgain = vault.ReorderChannelAccounts(ServerChannel.Official, new[] { "a3", "a1", "a2" });
                Assert(!changedAgain, "Same order should report unchanged");
            }
            finally
            {
                CleanupTempDir(tempRoot);
            }
        }

        private static void TestRealLocalInstallsReadOnly()
        {
            string cnDir = Environment.GetEnvironmentVariable("NTE_TEST_CN_DIR") ?? string.Empty;
            string glDir = Environment.GetEnvironmentVariable("NTE_TEST_GLOBAL_DIR") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(cnDir) || string.IsNullOrWhiteSpace(glDir) ||
                !Directory.Exists(cnDir) || !Directory.Exists(glDir))
            {
                Console.WriteLine("  (skipped: NTE_TEST_CN_DIR / NTE_TEST_GLOBAL_DIR not set or missing)");
                return;
            }

            string[] watchFiles =
            {
                Path.Combine(cnDir, @"NTELauncher\Config\Config.ini"),
                Path.Combine(cnDir, @"NTELauncher\UserData\Config\Config.ini"),
                Path.Combine(cnDir, @"NTELauncher\UserData\cache\player_v3_0"),
                Path.Combine(glDir, @"NTEGlobal\Config\Config.ini"),
                Path.Combine(glDir, @"NTEGlobal\UserData\Config\Config.ini"),
                Path.Combine(glDir, @"NTEGlobal\UserData\cache\player_v3_0")
            };

            var beforeTimes = watchFiles.Where(File.Exists).ToDictionary(f => f, f => File.GetLastWriteTimeUtc(f));

            List<DetectedInstall> installs = GameInstall.DiscoverInstallations();
            Assert(installs.Any(i => string.Equals(i.GameRoot, cnDir, StringComparison.OrdinalIgnoreCase) && i.Channel?.Id == ChannelId.Official),
                   "Must discover CN install as Official");
            Assert(installs.Any(i => string.Equals(i.GameRoot, glDir, StringComparison.OrdinalIgnoreCase) && i.Channel?.Id == ChannelId.Global),
                   "Must discover Global install as Global");

            LiveLoginInfo cnLive = AccountLoginInspector.Inspect(cnDir, ServerChannel.Official, null);
            LiveLoginInfo glLive = AccountLoginInspector.Inspect(glDir, ServerChannel.Global, null);

            Assert(cnLive.HasAuthState, "CN real install should have auth state");
            Assert(glLive.HasAuthState, "Global real install should have auth state");
            Assert(!string.IsNullOrEmpty(cnLive.DetectedUid), "CN real UID should be detected");
            Assert(!string.IsNullOrEmpty(glLive.DetectedUid), "Global real UID should be detected");
            Console.WriteLine($"  CN detected UID={cnLive.DetectedUid}, known={cnLive.KnownUids.Count}, files={cnLive.AuthFileCount}, hasRole={!string.IsNullOrEmpty(cnLive.RoleName)}");
            Console.WriteLine($"  Global detected UID={glLive.DetectedUid}, known={glLive.KnownUids.Count}, files={glLive.AuthFileCount}, hasRole={!string.IsNullOrEmpty(glLive.RoleName)}");

            foreach (KeyValuePair<string, DateTime> kv in beforeTimes)
            {
                DateTime after = File.GetLastWriteTimeUtc(kv.Key);
                Assert(after == kv.Value, $"Read-only check failed: {kv.Key} modified!");
            }
        }

        private static string CreateMockInstall(string gameRoot, string launcherFolder, string branch, string gplauncherName)
        {
            string launcherRoot = Path.Combine(gameRoot, launcherFolder);
            Directory.CreateDirectory(Path.Combine(launcherRoot, "Config"));
            Directory.CreateDirectory(Path.Combine(launcherRoot, "UserData", "Config"));
            WriteText(Path.Combine(launcherRoot, "Config", "Config.ini"),
                $"[UPDATE_CONFIG]\r\nBranch={branch}\r\n\r\n[Gplauncher]\r\nName={gplauncherName}\r\n");
            return launcherRoot;
        }

        private static void WriteText(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "nte_switch_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void CleanupTempDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch
            {
            }
        }
    }
}
