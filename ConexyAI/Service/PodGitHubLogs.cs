using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ConexyAI.Service;

public sealed partial class PodGitHub
{
    public sealed record LogExcerpt(string Excerpt, bool Truncated);
    private const int LogCap = 512 * 1024;

    private static readonly Regex ErrorLine = new(@"##\[error\]|\berror\s+[A-Z]{1,6}\d+:|^\s*(?:fatal|error):",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex SecretIndicator = new(
        @"(?:password|passwd|secret|token|api[_-]?key|authorization|signature|cookie|private[_ -]?key|sig)\s*[:=]|\bbearer\s+|gh[pousr]_[A-Za-z0-9_]+|github_pat_[A-Za-z0-9_]+|AKIA[A-Z0-9]{16}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TerminalEscape = new(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.NonBacktracking);
    private static readonly Regex Timestamp = new(@"^\d{4}-\d{2}-\d{2}T[^ ]{1,40}\s+", RegexOptions.NonBacktracking);

    public async Task VerifyCheckBinding(Guid owner, string repo, string workflow, CancellationToken ct)
    {
        if (!IsWorkflowBinding(repo, workflow)) throw new PodAccessException();
        using var request = await RepoRequest(owner, repo, $"/actions/workflows/{Uri.EscapeDataString(workflow)}", ct);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        RequireGitHubOk(response);
    }

    public async Task<LogExcerpt?> ReadFailureLog(Guid owner, string repo, string runLink, CancellationToken ct)
    {
        // This URL is the persisted canonical result, never supplied by the caller.
        if (!IsWorkflowBinding(repo, "1")) return null;
        var prefix = $"https://github.com/{repo}/actions/runs/";
        if (!runLink.StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(runLink.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0)
            return null;

        var jobsPath = $"/actions/runs/{runId}/jobs?filter=latest&per_page=30";
        using var jobsRequest = await RepoRequest(owner, repo, jobsPath, ct);
        using var jobsResponse = await http.SendAsync(jobsRequest, ct);
        RequireGitHubOk(jobsResponse);
        var jobs = (await jobsResponse.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("jobs");
        long jobId = 0;
        foreach (var job in jobs.EnumerateArray())
        {
            if (job.TryGetProperty("conclusion", out var result) && result.GetString() == "failure" &&
                job.TryGetProperty("run_id", out var run) && run.TryGetInt64(out var actualRun) && actualRun == runId &&
                job.TryGetProperty("id", out var id) && id.TryGetInt64(out jobId) && jobId > 0) break;
            jobId = 0;
        }
        if (jobId == 0) return null;

        using var signedRequest = await RepoRequest(owner, repo, $"/actions/jobs/{jobId}/logs", ct);
        using var signedResponse = await http.SendAsync(signedRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        if (signedResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        if (signedResponse.StatusCode != HttpStatusCode.Found)
        {
            RequireGitHubOk(signedResponse);
            return null;
        }
        if (!IsAllowedLogDownload(signedResponse.Headers.Location)) return null;

        // Only one signed redirect. Do not copy GitHub authorization or expose the signed URL.
        using var download = new HttpRequestMessage(HttpMethod.Get, signedResponse.Headers.Location);
        download.Headers.Range = new RangeHeaderValue(null, LogCap);
        using var body = await http.SendAsync(download, HttpCompletionOption.ResponseHeadersRead, ct);
        if (body.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent)) return null;
        var partialStart = (body.Content.Headers.ContentRange?.From ?? 0) > 0;
        var partialEnd = body.Content.Headers.ContentRange is { To: long last, Length: long total } && last < total - 1;
        await using var text = await body.Content.ReadAsStreamAsync(ct);
        return await ExtractErrors(text, ct, partialStart, partialEnd);
    }

    internal static bool IsAllowedLogDownload(Uri? url) =>
        url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (url.IdnHost.EndsWith(".actions.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
         url.IdnHost.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase));

    internal static async Task<LogExcerpt?> ExtractErrors(Stream stream, CancellationToken ct, bool partialStart = false, bool partialEnd = false)
    {
        var bytes = new byte[LogCap + 1];
        var used = 0;
        while (used < bytes.Length)
        {
            var n = await stream.ReadAsync(bytes.AsMemory(used), ct);
            if (n == 0) break;
            used += n;
        }
        if (used == 0) return null;
        var cutTail = used > LogCap || partialEnd;
        var cut = cutTail || partialStart;
        var lines = Encoding.UTF8.GetString(bytes, 0, Math.Min(used, LogCap)).Split('\n');
        var errors = new List<string>(10);
        var end = cutTail ? lines.Length - 1 : lines.Length;
        for (var i = partialStart ? 1 : 0; i < end; i++)
        {
            var source = TerminalEscape.Replace(lines[i], "");
            var line = Timestamp.Replace(source, "");
            if (!ErrorLine.IsMatch(line) || SecretIndicator.IsMatch(line)) continue;
            if (errors.Count == 10) { cut = true; break; }
            var clean = string.Concat(line.Where(c => !char.IsControl(c) &&
                    CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)).Trim();
            if (clean.Length > 240) { clean = clean[..240]; cut = true; }
            if (clean.Length > 0) errors.Add(clean);
        }
        return errors.Count == 0 ? null : new(string.Join('\n', errors), cut);
    }

    private async Task<HttpRequestMessage> RepoRequest(Guid owner, string repo, string path, CancellationToken ct)
    {
        var token = await credentials.GetGitHubTokenAsync(owner, ct);
        if (string.IsNullOrWhiteSpace(token)) throw new PodAccessException();
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}{path}");
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd("ConexyPods/1");
        return request;
    }

    private static void RequireGitHubOk(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound ||
            response.StatusCode == HttpStatusCode.Forbidden && response.Headers.RetryAfter == null &&
            (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) || !remaining.Contains("0")))
            throw new PodAccessException();
        response.EnsureSuccessStatusCode();
    }
}
