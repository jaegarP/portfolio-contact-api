using Azure;
using Azure.Communication.Email;
using ContactApi.Core;
using ContactApi.Core.Models;
using Microsoft.Extensions.Logging;

namespace ContactApi.Services;

/// <summary>Sends Xolve order emails with Azure Communication Services Email.</summary>
public sealed class AcsOrderMailer(EmailClient client, string sender, OrderOptions options, ILogger<AcsOrderMailer> logger)
    : IOrderMailer
{
    public async Task SendToTeamAsync(OrderSubmission o, string reference, CancellationToken ct)
    {
        var content = new EmailContent(OrderEmailTemplate.TeamSubject(o, reference))
        {
            PlainText = OrderEmailTemplate.TeamPlainText(o, reference, options.OpsDashboardUrl),
            Html = OrderEmailTemplate.TeamHtml(o, reference, options.OpsDashboardUrl),
        };
        var message = new EmailMessage(sender, options.NotifyEmail, content);
        if (o.Email.Length > 0) message.ReplyTo.Add(new EmailAddress(o.Email, o.Name));
        var op = await client.SendAsync(WaitUntil.Started, message, ct);
        logger.LogInformation("Order {Reference} emailed to the team, operation {OperationId}", reference, op.Id);
    }

    public async Task SendConfirmationAsync(OrderSubmission o, string reference, CancellationToken ct)
    {
        var content = new EmailContent(OrderEmailTemplate.ConfirmSubject(o, reference))
        {
            PlainText = OrderEmailTemplate.ConfirmPlainText(o, reference, options.ResponseTime),
            Html = OrderEmailTemplate.ConfirmHtml(o, reference, options.ResponseTime),
        };
        var message = new EmailMessage(sender, o.Email, content);
        if (options.ReplyTo.Length > 0) message.ReplyTo.Add(new EmailAddress(options.ReplyTo, "Xolve"));
        var op = await client.SendAsync(WaitUntil.Started, message, ct);
        logger.LogInformation("Order {Reference} confirmation sent, operation {OperationId}", reference, op.Id);
    }
}
