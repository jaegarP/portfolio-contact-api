using ContactApi.Core.Ops;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace ContactApi.Functions;

/// <summary>
/// Budget Planner endpoints (all under /api/budget/):
/// - POST hello: the planner counting itself. text/plain via sendBeacon, so it works from every app without CORS set-up.
/// - POST signin: "Continue with Google / Microsoft" (ID token checked here).
/// - POST email/start, email/verify: sign up or in with a 6-digit code sent by email.
/// - GET username?u=: is a username free?
/// - POST account: create the Xolve account (username + profile).
/// - GET me?id=: the Windows/Mac app asking whether its owner finished signing up in the browser.
/// </summary>
public sealed class BudgetFunction(BudgetService service)
{
    private static IActionResult Reply(HttpRequest req, OpsResult r)
    {
        req.HttpContext.Response.Headers.CacheControl = "no-store";
        req.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return new ObjectResult(r.Body) { StatusCode = r.StatusCode };
    }

    private static string Origin(HttpRequest req) => req.Headers.Origin.ToString();

    [Function("budget")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/hello")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult() : Reply(req, await service.HelloAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetSignIn")]
    public async Task<IActionResult> SignIn(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/signin")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult() : Reply(req, await service.SignInAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetEmailStart")]
    public async Task<IActionResult> EmailStart(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/email/start")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult() : Reply(req, await service.EmailStartAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetEmailVerify")]
    public async Task<IActionResult> EmailVerify(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/email/verify")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult() : Reply(req, await service.EmailVerifyAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetUsername")]
    public async Task<IActionResult> Username(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "budget/username")] HttpRequest req, CancellationToken ct) =>
        Reply(req, await service.UsernameAsync(Origin(req), req.Query["u"].ToString(), ct));

    [Function("budgetAccount")]
    public async Task<IActionResult> Account(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/account")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult() : Reply(req, await service.CreateAccountAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetMe")]
    public async Task<IActionResult> Me(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "budget/me")] HttpRequest req, CancellationToken ct) =>
        Reply(req, await service.MeAsync(Origin(req), req.Query["id"].ToString(), ct));
}
