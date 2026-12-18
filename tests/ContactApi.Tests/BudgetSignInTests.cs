using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ContactApi.Core.Ops;

namespace ContactApi.Tests;

/// <summary>
/// Xolve accounts for the Budget Planner: Google / Microsoft (tokens signed here with a test key, nothing goes online),
/// email codes, phone sign-ups, usernames, and the Ops numbers.
/// </summary>
public class BudgetSignInTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string GoogleId = "test-google-client.apps.googleusercontent.com";
    private const string MsId = "cf0d7040-0000-0000-0000-000000000000";
    private const string Id = "abcdef0123456789abcd";
    private const string Id2 = "fedcba9876543210fedc";
    private const string PersonalTid = "9188040d-6c67-4c5b-b112-36a304b66dad";

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly RSA _key = RSA.Create(2048);
    private readonly RSA _otherKey = RSA.Create(2048);
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryOpsStore _store = new();
    private readonly LogOnlyBudgetMailer _mail = new();
    private readonly BudgetService _budget;
    private int _keyFetches;

    public BudgetSignInTests()
    {
        var p = _key.ExportParameters(false);
        var jwk = new IdTokenVerifier.Jwk("k1", B64(p.Modulus!), B64(p.Exponent!));
        var verifier = new IdTokenVerifier(clock: _clock, fetchKeys: (_, _) => { _keyFetches++; return Task.FromResult<IReadOnlyList<IdTokenVerifier.Jwk>>([jwk]); })
        {
            GoogleClientId = GoogleId,
            MicrosoftClientId = MsId,
        };
        _budget = new BudgetService(_store, _clock) { Verifier = verifier, TicketSecret = RandomNumberGenerator.GetBytes(32), Mailer = _mail };
    }

    // ------------------------------------------------------------------ helpers
    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static Stream Body(object o) => new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o, Web)));
    private static JsonElement J(OpsResult r) => JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(r.Body, Web));
    private const string Site = "https://xolve-it.pages.dev";

    private string Token(Dictionary<string, object> claims, RSA? key = null, string kid = "k1", string alg = "RS256")
    {
        var head = B64(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg, kid, typ = "JWT" })));
        var body = B64(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(claims)));
        var sig = (key ?? _key).SignData(Encoding.ASCII.GetBytes(head + "." + body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return head + "." + body + "." + B64(sig);
    }

    private Dictionary<string, object> GoogleClaims(string install = Id) => new()
    {
        ["iss"] = "https://accounts.google.com", ["aud"] = GoogleId, ["sub"] = "1234567890",
        ["email"] = "Ada@Example.com", ["email_verified"] = true, ["name"] = "Ada Lovelace", ["nonce"] = install + ".r4nd0m",
        ["iat"] = _clock.Now.ToUnixTimeSeconds(), ["exp"] = _clock.Now.AddHours(1).ToUnixTimeSeconds(),
    };

    private Dictionary<string, object> MsClaims(string email = "grace@outlook.com", string install = Id) => new()
    {
        ["iss"] = $"https://login.microsoftonline.com/{PersonalTid}/v2.0", ["aud"] = MsId, ["sub"] = "ms-sub", ["tid"] = PersonalTid,
        ["preferred_username"] = email, ["name"] = "Grace Hopper", ["nonce"] = install + ".r4nd0m",
        ["iat"] = _clock.Now.ToUnixTimeSeconds(), ["exp"] = _clock.Now.AddHours(1).ToUnixTimeSeconds(),
    };

    private Task<OpsResult> SignIn(string provider, string token, string install = Id, string? nonce = null, string origin = Site) =>
        _budget.SignInAsync(origin, null, Body(new { id = install, provider, idToken = token, nonce = nonce ?? install + ".r4nd0m", app = "web" }), CancellationToken.None);

    private Task<OpsResult> Create(object body) => _budget.CreateAccountAsync(Site, null, Body(body), CancellationToken.None);

    private static object Profile(string ticket, string username = "ada", string install = Id) => new
    {
        id = install, ticket, username, name = "Ada Lovelace", phone = "0803 123 4567", country = "NG",
        role = "business-owner", heard = "instagram", tips = true, agree = true, app = "web",
    };

    private async Task<List<OpsBudgetAccount>> Accounts() =>
        (await _store.ListAsync(BudgetService.AccountKind, null, CancellationToken.None)).Select(j => JsonSerializer.Deserialize<OpsBudgetAccount>(j, Web)!).ToList();

    private async Task<OpsBudgetUser?> Install(string id = Id) =>
        await _store.GetAsync(BudgetService.Kind, id, CancellationToken.None) is { } json ? JsonSerializer.Deserialize<OpsBudgetUser>(json, Web) : null;

    private async Task<string> GoogleTicket()
    {
        var r = J(await SignIn("google", Token(GoogleClaims())));
        Assert.Equal("new", r.GetProperty("status").GetString());
        Assert.Equal("ada@example.com", r.GetProperty("email").GetString());
        return r.GetProperty("ticket").GetString()!;
    }

    // ------------------------------------------------------------------ Google / Microsoft
    [Fact]
    public async Task Google_sign_up_then_profile_creates_the_account_and_tells_the_team()
    {
        var ticket = await GoogleTicket();
        Assert.Empty(await Accounts());   // nothing until the profile is filled in

        var r = await Create(Profile(ticket));
        Assert.Equal(200, r.StatusCode);
        var a = Assert.Single(await Accounts());
        Assert.Equal("ada", a.Username);
        Assert.Equal("ada@example.com", a.Email);
        Assert.True(a.EmailVerified);
        Assert.Equal(["google"], a.Providers);
        Assert.Equal("business-owner", a.Role);
        Assert.Equal("instagram", a.Heard);
        Assert.Equal([Id], a.Installs);
        Assert.Equal(["ada"], _mail.TeamNotices);
        Assert.Equal(a.Id, (await Install())!.AccountId);

        var me = J(await _budget.MeAsync("tauri://localhost", Id, CancellationToken.None));
        Assert.True(me.GetProperty("signedUp").GetBoolean());
        Assert.Equal("ada", me.GetProperty("account").GetProperty("username").GetString());
    }

    [Fact]
    public async Task Signing_in_again_on_another_device_finds_the_account_and_microsoft_links_by_email()
    {
        await Create(Profile(await GoogleTicket()));

        var again = J(await SignIn("google", Token(GoogleClaims(Id2)), install: Id2));
        Assert.Equal("signedin", again.GetProperty("status").GetString());
        Assert.Equal("ada", again.GetProperty("account").GetProperty("username").GetString());

        var ms = J(await SignIn("microsoft", Token(MsClaims("ada@example.com"))));
        Assert.Equal("signedin", ms.GetProperty("status").GetString());
        var a = Assert.Single(await Accounts());
        Assert.Equal(["google", "microsoft"], a.Providers);
        Assert.Equal([Id, Id2], a.Installs);
        Assert.Single(_mail.TeamNotices);
    }

    public static TheoryData<string, string> Broken => new()
    {
        { "aud", "someone-elses-app" },
        { "exp", "expired" },
        { "nonce", "another-install.x" },
        { "iss", "https://evil.example" },
        { "email_verified", "false" },
    };

    [Theory, MemberData(nameof(Broken))]
    public async Task Bad_google_tokens_are_refused(string claim, string value)
    {
        var c = GoogleClaims();
        c[claim] = claim switch
        {
            "exp" => _clock.Now.AddHours(-1).ToUnixTimeSeconds(),
            "email_verified" => false,
            _ => value,
        };
        Assert.Equal(401, (await SignIn("google", Token(c))).StatusCode);
    }

    [Fact]
    public async Task Forged_signatures_wrong_algorithms_and_microsoft_issuer_tricks_are_refused()
    {
        Assert.Equal(401, (await SignIn("google", Token(GoogleClaims(), _otherKey))).StatusCode);
        Assert.Equal(401, (await SignIn("google", Token(GoogleClaims(), alg: "HS256"))).StatusCode);
        Assert.Equal(401, (await SignIn("google", "not.a.token")).StatusCode);
        var ms = MsClaims();
        ms["iss"] = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000/v2.0";
        Assert.Equal(401, (await SignIn("microsoft", Token(ms))).StatusCode);
        Assert.Equal(401, (await SignIn("microsoft", Token(GoogleClaims()))).StatusCode);
    }

    [Fact]
    public async Task Nonce_must_belong_to_the_install_and_unknown_providers_and_sites_are_refused()
    {
        var token = Token(GoogleClaims());
        Assert.Equal(400, (await SignIn("google", token, nonce: "zzzz0123456789abcdef.r4nd0m")).StatusCode);
        Assert.Equal(400, (await SignIn("facebook", token)).StatusCode);
        Assert.Equal(403, (await SignIn("google", token, origin: "https://evil.example")).StatusCode);
    }

    [Fact]
    public async Task Unknown_key_ids_refetch_keys_at_most_every_five_minutes()
    {
        Assert.Equal(401, (await SignIn("google", Token(GoogleClaims(), kid: "nope"))).StatusCode);
        Assert.Equal(401, (await SignIn("google", Token(GoogleClaims(), kid: "nope"))).StatusCode);
        Assert.Equal(1, _keyFetches);
        Assert.Equal(200, (await SignIn("google", Token(GoogleClaims()))).StatusCode);
        Assert.Equal(1, _keyFetches);
    }

    // ------------------------------------------------------------------ tickets, usernames, duplicates
    [Fact]
    public async Task Tickets_expire_and_cannot_be_forged_and_the_privacy_notice_must_be_agreed()
    {
        var ticket = await GoogleTicket();
        var forged = ticket[..^3] + (ticket[^3] == 'a' ? "bbb" : "aaa");
        Assert.Equal(401, (await Create(Profile(forged))).StatusCode);
        var noAgree = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(Profile(ticket), Web))!;
        noAgree["agree"] = false;
        Assert.Equal(400, (await Create(noAgree)).StatusCode);
        _clock.Now = _clock.Now.AddMinutes(31);
        Assert.Equal(401, (await Create(Profile(ticket))).StatusCode);
        Assert.Empty(await Accounts());
    }

    [Theory]
    [InlineData("ab", false)]
    [InlineData("admin", false)]
    [InlineData("ada..lovelace", false)]
    [InlineData("_ada", false)]
    [InlineData("ada lovelace", false)]
    [InlineData("ada.lovelace_1", true)]
    [InlineData("ADA", true)]
    public async Task Username_rules(string username, bool ok)
    {
        var r = J(await _budget.UsernameAsync(Site, username, CancellationToken.None));
        Assert.Equal(ok, r.GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task Usernames_emails_and_phones_stay_unique()
    {
        await Create(Profile(await GoogleTicket()));
        Assert.False(J(await _budget.UsernameAsync(Site, "Ada", CancellationToken.None)).GetProperty("available").GetBoolean());

        var msTicket = J(await SignIn("microsoft", Token(MsClaims()))).GetProperty("ticket").GetString()!;
        Assert.Equal(409, (await Create(Profile(msTicket, "ada"))).StatusCode);                         // username taken
        var r = await Create(new { id = Id, ticket = msTicket, username = "grace", name = "Grace Hopper", phone = "+234 803 123 4567", agree = true });
        Assert.Equal(409, r.StatusCode);                                                                // same phone as Ada (0803… = 234803…)
        Assert.Equal(200, (await Create(new { id = Id, ticket = msTicket, username = "grace", name = "Grace Hopper", agree = true })).StatusCode);
        Assert.Equal(2, (await Accounts()).Count);
    }

    // ------------------------------------------------------------------ email codes
    [Fact]
    public async Task Email_code_sign_up_and_later_sign_in()
    {
        Assert.Equal(200, (await _budget.EmailStartAsync(Site, null, Body(new { id = Id, email = "Kemi@Example.com" }), CancellationToken.None)).StatusCode);
        var (to, code) = Assert.Single(_mail.Codes);
        Assert.Equal("kemi@example.com", to);

        var wrong = code == "000000" ? "111111" : "000000";
        Assert.Equal(400, (await _budget.EmailVerifyAsync(Site, null, Body(new { id = Id, email = "kemi@example.com", code = wrong }), CancellationToken.None)).StatusCode);
        var ok = J(await _budget.EmailVerifyAsync(Site, null, Body(new { id = Id, email = "kemi@example.com", code = code[..3] + " " + code[3..] }), CancellationToken.None));
        Assert.Equal("new", ok.GetProperty("status").GetString());
        // a used code can't be used again
        Assert.Equal(400, (await _budget.EmailVerifyAsync(Site, null, Body(new { id = Id, email = "kemi@example.com", code }), CancellationToken.None)).StatusCode);

        Assert.Equal(200, (await Create(new { id = Id, ticket = ok.GetProperty("ticket").GetString(), username = "kemi", name = "Kemi Adeyemi", agree = true })).StatusCode);
        var a = Assert.Single(await Accounts());
        Assert.Equal(["email"], a.Providers);
        Assert.True(a.EmailVerified);

        await _budget.EmailStartAsync(Site, null, Body(new { id = Id2, email = "kemi@example.com" }), CancellationToken.None);
        var again = J(await _budget.EmailVerifyAsync(Site, null, Body(new { id = Id2, email = "kemi@example.com", code = _mail.Codes[^1].Code }), CancellationToken.None));
        Assert.Equal("signedin", again.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Email_codes_are_limited()
    {
        for (var i = 0; i < 3; i++)
            Assert.Equal(200, (await _budget.EmailStartAsync(Site, null, Body(new { id = Id, email = "kemi@example.com" }), CancellationToken.None)).StatusCode);
        Assert.Equal(429, (await _budget.EmailStartAsync(Site, null, Body(new { id = Id, email = "kemi@example.com" }), CancellationToken.None)).StatusCode);

        for (var i = 0; i < 5; i++)
            await _budget.EmailVerifyAsync(Site, null, Body(new { id = Id, email = "kemi@example.com", code = "999999" == _mail.Codes[^1].Code ? "888888" : "999999" }), CancellationToken.None);
        var r = await _budget.EmailVerifyAsync(Site, null, Body(new { id = Id, email = "kemi@example.com", code = _mail.Codes[^1].Code }), CancellationToken.None);
        Assert.Equal(400, r.StatusCode);   // locked after 5 wrong tries, even with the right code

        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.Equal(200, (await _budget.EmailStartAsync(Site, null, Body(new { id = Id, email = "kemi@example.com" }), CancellationToken.None)).StatusCode);
    }

    // ------------------------------------------------------------------ phone
    [Fact]
    public async Task Phone_sign_up_needs_a_number_and_is_marked_unconfirmed()
    {
        Assert.Equal(400, (await Create(new { id = Id, username = "tunde", name = "Tunde Bello", agree = true })).StatusCode);
        Assert.Equal(200, (await Create(new { id = Id, username = "tunde", name = "Tunde Bello", phone = "0803 555 0101", email = "tunde@example.com", agree = true })).StatusCode);
        var a = Assert.Single(await Accounts());
        Assert.Equal(["phone"], a.Providers);
        Assert.False(a.EmailVerified);
        Assert.Equal(409, (await Create(new { id = Id2, username = "tunde2", name = "Tunde Bello", phone = "+2348035550101", agree = true })).StatusCode);
    }

    // ------------------------------------------------------------------ Ops
    [Fact]
    public async Task Ops_numbers_cover_installs_and_accounts()
    {
        await _budget.HelloAsync(Site, null, Body(new { id = Id2, @event = "open", app = "windows", kind = "personal" }), CancellationToken.None);
        await Create(Profile(await GoogleTicket()));

        var installs = (await _store.ListAsync(BudgetService.Kind, null, CancellationToken.None)).Select(j => JsonSerializer.Deserialize<OpsBudgetUser>(j, Web)!);
        var stats = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(BudgetService.Stats(installs, await Accounts(), _clock.Now), Web));
        Assert.Equal(2, stats.GetProperty("total").GetInt32());
        var acc = stats.GetProperty("accounts");
        Assert.Equal(1, acc.GetProperty("total").GetInt32());
        Assert.Equal("instagram", acc.GetProperty("byHeard")[0].GetProperty("key").GetString());
        var person = stats.GetProperty("people")[0];
        Assert.Equal("ada", person.GetProperty("username").GetString());
        Assert.Equal("google", person.GetProperty("provider").GetString());
        Assert.Equal(1, stats.GetProperty("daily")[29].GetProperty("signUps").GetInt32());
    }
}
