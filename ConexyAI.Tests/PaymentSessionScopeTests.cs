using System.Runtime.CompilerServices;
using System.Security.Claims;
using ConexyAI.Extensions;
using ConexyAI.Service;
using Microsoft.AspNetCore.Http;

internal static class PaymentSessionScopeTests
{
    [ModuleInitializer]
    internal static void Register() =>
        TestRegistry.Add("payments receipt privacy: desktop device keys do not access payment status or history", Run);

    private static Task Run()
    {
        foreach (var route in new[] { "/api/payments/history", "/api/payments/status", "/api/admin/payment-receipts" })
        {
            var context = new DefaultHttpContext();
            context.Request.Path = route;
            if (AuthSecurityExtensions.IsDeviceSessionForbidden(context))
                throw new InvalidOperationException("The device guard unexpectedly rejected a full-session route.");
            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ITokenService.DeviceSourceClaim, ITokenService.DeviceSourceValue)
            }, "test"));
            if (!AuthSecurityExtensions.IsDeviceSessionForbidden(context))
                throw new InvalidOperationException("Device token was allowed into payment / receipt API.");
            context.Request.Path = "/api/device/status";
            if (AuthSecurityExtensions.IsDeviceSessionForbidden(context))
                throw new InvalidOperationException("The existing desktop route was blocked.");
        }
        return Task.CompletedTask;
    }
}
