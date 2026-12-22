using System.Text;
using System.Text.RegularExpressions;
using DeskCal.Data;

namespace DeskCal.Sync;

/// <summary>
/// Where the calendar is shared: a git repository (<see cref="RepoUrl"/>; its default branch is always used) and the
/// folder inside it that belongs to the calendar. <see cref="WorkDir"/> is this program's own checkout of that folder,
/// <see cref="BaseFile"/> remembers what both sides agreed on at the last sync, <see cref="BackupDir"/> receives a database copy
/// before a sync changes anything here.
/// </summary>
public sealed record GitSyncOptions(string RepoUrl, string Folder, string WorkDir, string BaseFile, string BackupDir)
{
    public const string DefaultFolder = CalendarFolderLayout.DefaultFolder;
    /// <inheritdoc cref="FolderSyncOptions.AskBeforeRisk"/>
    public bool AskBeforeRisk { get; init; }
    /// <inheritdoc cref="FolderSyncOptions.Confirmed"/>
    public bool Confirmed { get; init; }
    /// <inheritdoc cref="FolderSyncOptions.Scope"/>
    public FolderSyncScope Scope { get; init; }

    private string NotesBaseFile => Path.ChangeExtension(BaseFile, null) + "-notes.json";

    /// <summary>
    /// The rounds of one sync, to run in this order and stop at the first failure: just this one, or - with a
    /// <paramref name="notesFolder"/> - the calendar without its notes and then the notes with a checkout and agreed state of their own.
    /// </summary>
    public IReadOnlyList<GitSyncOptions> Rounds(string notesFolder)
    {
        if (notesFolder.Length == 0)
        {
            // Notes are back in the calendar folder: should they move out again later, that is a first sync, not a continuation.
            if (File.Exists(NotesBaseFile)) File.Delete(NotesBaseFile);
            return [this];
        }
        if (!CalendarFolderLayout.IsSeparateNotesFolder(notesFolder, Folder))
            throw new GitException("메모 폴더는 일정 폴더와 다른 이름이어야 하고, / \\ : * ? \" < > | 를 쓸 수 없으며 . 으로 시작할 수 없습니다.");
        return [this with { Scope = FolderSyncScope.WithoutNotes },
                this with { Scope = FolderSyncScope.NotesOnly, Folder = notesFolder, WorkDir = WorkDir + "-notes", BaseFile = NotesBaseFile }];
    }
}

/// <summary>
/// Keeps the calendar in a folder of a git repository through the git program installed on this computer. One sync: fetch, put the
/// checkout exactly on the remote branch, and let <see cref="CalendarFolderSync"/> merge the folder with this computer's calendar;
/// what changed here is written into the checkout, committed and pushed. When somebody else pushed in between, the whole round is
/// repeated on top of their commit. Only the calendar folder is checked out and committed; the rest of the repository is never touched.
/// </summary>
public sealed class GitCalendarSync(DeskCalDb db, CalendarSnapshot snapshot, GitCli git, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private static readonly TimeSpan[] NetworkRetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>An https/http/ssh/git address or an scp-style one (git@host:owner/repo.git); never something git could read as an option.</summary>
    public static bool IsValidUrl(string url) =>
        url.Length is > 0 and <= 500 && !url.StartsWith('-') &&
        (!url.Any(char.IsWhiteSpace) && (Regex.IsMatch(url, @"^(https?|ssh|git)://[^/]+/.+$") || Regex.IsMatch(url, @"^[\w.-]+@[\w.-]+:.+$"))
         || Regex.IsMatch(url, @"^([A-Za-z]:[\\/]|\\\\[^\\]|/|file://).+", RegexOptions.IgnoreCase));      // a repository on this computer or a shared folder (a path may contain spaces)

    public static bool IsValidFolder(string folder) => CalendarFolderLayout.IsValidFolder(folder);

    public static bool IsTransientNetworkError(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return ContainsAny(text,
            "Could not resolve host", "unable to look up", "Temporary failure in name resolution", "getaddrinfo",
            "Could not connect to server", "Failed to connect", "Connection timed out", "Operation timed out",
            "Connection was reset", "Connection reset by peer", "Recv failure", "Send failure",
            "SSL_ERROR_SYSCALL", "OpenSSL SSL_read", "OpenSSL SSL_connect", "schannel:",
            "HTTP/2 stream", "framing layer", "early EOF", "RPC failed",
            "curl 6", "curl 7", "curl 28", "curl 35", "curl 52", "curl 56", "curl 92",
            "returned error: 500", "returned error: 502", "returned error: 503", "returned error: 504", "returned error: 429",
            "network is unreachable", "no route to host", "The remote end hung up unexpectedly");
    }

    private static bool IsHttp2Error(string text) =>
        ContainsAny(text, "HTTP/2", "curl 92", "framing layer");

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var n in needles)
            if (text.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public async Task<GitSyncReport> RunAsync(GitSyncOptions o, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(o.RepoUrl)) throw new GitException("저장소 주소를 입력하세요.");
        if (!IsValidUrl(o.RepoUrl)) throw new GitException("저장소 주소 형식이 올바르지 않습니다. https://… 또는 git@…:… 형태로 입력하세요.");
        if (!IsValidFolder(o.Folder)) throw new GitException("폴더 이름에는 / \\ : * ? \" < > | 를 쓸 수 없고 . 으로 시작할 수 없습니다.");

        CleanStaleLocks(o.WorkDir);
        await EnsureCloneAsync(o, ct).ConfigureAwait(false);
        var options = new FolderSyncOptions(o.RepoUrl, o.Folder, o.BaseFile, o.BackupDir, Environment.MachineName)
            { AskBeforeRisk = o.AskBeforeRisk, Confirmed = o.Confirmed, Scope = o.Scope };
        return await new CalendarFolderSync(db, snapshot).RunAsync(new WorkTree(this, o), options, ct).ConfigureAwait(false);
    }

    /// <summary>The calendar folder as files in this computer's checkout; publishing is commit + push.</summary>
    private sealed class WorkTree(GitCalendarSync owner, GitSyncOptions o) : ICalendarFolderRemote
    {
        private string Root => Path.Combine(o.WorkDir, o.Folder);

        public async Task<RemoteFolder> FetchAsync(CancellationToken ct)
        {
            string branch = await owner.PrepareAsync(o, ct).ConfigureAwait(false);
            return new RemoteFolder(branch, ReadFolder(Root));
        }

        public async Task<PushOutcome> PushAsync(RemoteFolder from, FolderChanges changes, string message, CancellationToken ct)
        {
            foreach (var (rel, text) in changes.Writes) CalendarSnapshot.WriteFileAtomic(Full(rel), text);
            foreach (var rel in changes.Deletes) if (File.Exists(Full(rel))) File.Delete(Full(rel));
            if (!owner.CommitIfChanged(o, message)) return PushOutcome.NothingToPush;

            var r = await owner.RunNetworkAsync(o.WorkDir, ["push", "--porcelain", "origin", "HEAD:refs/heads/" + from.Branch], ct).ConfigureAwait(false);
            if (r.Ok) return PushOutcome.Pushed;
            bool overtaken = r.Both.Contains("rejected", StringComparison.OrdinalIgnoreCase) || r.Both.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
                             || r.Both.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase);
            if (overtaken) return PushOutcome.Overtaken;
            throw new GitException("저장소에 올리지 못했습니다: " + Short(r.Err) + Hint(r.Both), r.Both, isTransientNetwork: IsTransientNetworkError(r.Both));
        }

        private string Full(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>The calendar folder's files: every kind folder's direct *.json children, then the folder's own top-level files.</summary>
    internal static List<FolderFile> ReadFolder(string root)
    {
        var files = new List<FolderFile>();
        void Read(string file)
        {
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            try { files.Add(new FolderFile(rel, File.ReadAllText(file, Encoding.UTF8))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { files.Add(new FolderFile(rel, null, ex.Message)); }
        }
        foreach (var kind in CalendarSnapshot.Folders)
        {
            var dir = Path.Combine(root, kind);
            if (Directory.Exists(dir)) foreach (var f in Directory.EnumerateFiles(dir, "*.json")) Read(f);
        }
        foreach (var name in new[] { CalendarFolderLayout.TimetableFile, CalendarFolderLayout.HolidaysFile, CalendarFolderLayout.FormatFile, CalendarFolderLayout.ReadmeFile })
            if (File.Exists(Path.Combine(root, name))) Read(Path.Combine(root, name));
        return files;
    }

    // ---- the checkout ----------------------------------------------------------------------------

    private async Task EnsureCloneAsync(GitSyncOptions o, CancellationToken ct)
    {
        if (Directory.Exists(Path.Combine(o.WorkDir, ".git")))
        {
            var url = await git.RunAsync(o.WorkDir, ["remote", "get-url", "origin"], ct).ConfigureAwait(false);
            if (url.Ok && url.Out.Trim() == o.RepoUrl) return;
            if (url.Ok) { await git.OkAsync(o.WorkDir, "저장소 주소를 바꾸지 못했습니다", ct, "remote", "set-url", "origin", o.RepoUrl).ConfigureAwait(false); return; }
        }
        string parent = Path.GetDirectoryName(Path.GetFullPath(o.WorkDir))!;
        Directory.CreateDirectory(parent);
        var r = await RunNetworkAsync(parent, ["clone", "--filter=blob:none", "--no-checkout", "--origin", "origin", "--", o.RepoUrl, o.WorkDir], ct,
            timeout: TimeSpan.FromMinutes(10),
            beforeAttempt: () => { if (Directory.Exists(o.WorkDir)) DeleteTree(o.WorkDir); }).ConfigureAwait(false);
        if (!r.Ok)
        {
            if (Directory.Exists(o.WorkDir)) DeleteTree(o.WorkDir);
            throw new GitException("저장소를 받아오지 못했습니다: " + Short(r.Err) + Hint(r.Both), r.Both, isTransientNetwork: IsTransientNetworkError(r.Both));
        }
    }

    /// <summary>Fetch and put the checkout exactly on the remote branch (discarding anything a failed earlier round left behind). Returns the branch.</summary>
    private async Task<string> PrepareAsync(GitSyncOptions o, CancellationToken ct)
    {
        var fetch = await RunNetworkAsync(o.WorkDir, ["fetch", "--prune", "origin"], ct).ConfigureAwait(false);
        if (!fetch.Ok) throw new GitException("저장소에서 받아오지 못했습니다: " + Short(fetch.Err) + Hint(fetch.Both), fetch.Both, isTransientNetwork: IsTransientNetworkError(fetch.Both));

        var head = await git.RunAsync(o.WorkDir, ["symbolic-ref", "--short", "refs/remotes/origin/HEAD"], ct).ConfigureAwait(false);
        string branch = head.Ok && head.Out.Trim().StartsWith("origin/", StringComparison.Ordinal) ? head.Out.Trim()["origin/".Length..] : "main";

        await git.OkAsync(o.WorkDir, "체크아웃 범위를 정하지 못했습니다", ct, "sparse-checkout", "set", "--no-cone", "/" + o.Folder + "/").ConfigureAwait(false);
        bool remoteHas = (await git.RunAsync(o.WorkDir, ["rev-parse", "--verify", "--quiet", "refs/remotes/origin/" + branch], ct).ConfigureAwait(false)).Ok;
        bool anyHead = (await git.RunAsync(o.WorkDir, ["rev-parse", "--verify", "--quiet", "refs/remotes/origin/HEAD"], ct).ConfigureAwait(false)).Ok;
        if (remoteHas)
        {
            // partial clone (--filter=blob:none) downloads missing blobs during checkout, so retry transient network failures here too
            var co = await RunNetworkAsync(o.WorkDir, ["checkout", "--force", "-B", branch, "refs/remotes/origin/" + branch], ct).ConfigureAwait(false);
            if (!co.Ok) throw new GitException("저장소 내용을 꺼내지 못했습니다: " + Short(co.Err) + Hint(co.Both), co.Both, isTransientNetwork: IsTransientNetworkError(co.Both));
        }
        else if (anyHead)       // a new branch: start it from the repository's default branch
        {
            var co = await RunNetworkAsync(o.WorkDir, ["checkout", "--force", "-B", branch, "refs/remotes/origin/HEAD"], ct).ConfigureAwait(false);
            if (!co.Ok) throw new GitException("새 브랜치를 만들지 못했습니다: " + Short(co.Err) + Hint(co.Both), co.Both, isTransientNetwork: IsTransientNetworkError(co.Both));
        }
        else                    // an empty repository: the first commit starts the branch
            await git.OkAsync(o.WorkDir, "빈 저장소를 준비하지 못했습니다", ct, "symbolic-ref", "HEAD", "refs/heads/" + branch).ConfigureAwait(false);
        await git.RunAsync(o.WorkDir, ["clean", "-fdx", "-q", "--", o.Folder], ct).ConfigureAwait(false);
        return branch;
    }

    private async Task<GitResult> RunNetworkAsync(string workDir, IReadOnlyList<string> args, CancellationToken ct,
        TimeSpan? timeout = null, Action? beforeAttempt = null)
    {
        bool forceHttp11 = false;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            beforeAttempt?.Invoke();
            IEnumerable<string> runArgs = forceHttp11 ? ["-c", "http.version=HTTP/1.1", .. args] : args;
            var r = await git.RunAsync(workDir, runArgs, ct, timeout).ConfigureAwait(false);
            if (r.Ok || attempt >= NetworkRetryDelays.Length || !IsTransientNetworkError(r.Both))
                return r;
            if (IsHttp2Error(r.Both)) forceHttp11 = true;
            await _delay(NetworkRetryDelays[attempt], ct).ConfigureAwait(false);
        }
    }

    /// <summary>Removes leftover git lock files inside our private sync clone (e.g. left behind after a crash, sleep, or timeout kill).</summary>
    internal static void CleanStaleLocks(string workDir)
    {
        string gitDir = Path.Combine(workDir, ".git");
        if (!Directory.Exists(gitDir)) return;
        foreach (var name in new[] { "index.lock", "HEAD.lock", "FETCH_HEAD.lock", "packed-refs.lock", "shallow.lock", "config.lock" })
            TryDeleteFile(Path.Combine(gitDir, name));
        string refsDir = Path.Combine(gitDir, "refs");
        if (Directory.Exists(refsDir))
        {
            try
            {
                foreach (var lockFile in Directory.EnumerateFiles(refsDir, "*.lock", SearchOption.AllDirectories))
                    TryDeleteFile(lockFile);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); } }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---- committing -----------------------------------------------------------------------------------

    private bool CommitIfChanged(GitSyncOptions o, string message)
    {
        // synchronous on purpose: these are quick local commands, and the caller already runs off the UI thread
        Run(o, "변경 내용을 담지 못했습니다", "add", "--all", "--", o.Folder);
        var diff = git.RunAsync(o.WorkDir, ["diff", "--cached", "--quiet", "--", o.Folder], CancellationToken.None).GetAwaiter().GetResult();
        if (diff.Ok) return false;

        var args = new List<string>();
        var name = git.RunAsync(o.WorkDir, ["config", "user.name"], CancellationToken.None).GetAwaiter().GetResult();
        if (!name.Ok || name.Out.Trim().Length == 0) args.AddRange(["-c", "user.name=M-DeskCal"]);
        var email = git.RunAsync(o.WorkDir, ["config", "user.email"], CancellationToken.None).GetAwaiter().GetResult();
        if (!email.Ok || email.Out.Trim().Length == 0) args.AddRange(["-c", "user.email=m-deskcal@localhost"]);
        args.AddRange(["commit", "--quiet", "-m", message, "--", o.Folder]);
        Run(o, "커밋하지 못했습니다", [.. args]);
        return true;
    }

    private void Run(GitSyncOptions o, string what, params string[] args) =>
        git.OkAsync(o.WorkDir, what, CancellationToken.None, args).GetAwaiter().GetResult();

    // ---- small helpers ------------------------------------------------------------------------------

    private static string Short(string err)
    {
        var line = err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal) || l.StartsWith("error:", StringComparison.Ordinal) || l.StartsWith("remote:", StringComparison.Ordinal))
            ?? err.Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    private static string Hint(string err) =>
        err.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) || err.Contains("could not read Username", StringComparison.OrdinalIgnoreCase)
            ? "\n이 컴퓨터의 git 에 로그인되어 있지 않습니다. 명령 창에서 'git clone <주소>' 를 한 번 실행해 로그인하세요."
        : err.Contains("not found", StringComparison.OrdinalIgnoreCase) || err.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            ? "\n주소가 맞는지, 이 계정이 저장소에 접근할 수 있는지 확인하세요."
        : IsTransientNetworkError(err)
            ? "\n네트워크 또는 DNS 응답이 일시적으로 불안정합니다. 인터넷 연결이 복구되면 자동으로 다시 시도합니다."
        : "";

    private static void DeleteTree(string dir)
    {
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)) f.Attributes = FileAttributes.Normal;   // git marks its objects read-only
        Directory.Delete(dir, recursive: true);
    }
}
