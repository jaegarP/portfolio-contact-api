using System.Text.Json;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactApi.Tests;

/// <summary>"Forgot your password?" in Xolve Ops: email codes, limits, and keeping your own reset email.</summary>
public class OpsRecoveryTests
{
    private const string OwnerPassword = "Owner-pass-2026!";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly InMemoryOpsStore _store = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
    private readonly LogOnlyOpsMailer _mail = new();
    private readonly OpsService _ops;

    public OpsRecoveryTests()
    {
        _ops = new OpsService(_store, new OpsOptions { TokenSecret = new string('s', 48), SetupCode = "setup-code-0123456789", AllowedOrigins = ["https://xolve-it.pages.dev"] },
            NullLogger<OpsService>.Instance, _clock) { Mailer = _mail };
    }

    private async Task<(int Status, JsonElement Body)> Call(string method, string path, object? body = null, string? token = null)
    {
        var bytes = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, Web);
        var r = await _ops.HandleAsync(new OpsRequest(method, path, token is null ? null : "Bearer " + token, "https://xolve-it.pages.dev",
            bytes.Length, new MemoryStream(bytes), new Dictionary<string, string>()), CancellationToken.None);
        return (r.StatusCode, JsonSerializer.SerializeToElement(r.Body, Web));
    }

    private async Task<string> Owner(string? email = "owner@example.com")
    {
        var (_, body) = await Call("POST", "setup", new { code = "setup-code-0123456789", username = "jp", displayName = "Joseph Mark", password = OwnerPassword, email });
        return body.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Forgot_password_emails_a_code_that_sets_a_new_password_and_signs_out_old_logins()
    {
        var old = await Owner();
        var (s, body) = await Call("POST", "forgot", new { login = "JP" });
        Assert.Equal(200, s);
        Assert.Contains("If that account", body.GetProperty("message").GetString());
        var (email, code) = Assert.Single(_mail.Sent);
        Assert.Equal("owner@example.com", email);

        Assert.Equal(400, (await Call("POST", "reset", new { login = "jp", code, password = "short" })).Status);   // weak password: code still usable
        var ok = await Call("POST", "reset", new { login = "owner@example.com", code = code[..3] + " " + code[3..], password = "Brand-new-pass-1" });
        Assert.Equal(200, ok.Status);
        Assert.False(string.IsNullOrEmpty(ok.Body.GetProperty("token").GetString()));

        Assert.Equal(401, (await Call("GET", "me", token: old)).Status);                                         // old logins stop
        Assert.Equal(401, (await Call("POST", "login", new { username = "jp", password = OwnerPassword })).Status);
        Assert.Equal(200, (await Call("POST", "login", new { username = "jp", password = "Brand-new-pass-1" })).Status);
        Assert.Equal(400, (await Call("POST", "reset", new { login = "jp", code, password = "Another-pass-22" })).Status); // used up
    }

    [Fact]
    public async Task Replies_never_reveal_whether_an_account_exists_and_codes_are_limited()
    {
        await Owner();
        var unknown = await Call("POST", "forgot", new { login = "nobody" });
        var known = await Call("POST", "forgot", new { login = "jp" });
        Assert.Equal(unknown.Body.GetProperty("message").GetString(), known.Body.GetProperty("message").GetString());

        await Call("POST", "forgot", new { login = "jp" });
        await Call("POST", "forgot", new { login = "jp" });
        await Call("POST", "forgot", new { login = "jp" });
        Assert.Equal(3, _mail.Sent.Count);                                       // 3 per 15 minutes

        var code = _mail.Sent[^1].Code;
        var bad = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++) await Call("POST", "reset", new { login = "jp", code = bad, password = "Brand-new-pass-1" });
        Assert.Equal(400, (await Call("POST", "reset", new { login = "jp", code, password = "Brand-new-pass-1" })).Status); // locked after 5

        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.Equal(200, (await Call("POST", "forgot", new { login = "jp" })).Status);
        Assert.Equal(4, _mail.Sent.Count);
        Assert.Equal(200, (await Call("POST", "reset", new { login = "jp", code = _mail.Sent[^1].Code, password = "Brand-new-pass-1" })).Status);
    }

    [Fact]
    public async Task Codes_expire_after_15_minutes()
    {
        await Owner();
        await Call("POST", "forgot", new { login = "jp" });
        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.Equal(400, (await Call("POST", "reset", new { login = "jp", code = _mail.Sent[^1].Code, password = "Brand-new-pass-1" })).Status);
    }

    [Fact]
    public async Task People_set_their_own_reset_email_with_their_password()
    {
        var token = await Owner(email: null);
        await Call("POST", "forgot", new { login = "jp" });
        Assert.Empty(_mail.Sent);                                                // no email saved: nothing sent

        Assert.Equal(400, (await Call("POST", "me/email", new { email = "me@example.com", password = "wrong-password" }, token)).Status);
        Assert.Equal(400, (await Call("POST", "me/email", new { email = "not-an-email", password = OwnerPassword }, token)).Status);
        var set = await Call("POST", "me/email", new { email = "me@example.com", password = OwnerPassword }, token);
        Assert.Equal(200, set.Status);
        Assert.Equal("me@example.com", set.Body.GetProperty("me").GetProperty("email").GetString());

        await Call("POST", "forgot", new { login = "ME@example.com" });
        Assert.Equal("me@example.com", Assert.Single(_mail.Sent).Email);
    }

    [Fact]
    public async Task Without_the_email_service_people_are_told_to_ask_an_administrator()
    {
        var ops = new OpsService(_store, new OpsOptions { TokenSecret = new string('s', 48), AllowedOrigins = ["https://xolve-it.pages.dev"] }, NullLogger<OpsService>.Instance);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { login = "jp" }, Web);
        var r = await ops.HandleAsync(new OpsRequest("POST", "forgot", null, "https://xolve-it.pages.dev", bytes.Length, new MemoryStream(bytes), new Dictionary<string, string>()), CancellationToken.None);
        Assert.Equal(503, r.StatusCode);
    }
}
