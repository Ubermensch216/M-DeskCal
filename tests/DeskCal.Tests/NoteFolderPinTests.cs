using System.Text.Json;
using DeskCal.Core;
using DeskCal.Core.Exchange;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>Schema v13: a note's folder and pin, shared with the phone apps - and the upgrade that must not lose what a v12 device kept for them.</summary>
public sealed class NoteFolderPinTests : IDisposable
{
    private readonly DbFixture _a = new(), _b = new();
    private readonly MemoryFolderRemote _remote = new();
    public void Dispose() { _a.Dispose(); _b.Dispose(); }

    private static CalendarSnapshot Snap(DbFixture f) => new(f.Db, f.Clock, f.TempFile("holidays.json"));
    private Task<GitSyncReport> Sync(DbFixture f) =>
        new CalendarFolderSync(f.Db, Snap(f)).RunAsync(_remote,
            new FolderSyncOptions("mem", CalendarFolderLayout.DefaultFolder, f.TempFile("base.json"), f.TempFile("backup"), "dev"), CancellationToken.None);
    private static (string?, bool) Of(DbFixture f, string id) => f.Notes.Get(id) is { } n ? (n.Folder, n.Pinned) : throw new InvalidOperationException(id);

    private static void Sql(DbFixture f, string sql, params (string Name, object Value)[] args)
    {
        using var c = f.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Only_a_real_change_of_folder_or_pin_moves_the_edit_time()
    {
        var n = _a.Notes.Add("t", "c");
        Assert.Equal((null, false), Of(_a, n.Id));

        _a.Clock.Advance();
        Assert.False(_a.Notes.SetFolder(n.Id, null));
        Assert.False(_a.Notes.SetFolder(n.Id, "  "));
        Assert.False(_a.Notes.SetPinned(n.Id, false));
        Assert.Equal(n.UpdatedAt, _a.Notes.Get(n.Id)!.UpdatedAt);

        Assert.True(_a.Notes.SetFolder(n.Id, " 업무 "));
        Assert.Equal(_a.Clock.NowMs, _a.Notes.Get(n.Id)!.UpdatedAt);
        _a.Clock.Advance();
        Assert.True(_a.Notes.SetPinned(n.Id, true));
        long stamp = _a.Clock.NowMs;
        Assert.Equal(stamp, _a.Notes.Get(n.Id)!.UpdatedAt);

        _a.Clock.Advance();
        Assert.False(_a.Notes.SetFolder(n.Id, "업무"));
        Assert.False(_a.Notes.SetPinned(n.Id, true));
        Assert.Equal(stamp, _a.Notes.Get(n.Id)!.UpdatedAt);
        Assert.Equal(("업무", true), Of(_a, n.Id));

        _a.Notes.SoftDelete(n.Id);
        Assert.False(_a.Notes.SetPinned(n.Id, false));
        Assert.False(_a.Notes.SetFolder(n.Id, null));
    }

    [Fact]
    public void Editing_colouring_and_restoring_a_note_keep_its_folder_and_pin()
    {
        var n = _a.Notes.Add("t", "one");
        _a.Notes.SetFolder(n.Id, "업무"); _a.Notes.SetPinned(n.Id, true);

        var updated = _a.Notes.Update(n.Id, "t2", "two")!;
        Assert.Equal(("업무", true), (updated.Folder, updated.Pinned));
        _a.Notes.SetColor(n.Id, "#FFE066");
        _a.Notes.RestoreFromHistory(_a.History.List(EntityNames.Note, n.Id)[0].Id);
        _a.Notes.SoftDelete(n.Id); _a.Notes.Undelete(n.Id);
        Assert.Equal(("업무", true), Of(_a, n.Id));
        Assert.Equal(("업무", true), _a.Notes.List().Select(x => (x.Folder, x.Pinned)).Single());
        _a.Notes.Add("another", "");
        Assert.Equal(1, _a.Notes.List().Count(x => x.Pinned));
    }

    [Fact]
    public async Task Folder_and_pin_travel_between_devices_and_defaults_are_left_out_of_the_file()
    {
        var n = _a.Notes.Add("메모", "내용");
        await Sync(_a);
        string file = $"notes/{n.Id}.json", plain = _remote.Files[file];
        Assert.DoesNotContain("folder", plain); Assert.DoesNotContain("pinned", plain);
        await Sync(_b);

        _a.Clock.Advance(); _a.Notes.SetFolder(n.Id, "업무"); _a.Notes.SetPinned(n.Id, true);
        Assert.Equal(1, (await Sync(_a)).Sent);
        Assert.EndsWith($"\"updatedAt\": {_a.Clock.NowMs},\n  \"folder\": \"업무\",\n  \"pinned\": true\n}}\n", _remote.Files[file]);
        Assert.Equal(1, (await Sync(_b)).Received);
        Assert.Equal(("업무", true), Of(_b, n.Id));

        _b.Clock.Advance(5_000); _b.Notes.Update(n.Id, "메모", "B에서 고침");
        await Sync(_b); await Sync(_a);
        Assert.Equal(("업무", true), Of(_a, n.Id));

        _a.Clock.Advance(10_000); _a.Notes.SetFolder(n.Id, null); _a.Notes.SetPinned(n.Id, false);
        await Sync(_a); await Sync(_b);
        Assert.Equal((null, false), Of(_b, n.Id));
        Assert.DoesNotContain("folder", _remote.Files[file]); Assert.DoesNotContain("pinned", _remote.Files[file]);
        Assert.False((await Sync(_a)).Pushed);
    }

    /// <summary>
    /// A v12 device next to a newer one: its notes came from the folder, the fields it did not know sit in "sync.extra.*", and its agreed
    /// state holds the hashes of the text v12 wrote. Upgrading must leave nothing to send and nothing to take.
    /// </summary>
    [Fact]
    public async Task Upgrading_a_v12_device_takes_over_the_kept_values_and_uploads_nothing()
    {
        // id → (the unknown fields as v12 kept them, expected folder, expected pin)
        var cases = new Dictionary<string, (string? Extra, string? Folder, bool Pinned)>
        {
            ["plain"] = (null, null, false),
            ["both"] = ("""{"folder":"업무 \"A\" \\ \uD83D\uDED2","pinned":true}""", "업무 \"A\" \\ 🛒", true),
            ["folder-only"] = ("""{"folder":"개인"}""", "개인", false),
            ["pin-only"] = ("""{"pinned":true}""", null, true),
            ["others"] = ("""{"archived":true,"folder":"개인","pinned":true,"zoom":{"a":[1,2.50],"b":null}}""", "개인", true),
            ["only-others"] = ("""{"zoom":1}""", null, false),
            ["wrong-types"] = ("""{"folder":5,"pinned":"yes"}""", null, false),
            ["nested"] = ("""{"folder":{"name":"x"},"pinned":1}""", null, false),
            ["defaults"] = ("""{"folder":null,"pinned":false}""", null, false),
            ["empty"] = ("""{"folder":""}""", null, false),
        };
        static string V12Text(string id, string? extra)
        {
            string head = $"{{\n  \"id\": \"{id}\",\n  \"title\": \"t\",\n  \"content\": \"c\",\n  \"color\": null,\n  \"status\": 0,\n  \"createdAt\": 1,\n  \"updatedAt\": 2";
            if (extra is null) return head + "\n}\n";
            using var doc = JsonDocument.Parse(extra);
            string body = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
                { WriteIndented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            return head + "," + body[1..] + "\n";
        }
        foreach (var (id, x) in cases) _remote.Files[$"notes/{id}.json"] = V12Text(id, x.Extra);
        await Sync(_a);
        string baseText = File.ReadAllText(_a.TempFile("base.json"));
        foreach (var (id, x) in cases)
        {
            string now = Snap(_a).Collect().Docs["notes/" + id].Hash;
            Assert.Contains(now, baseText);
            baseText = baseText.Replace(now, GitMerge.HashOf(V12Text(id, x.Extra)));
        }
        File.WriteAllText(_a.TempFile("base.json"), baseText);

        Sql(_a, "ALTER TABLE notes DROP COLUMN folder; ALTER TABLE notes DROP COLUMN pinned; DELETE FROM settings WHERE key LIKE 'sync.extra.%'; PRAGMA user_version = 12;");
        foreach (var (id, x) in cases.Where(kv => kv.Value.Extra is not null))
            Sql(_a, "INSERT INTO settings(key, value) VALUES($k, $v)", ("$k", "sync.extra.notes/" + id), ("$v", x.Extra!));
        var folderBefore = new Dictionary<string, string>(_remote.Files);

        _a.Db.Migrate();

        Assert.Equal(13, _a.Db.SchemaVersion());
        foreach (var (id, x) in cases)
        {
            Assert.Equal((x.Folder, x.Pinned), Of(_a, id));
            Assert.Equal(2, _a.Notes.Get(id)!.UpdatedAt);                      // an upgrade is not an edit
        }
        var report = await Sync(_a);
        Assert.Equal("바뀐 것이 없습니다.", report.Summary());
        Assert.False(report.Pushed);
        Assert.Equal(folderBefore, _remote.Files);

        // the fields nobody here knows are still kept, also when the note is edited and uploaded after the upgrade
        _a.Clock.Advance();
        _a.Notes.Update("others", "t", "고침");
        await Sync(_a);
        Assert.EndsWith("\"folder\": \"개인\",\n  \"pinned\": true,\n  \"archived\": true,\n  \"zoom\": {\n    \"a\": [\n      1,\n      2.50\n    ],\n    \"b\": null\n  }\n}\n",
            _remote.Files["notes/others.json"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"folder\":\"업")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public void Broken_kept_values_do_not_stop_the_upgrade_and_are_not_thrown_away(string kept)
    {
        var bad = _a.Notes.Add("t", "소중한 내용"); var good = _a.Notes.Add("t2", "c2");
        Sql(_a, "ALTER TABLE notes DROP COLUMN folder; ALTER TABLE notes DROP COLUMN pinned; PRAGMA user_version = 12;");
        _a.Settings.SetString("sync.extra.notes/" + bad.Id, kept);
        _a.Settings.SetString("sync.extra.notes/" + good.Id, """{"folder":"업무","pinned":true}""");
        _a.Settings.SetString("sync.extra.notes/gone", """{"pinned":true}""");

        _a.Db.Migrate();

        Assert.Equal("소중한 내용", _a.Notes.Get(bad.Id)!.Content);
        Assert.Equal((null, false), Of(_a, bad.Id));
        Assert.Equal(("업무", true), Of(_a, good.Id));
        Assert.Equal(kept, _a.Settings.GetString("sync.extra.notes/" + bad.Id));
        Assert.Contains("notes/" + bad.Id, Snap(_a).Collect().Docs.Keys);
    }

    [Fact]
    public void A_backup_file_carries_folder_and_pin_and_older_files_still_load()
    {
        var n = _a.Notes.Add("메모", "내용");
        _a.Notes.SetFolder(n.Id, "업무"); _a.Notes.SetPinned(n.Id, true);
        string json = JsonExchange.Write(new ExchangeService(_a.Db, _a.Clock).Collect(), DateTimeOffset.Now);
        new ExchangeService(_b.Db, _b.Clock).Apply(JsonExchange.Read(json).Bundle);
        Assert.Equal(("업무", true), Of(_b, n.Id));

        var old = JsonExchange.Read("""{"format":"M-DeskCal","version":1,"notes":[{"id":"old","title":"t","content":"c"}]}""");
        Assert.Empty(old.Warnings);
        new ExchangeService(_b.Db, _b.Clock).Apply(old.Bundle);
        Assert.Equal((null, false), Of(_b, "old"));
    }
}
