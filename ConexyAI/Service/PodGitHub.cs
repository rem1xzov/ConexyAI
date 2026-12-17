using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Entity;

namespace ConexyAI.Service;

public sealed class PodAccessException : Exception;

public sealed partial class PodGitHub(HttpClient http, IUserIntegrationsService credentials)
{
    public sealed record CheckResult(string Status, string? RunUrl = null, string? Conclusion = null, string? FailureDetail = null);

    internal static (string Repo, string Workflow) CheckBinding(ReleasePod pod) =>
        (pod.GitHubCheckRepo ?? pod.Repo, pod.GitHubCheckWorkflow ?? pod.Workflow);

    internal static bool IsWorkflowBinding(string? repo, string? workflow) =>
        repo != null && workflow != null &&
        Regex.IsMatch(repo, @"\A[A-Za-z0-9-]{1,39}/[A-Za-z0-9_-][A-Za-z0-9_.-]{0,99}\z") &&
        Regex.IsMatch(workflow, @"\A([0-9]{1,20}|[A-Za-z0-9_.-]{1,100}\.ya?ml)\z");

    public async Task<CheckResult> CheckLatest(Guid owner, string repo, string workflow, CancellationToken ct)
    {
        if (!IsWorkflowBinding(repo, workflow)) return new("unavailable");
        var token = await credentials.GetGitHubTokenAsync(owner, ct);
        if (string.IsNullOrWhiteSpace(token)) return new("access");

        async Task<JsonElement> Get(string path, CancellationToken tokenCt)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}{path}");
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.UserAgent.ParseAdd("ConexyPods/1");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, tokenCt);
            var limited = response.Headers.RetryAfter != null ||
                response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0");
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized ||
                response.StatusCode == HttpStatusCode.Forbidden && !limited)
                throw new PodAccessException();
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>(tokenCt);
        }

        var branch = (await Get("", ct)).GetProperty("default_branch").GetString();
        if (string.IsNullOrWhiteSpace(branch)) return new("unavailable");
        // Do not filter by completion: a new ongoing run must not expose an older failure.
        var data = await Get($"/actions/workflows/{Uri.EscapeDataString(workflow)}/runs?branch={Uri.EscapeDataString(branch)}&per_page=1", ct);
        var runs = data.GetProperty("workflow_runs");
        if (runs.GetArrayLength() == 0) return new("no_run");
        var run = runs[0];
        if (!string.Equals(run.GetProperty("head_branch").GetString(), branch, StringComparison.Ordinal) ||
            !run.GetProperty("id").TryGetInt64(out var runId) || runId <= 0)
            return new("unavailable");

        // Never send or render a URL from the API payload; bind the known origin and repo to a numeric ID.
        var runUrl = $"https://github.com/{repo}/actions/runs/{runId}";
        var status = run.GetProperty("status").GetString();
        if (status is "queued" or "waiting" or "requested" or "pending" or "in_progress")
            return new("in_progress", runUrl);
        if (status != "completed") return new("unavailable");
        var conclusion = run.GetProperty("conclusion").GetString();
        if (conclusion == "failure")
        {
            // The conclusion already proves failure. Job metadata is an optional hint, not a
            // prerequisite, and no logs or step output are fetched.
            string? detail = null;
            using var detailsTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            detailsTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var jobData = await Get($"/actions/runs/{runId}/jobs?filter=latest&per_page=30", detailsTimeout.Token);
                detail = FirstFailedJob(jobData);
            }
            catch (Exception ex) when (ex is PodAccessException or HttpRequestException or OperationCanceledException
                or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                // Keep the verified failure even when GitHub cannot provide the optional hint.
            }
            return new("failed", runUrl, conclusion, detail);
        }
        return conclusion switch
        {
            "success" => new("success", runUrl, conclusion),
            "cancelled" or "timed_out" or "skipped" or "neutral" or "action_required" or "stale" or "startup_failure"
                => new("other", runUrl, conclusion),
            _ => new("unavailable"),
        };
    }


    private static string? FirstFailedJob(JsonElement payload)
    {
        static string? SafeName(JsonElement value)
        {
            if (!value.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return null;
            var raw = name.GetString()!;
            var text = string.Concat(raw.Take(90).Select(c => char.IsControl(c) ? ' ' : c)).Trim();
            return text.Length == 0 ? null : text;
        }

        foreach (var job in payload.GetProperty("jobs").EnumerateArray())
        {
            if (!job.TryGetProperty("conclusion", out var conclusion) || conclusion.GetString() != "failure" ||
                SafeName(job) is not string jobName) continue;
            if (job.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in steps.EnumerateArray())
                {
                    if (step.TryGetProperty("conclusion", out var stepResult) && stepResult.GetString() == "failure" &&
                        SafeName(step) is string stepName) return jobName + " / " + stepName;
                }
            }
            return jobName;
        }
        return null;
    }

    public async Task<Dictionary<string,string?>> Read(ReleasePod pod, CancellationToken ct)
    {
        async Task<JsonElement> Get(string path)
        {
            var token = (await credentials.GetForRunAsync(pod.Owner, ct)).GitHubToken;
            if (string.IsNullOrWhiteSpace(token)) throw new PodAccessException();
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{pod.Repo}{path}");
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.UserAgent.ParseAdd("ConexyPods/1");
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                throw new PodAccessException();
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }

        var branch = (await Get("")).GetProperty("default_branch").GetString();
        if (string.IsNullOrEmpty(branch)) throw new InvalidDataException();
        var result = new Dictionary<string,string?>();

        foreach (var releases in new[] { true, false })
        {
            for (int page = 1; ; page++)
            {
                if (page > 10) throw new InvalidDataException();
                var path = releases ? "/releases?" :
                    $"/actions/workflows/{pod.Workflow}/runs?branch={Uri.EscapeDataString(branch)}&status=completed&";
                var data = await Get($"{path}per_page=100&page={page}");
                var rows = releases ? data : data.GetProperty("workflow_runs");

                foreach (var item in rows.EnumerateArray())
                {
                    if (releases && (item.GetProperty("draft").GetBoolean() ||
                        item.GetProperty("published_at").ValueKind == JsonValueKind.Null)) continue;
                    if (!releases && (item.GetProperty("head_branch").GetString() != branch ||
                        item.GetProperty("status").GetString() != "completed")) continue;
                    var id = item.GetProperty("id").GetInt64();
                    var key = (releases ? "release:" : "run:") + id;

                    result[key] = releases
                        ? $"https://github.com/{pod.Repo}/releases/tag/{Uri.EscapeDataString(item.GetProperty("tag_name").GetString()!)}"
                        : item.GetProperty("conclusion").GetString() == "failure"
                            ? $"https://github.com/{pod.Repo}/actions/runs/{id}" : null;
                }
                if (rows.GetArrayLength() < 100) break;
                // GitHub caps filtered workflow searches at 1,000 results.
                if (!releases && page == 10) break;
            }
        }
        return result;
    }
}
