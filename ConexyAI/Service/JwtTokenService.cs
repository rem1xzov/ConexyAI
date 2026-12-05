using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Service.Auth;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace ConexyAI.Service;

public class JwtTokenService : ITokenService
{
    private readonly JwtOptions _options;

    public JwtTokenService(IOptions<JwtOptions> options)
    {
        _options = options.Value;
    }

    // TOKEN_REVOCATION: добавлено 2026-09-24
    public TokenResponse CreateToken(User user) => CreateToken(user.Id, user.IsAdmin, user.TokenVersion);

    // DEVICE_KEY_BINDING: добавлено 2026-11-29 — в токен кладём id ключа, которым он выдан.
    public TokenResponse CreateDeviceToken(User user, Guid deviceKeyId) =>
        CreateToken(user.Id, user.IsAdmin, user.TokenVersion, fromDevice: true, deviceKeyId);

    public TokenResponse CreateHubToken(User user, Guid? deviceKeyId = null) =>
        CreateToken(user.Id, user.IsAdmin, user.TokenVersion, fromDevice: deviceKeyId.HasValue,
            deviceKeyId, TimeSpan.FromMinutes(2), hubOnly: true);

    public TokenResponse CreateToken(Guid userId, bool isAdmin, int tokenVersion) =>
        CreateToken(userId, isAdmin, tokenVersion, fromDevice: false);

    private TokenResponse CreateToken(Guid userId, bool isAdmin, int tokenVersion, bool fromDevice,
        Guid? deviceKeyId = null, TimeSpan? lifetime = null, bool hubOnly = false)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var lifetimeMinutes = lifetime is { } ttl ? Math.Max(1, (int)Math.Ceiling(ttl.TotalMinutes)) : _options.AccessTokenLifetimeMinutes;
        var expiresAt = DateTime.UtcNow.AddMinutes(lifetimeMinutes);

        var claims = new List<Claim>
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            // EMAIL_AUTH: добавлено 2026-09-19. TOKEN_REVOCATION 2026-09-24: значение в токене — лишь
            // снимок на момент выдачи; на каждом запросе оно заменяется значением из БД.
            new Claim(TokenRevocationValidator.IsAdminClaim, isAdmin ? "true" : "false", ClaimValueTypes.Boolean),
            // TOKEN_REVOCATION: добавлено 2026-09-24 (ревью M19)
            new Claim(TokenRevocationValidator.TokenVersionClaim,
                tokenVersion.ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer32)
        };
        if (hubOnly)
            claims.Add(new Claim(ITokenService.HubScopeClaim, ITokenService.HubScopeValue));
        if (fromDevice)
        {
            claims.Add(new Claim(ITokenService.DeviceSourceClaim, ITokenService.DeviceSourceValue));
            // DEVICE_KEY_BINDING: токен без dkid — это токен, выданный до привязки к ключу; его
            // отклоняет DeviceTokenValidator (fail-closed), поэтому выпускать такие больше нельзя.
            if (deviceKeyId is { } keyId)
                claims.Add(new Claim(ITokenService.DeviceKeyIdClaim, keyId.ToString()));
        }

        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: DateTime.UtcNow,
            expires: expiresAt,
            signingCredentials: credentials);

        return new TokenResponse(
            new JwtSecurityTokenHandler().WriteToken(token),
            expiresAt,
            lifetimeMinutes);
    }

    // GITHUB_OAUTH: добавлено 2026-09-19
    public ValidatedToken? ValidateToken(string token)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler();
            var validationParams = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = _options.Issuer,
                ValidAudience = _options.Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey))
            };

            var principal = handler.ValidateToken(token, validationParams, out var validatedToken);
            var expiresAt = (validatedToken as JwtSecurityToken)?.ValidTo;
            if (expiresAt is null)
            {
                return null;
            }

            return new ValidatedToken(
                new TokenResponse(token, expiresAt.Value, _options.AccessTokenLifetimeMinutes),
                principal);
        }
        catch
        {
            return null;
        }
    }
}
