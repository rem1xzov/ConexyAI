using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

public sealed class PodSources(DbConexy db, IConfiguration config, ISecretProtector protector, HttpClient http)
{
    private string? Client => config["PodGoogle:ClientId"];
    private string? Secret => config["PodGoogle:ClientSecret"];
    private string? Redirect => config["PodGoogle:RedirectUri"];
    public bool Enabled => !string.IsNullOrWhiteSpace(Client) && !string.IsNullOrWhiteSpace(Secret)
        && Uri.TryCreate(Redirect, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback))
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && uri.AbsolutePath == "/api/pods/google/callback";

    public string? SetupOrigin => Enabled ? new Uri(Redirect!).GetLeftPart(UriPartial.Authority) : null;

    private static readonly Dictionary<string, string> Scopes = new()
    {
        ["gmail"] = "gmail.readonly",
        ["calendar"] = "calendar.events.readonly",
        ["docs"] = "documents.readonly"
    };

    private record Challenge(Guid Id, DateTime Until);

    public async Task<string?> Begin(Guid podId, string source, string resource, CancellationToken ct)
    {
        if (!Enabled || !Scopes.TryGetValue(source, out var scope)) return null;
        if (source == "docs" && !System.Text.RegularExpressions.Regex.IsMatch(resource, @"\A[a-zA-Z0-9_-]{10,180}\z")) return null;
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var grant = new PodGrant
        {
            PodId = podId,
            Source = source,
            Resource = source switch
            {
                "gmail" => "INBOX",
                "calendar" => "primary",
                _ => resource
            },
            Account = "",
            Secret = protector.Protect(verifier)!
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.PodGrants.Where(g => g.PodId == podId && g.Source == source && g.Account == "").ExecuteDeleteAsync(ct);
        if (await db.PodGrants.AnyAsync(g => g.PodId == podId && g.Source == source, ct)) return null;
        db.PodGrants.Add(grant);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        var state = protector.Protect(JsonSerializer.Serialize(new Challenge(grant.Id, DateTime.UtcNow.AddMinutes(10))));
        return QueryHelpers.AddQueryString("https://accounts.google.com/o/oauth2/v2/auth", new Dictionary<string, string?>
        {
            ["client_id"] = Client,
            ["redirect_uri"] = Redirect,
            ["response_type"] = "code",
            ["state"] = state,
            ["scope"] = "openid email https://www.googleapis.com/auth/" + scope,
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256"
        });
    }

    private sealed class InvalidRefreshGrantException : Exception;

    private async Task<JsonElement> Exchange(Dictionary<string, string> data, CancellationToken ct)
    {
        data["client_id"] = Client!;
        data["client_secret"] = Secret!;
        using var form = new FormUrlEncodedContent(data);
        using var r = await http.PostAsync("https://oauth2.googleapis.com/token", form, ct);
        if (!r.IsSuccessStatusCode)
        {
            // Only invalid_grant is conclusive revocation/expiry. A bad server key, quota, 5xx or
            // network outage must never destroy the connection or switch silently to a PC account.
            if (r.StatusCode == HttpStatusCode.BadRequest && data["grant_type"] == "refresh_token")
            {
                JsonElement error = default;
                try { error = await r.Content.ReadFromJsonAsync<JsonElement>(ct); } catch (JsonException) { }
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("error", out var value)
                    && value.ValueKind == JsonValueKind.String && value.GetString() == "invalid_grant")
                    throw new InvalidRefreshGrantException();
            }
            throw new PodAccessException();
        }
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private async Task<JsonElement> Get(string url, string token, CancellationToken ct, bool skipMissing = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new("Bearer", token);
        using var r = await http.SendAsync(request, ct);
        // An individual message can disappear between Gmail's list and detail requests.
        // Never reinterpret an account, list or authorization failure as an empty inbox.
        if (skipMissing && r.StatusCode == HttpStatusCode.NotFound) return default;
        if (r.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            throw new PodAccessException();
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task<Guid> Complete(Guid owner, string state, string code, CancellationToken ct)
    {
        var challenge = JsonSerializer.Deserialize<Challenge>(protector.Unprotect(state) ?? "{}")!;
        if (!Enabled || challenge is null || challenge.Until < DateTime.UtcNow) throw new PodAccessException();
        var pending = db.PodGrants.Where(g => g.Id == challenge.Id && g.Pod.Owner == owner && g.Account == "");
        var grant = await pending.AsNoTracking().SingleAsync(ct);
        var response = await Exchange(new()
        {
            ["code"] = code,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = protector.Unprotect(grant.Secret)!,
            ["redirect_uri"] = Redirect!
        }, ct);
        var token = response.GetProperty("access_token").GetString()!;
        var account = (await Get("https://openidconnect.googleapis.com/v1/userinfo", token, ct)).GetProperty("email").GetString()!;
        if (string.IsNullOrWhiteSpace(account) || account.Length > 320 ||
            !response.TryGetProperty("refresh_token", out var rt) || rt.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(rt.GetString())) throw new PodAccessException();
        // OAuth can omit scope when it is identical to the requested scope (RFC 6749 §5.1).
        if (response.TryGetProperty("scope", out var scope) && !(scope.GetString() ?? "").Split(' ')
                .Contains("https://www.googleapis.com/auth/" + Scopes[grant.Source], StringComparer.Ordinal))
            throw new PodAccessException();
        var secret = protector.Protect(rt.GetString()) ?? throw new PodAccessException();
        // No mailbox or document content is fetched until the owner enables this exact account.
        if (await pending.ExecuteUpdateAsync(s => s.SetProperty(g => g.Secret, secret)
            .SetProperty(g => g.Account, "?" + account), ct) != 1) throw new PodAccessException();
        return grant.PodId;
    }

    public async Task<string> Read(Guid podId, Guid id, CancellationToken ct, Func<CancellationToken, Task>? checkActive = null)
    {
        var g = await db.PodGrants.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && g.PodId == podId, ct);
        if (!Enabled || g == null || g.Account == "" || g.Account.StartsWith('?')) throw new PodAccessException();
        if (await PodControlsState.ModeAsync(db, podId, g.Source, ct) == "deny") throw new PodAccessException();
        var refresh = protector.Unprotect(g.Secret) ?? throw new PodAccessException();
        if (checkActive != null) await checkActive(ct);
        JsonElement response;
        try { response = await Exchange(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh }, ct); }
        catch (InvalidRefreshGrantException)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (await db.PodGrants.Where(x => x.Id == id && x.PodId == podId && x.Secret == g.Secret)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Secret, ""), ct) == 1)
                await db.PodSchedules.Where(s => s.PodId == podId && s.GrantId == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Paused, true), ct);
            await tx.CommitAsync(ct);
            throw new PodAccessException();
        }
        return await Fetch(g, response.GetProperty("access_token").GetString()!, ct, checkActive);
    }

    private async Task<string> Fetch(PodGrant grant, string token, CancellationToken ct, Func<CancellationToken, Task>? checkActive)
    {
        async Task EnsureReadable()
        {
            if (checkActive != null) await checkActive(ct);
            if (await PodControlsState.ModeAsync(db, grant.PodId, grant.Source, ct) == "deny") throw new PodAccessException();
            if (!await db.PodGrants.AnyAsync(g => g.Id == grant.Id && g.PodId == grant.PodId &&
                g.Account == grant.Account && g.Secret == grant.Secret && g.Secret != "", ct))
                throw new PodAccessException();
        }
        async Task<JsonElement> ReadAllowed(string url, bool skipMissing = false)
        {
            await EnsureReadable();
            return await Get(url, token, ct, skipMissing);
        }
        var result = new StringBuilder(grant.Source + " " + grant.Resource + "\n");
        if (grant.Source == "gmail")
        {
            const string root = "https://gmail.googleapis.com/gmail/v1/users/me/messages";
            var inbox = await ReadAllowed(root + "?labelIds=INBOX&maxResults=8");
            result.AppendLine("Latest up to eight inbox messages (headers and snippets only; not a historical search or full messages).");
            var count = 0;
            if (inbox.TryGetProperty("messages", out var items))
                foreach (var item in items.EnumerateArray().Take(8))
                {
                    var id = Uri.EscapeDataString(item.GetProperty("id").GetString()!);
                    var mail = await ReadAllowed(root + "/" + id + "?format=metadata&metadataHeaders=Subject&metadataHeaders=From&metadataHeaders=Date&fields=labelIds,snippet,payload(headers)", skipMissing: true);
                    if (mail.ValueKind == JsonValueKind.Object && mail.TryGetProperty("labelIds", out var labels) &&
                        labels.ValueKind == JsonValueKind.Array && labels.EnumerateArray().Any(l => l.GetString() == "INBOX"))
                    {
                        count++;
                        result.AppendLine(mail + " https://mail.google.com/mail/?authuser=" + Uri.EscapeDataString(grant.Account) + "#inbox/" + id);
                    }
                }
            if (count == 0) result.AppendLine("No inbox messages returned.");
        }
        else if (grant.Source == "calendar")
        {
            var url = QueryHelpers.AddQueryString("https://www.googleapis.com/calendar/v3/calendars/primary/events",
                new Dictionary<string, string?>
                {
                    ["timeMin"] = DateTime.UtcNow.ToString("O"),
                    ["timeMax"] = DateTime.UtcNow.AddDays(7).ToString("O"),
                    ["singleEvents"] = "true",
                    ["orderBy"] = "startTime",
                    ["maxResults"] = "25",
                    ["fields"] = "items(summary,start,end,htmlLink)"
                });
            result.Append(await ReadAllowed(url));
        }
        else if (grant.Source == "docs")
        {
            // Do not consume the response budget on styles, object metadata or document-wide properties.
            var doc = await ReadAllowed("https://docs.googleapis.com/v1/documents/" + Uri.EscapeDataString(grant.Resource)
                + "?fields=body.content.paragraph.elements.textRun.content");
            result.AppendLine("https://docs.google.com/document/d/" + grant.Resource);
            // The field mask may omit empty containers, e.g. a document with only an image.
            if (doc.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid document response.");
            if (doc.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object &&
                body.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("paragraph", out var paragraph) ||
                        paragraph.ValueKind != JsonValueKind.Object || !paragraph.TryGetProperty("elements", out var elements) ||
                        elements.ValueKind != JsonValueKind.Array) continue;
                    foreach (var el in elements.EnumerateArray())
                        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("textRun", out var run) &&
                            run.ValueKind == JsonValueKind.Object && run.TryGetProperty("content", out var text) &&
                            text.ValueKind == JsonValueKind.String) result.Append(text.GetString());
                }
            }
        }
        else throw new PodAccessException();
        // The last HTTP read itself was asynchronous. Discard its result if the owner
        // disconnected this exact source or stopped the job while the provider was replying.
        await EnsureReadable();
        return TextSanitizer.Truncate(TextSanitizer.Clean(result.ToString()), 20000);
    }
}
