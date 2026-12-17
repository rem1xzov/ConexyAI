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

internal static class PodGitHubCheckTests
{
    private const string Repo = "example/private-repo";
    private const string Workflow = "ci.yml";
    private const string Token = "fixture-secret";

    private sealed class GitHub : HttpMessageHandler
    {
        public int Calls;
        public string Runs = """{"workflow_runs":[]}""";
        public HttpStatusCode Code = HttpStatusCode.OK;
        public bool RateLimited;
        public bool JobsUnavailable;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Check(req.Method == HttpMethod.Get && req.RequestUri?.Host == "api.github.com" &&
                req.Headers.Authorization?.Parameter == Token, "read-only authenticated GitHub request");
            var suffix = req.RequestUri!.PathAndQuery;
            const string jobPath = "/repos/" + Repo + "/actions/runs/42/jobs?filter=latest&per_page=30";
            Check(suffix == "/repos/" + Repo ||
                suffix == "/repos/" + Repo + "/actions/workflows/" + Workflow + "/runs?branch=main&per_page=1" ||
                suffix == jobPath, "only use authorized repo and workflow with no completion filter");
            if (suffix == jobPath)
                return new(JobsUnavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"jobs":[{"name":"compile","conclusion":"failure","steps":[{"name":"restore","conclusion":"success"},{"name":"build","conclusion":"failure"}]}]}"""),
                };
            await Task.Delay(20, ct);
            var response = new HttpResponseMessage(Code) {
                Content = new StringContent(suffix.Contains("/runs?", StringComparison.Ordinal)
                    ? Runs : """{"default_branch":"main"}"""),
            };
            if (RateLimited) response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            return response;
        }
    }

    private sealed class Notify : IPushService
    {
        public bool IsConfigured { get; set; } = true;
        public int Calls;
        public Guid Owner;
        public string? Target;
        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string, string> data, CancellationToken ct = default)
        {
            Check(data.Values.All(v => !v.Contains(Repo) && !v.Contains(Token)), "private repository/token not sent to push");
            Owner = userId;
            Target = data["taskId"];
            Interlocked.Increment(ref Calls);
            return Task.FromResult(1);
        }
    }

    private static void Check(bool success, string step)
    {
        if (!success) throw new Exception(step);
    }

    public static async Task Run()
    {
        var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PODS_TEST_PG")!)
            { Database = "podgithub_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<DbConexy>().UseNpgsql(cs.ConnectionString).Options;
        await using var db = new DbConexy(options);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var config = new ConfigurationManager();
        config["SECRETS_KEY"] = "pod-github-test-key-no-production";
        var crypto = new AesSecretProtector(config, NullLogger<AesSecretProtector>.Instance);
        IUserIntegrationsService Integrations(DbConexy context) => new UserIntegrationsService(context, crypto);
        var creds = Integrations(db);
        var admission = new PodGitHubCheckAdmission(db, creds);
        var source = new GitHub();
        using var http = new HttpClient(source);
        var notify = new Notify();
        PodGitHubCheckJobs Jobs(DbConexy context) => new(context, new PodGitHub(http, Integrations(context)), notify, Integrations(context));
        var api = Api(db, owner);
        var stranger = Api(db, other);
        var request = new PodsController.GitHubCheckRequest(Repo, Workflow, 1);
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
            db.Users.AddRange(new[] { owner, other }.Select(id => new User
            {
                Id = id, Email = id.ToString("N") + "@pods.test", EmailConfirmed = true, SubscriptionTier = SubscriptionTier.Max,
            }));
            await db.SaveChangesAsync();
            var id = (Guid)((OkObjectResult)await api.Create(new("Release", Repo, Workflow, 1), default)).Value!;
            var person = (Guid)((OkObjectResult)await api.Personal(new("Personal", 0), default)).Value!;
            db.ChangeTracker.Clear();
            var job = Jobs(db);
            Check(await api.ScheduleGitHubCheck(person, Guid.NewGuid(), request, admission, default) is UnprocessableEntityObjectResult,
                "personal Pod cannot expand scope");
            Check(await stranger.GitHubChecks(id, creds, default) is NotFoundResult &&
                await stranger.ScheduleGitHubCheck(id, Guid.NewGuid(), request, admission, default) is NotFoundResult, "owner only");
            Check(await api.ScheduleGitHubCheck(id, Guid.NewGuid(), request, admission, default) is UnprocessableEntityObjectResult,
                "owner needs server-side GitHub connection");
            await creds.SaveGitHubTokenAsync(owner, Token);
            Check(await api.ScheduleGitHubCheck(id, Guid.NewGuid(), request with { Repo = "other/repo" }, admission, default) is BadRequestResult &&
                await api.ScheduleGitHubCheck(id, Guid.NewGuid(), request with { Workflow = "../other.yml" }, admission, default) is BadRequestResult &&
                await api.ScheduleGitHubCheck(id, Guid.NewGuid(), request with { Workflow = "unbound.yml" }, admission, default) is BadRequestResult &&
                await api.ScheduleGitHubCheck(id, Guid.NewGuid(), request with { DelayMinutes = 0 }, admission, default) is BadRequestResult,
                "no scope expansion, path traversal or invalid delay");

            async Task<Guid> Enqueue()
            {
                var key = Guid.NewGuid();
                Check(await api.ScheduleGitHubCheck(id, key, request, admission, default) is AcceptedResult, "schedule");
                return key;
            }
            Task Arm(Guid key) => db.PodGitHubChecks.Where(c => c.PodId == id && c.Id == key)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Due, DateTime.UtcNow.AddSeconds(-1)));
            Task<PodGitHubCheck> Read(Guid key) => db.PodGitHubChecks.AsNoTracking().SingleAsync(c => c.PodId == id && c.Id == key);
            async Task<bool> ProcessReplica()
            {
                await using var ctx = new DbConexy(options);
                return await Jobs(ctx).Process(default);
            }
            async Task DeliverReplica()
            {
                await using var ctx = new DbConexy(options);
                await Jobs(ctx).Deliver(default);
            }

            var failed = await Enqueue();
            Check(await api.ScheduleGitHubCheck(id, failed, request, admission, default) is AcceptedResult &&
                await db.PodGitHubChecks.CountAsync() == 1, "idempotent repeat");
            Check(await api.ScheduleGitHubCheck(id, Guid.NewGuid(), request, admission, default) is ConflictObjectResult,
                "one pending check per Pod");
            Check(!await job.Process(default) && source.Calls == 0, "no GitHub read before due");
            await Arm(failed);
            source.Runs = """{"workflow_runs":[{"id":42,"head_branch":"main","status":"completed","conclusion":"failure","html_url":"https://unrelated.invalid/unsafe"}]}""";
            Check((await Task.WhenAll(ProcessReplica(), ProcessReplica())).Count(x => x) == 1 && source.Calls == 3,
                "restart/reconnect and two worker replicas produce only one check");
            var failedRow = await Read(failed);
            Check(failedRow is { Status: "failed", Delivery: "pending", CheckedAt: not null } &&
                failedRow.RunUrl == $"https://github.com/{Repo}/actions/runs/42" && failedRow.FailureDetail == "compile / build",
                "verified failure, optional job/step metadata and known GitHub link");
            await Task.WhenAll(DeliverReplica(), DeliverReplica());
            await job.Deliver(default);
            Check(notify.Calls == 1 && notify.Owner == owner && notify.Target == $"pod:{id}:{failed}:github-checks" &&
                (await Read(failed)).Delivery == "sent", "replicas deliver one owner-only alert to persistent GitHub check");
            using (var json = JsonDocument.Parse(JsonSerializer.Serialize(
                ((OkObjectResult)await api.GitHubChecks(id, creds, default)).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
            {
                var view = json.RootElement;
                Check(view.GetProperty("connected").GetBoolean() &&
                    view.GetProperty("checks")[0].GetProperty("runUrl").GetString() == failedRow.RunUrl &&
                    view.GetProperty("checks")[0].GetProperty("failureDetail").GetString() == "compile / build",
                    "authenticated inspection includes actionable direct link");
            }
            Check(await api.CancelGitHubCheck(id, failed, default) is ConflictResult, "cannot cancel completed check");

            var failedWithoutDetails = await Enqueue();
            await Arm(failedWithoutDetails);
            source.JobsUnavailable = true;
            notify.IsConfigured = false;
            Check(await job.Process(default) && (await Read(failedWithoutDetails)) is { Status: "failed", FailureDetail: null, Delivery: "off", RunUrl: not null },
                "unavailable job metadata does not hide verified failure");
            notify.IsConfigured = true;
            source.JobsUnavailable = false;

            foreach (var (response, expected) in new[]
            {
                ("""{"workflow_runs":[{"id":43,"head_branch":"main","status":"completed","conclusion":"success"}]}""", "success"),
                ("""{"workflow_runs":[{"id":44,"head_branch":"main","status":"in_progress","conclusion":null},{"id":42,"head_branch":"main","status":"completed","conclusion":"failure"}]}""", "in_progress"),
                ("""{"workflow_runs":[]}""", "no_run"),
                ("""{"workflow_runs":[{"id":45,"head_branch":"main","status":"completed","conclusion":"cancelled"}]}""", "other"),
                ("""{"workflow_runs":[{"id":46,"head_branch":"other","status":"completed","conclusion":"failure"}]}""", "unavailable"),
                ("""{"workflow_runs":[{"id":0,"head_branch":"main","status":"completed","conclusion":"failure"}]}""", "unavailable"),
                ("""{"unexpected":"payload"}""", "unavailable"),
            })
            {
                source.Runs = response;
                var key = await Enqueue();
                await Arm(key);
                Check(await job.Process(default) && (await Read(key)).Status == expected, "persisted " + expected);
                await job.Deliver(default);
                Check((await Read(key)).Delivery == null && notify.Calls == 1, "no alert for " + expected);
            }

            var cancelled = await Enqueue();
            Check(await stranger.CancelGitHubCheck(id, cancelled, default) is NotFoundResult &&
                await api.CancelGitHubCheck(id, cancelled, default) is NoContentResult, "owner cancellation");
            var before = source.Calls;
            await Arm(cancelled);
            Check(!await job.Process(default) && (await Read(cancelled)).Status == "cancelled" && source.Calls == before,
                "cancelled check survives and never reads GitHub");

            var revoked = await Enqueue();
            await Arm(revoked);
            await creds.ClearGitHubTokenAsync(owner);
            Check(await job.Process(default) && (await Read(revoked)).Status == "access" && source.Calls == before, "revocation blocks network");
            await creds.SaveGitHubTokenAsync(owner, Token);

            var limited = await Enqueue();
            await Arm(limited);
            source.Code = HttpStatusCode.Forbidden;
            source.RateLimited = true;
            Check(await job.Process(default) && (await Read(limited)).Status == "unavailable", "GitHub rate limit is not a failure or revocation");

            var paused = await Enqueue();
            await Arm(paused);
            await api.Background(id, true, default);
            Check(!await job.Process(default) && (await Read(paused)).Status == "queued", "background pause holds pending check");
            await api.Background(id, false, default);
            before = source.Calls;
            await db.Pods.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Workflow, "rebound.yml"));
            Check(await job.Process(default) && (await Read(paused)).Status == "unavailable" && source.Calls == before,
                "changed binding does not read the previous or new workflow");
            Check(notify.Calls == 1 && !await db.PodWork.AnyAsync(), "no extra alert, chat, shell, or AI job");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
