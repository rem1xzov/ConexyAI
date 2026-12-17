using System.Net;
using System.Security.Claims;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Service;
using ConexyAI.Service.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class PodTests
{
    internal sealed class Source : HttpMessageHandler
    {
        public int Version = 1;
        public HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            await Task.Delay(60, ct);
            var path = req.RequestUri!.PathAndQuery;
            var json = path.Contains("/releases?") ?
                $$"""[{"draft":false,"published_at":"2026-01-01","id":{{Version}},"tag_name":"v{{Version}}"}]""" :
                path.Contains("/actions/workflows/build.yml/runs?branch=main&status=completed") ?
                $$"""{"workflow_runs":[{"id":{{Version}},"head_branch":"main","status":"completed","conclusion":"failure"}]}""" :
                """{"default_branch":"main"}""";
            return new(Status) { Content = new StringContent(json) };
        }
    }

    sealed class Push : IPushService
    {
        public bool IsConfigured { get; set; } = true;
        public int Calls;
        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string,string> data, CancellationToken ct = default)
        {
            if (!data["taskId"].StartsWith("pod:") || data["body"].Contains("org/repo"))
                throw new Exception("Unsafe push or missing target");
            Interlocked.Increment(ref Calls);
            return Task.FromResult(1);
        }
    }

    public static Task Dst()
    {
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        foreach (var (start, expected) in new[] {
            (new DateTime(2026,3,8,6,30,0,DateTimeKind.Utc), 3),
            (new DateTime(2026,11,1,5,30,0,DateTimeKind.Utc), 1) })
        {
            var next = PodJobs.NextCheck(start, 60);
            if (next.Kind != DateTimeKind.Utc || next - start != TimeSpan.FromHours(1) ||
                TimeZoneInfo.ConvertTimeFromUtc(next, ny).Hour != expected ||
                TimeZoneInfo.ConvertTimeToUtc(TimeZoneInfo.ConvertTimeFromUtc(next, tokyo), tokyo) != next)
                throw new Exception("UTC interval changed across DST or timezone switch");
        }
        return Task.CompletedTask;
    }

    public static async Task Run()
    {
        var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PODS_TEST_PG")!)
            { Database = "podtest_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<DbConexy>().UseNpgsql(cs.ConnectionString).Options;
        await using var db = new DbConexy(options);
        var owner = Guid.NewGuid();
        var source = new Source();
        var push = new Push();
        using var http = new HttpClient(source);
        var github = new PodGitHub(http, new FakeUserIntegrationsService { Token = "test" });
        PodsController Api(Guid user) => new(db) { ControllerContext = new() {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test")) } } };
        static void Check(bool ok, string step) { if (!ok) throw new Exception(step); }
        async Task<bool> Replica()
        {
            await using var fresh = new DbConexy(options);
            return await new PodJobs(fresh, github, push).Process(default);
        }
        try
        {
            await db.Database.MigrateAsync();
            var api = Api(owner);
            var id = (Guid)((OkObjectResult)await api.Create(new("Test","org/repo","build.yml",1),default)).Value!;
            db.ChangeTracker.Clear();
            var other = Api(Guid.NewGuid());
            Check(await other.Run(id,Guid.NewGuid(),default) is NotFoundResult &&
                !((System.Collections.IEnumerable)((OkObjectResult)await other.List(default)).Value!).Cast<object>().Any(), "ownership");
            Check(await other.Edit(id,new("Other",12),default) is NotFoundResult, "profile ownership");
            Check(await api.Edit(id,new("Test",144),default) is BadRequestResult, "invalid avatar");
            Check(await api.Edit(id,new("Cloud",53),default) is NoContentResult &&
                await db.Pods.AnyAsync(p=>p.Id==id && p.Name=="Cloud" && p.Avatar==53), "shared avatar");
            var key = Guid.NewGuid();
            await api.Run(id,key,default);
            await api.Run(id,key,default);
            Check(await db.PodRuns.CountAsync() == 1, "manual key");
            Check((await Task.WhenAll(Replica(),Replica())).Count(x=>x) == 1, "restart and concurrent claim");
            Check((await db.PodRuns.AsNoTracking().SingleAsync()).State == "baseline","baseline");
            var jobs = new PodJobs(db,github,push);
            async Task Tick()
            {
                await db.Pods.ExecuteUpdateAsync(s=>s.SetProperty(p=>p.Next,DateTime.UtcNow.AddDays(-1)));
                await jobs.Schedule(default);
                Check(await Replica(),"catch-up");
            }
            source.Version++;
            await Tick();
            await using var second = new DbConexy(options);
            await Task.WhenAll(jobs.Deliver(default), new PodJobs(second,github,push).Deliver(default));
            await Tick();
            await jobs.Deliver(default);
            Check(push.Calls == 1 && (await db.PodRuns.SingleAsync(r=>r.State=="changed")).Events.Length == 2,"delivery");
            source.Version++;
            source.Status = HttpStatusCode.ServiceUnavailable;
            await Tick();
            source.Status = HttpStatusCode.Unauthorized;
            await db.PodRuns.ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Due,DateTime.UtcNow.AddMinutes(-1)));
            Check(await Replica() && await db.PodRuns.AnyAsync(r=>r.State=="access"),"revoked");
            source.Status = HttpStatusCode.OK;
            push.IsConfigured = false;
            await Tick();
            Check(await db.PodRuns.AnyAsync(r=>r.Delivery=="off" && r.State=="changed"),"checkpoint and disabled push");
            await api.Schedule(id,true,1,default);
            await jobs.Schedule(default);
            Check(!await Replica(),"pause");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
