using System.Text;
using System.Text.Json;
using ContactApi.Core;
using ContactApi.Core.Models;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactApi.Tests;

public class OpsTests
{
    private const string SetupCode = "setup-code-0123456789";
    private const string OwnerPassword = "Owner-pass-2026!";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly InMemoryOpsStore _store = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
    private readonly OpsService _ops;

    public OpsTests()
    {
        _ops = new OpsService(_store, new OpsOptions
        {
            TokenSecret = new string('s', 48),
            SetupCode = SetupCode,
            AllowedOrigins = ["https://xolve-it.pages.dev"],
        }, NullLogger<OpsService>.Instance, _clock);
    }

    private async Task<(int Status, JsonElement Body)> Call(string method, string path, object? body = null, string? token = null,
        string origin = "https://xolve-it.pages.dev", Dictionary<string, string>? query = null)
    {
        var bytes = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, Web);
        var r = await _ops.HandleAsync(new OpsRequest(method, path, token is null ? null : "Bearer " + token, origin,
            bytes.Length, new MemoryStream(bytes), query ?? []), CancellationToken.None);
        return (r.StatusCode, JsonSerializer.SerializeToElement(r.Body, Web));
    }

    private async Task<string> SetUpOwner()
    {
        var (status, body) = await Call("POST", "setup", new { code = SetupCode, username = "jp", displayName = "JP", password = OwnerPassword });
        Assert.Equal(200, status);
        return body.GetProperty("token").GetString()!;
    }

    private async Task<string> AddAndSignIn(string owner, string username, int level)
    {
        Assert.Equal(200, (await Call("POST", "staff/save", new { username, displayName = username, level, password = "Temp-pass-123" }, owner)).Status);
        var login = await Call("POST", "login", new { username, password = "Temp-pass-123" });
        var temp = login.Body.GetProperty("token").GetString()!;
        var changed = await Call("POST", "me/password", new { current = "Temp-pass-123", @new = "Own-pass-4567" }, temp);
        Assert.Equal(200, changed.Status);
        return changed.Body.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Setup_works_once_and_needs_the_right_code()
    {
        Assert.True((await Call("GET", "status")).Body.GetProperty("setupNeeded").GetBoolean());
        Assert.Equal(403, (await Call("POST", "setup", new { code = "wrong-code-wrong-code", username = "jp", displayName = "JP", password = OwnerPassword })).Status);
        await SetUpOwner();
        Assert.False((await Call("GET", "status")).Body.GetProperty("setupNeeded").GetBoolean());
        Assert.Equal(409, (await Call("POST", "setup", new { code = SetupCode, username = "eve", displayName = "Eve", password = OwnerPassword })).Status);
    }

    [Fact]
    public async Task Passwords_are_hashed_and_wrong_ones_lock_the_account()
    {
        await SetUpOwner();
        var stored = await _store.GetAsync("staff", "jp", CancellationToken.None);
        Assert.DoesNotContain(OwnerPassword, stored);
        Assert.Contains("PBKDF2-SHA256$", stored);

        for (var i = 0; i < 5; i++) Assert.Equal(401, (await Call("POST", "login", new { username = "jp", password = "wrong-password" })).Status);
        Assert.Equal(423, (await Call("POST", "login", new { username = "jp", password = OwnerPassword })).Status);
        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.Equal(200, (await Call("POST", "login", new { username = "jp", password = OwnerPassword })).Status);
        Assert.Equal(401, (await Call("POST", "login", new { username = "nobody", password = OwnerPassword })).Status);
    }

    [Fact]
    public async Task Tampered_expired_or_missing_tokens_are_refused()
    {
        var token = await SetUpOwner();
        Assert.Equal(200, (await Call("GET", "data", token: token)).Status);
        Assert.Equal(401, (await Call("GET", "data")).Status);
        Assert.Equal(401, (await Call("GET", "data", token: token[..^2] + (token[^2] == 'A' ? "BB" : "AA"))).Status);
        Assert.Equal(401, (await Call("GET", "data", token: "x" + token[1..])).Status);
        _clock.Now = _clock.Now.AddHours(13);
        Assert.Equal(401, (await Call("GET", "data", token: token)).Status);
    }

    [Fact]
    public async Task Other_sites_are_refused()
    {
        await SetUpOwner();
        Assert.Equal(403, (await Call("POST", "login", new { username = "jp", password = OwnerPassword }, origin: "https://evil.example")).Status);
    }

    [Fact]
    public async Task New_staff_must_change_their_temporary_password_first()
    {
        var owner = await SetUpOwner();
        await Call("POST", "staff/save", new { username = "ada", displayName = "Ada", level = 1, password = "Temp-pass-123" }, owner);
        var temp = (await Call("POST", "login", new { username = "ada", password = "Temp-pass-123" })).Body.GetProperty("token").GetString()!;
        var blocked = await Call("GET", "data", token: temp);
        Assert.Equal(403, blocked.Status);
        Assert.True(blocked.Body.GetProperty("mustChangePassword").GetBoolean());
    }

    [Fact]
    public async Task Team_members_do_not_see_money_or_manage_staff()
    {
        var owner = await SetUpOwner();
        var member = await AddAndSignIn(owner, "ada", OpsLevels.Member);
        await _ops.AddWebsiteLeadAsync(Order(), "XO-261214-AAAA", CancellationToken.None);
        var converted = await Call("POST", "lead/convert", new { leadId = "XO-261214-AAAA", price = 10000 }, owner);
        Assert.Equal(200, converted.Status);

        var data = (await Call("GET", "data", token: member)).Body;
        var job = data.GetProperty("jobs")[0];
        Assert.False(job.TryGetProperty("price", out _));
        Assert.False(job.TryGetProperty("owed", out _));
        Assert.Equal(0, data.GetProperty("payments").GetArrayLength());
        Assert.Equal(403, (await Call("POST", "staff/save", new { username = "bob", displayName = "Bob", level = 1, password = "Temp-pass-123" }, member)).Status);
        Assert.Equal(403, (await Call("POST", "expense/save", new { date = "2026-12-14", amount = 500, description = "Data", category = "Data and airtime" }, member)).Status);
        Assert.Equal(403, (await Call("GET", "log", token: member)).Status);
    }

    [Fact]
    public async Task Website_order_becomes_a_lead_then_a_job_and_payments_reduce_what_is_owed()
    {
        var owner = await SetUpOwner();
        await _ops.AddWebsiteLeadAsync(Order(), "XO-261214-BBBB", CancellationToken.None);
        var lead = (await Call("GET", "data", token: owner)).Body.GetProperty("leads")[0];
        Assert.Equal("New", lead.GetProperty("status").GetString());
        Assert.Equal("Website", lead.GetProperty("source").GetString());

        var conv = await Call("POST", "lead/convert", new { leadId = "XO-261214-BBBB", currency = "NGN", price = 25000, discount = 15000 }, owner);
        Assert.Equal(200, conv.Status);
        var jobId = conv.Body.GetProperty("job").GetProperty("id").GetString()!;

        Assert.Equal(409, (await Call("POST", "payment/add", new { jobId, amount = 12000, date = "2026-12-14" }, owner)).Status);
        Assert.Equal(200, (await Call("POST", "payment/add", new { jobId, amount = 4000, date = "2026-12-14", method = "Bank transfer" }, owner)).Status);

        var data = (await Call("GET", "data", token: owner)).Body;
        var job = data.GetProperty("jobs")[0];
        Assert.Equal(10000m, job.GetProperty("invoiced").GetDecimal());
        Assert.Equal(4000m, job.GetProperty("received").GetDecimal());
        Assert.Equal(6000m, job.GetProperty("owed").GetDecimal());
        Assert.Equal("Won", data.GetProperty("leads")[0].GetProperty("status").GetString());

        // The same customer ordering again is matched to the existing client by phone.
        await _ops.AddWebsiteLeadAsync(Order() with { Email = "" }, "XO-261214-CCCC", CancellationToken.None);
        var again = await Call("POST", "lead/convert", new { leadId = "XO-261214-CCCC" }, owner);
        Assert.Equal(conv.Body.GetProperty("client").GetProperty("id").GetString(), again.Body.GetProperty("client").GetProperty("id").GetString());
    }

    [Fact]
    public async Task Records_with_history_cannot_be_deleted()
    {
        var owner = await SetUpOwner();
        await _ops.AddWebsiteLeadAsync(Order(), "XO-261214-DDDD", CancellationToken.None);
        var conv = await Call("POST", "lead/convert", new { leadId = "XO-261214-DDDD", price = 10000 }, owner);
        var jobId = conv.Body.GetProperty("job").GetProperty("id").GetString()!;
        var clientId = conv.Body.GetProperty("client").GetProperty("id").GetString()!;
        await Call("POST", "payment/add", new { jobId, amount = 1000, date = "2026-12-14" }, owner);

        Assert.Equal(409, (await Call("POST", "job/delete", new { id = jobId }, owner)).Status);
        Assert.Equal(409, (await Call("POST", "client/delete", new { id = clientId }, owner)).Status);
        Assert.Equal(409, (await Call("POST", "lead/delete", new { id = "XO-261214-DDDD" }, owner)).Status);
        Assert.Equal(409, (await Call("POST", "job/save", new { id = jobId, price = 500 }, owner)).Status);
    }

    [Fact]
    public async Task There_is_always_an_active_owner_and_admins_cannot_touch_owners()
    {
        var owner = await SetUpOwner();
        var admin = await AddAndSignIn(owner, "kemi", OpsLevels.Admin);
        Assert.Equal(409, (await Call("POST", "staff/save", new { username = "jp", active = false }, owner)).Status);
        Assert.Equal(403, (await Call("POST", "staff/save", new { username = "jp", active = false }, admin)).Status);
        Assert.Equal(403, (await Call("POST", "staff/password", new { username = "jp", password = "Hijack-pass-1" }, admin)).Status);
        Assert.Equal(403, (await Call("POST", "staff/save", new { username = "kemi", level = 0 }, admin)).Status);
    }

    [Fact]
    public async Task Switching_someone_off_signs_them_out_immediately()
    {
        var owner = await SetUpOwner();
        var member = await AddAndSignIn(owner, "ada", OpsLevels.Member);
        Assert.Equal(200, (await Call("GET", "data", token: member)).Status);
        Assert.Equal(200, (await Call("POST", "staff/save", new { username = "ada", active = false }, owner)).Status);
        Assert.Equal(401, (await Call("GET", "data", token: member)).Status);
        Assert.Equal(403, (await Call("POST", "login", new { username = "ada", password = "Own-pass-4567" })).Status);
    }

    [Fact]
    public async Task Changes_are_written_to_the_audit_log()
    {
        var owner = await SetUpOwner();
        await Call("POST", "client/save", new { name = "Mama Ngozi Stores" }, owner);
        var log = (await Call("GET", "log", token: owner)).Body.GetProperty("entries");
        Assert.Equal("Added client", log[0].GetProperty("action").GetString());
        Assert.Contains(log.EnumerateArray(), e => e.GetProperty("action").GetString() == "Set up Xolve Ops");
    }

    [Fact]
    public async Task Owner_can_change_what_each_level_may_do()
    {
        var owner = await SetUpOwner();
        var member = await AddAndSignIn(owner, "ada", OpsLevels.Member);
        Assert.Equal(403, (await Call("GET", "log", token: member)).Status);
        Assert.Equal(200, (await Call("POST", "permissions/save", new { permissions = new Dictionary<string, string[]> { ["1"] = ["leads.view", "audit.view", "made.up"] } }, owner)).Status);
        Assert.Equal(200, (await Call("GET", "log", token: member)).Status);
        Assert.Equal(403, (await Call("POST", "lead/save", new { name = "Walk-in" }, member)).Status);
    }

    [Fact]
    public async Task Order_service_files_website_orders_as_leads()
    {
        var sinkStore = new InMemoryOpsStore();
        var ops = new OpsService(sinkStore, new OpsOptions { TokenSecret = new string('s', 48) }, NullLogger<OpsService>.Instance);
        var service = new OrderService(new FakeStore(), new LogOnlyOrderMailer(NullLogger<LogOnlyOrderMailer>.Instance),
            new OrderOptions(), new ContactOptions(), NullLogger<OrderService>.Instance, ops);
        var body = JsonSerializer.SerializeToUtf8Bytes(new { kind = "order", service = "Website", name = "Tunde", phone = "+234 803 000 0000", summary = "A site for my shop" }, Web);
        var r = await service.HandleAsync(new IncomingContact("https://xolve-it.pages.dev", "1.2.3.4", "test", body.Length, new MemoryStream(body)), CancellationToken.None);
        Assert.Equal(200, r.StatusCode);
        var leads = await sinkStore.ListAsync("lead", null, CancellationToken.None);
        Assert.Single(leads);
        Assert.Contains("Tunde", leads[0]);
    }

    [Fact]
    public void Team_email_links_to_the_lead_in_ops()
    {
        var text = OrderEmailTemplate.TeamPlainText(Order(), "XO-261214-EEEE", "https://xolve-it.pages.dev/ops/");
        Assert.Contains("https://xolve-it.pages.dev/ops/#lead/XO-261214-EEEE", text);
    }

    private static OrderSubmission Order() => new("order", "Financial model", "Mama Ngozi", "ngozi@example.com", "+234 803 123 4567",
        "WhatsApp", "I need figures for a bank loan.", "", "NG", "NGN", "From ₦10,000*");

    private sealed class FakeStore : IMessageStore
    {
        public Task<int> CountRecentAsync(string ipHash, TimeSpan window, CancellationToken ct) => Task.FromResult(0);
        public Task<string> SaveAsync(ContactSubmission s, string ipHash, string? userAgent, CancellationToken ct) => Task.FromResult("row");
    }
}
