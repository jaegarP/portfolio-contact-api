using ContactApi.Core.Ops;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace ContactApi.Functions;

/// <summary>
/// POST /api/budget/hello: the Budget Planner counting itself (and optional sign-ups).
/// Sent as text/plain with navigator.sendBeacon or a no-cors fetch, so no CORS set-up is needed,
/// including from the Windows and Mac apps. The reply is not read by the planner.
/// </summary>
public sealed class BudgetFunction(BudgetService service)
{
    [Function("budget")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/hello")] HttpRequest req,
        CancellationToken ct)
    {
        req.HttpContext.Response.Headers.CacheControl = "no-store";
        req.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (HttpMethods.IsOptions(req.Method)) return new NoContentResult();
        var result = await service.HelloAsync(req.Headers.Origin.ToString(), req.ContentLength, req.Body, ct);
        return new ObjectResult(result.Body) { StatusCode = result.StatusCode };
    }
}
