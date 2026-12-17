using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ContactApi.Core.Ops;

/// <summary>
/// Counts Budget Planner users (POST /api/budget/hello) without collecting anyone's figures.
///
/// Each install of the planner (website, installed app, Windows or Mac app) makes a random id on first use and
/// says "hello" at most about once a day: which app it is, personal or business, currency, country and how many
/// months have been tracked. Names and contact details arrive only when someone chooses to sign up.
/// Budget amounts never leave the person's device.
/// </summary>
public sealed partial class BudgetService(IOpsStore store, TimeProvider? clock = null)
{
    public const string Kind = "budgetuser";
    public const int MaxBodyBytes = 4 * 1024;
    private const int MaxNewUsersPerHour = 600;

    /// <summary>Where the planner runs. Website and installed apps send a browser Origin; desktop apps use Tauri's.</summary>
    public static readonly string[] DefaultOrigins =
    [
        "https://xolve-it.pages.dev", "https://xolve-it.github.io",
        "tauri://localhost", "http://tauri.localhost", "https://tauri.localhost",
    ];

    public static readonly string[] Apps = ["web", "pwa", "windows", "mac"];
    public static readonly string[] Events = ["open", "signup", "figures", "upsell"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<long, int> _newPerHour = new();

    public IReadOnlyList<string> AllowedOrigins { get; init; } = DefaultOrigins;

    /// <summary>Checks "Continue with Google / Microsoft" tokens. Null = only the name + contact form works.</summary>
    public IdTokenVerifier? Verifier { get; init; }

    [GeneratedRegex("^[a-z0-9]{16,40}$")] private static partial Regex IdPattern();
    [GeneratedRegex("^[a-z][a-z0-9-]{0,30}$")] private static partial Regex WherePattern();
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")] private static partial Regex EmailPattern();

    public sealed class Hello
    {
        public string? Id { get; set; }
        public string? Event { get; set; }
        public string? App { get; set; }
        public string? Kind { get; set; }
        public string? Currency { get; set; }
        public string? Country { get; set; }
        public string? Version { get; set; }
        public int? Months { get; set; }
        public string? Where { get; set; }
        public string? Name { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
        public bool? Tips { get; set; }
    }

    public sealed class SignIn
    {
        public string? Id { get; set; }
        public string? Provider { get; set; }
        public string? IdToken { get; set; }
        public string? Nonce { get; set; }
        public string? App { get; set; }
        public bool? Tips { get; set; }
    }

    private static async Task<(T? Value, OpsResult? Error)> ReadAsync<T>(long? length, Stream body, CancellationToken ct) where T : class
    {
        if (length is > MaxBodyBytes * 4) return (null, OpsResult.Error(413, "Too large."));
        try
        {
            using var limited = new MemoryStream();
            var buffer = new byte[1024];
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                limited.Write(buffer, 0, read);
                if (limited.Length > MaxBodyBytes * 4) return (null, OpsResult.Error(413, "Too large."));
            }
            return (JsonSerializer.Deserialize<T>(limited.ToArray(), Json), null);
        }
        catch (JsonException) { return (null, OpsResult.Error(400, "Bad request.")); }
    }

    private async Task<(OpsBudgetUser? User, OpsResult? Error)> LoadOrNewAsync(string id, DateTimeOffset now, CancellationToken ct)
    {
        var existing = await store.GetAsync(Kind, id, ct);
        var u = existing is null ? null : JsonSerializer.Deserialize<OpsBudgetUser>(existing, Json);
        if (u is not null) return (u, null);
        var hour = now.ToUnixTimeSeconds() / 3600;
        foreach (var k in _newPerHour.Keys.Where(k => k < hour)) _newPerHour.TryRemove(k, out _);
        if (_newPerHour.AddOrUpdate(hour, 1, (_, n) => n + 1) > MaxNewUsersPerHour) return (null, OpsResult.Error(429, "Busy."));
        return (new OpsBudgetUser { Id = id, FirstSeen = now, DaysActive = 0 }, null);
    }

    /// <summary>
    /// POST /api/budget/signin: "Continue with Google / Microsoft". The sign-in page sends the provider's ID token
    /// with the nonce it made (install id + "." + random). Only a checked token signs anyone up.
    /// </summary>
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

        var now = _clock.GetUtcNow();
        var (u, e2) = await LoadOrNewAsync(b.Id, now, ct);
        if (e2 is not null) return e2;
        if (u!.LastSeen.UtcDateTime.Date != now.UtcDateTime.Date || u.DaysActive == 0) u.DaysActive++;
        u.LastSeen = now;
        if (Apps.Contains(b.App)) { u.App = b.App!; if (!u.AppsUsed.Contains(b.App!)) u.AppsUsed.Add(b.App!); }
        u.Name = Clip(person.Name, 100);
        u.Email = person.Email;
        u.Provider = person.Provider;
        u.ProviderId = person.Subject;
        if (b.Tips is { } tips) u.Tips = tips;
        u.SignedUpAt ??= now;
        await store.PutAsync(Kind, u.Id, JsonSerializer.Serialize(u, Json), ct);
        return new OpsResult(200, new { ok = true, name = u.Name, email = u.Email, provider = u.Provider, tips = u.Tips });
    }

    /// <summary>
    /// GET /api/budget/me?id=: lets the Windows/Mac app learn that its owner finished signing in in their browser.
    /// Gives back only what that install's own person typed or signed in with.
    /// </summary>
    public async Task<OpsResult> MeAsync(string? origin, string? id, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (id is null || !IdPattern().IsMatch(id)) return OpsResult.Error(400, "Bad request.");
        var existing = await store.GetAsync(Kind, id, ct);
        var u = existing is null ? null : JsonSerializer.Deserialize<OpsBudgetUser>(existing, Json);
        if (u?.SignedUpAt is null) return new OpsResult(200, new { ok = true, signedUp = false });
        return new OpsResult(200, new { ok = true, signedUp = true, name = u.Name, email = u.Email, provider = u.Provider ?? "form", tips = u.Tips });
    }

    public bool IsAllowedOrigin(string? origin) =>
        string.IsNullOrEmpty(origin) ||
        AllowedOrigins.Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase) ||
        origin.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase);

    public async Task<OpsResult> HelloAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (length is > MaxBodyBytes) return OpsResult.Error(413, "Too large.");
        var (h, err) = await ReadAsync<Hello>(length, body, ct);
        if (err is not null) return err;

        if (h is null || h.Id is null || !IdPattern().IsMatch(h.Id)) return OpsResult.Error(400, "Bad request.");
        var ev = Events.Contains(h.Event) ? h.Event! : "open";
        var now = _clock.GetUtcNow();

        var isNew = await store.GetAsync(Kind, h.Id, ct) is null;
        var (u, e2) = await LoadOrNewAsync(h.Id, now, ct);
        if (e2 is not null) return e2;
        if (!isNew && ev == "open" && now - u!.LastSeen < TimeSpan.FromMinutes(10))
        {
            return new OpsResult(200, new { ok = true });
        }

        u = u!;
        if (u.LastSeen.UtcDateTime.Date != now.UtcDateTime.Date || u.DaysActive == 0) u.DaysActive++;
        u.LastSeen = now;
        if (Apps.Contains(h.App)) { u.App = h.App!; if (!u.AppsUsed.Contains(h.App!)) u.AppsUsed.Add(h.App!); }
        if (h.Kind is "personal" or "business" or "both") u.Kind = h.Kind;
        if (h.Currency is { Length: 3 } c && c.All(char.IsAsciiLetterUpper)) u.Currency = c;
        if (h.Country is { Length: 2 } cc && cc.All(char.IsAsciiLetterUpper)) u.Country = cc;
        if (h.Version is { Length: <= 20 } v) u.Version = v;
        if (h.Months is >= 0 and <= 600) u.MonthsTracked = h.Months.Value;

        switch (ev)
        {
            case "signup":
                var name = Clip(h.Name, 100);
                var email = Clip(h.Email, 254);
                var phone = Clip(h.Phone, 40);
                if (email.Length > 0 && !EmailPattern().IsMatch(email)) return OpsResult.Error(400, "Please check your email address.");
                if (phone.Length > 0 && phone.Count(char.IsAsciiDigit) < 7) return OpsResult.Error(400, "Please check your phone number.");
                if (name.Length == 0 || (email.Length == 0 && phone.Length == 0)) return OpsResult.Error(400, "Please give your name and an email or phone number.");
                if (u.Provider is not null && u.Provider != "form") break;   // a Google/Microsoft sign-in wins over typed details
                u.Name = name; u.Email = email; u.Phone = phone; u.Tips = h.Tips == true; u.Provider = "form";
                u.SignedUpAt ??= now;
                break;
            case "figures":
                u.FiguresSent++;
                u.FiguresSentAt = now;
                break;
            case "upsell":
                var where = h.Where is { } w && WherePattern().IsMatch(w) ? w : "other";
                u.Upsells[where] = u.Upsells.GetValueOrDefault(where) + 1;
                if (u.Upsells.Count > 20) return OpsResult.Error(400, "Bad request.");
                break;
        }

        await store.PutAsync(Kind, u.Id, JsonSerializer.Serialize(u, Json), ct);
        return new OpsResult(200, new { ok = true });
    }

    private static string Clip(string? s, int max)
    {
        var t = (s ?? "").Trim();
        t = new string(t.Where(ch => !char.IsControl(ch)).ToArray());
        return t.Length > max ? t[..max] : t;
    }

    /// <summary>The numbers shown in Xolve Ops → Budget Planner.</summary>
    public static object Stats(IEnumerable<OpsBudgetUser> all, DateTimeOffset now, int maxPeople = 500)
    {
        var users = all.ToList();
        bool Within(DateTimeOffset t, int days) => now - t <= TimeSpan.FromDays(days);
        var signedUp = users.Where(u => u.SignedUpAt is not null)
            .GroupBy(u => !string.IsNullOrEmpty(u.Email) ? "e:" + u.Email!.ToLowerInvariant() : !string.IsNullOrEmpty(u.Phone) ? "p:" + new string(u.Phone!.Where(char.IsAsciiDigit).ToArray()) : "i:" + u.Id)
            .Select(g => new { u = g.OrderByDescending(u => u.LastSeen).First(), first = g.Min(x => x.SignedUpAt), devices = g.Count() })
            .OrderByDescending(x => x.first).ToList();
        var days = Enumerable.Range(0, 30).Select(i => now.UtcDateTime.Date.AddDays(-29 + i)).ToList();
        return new
        {
            total = users.Count,
            new7 = users.Count(u => Within(u.FirstSeen, 7)),
            new30 = users.Count(u => Within(u.FirstSeen, 30)),
            active7 = users.Count(u => Within(u.LastSeen, 7)),
            active30 = users.Count(u => Within(u.LastSeen, 30)),
            returning = users.Count(u => u.DaysActive >= 2),
            signedUp = signedUp.Count,
            tips = signedUp.Count(x => x.u.Tips),
            byProvider = signedUp.GroupBy(x => x.u.Provider ?? "form").Select(g => new { provider = g.Key, people = g.Count() }).OrderByDescending(x => x.people),
            figuresSent = users.Count(u => u.FiguresSent > 0),
            upsellClickers = users.Count(u => u.Upsells.Count > 0),
            upsells = users.SelectMany(u => u.Upsells).GroupBy(kv => kv.Key)
                .Select(g => new { where = g.Key, clicks = g.Sum(kv => kv.Value), people = g.Count() }).OrderByDescending(x => x.clicks),
            byApp = Apps.Select(a => new { app = a, users = users.Count(u => u.AppsUsed.Contains(a)) }),
            byKind = users.GroupBy(u => u.Kind ?? "not set").Select(g => new { kind = g.Key, users = g.Count() }).OrderByDescending(x => x.users),
            byCountry = users.GroupBy(u => u.Country ?? "??").Select(g => new { country = g.Key, users = g.Count() }).OrderByDescending(x => x.users).Take(12),
            daily = days.Select(d => new { day = d.ToString("yyyy-MM-dd"), newUsers = users.Count(u => u.FirstSeen.UtcDateTime.Date == d) }),
            people = signedUp.Take(maxPeople).Select(x => new
            {
                x.u.Id, x.u.Name, x.u.Email, x.u.Phone, x.u.Tips, x.u.Kind, x.u.Country, x.u.Currency, x.u.App, x.u.FirstSeen, x.u.LastSeen,
                SignedUpAt = x.first, x.u.DaysActive, x.u.MonthsTracked, x.u.FiguresSent, upsellClicks = x.u.Upsells.Values.Sum(),
                provider = x.u.Provider ?? "form", x.devices,
            }),
        };
    }
}

/// <summary>One install of the Budget Planner. No budget figures are ever stored here.</summary>
public sealed class OpsBudgetUser
{
    public string Id { get; set; } = "";
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public int DaysActive { get; set; }
    public string App { get; set; } = "web";
    public List<string> AppsUsed { get; set; } = [];
    public string? Kind { get; set; }
    public string? Currency { get; set; }
    public string? Country { get; set; }
    public string? Version { get; set; }
    public int MonthsTracked { get; set; }
    public string? Name { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public bool Tips { get; set; }
    /// <summary>How they signed up: "google", "microsoft" or "form" (typed name + contact).</summary>
    public string? Provider { get; set; }
    /// <summary>The provider's stable id for the person (the token's "sub"), not a secret.</summary>
    public string? ProviderId { get; set; }
    public DateTimeOffset? SignedUpAt { get; set; }
    public int FiguresSent { get; set; }
    public DateTimeOffset? FiguresSentAt { get; set; }
    public Dictionary<string, int> Upsells { get; set; } = [];
}
