using ContactApi.Core.Ops;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;

namespace ContactApi.Functions;

/// <summary>
/// Azure Functions entry point for Xolve Ops: /api/ops/{path}, e.g. POST /api/ops/login, GET /api/ops/data.
/// All rules (sign-in, levels, permissions, audit log) live in <see cref="OpsService"/> (ContactApi.Core).
/// </summary>
public sealed class OpsFunction(OpsService service, OpsOptions options, IConfiguration config)
{
    [Function("ops")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "options", Route = "ops/{*path}")] HttpRequest req,
        string? path,
        CancellationToken ct)
    {
        var origin = req.Headers.Origin.ToString();
        var h = req.HttpContext.Response.Headers;
        h.CacheControl = "no-store";
        h["X-Content-Type-Options"] = "nosniff";

        // Production CORS is handled by the Azure platform (az functionapp cors add); this is for local runs.
        if (config.GetValue("EnableCors", false))
        {
            if (!string.IsNullOrEmpty(origin) && options.IsAllowedOrigin(origin))
            {
                h.AccessControlAllowOrigin = origin;
                h.AccessControlAllowMethods = "GET, POST, OPTIONS";
                h.AccessControlAllowHeaders = "Content-Type, Authorization";
                h.AccessControlMaxAge = "3600";
                h.Vary = "Origin";
            }
            if (HttpMethods.IsOptions(req.Method)) return new NoContentResult();
        }
        if (HttpMethods.IsOptions(req.Method)) return new NoContentResult();

        var result = await service.HandleAsync(new OpsRequest(
            Method: req.Method,
            Path: path ?? "",
            Authorization: req.Headers.Authorization.ToString(),
            Origin: origin,
            ContentLength: req.ContentLength,
            Body: req.Body,
            Query: req.Query.ToDictionary(q => q.Key, q => q.Value.ToString())), ct);

        return new ObjectResult(result.Body) { StatusCode = result.StatusCode };
    }
}
