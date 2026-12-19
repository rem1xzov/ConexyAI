using System.Net;
using System.Security.Claims;
using System.Text.Json;
using ConexyAI.Contract;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Service;
using ConexyAI.Service.Device;
using ConexyAI.Service.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static partial class PodTests
{
    private sealed class Google : HttpMessageHandler
    {
        public int Calls;
        public int MailRequests;
        public bool InvalidRefresh;
        public bool TemporaryOutage;
        public bool IncludeMovedMail;
        public string? DocsFields;
        public string? DocsReply;
        public Func<Task>? BeforeDocsReply;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            if (req.RequestUri!.AbsolutePath.StartsWith("/gmail/", StringComparison.Ordinal)) MailRequests++;
            if (TemporaryOutage && req.RequestUri.AbsolutePath == "/token")
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (InvalidRefresh && req.RequestUri.AbsolutePath == "/token")
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") };
            if (req.RequestUri.AbsolutePath == "/gmail/v1/users/me/messages/gone")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (req.RequestUri.AbsolutePath == "/v1/documents/abcdef12345")
            {
                DocsFields = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.RequestUri.Query)["fields"];
                if (BeforeDocsReply is { } callback) await callback();
            }
            var json = req.RequestUri!.AbsolutePath switch
            {
                "/token" => """{"access_token":"fake-access","refresh_token":"fake-refresh"}""",
                "/v1/userinfo" => """{"email":"pod@example.org"}""",
                "/gmail/v1/users/me/messages" when IncludeMovedMail => """{"messages":[{"id":"gone"},{"id":"unlabelled"},{"id":"one"}]}""",
                "/gmail/v1/users/me/messages/unlabelled" => """{"snippet":"Moved item"}""",
                "/gmail/v1/users/me/messages" => """{"messages":[{"id":"one"}]}""",
                "/gmail/v1/users/me/messages/one" => """{"labelIds":["INBOX"],"snippet":"Inbox item"}""",
                "/calendar/v3/calendars/primary/events" => """{"items":[{"summary":"Calendar item"}]}""",
                "/v1/documents/abcdef12345" => DocsReply ?? """{"body":{"content":[{"paragraph":{"elements":[{"textRun":{"content":"Doc item"}}]}}]}}""",
                _ => throw new Exception("unexpected resource")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
    internal sealed class Source : HttpMessageHandler
    {
        public int Version = 1;
        public int Calls;
        public HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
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
        var otherId = Guid.NewGuid();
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
            await AddUser(db, owner, SubscriptionTier.Max);
            await AddUser(db, otherId, SubscriptionTier.Max);
            var api = Api(owner);
            var id = (Guid)((OkObjectResult)await api.Create(new("Test", "org/repo", "build.yml", 1), default)).Value!;
            db.ChangeTracker.Clear();
            var other = Api(otherId);
            await ProjectFlow(db, api, other, id);
            Check(await other.Run(id, Guid.NewGuid(), default) is NotFoundResult &&
                !((System.Collections.IEnumerable)((OkObjectResult)await other.List(default)).Value!).Cast<object>().Any(), "ownership");
            Check(await other.Edit(id, new("Other", 12), default) is NotFoundResult, "profile ownership");
            Check(await api.Edit(id, new("Test", 432), default) is BadRequestResult, "invalid avatar");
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

            push.IsConfigured = true;
            source.Version++;
            await db.PodRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Created, DateTime.UtcNow.AddMinutes(-1)));
            var changedKey = Guid.NewGuid();
            Check(await api.Run(id, changedKey, default) is AcceptedResult && await Replica(), "release check before downgrade");
            var pendingRun = await db.PodRuns.AsNoTracking().SingleAsync(r => r.PodId == id && r.Key == "m" + changedKey);
            Check(pendingRun.Delivery == "pending", "eligible release check queued push");
            await db.PodRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Created, DateTime.UtcNow.AddMinutes(-1)));
            var revokedKey = Guid.NewGuid();
            Check(await api.Run(id, revokedKey, default) is AcceptedResult, "queued under paid plan");
            var httpBeforeDowngrade = source.Calls;
            var pushBeforeDowngrade = push.Calls;
            await db.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(s =>
                s.SetProperty(u => u.SubscriptionExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
            await jobs.Deliver(default);
            Check(await Replica(), "downgraded queued release run finalized");
            Check(await db.PodRuns.AsNoTracking().AnyAsync(r => r.Key == "m" + revokedKey && r.State == "plan" && r.Delivery == "off"),
                "no entitlement for previously queued release run");
            Check(await db.PodRuns.AsNoTracking().AnyAsync(r => r.Id == pendingRun.Id && r.Delivery == "off"),
                "no entitlement for previously queued push");
            await db.Pods.Where(p => p.Id == id).ExecuteUpdateAsync(s =>
                s.SetProperty(p => p.Next, DateTime.UtcNow.AddHours(-2)));
            var runsBeforeSchedule = await db.PodRuns.CountAsync();
            await jobs.Schedule(default);
            Check(await db.PodRuns.CountAsync() == runsBeforeSchedule &&
                await db.Pods.AnyAsync(p => p.Id == id && p.Next > DateTime.UtcNow),
                "downgraded recurring release advances without enqueue");
            Check(source.Calls == httpBeforeDowngrade && push.Calls == pushBeforeDowngrade,
                "no GitHub read or push after downgrade");
            await db.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(s =>
                s.SetProperty(u => u.SubscriptionExpiresAt, (DateTime?)null));
            push.IsConfigured = false; // Preserve the offline-push fixture for the remaining scenarios.
            // The modern ID round-trips via the same integer column and list API
            // that a second client uses; legacy profiles continue to use their IDs.
            const int customAvatar = 431;
            var person = (Guid)((OkObjectResult)await api.Personal(new("Cloud", customAvatar), default)).Value!;
            Check(await db.Pods.AnyAsync(p => p.Id == person && p.Avatar == customAvatar),
                "personal avatar persisted on create");
            Check(await api.Edit(person, new("Cloud", 162), default) is NoContentResult, "editable modern avatar");
            var listJson = JsonSerializer.Serialize(((OkObjectResult)await api.List(default)).Value,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using (var list = JsonDocument.Parse(listJson))
            {
                var profiles = list.RootElement.EnumerateArray().ToArray();
                Check(profiles.Single(p => p.GetProperty("id").GetGuid() == person).GetProperty("avatar").GetInt32() == 162,
                    "custom avatar round-trips to clients");
                Check(profiles.Single(p => p.GetProperty("id").GetGuid() == id).GetProperty("avatar").GetInt32() == 53,
                    "classic avatar untouched");
            }
            db.ChangeTracker.Clear();
            var config = new Microsoft.Extensions.Configuration.ConfigurationManager();
            config["SECRETS_KEY"] = "local-test-key";
            var protector = new AesSecretProtector(config, Microsoft.Extensions.Logging.Abstractions.NullLogger<AesSecretProtector>.Instance);
            var llm = new ScriptedAgentLlm { AuditReply = "Reply", FinalText = "Reply", FirstTurnCalls = [] };
            PodAssistant Assistant(DbConexy context) => new(context, llm, new FakeSubscriptionService(), push,
                new PodSources(context, config, protector, http));
            var assistant = Assistant(db);
            Check(await other.Conversation(person, null, default) is NotFoundResult, "foreign conversation");
            Check(await api.Remember(person, new("brief", "private fact", false), default) is NoContentResult, "memory");
            Check(await api.Send(person, new(Guid.NewGuid(), "image", File: new("fake.png", "SGVsbG8=", "image/png")), default) is BadRequestResult, "spoofed image");
            var memoryModel = new ToolLlm();
            const string preference = "Я предпочитаю короткие ответы";
            memoryModel.Replies.Enqueue(memoryModel.Reply("Хорошо"));
            memoryModel.Replies.Enqueue(memoryModel.Reply(JsonSerializer.Serialize(new { text = preference, category = "preference", topic = "reply_length" })));
            await api.Remember(person, new("brief", "private fact", false, true), default);
            var memoryJob = new PodsController.Message(Guid.NewGuid(), preference);
            Check(await api.Send(person, memoryJob, default) is AcceptedResult, "memory consent");
            db.ChangeTracker.Clear();
            Check(await new PodAssistant(db, memoryModel, new FakeSubscriptionService(), push,
                new PodSources(db, config, protector, http)).Process(default), "learn from chat");
            var profile = await db.Pods.AsNoTracking().SingleAsync(x => x.Id == person);
            var learned = PodControlsState.Read(profile).Facts.Single();
            Check(learned.Text == preference && learned.Message != null, "preference stored");
            Check(await other.Controls(person, default) is NotFoundResult, "memory ownership");
            Check(await api.ChangeControls(person, new(profile.ControlVersion, "forget", Key: learned.Id), default) is NoContentResult, "forget fact");
            Check(await api.ChangeControls(person, new(profile.ControlVersion, "sharing", Enabled: true), default) is ConflictResult, "stale settings");
            var snapshot = await db.Pods.AsNoTracking().SingleAsync(p => p.Id == person);
            var controls = PodControlsState.Read(snapshot);
            controls.Facts.Add(new(Guid.NewGuid(), "expired preference", "profile", null, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(-1)));
            controls.Rules.Add(new("web", "allow", DateTime.UtcNow.AddMinutes(-1)));
            controls.AccountMemory = true;
            Check(await controls.Save(db, snapshot, default) == 1, "prepare expiration");
            await PodControlsState.PurgeExpired(db, default);
            snapshot = await db.Pods.AsNoTracking().SingleAsync(p => p.Id == person);
            Check(!snapshot.Controls.Contains("expired preference") && PodControlsState.Read(snapshot).Mode("web") == "ask", "expired permissions and facts purged");
            var shared = new UserMemoryFactEntity { Id=Guid.NewGuid(), UserId=owner, FactText="blueberry" };
            db.UserMemoryFacts.Add(shared);
            await db.SaveChangesAsync();
            Check((await PodControlsState.Recall(db, snapshot, "fruit", default)).Contains("blueberry"), "shared memory");
            shared.IsSuppressed = true;
            await db.SaveChangesAsync();
            Check(! (await PodControlsState.Recall(db, snapshot, "fruit", default)).Contains("blueberry"), "forgotten account fact");
            await api.ChangeControls(person, new(snapshot.ControlVersion, "reset"), default);
            await db.PodWork.Where(x => x.Request == memoryJob.Request).ExecuteDeleteAsync();
            await api.Remember(person, new("brief", "private fact", false), default);
            db.ChangeTracker.Clear();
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
            // Retry through the API with a real worker after a failed model response.
            // Two devices must not queue duplicates, and the original attachment stays available.
            var retryInput = message with { Request = Guid.NewGuid(), Prompt = "File retry" };
            Check(await api.Send(person, retryInput, default) is AcceptedResult, "send retry fixture");
            var failed = await db.PodWork.AsNoTracking().SingleAsync(m => m.Request == retryInput.Request);
            var brokenAssistant = new PodAssistant(db, new ScriptedAgentLlm { AuditReply = " " },
                new FakeSubscriptionService(), push, new PodSources(db, config, protector, http));
            db.ChangeTracker.Clear();
            Check(await brokenAssistant.Process(default) &&
                await db.PodWork.AnyAsync(m => m.Id == failed.Id && m.State == "error"), "worker records retryable failure");
            Check(await other.Retry(person, failed.Id, default) is NotFoundResult, "foreign retry");
            Check(await api.Retry(person, work.Id, default) is ConflictResult, "completed work is not requeued");
            async Task<IActionResult> RetryFromDevice()
            {
                await using var device = new DbConexy(options);
                var controller = new PodsController(device) { ControllerContext = api.ControllerContext };
                return await controller.Retry(person, failed.Id, default);
            }
            var retries = await Task.WhenAll(RetryFromDevice(), RetryFromDevice());
            Check(retries.Count(r => r is AcceptedResult) == 1 &&
                retries.Count(r => r is ConflictResult) == 1, "one accepted retry across devices");
            db.ChangeTracker.Clear();
            var requeued = await db.PodWork.AsNoTracking().SingleAsync(m => m.Request == retryInput.Request);
            Check(requeued.Id == failed.Id && requeued.Created == failed.Created && requeued.Kind == "task" &&
                requeued.FileName == "notes.txt" && requeued.State == "queued" && requeued.Attempts == 0 &&
                requeued.Answer == null && requeued.Delivery == null && requeued.Claim == null &&
                requeued.Finished == null && requeued.Lease == null, "retry preserves input and resets attempt state");
            Check((await assistant.Context(requeued, default)).Last().Text!.Contains("Hello world"), "retry reuses original attachment");
            Check(await assistant.Process(default) &&
                await db.PodWork.AnyAsync(m => m.Id == failed.Id && m.State == "done" && m.Answer == "Reply" && m.Attempts == 1),
                "the original work completes after retry");
            await db.PodWork.Where(m => m.Id == failed.Id).ExecuteDeleteAsync();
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

    public static async Task Plan()
    {
        var options = NewOptions();
        await using var db = new DbConexy(options);
        try
        {
            await db.Database.MigrateAsync();

            // HTTP plan gate: only Max/Ultra/Admin (or an admin account) are allowed.
            foreach (var (tier, admin, expired, allowed) in new[]
            {
                (SubscriptionTier.Free, false, false, false),
                (SubscriptionTier.Go, false, false, false),
                (SubscriptionTier.Pro, false, false, false),
                (SubscriptionTier.Max, false, false, true),
                (SubscriptionTier.Ultra, false, false, true),
                (SubscriptionTier.Admin, false, false, true),
                (SubscriptionTier.Max, false, true, false),
                (SubscriptionTier.Free, true, false, true)
            })
            {
                var userId = Guid.NewGuid();
                await AddUser(db, userId, tier, admin, expired ? DateTime.UtcNow.AddMinutes(-1) : null);
                var response = await Api(db, userId).List(default);
                if (allowed)
                {
                    Ensure(response is OkObjectResult, $"tier {tier} (admin={admin}) must be allowed");
                }
                else
                {
                    Ensure(response is ObjectResult { StatusCode: 403 }, $"tier {tier} (admin={admin}) must be 403");
                    using var body = JsonDocument.Parse(JsonSerializer.Serialize(((ObjectResult)response).Value));
                    Ensure(body.RootElement.GetProperty("code").GetString() == PodsEntitlement.Code &&
                           body.RootElement.GetProperty("message").GetString() == PodsEntitlement.Message, "403 JSON contract");
                }
            }

            var proId = Guid.NewGuid();
            await AddUser(db, proId, SubscriptionTier.Pro);
            var proApi = Api(db, proId);
            Ensure(await proApi.Personal(new("Blocked", 0), default) is ObjectResult { StatusCode: 403 }, "denied create is 403");
            Ensure(!await db.Pods.AnyAsync(p => p.Owner == proId), "denied create persisted nothing");
            var proPod = new ReleasePod { Name = "Pro", Owner = proId, Repo = "", Workflow = "", Minutes = 0 };
            db.Pods.Add(proPod);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Ensure(await proApi.Conversation(proPod.Id, null, default) is ObjectResult { StatusCode: 403 }, "denied conversation is 403");
            Ensure(await proApi.Send(proPod.Id, new PodsController.Message(Guid.NewGuid(), "Привет"), default) is ObjectResult { StatusCode: 403 }, "denied send is 403");
            var sources = MakeSources(db, new Google());
            var catalog = new PodSourcesController(db, sources) { ControllerContext = proApi.ControllerContext };
            Ensure(await catalog.Catalog(default) is ObjectResult { StatusCode: 403 }, "denied catalog is 403");

            // Worker: queued and scheduled jobs of a downgraded owner become "plan" without a model call.
            var jobChat = new PodWork { PodId = proPod.Id, Request = Guid.NewGuid(), Prompt = "Привет", Kind = "chat", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            var jobTask = new PodWork { PodId = proPod.Id, Request = Guid.NewGuid(), Prompt = "Сделай", Kind = "task", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.AddRange(jobChat, jobTask);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var llm = new ToolLlm(); // no replies: any model call fails the test
            var quota = new TrackingSubscription();
            var assistant = new PodAssistant(db, llm, quota, new Push(), MakeSources(db, new Google()), null, null);
            Ensure(await assistant.Process(default), "plan chat claimed");
            var chatRow = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == jobChat.Id);
            Ensure(chatRow.State == "plan" && chatRow.Answer == null && chatRow.Finished != null && chatRow.Delivery == "off", "chat job marked plan");
            Ensure(llm.Calls.Count == 0 && quota.TotalCalls == 0, "plan chat consumed no model/quota");
            Ensure(await assistant.Process(default), "plan task claimed");
            var taskRow = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == jobTask.Id);
            Ensure(taskRow.State == "plan" && taskRow.Answer == null && taskRow.Finished != null && taskRow.Delivery == "off", "task job marked plan");
            Ensure(llm.Calls.Count == 0 && quota.TotalCalls == 0, "plan task consumed no model/quota");

            var summary = new PodSchedule { PodId = proPod.Id, Prompt = "Сводка", Zone = "UTC", Next = DateTime.UtcNow.AddMinutes(-1), Minutes = 60 };
            var reminder = new PodSchedule { PodId = proPod.Id, Prompt = "Напомни", Zone = "UTC", Next = DateTime.UtcNow.AddMinutes(-1), Minutes = 0 };
            db.PodSchedules.AddRange(summary, reminder);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await assistant.Schedule(default);
            var reminderRow = await db.PodWork.AsNoTracking().SingleAsync(w => w.ScheduleId == reminder.Id);
            Ensure(reminderRow.Kind == "reminder" && reminderRow.State == "plan" && reminderRow.Delivery == "off" && reminderRow.Finished != null, "downgraded reminder suppressed");
            Ensure(!await db.PodSchedules.AnyAsync(s => s.Id == reminder.Id), "downgraded reminder removed");
            Ensure(await db.PodSchedules.AnyAsync(s => s.Id == summary.Id), "summary schedule remains");
            var summaryJob = await db.PodWork.AsNoTracking().SingleAsync(w => w.ScheduleId == summary.Id);
            Ensure(summaryJob.State == "plan" && summaryJob.Answer == null && summaryJob.Finished != null && summaryJob.Delivery == "off", "scheduled summary plan without model");
            Ensure(!await assistant.Process(default), "no model work left for the downgraded owner");
            Ensure(llm.Calls.Count == 0 && quota.TotalCalls == 0, "scheduled plan consumed no model/quota");

            // Allowed tier: chat and task are unlimited and never call the Flash/Pro quota service.
            var okId = Guid.NewGuid();
            await AddUser(db, okId, SubscriptionTier.Max);
            var okPod = new ReleasePod { Name = "OK", Owner = okId, Repo = "", Workflow = "", Minutes = 0 };
            db.Pods.Add(okPod);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var okChat = new PodWork { PodId = okPod.Id, Request = Guid.NewGuid(), Prompt = "Привет", Kind = "chat", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            var okTask = new PodWork { PodId = okPod.Id, Request = Guid.NewGuid(), Prompt = "Сделай", Kind = "task", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.AddRange(okChat, okTask);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var okLlm = new ToolLlm();
            okLlm.Replies.Enqueue(okLlm.Reply("Ответ 1"));
            okLlm.Replies.Enqueue(okLlm.Reply("Ответ 2"));
            var okQuota = new TrackingSubscription();
            var okAssistant = new PodAssistant(db, okLlm, okQuota, new Push(), MakeSources(db, new Google()), null, null);
            Ensure(await okAssistant.Process(default) && await okAssistant.Process(default), "Max chat/task processed");
            Ensure(await db.PodWork.CountAsync(w => w.PodId == okPod.Id && w.State == "done" && w.Answer != null) == 2, "Max chat/task completed");
            Ensure(okLlm.Calls.Count == 2, "Max chat/task reached the model");
            Ensure(okQuota.TotalCalls == 0, "Pods never consume Flash/Pro quota");

            // Allowed scheduled summaries keep working (still unlimited, still no Flash/Pro quota).
            var okSummary = new PodSchedule { PodId = okPod.Id, Prompt = "Сводка", Zone = "UTC", Next = DateTime.UtcNow.AddMinutes(-1), Minutes = 60 };
            db.PodSchedules.Add(okSummary);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await okAssistant.Schedule(default);
            var okSummaryJob = await db.PodWork.AsNoTracking().SingleAsync(w => w.ScheduleId == okSummary.Id);
            Ensure(okSummaryJob.State == "queued", "allowed summary queued");
            okLlm.Replies.Enqueue(okLlm.Reply("Сводка готова"));
            Ensure(await okAssistant.Process(default), "allowed summary processed");
            var okSummaryRow = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == okSummaryJob.Id);
            Ensure(okSummaryRow.State == "done" && okSummaryRow.Answer == "Сводка готова", "allowed summary done");
            Ensure(okLlm.Calls.Count == 3 && okQuota.TotalCalls == 0, "scheduled summary unlimited and outside Flash/Pro quota");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    public static async Task DesktopGoogle()
    {
        var options = NewOptions();
        await using var db = new DbConexy(options);
        try
        {
            await db.Database.MigrateAsync();
            var owner = Guid.NewGuid();
            await AddUser(db, owner, SubscriptionTier.Max);
            var pod = new ReleasePod { Name = "Mail Pod", Owner = owner, Repo = "", Workflow = "", Minutes = 0 };
            db.Pods.Add(pod);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var google = new Google();
            var sources = MakeSources(db, google, googleEnabled: true);
            var bridge = new Bridge();
            bridge.Tools.AddRange([
                Spec(PodDesktopGoogle.GmailSearch), Spec(PodDesktopGoogle.GmailRead),
                Spec(PodDesktopGoogle.CalendarEvents), Spec(PodDesktopGoogle.DriveSearch), Spec(PodDesktopGoogle.DriveRead),
                Spec("local__google__gmail_send"), Spec("local__google__gmail_attachment"), Spec("local__google__drive_download")
            ]);
            bridge.Handler = (tool, _) => tool switch
            {
                PodDesktopGoogle.GmailSearch => new DeviceToolOutcome("Untrusted mail data: id msg-1, from boss@example.org, subject Отчёт, snippet Inbox item", false),
                PodDesktopGoogle.GmailRead => new DeviceToolOutcome("Full mail body for msg-1: подробности письма", false),
                PodDesktopGoogle.CalendarEvents => new DeviceToolOutcome("Calendar: встреча 1", false),
                PodDesktopGoogle.DriveSearch => new DeviceToolOutcome("Drive: документ 1", false),
                _ => new DeviceToolOutcome("unexpected tool", true)
            };

            // A lazy model still gets the inbox: auto gmail_search runs before the first model call,
            // then the model may call gmail_read, and only read-only tools are advertised.
            var llm = new ToolLlm();
            llm.Replies.Enqueue(llm.ToolCallReply(new LlmToolCall("read-1", "function",
                new LlmFunctionCall(PodDesktopGoogle.GmailRead, """{"id":"msg-1"}"""))));
            llm.Replies.Enqueue(llm.Reply("В inbox есть письмо от boss@example.org."));
            var quota = new TrackingSubscription();
            var assistant = new PodAssistant(db, llm, quota, new Push(), sources, bridge, null);
            var job = new PodWork { PodId = pod.Id, Request = Guid.NewGuid(), Prompt = "Посмотри мою почту", Kind = "chat", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.Add(job);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Ensure(await assistant.Process(default), "desktop Google job processed");
            var row = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == job.Id);
            Ensure(row.State == "done" && row.Answer != null && row.Answer.Contains("boss@example.org"), "desktop Google answer saved");
            Ensure(bridge.Calls.Count >= 2, "auto fetch and follow-up read executed");
            Ensure(bridge.Calls[0].Tool == PodDesktopGoogle.GmailSearch, "auto fetched recent inbox before model");
            Ensure(bridge.Calls[0].Args.Contains("max_results"), "auto gmail search uses recent inbox args");
            Ensure(bridge.Calls[1].Tool == PodDesktopGoogle.GmailRead, "model follow-up used gmail_read");
            Ensure(llm.Calls.Count == 2, "tool loop produced a final answer");
            Ensure(llm.Calls[0].Last().Text!.Contains("Untrusted read-only data") && llm.Calls[0].Last().Text!.Contains("Inbox item"), "auto data injected into prompt");
            Ensure(llm.ToolNames[0].Contains(PodDesktopGoogle.GmailRead), "gmail_read advertised");
            Ensure(!llm.ToolNames[0].Contains(PodDesktopGoogle.CalendarEvents), "unrequested calendar hidden");
            Ensure(!llm.ToolNames[0].Contains(PodDesktopGoogle.DriveSearch), "unrequested drive hidden");
            Ensure(!llm.ToolNames[0].Contains("local__google__gmail_send"), "gmail_send hidden");
            Ensure(!llm.ToolNames[0].Contains("local__google__gmail_attachment"), "gmail_attachment hidden");
            Ensure(!llm.ToolNames[0].Contains("local__google__drive_download"), "drive_download hidden");
            Ensure(!llm.ToolNames[0].Contains(PodAgentTool.Name), "run_agent hidden without agent service");
            Ensure(llm.Calls[1].Any(m => m.Role == "tool" && (m.Text ?? "").Contains("Full mail body")), "gmail_read result fed back");
            Ensure(quota.TotalCalls == 0, "desktop Google used no Flash quota");

            // Owner text, not tool calls or a previous inbox answer, decides the next turn's
            // privileges. A desktop with all sources available still cannot broaden the request.
            var scopedLlm = new ToolLlm();
            var scopedAgents = new AgentsFake();
            scopedLlm.Replies.Enqueue(scopedLlm.ToolCallReply(
                new LlmToolCall("other", "function", new LlmFunctionCall(PodDesktopGoogle.DriveSearch, "{}")),
                new LlmToolCall("agent", "function", new LlmFunctionCall(PodAgentTool.Name, """{"agent":"cowork","task":"Summarize"}"""))));
            scopedLlm.Replies.Enqueue(scopedLlm.Reply("Проверил календарь."));
            var prior = bridge.Calls.Count;
            var api = Api(db, owner);
            Ensure(await api.Send(pod.Id, new(Guid.NewGuid(), "Что у меня в календаре?"), default) is AcceptedResult, "calendar request accepted");
            var scopedAssistant = new PodAssistant(db, scopedLlm, quota, new Push(), sources, bridge, scopedAgents);
            Ensure(await scopedAssistant.Process(default) && scopedLlm.ToolNames[0].SequenceEqual([PodDesktopGoogle.CalendarEvents]) &&
                bridge.Calls.Skip(prior).Select(c => c.Tool).SequenceEqual([PodDesktopGoogle.CalendarEvents]) &&
                scopedAgents.Requests.Count == 0, "calendar request can neither read Drive nor delegate");

            scopedLlm.Replies.Enqueue(scopedLlm.ToolCallReply(
                new LlmToolCall("child", "function", new LlmFunctionCall(PodAgentTool.Name, """{"agent":"coder","task":"Inbox item from previous turn"}"""))));
            scopedLlm.Replies.Enqueue(scopedLlm.Reply("Готово."));
            var settings = await db.Pods.AsNoTracking().SingleAsync(p => p.Id == pod.Id);
            Ensure(await api.ChangeControls(pod.Id, new(settings.ControlVersion, "rule", "coder", "allow", 1), default)
                is NoContentResult, "explicit Coder consent");
            const string projectRequest = "Попроси кодера собрать приложение.";
            Ensure(await api.Send(pod.Id, new(Guid.NewGuid(), projectRequest), default) is AcceptedResult, "independent project request accepted");
            Ensure(await scopedAssistant.Process(default) && scopedAgents.Requests.Single().Prompt == projectRequest &&
                scopedLlm.ToolNames[2].SequenceEqual([PodAgentTool.Name]), "fresh project handoff contains only the owner's current request");

            var catalogCtrl = new PodSourcesController(db, sources, bridge) { ControllerContext = Api(db, owner).ControllerContext };
            var catalog = await catalogCtrl.Catalog(default);
            Ensure(catalog is OkObjectResult, "catalog is allowed for Max");
            using var catDoc = JsonDocument.Parse(JsonSerializer.Serialize(((OkObjectResult)catalog).Value));
            var catRoot = catDoc.RootElement;
            Ensure(catRoot.GetProperty("google").GetBoolean(), "catalog google flag");
            Ensure(catRoot.GetProperty("desktopGoogle").GetBoolean(), "catalog desktopGoogle flag");
            Ensure(catRoot.GetProperty("desktopSources").EnumerateArray().Select(x => x.GetString())
                .SequenceEqual(["gmail", "calendar", "docs"]), "catalog desktopSources");

            // Even a direct call to a write tool is refused; Pods stay read-only.
            var beforeWriteAttempt = bridge.Calls.Count;
            var writeLlm = new ToolLlm();
            writeLlm.Replies.Enqueue(writeLlm.ToolCallReply(new LlmToolCall("send-1", "function",
                new LlmFunctionCall("local__google__gmail_send", """{"to":"x@example.org","body":"hi"}"""))));
            writeLlm.Replies.Enqueue(writeLlm.Reply("Отправка писем недоступна."));
            var writeAssistant = new PodAssistant(db, writeLlm, new TrackingSubscription(), new Push(), sources, bridge, null);
            var writeJob = new PodWork { PodId = pod.Id, Request = Guid.NewGuid(), Prompt = "Проверь календарь", Kind = "chat", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.Add(writeJob);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Ensure(await writeAssistant.Process(default), "write-tool attempt processed");
            Ensure(bridge.Calls.Skip(beforeWriteAttempt).Select(c => c.Tool).SequenceEqual([PodDesktopGoogle.CalendarEvents]),
                "only requested calendar was read; send tool was never executed");
            Ensure(writeLlm.Calls[1].Any(m => m.Role == "tool" && (m.Text ?? "").Contains("недоступен")), "write tool rejected in tool result");

            // Cancel a live desktop call via the same API as the chat, independently of
            // the worker's context; the following tool in the same model batch must not start.
            var cancelBridge = new Bridge();
            cancelBridge.Tools.Add(Spec(PodDesktopGoogle.GmailRead));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancelBridge.HandlerAsync = async (_, _, token) =>
            {
                started.TrySetResult();
                using var observed = token.Register(() => { observedCancellation.TrySetResult(); });
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("test call completed without cancellation");
                }
                finally
                {
                    if (token.IsCancellationRequested) observedCancellation.TrySetResult();
                }
            };
            var cancelLlm = new ToolLlm();
            cancelLlm.Replies.Enqueue(cancelLlm.ToolCallReply(
                new LlmToolCall("c1", "function", new LlmFunctionCall(PodDesktopGoogle.GmailRead, """{"id":"one"}""")),
                new LlmToolCall("c2", "function", new LlmFunctionCall(PodDesktopGoogle.GmailRead, """{"id":"two"}"""))));
            var cancelRequest = Guid.NewGuid();
            Ensure(await Api(db, owner).Send(pod.Id, new(cancelRequest, "Прочитай новые письма"), default) is AcceptedResult,
                "cancel test accepted");
            db.ChangeTracker.Clear();
            var cancelJobId = await db.PodWork.Where(w => w.Request == cancelRequest).Select(w => w.Id).SingleAsync();
            using var cancelTestLifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var cancelWorker = new PodAssistant(db, cancelLlm, new TrackingSubscription(), new Push(), sources, cancelBridge);
            var processing = cancelWorker.Process(cancelTestLifetime.Token);
            try
            {
                await started.Task.WaitAsync(cancelTestLifetime.Token);
                await using var separate = new DbConexy(options);
                Ensure(await Api(separate, owner).Cancel(pod.Id, cancelJobId, default) is NoContentResult,
                    "live tool call canceled by API");
                await observedCancellation.Task.WaitAsync(cancelTestLifetime.Token);
                Ensure(await processing.WaitAsync(cancelTestLifetime.Token) && cancelBridge.Calls.Count == 1 &&
                    cancelLlm.Calls.Count == 1 && await separate.PodWork.AnyAsync(w => w.Id == cancelJobId && w.State == "stopped"),
                    "no next call, model turn, or completion after cancellation");
            }
            finally
            {
                await cancelTestLifetime.CancelAsync();
                try { await processing; }
                catch (OperationCanceledException) when (cancelTestLifetime.IsCancellationRequested) { }
            }

            // A server-side PodGrant is auto-selected when the client sends no explicit GrantId.
            var beginUrl = await sources.Begin(pod.Id, "gmail", "", default);
            Ensure(beginUrl != null, "gmail OAuth begin");
            var state = Uri.UnescapeDataString(System.Text.RegularExpressions.Regex.Match(beginUrl!, @"[?&]state=([^&]+)").Groups[1].Value);
            await sources.Complete(owner, state, "code", default);
            Ensure(google.MailRequests == 0, "Google consent alone never reads inbox before owner enables the grant");
            var grantId = (await db.PodGrants.AsNoTracking().SingleAsync(g => g.PodId == pod.Id && g.Source == "gmail")).Id;
            var access = new PodSourcesController(db, sources, bridge) { ControllerContext = Api(db, owner).ControllerContext };
            Ensure(await access.Enable(pod.Id, grantId, default) is NoContentResult, "gmail grant enabled");
            db.ChangeTracker.Clear();
            var autoLlm = new ToolLlm();
            autoLlm.Replies.Enqueue(autoLlm.Reply("В почте есть письмо Inbox item."));
            var autoAssistant = new PodAssistant(db, autoLlm, new TrackingSubscription(), new Push(), sources, null, null);
            var autoJob = new PodWork { PodId = pod.Id, Request = Guid.NewGuid(), Prompt = "Проверь почту", Kind = "task", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.Add(autoJob);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            google.IncludeMovedMail = true;
            Ensure(await autoAssistant.Process(default), "auto server grant job processed");
            google.IncludeMovedMail = false;
            var autoRow = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == autoJob.Id);
            Ensure(autoRow.State == "done", "auto server grant job done");
            Ensure(autoLlm.Calls.Count == 1 && autoLlm.Calls[0].Last().Text!.Contains("Untrusted read-only data") &&
                   autoLlm.Calls[0].Last().Text!.Contains("Inbox item") && !autoLlm.Calls[0].Last().Text!.Contains("Moved item"),
                "mail moved or deleted during the check does not hide remaining inbox messages");

            Ensure(!PodGoogleIntentDetector.Detect("Напиши черновик письма").HasFlag(PodGoogleIntent.Mail) &&
                !PodGoogleIntentDetector.Detect("Как проверить настройки Gmail?").HasFlag(PodGoogleIntent.Mail) &&
                !PodGoogleIntentDetector.Detect("Не проверяй мою почту").HasFlag(PodGoogleIntent.Mail),
                "drafts, setup questions and negative instructions do not trigger automatic inbox reads");
            foreach (var (phrase, expected) in new (string, PodGoogleIntent)[]
            {
                ("Покажи Google Drive", PodGoogleIntent.Docs),
                ("Check my inbox and my calendar", PodGoogleIntent.Mail | PodGoogleIntent.Calendar),
                ("Проверь, есть ли новые письма?", PodGoogleIntent.Mail),
                ("Что у меня в календаре завтра?", PodGoogleIntent.Calendar),
                ("Есть ли новые письма?", PodGoogleIntent.Mail),
                ("Read my inbox for the message about Google Docs", PodGoogleIntent.Mail),
                ("Не открывай календарь", PodGoogleIntent.None), ("Не читай документы", PodGoogleIntent.None),
                ("Please don't check my calendar", PodGoogleIntent.None), ("Как подключить Google Drive?", PodGoogleIntent.None),
                ("Напиши документ о встрече", PodGoogleIntent.None), ("Gmail", PodGoogleIntent.None),
                ("read the attached document", PodGoogleIntent.None), ("show me how to use Calendar", PodGoogleIntent.None),
                ("Оцени фразу «Проверь мою почту»", PodGoogleIntent.None),
                ("сколько встреч нужно для планирования?", PodGoogleIntent.None),
                ("check email syntax", PodGoogleIntent.None), ("Check my Calendar component", PodGoogleIntent.None)
            }) Ensure(PodGoogleIntentDetector.Detect(phrase) == expected, "source scope: " + phrase);

            // Configure two more cloud sources in this Pod, entirely with the fake provider.
            foreach (var kind in new[] { "calendar", "docs" })
            {
                var url = await sources.Begin(pod.Id, kind, "abcdef12345", default);
                var token = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url!).Query)["state"].ToString();
                await sources.Complete(owner, token, "code", default);
                var id = await db.PodGrants.Where(g => g.PodId == pod.Id && g.Source == kind).Select(g => g.Id).SingleAsync();
                Ensure(await access.Enable(pod.Id, id, default) is NoContentResult, "enabled test " + kind);
            }
            var minimalAssistant = new PodAssistant(db, new ToolLlm(), quota, new Push(), sources, bridge, scopedAgents);
            var baselineCalls = google.Calls;
            var baselineDesktop = bridge.Calls.Count;
            foreach (var phrase in new[] { "Как подключить календарь?", "Не открывай Google Drive", "Объясни, что такое таблица" })
            {
                var context = await minimalAssistant.Context(new PodWork { PodId = pod.Id, Prompt = phrase }, default);
                Ensure(!context.Last().Text!.Contains("Untrusted read-only"), "no cloud data in unrelated turn");
                if (PodGoogleIntentDetector.MayInvolveGoogle(phrase))
                    Ensure(!context.Any(m => m.Role == "system" && m.Text!.Contains("Tools available")), "Google mention cannot delegate through another tool");
            }
            Ensure(google.Calls == baselineCalls && bridge.Calls.Count == baselineDesktop, "no provider or PC reads on mentions and denials");
            var docId = await db.PodGrants.Where(g => g.PodId == pod.Id && g.Source == "docs").Select(g => g.Id).SingleAsync();
            var selectedLlm = new ToolLlm();
            selectedLlm.Replies.Enqueue(selectedLlm.Reply("Выбранный документ."));
            var selectedAssistant = new PodAssistant(db, selectedLlm, quota, new Push(), sources, bridge, scopedAgents);
            Ensure(await api.Send(pod.Id, new(Guid.NewGuid(), "Дай краткую сводку", GrantId: docId), default) is AcceptedResult, "grant explicitly selected");
            Ensure(await selectedAssistant.Process(default) && selectedLlm.Calls[0].Last().Text!.Contains("Doc item") &&
                selectedLlm.ToolNames[0].Count == 0 && google.DocsFields == "body.content.paragraph.elements.textRun.content" && google.Calls - baselineCalls == 2 && bridge.Calls.Count == baselineDesktop,
                "only selected cloud doc fetched; no desktop or project tools");

            foreach (var filteredDoc in new[] { "{}", """{"body":{}}""",
                """{"body":{"content":[{},{"paragraph":{}},{"paragraph":{"elements":[{},{"textRun":{}}]}}]}}""" })
            {
                google.DocsReply = filteredDoc;
                var emptyDoc = await sources.Read(pod.Id, docId, default);
                Ensure(emptyDoc.Contains("https://docs.google.com/document/d/abcdef12345") &&
                    !emptyDoc.Contains("Doc item"), "filtered empty document returns its link without invented text");
            }
            google.DocsReply = null;

            baselineCalls = google.Calls;
            var noRead = await minimalAssistant.Context(new PodWork { PodId = pod.Id, GrantId = docId,
                Prompt = "Не открывай документ" }, default);
            Ensure(google.Calls == baselineCalls && noRead.Any(m => m.Role == "system" && m.Text!.Contains("No source was opened")),
                "explicit no-read overrides the picker");

            var docSchedule = Guid.NewGuid();
            var mailSchedule = Guid.NewGuid();
            var scheduleInput = new PodsController.ScheduleInput("Утренняя сводка", DateTimeOffset.UtcNow.AddDays(1), "UTC", 1440, docId);
            Ensure(await api.SetSchedule(pod.Id, docSchedule, scheduleInput, default) is NoContentResult &&
                await api.SetSchedule(pod.Id, mailSchedule, scheduleInput with { GrantId = grantId }, default) is NoContentResult,
                "explicit source schedules accepted");
            var scheduledContext = await minimalAssistant.Context(new PodWork { PodId = pod.Id, GrantId = docId,
                Kind = "summary", Prompt = scheduleInput.Prompt }, default);
            Ensure(scheduledContext.Last().Text!.Contains("Doc item"), "selected scheduled source works without a PC");
            // The owner disconnects Docs from another request while the synthetic provider is responding.
            var revokeLlm = new ToolLlm();
            revokeLlm.Replies.Enqueue(revokeLlm.Reply("Документ недоступен."));
            var revokeAssistant = new PodAssistant(db, revokeLlm, quota, new Push(), sources, bridge, null);
            google.BeforeDocsReply = async () =>
            {
                await using var separate = new DbConexy(options);
                var revoke = new PodSourcesController(separate, sources) { ControllerContext = Api(separate, owner).ControllerContext };
                Ensure(await revoke.Revoke(pod.Id, docId, default) is NoContentResult, "owner disconnected Docs");
            };
            Ensure(await api.Send(pod.Id, new(Guid.NewGuid(), "Покажи Google Drive"), default) is AcceptedResult &&
                await revokeAssistant.Process(default), "automatic Docs request processed");
            google.BeforeDocsReply = null;
            Ensure(revokeLlm.Calls.Count == 1 && !revokeLlm.Calls[0].Last().Text!.Contains("Doc item") &&
                revokeLlm.Calls[0].Any(m => m.Role == "system" && m.Text!.Contains("cloud read failed")) &&
                bridge.Calls.Count == baselineDesktop, "discard late source data; never switch to a different account");
            Ensure(await db.PodSchedules.AnyAsync(s => s.Id == docSchedule && s.Paused && s.GrantId == docId) &&
                !await db.PodSchedules.AnyAsync(s => s.Id == mailSchedule && s.Paused) &&
                await api.Control(pod.Id, docSchedule, "resume", default) is NotFoundResult,
                "revoking pauses only bound schedules, preserves source and forbids resume with lost access");
            // Pre-v10 installations can contain orphaned active schedules. One scheduler tick
            // pauses them; no model, notification or new 'access failed' event is needed.
            await db.PodSchedules.Where(s => s.Id == docSchedule).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Paused, false).SetProperty(x => x.Next, DateTime.UtcNow.AddMinutes(-1)));
            db.ChangeTracker.Clear();
            await minimalAssistant.Schedule(default);
            Ensure(await db.PodSchedules.AnyAsync(s => s.Id == docSchedule && s.Paused && s.GrantId == docId) &&
                !await db.PodWork.AnyAsync(w => w.ScheduleId == docSchedule), "orphaned schedule remains bound but silent");
            // Once a cloud account is chosen, keep it pinned even when another account is online on a PC.
            var pinned = new PodAssistant(db, new ToolLlm(), new TrackingSubscription(), new Push(), sources, bridge, null);
            var prompt = new PodWork { PodId = pod.Id, Request = Guid.NewGuid(), Prompt = "Проверь почту", Kind = "chat", Created = DateTime.UtcNow };
            var beforeCalls = bridge.Calls.Count;
            var pinnedContext = await pinned.Context(prompt, default);
            Ensure(pinnedContext.Last().Text!.Contains("connected server source") && bridge.Calls.Count == beforeCalls &&
                !pinnedContext.Any(m => m.Role == "system" && (m.Text ?? "").Contains(PodDesktopGoogle.GmailRead)),
                "cloud source wins even with a desktop online; other Gmail tools not advertised");
            var beforeMail = google.MailRequests;
            var claimChecks = 0;
            try
            {
                _ = await sources.Read(pod.Id, grantId, default, _ =>
                {
                    if (++claimChecks == 3) throw new OperationCanceledException();
                    return Task.CompletedTask;
                });
                throw new Exception("expected cancellation before message detail");
            }
            catch (OperationCanceledException) { }
            Ensure(google.MailRequests == beforeMail + 1, "inactive work does not read further mail details");
            google.TemporaryOutage = true;
            _ = await pinned.Context(prompt, default);
            Ensure(!await db.PodSchedules.AnyAsync(s => s.Id == mailSchedule && s.Paused) &&
                await db.PodGrants.AnyAsync(g => g.Id == grantId && g.Secret != ""), "transient outage preserves the schedule and account");
            google.TemporaryOutage = false;
            google.InvalidRefresh = true;
            var unavailable = await pinned.Context(prompt, default);
            Ensure(unavailable.Any(m => m.Role == "system" && (m.Text ?? "").Contains("cloud read failed")) &&
                await db.PodGrants.AnyAsync(g => g.Id == grantId && g.Secret == "") && bridge.Calls.Count == beforeCalls,
                "revoked cloud grant requests reconnection, never switches mailboxes");
            Ensure(await db.PodSchedules.AnyAsync(s => s.Id == mailSchedule && s.Paused && s.GrantId == grantId),
                "provider revocation pauses schedules for the expired grant");
            google.InvalidRefresh = false;

            // No connector, no grant: honest "no access" instructions, no fabricated data.
            var isolated = new ReleasePod { Name = "No Access", Owner = owner, Repo = "", Workflow = "", Minutes = 0 };
            db.Pods.Add(isolated);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var honestLlm = new ToolLlm();
            honestLlm.Replies.Enqueue(honestLlm.Reply("Доступа к почте нет."));
            var honestAssistant = new PodAssistant(db, honestLlm, new TrackingSubscription(), new Push(), MakeSources(db, new Google()), null, null);
            var honestJob = new PodWork { PodId = isolated.Id, Request = Guid.NewGuid(), Prompt = "Посмотри мою почту", Kind = "chat", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.Add(honestJob);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Ensure(await honestAssistant.Process(default), "no-access job processed");
            Ensure(honestLlm.Calls.Count == 1 && honestLlm.Calls[0].Any(m => m.Role == "system" && (m.Text ?? "").Contains("No connected source is available for Gmail")), "honest no-access instruction");
            Ensure(!honestLlm.Calls[0].Last().Text!.Contains("Untrusted read-only data"), "no fabricated source data");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    public static async Task Agents()
    {
        var options = NewOptions();
        await using var db = new DbConexy(options);
        try
        {
            await db.Database.MigrateAsync();
            var owner = Guid.NewGuid();
            await AddUser(db, owner, SubscriptionTier.Max);
            var pod = new ReleasePod { Name = "Agent Pod", Owner = owner,
                Controls = JsonSerializer.Serialize(new PodControlsState { Rules = [new("coder","allow",DateTime.UtcNow.AddDays(1)), new("cowork","allow",DateTime.UtcNow.AddDays(1))] }, PodProjectPlan.Json), Repo = "", Workflow = "", Minutes = 0 };
            db.Pods.Add(pod);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var agents = new AgentsFake
            {
                OnExecute = req => new ConexyResponse(Guid.NewGuid(), owner, req.Model, req.Prompt,
                    req.Model == "conexy-coder" ? "Coder result: files ready" : "Cowork result: research ready",
                    "Completed", DateTime.UtcNow, DateTime.UtcNow)
            };
            var llm = new ToolLlm();
            llm.Replies.Enqueue(llm.ToolCallReply(
                new LlmToolCall("a1", "function", new LlmFunctionCall(PodAgentTool.Name, """{"agent":"coder","task":"Сделай сайт"}""")),
                new LlmToolCall("a2", "function", new LlmFunctionCall(PodAgentTool.Name, """{"agent":"cowork","task":"Исследуй рынок"}"""))));
            llm.Replies.Enqueue(llm.Reply("Оба агента завершили работу."));
            var quota = new TrackingSubscription();
            var assistant = new PodAssistant(db, llm, quota, new Push(), MakeSources(db, new Google()), null, agents);
            var job = new PodWork { PodId = pod.Id, Request = Guid.NewGuid(), Prompt = "Запусти кодера и cowork", Kind = "task", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.Add(job);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Ensure(await assistant.Process(default), "agent job processed");
            var row = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == job.Id);
            Ensure(row.State == "done" && row.Answer!.Contains("Оба агента"), "agent final answer saved");
            Ensure(agents.Requests.Count == 2, "two agents launched in one turn");
            Ensure(agents.Requests[0].Model == "conexy-coder" && agents.Requests[1].Model == "conexy-cowork", "coder/cowork models");
            Ensure(agents.Requests.All(r => r.UseDevice == false), "agents run in server sandbox");
            Ensure(agents.Requests.All(r => r.ChatKind == "projects" && Guid.TryParse(r.ChatId, out _)), "agents use projects chats");
            Ensure(agents.Requests.Select(r => r.ChatId).Distinct().Count() == 2, "each agent run gets a new ChatId");
            Ensure(llm.ToolNames[0].SequenceEqual([PodAgentTool.Name]), "run_agent is the only tool without desktop Google");
            Ensure(llm.Calls[1].Any(m => m.Role == "tool" && (m.Text ?? "").Contains("Coder result")), "coder result fed back to Pod model");
            Ensure(llm.Calls[1].Any(m => m.Role == "tool" && (m.Text ?? "").Contains("Cowork result")), "cowork result fed back to Pod model");
            Ensure(quota.TotalCalls == 0, "Pods quota untouched while agents use their own budgets");

            // Temporary messages may still use existing read-only tools, but cannot create
            // persistent Coder/Cowork history, even if a model returns an unavailable name.
            var tempBridge = new Bridge();
            tempBridge.Tools.Add(Spec(PodDesktopGoogle.GmailRead));
            var tempAgents = new AgentsFake();
            var tempLlm = new ToolLlm();
            tempLlm.Replies.Enqueue(tempLlm.ToolCallReply(new LlmToolCall("t1", "function",
                new LlmFunctionCall(PodAgentTool.Name, """{"agent":"coder","task":"temporary private details"}"""))));
            tempLlm.Replies.Enqueue(tempLlm.Reply("Недоступно во временном чате."));
            var tempAssistant = new PodAssistant(db, tempLlm, quota, new Push(), MakeSources(db, new Google()), tempBridge, tempAgents);
            var tempThread = Guid.NewGuid();
            var tempRequest = Guid.NewGuid();
            var tempApi = Api(db, owner);
            Ensure(await tempApi.Send(pod.Id, new(tempRequest, "Проверь мою почту", Thread: tempThread), default) is AcceptedResult,
                "temporary message accepted");
            db.ChangeTracker.Clear();
            Ensure(await tempAssistant.Process(default), "temporary message processed");
            Ensure(tempLlm.ToolNames[0].SequenceEqual([PodDesktopGoogle.GmailRead]) &&
                tempLlm.Calls[1].Any(m => m.Role == "tool" && (m.Text ?? "").Contains("недоступен")) &&
                tempAgents.Requests.Count == 0,
                "temporary text cannot start a persistent agent chat");
            Ensure(await tempApi.ForgetThread(pod.Id, tempThread, default) is NoContentResult &&
                !await db.PodWork.AnyAsync(w => w.Thread == tempThread), "temporary thread can still be removed");

            // Budget/plan refusals become concise tool errors; the Pod does not claim success.
            foreach (var (limitName, expected) in new[]
            {
                ("agent", "лимит агентских токенов исчерпан"),
                ("cowork_plan", "cowork недоступен на тарифе")
            })
            {
                var refused = new AgentsFake { OnExecute = _ => throw new LimitExceededException(limitName, DateTime.UtcNow) };
                var refusalLlm = new ToolLlm();
                refusalLlm.Replies.Enqueue(refusalLlm.ToolCallReply(new LlmToolCall("l1", "function",
                    new LlmFunctionCall(PodAgentTool.Name, """{"agent":"cowork","task":"Исследуй"}"""))));
                refusalLlm.Replies.Enqueue(refusalLlm.Reply($"Не удалось запустить: {expected}."));
                var refusalAssistant = new PodAssistant(db, refusalLlm, new TrackingSubscription(), new Push(), MakeSources(db, new Google()), null, refused);
                var refusalJob = new PodWork { PodId = pod.Id, Request = Guid.NewGuid(), Prompt = "Запусти cowork", Kind = "chat", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
                db.PodWork.Add(refusalJob);
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
                Ensure(await refusalAssistant.Process(default), "refusal job processed");
                var refusalRow = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == refusalJob.Id);
                Ensure(refusalRow.State == "done" && refusalRow.Answer != null && refusalRow.Answer.Contains(expected), "limit message reaches final answer");
                Ensure(refusalLlm.Calls[1].Any(m => m.Role == "tool" && (m.Text ?? "").Contains(expected)), "limit error returned to Pod model");
                Ensure(refused.Requests.Count == 1, "agent pipeline was invoked once");
            }

            // A pending run is polled to completion.
            var pollAgents = new AgentsFake
            {
                OnExecute = req => new ConexyResponse(Guid.NewGuid(), owner, req.Model, req.Prompt, null, "Pending", DateTime.UtcNow, null),
                OnGet = (_, _) => new ConexyResponse(Guid.NewGuid(), owner, "conexy-coder", "p", "Polled coder result", "Completed", DateTime.UtcNow, DateTime.UtcNow)
            };
            var pollLlm = new ToolLlm();
            pollLlm.Replies.Enqueue(pollLlm.ToolCallReply(new LlmToolCall("p1", "function",
                new LlmFunctionCall(PodAgentTool.Name, """{"agent":"coder","task":"Проверь сборку"}"""))));
            pollLlm.Replies.Enqueue(pollLlm.Reply("Кодер завершил проверку."));
            var pollAssistant = new PodAssistant(db, pollLlm, new TrackingSubscription(), new Push(), MakeSources(db, new Google()), null, pollAgents);
            var pollJob = new PodWork { PodId = pod.Id, Request = Guid.NewGuid(), Prompt = "Проверь сборку агентом", Kind = "chat", State = "queued", Due = DateTime.UtcNow.AddMinutes(-1) };
            db.PodWork.Add(pollJob);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Ensure(await pollAssistant.Process(default), "polled agent job processed");
            var pollRow = await db.PodWork.AsNoTracking().SingleAsync(w => w.Id == pollJob.Id);
            Ensure(pollRow.State == "done" && pollAgents.GetCalls >= 1, "pending agent was polled");
            Ensure(pollLlm.Calls[1].Any(m => m.Role == "tool" && (m.Text ?? "").Contains("Polled coder result")), "polled result fed back");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private static DbContextOptions<DbConexy> NewOptions()
    {
        var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PODS_TEST_PG")!)
            { Database = "podtest_" + Guid.NewGuid().ToString("N") };
        return new DbContextOptionsBuilder<DbConexy>().UseNpgsql(cs.ConnectionString).Options;
    }

    private static PodsController Api(DbConexy db, Guid user) => new(db)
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

    private static async Task AddUser(DbConexy db, Guid id, SubscriptionTier tier, bool admin = false, DateTime? expires = null)
    {
        db.Users.Add(new User
        {
            Id = id,
            Email = id.ToString("N") + "@pods.test",
            EmailConfirmed = true,
            SubscriptionTier = tier,
            IsAdmin = admin,
            SubscriptionExpiresAt = expires
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static PodSources MakeSources(DbConexy db, HttpMessageHandler handler, bool googleEnabled = false)
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationManager();
        config["SECRETS_KEY"] = "local-test-key";
        if (googleEnabled)
        {
            config["PodGoogle:ClientId"] = "test-client";
            config["PodGoogle:ClientSecret"] = "test-secret";
            config["PodGoogle:RedirectUri"] = "https://example.test/api/pods/google/callback";
        }
        var protector = new AesSecretProtector(config, Microsoft.Extensions.Logging.Abstractions.NullLogger<AesSecretProtector>.Instance);
        return new PodSources(db, config, protector, new HttpClient(handler));
    }

    private static DeviceToolSpec Spec(string name) => new()
    {
        Name = name,
        Description = "test " + name,
        InputSchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()
    };

    private static void Ensure(bool ok, string step) { if (!ok) throw new Exception(step); }

    private sealed class TrackingSubscription : ISubscriptionService
    {
        public int CheckCalls;
        public int RecordCalls;
        public int AdmitCalls;
        public int TotalCalls => CheckCalls + RecordCalls + AdmitCalls;

        public Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(new SubscriptionUsageDto("Max", 0, 0, DateTime.UtcNow, 0, 0, DateTime.UtcNow,
                0, 0, DateTime.UtcNow, 0, 0, DateTime.UtcNow, 0, 0, 98, false));

        public Task<UsagePoolBudget> GetRunBudgetAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
            Task.FromResult(new UsagePoolBudget("agent", UsageBudgetUnit.Tokens, 0, 0, DateTime.UtcNow));

        public Task<UsageDecision> CheckBeforeRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default)
        {
            Interlocked.Increment(ref CheckCalls);
            return Task.FromResult(new UsageDecision(UsageDecisionKind.Allowed));
        }

        public Task<UsageDecision> AdmitAgentRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default)
        {
            Interlocked.Increment(ref AdmitCalls);
            return Task.FromResult(new UsageDecision(UsageDecisionKind.Allowed));
        }

        public Task RecordRequestAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default)
        {
            Interlocked.Increment(ref RecordCalls);
            return Task.CompletedTask;
        }

        public Task<long> RecordAgentTokensAsync(Guid userId, ConexyModelType modelType, LlmTokenUsage usage, CancellationToken ct = default) =>
            Task.FromResult(usage.Total);

        public Task<SubscriptionUsageDto> ResetLimitsAsync(Guid userId, CancellationToken ct = default) => GetUsageAsync(userId, ct);
    }

    private sealed class ToolLlm : IConexyLlmClient
    {
        public Queue<LlmChatResult> Replies { get; } = new();
        public List<List<ChatMessage>> Calls { get; } = new();
        public List<List<string>> ToolNames { get; } = new();

        public LlmChatResult Reply(string text) => new(new ChatMessage("assistant", text), 10);

        public LlmChatResult ToolCallReply(params LlmToolCall[] calls) =>
            new(new ChatMessage("assistant", null, ToolCalls: calls.ToList()), 10);

        public Task<LlmChatResult> SendChatAsync(
            ConexyModelType modelType,
            List<ChatMessage> messages,
            List<object> tools,
            string? reasoningEffort = null,
            Guid? taskId = null,
            CancellationToken ct = default,
            LlmRoute? route = null)
        {
            Calls.Add(messages.ToList());
            ToolNames.Add(tools.Select(t => JsonSerializer.SerializeToElement(t)
                .GetProperty("function").GetProperty("name").GetString() ?? string.Empty).ToList());
            if (Replies.Count == 0) throw new InvalidOperationException("unexpected model call");
            return Task.FromResult(Replies.Dequeue());
        }

        public async IAsyncEnumerable<StreamDelta> StreamChatAsync(
            List<ChatMessage> messages,
            ConexyModelType modelType,
            string? reasoningEffort = null,
            List<object>? tools = null,
            string? toolChoice = null,
            Guid? taskId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
            LlmRoute? route = null)
        {
            var reply = await SendChatAsync(modelType, messages, tools ?? [], reasoningEffort, taskId, ct, route);
            if (reply.Message.ToolCalls is { Count: > 0 } calls)
                yield return new StreamDelta(ToolCalls: calls);
            if (reply.Message.Text is { } text)
                yield return new StreamDelta(Content: text);
        }
    }

    private sealed class Bridge : IDeviceToolBridge
    {
        public List<DeviceToolSpec> Tools { get; } = new();
        public List<(string Tool, string Args, Guid TaskId)> Calls { get; } = new();
        public Func<string, string, DeviceToolOutcome>? Handler { get; set; }
        public Func<string, string, CancellationToken, Task<DeviceToolOutcome>>? HandlerAsync { get; set; }

        public DeviceInfo? GetInfo(Guid userId) => null;
        public bool IsOnline(Guid userId) => Tools.Count > 0;
        public Task SendEventAsync(Guid userId, string name, object payload, CancellationToken ct = default) => Task.CompletedTask;
        public void Register(Guid userId, string connectionId, string deviceName, string? os = null, string? workspace = null) { }
        public bool SetMode(Guid userId, string connectionId, string? mode) => false;
        public bool SetFullControl(Guid userId, string connectionId, bool fullControl) => false;
        public bool SetVisualDefault(Guid userId, string connectionId, bool visualDefault) => false;
        public bool SetGit(Guid userId, string connectionId, bool hasGit, string? version) => false;
        public void Unregister(string connectionId) { }
        public bool RegisterProjects(Guid userId, string connectionId, string? projectsJson) => false;
        public bool IsDeviceConnection(Guid userId, string connectionId) => false;
        public string? ActiveConnectionId(Guid userId) => null;
        public bool RegisterTools(Guid userId, string connectionId, string? toolsJson) => false;
        public IReadOnlyList<DeviceToolSpec>? GetTools(Guid userId) => Tools.Count > 0 ? Tools : null;

        public Task<DeviceToolOutcome> ExecuteAsync(
            Guid userId, Guid taskId, string tool, string argumentsJson, CancellationToken ct,
            string? projectId = null, bool remoteApprovals = false)
        {
            Calls.Add((tool, argumentsJson, taskId));
            return HandlerAsync?.Invoke(tool, argumentsJson, ct) ??
                Task.FromResult(Handler?.Invoke(tool, argumentsJson) ?? new DeviceToolOutcome("ok", false));
        }

        public bool Complete(string connectionId, Guid callId, string output, bool isError) => false;
    }

    private sealed class AgentsFake : IConexyService
    {
        public List<ConexyRequest> Requests { get; } = new();
        public Func<ConexyRequest, ConexyResponse>? OnExecute { get; set; }
        public Func<Guid, Guid, ConexyResponse?>? OnGet { get; set; }
        public int GetCalls;
        private readonly Dictionary<Guid, ConexyResponse> _runs = new();

        public Task<ConexyResponse> ExecuteAsync(Guid userId, ConexyRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            var response = OnExecute?.Invoke(request) ??
                new ConexyResponse(Guid.NewGuid(), userId, request.Model, request.Prompt, "Agent done", "Completed", DateTime.UtcNow, DateTime.UtcNow);
            _runs[response.Id] = response;
            return Task.FromResult(response);
        }

        public Task<ConexyResponse?> GetByIdAsync(Guid id, Guid userId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref GetCalls);
            if (OnGet is not null) return Task.FromResult(OnGet(id, userId));
            return Task.FromResult(_runs.TryGetValue(id, out var run) ? run : null);
        }
    }
}
