using System.Text.Json;
using System.Text.RegularExpressions;

namespace ContactApi.Core.Ops;

/// <summary>One account's encrypted budget backup. Xolve can't read Data: it's locked with the person's backup password on their device.</summary>
public sealed class OpsBudgetVault
{
    public string AccountId { get; set; } = "";
    /// <summary>Goes up by one with every save, so two devices can tell who is newer.</summary>
    public int Rev { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? App { get; set; }
    /// <summary>Random salt for turning the password into a key (not secret).</summary>
    public string Salt { get; set; } = "";
    /// <summary>AES-GCM nonce for this copy (not secret).</summary>
    public string Iv { get; set; } = "";
    /// <summary>The encrypted, compressed budget (base64).</summary>
    public string Data { get; set; } = "";
}

/// <summary>
/// Backup and sync for Budget Plus (GET/POST /api/budget/vault, POST vault/delete).
///
/// The planner compresses the budget, encrypts it with a key made from a backup password that never leaves
/// the device (PBKDF2 + AES-GCM), and stores only the locked result here, one copy per account.
/// Any device signed in to the account can fetch it and unlock it with the same password.
/// Saving needs a paid plan; reading and deleting always work, so nobody loses their budget if a plan ends.
/// </summary>
public sealed partial class BudgetService
{
    public const string VaultKind = "budgetvault";
    /// <summary>Largest encrypted copy, in base64 characters (about 300 KB, a few years of entries once compressed).</summary>
    public const int MaxVaultChars = 400_000;

    [GeneratedRegex("^[A-Za-z0-9+/]+={0,2}$")] private static partial Regex Base64Pattern();

    public sealed class VaultSave
    {
        public string? Id { get; set; }
        public int? Rev { get; set; }
        public bool? Force { get; set; }
        public string? Salt { get; set; }
        public string? Iv { get; set; }
        public string? Data { get; set; }
        public string? App { get; set; }
    }

    private async Task<OpsBudgetVault?> VaultAsync(string accountId, CancellationToken ct) =>
        await store.GetAsync(VaultKind, accountId, ct) is { } j ? JsonSerializer.Deserialize<OpsBudgetVault>(j, Json) : null;

    private static object VaultInfo(OpsBudgetVault v, bool withData) => withData
        ? new { ok = true, has = true, rev = v.Rev, updatedAt = v.UpdatedAt, app = v.App, salt = v.Salt, iv = v.Iv, data = v.Data }
        : new { ok = true, has = true, rev = v.Rev, updatedAt = v.UpdatedAt, app = v.App, salt = v.Salt };

    /// <summary>GET /api/budget/vault?id=&amp;meta=1: this account's backup (or just its date and number with meta=1).</summary>
    public async Task<OpsResult> VaultGetAsync(string? origin, string? id, bool metaOnly, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (id is null || !IdPattern().IsMatch(id)) return OpsResult.Error(400, "Bad request.");
        var a = await AccountForInstallAsync(id, ct);
        if (a is null) return OpsResult.Error(401, "Sign in to your Xolve account first.");
        var v = await VaultAsync(a.Id, ct);
        return v is null ? new OpsResult(200, new { ok = true, has = false }) : new OpsResult(200, VaultInfo(v, !metaOnly));
    }

    /// <summary>POST /api/budget/vault: saves a new encrypted copy. Refused with 409 if another device saved since this one last looked.</summary>
    public async Task<OpsResult> VaultSaveAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var (b, err) = await ReadAsync<VaultSave>(length, body, MaxVaultChars + 4_096, ct);
        if (err is not null) return err.StatusCode == 413 ? OpsResult.Error(413, "This budget is too big to back up. Email get.xolutions@gmail.com and we'll help.") : err;
        if (b?.Id is null || !IdPattern().IsMatch(b.Id)) return OpsResult.Error(400, "Bad request.");
        if (b.Data is not { Length: > 0 } data || data.Length > MaxVaultChars || !Base64Pattern().IsMatch(data)) return OpsResult.Error(400, "Bad backup.");
        if (b.Salt is not { Length: >= 16 and <= 64 } salt || !Base64Pattern().IsMatch(salt)) return OpsResult.Error(400, "Bad backup.");
        if (b.Iv is not { Length: >= 12 and <= 32 } iv || !Base64Pattern().IsMatch(iv)) return OpsResult.Error(400, "Bad backup.");

        var a = await AccountForInstallAsync(b.Id, ct);
        if (a is null) return OpsResult.Error(401, "Sign in to your Xolve account first.");
        var now = _clock.GetUtcNow();
        if (EffectivePlan(a, now) == "free") return OpsResult.Error(402, "Backup and sync is part of Budget Plus.");

        var v = await VaultAsync(a.Id, ct);
        if (v is not null && b.Force != true && b.Rev != v.Rev)
            return new OpsResult(409, new { ok = false, error = "Your budget was changed on another device.", rev = v.Rev, updatedAt = v.UpdatedAt, app = v.App });

        var next = new OpsBudgetVault
        {
            AccountId = a.Id, Rev = (v?.Rev ?? 0) + 1, UpdatedAt = now, App = Apps.Contains(b.App) ? b.App : null,
            Salt = salt, Iv = iv, Data = data,
        };
        await store.PutAsync(VaultKind, a.Id, JsonSerializer.Serialize(next, Json), ct);
        return new OpsResult(200, new { ok = true, rev = next.Rev, updatedAt = next.UpdatedAt });
    }

    public sealed class VaultDelete { public string? Id { get; set; } }

    /// <summary>POST /api/budget/vault/delete: removes the backup from Xolve (budgets on devices stay).</summary>
    public async Task<OpsResult> VaultDeleteAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var (b, err) = await ReadAsync<VaultDelete>(length, body, ct);
        if (err is not null) return err;
        if (b?.Id is null || !IdPattern().IsMatch(b.Id)) return OpsResult.Error(400, "Bad request.");
        var a = await AccountForInstallAsync(b.Id, ct);
        if (a is null) return OpsResult.Error(401, "Sign in to your Xolve account first.");
        await store.DeleteAsync(VaultKind, a.Id, ct);
        return new OpsResult(200, new { ok = true });
    }
}
