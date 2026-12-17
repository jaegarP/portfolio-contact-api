using System.Text;
using System.Text.Json;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactApi.Tests;

public class BudgetTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly InMemoryOpsStore _store = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly BudgetService _budget;

    public BudgetTests() => _budget = new BudgetService(_store, _clock);

    private const string Id = "abcdef0123456789abcd";

    private async Task<int> Hello(object body, string origin = "https://xolve-it.pages.dev")
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, Web));
        var r = await _budget.HelloAsync(origin, bytes.Length, new MemoryStream(bytes), CancellationToken.None);
        return r.StatusCode;
    }

    private async Task<OpsBudgetUser> User(string id = Id) =>
        JsonSerializer.Deserialize<OpsBudgetUser>((await _store.GetAsync(BudgetService.Kind, id, CancellationToken.None))!, Web)!;

    [Fact]
    public async Task Counts_an_install_once_a_day_without_any_contact_details()
    {
        Assert.Equal(200, await Hello(new { id = Id, @event = "open", app = "web", kind = "personal", currency = "NGN", country = "NG", months = 1 }));
        var u = await User();
        Assert.Equal(1, u.DaysActive);
        Assert.Equal("NG", u.Country);
        Assert.Null(u.Email);
        Assert.Null(u.SignedUpAt);

        _clock.Now = _clock.Now.AddHours(2);
        Assert.Equal(200, await Hello(new { id = Id, @event = "open", app = "pwa" }));
        Assert.Equal(1, (await User()).DaysActive);
        Assert.Contains("pwa", (await User()).AppsUsed);

        _clock.Now = _clock.Now.AddDays(1);
        Assert.Equal(200, await Hello(new { id = Id, @event = "open", app = "windows", months = 2 }));
        var later = await User();
        Assert.Equal(2, later.DaysActive);
        Assert.Equal(new[] { "web", "pwa", "windows" }, later.AppsUsed);
        Assert.Equal(2, later.MonthsTracked);
    }

    [Fact]
    public async Task Refuses_unknown_sites_and_bad_ids_but_accepts_the_desktop_apps()
    {
        Assert.Equal(403, await Hello(new { id = Id }, "https://evil.example"));
        Assert.Equal(400, await Hello(new { id = "short" }));
        Assert.Equal(400, await Hello(new { id = "UPPERCASE-not-allowed-123" }));
        Assert.Equal(200, await Hello(new { id = Id, app = "mac" }, "tauri://localhost"));
        Assert.Equal(200, await Hello(new { id = Id + "x", app = "windows" }, "http://tauri.localhost"));
    }

    [Fact]
    public async Task Sign_up_needs_a_name_and_a_way_to_reach_them()
    {
        Assert.Equal(400, await Hello(new { id = Id, @event = "signup", name = "Ada" }));
        Assert.Equal(400, await Hello(new { id = Id, @event = "signup", name = "Ada", email = "not-an-email" }));
        Assert.Equal(200, await Hello(new { id = Id, @event = "signup", name = "Ada", phone = "0803 123 4567", tips = true }));
        var u = await User();
        Assert.Equal("Ada", u.Name);
        Assert.True(u.Tips);
        Assert.NotNull(u.SignedUpAt);
    }

    [Fact]
    public async Task Ops_shows_counts_funnel_and_signed_up_people_to_staff_who_can_see_leads()
    {
        await Hello(new { id = Id, @event = "open", app = "web", kind = "business", country = "NG" });
        await Hello(new { id = "zzzzzz0123456789zzzz", @event = "open", app = "mac", kind = "personal", country = "GB" });
        await Hello(new { id = Id, @event = "upsell", where = "forecast-danger" });
        await Hello(new { id = Id, @event = "figures" });
        await Hello(new { id = Id, @event = "signup", name = "Ade Pharmacy", email = "ade@example.com" });

        var ops = new OpsService(_store, new OpsOptions { TokenSecret = new string('s', 48), SetupCode = "setup-code-0123456789", AllowedOrigins = ["https://xolve-it.pages.dev"] },
            NullLogger<OpsService>.Instance, _clock);
        async Task<(int, JsonElement)> Call(string method, string path, object? body = null, string? token = null)
        {
            var bytes = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, Web);
            var r = await ops.HandleAsync(new OpsRequest(method, path, token is null ? null : "Bearer " + token, "https://xolve-it.pages.dev",
                bytes.Length, new MemoryStream(bytes), new Dictionary<string, string>()), CancellationToken.None);
            return (r.StatusCode, JsonSerializer.SerializeToElement(r.Body, Web));
        }
        var (_, setup) = await Call("POST", "setup", new { code = "setup-code-0123456789", username = "jp", displayName = "JP", password = "Owner-pass-2026!" });
        var token = setup.GetProperty("token").GetString();

        var (status, stats) = await Call("GET", "budget", token: token);
        Assert.Equal(200, status);
        Assert.Equal(2, stats.GetProperty("total").GetInt32());
        Assert.Equal(1, stats.GetProperty("signedUp").GetInt32());
        Assert.Equal(1, stats.GetProperty("figuresSent").GetInt32());
        Assert.Equal(1, stats.GetProperty("upsellClickers").GetInt32());
        var person = stats.GetProperty("people")[0];
        Assert.Equal("Ade Pharmacy", person.GetProperty("name").GetString());
        Assert.Equal(1, person.GetProperty("upsellClicks").GetInt32());

        var (noLogin, _) = await Call("GET", "budget");
        Assert.Equal(401, noLogin);
    }
}
