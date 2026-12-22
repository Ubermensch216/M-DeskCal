using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskCal.Core;
using DeskCal.Data;

namespace DeskCal.Sync;

/// <summary>
/// Sharing the calendar through a folder of a git repository failed; <see cref="Exception.Message"/> is meant for the user,
/// <see cref="Detail"/> is the transport's own output (git's text, an HTTP body).
/// </summary>
public sealed class GitException(string message, string? detail = null, bool isTransientNetwork = false, bool isAuthError = false) : Exception(message)
{
    public string? Detail { get; } = detail;
    /// <summary>A passing failure (network, DNS, server error, rate limit): try again later on its own.</summary>
    public bool IsTransientNetwork { get; } = isTransientNetwork;
    /// <summary>The credentials were refused or lack the right (an expired or revoked token): stop syncing until the user fixes it.</summary>
    public bool IsAuthError { get; } = isAuthError;
    /// <summary>Nothing was changed on either side: the round looks like it could lose data, so ask the user and run again with <see cref="FolderSyncOptions.Confirmed"/>.</summary>
    public bool NeedsConfirmation { get; init; }
}

public sealed record GitSyncReport(
    int Received, int RemovedHere, int Sent, int RemovedThere, int Conflicts, int Skipped, bool HolidaysChanged, bool Pushed,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Local fingerprint captured after merging/applying remote changes and before pushing, so edits made during push are not missed.</summary>
    public string? SyncedFingerprint { get; init; }

    public bool ChangedLocal => Received > 0 || RemovedHere > 0 || HolidaysChanged;

    /// <summary>
    /// This round and the next one (another folder) as one report. The earlier fingerprint is kept: an edit made between the two
    /// rounds may have been missed by the first.
    /// </summary>
    public GitSyncReport Plus(GitSyncReport next) => new(
        Received + next.Received, RemovedHere + next.RemovedHere, Sent + next.Sent, RemovedThere + next.RemovedThere,
        Conflicts + next.Conflicts, Skipped + next.Skipped, HolidaysChanged || next.HolidaysChanged, Pushed || next.Pushed,
        [.. Warnings, .. next.Warnings]) { SyncedFingerprint = SyncedFingerprint };

    public string Summary()
    {
        if (Received + RemovedHere + Sent + RemovedThere == 0 && Conflicts == 0) return "바뀐 것이 없습니다.";
        var parts = new List<string>();
        if (Received > 0) parts.Add($"받음 {Received}");
        if (RemovedHere > 0) parts.Add($"여기서 지움 {RemovedHere}");
        if (Sent > 0) parts.Add($"올림 {Sent}");
        if (RemovedThere > 0) parts.Add($"저장소에서 지움 {RemovedThere}");
        if (Conflicts > 0) parts.Add($"양쪽에서 고친 것 {Conflicts} (나중 것을 남김)");
        if (Skipped > 0) parts.Add($"다음에 다시 {Skipped}");
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// One file of the calendar folder as a transport read it. <see cref="RelPath"/> is relative to the calendar folder and uses '/'
/// ("items/abc.json", "timetable.json"); <see cref="Text"/> is null when the file could not be read (<see cref="Error"/> says why).
/// </summary>
public sealed record FolderFile(string RelPath, string? Text, string? Error = null);

/// <summary>What a transport found at the tip of the shared branch. Transports may derive from it to remember where they read it.</summary>
public record RemoteFolder(string Branch, IReadOnlyList<FolderFile> Files);

/// <summary>Files to write (relative path → full text) and to remove in the calendar folder, as one commit.</summary>
public sealed record FolderChanges(IReadOnlyDictionary<string, string> Writes, IReadOnlyList<string> Deletes)
{
    public bool IsEmpty => Writes.Count == 0 && Deletes.Count == 0;
}

public enum PushOutcome
{
    /// <summary>The commit is on the shared branch.</summary>
    Pushed,
    /// <summary>The changes turned out to leave the folder as it was; nothing was committed.</summary>
    NothingToPush,
    /// <summary>Somebody else moved the branch since <see cref="ICalendarFolderRemote.FetchAsync"/>; read again and merge on top.</summary>
    Overtaken,
}

/// <summary>
/// How the calendar folder of the shared repository is reached: the git program and a checkout (desktop), or the GitHub REST API
/// (phone). A transport only reads and writes files; merging is <see cref="CalendarFolderSync"/>'s job, so every device merges alike.
/// Failures other than <see cref="PushOutcome.Overtaken"/> are thrown as <see cref="GitException"/>.
/// </summary>
public interface ICalendarFolderRemote
{
    /// <summary>Every file of the calendar folder at the tip of the shared branch (an empty list when the folder does not exist yet).</summary>
    Task<RemoteFolder> FetchAsync(CancellationToken ct);

    /// <summary>Make one commit with <paramref name="changes"/> on top of exactly what <paramref name="from"/> read, and publish it.</summary>
    Task<PushOutcome> PushAsync(RemoteFolder from, FolderChanges changes, string message, CancellationToken ct);
}

/// <summary>
/// Which records a round shares through its folder. Records outside the scope are left alone on both sides: not read, not written
/// and never taken for deleted.
/// </summary>
public enum FolderSyncScope
{
    Everything,
    /// <summary>All but the notes, which have a sync folder of their own.</summary>
    WithoutNotes,
    NotesOnly,
}

/// <param name="RemoteId">Names the repository for the agreed-state file (a different id means a first sync).</param>
/// <param name="Folder">The calendar folder inside the repository.</param>
/// <param name="BaseFile">Where this device keeps what both sides agreed on at the last sync.</param>
/// <param name="BackupDir">Receives a database copy before a sync changes anything here.</param>
/// <param name="DeviceName">Shown in commit messages.</param>
public sealed record FolderSyncOptions(string RemoteId, string Folder, string BaseFile, string BackupDir, string DeviceName)
{
    /// <summary>
    /// Stop before changing anything (<see cref="GitException.NeedsConfirmation"/>) when this calendar is not the one the agreed state
    /// was recorded with, or when a round would delete a large part of the calendar. For hosts that can ask the user.
    /// </summary>
    public bool AskBeforeRisk { get; init; }
    /// <summary>The user saw the question and wants this round to go ahead.</summary>
    public bool Confirmed { get; init; }
    /// <summary>A device that keeps notes in a folder of their own runs two rounds, each with its own <see cref="BaseFile"/>.</summary>
    public FolderSyncScope Scope { get; init; }

    internal bool Covers(string key) => Scope == FolderSyncScope.Everything
        || (CalendarSnapshot.KindOf(key) == CalendarSnapshot.Notes) == (Scope == FolderSyncScope.NotesOnly);
}

/// <summary>Where each record lives in the calendar folder, and the folder's own files. Shared by every transport.</summary>
public static class CalendarFolderLayout
{
    public const string DefaultFolder = "my_calendar_sync";
    public const int FormatVersion = 1;
    public const string FormatFile = "format.json", ReadmeFile = "README.md", TimetableFile = "timetable.json", HolidaysFile = "holidays.json";

    private static readonly Regex SafeId = new("^[A-Za-z0-9_-]{1,80}$", RegexOptions.Compiled);
    private static readonly Regex SafeFolder = new(@"^[^\\/:*?""<>|.\s][^\\/:*?""<>|]{0,79}$", RegexOptions.Compiled);

    public static bool IsValidFolder(string folder) => SafeFolder.IsMatch(folder) && !folder.EndsWith('.') && !folder.EndsWith(' ');

    /// <summary>May notes be kept in <paramref name="notesFolder"/> next to the calendar's <paramref name="folder"/>? (Names differing only in case are one folder on Windows; nesting is impossible, a name holds no '/'.)</summary>
    public static bool IsSeparateNotesFolder(string notesFolder, string folder) =>
        IsValidFolder(notesFolder) && !notesFolder.Equals(folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>"items/&lt;id&gt;" → "items/&lt;id&gt;.json" (an id that is not safe as a file name gets a hashed name; the id itself is inside the file).</summary>
    public static string PathFor(string key)
    {
        if (key == CalendarSnapshot.Timetable) return TimetableFile;
        if (key == CalendarSnapshot.Holidays) return HolidaysFile;
        string kind = CalendarSnapshot.KindOf(key), id = key[(kind.Length + 1)..];
        string name = SafeId.IsMatch(id) ? id : "x-" + GitMerge.HashOf(id)[..40];
        return kind + "/" + name + ".json";
    }

    /// <summary>The record kind a file holds (a <see cref="CalendarSnapshot.Folders"/> entry, timetable or holidays), or null for any other file.</summary>
    public static string? KindOfPath(string relPath)
    {
        if (relPath == TimetableFile) return CalendarSnapshot.Timetable;
        if (relPath == HolidaysFile) return CalendarSnapshot.Holidays;
        int slash = relPath.IndexOf('/');
        if (slash <= 0 || relPath.IndexOf('/', slash + 1) >= 0 || !relPath.EndsWith(".json", StringComparison.Ordinal)) return null;   // only direct children of a kind folder
        string kind = relPath[..slash];
        return Array.IndexOf(CalendarSnapshot.Folders, kind) >= 0 ? kind : null;
    }

    public static string FormatText => $"{{\n  \"format\": \"M-DeskCal-sync\",\n  \"version\": {FormatVersion}\n}}\n";

    /// <remarks>
    /// Always LF (docs/SYNC_FORMAT.md): a raw string literal takes its line ends from the source file, which git checks out as CRLF
    /// where core.autocrlf is on, and devices built from different checkouts would then keep rewriting each other's README.
    /// </remarks>
    public static readonly string ReadmeText = """
        # M-DeskCal 캘린더 동기화 폴더

        이 폴더는 M-DeskCal 이 관리합니다. 여러 컴퓨터의 M-DeskCal 이 이 폴더를 통해 같은 달력을 씁니다.
        각 컴퓨터는 동기화할 때마다 이 폴더를 받아 자기 달력과 합치고, 바뀐 것을 다시 올립니다.

        | 위치 | 내용 |
        |---|---|
        | `items/` | 날짜 칸의 할 일 (알림 포함) |
        | `events/` | 일정 (반복 규칙·건너뛴 날·알림 포함) |
        | `countdowns/` | 디데이 |
        | `notes/` | 메모 |
        | `series/` | 할 일의 반복 규칙 |
        | `tags/` | 주제(태그) 설정 |
        | `timetable.json` | 시간표 |
        | `holidays.json` | 휴일 데이터 수정 파일 |

        - 파일 하나가 항목 하나입니다. 지운 항목은 파일이 사라집니다.
        - 직접 고쳐도 되지만, 형식이 틀린 파일은 건너뜁니다. 되도록 프로그램에서 고치세요.
        - 창 위치·표시 설정·AI 설정·잠금 비밀번호는 컴퓨터마다 따로이며 여기에 올라오지 않습니다.
        - 일정 내용이 그대로 들어 있으니 이 저장소는 **비공개**로 두세요.

        """.ReplaceLineEndings("\n");
}

/// <summary>
/// Keeps the calendar in a folder of a shared git repository, whatever the transport. One round: read the folder at the tip of
/// the branch, merge it with this device's calendar record by record (<see cref="GitMerge"/>), write what came from elsewhere into
/// the database and hand what changed here to the transport as one commit. When somebody else published in between, the whole
/// round is repeated on top of their commit. The agreed state is recorded only once the commit is published.
/// </summary>
public sealed class CalendarFolderSync(DeskCalDb db, CalendarSnapshot snapshot)
{
    private const int Attempts = 3;
    /// <summary>
    /// Setting that ties this database to the base file: both get the same new value whenever the agreed state changes. A database
    /// that was swapped for an older copy, restored from a backup or created anew no longer carries it.
    /// </summary>
    public const string BaseIdKey = "foldersync.base_id";
    /// <summary>The same for the agreed state of a <see cref="FolderSyncScope.NotesOnly"/> round.</summary>
    public const string NotesBaseIdKey = BaseIdKey + ".notes";
    /// <summary>A round deleting at least this many records, and at least a quarter of the calendar, is not taken on trust.</summary>
    private const int MassDeletion = 10;

    public async Task<GitSyncReport> RunAsync(ICalendarFolderRemote remote, FolderSyncOptions o, CancellationToken ct)
    {
        if (!CalendarFolderLayout.IsValidFolder(o.Folder)) throw new GitException("폴더 이름에는 / \\ : * ? \" < > | 를 쓸 수 없고 . 으로 시작할 수 없습니다.");
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var folder = await remote.FetchAsync(ct).ConfigureAwait(false);
            var round = Merge(o, folder);
            if (round.Changes.IsEmpty) { round.RecordAgreed(); return round.Report; }

            var outcome = await remote.PushAsync(folder, round.Changes, CommitMessage(o.DeviceName, round.Report), ct).ConfigureAwait(false);
            switch (outcome)
            {
                case PushOutcome.Pushed: round.RecordAgreed(); return round.Report with { Pushed = true };
                case PushOutcome.NothingToPush: round.RecordAgreed(); return round.Report;
            }
            if (attempt >= Attempts) throw new GitException("다른 컴퓨터가 계속 먼저 올려서 이번에는 올리지 못했습니다. 잠시 뒤 다시 시도하세요.");
            // overtaken: start over on top of their commit (what we already took from them is now unchanged here)
        }
    }

    public static string CommitMessage(string device, GitSyncReport report) =>
        $"캘린더 동기화 ({device}): 올림 {report.Sent}, 지움 {report.RemovedThere}";

    /// <summary>One round of merging, before anything is published.</summary>
    internal sealed record Round(GitSyncReport Report, FolderChanges Changes, Action RecordAgreed);

    internal Round Merge(FolderSyncOptions o, RemoteFolder folder)
    {
        var warnings = new List<string>();
        var byPath = new Dictionary<string, FolderFile>(StringComparer.Ordinal);
        foreach (var f in folder.Files) byPath.TryAdd(f.RelPath, f);
        CheckFormat(byPath.GetValueOrDefault(CalendarFolderLayout.FormatFile));

        // the folder
        var remote = new Dictionary<string, SyncDoc>(StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var unreadable = new HashSet<string>(StringComparer.Ordinal);        // keys whose file is broken: left alone on both sides
        foreach (var file in folder.Files)
        {
            if (CalendarFolderLayout.KindOfPath(file.RelPath) is not { } kind || !o.Covers(kind)) continue;
            string fallbackKey = kind is CalendarSnapshot.Timetable or CalendarSnapshot.Holidays
                ? kind : kind + "/" + Path.GetFileNameWithoutExtension(file.RelPath);
            if (file.Text is null)
            {
                unreadable.Add(fallbackKey);
                warnings.Add($"읽을 수 없는 파일을 건너뛰었습니다: {file.RelPath} ({file.Error})");
                continue;
            }
            try
            {
                var doc = CalendarSnapshot.ParseRemote(kind, file.Text);
                if (!remote.TryAdd(doc.Key, doc)) { warnings.Add($"같은 항목이 두 파일에 있어 하나만 읽었습니다: {file.RelPath}"); continue; }
                paths[doc.Key] = file.RelPath;
            }
            catch (FormatException ex)
            {
                unreadable.Add(fallbackKey);
                warnings.Add($"읽을 수 없는 파일을 건너뛰었습니다: {file.RelPath} ({ex.Message})");
            }
        }

        // this device, and what both agreed on last time
        var watch = new ChangeWatch(db, snapshot.HolidaysPath);
        string fpBeforeCollect = watch.Fingerprint();
        var local = snapshot.Collect();
        var stored = BaseStore.Load(o.BaseFile, o.RemoteId, folder.Branch, o.Folder);
        // records that left this folder's scope are forgotten, so taking them back in later is a first sync (nothing counts as deleted)
        foreach (var key in stored.Hashes.Keys.Where(k => !o.Covers(k)).ToList()) stored.Hashes.Remove(key);
        var settings = new SettingsStore(db);
        string baseIdKey = o.Scope == FolderSyncScope.NotesOnly ? NotesBaseIdKey : BaseIdKey;
        string? calendarId = settings.GetString(baseIdKey);
        // an agreed state recorded with another database says nothing about this one: what is missing here was not deleted here
        bool otherCalendar = stored.Id is not null && stored.Id != calendarId;
        var baseState = otherCalendar ? new Dictionary<string, string>(StringComparer.Ordinal) : stored.Hashes;
        bool ask = o.AskBeforeRisk && !o.Confirmed;
        GitException Question(string message) =>
            new((o.Scope == FolderSyncScope.NotesOnly ? $"[메모 폴더 {o.Folder}] " : "") + message) { NeedsConfirmation = true };
        if (otherCalendar)
        {
            if (ask) throw Question("이 컴퓨터의 달력이 마지막 동기화 때의 것과 다릅니다. 옛 사본이나 백업으로 바뀌었을 수 있습니다.\n" +
                                    "계속하면 지난 동기화 기록을 쓰지 않고 저장소와 합칩니다. 옛 항목이 다시 나타날 수 있습니다.");
            warnings.Add("달력이 마지막 동기화 때의 것과 달라, 지난 기록 없이 저장소와 합쳤습니다.");
        }
        var localDocs = local.Docs.Where(kv => o.Covers(kv.Key) && !unreadable.Contains(kv.Key)).ToDictionary();
        var baseHashes = baseState.Where(kv => !unreadable.Contains(kv.Key)).ToDictionary();

        var plan = GitMerge.Plan(localDocs, local.DeletedAt, remote, baseHashes);

        if (ask)
        {
            int size = Math.Max(stored.Hashes.Count, remote.Count);
            bool TooMany(int deletes) => deletes >= MassDeletion && deletes * 4 >= size;
            if (TooMany(plan.DeleteRemote.Count) || TooMany(plan.DeleteLocal.Count))
                throw Question($"이번 동기화는 많은 항목을 지웁니다 (전체 약 {size}개 중 저장소에서 {plan.DeleteRemote.Count}개, 이 컴퓨터에서 {plan.DeleteLocal.Count}개).\n" +
                               "직접 지운 것이 아니라면 취소하세요.");
        }

        // into the database
        SnapshotApplyResult applied = new(new HashSet<string>(), new HashSet<string>(), false);
        string syncedFingerprint = fpBeforeCollect;
        if (plan.ChangesLocal)
        {
            Backup(o.BackupDir);
            applied = snapshot.Apply(plan.ApplyLocal, plan.DeleteLocal, localDocs.ToDictionary(kv => kv.Key, kv => kv.Value.Hash));
            syncedFingerprint = watch.Fingerprint();
        }

        // into the folder
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        var deletes = new List<string>();
        foreach (var d in plan.WriteRemote)
            writes[paths.TryGetValue(d.Key, out var existing) ? existing : CalendarFolderLayout.PathFor(d.Key)] = d.Text;
        foreach (var key in plan.DeleteRemote)
            if (paths.TryGetValue(key, out var file)) deletes.Add(file);
        WriteIfDifferent(CalendarFolderLayout.FormatFile, CalendarFolderLayout.FormatText);
        WriteIfDifferent(CalendarFolderLayout.ReadmeFile, CalendarFolderLayout.ReadmeText);

        void WriteIfDifferent(string relPath, string text)
        {
            if (byPath.TryGetValue(relPath, out var f) && f.Text is not null && NormalizeLineEndings(f.Text) == NormalizeLineEndings(text)) return;
            writes[relPath] = text;
        }

        static string NormalizeLineEndings(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

        // the agreed state: a record skipped because it was edited meanwhile keeps its old base, so the next sync sees the edit
        var agreed = new Dictionary<string, string>(plan.Agreed, StringComparer.Ordinal);
        foreach (var key in applied.Skipped.Concat(unreadable))
        {
            if (baseState.TryGetValue(key, out var old)) agreed[key] = old; else agreed.Remove(key);
        }

        int received = plan.ApplyLocal.Count(d => applied.Done.Contains(d.Key)), removedHere = plan.DeleteLocal.Count(applied.Done.Contains);
        var report = new GitSyncReport(received, removedHere, plan.WriteRemote.Count, plan.DeleteRemote.Count, plan.Conflicts, applied.Skipped.Count,
            applied.HolidaysChanged, false, warnings) { SyncedFingerprint = syncedFingerprint };
        string branch = folder.Branch;
        bool unchanged = !otherCalendar && stored.Id is not null && stored.Hashes.Count == agreed.Count
            && agreed.All(kv => stored.Hashes.TryGetValue(kv.Key, out var h) && h == kv.Value);
        return new Round(report, new FolderChanges(writes, deletes), () =>
        {
            string id = unchanged ? stored.Id! : Guid.NewGuid().ToString("N");
            if (!unchanged) settings.SetString(baseIdKey, id);      // the database first: stopping in between only costs a careful next sync
            BaseStore.Save(o.BaseFile, o.RemoteId, branch, o.Folder, id, agreed);
        });
    }

    private static void CheckFormat(FolderFile? file)
    {
        if (file?.Text is not { } text) return;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("version", out var v)
                && v.TryGetInt32(out int version) && version > CalendarFolderLayout.FormatVersion)
                throw new GitException("저장소의 캘린더 폴더는 이 프로그램보다 새로운 버전이 만든 형식입니다. 프로그램을 업데이트하세요.");
        }
        catch (JsonException) { /* rewritten by this round */ }
    }

    private void Backup(string dir)
    {
        Directory.CreateDirectory(dir);
        db.Backup(Path.Combine(dir, $"before-gitsync-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.db"));
        foreach (var old in new DirectoryInfo(dir).GetFiles("before-gitsync-*.db").OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(10))
            try { old.Delete(); } catch (IOException) { }
    }
}

/// <summary>
/// What both sides held after the last successful sync, per record (hash), for one repository/branch/folder, and which database
/// that was (<see cref="CalendarFolderSync.BaseIdKey"/>; null in files written before 2026-12-05, which are taken as they are).
/// </summary>
internal static class BaseStore
{
    internal sealed record State(Dictionary<string, string> Hashes, string? Id);

    private static State Empty() => new(new(StringComparer.Ordinal), null);

    public static State Load(string path, string url, string branch, string folder)
    {
        try
        {
            if (!File.Exists(path)) return Empty();
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var e = doc.RootElement;
            if (S(e, "remote") != url || S(e, "branch") != branch || S(e, "folder") != folder) return Empty();   // another place: a first sync
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (e.TryGetProperty("hashes", out var h) && h.ValueKind == JsonValueKind.Object)
                foreach (var p in h.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.String) map[p.Name] = p.Value.GetString()!;
            return new State(map, S(e, "calendar"));
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return Empty(); }

        static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    public static void Save(string path, string url, string branch, string folder, string calendarId, IReadOnlyDictionary<string, string> hashes)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("remote", url); w.WriteString("branch", branch); w.WriteString("folder", folder);
            w.WriteString("calendar", calendarId);
            w.WriteStartObject("hashes");
            foreach (var (k, v) in hashes.OrderBy(kv => kv.Key, StringComparer.Ordinal)) w.WriteString(k, v);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        CalendarSnapshot.WriteFileAtomic(path, Encoding.UTF8.GetString(ms.ToArray()));
    }
}
