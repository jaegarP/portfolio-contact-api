using System.Security.Cryptography;
using System.Text;

namespace ContactApi.Core.Ops;

/// <summary>
/// Passwords are stored as one-way PBKDF2-HMAC-SHA256 hashes (100,000 rounds, 16-byte salt),
/// the same scheme the Ledger Terminal moved to: "PBKDF2-SHA256$100000$&lt;salt hex&gt;$&lt;hash hex&gt;".
/// </summary>
public static class OpsPasswords
{
    private const int Iterations = 100_000;
    public const int MinLength = 10;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"PBKDF2-SHA256${Iterations}${Convert.ToHexString(salt)}${Convert.ToHexString(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = (stored ?? "").Split('$');
        if (parts.Length != 4 || parts[0] != "PBKDF2-SHA256" || !int.TryParse(parts[1], out var rounds)) return false;
        try
        {
            var salt = Convert.FromHexString(parts[2]);
            var expected = Convert.FromHexString(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), salt, rounds, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }

    /// <summary>Spends the same time as a real check, so a wrong username can't be told apart from a wrong password.</summary>
    public static void DummyVerify(string password) => Verify(password, DummyHash.Value);

    private static readonly Lazy<string> DummyHash = new(() => Hash(Guid.NewGuid().ToString()));

    /// <summary>Plain-words reason a new password is not acceptable, or null.</summary>
    public static string? Problem(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength) return $"Use at least {MinLength} characters.";
        if (password.Length > 200) return "That password is too long.";
        if (password.Distinct().Count() < 4) return "Use a less predictable password.";
        return null;
    }
}

/// <summary>
/// Signed login tokens: "&lt;payload&gt;.&lt;signature&gt;", payload = username|sessionVersion|expiry (base64url),
/// signature = HMAC-SHA256 with a server-only secret. Tampered, expired or revoked tokens are refused.
/// </summary>
public sealed class OpsTokens(byte[] secret, TimeProvider clock)
{
    public string Issue(string username, int sessionVersion, TimeSpan lifetime)
    {
        var expires = clock.GetUtcNow().Add(lifetime).ToUnixTimeSeconds();
        var payload = B64($"{username}|{sessionVersion}|{expires}");
        return payload + "." + Sign(payload);
    }

    public (string Username, int SessionVersion)? Read(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1) return null;
        var payload = token[..dot];
        var given = Encoding.ASCII.GetBytes(token[(dot + 1)..]);
        var expected = Encoding.ASCII.GetBytes(Sign(payload));
        if (!CryptographicOperations.FixedTimeEquals(given, expected)) return null;
        string text;
        try { text = Encoding.UTF8.GetString(UnB64(payload)); } catch (FormatException) { return null; }
        var parts = text.Split('|');
        if (parts.Length != 3 || !int.TryParse(parts[1], out var sv) || !long.TryParse(parts[2], out var exp)) return null;
        if (clock.GetUtcNow().ToUnixTimeSeconds() >= exp) return null;
        return (parts[0], sv);
    }

    private string Sign(string payload) => B64(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(payload)));

    private static string B64(string s) => B64(Encoding.UTF8.GetBytes(s));
    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] UnB64(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
