// SyncProbe — plays a phone against a real GitHub repository through the GitHub API transport (DeskCal.Sync.GitHubApiFolder),
// with its own database, so the desktop app (git program) and this tool can be synced in turns. Use a TEST repository.
//
//   $env:DESKCAL_PROBE_TOKEN = "<fine-grained token: that repository only, Contents read/write>"
//   dotnet run --project tools/SyncProbe -- <owner/repo> sync                 one round
//   dotnet run --project tools/SyncProbe -- <owner/repo> add "할 일 내용"      add a to-do for today, then one round
//   dotnet run --project tools/SyncProbe -- <owner/repo> rounds 20            20 rounds, each adding one to-do; checks one commit per round
//   dotnet run --project tools/SyncProbe -- <owner/repo> list                 the to-dos this probe holds
//
// Options: --folder <name> (default my_calendar_sync), --data <dir> (default %TEMP%\SyncProbe\<owner>_<repo>).
// The token is read from the environment only, never from the command line, and is never printed.
using System.Diagnostics;
using DeskCal.Core;
using DeskCal.Data;
using DeskCal.Sync;

if (args.Length < 2 || !GitHubRepo.TryParse(args[0], out var repo))
{
    Console.Error.WriteLine("사용법: SyncProbe <owner/repo> sync | add <내용> | rounds <n> | list [--folder 이름] [--data 폴더]");
    return 2;
}
string token = Environment.GetEnvironmentVariable("DESKCAL_PROBE_TOKEN") ?? "";
if (token.Length == 0) { Console.Error.WriteLine("환경 변수 DESKCAL_PROBE_TOKEN 에 토큰을 넣으세요."); return 2; }

string folder = Option("--folder") ?? CalendarFolderLayout.DefaultFolder;
string data = Option("--data") ?? Path.Combine(Path.GetTempPath(), "SyncProbe", $"{repo.Owner}_{repo.Name}");
Directory.CreateDirectory(data);

var clock = new SystemClock();
var db = new DeskCalDb(Path.Combine(data, "probe.db"));
db.Migrate();
var snapshot = new CalendarSnapshot(db, clock, Path.Combine(data, "holidays.json"));
var items = new ItemRepository(db, clock);
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
var remote = new GitHubApiFolder(http, new GitHubFolderOptions(repo, folder, token, Path.Combine(data, "blobs")));
var options = new FolderSyncOptions($"https://github.com/{repo.Owner}/{repo.Name}.git".ToLowerInvariant(), folder,
    Path.Combine(data, "base.json"), Path.Combine(data, "backup"), "SyncProbe");
string today = DateTime.Now.ToString("yyyy-MM-dd");

try
{
    switch (args[1])
    {
        case "sync":
            await Round();
            break;
        case "add" when args.Length >= 3:
            items.Add(today, args[2]);
            await Round();
            break;
        case "rounds" when args.Length >= 3 && int.TryParse(args[2], out int n):
            int pushed = 0;
            for (int i = 1; i <= n; i++)
            {
                items.Add(today, $"SyncProbe 라운드 {i} ({DateTime.Now:HH:mm:ss})");
                if ((await Round()).Pushed) pushed++;
                var quiet = await Round();
                if (quiet.Pushed) { Console.Error.WriteLine($"라운드 {i}: 바뀐 것이 없는데 또 올렸습니다 (핑퐁)."); return 1; }
            }
            Console.WriteLine(pushed == n ? $"통과: {n}라운드, 라운드마다 커밋 1개, 빈 커밋·핑퐁 없음." : $"확인 필요: {n}라운드 중 {pushed}번 올림.");
            break;
        case "list":
            foreach (var i in items.GetRange("1900-01-01", "2999-12-31")) Console.WriteLine($"{i.Day}  {(i.Done ? "✓" : "·")} {i.Content}");
            break;
        default:
            Console.Error.WriteLine("알 수 없는 명령입니다.");
            return 2;
    }
    return 0;
}
catch (GitException ex)
{
    Console.Error.WriteLine("실패: " + ex.Message + (ex.IsAuthError ? " [인증]" : ex.IsTransientNetwork ? " [일시적]" : ""));
    return 1;
}

async Task<GitSyncReport> Round()
{
    int before = remote.Requests;
    var sw = Stopwatch.StartNew();
    var report = await new CalendarFolderSync(db, snapshot).RunAsync(remote, options, CancellationToken.None);
    Console.WriteLine($"{report.Summary()}{(report.Pushed ? " · 올림" : "")} · 요청 {remote.Requests - before}회 · {sw.ElapsedMilliseconds} ms");
    foreach (var w in report.Warnings) Console.WriteLine("  경고: " + w);
    return report;
}

string? Option(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
