using ContactApi.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;

namespace ContactApi.Functions;

/// <summary>
/// Azure Functions entry point: POST /api/order — orders and call-back requests from the Xolve website.
/// All logic lives in <see cref="OrderService"/> (ContactApi.Core).
/// </summary>
public sealed class OrderFunction(OrderService service, OrderOptions options, IConfiguration config)
{
    [Function("order")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "order")] HttpRequest req,
        CancellationToken ct)
    {
        var origin = req.Headers.Origin.ToString();

        // Same CORS arrangement as the contact function: the Azure platform handles it in production.
        if (config.GetValue("EnableCors", false))
        {
            if (!string.IsNullOrEmpty(origin) && options.IsAllowedOrigin(origin))
            {
                var h = req.HttpContext.Response.Headers;
                h.AccessControlAllowOrigin = origin;
                h.AccessControlAllowMethods = "POST, OPTIONS";
                h.AccessControlAllowHeaders = "Content-Type";
                h.AccessControlMaxAge = "3600";
                h.Vary = "Origin";
            }
            if (HttpMethods.IsOptions(req.Method)) return new NoContentResult();
        }

        var result = await service.HandleAsync(new IncomingContact(
            Origin: origin,
            ClientIp: ContactService.ResolveClientIp(
                req.Headers["X-Forwarded-For"].ToString(), req.HttpContext.Connection.RemoteIpAddress?.ToString()),
            UserAgent: req.Headers.UserAgent.ToString(),
            ContentLength: req.ContentLength,
            Body: req.Body), ct);

        return new ObjectResult(result.Body) { StatusCode = result.StatusCode };
    }
}
