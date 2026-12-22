using System.IO;
using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.App;

/// <summary>The Git sync settings as the settings window shows them. <paramref name="NotesFolder"/> is the repository folder notes are shared through; empty = the calendar's.</summary>
internal sealed record GitSyncConfig(string Url, string Folder, string NotesFolder, int IntervalMinutes);

/// <summary>What the settings window needs for the "동기화" tab.</summary>
internal sealed record GitSyncHost(
    Func<GitSyncConfig> Get,
    Action<GitSyncConfig> Set,
    Func<Task<string>> RunNow,
    Func<string> Status,
    Action OpenFolder,
    Func<Action, Action>? Subscribe = null);

/// <summary>
/// Runs the Git sync (<see cref="GitCalendarSync"/>) in the background, one at a time, with the settings kept in the database, and
/// tells the app on the UI thread when a run is done. The checkout and the record of the last agreed state live in
/// %AppData%\DeskCal\git-sync, which belongs to this program.
/// </summary>
internal sealed class GitSyncCoordinator(DeskCalDb db, IClock clock, SettingsStore settings, string dataDir, string holidaysPath)
{
    private const string P = "gitsync.";
    public const int DefaultInterval = 15;
    public const string DefaultRunningStatus = "동기화하는 중… (처음에는 저장소를 받아오느라 시간이 걸립니다)";
    private readonly GitInstaller _installer = new();
    private bool _autoInstallFailedInSession;

    public bool Running { get; private set; }

    /// <summary>True when the most recent sync attempt failed due to a transient network/DNS outage.</summary>
    public bool LastErrorWasNetwork { get; private set; }

    /// <summary>True when the most recent attempt stopped to ask the user first; automatic runs keep stopping until the user answers.</summary>
    public bool LastErrorNeedsConfirmation { get; private set; }

    /// <summary>Asks the user (on the UI thread) whether a round that could lose data may go ahead.</summary>
    public Func<string, bool>? Confirm { get; set; }

    /// <summary>Live status while <see cref="Running"/> is true (including automatic Git installation progress).</summary>
    public string? ProgressStatus { get; private set; }

    /// <summary>Raised on the UI thread after every run: the report, or the error that stopped it (with the report of the calendar folder when only the notes folder failed).</summary>
    public event Action<GitSyncReport?, string?>? Finished;

    /// <summary>Raised on the UI thread whenever Running, ProgressStatus, or LastResult changes.</summary>
    public event Action? StateChanged;

    public GitSyncConfig Config
    {
        get => new(settings.GetString(P + "url") ?? "",
                   settings.GetString(P + "folder") is { Length: > 0 } f ? f : GitSyncOptions.DefaultFolder,
                   settings.GetString(P + "notes_folder") ?? "",
                   settings.GetInt(P + "interval_min", DefaultInterval));
        set
        {
            settings.SetString(P + "url", value.Url.Trim());
            settings.SetString(P + "folder", value.Folder.Trim());
            settings.SetString(P + "notes_folder", value.NotesFolder.Trim());
            settings.SetInt(P + "interval_min", Math.Max(0, value.IntervalMinutes));
        }
    }

    public bool Configured => Config.Url.Length > 0;

    public string WorkDir => Path.Combine(dataDir, "git-sync", "repo");

    public string LastResult => settings.GetString(P + "last_result") ?? "아직 동기화하지 않았습니다.";

    public async Task<(GitSyncReport? Report, string? Error)> RunAsync(bool userInitiated = true)
    {
        if (Running) return (null, "이미 동기화 중입니다.");
        var cfg = Config;
        if (cfg.Url.Length == 0) return (null, "저장소 주소를 먼저 입력하세요.");
        Running = true;
        ProgressStatus = DefaultRunningStatus;
        StateChanged?.Invoke();
        GitSyncReport? report = null; string? error = null; bool networkError = false, needsConfirmation = false;
        try
        {
            var options = new GitSyncOptions(cfg.Url, cfg.Folder, WorkDir, Path.Combine(dataDir, "git-sync", "base.json"), Path.Combine(dataDir, "backup"))
                { AskBeforeRisk = true };
            IProgress<string> progress = new Progress<string>(msg =>
            {
                if (!Running) return;
                ProgressStatus = msg;
                StateChanged?.Invoke();
            });
            Task<GitSyncReport> Round(GitSyncOptions options) => Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
                string? gitExe = GitCli.TryFind();
                if (gitExe is null && GitCalendarSync.IsValidUrl(options.RepoUrl) && GitCalendarSync.IsValidFolder(options.Folder))
                {
                    if (!userInitiated && _autoInstallFailedInSession)
                        throw new GitException("git 프로그램을 찾을 수 없습니다. '지금 동기화'를 눌러 자동 설치를 다시 시도하거나 Git for Windows(https://git-scm.com)를 설치하세요.");
                    try
                    {
                        var installed = await _installer.EnsureInstalledAsync(progress, cts.Token).ConfigureAwait(false);
                        gitExe = installed.ExecutablePath;
                        _autoInstallFailedInSession = false;
                        if (installed.InstalledNow)
                        {
                            AppLog.Write($"git sync: Git 자동 설치 완료 ({installed.Method} -> {installed.ExecutablePath})");
                            progress.Report("Git 설치 완료 — 저장소와 동기화하는 중…");
                        }
                    }
                    catch
                    {
                        _autoInstallFailedInSession = true;
                        throw;
                    }
                }
                var engine = new GitCalendarSync(db, new CalendarSnapshot(db, clock, holidaysPath), new GitCli(gitExe));
                return await engine.RunAsync(options, cts.Token).ConfigureAwait(false);
            });

            foreach (var round in options.Rounds(cfg.NotesFolder))
            {
                GitSyncReport done;
                try { done = await Round(round); }
                catch (GitException ex) when (ex.NeedsConfirmation && userInitiated && Confirm is not null)
                {
                    AppLog.Write("git sync: 확인 요청 - " + ex.Message);
                    if (!Confirm(ex.Message)) throw;
                    AppLog.Write("git sync: 사용자가 계속하기를 선택했습니다.");
                    done = await Round(round with { Confirmed = true });      // the answer is for this folder only
                }
                report = report?.Plus(done) ?? done;
            }
        }
        catch (GitException ex)
        {
            error = ex.NeedsConfirmation ? "확인이 필요해 아무것도 바꾸지 않았습니다. " + ex.Message : ex.Message;
            networkError = ex.IsTransientNetwork; needsConfirmation = ex.NeedsConfirmation;
            AppLog.Write("git sync: " + ex.Message + (ex.Detail is { } d ? "\n" + d : ""));
        }
        catch (OperationCanceledException) { error = "동기화가 너무 오래 걸려 중단했습니다."; networkError = true; }
        catch (Exception ex) { error = "동기화 중 예상하지 못한 오류: " + ex.Message; AppLog.Write("git sync: " + ex); }
        finally { Running = false; ProgressStatus = null; LastErrorWasNetwork = error is not null && networkError; LastErrorNeedsConfirmation = needsConfirmation; }

        string stamp = DateTime.Now.ToString("M월 d일 HH:mm", System.Globalization.CultureInfo.GetCultureInfo("ko-KR"));
        string text = error is null ? $"{stamp} 성공 - {report!.Summary()}" + (report.Warnings.Count > 0 ? "\n" + string.Join("\n", report.Warnings.Take(3)) : "")
                                    : $"{stamp} 실패 - {error}";
        settings.SetString(P + "last_result", text);
        Finished?.Invoke(report, error);
        StateChanged?.Invoke();
        return (report, error);
    }
}
