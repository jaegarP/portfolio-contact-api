using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ContactApi.Core.Models;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging;

namespace ContactApi.Core;

/// <summary>Settings for the Xolve order endpoint (separate from the portfolio contact form).</summary>
public sealed record OrderOptions
{
    /// <summary>Sites allowed to send orders, e.g. https://xolve-it.pages.dev. Empty = allow all (local development only).</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    /// <summary>The Xolve inbox that receives orders.</summary>
    public string NotifyEmail { get; init; } = "";

    /// <summary>Where customers' replies to the confirmation email go.</summary>
    public string ReplyTo { get; init; } = "";

    /// <summary>What the confirmation promises, e.g. "within 2 working days".</summary>
    public string ResponseTime { get; init; } = "within 2 working days";

    public int MaxOrdersPerHour { get; init; } = 5;

    /// <summary>Xolve Ops address, e.g. https://xolve-it.pages.dev/ops/ (adds an "open in Xolve Ops" link to team emails).</summary>
    public string OpsDashboardUrl { get; init; } = "";

    public static OrderOptions From(Func<string, string?> setting) => new()
    {
        AllowedOrigins = (setting("OrderAllowedOrigins") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        NotifyEmail = setting("OrderNotifyEmail") ?? "",
        ReplyTo = setting("OrderReplyTo") is { Length: > 0 } r ? r : setting("OrderNotifyEmail") ?? "",
        ResponseTime = setting("OrderResponseTime") is { Length: > 0 } t ? t : "within 2 working days",
        MaxOrdersPerHour = int.TryParse(setting("MaxOrdersPerHour"), out var max) ? max : 5,
        OpsDashboardUrl = setting("OpsDashboardUrl") ?? "",
    };

    public bool IsAllowedOrigin(string? origin)
    {
        if (AllowedOrigins.Count == 0) return true;
        if (string.IsNullOrEmpty(origin)) return false;
        return AllowedOrigins.Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>Sends the two order emails. Implementation: Azure Communication Services (ContactApi).</summary>
public interface IOrderMailer
{
    /// <summary>The full order, to the Xolve inbox (Reply-To: the customer).</summary>
    Task SendToTeamAsync(OrderSubmission order, string reference, CancellationToken ct);

    /// <summary>A short, fixed confirmation to the customer (only when they gave an email address).</summary>
    Task SendConfirmationAsync(OrderSubmission order, string reference, CancellationToken ct);
}

/// <summary>Used when email is not configured: logs instead of sending.</summary>
public sealed class LogOnlyOrderMailer(ILogger<LogOnlyOrderMailer> logger) : IOrderMailer
{
    public Task SendToTeamAsync(OrderSubmission o, string reference, CancellationToken ct)
    {
        logger.LogWarning("Email not configured: would have sent order {Reference} ({Service}) to the team.", reference, o.Service);
        return Task.CompletedTask;
    }

    public Task SendConfirmationAsync(OrderSubmission o, string reference, CancellationToken ct)
    {
        logger.LogWarning("Email not configured: would have confirmed order {Reference} to the customer.", reference);
        return Task.CompletedTask;
    }
}

/// <summary>
/// The order flow: origin check → size check → parse → honeypot → validate → rate limit → store → email team → confirm to customer.
/// Orders are stored with the contact messages (same table), so nothing is lost if email fails.
/// </summary>
public sealed class OrderService(
    IMessageStore store,
    IOrderMailer mailer,
    OrderOptions options,
    ContactOptions contactOptions,
    ILogger<OrderService> logger,
    IOpsLeadSink? leadSink = null)
{
    public const long MaxBodyBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ContactResult> HandleAsync(IncomingContact request, CancellationToken ct)
    {
        if (!options.IsAllowedOrigin(request.Origin))
        {
            logger.LogWarning("Rejected order from origin {Origin}", request.Origin);
            return ContactResult.Error(403, "This origin is not allowed.");
        }
        if (request.ContentLength is > MaxBodyBytes)
            return ContactResult.Error(413, "Your order is too large. Please shorten the extra details.");

        OrderRequest? body;
        try
        {
            using var limited = new MemoryStream();
            await CopyLimitedAsync(request.Body, limited, MaxBodyBytes, ct);
            limited.Position = 0;
            body = await JsonSerializer.DeserializeAsync<OrderRequest>(limited, Json, ct);
        }
        catch (JsonException) { return ContactResult.Error(400, "Request body must be JSON."); }
        catch (InvalidDataException) { return ContactResult.Error(413, "Your order is too large. Please shorten the extra details."); }

        if (OrderValidator.IsLikelySpam(body))
        {
            logger.LogInformation("Order honeypot triggered; dropping.");
            return new ContactResult(200, new { ok = true, reference = NewReference() });
        }

        var result = OrderValidator.Validate(body);
        if (!result.IsValid) return new ContactResult(400, new { ok = false, errors = result.Errors });
        var order = result.Order!;

        var ipHash = HashIp(request.ClientIp ?? "unknown");
        if (await store.CountRecentAsync(ipHash, TimeSpan.FromHours(1), ct) >= options.MaxOrdersPerHour)
            return ContactResult.Error(429, "You've sent several requests in the last hour. Please try again later, or email us.");

        var reference = NewReference();
        // Store first (as a message, so the existing table and rate limit cover orders too).
        await store.SaveAsync(
            new ContactSubmission(order.Name, order.Email.Length > 0 ? order.Email : order.Phone, OrderEmailTemplate.TeamPlainText(order, reference)),
            ipHash, request.UserAgent, ct);

        // Also file it as a lead in Xolve Ops, so the team can work it from the dashboard.
        if (leadSink is not null)
        {
            try { await leadSink.AddWebsiteLeadAsync(order, reference, ct); }
            catch (Exception ex) { logger.LogError(ex, "Order {Reference}: could not add it to Xolve Ops; it is still stored and emailed.", reference); }
        }

        try { await mailer.SendToTeamAsync(order, reference, ct); }
        catch (Exception ex) { logger.LogError(ex, "Order {Reference}: team email failed; the order is stored.", reference); }

        if (order.Email.Length > 0)
        {
            try { await mailer.SendConfirmationAsync(order, reference, ct); }
            catch (Exception ex) { logger.LogError(ex, "Order {Reference}: confirmation email failed.", reference); }
        }

        return new ContactResult(200, new { ok = true, reference, responseTime = options.ResponseTime });
    }

    /// <summary>A short reference customers can quote, e.g. XO-261214-7F3A.</summary>
    public static string NewReference() =>
        $"XO-{DateTime.UtcNow:yyMMdd}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(2))}";

    private string HashIp(string ip)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(contactOptions.IpHashSalt + ip));
        return Convert.ToHexString(bytes, 0, 16);
    }

    private static async Task CopyLimitedAsync(Stream source, Stream target, long max, CancellationToken ct)
    {
        var buffer = new byte[8192];
        long total = 0;
        int n;
        while ((n = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += n;
            if (total > max) throw new InvalidDataException("Body too large.");
            await target.WriteAsync(buffer.AsMemory(0, n), ct);
        }
    }
}

/// <summary>The wording of the two order emails.</summary>
public static class OrderEmailTemplate
{
    public static string TeamSubject(OrderSubmission o, string reference) =>
        $"{(o.IsCallback ? "Call-back request" : IsPartner(o) ? "Partner application" : "New order")}: {o.Service} — {o.Name} [{reference}]";

    private static bool IsPartner(OrderSubmission o) => o.Service == OrderValidator.Partnership;

    public static string TeamPlainText(OrderSubmission o, string reference, string opsUrl = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine(o.IsCallback ? "CALL-BACK REQUEST" : IsPartner(o) ? "PARTNER APPLICATION" : "NEW ORDER / QUOTE REQUEST");
        sb.AppendLine($"Reference:  {reference}");
        sb.AppendLine($"Xolution:   {o.Service}");
        sb.AppendLine($"Name:       {o.Name}");
        if (o.Email.Length > 0) sb.AppendLine($"Email:      {o.Email}");
        if (o.Phone.Length > 0) sb.AppendLine($"Phone:      {o.Phone}");
        sb.AppendLine($"Contact by: {o.ContactBy}");
        if (o.Country.Length > 0) sb.AppendLine($"Country:    {o.Country}");
        if (o.PriceShown.Length > 0) sb.AppendLine($"Price shown: {o.PriceShown} ({o.Currency})");
        sb.AppendLine();
        if (o.Summary.Length > 0) { sb.AppendLine(IsPartner(o) && !o.IsCallback ? "ABOUT THEIR BRAND" : "WHAT THEY NEED"); sb.AppendLine(o.Summary); sb.AppendLine(); }
        if (o.Details.Length > 0) { sb.AppendLine("EXTRA DETAILS"); sb.AppendLine(o.Details); sb.AppendLine(); }
        sb.AppendLine(IsPartner(o) ? "Reply to this email to answer them directly." : "Reply to this email to answer the customer directly.");
        if (opsUrl.Length > 0) sb.AppendLine($"Work it in Xolve Ops: {opsUrl.TrimEnd('/')}/#lead/{reference}");
        return sb.ToString();
    }

    public static string TeamHtml(OrderSubmission o, string reference, string opsUrl = "") => $"""
        <div style="font-family:Segoe UI,Arial,sans-serif;font-size:15px;color:#0a0a0a">
          <pre style="font-family:Consolas,monospace;font-size:14px;white-space:pre-wrap">{WebUtility.HtmlEncode(TeamPlainText(o, reference, opsUrl))}</pre>
        </div>
        """;

    // The confirmation is deliberately fixed text: it repeats only the reference, the Xolution and the first name,
    // never the customer's own message, so the form can't be used to send other content to someone else's inbox.
    public static string ConfirmSubject(OrderSubmission o, string reference) =>
        $"We've received your request ({reference}) — Xolve";

    public static string ConfirmPlainText(OrderSubmission o, string reference, string responseTime) =>
        $"""
        Hi {FirstName(o.Name)},

        Thank you for contacting Xolve. We've received your {(o.IsCallback ? "request to speak with us" : o.Service.ToLowerInvariant() + " request")}.

        Your reference: {reference}

        What happens next: a member of our team will get back to you {responseTime} (Monday to Friday), by {o.ContactBy.ToLowerInvariant()}. If we need more detail, we'll ask, so there's nothing else you need to do.

        Need to add something? Just reply to this email.

        Xolve · Every problem has a Xolution
        https://xolve-it.pages.dev
        """;

    public static string ConfirmHtml(OrderSubmission o, string reference, string responseTime) => $"""
        <div style="font-family:Segoe UI,Arial,sans-serif;font-size:15px;line-height:1.55;color:#0a0a0a;max-width:560px">
          <p>Hi {WebUtility.HtmlEncode(FirstName(o.Name))},</p>
          <p>Thank you for contacting Xolve. We've received your {(o.IsCallback ? "request to speak with us" : WebUtility.HtmlEncode(o.Service.ToLowerInvariant()) + " request")}.</p>
          <p style="font-size:17px"><strong>Your reference: {reference}</strong></p>
          <p><strong>What happens next:</strong> a member of our team will get back to you {WebUtility.HtmlEncode(responseTime)} (Monday to Friday), by {WebUtility.HtmlEncode(o.ContactBy.ToLowerInvariant())}. If we need more detail, we'll ask, so there's nothing else you need to do.</p>
          <p>Need to add something? Just reply to this email.</p>
          <hr style="border:none;border-top:1px solid #e3e5e8">
          <p style="color:#5f6670">Xolve · Every problem has a Xolution<br><a href="https://xolve-it.pages.dev" style="color:#0a0a0a">xolve-it.pages.dev</a></p>
        </div>
        """;

    private static string FirstName(string name)
    {
        var first = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "there";
        return first.Length > 40 ? first[..40] : first;
    }
}
