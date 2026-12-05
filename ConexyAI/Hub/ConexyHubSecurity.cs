using System.Collections.Concurrent;
using ConexyAI.Service.Auth;
using ConexyAI.Service.Device;
using Microsoft.AspNetCore.SignalR;

namespace ConexyAI.Hub;

/// <summary>Active hub connections, so logout/key revocation can abort them immediately.</summary>
public sealed class ConexyHubConnections
{
    private sealed record Registration(HubCallerContext Context, Guid UserId, Guid? DeviceKeyId);
    private readonly ConcurrentDictionary<string, Registration> _connections = new(StringComparer.Ordinal);

    public void Register(string connectionId, Guid userId, Guid? deviceKeyId, HubCallerContext context) =>
        _connections[connectionId] = new Registration(context, userId, deviceKeyId);

    public void Remove(string connectionId) => _connections.TryRemove(connectionId, out _);

    public void RevokeUser(Guid userId)
    {
        foreach (var registration in _connections.Values.Where(c => c.UserId == userId).ToArray())
        {
            Remove(registration.Context.ConnectionId);
            registration.Context.Abort();
        }
    }

    public void RevokeDevice(Guid keyId)
    {
        foreach (var registration in _connections.Values.Where(c => c.DeviceKeyId == keyId).ToArray())
        {
            Remove(registration.Context.ConnectionId);
            registration.Context.Abort();
        }
    }

    /// <summary>Revalidates the principal against current user and device-key state.</summary>
    public static async Task<bool> ValidateAsync(IServiceProvider services, System.Security.Claims.ClaimsPrincipal principal, CancellationToken ct)
    {
        if (principal is null)
            return false;
        var validator = services.GetRequiredService<ITokenRevocationValidator>();
        var result = await validator.CheckAsync(principal, ct);
        if (!result.IsValid)
            return false;

        var deviceValidator = services.GetRequiredService<IDeviceTokenValidator>();
        var device = await deviceValidator.CheckAsync(principal, ct);
        if (!device.IsValid)
            return false;

        TokenRevocationValidator.ApplyAdminClaim(principal, result.State!.IsAdmin);
        return true;
    }
}

/// <summary>Fails closed on every invocation, including connections opened before a revocation.</summary>
public sealed class ConexyHubFilter(IServiceScopeFactory scopeFactory) : IHubFilter
{
    // Важно: сигнатура должна совпадать с IHubFilter (ValueTask + HubInvocationContext). У интерфейса
    // есть default-реализация, поэтому неверная сигнатура компилируется, но никогда не вызывается.
    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext context,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        if (!await ConexyHubConnections.ValidateAsync(
                scope.ServiceProvider, context.Context.User, context.Context.ConnectionAborted))
        {
            context.Context.Abort();
            throw new HubException("forbidden: session_revoked");
        }
        return await next(context);
    }
}
