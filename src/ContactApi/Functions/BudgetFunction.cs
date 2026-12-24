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
/// - GET / POST myplan: the plan, its payments, cancelling and keeping it.
/// - POST pay/start, GET pay/verify?ref=, POST pay/webhook: paying for Budget Plus online (Paystack).
/// - GET vault?id=, POST vault, POST vault/delete: the encrypted backup for Backup and sync.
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

    /// <summary>GET: the plan and its payments. POST: cancel it, or keep it after all.</summary>
    [Function("budgetMyPlan")]
    public async Task<IActionResult> MyPlan(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "options", Route = "budget/myplan")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult()
        : HttpMethods.IsGet(req.Method) ? Reply(req, await service.MyPlanAsync(Origin(req), req.Query["id"].ToString(), ct))
        : Reply(req, await service.PlanChangeAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetPayStart")]
    public async Task<IActionResult> PayStart(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/pay/start")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult() : Reply(req, await service.PayStartAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetPayVerify")]
    public async Task<IActionResult> PayVerify(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "budget/pay/verify")] HttpRequest req, CancellationToken ct) =>
        Reply(req, await service.PayVerifyAsync(Origin(req), req.Query["ref"].ToString(), ct));

    /// <summary>Paystack calls this server to server; the body's signature is what proves it.</summary>
    [Function("budgetPayWebhook")]
    public async Task<IActionResult> PayWebhook(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "budget/pay/webhook")] HttpRequest req, CancellationToken ct)
    {
        if (req.ContentLength is > 256 * 1024) return new StatusCodeResult(413);
        using var ms = new MemoryStream();
        await req.Body.CopyToAsync(ms, ct);
        if (ms.Length > 256 * 1024) return new StatusCodeResult(413);
        return Reply(req, await service.PayWebhookAsync(ms.ToArray(), req.Headers["x-paystack-signature"].ToString(), ct));
    }

    /// <summary>AI help. GET: is it on, and how much is left. POST: one small job (see AiService).</summary>
    [Function("budgetAi")]
    public async Task<IActionResult> Ai(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "options", Route = "budget/ai")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult()
        : HttpMethods.IsGet(req.Method) ? Reply(req, await service.AiStatusAsync(Origin(req), req.Query["id"].ToString(), ct,
            int.TryParse(req.Query["v"].ToString(), out var v) ? v : 0, req.Query["cc"].ToString()))
        : Reply(req, await service.AiAskAsync(Origin(req),
            ContactApi.Core.ContactService.ResolveClientIp(req.Headers["X-Forwarded-For"].ToString(), req.HttpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown",
            req.ContentLength, req.Body, ct));

    [Function("budgetVault")]
    public async Task<IActionResult> Vault(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "options", Route = "budget/vault")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult()
        : HttpMethods.IsGet(req.Method) ? Reply(req, await service.VaultGetAsync(Origin(req), req.Query["id"].ToString(), req.Query["meta"] == "1", ct))
        : Reply(req, await service.VaultSaveAsync(Origin(req), req.ContentLength, req.Body, ct));

    [Function("budgetVaultDelete")]
    public async Task<IActionResult> VaultDelete(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "options", Route = "budget/vault/delete")] HttpRequest req, CancellationToken ct) =>
        HttpMethods.IsOptions(req.Method) ? new NoContentResult() : Reply(req, await service.VaultDeleteAsync(Origin(req), req.ContentLength, req.Body, ct));
}
