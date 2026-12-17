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
    private sealed class Google : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            var json = req.RequestUri!.AbsolutePath switch
            {
                "/token" => """{"access_token":"fake-access","refresh_token":"fake-refresh"}""",
                "/v1/userinfo" => """{"email":"pod@example.org"}""",
                "/gmail/v1/users/me/messages" => """{"messages":[{"id":"one"}]}""",
                "/gmail/v1/users/me/messages/one" => """{"labelIds":["INBOX"],"snippet":"Inbox item"}""",
                "/calendar/v3/calendars/primary/events" => """{"items":[{"summary":"Calendar item"}]}""",
                "/v1/documents/abcdef12345" => """{"body":{"content":[{"paragraph":{"elements":[{"textRun":{"content":"Doc item"}}]}}]}}""",
                _ => throw new Exception("unexpected resource")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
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
        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string, string> data, CancellationToken ct = default)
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
        PodsController Api(Guid user) => new(db)
        {
            ControllerContext = new()
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test"))
                }
            }
        };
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
            var id = (Guid)((OkObjectResult)await api.Create(new("Test", "org/repo", "build.yml", 1), default)).Value!;
            db.ChangeTracker.Clear();
            var other = Api(Guid.NewGuid());
            Check(await other.Run(id, Guid.NewGuid(), default) is NotFoundResult &&
                !((System.Collections.IEnumerable)((OkObjectResult)await other.List(default)).Value!).Cast<object>().Any(), "ownership");
            Check(await other.Edit(id, new("Other", 12), default) is NotFoundResult, "profile ownership");
            Check(await api.Edit(id, new("Test", 144), default) is BadRequestResult, "invalid avatar");
            Check(await api.Edit(id, new("Cloud", 53), default) is NoContentResult &&
                await db.Pods.AnyAsync(p => p.Id == id && p.Name == "Cloud" && p.Avatar == 53), "shared avatar");
            var key = Guid.NewGuid();
            await api.Run(id, key, default);
            await api.Run(id, key, default);
            Check(await db.PodRuns.CountAsync() == 1, "manual key");
            Check((await Task.WhenAll(Replica(), Replica())).Count(x => x) == 1, "restart and concurrent claim");
            Check((await db.PodRuns.AsNoTracking().SingleAsync()).State == "baseline", "baseline");
            var jobs = new PodJobs(db, github, push);
            async Task Tick()
            {
                await db.Pods.ExecuteUpdateAsync(s => s.SetProperty(p => p.Next, DateTime.UtcNow.AddDays(-1)));
                await jobs.Schedule(default);
                Check(await Replica(), "catch-up");
            }
            source.Version++;
            await Tick();
            await using var second = new DbConexy(options);
            await Task.WhenAll(jobs.Deliver(default), new PodJobs(second, github, push).Deliver(default));
            await Tick();
            await jobs.Deliver(default);
            Check(push.Calls == 1 && (await db.PodRuns.SingleAsync(r => r.State == "changed")).Events.Length == 2, "delivery");
            source.Version++;
            source.Status = HttpStatusCode.ServiceUnavailable;
            await Tick();
            source.Status = HttpStatusCode.Unauthorized;
            await db.PodRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Due, DateTime.UtcNow.AddMinutes(-1)));
            Check(await Replica() && await db.PodRuns.AnyAsync(r => r.State == "access"), "revoked");
            source.Status = HttpStatusCode.OK;
            push.IsConfigured = false;
            await Tick();
            Check(await db.PodRuns.AnyAsync(r => r.Delivery == "off" && r.State == "changed"), "checkpoint and disabled push");
            await api.Schedule(id, true, 1, default);
            await jobs.Schedule(default);
            Check(!await Replica(), "pause");
            var person = (Guid)((OkObjectResult)await api.Personal(new("Cloud", 0), default)).Value!;
            db.ChangeTracker.Clear();
            var config = new Microsoft.Extensions.Configuration.ConfigurationManager();
            config["SECRETS_KEY"] = "local-test-key";
            var protector = new AesSecretProtector(config, Microsoft.Extensions.Logging.Abstractions.NullLogger<AesSecretProtector>.Instance);
            var llm = new ScriptedAgentLlm { AuditReply = "Reply" };
            PodAssistant Assistant(DbConexy context) => new(context, llm, new FakeSubscriptionService(), push,
                new PodSources(context, config, protector, http));
            var assistant = Assistant(db);
            Check(await other.Conversation(person, null, default) is NotFoundResult, "foreign conversation");
            Check(await api.Remember(person, new("brief", "private fact", false), default) is NoContentResult, "memory");
            Check(await api.Send(person, new(Guid.NewGuid(), "image", File: new("fake.png", "SGVsbG8=", "image/png")), default) is BadRequestResult, "spoofed image");
            var message = new PodsController.Message(Guid.NewGuid(), "Summarize", "task", null,
                new("notes.txt", Convert.ToBase64String("Hello world"u8), "text/plain"));
            Check(await other.Send(person, message, default) is NotFoundResult, "foreign send");
            Check(await api.Send(person, message, default) is AcceptedResult, "send");
            await api.Send(person, message, default);
            db.ChangeTracker.Clear();
            var work = await db.PodWork.AsNoTracking().SingleAsync();
            Check(await other.Download(person, work.Id, default) is NotFoundResult &&
                await api.Download(person, work.Id, default) is FileContentResult, "private file");
            var context = await assistant.Context(work, default);
            Check(context.Any(x => x.Text?.Contains("private fact") == true) && context.Last().Text!.Contains("Hello world"), "context");
            Check((await Task.WhenAll(assistant.Process(default), Assistant(second).Process(default))).Count(x => x) == 1, "personal claim");
            Check(await db.PodWork.AnyAsync(x => x.State == "done" && x.Answer == "Reply"), "persisted answer");
            Check(await other.Export(person, work.Id, "docx", default) is NotFoundResult &&
                await api.Export(person, work.Id, "docx", default) is FileContentResult { FileContents.Length: > 100 }, "private result export");
            var thread = Guid.NewGuid();
            await api.Send(person, new(Guid.NewGuid(), "temp", "chat", thread), default);
            var temp = await db.PodWork.AsNoTracking().SingleAsync(x => x.Thread == thread);
            Check((await assistant.Context(temp, default)).Count == 2, "no private history or memory in temporary thread");
            Check(await other.Cancel(person, temp.Id, default) is NotFoundResult, "foreign stop");
            Check(await api.Cancel(person, temp.Id, default) is NoContentResult, "stop");
            await api.ForgetThread(person, thread, default);
            Check(!await db.PodWork.AnyAsync(x => x.Thread == thread), "forget temporary chat");
            await api.SetSchedule(person, Guid.NewGuid(), new("once", DateTimeOffset.UtcNow.AddMinutes(2), "UTC", 0), default);
            await api.SetSchedule(person, Guid.NewGuid(), new("digest", DateTimeOffset.UtcNow.AddMinutes(2), "UTC", 60), default);
            db.ChangeTracker.Clear();
            await db.PodSchedules.ExecuteUpdateAsync(s => s.SetProperty(x => x.Next, DateTime.UtcNow.AddDays(-2)));
            await api.Background(person, true, default);
            await assistant.Schedule(default);
            Check(await db.PodWork.CountAsync() == 1, "paused");
            await api.Background(person, false, default);
            await Task.WhenAll(assistant.Schedule(default), Assistant(second).Schedule(default));
            Check(await db.PodWork.CountAsync(x => x.Kind == "reminder" && x.Delivery == "off") == 1 &&
                await db.PodWork.CountAsync(x => x.Kind == "summary") == 1 &&
                await db.PodSchedules.CountAsync(x => x.Next > DateTime.UtcNow) == 1, "one reminder and one catch-up");
            Check(await api.Conversation(person, null, default) is OkObjectResult, "list");
            Check(await assistant.Process(default), "summary");
            var revoked = new ConexyAI.Entity.PodGrant { PodId = person, Source = "gmail", Secret = "test", Account = "test", Resource = "INBOX" };
            db.PodGrants.Add(revoked);
            await db.SaveChangesAsync();
            await api.Send(person, new(Guid.NewGuid(), "mail", GrantId: revoked.Id), default);
            await db.PodGrants.ExecuteDeleteAsync();
            db.ChangeTracker.Clear();
            Check(await assistant.Process(default) && await db.PodWork.AnyAsync(m => m.State == "access"), "no source after revoke");
            config["PodGoogle:ClientId"] = "test";
            config["PodGoogle:ClientSecret"] = "unit-test";
            config["PodGoogle:RedirectUri"] = "https://example.org/api/pods/google/callback";
            var google = new Google();
            using var provider = new HttpClient(google);
            var sources = new PodSources(db, config, protector, provider);
            var access = new PodSourcesController(db, sources) { ControllerContext = api.ControllerContext };
            foreach (var kind in new[] { "gmail", "calendar", "docs" })
            {
                var url = await sources.Begin(person, kind, "abcdef12345", default);
                var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url!).Query)["state"].ToString();
                try { await sources.Complete(Guid.NewGuid(), state, "code", default); throw new Exception("foreign callback"); }
                catch (InvalidOperationException) { }
                await sources.Complete(owner, state, "code", default);
                var link = await db.PodGrants.AsNoTracking().SingleAsync(g => g.Source == kind);
                Check(!link.Secret.Contains("fake-refresh") && link.Account == "?pod@example.org", "review access");
                try { await sources.Read(person, link.Id, default); throw new Exception("no approval"); }
                catch (PodAccessException) { }
                Check(await access.Enable(person, link.Id, default) is NoContentResult, "approve");
                var content = await sources.Read(person, link.Id, default);
                Check(content.Contains("item") && !content.Contains("fake-access"), "limited read");
                await access.Revoke(person, link.Id, default);
                var calls = google.Calls;
                try { await sources.Read(person, link.Id, default); throw new Exception("grant revoked"); }
                catch (PodAccessException) { }
                Check(google.Calls == calls, "revoke prevents further requests");
            }
            db.ChangeTracker.Clear();
            var call = Guid.NewGuid();
            Check(await other.JoinCall(person, call, default) is NotFoundResult, "foreign call");
            Check(await api.JoinCall(person, call, default) is NoContentResult, "join");
            var phrase = new PodsController.Message(Guid.NewGuid(), "draft", "task", CallId: call);
            Check(await api.Send(person, phrase, default) is AcceptedResult, "call task");
            Check(await api.JoinCall(person, call, default) is NoContentResult, "rejoin");
            await api.Send(person, phrase, default);
            Check(await db.PodWork.CountAsync(w => w.CallId == call) == 1, "one task across reconnect");
            Check(await other.EndCall(person, call, default) is NotFoundResult, "foreign hangup");
            var spoken = new PodsController.Message(Guid.NewGuid(), "hello", CallId: call);
            await api.Send(person, spoken, default);
            Check(await api.EndCall(person, call, default) is NoContentResult, "hang up");
            Check(await api.Send(person, spoken with { Request = Guid.NewGuid() }, default) is ConflictResult, "closed call");
            Check(await api.JoinCall(person, call, default) is ConflictResult, "cannot reopen ended call");
            Check(await other.DeleteCall(person, call, default) is NotFoundResult, "foreign transcript");
            Check(await api.DeleteCall(person, call, default) is NoContentResult, "delete transcript");
            Check(await assistant.Process(default) && await db.PodWork.AnyAsync(w => w.Request == phrase.Request && w.State == "done"),
                "task survives end and transcript deletion");
            var lost = Guid.NewGuid();
            await api.JoinCall(person, lost, default);
            await db.PodWork.Where(m => m.Request == lost).ExecuteUpdateAsync(s => s.SetProperty(m => m.Lease, DateTime.UtcNow.AddSeconds(-1)));
            await assistant.Schedule(default);
            Check(await db.PodWork.AnyAsync(m => m.Request == lost && m.State == "done" && m.Finished != null), "lost heartbeat");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
