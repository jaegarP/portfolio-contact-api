using System.Net.Mail;
using ContactApi.Core.Models;

namespace ContactApi.Core;

/// <summary>Checks and cleans an order from the Xolve website. Pure logic, so it is easy to unit test.</summary>
public static class OrderValidator
{
    /// <summary>A brand applying to partner with Xolve (/partners/), rather than ordering a Xolution.</summary>
    public const string Partnership = "Partnership";

    /// <summary>The Xolutions a customer can order. Anything else is rejected, so the service name can be trusted in emails.</summary>
    public static readonly IReadOnlyList<string> Services =
    [
        "Financial model", "Ledger Terminal", "Website", "Website Care", "Cloud", "E-Invoicing and Tax Set-up", "Not sure yet",
        Partnership,
        "Invoice Plus", "Budget Personal Plus", "Budget Business Plus", "Budget Business Pro", "Budget Business Pro Growth", "Budget Business Pro Premier",
    ];

    public const int NameMax = 100;
    public const int EmailMax = 254;
    public const int PhoneMax = 40;
    public const int SummaryMax = 4000;
    public const int DetailsMax = 40000;
    public const int ShortMax = 80;

    public static OrderValidationResult Validate(OrderRequest? r)
    {
        var errors = new Dictionary<string, string>();
        if (r is null)
        {
            errors["body"] = "Request body is missing.";
            return new OrderValidationResult(null, errors);
        }

        var kind = (r.Kind ?? "order").Trim().ToLowerInvariant() == "callback" ? "callback" : "order";
        var service = Services.FirstOrDefault(s => s.Equals((r.Service ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        var name = OneLine(r.Name);
        var email = (r.Email ?? "").Trim();
        var phone = OneLine(r.Phone);
        var summary = (r.Summary ?? "").Trim();
        var details = (r.Details ?? "").Trim();
        var contactBy = (r.ContactBy ?? "").Trim().ToLowerInvariant() switch
        {
            "whatsapp" => "WhatsApp",
            "call" => "Phone call",
            _ => "Email",
        };

        if (service is null) errors["service"] = "Please choose what you need help with.";

        if (name.Length == 0) errors["name"] = "Please enter your name.";
        else if (name.Length > NameMax) errors["name"] = $"Name must be {NameMax} characters or fewer.";

        // Email or phone: at least one way to reach the customer.
        if (email.Length > 0 && (email.Length > EmailMax || !IsValidEmail(email)))
            errors["email"] = "Please check your email address.";
        if (phone.Length > PhoneMax || (phone.Length > 0 && phone.Count(char.IsDigit) < 7))
            errors["phone"] = "Please check your phone number.";
        if (email.Length == 0 && phone.Length == 0)
            errors["email"] = "Please give us an email address or a phone number so we can reply.";

        // A quote request needs a few words about the need; a call-back can be just a name and number.
        if (kind == "order" && summary.Length < 3)
            errors["summary"] = "Please tell us a little about what you need.";
        else if (summary.Length > SummaryMax) errors["summary"] = $"Please keep this under {SummaryMax} characters.";

        if (details.Length > DetailsMax) errors["details"] = "Your extra details are too long. Please shorten them.";

        if (errors.Count > 0) return new OrderValidationResult(null, errors);

        return new OrderValidationResult(new OrderSubmission(
            Kind: kind,
            Service: service!,
            Name: name,
            Email: email,
            Phone: phone,
            ContactBy: contactBy,
            Summary: summary,
            Details: details,
            Country: Clip(OneLine(r.Country), ShortMax),
            Currency: Clip(OneLine(r.Currency), 8),
            PriceShown: Clip(OneLine(r.PriceShown), ShortMax)), errors);
    }

    /// <summary>True when the hidden honeypot field was filled in (almost certainly a bot).</summary>
    public static bool IsLikelySpam(OrderRequest? r) => !string.IsNullOrWhiteSpace(r?.Website);

    /// <summary>Text that is safe to put in an email subject or single line: no line breaks, collapsed spaces.</summary>
    public static string OneLine(string? s) =>
        string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    private static bool IsValidEmail(string email) =>
        MailAddress.TryCreate(email, out var parsed)
        && parsed.Address.Equals(email, StringComparison.OrdinalIgnoreCase)
        && parsed.Host.Contains('.')
        && !email.Any(char.IsWhiteSpace);
}

public sealed record OrderValidationResult(OrderSubmission? Order, IReadOnlyDictionary<string, string> Errors)
{
    public bool IsValid => Order is not null;
}
