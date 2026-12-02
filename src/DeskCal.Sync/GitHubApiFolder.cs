using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskCal.Sync;

/// <summary>A GitHub repository named by owner and name ("owner/repo", or its https/ssh address).</summary>
public sealed record GitHubRepo(string Owner, string Name)
{
    private static readonly Regex Part = new(@"^[A-Za-z0-9_.-]{1,100}$", RegexOptions.Compiled);

    /// <summary>"owner/repo", "https://github.com/owner/repo(.git)" or "git@github.com:owner/repo.git".</summary>
    public static bool TryParse(string? text, out GitHubRepo repo)
    {
        repo = new GitHubRepo("", "");
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        var m = Regex.Match(s, @"^(?:https?://github\.com/|git@github\.com:|ssh://git@github\.com/)?([^/\s]+)/([^/\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase);
        if (!m.Success || !Part.IsMatch(m.Groups[1].Value) || !Part.IsMatch(m.Groups[2].Value) || m.Groups[2].Value is "." or "..") return false;
        repo = new GitHubRepo(m.Groups[1].Value, m.Groups[2].Value);
        return true;
    }

    public override string ToString() => Owner + "/" + Name;
}

/// <param name="Repo">The shared repository (must be private).</param>
/// <param name="Folder">The calendar folder inside it.</param>
/// <param name="Token">A token that may read and write the repository's contents (a fine-grained token limited to this repository).</param>
/// <param name="CacheDir">This device's own folder for file contents already received (by git blob id), so only changed files are downloaded.</param>
/// <param name="ApiBase">The REST API address (GitHub Enterprise or tests use another one).</param>
/// <param name="Branch">The branch to share; null = the repository's default branch (what the desktop app always uses).</param>
public sealed record GitHubFolderOptions(GitHubRepo Repo, string Folder, string Token, string CacheDir, string ApiBase = "https://api.github.com", string? Branch = null);

/// <summary>
/// The calendar folder of a GitHub repository, reached through the REST API instead of the git program (for the phone, or a computer
/// without git). Reading: the branch tip (asked with its ETag, so "nothing new" costs one request that does not count against the
/// rate limit), the folder's tree, and only the files whose content is not in the local cache yet - many at once arrive as one zip.
/// Publishing: one new tree on top of the tip (deleting with sha null), one commit, and a fast-forward-only move of the branch; when
/// another device moved it in between GitHub refuses (422) and the round starts over (<see cref="PushOutcome.Overtaken"/>).
/// A public repository is refused: the calendar would be readable by anybody.
/// </summary>
public sealed class GitHubApiFolder : ICalendarFolderRemote
{
    /// <summary>Above this many files to download, the whole tip may be fetched as one zip archive instead of one request per file...</summary>
    internal const int ZipThreshold = 40;
    /// <summary>...but only when the repository is small (its size in KB as GitHub reports it): a zip holds the WHOLE repository, not just the calendar folder.</summary>
    internal const long ZipMaxRepoKb = 20 * 1024;
    /// <summary>Files fetched at the same time.</summary>
    internal const int Concurrency = 8;
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private readonly HttpClient _http;
    private readonly GitHubFolderOptions _o;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private string? _branch;
    private string? _refEtag;
    private Tip? _lastTip;

    /// <summary>What was read at the tip of the branch: its commit and root tree (null for an empty repository).</summary>
    public sealed record Tip(string Branch, IReadOnlyList<FolderFile> Files, string? Commit, string? RootTree) : RemoteFolder(Branch, Files);

    public GitHubApiFolder(HttpClient http, GitHubFolderOptions options, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (!CalendarFolderLayout.IsValidFolder(options.Folder)) throw new GitException("폴더 이름에는 / \\ : * ? \" < > | 를 쓸 수 없고 . 으로 시작할 수 없습니다.");
        if (string.IsNullOrWhiteSpace(options.Token)) throw new GitException("GitHub 토큰을 입력하세요.");
        _http = http; _o = options; _delay = delay ?? Task.Delay;
    }

    /// <summary>How many HTTP requests this instance sent (for tests and the probe tool).</summary>
    public int Requests => _requests;
    private int _requests;
    private long? _repoSizeKb;

    /// <summary>Told what is going on during a long read ("파일 받는 중 12/130"). Called from any thread.</summary>
    public IProgress<string>? Progress { get; set; }

    /// <summary>Forces the next <see cref="FetchAsync"/> to ask GitHub for the branch tip without an ETag (the on-disk blob cache stays intact).</summary>
    public void ClearRefCache()
    {
        _refEtag = null;
        _lastTip = null;
    }

    // ---- reading ----------------------------------------------------------------------------------

    public async Task<RemoteFolder> FetchAsync(CancellationToken ct)
    {
        try { return await FetchCoreAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUnexpected(ex)) { throw Unexpected("읽는 중", ex); }
    }

    /// <summary>Anything that is not a deliberate failure (<see cref="GitException"/>) or a cancellation: a null where GitHub answered something unforeseen, bad JSON, bad base64.</summary>
    private static bool IsUnexpected(Exception ex) => ex is not (GitException or OperationCanceledException);

    /// <summary>Wraps a surprise in a <see cref="GitException"/> that says which request it came after, so the phone can show the cause.</summary>
    private GitException Unexpected(string doing, Exception ex) =>
        new($"GitHub 응답을 처리하지 못했습니다 ({doing}). 마지막 요청: {_lastRequest}", $"{ex.GetType().Name}: {ex.Message}\n\n마지막 요청: {_lastRequest}\n\n{ex}");

    private string _lastRequest = "(아직 없음)";

    /// <summary>The JSON object a response must carry; anything else is an error naming the request instead of a null deeper in.</summary>
    private JsonObject Obj(Response r, string what)
    {
        if (r.Json is JsonObject o) return o;
        string body = r.Json?.ToJsonString() ?? "(비어 있음)";
        throw new GitException($"GitHub 응답 형식이 예상과 다릅니다 ({what}).", $"{_lastRequest}\n\n본문: {body[..Math.Min(300, body.Length)]}");
    }

    private async Task<RemoteFolder> FetchCoreAsync(CancellationToken ct)
    {
        if (_branch is null)
        {
            string defaultBranch = await DefaultBranchAsync(ct).ConfigureAwait(false);     // also refuses a public repository
            _branch = string.IsNullOrWhiteSpace(_o.Branch) ? defaultBranch : _o.Branch.Trim();
        }

        var refResp = await SendAsync(HttpMethod.Get, $"git/ref/heads/{_branch}", null, ct, etag: _refEtag, noCache: true, allow: [HttpStatusCode.NotFound, HttpStatusCode.Conflict]).ConfigureAwait(false);
        if (refResp.Status == HttpStatusCode.NotModified && _lastTip is not null) return _lastTip;
        if (refResp.Status is HttpStatusCode.NotFound or HttpStatusCode.Conflict)        // an empty repository (409) or no such branch yet
        {
            _refEtag = null;
            return _lastTip = new Tip(_branch, [], null, null);
        }
        string commit = Str(Obj(refResp, "브랜치")["object"]?["sha"]);
        string? nextEtag = refResp.ETag;

        var commitJson = Obj(await SendAsync(HttpMethod.Get, $"git/commits/{commit}", null, ct).ConfigureAwait(false), "커밋");
        string rootTree = Str(commitJson["tree"]?["sha"]);
        var root = Obj(await SendAsync(HttpMethod.Get, $"git/trees/{rootTree}", null, ct).ConfigureAwait(false), "최상위 폴더 목록");
        string? folderTree = (root["tree"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .FirstOrDefault(e => e["path"]?.GetValue<string>() == _o.Folder && e["type"]?.GetValue<string>() == "tree")?["sha"]?.GetValue<string>();
        if (folderTree is null)
        {
            _refEtag = nextEtag;
            return _lastTip = new Tip(_branch, [], commit, rootTree);
        }

        var tree = Obj(await SendAsync(HttpMethod.Get, $"git/trees/{folderTree}?recursive=1", null, ct).ConfigureAwait(false), "폴더 목록");
        if (tree["truncated"]?.GetValue<bool>() == true) throw new GitException("캘린더 폴더의 파일이 너무 많아 GitHub가 목록을 잘라 보냈습니다.");
        var blobs = (tree["tree"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(e => e["type"]?.GetValue<string>() == "blob")
            .Select(e => (Path: Str(e["path"]), Sha: Str(e["sha"])))
            .ToList();

        var texts = new Dictionary<string, string?>(StringComparer.Ordinal);      // blob sha → text (null: not UTF-8 text)
        var missing = new List<string>();
        foreach (var (_, sha) in blobs.DistinctBy(b => b.Sha))
            if (ReadCache(sha) is { } cached) texts[sha] = cached; else missing.Add(sha);

        if (missing.Count > ZipThreshold && _repoSizeKb is { } kb && kb <= ZipMaxRepoKb)
        {
            Progress?.Report($"저장소를 한 번에 받는 중… ({kb / 1024.0:0.#} MB)");
            await DownloadZipAsync(commit, texts, ct).ConfigureAwait(false);
        }
        var todo = missing.Where(s => !texts.ContainsKey(s)).ToList();
        int done = 0;
        var received = new System.Collections.Concurrent.ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct }, async (sha, token) =>
        {
            var blob = Obj(await SendAsync(HttpMethod.Get, $"git/blobs/{sha}", null, token).ConfigureAwait(false), "파일");
            byte[] bytes = Convert.FromBase64String(Str(blob["content"]).Replace("\n", ""));
            received[sha] = WriteCache(sha, bytes);
            Progress?.Report($"파일 받는 중 {Interlocked.Increment(ref done)}/{todo.Count}");
        }).ConfigureAwait(false);
        foreach (var (sha, text) in received) texts[sha] = text;

        var files = blobs.Select(b => texts.TryGetValue(b.Sha, out var t) && t is not null
            ? new FolderFile(b.Path, t)
            : new FolderFile(b.Path, null, "UTF-8 텍스트가 아닙니다.")).ToList();
        _refEtag = nextEtag;
        return _lastTip = new Tip(_branch, files, commit, rootTree);
    }

    private async Task<string> DefaultBranchAsync(CancellationToken ct)
    {
        var repo = Obj(await SendAsync(HttpMethod.Get, "", null, ct).ConfigureAwait(false), "저장소 정보");
        _repoSizeKb = repo["size"] is JsonValue sv && sv.TryGetValue<long>(out long size) ? size : null;       // unknown: do not risk the whole-repository zip
        if (repo["private"]?.GetValue<bool>() != true)
            throw new GitException($"저장소 {_o.Repo}가 공개되어 있습니다. 일정 내용이 누구에게나 보이므로 비공개 저장소만 쓸 수 있습니다.");
        return repo["default_branch"]?.GetValue<string>() is { Length: > 0 } b ? b : "main";
    }

    /// <summary>
    /// All files of the tip as one zip archive; each file's git blob id is computed here, so the cache fills as if fetched one by one.
    /// A file whose bytes in the archive differ from the stored blob (export attributes such as eol conversion) simply stays missing and
    /// is then fetched on its own.
    /// </summary>
    private async Task DownloadZipAsync(string commit, Dictionary<string, string?> texts, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, $"zipball/{commit}", null);
        using var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
        await EnsureOkAsync(resp, ct).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            // "<owner>-<repo>-<short sha>/<path in repository>"; only the calendar folder matters
            int slash = entry.FullName.IndexOf('/');
            if (slash < 0 || entry.FullName.EndsWith('/')) continue;
            string path = entry.FullName[(slash + 1)..];
            if (!path.StartsWith(_o.Folder + "/", StringComparison.Ordinal)) continue;
            using var es = entry.Open();
            using var buf = new MemoryStream();
            await es.CopyToAsync(buf, ct).ConfigureAwait(false);
            byte[] bytes = buf.ToArray();
            string sha = BlobId(bytes);
            texts[sha] = WriteCache(sha, bytes);
        }
    }

    // ---- publishing -------------------------------------------------------------------------------

    public async Task<PushOutcome> PushAsync(RemoteFolder from, FolderChanges changes, string message, CancellationToken ct)
    {
        try { return await PushCoreAsync(from, changes, message, ct).ConfigureAwait(false); }
        catch (Exception ex) when (IsUnexpected(ex)) { throw Unexpected("올리는 중", ex); }
    }

    private async Task<PushOutcome> PushCoreAsync(RemoteFolder from, FolderChanges changes, string message, CancellationToken ct)
    {
        var tip = (Tip)from;
        if (tip.Commit is null) return await FirstCommitAsync(tip, changes, message, ct).ConfigureAwait(false);

        var entries = new JsonArray();
        foreach (var (rel, text) in changes.Writes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            entries.Add(new JsonObject { ["path"] = _o.Folder + "/" + rel, ["mode"] = "100644", ["type"] = "blob", ["content"] = text });
        var existing = tip.Files.Select(f => f.RelPath).ToHashSet(StringComparer.Ordinal);
        foreach (var rel in changes.Deletes.Where(existing.Contains).OrderBy(r => r, StringComparer.Ordinal))   // deleting a missing file is an error at GitHub
            entries.Add(new JsonObject { ["path"] = _o.Folder + "/" + rel, ["mode"] = "100644", ["type"] = "blob", ["sha"] = null });
        if (entries.Count == 0) return PushOutcome.NothingToPush;

        var tree = Obj(await SendAsync(HttpMethod.Post, "git/trees", new JsonObject { ["base_tree"] = tip.RootTree, ["tree"] = entries }, ct).ConfigureAwait(false), "새 폴더 목록");
        string newTree = Str(tree["sha"]);
        if (newTree == tip.RootTree) return PushOutcome.NothingToPush;

        var commit = Obj(await SendAsync(HttpMethod.Post, "git/commits",
            new JsonObject { ["message"] = message, ["tree"] = newTree, ["parents"] = new JsonArray(tip.Commit) }, ct).ConfigureAwait(false), "새 커밋");
        string newCommit = Str(commit["sha"]);

        var moved = await SendAsync(new HttpMethod("PATCH"), $"git/refs/heads/{tip.Branch}",
            new JsonObject { ["sha"] = newCommit, ["force"] = false }, ct, allow: [HttpStatusCode.UnprocessableEntity, HttpStatusCode.Conflict]).ConfigureAwait(false);
        if (moved.Status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            _refEtag = null;
            return PushOutcome.Overtaken;   // not a fast-forward: somebody else was first
        }
        _refEtag = null;
        foreach (var (_, text) in changes.Writes) WriteCache(BlobId(Encoding.UTF8.GetBytes(text)), Encoding.UTF8.GetBytes(text));
        return PushOutcome.Pushed;
    }

    /// <summary>
    /// GitHub's git database cannot build on an empty repository, so the very first file goes in through the contents API (which makes
    /// the first commit); the round then starts over on top of it.
    /// </summary>
    private async Task<PushOutcome> FirstCommitAsync(Tip tip, FolderChanges changes, string message, CancellationToken ct)
    {
        string rel = changes.Writes.ContainsKey(CalendarFolderLayout.FormatFile) ? CalendarFolderLayout.FormatFile : changes.Writes.Keys.Order(StringComparer.Ordinal).First();
        var body = new JsonObject
        {
            ["message"] = message, ["branch"] = tip.Branch,
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(changes.Writes[rel])),
        };
        var r = await SendAsync(HttpMethod.Put, $"contents/{Uri.EscapeDataString(_o.Folder)}/{string.Join("/", rel.Split('/').Select(Uri.EscapeDataString))}", body, ct,
            allow: [HttpStatusCode.UnprocessableEntity, HttpStatusCode.Conflict]).ConfigureAwait(false);
        _refEtag = null;
        return PushOutcome.Overtaken;           // either we made the first commit or somebody else did: read again and merge on top
    }

    // ---- HTTP ---------------------------------------------------------------------------------------

    private sealed record Response(HttpStatusCode Status, JsonNode? Json, string? ETag);

    private HttpRequestMessage Request(HttpMethod method, string path, JsonNode? body)
    {
        string url = $"{_o.ApiBase.TrimEnd('/')}/repos/{_o.Repo.Owner}/{_o.Repo.Name}" + (path.Length > 0 ? "/" + path : "");
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _o.Token);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.UserAgent.ParseAdd("M-DeskCal-sync");
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Interlocked.Increment(ref _requests);
        string what = $"{req.Method} {req.RequestUri}";          // never the token: it travels in a header
        _lastRequest = what + " → (응답 기다리는 중)";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            _lastRequest = $"{what} → {(int)resp.StatusCode} ({sw.ElapsedMilliseconds} ms)";
            return resp;
        }
        catch (HttpRequestException ex)
        {
            _lastRequest = $"{what} → 연결 실패 ({sw.ElapsedMilliseconds} ms)";
            throw new GitException("GitHub에 연결하지 못했습니다: " + ex.Message, $"{_lastRequest}\n{ex}", isTransientNetwork: true);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _lastRequest = $"{what} → 시간 초과 ({sw.ElapsedMilliseconds} ms)";
            throw new GitException($"GitHub 응답이 너무 늦습니다 ({req.Method} {req.RequestUri!.AbsolutePath}, {sw.ElapsedMilliseconds / 1000}초).",
                $"{_lastRequest}\nHttpClient.Timeout={_http.Timeout}\n{ex.Message}", isTransientNetwork: true);
        }
    }

    /// <summary>Sends a request, retrying server errors and rate limits a few times; returns the JSON body. Statuses in <paramref name="allow"/> are returned, not thrown.</summary>
    private async Task<Response> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct,
        string? etag = null, HttpStatusCode[]? allow = null, bool noCache = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var req = Request(method, path, body);
            if (noCache) req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            if (etag is not null) req.Headers.IfNoneMatch.ParseAdd(etag);
            using var resp = await SendRawAsync(req, ct).ConfigureAwait(false);
            var status = resp.StatusCode;
            if (status == HttpStatusCode.NotModified) return new Response(status, null, etag);
            if (resp.IsSuccessStatusCode || (allow?.Contains(status) ?? false))
            {
                string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new Response(status, text.Length > 0 ? JsonNode.Parse(text) : null, resp.Headers.ETag?.ToString());
            }
            bool retry = IsRetryable(resp);
            if (!retry || attempt >= RetryDelays.Length) { await EnsureOkAsync(resp, ct).ConfigureAwait(false); throw new InvalidOperationException(); }
            var wait = resp.Headers.RetryAfter?.Delta is { } d && d < TimeSpan.FromMinutes(1) ? d : RetryDelays[attempt];
            await _delay(wait, ct).ConfigureAwait(false);
        }
    }

    private static bool IsRetryable(HttpResponseMessage r) =>
        (int)r.StatusCode >= 500 || r.StatusCode == HttpStatusCode.TooManyRequests || IsRateLimited(r);

    private static bool IsRateLimited(HttpResponseMessage r) =>
        r.StatusCode == HttpStatusCode.Forbidden && r.Headers.TryGetValues("x-ratelimit-remaining", out var v) && v.FirstOrDefault() == "0";

    /// <summary>Throws the error a failed response stands for, worded for the user.</summary>
    private async Task EnsureOkAsync(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        string detail = $"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri} → {(int)r.StatusCode} {r.ReasonPhrase}\n" + await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw r.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new GitException("GitHub 토큰이 맞지 않거나 만료·폐기되었습니다. 새 토큰을 입력하세요.", detail, isAuthError: true),
            HttpStatusCode.NotFound => new GitException($"저장소 {_o.Repo}를 찾을 수 없거나, 토큰에 이 저장소 권한(Contents 읽기/쓰기)이 없습니다.", detail),
            HttpStatusCode.TooManyRequests => new GitException("GitHub 요청 한도를 넘었습니다. 잠시 뒤 자동으로 다시 시도합니다.", detail, isTransientNetwork: true),
            HttpStatusCode.Forbidden when IsRateLimited(r) => new GitException("GitHub 요청 한도를 넘었습니다. 잠시 뒤 자동으로 다시 시도합니다.", detail, isTransientNetwork: true),
            HttpStatusCode.Forbidden => new GitException("토큰에 이 저장소에 쓸 권한(Contents 읽기/쓰기)이 없습니다.", detail, isAuthError: true),
            _ when (int)r.StatusCode >= 500 => new GitException("GitHub 서버가 일시적으로 응답하지 않습니다.", detail, isTransientNetwork: true),
            _ => new GitException($"GitHub 요청이 실패했습니다 ({(int)r.StatusCode}).", detail),
        };
    }

    private string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s is not null ? s
        : throw new GitException("GitHub 응답 형식이 예상과 다릅니다.", $"{_lastRequest}\n찾는 값이 없거나 문자열이 아닙니다.");

    // ---- the content cache ---------------------------------------------------------------------------

    /// <summary>Git's id of a file's content: SHA-1 of "blob &lt;length&gt;\0" followed by the bytes.</summary>
    public static string BlobId(byte[] content)
    {
        byte[] header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        return Convert.ToHexString(SHA1.HashData([.. header, .. content])).ToLowerInvariant();
    }

    private string CachePath(string sha) => Path.Combine(_o.CacheDir, sha[..2], sha + ".txt");

    private string? ReadCache(string sha)
    {
        try { return File.Exists(CachePath(sha)) ? File.ReadAllText(CachePath(sha), new UTF8Encoding(false, true)) : null; }
        catch (Exception ex) when (ex is IOException or DecoderFallbackException) { return null; }
    }

    /// <summary>Keeps the text of a file the folder holds (null when it is not UTF-8 text; such a file is reported as unreadable).</summary>
    private string? WriteCache(string sha, byte[] bytes)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath(sha))!);
            if (!File.Exists(CachePath(sha))) File.WriteAllBytes(CachePath(sha), Encoding.UTF8.GetBytes(text));
        }
        catch (IOException) { /* the cache is only a shortcut */ }
        return text;
    }
}
