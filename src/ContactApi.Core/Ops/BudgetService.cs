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

    private static Task<(T? Value, OpsResult? Error)> ReadAsync<T>(long? length, Stream body, CancellationToken ct) where T : class =>
        ReadAsync<T>(length, body, MaxBodyBytes * 4, ct);

    private static async Task<(T? Value, OpsResult? Error)> ReadAsync<T>(long? length, Stream body, int max, CancellationToken ct) where T : class
    {
        if (length is { } len && len > max) return (null, OpsResult.Error(413, "Too large."));
        try
        {
            using var limited = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                limited.Write(buffer, 0, read);
                if (limited.Length > max) return (null, OpsResult.Error(413, "Too large."));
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
    /// GET /api/budget/me?id=: lets the Windows/Mac app learn that its owner finished signing up or in, in the browser.
    /// Gives back only that install's own account details.
    /// </summary>
    public async Task<OpsResult> MeAsync(string? origin, string? id, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (id is null || !IdPattern().IsMatch(id)) return OpsResult.Error(400, "Bad request.");
        var a = await AccountForInstallAsync(id, ct);
        return a is null ? new OpsResult(200, new { ok = true, signedUp = false })
            : new OpsResult(200, new { ok = true, signedUp = true, account = Public(a, _clock.GetUtcNow()), payOnline = Payments is not null });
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

    /// <summary>The numbers shown in Xolve Ops → Planner users.</summary>
    public static object Stats(IEnumerable<OpsBudgetUser> allInstalls, IEnumerable<OpsBudgetAccount> allAccounts, DateTimeOffset now, int maxPeople = 2000)
    {
        var users = allInstalls.ToList();
        var accounts = allAccounts.OrderByDescending(a => a.CreatedAt).ToList();
        bool Within(DateTimeOffset t, int days) => now - t <= TimeSpan.FromDays(days);
        var days = Enumerable.Range(0, 30).Select(i => now.UtcDateTime.Date.AddDays(-29 + i)).ToList();
        var byInstall = users.ToDictionary(u => u.Id);
        IEnumerable<object> Count(IEnumerable<string?> keys) =>
            keys.GroupBy(k => k ?? "not given").Select(g => new { key = g.Key, people = g.Count() }).OrderByDescending(x => x.people);
        return new
        {
            total = users.Count,
            new7 = users.Count(u => Within(u.FirstSeen, 7)),
            new30 = users.Count(u => Within(u.FirstSeen, 30)),
            active7 = users.Count(u => Within(u.LastSeen, 7)),
            active30 = users.Count(u => Within(u.LastSeen, 30)),
            returning = users.Count(u => u.DaysActive >= 2),
            figuresSent = users.Count(u => u.FiguresSent > 0),
            upsellClickers = users.Count(u => u.Upsells.Count > 0),
            upsells = users.SelectMany(u => u.Upsells).GroupBy(kv => kv.Key)
                .Select(g => new { where = g.Key, clicks = g.Sum(kv => kv.Value), people = g.Count() }).OrderByDescending(x => x.clicks),
            byApp = Apps.Select(a => new { app = a, users = users.Count(u => u.AppsUsed.Contains(a)) }),
            byKind = users.GroupBy(u => u.Kind ?? "not set").Select(g => new { kind = g.Key, users = g.Count() }).OrderByDescending(x => x.users),
            daily = days.Select(d => new
            {
                day = d.ToString("yyyy-MM-dd"),
                newUsers = users.Count(u => u.FirstSeen.UtcDateTime.Date == d),
                signUps = accounts.Count(a => a.CreatedAt.UtcDateTime.Date == d),
            }),
            accounts = new
            {
                total = accounts.Count,
                new7 = accounts.Count(a => Within(a.CreatedAt, 7)),
                new30 = accounts.Count(a => Within(a.CreatedAt, 30)),
                active7 = accounts.Count(a => Within(a.LastSeen, 7)),
                tips = accounts.Count(a => a.Tips),
                paid = accounts.Count(a => EffectivePlan(a, now) != "free"),
                byPlan = Count(accounts.Select(a => EffectivePlan(a, now))),
                verified = accounts.Count(a => a.EmailVerified),
                byProvider = Count(accounts.Select(a => a.Providers.FirstOrDefault())),
                byRole = Count(accounts.Select(a => a.Role)),
                byHeard = Count(accounts.Select(a => a.Heard)),
                byCountry = Count(accounts.Select(a => a.Country)).Take(15),
            },
            people = accounts.Take(maxPeople).Select(a =>
            {
                var inst = a.Installs.Select(i => byInstall.GetValueOrDefault(i)).Where(i => i is not null).Select(i => i!).ToList();
                return new
                {
                    a.Id, a.Username, a.Name, a.Email, a.EmailVerified, a.Phone, a.Country, a.Role, a.Heard, a.Tips,
                    plan = EffectivePlan(a, now), planUntil = a.PlanUntil?.ToString("yyyy-MM-dd"), planSaved = a.Plan, invoicesUntil = a.InvoicesUntil?.ToString("yyyy-MM-dd"),
                    provider = a.Providers.FirstOrDefault() ?? "", a.CreatedAt, a.LastSeen, devices = a.Installs.Count, apps = a.Apps,
                    kind = inst.Select(i => i.Kind).FirstOrDefault(k => k is not null),
                    daysActive = inst.Sum(i => i.DaysActive), monthsTracked = inst.Select(i => i.MonthsTracked).DefaultIfEmpty(0).Max(),
                    figuresSent = inst.Sum(i => i.FiguresSent), upsellClicks = inst.Sum(i => i.Upsells.Values.Sum()),
                };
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
    /// <summary>The Xolve account signed in on this install, if any.</summary>
    public string? AccountId { get; set; }
    public DateTimeOffset? SignedUpAt { get; set; }
    public int FiguresSent { get; set; }
    public DateTimeOffset? FiguresSentAt { get; set; }
    public Dictionary<string, int> Upsells { get; set; } = [];
}
