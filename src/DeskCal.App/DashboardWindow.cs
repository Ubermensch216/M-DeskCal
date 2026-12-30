using System.Windows;
using DeskCal.Ai;
using DeskCal.Ai.Llm;
using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.App;

/// <summary>What the standalone Dashboard window needs from the app.</summary>
internal sealed record DashboardHost(
    Func<DateOnly> Today,
    Func<PeriodRange, CompareMode, string?, PeriodReport> BuildPeriod,
    Func<AiSettings> Ai,
    Func<AiSettings, ILlmClient> ClientFactory,
    Action<DateOnly> GoTo,
    Func<IReadOnlyList<Tag>>? ListTags = null,
    SettingsStore? Settings = null,
    Action? OpenRollover = null,
    Action? OpenTagSettings = null,
    Func<IReadOnlyList<TagSuggestion>>? SuggestUncategorized = null,
    Action<IReadOnlyList<(string Entity, string EntityId, string TagId)>>? ApplyTagSuggestions = null,
    TagRepository? Tags = null,
    ItemRepository? Items = null,
    EventRepository? Events = null,
    Func<DateOnly, bool>? IsDayOff = null,
    Action? OnDataChanged = null);

/// <summary>
/// Standalone "대시보드" window hosting Period Analytics, AI Insights/Coaching, and Topic Timeline &amp; Journal.
/// Independent from <see cref="BriefingWindow"/> so both can remain open side by side.
/// </summary>
internal static class DashboardWindow
{
    private const double DefaultW = 1020, DefaultH = 780;

    private sealed record OpenSession(Window Window, DashboardController Controller);
    private static OpenSession? _session;
    internal static Window? CurrentWindow => Volatile.Read(ref _session)?.Window;

    /// <summary>Refresh the open dashboard window after calendar edits, completion toggles, or sync/import.</summary>
    public static void RefreshIfOpen()
    {
        if (Volatile.Read(ref _session) is not { } session) return;
        var dispatcher = session.Window.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        void Run()
        {
            if (ReferenceEquals(Volatile.Read(ref _session), session) && !dispatcher.HasShutdownStarted)
                session.Controller.Refresh();
        }
        if (dispatcher.CheckAccess()) Run();
        else dispatcher.BeginInvoke(Run);
    }

    /// <summary>Close the open dashboard window (e.g., when content lock is engaged).</summary>
    public static void CloseIfOpen()
    {
        if (Volatile.Read(ref _session) is not { } session) return;
        var dispatcher = session.Window.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        void Run()
        {
            if (ReferenceEquals(Volatile.Read(ref _session), session) && !dispatcher.HasShutdownStarted)
                session.Window.Close();
        }
        if (dispatcher.CheckAccess()) Run();
        else dispatcher.BeginInvoke(Run);
    }

    public static void Show(
        DashboardHost host,
        string? initialTagId = null,
        DashboardSubView? initialSubView = null,
        bool allHistory = false)
    {
        if (Volatile.Read(ref _session) is { } existing)
        {
            if (initialTagId is not null || initialSubView is not null || allHistory)
                existing.Controller.SelectScope(initialTagId, initialSubView, allHistory);
            if (existing.Window.WindowState == WindowState.Minimized)
                existing.Window.WindowState = WindowState.Normal;
            existing.Window.Activate();
            return;
        }
        var win = Build(host, out var ctrl, initialTagId, initialSubView ?? DashboardSubView.Overview, allHistory);
        var session = new OpenSession(win, ctrl);
        Volatile.Write(ref _session, session);
        win.Closed += (_, _) => Interlocked.CompareExchange(ref _session, null, session);
        win.Show();
        win.Activate();
    }

    internal static Window Build(
        DashboardHost host,
        out DashboardController controller,
        string? initialTagId = null,
        DashboardSubView initialSubView = DashboardSubView.Overview,
        bool allHistory = false)
    {
        var wa = SystemParameters.WorkArea;
        double w = Math.Min(LoadDim(host.Settings, "briefing.report_w", DefaultW, 760, 1600), Math.Max(760, wa.Width - 36));
        double h = Math.Min(LoadDim(host.Settings, "briefing.report_h", DefaultH, 580, 1200), Math.Max(580, wa.Height - 36));

        var win = new Window();
        ModernUi.ConfigureWindow(win, "대시보드", w, h);
        win.ResizeMode = ResizeMode.CanResize;
        win.MinWidth = 760;
        win.MinHeight = 580;

        win.SizeChanged += (_, _) =>
        {
            if (!win.IsLoaded || win.WindowState != WindowState.Normal) return;
            host.Settings?.SetInt("briefing.report_w", (int)Math.Round(win.Width));
            host.Settings?.SetInt("briefing.report_h", (int)Math.Round(win.Height));
        };

        var body = DashboardView.Build(win, host, out var ctrl);
        controller = ctrl;

        var header = ModernUi.Header(
            ModernUi.Icons.FileText,
            "대시보드",
            "기간 분석 · AI 인사이트 · 주제 타임라인과 일지를 한 화면에서 확인합니다");
        var closeBtn = ModernUi.SecondaryBtn("닫기", (_, _) => win.Close());
        var footer = ModernUi.ActionFooter([], closeBtn);
        win.Content = ModernUi.PageShell(header, footer, body);
        win.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) win.Close(); };

        ctrl.SelectScope(initialTagId, initialSubView, allHistory);
        return win;
    }

    private static double LoadDim(SettingsStore? store, string key, double fallback, double min, double max) =>
        store is null ? fallback : Math.Clamp(store.GetInt(key, (int)fallback), min, max);
}
