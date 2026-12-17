using ContactApi.Core.Ops;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace ContactApi.Functions;

/// <summary>
/// Budget Planner endpoints:
/// - POST /api/budget/hello: the planner counting itself (and typed sign-ups). Sent as text/plain with
///   navigator.sendBeacon or a no-cors fetch, so no CORS set-up is needed, including from the Windows and Mac apps.
/// - POST /api/budget/signin: "Continue with Google / Microsoft" from /budget/signin/ (ID token checked here).
/// - GET /api/budget/me?id=: the Windows/Mac app asking whether its owner finished signing in in the browser.
/// </summary>
public sealed class BudgetFunction(BudgetService service)
{
    private static void NoStore(HttpRequest req)
    {
        req.HttpContext.Response.Headers.CacheControl = "no-store";
        req.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    [Function("budget")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/hello")] HttpRequest req,
        CancellationToken ct)
    {
        NoStore(req);
        if (HttpMethods.IsOptions(req.Method)) return new NoContentResult();
        var result = await service.HelloAsync(req.Headers.Origin.ToString(), req.ContentLength, req.Body, ct);
        return new ObjectResult(result.Body) { StatusCode = result.StatusCode };
    }

    [Function("budgetSignIn")]
    public async Task<IActionResult> SignIn(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/signin")] HttpRequest req,
        CancellationToken ct)
    {
        NoStore(req);
        if (HttpMethods.IsOptions(req.Method)) return new NoContentResult();
        var result = await service.SignInAsync(req.Headers.Origin.ToString(), req.ContentLength, req.Body, ct);
        return new ObjectResult(result.Body) { StatusCode = result.StatusCode };
    }

    [Function("budgetMe")]
    public async Task<IActionResult> Me(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "budget/me")] HttpRequest req,
        CancellationToken ct)
    {
        NoStore(req);
        var result = await service.MeAsync(req.Headers.Origin.ToString(), req.Query["id"].ToString(), ct);
        return new ObjectResult(result.Body) { StatusCode = result.StatusCode };
    }
}
