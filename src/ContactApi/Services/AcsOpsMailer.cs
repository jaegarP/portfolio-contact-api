using System.Net;
using Azure;
using Azure.Communication.Email;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging;

namespace ContactApi.Services;

/// <summary>Xolve Ops password-reset codes through Azure Communication Services.</summary>
public sealed class AcsOpsMailer(EmailClient client, string sender, ILogger<AcsOpsMailer> logger) : IOpsMailer
{
    public async Task SendResetCodeAsync(string email, string displayName, string code, CancellationToken ct)
    {
        var first = WebUtility.HtmlEncode((displayName ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");
        var content = new EmailContent($"{code} is your Xolve Ops reset code")
        {
            PlainText = $"Hello {first},\n\nYour code to choose a new Xolve Ops password is {code}\n\nIt works for 15 minutes. If you didn't ask for it, ignore this email: your password stays the same.\n\nXolve Ops",
            Html = $"""
                <div style="font-family:Arial,Helvetica,sans-serif;max-width:480px;margin:0 auto;padding:24px;color:#0A0A0A">
                  <div style="background:#0A0A0A;color:#fff;padding:14px 18px;border-radius:10px 10px 0 0;font-weight:800;font-size:18px">Xolve <span style="color:#00F07A">Ops</span></div>
                  <div style="border:1px solid #E4E7EB;border-top:0;padding:22px 18px;border-radius:0 0 10px 10px">
                    <p style="margin:0 0 12px">Hello {first}, here is your code to choose a new password:</p>
                    <p style="font-size:34px;letter-spacing:8px;font-weight:800;margin:6px 0 16px">{code}</p>
                    <p style="color:#5B6470;font-size:14px;margin:0">It works for 15 minutes. If you didn't ask for it, ignore this email: your password stays the same.</p>
                  </div>
                </div>
                """,
        };
        var op = await client.SendAsync(WaitUntil.Started, new EmailMessage(sender, email, content), ct);
        logger.LogInformation("Ops reset code sent, operation {OperationId}", op.Id);
    }
}
