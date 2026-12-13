namespace ContactApi.Core.Models;

/// <summary>What the Xolve website's order and "talk to us" forms send (JSON body).</summary>
public sealed record OrderRequest
{
    /// <summary>"order" (a quote request) or "callback" (talk to a person).</summary>
    public string? Kind { get; init; }

    /// <summary>Which Xolution, e.g. "Financial model". Must be one of <see cref="OrderValidator.Services"/>.</summary>
    public string? Service { get; init; }

    public string? Name { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }

    /// <summary>How the customer prefers to be contacted: "email", "whatsapp" or "call".</summary>
    public string? ContactBy { get; init; }

    /// <summary>The customer's own words: what they need.</summary>
    public string? Summary { get; init; }

    /// <summary>Optional extra answers, already formatted as readable text by the website.</summary>
    public string? Details { get; init; }

    public string? Country { get; init; }
    public string? Currency { get; init; }

    /// <summary>The "from" price the customer was shown, e.g. "From ₦150,000*" (for the team's reference).</summary>
    public string? PriceShown { get; init; }

    /// <summary>Honeypot: hidden on the website, so only bots fill it in.</summary>
    public string? Website { get; init; }
}

/// <summary>A validated order, ready to store and forward.</summary>
public sealed record OrderSubmission(
    string Kind,
    string Service,
    string Name,
    string Email,
    string Phone,
    string ContactBy,
    string Summary,
    string Details,
    string Country,
    string Currency,
    string PriceShown)
{
    public bool IsCallback => Kind == "callback";
}
