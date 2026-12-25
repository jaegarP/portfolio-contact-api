using ContactApi.Core.Ops;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace ContactApi.Functions;

/// <summary>
/// GET /api/showcase — the partner brands, clients and certifications for the strip on the Xolve home page.
/// Public and read-only; the team manages the list in Xolve Ops (Website showcase).
/// </summary>
public sealed class ShowcaseFunction(OpsService service)
{
    [Function("showcase")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "showcase")] HttpRequest req, CancellationToken ct)
    {
        var h = req.HttpContext.Response.Headers;
        h.CacheControl = "public, max-age=300";
        h["X-Content-Type-Options"] = "nosniff";
        return new OkObjectResult(new { ok = true, items = await service.PublicShowcaseAsync(ct) });
    }
}
