// ---------------------------------------------------------------
// Azure host: wires the shared ContactService to Azure services.
//   Database → Azure Table Storage     Email → Azure Communication Services
// ---------------------------------------------------------------
using Azure.Communication.Email;
using Azure.Data.Tables;
using ContactApi.Core;
using ContactApi.Core.Ops;
using ContactApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

builder.Services
    .AddApplicationInsightsTelemetryWorkerService()
    .ConfigureFunctionsApplicationInsights();

var config = builder.Configuration;

// ---- Shared logic ----
builder.Services.AddSingleton(ContactOptions.From(key => config[key]));
builder.Services.AddSingleton<ContactService>();

// ---- Message storage (Azure Table Storage). Falls back to a no-op store when not configured. ----
var storageConnection = config["MessagesStorageConnectionString"];
if (!string.IsNullOrWhiteSpace(storageConnection))
{
    builder.Services.AddSingleton(new TableClient(storageConnection, config["MessagesTableName"] ?? "ContactMessages"));
    builder.Services.AddSingleton<IMessageStore, TableMessageStore>();
}
else
{
    builder.Services.AddSingleton<IMessageStore, NullMessageStore>();
}

// ---- Email (Azure Communication Services). Falls back to logging when not configured. ----
var acsConnection = config["CommunicationServicesConnectionString"];
var sender = config["SenderEmail"];
var recipient = config["NotifyEmail"];
if (!string.IsNullOrWhiteSpace(acsConnection) && !string.IsNullOrWhiteSpace(sender) && !string.IsNullOrWhiteSpace(recipient))
{
    builder.Services.AddSingleton<IEmailNotifier>(sp => new AcsEmailNotifier(
        new EmailClient(acsConnection), sender, recipient, sp.GetRequiredService<ILogger<AcsEmailNotifier>>()));
}
else
{
    builder.Services.AddSingleton<IEmailNotifier, LogOnlyEmailNotifier>();
}

// ---- AI help (/api/budget/ai and draft replies in Xolve Ops). Unset key = every AI button on the site stays hidden. ----
builder.Services.AddSingleton(sp => new AiService(sp.GetRequiredService<IOpsStore>(),
    // Gemini if its key is set (free, with the limits described in GeminiGateway), otherwise Claude if that key is set.
    config["GeminiApiKey"] is { Length: > 20 } gk ? new GeminiGateway(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, gk.Trim(), config["GeminiModel"],
        string.Equals(config["GeminiPaid"], "true", StringComparison.OrdinalIgnoreCase), sp.GetRequiredService<ILogger<GeminiGateway>>())
    : config["AnthropicApiKey"] is { Length: > 20 } aik ? new ClaudeGateway(aik.Trim(), config["AiModel"], sp.GetRequiredService<ILogger<ClaudeGateway>>()) : null,
    new AiOptions
    {
        // The most all AI help together may cost in one day, in US dollars.
        DailyLimitUsd = decimal.TryParse(config["AiDailyLimitUsd"], System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var cap) && cap >= 0 ? cap : 2m,
    }));

// ---- Xolve Ops (/api/ops/...): the team dashboard. Its records live in the "XolveOps" table. ----
builder.Services.AddSingleton(OpsOptions.From(key => config[key]));
builder.Services.AddSingleton<IOpsStore>(_ => !string.IsNullOrWhiteSpace(storageConnection)
    ? new TableOpsStore(new TableClient(storageConnection, config["OpsTableName"] ?? "XolveOps"))
    : new InMemoryOpsStore());
builder.Services.AddSingleton(sp => new OpsService(sp.GetRequiredService<IOpsStore>(), sp.GetRequiredService<OpsOptions>(), sp.GetRequiredService<ILogger<OpsService>>())
{
    // "Forgot your password?" codes by email (needs the email service; otherwise an administrator resets it).
    Mailer = !string.IsNullOrWhiteSpace(acsConnection) && !string.IsNullOrWhiteSpace(sender)
        ? new AcsOpsMailer(new EmailClient(acsConnection), sender, sp.GetRequiredService<ILogger<AcsOpsMailer>>())
        : null,
    Ai = sp.GetRequiredService<AiService>(),
});
builder.Services.AddSingleton<IOpsLeadSink>(sp => sp.GetRequiredService<OpsService>());

// ---- Budget Planner user counts (POST /api/budget/hello). Same table; no budget figures are ever sent. ----
var budgetMailer = (IServiceProvider sp) => !string.IsNullOrWhiteSpace(acsConnection) && !string.IsNullOrWhiteSpace(sender)
    ? new AcsBudgetMailer(new EmailClient(acsConnection), sender,
        config["BudgetNotifyEmail"] is { Length: > 0 } bn ? bn : config["OrderNotifyEmail"] ?? "",
        config["OpsDashboardUrl"] is { Length: > 0 } ou ? ou : "https://xolve-it.pages.dev/ops/",
        sp.GetRequiredService<ILogger<AcsBudgetMailer>>())
    : null;
builder.Services.AddSingleton(sp => new BudgetService(sp.GetRequiredService<IOpsStore>())
{
    Ai = sp.GetRequiredService<AiService>(),
    // Paying for Budget Plus online. Unset key = "Pay now" is hidden and people ask for an invoice instead.
    Payments = config["PaystackSecretKey"] is { Length: > 20 } psk ? new PaystackGateway(psk, sp.GetRequiredService<ILogger<PaystackGateway>>()) : null,
    PayCallbackUrl = config["BudgetPayCallbackUrl"] is { Length: > 0 } pcu ? pcu : "https://xolve-it.pages.dev/budget/?paid=1",
    PayNotifier = budgetMailer(sp),
    AllowedOrigins = config["BudgetAllowedOrigins"] is { Length: > 0 } bo
        ? bo.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : BudgetService.DefaultOrigins,
    // "Continue with Google / Microsoft": public client ids (not secrets). Unset = that button is refused.
    Verifier = new IdTokenVerifier
    {
        GoogleClientId = config["BudgetGoogleClientId"],
        MicrosoftClientId = config["BudgetMicrosoftClientId"],
    },
    // Xolve accounts: sign-up tickets are signed with a key derived from the Ops secret (never leaves the server).
    TicketSecret = config["OpsTokenSecret"] is { Length: >= 32 } ots
        ? System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ots), "budget-ticket"u8.ToArray())
        : [],
    // Sign-in codes to people, and a note to the team for each new sign-up.
    Mailer = budgetMailer(sp),
});

// ---- Xolve orders (POST /api/order): same storage and email service, separate inbox and allowed sites. ----
var orderOptions = OrderOptions.From(key => config[key]);
builder.Services.AddSingleton(orderOptions);
builder.Services.AddSingleton<OrderService>();
if (!string.IsNullOrWhiteSpace(acsConnection) && !string.IsNullOrWhiteSpace(sender) && !string.IsNullOrWhiteSpace(orderOptions.NotifyEmail))
{
    builder.Services.AddSingleton<IOrderMailer>(sp => new AcsOrderMailer(
        new EmailClient(acsConnection), sender, orderOptions, sp.GetRequiredService<ILogger<AcsOrderMailer>>()));
}
else
{
    builder.Services.AddSingleton<IOrderMailer, LogOnlyOrderMailer>();
}

builder.Build().Run();
