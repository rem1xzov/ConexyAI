using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Repository;
using ConexyAI.Service.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;

namespace ConexyAI.Tests;

internal static class AdminPaymentPushTestEndpointTests
{
    [ModuleInitializer]
    internal static void Register() =>
        TestRegistry.Add("payments push test: self only, admin role, actionable diagnostics and cooldown", RunAsync);

    private static async Task RunAsync()
    {
        await using var db = new DbConexy(new DbContextOptionsBuilder<DbConexy>()
            .UseTestDatabase("payment_push_test_" + Guid.NewGuid().ToString("N")).Options);
        var admin = Guid.NewGuid();
        var otherAdmin = Guid.NewGuid();
        var buyer = Guid.NewGuid();
        db.Users.AddRange(
            new User { Id = admin, Email = "admin@example.test", IsAdmin = true },
            new User { Id = otherAdmin, Email = "another@example.test", IsAdmin = true },
            new User { Id = buyer, Email = "buyer@example.test" });
        await db.SaveChangesAsync();

        var tokens = new MobilePushTokenRepository(db);
        var push = new FakePush();
        var controller = new AdminPaymentPushController(new UserRepository(db), tokens, push,
            NullLogger<AdminPaymentPushController>.Instance);
        ClaimsPrincipal Principal(Guid id, bool isAdmin) => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, id.ToString()),
            new Claim("isAdmin", isAdmin.ToString()),
        }, "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        async Task<AdminPaymentPushController.PushTestResult> Send()
        {
            var result = await controller.Send(CancellationToken.None);
            return (AdminPaymentPushController.PushTestResult)((OkObjectResult)result.Result!).Value!;
        }

        controller.HttpContext.User = Principal(buyer, false);
        TestRegistry.Assert((await controller.Send(CancellationToken.None)).Result is ForbidResult, "A buyer cannot send");
        controller.HttpContext.User = Principal(buyer, true);
        TestRegistry.Assert((await controller.Send(CancellationToken.None)).Result is ForbidResult, "A stale admin claim is rejected");

        controller.HttpContext.User = Principal(admin, true);
        TestRegistry.Assert((await Send()).Status == "not_configured", "Disabled FCM is not a successful test");

        push.IsConfigured = true;
        await tokens.UpsertAsync(otherAdmin, "synthetic-other-admin", "android");
        TestRegistry.Assert((await Send()).Status == "no_devices", "Other admins' devices don't count");
        TestRegistry.Assert(push.Sent.Count == 0, "No test sent to unrelated admin");

        controller.HttpContext.User = Principal(otherAdmin, true);
        var accepted = await Send();
        TestRegistry.Assert(accepted.Status == "accepted" && accepted.Registered == 1 && accepted.Accepted == 1,
            "FCM acceptance result only counts requesting admin's device");
        var send = push.Sent[0];
        TestRegistry.Assert(send.Admin == otherAdmin && send.Data["type"] == "admin_payment" &&
            send.Data["taskId"].StartsWith("test-") && send.Data["body"].Contains("Оплаты не было"),
            "The same payment channel is used, but the message is unambiguously a test");
        TestRegistry.Assert((await Send()).Status == "cooldown" && push.Sent.Count == 1, "Rapid repeats don't produce new pushes");
        TestRegistry.Assert(await db.Payments.CountAsync() == 0, "A push self-test never creates a purchase");
    }

    private sealed class FakePush : IPushService
    {
        public bool IsConfigured { get; set; }
        public List<(Guid Admin, IReadOnlyDictionary<string, string> Data)> Sent { get; } = new();

        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string, string> data, CancellationToken ct = default)
        {
            Sent.Add((userId, data));
            return Task.FromResult(1);
        }
    }
}
