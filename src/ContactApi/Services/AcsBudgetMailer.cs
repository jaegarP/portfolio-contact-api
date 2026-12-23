using System.Net;
using Azure;
using Azure.Communication.Email;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging;

namespace ContactApi.Services;

/// <summary>Budget Planner account emails through Azure Communication Services.</summary>
public sealed class AcsBudgetMailer(EmailClient client, string sender, string teamEmail, string opsUrl, ILogger<AcsBudgetMailer> logger) : IBudgetMailer, IBudgetPayNotifier
{
    public async Task SendCodeAsync(string email, string code, CancellationToken ct)
    {
        var content = new EmailContent($"{code} is your Xolve code")
        {
            PlainText = $"Your Xolve sign-in code is {code}\n\nIt works for 15 minutes. If you didn't ask for it, you can ignore this email.\n\nXolve · Every problem has a Xolution",
            Html = $"""
                <div style="font-family:Arial,Helvetica,sans-serif;max-width:480px;margin:0 auto;padding:24px;color:#0A0A0A">
                  <div style="background:#0A0A0A;color:#fff;padding:14px 18px;border-radius:10px 10px 0 0;font-weight:800;font-size:18px">Xolve</div>
                  <div style="border:1px solid #E4E7EB;border-top:0;padding:22px 18px;border-radius:0 0 10px 10px">
                    <p style="margin:0 0 12px">Your sign-in code for the Xolve Budget Planner:</p>
                    <p style="font-size:34px;letter-spacing:8px;font-weight:800;margin:6px 0 16px">{code}</p>
                    <p style="color:#5B6470;font-size:14px;margin:0">It works for 15 minutes. If you didn't ask for it, you can ignore this email.</p>
                  </div>
                </div>
                """,
        };
        var op = await client.SendAsync(WaitUntil.Started, new EmailMessage(sender, email, content), ct);
        logger.LogInformation("Budget sign-in code sent, operation {OperationId}", op.Id);
    }

    public async Task NotifyTeamAsync(OpsBudgetAccount a, int totalAccounts, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(teamEmail)) return;
        string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var via = a.Providers.FirstOrDefault() switch { "google" => "Google", "microsoft" => "Microsoft", "email" => "email code", "phone" => "phone (unconfirmed)", var p => p };
        var rows = new (string, string)[]
        {
            ("Username", "@" + a.Username), ("Name", a.Name), ("Email", a.Email + (a.EmailVerified ? " (confirmed)" : "")), ("Phone / WhatsApp", a.Phone),
            ("Signed up with", via ?? ""), ("Country", a.Country ?? ""), ("I am a", a.Role ?? ""), ("Heard about Xolve", a.Heard ?? ""),
            ("Tips and offers", a.Tips ? "Yes" : "No"), ("App", string.Join(", ", a.Apps)),
        };
        var content = new EmailContent($"New Budget Planner sign-up: @{a.Username} (#{totalAccounts})")
        {
            PlainText = string.Join("\n", rows.Where(r => r.Item2.Length > 0).Select(r => $"{r.Item1}: {r.Item2}")) + $"\n\nAll sign-ups: {opsUrl}#planner",
            Html = $"""
                <div style="font-family:Arial,Helvetica,sans-serif;max-width:560px;color:#0A0A0A">
                  <h2 style="margin:0 0 6px">New sign-up #{totalAccounts}</h2>
                  <table style="border-collapse:collapse;font-size:14px">{string.Concat(rows.Where(r => r.Item2.Length > 0).Select(r => $"<tr><td style=\"padding:4px 14px 4px 0;color:#5B6470\">{E(r.Item1)}</td><td style=\"padding:4px 0\"><b>{E(r.Item2)}</b></td></tr>"))}</table>
                  <p style="margin-top:16px"><a href="{E(opsUrl)}#planner">See all sign-ups in Xolve Ops</a></p>
                </div>
                """,
        };
        var op = await client.SendAsync(WaitUntil.Started, new EmailMessage(sender, teamEmail, content), ct);
        logger.LogInformation("New budget sign-up notice sent, operation {OperationId}", op.Id);
    }
    public async Task NotifyPaymentAsync(OpsBudgetAccount a, OpsBudgetPayment p, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(teamEmail)) return;
        string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var amount = $"NGN {p.AmountMinor / 100m:N0}";
        var rows = new (string, string)[]
        {
            ("Username", "@" + a.Username), ("Name", a.Name), ("Email", a.Email), ("Plan", p.Plan), ("Paid for", p.Cycle == "year" ? "1 year" : "1 month"),
            ("Amount", amount), ("Paid up to", p.Until ?? ""), ("Reference", p.Reference), ("App", p.App ?? ""),
        };
        var content = new EmailContent($"Paid: @{a.Username} {p.Plan} ({amount})")
        {
            PlainText = string.Join("\n", rows.Where(r => r.Item2.Length > 0).Select(r => $"{r.Item1}: {r.Item2}")) + $"\n\nThe plan was switched on automatically. All accounts: {opsUrl}#planner",
            Html = $"""
                <div style="font-family:Arial,Helvetica,sans-serif;max-width:560px;color:#0A0A0A">
                  <h2 style="margin:0 0 6px">💳 {(p.Plan == "invoice-plus" ? "Invoice Plus" : "Budget Plus")} payment</h2>
                  <p style="margin:0 0 10px;color:#5B6470">The plan was switched on automatically. Paystack has sent the customer a receipt.</p>
                  <table style="border-collapse:collapse;font-size:14px">{string.Concat(rows.Where(r => r.Item2.Length > 0).Select(r => $"<tr><td style=\"padding:4px 14px 4px 0;color:#5B6470\">{E(r.Item1)}</td><td style=\"padding:4px 0\"><b>{E(r.Item2)}</b></td></tr>"))}</table>
                  <p style="margin-top:16px"><a href="{E(opsUrl)}#planner">Open Xolve Ops</a></p>
                </div>
                """,
        };
        var op = await client.SendAsync(WaitUntil.Started, new EmailMessage(sender, teamEmail, content), ct);
        logger.LogInformation("Budget payment notice sent, operation {OperationId}", op.Id);
    }
}
