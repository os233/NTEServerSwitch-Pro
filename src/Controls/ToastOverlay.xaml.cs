using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace NTEServerSwitch.Controls
{
    public enum ToastKind
    {
        Info,
        Success,
        Warning,
        Error
    }

    /// <summary>
    /// Sonner 风格右下角堆叠 Toast 通知控件（纯原生 WPF）：
    /// 最多同时保留 3 条，支持入场淡入上滑、悬停暂停倒计时与手动关闭。
    /// </summary>
    public partial class ToastOverlay : UserControl
    {
        private const int MaxVisibleToasts = 3;

        public ToastOverlay()
        {
            InitializeComponent();
        }

        public void ShowToast(string title, string detail = null, ToastKind kind = ToastKind.Info, int durationMs = 3600, bool animate = true)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => ShowToast(title, detail, kind, durationMs, animate)));
                return;
            }

            while (ToastStack.Children.Count >= MaxVisibleToasts)
            {
                ToastStack.Children.RemoveAt(0);
            }

            Border card = BuildToastCard(title, detail, kind, durationMs);
            ToastStack.Children.Add(card);

            var slide = card.RenderTransform as TranslateTransform;
            if (!animate)
            {
                card.Opacity = 1;
                if (slide != null)
                {
                    slide.Y = 0;
                }
                return;
            }

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            if (slide != null)
            {
                slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
            }
        }

        public void ClearAll()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(ClearAll));
                return;
            }
            ToastStack.Children.Clear();
        }

        private Border BuildToastCard(string title, string detail, ToastKind kind, int durationMs)
        {
            string iconKey = "IconInfo";
            string bgKey = "AccentSoftBrush";
            string borderKey = "AccentBorderBrush";
            string fgKey = "AccentBrush";

            switch (kind)
            {
                case ToastKind.Success:
                    iconKey = "IconCheckCircle";
                    bgKey = "SuccessSoftBrush";
                    borderKey = "SuccessBorderBrush";
                    fgKey = "SuccessTextBrush";
                    break;
                case ToastKind.Warning:
                    iconKey = "IconWarning";
                    bgKey = "WarningSoftBrush";
                    borderKey = "WarningBorderBrush";
                    fgKey = "WarningTextBrush";
                    break;
                case ToastKind.Error:
                    iconKey = "IconError";
                    bgKey = "DangerSoftBrush";
                    borderKey = "DangerBorderBrush";
                    fgKey = "DangerTextBrush";
                    break;
            }

            var card = new Border
            {
                CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 10, 10),
                Margin = new Thickness(0, 8, 0, 0),
                Opacity = 0,
                RenderTransform = new TranslateTransform(0, 14),
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    Opacity = 0.22,
                    BlurRadius = 16,
                    ShadowDepth = 4,
                    Direction = 270
                }
            };
            card.SetResourceReference(Border.BackgroundProperty, "ToastBackgroundBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderBrushStrong");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 1, 10, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            badge.SetResourceReference(Border.BackgroundProperty, bgKey);
            badge.SetResourceReference(Border.BorderBrushProperty, borderKey);

            var icon = new Path
            {
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(Path.DataProperty, iconKey);
            icon.SetResourceReference(Shape.FillProperty, fgKey);
            badge.Child = icon;
            Grid.SetColumn(badge, 0);
            grid.Children.Add(badge);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var titleBlock = new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            textStack.Children.Add(titleBlock);

            if (!string.IsNullOrWhiteSpace(detail))
            {
                var detailBlock = new TextBlock
                {
                    Text = detail,
                    FontSize = 11.2,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 16
                };
                detailBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                textStack.Children.Add(detailBlock);
            }
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(textStack);

            var closeBtn = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
                ToolTip = "关闭提示"
            };
            closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
            var closeIcon = new Path
            {
                Width = 10,
                Height = 10,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            closeIcon.SetResourceReference(Path.DataProperty, "IconClose");
            closeIcon.SetResourceReference(Shape.FillProperty, "TextMutedBrush");
            closeBtn.Content = closeIcon;
            Grid.SetColumn(closeBtn, 2);
            grid.Children.Add(closeBtn);

            card.Child = grid;

            bool dismissed = false;
            DispatcherTimer timer = null;

            void Dismiss()
            {
                if (dismissed)
                {
                    return;
                }
                dismissed = true;
                timer?.Stop();

                var fadeOut = new DoubleAnimation(card.Opacity, 0, TimeSpan.FromMilliseconds(180));
                fadeOut.Completed += delegate { ToastStack.Children.Remove(card); };
                card.BeginAnimation(OpacityProperty, fadeOut);
                if (card.RenderTransform is TranslateTransform t)
                {
                    t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(180)));
                }
            }

            closeBtn.Click += delegate { Dismiss(); };

            if (durationMs > 0)
            {
                timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };
                timer.Tick += delegate { Dismiss(); };
                card.MouseEnter += delegate { timer.Stop(); };
                card.MouseLeave += delegate
                {
                    if (!dismissed)
                    {
                        timer.Stop();
                        timer.Interval = TimeSpan.FromMilliseconds(Math.Min(1800, durationMs));
                        timer.Start();
                    }
                };
                timer.Start();
            }

            return card;
        }
    }
}
