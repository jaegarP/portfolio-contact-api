using System.Security.Cryptography;
using System.Text;

namespace ContactApi.Core.Ops;

/// <summary>AI help for the planner, the Invoice Maker and the website (GET and POST /api/budget/ai).</summary>
public sealed partial class BudgetService
{
    public AiService? Ai { get; init; }

    /// <summary>Is AI help on, and how many helps does this person have left this month?</summary>
    public async Task<OpsResult> AiStatusAsync(string? origin, string? id, CancellationToken ct, int version = 0, string? country = null)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (Ai is not { On: true }) return new OpsResult(200, new { ok = true, on = false });
        var a = id is not null && IdPattern().IsMatch(id) ? await AccountForInstallAsync(id, ct) : null;
        if (!Ai.OfferedTo(version, country, a?.Country)) return new OpsResult(200, new { ok = true, on = false });
        return new OpsResult(200, new { ok = true, on = true, by = Ai.Name, shared = Ai.Shared, signedIn = a is not null, left = a is null ? (int?)null : await Ai.LeftAsync(a, ct) });
    }

    public async Task<OpsResult> AiAskAsync(string? origin, string clientIp, long? length, Stream body, CancellationToken ct)
    {
        // This one costs money, so unlike the others it insists on coming from one of our own pages.
        if (string.IsNullOrEmpty(origin) || !IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (Ai is not { On: true }) return OpsResult.Error(503, "AI help isn't switched on yet.");
        var (b, err) = await ReadAsync<AiInput>(length, body, 24 * 1024, ct);
        if (err is not null) return err;
        var a = b?.Id is { } id && IdPattern().IsMatch(id) ? await AccountForInstallAsync(id, ct) : null;
        var visitor = Convert.ToHexString(HMACSHA256.HashData(TicketSecret, Encoding.UTF8.GetBytes("ai|" + clientIp)))[..24];
        return await Ai.PublicAsync(b, a, visitor, ct);
    }
}
