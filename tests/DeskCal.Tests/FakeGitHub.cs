using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace DeskCal.Tests;

/// <summary>
/// The part of GitHub's REST API that <see cref="DeskCal.Sync.GitHubApiFolder"/> uses, answered from a real bare git repository on
/// disk with git's own plumbing commands. Because it is real git underneath, a computer syncing the same repository with the git
/// program (<see cref="DeskCal.Sync.GitCalendarSync"/>) and a "phone" syncing through this API see exactly the same commits - the
/// cross-transport test of docs/MOBILE_ANDROID_PLAN.md (D3). Behaviours mirrored from GitHub: 409 for an empty repository, ETag/304
/// on refs, base64 blobs wrapped at 60 columns, zipball with an "owner-repo-sha/" prefix, deleting with sha null, and 422 when a ref
/// update is not a fast-forward.
/// </summary>
internal sealed class FakeGitHub(string bareRepo, string token = "good-token", bool isPrivate = true) : HttpMessageHandler
{
    public const string Owner = "me", Name = "cal";
    private readonly object _gate = new();
    public Dictionary<string, int> Calls { get; } = new(StringComparer.Ordinal);
    /// <summary>The repository size in KB that GitHub reports.</summary>
    public long SizeKb { get; set; } = 10;
    /// <summary>Answer a request before the fake does (to inject failures); return null to let it through.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }
    public int TotalCalls => Calls.Values.Sum();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        string? body = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
        lock (_gate)
        {
            if (Intercept?.Invoke(req) is { } injected) return injected;
            if (req.Headers.Authorization?.Parameter != token) return Json(HttpStatusCode.Unauthorized, new JsonObject { ["message"] = "Bad credentials" });
            string prefix = $"/repos/{Owner}/{Name}";
            string path = Uri.UnescapeDataString(req.RequestUri!.AbsolutePath);
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) return Json(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found" });
            path = path[prefix.Length..].TrimStart('/');
            var seg = path.Split('/');
            string route = req.Method.Method + " " + (seg[0] == "git" && seg.Length > 1 ? "git/" + seg[1] : seg[0]);   // e.g. "GET git/blobs"
            Calls[route] = Calls.GetValueOrDefault(route) + 1;
            var json = body is null ? null : JsonNode.Parse(body);
            return Route(req, path, json);
        }
    }

    private HttpResponseMessage Route(HttpRequestMessage req, string path, JsonNode? body)
    {
        string m = req.Method.Method;
        if (m == "GET" && path == "") return Json(HttpStatusCode.OK, new JsonObject { ["default_branch"] = "main", ["private"] = isPrivate, ["size"] = SizeKb });
        if (m == "GET" && path.StartsWith("git/ref/heads/"))
        {
            string? head = Head(path["git/ref/heads/".Length..]);
            if (head is null) return Json(Empty ? HttpStatusCode.Conflict : HttpStatusCode.NotFound, new JsonObject { ["message"] = Empty ? "Git Repository is empty." : "Not Found" });
            string etag = $"\"{head}\"";
            if (req.Headers.IfNoneMatch.Any(t => t.Tag == etag)) return new HttpResponseMessage(HttpStatusCode.NotModified);
            var r = Json(HttpStatusCode.OK, new JsonObject { ["ref"] = "refs/heads/main", ["object"] = new JsonObject { ["sha"] = head, ["type"] = "commit" } });
            r.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
            return r;
        }
        if (m == "GET" && path.StartsWith("git/commits/"))
            return Json(HttpStatusCode.OK, new JsonObject { ["sha"] = path[12..], ["tree"] = new JsonObject { ["sha"] = Text("rev-parse", path[12..] + "^{tree}").Trim() } });
        if (m == "GET" && path.StartsWith("git/trees/"))
        {
            string sha = path[10..];
            bool recursive = req.RequestUri!.Query.Contains("recursive=1");
            var entries = new JsonArray();
            string listing = Text(recursive ? ["ls-tree", "-r", "-z", sha] : ["ls-tree", "-z", sha]);
            foreach (var line in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var (meta, p) = (line[..line.IndexOf('\t')], line[(line.IndexOf('\t') + 1)..]);
                var parts = meta.Split(' ');
                entries.Add(new JsonObject { ["path"] = p, ["mode"] = parts[0], ["type"] = parts[1], ["sha"] = parts[2] });
            }
            return Json(HttpStatusCode.OK, new JsonObject { ["sha"] = sha, ["tree"] = entries, ["truncated"] = false });
        }
        if (m == "GET" && path.StartsWith("git/blobs/"))
        {
            string b64 = Convert.ToBase64String(Bytes(["cat-file", "blob", path[10..]]));
            var wrapped = string.Join("\n", Enumerable.Range(0, (b64.Length + 59) / 60).Select(i => b64.Substring(i * 60, Math.Min(60, b64.Length - i * 60))));
            return Json(HttpStatusCode.OK, new JsonObject { ["sha"] = path[10..], ["encoding"] = "base64", ["content"] = wrapped + "\n" });
        }
        if (m == "GET" && path.StartsWith("zipball/"))
        {
            string sha = path[8..];
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(Bytes(["archive", "--format=zip", $"--prefix={Owner}-{Name}-{sha[..7]}/", sha])) };
        }
        if (m == "POST" && path == "git/trees")
        {
            string index = Path.Combine(Path.GetTempPath(), "fakegh-index-" + Guid.NewGuid().ToString("N"));
            try
            {
                var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
                Run(env, null, "read-tree", body!["base_tree"]!.GetValue<string>());
                foreach (var e in body["tree"]!.AsArray())
                {
                    string p = e!["path"]!.GetValue<string>();
                    if (e["content"] is { } content)
                    {
                        string blob = Text(env, Encoding.UTF8.GetBytes(content.GetValue<string>()), "hash-object", "-w", "--stdin").Trim();
                        Run(env, null, "update-index", "--add", "--cacheinfo", $"100644,{blob},{p}");
                    }
                    else Run(env, null, "update-index", "--force-remove", "--", p);
                }
                return Json(HttpStatusCode.Created, new JsonObject { ["sha"] = Text(env, null, "write-tree").Trim() });
            }
            finally { if (File.Exists(index)) File.Delete(index); }
        }
        if (m == "POST" && path == "git/commits")
        {
            var args = new List<string> { "commit-tree", body!["tree"]!.GetValue<string>(), "-m", body["message"]!.GetValue<string>() };
            foreach (var p in body["parents"]!.AsArray()) { args.Add("-p"); args.Add(p!.GetValue<string>()); }
            return Json(HttpStatusCode.Created, new JsonObject { ["sha"] = Text(Author, null, [.. args]).Trim() });
        }
        if (m == "PATCH" && path.StartsWith("git/refs/heads/"))
        {
            string branch = path["git/refs/heads/".Length..], target = body!["sha"]!.GetValue<string>();
            string? current = Head(branch);
            if (current is null) return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["message"] = "Reference does not exist" });
            if (!Ok("merge-base", "--is-ancestor", current, target) || !Ok("update-ref", "refs/heads/" + branch, target, current))
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["message"] = "Update is not a fast forward" });
            return Json(HttpStatusCode.OK, new JsonObject { ["object"] = new JsonObject { ["sha"] = target } });
        }
        if (m == "PUT" && path.StartsWith("contents/"))
        {
            if (!Empty) return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["message"] = "only the first commit is supported by this fake" });
            string index = Path.Combine(Path.GetTempPath(), "fakegh-index-" + Guid.NewGuid().ToString("N"));
            try
            {
                var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
                byte[] content = Convert.FromBase64String(body!["content"]!.GetValue<string>());
                string blob = Text(env, content, "hash-object", "-w", "--stdin").Trim();
                Run(env, null, "update-index", "--add", "--cacheinfo", $"100644,{blob},{path[9..]}");
                string tree = Text(env, null, "write-tree").Trim();
                string commit = Text(Author, null, "commit-tree", tree, "-m", body["message"]!.GetValue<string>()).Trim();
                Run(null, null, "update-ref", "refs/heads/main", commit, new string('0', 40));
                return Json(HttpStatusCode.Created, new JsonObject { ["commit"] = new JsonObject { ["sha"] = commit } });
            }
            finally { if (File.Exists(index)) File.Delete(index); }
        }
        return Json(HttpStatusCode.NotFound, new JsonObject { ["message"] = "Not Found (fake): " + m + " " + path });
    }

    private bool Empty => Text("for-each-ref").Trim().Length == 0;
    private string? Head(string branch) => Ok("rev-parse", "--verify", "-q", "refs/heads/" + branch) ? Text("rev-parse", "refs/heads/" + branch).Trim() : null;
    public int CommitCount => Empty ? 0 : int.Parse(Text("rev-list", "--count", "main").Trim());
    public string Files => Empty ? "" : Text("ls-tree", "-r", "--name-only", "main");

    private static readonly Dictionary<string, string> Author = new()
    {
        ["GIT_AUTHOR_NAME"] = "GitHub", ["GIT_AUTHOR_EMAIL"] = "noreply@github.com", ["GIT_COMMITTER_NAME"] = "GitHub", ["GIT_COMMITTER_EMAIL"] = "noreply@github.com",
    };

    private static HttpResponseMessage Json(HttpStatusCode s, JsonNode body) =>
        new(s) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    // ---- git ----------------------------------------------------------------------------------------

    private string Text(params string[] args) => Text(null, null, args);
    private string Text(Dictionary<string, string>? env, byte[]? stdin, params string[] args) => Encoding.UTF8.GetString(Exec(env, stdin, true, args).Out);
    private byte[] Bytes(string[] args) => Exec(null, null, true, args).Out;
    private void Run(Dictionary<string, string>? env, byte[]? stdin, params string[] args) => Exec(env, stdin, true, args);
    private bool Ok(params string[] args) => Exec(null, null, false, args).Exit == 0;

    private (int Exit, byte[] Out) Exec(Dictionary<string, string>? env, byte[]? stdin, bool check, string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var a in new[] { "--git-dir", bareRepo, "-c", "core.quotepath=false", "-c", "core.autocrlf=false" }.Concat(args)) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        if (stdin is not null) p.StandardInput.BaseStream.Write(stdin);
        p.StandardInput.Close();
        using var ms = new MemoryStream();
        var errTask = p.StandardError.ReadToEndAsync();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        string err = errTask.Result;
        if (check && p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {err}");
        return (p.ExitCode, ms.ToArray());
    }
}
