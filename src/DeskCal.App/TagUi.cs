using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using DeskCal.Core;
using DeskCal.Data;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using ComboBox = System.Windows.Controls.ComboBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ListBox = System.Windows.Controls.ListBox;
using Orientation = System.Windows.Controls.Orientation;
using RichTextBox = System.Windows.Controls.RichTextBox;
using TextBox = System.Windows.Controls.TextBox;

namespace DeskCal.App;

/// <summary>Shared UI helpers for topic tags (#tag): chips, picker popup, edit/merge dialogs, and inline # autocomplete.</summary>
internal static class TagUi
{
    public static Color ParseColor(string? hex) => UiColors.Parse(hex, Color.FromRgb(0x4C, 0x8D, 0xFF));

    public static SolidColorBrush SoftBrush(Color c, byte alpha = 0x22) =>
        UiColors.Frozen(Color.FromArgb(alpha, c.R, c.G, c.B));

    public static SolidColorBrush BorderBrush(Color c, byte alpha = 0x66) =>
        UiColors.Frozen(Color.FromArgb(alpha, c.R, c.G, c.B));

    /// <summary>Render a compact topic pill (#name) with optional icon, primary star, and remove button.</summary>
    public static Border Chip(Tag tag, double fontSize = 11.5, Action? onRemove = null, bool darkSurface = false)
    {
        var c = ParseColor(tag.Color);
        var fg = darkSurface ? Brushes.White : UiColors.Frozen(Color.FromRgb((byte)(c.R * 0.65), (byte)(c.G * 0.65), (byte)(c.B * 0.65)));
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(tag.Icon))
            row.Children.Add(new TextBlock { Text = tag.Icon, FontSize = fontSize, Margin = new Thickness(0, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center });
        else
            row.Children.Add(new Border
            {
                Width = 7, Height = 7, CornerRadius = new CornerRadius(3.5), Background = UiColors.Frozen(c),
                Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            });
        row.Children.Add(new TextBlock
        {
            Text = "#" + tag.Name, FontFamily = ModernUi.AppFont, FontSize = fontSize, FontWeight = FontWeights.SemiBold,
            Foreground = fg, VerticalAlignment = VerticalAlignment.Center,
        });
        if (onRemove is not null)
        {
            var x = new TextBlock
            {
                Text = "✕", FontSize = fontSize - 1.5, Foreground = fg, Opacity = 0.75,
                Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = "주제 제거",
            };
            x.MouseLeftButtonUp += (_, e) => { e.Handled = true; onRemove(); };
            row.Children.Add(x);
        }
        return new Border
        {
            Background = SoftBrush(c, darkSurface ? (byte)0x55 : (byte)0x20),
            BorderBrush = BorderBrush(c, darkSurface ? (byte)0xAA : (byte)0x55),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 2, onRemove is not null ? 6 : 7, 2),
            Margin = new Thickness(0, 0, 4, 3),
            Child = row,
        };
    }

    /// <summary>
    /// Resolve inline parsed #tag names against <paramref name="repo"/> according to <paramref name="policy"/>.
    /// Returns the resolved tag IDs and any unknown names that were skipped (kept untouched if Ignore).
    /// </summary>
    public static (List<string> TagIds, List<string> SkippedNames) ResolveInlineTags(
        Window? owner, TagRepository repo, UnknownTagPolicy policy, IReadOnlyList<string> parsedNames)
    {
        var ids = new List<string>();
        var unknown = new List<string>();
        foreach (var name in parsedNames)
        {
            if (repo.FindByName(name) is { } existing)
            {
                if (!ids.Contains(existing.Id, StringComparer.Ordinal)) ids.Add(existing.Id);
            }
            else if (!unknown.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                unknown.Add(name);
            }
        }
        if (unknown.Count == 0) return (ids, []);

        if (policy == UnknownTagPolicy.Ignore) return (ids, unknown);

        bool create = policy == UnknownTagPolicy.AutoCreate;
        if (!create && policy == UnknownTagPolicy.Ask)
        {
            string list = string.Join(", ", unknown.Select(n => "#" + n));
            var res = owner is not null
                ? System.Windows.MessageBox.Show(owner, $"등록되지 않은 주제가 있습니다: {list}\n새 주제로 만들어 적용할까요?",
                    "새 주제 만들기", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes)
                : System.Windows.MessageBox.Show($"등록되지 않은 주제가 있습니다: {list}\n새 주제로 만들어 적용할까요?",
                    "새 주제 만들기", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            create = res == MessageBoxResult.Yes;
        }
        if (!create) return (ids, unknown);

        foreach (var name in unknown)
        {
            try
            {
                var created = repo.GetOrCreate(name);
                if (!ids.Contains(created.Id, StringComparer.Ordinal)) ids.Add(created.Id);
            }
            catch (ArgumentException) { }
        }
        return (ids, []);
    }
}

/// <summary>Floating popup for multi-selecting topic tags and creating new ones on the fly.</summary>
internal static class TagPickerPopup
{
    public static void Show(
        FrameworkElement anchor,
        TagRepository repo,
        IReadOnlyList<string> selectedIds,
        Action<IReadOnlyList<string>> onChanged,
        Action? onClosed = null)
    {
        var chosen = selectedIds.Distinct(StringComparer.Ordinal).ToList();
        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            VerticalOffset = 4,
        };

        var search = new TextBox
        {
            FontFamily = ModernUi.AppFont, FontSize = 12.5, Padding = new Thickness(7, 5, 7, 5),
            BorderBrush = ModernUi.InputBorderBrush, BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 8),
        };
        var listPanel = new StackPanel();
        var quickName = new TextBox
        {
            FontFamily = ModernUi.AppFont, FontSize = 12, Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = ModernUi.InputBorderBrush, BorderThickness = new Thickness(1),
            ToolTip = "새 주제 이름",
        };
        var errText = new TextBlock { Foreground = ModernUi.DangerBrush, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };

        void Rebuild()
        {
            listPanel.Children.Clear();
            string q = search.Text.Trim();
            var all = repo.List(includeArchived: false)
                .Where(t => q.Length == 0 || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (all.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = q.Length == 0 ? "등록된 주제가 없습니다. 아래에서 바로 추가해 보세요." : $"'{q}'와 일치하는 주제가 없습니다.",
                    Foreground = ModernUi.MutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 6, 4, 6),
                });
                return;
            }

            foreach (var tag in all)
            {
                int idx = chosen.IndexOf(tag.Id);
                bool isSel = idx >= 0;
                bool isPrimary = idx == 0;
                var c = TagUi.ParseColor(tag.Color);

                var rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var check = new TextBlock
                {
                    Text = isSel ? "✓" : "", Width = 18, FontWeight = FontWeights.Bold,
                    Foreground = ModernUi.AccentBrush, VerticalAlignment = VerticalAlignment.Center,
                };
                var labelRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                if (!string.IsNullOrEmpty(tag.Icon))
                    labelRow.Children.Add(new TextBlock { Text = tag.Icon, FontSize = 13, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
                else
                    labelRow.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(4.5), Background = UiColors.Frozen(c), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                labelRow.Children.Add(new TextBlock
                {
                    Text = "#" + tag.Name, FontFamily = ModernUi.AppFont, FontSize = 12.5,
                    FontWeight = isSel ? FontWeights.SemiBold : FontWeights.Normal, Foreground = ModernUi.InkBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                Grid.SetColumn(labelRow, 1);

                rowGrid.Children.Add(check);
                rowGrid.Children.Add(labelRow);

                if (isPrimary)
                {
                    var badge = new TextBlock
                    {
                        Text = "주 주제", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.AccentBrush,
                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0),
                    };
                    Grid.SetColumn(badge, 2);
                    rowGrid.Children.Add(badge);
                }
                else if (isSel)
                {
                    var promote = new TextBlock
                    {
                        Text = "주 주제로", FontSize = 10.5, Foreground = ModernUi.MutedBrush, Cursor = System.Windows.Input.Cursors.Hand,
                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), ToolTip = "첫 번째 주 주제로 올리기",
                    };
                    promote.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        chosen.Remove(tag.Id);
                        chosen.Insert(0, tag.Id);
                        onChanged([.. chosen]);
                        Rebuild();
                    };
                    Grid.SetColumn(promote, 2);
                    rowGrid.Children.Add(promote);
                }

                var item = new Border
                {
                    Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 1, 0, 1),
                    Background = isSel ? ModernUi.AccentSoftBrush : Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Child = rowGrid,
                };
                item.MouseEnter += (_, _) => { if (!isSel) item.Background = ModernUi.HoverBrush; };
                item.MouseLeave += (_, _) => { if (!isSel) item.Background = Brushes.Transparent; };
                item.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (chosen.Contains(tag.Id)) chosen.Remove(tag.Id); else chosen.Add(tag.Id);
                    onChanged([.. chosen]);
                    Rebuild();
                };
                listPanel.Children.Add(item);
            }
        }

        void QuickCreate()
        {
            string raw = quickName.Text.Trim();
            if (raw.Length == 0 && search.Text.Trim().Length > 0) raw = search.Text.Trim();
            string? norm = TagSyntax.NormalizeName(raw);
            if (norm is null)
            {
                errText.Text = "주제 이름은 1~32자여야 합니다 (공백·쉼표·세미콜론·숫자로 시작 제외).";
                errText.Visibility = Visibility.Visible;
                return;
            }
            errText.Visibility = Visibility.Collapsed;
            var tag = repo.GetOrCreate(norm);
            if (!chosen.Contains(tag.Id)) chosen.Add(tag.Id);
            quickName.Text = "";
            search.Text = "";
            onChanged([.. chosen]);
            Rebuild();
        }

        search.TextChanged += (_, _) => Rebuild();
        quickName.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; QuickCreate(); } };

        var addRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        addRow.Children.Add(quickName);
        var addBtn = ModernUi.ChipBtn("+ 추가", (_, _) => QuickCreate());
        addBtn.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(addBtn, 1);
        addRow.Children.Add(addBtn);

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var clearBtn = new TextBlock
        {
            Text = "선택 해제", FontSize = 11.5, Foreground = ModernUi.MutedBrush, Cursor = System.Windows.Input.Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
        };
        clearBtn.MouseLeftButtonUp += (_, _) => { chosen.Clear(); onChanged([]); Rebuild(); };
        DockPanel.SetDock(clearBtn, Dock.Right);
        header.Children.Add(clearBtn);
        header.Children.Add(new TextBlock
        {
            Text = "주제 선택 (첫 선택 = 주 주제)", FontFamily = ModernUi.AppFont, FontSize = 12,
            FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush,
        });

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(search);
        body.Children.Add(new ScrollViewer { MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listPanel });
        body.Children.Add(new Border { Height = 1, Background = ModernUi.LineBrush, Margin = new Thickness(0, 8, 0, 0) });
        body.Children.Add(addRow);
        body.Children.Add(errText);

        popup.Child = new Border
        {
            Width = 264, Background = Brushes.White, BorderBrush = ModernUi.LineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, Opacity = 0.16, BlurRadius = 14, ShadowDepth = 3 },
            Child = body,
        };
        popup.Closed += (_, _) => onClosed?.Invoke();
        Rebuild();
        popup.IsOpen = true;
        search.Focus();
    }
}

/// <summary>Modal dialog to create or edit a single topic tag's name, colour, icon, goal, journal and rules.</summary>
internal static class TagEditDialog
{
    private static readonly string[] QuickIcons =
    [
        "", "💻", "🖥️", "⌨️", "🛠️", "⚙️", "🐛", "🚀", "🤖", "🧠", "✨", "🪄",
        "💼", "📊", "📋", "📁", "🤝", "🌿", "🏃", "🏠", "📚", "📖", "📝", "🎯", "🎸", "✈️", "💡", "💰", "❤️",
    ];

    public static Tag? Show(Window? owner, TagRepository repo, Tag? existing = null)
    {
        var win = new Window();
        ModernUi.ConfigureWindow(win, existing is null ? "새 주제 추가" : $"주제 편집 — #{existing.Name}", 460, 560);
        if (owner is not null) { win.Owner = owner; win.WindowStartupLocation = WindowStartupLocation.CenterOwner; }

        var nameBox = new TextBox { Text = existing?.Name ?? "", Padding = new Thickness(8, 6, 8, 6), FontSize = 13.5 };
        string selectedColor = existing?.Color ?? TagPresets.ColorForIndex(repo.List().Count);
        var colorBox = new TextBox { Text = selectedColor, Width = 92, Padding = new Thickness(6, 5, 6, 5), FontSize = 12.5 };
        var iconBox = new TextBox { Text = existing?.Icon ?? "", Width = 64, Padding = new Thickness(6, 5, 6, 5), FontSize = 14, TextAlignment = TextAlignment.Center };
        var privateBox = new CheckBox { Content = "비공개 주제 (콘텐츠 잠금 시 이 주제를 가림)", IsChecked = existing?.IsPrivate ?? false, Margin = new Thickness(0, 4, 0, 0) };

        // Goal controls
        var goalKindBox = new ComboBox { Width = 130 };
        goalKindBox.Items.Add("목표 없음"); goalKindBox.Items.Add("횟수 목표"); goalKindBox.Items.Add("시간 목표 (분)");
        goalKindBox.SelectedIndex = existing?.Goal is { IsActive: true } g ? (int)g.Kind : 0;
        var goalTargetBox = new TextBox { Text = existing?.Goal is { IsActive: true } g2 ? g2.Target.ToString() : "3", Width = 64, Padding = new Thickness(6, 4, 6, 4) };
        var goalPeriodBox = new ComboBox { Width = 84 };
        goalPeriodBox.Items.Add("매주"); goalPeriodBox.Items.Add("매월");
        goalPeriodBox.SelectedIndex = existing?.Goal?.Per == TagGoalPeriod.Month ? 1 : 0;

        // Journal controls (used by M4)
        var jDefaultBox = new CheckBox { Content = "이 주제는 기본적으로 일지(기록)로 작성", IsChecked = existing?.Journal?.DefaultJournal ?? false, Margin = new Thickness(0, 2, 0, 4) };
        var jPromptComplete = new CheckBox { Content = "이 주제의 일정·할 일을 완료할 때 한 줄 일지 묻기", IsChecked = existing?.Journal?.PromptOnComplete ?? false, Margin = new Thickness(0, 2, 0, 4) };
        var jRatingBox = new CheckBox { Content = "일지에 평점(1~5) 함께 기록", IsChecked = existing?.Journal?.UseRating ?? false, Margin = new Thickness(0, 2, 0, 4) };
        var jUnitBox = new TextBox { Text = existing?.Journal?.Unit ?? "", Width = 90, Padding = new Thickness(6, 4, 6, 4), ToolTip = "예: 쪽, km, 분" };
        var rulesBox = new TextBox { Text = existing?.Rules is { Keywords.Count: > 0 } r ? string.Join(", ", r.Keywords) : "", Padding = new Thickness(8, 5, 8, 5), ToolTip = "쉼표로 구분 (예: 회의, 미팅, 스크럼)" };
        var err = new TextBlock { Foreground = ModernUi.DangerBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

        var swatches = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var swatchBorders = new List<(Border B, string Hex)>();
        void RefreshSwatches()
        {
            foreach (var (b, hex) in swatchBorders)
            {
                bool on = string.Equals(hex, selectedColor, StringComparison.OrdinalIgnoreCase);
                b.BorderBrush = on ? ModernUi.InkBrush : Brushes.Transparent;
                b.BorderThickness = new Thickness(on ? 2 : 1);
            }
        }
        foreach (var hex in TagPresets.Palette)
        {
            var sw = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 6, 4),
                Background = UiColors.Frozen(TagUi.ParseColor(hex)), Cursor = System.Windows.Input.Cursors.Hand,
            };
            sw.MouseLeftButtonUp += (_, _) => { selectedColor = hex; colorBox.Text = hex; RefreshSwatches(); };
            swatchBorders.Add((sw, hex));
            swatches.Children.Add(sw);
        }
        colorBox.TextChanged += (_, _) => { if (TagRepository.CleanHex(colorBox.Text) is { } h) { selectedColor = h; RefreshSwatches(); } };
        RefreshSwatches();

        var iconPicks = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var ic in QuickIcons)
        {
            var btn = ModernUi.ChipBtn(ic.Length == 0 ? "없음" : ic, (_, _) => iconBox.Text = ic);
            btn.Margin = new Thickness(0, 0, 4, 4);
            iconPicks.Children.Add(btn);
        }

        var form = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        form.Children.Add(ModernUi.Card(new StackPanel
        {
            Children =
            {
                ModernUi.FieldLabel("주제 이름 (# 제외, 1~32자)"),
                nameBox,
                ModernUi.FieldLabel("색상", new Thickness(0, 10, 0, 4)),
                new StackPanel { Orientation = Orientation.Horizontal, Children = { colorBox } },
                swatches,
                ModernUi.FieldLabel("아이콘 (이모지 1개, 선택)", new Thickness(0, 10, 0, 4)),
                iconBox,
                iconPicks,
                privateBox,
            },
        }));

        var goalRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        goalRow.Children.Add(goalKindBox);
        goalTargetBox.Margin = new Thickness(6, 0, 6, 0);
        goalRow.Children.Add(goalTargetBox);
        goalRow.Children.Add(goalPeriodBox);

        var unitRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        unitRow.Children.Add(new TextBlock { Text = "수치 단위 (선택):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Foreground = ModernUi.MutedBrush });
        unitRow.Children.Add(jUnitBox);

        form.Children.Add(ModernUi.Card(new StackPanel
        {
            Children =
            {
                ModernUi.FieldLabel("목표 (대시보드 달성률)"),
                goalRow,
                ModernUi.FieldLabel("주제 일지 설정", new Thickness(0, 12, 0, 4)),
                jDefaultBox, jPromptComplete, jRatingBox, unitRow,
                ModernUi.FieldLabel("자동 분류 키워드 (쉼표 구분, 선택)", new Thickness(0, 12, 0, 4)),
                rulesBox,
            },
        }));
        form.Children.Add(err);

        Tag? result = null;
        void Save()
        {
            string? norm = TagSyntax.NormalizeName(nameBox.Text);
            if (norm is null) { err.Text = "주제 이름은 1~32자여야 합니다 (공백·쉼표·세미콜론·숫자로 시작·'//' 제외)."; return; }
            string color = TagRepository.CleanHex(colorBox.Text) ?? selectedColor;
            string? icon = string.IsNullOrWhiteSpace(iconBox.Text) ? null : iconBox.Text.Trim();
            TagGoal? goal = null;
            if (goalKindBox.SelectedIndex > 0 && int.TryParse(goalTargetBox.Text.Trim(), out int target) && target > 0)
                goal = new TagGoal((TagGoalKind)goalKindBox.SelectedIndex, target, goalPeriodBox.SelectedIndex == 1 ? TagGoalPeriod.Month : TagGoalPeriod.Week);
            var jUnit = string.IsNullOrWhiteSpace(jUnitBox.Text) ? null : jUnitBox.Text.Trim();
            TagJournalConfig? journal = (jDefaultBox.IsChecked == true || jPromptComplete.IsChecked == true || jRatingBox.IsChecked == true || jUnit is not null)
                ? new TagJournalConfig(jPromptComplete.IsChecked == true, null, jUnit, jRatingBox.IsChecked == true, jDefaultBox.IsChecked == true)
                : null;
            var kws = rulesBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            TagRules? rules = kws.Count > 0 ? new TagRules(kws) : null;

            try
            {
                if (existing is null)
                    result = repo.Create(norm, color, icon, privateBox.IsChecked == true, goal, journal, rules);
                else
                {
                    var updated = existing with { Name = norm, Color = color, Icon = icon, IsPrivate = privateBox.IsChecked == true, Goal = goal, Journal = journal, Rules = rules };
                    repo.Update(updated);
                    result = repo.Get(existing.Id);
                }
                win.DialogResult = true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                err.Text = ex.Message;
            }
        }

        var header = ModernUi.Header(ModernUi.Icons.Hash, existing is null ? "새 주제 추가" : "주제 편집", "이름·색상·아이콘과 목표·일지 옵션을 설정합니다");
        var footer = ModernUi.ActionFooter([], ModernUi.SecondaryBtn("취소", (_, _) => win.Close()), ModernUi.PrimaryBtn("저장", (_, _) => Save()));
        win.Content = ModernUi.PageShell(header, footer, new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        nameBox.Focus();
        win.ShowDialog();
        return result;
    }
}

/// <summary>Modal dialog to merge one topic tag into another.</summary>
internal static class TagMergeDialog
{
    public static bool Show(Window? owner, TagRepository repo, Tag source)
    {
        var targets = repo.List(includeArchived: true).Where(t => t.Id != source.Id).ToList();
        if (targets.Count == 0)
        {
            System.Windows.MessageBox.Show("합칠 대상 주제가 없습니다.", "주제 합치기", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        var win = new Window();
        ModernUi.ConfigureWindow(win, "주제 합치기", 400, 260);
        if (owner is not null) { win.Owner = owner; win.WindowStartupLocation = WindowStartupLocation.CenterOwner; }

        var combo = new ComboBox { Margin = new Thickness(0, 6, 0, 8) };
        foreach (var t in targets) combo.Items.Add((string.IsNullOrEmpty(t.Icon) ? "" : t.Icon + " ") + "#" + t.Name);
        combo.SelectedIndex = 0;

        var body = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        body.Children.Add(new TextBlock
        {
            Text = $"#{source.Name} 주제의 모든 일정·할 일을 아래 주제로 옮기고 #{source.Name} 주제를 삭제합니다.",
            TextWrapping = TextWrapping.Wrap, Foreground = ModernUi.InkBrush, FontSize = 13, Margin = new Thickness(0, 0, 0, 10),
        });
        body.Children.Add(ModernUi.FieldLabel("합칠 대상 주제"));
        body.Children.Add(combo);

        bool merged = false;
        var header = ModernUi.Header(ModernUi.Icons.Hash, "주제 합치기", "두 주제를 하나로 통합합니다");
        var footer = ModernUi.ActionFooter([], ModernUi.SecondaryBtn("취소", (_, _) => win.Close()), ModernUi.PrimaryBtn("합치기", (_, _) =>
        {
            if (combo.SelectedIndex < 0) return;
            merged = repo.Merge(source.Id, targets[combo.SelectedIndex].Id);
            win.DialogResult = true;
        }));
        win.Content = ModernUi.PageShell(header, footer, body);
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.ShowDialog();
        return merged;
    }
}

/// <summary>Inline #tag autocomplete popup for TextBox (event title) and RichTextBox (day cell editor).</summary>
internal sealed class HashAutocomplete
{
    private readonly Popup _popup;
    private readonly ListBox _list;
    private readonly Func<IReadOnlyList<Tag>> _getTags;
    private List<Tag> _matches = [];

    private HashAutocomplete(FrameworkElement target, Func<IReadOnlyList<Tag>> getTags, Action<Tag> onPick)
    {
        _getTags = getTags;
        _list = new ListBox
        {
            MaxHeight = 170, BorderThickness = new Thickness(0), Background = Brushes.White,
            FontFamily = ModernUi.AppFont, FontSize = 12.5,
        };
        _list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (_list.SelectedIndex >= 0 && _list.SelectedIndex < _matches.Count)
            {
                e.Handled = true;
                var picked = _matches[_list.SelectedIndex];
                Hide();
                onPick(picked);
            }
        };
        _popup = new Popup
        {
            PlacementTarget = target, Placement = PlacementMode.Bottom, StaysOpen = true,
            AllowsTransparency = true, VerticalOffset = 2,
            Child = new Border
            {
                MinWidth = 170, MaxWidth = 240, Background = Brushes.White, BorderBrush = ModernUi.LineBrush,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(4),
                Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, Opacity = 0.14, BlurRadius = 10, ShadowDepth = 2 },
                Child = _list,
            },
        };
    }

    public bool IsOpen => _popup.IsOpen;
    public void Hide() => _popup.IsOpen = false;

    public void Update(string text, int caretIndex)
    {
        var active = TagSyntax.FindActiveHashToken(text, caretIndex);
        if (active is not var (_, prefix)) { Hide(); return; }
        _matches = _getTags()
            .Where(t => !t.Archived && (prefix.Length == 0 || t.Name.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ThenBy(t => t.Sort)
            .Take(8)
            .ToList();
        if (_matches.Count == 0) { Hide(); return; }

        _list.Items.Clear();
        foreach (var t in _matches)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 1, 2, 1) };
            row.Children.Add(new Border
            {
                Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
                Background = UiColors.Frozen(TagUi.ParseColor(t.Color)),
                Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock { Text = (string.IsNullOrEmpty(t.Icon) ? "" : t.Icon + " ") + "#" + t.Name, Foreground = ModernUi.InkBrush });
            _list.Items.Add(row);
        }
        _list.SelectedIndex = 0;
        _popup.IsOpen = true;
    }

    public bool HandleKeyDown(KeyEventArgs e, Action<Tag> onPick)
    {
        if (!_popup.IsOpen || _matches.Count == 0) return false;
        switch (e.Key)
        {
            case Key.Down:
                _list.SelectedIndex = (_list.SelectedIndex + 1) % _matches.Count;
                e.Handled = true;
                return true;
            case Key.Up:
                _list.SelectedIndex = (_list.SelectedIndex - 1 + _matches.Count) % _matches.Count;
                e.Handled = true;
                return true;
            case Key.Tab:
            case Key.Enter:
                if (_list.SelectedIndex >= 0 && _list.SelectedIndex < _matches.Count)
                {
                    var picked = _matches[_list.SelectedIndex];
                    Hide();
                    onPick(picked);
                    e.Handled = true;
                    return true;
                }
                return false;
            case Key.Escape:
                Hide();
                e.Handled = true;
                return true;
            default:
                return false;
        }
    }

    public static HashAutocomplete AttachToTextBox(TextBox box, Func<IReadOnlyList<Tag>> getTags)
    {
        HashAutocomplete? ac = null;
        void Pick(Tag tag)
        {
            var active = TagSyntax.FindActiveHashToken(box.Text, box.CaretIndex);
            if (active is not var (hashIdx, _)) return;
            int caret = box.CaretIndex;
            string insert = "#" + tag.Name + " ";
            box.Text = box.Text[..hashIdx] + insert + box.Text[caret..];
            box.CaretIndex = hashIdx + insert.Length;
        }
        ac = new HashAutocomplete(box, getTags, Pick);
        box.TextChanged += (_, _) => ac.Update(box.Text, box.CaretIndex);
        box.PreviewKeyDown += (_, e) => ac.HandleKeyDown(e, Pick);
        box.LostKeyboardFocus += (_, _) => ac.Hide();
        return ac;
    }

    public static HashAutocomplete AttachToRichTextBox(RichTextBox box, Func<IReadOnlyList<Tag>> getTags)
    {
        HashAutocomplete? ac = null;
        void Pick(Tag tag)
        {
            if (box.CaretPosition.Paragraph is not { } p) return;
            string before = new TextRange(p.ContentStart, box.CaretPosition).Text;
            var active = TagSyntax.FindActiveHashToken(before, before.Length);
            if (active is not var (hashIdx, _)) return;
            string after = new TextRange(box.CaretPosition, p.ContentEnd).Text;
            string insert = "#" + tag.Name + " ";
            string next = before[..hashIdx] + insert + after;
            p.Inlines.Clear();
            p.Inlines.Add(new Run(next));
            var start = p.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            box.CaretPosition = start.GetPositionAtOffset(hashIdx + insert.Length) ?? p.ContentEnd;
        }
        ac = new HashAutocomplete(box, getTags, Pick);
        box.TextChanged += (_, _) =>
        {
            if (box.CaretPosition.Paragraph is not { } p) { ac.Hide(); return; }
            string before = new TextRange(p.ContentStart, box.CaretPosition).Text;
            ac.Update(before, before.Length);
        };
        box.PreviewKeyDown += (_, e) => ac.HandleKeyDown(e, Pick);
        box.LostKeyboardFocus += (_, _) => ac.Hide();
        return ac;
    }
}

/// <summary>Uncategorized cleanup wizard: shows rule/embedding tag suggestions with checkboxes so nothing changes until accepted.</summary>
internal static class TagCleanupDialog
{
    public static int Show(Window? owner, IReadOnlyList<DeskCal.Ai.TagSuggestion> suggestions, Action<IReadOnlyList<(string Entity, string EntityId, string TagId)>> apply)
    {
        if (suggestions.Count == 0)
        {
            System.Windows.MessageBox.Show("자동으로 추천할 수 있는 미분류 항목이 없습니다.\n설정 → 주제 탭에서 주제별 자동 분류 키워드를 추가하면 추천 정확도가 높아집니다.",
                "미분류 정리", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }

        var win = new Window();
        ModernUi.ConfigureWindow(win, "미분류 항목 주제 정리", 640, 520);
        if (owner is not null) { win.Owner = owner; win.WindowStartupLocation = WindowStartupLocation.CenterOwner; }

        var listPanel = new StackPanel { Margin = new Thickness(14, 10, 14, 10) };
        var checks = new List<(CheckBox Box, DeskCal.Ai.TagSuggestion Sug)>();
        foreach (var s in suggestions)
        {
            var cb = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            checks.Add((cb, s));

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(cb);
            var dayTxt = new TextBlock { Text = s.Day, FontSize = 11.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dayTxt, 1); row.Children.Add(dayTxt);

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            titleStack.Children.Add(new TextBlock { Text = (s.Entity == EntityNames.Event ? "📅 " : "• ") + s.Text, FontSize = 12.5, Foreground = ModernUi.InkBrush, TextTrimming = TextTrimming.CharacterEllipsis });
            titleStack.Children.Add(new TextBlock { Text = s.Reason, FontSize = 10.5, Foreground = ModernUi.MutedBrush });
            Grid.SetColumn(titleStack, 2); row.Children.Add(titleStack);

            var chip = TagUi.Chip(s.SuggestedTag, 11);
            chip.Margin = new Thickness(0);
            Grid.SetColumn(chip, 3); row.Children.Add(chip);

            listPanel.Children.Add(new Border
            {
                BorderBrush = ModernUi.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(2, 6, 2, 6), Child = row,
            });
        }

        int appliedCount = 0;
        var applyBtn = ModernUi.PrimaryBtn($"선택한 {checks.Count}건 적용", (_, _) =>
        {
            var picked = checks.Where(x => x.Box.IsChecked == true)
                .Select(x => (x.Sug.Entity, x.Sug.EntityId, x.Sug.SuggestedTag.Id)).ToList();
            if (picked.Count == 0) { win.Close(); return; }
            apply(picked);
            appliedCount = picked.Count;
            win.DialogResult = true;
        });
        foreach (var (cb, _) in checks)
            cb.Click += (_, _) => applyBtn.Content = $"선택한 {checks.Count(x => x.Box.IsChecked == true)}건 적용";

        var header = ModernUi.Header(ModernUi.Icons.Sparkles, "미분류 항목 주제 추천", "키워드 규칙과 유사 기록을 바탕으로 추천했습니다. 체크한 항목만 적용됩니다.");
        var footer = ModernUi.ActionFooter([], ModernUi.SecondaryBtn("취소", (_, _) => win.Close()), applyBtn);
        win.Content = ModernUi.PageShell(header, footer, new ScrollViewer { Content = listPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.ShowDialog();
        return appliedCount;
    }
}
