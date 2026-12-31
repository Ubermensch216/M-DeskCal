using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using DeskCal.Core;
using DeskCal.Core.Calendars;
using DeskCal.Data;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MenuItem = System.Windows.Controls.MenuItem;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using WpfBrush = System.Windows.Media.Brush;

namespace DeskCal.App;

/// <summary>The calendar board window. Geometry comes from <see cref="BoardLayout"/>; this class only draws it.</summary>
public partial class MainWindow : Window
{
    private bool _editMode;                                         // "edit position/size" mode
    private DesktopHost.RectInt _rect = new(200, 150, 640, 480);    // physical pixels; the calendar only, without the memo panel (see WindowRect)
    private uint _taskbarCreated;
    private bool _attached;

    private BoardSettings _settings = new();
    private DateOnly _anchor = DateOnly.FromDateTime(DateTime.Today);
    private DateOnly _renderedToday;

    private ItemRepository? _items;
    private readonly Dictionary<DateOnly, Border> _cells = [];
    private readonly Dictionary<DateOnly, CellVisual> _cellVisuals = [];
    private readonly List<(string EventId, DateOnly OccDate, FrameworkElement Element)> _eventRowElements = [];
    private DateOnly? _editingDay;

    private EventRepository? _events;
    private EventSeriesService? _series;
    private ReminderRepository? _reminders;
    private HashSet<string> _itemsWithReminder = [];
    private HashSet<string> _eventsWithReminder = [];

    /// <summary>Raised when reminders were added, changed or removed, so the scheduler can re-arm its timer.</summary>
    internal event Action? RemindersChanged;
    internal event Action? DataChanged;

    internal static readonly (string Name, string? Hex)[] Palette =
    [
        ("기본", null), ("빨강", "#FF6B6B"), ("주황", "#FFA94D"), ("노랑", "#FFE066"),
        ("초록", "#69DB7C"), ("파랑", "#74C0FC"), ("보라", "#B197FC"),
    ];

    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets, Segoe UI Symbol");
    private static readonly DropShadowEffect FrameShadow = CreateFrameShadow();

    private static DropShadowEffect CreateFrameShadow()
    {
        var effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.55, Color = Colors.Black };
        effect.Freeze();
        return effect;
    }

    private BoardPalette _palette = UiColors.Palette(new BoardSettings());
    private BoardPalette? _appliedPalette;
    private double _appliedFontSize = double.NaN;
    private string? _cachedFontName;
    private FontFamily? _cachedFont;

    private FontFamily ResolveFont(string name)
    {
        if (_cachedFont is not null && _cachedFontName == name) return _cachedFont;
        _cachedFontName = name;
        return _cachedFont = new FontFamily(name);
    }

    private int _renderSuspend;
    private bool _renderPending;

    public MainWindow() : this(deferInitialRender: false) { }

    internal MainWindow(bool deferInitialRender)
    {
        InitializeComponent();
        System.Windows.DataObject.AddPastingHandler(EditorBox, EditorBox_Pasting);
        System.Windows.DataObject.AddPastingHandler(ChatPromptBox, ChatPromptBox_Pasting);
        Root.LostMouseCapture += (_, _) => { if (IsDragging) CancelDrag(); };
        SourceInitialized += (_, _) =>
        {
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            ((HwndSource)PresentationSource.FromVisual(this)!).AddHook(WndProc);
        };
        Frame.SizeChanged += (_, _) => { if (_attached && !_editMode && SkinLayer.Background is not null) UpdateNotePanel(); };     // the photo moved under the notes
        if (!deferInitialRender) Render();
    }

    /// <summary>Coalesce multiple setup calls during start-up into a single calendar render.</summary>
    internal IDisposable DeferRender()
    {
        _renderSuspend++;
        return new RenderScope(this);
    }

    private sealed class RenderScope(MainWindow owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--owner._renderSuspend == 0 && owner._renderPending)
            {
                owner._renderPending = false;
                owner.Render(followDayChange: false);
            }
        }
    }

    // ---- public surface ----------------------------------------------------

    internal BoardSettings Settings => _settings;

    internal void SetItems(ItemRepository items) { _items = items; Render(); }

    internal void SetEvents(EventRepository events, EventSeriesService series, ReminderRepository reminders)
    {
        _events = events; _series = series; _reminders = reminders;
        Render();
    }

    private KoreanDays? _calendar;
    internal void SetCalendar(KoreanDays calendar) { _calendar = calendar; Render(); }

    private CountdownRepository? _countdowns;
    private HistoryRepository? _history;
    internal void SetCountdowns(CountdownRepository countdowns) { _countdowns = countdowns; Render(); }
    internal void SetHistory(HistoryRepository history) => _history = history;

    /// <summary>Redraw after items were restored/undeleted or countdowns changed elsewhere (search window, countdown manager).</summary>
    internal void Refresh() => Render();

    // ---- memo panel -------------------------------------------------------------------
    // The window is wider than the calendar by the panel's column, so both lie on one background (colour, photo, border, shadow).
    // _rect, which is what gets saved, stays the calendar's own rectangle: the calendar never moves or resizes because of the panel.

    private NoteOrder? _notes;
    private bool _notesWindowSeen;
    private int _panelLeft, _panelRight;      // the panel's width in physical pixels, on the side it is on

    private DesktopHost.RectInt WindowRect => new(_rect.X - _panelLeft, _rect.Y, _rect.Width + _panelLeft + _panelRight, _rect.Height);

    internal void SetNotes(NoteOrder notes) { _notes = notes; notes.Changed += UpdateNotePanel; UpdateNotePanel(); }

    /// <summary>Re-read the memos for the panel. Like everything the user wrote, they are not shown while the content is locked.</summary>
    private void UpdateNotePanel()
    {
        if (_notes is null) return;
        Notes.SetNotes(_contentHidden ? [] : _notes.List().Where(NotePanel.Shows).ToList(), _settings, BehindNotes());
        LayoutNotePanel();
    }

    private (WpfBrush? Photo, double SkinShade, double BgOpacity, Rgb Panel, bool IsLight, int W, int H, int Col, int NoteW)? _behindNotesKey;
    private Rgb _behindNotesValue;

    /// <summary>What the memo panel's background looks like, for choosing the ink of notes one can see through.</summary>
    private Rgb BehindNotes()
    {
        var s = _settings;
        // shortcut: the wallpaper is taken to be dark under light calendar text and light under dark text, as that is how the text is chosen; read it if that is not enough
        var wallpaper = _palette.IsLight ? new Rgb(0xD8, 0xD8, 0xD8) : new Rgb(0x30, 0x30, 0x30);
        var seen = _palette.Panel.Over(wallpaper, s.BackgroundOpacity);
        double w = Frame.ActualWidth, h = Frame.ActualHeight;
        if (SkinLayer.Background is not { } photo || w < 1 || h < 1) return seen;

        double noteWidth = Notes.Width > 0 ? Notes.Width : NotePanelView.FullWidth;
        var key = ((WpfBrush?)photo, _skinShade, s.BackgroundOpacity, _palette.Panel, _palette.IsLight,
            (int)Math.Round(w), (int)Math.Round(h), Grid.GetColumn(Notes), (int)Math.Round(noteWidth));
        if (_behindNotesKey == key) return _behindNotesValue;

        // the photo in a few pixels, of which the panel's columns count
        const int cols = 32, rows = 16;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(cols / w, rows / h));
            dc.DrawRectangle(photo, null, new Rect(0, 0, w, h));
        }
        var small = new System.Windows.Media.Imaging.RenderTargetBitmap(cols, rows, 96, 96, PixelFormats.Pbgra32);
        small.Render(dv);
        var px = new byte[cols * rows * 4];
        small.CopyPixels(px, cols * 4, 0);
        int n = Math.Clamp((int)Math.Round(cols * noteWidth / w), 1, cols), first = Grid.GetColumn(Notes) == 0 ? 0 : cols - n;
        double Average(int channel) => Enumerable.Range(0, rows).SelectMany(y => Enumerable.Range(first, n).Select(x => (double)px[(y * cols + x) * 4 + channel])).Average();
        double alpha = Average(3) / 255;
        if (alpha == 0) return seen;         // beside a photo that does not fill the background
        byte Channel(int c) => (byte)Math.Min(255, Average(c) / alpha);
        var result = _palette.Panel.Over(new Rgb(Channel(2), Channel(1), Channel(0)).Over(seen, alpha * s.BackgroundOpacity), _skinShade);
        _behindNotesKey = key;
        _behindNotesValue = result;
        return result;
    }

    /// <summary>Widen the window for the memo panel, or take it away when it has nothing to show or no room. Not in edit mode, while the user holds the window.</summary>
    private void LayoutNotePanel()
    {
        if (!_attached || _editMode || !IsVisible) return;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        PixelRect? place = null;
        if (Notes.HasNotes)
        {
            var screens = System.Windows.Forms.Screen.AllScreens
                .Select(s => new PixelRect(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height)).ToList();
            place = NotePanel.Place(new(_rect.X, _rect.Y, _rect.Width, _rect.Height), (int)(NotePanelView.FullWidth * scale), (int)(NotePanelView.NarrowestWidth * scale), screens);
        }
        int left = place is { } l && l.X < _rect.X ? l.Width : 0, right = place is { } r && r.X > _rect.X ? r.Width : 0;
        Notes.PlaceAt(left / scale, right / scale);
        if ((left, right) == (_panelLeft, _panelRight)) return;
        (_panelLeft, _panelRight) = (left, right);
        DesktopHost.Move(this, WindowRect);
        UpdateNotePanel();       // another part of the photo is behind it now
    }

    /// <summary>The memo window saves on its own; while it is open (and once after it closes) look for changes.</summary>
    private void WatchNotesWindow()
    {
        bool open = Application.Current.Windows.OfType<NotesWindow>().Any();
        if (open || _notesWindowSeen) UpdateNotePanel(); else LayoutNotePanel();      // the monitors may have changed
        _notesWindowSeen = open;
    }

    // ---- content lock --------------------------------------------------------------

    private bool _contentHidden;

    /// <summary>True while the content lock hides everything the user wrote (day numbers and holidays stay).</summary>
    internal bool ContentHidden => _contentHidden;

    /// <summary>Set by the app: asks for the password if there is one, unhides on success, and says whether the content is now visible.</summary>
    internal Func<bool>? EnsureUnlocked { get; set; }

    internal void SetContentHidden(bool hidden)
    {
        if (_contentHidden == hidden) return;
        if (hidden) { CancelDrag(); CloseChatPromptBox(); }
        if (hidden && _editingDay is not null) CommitEditor();
        _contentHidden = hidden;
        Render();
    }

    /// <summary>False when the content is locked and the user did not unlock it: the caller must not show or change content.</summary>
    private bool Guard() => !_contentHidden || (EnsureUnlocked?.Invoke() ?? false);

    // ---- background photo ("skin") ----------------------------------------------------

    private List<string> _skinFiles = [];
    private string _skinListedFolder = "";
    private DateTime _skinListedAt;
    private string? _skinShown;
    private SkinFit _skinShownFit;
    private double _skinShownOpacity = -1;
    private Rgb _skinHardest;          // the part of the photo that is hardest to read on
    private double _skinShade;

    /// <summary>Show the current background photo (or none). Re-lists the folder every ten minutes; skips work when nothing changed.</summary>
    private void ApplySkin()
    {
        var s = _settings;
        if (string.IsNullOrEmpty(s.SkinFolder)) { ClearSkin(); return; }

        if (s.SkinFolder != _skinListedFolder || DateTime.UtcNow - _skinListedAt > TimeSpan.FromMinutes(10))
        {
            _skinFiles = SkinPicker.List(s.SkinFolder);
            _skinListedFolder = s.SkinFolder; _skinListedAt = DateTime.UtcNow;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int index = SkinPicker.Pick(_skinFiles.Count, DateTimeOffset.Now, s.SkinRotateMinutes);
            if (index < 0) { ClearSkin(); return; }
            string path = _skinFiles[index];
            if (path == _skinShown && s.SkinFit == _skinShownFit && SkinLayer.Background is not null)
            {
                if (Math.Abs(_skinShownOpacity - s.BackgroundOpacity) > 0.001) { SkinLayer.Opacity = s.BackgroundOpacity; _skinShownOpacity = s.BackgroundOpacity; }
                ShadeSkin();
                return;
            }
            var bmp = LoadPicture(path);
            if (bmp is null) { _skinFiles.RemoveAt(index); continue; }     // unreadable picture: drop it and try the next

            var brush = new ImageBrush(bmp);
            switch (s.SkinFit)
            {
                case SkinFit.Fill: brush.Stretch = Stretch.UniformToFill; break;
                case SkinFit.Fit: brush.Stretch = Stretch.Uniform; break;
                case SkinFit.Stretch: brush.Stretch = Stretch.Fill; break;
                case SkinFit.Center: brush.Stretch = Stretch.None; break;
                case SkinFit.Tile:
                    brush.TileMode = TileMode.Tile; brush.ViewportUnits = BrushMappingMode.Absolute;
                    brush.Viewport = new Rect(0, 0, bmp.Width, bmp.Height); brush.Stretch = Stretch.Fill;
                    break;
            }
            brush.Freeze();
            SkinLayer.Background = brush;
            SkinLayer.Opacity = s.BackgroundOpacity;
            SkinLayer.Visibility = Visibility.Visible;
            (_skinShown, _skinShownFit, _skinShownOpacity, _skinHardest) = (path, s.SkinFit, s.BackgroundOpacity, HardestPart(bmp));
            ShadeSkin();
            UpdateNotePanel();       // the ink of its notes depends on the photo
            return;
        }
        ClearSkin();
    }

    private void ClearSkin()
    {
        if (SkinLayer.Background is null && SkinLayer.Visibility == Visibility.Collapsed) return;
        SkinLayer.Background = null; SkinLayer.Visibility = SkinShade.Visibility = Visibility.Collapsed; _skinShown = null; _skinShade = 0;
    }

    /// <summary>Cover the photo with as much of the panel's colour as the text needs. A photo's opacity is how strong the photo is, so raising it alone makes the text worse.</summary>
    private void ShadeSkin()
    {
        _skinShade = _palette.PhotoShade(_skinHardest.Over(_palette.Panel, _settings.BackgroundOpacity));
        SkinShade.Background = UiColors.Frozen(_palette.Panel, (byte)Math.Round(_skinShade * 255));
        SkinShade.Visibility = Visibility.Visible;
    }

    /// <summary>The photo's brightest part under light text, its darkest under dark text, leaving out the last 5% (a lamp, the sun).</summary>
    private Rgb HardestPart(System.Windows.Media.Imaging.BitmapSource photo)
    {
        const int size = 32;
        var small = new System.Windows.Media.Imaging.FormatConvertedBitmap(new System.Windows.Media.Imaging.TransformedBitmap(photo,
            new ScaleTransform((double)size / photo.PixelWidth, (double)size / photo.PixelHeight)), PixelFormats.Bgr32, null, 0);
        int stride = small.PixelWidth * 4;
        var px = new byte[stride * small.PixelHeight];
        small.CopyPixels(px, stride, 0);
        var sorted = px.Chunk(4).Select(p => new Rgb(p[2], p[1], p[0])).OrderBy(c => c.Contrast(_palette.Text)).ToList();
        return sorted[sorted.Count / 20];
    }

    /// <summary>Decodes a picture at no more than 1920 px wide (a camera photo would otherwise take ~100 MB). Null when it cannot be read.</summary>
    internal static System.Windows.Media.Imaging.BitmapSource? LoadPicture(string path)
    {
        try
        {
            var uri = new Uri(path);
            int width = System.Windows.Media.Imaging.BitmapDecoder.Create(uri, System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation | System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile,
                System.Windows.Media.Imaging.BitmapCacheOption.None).Frames[0].PixelWidth;
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = uri;
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            if (width > 1920) bmp.DecodePixelWidth = 1920;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>Apply new settings. Switching display mode re-centres on today.</summary>
    internal void ApplySettings(BoardSettings settings)
    {
        var s = settings.Sanitized();
        if (s.Mode != _settings.Mode) _anchor = Today();
        else _anchor = BoardLayout.AdvanceAnchorOnDayChange(_anchor, _renderedToday, Today(), _settings);
        _settings = s;
        Render(followDayChange: false);
    }

    /// <summary>The date the board is currently centred on (its month is what "print" prints).</summary>
    internal DateOnly Anchor => _anchor;

    private DateOnly? _highlightedDay;
    private System.Windows.Threading.DispatcherTimer? _highlightTimer;

    internal void GoToday() { _highlightedDay = null; _anchor = Today(); Render(followDayChange: false); }
    internal void GoTo(DateOnly date) { _highlightedDay = null; _anchor = date; Render(followDayChange: false); }

    /// <summary>Navigate to <paramref name="date"/> and briefly outline that day cell so same-month jumps are visible.</summary>
    internal void GoToAndHighlight(DateOnly date)
    {
        _highlightedDay = date;
        _anchor = date;
        Render(followDayChange: false);
        _highlightTimer?.Stop();
        _highlightTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _highlightTimer.Tick += (_, _) =>
        {
            _highlightTimer.Stop();
            _highlightedDay = null;
            if (IsVisible) Render();
        };
        _highlightTimer.Start();
    }

    internal void SetRect(DesktopHost.RectInt rect) => _rect = rect;
    public void SetPosition(int x, int y) => _rect = new(x, y, _rect.Width, _rect.Height);

    /// <summary>Raised after the user finishes edit mode, with the final physical-pixel rect.</summary>
    internal event Action<DesktopHost.RectInt>? RectCommitted;

    /// <summary>Dev aid: these memos in the panel of an offscreen board; none takes the panel away.</summary>
    internal void DevNotes(IReadOnlyList<Note> notes, bool right = false)
    {
        double width = notes.Count > 0 ? NotePanelView.FullWidth : 0;
        Notes.PlaceAt(right ? 0 : width, right ? width : 0);
        Notes.SetNotes(notes, _settings, BehindNotes());
    }

    /// <summary>Dev aid: render the board (over a flat stand-in wallpaper, or <paramref name="wallpaper"/>) to a PNG without touching the screen.</summary>
    internal void SaveSnapshot(string path, double w = 640, double h = 480, double scale = 1, WpfBrush? wallpaper = null)
    {
        var root = (FrameworkElement)Content;
        root.Measure(new System.Windows.Size(w, h));
        root.Arrange(new Rect(0, 0, w, h));
        root.UpdateLayout();
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(wallpaper ?? new SolidColorBrush(Color.FromRgb(0x3A, 0x5F, 0x7A)), null, new Rect(0, 0, w, h));
            // the window's own area, one to one: a closed layer (the day's list, the memo panel) keeps the size it last had, and the brush would shrink everything to fit it in
            dc.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w, h) }, null, new Rect(0, 0, w, h));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    public string Diagnostics() =>
        $"M-DeskCal {AppInfo.Version}\nattached={_attached} edit={_editMode}\nrect={_rect}\nanchor={_anchor} mode={_settings.Mode}\n{DesktopHost.LastDiagnostics}";

    // ---- desktop pinning ---------------------------------------------------

    public void AttachToDesktop()
    {
        _attached = DesktopHost.Pin(this, WindowRect);
        Log($"pin -> {_attached} {DesktopHost.LastDiagnostics}");
        _timer ??= StartTimer();
        UpdateNotePanel();       // after the move: the monitor's scale is known now
        UpdateIconHoles();
    }

    // ---- desktop icons show through -------------------------------------------
    // The board sits above the desktop icons (see DesktopHost). While it is pinned it leaves a transparent hole at every icon it
    // covers: the icon shows through, and Explorer gets its clicks, double-clicks, right-clicks and drags, while the rest of the
    // board works as usual. Dragging an icon onto the board makes the whole board click-through until the mouse button is released,
    // so the icon can be dropped anywhere on it. No holes while the board floats or while its editor / chat box is open.

    private string _iconHoleKey = "";
    private bool _dragPassThrough;
    private System.Windows.Threading.DispatcherTimer? _dragPassTimer;

    private bool IconHolesWanted =>
        IsVisible && _attached && !_editMode && !DesktopHost.IsFloating(this) && _editingDay is null && _listDay is null && !IsChatPromptActive() && !IsDragging && _busy == 0;

    /// <summary>Re-read the desktop icon positions and cut the board's holes to match (cheap when nothing moved).</summary>
    internal void UpdateIconHoles()
    {
        if (!IconHolesWanted || Frame.ActualWidth <= 0 || Frame.ActualHeight <= 0) { ClearIconHoles(); return; }
        var win = DesktopHost.GetScreenRect(this);
        var holes = DesktopIcons.GetScreenRects()
            .Where(r => r.X < win.X + win.Width && r.X + r.Width > win.X && r.Y < win.Y + win.Height && r.Y + r.Height > win.Y)
            .ToList();
        string key = $"{win}|{Frame.ActualWidth:F1}x{Frame.ActualHeight:F1}|{string.Join(";", holes)}";
        if (key == _iconHoleKey) return;
        _iconHoleKey = key;
        Log($"icon holes: {holes.Count} {string.Join(" ", holes.Select(r => $"({r.X},{r.Y} {r.Width}x{r.Height})"))}");
        if (holes.Count == 0) { Frame.Clip = null; return; }

        const int pad = 2;    // physical pixels around the icon's own rectangle (icon + label)
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var r in holes)
        {
            var topLeft = Frame.PointFromScreen(new Point(r.X - pad, r.Y - pad));
            var bottomRight = Frame.PointFromScreen(new Point(r.X + r.Width + pad, r.Y + r.Height + pad));
            group.Children.Add(new RectangleGeometry(new Rect(topLeft, bottomRight), 6, 6));
        }
        var clip = new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(0, 0, Frame.ActualWidth, Frame.ActualHeight)), group);
        clip.Freeze();
        Frame.Clip = clip;     // clipped pixels are fully transparent, and Windows sends clicks on them to the window below
    }

    private void ClearIconHoles()
    {
        _iconHoleKey = "";
        if (Frame.Clip is not null) Frame.Clip = null;
    }

    // The board accepts no drops; a drag coming in (an icon from the desktop, a file from Explorer) goes through to the desktop.
    protected override void OnPreviewDragEnter(DragEventArgs e)
    {
        base.OnPreviewDragEnter(e);
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        if (_editMode || !_attached || DesktopHost.IsFloating(this) || _dragPassThrough) return;
        _dragPassThrough = true;
        DesktopHost.SetClickThrough(this, true);
        if (_dragPassTimer is null)
        {
            _dragPassTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _dragPassTimer.Tick += (_, _) =>
            {
                const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02;
                if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0) return;
                _dragPassTimer!.Stop();
                _dragPassThrough = false;
                DesktopHost.SetClickThrough(this, false);
                UpdateIconHoles();    // a dropped icon gets its hole right away
            };
        }
        _dragPassTimer.Start();
    }

    protected override void OnPreviewDragOver(DragEventArgs e)
    {
        base.OnPreviewDragOver(e);
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private System.Windows.Threading.DispatcherTimer? _timer;
    private WeakReference<Window>? _peekBehind;

    /// <summary>True while the board is shown on the desktop (it can be hidden from the tray menu or by a shortcut).</summary>
    internal bool BoardVisible => IsVisible;

    /// <summary>Show the board and pin it above the desktop. Safe to call when it is already visible.</summary>
    internal void ShowBoard()
    {
        if (Today() != _renderedToday && _editingDay is null) Render();
        if (!IsVisible) Show();
        if (!_editMode) AttachToDesktop();
    }

    internal void HideBoard()
    {
        CancelDrag();
        if (_editMode) SetEditMode(false);
        CloseChatPromptBox();
        CloseDayList();
        Notes.CloseNote();
        if (_editingDay is not null) CommitEditor();
        _peekBehind = null;
        Hide();
    }

    internal void ToggleBoard() { if (IsVisible) HideBoard(); else ShowBoard(); }

    /// <summary>
    /// Raise the board above the other windows so it can be read or used. When <paramref name="behind"/> is given and visible,
    /// the board stays directly below that window without stealing focus; otherwise it floats topmost and takes focus.
    /// The 1 s timer (and deactivation) put it back under the other windows once the user clicks elsewhere.
    /// </summary>
    internal void BringToFront(Window? behind = null)
    {
        // Do not re-pin when already shown: moving the window behind the others would deactivate it, and the
        // queued deactivation would then send it straight back.
        if (!IsVisible) ShowBoard();
        ClearIconHoles();      // floating over other windows: there are no desktop icons under the board
        if (behind is not null && behind.IsVisible)
        {
            _peekBehind = new WeakReference<Window>(behind);
            DesktopHost.FloatBehind(this, behind);
            return;
        }
        _peekBehind = null;
        DesktopHost.Float(this);
        Activate();
        if (!FocusDay(Today())) Focus();
    }

    // Windows reorders top-level windows when other apps activate, so keep us just above the desktop.
    // The same tick notices midnight so "today" (and the displayed month/week when showing today) moves on without user action.
    private System.Windows.Threading.DispatcherTimer StartTimer()
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) =>
        {
            bool keepingPeek = _peekBehind is { } w && w.TryGetTarget(out var front) && front.IsVisible && front.IsActive;
            if (!_editMode && IsVisible && !IsActive && !keepingPeek && !IsDragging && _busy == 0)
            {
                _peekBehind = null;
                DesktopHost.Repin(this);
            }
            WatchNotesWindow();
            if (!_dragPassThrough) UpdateIconHoles();
            if (Today() != _renderedToday && _editingDay is null && !IsDragging) Render();
            else ApplySkin();     // cheap unless the rotation moved on to the next picture
        };
        t.Start();
        return t;
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        Notes.CloseNote();
        if (_busy > 0) return;                         // an option popup or dialog of the editor has the focus
        CloseDayList();
        CancelDrag();
        CloseChatPromptBox();
        _editorByKey = false;
        // else the next click on the board, which brings the window's focus back, would mark a day
        if (FocusManager.GetFocusedElement(this) is NamedBorder) FocusManager.SetFocusedElement(this, null);
        if (_editingDay is not null) CommitEditor();   // never lose typed text when focus moves away
        else if (!_editMode && _attached && IsVisible) { _peekBehind = null; DesktopHost.Repin(this); }
    }

    public void SetEditMode(bool on)
    {
        if (on == _editMode) return;
        if (on) CancelDrag();
        if (on && !IsVisible) ShowBoard();
        if (on) CloseChatPromptBox();
        if (on && _editingDay is not null) CommitEditor();
        _editMode = on;
        CloseDayList();
        Notes.CloseNote();
        Notes.IsHitTestVisible = !on;      // the whole window is a handle for moving now
        if (on)
        {
            ClearIconHoles();
            DesktopHost.Float(this);
            EditHint.Visibility = EditOverlay.Visibility = Visibility.Visible;
            ShowActivated = true;
            Activate();
        }
        else
        {
            var r = DesktopHost.GetScreenRect(this);
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;      // may differ from before: moved to another monitor
            if (_panelLeft > 0) _panelLeft = (int)Math.Round(Notes.Width * scale);
            if (_panelRight > 0) _panelRight = (int)Math.Round(Notes.Width * scale);
            _rect = new(r.X + _panelLeft, r.Y, r.Width - _panelLeft - _panelRight, r.Height);
            EditHint.Visibility = EditOverlay.Visibility = Visibility.Collapsed;
            AttachToDesktop();
            RectCommitted?.Invoke(_rect);
        }
    }

    // ---- input -------------------------------------------------------------

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        Notes.CloseIfOutside(e.OriginalSource as DependencyObject);
        if (IsChatPromptActive() && !IsWithinElement(e.OriginalSource as DependencyObject, ChatPromptBar))
            CloseChatPromptBox();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_editMode && !e.Handled) DragMove();
    }

    protected override void OnPreviewMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (_drag is null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { CancelDrag(); return; }
        var pos = e.GetPosition(Root);
        if (!_drag.Active)
        {
            double threshold = Math.Max(6.0, Math.Max(SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance));
            if (Math.Abs(pos.X - _drag.StartPoint.X) < threshold && Math.Abs(pos.Y - _drag.StartPoint.Y) < threshold) return;
            ActivateDrag(pos);
        }
        else
        {
            UpdateDrag(pos);
        }
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_drag is null) return;
        if (_drag.Active)
        {
            e.Handled = true;
            CompleteDrag(e.GetPosition(Root));
        }
        else
        {
            _drag = null;
        }
    }

    protected override void OnPreviewMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseRightButtonDown(e);
        if (IsDragging) { e.Handled = true; CancelDrag(); }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (IsDragging && e.Key == Key.Escape) { e.Handled = true; CancelDrag(); }
        else if (Notes.OpenNoteId is not null && e.Key == Key.Escape) { e.Handled = true; Notes.CloseNote(); }
        else if (_listDay is not null && _editingDay is null && e.Key == Key.Escape) { e.Handled = true; CloseDayList(); }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_editingDay is null && e.Delta != 0)
        {
            Navigate(e.Delta > 0 ? -1 : +1);
            if (IsDragging)
            {
                GridHost.UpdateLayout();
                UpdateDrag(e.GetPosition(Root), forceVisualUpdate: true);
            }
        }
    }

    private void Navigate(int direction)
    {
        _anchor = BoardLayout.Step(_anchor, direction, _settings);
        Render(followDayChange: false);
    }

    private void Prev_Click(object sender, RoutedEventArgs e) { e.Handled = true; Navigate(-1); }
    private void Next_Click(object sender, RoutedEventArgs e) { e.Handled = true; Navigate(+1); }
    private void Today_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (BoardLayout.IsAtToday(_anchor, Today(), _settings)) return;
        GoToday();
    }

    /// <summary>Raised when the gear is clicked; the app answers by opening its quick menu under <see cref="GearAnchor"/>.</summary>
    internal event Action? GearClicked;
    internal FrameworkElement GearAnchor => GearBtn;
    private void Gear_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_editingDay is not null) CommitEditor();
        GearClicked?.Invoke();
    }

    internal sealed record SyncStatusBadgeData(int Pulled, int Pushed, int Warnings, int Errors, string Tooltip);

    /// <summary>Raised when the header sync icon is clicked.</summary>
    internal event Action? SyncClicked;
    /// <summary>Raised when the header sync result badge is clicked.</summary>
    internal event Action? SyncResultClicked;
    internal FrameworkElement SyncAnchor => SyncBtn;

    private bool _syncRunning;
    private SyncStatusBadgeData? _syncStatus;

    private void Sync_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_editMode) return;
        if (_editingDay is not null) CommitEditor();
        SyncClicked?.Invoke();
    }

    private void SyncResult_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_editMode) return;
        if (_editingDay is not null) CommitEditor();
        SyncResultClicked?.Invoke();
    }

    internal void SetSyncRunning(bool running)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetSyncRunning(running)); return; }
        if (_syncRunning == running) return;
        _syncRunning = running;
        if (running)
        {
            SyncIcon.Stroke = UiColors.Frozen(_palette.Link);
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(950))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            SyncIconRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
        }
        else
        {
            SyncIconRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            SyncIconRotate.Angle = 0;
            SyncIcon.Stroke = UiColors.Frozen(_palette.Text);
        }
        RenderSyncResult();
    }

    internal void SetSyncResult(SyncStatusBadgeData? status)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetSyncResult(status)); return; }
        _syncStatus = status;
        RenderSyncResult();
    }

    /// <summary>The last sync: its numbers in the sync button's tooltip, and only warnings and errors as numbers beside the button.</summary>
    private void RenderSyncResult()
    {
        SyncResultContent.Children.Clear();
        var status = _contentHidden ? null : _syncStatus;
        string action = _syncRunning ? "동기화하는 중…" : "동기화 실행 (우클릭: 동기화 설정)";
        SyncBtn.ToolTip = status is null ? action : $"{action}\n\n{status.Tooltip}";
        if (status is not { } s || (s.Warnings == 0 && s.Errors == 0))
        {
            SyncResultBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var textBrush = UiColors.Frozen(_palette.Text);
        double font = NotePanel.TitleSize(_settings.FontSize);

        static System.Windows.Shapes.Path MiniIcon(string data, WpfBrush stroke, double size = 10, double thickness = 2.2) => new()
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Data = Geometry.Parse(data),
        };

        void AddPair(string iconData, Rgb color, int count)
        {
            if (count == 0) return;
            var pair = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(SyncResultContent.Children.Count > 0 ? 6 : 0, 0, 0, 0) };
            pair.Children.Add(MiniIcon(iconData, UiColors.Frozen(color), font - 2));
            pair.Children.Add(new TextBlock
            {
                Text = count.ToString(CultureInfo.InvariantCulture),
                Foreground = textBrush,
                FontSize = font,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(3, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            SyncResultContent.Children.Add(pair);
        }

        AddPair("M18 6L6 18M6 6l12 12", _palette.Bad, s.Errors);
        AddPair("M12 3L2 20h20L12 3zM12 10v4M12 17h.01", _palette.Warn, s.Warnings);

        SyncResultBadge.ToolTip = s.Tooltip;
        System.Windows.Automation.AutomationProperties.SetName(SyncResultBadge, $"동기화 결과: 오류 {s.Errors}, 주의 {s.Warnings}");
        SyncResultBadge.Opacity = _syncRunning ? 0.55 : 1.0;
        SyncResultBadge.Visibility = Visibility.Visible;
    }

    /// <summary>Raised when the user submits a prompt from the header Calendar Chat box.</summary>
    internal event Action<string>? ChatSubmitted;

    private void ChatPrompt_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsChatPromptActive() || _editMode) return;
        e.Handled = true;
        if (!Guard()) return;
        CloseDayList();
        if (_editingDay is not null) CommitEditor();
        ClearIconHoles();      // an icon hole must not cut through the box being typed in
        ChatPromptPlaceholder.Visibility = Visibility.Collapsed;
        ChatPromptBox.Visibility = Visibility.Visible;
        Activate();
        ChatPromptBox.Focus();
        ChatPromptBox.SelectAll();
        Keyboard.Focus(ChatPromptBox);
    }

    /// <summary>
    /// Raised when text of several lines (a notice, an e-mail) or a picture is pasted into the header box: that one-line box would
    /// keep only the first line, so the paste goes to the Calendar Chat window's input instead, where Enter extracts the dates.
    /// </summary>
    internal event Action<string>? ChatTextPasted;
    internal event Action<System.Windows.Media.Imaging.BitmapSource>? ChatImagePasted;

    private void ChatPromptBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText, true)) return;
        if (e.SourceDataObject.GetData(DataFormats.UnicodeText, true) is not string text) return;
        if (text.ReplaceLineEndings("\n").Trim().IndexOf('\n') < 0) return;      // one line: paste as usual
        e.CancelCommand();
        string draft = (ChatPromptBox.Text + text).Trim();
        CloseChatPromptBox();
        Dispatcher.BeginInvoke(() => ChatTextPasted?.Invoke(draft));
    }

    private void ChatPromptBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            try
            {
                if (Clipboard.ContainsImage() && !Clipboard.ContainsText() && Clipboard.GetImage() is { } bmp)
                {
                    e.Handled = true;
                    CloseChatPromptBox();
                    Dispatcher.BeginInvoke(() => ChatImagePasted?.Invoke(bmp));
                }
            }
            catch (System.Runtime.InteropServices.ExternalException) { }
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string prompt = ChatPromptBox.Text.Trim();
            CloseChatPromptBox();
            ChatSubmitted?.Invoke(prompt);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseChatPromptBox();
        }
    }

    private void ChatPromptBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => CloseChatPromptBox();

    private bool IsChatPromptActive() =>
        ChatPromptBox.Visibility == Visibility.Visible || ChatPromptBox.IsKeyboardFocusWithin;

    private static bool IsWithinElement(DependencyObject? source, DependencyObject container)
    {
        for (var cur = source; cur is not null;)
        {
            if (ReferenceEquals(cur, container)) return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void CloseChatPromptBox()
    {
        if (ChatPromptBox.Visibility == Visibility.Visible)
        {
            ChatPromptBox.Text = "";
            ChatPromptBox.Visibility = Visibility.Collapsed;
            ChatPromptPlaceholder.Visibility = Visibility.Visible;
        }
        if (ChatPromptBox.IsKeyboardFocusWithin) Keyboard.ClearFocus();
        if (ReferenceEquals(FocusManager.GetFocusedElement(this), ChatPromptBox))
            FocusManager.SetFocusedElement(this, null);
    }

    private void Resize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { Tag: string dir }) return;
        double minW = 320 + (_panelLeft + _panelRight > 0 ? Notes.Width : 0);
        const double minH = 240;

        if (dir.Contains('E'))
            Width = Math.Max(minW, Width + e.HorizontalChange);
        else if (dir.Contains('W'))
        {
            double next = Math.Max(minW, Width - e.HorizontalChange);
            Left += Width - next;
            Width = next;
        }

        if (dir.Contains('S'))
            Height = Math.Max(minH, Height + e.VerticalChange);
        else if (dir.Contains('N'))
        {
            double next = Math.Max(minH, Height - e.VerticalChange);
            Top += Height - next;
            Height = next;
        }
    }

    // ---- day editor --------------------------------------------------------

    /// <summary>Open the one-line-per-item editor over the given day's cell.</summary>
    internal void OpenEditor(DateOnly date)
    {
        if (_items is null || _editMode || !Guard()) return;
        CancelDrag();
        CloseChatPromptBox();
        CloseDayList();
        if (_editingDay is not null) CommitEditor();
        _editingDay = date;
        ClearIconHoles();      // an icon hole must not cut through the editor

        EditorTitle.Text = date.ToString("D", CultureInfo.CurrentCulture);
        EditorHint.Text = DefaultEditorHint;
        EditorBox.FontFamily = new FontFamily(_settings.FontFamily);
        EditorBox.FontSize = Math.Max(12, _settings.FontSize - 1);
        LoadEditor(_items.GetByDay(DayKey(date)));
        UpdateToolbar();

        Root.UpdateLayout();
        double rw = Root.ActualWidth, rh = Root.ActualHeight;
        var r = _cells.TryGetValue(date, out var cell) && cell.IsLoaded
            ? cell.TransformToAncestor(Root).TransformBounds(new Rect(0, 0, cell.ActualWidth, cell.ActualHeight))
            : new Rect(rw / 2 - 130, rh / 2 - 95, 260, 190);
        double w = Math.Min(Math.Max(r.Width, 290), Math.Max(150, rw - 8));      // wide enough for the five option buttons + save
        double h = Math.Min(Math.Max(r.Height + 80, 250), Math.Max(120, rh - 8));
        EditorPanel.Width = w;
        EditorPanel.Height = h;
        EditorPanel.Margin = new Thickness(
            Math.Clamp(r.Left, 4, Math.Max(4, rw - w - 4)),
            Math.Clamp(r.Top, 4, Math.Max(4, rh - h - 4)), 0, 0);
        EditorLayer.Visibility = Visibility.Visible;

        Activate();
        EditorBox.Focus();
        EditorBox.CaretPosition = EditorBox.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        Keyboard.Focus(EditorBox);
    }

    // The editor is a RichTextBox with one paragraph per item. The option buttons under it act on the item of the line the caret is on:
    // they first save the typed text (SyncEditor, the editor stays open), so that every line is a real item before an option is applied to it.

    private const string DefaultEditorHint = "한 줄에 항목 하나 · Ctrl+Enter 저장 · Esc 취소";

    private List<Item> _editorItems = [];               // the day's items in line order, as of the last load / sync
    private readonly HashSet<Paragraph> _knownLines = [];
    private int _busy;                                  // > 0 while an option popup/dialog has the focus: the board must not commit the editor then
    private SettingsStore? _store;
    private ItemSeriesRepository? _itemSeries;
    private TagRepository? _tags;
    private HashAutocomplete? _editorTagAutocomplete;
    private Dictionary<string, List<Tag>> _eventTags = [];
    private Dictionary<string, List<Tag>> _itemTags = [];
    private string? _filterTagId;
    private bool _filterDimMode;
    private bool _hidePrivateTags;
    private DateOnly _extendedOn;

    internal string? FilterTagId => _filterTagId;
    internal bool FilterDimMode => _filterDimMode;
    internal bool HidePrivateTags => _hidePrivateTags;

    internal void SetTopicFilter(string? tagId, bool dimMode = false)
    {
        _filterTagId = tagId;
        _filterDimMode = dimMode;
        Render();
    }

    internal void SetHidePrivateTags(bool hide)
    {
        _hidePrivateTags = hide;
        Render();
    }

    private void TopicFilterBadge_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SetTopicFilter(null, _filterDimMode);
    }

    internal void SetSettingsStore(SettingsStore store) => _store = store;
    internal void SetItemSeries(ItemSeriesRepository series) { _itemSeries = series; Render(); }
    internal void SetTags(TagRepository tags)
    {
        _tags = tags;
        _editorTagAutocomplete ??= HashAutocomplete.AttachToRichTextBox(EditorBox, () => _tags?.List(includeArchived: false) ?? []);
        Render();
    }

    /// <summary>Raised when the editor created, changed or removed a D-day, so the desktop cards can be redrawn.</summary>
    internal event Action? CountdownsChanged;

    private static string ParagraphText(Paragraph p) =>
        new TextRange(p.ContentStart, p.ContentEnd).Text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

    private List<Paragraph> Lines() => EditorBox.Document.Blocks.OfType<Paragraph>().ToList();

    private List<string> ReadEditorLines() => Lines().Select(ParagraphText).ToList();

    private void StyleLine(Paragraph p, Item? item)
    {
        if (item?.TextColor is { } tc) p.Foreground = Brush(tc, Colors.White); else p.ClearValue(TextElement.ForegroundProperty);
        if (item?.Done == true) p.TextDecorations = TextDecorations.Strikethrough; else p.ClearValue(Paragraph.TextDecorationsProperty);
        if (item?.BgColor is { } bg) p.Background = new SolidColorBrush(WithAlpha(UiColors.Parse(bg, Colors.Transparent), 0x88)); else p.ClearValue(TextElement.BackgroundProperty);
    }

    private void ResetLine(Paragraph p)
    {
        p.ClearValue(TextElement.ForegroundProperty);
        p.ClearValue(Paragraph.TextDecorationsProperty);
        p.ClearValue(TextElement.BackgroundProperty);
    }

    private FlowDocument NewDocument() => new()
    {
        PagePadding = new Thickness(0), FontFamily = EditorBox.FontFamily, FontSize = EditorBox.FontSize, Foreground = EditorBox.Foreground,
    };

    private void ShowDocument(FlowDocument doc)
    {
        if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());
        foreach (var p in doc.Blocks.OfType<Paragraph>()) _knownLines.Add(p);
        EditorBox.Document = doc;
    }

    /// <summary>Show the items as lines (colour, strike-through, cell colour and inline #tags included).</summary>
    private void LoadEditor(IReadOnlyList<Item> items)
    {
        _editorItems = items.ToList();
        _knownLines.Clear();
        var tagMap = _tags is not null && items.Count > 0
            ? _tags.GetEntityTagsBulk(EntityNames.Item, items.Select(i => i.Id))
            : [];
        var doc = NewDocument();
        foreach (var it in items)
        {
            string lineText = tagMap.TryGetValue(it.Id, out var tlist) && tlist.Count > 0
                ? TagSyntax.FormatInline(it.Content, tlist.Select(t => t.Name))
                : it.Content;
            var p = new Paragraph(new Run(lineText));
            StyleLine(p, it);
            doc.Blocks.Add(p);
        }
        ShowDocument(doc);
    }

    /// <summary>Dev aid (snapshot self-test): the editor's text, as if typed by the user.</summary>
    internal string EditorText
    {
        get => string.Join("\r\n", ReadEditorLines());
        set
        {
            _editorItems = [];
            _knownLines.Clear();
            var doc = NewDocument();
            foreach (var line in value.Split('\n')) doc.Blocks.Add(new Paragraph(new Run(line.TrimEnd('\r'))));
            ShowDocument(doc);
        }
    }

    /// <summary>The item of the line the caret is on - only while the lines still match the loaded items one to one; null otherwise.</summary>
    private Item? CurrentLineItem()
    {
        var lines = Lines();
        if (lines.Count != _editorItems.Count) return null;
        int i = EditorBox.CaretPosition.Paragraph is { } p ? lines.IndexOf(p) : -1;
        return i >= 0 ? _editorItems[i] : null;
    }

    /// <summary>Light up the option buttons that are "on" for the current line.</summary>
    private void UpdateToolbar()
    {
        if (_editingDay is null) return;
        var it = CurrentLineItem();
        void Tint(TextBlock glyph, bool on) => glyph.Foreground = on ? Brush("#6EA8FF", Colors.CornflowerBlue) : Brush("#B8C4D6", Colors.LightGray);
        Tint(GlyphDone, it?.Done == true);
        Tint(GlyphTag, it is not null && _tags is not null && _tags.GetEntityTagIds(EntityNames.Item, it.Id).Count > 0);
        Tint(GlyphJournal, it?.IsJournal == true);
        BtnJournal.ToolTip = it?.IsJournal == true ? "할 일로 전환" : "일지(기록)로 전환 — 완료율·미완료 정리에서 제외";
        Tint(GlyphColor, it?.TextColor is not null || it?.BgColor is not null || (_editingDay is { } ed && GetCellBg(ed) is not null));
        Tint(GlyphRepeat, it?.SeriesId is not null);
        Tint(GlyphReminder, it is not null && _itemsWithReminder.Contains(it.Id));
        Tint(GlyphCountdown, it?.CountdownId is not null);
        BtnDone.ToolTip = it?.Done == true ? "작업 완료 해제" : "작업 완료 표시";
    }

    /// <summary>
    /// Save the typed text now (the editor stays open, its lines are redrawn from the saved items) and return the item of the line the
    /// caret was on; null (with a hint) when that line is empty.
    /// </summary>
    private IReadOnlyList<Item> SaveEditorLines(DateOnly day, IReadOnlyList<string> rawLines)
    {
        if (_items is null) return [];
        if (_tags is null) return _items.ReplaceDay(DayKey(day), rawLines);

        var parsedLines = new List<(string Clean, IReadOnlyList<string> TagNames)>();
        var allParsedNames = new List<string>();
        foreach (var raw in rawLines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var pr = TagSyntax.Parse(raw);
            if (pr.TagNames.Count > 0) allParsedNames.AddRange(pr.TagNames);
            parsedLines.Add((pr.CleanText.Length > 0 ? pr.CleanText : raw.Trim(), pr.TagNames));
        }

        // Resolve any unknown #tags once per save (not per line)
        var resolvedByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var skippedKeys = new HashSet<string>(StringComparer.Ordinal);
        if (allParsedNames.Count > 0)
        {
            _busy++;
            try
            {
                var (ids, skipped) = TagUi.ResolveInlineTags(this, _tags, _settings.UnknownTag, allParsedNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                foreach (var tid in ids)
                    if (_tags.Get(tid) is { } t) resolvedByKey[TagSyntax.CanonicalKey(t.Name)] = t.Id;
                foreach (var sk in skipped) skippedKeys.Add(TagSyntax.CanonicalKey(sk));
            }
            finally { _busy--; }
        }

        var finalContents = new List<string>(parsedLines.Count);
        var lineTagIds = new List<List<string>>(parsedLines.Count);
        foreach (var (clean, tagNames) in parsedLines)
        {
            var ids = new List<string>();
            var keepSkipped = new List<string>();
            foreach (var name in tagNames)
            {
                string key = TagSyntax.CanonicalKey(name);
                if (resolvedByKey.TryGetValue(key, out var tid))
                {
                    if (!ids.Contains(tid, StringComparer.Ordinal)) ids.Add(tid);
                }
                else if (skippedKeys.Contains(key))
                {
                    keepSkipped.Add(name);
                }
            }
            finalContents.Add(keepSkipped.Count == 0 ? clean : TagSyntax.FormatInline(clean, keepSkipped));
            lineTagIds.Add(ids);
        }

        var saved = _items.ReplaceDay(DayKey(day), finalContents);
        for (int i = 0; i < saved.Count && i < lineTagIds.Count; i++)
        {
            bool changed = _tags.SetEntityTags(EntityNames.Item, saved[i].Id, lineTagIds[i]);
            if (changed && !saved[i].IsJournal && !saved[i].Done && lineTagIds[i].Count > 0)
            {
                var primary = _tags.Get(lineTagIds[i][0]);
                if (primary?.Journal?.DefaultJournal == true) _items.SetKind(saved[i].Id, ItemKind.Journal);
            }
        }
        return _items.GetByDay(DayKey(day));
    }

    private Item? SyncEditor()
    {
        if (_editingDay is not { } day || _items is null) return null;
        var lines = Lines();
        var texts = lines.Select(ParagraphText).ToList();
        var caretLine = EditorBox.CaretPosition.Paragraph;
        int para = caretLine is null ? -1 : lines.IndexOf(caretLine);
        int offset = para < 0 ? 0 : new TextRange(caretLine!.ContentStart, EditorBox.CaretPosition).Text.Length;
        int lineNo = para >= 0 && texts[para].Trim().Length > 0 ? texts.Take(para).Count(t => t.Trim().Length > 0) : -1;

        var items = SaveEditorLines(day, texts);
        LoadEditor(items);
        if (lineNo < 0 || lineNo >= items.Count)
        {
            EditorBox.CaretPosition = EditorBox.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            EditorHint.Text = "텍스트가 있는 줄에서 사용하세요.";
            return null;
        }
        var target = Lines()[lineNo];
        var start = target.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        EditorBox.CaretPosition = start.GetPositionAtOffset(Math.Min(offset, ParagraphText(target).Length)) ?? start;
        EditorHint.Text = DefaultEditorHint;
        return items[lineNo];
    }

    private void RenderAfterChange(bool followDayChange = true)
    {
        Render(followDayChange);
        DataChanged?.Invoke();
    }

    /// <summary>After an option changed an item: refresh its cached copy and line, redraw the board behind the editor, give the focus back.</summary>
    private void AfterOption(string itemId, bool remindersChanged = false)
    {
        if (_items?.Get(itemId) is { } fresh)
        {
            int i = _editorItems.FindIndex(x => x.Id == itemId);
            var lines = Lines();
            if (i >= 0 && i < lines.Count && lines.Count == _editorItems.Count) { _editorItems[i] = fresh; StyleLine(lines[i], fresh); }
        }
        RenderAfterChange();
        UpdateToolbar();
        if (remindersChanged) RemindersChanged?.Invoke();
        EditorBox.Focus();
    }

    private T Modal<T>(Func<T> show)
    {
        _busy++;
        try { return show(); }
        finally { _busy--; Dispatcher.BeginInvoke(() => { Activate(); EditorBox.Focus(); }); }
    }

    private static DateOnly ParseDay(string day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : Today();

    /// <summary>Pasted text is taken as plain text only (the lines carry no formatting of their own).</summary>
    private void EditorBox_Pasting(object sender, System.Windows.DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(System.Windows.DataFormats.UnicodeText)) { e.CancelCommand(); return; }
        e.DataObject = new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, e.DataObject.GetData(System.Windows.DataFormats.UnicodeText));
        e.FormatToApply = System.Windows.DataFormats.UnicodeText;
    }

    private void EditorSave_Click(object sender, MouseButtonEventArgs e) { e.Handled = true; CommitEditor(); }
    private void EditorBox_SelectionChanged(object sender, RoutedEventArgs e) => UpdateToolbar();

    // A line made by pressing Enter inherits the strike-through / colours of the one it was split from: show it plain until it is saved.
    private void EditorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_editingDay is null) return;
        foreach (var p in Lines())
            if (_knownLines.Add(p)) ResetLine(p);
    }

    private void OptDone_Click(object sender, MouseButtonEventArgs e) { e.Handled = true; DoneAtCaret(); }

    private void OptTag_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_tags is null || SyncEditor() is not { } it) return;
        _busy++;
        TagPickerPopup.Show(BtnTag, _tags, _tags.GetEntityTagIds(EntityNames.Item, it.Id),
            updated =>
            {
                _tags.SetEntityTags(EntityNames.Item, it.Id, updated);
                if (!it.IsJournal && !it.Done && updated.Count > 0 && _tags.Get(updated[0])?.Journal?.DefaultJournal == true)
                    _items?.SetKind(it.Id, ItemKind.Journal);
                if (_editingDay is { } d && _items is not null) LoadEditor(_items.GetByDay(DayKey(d)));
                RenderAfterChange();
                UpdateToolbar();
            },
            () => { _busy--; Dispatcher.BeginInvoke(() => { Activate(); EditorBox.Focus(); }); });
    }

    private void OptJournal_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_items is null || SyncEditor() is not { } it) return;
        _items.SetKind(it.Id, it.IsJournal ? ItemKind.Todo : ItemKind.Journal);
        AfterOption(it.Id);
    }

    private void DoneAtCaret()
    {
        if (SyncEditor() is not { } it) return;
        bool now = !it.Done;
        if (_items!.SetDone(it.Id, now) && now && _settings.CompleteSound) Sounds.PlayComplete();
        AfterOption(it.Id);
    }

    // ---- dev hooks for the snapshot self-test (they run the same code the option buttons run) ----

    internal void DevCaretToLine(int line)
    {
        var lines = Lines();
        if (line >= 0 && line < lines.Count) EditorBox.CaretPosition = lines[line].ContentStart.GetInsertionPosition(LogicalDirection.Forward);
    }

    internal void DevDone() => DoneAtCaret();

    /// <summary>Make the item repeat weekly and count down to its day (what the repeat and countdown dialogs do on "apply").</summary>
    internal void DevMakeMarks(string itemId)
    {
        var item = _items!.Get(itemId)!;
        _itemSeries!.SetRepeat(itemId, new RecurrenceRule { Kind = RepeatKind.Weekly }, Today());
        var cd = new Countdown(Guid.NewGuid().ToString("N"), item.Content, item.Day, CountdownType.Exam, false, false, false);
        _countdowns!.Upsert(cd);
        _items.SetCountdown(itemId, cd.Id);
        Render();
    }

    internal void DevColor(string? textHex, string? cellHex)
    {
        if (SyncEditor() is not { } it) return;
        _items!.SetTextColor(it.Id, textHex);
        _items.SetColor(it.Id, cellHex);
        AfterOption(it.Id);
    }

    internal IReadOnlyList<(string Text, bool Struck, string? Foreground)> DevLines() =>
        Lines().Select(p => (ParagraphText(p), p.TextDecorations is { Count: > 0 }, (p.Foreground as SolidColorBrush)?.Color.ToString())).ToList();

    private void OptColor_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_editingDay is not { } day) return;
        var it = Lines().Any(p => ParagraphText(p).Trim().Length > 0) ? SyncEditor() : null;
        EditorHint.Text = DefaultEditorHint;
        _busy++;
        ColorPickerPopup.Show(BtnColor, _store, it?.TextColor, GetCellBg(day),
            hex =>
            {
                var target = it ?? SyncEditor();
                if (target is null) return;
                _items!.SetTextColor(target.Id, hex);
                it = _items.Get(target.Id);
                AfterOption(target.Id);
            },
            hex =>
            {
                SetCellBg(day, hex);
                Render();
                UpdateToolbar();
                EditorBox.Focus();
            },
            () => { _busy--; Dispatcher.BeginInvoke(() => { Activate(); EditorBox.Focus(); }); });
    }

    private void OptRepeat_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_itemSeries is null || SyncEditor() is not { } it) return;
        var current = it.SeriesId is { } sid ? _itemSeries.Get(sid)?.Rule ?? RecurrenceRule.None : RecurrenceRule.None;
        var rule = Modal(() => RepeatDialog.Show(this, it.Content, ParseDay(it.Day), current));
        if (rule is null) return;
        if (rule.IsRepeating) _itemSeries.SetRepeat(it.Id, rule, Today()); else _itemSeries.ClearRepeat(it.Id);
        AfterOption(it.Id, remindersChanged: true);
    }

    private void OptReminder_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_reminders is null || SyncEditor() is not { } it) return;
        var specs = Modal(() => ReminderDialog.Show(this, it.Content, ParseDay(it.Day), _reminders.GetByOwner(ReminderOwner.Item, it.Id)));
        if (specs is null) return;
        _reminders.ReplaceForOwner(ReminderOwner.Item, it.Id, specs.Select(s => (s.OffsetMinutes, (string?)s.Time, (string?)null)));
        AfterOption(it.Id, remindersChanged: true);
    }

    private void OptCountdown_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_countdowns is null || _items is null || SyncEditor() is not { } it) return;
        var existing = it.CountdownId is { } cid ? _countdowns.List().FirstOrDefault(c => c.Id == cid) : null;
        var choice = Modal(() => ItemCountdownDialog.Show(this, it.Content, ParseDay(it.Day), existing));
        if (choice is null) return;
        if (choice.Remove)
        {
            if (existing is not null) _countdowns.Delete(existing.Id);
            _items.SetCountdown(it.Id, null);
        }
        else
        {
            // a lunar D-day made in the countdown manager keeps its own (lunar) date; otherwise the D-day is this item's day
            var cd = new Countdown(existing?.Id ?? Guid.NewGuid().ToString("N"), it.Content, existing?.Lunar == true ? existing.Date : it.Day,
                choice.Type, choice.ShowCard, choice.ShowBottom, existing?.Lunar ?? false);
            _countdowns.Upsert(cd);
            _items.SetCountdown(it.Id, cd.Id);
        }
        AfterOption(it.Id);
        CountdownsChanged?.Invoke();
    }

    internal void CommitEditor()
    {
        if (_editingDay is not { } day) return;
        _editorTagAutocomplete?.Hide();
        var lines = ReadEditorLines();
        _editingDay = null;
        EditorLayer.Visibility = Visibility.Collapsed;
        SaveEditorLines(day, lines);
        RenderAfterChange();
        ReturnFocus(day);
        SendBack();
    }

    private void CancelEditor()
    {
        if (_editingDay is not { } day) return;
        _editorTagAutocomplete?.Hide();
        _editingDay = null;
        EditorLayer.Visibility = Visibility.Collapsed;
        ReturnFocus(day);
        SendBack();
    }

    // After editing, drop back beneath the other windows instead of covering them.
    private void SendBack()
    {
        if (!_editMode && _attached) DesktopHost.Repin(this);
        UpdateIconHoles();
    }

    private void Scrim_Down(object sender, MouseButtonEventArgs e) { e.Handled = true; CommitEditor(); }

    private void EditorBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; CancelEditor(); }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { e.Handled = true; CommitEditor(); }
        // the editor holds plain lines: the word-processor shortcuts would only add formatting that is never saved
        else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key is Key.B or Key.I or Key.U or Key.E or Key.L or Key.R or Key.J) e.Handled = true;
    }

    // ---- rendering ---------------------------------------------------------

    private static DateOnly Today() => DateOnly.FromDateTime(DateTime.Today);
    private static string DayKey(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void Render(bool followDayChange = true)
    {
        if (_renderSuspend > 0) { _renderPending = true; return; }
        var s = _settings;
        var culture = CultureInfo.CurrentCulture;
        var today = Today();
        if (followDayChange)
            _anchor = BoardLayout.AdvanceAnchorOnDayChange(_anchor, _renderedToday, today, s);
        _renderedToday = today;
        ExtendRepeats();
        var grid = BoardLayout.Build(_anchor, _renderedToday, s);
        var byDay = _dayItems = _contentHidden ? [] : LoadItems(grid);
        var allCountdowns = _contentHidden || _countdowns is null ? [] : _countdowns.List();
        _countdownLabels = allCountdowns.Count == 0 ? [] : CountdownLabels(allCountdowns);
        var eventsByDay = _dayEvents = _contentHidden ? [] : LoadEvents(grid);
        (_itemsWithReminder, _eventsWithReminder) = _contentHidden ? ([], []) : LoadReminderOwnerIds();
        _eventTags = _contentHidden || _tags is null ? [] : _tags.GetAllEntityTags(EntityNames.Event);
        _itemTags = _contentHidden || _tags is null ? [] : _tags.GetAllEntityTags(EntityNames.Item);
        _cellBgs = _contentHidden ? [] : LoadCellBgs();
        _cells.Clear();
        _cellVisuals.Clear();
        _eventRowElements.Clear();
        _dragHighlightedDates.Clear();
        if (_drag is { Active: true }) _drag.RenderedDuringDrag = true;
        DateOnly? focused = FocusedDay;      // the cells are made anew below
        ApplyPalette();
        ApplySkin();
        // Where the panel lets the wallpaper through, the text gets some of the panel's colour right behind it. A shadow around the letters was tried: too weak on a white wallpaper, and slow.
        _backing = _skinShown is null ? _palette.Backing(s.BackgroundOpacity) : 0;
        var backing = _backing > 0 ? UiColors.Frozen(_palette.Panel, (byte)Math.Round(_backing * 255)) : null;
        HeadRow.Background = backing;

        // frame: background, opacity, shadow
        Frame.Background = UiColors.Frozen(_palette.Panel, (byte)Math.Round(s.BackgroundOpacity * 255));
        var wantMargin = new Thickness(s.Shadow ? 12 : 0);
        if (Frame.Margin != wantMargin) Frame.Margin = wantMargin;
        var wantEffect = s.Shadow ? FrameShadow : null;
        if (!ReferenceEquals(Frame.Effect, wantEffect)) Frame.Effect = wantEffect;

        var text = UiColors.Frozen(_palette.Text);
        var muted = UiColors.Frozen(_palette.Muted);
        var off = UiColors.Frozen(_palette.OffDay);
        var font = ResolveFont(s.FontFamily);

        foreach (var tb in new[] { MonthTitle, TodayText }) { tb.Foreground = text; tb.FontFamily = font; }      // the glyphs keep their own icon font
        if (!_syncRunning) SyncIcon.Stroke = text;
        RenderSyncResult();
        MonthTitle.FontSize = s.FontSize + 7;
        MonthTitle.Text = FormatTitle(grid, culture) + (_contentHidden ? "  🔒" : _hidePrivateTags ? "  👁" : "");
        var activeFilterTag = _filterTagId is not null && _tags is not null ? _tags.Get(_filterTagId) : null;
        if (activeFilterTag is not null && !activeFilterTag.Deleted)
        {
            TopicFilterText.Text = (_filterDimMode ? $"#{activeFilterTag.Name} 강조 중  ✕" : $"#{activeFilterTag.Name}만 표시 중  ✕");
            var fc = UiColors.Parse(activeFilterTag.Color, Color.FromRgb(0x2F, 0x8C, 0xFF));
            TopicFilterBadge.Background = UiColors.Frozen(WithAlpha(fc, 0x66));
            TopicFilterBadge.BorderBrush = UiColors.Frozen(WithAlpha(fc, 0xCC));
            TopicFilterBadge.Visibility = Visibility.Visible;
        }
        else
        {
            if (_filterTagId is not null) _filterTagId = null;
            TopicFilterBadge.Visibility = Visibility.Collapsed;
        }

        // grid
        GridHost.Children.Clear();
        GridHost.RowDefinitions.Clear();
        GridHost.ColumnDefinitions.Clear();
        int colOffset = grid.HasWeekNumbers ? 1 : 0;
        if (grid.HasWeekNumbers) GridHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int c = 0; c < grid.Columns; c++) GridHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        GridHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, SharedSizeGroup = NotePanelView.WeekdayRow });
        // Multi-row modes give this week a bit more vertical room; single-week modes fill the board.
        foreach (var row in grid.Rows)
            GridHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(grid.Rows.Count > 1 && row.Cells.Any(c => c.IsToday) ? 1.25 : 1, GridUnitType.Star) });

        double headerSize = Math.Max(9, s.FontSize - 2);
        if (backing is not null) Across(0, new Border { Background = backing });
        for (int c = 0; c < grid.Columns; c++)
        {
            var dow = grid.HeaderDays[c];
            bool isOff = s.ShowOffDays && s.IsOffDay(dow);
            var label = new TextBlock
            {
                Text = culture.DateTimeFormat.GetAbbreviatedDayName(dow),
                Foreground = !isOff ? muted : dow == DayOfWeek.Saturday ? UiColors.Frozen(_palette.Saturday) : off, FontFamily = font, FontSize = headerSize,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(s.CellGap / 2.0 + CellLine + CellInset, 0, 0, 6),      // above the day numbers
            };
            Place(label, 0, c + colOffset);
        }
        // hairlines under the weekday labels and between the weeks, and a faint band behind this week
        void Across(int row, FrameworkElement e)
        {
            e.IsHitTestVisible = false;
            e.Margin = new Thickness(s.CellGap / 2.0, 0, s.CellGap / 2.0, 0);
            Grid.SetColumnSpan(e, grid.Columns);
            Place(e, row, colOffset);
        }
        for (int r = 0; r <= grid.Rows.Count; r++)
        {
            if (r > 0 && grid.Rows.Count > 1 && grid.Rows[r - 1].Cells.Any(c => c.IsToday)) Across(r, new Border { Background = UiColors.Frozen(_palette.Text, 0x0A) });
            if (r < grid.Rows.Count) Across(r, new Border { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Background = UiColors.Frozen(_palette.Text, 0x22) });
        }

        double dayFont = s.FontSize;
        _weeks.Clear();
        for (int r = 0; r < grid.Rows.Count; r++)
        {
            var row = grid.Rows[r];
            if (grid.HasWeekNumbers)
                Place(new TextBlock
                {
                    Text = row.WeekNumber?.ToString(CultureInfo.InvariantCulture), Foreground = muted,
                    FontFamily = font, FontSize = headerSize, Margin = new Thickness(0, 6, 8, 0), VerticalAlignment = VerticalAlignment.Top,
                }, r + 1, 0);

            var cells = row.Cells.Select(cell => MakeCell(cell, byDay.GetValueOrDefault(cell.Date) ?? [], eventsByDay.GetValueOrDefault(cell.Date) ?? [], s, text, off, font, dayFont)).ToList();
            var week = new WeekPanel(cells, MakeBars(row, eventsByDay, text, font), s.CellGap / 2.0 + CellLine, HeadHeight(dayFont), LineHeight(font));
            _weeks.Add((row, week));
            Grid.SetColumnSpan(week, grid.Columns);
            Place(week, r + 1, colOffset);
        }

        RenderCountdownBar(allCountdowns, text, muted, font, NotePanel.TitleSize(s.FontSize));
        UpdateNotePanel();
        FillDayList();
        if (focused is { } day) FocusDay(day);
    }

    /// <summary>How much of the panel's colour is behind the text, over the panel itself.</summary>
    private double _backing;

    /// <summary>A cell's own colour laid over the backing.</summary>
    private SolidColorBrush Backed(Color c)
    {
        double a = c.A / 255.0, all = a + (1 - a) * _backing;
        byte Mix(byte own, byte panel) => (byte)Math.Round((own * a + panel * (1 - a) * _backing) / all);
        return UiColors.Frozen(Color.FromArgb((byte)Math.Round(all * 255), Mix(c.R, _palette.Panel.R), Mix(c.G, _palette.Panel.G), Mix(c.B, _palette.Panel.B)));
    }

    // ---- the keyboard ---------------------------------------------------------------

    private bool _editorByKey;

    /// <summary>The day whose cell has the keyboard's focus.</summary>
    internal DateOnly? FocusedDay => FocusManager.GetFocusedElement(this) is NamedBorder { Tag: DateOnly day } ? day : null;

    /// <summary>Give a day's cell the focus; false when it is not on the board. While another window is in use the cell only gets it once the board is.</summary>
    internal bool FocusDay(DateOnly day)
    {
        if (!_cells.TryGetValue(day, out var cell)) return false;
        FocusManager.SetFocusedElement(this, cell);
        if (IsActive) cell.Focus();
        return true;
    }

    internal DateOnly? DevEditing => _editingDay;

    /// <summary>Dev aid: press a key on the day that has the focus.</summary>
    internal void DevKey(Key key, PresentationSource source)
    {
        var on = FocusedDay is { } day ? (UIElement)_cells[day] : this;
        on.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
    }

    /// <summary>Dev aid: what a screen reader is told about a day.</summary>
    internal string? DevCellName(DateOnly day) => _cells.TryGetValue(day, out var cell) ? System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(cell)?.GetName() : null;

    /// <summary>Arrows go from day to day, over the edge of the month too; Page Up/Down change the month, Enter writes, Space lists the day, the menu key opens its menu.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _editMode || _editingDay is not null || IsDragging) return;
        bool menuKey = e.Key == Key.Apps || (e.Key == Key.System && e.SystemKey == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift);
        if (!menuKey && Keyboard.Modifiers != ModifierKeys.None) return;
        int step = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -7, Key.Down => 7, _ => 0 };
        if (FocusedDay is not { } day)
        {
            // from the window itself the first arrow only goes to today, or to the first day of another month
            if (step != 0 && ReferenceEquals(e.OriginalSource, this) && _cells.Count > 0) e.Handled = FocusDay(_cells.ContainsKey(_renderedToday) ? _renderedToday : _cells.Keys.Min());
            return;
        }
        e.Handled = true;
        if (step != 0) MoveFocus(day, day.AddDays(step));
        else if (e.Key == Key.PageUp) MoveFocus(day, day.AddMonths(-1));
        else if (e.Key == Key.PageDown) MoveFocus(day, day.AddMonths(1));
        else if (e.Key == Key.Enter) { OpenEditor(day); _editorByKey = _editingDay is not null; }
        else if (e.Key == Key.Space) ShowDayList(day);
        else if (menuKey) { if (Guard()) OpenDayMenu(day); }
        else e.Handled = false;
    }

    private void MoveFocus(DateOnly from, DateOnly to)
    {
        CloseDayList();
        for (int i = 0; i < 12 && !_cells.ContainsKey(to); i++) Navigate(to < from ? -1 : 1);
        if (!FocusDay(to)) Focus();
    }

    /// <summary>The menu of a day under its cell, with its events, which the keyboard cannot reach on their own.</summary>
    private void OpenDayMenu(DateOnly day)
    {
        var menu = BuildCellMenu(day);
        var events = (_dayEvents.GetValueOrDefault(day) ?? []).Where(o => MatchesTopicFilter(_eventTags.GetValueOrDefault(o.Event.Id))).ToList();
        if (events.Count > 0) menu.Items.Add(ModernUi.MenuDivider());
        foreach (var occ in events)
            menu.Items.Add(ModernUi.MenuEntry(IsMaskedPrivate(_eventTags.GetValueOrDefault(occ.Event.Id)) ? "🔒 비공개 일정" : occ.Event.Title, ModernUi.Icons.Edit, () => EditEvent(occ)));
        menu.PlacementTarget = _cells[day];
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Center;
        menu.IsOpen = true;
    }

    /// <summary>After an editor that was opened with the keyboard the focus goes back to its day.</summary>
    private void ReturnFocus(DateOnly day)
    {
        if (_editorByKey) FocusDay(day);
        _editorByKey = false;
    }

    // ---- all lines of one day ------------------------------------------------------

    private DateOnly? _listDay;
    private Dictionary<DateOnly, List<Item>> _dayItems = [];
    private Dictionary<DateOnly, List<EventOccurrence>> _dayEvents = [];

    /// <summary>Show every line of a day over its cell, for the days that have more than fits. The lines work like the ones in the cells.</summary>
    internal void ShowDayList(DateOnly day)
    {
        if (_editMode || _editingDay is not null || !Guard()) return;
        CancelDrag();
        CloseChatPromptBox();
        _listDay = day;
        ClearIconHoles();      // an icon hole must not cut through the list
        Activate();
        FillDayList();
    }

    internal void CloseDayList()
    {
        if (_listDay is null) return;
        _listDay = null;
        DayListLines.Children.Clear();
        DayListLayer.Visibility = Visibility.Collapsed;
    }

    /// <summary>Fill the open list, again after every change; close it when its day is no longer shown or the content is locked.</summary>
    private void FillDayList()
    {
        if (_listDay is not { } day) return;
        if (_contentHidden || !_cells.TryGetValue(day, out var cell)) { CloseDayList(); return; }
        var (items, events) = (_dayItems.GetValueOrDefault(day) ?? [], _dayEvents.GetValueOrDefault(day) ?? []);
        DayListLines.Children.Clear();
        var font = ResolveFont(_settings.FontFamily);
        foreach (var line in DayLines(day, items, events, withBars: true, font: font)) DayListLines.Children.Add(line);

        DayListPanel.Background = UiColors.Frozen(_palette.Text.Over(_palette.Panel, 0.06), 0xFA);
        DayListPanel.BorderBrush = UiColors.Frozen(_palette.TodayLine);
        DayListTitle.Foreground = UiColors.Frozen(_palette.Text);
        DayListTitle.FontFamily = font;
        DayListTitle.FontSize = NotePanel.TitleSize(_settings.FontSize);
        DayListTitle.Text = $"{day.ToString("M", CultureInfo.CurrentCulture)} {CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day.DayOfWeek)} · {DayListLines.Children.Count}개";
        DayListLayer.Visibility = Visibility.Visible;

        Root.UpdateLayout();
        double rw = Root.ActualWidth, rh = Root.ActualHeight;
        var at = cell.TransformToAncestor(Root).Transform(new Point());
        DayListPanel.Width = Math.Min(Math.Max(cell.ActualWidth, 260), Math.Max(150, rw - 8));
        DayListPanel.MaxHeight = Math.Max(120, rh - 8);
        DayListPanel.Measure(new System.Windows.Size(DayListPanel.Width, DayListPanel.MaxHeight));
        DayListPanel.Margin = new Thickness(
            Math.Clamp(at.X, 4, Math.Max(4, rw - DayListPanel.Width - 4)),
            Math.Clamp(at.Y, 4, Math.Max(4, rh - DayListPanel.DesiredSize.Height - 4)), 0, 0);
    }

    /// <summary>Dev aid: per day the lines it has, the ones left out, and whether every line shown lies whole inside its cell.</summary>
    internal Dictionary<DateOnly, (int Lines, int Hidden, bool Whole, IReadOnlyList<string> Texts)> DevCells()
    {
        var result = new Dictionary<DateOnly, (int, int, bool, IReadOnlyList<string>)>();
        foreach (var (row, week) in _weeks)
            for (int c = 0; c < row.Cells.Count; c++)
            {
                if (!_cells.TryGetValue(row.Cells[c].Date, out var border) || border.Child is not CellPanel panel) continue;
                int bars = week.Bars.Count(b => b.Span.From <= c && c <= b.Span.To);
                var shown = week.ShownBars.Where(b => b.Span.From <= c && c <= b.Span.To).Select(b => b.Element)
                    .Concat(panel.Children.OfType<Border>().Where(l => l.Visibility == Visibility.Visible))
                    .Select(l => (Text: LineText(l), Top: l.TranslatePoint(new Point(), border).Y, Bottom: l.TranslatePoint(new Point(0, l.ActualHeight), border).Y)).OrderBy(l => l.Top).ToList();
                result[row.Cells[c].Date] = (panel.LineCount + bars, panel.Hidden,
                    shown.Count + panel.Hidden == panel.LineCount + bars && shown.All(l => l.Bottom <= border.ActualHeight + 0.5) && shown.Zip(shown.Skip(1)).All(p => p.First.Bottom <= p.Second.Top + 0.5),
                    shown.Select(l => l.Text).ToList());
            }
        return result;
    }

    /// <summary>Dev aid: the bars on the board, week by week: first and last day, text and opacity.</summary>
    internal List<(DateOnly From, DateOnly To, string Text, double Opacity)> DevBars() =>
        [.. _weeks.SelectMany(w => w.Panel.ShownBars.Select(b => (w.Row.Cells[b.Span.From].Date, w.Row.Cells[b.Span.To].Date, LineText(b.Element), b.Element.Opacity)))];

    /// <summary>Dev aid: per day, the head opacity and each cell line's text and opacity (excluding week bars).</summary>
    internal Dictionary<DateOnly, (double HeadOpacity, IReadOnlyList<(string Text, double Opacity)> Lines)> DevCellTones()
    {
        var result = new Dictionary<DateOnly, (double, IReadOnlyList<(string, double)>)>();
        foreach (var (date, border) in _cells)
        {
            if (border.Child is not CellPanel panel) continue;
            double headOpacity = panel.Children.OfType<CellHead>().FirstOrDefault()?.Opacity ?? 1.0;
            var lines = panel.Children.OfType<Border>().Select(l => (LineText(l), l.Opacity)).ToList();
            result[date] = (headOpacity, lines);
        }
        return result;
    }

    internal IReadOnlyList<string>? DevDayList() => _listDay is null ? null : DayListLines.Children.OfType<DependencyObject>().Select(LineText).ToList();

    private static string LineText(DependencyObject line) =>
        line is TextBlock t ? new TextRange(t.ContentStart, t.ContentEnd).Text
        : string.Concat(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(line)).Select(i => LineText(VisualTreeHelper.GetChild(line, i))));

    private void DayListScrim_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 1) CloseDayList();      // not on the second half of a double-click on "+N"
    }

    private void DayListPanel_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2 && _listDay is { } day) { UndoFirstClick(); OpenEditor(day); }
    }

    /// <summary>Work out the colours for the current settings and hand them to the header (its brushes are resources of the window).</summary>
    private void ApplyPalette()
    {
        _palette = UiColors.Palette(_settings);
        if (_appliedPalette != _palette)
        {
            _appliedPalette = _palette;
            foreach (var (key, color, alpha) in new[]
                     {
                         ("BoardText", _palette.Text, 0xFF), ("BoardMuted", _palette.Muted, 0xFF), ("BoardLink", _palette.Link, 0xFF),
                         ("BoardSoft", _palette.Text, 0x14), ("BoardHover", _palette.Text, 0x24), ("BoardControl", _palette.Text, 0x66), ("BoardFocus", _palette.Focus, 0xFF),
                     })
                Resources[key] = UiColors.Frozen(color, (byte)alpha);
        }
        if (_appliedFontSize != _settings.FontSize)
        {
            _appliedFontSize = _settings.FontSize;
            double size = Math.Round(14 + _settings.FontSize * 1.2);
            (Resources["HeadSize"], Resources["HeadRound"]) = (size, new CornerRadius(size / 2));
            (Resources["HeadFont"], Resources["HeadIcon"]) = (NotePanel.TitleSize(_settings.FontSize), Math.Max(12, _settings.FontSize));
        }
    }

    private void HeadMiddle_SizeChanged(object sender, SizeChangedEventArgs e) => PlaceHeader();

    /// <summary>The chat box takes what the title and the buttons leave, up to its full width; the countdowns stand beside the title if they fit there on one line, else under the calendar.</summary>
    private void PlaceHeader()
    {
        double room = HeadMiddle.ActualWidth - ChatPromptBar.Margin.Right - 10, chat = Math.Min(Math.Round(_settings.FontSize * 18), room);
        ChatPromptBar.Visibility = chat >= 60 ? Visibility.Visible : Visibility.Collapsed;
        if (chat >= 60) ChatPromptBar.Width = chat;

        CountdownBar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        bool top = CountdownBar.Children.Count > 0 && CountdownBar.DesiredSize.Width + CountdownTop.Margin.Left <= room - chat;
        var (to, from) = top ? (CountdownTop, CountdownBottom) : (CountdownBottom, CountdownTop);
        if (ReferenceEquals(from.Child, CountdownBar)) (from.Child, to.Child) = (null, CountdownBar);
        CountdownBar.Background = top || _backing == 0 ? null : UiColors.Frozen(_palette.Panel, (byte)Math.Round(_backing * 255));
        CountdownBar.Margin = new Thickness(0, top || CountdownBar.Children.Count == 0 ? 0 : 6, 0, 0);
    }

    private Dictionary<string, string> _countdownLabels = [];
    private Dictionary<DateOnly, string> _cellBgs = [];
    private const string CellBgPrefix = "cell.bg.";

    private static string CellBgKey(DateOnly day) => CellBgPrefix + DayKey(day);

    private string? GetCellBg(DateOnly day) => _store?.GetString(CellBgKey(day));

    private void SetCellBg(DateOnly day, string? hex)
    {
        if (_store is null) return;
        if (string.IsNullOrWhiteSpace(hex)) _store.Remove(CellBgKey(day));
        else _store.SetString(CellBgKey(day), hex);
    }

    private Dictionary<DateOnly, string> LoadCellBgs()
    {
        var map = new Dictionary<DateOnly, string>();
        if (_store is null) return map;
        foreach (var (k, v) in _store.GetAll(CellBgPrefix))
            if (DateOnly.TryParseExact(k.AsSpan(CellBgPrefix.Length), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                map[d] = v;
        return map;
    }

    /// <summary>"D-12" per countdown id, for the items that count down to a day.</summary>
    private Dictionary<string, string> CountdownLabels(IReadOnlyList<Countdown> countdowns)
    {
        var map = new Dictionary<string, string>();
        foreach (var cd in countdowns)
            if (CountdownCalc.Compute(cd, _renderedToday) is { } st) map[cd.Id] = st.Label;
        return map;
    }

    /// <summary>Once a day: create the occurrences of repeating items that now fall inside the one-year window.</summary>
    private void ExtendRepeats()
    {
        if (_itemSeries is null || _extendedOn == _renderedToday) return;
        _extendedOn = _renderedToday;
        try { if (_itemSeries.Extend(_renderedToday) > 0) RemindersChanged?.Invoke(); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { Log("extend repeats: " + ex.Message); }
    }

    /// <summary>The strip under the grid: the countdowns that asked to be shown there, nearest first.</summary>
    private void RenderCountdownBar(IReadOnlyList<Countdown> countdowns, WpfBrush text, WpfBrush muted, FontFamily font, double size)
    {
        CountdownBar.Children.Clear();
        var shown = countdowns.Count == 0 ? []
            : CountdownCalc.Ordered(countdowns.Where(c => c.ShowBottom), _renderedToday);
        foreach (var (cd, status) in shown)
        {
            // one chip per countdown: the "D-12" label in bold, then the title; D-Day itself gets the accent fill
            bool isDay = status.Days == 0 && !status.Elapsed;
            string summary = CountdownCalc.Summary(cd, status);
            string rest = summary.StartsWith(status.Label, StringComparison.Ordinal) ? summary[status.Label.Length..] : " " + summary;
            var tb = new TextBlock { Foreground = isDay ? Brushes.White : text, FontFamily = font, FontSize = size, VerticalAlignment = VerticalAlignment.Center };
            var label = new Run(status.Label) { FontWeight = FontWeights.Bold };
            Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
            tb.Inlines.Add(label);
            tb.Inlines.Add(new Run(rest) { Foreground = isDay ? Brushes.White : muted });
            CountdownBar.Children.Add(new Border
            {
                Child = tb, CornerRadius = new CornerRadius(size), Padding = new Thickness(9, 2, 10, 3), Margin = new Thickness(0, 2, 6, 2),
                Background = isDay ? UiColors.Frozen(BoardPalette.Today) : UiColors.Frozen(_palette.Text, 0x14), ToolTip = summary,
            });
        }
        PlaceHeader();
    }

    private Dictionary<DateOnly, List<Item>> LoadItems(BoardGrid grid)
    {
        var result = new Dictionary<DateOnly, List<Item>>();
        if (_items is null || grid.Rows.Count == 0) return result;
        var first = grid.Rows[0].Cells[0].Date;
        var last = grid.Rows[^1].Cells[^1].Date;
        foreach (var item in _items.GetRange(DayKey(first), DayKey(last)))
            if (DateOnly.TryParseExact(item.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                (result.TryGetValue(d, out var list) ? list : result[d] = []).Add(item);
        return result;
    }

    private Dictionary<DateOnly, List<EventOccurrence>> LoadEvents(BoardGrid grid)
    {
        var result = new Dictionary<DateOnly, List<EventOccurrence>>();
        if (_events is null || grid.Rows.Count == 0) return result;
        var first = grid.Rows[0].Cells[0].Date;
        var last = grid.Rows[^1].Cells[^1].Date;
        Func<DateOnly, bool>? isDayOff = _calendar is null ? null : _calendar.Holidays.IsDayOff;
        foreach (var occ in EventOccurrences.Expand(_events.GetAllActive(), _events.GetExceptions(), first, last, isDayOff))
            for (var d = occ.Date > first ? occ.Date : first; d <= occ.EndDate && d <= last; d = d.AddDays(1))
                (result.TryGetValue(d, out var list) ? list : result[d] = []).Add(occ);
        return result;
    }

    private (HashSet<string> Items, HashSet<string> Events) LoadReminderOwnerIds()
    {
        var items = new HashSet<string>();
        var events = new HashSet<string>();
        if (_reminders is null) return (items, events);
        foreach (var r in _reminders.ListAll())
        {
            if (r.OwnerType == ReminderOwner.Item) items.Add(r.OwnerId);
            else if (r.OwnerType == ReminderOwner.Event) events.Add(r.OwnerId);
        }
        return (items, events);
    }

    private readonly List<(BoardRow Row, WeekPanel Panel)> _weeks = [];

    /// <summary>The height of a cell's first line, and of each line under it.</summary>
    private static double HeadHeight(double dayFont) => Math.Round(dayFont * 1.5);
    private double LineHeight(FontFamily font) => Math.Round(Math.Max(1.3, font.LineSpacing) * NotePanel.TitleSize(_settings.FontSize)) + _settings.LineGap;

    /// <summary>The events of several days that touch a week, as bars: the ones that started first on top, of those the longest.</summary>
    private List<(WeekFit.Bar, FrameworkElement)> MakeBars(BoardRow row, Dictionary<DateOnly, List<EventOccurrence>> events, WpfBrush text, FontFamily font)
    {
        int first = row.Cells.TakeWhile(c => c.IsBlank).Count(), last = row.Cells.Count - 1 - row.Cells.Reverse().TakeWhile(c => c.IsBlank).Count();
        var bars = new List<(WeekFit.Bar, FrameworkElement)>();
        if (first > last) return bars;
        var start = row.Cells[0].Date;
        int Column(DateOnly d) => Math.Clamp(d.DayNumber - start.DayNumber, first, last);
        foreach (var occ in row.Cells.Skip(first).Take(last - first + 1).SelectMany(c => events.GetValueOrDefault(c.Date) ?? []).Where(o => o.IsMultiDay).Distinct().OrderBy(o => o.Date).ThenByDescending(o => o.EndDate))
        {
            bool matches = MatchesTopicFilter(_eventTags.GetValueOrDefault(occ.Event.Id));
            if (!matches && !_filterDimMode) continue;
            var span = new WeekFit.Bar(Column(occ.Date), Column(occ.EndDate));
            var bar = MakeEventLine(occ, row.Cells[span.From].Date, text, font, NotePanel.TitleSize(_settings.FontSize), asBar: true);
            if (!matches) bar.Opacity = Math.Min(bar.Opacity, 0.25);
            else if (row.Cells.Skip(span.From).Take(span.To - span.From + 1).All(c => !c.InAnchorMonth)) bar.Opacity = Math.Min(bar.Opacity, CellVisualTone.OtherMonthOpacity);
            bars.Add((span, bar));
        }
        return bars;
    }

    private Border MakeCell(BoardCell cell, List<Item> items, List<EventOccurrence> events, BoardSettings s, WpfBrush text, WpfBrush off,
                               FontFamily font, double size)
    {
        bool isHighlighted = _highlightedDay == cell.Date;
        var border = new NamedBorder
        {
            Margin = new Thickness(s.CellGap / 2.0),
            CornerRadius = new CornerRadius(7), FocusVisualStyle = null,      // the outline changes its colour instead
            Background = Brushes.Transparent,          // transparent (not null) so empty cells are clickable
            BorderBrush = isHighlighted ? Brush("#FFC857", Colors.Gold) : cell.IsToday ? UiColors.Frozen(_palette.TodayLine) : Brushes.Transparent,
            BorderThickness = new Thickness(CellLine),      // always there, so nothing moves when it gets a colour
            ClipToBounds = true,
        };
        if (cell.IsBlank) return border;

        var info = _calendar?.Get(cell.Date);
        bool isPast = cell.Date < _renderedToday;
        bool isHoliday = s.ShowHolidays && info?.IsDayOff == true;
        bool isDayOffCell = isHoliday || (s.ShowOffDays && cell.IsOffDay);

        if (_cellBgs.TryGetValue(cell.Date, out var cellBgHex) && UiColors.Parse(cellBgHex, Colors.Transparent) is { A: > 0 } cc)
            border.Background = UiColors.Frozen(WithAlpha(cc, 0x66));
        else if (isHighlighted)
            border.Background = UiColors.Frozen(Color.FromArgb(0x38, 0xFF, 0xC8, 0x57));
        else if (cell.IsToday)
            border.Background = UiColors.Frozen(BoardPalette.Today, 0x33);
        else if (isDayOffCell && !string.IsNullOrWhiteSpace(s.HolidayBgColor))
        {
            var hc = UiColors.Parse(s.HolidayBgColor, Colors.Transparent);
            if (hc.A > 0) border.Background = UiColors.Frozen(WithAlpha(hc, (byte)(isPast ? 0x26 : 0x44)));
        }

        bool ownColor = border.Background is SolidColorBrush { Color.A: > 0 };
        if (_backing > 0 && ownColor) border.Background = Backed(((SolidColorBrush)border.Background).Color);

        // "M/d" on the 1st only where the view can span months; a fixed month needs no label.
        bool floatingLike = s.Mode is DisplayMode.FloatingMonth or DisplayMode.FixedWeek or DisplayMode.FloatingWeek;
        string label = cell.IsMonthStart && floatingLike
            ? $"{cell.Date.Month}/{cell.Date.Day}"
            : cell.Date.Day.ToString(CultureInfo.InvariantCulture);

        WpfBrush numberBrush = isHoliday ? UiColors.Frozen(_palette.Holiday) : !s.ShowOffDays || !cell.IsOffDay ? text
            : cell.Date.DayOfWeek == DayOfWeek.Saturday ? UiColors.Frozen(_palette.Saturday) : off;

        var number = new TextBlock
        {
            Text = label, FontFamily = font, FontSize = size, FontWeight = FontWeights.SemiBold,
            Foreground = numberBrush,
            Margin = new Thickness(CellInset, 0, 0, 0),
        };
        FrameworkElement head = number;
        if (cell.IsToday)
        {
            // today's number sits on a filled accent pill: the strongest mark on the board, found at a glance
            number.Margin = new Thickness(0);
            number.Foreground = Brushes.White;
            number.FontWeight = FontWeights.Bold;
            number.HorizontalAlignment = HorizontalAlignment.Center;
            number.VerticalAlignment = VerticalAlignment.Center;
            head = new Border
            {
                Background = UiColors.Frozen(BoardPalette.Today), Child = number,
                MinWidth = Math.Round(size * 1.85), Height = Math.Round(size * 1.45), CornerRadius = new CornerRadius(size * 0.75),
                Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(1, 0, 0, 0),
            };
        }

        double itemSize = NotePanel.TitleSize(size);
        bool hasOpenTodo = items.Any(i => !i.Done && !i.IsJournal && MatchesTopicFilter(_itemTags.GetValueOrDefault(i.Id)));
        var more = new TextBlock
        {
            Foreground = UiColors.Frozen(_palette.Link), FontFamily = font, FontSize = itemSize, FontWeight = FontWeights.Bold, Padding = new Thickness(CellInset, s.LineGap, CellInset, 0),
            Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "그날 전체 보기",
            Visibility = Visibility.Hidden,
            Opacity = CellVisualTone.MoreLinkOpacity(isPast, hasOpenTodo, _palette.IsLight, cell.InAnchorMonth),
        };
        more.MouseLeftButtonDown += (_, e) => { if (_editMode) return; e.Handled = true; ShowDayList(cell.Date); };
        var cellHead = MakeHead(number, head, info, s, font, size);
        cellHead.Opacity = CellVisualTone.HeadOpacity(isPast, _palette.IsLight, cell.InAnchorMonth);
        var content = new CellPanel(cellHead, DayLines(cell.Date, items, events, withBars: false, inAnchorMonth: cell.InAnchorMonth, font: font), more, LineHeight(font))
        {
            Background = _backing > 0 && !ownColor ? UiColors.Frozen(_palette.Panel, (byte)Math.Round(_backing * 255)) : null,
            Opacity = cell.InAnchorMonth ? 1.0 : CellVisualTone.OtherMonthOpacity,
        };
        border.Child = content;

        var tip = new List<string>();
        if (info?.Lunar is { } lunar) tip.Add($"음력 {lunar.ToShortString()}");
        if (info?.Term is { } term) tip.Add($"{term.Name} ({term.Kst:M/d HH:mm})");
        if (info is not null) tip.AddRange(info.Holidays.Select(h => h.IsDayOff ? $"{h.Name} (휴일)" : h.Name));
        tip.AddRange(events.Select(o =>
        {
            string tagSuffix = _eventTags.TryGetValue(o.Event.Id, out var tl) && tl.Count > 0 ? "  " + string.Join(" ", tl.Select(t => "#" + t.Name)) : "";
            return "◷ " + (o.StartTime is { } st ? $"{st:HH:mm} " : "") + o.Event.Title + tagSuffix;
        }));
        tip.AddRange(items.Select(i =>
        {
            string tagSuffix = _itemTags.TryGetValue(i.Id, out var tl) && tl.Count > 0 ? "  " + string.Join(" ", tl.Select(t => "#" + t.Name)) : "";
            return (i.Done ? "✓ " : "• ") + i.Content + tagSuffix;
        }));
        if (tip.Count > 0) border.ToolTip = string.Join("\n", tip);
        border.Tag = cell.Date;
        border.Focusable = true;
        System.Windows.Automation.AutomationProperties.SetName(border, string.Join(", ", new[]
        {
            cell.Date.ToString("M", CultureInfo.CurrentCulture) + " " + CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(cell.Date.DayOfWeek),
            cell.IsToday ? "오늘" : "", info is null ? "" : string.Join(", ", info.Holidays.Select(h => h.Name)),
            events.Count > 0 ? $"일정 {events.Count}개" : "", items.Count > 0 ? $"할 일 {items.Count}개" : "",
        }.Where(p => p.Length > 0)));
        var restLine = border.BorderBrush;
        border.GotKeyboardFocus += (_, _) => border.BorderBrush = UiColors.Frozen(_palette.Focus);
        border.LostKeyboardFocus += (_, _) => border.BorderBrush = restLine;
        OnRightClick(border, () => BuildCellMenu(cell.Date));
        // A single click does nothing (it used to open the editor, which fired by accident); double-click opens it.
        border.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2 && !_editMode && !e.Handled) { e.Handled = true; UndoFirstClick(); OpenEditor(cell.Date); } };
        // hover state layer: shows which day a double-click will open
        var restBg = border.Background;
        var restColor = (restBg as SolidColorBrush)?.Color ?? Colors.Transparent;
        var hoverBg = UiColors.Frozen(restColor.A < 0x14
            ? WithAlpha(((SolidColorBrush)text).Color, 0x14)
            : WithAlpha(restColor, (byte)Math.Min(0xFF, restColor.A + 0x1C)));
        border.MouseEnter += (_, _) =>
        {
            if (_editMode || IsDragging) return;
            border.Background = hoverBg;
            if (!_contentHidden) content.Corner = MakeAddButton(cell.Date);
        };
        border.MouseLeave += (_, _) =>
        {
            content.Corner = null;
            if (!IsDragging) border.Background = restBg;
        };
        _cells[cell.Date] = border;
        _cellVisuals[cell.Date] = new CellVisual(border, restBg, border.BorderBrush);
        return border;
    }

    /// <summary>The "+" in the corner of the cell under the mouse: one click opens the same editor as a double-click on the cell.</summary>
    private Button MakeAddButton(DateOnly day)
    {
        double size = NotePanel.TitleSize(_settings.FontSize);
        var add = new Button
        {
            Style = (Style)Resources["NavBtn"], MinWidth = 0, Width = Math.Round(size * 1.85), Height = Math.Round(size * 1.6), Focusable = false, ToolTip = "할 일 적기 (더블 클릭과 같음)",
            Background = UiColors.Frozen(_palette.Text, 0x24),
            Content = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(ModernUi.Icons.Plus), Stroke = UiColors.Frozen(_palette.Text), StrokeThickness = 1.8, Width = size * 0.75, Height = size * 0.75, Stretch = Stretch.Uniform,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            },
        };
        add.Click += (_, e) => { e.Handled = true; OpenEditor(day); };
        return add;
    }

    /// <summary>Open a menu that is only built when it is asked for: there are a hundred lines on a full month.</summary>
    private void OnRightClick(FrameworkElement on, Func<ContextMenu> make) => on.MouseRightButtonUp += (_, e) =>
    {
        if (e.Handled || _contentHidden && !Guard()) return;
        e.Handled = true;
        OpenMenu(make());
    };

    private static void OpenMenu(ContextMenu menu)
    {
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>The events and to-dos of a day, in the order they are shown, without those the topic filter hides.</summary>
    /// <param name="withBars">Also the events of several days, which the week shows as bars across its cells.</param>
    private List<FrameworkElement> DayLines(DateOnly day, List<Item> items, List<EventOccurrence> events, bool withBars, bool inAnchorMonth = true, FontFamily? font = null)
    {
        var s = _settings;
        var (text, resolvedFont, size) = (UiColors.Frozen(_palette.Text), font ?? ResolveFont(s.FontFamily), NotePanel.TitleSize(s.FontSize));
        var lines = new List<FrameworkElement>();
        void Add(List<Tag>? tags, Func<FrameworkElement> make)
        {
            bool matches = MatchesTopicFilter(tags);
            if (!matches && !_filterDimMode) return;
            var line = make();
            if (!matches) line.Opacity = Math.Min(line.Opacity, 0.25);
            lines.Add(line);
        }

        foreach (var occ in events.Where(o => withBars || !o.IsMultiDay)) Add(_eventTags.GetValueOrDefault(occ.Event.Id), () => MakeEventLine(occ, day, text, resolvedFont, size, asBar: false, inAnchorMonth: inAnchorMonth));
        var shown = s.ShowCompleted ? items : items.Where(i => !i.Done).ToList();
        if (s.MoveDoneToBottom) shown = shown.OrderBy(i => i.Done).ToList();   // stable: keeps the written order inside each group
        int n = 0;
        foreach (var item in shown) Add(_itemTags.GetValueOrDefault(item.Id), () => MakeLine(item, ++n, s, text, resolvedFont, size, day, inAnchorMonth: inAnchorMonth));
        return lines;
    }

    /// <summary>The width of a cell's outline, which is there but unseen except on today, and how far the day numbers are from it.</summary>
    private const double CellLine = 2, CellInset = 5;

    /// <summary>The first line of a cell: day number, one name (holiday, else solar term, else memorial day), lunar date.</summary>
    private CellHead MakeHead(TextBlock number, FrameworkElement mark, DayInfo? info, BoardSettings s, FontFamily font, double size)
    {
        TextBlock Small(string text, Rgb color, FontWeight weight) => new()
        {
            Text = text, FontFamily = font, FontSize = NotePanel.SmallSize(size), Foreground = UiColors.Frozen(color), FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var name = s.ShowHolidays && info?.HolidayName is { } hn ? Small(hn, _palette.Holiday, FontWeights.SemiBold)
            : s.ShowSolarTerms && info?.Term is { } t ? Small(t.Name, _palette.Term, FontWeights.SemiBold)
            : s.ShowFestivals && info?.FestivalName is { } fn ? Small(fn, _palette.Festival, FontWeights.SemiBold)
            : null;
        var lunar = s.ShowLunar && info?.Lunar is { } l ? Small(l.ToShortString(), _palette.Muted, FontWeights.Normal) : null;
        return new CellHead(number, mark, name, lunar) { Height = HeadHeight(size) };
    }

    private static readonly SolidColorBrush DefaultEventBrush = Brush("#9CC9FF", Colors.LightSkyBlue);

    /// <summary>A small mark at the end of a line (repeats, reminder set): a glyph of the icon font, not an emoji, which renders in its own
    /// palette and size on every Windows build.</summary>
    private TextBlock LineMark(string glyph, string tip, double size) => new()
    {
        Text = glyph, FontFamily = IconFont, Foreground = UiColors.Frozen(_palette.Muted), FontSize = Math.Max(8.0, size - 2.0),
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0), ToolTip = tip,
    };

    /// <summary>An event inside a day cell: coloured left bar, time (first day only), title, done/repeat/D-day/reminder marks.</summary>
    private bool MatchesTopicFilter(List<Tag>? tags) =>
        _filterTagId is null || (tags is not null && tags.Any(t => t.Id == _filterTagId));

    private bool IsMaskedPrivate(List<Tag>? tags) =>
        _hidePrivateTags && tags is not null && tags.Any(t => t.IsPrivate);

    /// <param name="day">The day of the line; of a bar the first day it covers in its week.</param>
    private FrameworkElement MakeEventLine(EventOccurrence occ, DateOnly day, WpfBrush text, FontFamily font, double size, bool asBar = false, bool inAnchorMonth = true)
    {
        bool past = asBar ? occ.EndDate < _renderedToday : day < _renderedToday;
        var rule = RecurrenceRule.From(occ.Event);
        bool routine = !occ.IsMultiDay && rule.IsRoutine;
        bool done = occ.Event.Done;
        double lineOpacity = CellVisualTone.EventOpacity(done, past, _palette.IsLight, inAnchorMonth);
        if (routine && lineOpacity >= 1.0) text = UiColors.Frozen(_palette.Muted);
        var tags = _eventTags.TryGetValue(occ.Event.Id, out var tl) ? tl : null;
        bool masked = IsMaskedPrivate(tags);
        var primaryTag = tags is { Count: > 0 } ? tags[0] : null;
        string? effectiveHex = occ.Event.Color ?? primaryTag?.Color;
        var color = effectiveHex is not null ? Brush(effectiveHex, Colors.LightSkyBlue) : DefaultEventBrush;
        string donePrefix = done ? "✓ " : "";
        string lead = day > occ.Date && !asBar ? "↳ " : "";
        string? time = day > occ.Date ? null : occ.StartTime is { } t ? $"{t:HH:mm}" : null;
        bool repeating = rule.IsRepeating;

        var tb = new TextBlock
        {
            Foreground = text, FontFamily = font, FontSize = size,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            TextDecorations = done ? TextDecorations.Strikethrough : null,
        };
        tb.Inlines.Add(new Run(donePrefix + lead));
        if (!masked && primaryTag is not null && _settings.TagDisplay == TagCellDisplay.Icon && !string.IsNullOrEmpty(primaryTag.Icon))
            tb.Inlines.Add(new Run(primaryTag.Icon + " "));
        else if (!masked && primaryTag is not null && _settings.TagDisplay is TagCellDisplay.ColorDot or TagCellDisplay.Icon
                 && occ.Event.Color is { } own && !own.Equals(primaryTag.Color, StringComparison.OrdinalIgnoreCase))      // else the bar has the topic's colour
            tb.Inlines.Add(new Run("● ") { Foreground = Brush(primaryTag.Color, Colors.LightSkyBlue), FontSize = Math.Max(7.5, size - 2.5) });
        if (time is not null)
        {
            // the start time is the scan key of a day: semibold and tabular so times line up across cells
            var tr = new Run(time + " ") { FontWeight = routine || past || done ? FontWeights.Normal : FontWeights.SemiBold };
            Typography.SetNumeralAlignment(tr, FontNumeralAlignment.Tabular);
            tb.Inlines.Add(tr);
        }
        tb.Inlines.Add(new Run(masked ? "🔒 비공개 일정" : occ.Event.Title) { FontWeight = asBar ? FontWeights.SemiBold : FontWeights.Normal });

        Border? leadingChip = !masked && primaryTag is not null && _settings.TagDisplay == TagCellDisplay.Chip
            ? CellTagChip(primaryTag, Math.Max(8.0, size - 2.5), text, font)
            : null;

        var marks = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (day == occ.Date && occ.Event.CountdownId is { } cdId && _countdownLabels.TryGetValue(cdId, out var dday))      // it counts to the first day
            marks.Children.Add(new TextBlock { Text = dday, Foreground = text, FontFamily = font, FontSize = size - 1, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 0, 0), ToolTip = "기념일까지 카운트다운" });
        if (repeating && !routine) marks.Children.Add(LineMark("\uE8EE", "반복 일정", size));
        if (_settings.ShowReminderMark && _eventsWithReminder.Contains(occ.Event.Id))
            marks.Children.Add(LineMark("\uEA8F", "알림 설정됨", size));
        if (asBar && day > occ.Date)
            marks.Children.Add(new TextBlock { Text = "이어짐", Foreground = UiColors.Frozen(_palette.Muted), FontFamily = font, FontSize = size, Margin = new Thickness(4, 0, 0, 0) });

        UIElement child;
        if (leadingChip is not null || marks.Children.Count > 0)
        {
            var g = new Grid();
            int col = 0;
            if (leadingChip is not null)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(leadingChip, col++);
                g.Children.Add(leadingChip);
            }
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            FrameworkElement body = marks.Children.Count > 0 ? new MarkedText(tb, marks, size * 7) : tb;
            Grid.SetColumn(body, col);
            g.Children.Add(body);
            child = g;
        }
        else
        {
            child = tb;
        }

        // a soft chip in the event's own colour (left bar + faint tint): fainter on past days, none for a done event or an everyday routine
        WpfBrush tint = done || routine
            ? Brushes.Transparent
            : UiColors.Frozen(WithAlpha(color.Color, (byte)(asBar ? (past ? 0x26 : 0x57) : past ? 0x16 : 0x38)));
        var row = new Border
        {
            Margin = new Thickness(1, _settings.LineGap, 1, 0), Padding = new Thickness(3, 0, 4, 0), CornerRadius = new CornerRadius(1, 4, 4, 1),
            BorderBrush = color, BorderThickness = new Thickness(3, 0, 0, 0), Background = tint,
            Opacity = lineOpacity,
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = child,
        };
        if (IsDraggedEvent(occ)) row.Opacity = Math.Min(row.Opacity, 0.35);
        _eventRowElements.Add((occ.Event.Id, occ.Date, row));
        string dragLabel = (time is not null ? time + " " : "") + (masked ? "🔒 비공개 일정" : occ.Event.Title);
        row.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (_editMode || _contentHidden) return;
            if (e.ClickCount >= 2) { CancelDrag(); UndoFirstClick(); EditEvent(occ); return; }
            // a bar moves by the day it is taken hold of
            if (e.ClickCount == 1) BeginDragPending(new DragState(null, occ, asBar ? HitTestCell(e.GetPosition(Root)) ?? day : day, e.GetPosition(Root), dragLabel, color, repeating, row));
        };
        if (asBar) row.ToolTip = $"◷ {dragLabel}\n{occ.Date:M/d} ~ {occ.EndDate:M/d}";
        OnRightClick(row, () => BuildEventMenu(occ));
        return row;
    }

    internal void NewEvent(DateOnly date) => RunEventEditor(null, date);
    private void EditEvent(EventOccurrence occ) => RunEventEditor(occ.Event.Id, occ.Date);

    private static Border CellTagChip(Tag tag, double fontSize, WpfBrush baseText, FontFamily font, double opacity = 1.0)
    {
        var c = UiColors.Parse(tag.Color, Colors.LightSkyBlue);
        var tc = (baseText as SolidColorBrush)?.Color ?? Colors.White;
        // Blend softly toward the board's text colour so the chip reads clearly without overpowering the title.
        var fg = Color.FromRgb(
            (byte)((c.R * 35 + tc.R * 65) / 100),
            (byte)((c.G * 35 + tc.G * 65) / 100),
            (byte)((c.B * 35 + tc.B * 65) / 100));
        return new Border
        {
            Background = UiColors.Frozen(WithAlpha(c, 0x1C)),
            BorderBrush = UiColors.Frozen(WithAlpha(c, 0x42)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(3.5, 0, 3.5, 0),
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = opacity,
            Child = new TextBlock
            {
                Text = "#" + tag.Name, Foreground = UiColors.Frozen(fg), FontFamily = font, FontSize = fontSize,
                Opacity = 0.82, VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private void RunEventEditor(string? eventId, DateOnly date)
    {
        if (_series is null || _editMode || !Guard()) return;
        CancelDrag();
        CloseChatPromptBox();
        if (_editingDay is not null) CommitEditor();
        var win = new EventEditorWindow(_series, eventId, date, _countdowns, _store, GetCellBg, SetCellBg, _tags, _settings.UnknownTag);
        win.ShowDialog();
        if (win.Changed)
        {
            RenderAfterChange();
            RemindersChanged?.Invoke();
            if (win.CountdownChanged) CountdownsChanged?.Invoke();
        }
        SendBack();
    }

    private void ToggleEventDone(EventOccurrence occ)
    {
        if (_events is null) return;
        bool nowDone = !occ.Event.Done;
        if (_events.SetDone(occ.Event.Id, nowDone) && nowDone && _settings.CompleteSound) Sounds.PlayComplete();
        RenderAfterChange();
    }

    private void DeleteEvent(EventOccurrence occ)
    {
        if (_series is null) return;
        bool hadCountdown = !string.IsNullOrEmpty(occ.Event.CountdownId);
        bool repeating = RecurrenceRule.From(occ.Event).IsRepeating;
        if (repeating)
        {
            switch (ScopeDialog.Ask(this, "삭제"))
            {
                case SeriesScope.This: _series.DeleteThis(occ.Event.Id, occ.Date); hadCountdown = false; break;
                case SeriesScope.Future: _series.DeleteFuture(occ.Event.Id, occ.Date); break;
                case SeriesScope.All: _series.DeleteAll(occ.Event.Id); break;
                default: SendBack(); return;
            }
        }
        else
        {
            if (System.Windows.MessageBox.Show($"'{occ.Event.Title}' 일정을 삭제할까요?", "일정 삭제",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) { SendBack(); return; }
            _series.DeleteAll(occ.Event.Id);
        }
        RenderAfterChange();
        RemindersChanged?.Invoke();
        if (hadCountdown) CountdownsChanged?.Invoke();
        SendBack();
    }

    private ContextMenu BuildEventMenu(EventOccurrence occ)
    {
        var menu = ModernUi.CreateModernContextMenu();
        menu.Items.Add(ModernUi.MenuEntry(occ.Event.Done ? "완료 해제" : "완료로 표시", occ.Event.Done ? ModernUi.Icons.Undo : ModernUi.Icons.Check, () => ToggleEventDone(occ)));
        menu.Items.Add(ModernUi.MenuEntry("일정 편집…", ModernUi.Icons.Edit, () => EditEvent(occ)));
        menu.Items.Add(ModernUi.MenuDivider());
        menu.Items.Add(ModernUi.MenuEntry("일정 삭제…", ModernUi.Icons.Trash, () => DeleteEvent(occ), isDanger: true));
        return menu;
    }

    /// <summary>Set (or clear, with null) the reminder of a day-cell item: it fires at 09:00, that many minutes earlier.</summary>
    private void SetItemReminder(Item item, int? offsetMinutes)
    {
        if (_reminders is null) return;
        _reminders.ReplaceForOwner(ReminderOwner.Item, item.Id,
            offsetMinutes is { } m ? [(m, "09:00", (string?)null)] : []);
        Render();
        RemindersChanged?.Invoke();
    }

    private FrameworkElement MakeLine(Item item, int number, BoardSettings s, WpfBrush defaultText, FontFamily font, double size, DateOnly date, bool inAnchorMonth = true)
    {
        bool isPast = date < _renderedToday;
        double lineOpacity = CellVisualTone.ItemOpacity(item.Done, item.IsJournal, isPast, _palette.IsLight, inAnchorMonth);
        var row = new Grid();
        var line = new Border
        {
            Margin = new Thickness(1, s.LineGap, 1, 0), Padding = new Thickness(0, 0, 4, 0), CornerRadius = new CornerRadius(4), Child = row,
            Background = item.BgColor is { } bgHex ? UiColors.Frozen(WithAlpha(UiColors.Parse(bgHex, Colors.Transparent), 0x3D)) : Brushes.Transparent,
            Opacity = lineOpacity,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var tags = _itemTags.TryGetValue(item.Id, out var tl) ? tl : null;
        bool masked = IsMaskedPrivate(tags);
        var primaryTag = tags is { Count: > 0 } ? tags[0] : null;
        var tagBrush = primaryTag is not null ? Brush(primaryTag.Color, Colors.LightSkyBlue) : null;
        var muted = UiColors.Frozen(_palette.Muted);
        var fg = item.Done ? defaultText : item.TextColor is { } tc ? Brush(tc, Colors.White) : defaultText;
        bool tagColored = !masked && primaryTag is not null && s.TagDisplay == TagCellDisplay.ColorDot;
        var ring = tagColored ? UiColors.Frozen(_palette.Mark(UiColors.ToRgb(tagBrush!.Color), s.BackgroundOpacity)) : muted;
        FrameworkElement? marker =
            item.IsJournal ? new TextBlock { Text = "📝", Foreground = fg, FontFamily = font, FontSize = Math.Max(8.5, size - 1.5) }
            : s.Bullet == BulletStyle.Number ? new TextBlock { Text = $"{number}.", Foreground = item.Done || !tagColored ? fg : ring, FontFamily = font, FontSize = size }
            : item.Done ? new System.Windows.Shapes.Path
            {
                Data = CheckMark, Stroke = defaultText, StrokeThickness = 1.6, Width = size * 0.8, Height = size * 0.6, Stretch = Stretch.Uniform,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            }
            : s.Bullet == BulletStyle.Dot || tagColored ? new System.Windows.Shapes.Ellipse { Width = Math.Round(size * 0.85), Height = Math.Round(size * 0.85), Stroke = ring, StrokeThickness = 1.6 }
            : null;
        if (marker is not null) row.Children.Add(DoneTarget(marker, item, primaryTag, size));

        string displayContent = masked
            ? "🔒 비공개 항목"
            : (primaryTag is not null && s.TagDisplay == TagCellDisplay.Icon && !string.IsNullOrEmpty(primaryTag.Icon)
                ? primaryTag.Icon + " " + item.Content
                : item.Content);
        var t = new TextBlock
        {
            Text = displayContent, Foreground = fg, FontFamily = font, FontSize = size,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            TextDecorations = item.Done ? TextDecorations.Strikethrough : null,
        };

        if (primaryTag is not null && !masked && s.TagDisplay == TagCellDisplay.Chip)
        {
            var chip = CellTagChip(primaryTag, Math.Max(8.0, size - 2.5), defaultText, font);
            Grid.SetColumn(chip, 1);
            row.Children.Add(chip);
        }


        // small marks at the right end of the line: journal rating/value, D-day label, reminder bell
        var marks = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item.IsJournal && !masked && (item.Rating is >= 1 and <= 5 || item.MetricValue.HasValue))
        {
            var jParts = new List<string>();
            if (item.Rating is >= 1 and <= 5) jParts.Add($"★{item.Rating}");
            if (item.MetricValue is { } mv) jParts.Add($"{mv:0.#}{primaryTag?.Journal?.Unit ?? ""}");
            marks.Children.Add(new TextBlock { Text = string.Join(" ", jParts), Foreground = fg, FontFamily = font, FontSize = Math.Max(8.5, size - 2), Margin = new Thickness(4, 0, 0, 0) });
        }
        if (item.CountdownId is { } cdId && _countdownLabels.TryGetValue(cdId, out var dday))
            marks.Children.Add(new TextBlock { Text = dday, Foreground = fg, FontFamily = font, FontSize = size - 1, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 0, 0), ToolTip = "기념일까지 카운트다운" });
        if (item.SeriesId is not null) marks.Children.Add(LineMark("\uE8EE", "반복 항목", size));
        if (s.ShowReminderMark && _itemsWithReminder.Contains(item.Id))
            marks.Children.Add(LineMark("\uEA8F", "알림 설정됨", size));
        FrameworkElement body = marks.Children.Count > 0 ? new MarkedText(t, marks, size * 7) : t;
        Grid.SetColumn(body, 2);
        row.Children.Add(body);

        if (IsDraggedItem(item)) line.Opacity = Math.Min(line.Opacity, 0.35);
        string dragLabel = masked ? "🔒 비공개 항목" : item.Content;
        var dragAccent = tagBrush ?? (item.TextColor is not null ? fg : DefaultEventBrush);
        line.MouseLeftButtonDown += (_, e) =>
        {
            if (_editMode || _contentHidden) return;
            if (e.ClickCount >= 2) { CancelDrag(); return; }    // let double-click bubble to the cell to open the day editor
            if (e.ClickCount == 1) BeginDragPending(new DragState(item, null, date, e.GetPosition(Root), dragLabel, dragAccent, false, line));
        };
        OnRightClick(line, () => BuildItemMenu(item, date));
        return line;
    }

    private static readonly Geometry CheckMark = Geometry.Parse("M0,4 L4,8 L11,0");

    /// <summary>
    /// The place to click for "done", wider than the mark in it. Only a press and release right here counts: a press that turns into a drag
    /// moves the line, and a double-click opens the day like anywhere else (see <see cref="UndoFirstClick"/>).
    /// </summary>
    private Border DoneTarget(FrameworkElement mark, Item item, Tag? primaryTag, double size)
    {
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.VerticalAlignment = VerticalAlignment.Center;
        var target = new Border
        {
            Child = mark, MinWidth = Math.Max(24, size * 1.85), Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand,
            Margin = new Thickness(0, -_settings.LineGap, 0, 0), Padding = new Thickness(0, _settings.LineGap, 0, 0),      // over the gap above the line too
            ToolTip = item.IsJournal ? "주제 일지 (클릭: 평점·수치 편집)" : item.Done ? "완료 해제" : "완료로 표시",
        };
        bool pressed = false;
        target.MouseLeftButtonDown += (_, e) => pressed = e.ClickCount == 1;
        target.MouseLeave += (_, _) => pressed = false;
        target.MouseLeftButtonUp += (_, e) =>
        {
            if (!pressed) return;
            pressed = false;
            e.Handled = true;
            if (_editMode) return;
            if (item.IsJournal) { EditJournalMeta(item, primaryTag); return; }
            ToggleDone(item);
            _firstClick = (item.Id, item.Done, Environment.TickCount64);
        };
        return target;
    }

    private (string ItemId, bool WasDone, long At)? _firstClick;

    /// <summary>A double-click whose first half ticked a to-do off: put it back, the user meant to open something.</summary>
    private void UndoFirstClick()
    {
        if (_firstClick is { } f && Environment.TickCount64 - f.At <= System.Windows.Forms.SystemInformation.DoubleClickTime && _items?.SetDone(f.ItemId, f.WasDone) == true) RenderAfterChange();
        _firstClick = null;
    }

    private void ToggleDone(Item item)
    {
        if (_items is null || item.IsJournal) return;
        bool nowDone = !item.Done;
        if (_items.SetDone(item.Id, nowDone) && nowDone && _settings.CompleteSound) Sounds.PlayComplete();
        RenderAfterChange();
        if (nowDone) MaybePromptCompleteJournal(item.Day, item.Content, _itemTags.GetValueOrDefault(item.Id), null);
    }

    private void EditJournalMeta(Item item, Tag? primaryTag)
    {
        if (_items is null || _editMode || !Guard()) return;
        var res = JournalMetaDialog.ShowEditMeta(this, item, primaryTag?.Journal?.Unit);
        if (res is { } meta)
        {
            _items.SetJournalMeta(item.Id, meta.Rating, meta.Value);
            RenderAfterChange();
        }
        SendBack();
    }

    private void MaybePromptCompleteJournal(string day, string sourceTitle, List<Tag>? tags, string? sourceEventId)
    {
        if (_items is null || _tags is null || tags is null || tags.Count == 0) return;
        var primary = tags[0];
        if (primary.Journal?.PromptOnComplete != true) return;
        var res = JournalMetaDialog.ShowQuickAdd(this, $"한 줄 일지 — {sourceTitle}", primary);
        if (res is { } r)
        {
            var j = _items.AddJournal(day, r.Content, r.Rating, r.Value, sourceEventId);
            _tags.SetEntityTags(EntityNames.Item, j.Id, [primary.Id]);
            RenderAfterChange();
        }
        SendBack();
    }

    // ---- drag and drop -----------------------------------------------------

    private sealed record CellVisual(Border Border, WpfBrush Background, WpfBrush BorderBrush);

    private sealed class DragState(
        Item? item,
        EventOccurrence? ev,
        DateOnly sourceDate,
        Point startPoint,
        string label,
        WpfBrush accent,
        bool isRepeating,
        FrameworkElement sourceElement)
    {
        public Item? Item { get; } = item;
        public EventOccurrence? Event { get; } = ev;
        public DateOnly SourceDate { get; } = sourceDate;
        public Point StartPoint { get; } = startPoint;
        public string Label { get; } = label;
        public WpfBrush Accent { get; } = accent;
        public bool IsRepeating { get; } = isRepeating;
        public FrameworkElement SourceElement { get; } = sourceElement;
        public bool Active { get; set; }
        public DateOnly? HoverDate { get; set; }
        public bool RenderedDuringDrag { get; set; }
    }

    private DragState? _drag;
    private readonly List<DateOnly> _dragHighlightedDates = [];
    private readonly List<(FrameworkElement Element, double OriginalOpacity)> _dimmedDragElements = [];
    private static readonly SolidColorBrush DragDropFillPrimary = UiColors.Frozen(Color.FromArgb(0x48, 0x3B, 0x82, 0xF6));
    private static readonly SolidColorBrush DragDropBorderPrimary = UiColors.Frozen(Color.FromArgb(0xEE, 0x6E, 0xA8, 0xFF));
    private static readonly SolidColorBrush DragDropFillSpan = UiColors.Frozen(Color.FromArgb(0x2C, 0x3B, 0x82, 0xF6));
    private static readonly SolidColorBrush DragDropBorderSpan = UiColors.Frozen(Color.FromArgb(0x99, 0x6E, 0xA8, 0xFF));

    private bool IsDragging => _drag is { Active: true };

    private bool IsDraggedItem(Item item) => _drag is { Active: true, Item: { } it } && it.Id == item.Id;

    private bool IsDraggedEvent(EventOccurrence occ) =>
        _drag is { Active: true, Event: { } ev } && ev.Event.Id == occ.Event.Id && ev.Date == occ.Date;

    private void BeginDragPending(DragState state)
    {
        if (_editMode || _contentHidden || _editingDay is not null) return;
        CancelDrag();
        _drag = state;
    }

    private void ActivateDrag(Point pos)
    {
        if (_drag is null || _drag.Active) return;
        CloseChatPromptBox();
        ClearIconHoles();
        _drag.Active = true;
        DimDragSources(true);
        CloseDayList();      // the day to drop on may be under it

        var font = new FontFamily(_settings.FontFamily);
        DragGhostTitle.FontFamily = font;
        DragGhostTitle.FontSize = Math.Max(10, _settings.FontSize - 3);
        DragGhostTitle.Text = _drag.Label;
        DragGhostSub.FontFamily = font;
        DragGhostAccent.Background = _drag.Accent;
        DragOverlay.Visibility = Visibility.Visible;
        Root.Cursor = System.Windows.Input.Cursors.SizeAll;

        if (!Root.CaptureMouse())
        {
            CancelDrag();
            return;
        }
        UpdateDrag(pos, forceVisualUpdate: true);
    }

    private void UpdateDrag(Point pos, bool forceVisualUpdate = false)
    {
        if (_drag is not { Active: true } drag) return;
        var hit = HitTestCell(pos);
        if (forceVisualUpdate || hit != drag.HoverDate)
        {
            drag.HoverDate = hit;
            ApplyDragHighlights(drag, hit);
            DragGhostSub.Text = FormatDragHint(drag, hit);
        }
        PositionDragGhost(pos);
    }

    private void PositionDragGhost(Point pos)
    {
        DragGhost.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = DragGhost.DesiredSize.Width > 0 ? DragGhost.DesiredSize.Width : DragGhost.ActualWidth;
        double h = DragGhost.DesiredSize.Height > 0 ? DragGhost.DesiredSize.Height : DragGhost.ActualHeight;
        double maxX = Math.Max(4, Root.ActualWidth - w - 4);
        double maxY = Math.Max(4, Root.ActualHeight - h - 4);
        Canvas.SetLeft(DragGhost, Math.Clamp(pos.X + 14, 4, maxX));
        Canvas.SetTop(DragGhost, Math.Clamp(pos.Y + 12, 4, maxY));
    }

    private DateOnly? HitTestCell(Point posInRoot)
    {
        double pad = _settings.CellGap / 2.0 + 0.5;
        DateOnly? paddedMatch = null;
        foreach (var (date, border) in _cells)
        {
            if (!border.IsLoaded || border.ActualWidth <= 0 || border.ActualHeight <= 0) continue;
            var rect = border.TransformToAncestor(Root).TransformBounds(new Rect(0, 0, border.ActualWidth, border.ActualHeight));
            if (rect.Contains(posInRoot)) return date;
            if (paddedMatch is null)
            {
                rect.Inflate(pad, pad);
                if (rect.Contains(posInRoot)) paddedMatch = date;
            }
        }
        return paddedMatch;
    }

    private void ApplyDragHighlights(DragState drag, DateOnly? hoverDate)
    {
        ClearDragHighlights();
        if (hoverDate is not { } dst || dst == drag.SourceDate) return;

        DateOnly rangeStart = dst, rangeEnd = dst;
        if (drag.Event is { } occ && occ.IsMultiDay)
        {
            int shift = dst.DayNumber - drag.SourceDate.DayNumber;
            rangeStart = occ.Date.AddDays(shift);
            rangeEnd = occ.EndDate.AddDays(shift);
        }

        for (var d = rangeStart; d <= rangeEnd; d = d.AddDays(1))
        {
            if (!_cellVisuals.TryGetValue(d, out var vis)) continue;
            bool primary = d == dst;
            vis.Border.Background = primary ? DragDropFillPrimary : DragDropFillSpan;
            vis.Border.BorderBrush = primary ? DragDropBorderPrimary : DragDropBorderSpan;
            _dragHighlightedDates.Add(d);
        }
    }

    private void ClearDragHighlights()
    {
        foreach (var d in _dragHighlightedDates)
        {
            if (_cellVisuals.TryGetValue(d, out var vis))
            {
                vis.Border.Background = vis.Background;
                vis.Border.BorderBrush = vis.BorderBrush;
            }
        }
        _dragHighlightedDates.Clear();
    }

    private void DimDragSources(bool dim)
    {
        if (dim)
        {
            _dimmedDragElements.Clear();
            if (_drag is null) return;
            if (_drag.Event is { } occ)
            {
                foreach (var (eid, occDate, el) in _eventRowElements)
                {
                    if (eid == occ.Event.Id && occDate == occ.Date)
                    {
                        _dimmedDragElements.Add((el, el.Opacity));
                        el.Opacity = Math.Min(el.Opacity, 0.35);
                    }
                }
            }
            else
            {
                _dimmedDragElements.Add((_drag.SourceElement, _drag.SourceElement.Opacity));
                _drag.SourceElement.Opacity = Math.Min(_drag.SourceElement.Opacity, 0.35);
            }
        }
        else
        {
            foreach (var (el, orig) in _dimmedDragElements) el.Opacity = orig;
            _dimmedDragElements.Clear();
        }
    }

    private static string FormatDragHint(DragState drag, DateOnly? hoverDate)
    {
        if (hoverDate is not { } dst) return "취소 (달력 셀 위에 놓으세요)";
        if (dst == drag.SourceDate) return "다른 날짜로 이동 (휠: 월 이동 · Esc: 취소)";

        string repeatSuffix = drag.IsRepeating ? " · 반복" : "";
        if (drag.Event is { } occ && occ.IsMultiDay)
        {
            int shift = dst.DayNumber - drag.SourceDate.DayNumber;
            var s0 = occ.Date.AddDays(shift);
            var s1 = occ.EndDate.AddDays(shift);
            return $"{s0.Month}/{s0.Day} ~ {s1.Month}/{s1.Day}로 이동{repeatSuffix}";
        }

        string dow = CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(dst.DayOfWeek);
        return $"{dst.Month}월 {dst.Day}일 ({dow})로 이동{repeatSuffix}";
    }

    private bool EndDragVisuals()
    {
        bool needRender = _drag is { Active: true, RenderedDuringDrag: true };
        _drag = null;
        ClearDragHighlights();
        DimDragSources(false);
        DragOverlay.Visibility = Visibility.Collapsed;
        Root.Cursor = null;
        if (Root.IsMouseCaptured) Root.ReleaseMouseCapture();
        return needRender;
    }

    private void CancelDrag()
    {
        if (_drag is null) return;
        bool wasActive = _drag.Active;
        bool needRender = EndDragVisuals();
        if (needRender) Render(followDayChange: false);
        if (wasActive) UpdateIconHoles();
    }

    private void CompleteDrag(Point pos)
    {
        var drag = _drag;
        if (drag is null || !drag.Active) { CancelDrag(); return; }

        var targetDate = HitTestCell(pos);
        bool needRender = EndDragVisuals();

        if (targetDate is not { } dst || dst == drag.SourceDate || !Guard())
        {
            if (needRender) Render(followDayChange: false);
            UpdateIconHoles();
            return;
        }

        if (drag.Item is { } item)
        {
            if (!MoveDraggedItem(item, dst) && needRender) Render(followDayChange: false);
            UpdateIconHoles();
        }
        else if (drag.Event is { } occ)
        {
            if (!MoveDraggedEvent(occ, drag.SourceDate, dst) && needRender) Render(followDayChange: false);
        }
        else
        {
            if (needRender) Render(followDayChange: false);
            UpdateIconHoles();
        }
    }

    private bool MoveDraggedItem(Item item, DateOnly targetDate)
    {
        if (_items is null) return false;
        bool hadCountdown = !string.IsNullOrEmpty(item.CountdownId);
        bool hadReminder = _itemsWithReminder.Contains(item.Id);
        if (_items.Move(item.Id, DayKey(targetDate)))
        {
            RenderAfterChange(followDayChange: false);
            if (hadReminder) RemindersChanged?.Invoke();
            if (hadCountdown) CountdownsChanged?.Invoke();
            return true;
        }
        return false;
    }

    private bool MoveDraggedEvent(EventOccurrence occ, DateOnly sourceCellDate, DateOnly targetDate)
    {
        if (_series is null) { UpdateIconHoles(); return false; }
        int shiftDays = targetDate.DayNumber - sourceCellDate.DayNumber;
        if (shiftDays == 0) { UpdateIconHoles(); return false; }

        bool repeating = RecurrenceRule.From(occ.Event).IsRepeating;
        CalendarMoveHelper.MoveEventResult res;
        try
        {
            res = CalendarMoveHelper.MoveEvent(_series, occ, shiftDays, () =>
            {
                _busy++;
                try { return ScopeDialog.Ask(this, "이동"); }
                finally { _busy--; }
            });
        }
        catch (ArgumentException ex)
        {
            Log("move event: " + ex.Message);
            res = default;
        }

        if (res.Changed)
        {
            RenderAfterChange(followDayChange: false);
            RemindersChanged?.Invoke();
            if (res.CountdownChanged) CountdownsChanged?.Invoke();
        }
        if (repeating) SendBack();
        else UpdateIconHoles();
        return res.Changed;
    }

    // ---- context menus -----------------------------------------------------

    private ContextMenu BuildCellMenu(DateOnly date)
    {
        var menu = ModernUi.CreateModernContextMenu();
        menu.Items.Add(ModernUi.MenuEntry("일정 추가…", ModernUi.Icons.CalendarPlus, () => NewEvent(date)));
        menu.Items.Add(ModernUi.MenuEntry("항목 추가/편집…", ModernUi.Icons.Edit, () => OpenEditor(date)));
        menu.Items.Add(ModernUi.MenuDivider());
        menu.Items.Add(ColorMenu("셀 배경색", ModernUi.Icons.Droplet, hex => SetCellBg(date, hex)));
        return menu;
    }

    private ContextMenu BuildItemMenu(Item item, DateOnly date)
    {
        var menu = ModernUi.CreateModernContextMenu();
        if (!item.IsJournal)
            menu.Items.Add(ModernUi.MenuEntry(item.Done ? "완료 해제" : "완료로 표시", item.Done ? ModernUi.Icons.Undo : ModernUi.Icons.Check, () => ToggleDone(item)));
        menu.Items.Add(ModernUi.MenuEntry("편집…", ModernUi.Icons.Edit, () => OpenEditor(date)));
        menu.Items.Add(ModernUi.MenuEntry(item.IsJournal ? "할 일로 전환" : "일지(기록)로 전환", ModernUi.Icons.FileText, () => { _items?.SetKind(item.Id, item.IsJournal ? ItemKind.Todo : ItemKind.Journal); RenderAfterChange(); }));
        if (item.IsJournal)
        {
            var pt = _itemTags.TryGetValue(item.Id, out var tl) && tl.Count > 0 ? tl[0] : null;
            menu.Items.Add(ModernUi.MenuEntry("평점 · 수치 기록…", ModernUi.Icons.Numbers123, () => EditJournalMeta(item, pt)));
        }
        menu.Items.Add(ModernUi.MenuEntry("이력 보기…", ModernUi.Icons.History, () => ShowItemHistory(item)));
        menu.Items.Add(ModernUi.MenuDivider());
        var reminder = ModernUi.MenuEntry("알림", ModernUi.Icons.Bell, null);
        foreach (var (label, offset) in new (string, int?)[] { ("알림 없음", null), ("당일 09:00", 0), ("하루 전 09:00", 1440), ("3일 전 09:00", 4320) })
            reminder.Items.Add(ModernUi.MenuEntry(label, null, () => SetItemReminder(item, offset)));
        menu.Items.Add(reminder);
        menu.Items.Add(ColorMenu("글자색", ModernUi.Icons.Type, hex => _items?.SetTextColor(item.Id, hex)));
        menu.Items.Add(ColorMenu("배경색", ModernUi.Icons.Droplet, hex => _items?.SetColor(item.Id, hex)));
        menu.Items.Add(ModernUi.MenuDivider());
        menu.Items.Add(ModernUi.MenuEntry("삭제", ModernUi.Icons.Trash, () => { _items?.SoftDelete(item.Id); RenderAfterChange(); }, isDanger: true));
        return menu;
    }

    private void ShowItemHistory(Item item)
    {
        if (_items is null || _history is null || _editMode || !Guard()) return;
        CloseChatPromptBox();
        if (_editingDay is not null) CommitEditor();
        if (HistoryWindow.Show(this, _items, _history, item)) RenderAfterChange();
        SendBack();
    }

    private MenuItem ColorMenu(string header, string icon, Action<string?> apply)
    {
        var parent = ModernUi.MenuEntry(header, icon, null);
        foreach (var (name, hex) in Palette)
        {
            var mi = ModernUi.MenuEntry(name, null, () => { apply(hex); Render(); });
            if (hex is not null)
                mi.Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), Background = Brush(hex, Colors.White) }, new TextBlock { Text = name } },
                };
            parent.Items.Add(mi);
        }
        return parent;
    }

    // ---- helpers -----------------------------------------------------------

    private void Place(UIElement e, int row, int col)
    {
        Grid.SetRow(e, row);
        Grid.SetColumn(e, col);
        GridHost.Children.Add(e);
    }

    private static string FormatTitle(BoardGrid g, CultureInfo culture)
    {
        bool wholeMonth = g.TitleStart.Day == 1 && g.TitleEnd.Month == g.TitleStart.Month && g.TitleEnd.Year == g.TitleStart.Year
                          && g.TitleEnd.AddDays(1).Day == 1;
        return wholeMonth
            ? g.TitleStart.ToString("Y", culture)
            : $"{g.TitleStart.ToString("d", culture)} – {g.TitleEnd.ToString("d", culture)}";
    }

    private static Color WithAlpha(Color c, byte a) { c.A = a; return c; }

    private static SolidColorBrush Brush(string hex, Color fallback) => UiColors.Frozen(UiColors.Parse(hex, fallback));

    // Re-attach after Explorer restarts (TaskbarCreated is broadcast on restart).
    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_taskbarCreated != 0 && (uint)msg == _taskbarCreated && !_editMode && IsVisible)
            Dispatcher.BeginInvoke(AttachToDesktop);
        return 0;
    }

    private static void Log(string text) => AppLog.Write(text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
