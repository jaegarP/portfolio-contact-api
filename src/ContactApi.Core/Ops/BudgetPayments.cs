using System.Security.Cryptography;
using System.Text.Json;

namespace ContactApi.Core.Ops;

/// <summary>A card / transfer / USSD payment provider (Paystack in production, a fake in tests).</summary>
public interface IPaymentGateway
{
    /// <summary>Starts a payment and returns the provider's checkout page.</summary>
    Task<PaymentStart> StartAsync(PaymentRequest request, CancellationToken ct);

    /// <summary>Asks the provider what happened to a payment. Null = it doesn't know this reference.</summary>
    Task<PaymentCheck?> VerifyAsync(string reference, CancellationToken ct);

    /// <summary>True when a webhook's signature proves it came from the provider.</summary>
    bool CheckSignature(ReadOnlySpan<byte> body, string? signature);
}

public sealed record PaymentRequest(string Email, long AmountMinor, string Currency, string Reference, string CallbackUrl, IReadOnlyDictionary<string, string> Meta);
public sealed record PaymentStart(bool Ok, string? CheckoutUrl, string? Error);
/// <summary>Status is the provider's word for it; "success" means the money arrived.</summary>
public sealed record PaymentCheck(string Reference, string Status, long AmountMinor, string Currency);

/// <summary>A Budget Plus payment, from "Pay now" to the plan being switched on.</summary>
public sealed class OpsBudgetPayment
{
    public string Reference { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Username { get; set; } = "";
    public string Plan { get; set; } = "";
    /// <summary>"month" or "year".</summary>
    public string Cycle { get; set; } = "month";
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "NGN";
    /// <summary>pending, paid or failed.</summary>
    public string Status { get; set; } = "pending";
    public string? App { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    /// <summary>The paid-up date this payment gave the account.</summary>
    public string? Until { get; set; }
}

/// <summary>
/// Budget Plus payments online (POST /api/budget/pay/start, GET pay/verify, POST pay/webhook).
///
/// 1. The planner asks to pay for a plan; the price comes from the table below, never from the browser.
/// 2. The person pays on the provider's page (card, bank transfer or USSD).
/// 3. The provider tells us (signed webhook) and the planner asks too (verify, in case the webhook is slow).
///    Whichever arrives first switches the plan on; a one-off marker makes sure it only happens once.
/// Each payment adds a month or a year: on top of the current paid-up date when renewing the same plan,
/// otherwise from today. Moving up a plan turns the unused days into extra days on the new one (see BudgetPlan.cs).
/// </summary>
public sealed partial class BudgetService
{
    public const string PaymentKind = "budgetpay", PaidMarkerKind = "budgetpaid";

    /// <summary>Naira prices in kobo: (monthly, yearly). Must match js/pricing.js on the site.</summary>
    public static readonly IReadOnlyDictionary<string, (long Month, long Year)> NairaPrices = new Dictionary<string, (long, long)>
    {
        ["personal-plus"] = (1_000_00, 10_000_00),
        ["business-plus"] = (2_500_00, 20_000_00),
        ["business-pro"] = (5_000_00, 60_000_00),
        ["business-pro-growth"] = (10_000_00, 120_000_00),
        ["business-pro-premier"] = (20_000_00, 240_000_00),
        [InvoicePlan] = (1_500_00, 15_000_00),
    };

    /// <summary>
    /// Invoice Plus: an add-on with its own paid-up date, so buying it never replaces a budget plan (or the other way round).
    /// Business Plus and every Business Pro plan already include it.
    /// </summary>
    public const string InvoicePlan = "invoice-plus";
    public static bool HasInvoicePlus(OpsBudgetAccount a, DateTimeOffset now) =>
        EffectivePlan(a, now).StartsWith("business-", StringComparison.Ordinal) || a.InvoicesUntil is { } u && u.UtcDateTime.Date >= now.UtcDateTime.Date;

    /// <summary>Null = online payment is off and the planner falls back to "ask for an invoice".</summary>
    public IPaymentGateway? Payments { get; init; }
    /// <summary>Where the provider sends people after paying. It adds ?trxref=…&amp;reference=….</summary>
    public string PayCallbackUrl { get; init; } = "https://xolve-it.pages.dev/budget/?paid=1";
    public string InvoicePayCallbackUrl { get; init; } = "https://xolve-it.pages.dev/invoices/?paid=1";
    public IBudgetPayNotifier? PayNotifier { get; init; }

    private const int MaxPaymentsPerHour = 300;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> _paysPerHour = new();

    public sealed class PayStart
    {
        public string? Id { get; set; }
        public string? Plan { get; set; }
        public string? Cycle { get; set; }
        public string? Email { get; set; }
        public string? App { get; set; }
    }

    /// <summary>POST /api/budget/pay/start: returns the checkout page for this account and plan.</summary>
    public async Task<OpsResult> PayStartAsync(string? origin, long? length, Stream body, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (Payments is null) return OpsResult.Error(503, "Paying online isn't switched on yet. Ask us for an invoice instead.");
        var (b, err) = await ReadAsync<PayStart>(length, body, ct);
        if (err is not null) return err;
        if (b?.Id is null || !IdPattern().IsMatch(b.Id)) return OpsResult.Error(400, "Bad request.");
        if (b.Plan is null || !NairaPrices.TryGetValue(b.Plan, out var price)) return OpsResult.Error(400, "Choose a plan.");
        var cycle = b.Cycle == "year" ? "year" : "month";
        var a = await AccountForInstallAsync(b.Id, ct);
        if (a is null) return OpsResult.Error(401, "Sign in to your Xolve account first, then pay.");

        var email = a.Email.Length > 0 ? a.Email : Clip(b.Email, 254).ToLowerInvariant();
        if (email.Length == 0 || !EmailPattern().IsMatch(email)) return OpsResult.Error(400, "Add an email address for your receipt.");

        var now = _clock.GetUtcNow();
        // Paying for a smaller plan would only cut a bigger one short, so don't take the money.
        var current = EffectivePlan(a, now);
        if (b.Plan != InvoicePlan && Rank(b.Plan) < Rank(current))
            return OpsResult.Error(409, "Your plan already includes that one. You can switch to it when your current plan ends.");
        var hour = now.ToUnixTimeSeconds() / 3600;
        foreach (var k in _paysPerHour.Keys.Where(k => k < hour)) _paysPerHour.TryRemove(k, out _);
        if (_paysPerHour.AddOrUpdate(hour, 1, (_, n) => n + 1) > MaxPaymentsPerHour) return OpsResult.Error(429, "Busy. Please try again in a few minutes.");

        var p = new OpsBudgetPayment
        {
            Reference = "xb" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant(),
            AccountId = a.Id, Username = a.Username, Plan = b.Plan, Cycle = cycle,
            AmountMinor = cycle == "year" ? price.Year : price.Month, Currency = "NGN", CreatedAt = now,
            App = Apps.Contains(b.App) ? b.App : null,
        };
        var meta = new Dictionary<string, string> { ["account"] = a.Id, ["username"] = a.Username, ["plan"] = p.Plan, ["cycle"] = cycle };
        PaymentStart started;
        try { started = await Payments.StartAsync(new PaymentRequest(email, p.AmountMinor, p.Currency, p.Reference, p.Plan == InvoicePlan ? InvoicePayCallbackUrl : PayCallbackUrl, meta), ct); }
        catch (Exception) { return OpsResult.Error(502, "The payment page didn't open. Please try again."); }
        if (!started.Ok || string.IsNullOrEmpty(started.CheckoutUrl)) return OpsResult.Error(502, started.Error ?? "The payment page didn't open. Please try again.");

        await store.PutAsync(PaymentKind, p.Reference, JsonSerializer.Serialize(p, Json), ct);
        return new OpsResult(200, new { ok = true, url = started.CheckoutUrl, reference = p.Reference, amount = p.AmountMinor / 100m, currency = p.Currency });
    }

    /// <summary>GET /api/budget/pay/verify?ref=: after the checkout page sends the person back. Says only whether it worked.</summary>
    public async Task<OpsResult> PayVerifyAsync(string? origin, string? reference, CancellationToken ct)
    {
        if (!IsAllowedOrigin(origin)) return OpsResult.Error(403, "Not allowed.");
        if (Payments is null) return OpsResult.Error(503, "Paying online isn't switched on.");
        if (reference is null || !RefPattern().IsMatch(reference)) return OpsResult.Error(400, "Bad request.");
        var p = await PaymentAsync(reference, ct);
        if (p is null) return OpsResult.Error(404, "We can't find that payment.");
        if (p.Status != "paid")
        {
            PaymentCheck? check;
            try { check = await Payments.VerifyAsync(reference, ct); }
            catch (Exception) { return new OpsResult(200, new { ok = true, status = "checking" }); }
            if (check is not null) p = await ApplyAsync(p, check, ct);
        }
        return new OpsResult(200, new { ok = true, status = p.Status, plan = p.Status == "paid" ? p.Plan : null, planUntil = p.Status == "paid" ? p.Until : null });
    }

    /// <summary>POST /api/budget/pay/webhook: the provider telling us a payment went through. Signed with our secret key.</summary>
    public async Task<OpsResult> PayWebhookAsync(byte[] body, string? signature, CancellationToken ct)
    {
        if (Payments is null) return OpsResult.Error(503, "Off.");
        if (!Payments.CheckSignature(body, signature)) return OpsResult.Error(401, "Bad signature.");
        string? evt, reference, status, currency; long amount;
        try
        {
            using var doc = JsonDocument.Parse(body);
            evt = doc.RootElement.GetProperty("event").GetString();
            var d = doc.RootElement.GetProperty("data");
            reference = d.GetProperty("reference").GetString();
            status = d.TryGetProperty("status", out var s) ? s.GetString() : null;
            currency = d.TryGetProperty("currency", out var c) ? c.GetString() : null;
            amount = d.TryGetProperty("amount", out var am) && am.TryGetInt64(out var v) ? v : 0;
        }
        catch (Exception) { return new OpsResult(200, new { ok = true, ignored = true }); }   // not ours to worry about
        if (evt != "charge.success" || reference is null || !RefPattern().IsMatch(reference)) return new OpsResult(200, new { ok = true, ignored = true });
        var p = await PaymentAsync(reference, ct);
        if (p is null) return new OpsResult(200, new { ok = true, ignored = true });
        p = await ApplyAsync(p, new PaymentCheck(reference, status ?? "success", amount, currency ?? ""), ct);
        return new OpsResult(200, new { ok = true, status = p.Status });
    }

    private async Task<OpsBudgetPayment?> PaymentAsync(string reference, CancellationToken ct) =>
        await store.GetAsync(PaymentKind, reference, ct) is { } j ? JsonSerializer.Deserialize<OpsBudgetPayment>(j, Json) : null;

    /// <summary>Switches the plan on if the provider confirms the full amount arrived. Safe to call twice.</summary>
    private async Task<OpsBudgetPayment> ApplyAsync(OpsBudgetPayment p, PaymentCheck check, CancellationToken ct)
    {
        if (p.Status == "paid") return p;
        if (check.Status is "failed" or "abandoned" or "reversed")
        {
            if (p.Status == "pending" && check.Status == "failed") { p.Status = "failed"; await store.PutAsync(PaymentKind, p.Reference, JsonSerializer.Serialize(p, Json), ct); }
            return p;
        }
        if (check.Status != "success") return p;
        if (check.AmountMinor < p.AmountMinor || !string.Equals(check.Currency, p.Currency, StringComparison.OrdinalIgnoreCase)) return p;   // short or wrong money: leave it for the team
        // Webhook and verify can arrive together: only the first one through this door applies the payment.
        if (!await store.AddAsync(PaidMarkerKind, p.Reference, "{}", ct))
            return await PaymentAsync(p.Reference, ct) ?? p;

        var now = _clock.GetUtcNow();
        var today = now.UtcDateTime.Date;
        var a = await AccountAsync(p.AccountId, ct);
        if (a is not null)
        {
            var addOn = p.Plan == InvoicePlan;
            var paidTo = addOn ? a.InvoicesUntil : EffectivePlan(a, now) == p.Plan ? a.PlanUntil : null;
            var from = paidTo is { } u && u.UtcDateTime.Date >= today ? u.UtcDateTime.Date : today;
            var until = p.Cycle == "year" ? from.AddYears(1) : from.AddMonths(1);
            if (addOn) a.InvoicesUntil = new DateTimeOffset(until, TimeSpan.Zero);
            else
            {
                var current = EffectivePlan(a, now);
                if (Rank(p.Plan) < Rank(current) && a.PlanUntil is { } bigger)
                {
                    // An old checkout page for a smaller plan was paid after moving up: keep the bigger plan and add what the money is worth on it.
                    until = bigger.UtcDateTime.Date.AddDays(Worth((until - today).Days, p.Plan, current));
                    p.Plan = current;
                }
                else until = until.AddDays(CarryDays(a, p.Plan, now));
                a.Plan = p.Plan;
                a.PlanUntil = new DateTimeOffset(until, TimeSpan.Zero);
                a.PlanSetBy = "paystack";
                a.PlanSetAt = now;
                a.PlanCancelledAt = null;
            }
            await store.PutAsync(AccountKind, a.Id, JsonSerializer.Serialize(a, Json), ct);
            p.Until = until.ToString("yyyy-MM-dd");
        }
        p.Status = "paid";
        p.PaidAt = now;
        await store.PutAsync(PaymentKind, p.Reference, JsonSerializer.Serialize(p, Json), ct);
        if (PayNotifier is not null && a is not null)
        {
            try { await PayNotifier.NotifyPaymentAsync(a, p, ct); }
            catch (Exception) { /* the plan is on either way; the email is a courtesy */ }
        }
        return p;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^xb[a-f0-9]{20}$")] private static partial System.Text.RegularExpressions.Regex RefPattern();
}

/// <summary>Tells the Xolve team about each online payment.</summary>
public interface IBudgetPayNotifier
{
    Task NotifyPaymentAsync(OpsBudgetAccount account, OpsBudgetPayment payment, CancellationToken ct);
}
