using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ContactApi.Core.Ops;

/// <summary>Emails for Xolve accounts: sign-in codes to people, new sign-ups to the Xolve team.</summary>
public interface IBudgetMailer
{
    Task SendCodeAsync(string email, string code, CancellationToken ct);
    Task NotifyTeamAsync(OpsBudgetAccount account, int totalAccounts, CancellationToken ct);
}

public sealed class LogOnlyBudgetMailer : IBudgetMailer
{
    public List<(string Email, string Code)> Codes { get; } = [];
    public List<string> TeamNotices { get; } = [];
    public Task SendCodeAsync(string email, string code, CancellationToken ct) { Codes.Add((email, code)); return Task.CompletedTask; }
    public Task NotifyTeamAsync(OpsBudgetAccount account, int totalAccounts, CancellationToken ct) { TeamNotices.Add(account.Username); return Task.CompletedTask; }
}

/// <summary>
/// Xolve accounts for the Budget Planner.
///
/// 1. The person proves who they are: Google or Microsoft (ID token checked by <see cref="IdTokenVerifier"/>),
///    or a 6-digit code sent to their email. Phone sign-ups are accepted but marked unconfirmed (no SMS yet).
/// 2. If an account already has that Google/Microsoft id or email, they're signed in to it on this device.
///    Otherwise they get a signed, 30-minute "ticket" and fill in their profile (username, name, contact,
///    country, what they do, how they heard of Xolve), which creates the account.
/// Usernames, emails, phone numbers and provider ids each have their own index document, so they stay unique.
/// </summary>
public sealed partial class BudgetService
{
    public const string AccountKind = "budgetaccount";
    private const string NameIndex = "budgetname", MailIndex = "budgetmail", SubIndex = "budgetsub", PhoneIndex = "budgetphone", CodeKind = "budgetcode";

    public static readonly string[] Roles = ["employee", "self-employed", "business-owner", "student", "other"];
    public static readonly string[] Heard = ["friend", "whatsapp", "instagram", "x", "tiktok", "facebook", "linkedin", "google", "xolve-site", "other"];
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "admin", "administrator", "xolve", "xolutions", "support", "help", "root", "system", "owner", "staff", "team",
        "official", "moderator", "api", "www", "mail", "budget", "null", "undefined", "me", "you", "account",
    };

    /// <summary>Server-only secret for sign-up tickets (derived from OpsTokenSecret). Empty = accounts are off.</summary>
    public byte[] TicketSecret { get; init; } = [];
    public IBudgetMailer? Mailer { get; init; }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9_.]{1,18}[a-z0-9])$")] private static partial Regex UsernamePattern();
    [GeneratedRegex(@"\.\.")] private static partial Regex DoubleDot();

    private int _codesThisHour; private long _codesHour;

    // ------------------------------------------------------------------ helpers
    public static string? UsernameProblem(string? u)
    {
        if (string.IsNullOrEmpty(u)) return "Choose a username.";
        if (u.Length < 3) return "Use at least 3 characters.";
        if (u.Length > 20) return "Use at most 20 characters.";
        if (!UsernamePattern().IsMatch(u) || DoubleDot().IsMatch(u)) return "Use letters, numbers, dots and underscores, starting and ending with a letter or number.";
        if (Reserved.Contains(u)) return "That username is reserved. Please choose another.";
        return null;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private static string MailKey(string email) => Hash("mail:" + email.Trim().ToLowerInvariant());
    private static string PhoneDigits(string phone)
    {
        var d = new string(phone.Where(char.IsAsciiDigit).ToArray());
        return d.StartsWith('0') && d.Length == 11 ? "234" + d[1..] : d;   // Nigerian 0803… → 234803…
    }

    private string IssueTicket(string provider, string sub, string email, string name)
    {
        var exp = _clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds();
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(new[] { provider, sub, email, name, exp.ToString() }));
        return payload + "." + B64(HMACSHA256.HashData(TicketSecret, Encoding.ASCII.GetBytes("ticket|" + payload)));
    }

    private (string Provider, string Sub, string Email, string Name)? ReadTicket(string? ticket)
    {
        if (TicketSecret.Length < 16 || string.IsNullOrEmpty(ticket)) return null;
        var dot = ticket.IndexOf('.');
        if (dot <= 0) return null;
        var payload = ticket[..dot];
        var expected = B64(HMACSHA256.HashData(TicketSecret, Encoding.ASCII.GetBytes("ticket|" + payload)));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(ticket[(dot + 1)..]), Encoding.ASCII.GetBytes(expected))) return null;
        try
        {
            var p = JsonSerializer.Deserialize<string[]>(IdTokenVerifier.B64(payload));
            if (p is not { Length: 5 } || !long.TryParse(p[4], out var exp) || exp < _clock.GetUtcNow().ToUnixTimeSeconds()) return null;
            return (p[0], p[1], p[2], p[3]);
        }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<OpsBudgetAccount?> AccountAsync(string? id, CancellationToken ct) =>
        id is null ? null : await store.GetAsync(AccountKind, id, ct) is { } j ? JsonSerializer.Deserialize<OpsBudgetAccount>(j, Json) : null;

    private async Task<string?> IndexAsync(string kind, string key, CancellationToken ct) =>
        await store.GetAsync(kind, key, ct) is { } j ? JsonSerializer.Deserialize<Dictionary<string, string>>(j, Json)?.GetValueOrDefault("a") : null;

    private static string IndexDoc(string accountId) => JsonSerializer.Serialize(new Dictionary<string, string> { ["a"] = accountId });

    public static readonly string[] Plans = ["free", "personal-plus", "business-plus", "business-pro", "business-pro-growth", "business-pro-premier"];

    /// <summary>The plan that is in force now ("free" once the paid-up date has passed).</summary>
    public static string EffectivePlan(OpsBudgetAccount a, DateTimeOffset now) =>
        a.Plan is { } p && p != "free" && Plans.Contains(p) && (a.PlanUntil is null || a.PlanUntil.Value.UtcDateTime.Date >= now.UtcDateTime.Date) ? p : "free";

    public static object Public(OpsBudgetAccount a, DateTimeOffset now) => new
    {
        a.Username, a.Name, a.Email, a.EmailVerified, a.Phone, a.Country, a.Role, a.Heard, a.Tips, provider = a.Providers.FirstOrDefault() ?? "",
        plan = EffectivePlan(a, now), planUntil = EffectivePlan(a, now) == "free" ? null : a.PlanUntil?.ToString("yyyy-MM-dd"),
        planCancelled = EffectivePlan(a, now) != "free" && a.PlanCancelledAt is not null,
        invoicePlus = HasInvoicePlus(a, now), invoicesUntil = a.InvoicesUntil?.ToString("yyyy-MM-dd"),
    };

    /// <summary>Links this install to the account and records that the person used it today.</summary>
    private async Task LinkAsync(OpsBudgetAccount a, string installId, string? app, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        a.LastSeen = now;
        if (!a.Installs.Contains(installId) && a.Installs.Count < 50) a.Installs.Add(installId);
        if (Apps.Contains(app) && !a.Apps.Contains(app!)) a.Apps.Add(app!);
        await store.PutAsync(AccountKind, a.Id, JsonSerializer.Serialize(a, Json), ct);

        var (u, _) = await LoadOrNewAsync(installId, now, ct);
        if (u is null) return;
        if (u.LastSeen.UtcDateTime.Date != now.UtcDateTime.Date || u.DaysActive == 0) u.DaysActive++;
        u.LastSeen = now;
        if (Apps.Contains(app)) { u.App = app!; if (!u.AppsUsed.Contains(app!)) u.AppsUsed.Add(app!); }
        u.AccountId = a.Id; u.Name = a.Name; u.Email = a.Email; u.Phone = a.Phone; u.Tips = a.Tips; u.Provider = a.Providers.FirstOrDefault();
        u.SignedUpAt ??= now;
        await store.PutAsync(Kind, u.Id, JsonSerializer.Serialize(u, Json), ct);
    }

    /// <summary>After Google, Microsoft or an email code: sign in to the existing account, or hand out a sign-up ticket.</summary>
    private async Task<OpsResult> ProvenAsync(string provider, string sub, string email, string name, string installId, string? app, CancellationToken ct)
    {
        var accountId = await IndexAsync(SubIndex, Hash(provider + ":" + sub), ct) ?? (email.Length > 0 ? await IndexAsync(MailIndex, MailKey(email), ct) : null);
        if (await AccountAsync(accountId, ct) is { } a)
        {
            if (!a.Providers.Contains(provider)) { a.Providers.Add(provider); await store.PutAsync(SubIndex, Hash(provider + ":" + sub), IndexDoc(a.Id), ct); }
            if (!a.EmailVerified && string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)) a.EmailVerified = true;
            await LinkAsync(a, installId, app, ct);
            return new OpsResult(200, new { ok = true, status = "signedin", account = Public(a, _clock.GetUtcNow()) });
        }
        if (TicketSecret.Length < 16) return OpsResult.Error(503, "Sign-up is not available right now.");
        return new OpsResult(200, new { ok = true, status = "new", ticket = IssueTicket(provider, sub, email, name), name, email, provider });
    }

    // ------------------------------------------------------------------ Google / Microsoft
    /// <summary>POST /api/budget/signin: the provider's ID token, with a nonce tied to this install.</summary>
    public async Task<OpsResult> SignInAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var (b, err) = await ReadAsync<SignIn>(length, body, ct);
        if (err is not null) return err;
        if (b is null || b.Id is null || !IdPattern().IsMatch(b.Id) || b.Nonce is null || !b.Nonce.StartsWith(b.Id + ".") || b.Nonce.Length > 120)
            return OpsResult.Error(400, "Bad request.");
        if (Verifier is null || !Verifier.Providers().Contains(b.Provider)) return OpsResult.Error(400, "That sign-in isn't available.");
        var (person, _) = await Verifier.VerifyAsync(b.Provider!, b.IdToken, b.Nonce, ct);
        if (person is null) return OpsResult.Error(401, "We couldn't confirm that sign-in. Please try again.");
        return await ProvenAsync(person.Provider, person.Subject, person.Email, Clip(person.Name, 100), b.Id, b.App, ct);
    }

    // ------------------------------------------------------------------ email codes
    public sealed class EmailCode
    {
        public string? Id { get; set; }
        public string? Email { get; set; }
        public string? Code { get; set; }
        public string? App { get; set; }
    }

    private sealed class CodeDoc
    {
        public string Hash { get; set; } = "";
        public DateTimeOffset Expires { get; set; }
        public int Attempts { get; set; }
        public List<DateTimeOffset> Sent { get; set; } = [];
    }

    /// <summary>POST /api/budget/email/start: sends a 6-digit code (valid 15 minutes, 5 tries, 3 sends per 15 minutes).</summary>
    public async Task<OpsResult> EmailStartAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var (b, err) = await ReadAsync<EmailCode>(length, body, ct);
        if (err is not null) return err;
        var email = Clip(b?.Email, 254).ToLowerInvariant();
        if (b?.Id is null || !IdPattern().IsMatch(b.Id)) return OpsResult.Error(400, "Bad request.");
        if (!EmailPattern().IsMatch(email)) return OpsResult.Error(400, "Please check your email address.");
        if (Mailer is null || TicketSecret.Length < 16) return OpsResult.Error(503, "Email sign-up is not available right now. Please use Google or Microsoft.");

        var now = _clock.GetUtcNow();
        var hour = now.ToUnixTimeSeconds() / 3600;
        lock (_newPerHour) { if (_codesHour != hour) { _codesHour = hour; _codesThisHour = 0; } if (++_codesThisHour > 300) return OpsResult.Error(429, "Too many requests. Please try again later."); }

        var key = MailKey(email);
        var doc = await store.GetAsync(CodeKind, key, ct) is { } j ? JsonSerializer.Deserialize<CodeDoc>(j, Json)! : new CodeDoc();
        doc.Sent = doc.Sent.Where(t => now - t < TimeSpan.FromMinutes(15)).ToList();
        if (doc.Sent.Count >= 3) return OpsResult.Error(429, "We've sent a few codes already. Please wait 15 minutes, or check your spam folder.");
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        doc.Hash = Hash(key + ":" + code);
        doc.Expires = now.AddMinutes(15);
        doc.Attempts = 0;
        doc.Sent.Add(now);
        await store.PutAsync(CodeKind, key, JsonSerializer.Serialize(doc, Json), ct);
        await Mailer.SendCodeAsync(email, code, ct);
        return new OpsResult(200, new { ok = true });
    }

    /// <summary>POST /api/budget/email/verify: the code from the email.</summary>
    public async Task<OpsResult> EmailVerifyAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var (b, err) = await ReadAsync<EmailCode>(length, body, ct);
        if (err is not null) return err;
        var email = Clip(b?.Email, 254).ToLowerInvariant();
        var code = new string((b?.Code ?? "").Where(char.IsAsciiDigit).ToArray());
        if (b?.Id is null || !IdPattern().IsMatch(b.Id) || !EmailPattern().IsMatch(email)) return OpsResult.Error(400, "Bad request.");
        var key = MailKey(email);
        var doc = await store.GetAsync(CodeKind, key, ct) is { } j ? JsonSerializer.Deserialize<CodeDoc>(j, Json) : null;
        if (doc is null || doc.Expires < _clock.GetUtcNow() || doc.Attempts >= 5)
            return OpsResult.Error(400, "That code has expired. Please ask for a new one.");
        if (code.Length != 6 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(key + ":" + code)), Encoding.ASCII.GetBytes(doc.Hash)))
        {
            doc.Attempts++;
            await store.PutAsync(CodeKind, key, JsonSerializer.Serialize(doc, Json), ct);
            return OpsResult.Error(400, doc.Attempts >= 5 ? "Too many wrong codes. Please ask for a new one." : "That code isn't right. Please check the email and try again.");
        }
        await store.DeleteAsync(CodeKind, key, ct);
        return await ProvenAsync("email", email, email, "", b.Id, b.App, ct);
    }

    // ------------------------------------------------------------------ usernames and accounts
    /// <summary>GET /api/budget/username?u=: is this username free?</summary>
    public async Task<OpsResult> UsernameAsync(string? origin, string? username, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var u = (username ?? "").Trim().ToLowerInvariant();
        var problem = UsernameProblem(u);
        if (problem is null && await store.GetAsync(NameIndex, u, ct) is not null) problem = "That username is taken. Please choose another.";
        return new OpsResult(200, new { ok = true, available = problem is null, problem });
    }

    public sealed class NewAccount
    {
        public string? Id { get; set; }
        public string? Ticket { get; set; }
        public string? Username { get; set; }
        public string? Name { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
        public string? Country { get; set; }
        public string? Role { get; set; }
        public string? Heard { get; set; }
        public bool? Tips { get; set; }
        public bool? Agree { get; set; }
        public string? App { get; set; }
    }

    /// <summary>
    /// POST /api/budget/account: creates the account. With a ticket (Google, Microsoft, confirmed email) the email is
    /// confirmed; without one it's a phone sign-up and the phone number is required (not confirmed).
    /// </summary>
    public async Task<OpsResult> CreateAccountAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var (b, err) = await ReadAsync<NewAccount>(length, body, ct);
        if (err is not null) return err;
        if (b?.Id is null || !IdPattern().IsMatch(b.Id)) return OpsResult.Error(400, "Bad request.");
        if (b.Agree != true) return OpsResult.Error(400, "Please agree to the privacy notice to create your account.");

        string provider, sub, email; bool verified;
        if (b.Ticket is { Length: > 0 })
        {
            if (ReadTicket(b.Ticket) is not { } t) return OpsResult.Error(401, "Your sign-in has expired. Please start again.");
            (provider, sub, email, verified) = (t.Provider, t.Sub, t.Email, true);
        }
        else
        {
            provider = "phone"; verified = false;
            email = Clip(b.Email, 254).ToLowerInvariant();
            if (email.Length > 0 && !EmailPattern().IsMatch(email)) return OpsResult.Error(400, "Please check your email address.");
            sub = "";
        }

        var username = (b.Username ?? "").Trim().ToLowerInvariant();
        if (UsernameProblem(username) is { } up) return OpsResult.Error(400, up);
        var name = Clip(b.Name, 100);
        if (name.Length < 2) return OpsResult.Error(400, "Please give your full name.");
        var phone = Clip(b.Phone, 40);
        var digits = PhoneDigits(phone);
        if (phone.Length > 0 && (digits.Length < 7 || digits.Length > 15)) return OpsResult.Error(400, "Please check your phone number.");
        if (provider == "phone") { if (digits.Length == 0) return OpsResult.Error(400, "Please give your phone number."); sub = digits; }
        var country = b.Country is { Length: 2 } c && c.All(char.IsAsciiLetterUpper) ? c : null;
        var role = Roles.Contains(b.Role) ? b.Role : null;
        var heard = Heard.Contains(b.Heard) ? b.Heard : null;

        // contact details already used by another account?
        if (email.Length > 0 && await IndexAsync(MailIndex, MailKey(email), ct) is not null)
            return OpsResult.Error(409, "There's already a Xolve account with this email. Sign in with it instead.");
        if (digits.Length > 0 && await IndexAsync(PhoneIndex, Hash("phone:" + digits), ct) is not null)
            return OpsResult.Error(409, "There's already a Xolve account with this phone number. Sign in with the email, Google or Microsoft account you used.");
        if (provider is not "phone" && await IndexAsync(SubIndex, Hash(provider + ":" + sub), ct) is not null)
            return OpsResult.Error(409, "This sign-in already has a Xolve account. Please start again to sign in.");

        var now = _clock.GetUtcNow();
        var a = new OpsBudgetAccount
        {
            Id = "a" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
            Username = username, Name = name, Email = email, EmailVerified = verified && email.Length > 0, Phone = phone,
            Country = country, Role = role, Heard = heard, Tips = b.Tips == true, Providers = [provider], CreatedAt = now, LastSeen = now,
        };
        if (!await store.AddAsync(NameIndex, username, IndexDoc(a.Id), ct)) return OpsResult.Error(409, "That username is taken. Please choose another.");
        if (email.Length > 0) await store.PutAsync(MailIndex, MailKey(email), IndexDoc(a.Id), ct);
        if (digits.Length > 0) await store.PutAsync(PhoneIndex, Hash("phone:" + digits), IndexDoc(a.Id), ct);
        if (provider is not "phone") await store.PutAsync(SubIndex, Hash(provider + ":" + sub), IndexDoc(a.Id), ct);
        await LinkAsync(a, b.Id, b.App, ct);

        if (Mailer is not null)
        {
            try { await Mailer.NotifyTeamAsync(a, (await store.ListAsync(AccountKind, null, ct)).Count, ct); }
            catch (Exception) { /* the account exists either way; the notice is a courtesy */ }
        }
        return new OpsResult(200, new { ok = true, status = "created", account = Public(a, _clock.GetUtcNow()) });
    }

    /// <summary>The account linked to an install, if any (used by /me).</summary>
    private async Task<OpsBudgetAccount?> AccountForInstallAsync(string installId, CancellationToken ct) =>
        await store.GetAsync(Kind, installId, ct) is { } j && JsonSerializer.Deserialize<OpsBudgetUser>(j, Json)?.AccountId is { } aid
            ? await AccountAsync(aid, ct) : null;
}

/// <summary>A Xolve account (one person, possibly several devices). No budget figures are ever stored here.</summary>
public sealed class OpsBudgetAccount
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public bool EmailVerified { get; set; }
    public string Phone { get; set; } = "";
    public string? Country { get; set; }
    public string? Role { get; set; }
    public string? Heard { get; set; }
    public bool Tips { get; set; }
    /// <summary>"google", "microsoft", "email" or "phone"; the first is how they signed up.</summary>
    public List<string> Providers { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public List<string> Installs { get; set; } = [];
    public List<string> Apps { get; set; } = [];
    /// <summary>Budget Plus plan: free, personal-plus, business-plus, or business-pro / business-pro-growth / business-pro-premier (Pro tiers include financial models). Set in Xolve Ops after payment.</summary>
    public string Plan { get; set; } = "free";
    /// <summary>Paid up to (inclusive). Null with a paid plan = no end date.</summary>
    public DateTimeOffset? PlanUntil { get; set; }
    /// <summary>Invoice Plus is paid up to this date (inclusive). Separate from Plan.</summary>
    public DateTimeOffset? InvoicesUntil { get; set; }
    public string? PlanSetBy { get; set; }
    public DateTimeOffset? PlanSetAt { get; set; }
    /// <summary>They chose to stop: the plan runs to PlanUntil, with no reminders to renew. Cleared by paying again.</summary>
    public DateTimeOffset? PlanCancelledAt { get; set; }
}
