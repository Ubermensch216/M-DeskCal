using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeskCal.Sync;

public sealed record GitInstallResult(string ExecutablePath, bool InstalledNow, string? Method);

/// <summary>
/// Ensures Git for Windows is installed before running Git sync.
/// Tries winget (per-user scope, no admin prompt) first, then falls back to downloading
/// the official Git for Windows installer from GitHub Releases and running a silent per-user install.
/// </summary>
public sealed class GitInstaller
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/git-for-windows/git/releases/latest";
    private static readonly SemaphoreSlim InstallLock = new(1, 1);
    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly Func<string?> _findGit;
    private readonly Func<string?> _findWinget;
    private readonly Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<GitResult>> _runProcess;
    private readonly Func<string, CancellationToken, Task<string>> _fetchText;
    private readonly Func<string, string, IProgress<string>?, CancellationToken, Task> _downloadFile;
    private readonly Func<string> _getTargetDir;
    private readonly Func<string> _getTempDir;
    private readonly Architecture _osArch;
    private readonly bool _is64BitOs;

    public GitInstaller()
        : this(GitCli.TryFind, FindWinget, RunProcessAsync, FetchTextAsync, DownloadFileAsync,
               DefaultTargetDir, DefaultTempDir, RuntimeInformation.OSArchitecture, Environment.Is64BitOperatingSystem)
    { }

    internal GitInstaller(
        Func<string?> findGit,
        Func<string?> findWinget,
        Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<GitResult>> runProcess,
        Func<string, CancellationToken, Task<string>> fetchText,
        Func<string, string, IProgress<string>?, CancellationToken, Task> downloadFile,
        Func<string> getTargetDir,
        Func<string> getTempDir,
        Architecture osArch = Architecture.X64,
        bool is64BitOs = true)
    {
        _findGit = findGit;
        _findWinget = findWinget;
        _runProcess = runProcess;
        _fetchText = fetchText;
        _downloadFile = downloadFile;
        _getTargetDir = getTargetDir;
        _getTempDir = getTempDir;
        _osArch = osArch;
        _is64BitOs = is64BitOs;
    }

    public async Task<GitInstallResult> EnsureInstalledAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (_findGit() is { } existing)
            return new GitInstallResult(existing, InstalledNow: false, Method: null);

        await InstallLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_findGit() is { } existingAfterWait)
                return new GitInstallResult(existingAfterWait, InstalledNow: false, Method: null);

            var details = new List<string>();

            // 1) Try Windows Package Manager (winget) in per-user scope (no UAC prompt, verified SHA-256)
            if (_findWinget() is { } wingetPath)
            {
                progress?.Report("Git 프로그램이 없어 자동으로 설치하는 중… (Windows 패키지 관리자)");
                try
                {
                    var r = await _runProcess(
                        wingetPath,
                        ["install", "--id", "Git.Git", "-e", "--source", "winget", "--scope", "user",
                         "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"],
                        TimeSpan.FromMinutes(10),
                        ct).ConfigureAwait(false);

                    if (_findGit() is { } foundAfterWinget)
                        return new GitInstallResult(foundAfterWinget, InstalledNow: true, Method: "winget");

                    details.Add($"winget (exit {r.Exit}): {TrimSnippet(r.Both)}");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    details.Add($"winget 예외: {ex.Message}");
                }
            }

            // 2) Fallback: official Git for Windows installer from GitHub Releases (silent per-user install)
            string? installerPath = null;
            try
            {
                progress?.Report("Git 설치 파일을 확인하는 중…");
                string releaseJson = await _fetchText(LatestReleaseApiUrl, ct).ConfigureAwait(false);
                var asset = SelectInstallerAsset(releaseJson, _osArch, _is64BitOs)
                    ?? throw new GitException("Git for Windows 공식 설치 파일 정보를 찾지 못했습니다.");

                string tempDir = _getTempDir();
                Directory.CreateDirectory(tempDir);
                installerPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}-{asset.Name}");

                progress?.Report("Git 설치 파일을 내려받는 중…");
                await _downloadFile(asset.DownloadUrl, installerPath, progress, ct).ConfigureAwait(false);

                if (asset.ExpectedSha256 is { } expectedHash)
                {
                    string actualHash = ComputeSha256Hex(installerPath);
                    if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new GitException("내려받은 Git 설치 파일의 무결성 검증에 실패했습니다.", $"expected={expectedHash}, actual={actualHash}");
                }

                string targetDir = _getTargetDir();
                progress?.Report("Git for Windows 를 설치하는 중… (1~2분 정도 걸릴 수 있습니다)");
                var installResult = await _runProcess(
                    installerPath,
                    ["/VERYSILENT", "/NORESTART", "/NOCANCEL", "/SP-", "/CLOSEAPPLICATIONS", "/RESTARTAPPLICATIONS",
                     "/CURRENTUSER", "/DIR=" + targetDir],
                    TimeSpan.FromMinutes(10),
                    ct).ConfigureAwait(false);

                string? foundAfterInstaller = _findGit();
                if (foundAfterInstaller is null)
                {
                    string directCmd = Path.Combine(targetDir, "cmd", "git.exe");
                    if (File.Exists(directCmd)) foundAfterInstaller = directCmd;
                }

                if (foundAfterInstaller is not null)
                    return new GitInstallResult(foundAfterInstaller, InstalledNow: true, Method: "installer");

                details.Add($"installer (exit {installResult.Exit}): {TrimSnippet(installResult.Both)}");
            }
            catch (OperationCanceledException) { throw; }
            catch (GitException ex)
            {
                details.Add(ex.Message + (ex.Detail is { } d ? $" ({d})" : ""));
            }
            catch (Exception ex)
            {
                details.Add($"직접 설치 예외: {ex.Message}");
            }
            finally
            {
                if (installerPath is not null)
                {
                    try { if (File.Exists(installerPath)) File.Delete(installerPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            throw new GitException(
                "Git 프로그램을 자동으로 설치하지 못했습니다. 인터넷 연결을 확인하거나 Git for Windows(https://git-scm.com)를 직접 설치한 뒤 다시 시도하세요.",
                string.Join("\n", details));
        }
        finally
        {
            InstallLock.Release();
        }
    }

    internal sealed record InstallerAsset(string Name, string DownloadUrl, string? ExpectedSha256);

    internal static InstallerAsset? SelectInstallerAsset(string releaseJson, Architecture osArch, bool is64BitOs)
    {
        using var doc = JsonDocument.Parse(releaseJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        string body = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
            ? bodyEl.GetString() ?? ""
            : "";

        var patterns = osArch == Architecture.Arm64
            ? new[] { @"^Git-[0-9]+(?:\.[0-9]+)+-arm64\.exe$", @"^Git-[0-9]+(?:\.[0-9]+)+-64-bit\.exe$" }
            : is64BitOs
                ? new[] { @"^Git-[0-9]+(?:\.[0-9]+)+-64-bit\.exe$" }
                : new[] { @"^Git-[0-9]+(?:\.[0-9]+)+-32-bit\.exe$" };

        foreach (var pattern in patterns)
        {
            var rx = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var asset in assets.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
                if (!rx.IsMatch(name)) continue;
                if (!IsTrustedDownloadUrl(url)) continue;

                string? sha256 = ExtractSha256FromReleaseBody(body, name);
                return new InstallerAsset(name, url, sha256);
            }
        }
        return null;
    }

    internal static bool IsTrustedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ExtractSha256FromReleaseBody(string body, string fileName)
    {
        if (string.IsNullOrEmpty(body) || string.IsNullOrEmpty(fileName)) return null;
        string escaped = Regex.Escape(fileName);
        foreach (var rawLine in body.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!Regex.IsMatch(line, $@"(?<![A-Za-z0-9._-]){escaped}(?![A-Za-z0-9._-])", RegexOptions.IgnoreCase))
                continue;
            var hashMatch = Regex.Match(line, @"\b([0-9a-fA-F]{64})\b");
            if (hashMatch.Success) return hashMatch.Groups[1].Value.ToLowerInvariant();
        }
        return null;
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string? FindWinget()
    {
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            string? pathVar;
            try { pathVar = Environment.GetEnvironmentVariable("PATH", target); }
            catch (Exception) { continue; }
            if (string.IsNullOrEmpty(pathVar)) continue;
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), "winget.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        }
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            var windowsApps = Path.Combine(localAppData, "Microsoft", "WindowsApps", "winget.exe");
            if (File.Exists(windowsApps)) return windowsApps;
        }
        return null;
    }

    private static string DefaultTargetDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git");

    private static string DefaultTempDir() =>
        Path.Combine(Path.GetTempPath(), "M-DeskCal", "git-install");

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("M-DeskCal");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static async Task<string> FetchTextAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await SharedHttp.GetAsync(url, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    private static async Task DownloadFileAsync(string url, string destinationPath, IProgress<string>? progress, CancellationToken ct)
    {
        using var resp = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long? totalBytes = resp.Content.Headers.ContentLength;

        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        byte[] buffer = new byte[81920];
        long downloaded = 0;
        int lastReportedPct = -1;
        long lastReportedMb = -1;

        int read;
        while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            downloaded += read;

            if (progress is null) continue;
            if (totalBytes is > 0)
            {
                int pct = (int)Math.Min(100, downloaded * 100 / totalBytes.Value);
                if (pct >= lastReportedPct + 5 || pct == 100)
                {
                    lastReportedPct = pct;
                    progress.Report($"Git 설치 파일을 내려받는 중… ({pct}%)");
                }
            }
            else
            {
                long mb = downloaded / (1024 * 1024);
                if (mb > lastReportedMb)
                {
                    lastReportedMb = mb;
                    progress.Report($"Git 설치 파일을 내려받는 중… ({mb} MB)");
                }
            }
        }
    }

    private static async Task<GitResult> RunProcessAsync(string fileName, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Win32Exception ex) { return new GitResult(-1, "", ex.Message); }

        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return new GitResult(-1, "", "설치 시간이 초과되었습니다.");
        }

        return new GitResult(p.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    private static string TrimSnippet(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(출력 없음)";
        var compact = Regex.Replace(text.Trim(), @"\s+", " ");
        return compact.Length <= 240 ? compact : compact[..240] + "…";
    }
}
