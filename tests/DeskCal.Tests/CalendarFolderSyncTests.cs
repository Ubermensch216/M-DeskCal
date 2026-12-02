using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>
/// A shared calendar folder kept in memory: a branch that moves one commit at a time. Publishing on top of anything but the tip is
/// refused (like a non-fast-forward push or a GitHub ref update with force=false), so it stands in for any transport.
/// </summary>
internal sealed class MemoryFolderRemote : ICalendarFolderRemote
{
    private sealed record Snapshot(string Branch, IReadOnlyList<FolderFile> Files, int Version) : RemoteFolder(Branch, Files);

    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
    public int Version { get; private set; }
    public List<string> Messages { get; } = [];
    /// <summary>Runs after a fetch and before the matching push, to let "another device" publish in between.</summary>
    public Action? BetweenFetchAndPush { get; set; }
    public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

    public Task<RemoteFolder> FetchAsync(CancellationToken ct)
    {
        var files = Files.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => Unreadable.Contains(kv.Key) ? new FolderFile(kv.Key, null, "읽기 실패") : new FolderFile(kv.Key, kv.Value)).ToList();
        RemoteFolder snap = new Snapshot("main", files, Version);
        var between = BetweenFetchAndPush;
        BetweenFetchAndPush = null;
        between?.Invoke();
        return Task.FromResult(snap);
    }

    public Task<PushOutcome> PushAsync(RemoteFolder from, FolderChanges changes, string message, CancellationToken ct)
    {
        if (((Snapshot)from).Version != Version) return Task.FromResult(PushOutcome.Overtaken);
        bool changed = false;
        foreach (var (path, text) in changes.Writes)
            if (!Files.TryGetValue(path, out var old) || old != text) { Files[path] = text; changed = true; }
        foreach (var path in changes.Deletes) changed |= Files.Remove(path);
        if (!changed) return Task.FromResult(PushOutcome.NothingToPush);
        Version++;
        Messages.Add(message);
        return Task.FromResult(PushOutcome.Pushed);
    }

    /// <summary>Another device commits directly to the folder.</summary>
    public void Commit(Action<Dictionary<string, string>> edit) { edit(Files); Version++; }
}

public sealed class CalendarFolderSyncTests : IDisposable
{
    private readonly DbFixture _a = new(), _b = new();
    private readonly MemoryFolderRemote _remote = new();
    public void Dispose() { _a.Dispose(); _b.Dispose(); }

    private static CalendarSnapshot Snap(DbFixture f) => new(f.Db, f.Clock, f.TempFile("holidays.json"));

    private static FolderSyncOptions Options(DbFixture f, string device) =>
        new("mem://calendar", CalendarFolderLayout.DefaultFolder, f.TempFile("base.json"), f.TempFile("backup"), device);

    private Task<GitSyncReport> Sync(DbFixture f, string device) =>
        new CalendarFolderSync(f.Db, Snap(f)).RunAsync(_remote, Options(f, device), CancellationToken.None);

    [Fact]
    public async Task Two_devices_share_one_calendar_through_any_transport()
    {
        CalendarSnapshotTests.Seed(_a);
        var first = await Sync(_a, "PC");
        Assert.True(first.Pushed);
        Assert.Equal(CalendarFolderLayout.FormatText, _remote.Files["format.json"]);
        Assert.Equal(CalendarFolderLayout.ReadmeText, _remote.Files["README.md"]);
        Assert.Contains("timetable.json", _remote.Files.Keys);
        Assert.Contains("holidays.json", _remote.Files.Keys);
        Assert.StartsWith("캘린더 동기화 (PC): 올림 ", Assert.Single(_remote.Messages));
        // every record sits where the layout says, with the canonical text this device collected
        foreach (var (key, doc) in Snap(_a).Collect().Docs)
            Assert.Equal(doc.Text, _remote.Files[CalendarFolderLayout.PathFor(key)]);

        var second = await Sync(_b, "Phone");
        Assert.Equal(first.Sent, second.Received);
        Assert.False(second.Pushed);
        Assert.Equal(Snap(_a).Collect().Docs.Keys.Order(), Snap(_b).Collect().Docs.Keys.Order());

        _b.Clock.Advance(60_000);
        var task = _b.Items.GetByDay("2026-11-20").Single();
        _b.Items.SoftDelete(task.Id);
        _b.Items.Add("2026-11-22", "폰에서 추가");
        var fromB = await Sync(_b, "Phone");
        Assert.Equal(1, fromB.Sent); Assert.Equal(1, fromB.RemovedThere);
        Assert.DoesNotContain($"items/{task.Id}.json", _remote.Files.Keys);

        var toA = await Sync(_a, "PC");
        Assert.Equal(1, toA.Received); Assert.Equal(1, toA.RemovedHere);
        Assert.True(_a.Items.Get(task.Id)!.Deleted);

        int commits = _remote.Version;
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_a, "PC")).Summary());
        Assert.Equal("바뀐 것이 없습니다.", (await Sync(_b, "Phone")).Summary());
        Assert.Equal(commits, _remote.Version);                                  // settled: no commit ping-pong
    }

    [Fact]
    public async Task Overtaken_rounds_start_over_on_top_of_the_other_commit()
    {
        _a.Items.Add("2026-11-20", "A");
        await Sync(_a, "PC");
        await Sync(_b, "Phone");

        _b.Items.Add("2026-11-21", "폰");
        string otherKey = "";
        _remote.BetweenFetchAndPush = () =>
        {
            _a.Items.Add("2026-11-22", "PC가 먼저");
            var r = Sync(_a, "PC").GetAwaiter().GetResult();                   // the PC publishes while the phone is merging
            Assert.True(r.Pushed);
            otherKey = _a.Items.GetByDay("2026-11-22").Single().Id;
        };
        var b = await Sync(_b, "Phone");
        Assert.True(b.Pushed);
        Assert.Equal("PC가 먼저", _b.Items.Get(otherKey)!.Content);            // taken in on the second round
        Assert.Contains($"items/{otherKey}.json", _remote.Files.Keys);

        await Sync(_a, "PC");
        Assert.Single(_a.Items.GetByDay("2026-11-21"));
    }

    [Fact]
    public async Task Being_overtaken_every_time_gives_up_without_recording_an_agreement()
    {
        _a.Items.Add("2026-11-20", "A");
        var always = new AlwaysOvertaken();
        var e = await Assert.ThrowsAsync<GitException>(() =>
            new CalendarFolderSync(_a.Db, Snap(_a)).RunAsync(always, Options(_a, "PC"), CancellationToken.None));
        Assert.Contains("먼저 올려서", e.Message);
        Assert.Equal(3, always.Pushes);
        Assert.False(File.Exists(_a.TempFile("base.json")));                    // nothing was published, so nothing is agreed
    }

    private sealed class AlwaysOvertaken : ICalendarFolderRemote
    {
        public int Pushes { get; private set; }
        public Task<RemoteFolder> FetchAsync(CancellationToken ct) => Task.FromResult(new RemoteFolder("main", []));
        public Task<PushOutcome> PushAsync(RemoteFolder from, FolderChanges changes, string message, CancellationToken ct) { Pushes++; return Task.FromResult(PushOutcome.Overtaken); }
    }

    [Fact]
    public async Task An_unreadable_file_leaves_the_record_alone_on_both_sides()
    {
        var item = _a.Items.Add("2026-11-20", "소중한 할 일");
        await Sync(_a, "PC");
        string path = $"items/{item.Id}.json";
        _remote.Unreadable.Add(path);

        var r = await Sync(_a, "PC");
        Assert.Contains(r.Warnings, w => w.Contains(path) && w.Contains("읽기 실패"));
        Assert.False(_a.Items.Get(item.Id)!.Deleted);
        Assert.True(_remote.Files.ContainsKey(path));                            // not rewritten or deleted either
    }

    [Fact]
    public async Task A_folder_written_by_a_newer_version_is_refused_before_anything_changes()
    {
        _remote.Commit(f => f["format.json"] = "{ \"format\": \"M-DeskCal-sync\", \"version\": 99 }");
        _a.Items.Add("2026-11-20", "A");
        var e = await Assert.ThrowsAsync<GitException>(() => Sync(_a, "PC"));
        Assert.Contains("업데이트", e.Message);
        Assert.Single(_remote.Files);
    }

    [Fact]
    public async Task Files_outside_the_layout_are_ignored_and_kept()
    {
        _remote.Commit(f =>
        {
            f["notes.txt"] = "사람이 둔 메모";
            f["items/nested/x.json"] = "{ 망가짐";
            f["unknown/y.json"] = "{}";
        });
        var r = await Sync(_a, "PC");
        Assert.Empty(r.Warnings);
        Assert.Equal("사람이 둔 메모", _remote.Files["notes.txt"]);
        Assert.True(_remote.Files.ContainsKey("items/nested/x.json"));
    }

    [Theory]
    [InlineData("items/abc.json", "items")]
    [InlineData("events/abc.json", "events")]
    [InlineData("timetable.json", "timetable")]
    [InlineData("holidays.json", "holidays")]
    [InlineData("format.json", null)]
    [InlineData("README.md", null)]
    [InlineData("items/abc.txt", null)]
    [InlineData("items/sub/abc.json", null)]
    [InlineData("other/abc.json", null)]
    public void Files_map_to_record_kinds(string relPath, string? kind) => Assert.Equal(kind, CalendarFolderLayout.KindOfPath(relPath));

    [Fact]
    public void Record_paths_are_safe_file_names()
    {
        Assert.Equal("items/abc-1_2.json", CalendarFolderLayout.PathFor("items/abc-1_2"));
        Assert.Equal("timetable.json", CalendarFolderLayout.PathFor("timetable"));
        var odd = CalendarFolderLayout.PathFor("events/../../etc");
        Assert.StartsWith("events/x-", odd);
        Assert.Equal("events", CalendarFolderLayout.KindOfPath(odd));
    }
}
