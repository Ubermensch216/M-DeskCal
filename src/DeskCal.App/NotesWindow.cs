using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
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
/// The notes module: free-form notes with a title, text and colour, folders, a filter box, change history with restore, and delete of the
/// selected or all listed notes (soft: "삭제한 메모 되살리기" brings back what was deleted last, then what was deleted before that). Of
/// several selected notes one is in the editor. Dragging, or Alt with the up and down arrows, puts the notes in another order. Edits are saved automatically when another note is opened, the window closes, or Ctrl+S is pressed.
/// </summary>
internal sealed class NotesWindow : Window
{
    private static NotesWindow? _open;

    private readonly NoteRepository _notes;
    private readonly HistoryRepository _history;
    private readonly NoteFolders _folders;
    private readonly NoteOrder _order;
    private readonly NotesSyncHost? _sync;
    private readonly TextBox _filter = new() { Padding = new Thickness(9, 6, 9, 6) };
    private readonly ComboBox _view = new();
    private readonly ListBox _list = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, SelectionMode = SelectionMode.Extended };
    private readonly TextBlock _count = new() { Foreground = ModernUi.MutedBrush, FontSize = 11.5, Margin = new Thickness(2, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _move, _deleteSelected, _deleteAll, _noteFolder;
    private readonly TextBlock _noteFolderText = new() { TextTrimming = TextTrimming.CharacterEllipsis };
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
    private readonly TextBlock _status = new() { Foreground = ModernUi.MutedBrush, FontSize = 11.5, Margin = new Thickness(2, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _syncNote = new() { Foreground = ModernUi.MutedBrush, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    private readonly Button _syncBtn;
    private readonly Path _syncIcon;
    private readonly RotateTransform _syncRotate = new(0);
    private bool _syncRunning;
    private string? _currentId;
    private string? _folder;      // the folder being viewed; null = all notes
    private string _loadedTitle = "", _loadedText = "";
    private bool _loading;

    public static void ShowOrActivate(NoteRepository notes, HistoryRepository history, NoteFolders folders, NoteOrder order, NotesSyncHost? sync = null, string? noteId = null)
    {
        if (_open is null)
        {
            _open = new NotesWindow(notes, history, folders, order, sync);
            _open.Closed += (_, _) => _open = null;
            if (DevOffscreen) (_open.WindowStartupLocation, _open.Left, _open.Top) = (WindowStartupLocation.Manual, -20000, -20000);
        }
        if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
        _open.Show();
        _open.Activate();
        if (noteId is not null) _open.ShowNote(noteId);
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

    /// <summary>Dev aid: open the window where nobody sees it.</summary>
    private static bool DevOffscreen;

    /// <summary>Dev aid: build the window without showing it and render it.</summary>
    internal static void Snapshot(NoteRepository notes, HistoryRepository history, NoteFolders folders, NoteOrder order, string path, double width = 780, double height = 600, string? folder = null, int selected = 1, double? dragTo = null)
    {
        var w = new NotesWindow(notes, history, folders, order, null);
        w.ViewFolder(folder);
        for (int i = 0; i < selected; i++) ((ListBoxItem)w._list.Items[i]!).IsSelected = true;
        var root = (FrameworkElement)w.Content;
        (root.Width, root.Height) = (width, height);      // or the hidden window lays it out in its own size the second time
        void Render() => DevHarness.RenderToPng(root, path, width, height, ModernUi.BgBrush.Color);
        Render();
        if (dragTo is not { } y) return;
        w.DragTo(y);
        Render();
    }

    /// <summary>
    /// Dev aid: double-clicking a memo on the calendar through the app's own wiring opens it in the memo window, and an order made there is
    /// on the calendar at once and still there in the next window.
    /// </summary>
    internal static IEnumerable<(string Name, bool Ok, string Detail)> OpenCheck(MainWindow board, NoteRepository notes)
    {
        DevOffscreen = true;
        var (last, first) = (notes.List()[^1], notes.List()[0]);      // by itself the window opens the first one
        var pinned = new[] { last, first };
        foreach (var n in pinned) notes.SetPinned(n.Id, true);
        void DoubleClick(Note n)
        {
            board.DevNotes(pinned);
            board.Notes.DevClick(Array.IndexOf(pinned, n));      // unfolds it, so that the second click is on the unfolded memo
            board.Notes.DevClickUnfolded();
            board.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        }
        string Now() => _open is { } o ? $"'{o._title.Text}', {o.SelectedIds().Count} selected" : "no window";

        DoubleClick(last);
        yield return ("double-clicking a memo on the calendar opens the window with it", _open is { IsVisible: true } && _open._currentId == last.Id && _open.SelectedIds().SequenceEqual([last.Id]) && board.Notes.OpenNoteId is null, Now());
        if (_open is not { } w) yield break;
        w._text.Text = "typed before the double-click";
        w._filter.Text = last.Title;
        DoubleClick(first);
        yield return ("again it is the same window, the typed text is saved and the search makes way", _open == w && w._currentId == first.Id && w.SelectedIds().SequenceEqual([first.Id]) && w._filter.Text == "" && notes.Get(last.Id)!.Content == "typed before the double-click", Now());

        w.SelectOnly(w.Listed()[^1]);
        var order = w.Listed().ToList();
        w.MoveByKey(up: true);
        order.Reverse(order.Count - 2, 2);
        yield return ("a new order is on the calendar at once", w.Listed().SequenceEqual(order) && board.Notes.DevIds.SequenceEqual(order), string.Join(",", board.Notes.DevIds.Select(i => notes.Get(i)!.Title)));
        w.Close();
        DoubleClick(last);
        yield return ("and in the next window", _open != w && _open!.Listed().SequenceEqual(order), Now());
        _open!.Close();
        notes.Update(last.Id, last.Title, last.Content);
        foreach (var n in pinned) notes.SetPinned(n.Id, n.Pinned);
        DevOffscreen = false;
    }

    /// <summary>Dev aid: the dialog that asks for a folder's name.</summary>
    internal static void SnapshotNameDialog(string path) =>
        DevHarness.RenderToPng((FrameworkElement)NameDialog("새 폴더", "만들기", "", _ => false, out _).Content, path, 360, 170, ModernUi.BgBrush.Color);

    /// <summary>
    /// Dev aid (regression check, 2026-12-22): drives a real, off-screen window through switching, filtering, a sync arriving while
    /// editing and closing; an earlier text must never come back and an unsaved edit must never be lost.
    /// </summary>
    internal static IEnumerable<(string Name, bool Ok, string Detail)> EditCheck(NoteRepository notes, HistoryRepository history, NoteFolders folders, NoteOrder order)
    {
        var a = notes.Add("A", "old"); var b = notes.Add("B", "b");
        var w = new NotesWindow(notes, history, folders, order, null) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        w.PreviewKeyDown += (_, e) => e.Handled = true;      // moving notes gives the window the focus: a key the user presses meanwhile is no part of this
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

        // several selected: the note in the editor stays there, also when a sync refreshes the list
        notes.SetPinned(a.Id, false);
        var c1 = notes.Add("C", "c"); notes.SetFolder(c1.Id, "폰 폴더");
        w.RefreshFromExternal(); Go(a.Id);
        w._text.Text = "typing in A";
        Row(b.Id)!.IsSelected = true; Settle();
        yield return ("selecting a second note keeps the one in the editor", w._currentId == a.Id && w._text.Text == "typing in A" && w.SelectedIds().Count == 2, $"{w.SelectedIds().Count} selected");
        w.RefreshFromExternal(); Settle();
        yield return ("a sync keeps the selection and the unsaved edit", w._text.Text == "typing in A" && w.SelectedIds().Order().SequenceEqual(new[] { a.Id, b.Id }.Order()), $"{w.SelectedIds().Count} selected, '{w._text.Text}'");
        Row(a.Id)!.IsSelected = false; Settle();
        yield return ("taking the edited note out of the selection saves it and opens the other", w._currentId == b.Id && notes.Get(a.Id)!.Content == "typing in A", $"editor '{w._title.Text}'");

        // deleting: asks first, takes only what it says, and a pending edit does not bring the note back
        string asked = ""; bool answer = false;
        w._confirm = (text, _) => { asked = text; return answer; };
        Go(a.Id); Row(b.Id)!.IsSelected = true; Settle();
        w._text.Text = "typed before deleting";
        w.DeleteSelected(); Settle();
        yield return ("cancelling deletes nothing", notes.List().Count == 3 && asked.Contains("2개"), asked);
        answer = true;
        w.DeleteSelected(); Settle();
        yield return ("the selected notes are deleted, the rest opens", notes.List().Single().Id == c1.Id && w._currentId == c1.Id && w._text.Text == "c", $"editor '{w._title.Text}'");
        w.SaveCurrent(); w.RefreshFromExternal(); Go(c1.Id);
        yield return ("the edit does not bring a deleted note back", notes.List().Count == 1, $"{notes.List().Count} notes");
        w.RestoreDeleted(); Settle();
        yield return ("restoring brings all of them back with the last edit", notes.List().Count == 3 && notes.Get(a.Id)!.Content == "typed before deleting" && w.SelectedIds().Count == 2, $"{notes.List().Count} notes, {w.SelectedIds().Count} selected");

        // folders: one that came from the phone is offered, the view survives a sync, new notes go into it
        yield return ("a folder made on another device is in the list", w._view.Items.OfType<ComboBoxItem>().Select(i => (string)i.Content).SequenceEqual(["전체 (3)", "폰 폴더 (1)"]), string.Join(",", w._view.Items.OfType<ComboBoxItem>().Select(i => i.Content)));
        w._view.SelectedIndex = 1; Settle();
        yield return ("viewing a folder lists its notes only", w._list.Items.Count == 1 && Row(c1.Id) is not null, $"{w._list.Items.Count} rows");
        w.NewNote(); w._title.Text = "D"; w.SaveCurrent();
        string d = w._currentId!;
        yield return ("a new note goes into the viewed folder", notes.Get(d)!.Folder == "폰 폴더" && w._noteFolderText.Text.StartsWith("폰 폴더", StringComparison.Ordinal), w._noteFolderText.Text);
        w._text.Text = "unsaved";
        notes.SetFolder(c1.Id, null); w.RefreshFromExternal(); Settle();
        yield return ("a sync keeps the viewed folder and the unsaved edit", w._folder == "폰 폴더" && w._list.Items.Count == 1 && w._currentId == d && w._text.Text == "unsaved", $"{w._folder}, {w._list.Items.Count} rows");
        yield return ("renaming the viewed folder keeps it in view", w.ChangeFolder("폰 폴더", "업무") && w._folder == "업무" && notes.Get(d)!.Folder == "업무" && w._list.Items.Count == 1 && w._text.Text == "unsaved", $"{w._folder}");
        w.DeleteAll(); Settle();
        yield return ("deleting all in a folder takes only the listed notes and says so", notes.List().Count == 3 && notes.Get(d)!.Deleted && asked.Contains("폴더: 업무") && asked.Contains("보이지 않는 메모 3개"), asked);
        yield return ("an emptied folder of this device stays", folders.List().SequenceEqual(["업무"]) && w._list.Items.Count == 0 && w._currentId is null, string.Join(",", folders.List()));
        w.RestoreDeleted(); Settle();
        yield return ("and its notes come back into it", notes.Get(d) is { Deleted: false, Folder: "업무", Content: "unsaved" } && w._folder is null, $"{notes.List().Count} notes");
        Go(a.Id); Row(b.Id)!.IsSelected = true; Settle();
        w.MoveTo(w.SelectedIds(), "업무"); Settle();
        yield return ("several notes move at once", notes.List().Count(n => n.Folder == "업무") == 3 && w.SelectedIds().Count == 2 && w._noteFolderText.Text.StartsWith("업무", StringComparison.Ordinal), w._noteFolderText.Text);
        var menu = w.FolderMenu([a.Id, b.Id]).Items.OfType<MenuItem>().ToList();
        Go(c1.Id);
        menu[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Settle();
        yield return ("the folder menu moves the notes it was opened for", menu.Select(m => (string)m.Header).SequenceEqual(["폴더 없음", "업무", "새 폴더…"]) && notes.Get(a.Id)!.Folder is null && notes.Get(b.Id)!.Folder is null, string.Join(",", menu.Select(m => m.Header)));
        w.MoveTo([a.Id, b.Id], "업무");
        yield return ("renaming and removing need a folder in view", !((MenuItem)w.ManageMenu().Items[1]!).IsEnabled, "");
        w.ViewFolder("업무"); Settle();
        yield return ("removing a folder keeps its notes and shows all", w.ChangeFolder("업무", null) && w._folder is null && notes.List().Count == 4 && notes.List().All(n => n.Folder is null) && w._list.Items.Count == 4, $"{notes.List().Count} notes");

        // a long title must not push the pin out of the list
        notes.Update(b.Id, new string('가', 80), new string('나', 300)); w.RefreshFromExternal(); w.UpdateLayout();
        var pin = ((DockPanel)Row(b.Id)!.Content).Children.OfType<ToggleButton>().Single();
        double pinRight = pin.TranslatePoint(new System.Windows.Point(pin.ActualWidth, 0), w._list).X;
        yield return ("the pin of a long note is inside the list", pinRight > 0 && pinRight <= w._list.ActualWidth, $"{pinRight:0} of {w._list.ActualWidth:0}");

        // another order: by dragging, with the keyboard, in a filtered list; never an edit of a note
        double Low(string id) => w.RowOf(id)!.TranslatePoint(new System.Windows.Point(0, w.RowOf(id)!.ActualHeight * 0.75), w._list).Y;      // in the lower half of the row
        (string, bool, string) Listing(string name, params string[] ids) => (name, w.Listed().SequenceEqual(ids) && order.List().Select(n => n.Id).SequenceEqual(ids), string.Join(",", w.Listed().Select(i => notes.Get(i)!.Title.Ellipsize(6))));
        var o = w.Listed();
        var untouched = notes.List();
        w.SelectOnly(o[0]); w._text.Text = "typed before dragging"; Settle();
        w._press = (o[0], default, false); w.DragTo(Low(o[2]));
        yield return ("while dragging a line shows the place", w._dropLine.IsVisible && Math.Abs(w._dropLine.Margin.Top + 1.5 - w.RowOf(o[3])!.TranslatePoint(default, w._list).Y) <= 3, $"line at {w._dropLine.Margin.Top:0}");
        w.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w)!, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        yield return Listing("Esc drops nothing", [.. o]);
        yield return ("and takes the line away", !w._dropLine.IsVisible && w._press is null && !w._scroll.IsEnabled, "");
        w.DropAt(Low(o[2])); Settle();
        yield return Listing("a note goes where it was dropped", o[1], o[2], o[0], o[3]);
        yield return ("moving edits nothing and keeps the unsaved text", notes.List().SequenceEqual(untouched) && w._currentId == o[0] && w._text.Text == "typed before dragging", $"'{w._text.Text}'");
        w.SelectOnly(o[1]); w.RowOf(o[3])!.IsSelected = true; Settle();
        w.DropAt(Low(o[2])); Settle();
        yield return Listing("several selected ones go together and stay selected", o[2], o[1], o[3], o[0]);
        w.MoveByKey(up: true); w.MoveByKey(up: true); Settle();
        yield return Listing("Alt+Up stops at the top", o[1], o[3], o[2], o[0]);
        w.MoveByKey(up: false); Settle();
        yield return Listing("Alt+Down", o[2], o[1], o[3], o[0]);
        yield return ("both are still selected", w.SelectedIds().Order().SequenceEqual(new[] { o[1], o[3] }.Order()), $"{w.SelectedIds().Count} selected");
        notes.SetFolder([o[2], o[0]], "업무"); w.ViewFolder("업무"); w.SelectOnly(o[0]);
        w.MoveByKey(up: true); w.ViewFolder(null); Settle();
        yield return Listing("in a folder only its notes change places", o[0], o[1], o[3], o[2]);
        notes.Update(o[2], "edited", "elsewhere"); w.RefreshFromExternal(); Settle();
        yield return Listing("an edited note keeps its place", o[0], o[1], o[3], o[2]);

        // a long list: it scrolls at its edges, and opening a note from the calendar brings it into view
        var many = Enumerable.Range(1, 40).Select(i => notes.Add($"{i}", "").Id).ToList();
        w.RefreshFromExternal(); w.SelectOnly(many[^1]); Settle();
        bool InView(string id) => VisualTreeHelper.GetParent(w.RowOf(id)!) is not null && w.RowOf(id)!.TranslatePoint(default, w._list).Y is var y && y >= 0 && y + w.RowOf(id)!.ActualHeight <= w._list.ActualHeight;
        for (int i = 0; i < 60; i++) { w.ScrollAtEdge(w._list.ActualHeight); w._list.UpdateLayout(); }
        yield return ("dragging at the edge scrolls to the end", InView(o[2]) && w.DropSpot(w._list.ActualHeight).At == 44, $"{w.DropSpot(w._list.ActualHeight).At}");
        w.DropAt(w._list.ActualHeight); Settle();
        yield return ("a drop there puts the note last, in view and with the focus", w.Listed()[^1] == many[^1] && InView(many[^1]), "");
        w._text.Text = "typed in the long list"; w.ViewFolder("업무"); w._filter.Text = "없는 말"; Settle();
        w.ShowNote(many[20]); Settle();
        yield return ("a note opened from the calendar is selected and in view, whatever was listed", w._currentId == many[20] && w.SelectedIds().SequenceEqual([many[20]]) && InView(many[20]) && w._folder is null && w._filter.Text == "" && notes.Get(many[^1])!.Content == "typed in the long list", $"'{w._title.Text}'");
        notes.SoftDelete(many); w.RefreshFromExternal(); Settle();

        // every button says what it does, and all are above the list and the text
        var root = (FrameworkElement)w.Content;
        var mute = Descendants(root).OfType<ButtonBase>().Where(x => x.TemplatedParent is null && (AutomationProperties.GetName(x).Length == 0 || x.ToolTip is null || !ToolTipService.GetShowOnDisabled(x))).ToList();
        yield return ("every button has a name and a tooltip", mute.Count == 0, string.Join(",", mute.Select(x => AutomationProperties.GetName(x))));

        // the smallest window: no button over another or outside
        (w.Width, w.Height) = (w.MinWidth, w.MinHeight); Settle(); w.UpdateLayout();
        var spots = Descendants(root).OfType<Button>().Where(x => x.IsVisible).Select(x => (Name: AutomationProperties.GetName(x), Box: x.TransformToAncestor(root).TransformBounds(new Rect(x.RenderSize)))).ToList();
        var bad = spots.Where((x, i) => !new Rect(root.RenderSize).Contains(x.Box) || spots.Skip(i + 1).Any(y => Rect.Intersect(x.Box, y.Box) is { IsEmpty: false, Width: > 0.5, Height: > 0.5 })).Select(x => x.Name).ToList();
        yield return ("buttons fit the smallest window", spots.Count == 10 && bad.Count == 0 && w._list.ActualHeight >= 60, $"{spots.Count} buttons, bad: {string.Join(",", bad)}, list {w._list.ActualHeight:0}");
        double contents = Math.Min(w._list.TranslatePoint(default, root).Y, w._text.TranslatePoint(default, root).Y);
        yield return ("no button is below the list or the text", spots.All(x => x.Box.Bottom <= contents), "");

        w.RefreshFromExternal(); Go(a.Id);
        w._text.Text = "last words";
        w.Close();
        yield return Stored("closing the window saves the edit", "phone title", "last words");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject d) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(d)).Select(i => VisualTreeHelper.GetChild(d, i)).SelectMany(c => Descendants(c).Prepend(c));

    private NotesWindow(NoteRepository notes, HistoryRepository history, NoteFolders folders, NoteOrder order, NotesSyncHost? sync)
    {
        _notes = notes; _history = history; _folders = folders; _order = order; _sync = sync;
        _confirm = (text, title) => MessageBox.Show(this, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        ModernUi.ConfigureWindow(this, "M-DeskCal 메모", 780, 600, topmost: false);
        ModernUi.ApplyFlatComboBoxStyle(Resources);
        MinWidth = 580; MinHeight = 480;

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

        AutomationProperties.SetName(_view, "볼 폴더");
        AutomationProperties.SetName(_filter, "메모 검색");
        AutomationProperties.SetName(_list, "메모 목록");
        var manage = ModernUi.AsIcon(ModernUi.SecondaryBtn("", (s, _) => OpenMenu((Button)s, ManageMenu())), ModernUi.Icons.Folder, "폴더 관리",
            "폴더 관리: 새 폴더, 이름 바꾸기, 삭제\n(동기화 설정의 '메모 폴더'와는 다릅니다)");
        manage.Margin = new Thickness(6, 0, 0, 0);
        var viewRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(manage, Dock.Right);
        viewRow.Children.Add(manage); viewRow.Children.Add(_view);

        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);      // long titles end in "…" and the pins stay in view
        // what the buttons act on is under them: the list on the left, the open note on the right
        var add = ModernUi.AsIcon(ModernUi.PrimaryBtn("", (_, _) => NewNote()), ModernUi.Icons.Plus, "새 메모", "새 메모");
        _move = ModernUi.AsIcon(ModernUi.SecondaryBtn("", (s, _) => OpenMenu((Button)s, FolderMenu(SelectedIds()))), ModernUi.Icons.FolderMove, "폴더 이동", "선택한 메모를 다른 폴더로 이동");
        _deleteSelected = ModernUi.AsIcon(ModernUi.SecondaryBtn("", (_, _) => DeleteSelected()), ModernUi.Icons.Trash, "선택 삭제", "선택한 메모 삭제 (Delete)");
        var restore = ModernUi.AsIcon(ModernUi.SecondaryBtn("", (_, _) => RestoreDeleted()), ModernUi.Icons.TrashRestore, "삭제한 메모 되살리기", "삭제한 메모 되살리기");
        _deleteAll = ModernUi.AsIcon(ModernUi.DangerBtn("", (_, _) => DeleteAll()), ModernUi.Icons.ListClear, "전체 삭제", "전체 삭제: 지금 목록에 보이는 메모 모두");
        _deleteAll.Margin = default;
        _deleteAll.HorizontalAlignment = HorizontalAlignment.Right;      // away from the other buttons
        var listTools = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var b in new[] { add, _move, _deleteSelected, restore, _deleteAll }) listTools.Children.Add(b);

        var left = new DockPanel { Margin = new Thickness(0, 0, 12, 0), Width = 240 };
        foreach (var e in new UIElement[] { listTools, viewRow, filterWrap }) { DockPanel.SetDock(e, Dock.Top); left.Children.Add(e); }
        DockPanel.SetDock(_count, Dock.Bottom);
        left.Children.Add(_count);
        _listHost.Children.Add(_list); _listHost.Children.Add(_dropLine);
        left.Children.Add(_listHost);

        var top = new DockPanel();
        var titleWrap = WithPlaceholder(_title, "제목");
        DockPanel.SetDock(_pin, Dock.Right);
        _pin.Margin = new Thickness(8, 0, 0, 0);
        top.Children.Add(_pin); top.Children.Add(titleWrap);

        _noteFolder = ModernUi.SecondaryBtn("", (s, _) => OpenMenu((Button)s, FolderMenu([_currentId!], check: true)));
        _noteFolder.Content = _noteFolderText;
        _noteFolder.ToolTip = "이 메모를 담을 폴더";
        ToolTipService.SetShowOnDisabled(_noteFolder, true);
        _noteFolder.Padding = new Thickness(10, 6, 10, 6); _noteFolder.MaxWidth = 170; _noteFolder.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(_color, "메모 색");
        var save = ModernUi.AsIcon(ModernUi.SecondaryBtn("", (_, _) => SaveCurrent(announce: true)), ModernUi.Icons.Save, "저장", "저장 (Ctrl+S)");
        var past = ModernUi.AsIcon(ModernUi.SecondaryBtn("", (_, _) => ShowHistory()), ModernUi.Icons.History, "이력 보기", "이 메모의 이력 보기");
        save.Margin = new Thickness(8, 0, 6, 0); past.Margin = default;
        var noteTools = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var e in new UIElement[] { past, save, _color }) { DockPanel.SetDock(e, Dock.Right); noteTools.Children.Add(e); }
        noteTools.Children.Add(_noteFolder);

        var textWrap = WithPlaceholder(_text, "내용을 입력하세요…", new Thickness(11, 9, 11, 0), VerticalAlignment.Top);
        textWrap.Margin = new Thickness(0, 8, 0, 0);

        var right = new DockPanel();
        foreach (var e in new UIElement[] { noteTools, top }) { DockPanel.SetDock(e, Dock.Top); right.Children.Add(e); }
        DockPanel.SetDock(_status, Dock.Bottom);
        right.Children.Add(_status);
        right.Children.Add(textWrap);

        var body = new DockPanel { Margin = new Thickness(16, 14, 16, 14) };
        DockPanel.SetDock(left, Dock.Left);
        body.Children.Add(left); body.Children.Add(right);

        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerRight.Children.Add(_syncNote);
        headerRight.Children.Add(_syncBtn);
        var header = ModernUi.Header(ModernUi.Icons.StickyNote, "메모", "날짜와 상관없이 적어두는 노트 · Git 동기화로 휴대폰 메모 앱(M-MobileMemo)과 연동", right: headerRight);
        var root = new DockPanel { Background = ModernUi.BgBrush };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(body);
        Content = root;
        if (_sync?.IsRunning() == true) SetSyncRunning(true);

        _filter.TextChanged += (_, _) => Reload();
        _view.SelectionChanged += (_, _) => { if (!_loading) ViewFolder((_view.SelectedItem as ComboBoxItem)?.Tag as string); };
        _list.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            UpdateButtons();
            if (_currentId is not null && SelectedIds().Contains(_currentId)) return;      // others were added or taken away: the editor keeps its note
            SaveCurrent(reload: false);     // reloading here would put the selection back on the note being left
            LoadSelected();
        };
        _list.KeyDown += (_, e) => { if (e.Key == Key.Delete) { e.Handled = true; DeleteSelected(); } };
        HookOrder();
        _color.SelectionChanged += (_, _) =>
        {
            if (_loading || _currentId is null) return;
            _notes.SetColor(_currentId, (_color.SelectedItem as ComboBoxItem)?.Tag as string);
            Reload();
        };
        _pin.Click += (_, _) => { if (_currentId is not null) SetPinned(_currentId, _pin.IsChecked == true); };
        Closing += (_, _) => SaveCurrent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; SaveCurrent(announce: true); }
            else if (e.Key == Key.Escape && _press is not null) { e.Handled = true; EndDrag(); }
        };

        Reload();
        LoadSelectedOrFirst();
    }

    /// <summary>Asks before deleting: the text, the title of the dialog, and whether the user agreed (cancel is the default button).</summary>
    private Func<string, string, bool> _confirm;

    /// <summary>Buttons side by side that go on to the next line when the window is narrow.</summary>
    private static WrapPanel ButtonRow(params Button[] buttons)
    {
        var row = new WrapPanel();
        foreach (var b in buttons) { b.Margin = new Thickness(0, 8, 8, 0); row.Children.Add(b); }
        return row;
    }

    private Button BuildSyncButton()
    {
        var btn = ModernUi.AsIcon(ModernUi.SecondaryBtn("", (_, _) => _ = RunSyncAsync()), ModernUi.Icons.Sync, "저장소와 동기화", "저장소와 동기화 (우클릭: 동기화 설정)");
        btn.Content = _syncIcon;      // the one that turns
        btn.Margin = default;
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
        Reload();
    }

    // ---- folders ----------------------------------------------------------------------

    /// <summary>List only this folder's notes; null = all. As with the search, the note in the editor stays there.</summary>
    private void ViewFolder(string? folder) { _folder = folder; Reload(); }

    private void MoveTo(IReadOnlyList<string> ids, string? folder)
    {
        _notes.SetFolder(ids, folder);
        Reload();
    }

    /// <summary>Rename a folder or (null) remove it; a view of it follows the new name or goes back to all notes.</summary>
    private bool ChangeFolder(string name, string? newName)
    {
        if (!_folders.Change(name, newName)) return false;
        if (_folder == name) _folder = newName is null ? null : NoteFolders.Clean(newName);
        Reload();
        return true;
    }

    private static void OpenMenu(Button button, ContextMenu menu)
    {
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu ManageMenu()
    {
        var menu = ModernUi.CreateModernContextMenu();
        menu.Items.Add(ModernUi.MenuEntry("새 폴더…", ModernUi.Icons.Plus, () =>
        {
            if (AskName("새 폴더", "만들기", "", _folders.Add) is { } name) ViewFolder(name);
        }));
        // a viewed folder may be gone (another device took its last note away)
        string? folder = _folder is not null && _folders.List().Contains(_folder) ? _folder : null;
        var rename = ModernUi.MenuEntry("이름 바꾸기…", ModernUi.Icons.Edit, () => AskName("이름 바꾸기", "바꾸기", folder!, n => ChangeFolder(folder!, n)));
        var delete = ModernUi.MenuEntry("폴더 삭제…", ModernUi.Icons.Trash, () =>
        {
            if (_confirm($"'{folder}' 폴더를 지울까요?\n\n안의 메모는 지워지지 않고 '폴더 없음'이 됩니다.", "폴더 삭제")) ChangeFolder(folder!, null);
        }, isDanger: true);
        foreach (var m in new[] { rename, delete })
        {
            if (folder is null) { m.IsEnabled = false; m.Opacity = 0.45; m.ToolTip = "위 목록에서 폴더를 먼저 고르세요"; ToolTipService.SetShowOnDisabled(m, true); }
            menu.Items.Add(m);
        }
        return menu;
    }

    /// <summary>The folders these notes can move to, with "none" and a new one. A sync may change the selection meanwhile, not the notes that move.</summary>
    // shortcut: the menu does not scroll, so some 25 folders fit on a screen; give the menu's template a ScrollViewer if someone has more
    private ContextMenu FolderMenu(IReadOnlyList<string> ids, bool check = false)
    {
        string? current = check ? _notes.Get(ids[0])?.Folder : null;
        var menu = ModernUi.CreateModernContextMenu();
        menu.Items.Add(ModernUi.MenuEntry("폴더 없음", null, () => MoveTo(ids, null), check && current is null));
        foreach (string f in _folders.List()) menu.Items.Add(ModernUi.MenuEntry(f, null, () => MoveTo(ids, f), check && f == current));
        menu.Items.Add(ModernUi.MenuDivider());
        menu.Items.Add(ModernUi.MenuEntry("새 폴더…", ModernUi.Icons.Plus, () =>
        {
            // as on the phone, typing the name of a folder that is there chooses it
            if (AskName("새 폴더", "만들기", "", n => _folders.Add(n) || _folders.List().Contains(NoteFolders.Clean(n))) is { } name) MoveTo(ids, name);
        }));
        return menu;
    }

    /// <summary>Ask for a folder's name until <paramref name="accept"/> takes it.</summary>
    /// <returns>The accepted name, or null when the user cancelled.</returns>
    private string? AskName(string title, string ok, string initial, Func<string, bool> accept)
    {
        var win = NameDialog(title, ok, initial, accept, out var box);
        win.Owner = this; win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        return win.ShowDialog() == true ? NoteFolders.Clean(box.Text) : null;
    }

    private static Window NameDialog(string title, string ok, string initial, Func<string, bool> accept, out TextBox box)
    {
        var win = Dlg.Create(title, 360, 200, topmost: false);
        win.ResizeMode = ResizeMode.NoResize;
        var name = box = new TextBox { Text = initial, MaxLength = NoteFolders.MaxNameLength };
        AutomationProperties.SetName(name, "폴더 이름");
        var error = new TextBlock { Foreground = ModernUi.DangerBrush, FontSize = 11.5, Margin = new Thickness(2, 5, 0, 0) };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        name.TextChanged += (_, _) => error.Text = "";
        var buttons = ButtonRow(ModernUi.PrimaryBtn(ok, (_, _) =>
        {
            if (accept(name.Text)) win.DialogResult = true;
            else error.Text = "이름이 비었거나 이미 있는 폴더입니다.";
        }, isDefault: true), ModernUi.SecondaryBtn("취소", (_, _) => { }, isCancel: true));
        var panel = new StackPanel();
        foreach (var e in new UIElement[] { ModernUi.FieldLabel("폴더 이름"), name, error, buttons }) panel.Children.Add(e);
        win.Content = new Border { Background = ModernUi.BgBrush, Padding = new Thickness(16), Child = panel };
        win.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        return win;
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
        ToolTipService.SetShowOnDisabled(btn, true);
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

    /// <summary>Selected rows stay plainly coloured while the focus is on a button: "선택 삭제" takes them.</summary>
    private static readonly ControlTemplate RowTemplate = MakeRowTemplate();

    private static ControlTemplate MakeRowTemplate()
    {
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(System.Windows.Controls.Control.PaddingProperty));
        bd.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var tpl = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = bd };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, ModernUi.HoverBrush, "bd"));
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, ModernUi.AccentSoftBrush, "bd"));
        selected.Setters.Add(new Setter(Border.BorderBrushProperty, ModernUi.AccentBorderBrush, "bd"));
        tpl.Triggers.Add(hover); tpl.Triggers.Add(selected);
        return tpl;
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
        Reload();
        if (hasUnsaved) return;
        if (_currentId is not null && _notes.Get(_currentId) is { Deleted: false } current)
            Load(current);
        else LoadSelectedOrFirst();
    }

    private IReadOnlyList<string> SelectedIds() => [.. _list.SelectedItems.OfType<ListBoxItem>().Select(i => ((Note)i.Tag).Id)];

    /// <summary>Fill the list again and select these notes; without any, those that were selected and the one in the editor.</summary>
    private void Reload(params IReadOnlyCollection<string> select)
    {
        _loading = true;
        if (select.Count == 0) select = _currentId is null ? SelectedIds() : [.. SelectedIds(), _currentId];
        string q = _filter.Text.Trim();
        var all = _order.List();
        FillFolders(all);
        if (all.FirstOrDefault(n => n.Id == _currentId) is { } current) { _pin.IsChecked = current.Pinned; ShowNoteFolder(current.Folder); }
        _list.Items.Clear();
        foreach (var n in all.Where(n => (_folder is null || n.Folder == _folder) && (q.Length == 0 || (n.Title + "\n" + n.Content).Contains(q, StringComparison.OrdinalIgnoreCase))))
        {
            var item = new ListBoxItem { Template = RowTemplate };
            SetRow(item, n);
            _list.Items.Add(item);
            if (select.Contains(n.Id)) item.IsSelected = true;
        }
        _loading = false;
        UpdateButtons();
    }

    /// <summary>The folders to view, with how many notes each holds. The one in view stays listed even when a sync took its last note away.</summary>
    private void FillFolders(IReadOnlyList<Note> all)
    {
        var folders = _folders.List().ToList();
        if (_folder is not null && !folders.Contains(_folder)) folders.Add(_folder);
        List<(string? Folder, string Text)> items = [(null, $"전체 ({all.Count})"), .. folders.Select(f => ((string?)f, $"{f} ({all.Count(n => n.Folder == f)})"))];
        if (!_view.Items.OfType<ComboBoxItem>().Select(i => (string)i.Content).SequenceEqual(items.Select(i => i.Text)))      // unchanged: an open list stays open
        {
            _view.Items.Clear();
            foreach (var (folder, text) in items) _view.Items.Add(new ComboBoxItem { Content = text, Tag = folder });
        }
        _view.SelectedIndex = items.FindIndex(i => i.Folder == _folder);
    }

    // ---- the order of the list ---------------------------------------------------------

    private readonly Grid _listHost = new();
    private readonly Border _dropLine = new() { Height = 3, CornerRadius = new CornerRadius(1.5), Background = ModernUi.AccentBrush, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private (string Id, System.Windows.Point At, bool Several)? _press;      // the row the mouse went down on; Several = one of several selected ones
    private bool _dragging;

    private void HookOrder()
    {
        _listHost.PreviewMouseLeftButtonDown += (_, e) =>
        {
            // with Ctrl or Shift a click only selects
            if (Keyboard.Modifiers != ModifierKeys.None || Above<ToggleButton>(e.OriginalSource) is not null || Above<ListBoxItem>(e.OriginalSource) is not { } row) return;
            _press = (((Note)row.Tag).Id, e.GetPosition(_list), row.IsSelected && _list.SelectedItems.Count > 1);
            if (_press is not { Several: true }) return;
            e.Handled = true;      // the list would select this one only: not before it is clear that this is no drag
            row.Focus();
            _listHost.CaptureMouse();
        };
        // on a click the list takes the mouse and selects every row it is moved over: take it from the list
        _listHost.AddHandler(MouseDownEvent, new MouseButtonEventHandler((_, _) => { if (_press is not null) _listHost.CaptureMouse(); }), handledEventsToo: true);
        _listHost.MouseMove += (_, e) =>
        {
            if (_press is not { } press) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
            var at = e.GetPosition(_list);
            if (!_dragging && Math.Abs(at.X - press.At.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(at.Y - press.At.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _scroll.Start();
            DragTo(at.Y);
        };
        _listHost.MouseLeftButtonUp += (_, e) =>
        {
            if (_press is not { } press) return;
            if (_dragging) DropAt(e.GetPosition(_list).Y);
            else
            {
                EndDrag();
                if (press.Several) SelectOnly(press.Id);
            }
        };
        _listHost.LostMouseCapture += (_, e) => { if (e.OriginalSource == _listHost) EndDrag(); };
        _scroll.Tick += (_, _) =>
        {
            double y = Mouse.GetPosition(_list).Y;
            ScrollAtEdge(y);
            DragTo(y);
        };
        _list.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.System || e.SystemKey is not (Key.Up or Key.Down) || Keyboard.Modifiers != ModifierKeys.Alt) return;
            e.Handled = true;
            MoveByKey(up: e.SystemKey == Key.Up);
        };
    }

    private static T? Above<T>(object? source) where T : DependencyObject
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T found) return found;
        return null;
    }

    /// <summary>The selected notes are being dragged at this height of the list: show where they would go.</summary>
    private void DragTo(double y)
    {
        _dragging = true;
        _dropLine.Margin = new Thickness(6, Math.Clamp(DropSpot(y).Line - 1.5, 0, Math.Max(0, _list.ActualHeight - _dropLine.Height)), 6, 0);
        _dropLine.Visibility = Visibility.Visible;
    }

    private void DropAt(double y)
    {
        string? id = _press?.Id;
        EndDrag();
        MoveNotes(DropSpot(y).At, id);
    }

    private void EndDrag()
    {
        _press = null; _dragging = false;
        _scroll.Stop();
        _dropLine.Visibility = Visibility.Collapsed;
        _listHost.ReleaseMouseCapture();
    }

    private void ScrollAtEdge(double y)
    {
        const double edge = 24;
        var view = Descendants(_list).OfType<ScrollViewer>().First();
        if (y < edge) view.LineUp();
        else if (y > _list.ActualHeight - edge) view.LineDown();
    }

    /// <summary>Where a drop at this height goes: before the row with this number, and how far down the list that is.</summary>
    private (int At, double Line) DropSpot(double y)
    {
        y = Math.Clamp(y, 0, _list.ActualHeight);
        var spot = (At: 0, Line: 0.0);
        for (int i = 0; i < _list.Items.Count; i++)
        {
            var row = (ListBoxItem)_list.Items[i]!;
            if (VisualTreeHelper.GetParent(row) is null) continue;      // scrolled far out of view: the list has no place for it now
            double top = row.TranslatePoint(default, _list).Y;
            if (y < top + row.ActualHeight / 2) return (i, top);
            spot = (i + 1, top + row.ActualHeight);
        }
        return spot;
    }

    private void MoveByKey(bool up)
    {
        var selected = SelectedIds();
        var places = Listed().Select((id, i) => (Id: id, At: i)).Where(x => selected.Contains(x.Id)).ToList();
        if (places.Count > 0) MoveNotes(up ? places[0].At - 1 : places[^1].At + 2, (up ? places[0] : places[^1]).Id);
    }

    /// <summary>Put the selected notes before this row, and the focus on one of them. The notes themselves do not change.</summary>
    private void MoveNotes(int at, string? focus)
    {
        if (_order.Move(Listed(), SelectedIds(), at)) Reload();
        if (focus is not null) GoToRow(focus);
    }

    private List<string> Listed() => [.. _list.Items.OfType<ListBoxItem>().Select(i => ((Note)i.Tag).Id)];

    private ListBoxItem? RowOf(string id) => _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => ((Note)i.Tag).Id == id);

    private void GoToRow(string id)
    {
        if (RowOf(id) is not { } row) return;
        _list.ScrollIntoView(row);
        _list.UpdateLayout();
        row.Focus();
    }

    /// <summary>As a click on its row: what was typed in the note being left is saved, this one opens.</summary>
    private void SelectOnly(string id)
    {
        if (RowOf(id) is not { } row) return;
        _loading = true;
        _list.UnselectAll();
        _loading = false;
        _list.SelectedItem = row;
        GoToRow(id);
    }

    /// <summary>Open this note; when the folder in view or the search leaves it out, go back to all notes.</summary>
    private void ShowNote(string id)
    {
        if (_notes.Get(id) is not { Deleted: false }) return;
        if (RowOf(id) is null)
        {
            _folder = null;
            _filter.Text = "";
            Reload();
        }
        SelectOnly(id);
    }

    private void ShowNoteFolder(string? folder)
    {
        _noteFolderText.Text = (folder ?? "폴더 없음") + " ▾";
        AutomationProperties.SetName(_noteFolder, "이 메모의 폴더: " + (folder ?? "없음"));
    }

    private void UpdateButtons()
    {
        int selected = _list.SelectedItems.Count, listed = _list.Items.Count;
        _move.IsEnabled = _deleteSelected.IsEnabled = selected > 0;
        _deleteAll.IsEnabled = listed > 0;
        _count.Text = selected > 1 ? $"{listed}개 중 {selected}개 선택" : listed == 0 ? "메모 없음" : $"{listed}개 · Ctrl·Shift+클릭으로 여러 개 선택";
    }

    private void SetRow(ListBoxItem item, Note n)
    {
        (item.Content, item.Tag) = (Row(n), n);
        AutomationProperties.SetName(item, n.Title.Length > 0 ? n.Title : "(제목 없음)");
    }

    private void LoadSelected() =>
        Load(_list.SelectedItem is ListBoxItem { Tag: Note n } && _notes.Get(n.Id) is { Deleted: false } stored ? stored : null);      // the row may be older than the database

    /// <summary>Put a listed note in the editor in place of one that is gone; what was typed there is not saved.</summary>
    private void LoadSelectedOrFirst()
    {
        _loading = true;
        if (_list.SelectedItem is null && _list.Items.Count > 0) _list.SelectedIndex = 0;
        LoadSelected();
        UpdateButtons();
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
        _title.IsEnabled = _text.IsEnabled = _color.IsEnabled = _pin.IsEnabled = _noteFolder.IsEnabled = n is not null;
        ShowNoteFolder(n?.Folder);
        _pin.IsChecked = n?.Pinned ?? false;
        _color.SelectedIndex = Math.Max(0, _color.Items.OfType<ComboBoxItem>().ToList().FindIndex(i => string.Equals(i.Tag as string, n?.Color, StringComparison.OrdinalIgnoreCase)) + 1);
        _status.Text = n is null ? "메모를 고르거나 왼쪽 위의 + 를 누르세요." : "";
        _loading = false;
    }

    private void SaveCurrent(bool announce = false, bool reload = true)
    {
        if (_currentId is null) return;
        bool titleEdited = _title.Text != _loadedTitle, textEdited = _text.Text != _loadedText;
        if (!titleEdited && !textEdited) { if (announce) _status.Text = "변경 사항 없음"; return; }
        if (_notes.Get(_currentId) is not { } stored) return;
        if (stored.Deleted) _notes.Undelete(_currentId);      // deleted on another device meanwhile: a note being edited is kept, as in a sync
        // the part not edited here may have changed meanwhile (sync): take the stored one, not what was loaded earlier
        if (!titleEdited) _title.Text = stored.Title;
        if (!textEdited) _text.Text = stored.Content;
        _notes.Update(_currentId, titleEdited ? _title.Text.Trim() : stored.Title, _text.Text);
        _loadedTitle = _title.Text; _loadedText = _text.Text;
        _status.Text = "저장됨 " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (reload) Reload();
        else if (_list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is Note n && n.Id == _currentId) is { } item && _notes.Get(_currentId) is { } saved)
            SetRow(item, saved);
    }

    private void NewNote()
    {
        SaveCurrent();
        _filter.Text = "";
        var n = _notes.Add("", "");
        _notes.SetFolder(n.Id, _folder);
        Reload(n.Id);
        Load(_notes.Get(n.Id));
        _title.Focus();
    }

    private const string DeleteNote = "\n\n'삭제한 메모 되살리기'로 되돌릴 수 있습니다(앱을 끄기 전까지).\n동기화를 쓰면 다른 기기에서도 지워집니다.";

    private void DeleteSelected()
    {
        SaveCurrent(reload: false);      // so that restoring brings back what was typed last, and nothing is left to save into a deleted note
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        string what = ids.Count > 1 ? $"선택한 메모 {ids.Count}개를" : $"'{(_notes.Get(ids[0])?.Title is { Length: > 0 } t ? t : "(제목 없음)")}' 메모를";
        if (_confirm($"{what} 삭제할까요?{DeleteNote}", "선택 삭제")) Delete(ids);
    }

    /// <summary>Delete the notes the list shows: not those a folder or the search leaves out, which the question says.</summary>
    private void DeleteAll()
    {
        SaveCurrent(reload: false);
        var ids = Listed();
        if (ids.Count == 0) return;
        int others = _notes.List().Count(n => !ids.Contains(n.Id));
        string q = _filter.Text.Trim(), text = $"지금 목록에 보이는 메모 {ids.Count}개를 모두 삭제할까요?\n";
        if (_folder is not null) text += $"\n· 폴더: {_folder}";
        if (q.Length > 0) text += $"\n· 검색: {q}";
        text += others > 0 ? $"\n· 목록에 보이지 않는 메모 {others}개는 지우지 않습니다." : "\n· 저장된 메모 전부입니다.";
        if (_confirm(text + DeleteNote, "전체 삭제")) Delete(ids);
    }

    private void Delete(IReadOnlyList<string> ids)
    {
        var deleted = _notes.SoftDelete(ids);
        if (deleted.Count > 0) _deleted.Push(deleted);
        if (_currentId is not null && ids.Contains(_currentId)) _currentId = null;
        Reload();
        if (_currentId is null) LoadSelectedOrFirst();
        _status.Text = $"메모 {deleted.Count}개를 삭제했습니다.";
    }

    /// <summary>What was deleted here since the program started, one entry per deletion.</summary>
    private static readonly Stack<IReadOnlyList<string>> _deleted = new();

    private void RestoreDeleted()
    {
        IReadOnlyList<string> back = [];
        while (back.Count == 0 && _deleted.TryPop(out var ids)) back = _notes.Undelete(ids);      // a sync may have brought some back already
        if (back.Count == 0) { MessageBox.Show(this, "이 창에서 삭제한 메모가 없습니다.", "메모"); return; }
        SaveCurrent();
        _filter.Text = "";
        _folder = null;
        Reload(back);
        Load(_notes.Get(back[0]));
        _status.Text = $"메모 {back.Count}개를 되살렸습니다.";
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
            Reload(); Load(_notes.Get(id)); Fill();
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
