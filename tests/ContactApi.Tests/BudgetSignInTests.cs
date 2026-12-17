using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ContactApi.Core.Ops;

namespace ContactApi.Tests;

/// <summary>"Continue with Google / Microsoft": tokens are signed here with a test key, so nothing goes online.</summary>
public class BudgetSignInTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string GoogleId = "test-google-client.apps.googleusercontent.com";
    private const string MsId = "cf0d7040-0000-0000-0000-000000000000";
    private const string Id = "abcdef0123456789abcd";
    private const string Nonce = Id + ".r4nd0m";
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
        _budget = new BudgetService(_store, _clock) { Verifier = verifier };
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private string Token(Dictionary<string, object> claims, RSA? key = null, string kid = "k1", string alg = "RS256")
    {
        var head = B64(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg, kid, typ = "JWT" })));
        var body = B64(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(claims)));
        var sig = (key ?? _key).SignData(Encoding.ASCII.GetBytes(head + "." + body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return head + "." + body + "." + B64(sig);
    }

    private Dictionary<string, object> GoogleClaims() => new()
    {
        ["iss"] = "https://accounts.google.com", ["aud"] = GoogleId, ["sub"] = "1234567890",
        ["email"] = "Ada@Example.com", ["email_verified"] = true, ["name"] = "Ada Lovelace", ["nonce"] = Nonce,
        ["iat"] = _clock.Now.ToUnixTimeSeconds(), ["exp"] = _clock.Now.AddHours(1).ToUnixTimeSeconds(),
    };

    private Dictionary<string, object> MsClaims() => new()
    {
        ["iss"] = $"https://login.microsoftonline.com/{PersonalTid}/v2.0", ["aud"] = MsId, ["sub"] = "ms-sub", ["tid"] = PersonalTid,
        ["preferred_username"] = "grace@outlook.com", ["name"] = "Grace Hopper", ["nonce"] = Nonce,
        ["iat"] = _clock.Now.ToUnixTimeSeconds(), ["exp"] = _clock.Now.AddHours(1).ToUnixTimeSeconds(),
    };

    private async Task<OpsResult> SignIn(string provider, string token, string nonce = Nonce, string id = Id, string origin = "https://xolve-it.pages.dev")
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id, provider, idToken = token, nonce, app = "web", tips = true }, Web));
        return await _budget.SignInAsync(origin, bytes.Length, new MemoryStream(bytes), CancellationToken.None);
    }

    private async Task<OpsBudgetUser?> User(string id = Id) =>
        await _store.GetAsync(BudgetService.Kind, id, CancellationToken.None) is { } json ? JsonSerializer.Deserialize<OpsBudgetUser>(json, Web) : null;

    [Fact]
    public async Task Google_sign_in_signs_the_person_up()
    {
        var r = await SignIn("google", Token(GoogleClaims()));
        Assert.Equal(200, r.StatusCode);
        var u = await User();
        Assert.Equal("Ada Lovelace", u!.Name);
        Assert.Equal("ada@example.com", u.Email);
        Assert.Equal("google", u.Provider);
        Assert.True(u.Tips);
        Assert.NotNull(u.SignedUpAt);
    }

    [Fact]
    public async Task Microsoft_personal_account_uses_preferred_username_as_email()
    {
        Assert.Equal(200, (await SignIn("microsoft", Token(MsClaims()))).StatusCode);
        Assert.Equal("grace@outlook.com", (await User())!.Email);
        Assert.Equal("microsoft", (await User())!.Provider);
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
        Assert.Null(await User());
    }

    [Fact]
    public async Task Forged_signatures_wrong_algorithms_and_microsoft_issuer_tricks_are_refused()
    {
        Assert.Equal(401, (await SignIn("google", Token(GoogleClaims(), _otherKey))).StatusCode);
        Assert.Equal(401, (await SignIn("google", Token(GoogleClaims(), alg: "HS256"))).StatusCode);
        Assert.Equal(401, (await SignIn("google", "not.a.token")).StatusCode);
        var ms = MsClaims();
        ms["iss"] = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000/v2.0";   // doesn't match tid
        Assert.Equal(401, (await SignIn("microsoft", Token(ms))).StatusCode);
        // a Google token can't be passed off as a Microsoft one
        Assert.Equal(401, (await SignIn("microsoft", Token(GoogleClaims()))).StatusCode);
        Assert.Null(await User());
    }

    [Fact]
    public async Task Nonce_must_belong_to_the_install_and_unknown_providers_and_sites_are_refused()
    {
        var token = Token(GoogleClaims());
        Assert.Equal(400, (await SignIn("google", token, nonce: "zzzz0123456789abcdef.r4nd0m")).StatusCode);
        Assert.Equal(400, (await SignIn("facebook", token)).StatusCode);
        Assert.Equal(403, (await SignIn("google", token, origin: "https://evil.example")).StatusCode);
        Assert.Null(await User());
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

    [Fact]
    public async Task Desktop_app_learns_the_sign_in_and_typed_details_do_not_overwrite_it()
    {
        var before = await _budget.MeAsync("tauri://localhost", Id, CancellationToken.None);
        Assert.False(JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(before.Body, Web)).GetProperty("signedUp").GetBoolean());

        await SignIn("google", Token(GoogleClaims()));
        var me = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize((await _budget.MeAsync("http://tauri.localhost", Id, CancellationToken.None)).Body, Web));
        Assert.True(me.GetProperty("signedUp").GetBoolean());
        Assert.Equal("Ada Lovelace", me.GetProperty("name").GetString());
        Assert.Equal("google", me.GetProperty("provider").GetString());

        var typed = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = Id, @event = "signup", name = "Someone Else", email = "x@y.com" }, Web));
        await _budget.HelloAsync("https://xolve-it.pages.dev", typed.Length, new MemoryStream(typed), CancellationToken.None);
        Assert.Equal("ada@example.com", (await User())!.Email);

        Assert.Equal(403, (await _budget.MeAsync("https://evil.example", Id, CancellationToken.None)).StatusCode);
        Assert.Equal(400, (await _budget.MeAsync("tauri://localhost", "bad", CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task Ops_lists_a_person_once_across_devices()
    {
        await SignIn("google", Token(GoogleClaims()));
        var second = "fedcba9876543210fedc";
        var c = GoogleClaims(); c["nonce"] = second + ".x";
        await SignIn("google", Token(c), nonce: second + ".x", id: second);

        var users = (await _store.ListAsync(BudgetService.Kind, null, CancellationToken.None)).Select(j => JsonSerializer.Deserialize<OpsBudgetUser>(j, Web)!);
        var stats = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(BudgetService.Stats(users, _clock.Now), Web));
        Assert.Equal(2, stats.GetProperty("total").GetInt32());
        Assert.Equal(1, stats.GetProperty("signedUp").GetInt32());
        var person = stats.GetProperty("people")[0];
        Assert.Equal(2, person.GetProperty("devices").GetInt32());
        Assert.Equal("google", person.GetProperty("provider").GetString());
    }
}
