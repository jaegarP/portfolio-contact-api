using System.Text.Json;

namespace ContactApi.Core.Ops;

/// <summary>
/// "My plan" in the planner (GET /api/budget/myplan, POST /api/budget/myplan).
///
/// Nothing is ever charged automatically, so cancelling means: keep everything until the paid-up date, then move to
/// Free, and stop being reminded to renew. It can be undone, and paying again undoes it too.
/// </summary>
public sealed partial class BudgetService
{
    private static int Rank(string plan) => Array.IndexOf(Plans, plan);

    /// <summary>How many days on one plan are worth the same as <paramref name="days"/> on another. Uses the less generous of the monthly and yearly prices, and rounds up in the customer's favour.</summary>
    private static int Worth(int days, string from, string to)
    {
        if (days <= 0 || !NairaPrices.TryGetValue(from, out var f) || !NairaPrices.TryGetValue(to, out var t)) return 0;
        return (int)Math.Min((days * f.Month + t.Month - 1) / t.Month, (days * f.Year + t.Year - 1) / t.Year);
    }

    /// <summary>Moving up a plan mid-way: the unused days are turned into extra days on the new plan, so nobody pays twice.</summary>
    public static int CarryDays(OpsBudgetAccount a, string to, DateTimeOffset now)
    {
        var from = EffectivePlan(a, now);
        if (from == "free" || a.PlanUntil is not { } u || Rank(to) <= Rank(from)) return 0;
        return Worth((u.UtcDateTime.Date - now.UtcDateTime.Date).Days, from, to);
    }

    /// <summary>GET /api/budget/myplan?id=: the plan, what moving up would carry over, and this account's payments.</summary>
    public async Task<OpsResult> MyPlanAsync(string? origin, string? id, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (id is null || !IdPattern().IsMatch(id)) return OpsResult.Error(400, "Bad request.");
        var a = await AccountForInstallAsync(id, ct);
        if (a is null) return OpsResult.Error(401, "Sign in to your Xolve account first.");
        var now = _clock.GetUtcNow();
        // Reads every payment and keeps this account's: fine for thousands; index by account if it ever grows past that.
        var paid = (await store.ListAsync(PaymentKind, null, ct))
            .Select(j => JsonSerializer.Deserialize<OpsBudgetPayment>(j, Json))
            .Where(p => p is not null && p.AccountId == a.Id && p.Status == "paid")
            .OrderByDescending(p => p!.PaidAt).Take(24)
            .Select(p => new { reference = p!.Reference, plan = p.Plan, cycle = p.Cycle, amount = p.AmountMinor / 100m, currency = p.Currency, paidAt = p.PaidAt, until = p.Until });
        return new OpsResult(200, new
        {
            ok = true, account = Public(a, now), payOnline = Payments is not null,
            carry = Plans.Where(p => CarryDays(a, p, now) > 0).ToDictionary(p => p, p => CarryDays(a, p, now)),
            payments = paid,
        });
    }

    public sealed class PlanChange
    {
        public string? Id { get; set; }
        /// <summary>"cancel" or "keep".</summary>
        public string? Action { get; set; }
    }

    /// <summary>POST /api/budget/myplan: cancel (it runs to its paid-up date, then ends) or keep (undo that).</summary>
    public async Task<OpsResult> PlanChangeAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        var (b, err) = await ReadAsync<PlanChange>(length, body, ct);
        if (err is not null) return err;
        if (b?.Id is null || !IdPattern().IsMatch(b.Id) || b.Action is not ("cancel" or "keep")) return OpsResult.Error(400, "Bad request.");
        var a = await AccountForInstallAsync(b.Id, ct);
        if (a is null) return OpsResult.Error(401, "Sign in to your Xolve account first.");
        var now = _clock.GetUtcNow();
        if (EffectivePlan(a, now) == "free") return OpsResult.Error(409, "You're on the free plan, so there's nothing to cancel.");
        a.PlanCancelledAt = b.Action == "cancel" ? a.PlanCancelledAt ?? now : null;
        await store.PutAsync(AccountKind, a.Id, JsonSerializer.Serialize(a, Json), ct);
        return new OpsResult(200, new { ok = true, account = Public(a, now) });
    }
}
