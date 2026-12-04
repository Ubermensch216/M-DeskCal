using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DeskCal.Core;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace DeskCal.App;

internal enum TimePickerPresetKind { StartTime, EndTime, Reminder }

/// <summary>
/// Floating visual time picker popup anchored to a time input box.
/// Supports 오전/오후 toggle, 12-hour grid, 5-minute grid with ±1분 fine tuning, and 1-click presets or durations,
/// while updating the paired TextBox in real time so typing and picking work seamlessly together.
/// </summary>
internal static class TimePickerPopup
{
    private static readonly Color Accent = Color.FromRgb(0x2F, 0x8C, 0xFF);
    private static readonly Color AccentSoft = Color.FromRgb(0xEF, 0xF6, 0xFF);
    private static readonly Color AccentBorder = Color.FromRgb(0x93, 0xC5, 0xFD);
    private static readonly Color AccentDark = Color.FromRgb(0x1D, 0x4E, 0xD8);
    private static readonly Color TrackBg = Color.FromRgb(0xF1, 0xF5, 0xF9);

    public static Popup Show(
        FrameworkElement anchor,
        TimeOnly initial,
        TimePickerPresetKind presetKind,
        Action<TimeOnly> onChanged,
        Action? onCleared = null,
        TimeOnly? referenceStart = null,
        Action<TimeOnly, int>? onDurationPicked = null,
        Action? onClosed = null)
    {
        TimeOnly current = initial;
        bool isPm = current.Hour >= 12;

        const double popupWidth = 276;
        double hOffset = presetKind == TimePickerPresetKind.Reminder
            ? 0
            : (anchor.ActualWidth > 0 ? -(popupWidth - anchor.ActualWidth) : -158);

        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            HorizontalOffset = hOffset,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
        };

        var mainClockText = new TextBlock
        {
            FontFamily = ModernUi.AppFont,
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            Foreground = ModernUi.InkBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var krClockText = new TextBlock
        {
            FontFamily = ModernUi.AppFont,
            FontSize = 11.5,
            Foreground = ModernUi.MutedBrush,
            Margin = new Thickness(7, 3, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        // 오전 / 오후 segmented control
        var amBtn = MakeSegmentButton("오전");
        var pmBtn = MakeSegmentButton("오후");
        var merTrack = new Border
        {
            Background = UiColors.Frozen(TrackBg),
            BorderBrush = ModernUi.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { amBtn, pmBtn } },
        };

        var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(merTrack, Dock.Right);
        headerDock.Children.Add(merTrack);
        headerDock.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { mainClockText, krClockText } });

        // Hour grid (2 rows x 6 cols = 12 hours for active AM/PM)
        var hourRangeHint = new TextBlock { FontSize = 10.5, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center };
        var hourHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(hourRangeHint, Dock.Right);
        hourHeader.Children.Add(hourRangeHint);
        hourHeader.Children.Add(new TextBlock { Text = "시", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.MutedBrush });

        var hourGrid = new UniformGrid { Columns = 6, Margin = new Thickness(-2, 0, -2, 8) };
        var hourCells = new List<(Border Box, TextBlock Label, int Offset)>();

        // Minute grid (2 rows x 6 cols = 00..55 by 5 min) + ±1분 fine tune
        var minHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var fineRow = new StackPanel { Orientation = Orientation.Horizontal };
        var minusOneBtn = MakeMiniStepButton("-1분");
        var plusOneBtn = MakeMiniStepButton("+1분");
        plusOneBtn.Margin = new Thickness(4, 0, 0, 0);
        fineRow.Children.Add(minusOneBtn);
        fineRow.Children.Add(plusOneBtn);
        DockPanel.SetDock(fineRow, Dock.Right);
        minHeader.Children.Add(fineRow);
        minHeader.Children.Add(new TextBlock { Text = "분", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = ModernUi.MutedBrush, VerticalAlignment = VerticalAlignment.Center });

        var minGrid = new UniformGrid { Columns = 6, Margin = new Thickness(-2, 0, -2, 8) };
        var minCells = new List<(Border Box, TextBlock Label, int Minute)>();

        void Refresh()
        {
            mainClockText.Text = ClockInput.Format(current);
            krClockText.Text = ClockInput.FormatKorean(current);
            StyleSegment(amBtn, !isPm);
            StyleSegment(pmBtn, isPm);
            hourRangeHint.Text = isPm ? "12 ~ 23시" : "00 ~ 11시";

            int activeH = current.Hour;
            foreach (var (box, lbl, offset) in hourCells)
            {
                int h = (isPm ? 12 : 0) + offset;
                lbl.Text = h.ToString("00");
                box.ToolTip = isPm
                    ? $"오후 {(offset == 0 ? 12 : offset)}시 ({h:00}:00)"
                    : $"오전 {(offset == 0 ? 12 : offset)}시 ({h:00}:00)";
                StyleCell(box, lbl, h == activeH);
            }

            int activeM = current.Minute;
            foreach (var (box, lbl, min) in minCells)
                StyleCell(box, lbl, min == activeM);
        }

        void Apply(TimeOnly next, bool closeAfter = false)
        {
            current = next;
            isPm = current.Hour >= 12;
            Refresh();
            onChanged(current);
            if (closeAfter) popup.IsOpen = false;
        }

        amBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!isPm) return;
            isPm = false;
            Apply(new TimeOnly(current.Hour - 12, current.Minute));
        };
        pmBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (isPm) return;
            isPm = true;
            Apply(new TimeOnly(current.Hour + 12, current.Minute));
        };

        for (int i = 0; i < 12; i++)
        {
            int offset = i;
            var (box, lbl) = MakeGridCell("00");
            box.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                int h = (isPm ? 12 : 0) + offset;
                Apply(new TimeOnly(h, current.Minute), closeAfter: e.ClickCount >= 2);
            };
            hourCells.Add((box, lbl, offset));
            hourGrid.Children.Add(box);
        }

        for (int m = 0; m < 60; m += 5)
        {
            int minute = m;
            var (box, lbl) = MakeGridCell(minute.ToString("00"));
            box.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                Apply(new TimeOnly(current.Hour, minute), closeAfter: e.ClickCount >= 2);
            };
            minCells.Add((box, lbl, minute));
            minGrid.Children.Add(box);
        }

        minusOneBtn.Click += (_, _) => Apply(ClockInput.Step(current, -1));
        plusOneBtn.Click += (_, _) => Apply(ClockInput.Step(current, +1));

        // Quick preset / duration chips
        var presetsWrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
        if (presetKind == TimePickerPresetKind.EndTime && referenceStart is { } refStart)
        {
            (string Label, int Mins)[] durations =
            [
                ("+30분", 30), ("+1시간", 60), ("+1시간 30분", 90), ("+2시간", 120), ("+3시간", 180),
            ];
            foreach (var (label, mins) in durations)
            {
                int captured = mins;
                var chip = MakePresetChip(label, () =>
                {
                    var (endT, dayOff) = ClockInput.AddDuration(refStart, captured);
                    if (onDurationPicked is not null)
                    {
                        onDurationPicked(endT, dayOff);
                        popup.IsOpen = false;
                    }
                    else
                    {
                        Apply(endT, closeAfter: true);
                    }
                });
                presetsWrap.Children.Add(chip);
            }
        }
        else if (presetKind == TimePickerPresetKind.Reminder)
        {
            TimeOnly[] times = [new(8, 0), new(9, 0), new(10, 0), new(12, 0), new(18, 0), new(21, 0)];
            foreach (var t in times)
            {
                var captured = t;
                presetsWrap.Children.Add(MakePresetChip(ClockInput.Format(captured), () => Apply(captured, closeAfter: true)));
            }
        }
        else
        {
            presetsWrap.Children.Add(MakePresetChip("지금", () =>
            {
                var now = TimeOnly.FromDateTime(DateTime.Now);
                Apply(new TimeOnly(now.Hour, now.Minute), closeAfter: true);
            }));
            TimeOnly[] times = [new(9, 0), new(10, 0), new(12, 0), new(14, 0), new(18, 0)];
            foreach (var t in times)
            {
                var captured = t;
                presetsWrap.Children.Add(MakePresetChip(ClockInput.Format(captured), () => Apply(captured, closeAfter: true)));
            }
        }

        // Footer: optional clear + confirm
        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var okBtn = ModernUi.PrimaryBtn("확인", (_, _) =>
        {
            onChanged(current);
            popup.IsOpen = false;
        });
        okBtn.Padding = new Thickness(14, 5, 14, 5);
        okBtn.FontSize = 12;
        DockPanel.SetDock(okBtn, Dock.Right);
        footer.Children.Add(okBtn);

        if (onCleared is not null)
        {
            var clearBtn = ModernUi.SecondaryBtn("비우기", (_, _) =>
            {
                onCleared();
                popup.IsOpen = false;
            });
            clearBtn.Padding = new Thickness(10, 5, 10, 5);
            clearBtn.FontSize = 12;
            DockPanel.SetDock(clearBtn, Dock.Left);
            footer.Children.Add(clearBtn);
        }
        footer.Children.Add(new FrameworkElement());

        var body = new StackPanel();
        body.Children.Add(headerDock);
        body.Children.Add(hourHeader);
        body.Children.Add(hourGrid);
        body.Children.Add(minHeader);
        body.Children.Add(minGrid);
        body.Children.Add(new Border { Height = 1, Background = ModernUi.LineBrush, Margin = new Thickness(0, 2, 0, 0) });
        body.Children.Add(presetsWrap);
        body.Children.Add(footer);

        var card = new Border
        {
            Width = 276,
            Background = Brushes.White,
            BorderBrush = ModernUi.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12, 11, 12, 10),
            Focusable = true,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(0x0F, 0x17, 0x2A),
                Opacity = 0.16,
                BlurRadius = 16,
                ShadowDepth = 4,
            },
            Child = body,
        };
        card.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; popup.IsOpen = false; }
            else if (e.Key == Key.Enter) { e.Handled = true; onChanged(current); popup.IsOpen = false; }
        };

        popup.Child = card;
        popup.Closed += (_, _) => onClosed?.Invoke();

        Refresh();
        popup.IsOpen = true;
        card.Focus();
        return popup;
    }

    private static Border MakeSegmentButton(string text)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 4, 10, 4),
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = text,
                FontFamily = ModernUi.AppFont,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        };
    }

    private static void StyleSegment(Border seg, bool active)
    {
        seg.Background = active ? UiColors.Frozen(Accent) : Brushes.Transparent;
        if (seg.Child is TextBlock tb)
            tb.Foreground = active ? Brushes.White : ModernUi.MutedBrush;
    }

    private static (Border Box, TextBlock Label) MakeGridCell(string text)
    {
        var lbl = new TextBlock
        {
            Text = text,
            FontFamily = ModernUi.AppFont,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var box = new Border
        {
            Height = 28,
            Margin = new Thickness(2),
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = lbl,
        };
        box.MouseEnter += (_, _) =>
        {
            if (box.Tag is not true)
            {
                box.Background = UiColors.Frozen(AccentSoft);
                box.BorderBrush = UiColors.Frozen(AccentBorder);
            }
        };
        box.MouseLeave += (_, _) =>
        {
            if (box.Tag is not true)
            {
                box.Background = ModernUi.CardAltBrush;
                box.BorderBrush = Brushes.Transparent;
            }
        };
        return (box, lbl);
    }

    private static void StyleCell(Border box, TextBlock lbl, bool selected)
    {
        box.Tag = selected;
        if (selected)
        {
            box.Background = UiColors.Frozen(Accent);
            box.BorderBrush = UiColors.Frozen(Accent);
            lbl.Foreground = Brushes.White;
            lbl.FontWeight = FontWeights.Bold;
        }
        else
        {
            box.Background = ModernUi.CardAltBrush;
            box.BorderBrush = Brushes.Transparent;
            lbl.Foreground = ModernUi.InkBrush;
            lbl.FontWeight = FontWeights.Normal;
        }
    }

    private static Button MakeMiniStepButton(string label)
    {
        var btn = ModernUi.ChipBtn(label, (_, _) => { });
        btn.Padding = new Thickness(6, 1.5, 6, 1.5);
        btn.FontSize = 10.5;
        return btn;
    }

    private static Button MakePresetChip(string label, Action onClick)
    {
        var btn = ModernUi.ChipBtn(label, (_, _) => onClick());
        btn.Padding = new Thickness(8, 3, 8, 3);
        btn.Margin = new Thickness(0, 0, 4, 4);
        btn.FontSize = 11;
        btn.Foreground = UiColors.Frozen(AccentDark);
        btn.Background = UiColors.Frozen(AccentSoft);
        btn.BorderBrush = UiColors.Frozen(AccentBorder);
        return btn;
    }
}
