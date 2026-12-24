using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ContactApi.Core.Ops;

namespace ContactApi.Tests;

/// <summary>Paying for Budget Plus online, and the encrypted Backup and sync vault.</summary>
public class BudgetPayVaultTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Site = "https://xolve-it.pages.dev";
    private const string Install = "abcdef0123456789abcd";
    private const string Phone2 = "zzzzzz0123456789zzzz";

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Stands in for Paystack: remembers what it was asked and reports whatever the test says.</summary>
    private sealed class FakeGateway : IPaymentGateway
    {
        public static readonly byte[] Key = "sk_test_fake_key_for_tests_only"u8.ToArray();
        public List<PaymentRequest> Started { get; } = [];
        public Dictionary<string, PaymentCheck> Results { get; } = [];
        public Task<PaymentStart> StartAsync(PaymentRequest request, CancellationToken ct)
        {
            Started.Add(request);
            return Task.FromResult(new PaymentStart(true, "https://checkout.paystack.com/" + request.Reference, null));
        }
        public Task<PaymentCheck?> VerifyAsync(string reference, CancellationToken ct) =>
            Task.FromResult(Results.TryGetValue(reference, out var r) ? r : null);
        public bool CheckSignature(ReadOnlySpan<byte> body, string? signature) =>
            signature is not null && signature == Sign(body.ToArray());
        public static string Sign(byte[] body) => Convert.ToHexString(HMACSHA512.HashData(Key, body)).ToLowerInvariant();
    }

    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryOpsStore _store = new();
    private readonly FakeGateway _gw = new();
    private readonly BudgetService _budget;

    public BudgetPayVaultTests()
    {
        _budget = new BudgetService(_store, _clock) { TicketSecret = new byte[32], Payments = _gw };
    }

    private static MemoryStream Body(object o, out long length)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(o, Web);
        length = bytes.Length;
        return new MemoryStream(bytes);
    }

    private static JsonElement J(OpsResult r) => JsonSerializer.SerializeToElement(r.Body, Web);

    private async Task<string> SignUp(string install = Install, string username = "tunde", string phone = "0803 555 0101")
    {
        var s = Body(new { id = install, username, name = "Tunde Bello", phone, email = "tunde@example.com", agree = true, app = "web" }, out var len);
        Assert.Equal(200, (await _budget.CreateAccountAsync(Site, len, s, CancellationToken.None)).StatusCode);
        return JsonSerializer.Deserialize<OpsBudgetAccount>((await _store.GetAsync(BudgetService.AccountKind,
            JsonSerializer.Deserialize<Dictionary<string, string>>((await _store.GetAsync("budgetname", username, CancellationToken.None))!)!["a"], CancellationToken.None))!, Web)!.Id;
    }

    private async Task<JsonElement> Me(string install = Install) => J(await _budget.MeAsync(Site, install, CancellationToken.None)).GetProperty("account");

    private async Task<string> StartPay(string plan, string cycle)
    {
        var r = await _budget.PayStartAsync(Site, null, Body(new { id = Install, plan, cycle, app = "web" }, out _), CancellationToken.None);
        Assert.Equal(200, r.StatusCode);
        return J(r).GetProperty("reference").GetString()!;
    }

    private async Task<OpsResult> Webhook(string reference, long amount, string currency = "NGN", string? signature = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { @event = "charge.success", data = new { reference, status = "success", amount, currency } });
        return await _budget.PayWebhookAsync(body, signature ?? FakeGateway.Sign(body), CancellationToken.None);
    }

    [Fact]
    public async Task The_price_comes_from_the_server_and_a_signed_webhook_switches_the_plan_on()
    {
        await SignUp();
        var reference = await StartPay("personal-plus", "month");
        var started = Assert.Single(_gw.Started);
        Assert.Equal(1_000_00, started.AmountMinor);          // ₦1,000 in kobo, whatever the browser says
        Assert.Equal("NGN", started.Currency);
        Assert.Equal("tunde@example.com", started.Email);
        Assert.Equal("free", (await Me()).GetProperty("plan").GetString());

        Assert.Equal(401, (await Webhook(reference, 1_000_00, signature: new string('0', 128))).StatusCode);
        Assert.Equal("free", (await Me()).GetProperty("plan").GetString());

        Assert.Equal(200, (await Webhook(reference, 1_000_00)).StatusCode);
        var me = await Me();
        Assert.Equal("personal-plus", me.GetProperty("plan").GetString());
        Assert.Equal("2027-01-21", me.GetProperty("planUntil").GetString());

        // the same webhook again (providers retry) changes nothing
        await Webhook(reference, 1_000_00);
        Assert.Equal("2027-01-21", (await Me()).GetProperty("planUntil").GetString());

        // renewing the same plan adds on to the paid-up date; a year adds a year
        var again = await StartPay("personal-plus", "year");
        Assert.Equal(10_000_00, _gw.Started[^1].AmountMinor);
        await Webhook(again, 10_000_00);
        Assert.Equal("2028-01-21", (await Me()).GetProperty("planUntil").GetString());
    }

    [Fact]
    public async Task Short_or_wrong_currency_payments_are_not_applied_and_verify_works_without_the_webhook()
    {
        await SignUp();
        var reference = await StartPay("business-plus", "month");
        await Webhook(reference, 1_000_00);                    // less than ₦2,500
        await Webhook(reference, 2_500_00, "USD");
        Assert.Equal("free", (await Me()).GetProperty("plan").GetString());

        _gw.Results[reference] = new PaymentCheck(reference, "success", 2_500_00, "NGN");
        var v = J(await _budget.PayVerifyAsync(Site, reference, CancellationToken.None));
        Assert.Equal("paid", v.GetProperty("status").GetString());
        Assert.Equal("business-plus", v.GetProperty("plan").GetString());
        Assert.Equal("business-plus", (await Me()).GetProperty("plan").GetString());

        // the webhook arriving afterwards doesn't add a second month
        await Webhook(reference, 2_500_00);
        Assert.Equal("2027-01-21", (await Me()).GetProperty("planUntil").GetString());
    }

    [Fact]
    public async Task Paying_needs_an_account_a_real_plan_and_online_payment_switched_on()
    {
        Assert.Equal(401, (await _budget.PayStartAsync(Site, null, Body(new { id = Install, plan = "personal-plus" }, out _), CancellationToken.None)).StatusCode);
        await SignUp();
        Assert.Equal(400, (await _budget.PayStartAsync(Site, null, Body(new { id = Install, plan = "gold" }, out _), CancellationToken.None)).StatusCode);
        Assert.Equal(403, (await _budget.PayStartAsync("https://evil.example", null, Body(new { id = Install, plan = "personal-plus" }, out _), CancellationToken.None)).StatusCode);
        Assert.Equal(400, (await _budget.PayVerifyAsync(Site, "not-a-ref", CancellationToken.None)).StatusCode);
        Assert.True(J(await _budget.MeAsync(Site, Install, CancellationToken.None)).GetProperty("payOnline").GetBoolean());

        var off = new BudgetService(_store, _clock) { TicketSecret = new byte[32] };
        Assert.Equal(503, (await off.PayStartAsync(Site, null, Body(new { id = Install, plan = "personal-plus" }, out _), CancellationToken.None)).StatusCode);
        Assert.False(J(await off.MeAsync(Site, Install, CancellationToken.None)).GetProperty("payOnline").GetBoolean());
    }

    private Task<OpsResult> Save(string install, int? rev, string data = "QUJDRA==", bool force = false) =>
        _budget.VaultSaveAsync(Site, null, Body(new { id = install, rev, force, salt = "c2FsdHNhbHRzYWx0c2FsdA==", iv = "aXZpdml2aXZpdml2", data, app = "web" }, out _), CancellationToken.None);

    [Fact]
    public async Task Backup_is_free_and_keeps_working_after_a_plan_ends()
    {
        Assert.Equal(401, (await Save(Install, 0)).StatusCode);     // signed in only
        await SignUp();
        Assert.Equal(1, J(await Save(Install, 0)).GetProperty("rev").GetInt32());

        await Webhook(await StartPay("personal-plus", "month"), 1_000_00);
        _clock.Now = _clock.Now.AddMonths(3);                     // plan ran out
        Assert.Equal(200, (await Save(Install, 1)).StatusCode);

        var got = J(await _budget.VaultGetAsync(Site, Install, false, CancellationToken.None));
        Assert.Equal("QUJDRA==", got.GetProperty("data").GetString());
        Assert.False(J(await _budget.VaultGetAsync(Site, Install, true, CancellationToken.None)).TryGetProperty("data", out _));

        Assert.Equal(200, (await _budget.VaultDeleteAsync(Site, null, Body(new { id = Install }, out _), CancellationToken.None)).StatusCode);
        Assert.False(J(await _budget.VaultGetAsync(Site, Install, false, CancellationToken.None)).GetProperty("has").GetBoolean());
    }

    private async Task<JsonElement> MyPlan() => J(await _budget.MyPlanAsync(Site, Install, CancellationToken.None));
    private Task<OpsResult> Change(string action) => _budget.PlanChangeAsync(Site, null, Body(new { id = Install, action }, out _), CancellationToken.None);

    [Fact]
    public async Task Cancelling_keeps_the_paid_time_can_be_undone_and_paying_undoes_it()
    {
        Assert.Equal(401, (await Change("cancel")).StatusCode);
        await SignUp();
        Assert.Equal(409, (await Change("cancel")).StatusCode);       // nothing to cancel on Free
        Assert.Empty((await MyPlan()).GetProperty("payments").EnumerateArray());

        var reference = await StartPay("personal-plus", "month");
        await StartPay("personal-plus", "year");                      // opened, never paid: not listed
        await Webhook(reference, 1_000_00);
        Assert.Equal(400, (await Change("refund")).StatusCode);

        Assert.Equal(200, (await Change("cancel")).StatusCode);
        var a = (await MyPlan()).GetProperty("account");
        Assert.True(a.GetProperty("planCancelled").GetBoolean());
        Assert.Equal("personal-plus", a.GetProperty("plan").GetString());
        Assert.Equal("2027-01-21", a.GetProperty("planUntil").GetString());
        var pay = Assert.Single((await MyPlan()).GetProperty("payments").EnumerateArray());
        Assert.Equal(1000m, pay.GetProperty("amount").GetDecimal());
        Assert.Equal(reference, pay.GetProperty("reference").GetString());

        await Change("keep");
        Assert.False((await Me()).GetProperty("planCancelled").GetBoolean());

        await Change("cancel");
        await Webhook(await StartPay("personal-plus", "month"), 1_000_00);
        Assert.False((await Me()).GetProperty("planCancelled").GetBoolean());
        Assert.Equal("2027-02-21", (await Me()).GetProperty("planUntil").GetString());

        await Change("cancel");
        _clock.Now = _clock.Now.AddMonths(6);
        Assert.Equal("free", (await Me()).GetProperty("plan").GetString());
        Assert.False((await Me()).GetProperty("planCancelled").GetBoolean());
    }

    [Fact]
    public async Task Someone_elses_payments_are_never_shown()
    {
        await SignUp();
        await Webhook(await StartPay("personal-plus", "month"), 1_000_00);
        var s = Body(new { id = Phone2, username = "someone.else", name = "Ada Obi", phone = "08031112222", email = "ada@example.com", agree = true, app = "web" }, out var len);
        Assert.Equal(200, (await _budget.CreateAccountAsync(Site, len, s, CancellationToken.None)).StatusCode);
        Assert.Empty(J(await _budget.MyPlanAsync(Site, Phone2, CancellationToken.None)).GetProperty("payments").EnumerateArray());
    }

    [Fact]
    public async Task Moving_up_a_plan_carries_the_unused_days_over_and_moving_down_is_refused()
    {
        await SignUp();
        var smaller = await StartPay("personal-plus", "month");       // a second checkout page left open
        await Webhook(await StartPay("personal-plus", "month"), 1_000_00);   // to 21 January: 31 days left
        Assert.Equal(13, (await MyPlan()).GetProperty("carry").GetProperty("business-plus").GetInt32());   // 31 days x 1,000 / 2,500, rounded up

        await Webhook(await StartPay("business-plus", "month"), 2_500_00);
        var me = await Me();
        Assert.Equal("business-plus", me.GetProperty("plan").GetString());
        Assert.Equal("2027-02-03", me.GetProperty("planUntil").GetString());   // 21 January + 13 days

        Assert.Equal(409, (await _budget.PayStartAsync(Site, null, Body(new { id = Install, plan = "personal-plus", cycle = "month" }, out _), CancellationToken.None)).StatusCode);

        await Webhook(smaller, 1_000_00);                             // the old page is paid anyway: they keep Business Plus, and gain days
        me = await Me();
        Assert.Equal("business-plus", me.GetProperty("plan").GetString());
        Assert.Equal("2027-02-16", me.GetProperty("planUntil").GetString());
    }

    [Fact]
    public async Task Two_devices_cannot_overwrite_each_other_by_accident()
    {
        await SignUp();
        await Webhook(await StartPay("personal-plus", "month"), 1_000_00);
        // a second device signs in to the same account
        var acct = await SignUpOther();
        Assert.Equal(200, (await Save(Install, 0)).StatusCode);                 // rev 1
        Assert.Equal(409, (await Save(Phone2, 0)).StatusCode);                  // phone hadn't seen rev 1
        Assert.Equal(200, (await Save(Phone2, 1)).StatusCode);                  // now it has: rev 2
        Assert.Equal(409, (await Save(Install, 1)).StatusCode);
        Assert.Equal(200, (await Save(Install, 1, force: true)).StatusCode);    // "keep this device's copy"
        Assert.Equal(3, J(await _budget.VaultGetAsync(Site, Phone2, true, CancellationToken.None)).GetProperty("rev").GetInt32());
        Assert.NotNull(acct);
    }

    [Fact]
    public async Task Backups_are_size_limited_and_must_look_encrypted()
    {
        await SignUp();
        await Webhook(await StartPay("personal-plus", "month"), 1_000_00);
        Assert.Equal(400, (await Save(Install, 0, "not base64 at all!")).StatusCode);
        Assert.Equal(413, (await Save(Install, 0, new string('A', BudgetService.MaxVaultChars + 8_000))).StatusCode);
        Assert.Equal(200, (await Save(Install, 0, new string('A', 300_000))).StatusCode);
        Assert.Equal(401, (await _budget.VaultGetAsync(Site, "nobodynobodynobody00", false, CancellationToken.None)).StatusCode);
    }

    /// <summary>Links a second install to the same account, as signing in on another device does.</summary>
    private async Task<string> SignUpOther()
    {
        var a = JsonSerializer.Deserialize<OpsBudgetAccount>((await _store.ListAsync(BudgetService.AccountKind, null, CancellationToken.None))[0], Web)!;
        var u = new OpsBudgetUser { Id = Phone2, AccountId = a.Id, FirstSeen = _clock.Now, LastSeen = _clock.Now };
        await _store.PutAsync(BudgetService.Kind, Phone2, JsonSerializer.Serialize(u, Web), CancellationToken.None);
        return a.Id;
    }
}
