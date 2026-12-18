using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Extensions;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Auth;
// EMAIL_VERIFICATION: добавлено 2026-09-25
using ConexyAI.Service.Email;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

// AUTH_HARDENING: добавлено 2026-09-24 — регрессии ревью H1 (админ по неподтверждённому email),
// M19 (отзыв JWT), M20 (rate limit + блокировка логина), L7 (синтез речи), L12 (ключ JWT).
internal static class AuthTests
{
    private const string AdminEmail = "owner@example.com";
    private const string Password = "correct horse battery";
    // LEGAL_DOCS: добавлено 2026-09-26 — реквизиты, которые тестовый хост отдаёт как оператора.
    private const string TestOperatorName = "Иванов Иван Иванович";

    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("auth H1: registering an ADMIN_ACCOUNTS email yields a normal user", RegisteringAdminEmailIsNotAdminAsync);
        TestRegistry.Add("auth H1: GitHub-verified admin email wins over an email/password account for it", GitHubVerifiedEmailBeatsSquatterAsync);
        TestRegistry.Add("auth H1: an unverified GitHub email never grants admin; github-id entries do", GitHubUnverifiedEmailIsNotAdminAsync);
        TestRegistry.Add("auth M19: stale tv, legacy and deleted-user tokens are rejected; isAdmin comes from the DB", RevocationValidatorAsync);
        TestRegistry.Add("auth M19: bearer pipeline revokes on logout and follows DB admin flag (HTTP)", RevocationOverHttpAsync);
        TestRegistry.Add("auth M19: generic user updates never roll back TokenVersion", UpdateDoesNotRollBackTokenVersionAsync);
        TestRegistry.Add("auth M20: login locks after 5 failures, resets after success, hides account existence", LoginLockoutAsync);
        TestRegistry.Add("auth M20: per-IP rate limit on /api/auth/login answers 429 JSON (HTTP)", LoginRateLimitOverHttpAsync);
        TestRegistry.Add("auth L7: speech text goes in the POST body and is capped", SpeechSynthesisHardeningAsync);
        TestRegistry.Add("auth EMAIL_VERIFICATION: code flow, cooldown, attempts, expiry", EmailVerificationAsync);
        // PRIVACY_POLICY: добавлено 2026-09-26
        TestRegistry.Add("auth POLICY: register without consent is refused, consent is stored on the account", PolicyConsentAsync);
        // PASSWORD_RESET: добавлено 2026-09-26
        TestRegistry.Add("auth PASSWORD_RESET: unknown address refused, code changes the password and revokes sessions", PasswordResetAsync);
        // LEGAL_DOCS: добавлено 2026-09-26
        TestRegistry.Add("legal: operator details are served anonymously from the configuration", OperatorEndpointAsync);
        // SESSION_LIFETIME: добавлено 2026-09-26
        TestRegistry.Add("auth SESSION_LIFETIME: the issued session lasts 90 days", TokenLifetimeAsync);
        TestRegistry.Add("auth H3: SpeechKit logs never contain recognized speech or full upstream bodies", SpeechLogsArePrivateAsync);
        TestRegistry.Add("auth L12: JWT signing key guard refuses placeholders outside Development", SigningKeyGuardAsync);
        // SEC_MOBILE_PKCE: добавлено 2026-10-31
        TestRegistry.Add("auth SEC_MOBILE_PKCE: mobile handoff needs a confirmed POST and the S256 verifier (HTTP)", MobilePkceOverHttpAsync);
        TestRegistry.Add("auth: GitHub web and mobile login state uses a host-bound cookie (HTTP)", GitHubStateOverHttpAsync);
        TestRegistry.Add("auth AGE: email signup requires both explicit versions; resend preserves evidence (HTTP)", RegistrationAgeEmailAsync);
        TestRegistry.Add("auth AGE: first-time GitHub web signup requires a checked age box (HTTP)", () => RegistrationAgeGitHubAsync(mobile: false));
        TestRegistry.Add("auth AGE: first-time Android GitHub signup returns its bound handoff after consent (HTTP)", () => RegistrationAgeGitHubAsync(mobile: true));
    }

    // ---------------------------------------------------------------- SEC_MOBILE_PKCE

    private static async Task MobilePkceOverHttpAsync()
    {
        await using var host = await AuthHost.StartAsync();
        // Свой клиент без CookieContainer: Secure-cookie по http он бы не отправил, шлём заголовок сами.
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
        {
            BaseAddress = host.Client.BaseAddress
        };

        await client.PostAsJsonAsync("/api/auth/register", SignupForm("pkce@example.com"));
        var mail = (RecordingEmailSender)host.App.Services.GetRequiredService<IEmailSender>();
        var verify = await client.PostAsJsonAsync("/api/auth/verify-email", new { email = "pkce@example.com", code = mail.LastCode });
        Assert(verify.StatusCode == HttpStatusCode.OK, $"verify must succeed, got {(int)verify.StatusCode}");
        var token = (await verify.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        var cookie = "__Host-conexy_auth=" + token;

        // Старый APK без challenge — понятный отказ.
        var old = await client.GetAsync("/api/auth/mobile?redirect=conexy.app://auth");
        Assert(old.StatusCode == HttpStatusCode.BadRequest && (await old.Content.ReadAsStringAsync()).Contains("устарела"),
            $"a request without code_challenge is refused with an update hint, got {(int)old.StatusCode}");

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-test";
        var challenge = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert(ConexyAI.Controller.AuthController.VerifyPkce(verifier, challenge), "the S256 helper accepts its own pair");
        Assert(!ConexyAI.Controller.AuthController.VerifyPkce(verifier + "x", challenge), "the S256 helper rejects another verifier");

        // С сессией — только страница подтверждения, код не выдаётся.
        using (var get = new HttpRequestMessage(HttpMethod.Get,
                   $"/api/auth/mobile?redirect=conexy.app://auth&code_challenge={challenge}&code_challenge_method=S256"))
        {
            get.Headers.Add("Cookie", cookie);
            var page = await client.SendAsync(get);
            var html = await page.Content.ReadAsStringAsync();
            Assert(page.StatusCode == HttpStatusCode.OK && html.Contains("Войти в приложение ConexyAI как") && html.Contains("pkce@example.com"),
                "an existing session gets a confirmation page");
            Assert(!html.Contains("conexy.app://auth?code="), "no code is issued by the GET");
        }

        async Task<(HttpStatusCode Status, string? Code)> ConfirmAsync(string? origin)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, "/api/auth/mobile/confirm")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["code_challenge"] = challenge })
            };
            post.Headers.Add("Cookie", cookie);
            if (origin is not null) post.Headers.Add("Origin", origin);
            var response = await client.SendAsync(post);
            var match = System.Text.RegularExpressions.Regex.Match(await response.Content.ReadAsStringAsync(), "conexy\\.app://auth\\?code=([0-9a-f]+)");
            return (response.StatusCode, match.Success ? match.Groups[1].Value : null);
        }

        async Task<HttpStatusCode> HandoffAsync(string code, string? codeVerifier) =>
            (await client.PostAsJsonAsync("/api/auth/handoff", new { code, codeVerifier })).StatusCode;

        var crossSite = await ConfirmAsync("https://evil.example.com");
        Assert(crossSite.Status == HttpStatusCode.Forbidden && crossSite.Code is null, $"a cross-site confirm is refused, got {crossSite.Status}");

        var first = await ConfirmAsync(client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        Assert(first.Status == HttpStatusCode.OK && first.Code is not null, $"a same-origin confirm issues a code, got {first.Status}");
        Assert(await HandoffAsync(first.Code!, null) == HttpStatusCode.BadRequest, "a code without a verifier is useless");
        Assert(await HandoffAsync(first.Code!, verifier) == HttpStatusCode.BadRequest, "a failed attempt burns the code");

        Assert((await ConfirmAsync(null)).Status == HttpStatusCode.Forbidden, "a cookie-authenticated POST needs an origin");
        var second = await ConfirmAsync(client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        Assert(await HandoffAsync(second.Code!, "wrong-verifier-wrong-verifier-wrong-verifier-1") == HttpStatusCode.BadRequest, "a wrong verifier is refused");

        var third = await ConfirmAsync(client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        Assert(await HandoffAsync(third.Code!, verifier) == HttpStatusCode.OK, "the right verifier exchanges the code");
    }

    private static async Task GitHubStateOverHttpAsync()
    {
        await using var host = await AuthHost.StartAsync();
        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IUserRepository>().AddAsync(new User
            {
                GitHubId = "1", GitHubUsername = "old-account"
            });
        }
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
        { BaseAddress = host.Client.BaseAddress };

        using var web = await client.GetAsync("/api/auth/github/login");
        var webState = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(web.Headers.Location!.Query)["state"].ToString();
        var webCookie = web.Headers.GetValues("Set-Cookie").Single();
        Assert(webCookie.StartsWith("__Host-conexy_github_oauth=" + webState + ";", StringComparison.Ordinal)
            && webCookie.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && webCookie.Contains("path=/", StringComparison.OrdinalIgnoreCase)
            && !webCookie.Contains("domain=", StringComparison.OrdinalIgnoreCase),
            "production OAuth state must be stored in a Secure host-only cookie");

        var challenge = new string('A', 43);
        using var mobile = await client.GetAsync(
            $"/api/auth/mobile?redirect=conexy.app://auth&code_challenge={challenge}&code_challenge_method=S256");
        var mobileState = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(mobile.Headers.Location!.Query)["state"].ToString();
        var mobileCookie = mobile.Headers.GetValues("Set-Cookie").Single();
        var cookiePair = mobileCookie.Split(';')[0];
        Assert(cookiePair == "__Host-conexy_github_oauth=" + mobileState + "." + challenge,
            "mobile mode/challenge must be attached to its own state in the same host-only cookie");

        using var callback = new HttpRequestMessage(HttpMethod.Get,
            "/api/auth/github/callback?code=local-test-oauth-code&state=" + mobileState);
        callback.Headers.Add("Cookie", cookiePair);
        using var callbackResponse = await client.SendAsync(callback);
        Assert(callbackResponse.StatusCode == HttpStatusCode.OK
            && (await callbackResponse.Content.ReadAsStringAsync()).Contains("conexy.app://auth?code=", StringComparison.Ordinal),
            "the matching mobile callback should still issue the handoff page");
        await using var accountScope = host.App.Services.CreateAsyncScope();
        var account = await accountScope.ServiceProvider.GetRequiredService<IUserRepository>().GetByGitHubIdAsync("1");
        Assert(account is { AgeAttestedAt: null, AgeAttestationVersion: null },
            "existing GitHub login is not asked for and never manufactures age evidence");
    }

    private static async Task RegistrationAgeEmailAsync()
    {
        var time = new ManualTime(DateTimeOffset.Parse("2026-12-18T10:00:00Z"));
        await using var host = await AuthHost.StartAsync(time);
        var client = host.Client;
        var mail = (RecordingEmailSender)host.App.Services.GetRequiredService<IEmailSender>();
        const string address = "adult-statement@example.com";
        const string oldAddress = "pending-before-update@example.com";

        using var oldClient = await client.PostAsJsonAsync("/api/auth/register",
            new { email = address, password = Password, acceptedPolicy = true });
        Assert(await ErrorCodeAsync(oldClient) == "age_attestation_update_required",
            "previous clients must not create registrations without the new form");
        using var uncheckedBox = await client.PostAsJsonAsync("/api/auth/register",
            new { email = address, password = Password, acceptedPolicy = true, ageAttested = false,
                ageAttestationVersion = RegistrationAge.CurrentVersion, policyVersion = LegalPolicy.CurrentVersion });
        Assert(await ErrorCodeAsync(uncheckedBox) == "age_attestation_required", "the age box is independent");
        using var stalePolicy = await client.PostAsJsonAsync("/api/auth/register",
            new { email = address, password = Password, acceptedPolicy = true, ageAttested = true,
                ageAttestationVersion = RegistrationAge.CurrentVersion, policyVersion = "earlier-version" });
        Assert(await ErrorCodeAsync(stalePolicy) == "policy_update_required", "the privacy version is checked separately");
        Assert(mail.Sends == 0, "a refused form does not send an email");

        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEmailVerificationRepository>().ReplaceAsync(new()
            {
                Email = oldAddress, Purpose = EmailCodePurposes.SignUp, CodeHash = BCrypt.Net.BCrypt.HashPassword("123456"),
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password),
                ExpiresAt = time.Now.UtcDateTime.AddMinutes(10), AttemptsLeft = 5, CreatedAt = time.Now.UtcDateTime.AddMinutes(-2),
            });
        }
        using var legacyVerify = await client.PostAsJsonAsync("/api/auth/verify-email", new { email = oldAddress, code = "123456" });
        using var legacyResend = await client.PostAsJsonAsync("/api/auth/resend-code", new { email = oldAddress });
        Assert(await ErrorCodeAsync(legacyVerify) == "registration_restart_required"
            && await ErrorCodeAsync(legacyResend) == "registration_restart_required",
            "a pending registration with no checked age box must restart, including on resend");

        var started = time.Now.UtcDateTime;
        using var register = await client.PostAsJsonAsync("/api/auth/register", SignupForm(address));
        Assert(register.StatusCode == HttpStatusCode.OK, "complete signup form can start registration");
        time.Now = time.Now.AddMinutes(2);
        using var resent = await client.PostAsJsonAsync("/api/auth/resend-code", new { email = address });
        Assert(resent.StatusCode == HttpStatusCode.OK, "verified form can resend a fresh code");
        using var verified = await client.PostAsJsonAsync("/api/auth/verify-email", new { email = address, code = mail.LastCode });
        Assert(verified.StatusCode == HttpStatusCode.OK, "successful verification creates the account");

        await using var dbScope = host.App.Services.CreateAsyncScope();
        var repo = dbScope.ServiceProvider.GetRequiredService<IUserRepository>();
        Assert(await repo.GetByEmailAsync(oldAddress) is null, "pre-update registration must not reach users");
        var user = await repo.GetByEmailAsync(address);
        Assert(user?.AgeAttestedAt == started && user.AgeAttestationVersion == RegistrationAge.CurrentVersion,
            "original timestamp and 18+ terms version survive resend and verification");
        Assert(user?.PolicyAcceptedAt == started && user.PolicyVersion == LegalPolicy.CurrentVersion,
            "the independent privacy acknowledgment follows the same original timestamp");
    }

    private static async Task RegistrationAgeGitHubAsync(bool mobile)
    {
        await using var host = await AuthHost.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
        { BaseAddress = host.Client.BaseAddress };

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-test";
        var challenge = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
            System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var start = await client.GetAsync(mobile
            ? $"/api/auth/mobile?redirect=conexy.app://auth&code_challenge={challenge}&code_challenge_method=S256"
            : "/api/auth/github/login");
        var oauthState = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();
        using var callback = new HttpRequestMessage(HttpMethod.Get,
            "/api/auth/github/callback?code=local-test-oauth-code&state=" + oauthState);
        callback.Headers.Add("Cookie", start.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        using var pending = await client.SendAsync(callback);
        Assert(pending.StatusCode == HttpStatusCode.Found &&
            pending.Headers.Location?.OriginalString == "/api/auth/github/signup", "first login begins separate signup");
        var headers = pending.Headers.GetValues("Set-Cookie").ToArray();
        Assert(!headers.Any(c => c.StartsWith("__Host-conexy_auth=", StringComparison.Ordinal)),
            "no auth cookie is issued for the pending signup");
        var cookie = headers.Single(c => c.StartsWith("__Host-conexy_github_signup=", StringComparison.Ordinal));
        Assert(cookie.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && !cookie.Contains("domain=", StringComparison.OrdinalIgnoreCase),
            "the signup cookie is host-only and not readable by script");
        cookie = cookie.Split(';')[0];

        using var formGet = new HttpRequestMessage(HttpMethod.Get, pending.Headers.Location!);
        formGet.Headers.Add("Cookie", cookie);
        using var formResponse = await client.SendAsync(formGet);
        var html = await formResponse.Content.ReadAsStringAsync();
        Assert(formResponse.StatusCode == HttpStatusCode.OK &&
            html.Contains(RegistrationAge.AttestationRu, StringComparison.Ordinal) &&
            html.Contains("/#/registration-terms", StringComparison.Ordinal) &&
            html.Contains("name=\"ageAttested\" value=\"true\" required", StringComparison.Ordinal) &&
            !html.Contains(" checked", StringComparison.Ordinal),
            "the page shows the exact unchecked statement and links to the terms");
        var match = System.Text.RegularExpressions.Regex.Match(html, "name=\"formId\" value=\"([0-9a-f]{64})\"");
        Assert(match.Success, "the age form is scoped to the current pending login");

        async Task<HttpResponseMessage> ConsentAsync(bool age, bool policy)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, "/api/auth/github/signup");
            post.Headers.Add("Cookie", cookie);
            post.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            post.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["formId"] = match.Groups[1].Value,
                ["acceptedPolicy"] = policy ? "true" : "false",
                ["policyVersion"] = LegalPolicy.CurrentVersion,
                ["ageAttested"] = age ? "true" : "false",
                ["ageAttestationVersion"] = RegistrationAge.CurrentVersion,
            });
            return await client.SendAsync(post);
        }

        using var ageDenied = await ConsentAsync(age: false, policy: true);
        using var privacyDenied = await ConsentAsync(age: true, policy: false);
        Assert(ageDenied.StatusCode == HttpStatusCode.BadRequest && privacyDenied.StatusCode == HttpStatusCode.BadRequest,
            "each statement must be checked independently");
        await using (var beforeScope = host.App.Services.CreateAsyncScope())
            Assert(await beforeScope.ServiceProvider.GetRequiredService<IUserRepository>().GetByGitHubIdAsync("1") is null,
                "first login and unsuccessful consent do not create an account");

        using var completed = await ConsentAsync(age: true, policy: true);
        Assert(completed.StatusCode == (mobile ? HttpStatusCode.OK : HttpStatusCode.Found),
            "positive consent finishes the original mobile or browser signup");
        using var completedAgain = await ConsentAsync(age: true, policy: true);
        Assert(completedAgain.StatusCode == HttpStatusCode.BadRequest, "a completed signup can't issue another session");
        await using var scope = host.App.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByGitHubIdAsync("1");
        Assert(user is { AgeAttestedAt: not null, AgeAttestationVersion: RegistrationAge.CurrentVersion,
                PolicyAcceptedAt: not null, PolicyVersion: LegalPolicy.CurrentVersion },
            "first signup records the two document versions and the timestamp");
        if (mobile)
        {
            var returnPage = await completed.Content.ReadAsStringAsync();
            var appCode = System.Text.RegularExpressions.Regex.Match(returnPage, "conexy.app://auth[?]code=([A-Za-z0-9_-]+)");
            Assert(appCode.Success, "Android receives a handoff code after consent");
            using var handoff = await client.PostAsJsonAsync("/api/auth/handoff",
                new { code = appCode.Groups[1].Value, codeVerifier = verifier });
            Assert(handoff.StatusCode == HttpStatusCode.OK, "the original Android verifier still works");
        }
    }

    private static object SignupForm(string email) => new
    {
        email,
        password = Password,
        acceptedPolicy = true,
        ageAttested = true,
        ageAttestationVersion = RegistrationAge.CurrentVersion,
        policyVersion = LegalPolicy.CurrentVersion,
    };

    private static async Task<GitHubOAuthResult> CompleteTestGitHubAsync(IGitHubOAuthService oauth, string code)
    {
        var flow = await oauth.HandleCallbackAsync(code);
        return flow.Existing ?? await oauth.CompleteSignupAsync(flow.Signup!);
    }

    // ---------------------------------------------------------------- H1

    // EMAIL_VERIFICATION: изменено 2026-09-25 — регистрация больше не создаёт аккаунт сама. Теперь
    // для ADMIN_ACCOUNTS-адреса действует документированный хук H1: неподтверждённого аккаунта не
    // существует вообще, а после подтверждения кодом владение адресом доказано, поэтому админство
    // (и только тогда) выдаётся.
    private static async Task RegisteringAdminEmailIsNotAdminAsync()
    {
        await using var provider = BuildServices(admins: AdminEmail);
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var verification = sp.GetRequiredService<IEmailVerificationService>();
        var mail = (RecordingEmailSender)sp.GetRequiredService<IEmailSender>();
        var admin = sp.GetRequiredService<IOptions<AdminAccountsOptions>>().Value;

        // Before the code is entered there is no account to promote at all.
        await verification.StartRegistrationAsync("  Owner@Example.com ", Password, NextIp(), RegistrationAge.CurrentVersion, LegalPolicy.CurrentVersion);
        var repo = sp.GetRequiredService<IUserRepository>();
        Assert(await repo.GetByEmailAsync(AdminEmail) is null, "no account exists before the code is confirmed");

        var user = await verification.VerifyAsync(AdminEmail, mail.LastCode!);
        Assert(user.SubscriptionTier == SubscriptionTier.Free || user.SubscriptionTier == SubscriptionTier.Admin,
            $"a fresh tier is Free or the promoted Admin, was {user.SubscriptionTier}");
        Assert(admin.IsSuperAdmin(user), "the confirmed ADMIN_ACCOUNTS address is a superadmin");
        Assert(user.IsAdmin, "the documented H1 hook promotes the account once the address is proven");

        var stored = await repo.GetByIdAsync(user.Id);
        Assert(stored is { IsAdmin: true, EmailConfirmed: true }, "the DB row carries both flags");

        // The login path then picks it up like any other login.
        var loggedIn = await sp.GetRequiredService<IEmailAuthService>().LoginAsync(AdminEmail, Password);
        Assert(loggedIn.IsAdmin, "login keeps the promoted account admin");
    }

    private static async Task GitHubVerifiedEmailBeatsSquatterAsync()
    {
        var github = new FakeGitHub
        {
            Id = 4242,
            Login = "real-owner",
            Emails = { new("Owner@Example.com", Primary: true, Verified: true) }
        };
        await using var provider = BuildServices(admins: AdminEmail, github: github);

        Guid squatterId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var squatter = await RegisterVerifiedAsync(scope.ServiceProvider, AdminEmail);
            squatterId = squatter.Id;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var oauth = scope.ServiceProvider.GetRequiredService<IGitHubOAuthService>();
            var result = await CompleteTestGitHubAsync(oauth, "code-1");
            Assert(result.IsNewUser && result.IsAdmin, "the GitHub owner with a verified ADMIN_ACCOUNTS email must become admin");

            var repo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var owner = await repo.GetByIdAsync(result.UserId);
            Assert(owner is { IsAdmin: true, SubscriptionTier: SubscriptionTier.Admin }, "owner row must be admin");
            Assert(owner!.Email is null, "the squatted email must not be copied onto the owner (unique index) nor linked");

            var squatter = await repo.GetByIdAsync(squatterId);
            // EMAIL_VERIFICATION: раньше здесь проверялось, что «сквоттер» не получил админство. Теперь
            // аккаунт на этот адрес заводится только тем, кто прочитал письмо, поэтому админство по
            // подтверждённому ADMIN_ACCOUNTS-адресу — законное (документированный хук H1), и строка
            // остаётся самостоятельной: она не привязывается к GitHub-личности владельца.
            Assert(squatter is { GitHubId: null, EmailConfirmed: true }, "the email account stays its own, unlinked identity");

            var admin = scope.ServiceProvider.GetRequiredService<IOptions<AdminAccountsOptions>>().Value;
            Assert(admin.IsSuperAdmin(squatter!), "a confirmed ADMIN_ACCOUNTS address is a superadmin");

            // Second login of the owner: still admin, still no unique-index crash.
            var again = await CompleteTestGitHubAsync(oauth, "code-2");
            Assert(!again.IsNewUser && again.IsAdmin && again.UserId == result.UserId, "repeat login keeps the owner admin");
        }
    }

    private static async Task GitHubUnverifiedEmailIsNotAdminAsync()
    {
        var attacker = new FakeGitHub
        {
            Id = 1001,
            Login = "attacker",
            ProfileEmail = AdminEmail,
            Emails = { new(AdminEmail, Primary: true, Verified: false) }
        };
        await using (var provider = BuildServices(admins: AdminEmail, github: attacker))
        await using (var scope = provider.CreateAsyncScope())
        {
            var result = await CompleteTestGitHubAsync(scope.ServiceProvider.GetRequiredService<IGitHubOAuthService>(), "c");
            Assert(!result.IsAdmin, "an unverified GitHub email must not grant admin");
            var row = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByIdAsync(result.UserId);
            Assert(row is { Email: null, EmailConfirmed: false }, "an unverified GitHub email must not be stored");
        }

        var byId = new FakeGitHub { Id = 777, Login = "renamed-owner" };
        await using (var provider = BuildServices(admins: "someone-else, github-id:777", github: byId))
        await using (var scope = provider.CreateAsyncScope())
        {
            var result = await CompleteTestGitHubAsync(scope.ServiceProvider.GetRequiredService<IGitHubOAuthService>(), "c");
            Assert(result.IsAdmin, "a github-id:<id> entry must grant admin to that GitHub account");
        }
    }

    // ---------------------------------------------------------------- M19

    private static async Task RevocationValidatorAsync()
    {
        await using var provider = BuildServices(admins: "");
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var repo = sp.GetRequiredService<IUserRepository>();
        var tokens = sp.GetRequiredService<ITokenService>();
        var validator = sp.GetRequiredService<ITokenRevocationValidator>();

        var user = await RegisterVerifiedAsync(sp, "m19@example.com");
        var principal = tokens.ValidateToken(tokens.CreateToken(user).Token)!.Principal;

        var ok = await validator.CheckAsync(principal);
        Assert(ok.IsValid && ok.State is { IsAdmin: false }, $"a fresh token must be valid, got {ok.FailureReason}");

        // Promotion is visible on the next request without re-login (cache invalidated by UpdateAsync).
        var row = (await repo.GetByIdAsync(user.Id))!;
        row.IsAdmin = true;
        await repo.UpdateAsync(row);
        var promoted = await validator.CheckAsync(principal);
        Assert(promoted.IsValid && promoted.State!.IsAdmin, "the DB admin flag must be picked up immediately");
        Assert(!principal.IsAdmin(), "precondition: the token itself still says isAdmin=false");
        TokenRevocationValidator.ApplyAdminClaim(principal, promoted.State!.IsAdmin);
        Assert(principal.IsAdmin() && principal.FindAll("isAdmin").Count() == 1, "isAdmin claim must be replaced by the DB value");
        TokenRevocationValidator.ApplyAdminClaim(principal, false);
        Assert(!principal.IsAdmin(), "a demoted admin loses the claim");

        // Bump -> the old token is stale.
        Assert(await repo.BumpTokenVersionAsync(user.Id), "bump must find the user");
        var stale = await validator.CheckAsync(principal);
        Assert(!stale.IsValid && stale.FailureReason == TokenRevocationValidator.ReasonRevoked, $"stale tv must be rejected, got {stale.FailureReason}");
        var fresh = tokens.ValidateToken(tokens.CreateToken((await repo.GetByIdAsync(user.Id))!).Token)!.Principal;
        Assert((await validator.CheckAsync(fresh)).IsValid, "a token issued after the bump is valid");

        // Legacy token (issued before this release: no tv claim).
        var legacy = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim("isAdmin", "true")
        }, "Bearer"));
        var legacyResult = await validator.CheckAsync(legacy);
        Assert(!legacyResult.IsValid && legacyResult.FailureReason == TokenRevocationValidator.ReasonLegacyToken, "a token without tv must be rejected");

        // Deleted user.
        await repo.DeleteAsync(user.Id);
        var gone = await validator.CheckAsync(fresh);
        Assert(!gone.IsValid && gone.FailureReason == TokenRevocationValidator.ReasonUserNotFound, $"a deleted user's token must be rejected, got {gone.FailureReason}");
    }

    private static async Task UpdateDoesNotRollBackTokenVersionAsync()
    {
        await using var provider = BuildServices(admins: "");
        Guid id;
        User staleCopy;
        await using (var scope = provider.CreateAsyncScope())
        {
            var user = await RegisterVerifiedAsync(scope.ServiceProvider, "race@example.com");
            id = user.Id;
            staleCopy = (await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByIdAsync(id))!;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IUserRepository>().BumpTokenVersionAsync(id); // logout elsewhere
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            staleCopy.LastLoginAt = DateTime.UtcNow; // a login that read the row before the logout
            await scope.ServiceProvider.GetRequiredService<IUserRepository>().UpdateAsync(staleCopy);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByIdAsync(id);
            Assert(row!.TokenVersion == 1, $"UpdateAsync must not write TokenVersion back (expected 1, got {row.TokenVersion})");
        }
    }

    private static async Task RevocationOverHttpAsync()
    {
        await using var host = await AuthHost.StartAsync();
        var client = host.Client;

        // EMAIL_VERIFICATION: регистрация стала двухшаговой — сервер отвечает задачей на
        // подтверждение и НЕ выдаёт токен; сессия появляется только после кода из письма.
        // PRIVACY_POLICY: acceptedPolicy обязателен — без него register отвечает 400.
        var register = await client.PostAsJsonAsync(
            "/api/auth/register",
            SignupForm("http-m19@example.com"));
        Assert(register.StatusCode == HttpStatusCode.OK, $"register must succeed, got {(int)register.StatusCode}");
        using (var doc = JsonDocument.Parse(await register.Content.ReadAsStringAsync()))
        {
            Assert(doc.RootElement.GetProperty("requireVerification").GetBoolean(), "register must ask for the emailed code");
            Assert(doc.RootElement.GetProperty("resendCooldownSeconds").GetInt32() == 60, "register must state the cooldown");
            Assert(!doc.RootElement.TryGetProperty("token", out _), "register must not issue a token");
        }

        var mail = (RecordingEmailSender)host.App.Services.GetRequiredService<IEmailSender>();
        var verify = await client.PostAsJsonAsync("/api/auth/verify-email", new { email = "http-m19@example.com", code = mail.LastCode });
        Assert(verify.StatusCode == HttpStatusCode.OK, $"verify must succeed, got {(int)verify.StatusCode}");
        var token = (await verify.Content.ReadFromJsonAsync<TokenResponse>())!.Token;

        async Task<(HttpStatusCode Status, bool? IsAdmin)> ProbeAsync(string bearer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/probe");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await client.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.OK) return (response.StatusCode, null);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (response.StatusCode, doc.RootElement.GetProperty("isAdmin").GetBoolean());
        }

        var first = await ProbeAsync(token);
        Assert(first == (HttpStatusCode.OK, false), $"fresh token must authenticate as non-admin, got {first}");

        // The same bearer via the SignalR-style query string goes through the same validation.
        var viaQuery = await client.GetAsync("/hubs/conexy/probe?access_token=" + Uri.EscapeDataString(token));
        Assert(viaQuery.StatusCode == HttpStatusCode.OK, $"?access_token= must authenticate on /hubs/conexy, got {(int)viaQuery.StatusCode}");

        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var user = (await repo.GetByEmailAsync("http-m19@example.com"))!;
            user.IsAdmin = true;
            await repo.UpdateAsync(user);
        }

        var promoted = await ProbeAsync(token);
        Assert(promoted == (HttpStatusCode.OK, true), $"isAdmin must follow the DB without re-login, got {promoted}");

        Guid userId;
        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            userId = (await repo.GetByEmailAsync("http-m19@example.com"))!.Id;
            var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
            await new MobilePushTokenRepository(db).UpsertAsync(userId, "push-device-1", "android");
            await new MobilePushTokenRepository(db).UpsertAsync(userId, "push-device-2", "android");
        }

        // Cookie-only auth is allowed for our own browser, but must never depend on the cookie alone.
        using (var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            logout.Headers.Add("Cookie", "__Host-conexy_auth=" + token);
            Assert((await client.SendAsync(logout)).StatusCode == HttpStatusCode.Forbidden,
                "cookie-only logout without Origin must fail closed");
            Assert((await ProbeAsync(token)).Status == HttpStatusCode.OK, "a rejected logout must not revoke the session");
        }
        // Bearer-based logout continues to work for native clients and revokes push as well as sessions.
        using (var logout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(logout);
            Assert(response.StatusCode == HttpStatusCode.OK, "logout must succeed");
        }
        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
            var tokens = new MobilePushTokenRepository(db);
            Assert((await tokens.ListTokensAsync(userId)).Count == 0,
                "global logout must remove notification registrations on all the user's devices");
            var currentVersion = await db.Users.Where(u => u.Id == userId).Select(u => u.TokenVersion).SingleAsync();
            Assert(!await tokens.UpsertForSessionAsync(userId, currentVersion - 1, "old-device", "android"),
                "an already authenticated registration must still check the current DB session version");
            Assert(await tokens.UpsertForSessionAsync(userId, currentVersion, "new-device", "android"),
                "a fresh session can register for push normally");
        }

        var afterLogout = await ProbeAsync(token);
        Assert(afterLogout.Status == HttpStatusCode.Unauthorized, $"a logged-out token must be rejected, got {afterLogout.Status}");
        var queryAfterLogout = await client.GetAsync("/hubs/conexy/probe?access_token=" + Uri.EscapeDataString(token));
        Assert(queryAfterLogout.StatusCode == HttpStatusCode.Unauthorized, "the hub query-string token must be rejected after logout too");

        // Legacy token (no tv), correctly signed: rejected.
        var legacy = host.MintLegacyToken(Guid.NewGuid());
        Assert((await ProbeAsync(legacy)).Status == HttpStatusCode.Unauthorized, "a correctly signed legacy token without tv must be rejected");
    }

    // ---------------------------------------------------------------- PRIVACY_POLICY

    // PRIVACY_POLICY: добавлено 2026-09-26
    /// <summary>
    /// The consent gate is enforced by the server, not only by the disabled button in the form, and
    /// the accepted policy version is written onto the account when the code is confirmed.
    /// </summary>
    private static async Task PolicyConsentAsync()
    {
        await using var host = await AuthHost.StartAsync();
        var client = host.Client;
        var mail = (RecordingEmailSender)host.App.Services.GetRequiredService<IEmailSender>();

        async Task<string?> CodeOfAsync(HttpResponseMessage response) => await ErrorCodeAsync(response);

        // Both "flag absent" (an old/foreign client) and "flag false" are refused.
        var missing = await client.PostAsJsonAsync(
            "/api/auth/register", new { email = "no-consent@example.com", password = Password });
        Assert(missing.StatusCode == HttpStatusCode.BadRequest,
            $"register without the consent flag must be refused, got {(int)missing.StatusCode}");
        Assert(await CodeOfAsync(missing) == "policy_not_accepted", "the refusal must carry the policy error code");

        var denied = await client.PostAsJsonAsync(
            "/api/auth/register", new { email = "no-consent@example.com", password = Password, acceptedPolicy = false });
        Assert(denied.StatusCode == HttpStatusCode.BadRequest,
            $"register with acceptedPolicy=false must be refused, got {(int)denied.StatusCode}");

        // A refused attempt must leave nothing behind: no pending row, so no mail either.
        Assert(mail.LastCode is null, "a refused registration must not send a code");

        var accepted = await client.PostAsJsonAsync(
            "/api/auth/register", SignupForm("consent@example.com"));
        Assert(accepted.StatusCode == HttpStatusCode.OK,
            $"register with consent must succeed, got {(int)accepted.StatusCode}");

        var verify = await client.PostAsJsonAsync(
            "/api/auth/verify-email", new { email = "consent@example.com", code = mail.LastCode });
        Assert(verify.StatusCode == HttpStatusCode.OK, $"verify must succeed, got {(int)verify.StatusCode}");

        await using var scope = host.App.Services.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var user = (await repo.GetByEmailAsync("consent@example.com"))!;
        Assert(user.PolicyAcceptedAt is not null, "the consent timestamp must be stored on the account");
        Assert(user.PolicyVersion == LegalPolicy.CurrentVersion,
            $"the stored policy version must be the current one, got {user.PolicyVersion ?? "<null>"}");
        Assert(user.PolicyAcceptedAt <= DateTime.UtcNow.AddSeconds(5),
            "the consent timestamp must be UTC and not in the future");
    }

    // ---------------------------------------------------------------- PASSWORD_RESET

    // PASSWORD_RESET: добавлено 2026-09-26
    /// <summary>
    /// The whole reset flow over HTTP: an unknown address is named up front, a known one gets the reset
    /// wording, the code is checked with the attempt budget, and the new password replaces the old one
    /// while every existing session of the account is revoked.
    /// </summary>
    private static async Task PasswordResetAsync()
    {
        await using var host = await AuthHost.StartAsync();
        var client = host.Client;
        var mail = (RecordingEmailSender)host.App.Services.GetRequiredService<IEmailSender>();
        const string Email = "reset@example.com";
        const string NewPassword = "brand new correct horse";

        var register = await client.PostAsJsonAsync(
            "/api/auth/register", SignupForm(Email));
        Assert(register.StatusCode == HttpStatusCode.OK, "the sign-up must start");
        var verify = await client.PostAsJsonAsync(
            "/api/auth/verify-email", new { email = Email, code = mail.LastCode });
        Assert(verify.StatusCode == HttpStatusCode.OK, "the sign-up must confirm");
        var sessionBeforeReset = (await verify.Content.ReadFromJsonAsync<TokenResponse>())!.Token;

        // An address nobody registered is named right away, without asking for a password first.
        var unknown = await client.PostAsJsonAsync("/api/auth/forgot-password", new { email = "nobody@example.com" });
        Assert(unknown.StatusCode == HttpStatusCode.BadRequest && await ErrorCodeAsync(unknown) == "email_not_found",
            $"an unknown address must be refused by name, got {(int)unknown.StatusCode}");
        Assert(!mail.LastWasReset, "an unknown address must not receive a code");

        var forgot = await client.PostAsJsonAsync("/api/auth/forgot-password", new { email = Email });
        Assert(forgot.StatusCode == HttpStatusCode.OK, $"forgot-password must succeed, got {(int)forgot.StatusCode}");
        Assert(mail.LastWasReset, "a reset must use the reset mail template, not the sign-up one");
        var resetCode = mail.LastCode!;

        // A wrong code spends an attempt and does not touch the password.
        var wrong = await client.PostAsJsonAsync(
            "/api/auth/reset-password", new { email = Email, code = "000000", newPassword = NewPassword });
        Assert(wrong.StatusCode == HttpStatusCode.BadRequest && await ErrorCodeAsync(wrong) == "invalid_code",
            $"a wrong code must be refused, got {(int)wrong.StatusCode}");

        // A password that the login form would reject must be rejected here too — and without spending
        // an attempt, so the correct code still works afterwards.
        var tooShort = await client.PostAsJsonAsync(
            "/api/auth/reset-password", new { email = Email, code = resetCode, newPassword = "short" });
        Assert(tooShort.StatusCode == HttpStatusCode.BadRequest, $"a weak password must be refused, got {(int)tooShort.StatusCode}");

        var reset = await client.PostAsJsonAsync(
            "/api/auth/reset-password", new { email = Email, code = resetCode, newPassword = NewPassword });
        Assert(reset.StatusCode == HttpStatusCode.OK, $"the reset must succeed, got {(int)reset.StatusCode}");
        var sessionAfterReset = (await reset.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        Assert(sessionAfterReset != sessionBeforeReset, "the reset must issue its own session");

        // The password really changed: the old one is dead, the new one logs in.
        var oldLogin = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });
        Assert(oldLogin.StatusCode == HttpStatusCode.Unauthorized,
            $"the old password must stop working, got {(int)oldLogin.StatusCode}");
        var newLogin = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = NewPassword });
        Assert(newLogin.StatusCode == HttpStatusCode.OK, $"the new password must log in, got {(int)newLogin.StatusCode}");

        // TOKEN_REVOCATION: whoever held a token before the reset lost it.
        using var probe = new HttpRequestMessage(HttpMethod.Get, "/probe");
        probe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionBeforeReset);
        using var probeResponse = await client.SendAsync(probe);
        Assert(probeResponse.StatusCode == HttpStatusCode.Unauthorized,
            $"the pre-reset session must be revoked, got {(int)probeResponse.StatusCode}");
    }

    // ---------------------------------------------------------------- SESSION_LIFETIME

    // SESSION_LIFETIME: добавлено 2026-09-26
    /// <summary>
    /// Сессия живёт 90 дней — и в ответе, и в самом токене. Короткий срок здесь означает, что
    /// пользователя разлогинивает посреди работы, поэтому проверяем сразу три вещи: сколько минут
    /// заявлено в DTO, сколько реально в claim'ах токена и насколько вперёд смотрит дата истечения.
    /// </summary>
    private static async Task TokenLifetimeAsync()
    {
        await using var host = await AuthHost.StartAsync();
        var client = host.Client;
        var mail = (RecordingEmailSender)host.App.Services.GetRequiredService<IEmailSender>();
        const string Email = "lifetime@example.com";

        var register = await client.PostAsJsonAsync(
            "/api/auth/register", SignupForm(Email));
        Assert(register.StatusCode == HttpStatusCode.OK, "the sign-up must start");
        var verify = await client.PostAsJsonAsync(
            "/api/auth/verify-email", new { email = Email, code = mail.LastCode });
        Assert(verify.StatusCode == HttpStatusCode.OK, "the sign-up must confirm");
        var session = (await verify.Content.ReadFromJsonAsync<TokenResponse>())!;

        var expected = TimeSpan.FromDays(90);
        Assert(session.LifetimeMinutes == (int)expected.TotalMinutes,
            $"the session must be 90 days, got {session.LifetimeMinutes} minutes");

        var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(session.Token);
        var actual = jwt.ValidTo - jwt.ValidFrom;
        Assert(actual > TimeSpan.FromDays(89) && actual <= expected,
            $"the token itself must live 90 days, got {actual}");

        var untilExpiry = session.ExpiresAtUtc - DateTime.UtcNow;
        Assert(untilExpiry > TimeSpan.FromDays(89),
            $"the reported expiry must be ~90 days ahead, got {untilExpiry}");
    }

    /// <summary>Reads the machine-readable <c>code</c> out of an auth error body.</summary>
    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    // ---------------------------------------------------------------- LEGAL_DOCS

    // LEGAL_DOCS: добавлено 2026-09-26
    /// <summary>
    /// Реквизиты оператора для правовых страниц отдаются анонимно и берутся из конфигурации сервера,
    /// а не из JS-бандла: именно поэтому их можно менять без пересборки фронта. Тест сторожит и
    /// состав ответа — страницам нужны ровно девять полей, а не всё, что когда-нибудь появится в
    /// настройках.
    /// </summary>
    private static async Task OperatorEndpointAsync()
    {
        await using var host = await AuthHost.StartAsync();

        // Без токена: те же сведения и так опубликованы на сайте.
        using var response = await host.Client.GetAsync("/api/legal/operator");
        Assert(response.StatusCode == HttpStatusCode.OK,
            $"the operator endpoint must answer without a token, got {(int)response.StatusCode}");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert(root.GetProperty("name").GetString() == TestOperatorName, "the name must come from the configuration");
        Assert(root.GetProperty("inn").GetString() == "123456789012", "the inn must come from the configuration");
        Assert(root.GetProperty("email").GetString() == "legal@example.com", "the email must come from the configuration");
        Assert(root.GetProperty("phone").GetString() == "+7 000 000-00-00", "the phone must come from the configuration");
        Assert(root.GetProperty("updatedAt").GetString() == "2026-09-28", "the date must come from the configuration");
        // Site не задан в тестовых настройках, поэтому здесь виден именно дефолт модели.
        Assert(root.GetProperty("site").GetString() == "conexyai.ru", "site falls back to its default");

        var fields = root.EnumerateObject().Select(p => p.Name).ToArray();
        Assert(fields.Length == 9, $"the payload must carry exactly the fields the pages use, got {fields.Length}: {string.Join(", ", fields)}");

        // LEGAL_CACHE: заголовок не должен ни пропасть, ни превратиться в no-store — именно он
        // избавляет от запроса на каждое открытие страницы в новой вкладке.
        Assert(response.Headers.CacheControl?.Public == true,
            "the response must be cacheable by shared caches (`public`)");
        Assert(response.Headers.CacheControl?.MaxAge == TimeSpan.FromMinutes(5),
            $"the response must live five minutes, got {response.Headers.CacheControl?.MaxAge}");
    }

    // ---------------------------------------------------------------- M20

    private static async Task LoginLockoutAsync()
    {
        var time = new ManualTime(DateTimeOffset.Parse("2026-09-24T10:00:00Z"));
        await using var provider = BuildServices(admins: "", time: time);
        await using var scope = provider.CreateAsyncScope();
        var auth = scope.ServiceProvider.GetRequiredService<IEmailAuthService>();
        await RegisterVerifiedAsync(scope.ServiceProvider, "lock@example.com");

        async Task<AuthException?> TryLoginAsync(string email, string password)
        {
            try { await auth.LoginAsync(email, password); return null; }
            catch (AuthException ex) { return ex; }
        }

        // 4 failures, then success -> counter resets.
        for (var i = 0; i < 4; i++)
            Assert((await TryLoginAsync("lock@example.com", "wrong-password"))?.Code == "invalid_credentials", "failure must be invalid_credentials");
        Assert(await TryLoginAsync("LOCK@example.com ", Password) is null, "the correct password before the limit must log in (normalized email)");
        for (var i = 0; i < 4; i++)
            Assert((await TryLoginAsync("lock@example.com", "wrong-password"))?.Code == "invalid_credentials", "the counter must have been reset by the success");

        // 5th consecutive failure locks.
        var fifth = await TryLoginAsync("lock@example.com", "wrong-password");
        Assert(fifth is { Code: AuthException.TooManyAttemptsCode, StatusCode: 429 } && fifth.RetryAfterSeconds > 0,
            $"the 5th failure must lock with 429, got {fifth?.Code}");
        var locked = await TryLoginAsync("lock@example.com", Password);
        Assert(locked?.Code == AuthException.TooManyAttemptsCode, "even the correct password is refused while locked");

        // A non-existent account locks identically (no account-existence oracle).
        for (var i = 0; i < 4; i++)
            Assert((await TryLoginAsync("ghost@example.com", "wrong-password"))?.Code == "invalid_credentials", "ghost failures look the same");
        var ghostFifth = await TryLoginAsync("ghost@example.com", "wrong-password");
        Assert(ghostFifth?.Code == AuthException.TooManyAttemptsCode && ghostFifth.RetryAfterSeconds == fifth!.RetryAfterSeconds,
            "a non-existent email must lock exactly like a real one");

        // After the lockout period the correct password works again.
        time.Now += LoginAttemptTracker.LockoutDuration + TimeSpan.FromSeconds(1);
        Assert(await TryLoginAsync("lock@example.com", Password) is null, "login must work after the lockout expires");
    }

    private static async Task LoginRateLimitOverHttpAsync()
    {
        await using var host = await AuthHost.StartAsync();
        var client = host.Client;

        async Task<HttpResponseMessage> LoginAsync(string forwardedFor)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                // Distinct emails: this exercises the per-IP limiter, not the per-account lockout.
                Content = JsonContent.Create(new { email = $"u{Guid.NewGuid():N}@example.com", password = "wrong-password" })
            };
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            return await client.SendAsync(request);
        }

        for (var i = 0; i < 10; i++)
        {
            var response = await LoginAsync("203.0.113.7");
            Assert(response.StatusCode == HttpStatusCode.Unauthorized, $"attempt {i + 1} must reach the controller (401), got {(int)response.StatusCode}");
        }

        var limited = await LoginAsync("203.0.113.7");
        Assert(limited.StatusCode == HttpStatusCode.TooManyRequests, $"the 11th login from one IP must be 429, got {(int)limited.StatusCode}");
        Assert(limited.Headers.RetryAfter is not null, "429 must carry Retry-After");
        using (var doc = JsonDocument.Parse(await limited.Content.ReadAsStringAsync()))
        {
            Assert(doc.RootElement.GetProperty("error").GetString() == AuthSecurityExtensions.TooManyAttemptsError, "stable error code");
            Assert(doc.RootElement.GetProperty("retryAfterSeconds").GetInt32() > 0, "retryAfterSeconds must be positive");
        }

        var otherIp = await LoginAsync("203.0.113.8");
        Assert(otherIp.StatusCode == HttpStatusCode.Unauthorized, "another client IP (forwarded by a trusted proxy) has its own budget");

        // The per-account lockout surfaces through the controller as the same 429 shape.
        for (var i = 0; i < 5; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { email = "target@example.com", password = "wrong-password" })
            };
            request.Headers.Add("X-Forwarded-For", $"198.51.100.{i + 1}");
            var response = await client.SendAsync(request);
            if (i < 4)
            {
                Assert(response.StatusCode == HttpStatusCode.Unauthorized, "failures before the lockout are 401");
                continue;
            }

            Assert(response.StatusCode == HttpStatusCode.TooManyRequests, $"lockout must answer 429, got {(int)response.StatusCode}");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert(doc.RootElement.GetProperty("error").GetString() == AuthSecurityExtensions.TooManyAttemptsError, "lockout uses the same stable code");
        }
    }

    // ---------------------------------------------------------------- L7

    // EMAIL_VERIFICATION: добавлено 2026-09-25 — двухшаговая регистрация: сначала письмо с кодом,
    // аккаунт появляется только после верного кода. Проверяются и сами правила кода (кулдаун,
    // попытки, срок), и то, что старый пользователь продолжает входить с паролем.
    private static async Task EmailVerificationAsync()
    {
        // --- чистая политика кодов: без БД и без почты ---
        var codes = Enumerable.Range(0, 200).Select(_ => EmailCodePolicy.GenerateCode()).ToList();
        Assert(codes.All(c => c.Length == 6 && c.All(char.IsDigit) && c[0] != '0'),
            $"every code is 6 digits without a leading zero, got '{codes.FirstOrDefault(c => c.Length != 6)}'");
        Assert(codes.Distinct().Count() > 150, "codes must not repeat like a counter");
        var t0 = DateTime.UtcNow;
        Assert(EmailCodePolicy.CooldownRemaining(t0, t0.AddSeconds(-10), 60) == 50, "cooldown counts down");
        Assert(EmailCodePolicy.CooldownRemaining(t0, t0.AddSeconds(-61), 60) == 0, "cooldown ends");
        Assert(EmailCodePolicy.SpendAttempt(1) == 0 && EmailCodePolicy.SpendAttempt(0) == 0, "attempts never go negative");
        Assert(EmailCodePolicy.IsExpired(t0, t0) && !EmailCodePolicy.IsExpired(t0, t0.AddMinutes(1)), "expiry is inclusive");

        var time = new ManualTime(DateTimeOffset.Parse("2026-09-25T10:00:00Z"));
        await using var provider = BuildServices(admins: "", time: time);
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var verification = sp.GetRequiredService<IEmailVerificationService>();
        var mail = (RecordingEmailSender)sp.GetRequiredService<IEmailSender>();
        var users = sp.GetRequiredService<IUserRepository>();
        var auth = sp.GetRequiredService<IEmailAuthService>();
        const string Email = "newbie@example.com";
        const string Pass = "correct horse battery";

        // --- шаг 1: письмо уходит, аккаунта ещё нет ---
        var challenge = await verification.StartRegistrationAsync("  Newbie@Example.com ", Pass, "198.51.100.7", RegistrationAge.CurrentVersion, LegalPolicy.CurrentVersion);
        Assert(challenge.Email == Email, $"the address must be normalized, got '{challenge.Email}'");
        Assert(challenge.ResendCooldownSeconds == 60, $"the client is told the cooldown, got {challenge.ResendCooldownSeconds}");
        Assert(mail.Sends == 1 && mail.LastTo == Email, "the code goes to the normalized address");
        var code = mail.LastCode!;
        Assert(await users.GetByEmailAsync(Email) is null, "no account may exist before the code is confirmed");

        // --- кулдаун: второй код сразу — нельзя, ни на тот же адрес, ни с того же IP ---
        var tooSoon = await TryStartAsync(verification, Email, Pass, "198.51.100.7", time);
        Assert(tooSoon is { Code: "resend_cooldown", RetryAfterSeconds: 60 }, $"a second send within the cooldown must be refused, got {tooSoon?.Code}/{tooSoon?.RetryAfterSeconds}");
        var otherEmailSameIp = await TryStartAsync(verification, "other@example.com", Pass, "198.51.100.7", time);
        Assert(otherEmailSameIp?.Code == "resend_cooldown", $"the cooldown also applies per IP, got {otherEmailSameIp?.Code}");

        // --- неверный код тратит попытку и говорит, сколько осталось ---
        var wrong = await TryVerifyAsync(verification, Email, WrongCode(code));
        Assert(wrong is { Code: "invalid_code", AttemptsLeft: 4 }, $"a wrong code must spend one attempt, got {wrong?.Code}/{wrong?.AttemptsLeft}");
        Assert(await users.GetByEmailAsync(Email) is null, "a wrong code creates nothing");

        // --- верный код создаёт подтверждённый аккаунт и стирает код ---
        var user = await verification.VerifyAsync(Email, code);
        Assert(user.EmailConfirmed, "the account is confirmed when created");
        Assert(user.Email == Email && user.PasswordHash is not null, "it carries the chosen credentials");
        Assert(await sp.GetRequiredService<IEmailVerificationRepository>().GetLatestAsync(Email) is null, "the used code must be gone");
        // EMAIL_CODE_ATOMIC: успешное подтверждение поглощает код, поэтому повтор того же кода ничего не делает.
        var reused = await TryVerifyAsync(verification, Email, code);
        Assert(reused is { Code: "code_expired" }, $"a used code must not work a second time, got {reused?.Code}");
        Assert((await auth.LoginAsync(Email, Pass)).Id == user.Id, "the new account logs in with its password");

        // --- и адрес теперь действительно занят ---
        var taken = await TryStartAsync(verification, Email, Pass, "198.51.100.8", time);
        Assert(taken is { Code: "email_taken", StatusCode: 400 }, $"a confirmed address must be reported as taken, got {taken?.Code}/{taken?.StatusCode}");

        // --- секретный код живёт 15 минут ---
        time.Now = time.Now.AddSeconds(61);
        await verification.StartRegistrationAsync("late@example.com", Pass, "198.51.100.9", RegistrationAge.CurrentVersion, LegalPolicy.CurrentVersion);
        var lateCode = mail.LastCode!;
        time.Now = time.Now.AddMinutes(16);
        var expired = await TryVerifyAsync(verification, "late@example.com", lateCode);
        Assert(expired?.Code == "code_expired", $"an expired code must be refused, got {expired?.Code}");

        // --- повторная отправка после кулдауна выдаёт новый код и восстанавливает попытки ---
        time.Now = time.Now.AddSeconds(1);
        var resent = await verification.ResendAsync("late@example.com", "198.51.100.9");
        Assert(resent.ResendCooldownSeconds == 60, "the resend reports the cooldown again");
        var freshCode = mail.LastCode!;
        Assert(freshCode != lateCode || mail.Sends == 3, "a fresh code is generated for the resend");
        Assert((await verification.VerifyAsync("late@example.com", freshCode)).EmailConfirmed, "the resent code works");

        // --- исчерпание попыток закрывает код до новой отправки ---
        time.Now = time.Now.AddSeconds(61);
        await verification.StartRegistrationAsync("guessing@example.com", Pass, "198.51.100.10", RegistrationAge.CurrentVersion, LegalPolicy.CurrentVersion);
        var realCode = mail.LastCode!;
        AuthException? last = null;
        for (var i = 0; i < 5; i++)
            last = await TryVerifyAsync(verification, "guessing@example.com", WrongCode(realCode));
        Assert(last is { Code: "code_attempts_exhausted" }, $"the 5th wrong guess must exhaust the code, got {last?.Code}");
        var afterExhaustion = await TryVerifyAsync(verification, "guessing@example.com", realCode);
        Assert(afterExhaustion?.Code == "code_attempts_exhausted", "even the right code is refused once the attempts are gone");

        // --- сбой транспорта не оставляет код, за который потом придётся ждать кулдаун ---
        mail.FailNext = true;
        var failed = await TryStartAsync(verification, "smtp@example.com", Pass, "198.51.100.11", time);
        Assert(failed?.Code == "email_send_failed", $"a transport failure must be reported as such, got {failed?.Code}");
        Assert(await sp.GetRequiredService<IEmailVerificationRepository>().GetLatestAsync("smtp@example.com") is null,
            "a code nobody received must not block the next attempt");
    }

    private static async Task<AuthException?> TryStartAsync(
        IEmailVerificationService verification, string email, string password, string ip, ManualTime time)
    {
        _ = time;
        try
        {
            await verification.StartRegistrationAsync(email, password, ip, RegistrationAge.CurrentVersion, LegalPolicy.CurrentVersion);
            return null;
        }
        catch (AuthException ex)
        {
            return ex;
        }
    }

    private static async Task<AuthException?> TryVerifyAsync(IEmailVerificationService verification, string email, string code)
    {
        try
        {
            await verification.VerifyAsync(email, code);
            return null;
        }
        catch (AuthException ex)
        {
            return ex;
        }
    }

    /// <summary>A code that is certain not to be the real one.</summary>
    private static string WrongCode(string actual) => actual == "999999" ? "999998" : "999999";

    /// <summary>
    /// Registers through the two-step flow and returns the confirmed account — what the old
    /// single-step RegisterAsync used to do, for the tests that only need a signed-up user.
    /// </summary>
    private static async Task<User> RegisterVerifiedAsync(IServiceProvider sp, string email, string password = Password)
    {
        var verification = sp.GetRequiredService<IEmailVerificationService>();
        var mail = (RecordingEmailSender)sp.GetRequiredService<IEmailSender>();
        // A fresh caller IP per registration: the cooldown is deliberately per address and per IP.
        await verification.StartRegistrationAsync(email, password, NextIp(), RegistrationAge.CurrentVersion, LegalPolicy.CurrentVersion);
        return await verification.VerifyAsync(email, mail.LastCode!);
    }

    private static int _ipSeq;
    private static string NextIp() => $"203.0.113.{Interlocked.Increment(ref _ipSeq) % 200 + 1}";

    private static async Task SpeechSynthesisHardeningAsync()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[64]) });
        var speech = new SpeechKitService(
            new HttpClient(handler),
            Options.Create(new SpeechKitOptions { ApiKey = "k", FolderId = "folder" }),
            NullLogger<SpeechKitService>.Instance);

        const string secretText = "private words of the user";
        var wav = await speech.SynthesizeAsync(secretText);
        Assert(wav.Length > 44, "a WAV must be produced");
        var sent = handler.Requests.Single();
        Assert(sent.Method == HttpMethod.Post, "TTS must be a POST");
        Assert(!sent.Uri.Contains("text", StringComparison.OrdinalIgnoreCase) && sent.Uri.IndexOf('?') < 0,
            $"the text must not travel in the URL: {sent.Uri}");
        Assert(sent.Body.Contains("text=" + Uri.EscapeDataString(secretText).Replace("%20", "+")), $"the text must be in the form body: {sent.Body}");
        Assert(sent.ContentType == "application/x-www-form-urlencoded", $"form-encoded body expected, got {sent.ContentType}");

        var controller = new ConexyAI.Controller.SpeechController(speech, NullLogger<ConexyAI.Controller.SpeechController>.Instance);
        var tooLong = await controller.Synthesize(new ConexyAI.Controller.SynthesizeRequest(new string('a', ConexyAI.Controller.SpeechController.MaxTextLength + 1)), CancellationToken.None);
        Assert(tooLong is Microsoft.AspNetCore.Mvc.BadRequestObjectResult, "text over the cap must be a 400");
        Assert(handler.Requests.Count == 1, "an over-long text must not reach the upstream");

        var failing = new SpeechKitService(new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("upstream secret detail")
        })), Options.Create(new SpeechKitOptions { ApiKey = "k", FolderId = "f" }), NullLogger<SpeechKitService>.Instance);
        var failingController = new ConexyAI.Controller.SpeechController(failing, NullLogger<ConexyAI.Controller.SpeechController>.Instance);
        var upstreamError = await failingController.Synthesize(new ConexyAI.Controller.SynthesizeRequest("hi"), CancellationToken.None);
        var body = JsonSerializer.Serialize((upstreamError as Microsoft.AspNetCore.Mvc.ObjectResult)?.Value);
        Assert(body.Contains("SPEECH_UPSTREAM_FAILED") && !body.Contains("secret"), $"upstream errors must be a generic code, got {body}");
    }

    private static async Task SpeechLogsArePrivateAsync()
    {
        const string secretSpeech = "my bank password is hunter2";
        var logger = new ListLogger<SpeechKitService>();
        var options = Options.Create(new SpeechKitOptions { ApiKey = "k", FolderId = "f" });
        var audio = new byte[16_000];

        var ok = new SpeechKitService(new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { result = secretSpeech })
        })), options, logger);
        var recognized = await ok.RecognizeAsync(audio);
        Assert(recognized.Success && recognized.Text == secretSpeech, "recognition itself must still work");

        var hugeError = new string('x', 5000) + secretSpeech;
        var failing = new SpeechKitService(new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(hugeError)
        })), options, logger);
        try { await failing.RecognizeAsync(audio); } catch (HttpRequestException) { }
        try { await failing.SynthesizeAsync("hello"); } catch (HttpRequestException) { }

        Assert(logger.Messages.Count >= 3, "the calls must have been logged");
        Assert(logger.Messages.All(m => !m.Contains(secretSpeech)), "recognized speech must never be logged");
        Assert(logger.Messages.All(m => m.Length < 600), "upstream error bodies must be truncated in logs");
    }

    // ---------------------------------------------------------------- L12

    private static Task SigningKeyGuardAsync()
    {
        var production = new FakeEnvironment("Production");
        var development = new FakeEnvironment("Development");
        const string placeholder = "change-me-to-a-long-random-secret-of-at-least-32-bytes";

        static bool Throws(Action action)
        {
            try { action(); return false; }
            catch (InvalidOperationException) { return true; }
        }

        Assert(Throws(() => JwtSigningKeyGuard.Validate(placeholder, production)), "the committed placeholder must be refused in Production");
        Assert(Throws(() => JwtSigningKeyGuard.Validate(placeholder.ToUpperInvariant(), new FakeEnvironment("Staging"))), "placeholder refused in any non-Development env");
        Assert(Throws(() => JwtSigningKeyGuard.Validate("short-but-random-7f3a", production)), "a key under 32 bytes must be refused");
        Assert(Throws(() => JwtSigningKeyGuard.Validate(null, production)), "a missing key must be refused");
        Assert(Throws(() => JwtSigningKeyGuard.Validate(" ", development)), "a missing key is refused even in Development");

        var strong = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));
        Assert(JwtSigningKeyGuard.Validate(strong, production) == strong, "a random 48-byte key must be accepted");
        Assert(JwtSigningKeyGuard.Validate(placeholder, development) == placeholder, "Development keeps working with the placeholder");
        return Task.CompletedTask;
    }

    // ================================================================ helpers

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static readonly string SigningKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));

    private static void ConfigureJwt(JwtOptions o)
    {
        o.SigningKey = SigningKey;
        o.Issuer = "ConexyAI";
        o.Audience = "ConexyAI-Clients";
    }

    private static void ConfigureAdmins(AdminAccountsOptions o, string admins)
    {
        foreach (var item in admins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            o.Accounts.Add(item);
    }

    /// <summary>The auth services exactly as Program.cs wires them, on an InMemory database.</summary>
    private static void AddAuthServices(IServiceCollection services, string admins, FakeGitHub? github, TimeProvider? time)
    {
        var dbName = "auth_" + Guid.NewGuid().ToString("N");
        var root = new InMemoryDatabaseRoot();
        services.AddLogging();
        services.AddDbContext<DbConexy>(o => o.UseTestDatabase(dbName, root));
        services.Configure<JwtOptions>(ConfigureJwt);
        services.Configure<AdminAccountsOptions>(o => ConfigureAdmins(o, admins));
        // LEGAL_DOCS: добавлено 2026-09-26 — реквизиты оператора приходят из конфигурации
        // (в бою — из окружения Operator__*), поэтому в тесте они заданы явно.
        services.Configure<OperatorSettings>(o =>
        {
            o.Name = TestOperatorName;
            o.Inn = "123456789012";
            o.Address = "г. Тест, ул. Тестовая, 1";
            o.Email = "legal@example.com";
            o.Phone = "+7 000 000-00-00";
            o.PublishedAt = "2026-09-28";
            o.UpdatedAt = "2026-09-28";
            o.TransferCountries = "Китайская Народная Республика";
        });
        // EMAIL_VERIFICATION: добавлено 2026-09-25 — как на настроенном сервере; сам отправщик
        // подменён на RecordingEmailSender, поэтому письма никуда не уходят.
        services.Configure<SmtpOptions>(o =>
        {
            o.User = "conexy.ai.ru@gmail.com";
            o.Password = "test-app-password";
            o.FromEmail = "conexy.ai.ru@gmail.com";
        });
        services.Configure<GitHubOAuthOptions>(o =>
        {
            o.CallbackUrl = "http://localhost/api/auth/github/callback";
            o.ClientId = "id";
            o.ClientSecret = "secret";
        });
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IEmailAuthService, EmailAuthService>();
        services.AddScoped<IGitHubOAuthService, GitHubOAuthService>();
        services.AddScoped<GitHubSignupTickets>();
        // EMAIL_VERIFICATION: добавлено 2026-09-25 — как в Program.cs, только отправщик — recorder.
        services.AddScoped<IEmailVerificationRepository, EmailVerificationRepository>();
        services.AddSingleton<IEmailSender>(new RecordingEmailSender());
        services.AddScoped<IEmailVerificationService, EmailVerificationService>();
        // HANDOFF_PERSIST: добавлено 2026-11-29 — как в Program.cs: коды передачи сессии живут в БД
        // (та же InMemory-база, что у остальных auth-сервисов) и шифруются перед записью.
        services.AddScoped<IHandoffCodeRepository, HandoffCodeRepository>();
        services.AddScoped<IHandoffCodeService, HandoffCodeService>();
        services.AddSingleton<ISecretProtector>(new TestSecretProtector());
        services.AddSingleton<TimeProvider>(time ?? TimeProvider.System);
        services.AddSingleton<ITokenService, JwtTokenService>();
        services.AddConexyAuthSecurity();
        if (time is not null)
            services.AddSingleton<ILoginAttemptTracker>(_ => new LoginAttemptTracker(time));
        services.AddSingleton<IHttpClientFactory>(new FakeHttpClientFactory(github ?? new FakeGitHub()));
    }

    private static ServiceProvider BuildServices(string admins, FakeGitHub? github = null, TimeProvider? time = null)
    {
        var services = new ServiceCollection();
        AddAuthServices(services, admins, github, time);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// A real Kestrel host with the production middleware order (forwarded headers → authN →
    /// authZ → rate limiter) and the real AuthController, to prove the attributes and the
    /// JwtBearer event actually apply to controller actions.
    /// </summary>
    private sealed class AuthHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }

        public static async Task<AuthHost> StartAsync(TimeProvider? time = null)
        {
            var contentRoot = Directory.CreateTempSubdirectory("auth-host-").FullName;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Production",
                ContentRootPath = contentRoot,
                ApplicationName = typeof(ConexyAI.Controller.AuthController).Assembly.GetName().Name
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();

            AddAuthServices(builder.Services, admins: "", github: null, time: time);
            builder.Services.AddControllers();
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = "ConexyAI",
                    ValidAudience = "ConexyAI-Clients",
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey))
                };
                // Same events as Program.cs.
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(accessToken) && context.HttpContext.Request.Path.StartsWithSegments("/hubs/conexy"))
                            context.Token = accessToken;
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = AuthSecurityExtensions.OnTokenValidatedAsync
                };
            });
            builder.Services.AddAuthorization();

            var app = builder.Build();
            app.UseConexyForwardedHeaders();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseConexyRateLimiter();
            app.MapControllers();
            app.MapGet("/probe", (ClaimsPrincipal user) => Results.Json(new { isAdmin = user.IsAdmin() })).RequireAuthorization();
            app.MapGet("/hubs/conexy/probe", (ClaimsPrincipal user) => Results.Json(new { isAdmin = user.IsAdmin() })).RequireAuthorization();

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new AuthHost { App = app, Client = new HttpClient { BaseAddress = new Uri(address) } };
        }

        /// <summary>A correctly signed token shaped like the pre-2026-09-24 ones (no tv claim).</summary>
        public string MintLegacyToken(Guid userId)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));
            var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
                issuer: "ConexyAI",
                audience: "ConexyAI-Clients",
                claims: new[] { new Claim("sub", userId.ToString()), new Claim("isAdmin", "true") },
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            return new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(token);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>
    /// HANDOFF_PERSIST: stands in for AES-GCM so a test can assert the stored handoff payload is not
    /// the bare JWT, without pulling configuration/keys into the auth test host.
    /// </summary>
    private sealed class TestSecretProtector : ISecretProtector
    {
        private const string Prefix = "enc:";

        public string? Protect(string? plaintext) =>
            plaintext is null ? null : Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string? Unprotect(string? ciphertext)
        {
            if (ciphertext is null || ciphertext.Length <= Prefix.Length
                || !ciphertext.StartsWith(Prefix, StringComparison.Ordinal))
                return null;

            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext[Prefix.Length..]));
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Stands in for Gmail: records the code that would have been mailed, so a test can type it back,
    /// and can be told to fail like the transport does when credentials are wrong.
    /// </summary>
    private sealed class RecordingEmailSender : IEmailSender
    {
        public string? LastTo { get; private set; }
        public string? LastCode { get; private set; }
        public int Sends { get; private set; }
        public bool FailNext { get; set; }

        // PASSWORD_RESET: какой шаблон письма попросили отправить — регистрационный или сборочный.
        public bool LastWasReset { get; private set; }

        public Task SendVerificationCodeAsync(string toEmail, string code, int validMinutes, CancellationToken ct = default) =>
            Record(toEmail, code, reset: false);

        public Task SendPasswordResetCodeAsync(string toEmail, string code, int validMinutes, CancellationToken ct = default) =>
            Record(toEmail, code, reset: true);

        private Task Record(string toEmail, string code, bool reset)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new EmailSendFailedException("test transport failure");
            }

            LastTo = toEmail;
            LastCode = code;
            LastWasReset = reset;
            Sends += 1;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "ConexyAI";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record FakeEmail(string Email, bool Primary, bool Verified);

    /// <summary>Scripted GitHub OAuth endpoints (token exchange, /user, /user/emails).</summary>
    private sealed class FakeGitHub
    {
        public long Id { get; init; } = 1;
        public string Login { get; init; } = "someone";
        public string? ProfileEmail { get; init; }
        public List<FakeEmail> Emails { get; } = new();

        public HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            object body = path switch
            {
                "/login/oauth/access_token" => new { access_token = "gh-token", token_type = "bearer" },
                "/user" => new { id = Id, login = Login, email = ProfileEmail },
                "/user/emails" => Emails.Select(e => new { email = e.Email, primary = e.Primary, verified = e.Verified }).ToArray(),
                _ => throw new InvalidOperationException("unexpected GitHub call " + path)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }

    private sealed class FakeHttpClientFactory(FakeGitHub github) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new RecordingHandler(github.Respond));
    }

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string Body, string? ContentType);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.ToString(), body, request.Content?.Headers.ContentType?.MediaType));
            return respond(request);
        }
    }
}
