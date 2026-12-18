using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using ConexyAI.Contract;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Auth;
using ConexyAI.Service.Phone;
using ConexyAI.Service.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// PHONE_AGENT: добавлено 2026-10-29 — мост телефона, подтверждения, каталог инструментов, REST-контроллер, push.
internal static class PhoneAgentTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("phone: registration is sanitized, online/foreground follow the connection", RegistrationAsync);
        TestRegistry.Add("phone: a result from another connection is rejected, the right one completes the call", ResultOwnershipAsync);
        TestRegistry.Add("phone: offline, dropped connection, bad arguments and timeout give clear errors", OfflineAsync);
        TestRegistry.Add("phone: WaitForOnline wakes on registration", WaitForOnlineAsync);
        TestRegistry.Add("phone: removed remote controls never dispatch to a current or stale client", RetiredDispatchAsync);
        TestRegistry.Add("phone: an obsolete remote confirmation cannot pin a widget or authorize a PC", RetiredDecisionsAsync);
        TestRegistry.Add("phone: a background phone cannot receive preview requests", NoBackgroundPreviewAsync);
        TestRegistry.Add("phone: arbitrary client results are not passed to the model", WidgetResultAsync);
        TestRegistry.Add("phone tools: only the bounded local widget schema is advertised", CatalogAsync);
        TestRegistry.Add("phone tools: widget arguments refuse unknown fields, duplicates and over-limit text", ArgumentsAsync);
        TestRegistry.Add("phone tools: image output is parsed and bounded", ImageOutputAsync);
        TestRegistry.Add("phone notifier: phone_needed after the wait, completed only in background", NotifierAsync);
        TestRegistry.Add("mobile: push tokens are deduplicated and capped per user", TokensAsync);
        TestRegistry.Add("mobile: action decision maps to 200/409/404 and validates input", ActionEndpointAsync);
        TestRegistry.Add("push: FCM assertion is a valid RS256 JWT, UNREGISTERED is detected", FcmHelpersAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static PhoneToolBridge NewBridge(RecordingHubContext? hub = null, Func<string, TimeSpan>? timeout = null) =>
        new(hub ?? new RecordingHubContext(), NullLogger<PhoneToolBridge>.Instance, timeout);

    private const string Info = """{"widgetProtocol":1}""";
    private const string Widget = PhoneToolCatalog.Preview;
    private const string Args = """{"title":"Test","body":"Note"}""";

    private static Task RegistrationAsync()
    {
        var bridge = NewBridge();
        var user = Guid.NewGuid();
        foreach (var invalid in new[] { "{}", """{"model":"Old phone"}""", """{"widgetProtocol":0}""",
            """{"widgetProtocol":1,"permissions":{"photos":"granted"}}""", """{"widgetProtocol":1,"widgetProtocol":2}""",
            "null", """{"widgetProtocol":"1"}""" })
            Assert(!bridge.Register(user, "legacy", invalid) && !bridge.IsOnline(user), "only the explicit widget capability can register");
        Assert(bridge.Register(user, "c1", Info) && bridge.GetInfo(user)?.WidgetProtocol == 1, "registered");
        Assert(bridge.IsOnline(user) && !bridge.IsForeground(user), "default is background");
        Assert(!bridge.IsPhoneConnection(Guid.NewGuid(), "c1"), "wrong owner");
        Assert(!bridge.SetForeground(user, "other", true), "other connection cannot change state");
        Assert(bridge.SetForeground(user, "c1", true) && bridge.IsForeground(user), "visible");
        bridge.Register(user, "c1", Info);
        Assert(bridge.IsForeground(user), "re-registration retains state");
        Assert(!bridge.Register(user, "c1", "{}") && !bridge.IsOnline(user), "opt-out clears a previous registration");
        return Task.CompletedTask;
    }

    private static async Task<(string CallId, string Tool, string Arguments)> WaitForCallAsync(RecordingHubContext hub)
    {
        for (var i = 0; i < 200; i++)
        {
            var sent = hub.Sent.FirstOrDefault(s => s.Method == HubEvents.PhoneTool);
            if (sent.Method is not null)
            {
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(sent.Args[0]));
                var r = doc.RootElement;
                return (r.GetProperty("callId").GetString()!, r.GetProperty("tool").GetString()!, r.GetProperty("arguments").GetString()!);
            }
            await Task.Delay(10);
        }
        throw new InvalidOperationException("PhoneTool event was not sent");
    }

    private static async Task ResultOwnershipAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = NewBridge(hub);
        var user = Guid.NewGuid();
        bridge.Register(user, "phone-1", Info);

        bridge.SetForeground(user, "phone-1", true);
        var run = bridge.ExecuteAsync(user, Guid.NewGuid(), Widget, Args, CancellationToken.None);
        var call = await WaitForCallAsync(hub);
        Assert(call.Tool == Widget && call.Arguments == Args, "only validated declarative parameters");
        var callId = Guid.Parse(call.CallId);
        Assert(!bridge.Complete("someone-else", callId, "hacked", false), "a result from another connection is rejected");
        Assert(!run.IsCompleted, "the call is still waiting after the bad result");
        Assert(!bridge.Complete("phone-1", Guid.NewGuid(), "x", false), "an unknown callId is rejected");
        Assert(bridge.Complete("phone-1", callId, "WIDGET_PIN_REQUESTED", false), "the phone's own result is accepted");
        var outcome = await run;
        Assert(!outcome.IsError && outcome.Output.Contains("не подтверждено"), "outcome returned");
        Assert(!bridge.Complete("phone-1", callId, "again", false), "a result cannot be delivered twice");
    }

    private static async Task OfflineAsync()
    {
        var bridge = NewBridge();
        var user = Guid.NewGuid();
        var offline = await bridge.ExecuteAsync(user, Guid.NewGuid(), Widget, Args, CancellationToken.None);
        Assert(offline.IsError && offline.Output.StartsWith(PhoneToolBridge.OfflinePrefix), "offline");
        Assert((await bridge.ExecuteAsync(user, Guid.NewGuid(), Widget, "{}", CancellationToken.None)).IsError, "missing args rejected");
        var hub = new RecordingHubContext();
        var b2 = NewBridge(hub);
        b2.Register(user, "p", Info);
        b2.SetForeground(user, "p", true);
        var run = b2.ExecuteAsync(user, Guid.NewGuid(), Widget, Args, CancellationToken.None);
        await WaitForCallAsync(hub);
        b2.Unregister("p");
        var dropped = await run;
        Assert(dropped.IsError, "disconnection ends the pending call");
        var b3 = NewBridge(timeout: _ => TimeSpan.FromMilliseconds(150));
        b3.Register(user, "p", Info);
        b3.SetForeground(user, "p", true);
        var timedOut = await b3.ExecuteAsync(user, Guid.NewGuid(), Widget, Args, CancellationToken.None);
        Assert(timedOut.OutcomeUnconfirmed, "no acknowledgement cannot be reported as a successful pin");
    }

    private static async Task WaitForOnlineAsync()
    {
        var bridge = NewBridge();
        var user = Guid.NewGuid();
        Assert(!await bridge.WaitForOnlineAsync(user, TimeSpan.FromMilliseconds(50), CancellationToken.None), "times out when no phone");
        var wait = bridge.WaitForOnlineAsync(user, TimeSpan.FromSeconds(5), CancellationToken.None);
        await Task.Delay(50);
        Assert(!wait.IsCompleted, "still waiting");
        bridge.Register(user, "c", Info);
        Assert(await wait, "registration wakes the waiter");
        Assert(await bridge.WaitForOnlineAsync(user, TimeSpan.Zero, CancellationToken.None), "online — immediately true");
    }

    // ---- approvals ----

    private sealed class FakePush : IPushService
    {
        public bool IsConfigured { get; set; } = true;

        /// <summary>Сколько отправок «принял FCM»; 0 — у пользователя нет зарегистрированных токенов.</summary>
        public int Result { get; set; } = 1;
        public ConcurrentQueue<Dictionary<string, string>> Sent { get; } = new();

        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string, string> data, CancellationToken ct = default)
        {
            Sent.Enqueue(new Dictionary<string, string>(data));
            return Task.FromResult(Result);
        }

        public async Task<Dictionary<string, string>?> WaitForAsync(string type)
        {
            for (var i = 0; i < 200; i++)
            {
                var hit = Sent.FirstOrDefault(d => d.GetValueOrDefault("type") == type);
                if (hit is not null)
                    return hit;
                await Task.Delay(10);
            }
            return null;
        }
    }

    private static async Task RetiredDispatchAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = NewBridge(hub);
        var user = Guid.NewGuid();
        string[] retired =
        {
            "phone_device_info", "phone_permissions", "phone_request_permission", "phone_apps_list", "phone_battery_report",
            "phone_storage_report", "phone_open_settings", "phone_launch_app", "phone_open_url", "phone_uninstall_app",
            "phone_clear_cache", "phone_force_stop_app", "phone_screen_read", "phone_screenshot", "phone_tap", "phone_swipe",
            "phone_type_text", "phone_global_action", "phone_gallery_list", "phone_gallery_pick", "phone_image_view",
            "phone_widget_photo", "phone_set_wallpaper", "phone_file_list", "phone_file_read", "phone_file_search",
            "phone_file_write", "phone_file_mkdir", "phone_file_copy", "phone_file_move", "phone_file_delete",
            "phone_share", "phone_clipboard_set",
        };
        foreach (var client in new[] { "{}", Info })
        {
            bridge.Register(user, "p", client);
            bridge.SetForeground(user, "p", true);
            foreach (var tool in retired)
                Assert(!PhoneToolCatalog.IsPhoneTool(tool) && (await bridge.ExecuteAsync(user, Guid.NewGuid(),tool, Args, default)).IsError, tool);
        }
        Assert(!hub.Sent.Any(s => s.Method == HubEvents.PhoneTool), "no retired tool crossed the bridge");
    }

    private static async Task RetiredDecisionsAsync()
    {
        var hub = new RecordingHubContext();
        var service = new PhoneApprovalService(new UserQuestionService(hub, NullLogger<UserQuestionService>.Instance));
        foreach (var approve in new[] { true, false })
            Assert(await service.DecideAsync(Guid.NewGuid(), Guid.NewGuid(), approve, default) == PhoneDecisionResult.NotFound,
                "old notifications are inert");
        Assert(!hub.Sent.Any(), "no device event");
    }

    private static async Task NoBackgroundPreviewAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = NewBridge(hub);
        var owner = Guid.NewGuid();
        bridge.Register(owner, "p", Info);
        Assert((await bridge.ExecuteAsync(owner, Guid.NewGuid(), Widget, Args, default)).IsError && !hub.Sent.Any(), "no background preview");
    }

    private static async Task WidgetResultAsync()
    {
        foreach (var reply in new[] { "arbitrary device data", "IMAGE_BASE64:test", "WIDGET_CANCELLED" })
        {
            var hub = new RecordingHubContext();
            var bridge = NewBridge(hub);
            var user = Guid.NewGuid();
            bridge.Register(user, "p", Info);
            bridge.SetForeground(user, "p", true);
            var run = bridge.ExecuteAsync(user, Guid.NewGuid(), Widget, Args, default);
            var call = await WaitForCallAsync(hub);
            bridge.Complete("p", Guid.Parse(call.CallId), reply, false);
            var result = await run;
            Assert(reply == "WIDGET_CANCELLED" ? result.Output.StartsWith("USER_REJECTED") : result.IsError && !result.Output.Contains(reply), "bounded outcome");
        }
    }

    private static Task CatalogAsync()
    {
        var fn = JsonSerializer.SerializeToElement(PhoneToolCatalog.Schemas().Single()).GetProperty("function");
        Assert(fn.GetProperty("name").GetString() == Widget, "single store-safe function");
        var p = fn.GetProperty("parameters");
        Assert(!p.GetProperty("additionalProperties").GetBoolean(), "no custom fields");
        Assert(p.GetProperty("properties").EnumerateObject().Select(x => x.Name).Order().SequenceEqual(new[] {"body","style","title"}), "schema");
        return Task.CompletedTask;
    }

    private static Task ArgumentsAsync()
    {
        foreach (var s in new[] { "{}", "{bad", "null", "[]", """{"title":"x","body":" "}""", """{"title":"x","body":"y","uri":"other"}""",
            """{"title":"x","title":"y","body":"z"}""", """{"title":"x","body":"y","style":"else"}""", """{"title":"x","body":2}""",
            """{"title":"x","body":"bad\u0000"}""", """{"title":"bad\nline","body":"hello"}""", """{"title":"a\u202eb","body":"note"}""",
            """{"title":"ok","body":"\udc00"}""",
            JsonSerializer.Serialize(new {title=new string('x',61),body="ok"}), JsonSerializer.Serialize(new {title="x",body=new string('x',241)}) })
            Assert(!PhoneToolCatalog.TryNormalizeArguments(Widget,s,out _,out _), "reject malformed, excessive or non-declarative input");
        var valid = JsonSerializer.Serialize(new {title=new string('A',60),body=new string('B',238)+"\n!",style="mint"});
        Assert(PhoneToolCatalog.TryNormalizeArguments(Widget,valid,out var normalized,out _) &&
            JsonDocument.Parse(normalized).RootElement.GetProperty("body").GetString()!.Length == 240, "bounds, style and plain multiline content");
        return Task.CompletedTask;
    }

    private static Task ImageOutputAsync()
    {
        var png = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 });
        Assert(ToolImageOutput.TryParse($"IMAGE_BASE64:image/png:{png}\n1080x2400", out var mime, out var b64, out var note, out _)
               && mime == "image/png" && b64 == png && note == "1080x2400", "image and note parsed");
        Assert(!ToolImageOutput.TryParse("IMAGE_BASE64:text/html:" + png, out _, out _, out _, out var e1) && e1 is not null, "non-image mime refused");
        Assert(!ToolImageOutput.TryParse("IMAGE_BASE64:image/png:%%%", out _, out _, out _, out _), "broken base64 refused");
        var huge = new string('A', ((int)(ImageContent.MaxBytes * 4 / 3) / 4 + 100) * 4);
        Assert(!ToolImageOutput.TryParse("IMAGE_BASE64:image/jpeg:" + huge, out _, out _, out _, out var e2) && e2!.Contains("большое"), "size limit");
        var (m2, _, _) = ToolImageOutput.Split("IMAGE_BASE64:" + png);
        Assert(m2 == "image/png", "default mime when the payload has none");

        var bridge = NewBridge();
        Assert(PhoneNotifier.Preview("# Заголовок\n\n**Готово**, ```code``` фото `a`") == "Заголовок Готово, фото a", "preview strips markup");
        Assert(PhoneNotifier.Preview(new string('я', 500)).Length <= 141, "preview is short");
        _ = bridge;
        return Task.CompletedTask;
    }

    // ---- notifier ----

    private static async Task NotifierAsync()
    {
        var bridge = NewBridge();
        var push = new FakePush();
        var services = new ServiceCollection().BuildServiceProvider();
        var notifier = new PhoneNotifier(bridge, push, services.GetRequiredService<IServiceScopeFactory>(), new RecordingHubContext(),
            NullLogger<PhoneNotifier>.Instance, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(120));
        var user = Guid.NewGuid();
        var task = Guid.NewGuid();

        var lost = await notifier.EnsurePhoneOnlineAsync(user, task, task, CancellationToken.None);
        Assert(!lost, "no phone after both waits");
        var needed = push.Sent.FirstOrDefault(d => d["type"] == "phone_needed");
        Assert(needed is not null && needed["taskId"] == task.ToString(), "phone_needed push after the first wait");

        var pushWait = notifier.EnsurePhoneOnlineAsync(user, task, task, CancellationToken.None);
        await Task.Delay(120);
        bridge.Register(user, "c", Info);
        Assert(await pushWait, "the phone came back while we were waiting");
        Assert(await notifier.EnsurePhoneOnlineAsync(user, task, task, CancellationToken.None), "online — no waiting");

        var before = push.Sent.Count;
        bridge.SetForeground(user, "c", true);
        await notifier.NotifyCompletedAsync(user, task, task, "ответ", false, CancellationToken.None);
        Assert(push.Sent.Count == before, "no completed push while the app is on screen");

        bridge.SetForeground(user, "c", false);
        await notifier.NotifyCompletedAsync(user, task, task, "Всё **готово**", false, CancellationToken.None);
        var done = push.Sent.Last();
        Assert(done["type"] == "completed" && done["body"] == "Всё готово" && done["chatId"] == task.ToString(), "completed push with the start of the answer");

        await notifier.NotifyCompletedAsync(user, task, task, "секретный ответ", true, CancellationToken.None);
        var neutral = push.Sent.Last();
        Assert(!neutral["body"].Contains("секретный") && neutral["chatId"].Length == 0, "incognito: neutral body, no chat id");

        push.IsConfigured = false;
        var count = push.Sent.Count;
        await notifier.NotifyCompletedAsync(user, task, task, "x", false, CancellationToken.None);
        Assert(push.Sent.Count == count, "nothing is sent when push is not configured");
    }

    // ---- mobile controller ----

    private static DbConexy NewDb() =>
        new(new DbContextOptionsBuilder<DbConexy>().UseTestDatabase(Guid.NewGuid().ToString("N")).Options);

    private sealed class FakeApprovals : IPhoneApprovalService
    {
        public PhoneDecisionResult Result { get; set; }
        public (Guid User, Guid Action, bool Approved)? Last { get; private set; }

        public Task<PhoneDecisionResult> DecideAsync(Guid userId, Guid actionId, bool approved, CancellationToken ct)
        {
            Last = (userId, actionId, approved);
            return Task.FromResult(Result);
        }

        public Task<string?> AskQuestionAsync(Guid userId, Guid taskId, string? question, string[]? options, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public bool AnswerQuestion(Guid userId, Guid requestId, string? answer) => false;
    }

    private static MobileController NewController(DbConexy db, Guid user, FakeApprovals? approvals = null) =>
        new(new MobilePushTokenRepository(db), approvals ?? new FakeApprovals(), NullLogger<MobileController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, user.ToString()),
                        new Claim(TokenRevocationValidator.TokenVersionClaim, "0"),
                    }, "test")),
                },
            },
        };

    private static string Token(int i) => $"fcm-token-{i:D4}-" + new string('x', 40);

    private static async Task TokensAsync()
    {
        await using var db = NewDb();
        var me = Guid.NewGuid();
        var other = Guid.NewGuid();
        db.Users.AddRange(new ConexyAI.Entity.User { Id = me }, new ConexyAI.Entity.User { Id = other });
        await db.SaveChangesAsync();
        var controller = NewController(db, me);

        for (var i = 0; i < 12; i++)
        {
            var result = await controller.RegisterToken(new PushTokenRequest(Token(i), "android"), CancellationToken.None);
            Assert(result is OkObjectResult, $"token {i} accepted");
            await Task.Delay(5);
        }
        var tokens = await new MobilePushTokenRepository(db).ListTokensAsync(me);
        Assert(tokens.Count == IMobilePushTokenRepository.MaxTokensPerUser, $"capped at 10, got {tokens.Count}");
        Assert(tokens.Contains(Token(11)) && tokens.Contains(Token(2)), "the newest tokens stay");
        Assert(!tokens.Contains(Token(0)) && !tokens.Contains(Token(1)), "the oldest tokens are evicted");

        await controller.RegisterToken(new PushTokenRequest(Token(5), "android"), CancellationToken.None);
        Assert((await db.MobilePushTokens.CountAsync(t => t.UserId == me)) == 10, "a repeated token is not duplicated");

        var bad1 = await controller.RegisterToken(new PushTokenRequest("short", "android"), CancellationToken.None);
        var bad2 = await controller.RegisterToken(new PushTokenRequest("has space " + new string('x', 30), "android"), CancellationToken.None);
        var bad3 = await controller.RegisterToken(null, CancellationToken.None);
        Assert(bad1 is BadRequestObjectResult && bad2 is BadRequestObjectResult && bad3 is BadRequestObjectResult, "invalid tokens are rejected");

        // Токен, который переехал на другой аккаунт на том же телефоне, принадлежит новому владельцу.
        await NewController(db, other).RegisterToken(new PushTokenRequest(Token(11), "android"), CancellationToken.None);
        Assert(!(await new MobilePushTokenRepository(db).ListTokensAsync(me)).Contains(Token(11)), "the token moved to the new account");
        Assert((await new MobilePushTokenRepository(db).ListTokensAsync(other)).Single() == Token(11), "and belongs to it");

        var foreignDelete = await controller.RemoveToken(new PushTokenRequest(Token(11), null), CancellationToken.None);
        Assert(foreignDelete is NoContentResult && (await db.MobilePushTokens.CountAsync(t => t.UserId == other)) == 1,
            "a user cannot delete somebody else's token");
        await controller.RemoveToken(new PushTokenRequest(Token(5), null), CancellationToken.None);
        Assert(!(await new MobilePushTokenRepository(db).ListTokensAsync(me)).Contains(Token(5)), "own token deleted on logout");

        await new MobilePushTokenRepository(db).RemoveTokensAsync(new[] { Token(11) });
        Assert((await db.MobilePushTokens.CountAsync(t => t.UserId == other)) == 0, "dead tokens are removed in bulk");
    }

    private static async Task ActionEndpointAsync()
    {
        await using var db = NewDb();
        var me = Guid.NewGuid();
        var fake = new FakeApprovals();
        var controller = NewController(db, me, fake);
        var id = Guid.NewGuid();

        fake.Result = PhoneDecisionResult.Applied;
        Assert(await controller.Decide(id.ToString(), new ActionDecisionRequest(true), CancellationToken.None) is OkObjectResult, "200 when applied");
        Assert(fake.Last is { Approved: true } last && last.User == me && last.Action == id, "the decision carries the caller's id from the token");

        fake.Result = PhoneDecisionResult.AlreadyResolved;
        Assert(await controller.Decide(id.ToString(), new ActionDecisionRequest(false), CancellationToken.None) is ConflictObjectResult, "409 when already resolved");
        fake.Result = PhoneDecisionResult.NotFound;
        Assert(await controller.Decide(id.ToString(), new ActionDecisionRequest(true), CancellationToken.None) is NotFoundObjectResult, "404 for unknown or foreign");
        Assert(await controller.Decide("not-a-guid", new ActionDecisionRequest(true), CancellationToken.None) is BadRequestObjectResult, "400 for a non-guid id");
        Assert(await controller.Decide(id.ToString(), null, CancellationToken.None) is BadRequestObjectResult, "400 without a body");

        var anonymous = new MobileController(new MobilePushTokenRepository(db), fake, NullLogger<MobileController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        Assert(await anonymous.Decide(id.ToString(), new ActionDecisionRequest(true), CancellationToken.None) is UnauthorizedResult, "401 without a user");
        Assert(typeof(MobileController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true).Length == 1, "controller is [Authorize]");
    }

    // ---- push ----

    private static Task FcmHelpersAsync()
    {
        using var rsa = RSA.Create(2048);
        var jwt = FcmPushService.BuildAssertion("svc@proj.iam.gserviceaccount.com", rsa, "https://oauth2.googleapis.com/token",
            DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var parts = jwt.Split('.');
        Assert(parts.Length == 3 && !jwt.Contains('=') && !jwt.Contains('+') && !jwt.Contains('/'), "three base64url parts");

        static byte[] Decode(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
        using var claims = JsonDocument.Parse(Decode(parts[1]));
        var c = claims.RootElement;
        Assert(c.GetProperty("iss").GetString() == "svc@proj.iam.gserviceaccount.com"
               && c.GetProperty("scope").GetString() == "https://www.googleapis.com/auth/firebase.messaging"
               && c.GetProperty("aud").GetString() == "https://oauth2.googleapis.com/token"
               && c.GetProperty("exp").GetInt64() > c.GetProperty("iat").GetInt64(), "claims");
        Assert(rsa.VerifyData(System.Text.Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Decode(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "the RS256 signature verifies with the public key");

        Assert(!FcmPushService.IsUnregistered(System.Net.HttpStatusCode.NotFound, ""), "an HTTP 404 alone must not remove tokens");
        Assert(!FcmPushService.IsUnregistered(System.Net.HttpStatusCode.NotFound,
            """{"error":{"status":"NOT_FOUND","details":[{"errorCode":"UNREGISTERED"}]}}"""), "generic NOT_FOUND and untyped data do not establish UNREGISTERED");
        Assert(FcmPushService.IsUnregistered(System.Net.HttpStatusCode.NotFound,
            """{"error":{"status":"NOT_FOUND","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}"""),
            "only a typed FCM UNREGISTERED error marks a dead token");
        Assert(!FcmPushService.IsUnregistered(System.Net.HttpStatusCode.Forbidden,
            """{"error":{"details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"SENDER_ID_MISMATCH"}]}}"""),
            "correcting the Firebase sender can recover existing tokens");
        Assert(!FcmPushService.IsUnregistered(System.Net.HttpStatusCode.NotFound, "[]"), "an unexpected JSON shape keeps the token");
        Assert(!FcmPushService.IsUnregistered(System.Net.HttpStatusCode.BadRequest, "garbage"), "garbage keeps the token");

        var json = "{\"client_email\":\"a@b\",\"private_key\":\"KEY\"}";
        Assert(FcmPushService.ParseAccount(json) is { ClientEmail: "a@b", TokenUri: "https://oauth2.googleapis.com/token" }, "service account JSON parsed");
        var file = Path.Combine(Path.GetTempPath(), "conexy-sa-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, json);
        try { Assert(FcmPushService.ParseAccount(file)?.ClientEmail == "a@b", "a path to the file works too"); }
        finally { File.Delete(file); }
        Assert(FcmPushService.ParseAccount("") is null, "empty config — not configured");
        return Task.CompletedTask;
    }
}
