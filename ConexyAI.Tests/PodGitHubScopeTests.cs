using System.Net;
using System.Security.Claims;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Service;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class PodGitHubScopeTests
{
    private sealed class GitHub : HttpMessageHandler
    {
        public int AuthenticatedReads, Downloads;
        public bool WrongRedirect;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Must(req.Method == HttpMethod.Get, "never write to GitHub");
            var url = req.RequestUri!;
            if (url.Host == "api.github.com")
            {
                Must(req.Headers.Authorization?.Parameter == "mock-only", "owner credential is used only at GitHub");
                AuthenticatedReads++;
                return Task.FromResult(url.PathAndQuery switch
                {
                    "/repos/team/app/actions/workflows/build.yml" => new HttpResponseMessage(HttpStatusCode.OK),
                    "/repos/team/app/actions/runs/42/jobs?filter=latest&per_page=30" => new(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"jobs":[{"run_id":99,"id":2,"conclusion":"failure"},{"run_id":42,"id":3,"conclusion":"failure"}]}"""),
                    },
                    "/repos/team/app/actions/jobs/3/logs" => new(HttpStatusCode.Found)
                    {
                        Headers = { Location = new Uri(WrongRedirect ? "https://not-github.example/log" : "https://gha.blob.core.windows.net/log?sig=temporary") },
                    },
                    _ => new(HttpStatusCode.NotFound),
                });
            }

            Must(url.Host == "gha.blob.core.windows.net" && req.Headers.Authorization == null, "signed download must omit credential");
            Downloads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ordinary\n2026-12-17T01:00:00Z ##[error] Compile failed\n##[error] TOKEN=private\n"),
            });
        }
    }

    private static void Must(bool ok, string step)
    {
        if (!ok) throw new Exception(step);
    }

    public static async Task Run()
    {
        var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PODS_TEST_PG")!)
            { Database = "podscope_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<DbConexy>().UseNpgsql(cs.ConnectionString).Options;
        await using var db = new DbConexy(options);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var source = new GitHub();
        using var http = new HttpClient(source);
        var github = new PodGitHub(http, new FakeUserIntegrationsService { Token = "mock-only" });
        PodsController Api(Guid user) => new(db) { ControllerContext = new() {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test")) }
        }};
        var api = Api(owner);
        var stranger = Api(other);
        var confirm = new PodsController.GitHubBindingRequest("team/app", "build.yml");
        try
        {
            await db.Database.MigrateAsync();
            db.Users.AddRange(new[] { owner, other }.Select(id => new User
            {
                Id = id, Email = id.ToString("N") + "@pods.test", EmailConfirmed = true, SubscriptionTier = SubscriptionTier.Max,
            }));
            await db.SaveChangesAsync();
            var first = (Guid)((OkObjectResult)await api.Personal(new("Workspace", 0), default)).Value!;
            var second = (Guid)((OkObjectResult)await api.Personal(new("Personal", 0), default)).Value!;
            db.ChangeTracker.Clear();
            Must(await stranger.BindGitHubChecks(first, confirm, github, default) is NotFoundResult &&
                source.AuthenticatedReads == 0, "another account cannot verify binding");
            Must(await api.BindGitHubChecks(first, confirm, github, default) is NoContentResult &&
                source.AuthenticatedReads == 1, "validate read access to selected workflow");
            Must(await api.BindGitHubChecks(first, confirm with { Workflow = "../other/workflow" }, github, default) is BadRequestResult &&
                source.AuthenticatedReads == 1, "reject malformed scope before GitHub");
            var pods = await db.Pods.AsNoTracking().ToListAsync();
            Must(PodGitHub.CheckBinding(pods.Single(p => p.Id == first)) == ("team/app", "build.yml") &&
                PodGitHub.CheckBinding(pods.Single(p => p.Id == second)).Repo == "", "binding is per Pod");

            var now = DateTime.UtcNow;
            var failure = new PodGitHubCheck { Id = Guid.NewGuid(), PodId = first,
                Repo = "team/app", Workflow = "build.yml", Status = "failed", RunUrl = "https://github.com/team/app/actions/runs/42",
                CheckedAt = now, Due = now, Created = now, Delivery = "pending" };
            var waiting = new PodGitHubCheck { Id = Guid.NewGuid(), PodId = first,
                Repo = "team/app", Workflow = "build.yml", Status = "queued", Due = now.AddHours(1), Created = now };
            db.AddRange(failure, waiting);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Must(await api.GitHubFailureLog(second, failure.Id, github, default) is NotFoundResult &&
                await stranger.GitHubFailureLog(first, failure.Id, github, default) is NotFoundResult &&
                source.AuthenticatedReads == 1, "log ownership and Pod binding");
            var result = (await api.GitHubFailureLog(first, failure.Id, github, default) as OkObjectResult)?.Value as PodGitHub.LogExcerpt;
            Must(result?.Excerpt == "##[error] Compile failed" && source.Downloads == 1 &&
                api.Response.Headers.CacheControl == "no-store", "safe excerpt only, no credential or browser cache");
            source.WrongRedirect = true;
            Must(await api.GitHubFailureLog(first, failure.Id, github, default) is NotFoundResult &&
                source.Downloads == 1, "deny arbitrary redirect");
            Must(await api.RevokeGitHubChecks(first, default) is NoContentResult, "revoke scope");
            Must(await db.PodGitHubChecks.AsNoTracking().AnyAsync(c => c.Id == waiting.Id && c.Status == "cancelled") &&
                await db.PodGitHubChecks.AsNoTracking().AnyAsync(c => c.Id == failure.Id && c.Delivery == "off"), "revoke cancels queue and outstanding push");
            Must(await api.GitHubFailureLog(first, failure.Id, github, default) is NotFoundResult, "revoke denies historical log");
            Must(await api.Remember(first, new("Keep instructions", "Working facts", true), default) is NoContentResult &&
                await api.Remember(second, new("", "Separate facts", false), default) is NoContentResult, "seed independent memory");
            Must(await stranger.ClearMemory(first, default) is NotFoundResult &&
                await api.ClearMemory(first, default) is NoContentResult, "only owner can clear");
            Must(await db.Pods.AsNoTracking().AnyAsync(p => p.Id == first && p.Memory == "" && p.Instructions == "Keep instructions" && p.MemoryOff) &&
                await db.Pods.AsNoTracking().AnyAsync(p => p.Id == second && p.Memory == "Separate facts"), "clear affects only this memory, not settings");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
