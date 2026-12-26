using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NTEServerSwitch.Core;

namespace NTEServerSwitch.Controls
{
    public sealed class CommandPaletteItem
    {
        public string Group { get; set; } = "操作";

        public string Title { get; set; } = string.Empty;

        public string Subtitle { get; set; } = string.Empty;

        public string Badge { get; set; } = string.Empty;

        public string Keywords { get; set; } = string.Empty;

        public Brush AccentBrush { get; set; }

        public Action ExecuteAction { get; set; }
    }

    /// <summary>
    /// cmdk 风格全键盘快速命令面板（纯原生 WPF）。
    /// </summary>
    public partial class CommandPaletteOverlay : UserControl
    {
        private List<CommandPaletteItem> _allItems = new List<CommandPaletteItem>();
        private List<CommandPaletteItem> _filteredItems = new List<CommandPaletteItem>();
        private List<Border> _rowBorders = new List<Border>();
        private int _selectedIndex;

        public CommandPaletteOverlay()
        {
            InitializeComponent();
        }

        public bool IsOpen
        {
            get { return Visibility == Visibility.Visible; }
        }

        public void Open(IList<CommandPaletteItem> items, string initialQuery = "")
        {
            _allItems = items != null ? items.ToList() : new List<CommandPaletteItem>();
            Visibility = Visibility.Visible;
            SearchBox.Text = initialQuery ?? string.Empty;
            PlaceholderText.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            ApplyFilter();

            Dispatcher.BeginInvoke(new Action(() =>
            {
                SearchBox.Focus();
                Keyboard.Focus(SearchBox);
                SearchBox.CaretIndex = SearchBox.Text.Length;
            }));
        }

        public void Close()
        {
            Visibility = Visibility.Collapsed;
            _filteredItems.Clear();
            _rowBorders.Clear();
            ResultsList.Items.Clear();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            PlaceholderText.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            ApplyFilter();
        }

        private void Overlay_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Down)
            {
                if (_filteredItems.Count > 0)
                {
                    SetSelectedIndex((_selectedIndex + 1) % _filteredItems.Count);
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Up)
            {
                if (_filteredItems.Count > 0)
                {
                    SetSelectedIndex((_selectedIndex - 1 + _filteredItems.Count) % _filteredItems.Count);
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                ExecuteSelected();
                e.Handled = true;
            }
        }

        private void Backdrop_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Close();
        }

        private void Panel_MouseDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
        }

        private void EscBadge_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Close();
            e.Handled = true;
        }

        private void ApplyFilter()
        {
            string query = SearchBox.Text ?? string.Empty;
            var scored = new List<Tuple<CommandPaletteItem, int, int>>();
            for (int i = 0; i < _allItems.Count; i++)
            {
                CommandPaletteItem item = _allItems[i];
                int score = CommandPaletteMatcher.ScoreMatch(query, item.Title, item.Subtitle, item.Keywords, item.Group, item.Badge);
                if (score >= 0)
                {
                    scored.Add(Tuple.Create(item, score, i));
                }
            }

            _filteredItems = string.IsNullOrWhiteSpace(query)
                ? scored.Select(t => t.Item1).ToList()
                : scored.OrderByDescending(t => t.Item2).ThenBy(t => t.Item3).Select(t => t.Item1).ToList();

            ResultsList.Items.Clear();
            _rowBorders.Clear();

            string lastGroup = null;
            for (int i = 0; i < _filteredItems.Count; i++)
            {
                CommandPaletteItem item = _filteredItems[i];
                if (string.IsNullOrWhiteSpace(query) && !string.Equals(lastGroup, item.Group, StringComparison.Ordinal))
                {
                    lastGroup = item.Group;
                    var header = new TextBlock
                    {
                        Text = lastGroup,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(12, ResultsList.Items.Count == 0 ? 4 : 10, 12, 4)
                    };
                    header.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                    ResultsList.Items.Add(header);
                }

                int rowIndex = i;
                Border row = BuildRow(item, rowIndex);
                _rowBorders.Add(row);
                ResultsList.Items.Add(row);
            }

            EmptyState.Visibility = _filteredItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultCountText.Text = _filteredItems.Count + " 项匹配";
            _selectedIndex = 0;
            UpdateRowHighlights();
        }

        private Border BuildRow(CommandPaletteItem item, int rowIndex)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(2, 1, 2, 1),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            if (item.AccentBrush != null)
            {
                dot.Fill = item.AccentBrush;
            }
            else
            {
                dot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            }
            Grid.SetColumn(dot, 0);
            grid.Children.Add(dot);

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var title = new TextBlock
            {
                Text = item.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            stack.Children.Add(title);

            if (!string.IsNullOrWhiteSpace(item.Subtitle))
            {
                var sub = new TextBlock
                {
                    Text = item.Subtitle,
                    FontSize = 11,
                    Margin = new Thickness(0, 1.5, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                stack.Children.Add(sub);
            }
            Grid.SetColumn(stack, 1);
            grid.Children.Add(stack);

            if (!string.IsNullOrWhiteSpace(item.Badge))
            {
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(7, 2, 7, 2),
                    VerticalAlignment = VerticalAlignment.Center
                };
                badge.SetResourceReference(Border.BackgroundProperty, "InsetBackgroundBrush");
                badge.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSubtle");
                var badgeText = new TextBlock
                {
                    Text = item.Badge,
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium
                };
                badgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                badge.Child = badgeText;
                Grid.SetColumn(badge, 2);
                grid.Children.Add(badge);
            }

            row.Child = grid;
            row.MouseEnter += delegate { SetSelectedIndex(rowIndex); };
            row.MouseLeftButtonUp += delegate
            {
                _selectedIndex = rowIndex;
                ExecuteSelected();
            };

            return row;
        }

        private void SetSelectedIndex(int index)
        {
            if (index < 0 || index >= _rowBorders.Count)
            {
                return;
            }
            _selectedIndex = index;
            UpdateRowHighlights();
            _rowBorders[index].BringIntoView();
        }

        private void UpdateRowHighlights()
        {
            for (int i = 0; i < _rowBorders.Count; i++)
            {
                Border row = _rowBorders[i];
                if (i == _selectedIndex)
                {
                    row.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
                    row.SetResourceReference(Border.BorderBrushProperty, "AccentBorderBrush");
                }
                else
                {
                    row.Background = Brushes.Transparent;
                    row.BorderBrush = Brushes.Transparent;
                }
            }
        }

        private void ExecuteSelected()
        {
            if (_selectedIndex < 0 || _selectedIndex >= _filteredItems.Count)
            {
                return;
            }
            Action action = _filteredItems[_selectedIndex].ExecuteAction;
            Close();
            action?.Invoke();
        }
    }
}
