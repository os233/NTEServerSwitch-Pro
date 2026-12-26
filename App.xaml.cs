using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NTEServerSwitch.Core;
using NTEServerSwitch.Themes;

namespace NTEServerSwitch
{
    public partial class App : Application
    {
#if DEBUG
        private bool _smokeTest;
        private string _renderPreviewDir;
#endif

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

#if DEBUG
            if (e.Args != null)
            {
                _smokeTest = e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));
                for (int i = 0; i < e.Args.Length - 1; i++)
                {
                    if (string.Equals(e.Args[i], "--render-preview", StringComparison.OrdinalIgnoreCase))
                    {
                        _renderPreviewDir = e.Args[i + 1];
                        break;
                    }
                }
            }
#endif

            LogService log = LogService.Instance;
            log.Initialize();

            AppSettings settings = AppSettings.Load();
            ThemeManager.Apply(settings.Theme);

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            log.Info("异环多服切换与账号管理器启动，版本 " + UpdateChecker.CurrentVersionFullText);

            var window = new MainWindow(settings);
            MainWindow = window;
            window.Show();

#if DEBUG
            if (_smokeTest || !string.IsNullOrEmpty(_renderPreviewDir))
            {
                RunDebugAutomation(window);
            }
#endif
        }

#if DEBUG
        private void RunDebugAutomation(MainWindow main)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(_renderPreviewDir))
                    {
                        RenderPreviews(main, _renderPreviewDir);
                    }

                    if (_smokeTest)
                    {
                        LogService.Instance.Info("自检：主窗口已显示，准备打开日志窗口。");
                        LogWindow logWindow = main.ShowLogWindow();
                        logWindow.UpdateLayout();
                        LogService.Instance.Info("自检：日志窗口排版正常。");
                        logWindow.ForceClose();
                        LogService.Instance.Info("自检通过。");
                    }

                    Shutdown(0);
                }
                catch (Exception ex)
                {
                    LogService.Instance.Exception("自检/渲染失败：", ex);
                    Shutdown(2);
                }
            }), DispatcherPriority.ApplicationIdle);
        }

        private void RenderPreviews(MainWindow main, string outputDir)
        {
            Directory.CreateDirectory(outputDir);
            main.LoadPreviewSampleData();

            // 1) 深色主窗口
            ThemeManager.Apply("Dark");
            main.RefreshThemeVisuals();
            SaveWindowPng(main, Path.Combine(outputDir, "main_dark.png"));

            // 2) 浅色主窗口
            ThemeManager.Apply("Light");
            main.RefreshThemeVisuals();
            SaveWindowPng(main, Path.Combine(outputDir, "main_light.png"));

            // 恢复深色用于弹窗截图
            ThemeManager.Apply("Dark");
            main.RefreshThemeVisuals();

            // 3) 日志窗口
            LogWindow logWin = main.ShowLogWindow();
            logWin.ShowInTaskbar = false;
            LogService.Instance.Info("已从注册表检测到国际服目录：D:\\Games\\NTE");
            LogService.Instance.Success("已自动探测到国服目录：D:\\Games\\NTE_CN");
            LogService.Instance.Warn("资源缓存待检查（预览示例日志）");
            LogService.Instance.Error("示例错误行用于验证深色主题对比度");
            SaveWindowPng(logWin, Path.Combine(outputDir, "log_dark.png"));
            logWin.ForceClose();

            // 4) 关于窗口
            var about = new AboutWindow { Owner = main, ShowInTaskbar = false };
            about.Show();
            SaveWindowPng(about, Path.Combine(outputDir, "about_dark.png"));
            about.Close();

            // 5) 账号编辑弹窗
            var previewLive = new LiveLoginInfo
            {
                HasValidDirectory = true,
                HasAuthState = true,
                DetectedUid = "100000001",
                RoleName = "示例角色",
                RoleLevel = "60",
                ContactHint = "example@demo",
                AuthFileCount = 12,
                AuthFileBytes = 94208
            };
            var edit = new AccountEditDialog(
                ServerChannel.Global,
                previewLive,
                isEditMode: false,
                initialAlias: "国际服主号",
                initialNote: "日服/亚服日常账号",
                duplicateAccountAlias: "国际服旧记录")
            {
                Owner = main,
                ShowInTaskbar = false
            };
            edit.Show();
            SaveWindowPng(edit, Path.Combine(outputDir, "account_edit_dark.png"));
            edit.Close();

            // 6) 深色主题弹窗预览（Question YesNo）
            var msgDark = new ModernMessageBox(
                "切换前需要关闭《异环》启动器和游戏。\n\n是否现在关闭并继续？",
                "需要关闭游戏",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question)
            {
                Owner = main,
                ShowInTaskbar = false
            };
            msgDark.Show();
            SaveWindowPng(msgDark, Path.Combine(outputDir, "msgbox_dark.png"));
            msgDark.Close();

            // 7) 浅色主题弹窗预览（Warning YesNo）
            ThemeManager.Apply("Light");
            var msgLight = new ModernMessageBox(
                "本地游戏版本 1.6.9 与线上版本 1.6.4 不一致。\n\n切服后将自动尝试对齐 PatcherSDK 版本号。\n\n是否继续？",
                "版本不一致",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning)
            {
                Owner = main,
                ShowInTaskbar = false
            };
            msgLight.Show();
            SaveWindowPng(msgLight, Path.Combine(outputDir, "msgbox_light.png"));
            msgLight.Close();
            ThemeManager.Apply("Dark");

            // 8) 深色主题资源缓存设置窗口预览
            var settingsWin = new SettingsWindow(AppConfig.Load(Path.Combine(outputDir, "_tmp_appcfg.json"), Path.Combine(outputDir, "_none_state.json")), firstRun: false)
            {
                Owner = main,
                ShowInTaskbar = false
            };
            settingsWin.Show();
            SaveWindowPng(settingsWin, Path.Combine(outputDir, "settings_dark.png"));
            settingsWin.Close();

            // 9) Sonner 风格堆叠 Toast 预览
            main.ShowPreviewToasts();
            SaveWindowPng(main, Path.Combine(outputDir, "main_toast_dark.png"));
            main.ClearPreviewToasts();

            // 10) Dropzone 拖拽目录浮层预览
            main.ShowPreviewDropzone();
            SaveWindowPng(main, Path.Combine(outputDir, "dropzone_dark.png"));
            main.HidePreviewDropzone();

            // 11) cmdk 命令面板预览（深色 / 浅色）
            main.OpenPreviewCommandPalette();
            SaveWindowPng(main, Path.Combine(outputDir, "cmdk_dark.png"));
            ThemeManager.Apply("Light");
            main.RefreshThemeVisuals();
            SaveWindowPng(main, Path.Combine(outputDir, "cmdk_light.png"));
            main.ClosePreviewCommandPalette();
            ThemeManager.Apply("Dark");
            main.RefreshThemeVisuals();

            LogService.Instance.Info("预览截图已导出到：" + outputDir);
        }

        private static void SaveWindowPng(Window window, string filePath)
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));

            var element = window.Content as FrameworkElement;
            if (element == null)
            {
                return;
            }

            double width = element.ActualWidth > 0 ? element.ActualWidth : window.Width;
            double height = element.ActualHeight > 0 ? element.ActualHeight : window.Height;
            var size = new Size(width, height);
            element.Measure(size);
            element.Arrange(new Rect(size));
            element.UpdateLayout();

            int pxWidth = Math.Max(1, (int)Math.Ceiling(width));
            int pxHeight = Math.Max(1, (int)Math.Ceiling(height));

            var target = new RenderTargetBitmap(pxWidth, pxHeight, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                if (window.Background != null)
                {
                    dc.DrawRectangle(window.Background, null, new Rect(0, 0, pxWidth, pxHeight));
                }
                dc.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, pxWidth, pxHeight));
            }
            target.Render(visual);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using (var stream = File.Create(filePath))
            {
                encoder.Save(stream);
            }
        }
#endif

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            LogService.Instance.Exception("界面线程未处理异常：", e.Exception);
#if DEBUG
            if (_smokeTest || !string.IsNullOrEmpty(_renderPreviewDir))
            {
                Shutdown(3);
                e.Handled = true;
                return;
            }
#endif
            try
            {
                ModernMessageBox.Show(MainWindow,
                                      "程序遇到未处理的错误：\n" + e.Exception.Message +
                                      "\n\n详细信息已写入日志，可在日志窗口导出。",
                                      "出错了", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch
            {
                MessageBox.Show("程序遇到未处理的错误：\n" + e.Exception.Message +
                                "\n\n详细信息已写入日志，可在日志窗口导出。",
                                "出错了", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            e.Handled = true;
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var exception = e.ExceptionObject as Exception;
            LogService.Instance.Exception("后台线程未处理异常：", exception);
        }

        private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            LogService.Instance.Exception("未观察的任务异常：", e.Exception);
            e.SetObserved();
        }
    }
}
