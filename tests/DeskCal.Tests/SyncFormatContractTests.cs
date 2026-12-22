using System.Text;
using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>
/// The sync folder format (docs/SYNC_FORMAT.md) pinned by golden files: every device that shares a calendar folder - the desktop
/// app, the phone app (M-MobileCal), any later version - must read these files and write them back byte for byte, because the
/// merge compares records by the hash of their text. A change to <see cref="CalendarSnapshot"/>'s writer breaks these tests on
/// purpose. When the format is changed deliberately, regenerate the golden files with DESKCAL_REGEN_SYNC_FIXTURES=1, review the
/// diff, update SYNC_FORMAT.md and note it in docs/MOBILECAL_LINK.md.
/// </summary>
public sealed class SyncFormatContractTests : IDisposable
{
    private const string Version = "sync-format-v1";
    private readonly DbFixture _f = new();
    public void Dispose() => _f.Dispose();

    internal static string FixtureRoot
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "DeskCal.Tests.csproj")))
                    return Path.Combine(dir.FullName, "fixtures", Version);
            throw new DirectoryNotFoundException("tests/DeskCal.Tests 폴더를 찾지 못했습니다.");
        }
    }

    private static string Folder => Path.Combine(FixtureRoot, CalendarFolderLayout.DefaultFolder);

    /// <summary>Records with fields added later. Kept apart because the phone apps' tests load the golden folder and count its records.</summary>
    private static string Additional => Path.Combine(FixtureRoot, "additional");

    /// <summary>Every file of the golden calendar folder as relative path → exact text (no BOM, no CR allowed).</summary>
    private static SortedDictionary<string, string> ReadFolder(string root)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            byte[] bytes = File.ReadAllBytes(file);
            files[Path.GetRelativePath(root, file).Replace('\\', '/')] = new UTF8Encoding(false, true).GetString(bytes);
        }
        return files;
    }

    private static IEnumerable<(string Rel, string Kind, string Text)> Records(string root) =>
        ReadFolder(root).Where(kv => CalendarFolderLayout.KindOfPath(kv.Key) is not null)
            .Select(kv => (kv.Key, CalendarFolderLayout.KindOfPath(kv.Key)!, kv.Value));

    [Fact]
    public void Regenerate_golden_files_when_asked()
    {
        if (Environment.GetEnvironmentVariable("DESKCAL_REGEN_SYNC_FIXTURES") != "1") return;
        foreach (var root in new[] { Folder, Additional })
            foreach (var (rel, kind, text) in Records(root).ToList())
            {
                var doc = CalendarSnapshot.ParseRemote(kind, text);
                string target = CalendarFolderLayout.PathFor(doc.Key);
                CalendarSnapshot.WriteFileAtomic(Path.Combine(root, target), doc.Text);
                if (target != rel) File.Delete(Path.Combine(root, rel));
            }
        CalendarSnapshot.WriteFileAtomic(Path.Combine(Folder, CalendarFolderLayout.FormatFile), CalendarFolderLayout.FormatText);
        CalendarSnapshot.WriteFileAtomic(Path.Combine(Folder, CalendarFolderLayout.ReadmeFile), CalendarFolderLayout.ReadmeText);
    }

    [Fact]
    public void Golden_files_are_plain_utf8_with_lf_line_ends()
    {
        foreach (var file in Directory.EnumerateFiles(FixtureRoot, "*", SearchOption.AllDirectories)
                     .Where(f => !f.Contains(Path.DirectorySeparatorChar + "noncanonical" + Path.DirectorySeparatorChar)))
        {
            byte[] bytes = File.ReadAllBytes(file);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"BOM: {file}");
            Assert.DoesNotContain((byte)'\r', bytes);                       // a CR here means git converted the file (see .gitattributes)
            Assert.EndsWith("\n", Encoding.UTF8.GetString(bytes));
        }
    }

    [Fact]
    public void Every_record_file_is_already_canonical_byte_for_byte()
    {
        int n = 0;
        foreach (var (rel, kind, text) in Records(Folder).Concat(Records(Additional)))
        {
            var doc = CalendarSnapshot.ParseRemote(kind, text);
            Assert.Equal(text, doc.Text);                                   // reading and writing back changes nothing
            Assert.Equal(rel, CalendarFolderLayout.PathFor(doc.Key));       // and the file sits where the layout puts it
            n++;
        }
        Assert.True(n >= 15, $"정답 파일 레코드가 {n}개뿐입니다.");
    }

    [Fact]
    public void The_folder_files_match_the_layout()
    {
        var files = ReadFolder(Folder);
        Assert.Equal(CalendarFolderLayout.FormatText, files[CalendarFolderLayout.FormatFile]);
        Assert.Equal(CalendarFolderLayout.ReadmeText, files[CalendarFolderLayout.ReadmeFile]);
        Assert.All(files.Keys, rel => Assert.True(
            CalendarFolderLayout.KindOfPath(rel) is not null || rel is CalendarFolderLayout.FormatFile or CalendarFolderLayout.ReadmeFile,
            $"규칙 밖의 파일: {rel}"));
    }

    [Fact]
    public void The_golden_folder_covers_every_kind_and_the_tricky_cases()
    {
        var records = Records(Folder).ToList();
        foreach (var kind in CalendarSnapshot.Folders.Append(CalendarSnapshot.Timetable).Append(CalendarSnapshot.Holidays))
            Assert.Contains(records, r => r.Kind == kind);
        Assert.Contains(records, r => r.Rel.StartsWith("items/x-", StringComparison.Ordinal));              // an id that is not a safe file name
        Assert.Contains(records, r => r.Text.Contains("\"futureFlag\": true", StringComparison.Ordinal));   // fields from a newer version
        Assert.Contains(records, r => r.Text.Contains("\"kind\": 1", StringComparison.Ordinal));            // a journal entry
        Assert.Contains(Records(Additional), r => r.Text.Contains("\"folder\": ", StringComparison.Ordinal) && r.Text.Contains("\"pinned\": true", StringComparison.Ordinal));
        Assert.Contains(records, r => r.Text.Contains("\\n", StringComparison.Ordinal) && r.Text.Contains("\\\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Records_survive_a_trip_through_a_database_unchanged()
    {
        var snap = new CalendarSnapshot(_f.Db, _f.Clock, _f.TempFile("holidays.json"));
        var docs = Records(Folder).Concat(Records(Additional)).Select(r => CalendarSnapshot.ParseRemote(r.Kind, r.Text)).ToList();
        var applied = snap.Apply(docs, [], new Dictionary<string, string>());
        Assert.Empty(applied.Skipped);
        Assert.Equal(docs.Count, applied.Done.Count);

        var back = snap.Collect().Docs;
        Assert.Equal(docs.Select(d => d.Key).Order(StringComparer.Ordinal), back.Keys.Order(StringComparer.Ordinal));
        foreach (var d in docs)
        {
            Assert.Equal(d.Text, back[d.Key].Text);
            Assert.Equal(d.Hash, back[d.Key].Hash);
        }
    }

    [Fact]
    public void Hand_written_variants_read_as_the_canonical_record()
    {
        var canonical = ReadFolder(Folder);
        var variants = ReadFolder(Path.Combine(FixtureRoot, "noncanonical"));
        Assert.NotEmpty(variants);
        foreach (var (rel, text) in variants)
        {
            var doc = CalendarSnapshot.ParseRemote(CalendarFolderLayout.KindOfPath(rel)!, text);
            Assert.Equal(canonical[rel], doc.Text);
        }
    }

    [Fact]
    public async Task A_merge_of_the_golden_folder_with_an_identical_device_changes_nothing()
    {
        // a device that already holds exactly the golden records must find nothing to send and nothing to take
        var snap = new CalendarSnapshot(_f.Db, _f.Clock, _f.TempFile("holidays.json"));
        snap.Apply(Records(Folder).Select(r => CalendarSnapshot.ParseRemote(r.Kind, r.Text)).ToList(), [], new Dictionary<string, string>());
        var remote = new MemoryFolderRemote();
        foreach (var (rel, text) in ReadFolder(Folder)) remote.Files[rel] = text;

        var report = await new CalendarFolderSync(_f.Db, snap).RunAsync(remote,
            new FolderSyncOptions("golden", CalendarFolderLayout.DefaultFolder, _f.TempFile("base.json"), _f.TempFile("backup"), "test"),
            CancellationToken.None);
        Assert.Equal("바뀐 것이 없습니다.", report.Summary());
        Assert.False(report.Pushed);
        Assert.Empty(remote.Messages);
    }
}
