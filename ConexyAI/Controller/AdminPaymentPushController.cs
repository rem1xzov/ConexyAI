using ConexyAI.Extensions;
using ConexyAI.Repository;
using ConexyAI.Service.Push;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace ConexyAI.Controller;

[ApiController]
[Authorize]
[Route("api/admin/payments/push-test")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminPaymentPushController(
    IUserRepository users,
    IMobilePushTokenRepository tokens,
    IPushService push,
    ILogger<AdminPaymentPushController> logger) : ControllerBase
{
    private static readonly MemoryCache Cooldowns = new(new MemoryCacheOptions());
    private static readonly object CooldownGate = new();
    public sealed record PushTestResult(string Status, int Registered, int Accepted);

    [HttpPost]
    [Consumes("application/json")]
    [RequestSizeLimit(1024)]
    public async Task<ActionResult<PushTestResult>> Send(CancellationToken ct)
    {
        if (!User.IsAdmin() || !User.TryGetUserId(out var admin) ||
            !(await users.GetAdminUserIdsAsync(ct)).Contains(admin))
            return Forbid();

        if (!push.IsConfigured)
            return Ok(new PushTestResult("not_configured", 0, 0));

        lock (CooldownGate)
        {
            if (Cooldowns.TryGetValue(admin, out _))
                return Ok(new PushTestResult("cooldown", 0, 0));
            Cooldowns.Set(admin, true, TimeSpan.FromSeconds(30));
        }

        var count = (await tokens.ListTokensAsync(admin, ct)).Count;
        if (count == 0)
            return Ok(new PushTestResult("no_devices", 0, 0));

        // Use the real payment notification route and channel, but do not read/write payments
        // or impersonate a sale. Only the requesting administrator's devices are targeted.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var accepted = await push.SendAsync(admin, new Dictionary<string, string>
            {
                ["type"] = "admin_payment",
                ["title"] = "Тест уведомлений Conexy",
                ["body"] = "Это проверка. Оплаты не было, чек не нужен.",
                ["taskId"] = $"test-{Guid.NewGuid():N}",
            }, limit.Token);
            logger.LogInformation("Admin payment push test: {Accepted}/{Registered} devices accepted by FCM.",
                accepted, count);
            return Ok(new PushTestResult(accepted > 0 ? "accepted" : "not_accepted", count, accepted));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Ok(new PushTestResult("unknown", count, 0));
        }
    }
}
