using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeskCal.Core;
using DeskCal.Data;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.Windows.Shapes.Path;
using TextBox = System.Windows.Controls.TextBox;

namespace DeskCal.App;

internal sealed record NotesSyncHost(Func<Task<(bool Ok, string? Message)>> SyncNow, Action OpenSettings, Func<bool> IsRunning);

/// <summary>
/// The notes module: free-form notes with a title, text and colour, a filter box, change history with restore, and delete
/// (soft: "휴지통에서 복원" brings the most recent deleted note back). Edits are saved automatically when the selection
/// changes, the window closes, or Ctrl+S is pressed.
/// </summary>
internal sealed class NotesWindow : Window
{
    private static NotesWindow? _open;

    private readonly NoteRepository _notes;
    private readonly HistoryRepository _history;
    private readonly NotesSyncHost? _sync;
    private readonly TextBox _filter = new() { Padding = new Thickness(9, 6, 9, 6) };
    private readonly ListBox _list = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _title = new() { Padding = new Thickness(10, 6, 10, 6), FontWeight = FontWeights.SemiBold, FontSize = 15 };
    private readonly TextBox _text = new()
    {
        AcceptsReturn = true,
        AcceptsTab = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Top,
        Padding = new Thickness(10, 8, 10, 8),
        Template = MultilineTextBoxTemplate(),
    };
    private readonly ComboBox _color = new() { MinWidth = 96 };
    private readonly ToggleButton _pin = PinButton(34, 17);
    private readonly TextBlock _status = new() { Foreground = ModernUi.MutedBrush, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
    private readonly TextBlock _syncNote = new() { Foreground = ModernUi.MutedBrush, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    private readonly Border _syncBtn;
    private readonly Path _syncIcon;
    private readonly RotateTransform _syncRotate = new(0);
    private bool _syncRunning;
    private string? _currentId;
    private string _loadedTitle = "", _loadedText = "";
    private bool _loading;

    public static void ShowOrActivate(NoteRepository notes, HistoryRepository history, NotesSyncHost? sync = null)
    {
        if (_open is { } w)
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Show();
            w.Activate();
            return;
        }
        _open = new NotesWindow(notes, history, sync);
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _open.Activate();
    }

    /// <summary>Refresh the open notes window after sync or import, preserving any unsaved edits.</summary>
    public static void RefreshIfOpen()
    {
        if (_open is not { } w) return;
        if (w.Dispatcher.CheckAccess()) w.RefreshFromExternal();
        else w.Dispatcher.BeginInvoke(w.RefreshFromExternal);
    }

    /// <summary>Mirror Git sync progress onto the memo window's sync icon while open.</summary>
    public static void SetSyncRunningIfOpen(bool running)
    {
        if (_open is not { } w) return;
        if (w.Dispatcher.CheckAccess()) w.SetSyncRunning(running);
        else w.Dispatcher.BeginInvoke(() => w.SetSyncRunning(running));
    }

    /// <summary>Dev aid: build the window without showing it and render it.</summary>
    internal static void Snapshot(NoteRepository notes, HistoryRepository history, string path)
    {
        var w = new NotesWindow(notes, history, null);
        DevHarness.RenderToPng((FrameworkElement)w.Content, path, 780, 540, ModernUi.BgBrush.Color);
    }

    /// <summary>
    /// Dev aid (regression check, 2026-12-22): drives a real, off-screen window through switching, filtering, a sync arriving while
    /// editing and closing; an earlier text must never come back and an unsaved edit must never be lost.
    /// </summary>
    internal static IEnumerable<(string Name, bool Ok, string Detail)> EditCheck(NoteRepository notes, HistoryRepository history)
    {
        var a = notes.Add("A", "old"); var b = notes.Add("B", "b");
        var w = new NotesWindow(notes, history, null) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        void Settle() => w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        ListBoxItem? Row(string id) => w._list.Items.OfType<ListBoxItem>().FirstOrDefault(i => ((Note)i.Tag).Id == id);
        void Go(string id) { Settle(); w._list.SelectedItem = Row(id); Settle(); }
        (string, bool, string) Editor(string name, string title, string text)
        {
            var (t, c) = (w._title.Text, w._text.Text);
            return (name, t == title && c == text, $"editor '{t}' / '{c}'");
        }
        (string, bool, string) Stored(string name, string title, string text)
        {
            var n = notes.Get(a.Id)!;
            return (name, !n.Deleted && n.Title == title && n.Content == text, $"stored '{n.Title}' / '{n.Content}'{(n.Deleted ? " (deleted)" : "")}");
        }

        Go(a.Id);
        w._title.Text = "A1"; w._text.Text = "new";
        Go(b.Id);
        yield return Stored("leaving a note saves it", "A1", "new");
        string rowTitle = ((DockPanel)Row(a.Id)!.Content).Children.OfType<StackPanel>().Single().Children.OfType<TextBlock>().First().Text;
        yield return ("the list shows the new title after leaving", rowTitle == "A1", $"row '{rowTitle}'");
        Go(a.Id);
        yield return Editor("coming back shows the saved text", "A1", "new");
        w._text.Text += "+more";
        Go(b.Id);
        yield return Stored("editing after coming back keeps the earlier edit", "A1", "new+more");

        // colour and pin set elsewhere, then back to the note through the unchanged list
        notes.Update(a.Id, "A2", "text2"); notes.SetColor(a.Id, MainWindow.Palette.First(p => p.Hex is not null).Hex); notes.SetPinned(a.Id, true);
        Go(a.Id);
        yield return Editor("a change made elsewhere is what opens", "A2", "text2");
        yield return ("colour and pin are the stored ones", w._pin.IsChecked == true && w._color.SelectedIndex > 0, $"pin {w._pin.IsChecked}, colour {w._color.SelectedIndex}");

        // the filter rebuilds the list around an unsaved edit
        w._text.Text = "typing"; w._text.CaretIndex = 3;
        w._filter.Text = "A2"; Settle();
        yield return Editor("filtering keeps the unsaved edit", "A2", "typing");
        yield return ("filtering keeps the caret", w._text.CaretIndex == 3, $"caret {w._text.CaretIndex}");
        w._filter.Text = "B"; Settle();
        yield return Editor("filtering the note away keeps the unsaved edit", "A2", "typing");
        Go(b.Id);
        yield return Stored("switching from a filtered-away note saves it", "A2", "typing");
        w._filter.Text = ""; Go(a.Id);
        yield return Editor("clearing the filter and coming back shows the saved text", "A2", "typing");

        // a sync changes the note while it is being edited
        w._title.Text = "my title"; w._title.CaretIndex = 2;
        notes.Update(a.Id, "A2", "from the phone"); w.RefreshFromExternal(); Settle();
        yield return ("a sync keeps the unsaved title and the caret", w._title.Text == "my title" && w._title.CaretIndex == 2, $"title '{w._title.Text}', caret {w._title.CaretIndex}");
        Go(b.Id);
        yield return Stored("saving only the title keeps the text a sync brought", "my title", "from the phone");
        Go(a.Id);
        w._text.Text = "mine";
        notes.Update(a.Id, "phone title", "from the phone"); w.RefreshFromExternal(); Settle();
        w.SaveCurrent();
        yield return Stored("saving only the text keeps the title a sync brought", "phone title", "mine");
        yield return Editor("and the editor shows both", "phone title", "mine");
        w._text.Text = "still writing";
        notes.SoftDelete(a.Id); w.RefreshFromExternal(); Settle();
        Go(b.Id);
        yield return Stored("a note deleted elsewhere while being edited is kept", "phone title", "still writing");

        w.RefreshFromExternal(); Go(a.Id);
        w._text.Text = "last words";
        w.Close();
        yield return Stored("closing the window saves the edit", "phone title", "last words");
    }

    private NotesWindow(NoteRepository notes, HistoryRepository history, NotesSyncHost? sync)
    {
        _notes = notes; _history = history; _sync = sync;
        ModernUi.ConfigureWindow(this, "M-DeskCal 메모", 780, 540, topmost: false);
        ModernUi.ApplyFlatComboBoxStyle(Resources);
        MinWidth = 580; MinHeight = 380;

        _syncIcon = new Path
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            Stroke = ModernUi.InkBrush,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = _syncRotate,
            Data = Geometry.Parse(ModernUi.Icons.Sync),
        };
        _syncBtn = BuildSyncButton();

        _color.Items.Add("색 없음");
        foreach (var (name, hex) in MainWindow.Palette.Where(p => p.Hex is not null)) _color.Items.Add(new ComboBoxItem { Content = name, Tag = hex });
        _color.SelectedIndex = 0;

        var filterWrap = WithPlaceholder(_filter, "메모 검색…");
        filterWrap.Margin = new Thickness(0, 0, 0, 8);

        var left = new DockPanel { Margin = new Thickness(0, 0, 12, 0), Width = 240 };
        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        leftButtons.Children.Add(ModernUi.PrimaryBtn("새 메모", (_, _) => NewNote()));
        leftButtons.Children.Add(ModernUi.SecondaryBtn("삭제", (_, _) => DeleteCurrent()));
        DockPanel.SetDock(filterWrap, Dock.Top); DockPanel.SetDock(leftButtons, Dock.Bottom);
        left.Children.Add(filterWrap); left.Children.Add(leftButtons); left.Children.Add(_list);

        var top = new DockPanel();
        DockPanel.SetDock(_color, Dock.Right);
        _color.Margin = new Thickness(8, 0, 0, 0);
        var titleWrap = WithPlaceholder(_title, "제목");
        DockPanel.SetDock(_pin, Dock.Right);
        _pin.Margin = new Thickness(8, 0, 0, 0);
        top.Children.Add(_pin); top.Children.Add(_color); top.Children.Add(titleWrap);

        var textWrap = WithPlaceholder(_text, "내용을 입력하세요…", new Thickness(11, 9, 11, 0), VerticalAlignment.Top);
        textWrap.Margin = new Thickness(0, 8, 0, 0);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        bottom.Children.Add(ModernUi.SecondaryBtn("저장 (Ctrl+S)", (_, _) => SaveCurrent(announce: true)));
        bottom.Children.Add(ModernUi.SecondaryBtn("이력 보기…", (_, _) => ShowHistory()));
        bottom.Children.Add(ModernUi.SecondaryBtn("삭제한 메모 되살리기", (_, _) => RestoreDeleted()));
        bottom.Children.Add(_status);

        var right = new DockPanel();
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        right.Children.Add(top); right.Children.Add(bottom); right.Children.Add(textWrap);

        var body = new DockPanel { Margin = new Thickness(16, 14, 16, 14) };
        DockPanel.SetDock(left, Dock.Left);
        body.Children.Add(left); body.Children.Add(right);

        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerRight.Children.Add(_syncNote);
        headerRight.Children.Add(_syncBtn);
        var header = ModernUi.Header(ModernUi.Icons.StickyNote, "메모", "날짜와 상관없이 적어두는 노트 · Git 동기화로 모바일(M-MobileCal)과 연동", right: headerRight);
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(body);
        Content = root;
        if (_sync?.IsRunning() == true) SetSyncRunning(true);

        _filter.TextChanged += (_, _) => Reload(_currentId);
        _list.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            SaveCurrent(reload: false);     // reloading here would put the selection back on the note being left
            Load(_list.SelectedItem is ListBoxItem { Tag: Note n } && _notes.Get(n.Id) is { Deleted: false } stored ? stored : null);      // the row may be older than the database
        };
        _color.SelectionChanged += (_, _) =>
        {
            if (_loading || _currentId is null) return;
            _notes.SetColor(_currentId, (_color.SelectedItem as ComboBoxItem)?.Tag as string);
            Reload(_currentId);
        };
        _pin.Click += (_, _) => { if (_currentId is not null) SetPinned(_currentId, _pin.IsChecked == true); };
        Closing += (_, _) => SaveCurrent();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; SaveCurrent(announce: true); } };

        Reload(null);
        if (_list.Items.Count > 0) _list.SelectedIndex = 0; else Load(null);
    }

    private Border BuildSyncButton()
    {
        var btn = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = ModernUi.CardAltBrush,
            BorderBrush = ModernUi.LineBrush,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = "저장소와 동기화 (우클릭: 동기화 설정)",
            Child = _syncIcon,
        };
        btn.MouseEnter += (_, _) =>
        {
            btn.Background = ModernUi.AccentSoftBrush;
            btn.BorderBrush = ModernUi.AccentBorderBrush;
        };
        btn.MouseLeave += (_, _) =>
        {
            btn.Background = ModernUi.CardAltBrush;
            btn.BorderBrush = ModernUi.LineBrush;
        };
        btn.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _ = RunSyncAsync();
        };
        var menu = ModernUi.CreateModernContextMenu();
        menu.Items.Add(ModernUi.MenuEntry("지금 동기화", ModernUi.Icons.Sync, () => _ = RunSyncAsync()));
        menu.Items.Add(ModernUi.MenuDivider());
        menu.Items.Add(ModernUi.MenuEntry("Git 저장소 동기화 설정…", ModernUi.Icons.Cloud, () => _sync?.OpenSettings()));
        btn.ContextMenu = menu;
        return btn;
    }

    private async Task RunSyncAsync()
    {
        if (_sync is null || _syncRunning) return;
        SaveCurrent(reload: false);
        var (ok, message) = await _sync.SyncNow();
        if (string.IsNullOrWhiteSpace(message)) return;
        _syncNote.Text = message;
        _syncNote.Foreground = ok ? ModernUi.MutedBrush : ModernUi.DangerBrush;
        _syncNote.Visibility = Visibility.Visible;
        _syncBtn.ToolTip = $"{DateTime.Now:HH:mm} {message}\n클릭: 다시 동기화 (우클릭: 동기화 설정)";
    }

    private void SetSyncRunning(bool running)
    {
        if (_syncRunning == running) return;
        _syncRunning = running;
        if (running)
        {
            _syncBtn.ToolTip = "저장소와 동기화하는 중…";
            _syncIcon.Stroke = ModernUi.AccentBrush;
            _syncNote.Text = "동기화하는 중…";
            _syncNote.Foreground = ModernUi.AccentBrush;
            _syncNote.Visibility = Visibility.Visible;
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(950))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            _syncRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
        }
        else
        {
            _syncRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            _syncRotate.Angle = 0;
            _syncIcon.Stroke = ModernUi.InkBrush;
            if (_syncNote.Text == "동기화하는 중…") _syncNote.Visibility = Visibility.Collapsed;
            if (_syncBtn.ToolTip as string == "저장소와 동기화하는 중…")
                _syncBtn.ToolTip = "저장소와 동기화 (우클릭: 동기화 설정)";
        }
    }

    private static Grid WithPlaceholder(TextBox box, string hint, Thickness? margin = null, VerticalAlignment vAlign = VerticalAlignment.Center)
    {
        var placeholder = new TextBlock
        {
            Text = hint,
            Foreground = ModernUi.MutedBrush,
            Opacity = 0.68,
            Margin = margin ?? new Thickness(10, 0, 10, 0),
            VerticalAlignment = vAlign,
            IsHitTestVisible = false,
            FontSize = box.FontSize,
        };
        void Sync() => placeholder.Visibility = box.IsEnabled && string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;
        box.TextChanged += (_, _) => Sync();
        box.IsEnabledChanged += (_, _) => Sync();
        Sync();
        var grid = new Grid();
        grid.Children.Add(box);
        grid.Children.Add(placeholder);
        return grid;
    }

    private void SetPinned(string id, bool pinned)
    {
        _notes.SetPinned(id, pinned);
        Reload(_currentId);
    }

    /// <summary>The "show on the calendar" pin: an outline when off, filled in the accent colour when on.</summary>
    private static ToggleButton PinButton(double size, double iconSize)
    {
        var icon = ModernUi.FlatIcon(ModernUi.Icons.Pin, null, iconSize);
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(System.Windows.Controls.Control.BackgroundProperty));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(content);
        var template = new ControlTemplate(typeof(ToggleButton)) { VisualTree = bd };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, ModernUi.HoverBrush, "bd"));
        template.Triggers.Add(hover);
        var disabled = new Trigger { Property = IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(OpacityProperty, 0.4));
        template.Triggers.Add(disabled);

        var btn = new ToggleButton { Width = size, Height = size, Content = icon, Template = template, Cursor = System.Windows.Input.Cursors.Hand };
        AutomationProperties.SetName(btn, "달력에 표시");
        void Paint()
        {
            bool on = btn.IsChecked == true;
            var path = (Path)icon.Child;
            path.Stroke = on ? ModernUi.AccentBrush : ModernUi.MutedBrush;
            path.Fill = on ? ModernUi.AccentBrush : Brushes.Transparent;
            btn.Background = on ? ModernUi.AccentSoftBrush : Brushes.Transparent;
            btn.ToolTip = on ? "달력에 표시 중 (누르면 해제)" : "달력에 표시";
        }
        btn.Checked += (_, _) => Paint();
        btn.Unchecked += (_, _) => Paint();
        Paint();
        return btn;
    }

    private static ControlTemplate MultilineTextBoxTemplate()
    {
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(System.Windows.Controls.Control.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(System.Windows.Controls.Control.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(System.Windows.Controls.Control.BorderThicknessProperty));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        bd.SetValue(Border.SnapsToDevicePixelsProperty, true);

        var sv = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        sv.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        sv.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        bd.AppendChild(sv);

        var tpl = new ControlTemplate(typeof(TextBox)) { VisualTree = bd };
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, ModernUi.AccentBrush, "bd"));
        focus.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1.5), "bd"));
        tpl.Triggers.Add(focus);
        return tpl;
    }

    private void RefreshFromExternal()
    {
        bool hasUnsaved = _currentId is not null && (_title.Text != _loadedTitle || _text.Text != _loadedText);
        Reload(_currentId);
        if (hasUnsaved) return;
        if (_currentId is not null && _notes.Get(_currentId) is { Deleted: false } current)
            Load(current);
        else
        {
            _currentId = null;
            if (_list.Items.Count > 0) _list.SelectedIndex = 0;
            else Load(null);
        }
    }

    private void Reload(string? select)
    {
        _loading = true;
        string q = _filter.Text.Trim();
        _list.Items.Clear();
        foreach (var n in _notes.List().Where(n => q.Length == 0 || (n.Title + "\n" + n.Content).Contains(q, StringComparison.OrdinalIgnoreCase)))
        {
            if (n.Id == _currentId) _pin.IsChecked = n.Pinned;
            var item = new ListBoxItem { Content = Row(n), Tag = n };
            _list.Items.Add(item);
            if (n.Id == select) item.IsSelected = true;
        }
        _loading = false;
    }

    private DockPanel Row(Note n)
    {
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var bar = new Border { Width = 4, Margin = new Thickness(0, 0, 6, 0), CornerRadius = new CornerRadius(2), Background = UiColors.TryBrush(n.Color) ?? Brushes.Transparent };
        DockPanel.SetDock(bar, Dock.Left);
        var info = new StackPanel();
        info.Children.Add(new TextBlock { Text = n.Title.Length > 0 ? n.Title : "(제목 없음)", FontWeight = FontWeights.SemiBold, Foreground = ModernUi.InkBrush, TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock { Text = FirstLine(n.Content), Foreground = ModernUi.MutedBrush, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock { Text = DateTimeOffset.FromUnixTimeMilliseconds(n.UpdatedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Foreground = ModernUi.MutedBrush, FontSize = 10.5 });
        var pin = PinButton(26, 14);
        pin.IsChecked = n.Pinned;
        pin.Focusable = false;      // the pin next to the title is the keyboard's way to it
        pin.VerticalAlignment = VerticalAlignment.Top;
        pin.Click += (_, _) => SetPinned(n.Id, pin.IsChecked == true);
        DockPanel.SetDock(pin, Dock.Right);
        row.Children.Add(bar); row.Children.Add(pin); row.Children.Add(info);
        return row;
    }

    private static string FirstLine(string s) => s.Split('\n', 2)[0].Trim();

    private void Load(Note? n)
    {
        _loading = true;
        _currentId = n?.Id;
        _loadedTitle = _title.Text = n?.Title ?? "";
        _loadedText = _text.Text = n?.Content ?? "";
        _title.IsEnabled = _text.IsEnabled = _color.IsEnabled = _pin.IsEnabled = n is not null;
        _pin.IsChecked = n?.Pinned ?? false;
        _color.SelectedIndex = Math.Max(0, _color.Items.OfType<ComboBoxItem>().ToList().FindIndex(i => string.Equals(i.Tag as string, n?.Color, StringComparison.OrdinalIgnoreCase)) + 1);
        _status.Text = n is null ? "  메모를 고르거나 '새 메모'를 누르세요." : "";
        _loading = false;
    }

    private void SaveCurrent(bool announce = false, bool reload = true)
    {
        if (_currentId is null) return;
        bool titleEdited = _title.Text != _loadedTitle, textEdited = _text.Text != _loadedText;
        if (!titleEdited && !textEdited) { if (announce) _status.Text = "  변경 사항 없음"; return; }
        if (_notes.Get(_currentId) is not { } stored) return;
        if (stored.Deleted) _notes.Undelete(_currentId);      // deleted on another device meanwhile: a note being edited is kept, as in a sync
        // the part not edited here may have changed meanwhile (sync): take the stored one, not what was loaded earlier
        if (!titleEdited) _title.Text = stored.Title;
        if (!textEdited) _text.Text = stored.Content;
        _notes.Update(_currentId, titleEdited ? _title.Text.Trim() : stored.Title, _text.Text);
        _loadedTitle = _title.Text; _loadedText = _text.Text;
        _status.Text = "  저장됨 " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (reload) Reload(_currentId);
        else if (_list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is Note n && n.Id == _currentId) is { } item && _notes.Get(_currentId) is { } saved)
            (item.Content, item.Tag) = (Row(saved), saved);
    }

    private void NewNote()
    {
        SaveCurrent();
        _filter.Text = "";
        var n = _notes.Add("", "");
        Reload(n.Id);
        Load(n);
        _title.Focus();
    }

    private void DeleteCurrent()
    {
        if (_currentId is null) return;
        var title = _title.Text.Trim().Length > 0 ? _title.Text.Trim() : "(제목 없음)";
        if (MessageBox.Show(this, $"'{title}' 메모를 삭제할까요?\n('삭제한 메모 되살리기'로 되돌릴 수 있습니다.)", "메모 삭제", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        SaveCurrent(reload: false);
        _lastDeleted = _currentId;
        _notes.SoftDelete(_currentId);
        _currentId = null;
        Reload(null);
        if (_list.Items.Count > 0) _list.SelectedIndex = 0; else Load(null);
    }

    private static string? _lastDeleted;

    private void RestoreDeleted()
    {
        if (_lastDeleted is null || !_notes.Undelete(_lastDeleted)) { MessageBox.Show(this, "이 창에서 삭제한 메모가 없습니다.", "메모"); return; }
        string id = _lastDeleted; _lastDeleted = null;
        SaveCurrent();
        _filter.Text = "";
        Reload(id);
        Load(_notes.Get(id));
    }

    private void ShowHistory()
    {
        if (_currentId is null) return;
        SaveCurrent();
        string id = _currentId;
        var win = Dlg.Create("메모 이력", 480, 420);
        win.Owner = this; win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var list = new ListBox { HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 10) };
        var empty = new TextBlock { Text = "이전 내용이 없습니다. 메모를 고치면 이전 내용이 여기에 남습니다.", Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };

        void Fill()
        {
            list.Items.Clear();
            foreach (var h in _history.List(EntityNames.Note, id))
            {
                var sp = new StackPanel { Tag = h, Margin = new Thickness(0, 2, 0, 2) };
                sp.Children.Add(new TextBlock { Text = Dlg.When(h.At), FontSize = 11, Foreground = Brushes.Gray });
                sp.Children.Add(new TextBlock { Text = h.Content.Ellipsize(300), TextWrapping = TextWrapping.Wrap });
                list.Items.Add(sp);
            }
            empty.Visibility = list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        var restore = Dlg.Btn("이 내용으로 복원", (_, _) =>
        {
            if (list.SelectedItem is not StackPanel { Tag: HistoryEntry h }) { MessageBox.Show(win, "복원할 이전 내용을 고르세요.", "이력"); return; }
            if (_notes.RestoreFromHistory(h.Id) is null) return;
            Reload(id); Load(_notes.Get(id)); Fill();
        });
        var close = new Button { Content = "닫기", Padding = new Thickness(12, 5, 12, 5), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(restore); buttons.Children.Add(close);

        var dock = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(buttons);
        var mid = new Grid(); mid.Children.Add(list); mid.Children.Add(empty);
        dock.Children.Add(mid);
        win.Content = dock;
        Fill();
        win.ShowDialog();
    }
}
