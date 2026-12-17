using System.Net;
using System.Security.Claims;
using System.Text.Json;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Service;
using ConexyAI.Service.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

internal static class PodGitHubChatTests
{
    internal const string Russian = "Проверь сборку через час. Если упала, скажи почему; если всё зелёное, не пиши.";
    internal const string English = "Check the build in an hour. If it failed, tell me why; if it passed, stay silent.";

    public static Task Parse()
    {
        foreach (var (text, minutes) in new (string, int)[]
        {
            (Russian, 60), (English, 60), ("Проверь сборку через 20 минут.", 20),
            ("Проверь GitHub Actions через полчаса!", 30), ("Check CI in half an hour", 30),
            ("Проверь сборку через сутки", 1440), ("please check the build in 7 days", 10080),
        })
            Check(PodGitHubChatCommand.Parse(text, out var actual) == PodGitHubChatCommand.Match.Valid && actual == minutes,
                "valid bounded command " + text);

        const string named = "Проверь сборку ConexyAI через час.";
        Check(PodGitHubChatCommand.Parse(named, out var namedDelay, out var namedRepo) == PodGitHubChatCommand.Match.Valid &&
            namedDelay == 60 && namedRepo == "ConexyAI", "explicit repo short name extracted");
        Check(PodGitHubChatCommand.Parse("Check the build other/repo in a day", out namedDelay, out namedRepo) == PodGitHubChatCommand.Match.Valid &&
            namedDelay == 1440 && namedRepo == "other/repo", "explicit full repo name extracted");

        foreach (var text in new[]
        {
            "Проверь сборку через 0 минут", "Check the build in 8 days", "Проверь сборку через некоторое время",
            Russian + " А затем перезапусти workflow.", "Check the build in an hour and push the fix",
            "Check the build in 30 minutes at https://unknown.invalid/example",
        })
            Check(PodGitHubChatCommand.Parse(text, out _) == PodGitHubChatCommand.Match.Invalid,
                "unsupported deferred command never handed to model " + text);

        foreach (var text in new[] { "Что значит «Проверь сборку через час»?", "Расскажи о сборках", "проверь форматирование текста" })
            Check(PodGitHubChatCommand.Parse(text, out _) == PodGitHubChatCommand.Match.None,
                "ordinary chat unchanged " + text);
        return Task.CompletedTask;
    }

    private sealed class GitHub : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Check(req.Method == HttpMethod.Get && req.RequestUri?.Host == "api.github.com" &&
                req.Headers.Authorization?.Parameter == "genuine-fixture-token", "owner-scoped read only");
            var suffix = req.RequestUri!.PathAndQuery;
            var json = suffix switch
            {
                "/repos/trusted/project" => """{"default_branch":"main"}""",
                "/repos/trusted/project/actions/workflows/build.yml/runs?branch=main&per_page=1" =>
                    """{"workflow_runs":[{"id":42,"head_branch":"main","status":"completed","conclusion":"success"}]}""",
                _ => throw new Exception("unscoped request: " + suffix),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class NeverPush : IPushService
    {
        public bool IsConfigured => true;
        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string, string> data, CancellationToken ct = default)
            => throw new Exception("A successful check must remain silent.");
    }

    public static async Task Run()
    {
        var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PODS_TEST_PG")!)
            { Database = "podgithubchat_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<DbConexy>().UseNpgsql(cs.ConnectionString).Options;
        await using var db = new DbConexy(options);
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var config = new ConfigurationManager();
        config["SECRETS_KEY"] = "pod-github-test-key-no-production";
        var crypto = new AesSecretProtector(config, NullLogger<AesSecretProtector>.Instance);
        IUserIntegrationsService Integrations(DbConexy context) => new UserIntegrationsService(context, crypto);
        var credentials = Integrations(db);
        var admission = new PodGitHubCheckAdmission(db, credentials);
        var api = Api(db, owner);
        var foreign = Api(db, stranger);
        var request = new PodsController.Message(Guid.NewGuid(), Russian);
        static PodsController Api(DbConexy context, Guid user) => new(context)
        {
            ControllerContext = new()
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test")),
                },
            },
        };
        try
        {
            await db.Database.MigrateAsync();
            db.Users.AddRange(new[] { owner, stranger }.Select(id => new User
            {
                Id = id, Email = id.ToString("N") + "@pods.test", EmailConfirmed = true, SubscriptionTier = SubscriptionTier.Max,
            }));
            await db.SaveChangesAsync();
            var id = (Guid)((OkObjectResult)await api.Personal(new("My Pod", 0), default)).Value!;
            db.ChangeTracker.Clear();
            Check(await foreign.Send(id, request, default, admission) is NotFoundResult, "foreign scheduling denied");
            Check(ErrorCode(await api.Send(id, request, default, admission)) == "pods_github_scope", "unbound Pod");
            await db.Pods.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.GitHubCheckRepo, "trusted/project")
                .SetProperty(p => p.GitHubCheckWorkflow, "build.yml"));
            Check(ErrorCode(await api.Send(id, request, default, admission)) == "pods_github_connection",
                "owner needs a server PAT");
            await credentials.SaveGitHubTokenAsync(owner, "genuine-fixture-token");
            Check(ErrorCode(await api.Send(id, request with { Thread = Guid.NewGuid() }, default, admission)) == "pods_github_check_mode",
                "temporary chat cannot create persistent background work");
            Check(ErrorCode(await api.Send(id, request with { Kind = "task" }, default, admission)) == "pods_github_check_mode",
                "agent task mode cannot create a GitHub check");
            Check(ErrorCode(await api.Send(id, request with { Prompt = Russian + " Перезапусти workflow." }, default, admission)) ==
                "pods_github_check_phrase", "unsafe suffix cannot proceed");
            Check(ErrorCode(await api.Send(id, request with { Prompt = "Проверь сборку чужая/сборка через час" }, default, admission)) ==
                "pods_github_check_phrase", "malformed repository cannot proceed");
            Check(ErrorCode(await api.Send(id, request with { Prompt = "Проверь сборку other/project через час" }, default, admission)) ==
                "pods_github_scope", "the same short name under another owner never expands scope");
            Check(ErrorCode(await api.Send(id, request with { Prompt = "Проверь сборку other через час" }, default, admission)) ==
                "pods_github_scope", "mismatched short name cannot redirect the check");
            Check(!await db.PodWork.AnyAsync() && !await db.PodGitHubChecks.AnyAsync(), "rejected requests do not create any work");

            async Task<IActionResult> SendReplica()
            {
                await using var ctx = new DbConexy(options);
                return await Api(ctx, owner).Send(id, request, default, new PodGitHubCheckAdmission(ctx, Integrations(ctx)));
            }
            Check((await Task.WhenAll(SendReplica(), SendReplica())).All(r => r is AcceptedResult) &&
                await db.PodGitHubChecks.CountAsync() == 1, "same network request from two devices is idempotent");
            Check(!await db.PodWork.AnyAsync(), "recognition bypasses model / shell work");
            var row = await db.PodGitHubChecks.AsNoTracking().SingleAsync();
            Check(row is { ChatPrompt: Russian, Repo: "trusted/project", Workflow: "build.yml", Status: "queued" } &&
                row.Id == request.Request && row.Due - row.Created == TimeSpan.FromHours(1), "durable scoped check");
            using (var ordinary = Document(await api.Conversation(id, null, default)))
            {
                var card = ordinary.RootElement.GetProperty("githubChecks")[0];
                Check(card.GetProperty("id").GetGuid() == row.Id && card.GetProperty("prompt").GetString() == Russian &&
                    card.GetProperty("created").GetDateTime() == row.Created && card.GetProperty("status").GetString() == "queued",
                    "same chat retains a pending card with original instruction");
            }
            using (var temp = Document(await api.Conversation(id, Guid.NewGuid(), default)))
                Check(temp.RootElement.GetProperty("githubChecks").GetArrayLength() == 0, "temp history does not expose persistent card");

            var manual = new PodsController.GitHubCheckRequest("trusted/project", "build.yml", 5);
            Check(ErrorCode(await api.ScheduleGitHubCheck(id, Guid.NewGuid(), manual, admission, default)) == "pods_github_check_active",
                "manual and chat flows share a pending-check limit");
            Check(await api.CancelGitHubCheck(id, row.Id, default) is NoContentResult, "cancel from chat uses check lifecycle");
            using (var cancelled = Document(await api.Conversation(id, null, default)))
                Check(cancelled.RootElement.GetProperty("githubChecks")[0].GetProperty("status").GetString() == "cancelled",
                    "cancelled card remains in chat");

            var english = new PodsController.Message(Guid.NewGuid(), English.Replace("build in", "build TRUSTED/PROJECT in", StringComparison.Ordinal));
            Check(await api.Send(id, english, default, admission) is AcceptedResult, "a fresh command can be queued after cancellation");
            await db.PodGitHubChecks.Where(c => c.PodId == id && c.Id == english.Request)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Due, DateTime.UtcNow.AddSeconds(-1)));
            var httpStub = new GitHub();
            using var http = new HttpClient(httpStub);
            // Simulate a worker restart: neither controller nor original check context drives execution.
            await using var workerContext = new DbConexy(options);
            var workerCreds = Integrations(workerContext);
            var worker = new PodGitHubCheckJobs(workerContext, new PodGitHub(http, workerCreds), new NeverPush(), workerCreds);
            Check(await worker.Process(default) && httpStub.Calls == 2, "authorized read runs with no chat open");
            await worker.Deliver(default);
            using (var completed = Document(await api.Conversation(id, null, default)))
            {
                var cards = completed.RootElement.GetProperty("githubChecks").EnumerateArray().ToArray();
                var success = cards.Single(c => c.GetProperty("id").GetGuid() == english.Request);
                Check(success.GetProperty("status").GetString() == "success" && success.GetProperty("delivery").ValueKind == JsonValueKind.Null &&
                    success.GetProperty("runUrl").GetString() == "https://github.com/trusted/project/actions/runs/42",
                    "success updates its own card and stays silent");
            }
            Check(!await db.PodWork.AnyAsync(), "no model job was created for any deferred command");

            var plain = new PodsController.Message(Guid.NewGuid(), "Объясни, что такое сборка.");
            Check(await api.Send(id, plain, default, admission) is AcceptedResult &&
                await db.PodWork.AnyAsync(w => w.Request == plain.Request && w.Kind == "chat") &&
                await db.PodGitHubChecks.CountAsync() == 2, "ordinary message still queues normal chat only");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private static JsonDocument Document(IActionResult action)
    {
        var body = (action as ObjectResult)?.Value ?? throw new Exception("expected response body");
        return JsonDocument.Parse(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static string? ErrorCode(IActionResult result)
    {
        using var doc = Document(result);
        return doc.RootElement.GetProperty("code").GetString();
    }

    private static void Check(bool success, string step)
    {
        if (!success) throw new Exception(step);
    }
}
