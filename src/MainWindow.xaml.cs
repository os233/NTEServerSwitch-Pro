using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using NTEServerSwitch.Controls;
using NTEServerSwitch.Core;
using NTEServerSwitch.Themes;

namespace NTEServerSwitch
{
    public partial class MainWindow : Window
    {
        private readonly ResourceCache _cache = new ResourceCache();
        private readonly AccountVaultService _vault = new AccountVaultService();
        private readonly LogService _log = LogService.Instance;
        private readonly AppSettings _settings;
        private readonly AppConfig _config = AppConfig.Load();

        private ResourceSyncer _syncer;
        private SwitchService _switchService;
        private UpdateClient _updateClient;
        private bool _updatePromptShown;
        private SyncReport _report;
        private CacheState _state;
        private CancellationTokenSource _cancellation;
        private LogWindow _logWindow;
        private bool _busy;
        private bool _syncing;
        private bool _suppressAutoSyncEvent;
#if DEBUG
        private bool _previewMode;
#endif
        private List<DetectedInstall> _discoveredInstalls = new List<DetectedInstall>();
        private ServerChannel _selectedChannel;
        private LiveLoginInfo _currentLiveInfo;
        private Point _accountDragStart;
        private string _draggingAccountId;
        private Border _dragHighlightBorder;

        public MainWindow() : this(AppSettings.Load())
        {
        }

        public MainWindow(AppSettings settings)
        {
            InitializeComponent();
            ThemeManager.ApplyToWindow(this);

            _settings = settings ?? new AppSettings();
            _syncer = new ResourceSyncer(_cache);
            _switchService = new SwitchService(_cache);
            _updateClient = new UpdateClient();

            AppVersionText.Text = "v" + UpdateChecker.CurrentVersionFullText + " · 切服与账号";

            _suppressAutoSyncEvent = true;
            AutoSyncCheckBox.IsChecked = _settings.AutoSyncActiveAccountBeforeSwitch;
            _suppressAutoSyncEvent = false;

            Closed += OnWindowClosed;

            RunDiscovery(overwriteExisting: false, quiet: true);
            _selectedChannel = _settings.GetSelectedChannel();

            RefreshThemeToggleLabel();
            RefreshAllVisuals();

            Loaded += OnWindowLoaded;
        }

        private async void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
#if DEBUG
            string[] args = Environment.GetCommandLineArgs();
            if (args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(a, "--render-preview", StringComparison.OrdinalIgnoreCase)))
            {
                _log.Info("调试自动化模式：跳过启动联网检查。");
                SetStatus("就绪（调试预览模式，未联网）。");
                return;
            }
#endif

            _log.Info("开始检查游戏目录与资源缓存。");
            _ = RunUpdateCheckAsync(true);

            if (_config.IsFirstRun)
            {
                _log.Info("首次启动，弹出资源缓存设置窗口。");
                ShowSettingsDialog(true);
            }

            string syncPath = ResolveSyncGamePath();
            if (string.IsNullOrEmpty(syncPath))
            {
                SetStatus("没有检测到《异环》安装目录，请点击「选择」手动指定。");
                _log.Warn("未自动探测到任何有效游戏安装目录。");
                return;
            }

            await SyncAsync(false);
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            if (_cancellation != null)
            {
                try { _cancellation.Cancel(); } catch { }
            }

            if (_logWindow != null)
            {
                _logWindow.ForceClose();
                _logWindow = null;
            }

            _syncer?.Dispose();
            _syncer = null;

            _updateClient?.Dispose();
            _updateClient = null;
        }

        // ---------- 自动探测 ----------

        private void RunDiscovery(bool overwriteExisting, bool quiet)
        {
            try
            {
                _discoveredInstalls = GameInstall.DiscoverInstallations();
                int updated = _settings.ApplyAutoDiscovery(_discoveredInstalls, overwriteExisting);
                if (updated > 0 || overwriteExisting)
                {
                    _settings.Save();
                }

                if (_discoveredInstalls.Count > 0)
                {
                    string summary = string.Join(" / ", _discoveredInstalls
                        .Select(i => i.Channel?.DisplayName ?? "未知")
                        .Distinct());
                    DiscoverySummaryText.Text = "已探测 " + _discoveredInstalls.Count + " 套客户端（" + summary + "）";
                    if (!quiet)
                    {
                        foreach (DetectedInstall inst in _discoveredInstalls)
                        {
                            _log.Info("探测到 " + (inst.Channel?.DisplayName ?? "未知") + "：" + inst.GameRoot + "（" + inst.Source + "）");
                        }
                    }
                }
                else
                {
                    DiscoverySummaryText.Text = "未探测到客户端";
                }
            }
            catch (Exception ex)
            {
                _log.Warn("自动探测游戏目录失败：" + ex.Message);
            }
        }

        private string SelectedGamePath => _settings.GetValidPath(_selectedChannel);

        private string ResolveSyncGamePath()
        {
            if (!string.IsNullOrEmpty(SelectedGamePath))
            {
                return SelectedGamePath;
            }
            foreach (ServerChannel ch in ServerChannel.All)
            {
                string path = _settings.GetValidPath(ch);
                if (!string.IsNullOrEmpty(path))
                {
                    return path;
                }
            }
            return string.Empty;
        }

        private ServerChannel DetectActualChannel(string gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot))
            {
                return null;
            }
            string launcherRoot = GameInstall.FindLauncherRoot(gameRoot);
            return string.IsNullOrEmpty(launcherRoot) ? null : GameInstall.DetectChannel(launcherRoot);
        }

        // ---------- 界面刷新 ----------

        internal void RefreshThemeVisuals()
        {
            RefreshThemeToggleLabel();
#if DEBUG
            if (_previewMode)
            {
                LoadPreviewSampleData();
                return;
            }
#endif
            RefreshAllVisuals();
        }

        private void RefreshThemeToggleLabel()
        {
            bool dark = ThemeManager.IsDark;
            ThemeToggleText.Text = dark ? "切换浅色主题" : "切换深色主题";
            object icon = TryFindResource(dark ? "IconSun" : "IconMoon");
            if (icon is Geometry geometry)
            {
                ThemeIconPath.Data = geometry;
            }
        }

        private void RefreshAllVisuals()
        {
#if DEBUG
            if (_previewMode)
            {
                return;
            }
#endif

            AccountStoreData store = _vault.LoadStore();
            RefreshChannelNav(store);
            RefreshHeroSection();
            RefreshAccountSection(store);
            RefreshCacheChips();
        }

        private void RefreshChannelNav(AccountStoreData store)
        {
            var navItems = new List<ChannelNavItem>();
            foreach (ServerChannel channel in ServerChannel.All)
            {
                bool selected = _selectedChannel != null && channel.Id == _selectedChannel.Id;
                Color accent = GetChannelColor(channel);
                Brush accentBrush = FrozenBrush(accent);
                int count = store.Accounts.Count(a => string.Equals(a.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase));

                navItems.Add(new ChannelNavItem
                {
                    Channel = channel,
                    DisplayName = channel.DisplayName,
                    DirectoryBadge = _settings.GetDirectoryBadge(channel),
                    AccountCountText = count.ToString(CultureInfo.InvariantCulture),
                    AccentBrush = accentBrush,
                    IndicatorBrush = accentBrush,
                    IndicatorVisibility = selected ? Visibility.Visible : Visibility.Collapsed,
                    RowBackground = selected ? ResourceBrush("NavActiveBrush") : Brushes.Transparent,
                    RowBorder = selected ? ResourceBrush("BorderBrushSubtle") : Brushes.Transparent,
                    TitleWeight = selected ? FontWeights.Bold : FontWeights.Medium,
                    TitleForeground = selected ? ResourceBrush("TextPrimaryBrush") : ResourceBrush("TextSecondaryBrush"),
                    CountBgBrush = selected ? FrozenBrush(Color.FromArgb(46, accent.R, accent.G, accent.B)) : ResourceBrush("CardBackgroundBrush"),
                    CountFgBrush = selected ? accentBrush : ResourceBrush("TextMutedBrush")
                });
            }
            ChannelNavList.ItemsSource = navItems;
        }

        private void RefreshHeroSection()
        {
            ServerChannel channel = _selectedChannel ?? ServerChannel.Official;
            Color accent = GetChannelColor(channel);
            Brush accentBrush = FrozenBrush(accent);
            Brush accentSoft = FrozenBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
            Brush accentBorder = FrozenBrush(Color.FromArgb(95, accent.R, accent.G, accent.B));

            HeroChannelDot.Fill = accentBrush;
            HeroChannelTitle.Text = channel.DisplayName;
            LaunchGameButton.Background = accentBrush;
            CaptureAccountButton.Background = accentBrush;

            AccountScopeBadge.Background = accentSoft;
            AccountScopeBadgeText.Foreground = accentBrush;
            AccountScopeBadgeText.Text = "仅显示" + channel.DisplayName + "账号";

            string boundPath = _settings.GetPath(channel);
            string validPath = _settings.GetValidPath(channel);
            GamePathTextBox.Text = string.IsNullOrEmpty(boundPath) ? "（尚未配置此服目录，可点击「选择」或「重扫」）" : boundPath;

            bool hasPath = !string.IsNullOrEmpty(validPath);
            ServerChannel actual = hasPath ? DetectActualChannel(validPath) : null;
            bool isMismatch = hasPath && actual != null && actual.Id != channel.Id;

            if (!hasPath)
            {
                SetBadge(HeroStatusBadge, HeroStatusBadgeText, "未配置目录", "InsetBackgroundBrush", "BorderBrushSubtle", "TextMutedBrush");
                HeroSubtitleText.Text = "请绑定 " + channel.DisplayName + " 所在的客户端目录（含启动器 Config\\Config.ini）。";
            }
            else if (isMismatch)
            {
                SetBadge(HeroStatusBadge, HeroStatusBadgeText, "目录当前为" + actual.DisplayName, "WarningSoftBrush", "WarningBorderBrush", "WarningTextBrush");
                HeroSubtitleText.Text = "分支 " + actual.Branch + " · 切换为「" + channel.DisplayName + "」后即可操作本服登录态与启动器";
            }
            else
            {
                string launcherFolder = Path.GetFileName(GameInstall.FindLauncherRoot(validPath) ?? string.Empty);
                HeroStatusBadge.Background = accentSoft;
                HeroStatusBadge.BorderBrush = accentBorder;
                HeroStatusBadgeText.Foreground = accentBrush;
                HeroStatusBadgeText.Text = "目录已就绪 · " + channel.Branch;
                HeroSubtitleText.Text = "启动器目录：" + launcherFolder + " · 直接拉起对应渠道启动器";
            }

            SwitchServerButtonText.Text = isMismatch ? "立即切到" + channel.DisplayName : "同步到" + channel.DisplayName;
            LaunchGameButton.IsEnabled = !_busy && hasPath;
            SwitchServerButton.IsEnabled = !_busy && hasPath;
            RefreshShortcutButton.IsEnabled = !_busy && hasPath;
            OpenPathButton.IsEnabled = !string.IsNullOrEmpty(boundPath) && Directory.Exists(boundPath);
            SelectPathButton.IsEnabled = !_busy;
            RescanButton.IsEnabled = !_busy;
            SharePathAllButton.IsEnabled = !_busy && hasPath;
            RefreshCacheButton.IsEnabled = !_busy;
        }

        private void RefreshAccountSection(AccountStoreData store)
        {
            ServerChannel channel = _selectedChannel ?? ServerChannel.Official;
            string validPath = SelectedGamePath;
            bool hasPath = !string.IsNullOrEmpty(validPath);
            ServerChannel actual = hasPath ? DetectActualChannel(validPath) : null;
            bool isMismatch = hasPath && actual != null && actual.Id != channel.Id;

            if (isMismatch)
            {
                MismatchBanner.Visibility = Visibility.Visible;
                MismatchBannerText.Text = "共用资源模式：当前目录为「" + actual.DisplayName + "」。各服账号与登录态完全独立，点「立即切到" +
                                          channel.DisplayName + "」会自动暂存旧服并切入本服；也可直接点下方账号「切服并切号 / 切服并启动」一步到位。";
            }
            else
            {
                MismatchBanner.Visibility = Visibility.Collapsed;
            }

            bool canOperateLive = !_busy && hasPath && !isMismatch;
            bool canSwitchAccount = !_busy && hasPath;
            bool hasBackup = _vault.HasBackup(channel);

            if (!hasPath)
            {
                _currentLiveInfo = null;
                LiveSummaryText.Text = "尚未配置有效游戏目录";
                LiveDetailText.Text = "绑定目录后可自动识别当前登录账号与角色信息。";
                SetBadge(LiveMatchBadge, LiveMatchBadgeText, "未就绪", "InsetBackgroundBrush", "BorderBrushSubtle", "TextMutedBrush");
            }
            else if (isMismatch)
            {
                _currentLiveInfo = null;
                LiveSummaryText.Text = "共享目录当前处于「" + actual.DisplayName + "」";
                LiveDetailText.Text = "以下列表仍仅展示并保护你已保存的「" + channel.DisplayName + "」账号快照。";
                SetBadge(LiveMatchBadge, LiveMatchBadgeText, "需先切服", "WarningSoftBrush", "WarningBorderBrush", "WarningTextBrush");
            }
            else
            {
                _currentLiveInfo = AccountLoginInspector.Inspect(validPath, channel, store);
                LiveSummaryText.Text = _currentLiveInfo.SummaryText;

                if (!_currentLiveInfo.HasAuthState)
                {
                    LiveDetailText.Text = "可点击「启动游戏」登录后，再点「记录当前账号」保存到本服列表。";
                    SetBadge(LiveMatchBadge, LiveMatchBadgeText, "未登录", "InsetBackgroundBrush", "BorderBrushSubtle", "TextMutedBrush");
                }
                else
                {
                    string extra = _currentLiveInfo.AuthFileCount + " 个文件 (" + PathUtil.FormatBytes(_currentLiveInfo.AuthFileBytes) + ")";
                    if (_currentLiveInfo.KnownUids.Count > 1)
                    {
                        extra += " · 缓存含 " + _currentLiveInfo.KnownUids.Count + " 个账号";
                    }
                    if (!string.IsNullOrEmpty(_currentLiveInfo.MatchedAccountAlias))
                    {
                        extra += " · 匹配「" + _currentLiveInfo.MatchedAccountAlias + "」";
                        SetBadge(LiveMatchBadge, LiveMatchBadgeText,
                                 _currentLiveInfo.MatchedByFingerprint ? "已匹配记录" : "当前账号已记录",
                                 "SuccessSoftBrush", "SuccessBorderBrush", "SuccessTextBrush");
                    }
                    else
                    {
                        extra += " · 尚未记录到本地列表";
                        SetBadge(LiveMatchBadge, LiveMatchBadgeText, "未记录", "WarningSoftBrush", "WarningBorderBrush", "WarningTextBrush");
                    }
                    LiveDetailText.Text = extra;
                }
            }

            CaptureAccountButton.IsEnabled = canOperateLive && _currentLiveInfo != null && _currentLiveInfo.HasAuthState;
            LogoutNewAccountButton.IsEnabled = canOperateLive;
            RestoreBackupButton.IsEnabled = canOperateLive && hasBackup;

            // 构建本服账号卡片（优先尊重拖拽后的自定义 SortOrder）
            List<AccountRecord> accounts = store.Accounts
                .Where(a => string.Equals(a.Channel, channel.CacheFolderName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.SortOrder ?? int.MaxValue)
                .ThenByDescending(a => a.LastUsedAt ?? string.Empty)
                .ThenByDescending(a => a.SavedAt ?? string.Empty)
                .ToList();

            AccountCountLabel.Text = "已记录 " + accounts.Count + " 个";
            EmptyAccountsTitle.Text = "尚未记录 " + channel.DisplayName + " 账号";
            EmptyAccountsPanel.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            Color accent = GetChannelColor(channel);
            Brush accentBrush = FrozenBrush(accent);
            Brush avatarBg = FrozenBrush(Color.FromArgb(30, accent.R, accent.G, accent.B));
            Brush avatarBorder = FrozenBrush(Color.FromArgb(80, accent.R, accent.G, accent.B));
            string matchedId = _currentLiveInfo?.MatchedAccountId ?? string.Empty;

            var cards = accounts.Select(acc =>
            {
                bool isActive = !string.IsNullOrEmpty(matchedId) &&
                                string.Equals(acc.Id, matchedId, StringComparison.OrdinalIgnoreCase);

                var parts = new List<string>();
                if (!string.IsNullOrEmpty(acc.DetectedUid)) parts.Add("UID " + acc.DetectedUid);
                if (!string.IsNullOrEmpty(acc.RoleName))
                {
                    parts.Add(acc.RoleName + (string.IsNullOrEmpty(acc.RoleLevel) ? string.Empty : " Lv." + acc.RoleLevel));
                }
                if (!string.IsNullOrEmpty(acc.ContactHint)) parts.Add(acc.ContactHint);

                var noteParts = new List<string>();
                if (!string.IsNullOrEmpty(acc.Note)) noteParts.Add("备注：" + acc.Note);
                noteParts.Add(acc.SnapshotFileCount + " 个文件 · " + PathUtil.FormatBytes(acc.SnapshotBytes));
                if (!string.IsNullOrEmpty(acc.LastUsedAt)) noteParts.Add("最近使用 " + acc.LastUsedAt);
                string noteLine = string.Join("  ·  ", noteParts);

                string avatarChar = string.IsNullOrWhiteSpace(acc.Alias) ? "账" : acc.Alias.Trim().Substring(0, 1);

                return new AccountCardItem
                {
                    Id = acc.Id,
                    Alias = acc.Alias,
                    AvatarText = avatarChar,
                    MetaLine = string.Join(" · ", parts),
                    NoteLine = noteLine,
                    NoteVisibility = string.IsNullOrEmpty(noteLine) ? Visibility.Collapsed : Visibility.Visible,
                    ActiveBadgeVisibility = isActive ? Visibility.Visible : Visibility.Collapsed,
                    AccentBrush = accentBrush,
                    AvatarBgBrush = avatarBg,
                    AvatarBorderBrush = avatarBorder,
                    CardBackground = isActive ? ResourceBrush("AccentSoftBrush") : ResourceBrush("InsetBackgroundBrush"),
                    CardBorder = isActive ? FrozenBrush(Color.FromArgb(120, accent.R, accent.G, accent.B)) : ResourceBrush("BorderBrushSubtle"),
                    SwitchButtonText = isMismatch ? "切服并切号" : "切换",
                    SwitchAndLaunchButtonText = isMismatch ? "切服并启动" : "切换并启动",
                    CanSwitch = canSwitchAccount,
                    CanUpdateLive = canOperateLive
                };
            }).ToList();

            AccountCardsList.ItemsSource = cards;
        }

        private void RefreshCacheChips()
        {
            _state = _report?.State ?? _cache.LoadState();
            var chips = new List<CacheChipItem>();
            foreach (ServerChannel ch in ServerChannel.All)
            {
                chips.Add(new CacheChipItem
                {
                    ChannelName = ch.DisplayName,
                    AccentBrush = FrozenBrush(GetChannelColor(ch)),
                    StatusText = BuildCacheChipStatus(ch, _state)
                });
            }
            CacheChipsList.ItemsSource = chips;
        }

        private string BuildCacheChipStatus(ServerChannel channel, CacheState state)
        {
            if (!_config.IsEnabled(channel))
            {
                return "未启用缓存";
            }
            ChannelCacheState cached = state?.GetChannel(channel);
            if (cached == null || !cached.HasFiles)
            {
                return "未建立";
            }
            int missing;
            long ready = _cache.MeasureReadyBytes(channel, cached, out missing);
            string ver = string.IsNullOrEmpty(cached.Version) ? "已缓存" : cached.Version;
            return missing == 0
                       ? ver + " · " + PathUtil.FormatBytes(ready)
                       : "缺 " + missing + " 个";
        }

        private void SetBadge(Border border, TextBlock textBlock, string text, string bgKey, string borderKey, string fgKey)
        {
            border.Background = ResourceBrush(bgKey);
            border.BorderBrush = ResourceBrush(borderKey);
            textBlock.Foreground = ResourceBrush(fgKey);
            textBlock.Text = text;
        }

        private void SetStatus(string message)
        {
            StatusInfoText.Text = message ?? string.Empty;
        }

        private void SetBusy(bool busy, string message)
        {
            _busy = busy;
            WorkProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy)
            {
                WorkProgressBar.IsIndeterminate = false;
                WorkProgressBar.Value = 0;
                WorkProgressText.Text = string.Empty;
            }
            if (!string.IsNullOrEmpty(message))
            {
                SetStatus(message);
            }
            RefreshAllVisuals();
        }

        private void OnProgress(SyncProgress progress)
        {
            if (progress == null)
            {
                return;
            }
            if (progress.Fraction < 0)
            {
                WorkProgressBar.BeginAnimation(ProgressBar.ValueProperty, null);
                WorkProgressBar.IsIndeterminate = true;
            }
            else
            {
                WorkProgressBar.IsIndeterminate = false;
                double targetVal = Math.Max(0, Math.Min(1, progress.Fraction)) * 100;
                var anim = new DoubleAnimation(targetVal, TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                WorkProgressBar.BeginAnimation(ProgressBar.ValueProperty, anim);
            }
            string text = progress.Stage;
            if (progress.ShowSpeed || progress.BytesPerSecond > 0.5)
            {
                text += progress.BytesPerSecond > 0.5
                            ? " · 速度：" + PathUtil.FormatBytes((long)progress.BytesPerSecond) + "/s"
                            : " · 速度：—";
            }
            if (!string.IsNullOrEmpty(progress.Detail))
            {
                text += " · " + progress.Detail;
            }
            WorkProgressText.Text = text;
        }

        // ---------- 左侧导航与主题 ----------

        private void ChannelNavButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            var btn = sender as Button;
            var channel = btn?.Tag as ServerChannel;
            if (channel == null)
            {
                return;
            }
            _selectedChannel = channel;
            _settings.SelectedChannel = channel.CacheFolderName;
            _settings.Save();
            RefreshAllVisuals();
        }

        private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
        {
            string next = ThemeManager.IsDark ? "Light" : "Dark";
            _settings.Theme = next;
            _settings.Save();
            ThemeManager.Apply(next);
            RefreshThemeVisuals();
            ToastHost.ShowToast(next == "Dark" ? "已切换为深色主题" : "已切换为浅色主题",
                                "界面与弹窗已同步更新配色。", ToastKind.Info, 2200);
        }

        private void AutoSyncCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressAutoSyncEvent)
            {
                return;
            }
            _settings.AutoSyncActiveAccountBeforeSwitch = AutoSyncCheckBox.IsChecked == true;
            _settings.Save();
        }

        // ---------- 路径选择 / 打开 / 重扫 ----------

        private void SelectPathButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                dialog.Description = "请选择「" + _selectedChannel.DisplayName + "」的《异环》安装目录（包含启动器文件夹的那一层）";
                dialog.UseDescriptionForTitle = true;
                string current = SelectedGamePath;
                if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
                {
                    dialog.SelectedPath = current;
                }

                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                {
                    return;
                }

                string normalized = GameInstall.NormalizeGamePath(dialog.SelectedPath);
                if (string.IsNullOrEmpty(normalized))
                {
                    ModernMessageBox.Show(this,
                                    "这个目录里没有启动器的 Config\\Config.ini，请重新选择。",
                                    "目录无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                _settings.SetPath(_selectedChannel, normalized);
                _settings.Save();
                _log.Info("手动绑定 " + _selectedChannel.DisplayName + " 目录：" + normalized);
                ToastHost.ShowToast("已绑定 " + _selectedChannel.DisplayName + " 目录", normalized, ToastKind.Success);
                RefreshAllVisuals();
                _ = SyncAsync(false);
            }
        }

        private void OpenPathButton_Click(object sender, RoutedEventArgs e)
        {
            string path = _settings.GetPath(_selectedChannel);
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + path + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                _log.Warn("打开目录失败：" + ex.Message);
            }
        }

        private void RescanButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            RunDiscovery(overwriteExisting: true, quiet: false);
            RefreshAllVisuals();
            if (_discoveredInstalls.Count > 0)
            {
                string detail = string.Join("\n", _discoveredInstalls.Select(i =>
                    "• " + (i.Channel?.DisplayName ?? "未知") + "：" + i.GameRoot + "（" + i.Source + "）"));
                SetStatus("重新扫描完成，发现 " + _discoveredInstalls.Count + " 套客户端。");
                ModernMessageBox.Show(this, "已自动识别以下《异环》客户端：\n\n" + detail,
                                "重新扫描完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                SetStatus("重新扫描完成，未发现有效客户端目录。");
                ModernMessageBox.Show(this, "没有在本机探测到《异环》客户端，请点击「选择」手动绑定目录。",
                                "未探测到客户端", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SharePathAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            string gamePath = SelectedGamePath;
            if (string.IsNullOrEmpty(gamePath))
            {
                ModernMessageBox.Show(this, "请先选择一个有效的游戏目录。", "无法共用",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool overseas = AppSettings.IsOverseasChannel(_selectedChannel);
            string familyText = overseas ? "国际服 / 台服" : "官服 / B服";
            string otherFamilyText = overseas ? "官服 / B服" : "国际服 / 台服";

            if (ModernMessageBox.Show(this,
                                "将把同系区服（" + familyText + "）绑定到同一目录：\n\n" + gamePath + "\n\n" +
                                "说明：国服（PC_160_FHD）与国际服/台服（PC_160）的核心游戏资源包存在约 56 GB 差异，\n" +
                                "不可直接共用 Client\\ 目录，否则启动器会删除不匹配的校验文件并触发重下。\n" +
                                "本操作不会改动 " + otherFamilyText + " 的目录绑定，各服账号记录依然独立隔离。\n\n是否立即应用？",
                                "同系区服共用此目录", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            _settings.BindSameFamilyChannelsToPath(_selectedChannel, gamePath);
            _settings.Save();
            _log.Success("已将同系区服（" + familyText + "）绑定到共用目录：" + gamePath);
            SetStatus("已设为 " + familyText + " 共用目录：" + gamePath + "（账号与登录态独立隔离）。");
            ToastHost.ShowToast("已设为同系共用目录", familyText + " 共用：" + gamePath, ToastKind.Success);
            RefreshAllVisuals();
        }

        // ---------- 账号记录与切换 ----------

        private void CaptureAccountButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            string gameRoot = SelectedGamePath;
            if (string.IsNullOrEmpty(gameRoot))
            {
                return;
            }

            AccountStoreData store = _vault.LoadStore();
            LiveLoginInfo live = AccountLoginInspector.Inspect(gameRoot, _selectedChannel, store);
            if (!live.HasAuthState)
            {
                ModernMessageBox.Show(this, "当前未检测到可记录的登录态，请先启动游戏并完成一次登录。",
                                "无法记录", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            AccountRecord duplicate = null;
            if (!string.IsNullOrEmpty(live.DetectedUid))
            {
                duplicate = store.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Channel, _selectedChannel.CacheFolderName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.DetectedUid, live.DetectedUid, StringComparison.OrdinalIgnoreCase));
            }

            string defaultAlias = duplicate?.Alias
                                  ?? (!string.IsNullOrEmpty(live.RoleName) ? live.RoleName
                                      : (!string.IsNullOrEmpty(live.NickNameHint) ? live.NickNameHint
                                         : (!string.IsNullOrEmpty(live.DetectedUid) ? "账号 " + live.DetectedUid : _selectedChannel.DisplayName + " 账号")));

            var dialog = new AccountEditDialog(_selectedChannel, live, isEditMode: false,
                                               defaultAlias, duplicate?.Note ?? string.Empty,
                                               duplicate?.Alias)
            {
                Owner = this
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            string overwriteId = dialog.ShouldOverwriteExisting ? duplicate?.Id : null;
            AccountOperationReport result = _vault.CaptureCurrentAccount(
                gameRoot, _selectedChannel, dialog.AccountAlias, dialog.AccountNote, overwriteId);

            if (!result.Success)
            {
                ModernMessageBox.Show(this, result.Message, "记录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetStatus(result.Message);
                ToastHost.ShowToast("账号已记录", result.Message, ToastKind.Success);
            }
            RefreshAllVisuals();
        }

        private async void SwitchAccountButton_Click(object sender, RoutedEventArgs e)
        {
            string id = (sender as Button)?.Tag as string;
            await PerformAccountSwitchAsync(id, launchAfter: false);
        }

        private async void SwitchAndLaunchButton_Click(object sender, RoutedEventArgs e)
        {
            string id = (sender as Button)?.Tag as string;
            await PerformAccountSwitchAsync(id, launchAfter: true);
        }

        private async Task PerformAccountSwitchAsync(string accountId, bool launchAfter)
        {
            if (_busy || string.IsNullOrEmpty(accountId))
            {
                return;
            }
            string gameRoot = SelectedGamePath;
            if (string.IsNullOrEmpty(gameRoot))
            {
                ModernMessageBox.Show(this, "请先绑定有效的游戏目录。", "无法切换", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 共用目录下如果当前目录处于其他服务器，一步到位执行「暂存旧服 → 切服 → 还原目标账号 → 可选启动」
            ServerChannel actual = DetectActualChannel(gameRoot);
            if (actual != null && actual.Id != _selectedChannel.Id)
            {
                await SwitchAsync(_selectedChannel, accountId, launchAfter);
                return;
            }

            if (!EnsureProcessesClosedForAction(gameRoot, "切换账号"))
            {
                return;
            }

            SetBusy(true, "正在切换 " + _selectedChannel.DisplayName + " 账号…");
            AccountOperationReport result = null;
            try
            {
                result = await Task.Run(() => _vault.SwitchAccount(
                    gameRoot, _selectedChannel, accountId, _settings.AutoSyncActiveAccountBeforeSwitch, checkProcessGuard: false));
            }
            catch (Exception ex)
            {
                _log.Exception("切换账号异常：", ex);
                ModernMessageBox.Show(this, "切换账号失败：" + ex.Message, "切换失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusy(false, null);
            }

            if (result == null)
            {
                return;
            }

            if (!result.Success)
            {
                SetStatus(result.Message);
                ModernMessageBox.Show(this, result.Message, "切换失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetStatus(result.Message);
            ToastHost.ShowToast("账号已切换", result.Message, ToastKind.Success);
            if (launchAfter)
            {
                LaunchLauncherInternal(gameRoot, _selectedChannel);
            }
        }

        private void UpdateAccountSnapshotButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            string id = (sender as Button)?.Tag as string;
            string gameRoot = SelectedGamePath;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(gameRoot))
            {
                return;
            }

            AccountStoreData store = _vault.LoadStore();
            AccountRecord target = store.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                return;
            }

            LiveLoginInfo live = AccountLoginInspector.Inspect(gameRoot, _selectedChannel, store);
            if (!live.HasAuthState)
            {
                ModernMessageBox.Show(this, "当前未检测到登录态，无法更新快照。", "提示",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string warning = string.Empty;
            if (!string.IsNullOrEmpty(target.DetectedUid) && !string.IsNullOrEmpty(live.DetectedUid) &&
                !string.Equals(target.DetectedUid, live.DetectedUid, StringComparison.OrdinalIgnoreCase))
            {
                warning = "\n\n注意：当前在线 UID（" + live.DetectedUid + "）与原记录 UID（" + target.DetectedUid + "）不同！";
            }

            if (ModernMessageBox.Show(this,
                                "确定用当前在线登录态覆盖更新「" + target.Alias + "」的快照吗？" + warning,
                                "更新账号快照", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            AccountOperationReport result = _vault.CaptureCurrentAccount(
                gameRoot, _selectedChannel, target.Alias, target.Note, target.Id);
            if (!result.Success)
            {
                ModernMessageBox.Show(this, result.Message, "更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetStatus(result.Message);
            }
            RefreshAllVisuals();
        }

        private void EditAccountButton_Click(object sender, RoutedEventArgs e)
        {
            string id = (sender as Button)?.Tag as string;
            if (string.IsNullOrEmpty(id))
            {
                return;
            }
            AccountRecord target = _vault.LoadStore().Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                return;
            }

            var dialog = new AccountEditDialog(_selectedChannel, null, isEditMode: true, target.Alias, target.Note)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }
            _vault.UpdateMetadata(target.Id, dialog.AccountAlias, dialog.AccountNote);
            SetStatus("已更新账号「" + dialog.AccountAlias + "」信息。");
            ToastHost.ShowToast("已保存账号信息", dialog.AccountAlias, ToastKind.Success, 2600);
            RefreshAllVisuals();
        }

        private void DeleteAccountButton_Click(object sender, RoutedEventArgs e)
        {
            string id = (sender as Button)?.Tag as string;
            if (string.IsNullOrEmpty(id))
            {
                return;
            }
            AccountRecord target = _vault.LoadStore().Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                return;
            }

            if (ModernMessageBox.Show(this,
                                "确定删除账号记录「" + target.Alias + "」及其本地快照吗？\n\n（不会影响当前游戏内已登录的账号。）",
                                "删除账号记录", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }
            _vault.DeleteAccount(target.Id);
            SetStatus("已删除账号记录「" + target.Alias + "」。");
            ToastHost.ShowToast("已删除账号记录", target.Alias, ToastKind.Info, 2600);
            RefreshAllVisuals();
        }

        private void LogoutNewAccountButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            string gameRoot = SelectedGamePath;
            if (string.IsNullOrEmpty(gameRoot))
            {
                return;
            }

            if (ModernMessageBox.Show(this,
                                "将先自动备份当前登录态，然后清空「" + _selectedChannel.DisplayName + "」的登录凭据，方便启动游戏登录新账号。\n\n" +
                                "如果你还没保存当前账号，建议先点「记录当前账号」。是否继续？",
                                "登出并登录新号", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            if (!EnsureProcessesClosedForAction(gameRoot, "清理登录态"))
            {
                return;
            }

            AccountOperationReport result = _vault.ClearLoginForNewAccount(gameRoot, _selectedChannel, checkProcessGuard: false);
            if (!result.Success)
            {
                ModernMessageBox.Show(this, result.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetStatus(result.Message);
            }
            RefreshAllVisuals();
        }

        private void RestoreBackupButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            string gameRoot = SelectedGamePath;
            if (string.IsNullOrEmpty(gameRoot))
            {
                return;
            }

            if (ModernMessageBox.Show(this,
                                "将恢复「" + _selectedChannel.DisplayName + "」最近一次切号或清理前的自动备份。是否继续？",
                                "撤销恢复", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            if (!EnsureProcessesClosedForAction(gameRoot, "恢复备份"))
            {
                return;
            }

            AccountOperationReport result = _vault.RestoreLatestBackup(gameRoot, _selectedChannel, checkProcessGuard: false);
            if (!result.Success)
            {
                ModernMessageBox.Show(this, result.Message, "恢复失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetStatus(result.Message);
            }
            RefreshAllVisuals();
        }

        private bool EnsureProcessesClosedForAction(string gameRoot, string actionName)
        {
            if (!ProcessGuard.AnyRunning(gameRoot))
            {
                return true;
            }
            if (ModernMessageBox.Show(this,
                                actionName + "前需要关闭《异环》启动器和游戏进程。\n\n是否现在自动关闭并继续？",
                                "需要关闭游戏", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return false;
            }
            ProcessGuard.CloseAll(gameRoot, 5000);
            if (ProcessGuard.AnyRunning(gameRoot))
            {
                ModernMessageBox.Show(this, "仍有相关游戏进程未能关闭，请手动退出后再试。",
                                "无法继续", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            return true;
        }

        // ---------- 切服与启动 ----------

        private async void SwitchServerButton_Click(object sender, RoutedEventArgs e)
        {
            await SwitchAsync(_selectedChannel);
        }

        private static string EstimateText(ServerChannel channel)
        {
            switch (channel.Id)
            {
                case ChannelId.Bilibili: return "B服约 241 MB";
                case ChannelId.Global: return "国际服约 142 MB";
                case ChannelId.Taiwan: return "台服约 117 MB";
                default: return "官服约 55 MB";
            }
        }

        private async Task SwitchAsync(ServerChannel target, string targetAccountId = null, bool launchAfter = false)
        {
            if (_busy)
            {
                return;
            }
            string gamePath = _settings.GetValidPath(target);
            if (string.IsNullOrEmpty(gamePath))
            {
                ModernMessageBox.Show(this, "请先为「" + target.DisplayName + "」选择正确的游戏目录。", "无法切换",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ServerChannel preCheckActual = DetectActualChannel(gamePath);
            if (preCheckActual != null &&
                preCheckActual.Id != target.Id &&
                AppSettings.IsOverseasChannel(preCheckActual) != AppSettings.IsOverseasChannel(target))
            {
                if (ModernMessageBox.Show(this,
                                    "检测到跨区服切换：" + preCheckActual.DisplayName + " → " + target.DisplayName + "\n\n" +
                                    "国服系（PC_160_FHD）与海外系（PC_160）的核心游戏包（Client\\）存在约 56 GB 差异！\n" +
                                    "直接共用启动器目录会导致 PatcherSDK 删除不匹配的 .utoc / .sig 校验文件，\n" +
                                    "并触发启动器要求重下约 56 GB 资源。\n\n" +
                                    "建议：海外服单独安装目录（已记录的账号快照仍可随时恢复）。\n" +
                                    "如果你正在将受损目录切回原区服启动器以修复文件，请点「是」继续。\n\n是否继续切换？",
                                    "跨区服资源不兼容警告", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            if (_report == null)
            {
                await SyncAsync(false);
            }

            SyncReport report = _report;
            bool versionMatches = report == null || report.VersionMatches;
            if (report != null && !report.VersionMatches && !string.IsNullOrEmpty(report.LocalVersion))
            {
                if (ModernMessageBox.Show(this,
                                    "本地游戏版本 " + report.LocalVersion + " 与线上版本 " + report.ReferenceVersion + " 不一致。\n\n" +
                                    "为避免文件版本错配，这次只会修改配置文件，不会替换游戏文件。\n" +
                                    "建议先启动一次启动器完成更新，再回来切换。\n\n是否继续？",
                                    "版本不一致", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            if (!_config.IsEnabled(target))
            {
                MessageBoxResult enableAnswer = ModernMessageBox.Show(this,
                    target.DisplayName + " 目前未启用资源缓存，切换时只会修改配置文件，不会替换差异资源文件。\n\n" +
                    "选择「是」打开「资源缓存设置」勾选启用，\n选择「否」继续仅修改配置文件。",
                    "未启用资源缓存", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (enableAnswer == MessageBoxResult.Yes)
                {
                    ShowSettingsDialog(false);
                    return;
                }
            }

            ChannelCacheReport cacheReport = report?.ForChannel(target);
            bool cacheReady = versionMatches && cacheReport != null && cacheReport.Enabled && cacheReport.Ready;

            if (!cacheReady && _config.IsEnabled(target))
            {
                MessageBoxResult answer = ModernMessageBox.Show(this,
                    target.DisplayName + " 的资源缓存还没有准备好" +
                    (cacheReport == null ? string.Empty : "（" + cacheReport.Message + "）") + "。\n\n" +
                    "选择「是」现在联网下载（" + EstimateText(target) + "），\n" +
                    "选择「否」只修改配置文件（游戏文件不会被替换，体积也不会减少）。\n\n是否现在下载？",
                    "资源缓存不完整", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes)
                {
                    await SyncAsync(true);
                    report = _report;
                    versionMatches = report == null || report.VersionMatches;
                    cacheReport = report?.ForChannel(target);
                    cacheReady = versionMatches && cacheReport != null && cacheReport.Enabled && cacheReport.Ready;
                }
            }

            if (!cacheReady)
            {
                if (ModernMessageBox.Show(this,
                                    "现在只能修改配置文件，游戏里仍会保留另一个渠道的文件。\n\n是否继续？",
                                    "仅修改配置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            if (ProcessGuard.AnyRunning(gamePath))
            {
                if (ModernMessageBox.Show(this,
                                    "切换前需要关闭《异环》启动器和游戏。\n\n是否现在关闭并继续？",
                                    "需要关闭游戏", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }
                ProcessGuard.CloseAll(gamePath, 5000);
            }

            // 若共享目录即将从旧渠道切换到目标渠道，先完整暂存旧渠道登录态与渠道 SDK 键
            ServerChannel actualBefore = DetectActualChannel(gamePath);
            bool channelChanged = actualBefore != null && actualBefore.Id != target.Id;
            if (channelChanged)
            {
                _vault.StashChannelStateBeforeServerSwitch(gamePath, actualBefore, _settings.AutoSyncActiveAccountBeforeSwitch);
            }

            CacheState state = cacheReady && report != null ? report.State : null;

            SetBusy(true, "正在切换到" + target.DisplayName + "…");
            _cancellation = new CancellationTokenSource();
            var progress = new Progress<SyncProgress>(OnProgress);
            SwitchReport result = null;
            AccountOperationReport stateResult = null;

            try
            {
                result = await Task.Run(() => _switchService.Apply(gamePath, target, state, progress, _cancellation.Token));
                if (result != null && result.Success && (channelChanged || !string.IsNullOrEmpty(targetAccountId)))
                {
                    stateResult = await Task.Run(() => _vault.ActivateChannelStateAfterServerSwitch(gamePath, target, targetAccountId));
                }
            }
            catch (OperationCanceledException)
            {
                SetStatus("已取消。");
            }
            catch (Exception ex)
            {
                _log.Exception("切换服务器时出错：", ex);
                SetStatus("切换失败，详见日志。");
                ModernMessageBox.Show(this, "切换失败：" + ex.Message + "\n\n详细信息见日志窗口。",
                                "切换失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _cancellation?.Dispose();
                _cancellation = null;
                SetBusy(false, null);
            }

            if (result == null)
            {
                return;
            }

            string statusMsg = result.Message;
            if (stateResult != null && !string.IsNullOrEmpty(stateResult.Message))
            {
                statusMsg += " · " + stateResult.Message;
            }
            SetStatus(statusMsg);
            RefreshShortcutsQuiet(gamePath, target);

            if (result.Failed > 0)
            {
                ModernMessageBox.Show(this,
                                result.Message + "\n\n有 " + result.Failed + " 个文件处理失败，详情见日志窗口。",
                                "部分文件处理失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (stateResult != null && !stateResult.Success)
            {
                ModernMessageBox.Show(this,
                                "服务器切换已完成，但激活目标服账号/登录态失败：\n" + stateResult.Message,
                                "账号状态切换提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (launchAfter && result.Success)
            {
                LaunchLauncherInternal(gamePath, target);
            }
        }

        private void LaunchGameButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            string gamePath = SelectedGamePath;
            if (string.IsNullOrEmpty(gamePath))
            {
                ModernMessageBox.Show(this, "请先选择正确的游戏目录。", "无法启动游戏",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ServerChannel actual = DetectActualChannel(gamePath);
            if (actual != null && actual.Id != _selectedChannel.Id)
            {
                MessageBoxResult r = ModernMessageBox.Show(this,
                    "当前目录实际为「" + actual.DisplayName + "」，与你所选的「" + _selectedChannel.DisplayName + "」不一致。\n\n" +
                    "是否仍直接启动「" + actual.DisplayName + "」启动器？",
                    "渠道不一致提醒", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            LaunchLauncherInternal(gamePath, actual ?? _selectedChannel);
        }

        private void LaunchLauncherInternal(string gamePath, ServerChannel preferred)
        {
            string executable = GameLauncher.Find(gamePath, preferred);
            if (string.IsNullOrEmpty(executable))
            {
                _log.Warn("在游戏目录里没有找到启动器：" + gamePath);
                ModernMessageBox.Show(this,
                                "在游戏目录里没有找到 NTELauncher.exe、NTEGlobalLauncher.exe 或 NTETWLauncher.exe。",
                                "没有找到启动器", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                GameLauncher.Start(executable);
                if (_settings.MinimizeOnLaunch)
                {
                    WindowState = WindowState.Minimized;
                }
                _log.Info("已启动启动器：" + executable);
                SetStatus("已启动 " + Path.GetFileName(executable) + "。");
            }
            catch (Exception ex)
            {
                _log.Exception("启动启动器失败：" + executable, ex);
                ModernMessageBox.Show(this, "启动 " + Path.GetFileName(executable) + " 失败：" + ex.Message,
                                "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RefreshShortcutButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            string gamePath = SelectedGamePath;
            if (string.IsNullOrEmpty(gamePath))
            {
                ModernMessageBox.Show(this, "请先选择正确的游戏目录。", "无法刷新快捷方式",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ServerChannel current = DetectActualChannel(gamePath) ?? _selectedChannel ?? ServerChannel.Official;
            try
            {
                ShortcutRefreshReport report = ShortcutManager.Refresh(gamePath, current);
                _log.Info("刷新快捷方式（" + current.DisplayName + "）：" + report.Describe());
                ToastHost.ShowToast("快捷方式已刷新", report.Describe(), ToastKind.Success, 3800);
                SetStatus(report.Describe());
            }
            catch (Exception ex)
            {
                _log.Exception("刷新快捷方式失败：", ex);
                ModernMessageBox.Show(this, "刷新快捷方式失败：" + ex.Message, "刷新失败",
                                MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RefreshShortcutsQuiet(string gamePath, ServerChannel channel)
        {
            try
            {
                ShortcutRefreshReport report = ShortcutManager.Refresh(gamePath, channel);
                if (report.Paths.Count > 0)
                {
                    _log.Info("已同步快捷方式（" + channel.DisplayName + "）：" + report.Describe());
                }
            }
            catch (Exception ex)
            {
                _log.Warn("自动刷新快捷方式失败：" + ex.Message);
            }
        }

        // ---------- 资源同步与检查更新 ----------

        private async Task SyncAsync(bool forceRefresh)
        {
            if (_busy)
            {
                return;
            }
            string gamePath = ResolveSyncGamePath();
            if (string.IsNullOrEmpty(gamePath))
            {
                SetStatus("请先选择游戏目录。");
                return;
            }

            _syncing = true;
            SetBusy(true, forceRefresh ? "正在更新资源缓存…" : "正在检查资源更新…");
            _cancellation = new CancellationTokenSource();
            var progress = new Progress<SyncProgress>(OnProgress);
            int started = Environment.TickCount;

            try
            {
                SyncReport report = await _syncer.SyncAsync(gamePath, forceRefresh, _config.EnabledChannels(),
                                                            progress, _cancellation.Token);
                _report = report;
                _state = report.State;

                string elapsed = ((Environment.TickCount - started) / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
                SetStatus((string.IsNullOrEmpty(report.Message) ? "资源检查完成" : report.Message) + "（" + elapsed + " 秒）");
            }
            catch (OperationCanceledException)
            {
                SetStatus("已取消。");
            }
            catch (Exception ex)
            {
                _log.Exception("检查资源更新时出错：", ex);
                SetStatus("检查资源更新失败，详见日志。");
            }
            finally
            {
                _cancellation?.Dispose();
                _cancellation = null;
                _syncing = false;
                SetBusy(false, null);
            }
        }

        private void RefreshCacheButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_busy)
            {
                _ = SyncAsync(true);
            }
        }

        private async Task RunUpdateCheckAsync(bool silent)
        {
            if (silent)
            {
                if (_updatePromptShown)
                {
                    return;
                }
                await Task.Delay(1200);
            }
            if (_updateClient == null)
            {
                return;
            }
            if (!silent)
            {
                SetStatus("正在检查新版本…");
            }

            ReleaseInfo release = await UpdateChecker.CheckAsync(_updateClient, CancellationToken.None);
            if (release == null)
            {
                if (!silent)
                {
                    SetStatus("检查更新失败，请稍后再试。");
                    ModernMessageBox.Show(this, "检查更新失败，请检查网络后重试。", "检查更新",
                                    MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return;
            }

            string current = UpdateChecker.CurrentVersionFullText;
            if (!UpdateChecker.IsNewer(release.TagName, UpdateChecker.CurrentVersion))
            {
                if (!silent)
                {
                    SetStatus("已是最新版本 " + current + "。");
                    ModernMessageBox.Show(this, "当前已经是最新版本 " + current + "。", "检查更新",
                                    MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return;
            }

            _updatePromptShown = true;
            SetStatus("发现新版本 " + release.Version + "，点击「检查版本更新」可前往下载。");

            if (ModernMessageBox.Show(this,
                                "发现上游新版本 " + release.Version + "（当前 " + current + "）。\n\n是否前往 GitHub Releases 查看？",
                                "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                OpenUrl(string.IsNullOrEmpty(release.HtmlUrl) ? UpdateChecker.LatestReleasePageUrl : release.HtmlUrl);
            }
        }

        private void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _log.Warn("打开链接失败：" + url + " - " + ex.Message);
            }
        }

        private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            await RunUpdateCheckAsync(false);
        }

        // ---------- 其他窗口 ----------

        private void LogButton_Click(object sender, RoutedEventArgs e)
        {
            ShowLogWindow();
        }

        internal LogWindow ShowLogWindow()
        {
            if (_logWindow == null)
            {
                _logWindow = new LogWindow { Owner = this };
                _logWindow.Closed += delegate { _logWindow = null; };
            }
            _logWindow.Show();
            _logWindow.Activate();
            return _logWindow;
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSettingsDialog(false);
        }

        private void ShowSettingsDialog(bool firstRun)
        {
            var window = new SettingsWindow(_config, firstRun) { Owner = this };
            if (window.ShowDialog() != true)
            {
                return;
            }
            if (!window.Changed)
            {
                if (firstRun)
                {
                    _log.Info("首次启动未修改勾选，按默认设置继续。");
                }
                return;
            }

            _log.Info("缓存资源设置改为：" + _config.Describe() + "。");
            _report = null;

            if (_busy && _syncing)
            {
                SetStatus("设置已更新，正在按新的勾选重新同步…");
                _cancellation?.Cancel();
                _ = RestartSyncAsync();
                return;
            }

            if (_busy)
            {
                SetStatus("设置已保存，本次操作完成后生效。");
                RefreshCacheChips();
                return;
            }

            RefreshCacheChips();
            _ = SyncAsync(false);
        }

        private async Task RestartSyncAsync()
        {
            while (_syncing)
            {
                await Task.Delay(120);
            }
            SetStatus("已按新的勾选重新开始…");
            RefreshCacheChips();
            await SyncAsync(false);
        }

        private void AboutButton_Click(object sender, RoutedEventArgs e)
        {
            var window = new AboutWindow { Owner = this };
            window.ShowDialog();
        }

        // ---------- cmdk 快速命令面板 ----------

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (CommandPaletteHost.IsOpen)
                {
                    CommandPaletteHost.Close();
                }
                else
                {
                    OpenCommandPalette();
                }
                e.Handled = true;
            }
        }

        private void CommandTriggerButton_Click(object sender, RoutedEventArgs e)
        {
            OpenCommandPalette();
        }

        internal void OpenCommandPalette(string initialQuery = "")
        {
            CommandPaletteHost.Open(BuildCommandPaletteItems(), initialQuery);
        }

        private List<CommandPaletteItem> BuildCommandPaletteItems()
        {
            var items = new List<CommandPaletteItem>();

            // 1) 切换区服
            foreach (ServerChannel ch in ServerChannel.All)
            {
                ServerChannel target = ch;
                items.Add(new CommandPaletteItem
                {
                    Group = "切换区服",
                    Title = "切换到 " + target.DisplayName,
                    Subtitle = _settings.GetValidPath(target) is string p && !string.IsNullOrEmpty(p) ? p : "尚未绑定目录",
                    Badge = _settings.GetDirectoryBadge(target),
                    Keywords = target.CacheFolderName + " server switch 区服",
                    AccentBrush = FrozenBrush(GetChannelColor(target)),
                    ExecuteAction = () =>
                    {
                        if (_busy) return;
                        _selectedChannel = target;
                        _settings.SelectedChannel = target.CacheFolderName;
                        _settings.Save();
                        RefreshAllVisuals();
                    }
                });
            }

            // 2) 所有区服已保存账号
            AccountStoreData store = _vault.LoadStore();
            foreach (AccountRecord acc in store.Accounts
                .OrderBy(a => a.SortOrder ?? int.MaxValue)
                .ThenByDescending(a => a.LastUsedAt ?? string.Empty))
            {
                ServerChannel ch = ServerChannel.FromCacheFolder(acc.Channel);
                string accId = acc.Id;
                items.Add(new CommandPaletteItem
                {
                    Group = "已保存账号",
                    Title = acc.Alias,
                    Subtitle = ch.DisplayName + (string.IsNullOrEmpty(acc.DetectedUid) ? "" : " · UID " + acc.DetectedUid)
                               + (string.IsNullOrEmpty(acc.RoleName) ? "" : " · " + acc.RoleName),
                    Badge = ch.DisplayName,
                    Keywords = acc.DetectedUid + " " + acc.RoleName + " " + acc.Note + " " + ch.CacheFolderName + " account 账号",
                    AccentBrush = FrozenBrush(GetChannelColor(ch)),
                    ExecuteAction = () =>
                    {
                        if (_busy) return;
                        _selectedChannel = ch;
                        _settings.SelectedChannel = ch.CacheFolderName;
                        _settings.Save();
                        RefreshAllVisuals();
                        _ = PerformAccountSwitchAsync(accId, launchAfter: true);
                    }
                });
            }

            // 3) 常用操作
            Brush defaultAccent = ResourceBrush("AccentBrush");
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "启动当前区服游戏", Subtitle = _selectedChannel.DisplayName, Badge = "启动", Keywords = "launch play start game", AccentBrush = defaultAccent, ExecuteAction = () => LaunchGameButton_Click(this, new RoutedEventArgs()) });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "记录当前账号", Subtitle = "保存当前在线登录态到「" + _selectedChannel.DisplayName + "」", Badge = "账号", Keywords = "capture save add record", AccentBrush = defaultAccent, ExecuteAction = () => { if (CaptureAccountButton.IsEnabled) CaptureAccountButton_Click(this, new RoutedEventArgs()); else ToastHost.ShowToast("当前无法记录账号", "请先绑定目录并登录一次游戏。", ToastKind.Warning); } });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "更新资源缓存", Subtitle = "联网刷新已勾选区服的差异文件", Badge = "缓存", Keywords = "sync download refresh cache", AccentBrush = defaultAccent, ExecuteAction = () => RefreshCacheButton_Click(this, new RoutedEventArgs()) });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "资源缓存设置", Subtitle = "勾选要保留缓存的区服", Badge = "设置", Keywords = "settings config cache", AccentBrush = defaultAccent, ExecuteAction = () => ShowSettingsDialog(false) });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "刷新游戏快捷方式", Subtitle = "同步桌面与开始菜单入口", Badge = "工具", Keywords = "shortcut desktop", AccentBrush = defaultAccent, ExecuteAction = () => RefreshShortcutButton_Click(this, new RoutedEventArgs()) });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "打开运行日志", Subtitle = "查看诊断与操作记录", Badge = "日志", Keywords = "log debug", AccentBrush = defaultAccent, ExecuteAction = () => ShowLogWindow() });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = ThemeManager.IsDark ? "切换浅色主题" : "切换深色主题", Subtitle = "实时切换双主题配色", Badge = "主题", Keywords = "theme dark light", AccentBrush = defaultAccent, ExecuteAction = () => ThemeToggleButton_Click(this, new RoutedEventArgs()) });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "检查版本更新", Subtitle = "检查 GitHub 上游最新发行版", Badge = "更新", Keywords = "update github release", AccentBrush = defaultAccent, ExecuteAction = () => _ = RunUpdateCheckAsync(false) });
            items.Add(new CommandPaletteItem { Group = "常用操作", Title = "关于本程序", Subtitle = "版本信息与开源项目说明", Badge = "关于", Keywords = "about version", AccentBrush = defaultAccent, ExecuteAction = () => AboutButton_Click(this, new RoutedEventArgs()) });

            return items;
        }

        // ---------- React Dropzone 风格拖拽目录绑定 ----------

        private void RootGrid_PreviewDragOver(object sender, DragEventArgs e)
        {
            // 账号卡片内部排序拖拽不弹出目录绑定浮层
            if (e.Data.GetDataPresent("NTEAccountCardId"))
            {
                return;
            }
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths != null && paths.Length > 0 && Directory.Exists(paths[0]))
            {
                e.Effects = DragDropEffects.Link;
                FolderDropTitleText.Text = "松开绑定为「" + _selectedChannel.DisplayName + "」游戏目录";
                FolderDropOverlay.Visibility = Visibility.Visible;
                e.Handled = true;
            }
        }

        private void RootGrid_DragLeave(object sender, DragEventArgs e)
        {
            Point pos = e.GetPosition(this);
            if (pos.X <= 2 || pos.Y <= 2 || pos.X >= ActualWidth - 2 || pos.Y >= ActualHeight - 2)
            {
                FolderDropOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void RootGrid_Drop(object sender, DragEventArgs e)
        {
            FolderDropOverlay.Visibility = Visibility.Collapsed;
            if (e.Data.GetDataPresent("NTEAccountCardId") || !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }
            if (_busy)
            {
                return;
            }
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0 || !Directory.Exists(paths[0]))
            {
                return;
            }

            string normalized = GameInstall.NormalizeGamePath(paths[0]);
            if (string.IsNullOrEmpty(normalized))
            {
                ToastHost.ShowToast("目录无效", "未在该目录找到启动器 Config\\Config.ini。", ToastKind.Warning, 3800);
                return;
            }

            _settings.SetPath(_selectedChannel, normalized);
            _settings.Save();
            _log.Info("拖拽绑定 " + _selectedChannel.DisplayName + " 目录：" + normalized);
            ToastHost.ShowToast("已通过拖拽绑定目录", _selectedChannel.DisplayName + " → " + normalized, ToastKind.Success);
            RefreshAllVisuals();
            _ = SyncAsync(false);
            e.Handled = true;
        }

        // ---------- dnd-kit 风格账号卡片拖拽排序 ----------

        private void AccountCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject src && FindAncestor<Button>(src) != null)
            {
                _draggingAccountId = null;
                return;
            }
            if (sender is Border border && border.Tag is string id)
            {
                _accountDragStart = e.GetPosition(this);
                _draggingAccountId = id;
            }
        }

        private void AccountCard_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_busy || e.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_draggingAccountId))
            {
                return;
            }
            Point pos = e.GetPosition(this);
            if (Math.Abs(pos.X - _accountDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _accountDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }
            if (sender is Border border)
            {
                var data = new DataObject("NTEAccountCardId", _draggingAccountId);
                string dragged = _draggingAccountId;
                _draggingAccountId = null;
                DragDrop.DoDragDrop(border, data, DragDropEffects.Move);
                ClearDragHighlight();
                _ = dragged;
            }
        }

        private void AccountCard_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("NTEAccountCardId"))
            {
                return;
            }
            e.Effects = DragDropEffects.Move;
            if (sender is Border border && border != _dragHighlightBorder)
            {
                ClearDragHighlight();
                _dragHighlightBorder = border;
                border.BorderBrush = ResourceBrush("AccentBrush");
                border.BorderThickness = new Thickness(1.5);
            }
            e.Handled = true;
        }

        private void AccountCard_DragLeave(object sender, DragEventArgs e)
        {
            if (sender is Border border && border == _dragHighlightBorder)
            {
                ClearDragHighlight();
            }
        }

        private void AccountCard_Drop(object sender, DragEventArgs e)
        {
            ClearDragHighlight();
            if (!e.Data.GetDataPresent("NTEAccountCardId"))
            {
                return;
            }
            string sourceId = e.Data.GetData("NTEAccountCardId") as string;
            string targetId = (sender as Border)?.Tag as string;
            if (string.IsNullOrEmpty(sourceId) || string.IsNullOrEmpty(targetId) ||
                string.Equals(sourceId, targetId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var currentCards = AccountCardsList.ItemsSource as IEnumerable<AccountCardItem>;
            if (currentCards == null)
            {
                return;
            }
            List<string> ids = currentCards.Select(c => c.Id).ToList();
            int fromIdx = ids.FindIndex(id => string.Equals(id, sourceId, StringComparison.OrdinalIgnoreCase));
            int toIdx = ids.FindIndex(id => string.Equals(id, targetId, StringComparison.OrdinalIgnoreCase));
            if (fromIdx < 0 || toIdx < 0)
            {
                return;
            }
            ids.RemoveAt(fromIdx);
            ids.Insert(toIdx, sourceId);

            if (_vault.ReorderChannelAccounts(_selectedChannel, ids))
            {
                RefreshAllVisuals();
                ToastHost.ShowToast("已保存账号排序", _selectedChannel.DisplayName + " 列表顺序已更新。", ToastKind.Success, 2200);
            }
            e.Handled = true;
        }

        private void ClearDragHighlight()
        {
            if (_dragHighlightBorder != null)
            {
                _dragHighlightBorder.BorderBrush = ResourceBrush("BorderBrushSubtle");
                _dragHighlightBorder.BorderThickness = new Thickness(1);
                _dragHighlightBorder = null;
            }
        }

        private static T FindAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T match)
                {
                    return match;
                }
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

#if DEBUG
        internal void ShowPreviewToasts()
        {
            ToastHost.ShowToast("已通过拖拽绑定目录", "国际服 → D:\\Games\\NTE", ToastKind.Info, 0, animate: false);
            ToastHost.ShowToast("账号已切换", "已激活 国际服 账号「国际服主号」（UID 100000001）", ToastKind.Success, 0, animate: false);
        }

        internal void ClearPreviewToasts()
        {
            ToastHost.ClearAll();
        }

        internal void ShowPreviewDropzone()
        {
            FolderDropTitleText.Text = "松开绑定为「国际服」游戏目录";
            FolderDropOverlay.Visibility = Visibility.Visible;
        }

        internal void HidePreviewDropzone()
        {
            FolderDropOverlay.Visibility = Visibility.Collapsed;
        }

        internal void ClosePreviewCommandPalette()
        {
            CommandPaletteHost.Close();
        }

        internal void OpenPreviewCommandPalette()
        {
            var items = new List<CommandPaletteItem>
            {
                new CommandPaletteItem { Group = "切换区服", Title = "切换到 官服", Subtitle = @"D:\Games\NTE_CN", Badge = "当前区服", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Official)) },
                new CommandPaletteItem { Group = "切换区服", Title = "切换到 国际服", Subtitle = @"D:\Games\NTE", Badge = "独立目录", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Global)) },
                new CommandPaletteItem { Group = "已保存账号", Title = "国际服主号", Subtitle = "国际服 · UID 100000001 · Shiraishi Mio", Badge = "国际服", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Global)) },
                new CommandPaletteItem { Group = "已保存账号", Title = "国服主号", Subtitle = "官服 · UID 100000002 · 示例角色", Badge = "官服", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Official)) },
                new CommandPaletteItem { Group = "常用操作", Title = "资源缓存设置", Subtitle = "勾选要保留缓存的区服", Badge = "设置", AccentBrush = ResourceBrush("AccentBrush") },
                new CommandPaletteItem { Group = "常用操作", Title = "打开运行日志", Subtitle = "查看诊断与操作记录", Badge = "日志", AccentBrush = ResourceBrush("AccentBrush") }
            };
            CommandPaletteHost.Open(items);
        }
#endif

#if DEBUG
        /// <summary>仅供 --render-preview 截图验收注入合成数据，不读写任何磁盘账号文件。</summary>
        internal void LoadPreviewSampleData()
        {
            _previewMode = true;
            _selectedChannel = ServerChannel.Global;

            var fakeStore = new AccountStoreData
            {
                ActiveAccountByChannel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "official", "p-cn-1" },
                    { "global", "p-gl-1" }
                },
                Accounts = new List<AccountRecord>
                {
                    new AccountRecord { Id = "p-cn-1", Channel = "official", Alias = "国服主号" },
                    new AccountRecord { Id = "p-cn-2", Channel = "official", Alias = "国服小号" },
                    new AccountRecord { Id = "p-gl-1", Channel = "global", Alias = "国际服主号", DetectedUid = "100000001", RoleName = "Shiraishi Mio", RoleLevel = "60", ContactHint = "demo1@example.com", Note = "亚服日常账号", LastUsedAt = "2026-12-25 14:20:00", SnapshotFileCount = 10, SnapshotBytes = 88064 },
                    new AccountRecord { Id = "p-gl-2", Channel = "global", Alias = "国际服副号", DetectedUid = "100000003", RoleName = "Demo Alt", RoleLevel = "42", ContactHint = "demo2@example.com", Note = "欧服测试号", LastUsedAt = "2026-12-24 20:15:00", SnapshotFileCount = 10, SnapshotBytes = 84992 }
                }
            };

            RefreshChannelNav(fakeStore);

            Color accent = GetChannelColor(ServerChannel.Global);
            Brush accentBrush = FrozenBrush(accent);
            Brush accentSoft = FrozenBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
            Brush accentBorder = FrozenBrush(Color.FromArgb(95, accent.R, accent.G, accent.B));

            HeroChannelDot.Fill = accentBrush;
            HeroChannelTitle.Text = "国际服";
            HeroStatusBadge.Background = accentSoft;
            HeroStatusBadge.BorderBrush = accentBorder;
            HeroStatusBadgeText.Foreground = accentBrush;
            HeroStatusBadgeText.Text = "目录已就绪 · publish_PC";
            HeroSubtitleText.Text = "启动器目录：NTEGlobal · 直接拉起对应渠道启动器";
            LaunchGameButton.Background = accentBrush;
            CaptureAccountButton.Background = accentBrush;
            SwitchServerButtonText.Text = "同步到国际服";
            GamePathTextBox.Text = @"D:\Games\NTE";
            AccountScopeBadge.Background = accentSoft;
            AccountScopeBadgeText.Foreground = accentBrush;
            AccountScopeBadgeText.Text = "仅显示国际服账号";
            AccountCountLabel.Text = "已记录 2 个";
            MismatchBanner.Visibility = Visibility.Collapsed;

            LiveSummaryText.Text = "Shiraishi Mio Lv.60 · UID 100000001";
            LiveDetailText.Text = "10 个文件 (86.0 KB) · 缓存含 2 个账号 · 匹配「国际服主号」";
            SetBadge(LiveMatchBadge, LiveMatchBadgeText, "已匹配记录", "SuccessSoftBrush", "SuccessBorderBrush", "SuccessTextBrush");

            Brush avatarBg = FrozenBrush(Color.FromArgb(30, accent.R, accent.G, accent.B));
            Brush avatarBorder = FrozenBrush(Color.FromArgb(80, accent.R, accent.G, accent.B));
            AccountCardsList.ItemsSource = new[]
            {
                new AccountCardItem
                {
                    Id = "p-gl-1", Alias = "国际服主号", AvatarText = "国",
                    MetaLine = "UID 100000001 · Shiraishi Mio Lv.60 · demo1@example.com",
                    NoteLine = "备注：亚服日常账号  ·  10 个文件 · 86.0 KB  ·  最近使用 2026-12-25 14:20:00",
                    NoteVisibility = Visibility.Visible, ActiveBadgeVisibility = Visibility.Visible,
                    AccentBrush = accentBrush, AvatarBgBrush = avatarBg, AvatarBorderBrush = avatarBorder,
                    CardBackground = ResourceBrush("AccentSoftBrush"),
                    CardBorder = FrozenBrush(Color.FromArgb(120, accent.R, accent.G, accent.B)),
                    SwitchButtonText = "切换", SwitchAndLaunchButtonText = "切换并启动",
                    CanSwitch = true, CanUpdateLive = true
                },
                new AccountCardItem
                {
                    Id = "p-gl-2", Alias = "国际服副号", AvatarText = "副",
                    MetaLine = "UID 100000003 · Demo Alt Lv.42 · demo2@example.com",
                    NoteLine = "备注：欧服测试号  ·  10 个文件 · 83.0 KB  ·  最近使用 2026-12-24 20:15:00",
                    NoteVisibility = Visibility.Visible, ActiveBadgeVisibility = Visibility.Collapsed,
                    AccentBrush = accentBrush, AvatarBgBrush = avatarBg, AvatarBorderBrush = avatarBorder,
                    CardBackground = ResourceBrush("InsetBackgroundBrush"),
                    CardBorder = ResourceBrush("BorderBrushSubtle"),
                    SwitchButtonText = "切换", SwitchAndLaunchButtonText = "切换并启动",
                    CanSwitch = true, CanUpdateLive = true
                }
            };
            EmptyAccountsPanel.Visibility = Visibility.Collapsed;

            CacheChipsList.ItemsSource = new[]
            {
                new CacheChipItem { ChannelName = "官服", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Official)), StatusText = "1.0.7 · 55 MB" },
                new CacheChipItem { ChannelName = "B服", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Bilibili)), StatusText = "1.0.7 · 241 MB" },
                new CacheChipItem { ChannelName = "国际服", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Global)), StatusText = "1.0.8 · 142 MB" },
                new CacheChipItem { ChannelName = "台服", AccentBrush = FrozenBrush(GetChannelColor(ServerChannel.Taiwan)), StatusText = "未建立" }
            };
            StatusInfoText.Text = "预览模式 · 双独立客户端与按服隔离账号界面验收";
            DiscoverySummaryText.Text = "已探测 2 套客户端（官服 / 国际服）";
        }
#endif

        // ---------- 配色与 ViewModel ----------

        private static Color GetChannelColor(ServerChannel channel)
        {
            if (channel == null)
            {
                return Color.FromRgb(0x3B, 0x82, 0xF6);
            }
            switch (channel.Id)
            {
                case ChannelId.Official: return Color.FromRgb(0x10, 0xB9, 0x81);
                case ChannelId.Bilibili: return Color.FromRgb(0xFB, 0x71, 0x85);
                case ChannelId.Global: return Color.FromRgb(0x3B, 0x82, 0xF6);
                case ChannelId.Taiwan: return Color.FromRgb(0xF5, 0x9E, 0x0B);
                default: return Color.FromRgb(0x3B, 0x82, 0xF6);
            }
        }

        private static Brush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private Brush ResourceBrush(string key)
        {
            object res = TryFindResource(key);
            return res as Brush ?? Brushes.Transparent;
        }

        private sealed class ChannelNavItem
        {
            public ServerChannel Channel { get; set; }
            public string DisplayName { get; set; }
            public string DirectoryBadge { get; set; }
            public string AccountCountText { get; set; }
            public Brush AccentBrush { get; set; }
            public Brush IndicatorBrush { get; set; }
            public Visibility IndicatorVisibility { get; set; }
            public Brush RowBackground { get; set; }
            public Brush RowBorder { get; set; }
            public FontWeight TitleWeight { get; set; }
            public Brush TitleForeground { get; set; }
            public Brush CountBgBrush { get; set; }
            public Brush CountFgBrush { get; set; }
        }

        private sealed class AccountCardItem
        {
            public string Id { get; set; }
            public string Alias { get; set; }
            public string AvatarText { get; set; }
            public string MetaLine { get; set; }
            public string NoteLine { get; set; }
            public Visibility NoteVisibility { get; set; }
            public Visibility ActiveBadgeVisibility { get; set; }
            public Brush AccentBrush { get; set; }
            public Brush AvatarBgBrush { get; set; }
            public Brush AvatarBorderBrush { get; set; }
            public Brush CardBackground { get; set; }
            public Brush CardBorder { get; set; }
            public string SwitchButtonText { get; set; }
            public string SwitchAndLaunchButtonText { get; set; }
            public bool CanSwitch { get; set; }
            public bool CanUpdateLive { get; set; }
        }

        private sealed class CacheChipItem
        {
            public string ChannelName { get; set; }
            public Brush AccentBrush { get; set; }
            public string StatusText { get; set; }
        }
    }
}
