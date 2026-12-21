using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging;

namespace ContactApi.Services;

/// <summary>
/// Paystack (card, bank transfer, USSD in Nigeria). Uses the secret key from the app setting PaystackSecretKey,
/// which never leaves the server. Webhooks are checked with HMAC-SHA512 of the raw body (header x-paystack-signature).
/// </summary>
public sealed class PaystackGateway(string secretKey, ILogger<PaystackGateway> logger) : IPaymentGateway
{
    private static readonly HttpClient Http = new() { BaseAddress = new Uri("https://api.paystack.co/"), Timeout = TimeSpan.FromSeconds(20) };
    private readonly byte[] _key = Encoding.UTF8.GetBytes(secretKey);

    private HttpRequestMessage Request(HttpMethod method, string path, object? body = null)
    {
        var r = new HttpRequestMessage(method, path);
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    public async Task<PaymentStart> StartAsync(PaymentRequest q, CancellationToken ct)
    {
        using var res = await Http.SendAsync(Request(HttpMethod.Post, "transaction/initialize", new
        {
            email = q.Email,
            amount = q.AmountMinor,
            currency = q.Currency,
            reference = q.Reference,
            callback_url = q.CallbackUrl,
            channels = new[] { "card", "bank_transfer", "ussd", "bank" },
            metadata = q.Meta,
        }), ct);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (res.IsSuccessStatusCode && root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.True
            && root.GetProperty("data").GetProperty("authorization_url").GetString() is { } url)
            return new PaymentStart(true, url, null);
        logger.LogWarning("Paystack initialize refused: {Status} {Message}", (int)res.StatusCode, root.TryGetProperty("message", out var m) ? m.GetString() : "");
        return new PaymentStart(false, null, null);
    }

    public async Task<PaymentCheck?> VerifyAsync(string reference, CancellationToken ct)
    {
        using var res = await Http.SendAsync(Request(HttpMethod.Get, "transaction/verify/" + Uri.EscapeDataString(reference)), ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!res.IsSuccessStatusCode || !doc.RootElement.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object) return null;
        return new PaymentCheck(
            d.GetProperty("reference").GetString() ?? reference,
            d.GetProperty("status").GetString() ?? "",
            d.TryGetProperty("amount", out var a) && a.TryGetInt64(out var v) ? v : 0,
            d.TryGetProperty("currency", out var c) ? c.GetString() ?? "" : "");
    }

    public bool CheckSignature(ReadOnlySpan<byte> body, string? signature)
    {
        if (string.IsNullOrEmpty(signature) || signature.Length != 128) return false;
        byte[] given;
        try { given = Convert.FromHexString(signature); } catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(HMACSHA512.HashData(_key, body), given);
    }
}
