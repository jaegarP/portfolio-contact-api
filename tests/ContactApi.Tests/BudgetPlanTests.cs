using System.Text.Json;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactApi.Tests;

/// <summary>Budget Plus: the team sets a paid plan in Xolve Ops; the planner reads it from /api/budget/me.</summary>
public class BudgetPlanTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Site = "https://xolve-it.pages.dev";
    private const string Install = "abcdef0123456789abcd";

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryOpsStore _store = new();
    private readonly BudgetService _budget;
    private readonly OpsService _ops;

    public BudgetPlanTests()
    {
        _budget = new BudgetService(_store, _clock) { TicketSecret = new byte[32] };
        _ops = new OpsService(_store, new OpsOptions { TokenSecret = new string('s', 48), SetupCode = "setup-code-0123456789", AllowedOrigins = [Site] },
            NullLogger<OpsService>.Instance, _clock);
    }

    private async Task<(int Status, JsonElement Body)> Ops(string method, string path, object? body = null, string? token = null)
    {
        var bytes = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, Web);
        var r = await _ops.HandleAsync(new OpsRequest(method, path, token is null ? null : "Bearer " + token, Site, bytes.Length, new MemoryStream(bytes),
            new Dictionary<string, string>()), CancellationToken.None);
        return (r.StatusCode, JsonSerializer.SerializeToElement(r.Body, Web));
    }

    private async Task<JsonElement> Me() =>
        JsonSerializer.SerializeToElement((await _budget.MeAsync(Site, Install, CancellationToken.None)).Body, Web).GetProperty("account");

    private async Task<(string Owner, string AccountId)> Setup()
    {
        var acc = JsonSerializer.SerializeToUtf8Bytes(new { id = Install, username = "tunde", name = "Tunde Bello", phone = "0803 555 0101", agree = true, app = "web" }, Web);
        Assert.Equal(200, (await _budget.CreateAccountAsync(Site, acc.Length, new MemoryStream(acc), CancellationToken.None)).StatusCode);
        var id = JsonSerializer.Deserialize<OpsBudgetAccount>((await _store.ListAsync(BudgetService.AccountKind, null, CancellationToken.None))[0], Web)!.Id;
        var (_, body) = await Ops("POST", "setup", new { code = "setup-code-0123456789", username = "jp", displayName = "JP", password = "Owner-pass-2026!" });
        return (body.GetProperty("token").GetString()!, id);
    }

    [Fact]
    public async Task New_accounts_are_free_and_a_paid_plan_runs_until_its_date()
    {
        var (owner, id) = await Setup();
        Assert.Equal("free", (await Me()).GetProperty("plan").GetString());

        Assert.Equal(400, (await Ops("POST", "budget/plan", new { id, plan = "business-plus" }, owner)).Status);        // needs a paid-up date
        Assert.Equal(400, (await Ops("POST", "budget/plan", new { id, plan = "gold", until = "2027-01-18" }, owner)).Status);
        Assert.Equal(404, (await Ops("POST", "budget/plan", new { id = "nope", plan = "business-plus", until = "2027-01-18" }, owner)).Status);
        Assert.Equal(200, (await Ops("POST", "budget/plan", new { id, plan = "business-pro-premier", until = "2027-01-18" }, owner)).Status);
        Assert.Equal("business-pro-premier", (await Me()).GetProperty("plan").GetString());
        Assert.Equal(200, (await Ops("POST", "budget/plan", new { id, plan = "business-plus", until = "2027-01-18", note = "Paid by transfer" }, owner)).Status);

        var me = await Me();
        Assert.Equal("business-plus", me.GetProperty("plan").GetString());
        Assert.Equal("2027-01-18", me.GetProperty("planUntil").GetString());

        _clock.Now = new DateTimeOffset(2027, 1, 18, 22, 0, 0, TimeSpan.Zero);           // still the last paid day
        Assert.Equal("business-plus", (await Me()).GetProperty("plan").GetString());
        _clock.Now = new DateTimeOffset(2027, 1, 19, 9, 0, 0, TimeSpan.Zero);            // lapsed
        Assert.Equal("free", (await Me()).GetProperty("plan").GetString());

        owner = (await Ops("POST", "login", new { username = "jp", password = "Owner-pass-2026!" })).Body.GetProperty("token").GetString()!;
        var (_, stats) = await Ops("GET", "budget", token: owner);
        Assert.Equal(0, stats.GetProperty("accounts").GetProperty("paid").GetInt32());
        Assert.Equal("business-plus", stats.GetProperty("people")[0].GetProperty("planSaved").GetString());
    }

    [Fact]
    public async Task Only_staff_who_can_record_payments_may_change_plans()
    {
        var (owner, id) = await Setup();
        Assert.Equal(200, (await Ops("POST", "staff/save", new { username = "ade", displayName = "Ade", level = 1, password = "Temp-pass-123" }, owner)).Status);
        var temp = (await Ops("POST", "login", new { username = "ade", password = "Temp-pass-123" })).Body.GetProperty("token").GetString();
        var member = (await Ops("POST", "me/password", new { current = "Temp-pass-123", @new = "Own-pass-4567" }, temp)).Body.GetProperty("token").GetString();
        Assert.Equal(403, (await Ops("POST", "budget/plan", new { id, plan = "personal-plus", until = "2027-01-18" }, member)).Status);
        Assert.Equal(401, (await Ops("POST", "budget/plan", new { id, plan = "personal-plus", until = "2027-01-18" })).Status);
    }
}
