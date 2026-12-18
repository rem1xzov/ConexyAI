using System.Runtime.CompilerServices;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Repository;
using ConexyAI.Service.Admin;
using ConexyAI.Service.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ConexyAI.Tests;

internal static class AdminAlertTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("admin alerts: support escalation reaches the owner's phone", SupportReachesAdminsAsync);
        TestRegistry.Add("admin alerts: no administrator accounts means no support alert", NoAdminsNoPushAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static async Task SupportReachesAdminsAsync()
    {
        var (provider, push, adminId, buyerId) = await SetupAsync();
        await using var disposable = provider;
        var notifier = new AdminNotifier(
            provider.GetRequiredService<IServiceScopeFactory>(), push, NullLogger<AdminNotifier>.Instance);
        var ticketId = Guid.NewGuid();
        await notifier.SupportEscalatedAsync(buyerId, ticketId, "Не работает вход", "Бот не помог\nПозовите админа");

        Assert(push.Sent.Count == 1, "the owner gets a support escalation");
        var support = push.Sent[0];
        Assert(support.UserId == adminId, "the push goes to the administrator, not to the buyer");
        Assert(support.Data["type"] == "admin_support", "the app recognises the support alert");
        Assert(support.Data["title"].Contains("админ", StringComparison.OrdinalIgnoreCase),
            $"the support title calls for an administrator, got '{support.Data["title"]}'");
        Assert(support.Data["body"].Contains("buyer@example.com")
               && support.Data["body"].Contains("Не работает вход")
               && support.Data["body"].Contains("Позовите админа"),
            $"the support body names the user, the topic and the last message: {support.Data["body"]}");
        Assert(support.Data["taskId"] == ticketId.ToString(), "the ticket id keeps separate notifications apart");
    }

    private static async Task NoAdminsNoPushAsync()
    {
        var (provider, push, adminId, buyerId) = await SetupAsync();
        await using var disposable = provider;
        var db = provider.GetRequiredService<DbConexy>();
        db.Users.Single(u => u.Id == adminId).IsAdmin = false;
        await db.SaveChangesAsync();

        var notifier = new AdminNotifier(
            provider.GetRequiredService<IServiceScopeFactory>(), push, NullLogger<AdminNotifier>.Instance);
        await notifier.SupportEscalatedAsync(buyerId, Guid.NewGuid(), "Тема", "текст");

        Assert(push.Sent.Count == 0, $"nobody to notify — nothing is sent, got {push.Sent.Count}");
    }

    private static async Task<(ServiceProvider Provider, FakePush Push, Guid AdminId, Guid BuyerId)> SetupAsync()
    {
        var dbName = "admin_alerts_" + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddDbContext<DbConexy>(o => o.UseTestDatabase(dbName), contextLifetime: ServiceLifetime.Singleton,
            optionsLifetime: ServiceLifetime.Singleton);
        services.AddScoped<IUserRepository, UserRepository>();
        var provider = services.BuildServiceProvider();
        var context = provider.GetRequiredService<DbConexy>();
        var adminId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        context.Users.Add(new User { Id = adminId, Email = "owner@example.com", EmailConfirmed = true, IsAdmin = true });
        context.Users.Add(new User { Id = buyerId, Email = "buyer@example.com", EmailConfirmed = true });
        await context.SaveChangesAsync();

        return (provider, new FakePush(), adminId, buyerId);
    }

    private sealed class FakePush : IPushService
    {
        public bool IsConfigured => true;

        public List<(Guid UserId, Dictionary<string, string> Data)> Sent { get; } = new();

        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string, string> data, CancellationToken ct = default)
        {
            Sent.Add((userId, new Dictionary<string, string>(data)));
            return Task.FromResult(1);
        }
    }
}
