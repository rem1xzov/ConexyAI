using System.Net;
using System.Text.Json;
using ConexyAI.Entity;

namespace ConexyAI.Service;

public sealed class PodAccessException : Exception;

public sealed class PodGitHub(HttpClient http, IUserIntegrationsService credentials)
{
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
