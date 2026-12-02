using System.Diagnostics;
using System.Net;
using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

namespace DeskCal.Tests;

/// <summary>
/// D3: the GitHub API transport. The "phone" syncs through <see cref="GitHubApiFolder"/> against <see cref="FakeGitHub"/>, which is a
/// real bare git repository underneath, while the "PC" syncs the very same repository with the git program - so these tests are the
/// cross-transport check: no commit ping-pong, identical records on both sides.
/// </summary>
public sealed class GitHubApiFolderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "deskcal-gh-" + Guid.NewGuid().ToString("N"));
    private readonly DbFixture _pc = new(), _phone = new();
    private readonly string _bare;
    private readonly FakeGitHub _github;
    private readonly HttpClient _http;
    private GitHubApiFolder? _phoneRemote;

    public GitHubApiFolderTests()
    {
        Directory.CreateDirectory(_dir);
        _bare = Path.Combine(_dir, "remote.git");
        Git(_dir, "init", "--bare", "-q", "-b", "main", _bare);
        _github = new FakeGitHub(_bare);
        _http = new HttpClient(_github);
    }

    public void Dispose()
    {
        _http.Dispose(); _pc.Dispose(); _phone.Dispose();
        try
        {
            foreach (var f in new DirectoryInfo(_dir).EnumerateFiles("*", SearchOption.AllDirectories)) f.Attributes = FileAttributes.Normal;
            Directory.Delete(_dir, true);
        }
        catch (IOException) { }
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd(), e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {e}");
        return o;
    }

    private void SeedOtherFile()
    {
        var seed = Path.Combine(_dir, "seed");
        Git(_dir, "clone", "-q", _bare, seed);
        File.WriteAllText(Path.Combine(seed, "note.md"), "# 다른 메모\n");
        Git(seed, "add", ".");
        Git(seed, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "seed");
        Git(seed, "push", "-q", "origin", "main");
    }

    private static CalendarSnapshot Snap(DbFixture f) => new(f.Db, f.Clock, f.TempFile("holidays.json"));

    private Task<GitSyncReport> SyncPc(DbFixture? f = null)
    {
        f ??= _pc;
        var o = new GitSyncOptions(_bare, CalendarFolderLayout.DefaultFolder, f.TempFile("repo"), f.TempFile("base.json"), f.TempFile("backup"));
        return new GitCalendarSync(f.Db, Snap(f), new GitCli()).RunAsync(o, CancellationToken.None);
    }

    private GitHubApiFolder NewRemote(DbFixture f, string token = "good-token", HttpClient? http = null) =>
        new(http ?? _http, new GitHubFolderOptions(new GitHubRepo(FakeGitHub.Owner, FakeGitHub.Name), CalendarFolderLayout.DefaultFolder, token, f.TempFile("blobs")),
            (_, _) => Task.CompletedTask);

    /// <summary>The phone keeps one transport instance (as the app would), so its ETag and content cache carry over between rounds.</summary>
    private Task<GitSyncReport> SyncPhone(DbFixture? f = null, GitHubApiFolder? remote = null)
    {
        f ??= _phone;
        remote ??= f == _phone ? _phoneRemote ??= NewRemote(_phone) : NewRemote(f);
        return new CalendarFolderSync(f.Db, Snap(f)).RunAsync(remote,
            new FolderSyncOptions("github:me/cal", CalendarFolderLayout.DefaultFolder, f.TempFile("base.json"), f.TempFile("backup"), "Phone"), CancellationToken.None);
    }

    private static Dictionary<string, string> Hashes(DbFixture f) => Snap(f).Collect().Docs.ToDictionary(kv => kv.Key, kv => kv.Value.Hash);

    [Fact]
    public async Task A_computer_with_git_and_a_phone_with_the_api_share_one_calendar_without_ping_pong()
    {
        SeedOtherFile();
        CalendarSnapshotTests.Seed(_pc);
        Assert.True((await SyncPc()).Pushed);

        var first = await SyncPhone();
        Assert.True(first.Received > 5);
        Assert.Equal(Hashes(_pc), Hashes(_phone));

        // alternating rounds, each side editing in turn: every round with a change makes exactly one commit, the receiving side none.
        // Each round starts several git processes, so the default run is short; DESKCAL_CROSS_ROUNDS=20 runs the full D3 check.
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("DESKCAL_CROSS_ROUNDS"), out int n) && n > 0 ? n : 6;
        var rnd = new Random(7);
        for (int round = 0; round < rounds; round++)
        {
            bool phoneEdits = round % 2 == 0;
            var f = phoneEdits ? _phone : _pc;
            f.Clock.Advance(60_000);
            switch (rnd.Next(4))
            {
                case 0: f.Items.Add($"2026-12-{10 + round:00}", $"라운드 {round} 할 일"); break;
                case 1: f.Notes.Add($"메모 {round}", "내용 😀 \"따옴표\"\n줄바꿈"); break;
                case 2: f.Countdowns.Add($"디데이 {round}", "2027-01-01"); break;
                default:
                    var any = f.Items.GetRange("2026-01-01", "2027-12-31").FirstOrDefault();
                    if (any is not null) f.Items.UpdateContent(any.Id, $"라운드 {round}에서 고침"); else f.Items.Add("2026-12-31", "빈 날");
                    break;
            }
            int before = _github.CommitCount;
            var sent = phoneEdits ? await SyncPhone() : await SyncPc();
            Assert.True(sent.Pushed, $"round {round}: {sent.Summary()}");
            Assert.Equal(before + 1, _github.CommitCount);
            var got = phoneEdits ? await SyncPc() : await SyncPhone();
            Assert.False(got.Pushed, $"round {round}: the receiving side pushed back: {got.Summary()}");
            Assert.Equal(before + 1, _github.CommitCount);
            Assert.Equal(Hashes(_pc), Hashes(_phone));
        }
        Assert.Contains("note.md", _github.Files);                             // the rest of the repository is untouched
        Assert.False((await SyncPhone()).Pushed);
        Assert.False((await SyncPc()).Pushed);
    }

    [Fact]
    public async Task Nothing_new_costs_the_phone_a_single_request()
    {
        _pc.Items.Add("2026-12-01", "PC");
        await SyncPc();
        await SyncPhone();
        int before = _github.TotalCalls;
        var quiet = await SyncPhone();
        Assert.Equal("바뀐 것이 없습니다.", quiet.Summary());
        Assert.Equal(1, _github.TotalCalls - before);                         // the branch tip, answered 304 Not Modified
    }

    [Fact]
    public async Task Only_changed_files_are_downloaded_and_a_big_first_sync_comes_as_one_zip()
    {
        for (int i = 0; i < GitHubApiFolder.ZipThreshold + 10; i++) _pc.Items.Add("2026-12-01", $"할 일 {i}");
        await SyncPc();

        await SyncPhone();
        Assert.Equal(1, _github.Calls.GetValueOrDefault("GET zipball"));
        Assert.Equal(0, _github.Calls.GetValueOrDefault("GET git/blobs"));
        Assert.Equal(Hashes(_pc), Hashes(_phone));

        _pc.Clock.Advance(1000);
        _pc.Items.Add("2026-12-02", "하나 더");
        await SyncPc();
        await SyncPhone();
        Assert.Equal(1, _github.Calls.GetValueOrDefault("GET zipball"));
        Assert.Equal(1, _github.Calls.GetValueOrDefault("GET git/blobs"));      // just the new file (README/format already cached)
        Assert.Equal(Hashes(_pc), Hashes(_phone));
    }

    [Fact]
    public async Task The_phone_can_start_an_empty_repository_and_the_computer_joins_it()
    {
        _phone.Items.Add("2026-12-01", "폰에서 처음");
        var r = await SyncPhone();
        Assert.True(r.Pushed);
        Assert.Contains("my_calendar_sync/format.json", _github.Files);
        Assert.Contains("my_calendar_sync/items/", _github.Files);

        var pc = await SyncPc();
        Assert.Equal(1, pc.Received);
        Assert.False(pc.Pushed);
        Assert.Equal(Hashes(_pc), Hashes(_phone));
    }

    [Fact]
    public async Task Publishing_at_the_same_moment_as_the_computer_retries_and_both_get_in()
    {
        await SyncPc();
        await SyncPhone();
        for (int i = 0; i < 3; i++)
        {
            _pc.Items.Add("2026-12-20", $"PC{i}");
            _phone.Items.Add("2026-12-21", $"폰{i}");
            var both = await Task.WhenAll(Task.Run(() => SyncPc()), Task.Run(() => SyncPhone()));
            Assert.All(both, r => Assert.True(r.Pushed));
        }
        await SyncPc(); await SyncPhone(); await SyncPc();
        foreach (var f in new[] { _pc, _phone })
        {
            Assert.Equal(3, f.Items.GetByDay("2026-12-20").Count);
            Assert.Equal(3, f.Items.GetByDay("2026-12-21").Count);
        }
        Assert.Equal(Hashes(_pc), Hashes(_phone));
    }

    [Fact]
    public async Task The_phone_is_overtaken_by_the_computer_between_reading_and_publishing()
    {
        await SyncPc();
        await SyncPhone();
        _phone.Items.Add("2026-12-21", "폰");
        bool once = false;
        _github.Intercept = req =>
        {
            if (!once && req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/git/trees"))
            {
                once = true;
                _pc.Items.Add("2026-12-22", "PC가 끼어듦");
                Task.Run(() => SyncPc()).Wait();                               // the PC pushes with the git program, straight into the bare repository
            }
            return null;
        };
        var r = await SyncPhone();
        Assert.True(r.Pushed);
        Assert.Single(_phone.Items.GetByDay("2026-12-22"));
        await SyncPc();
        Assert.Single(_pc.Items.GetByDay("2026-12-21"));
    }

    [Fact]
    public async Task A_public_repository_is_refused()
    {
        using var http = new HttpClient(new FakeGitHub(_bare, isPrivate: false));
        var e = await Assert.ThrowsAsync<GitException>(() => SyncPhone(_phone, NewRemote(_phone, http: http)));
        Assert.Contains("공개", e.Message);
    }

    [Fact]
    public async Task A_bad_token_says_so_and_changes_nothing()
    {
        _phone.Items.Add("2026-12-01", "폰");
        var e = await Assert.ThrowsAsync<GitException>(() => SyncPhone(_phone, NewRemote(_phone, token: "expired")));
        Assert.Contains("토큰", e.Message);
        Assert.True(e.IsAuthError);
        Assert.False(e.IsTransientNetwork);
        Assert.Equal(0, _github.CommitCount);
    }

    [Fact]
    public async Task Server_errors_are_retried_and_a_dead_network_is_reported_as_transient()
    {
        int failures = 2;
        _github.Intercept = _ => failures-- > 0 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;
        _phone.Items.Add("2026-12-01", "폰");
        Assert.True((await SyncPhone()).Pushed);

        using var dead = new HttpClient(new ThrowingHandler());
        var e = await Assert.ThrowsAsync<GitException>(() => SyncPhone(_phone, NewRemote(_phone, http: dead)));
        Assert.True(e.IsTransientNetwork);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("No such host is known.");
    }

    [Theory]
    [InlineData("me/cal", true)]
    [InlineData("https://github.com/me/cal.git", true)]
    [InlineData("https://github.com/me/cal", true)]
    [InlineData("git@github.com:me/cal.git", true)]
    [InlineData("https://gitlab.com/me/cal", false)]
    [InlineData("me", false)]
    [InlineData("me/cal/extra", false)]
    [InlineData("me/..", false)]
    [InlineData("", false)]
    public void Repository_names_are_parsed(string text, bool ok)
    {
        Assert.Equal(ok, GitHubRepo.TryParse(text, out var repo));
        if (ok) Assert.Equal("me/cal", repo.ToString());
    }

    [Fact]
    public void Blob_ids_match_git()
    {
        var file = Path.Combine(_dir, "x.txt");
        File.WriteAllText(file, "안녕\n");
        Assert.Equal(Git(_dir, "hash-object", file).Trim(), GitHubApiFolder.BlobId(File.ReadAllBytes(file)));
    }
}
