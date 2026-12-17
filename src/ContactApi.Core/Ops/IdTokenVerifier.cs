using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ContactApi.Core.Ops;

/// <summary>Who a "Continue with Google / Microsoft" sign-in says the person is, once the token checks out.</summary>
public sealed record SignedInPerson(string Provider, string Subject, string Name, string Email);

/// <summary>
/// Checks OpenID Connect ID tokens from Google and Microsoft (personal and work accounts) without any SDK:
/// RS256 signature against the provider's published keys, issuer, audience (our client id), expiry and nonce.
/// Keys are cached for 6 hours and re-fetched (at most every 5 minutes) when a token names an unknown key.
/// </summary>
public sealed partial class IdTokenVerifier
{
    public const string Google = "google";
    public const string Microsoft = "microsoft";

    public sealed record Jwk(string Kid, string N, string E);

    private static readonly Dictionary<string, string> KeyUrls = new()
    {
        [Google] = "https://www.googleapis.com/oauth2/v3/certs",
        [Microsoft] = "https://login.microsoftonline.com/common/discovery/v2.0/keys",
    };

    private readonly Func<string, CancellationToken, Task<IReadOnlyList<Jwk>>> _fetchKeys;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<Jwk> Keys)> _cache = new();

    public string? GoogleClientId { get; init; }
    public string? MicrosoftClientId { get; init; }

    public IdTokenVerifier(HttpClient? http = null, TimeProvider? clock = null,
        Func<string, CancellationToken, Task<IReadOnlyList<Jwk>>>? fetchKeys = null)
    {
        _clock = clock ?? TimeProvider.System;
        var client = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _fetchKeys = fetchKeys ?? (async (provider, ct) =>
        {
            using var doc = JsonDocument.Parse(await client.GetStringAsync(KeyUrls[provider], ct));
            return doc.RootElement.GetProperty("keys").EnumerateArray()
                .Where(k => k.TryGetProperty("kty", out var t) && t.GetString() == "RSA")
                .Select(k => new Jwk(k.GetProperty("kid").GetString() ?? "", k.GetProperty("n").GetString() ?? "", k.GetProperty("e").GetString() ?? ""))
                .ToList();
        });
    }

    /// <summary>The providers this API is set up for (a client id is configured).</summary>
    public IEnumerable<string> Providers()
    {
        if (!string.IsNullOrWhiteSpace(GoogleClientId)) yield return Google;
        if (!string.IsNullOrWhiteSpace(MicrosoftClientId)) yield return Microsoft;
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")] private static partial Regex Guid();
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")] private static partial Regex EmailPattern();

    /// <summary>Returns the person, or null with a reason (for tests and logs; never shown in detail to the caller).</summary>
    public async Task<(SignedInPerson? Person, string Reason)> VerifyAsync(string provider, string? token, string expectedNonce, CancellationToken ct)
    {
        var clientId = provider switch { Google => GoogleClientId, Microsoft => MicrosoftClientId, _ => null };
        if (string.IsNullOrWhiteSpace(clientId)) return (null, "provider not set up");
        if (string.IsNullOrEmpty(token) || token.Length > 8192) return (null, "no token");
        var parts = token.Split('.');
        if (parts.Length != 3) return (null, "not a JWT");

        JsonElement header, claims;
        byte[] sig;
        try
        {
            header = JsonDocument.Parse(B64(parts[0])).RootElement.Clone();
            claims = JsonDocument.Parse(B64(parts[1])).RootElement.Clone();
            sig = B64(parts[2]);
        }
        catch (Exception e) when (e is FormatException or JsonException) { return (null, "unreadable token"); }

        if (Str(header, "alg") != "RS256") return (null, "wrong algorithm");
        var kid = Str(header, "kid");
        var key = await FindKeyAsync(provider, kid, ct);
        if (key is null) return (null, "unknown key");
        using (var rsa = RSA.Create())
        {
            rsa.ImportParameters(new RSAParameters { Modulus = B64(key.N), Exponent = B64(key.E) });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                return (null, "bad signature");
        }

        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        const long skew = 300;
        if (!Audience(claims).Contains(clientId)) return (null, "wrong audience");
        if (Num(claims, "exp") is not { } exp || exp + skew < now) return (null, "expired");
        if (Num(claims, "iat") is { } iat && iat - skew > now) return (null, "issued in the future");
        if (Str(claims, "nonce") != expectedNonce) return (null, "wrong nonce");

        var iss = Str(claims, "iss");
        var sub = Str(claims, "sub");
        var name = Str(claims, "name");
        string email;
        if (provider == Google)
        {
            if (iss is not ("https://accounts.google.com" or "accounts.google.com")) return (null, "wrong issuer");
            var verified = claims.TryGetProperty("email_verified", out var ev) && (ev.ValueKind == JsonValueKind.True || ev.ValueKind == JsonValueKind.String && ev.GetString() == "true");
            if (!verified) return (null, "email not verified");
            email = Str(claims, "email");
        }
        else
        {
            var tid = Str(claims, "tid");
            if (!Guid().IsMatch(tid) || iss != $"https://login.microsoftonline.com/{tid}/v2.0") return (null, "wrong issuer");
            email = Str(claims, "email");
            if (email.Length == 0 && EmailPattern().IsMatch(Str(claims, "preferred_username"))) email = Str(claims, "preferred_username");
        }

        if (sub.Length == 0 || !EmailPattern().IsMatch(email)) return (null, "no email");
        if (name.Length == 0) name = email.Split('@')[0];
        return (new SignedInPerson(provider, sub, name, email.ToLowerInvariant()), "ok");
    }

    private async Task<Jwk?> FindKeyAsync(string provider, string kid, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (_cache.TryGetValue(provider, out var c))
        {
            var hit = c.Keys.FirstOrDefault(k => k.Kid == kid);
            if (hit is not null && now - c.At < TimeSpan.FromHours(6)) return hit;
            if (hit is null && now - c.At < TimeSpan.FromMinutes(5)) return null;
        }
        try
        {
            var keys = await _fetchKeys(provider, ct);
            _cache[provider] = (now, keys);
            return keys.FirstOrDefault(k => k.Kid == kid);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return c.Keys?.FirstOrDefault(k => k.Kid == kid);
        }
    }

    private static IEnumerable<string> Audience(JsonElement claims) =>
        !claims.TryGetProperty("aud", out var a) ? []
        : a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString() ?? "")
        : [a.GetString() ?? ""];

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    public static byte[] B64(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='));
    }
}
