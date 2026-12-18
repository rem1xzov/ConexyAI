using System.Globalization;
using System.Security.Cryptography;
using ConexyAI.Configuration;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Repository;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service.Email;

/// <summary>
/// EMAIL_VERIFICATION: sign-up in two steps — address and password first, the 6-digit code after.
/// <para>
/// No token is issued until the code is confirmed, and no account exists before that either: the
/// pending password lives in the code row (see <see cref="EmailVerificationCodeEntity"/>). Existing
/// accounts are unaffected — they are all confirmed (the migration says so) and log in as before.
/// </para>
/// </summary>
public interface IEmailVerificationService
{
    /// <summary>Stores the pending sign-up and mails a code. Throws <see cref="AuthException"/> on conflict.</summary>
    Task<VerificationChallenge> StartRegistrationAsync(
        string email, string password, string? ip, string ageAttestationVersion, string policyVersion,
        CancellationToken ct = default);

    /// <summary>Confirms the code and returns the (now existing, confirmed) user.</summary>
    Task<User> VerifyAsync(string email, string code, CancellationToken ct = default);

    /// <summary>Issues a fresh code for a pending sign-up, outside the cooldown.</summary>
    Task<VerificationChallenge> ResendAsync(string email, string? ip, CancellationToken ct = default);

    // PASSWORD_RESET: добавлено 2026-09-26 — тот же жизненный цикл кода, другой поток.
    /// <summary>
    /// Starts a password reset: checks the address has an account and mails a code. The new password is
    /// NOT taken here — it is chosen in <see cref="ResetPasswordAsync"/> together with the code, so the
    /// mail can be in flight while the user types it.
    /// </summary>
    Task<VerificationChallenge> StartPasswordResetAsync(string email, string? ip, CancellationToken ct = default);

    /// <summary>
    /// Confirms a reset code and applies the new password. Revokes every existing session of the account
    /// (see TOKEN_REVOCATION) — a password change has to kick out whoever else may be holding a token.
    /// Returns the user with the new token version, ready to issue a fresh session.
    /// </summary>
    Task<User> ResetPasswordAsync(string email, string code, string newPassword, CancellationToken ct = default);
}

/// <summary>What the client needs to render the code step.</summary>
public sealed record VerificationChallenge(string Email, int ResendCooldownSeconds);

/// <summary>
/// The code lifecycle rules, free of I/O so they can be exercised without a database or a mail
/// server.
/// </summary>
public static class EmailCodePolicy
{
    /// <summary>Cryptographically strong 6-digit code (100000–999999) — never <c>Random</c>.</summary>
    public static string GenerateCode() =>
        RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString(CultureInfo.InvariantCulture);

    /// <summary>Seconds left before another code may be requested; 0 when it may be requested now.</summary>
    public static int CooldownRemaining(DateTime now, DateTime lastSentAt, int cooldownSeconds)
    {
        if (cooldownSeconds <= 0)
        {
            return 0;
        }

        var elapsed = (now - lastSentAt).TotalSeconds;
        return elapsed >= cooldownSeconds ? 0 : Math.Max(1, (int)Math.Ceiling(cooldownSeconds - elapsed));
    }

    public static bool IsExpired(DateTime now, DateTime expiresAt) => now >= expiresAt;

    /// <summary>Attempts left after one wrong guess; never below zero.</summary>
    public static int SpendAttempt(int attemptsLeft) => Math.Max(0, attemptsLeft - 1);
}

public class EmailVerificationService : IEmailVerificationService
{
    private readonly IUserRepository _users;
    private readonly IEmailVerificationRepository _codes;
    private readonly IEmailSender _mail;
    private readonly IOptions<SmtpOptions> _options;
    private readonly IOptions<AdminAccountsOptions> _adminOptions;
    private readonly ILogger<EmailVerificationService> _logger;
    // EMAIL_VERIFICATION: the cooldown and the code lifetime are the two things worth testing, so the
    // clock is injected (the same way LoginAttemptTracker does it) instead of read from DateTime.
    private readonly TimeProvider _time;

    public EmailVerificationService(
        IUserRepository users,
        IEmailVerificationRepository codes,
        IEmailSender mail,
        IOptions<SmtpOptions> options,
        IOptions<AdminAccountsOptions> adminOptions,
        ILogger<EmailVerificationService> logger,
        TimeProvider time)
    {
        _users = users;
        _codes = codes;
        _mail = mail;
        _options = options;
        _adminOptions = adminOptions;
        _logger = logger;
        _time = time;
    }

    public async Task<VerificationChallenge> StartRegistrationAsync(
        string email, string password, string? ip, string ageAttestationVersion, string policyVersion,
        CancellationToken ct = default)
    {
        if (ageAttestationVersion != RegistrationAge.CurrentVersion || policyVersion != LegalPolicy.CurrentVersion)
            throw SignupRestartRequired();

        var settings = _options.Value;
        if (!settings.IsConfigured)
        {
            // Better a clear "mail is not set up here" than an account nobody can confirm.
            throw new AuthException("email_not_configured", "Отправка писем не настроена на сервере.", 503);
        }

        // The same validation the login path uses, so a password accepted here is accepted there.
        var normalized = EmailAuthService.NormalizeEmail(email);
        EmailAuthService.ValidatePassword(password);

        var existing = await _users.GetByEmailAsync(normalized, ct);
        if (existing is not null)
        {
            if (existing.PasswordHash is null)
            {
                throw new AuthException(
                    "email_linked_to_github",
                    "Этот email привязан к входу через GitHub. Войдите через GitHub.",
                    409);
            }

            // A confirmed account is genuinely taken. An unconfirmed one cannot exist: accounts are
            // created only by a confirmed code.
            throw new AuthException("email_taken", "Этот email уже зарегистрирован.", 400);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await EnforceCooldownAsync(normalized, ip, now, ct);

        var code = EmailCodePolicy.GenerateCode();
        await _codes.ReplaceAsync(
            new EmailVerificationCodeEntity
            {
                Email = normalized,
                Purpose = EmailCodePurposes.SignUp,
                AgeAttestedAt = now,
                AgeAttestationVersion = ageAttestationVersion,
                RegistrationPolicyVersion = policyVersion,
                CodeHash = BCrypt.Net.BCrypt.HashPassword(code),
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                ExpiresAt = now.AddMinutes(settings.CodeTtlMinutes),
                AttemptsLeft = settings.MaxAttempts,
                LastSentIp = ip,
                CreatedAt = now,
            },
            ct);

        await DeliverAsync(normalized, code, settings, EmailCodePurposes.SignUp, ct);
        _logger.LogInformation("Email verification: sign-up started, code sent.");
        return new VerificationChallenge(normalized, settings.ResendCooldownSeconds);
    }

    // PASSWORD_RESET: добавлено 2026-09-26
    public async Task<VerificationChallenge> StartPasswordResetAsync(
        string email, string? ip, CancellationToken ct = default)
    {
        var settings = _options.Value;
        if (!settings.IsConfigured)
        {
            throw new AuthException("email_not_configured", "Отправка писем не настроена на сервере.", 503);
        }

        var normalized = EmailAuthService.NormalizeEmail(email);
        var user = await _users.GetByEmailAsync(normalized, ct);

        // PASSWORD_RESET: the address is checked BEFORE the user is asked for a new password, so a typo
        // is reported immediately instead of after the whole form. The price is account enumeration —
        // this endpoint is rate-limited per IP and the address-level cooldown applies as well.
        if (user is null)
        {
            throw new AuthException("email_not_found", "Этот email не зарегистрирован.", 400);
        }

        if (user.PasswordHash is null)
        {
            throw new AuthException(
                "email_linked_to_github",
                "Этот email привязан к входу через GitHub — пароля у него нет. Войдите через GitHub.",
                409);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await EnforceCooldownAsync(normalized, ip, now, ct);

        var code = EmailCodePolicy.GenerateCode();
        await _codes.ReplaceAsync(
            new EmailVerificationCodeEntity
            {
                Email = normalized,
                Purpose = EmailCodePurposes.PasswordReset,
                CodeHash = BCrypt.Net.BCrypt.HashPassword(code),
                // No password yet: the user chooses it together with the code.
                PasswordHash = null,
                ExpiresAt = now.AddMinutes(settings.CodeTtlMinutes),
                AttemptsLeft = settings.MaxAttempts,
                LastSentIp = ip,
                CreatedAt = now,
            },
            ct);

        await DeliverAsync(normalized, code, settings, EmailCodePurposes.PasswordReset, ct);
        _logger.LogInformation("Password reset: code sent.");
        return new VerificationChallenge(normalized, settings.ResendCooldownSeconds);
    }

    // PASSWORD_RESET: добавлено 2026-09-26
    public async Task<User> ResetPasswordAsync(
        string email, string code, string newPassword, CancellationToken ct = default)
    {
        var normalized = EmailAuthService.NormalizeEmail(email);
        EmailAuthService.ValidatePassword(newPassword);

        var row = await _codes.GetLatestAsync(normalized, EmailCodePurposes.PasswordReset, ct);
        if (row is null)
        {
            throw new AuthException("code_expired", "Код не найден. Запросите новый.", 400);
        }

        await ConsumeCodeAsync(row, code, ct);

        var user = await _users.GetByEmailAsync(normalized, ct)
            ?? throw new AuthException("email_not_found", "Этот email не зарегистрирован.", 400);

        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        await _users.UpdateAsync(user, ct);

        // TOKEN_REVOCATION: a password change revokes every session of the account — including any the
        // user does not own. The caller then issues a fresh session, so it must see the NEW version.
        await _users.BumpTokenVersionAsync(user.Id, ct);
        await _codes.RemoveAllForEmailAsync(normalized, EmailCodePurposes.PasswordReset, ct);
        _logger.LogInformation("Password reset: password changed (user {UserId}).", user.Id);

        // Read the row back instead of guessing the new version: `IssueSession` takes it from the
        // entity, and the bump above happened in the database, not in this copy.
        return await _users.GetByIdAsync(user.Id, ct) ?? user;
    }

    public async Task<User> VerifyAsync(string email, string code, CancellationToken ct = default)
    {
        var normalized = EmailAuthService.NormalizeEmail(email);
        var now = _time.GetUtcNow().UtcDateTime;

        var row = await _codes.GetLatestAsync(normalized, EmailCodePurposes.SignUp, ct);
        if (row is null)
        {
            throw new AuthException("code_expired", "Код не найден. Запросите новый.", 400);
        }

        RequireSignupEvidence(row);
        await ConsumeCodeAsync(row, code, ct);

        // Confirmed: the account comes into existence here, already verified. The password hash is
        // guaranteed to be present: only `signup` rows carry one, and those are the ones found above.
        var passwordHash = row.PasswordHash
            ?? throw new AuthException("code_expired", "Регистрация не начата. Заполните форму заново.", 400);

        var user = await _users.GetByEmailAsync(normalized, ct);
        if (user is null)
        {
            user = new User
            {
                Id = Guid.NewGuid(),
                Email = normalized,
                EmailConfirmed = true,
                PasswordHash = passwordHash,
                SubscriptionTier = SubscriptionTier.Free,
                IsAdmin = false,
                CreatedAt = row.CreatedAt,
                LastLoginAt = now,
                PolicyAcceptedAt = row.AgeAttestedAt,
                PolicyVersion = row.RegistrationPolicyVersion,
                AgeAttestedAt = row.AgeAttestedAt,
                AgeAttestationVersion = row.AgeAttestationVersion,
            };
            await _users.AddAsync(user, ct);
            _logger.LogInformation("Email verification: account created for the confirmed address (user {UserId}).", user.Id);
        }
        else
        {
            // Only reachable if the row survived an account created by another path; the freshly
            // chosen password is the one the user expects, so it wins.
            user.EmailConfirmed = true;
            user.PasswordHash = passwordHash;
            user.LastLoginAt = now;
            // PRIVACY_POLICY: согласие дано в этом же потоке регистрации, но уже имеющееся не трогаем —
            // более ранняя отметка точнее говорит, с какой редакцией политики пользователь ознакомился.
            user.PolicyAcceptedAt ??= row.AgeAttestedAt;
            user.PolicyVersion ??= row.RegistrationPolicyVersion;
            await _users.UpdateAsync(user, ct);
        }

        // EMAIL_VERIFICATION_HOOK (ревью H1): only now is the address actually proven, so this is the
        // first moment <c>ADMIN_ACCOUNTS</c> may be trusted. Never demotes: IsAdmin also comes from
        // the admin panel.
        if (_adminOptions.Value.IsSuperAdmin(user))
        {
            user.IsAdmin = true;
            user.SubscriptionTier = SubscriptionTier.Admin;
            await _users.UpdateAsync(user, ct);
        }

        await _codes.RemoveAllForEmailAsync(normalized, EmailCodePurposes.SignUp, ct);
        return user;
    }

    private static void RequireSignupEvidence(EmailVerificationCodeEntity row)
    {
        if (row.AgeAttestedAt is null || row.AgeAttestationVersion != RegistrationAge.CurrentVersion
            || row.RegistrationPolicyVersion != LegalPolicy.CurrentVersion)
            throw SignupRestartRequired();
    }

    private static AuthException SignupRestartRequired() => new(
        "registration_restart_required",
        "Откройте актуальную форму регистрации и подтвердите, что вам исполнилось 18 лет. Если вы в приложении, обновите его или зарегистрируйтесь на сайте.",
        400);

    /// <summary>
    /// The shared half of both confirmation flows: expiry, the attempt budget and the code itself.
    /// Kept in one place on purpose — a sign-up code and a reset code differ only in what the caller
    /// does after this returns, never in how they are checked.
    /// </summary>
    private async Task ConsumeCodeAsync(EmailVerificationCodeEntity row, string code, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        if (EmailCodePolicy.IsExpired(now, row.ExpiresAt))
        {
            // The row is deliberately NOT deleted: its remaining job is to carry the pending password
            // hash so "отправить код повторно" can issue a new code for this same sign-up instead of
            // making the user fill the whole form again. Expired rows are dropped by the next replace
            // or by a successful confirmation.
            throw new AuthException("code_expired", "Код истёк. Запросите новый.", 400);
        }

        if (row.AttemptsLeft <= 0)
        {
            throw new AuthException("code_attempts_exhausted", "Попытки исчерпаны. Запросите новый код.", 400);
        }

        if (!await _codes.SpendAttemptAsync(row, ct))
        {
            throw new AuthException("code_attempts_exhausted", "Попытки исчерпаны. Запросите новый код.", 400);
        }

        var typed = (code ?? string.Empty).Trim();
        if (typed.Length != 6 || !BCrypt.Net.BCrypt.Verify(typed, row.CodeHash))
        {
            if (row.AttemptsLeft <= 0)
            {
                throw new AuthException("code_attempts_exhausted", "Попытки исчерпаны. Запросите новый код.", 400);
            }
            throw new AuthException(
                "invalid_code",
                $"Неверный код. Осталось попыток: {row.AttemptsLeft}.",
                400) { AttemptsLeft = row.AttemptsLeft };
        }

        // ATOMIC_CODE_CONSUME: exactly one parallel request may perform the account side effect.
        if (!await _codes.TryRemoveAsync(row.Id, ct))
        {
            throw new AuthException("code_expired", "Код уже использован. Запросите новый.", 400);
        }
    }

    public async Task<VerificationChallenge> ResendAsync(string email, string? ip, CancellationToken ct = default)
    {
        var settings = _options.Value;
        if (!settings.IsConfigured)
        {
            throw new AuthException("email_not_configured", "Отправка писем не настроена на сервере.", 503);
        }

        var normalized = EmailAuthService.NormalizeEmail(email);
        var now = _time.GetUtcNow().UtcDateTime;

        // PASSWORD_RESET: без фильтра по purpose — повторная отправка должна работать и для регистрации,
        // и для сброса пароля, а какой поток ждёт письма, говорит сама строка.
        var row = await _codes.GetLatestAsync(normalized, purpose: null, ct);
        if (row is null)
        {
            // Nothing pending: the user has to start over (or the code was already used).
            throw new AuthException("code_expired", "Регистрация не начата. Заполните форму заново.", 400);
        }

        if (row.Purpose == EmailCodePurposes.SignUp)
            RequireSignupEvidence(row);

        await EnforceCooldownAsync(normalized, ip, now, ct);

        var code = EmailCodePolicy.GenerateCode();
        row.CodeHash = BCrypt.Net.BCrypt.HashPassword(code);
        row.ExpiresAt = now.AddMinutes(settings.CodeTtlMinutes);
        row.AttemptsLeft = settings.MaxAttempts;
        row.CreatedAt = now;
        row.LastSentIp = ip;
        await _codes.UpdateAsync(row, ct);

        await DeliverAsync(normalized, code, settings, row.Purpose, ct);
        _logger.LogInformation("Email verification: code re-sent ({Purpose}).", row.Purpose);
        return new VerificationChallenge(normalized, settings.ResendCooldownSeconds);
    }

    /// <summary>
    /// The 60-second rule, checked per address and per caller. Both are needed: per address stops a
    /// user being flooded, per IP stops one client farming codes for many addresses.
    /// </summary>
    private async Task EnforceCooldownAsync(string email, string? ip, DateTime now, CancellationToken ct)
    {
        var settings = _options.Value;

        var forEmail = await _codes.GetLatestAsync(email, purpose: null, ct);
        if (forEmail is not null)
        {
            ThrowIfCoolingDown(EmailCodePolicy.CooldownRemaining(now, forEmail.CreatedAt, settings.ResendCooldownSeconds));
        }

        if (!string.IsNullOrWhiteSpace(ip))
        {
            var forIp = await _codes.GetLatestForIpAsync(ip, ct);
            if (forIp is not null)
            {
                ThrowIfCoolingDown(EmailCodePolicy.CooldownRemaining(now, forIp.CreatedAt, settings.ResendCooldownSeconds));
            }
        }
    }

    // 400 rather than 429: this is a "wait a moment" state the form shows with its own countdown, not
    // a rate limit the client should treat as abuse. retryAfterSeconds carries the remaining time.
    private static void ThrowIfCoolingDown(int remainingSeconds)
    {
        if (remainingSeconds <= 0)
        {
            return;
        }

        throw new AuthException(
            "resend_cooldown",
            $"Код уже отправлен. Повторить можно через {remainingSeconds} сек.",
            400,
            remainingSeconds);
    }

    /// <summary>
    /// PASSWORD_RESET: sends the mail that matches the row's flow. A reset row must not receive the
    /// "finish your sign-up" wording — the recipient is already registered and would report it as
    /// phishing rather than read the code.
    /// </summary>
    private async Task DeliverAsync(string email, string code, SmtpOptions settings, string purpose, CancellationToken ct)
    {
        try
        {
            if (purpose == EmailCodePurposes.PasswordReset)
            {
                await _mail.SendPasswordResetCodeAsync(email, code, settings.CodeTtlMinutes, ct);
            }
            else
            {
                await _mail.SendVerificationCodeAsync(email, code, settings.CodeTtlMinutes, ct);
            }
        }
        catch (EmailSendFailedException ex)
        {
            // Nobody received this code, so it must not hold the address in its cooldown: drop it and
            // let the next attempt send a fresh one straight away.
            await _codes.RemoveAllForEmailAsync(email, purpose, ct);
            _logger.LogError(ex, "Email code: could not deliver ({Purpose}).", purpose);
            throw new AuthException("email_send_failed", "Не удалось отправить письмо. Попробуйте позже.", 502);
        }
    }
}
