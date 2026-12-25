using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ContactApi.Core.Models;
using Microsoft.Extensions.Logging;

namespace ContactApi.Core.Ops;

/// <summary>Server settings for Xolve Ops.</summary>
public sealed record OpsOptions
{
    /// <summary>Random server-only secret (at least 32 characters) that signs login tokens.</summary>
    public string TokenSecret { get; init; } = "";

    /// <summary>One-time code needed to create the first owner account. Only used while no staff exist.</summary>
    public string SetupCode { get; init; } = "";

    /// <summary>Sites allowed to call Ops. Empty = allow all (local development only).</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    public int TokenHours { get; init; } = 12;

    public bool IsConfigured => TokenSecret.Length >= 32;

    public static OpsOptions From(Func<string, string?> setting) => new()
    {
        TokenSecret = setting("OpsTokenSecret") ?? "",
        SetupCode = setting("OpsSetupCode") ?? "",
        AllowedOrigins = (setting("OpsAllowedOrigins") is { Length: > 0 } o ? o : setting("OrderAllowedOrigins") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        TokenHours = int.TryParse(setting("OpsTokenHours"), out var h) && h is > 0 and <= 72 ? h : 12,
    };

    /// <summary>Browsers always send Origin on these calls; a call without one (a script) still needs a valid login.</summary>
    public bool IsAllowedOrigin(string? origin) =>
        AllowedOrigins.Count == 0 || string.IsNullOrEmpty(origin) ||
        AllowedOrigins.Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase);
}

/// <summary>Receives website orders as leads (called by <see cref="OrderService"/>).</summary>
public interface IOpsLeadSink
{
    Task AddWebsiteLeadAsync(OrderSubmission order, string reference, CancellationToken ct);
}

public sealed record OpsRequest(
    string Method,
    string Path,
    string? Authorization,
    string? Origin,
    long? ContentLength,
    Stream Body,
    IReadOnlyDictionary<string, string> Query);

public sealed record OpsResult(int StatusCode, object Body)
{
    public static OpsResult Error(int status, string message) => new(status, new { ok = false, error = message });
}

/// <summary>A rule was broken: becomes a plain-words error for the person using the dashboard.</summary>
public sealed class OpsProblem(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed partial class OpsService : IOpsLeadSink
{
    public const long MaxBodyBytes = 256 * 1024;
    private const int MaxFailedLogins = 5;
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string KStaff = "staff", KLead = "lead", KClient = "client", KJob = "job",
        KPayment = "payment", KExpense = "expense", KLog = "log", KSetting = "setting";

    private readonly IOpsStore _store;
    private readonly OpsOptions _options;
    private readonly ILogger<OpsService> _logger;
    private readonly TimeProvider _clock;
    private readonly OpsTokens _tokens;
    private int _logSeq;

    public OpsService(IOpsStore store, OpsOptions options, ILogger<OpsService> logger, TimeProvider? clock = null)
    {
        _store = store;
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _tokens = new OpsTokens(Encoding.UTF8.GetBytes(options.TokenSecret), _clock);
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    private sealed record Me(OpsStaff Staff, HashSet<string> Can)
    {
        public string Name => Staff.Username;
        public bool IsOwner => Staff.Level == OpsLevels.Owner;
    }

    // =====================================================================
    // Entry point
    // =====================================================================
    public async Task<OpsResult> HandleAsync(OpsRequest r, CancellationToken ct)
    {
        if (!_options.IsConfigured) return OpsResult.Error(503, "Xolve Ops is not switched on on the server yet.");
        if (!_options.IsAllowedOrigin(r.Origin)) return OpsResult.Error(403, "This site may not use Xolve Ops.");
        if (r.ContentLength is > MaxBodyBytes) return OpsResult.Error(413, "That is too much text to save at once.");

        var path = r.Path.Trim('/').ToLowerInvariant();
        var get = string.Equals(r.Method, "GET", StringComparison.OrdinalIgnoreCase);
        var post = string.Equals(r.Method, "POST", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (get && path == "status") return Ok(new { setupNeeded = !await AnyStaffAsync(ct) });
            if (post && path == "setup") return await SetupAsync(await BodyAsync<SetupIn>(r, ct), ct);
            if (post && path == "login") return await LoginAsync(await BodyAsync<LoginIn>(r, ct), ct);
            if (post && path == "forgot") return await ForgotAsync(await BodyAsync<ForgotIn>(r, ct), ct);
            if (post && path == "reset") return await ResetAsync(await BodyAsync<ResetIn>(r, ct), ct);

            var me = await AuthenticateAsync(r.Authorization, ct);
            if (me is null) return OpsResult.Error(401, "Please sign in again.");
            if (me.Staff.MustChangePassword && !(post && path == "me/password") && !(get && path == "me"))
                return new OpsResult(403, new { ok = false, error = "Please choose a new password first.", mustChangePassword = true });

            return (get, post, path) switch
            {
                (true, _, "me") => Ok(new { me = MeView(me) }),
                (true, _, "data") => Ok(await DataAsync(me, ct)),
                (true, _, "log") => Ok(await LogAsync(me, r.Query, ct)),
                (true, _, "budget") => Ok(await BudgetStatsAsync(me, ct)),
                (_, true, "budget/plan") => await SetBudgetPlanAsync(me, await BodyAsync<BudgetPlanIn>(r, ct), ct),
                (_, true, "me/password") => await ChangeOwnPasswordAsync(me, await BodyAsync<PasswordIn>(r, ct), ct),
                (_, true, "me/email") => await SetOwnEmailAsync(me, await BodyAsync<EmailIn>(r, ct), ct),
                (_, true, "lead/save") => await SaveLeadAsync(me, await BodyAsync<LeadIn>(r, ct), ct),
                (_, true, "lead/note") => await AddNoteAsync(me, KLead, await BodyAsync<NoteIn>(r, ct), ct),
                (_, true, "lead/draft") => await DraftReplyAsync(me, await BodyAsync<IdIn>(r, ct), ct),
                (_, true, "lead/convert") => await ConvertLeadAsync(me, await BodyAsync<ConvertIn>(r, ct), ct),
                (_, true, "lead/delete") => await DeleteLeadAsync(me, await BodyAsync<IdIn>(r, ct), ct),
                (_, true, "client/save") => await SaveClientAsync(me, await BodyAsync<ClientIn>(r, ct), ct),
                (_, true, "client/delete") => await DeleteClientAsync(me, await BodyAsync<IdIn>(r, ct), ct),
                (_, true, "job/save") => await SaveJobAsync(me, await BodyAsync<JobIn>(r, ct), ct),
                (_, true, "job/note") => await AddNoteAsync(me, KJob, await BodyAsync<NoteIn>(r, ct), ct),
                (_, true, "job/delete") => await DeleteJobAsync(me, await BodyAsync<IdIn>(r, ct), ct),
                (_, true, "payment/add") => await AddPaymentAsync(me, await BodyAsync<PaymentIn>(r, ct), ct),
                (_, true, "payment/delete") => await DeletePaymentAsync(me, await BodyAsync<IdIn>(r, ct), ct),
                (_, true, "expense/save") => await SaveExpenseAsync(me, await BodyAsync<ExpenseIn>(r, ct), ct),
                (_, true, "expense/delete") => await DeleteExpenseAsync(me, await BodyAsync<IdIn>(r, ct), ct),
                (true, _, "showcase") => await ListShowcaseAsync(me, ct),
                (_, true, "showcase/save") => await SaveShowcaseAsync(me, await BodyAsync<ShowcaseIn>(r, ct), ct),
                (_, true, "showcase/delete") => await DeleteShowcaseAsync(me, await BodyAsync<IdIn>(r, ct), ct),
                (_, true, "staff/save") => await SaveStaffAsync(me, await BodyAsync<StaffIn>(r, ct), ct),
                (_, true, "staff/password") => await ResetPasswordAsync(me, await BodyAsync<StaffIn>(r, ct), ct),
                (_, true, "permissions/save") => await SavePermissionsAsync(me, await BodyAsync<PermissionsIn>(r, ct), ct),
                _ => OpsResult.Error(404, "Unknown request."),
            };
        }
        catch (OpsProblem p) { return OpsResult.Error(p.Status, p.Message); }
        catch (JsonException) { return OpsResult.Error(400, "The request was not in the expected format."); }
    }

    private static OpsResult Ok(object body) => new(200, body);

    // =====================================================================
    // Setup, login and passwords
    // =====================================================================
    private async Task<bool> AnyStaffAsync(CancellationToken ct) => (await _store.ListAsync(KStaff, 1, ct)).Count > 0;

    private async Task<OpsResult> SetupAsync(SetupIn i, CancellationToken ct)
    {
        if (await AnyStaffAsync(ct)) return OpsResult.Error(409, "Xolve Ops is already set up. Please sign in.");
        var code = i.Code?.Trim() ?? "";
        if (_options.SetupCode.Length < 16 ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes(_options.SetupCode)))
        {
            _logger.LogWarning("Ops setup attempted with a wrong code.");
            return OpsResult.Error(403, "That setup code is not right.");
        }
        var username = Username(i.Username);
        var display = Line(i.DisplayName, 60);
        if (display.Length == 0) throw new OpsProblem(400, "Please enter your name.");
        if (OpsPasswords.Problem(i.Password) is { } bad) throw new OpsProblem(400, bad);

        var owner = new OpsStaff
        {
            Username = username, DisplayName = display, Level = OpsLevels.Owner,
            PasswordHash = OpsPasswords.Hash(i.Password!), CreatedAt = Now, LastLoginAt = Now,
            Email = (i.Email ?? "").Trim() is { Length: > 0 and <= 200 } e && EmailRegex().IsMatch(e) ? e : "",
        };
        if (!await _store.AddAsync(KStaff, username, Ser(owner), ct)) return OpsResult.Error(409, "Xolve Ops is already set up.");
        await PutAsync(KSetting, "permissions", new OpsPermissions(), ct);
        await LogAsync(username, "Set up Xolve Ops", username, "First owner account created", ct);
        var me = new Me(owner, await PermissionsForAsync(owner, ct));
        return Ok(new { token = Token(owner), me = MeView(me) });
    }

    private async Task<OpsResult> LoginAsync(LoginIn i, CancellationToken ct)
    {
        var username = (i.Username ?? "").Trim().ToLowerInvariant();
        var password = i.Password ?? "";
        var staff = UsernameRegex().IsMatch(username) ? await GetAsync<OpsStaff>(KStaff, username, ct) : null;
        if (staff is null)
        {
            OpsPasswords.DummyVerify(password);
            return OpsResult.Error(401, "Wrong username or password.");
        }
        if (staff.LockedUntil is { } until && until > Now)
        {
            var mins = Math.Max(1, (int)Math.Ceiling((until - Now).TotalMinutes));
            return OpsResult.Error(423, $"Too many wrong passwords. Try again in {mins} minute{(mins == 1 ? "" : "s")}, or ask an administrator to reset it.");
        }
        if (!OpsPasswords.Verify(password, staff.PasswordHash))
        {
            staff.FailedLogins++;
            if (staff.FailedLogins >= MaxFailedLogins) { staff.LockedUntil = Now + LockTime; staff.FailedLogins = 0; }
            await PutAsync(KStaff, staff.Username, staff, ct);
            await LogAsync(staff.Username, "Failed sign-in", staff.Username, staff.LockedUntil > Now ? "Account locked for 15 minutes" : "", ct);
            return OpsResult.Error(401, "Wrong username or password.");
        }
        if (!staff.Active) return OpsResult.Error(403, "This account has been switched off. Please speak to an administrator.");

        staff.FailedLogins = 0;
        staff.LockedUntil = null;
        staff.LastLoginAt = Now;
        await PutAsync(KStaff, staff.Username, staff, ct);
        await LogAsync(staff.Username, "Signed in", staff.Username, "", ct);
        var me = new Me(staff, await PermissionsForAsync(staff, ct));
        return Ok(new { token = Token(staff), me = MeView(me) });
    }

    private string Token(OpsStaff s) => _tokens.Issue(s.Username, s.SessionVersion, TimeSpan.FromHours(_options.TokenHours));

    private async Task<Me?> AuthenticateAsync(string? authorization, CancellationToken ct)
    {
        const string prefix = "Bearer ";
        if (authorization is null || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        if (_tokens.Read(authorization[prefix.Length..].Trim()) is not { } t) return null;
        var staff = await GetAsync<OpsStaff>(KStaff, t.Username, ct);
        if (staff is null || !staff.Active || staff.SessionVersion != t.SessionVersion) return null;
        return new Me(staff, await PermissionsForAsync(staff, ct));
    }

    private async Task<HashSet<string>> PermissionsForAsync(OpsStaff s, CancellationToken ct)
    {
        if (s.Level == OpsLevels.Owner) return OpsActions.All.Select(a => a.Id).ToHashSet();
        var perms = await GetAsync<OpsPermissions>(KSetting, "permissions", ct) ?? new OpsPermissions();
        return perms.ByLevel.TryGetValue(s.Level.ToString(CultureInfo.InvariantCulture), out var list) ? list.ToHashSet() : [];
    }

    private static void Require(Me me, string action)
    {
        if (me.Can.Contains(action)) return;
        var what = OpsActions.All.FirstOrDefault(a => a.Id == action).Label ?? action;
        throw new OpsProblem(403, $"Your level can't do this ({what.ToLowerInvariant()}). Ask the owner if you need it.");
    }

    private async Task<OpsResult> ChangeOwnPasswordAsync(Me me, PasswordIn i, CancellationToken ct)
    {
        if (!OpsPasswords.Verify(i.Current ?? "", me.Staff.PasswordHash)) throw new OpsProblem(400, "Your current password is not right.");
        if (OpsPasswords.Problem(i.New) is { } bad) throw new OpsProblem(400, bad);
        if (i.New == i.Current) throw new OpsProblem(400, "Choose a password different from the current one.");
        var s = me.Staff;
        s.PasswordHash = OpsPasswords.Hash(i.New!);
        s.MustChangePassword = false;
        s.SessionVersion++;
        await PutAsync(KStaff, s.Username, s, ct);
        await LogAsync(s.Username, "Changed own password", s.Username, "Other devices were signed out", ct);
        return Ok(new { ok = true, token = Token(s), me = MeView(me) });
    }

    private object MeView(Me me) => new
    {
        username = me.Staff.Username,
        displayName = me.Staff.DisplayName,
        level = me.Staff.Level,
        levelName = OpsLevels.Names[me.Staff.Level],
        can = me.Can.OrderBy(x => x).ToArray(),
        mustChangePassword = me.Staff.MustChangePassword,
        email = me.Staff.Email,
        resetByEmail = Mailer is not null,
    };

    // =====================================================================
    // Reading everything the dashboard needs (filtered by what the level may see)
    // =====================================================================
    private async Task<object> DataAsync(Me me, CancellationToken ct)
    {
        var seeLeads = me.Can.Contains(OpsActions.LeadsView);
        var seeJobs = me.Can.Contains(OpsActions.JobsView);
        var seeMoney = me.Can.Contains(OpsActions.MoneyView);

        var staff = await AllAsync<OpsStaff>(KStaff, ct);
        var jobs = seeJobs ? await AllAsync<OpsJob>(KJob, ct) : [];
        var payments = seeMoney ? await AllAsync<OpsPayment>(KPayment, ct) : [];
        var paidByJob = payments.GroupBy(p => p.JobId).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
        var perms = await GetAsync<OpsPermissions>(KSetting, "permissions", ct) ?? new OpsPermissions();

        return new
        {
            me = MeView(me),
            levels = OpsLevels.Names.Select(l => new { id = l.Key, name = l.Value }),
            actions = OpsActions.All.Select(a => new { id = a.Id, label = a.Label }),
            permissions = perms.ByLevel,
            lists = new
            {
                services = OpsLists.Services, leadStatuses = OpsLists.LeadStatuses, jobStatuses = OpsLists.JobStatuses,
                currencies = OpsLists.Currencies, paymentMethods = OpsLists.PaymentMethods, expenseCategories = OpsLists.ExpenseCategories,
                showcaseKinds = OpsLists.ShowcaseKinds,
            },
            staff = staff.OrderBy(s => s.DisplayName).Select(s => new
            {
                username = s.Username, displayName = s.DisplayName, level = s.Level, active = s.Active,
                email = s.Email, phone = s.Phone, lastLoginAt = s.LastLoginAt,
                locked = s.LockedUntil > Now, mustChangePassword = s.MustChangePassword,
            }),
            leads = seeLeads ? (await AllAsync<OpsLead>(KLead, ct)).OrderByDescending(l => l.ReceivedAt).ToList() : [],
            clients = seeLeads || seeJobs ? (await AllAsync<OpsClient>(KClient, ct)).OrderBy(c => c.Name).ToList() : [],
            jobs = jobs.OrderByDescending(j => j.CreatedAt).Select(j => seeMoney
                ? (object)new
                {
                    j.Id, j.ClientId, j.LeadId, j.Service, j.Title, j.Currency, j.Price, j.Discount, j.PaymentPlan, j.Status,
                    j.AssignedTo, j.StartDate, j.DueDate, j.Notes, j.CreatedAt, j.CreatedBy, j.UpdatedAt,
                    invoiced = j.Invoiced, received = paidByJob.GetValueOrDefault(j.Id), owed = j.Invoiced - paidByJob.GetValueOrDefault(j.Id),
                }
                : new
                {
                    j.Id, j.ClientId, j.LeadId, j.Service, j.Title, j.Status,
                    j.AssignedTo, j.StartDate, j.DueDate, j.Notes, j.CreatedAt, j.CreatedBy, j.UpdatedAt,
                }),
            payments = payments.OrderByDescending(p => p.Date).ThenByDescending(p => p.RecordedAt),
            expenses = seeMoney ? (await AllAsync<OpsExpense>(KExpense, ct)).OrderByDescending(e => e.Date).ThenByDescending(e => e.RecordedAt).ToList() : [],
        };
    }

    /// <summary>Budget Planner users: counts, and the people who chose to sign up.</summary>
    private async Task<object> BudgetStatsAsync(Me me, CancellationToken ct)
    {
        Require(me, OpsActions.LeadsView);
        var docs = await _store.ListAsync(BudgetService.Kind, null, ct);
        var accounts = await _store.ListAsync(BudgetService.AccountKind, null, ct);
        return BudgetService.Stats(
            docs.Select(d => JsonSerializer.Deserialize<OpsBudgetUser>(d, Json)!).Where(u => u is not null),
            accounts.Select(d => JsonSerializer.Deserialize<OpsBudgetAccount>(d, Json)!).Where(a => a is not null), Now);
    }

    /// <summary>Budget Plus: after someone pays, set their plan and the date it is paid up to.</summary>
    private async Task<OpsResult> SetBudgetPlanAsync(Me me, BudgetPlanIn i, CancellationToken ct)
    {
        Require(me, OpsActions.MoneyEdit);
        var plan = (i.Plan ?? "").Trim().ToLowerInvariant();
        var addOn = plan == BudgetService.InvoicePlan;
        if (!addOn && !BudgetService.Plans.Contains(plan)) throw new OpsProblem(400, "Choose a plan.");
        DateTimeOffset? until = null;
        if (!string.IsNullOrWhiteSpace(i.Until))
        {
            if (!DateOnly.TryParseExact(i.Until.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                throw new OpsProblem(400, "Please give the paid-up date as a date.");
            until = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }
        if (plan != "free" && until is null) throw new OpsProblem(400, "Please give the date the plan is paid up to.");
        var id = (i.Id ?? "").Trim();
        var a = id.Length is > 0 and < 40 ? await GetAsync<OpsBudgetAccount>(BudgetService.AccountKind, id, ct) : null;
        if (a is null) throw new OpsProblem(404, "That account was not found.");
        if (addOn) a.InvoicesUntil = until;
        else
        {
            a.Plan = plan;
            a.PlanUntil = plan == "free" ? null : until;
            a.PlanSetBy = me.Name;
            a.PlanSetAt = Now;
            a.PlanCancelledAt = null;
        }
        await PutAsync(BudgetService.AccountKind, a.Id, a, ct);
        await LogAsync(me.Name, "Set Budget Plus plan", "@" + a.Username, plan == "free" ? "Free" : $"{plan} until {until:yyyy-MM-dd}" + (string.IsNullOrWhiteSpace(i.Note) ? "" : " · " + Line(i.Note, 200)), ct);
        return Ok(new { ok = true, plan = BudgetService.EffectivePlan(a, Now), planUntil = a.PlanUntil?.ToString("yyyy-MM-dd"), invoicesUntil = a.InvoicesUntil?.ToString("yyyy-MM-dd") });
    }
    public AiService? Ai { get; init; }

    /// <summary>A draft reply to an enquiry, for the person to read, change and send themselves. Contact details are not sent to the AI.</summary>
    private async Task<OpsResult> DraftReplyAsync(Me me, IdIn i, CancellationToken ct)
    {
        Require(me, OpsActions.LeadsEdit);
        if (Ai is not { On: true }) throw new OpsProblem(503, "AI help isn't switched on yet.");
        if (Ai.Shared) throw new OpsProblem(403, "Draft replies are off, because the free AI may not be sent a customer's enquiry.");
        var l = await GetAsync<OpsLead>(KLead, (i.Id ?? "").Trim(), ct) ?? throw new OpsProblem(404, "That lead was not found.");
        var text = await Ai.DraftReplyAsync(l.Service, $"First name: {l.Name.Split(' ')[0]}\n{l.Summary}\n{l.Details}", ct);
        return text is null ? OpsResult.Error(502, "No draft this time. Please try again, or write your own.") : Ok(new { ok = true, message = text });
    }
    private sealed class BudgetPlanIn { public string? Id { get; set; } public string? Plan { get; set; } public string? Until { get; set; } public string? Note { get; set; } }

    private async Task<object> LogAsync(Me me, IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        Require(me, OpsActions.AuditView);
        var max = query.TryGetValue("max", out var m) && int.TryParse(m, out var n) ? Math.Clamp(n, 1, 1000) : 300;
        var docs = await _store.ListAsync(KLog, max, ct);
        return new { entries = docs.Select(d => JsonSerializer.Deserialize<OpsLogEntry>(d, Json)) };
    }

    // =====================================================================
    // Leads (website orders, plus walk-ins and calls typed in by staff)
    // =====================================================================
    public async Task AddWebsiteLeadAsync(OrderSubmission o, string reference, CancellationToken ct)
    {
        var lead = new OpsLead
        {
            Id = reference, Kind = o.Kind, Service = o.Service, Name = o.Name, Email = o.Email, Phone = o.Phone,
            ContactBy = o.ContactBy, Summary = o.Summary, Details = o.Details, Country = o.Country, Currency = o.Currency,
            PriceShown = o.PriceShown, Source = "Website", Status = "New", ReceivedAt = Now, UpdatedAt = Now,
        };
        await _store.AddAsync(KLead, reference, Ser(lead), ct);
        await LogAsync("website", o.IsCallback ? "Call-back request received" : "Order received", reference, $"{o.Service}: {o.Name}", ct);
    }

    private async Task<OpsResult> SaveLeadAsync(Me me, LeadIn i, CancellationToken ct)
    {
        Require(me, OpsActions.LeadsEdit);
        OpsLead lead;
        var changes = new List<string>();
        if (string.IsNullOrWhiteSpace(i.Id))
        {
            lead = new OpsLead
            {
                Id = await NewIdAsync(KLead, "XO", ct), Source = "Manual", ReceivedAt = Now,
                Kind = i.Kind == "callback" ? "callback" : "order",
            };
            changes.Add("new lead typed in");
        }
        else lead = await GetAsync<OpsLead>(KLead, i.Id, ct) ?? throw new OpsProblem(404, "That lead no longer exists.");

        if (i.Name is not null) lead.Name = Line(i.Name, 100);
        if (i.Email is not null) lead.Email = Line(i.Email, 200);
        if (i.Phone is not null) lead.Phone = Line(i.Phone, 40);
        if (i.ContactBy is not null) lead.ContactBy = Line(i.ContactBy, 20);
        if (i.Summary is not null) lead.Summary = Text(i.Summary, 4000);
        if (i.Service is not null) lead.Service = OneOf(i.Service, OpsLists.Services, "service");
        if (i.Status is not null && i.Status != lead.Status)
        {
            changes.Add($"status {lead.Status} → {i.Status}");
            lead.Status = OneOf(i.Status, OpsLists.LeadStatuses, "status");
        }
        if (i.AssignedTo is not null && i.AssignedTo != lead.AssignedTo)
        {
            lead.AssignedTo = await StaffOrEmptyAsync(i.AssignedTo, ct);
            changes.Add(lead.AssignedTo.Length > 0 ? $"assigned to {lead.AssignedTo}" : "unassigned");
        }
        if (lead.Name.Length == 0) throw new OpsProblem(400, "Please enter the customer's name.");
        if (lead.Service.Length == 0) lead.Service = "Not sure yet";
        lead.UpdatedAt = Now;
        await PutAsync(KLead, lead.Id, lead, ct);
        await LogAsync(me.Name, "Saved lead", lead.Id, string.Join("; ", changes), ct);
        return Ok(new { ok = true, lead });
    }

    private async Task<OpsResult> AddNoteAsync(Me me, string kind, NoteIn i, CancellationToken ct)
    {
        Require(me, kind == KLead ? OpsActions.LeadsEdit : OpsActions.JobsEdit);
        var text = Text(i.Text, 2000);
        if (text.Length == 0) throw new OpsProblem(400, "The note is empty.");
        var note = new OpsNote { At = Now, By = me.Name, Text = text };
        if (kind == KLead)
        {
            var lead = await GetAsync<OpsLead>(KLead, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That lead no longer exists.");
            lead.Notes.Add(note);
            lead.UpdatedAt = Now;
            await PutAsync(KLead, lead.Id, lead, ct);
        }
        else
        {
            var job = await GetAsync<OpsJob>(KJob, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That job no longer exists.");
            job.Notes.Add(note);
            job.UpdatedAt = Now;
            await PutAsync(KJob, job.Id, job, ct);
        }
        await LogAsync(me.Name, "Added note", i.Id ?? "", Short(text), ct);
        return Ok(new { ok = true, note });
    }

    /// <summary>A lead the customer said yes to: find or create the client, create the job, mark the lead Won.</summary>
    private async Task<OpsResult> ConvertLeadAsync(Me me, ConvertIn i, CancellationToken ct)
    {
        Require(me, OpsActions.LeadsEdit);
        Require(me, OpsActions.JobsEdit);
        var lead = await GetAsync<OpsLead>(KLead, i.LeadId ?? "", ct) ?? throw new OpsProblem(404, "That lead no longer exists.");
        if (lead.JobId.Length > 0) throw new OpsProblem(409, $"This lead is already job {lead.JobId}.");

        OpsClient client;
        if (!string.IsNullOrWhiteSpace(i.ClientId))
            client = await GetAsync<OpsClient>(KClient, i.ClientId, ct) ?? throw new OpsProblem(404, "That client no longer exists.");
        else
        {
            var existing = await FindClientAsync(lead.Email, lead.Phone, ct);
            if (existing is not null) client = existing;
            else
            {
                Require(me, OpsActions.ClientsEdit);
                client = new OpsClient
                {
                    Id = await NewIdAsync(KClient, "C", ct), Name = lead.Name, Email = lead.Email, Phone = lead.Phone,
                    Country = lead.Country, CreatedAt = Now, CreatedBy = me.Name,
                };
                await PutAsync(KClient, client.Id, client, ct);
                await LogAsync(me.Name, "Added client", client.Id, client.Name, ct);
            }
        }

        var job = new OpsJob
        {
            Id = await NewIdAsync(KJob, "J", ct), ClientId = client.Id, LeadId = lead.Id,
            Service = lead.Service is "Not sure yet" or "" ? "Other" : lead.Service,
            Title = Line(i.Title, 120) is { Length: > 0 } t ? t : $"{lead.Service} for {client.Name}",
            AssignedTo = await StaffOrEmptyAsync(i.AssignedTo ?? lead.AssignedTo, ct),
            DueDate = Date(i.DueDate, "due date", allowEmpty: true),
            Currency = lead.Currency is { Length: 3 } c && OpsLists.Currencies.Contains(c) ? c : "NGN",
            CreatedAt = Now, CreatedBy = me.Name, UpdatedAt = Now,
        };
        if (me.Can.Contains(OpsActions.MoneyEdit)) ApplyMoney(job, i.Currency, i.Price, i.Discount, i.PaymentPlan);
        await PutAsync(KJob, job.Id, job, ct);

        lead.Status = "Won";
        lead.ClientId = client.Id;
        lead.JobId = job.Id;
        lead.UpdatedAt = Now;
        await PutAsync(KLead, lead.Id, lead, ct);
        await LogAsync(me.Name, "Turned lead into job", lead.Id, $"{job.Id} for {client.Name}", ct);
        return Ok(new { ok = true, lead, client, job });
    }

    private async Task<OpsClient?> FindClientAsync(string email, string phone, CancellationToken ct)
    {
        var digits = Digits(phone);
        foreach (var c in await AllAsync<OpsClient>(KClient, ct))
        {
            if (email.Length > 0 && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)) return c;
            if (digits.Length >= 7 && Digits(c.Phone) is { Length: >= 7 } d && d[^Math.Min(10, d.Length)..] == digits[^Math.Min(10, digits.Length)..]) return c;
        }
        return null;
    }

    private async Task<OpsResult> DeleteLeadAsync(Me me, IdIn i, CancellationToken ct)
    {
        Require(me, OpsActions.RecordsDelete);
        var lead = await GetAsync<OpsLead>(KLead, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That lead no longer exists.");
        if (lead.JobId.Length > 0) throw new OpsProblem(409, $"This lead became job {lead.JobId}, so it is kept for the record.");
        await _store.DeleteAsync(KLead, lead.Id, ct);
        await LogAsync(me.Name, "Deleted lead", lead.Id, $"{lead.Service}: {lead.Name}", ct);
        return Ok(new { ok = true });
    }

    // =====================================================================
    // Clients
    // =====================================================================
    private async Task<OpsResult> SaveClientAsync(Me me, ClientIn i, CancellationToken ct)
    {
        Require(me, OpsActions.ClientsEdit);
        var isNew = string.IsNullOrWhiteSpace(i.Id);
        var c = isNew
            ? new OpsClient { Id = await NewIdAsync(KClient, "C", ct), CreatedAt = Now, CreatedBy = me.Name }
            : await GetAsync<OpsClient>(KClient, i.Id!, ct) ?? throw new OpsProblem(404, "That client no longer exists.");
        if (i.Name is not null) c.Name = Line(i.Name, 100);
        if (i.Company is not null) c.Company = Line(i.Company, 120);
        if (i.Email is not null) c.Email = Line(i.Email, 200);
        if (i.Phone is not null) c.Phone = Line(i.Phone, 40);
        if (i.Country is not null) c.Country = Line(i.Country, 60);
        if (i.Notes is not null) c.Notes = Text(i.Notes, 4000);
        if (c.Name.Length == 0) throw new OpsProblem(400, "Please enter the client's name.");
        await PutAsync(KClient, c.Id, c, ct);
        await LogAsync(me.Name, isNew ? "Added client" : "Updated client", c.Id, c.Name, ct);
        return Ok(new { ok = true, client = c });
    }

    private async Task<OpsResult> DeleteClientAsync(Me me, IdIn i, CancellationToken ct)
    {
        Require(me, OpsActions.RecordsDelete);
        var c = await GetAsync<OpsClient>(KClient, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That client no longer exists.");
        if ((await AllAsync<OpsJob>(KJob, ct)).Any(j => j.ClientId == c.Id))
            throw new OpsProblem(409, "This client has jobs, so they are kept for the record. Delete the jobs first if they were a mistake.");
        await _store.DeleteAsync(KClient, c.Id, ct);
        await LogAsync(me.Name, "Deleted client", c.Id, c.Name, ct);
        return Ok(new { ok = true });
    }

    // =====================================================================
    // Jobs
    // =====================================================================
    private async Task<OpsResult> SaveJobAsync(Me me, JobIn i, CancellationToken ct)
    {
        Require(me, OpsActions.JobsEdit);
        var isNew = string.IsNullOrWhiteSpace(i.Id);
        var job = isNew
            ? new OpsJob { Id = await NewIdAsync(KJob, "J", ct), CreatedAt = Now, CreatedBy = me.Name }
            : await GetAsync<OpsJob>(KJob, i.Id!, ct) ?? throw new OpsProblem(404, "That job no longer exists.");
        var changes = new List<string>();

        if (i.ClientId is not null && i.ClientId != job.ClientId)
        {
            if (await GetAsync<OpsClient>(KClient, i.ClientId, ct) is null) throw new OpsProblem(400, "Please choose a client.");
            job.ClientId = i.ClientId;
        }
        if (job.ClientId.Length == 0) throw new OpsProblem(400, "Please choose a client.");
        if (i.Service is not null) job.Service = OneOf(i.Service, OpsLists.Services, "service");
        if (job.Service.Length == 0) throw new OpsProblem(400, "Please choose the Xolution.");
        if (i.Title is not null) job.Title = Line(i.Title, 120);
        if (job.Title.Length == 0) job.Title = job.Service;
        if (i.Status is not null && i.Status != job.Status)
        {
            changes.Add($"status {job.Status} → {i.Status}");
            job.Status = OneOf(i.Status, OpsLists.JobStatuses, "status");
        }
        if (i.AssignedTo is not null && i.AssignedTo != job.AssignedTo)
        {
            job.AssignedTo = await StaffOrEmptyAsync(i.AssignedTo, ct);
            changes.Add(job.AssignedTo.Length > 0 ? $"assigned to {job.AssignedTo}" : "unassigned");
        }
        if (i.StartDate is not null) job.StartDate = Date(i.StartDate, "start date", allowEmpty: true);
        if (i.DueDate is not null) job.DueDate = Date(i.DueDate, "due date", allowEmpty: true);

        var moneyGiven = i.Currency is not null || i.Price is not null || i.Discount is not null || i.PaymentPlan is not null;
        if (moneyGiven && me.Can.Contains(OpsActions.MoneyEdit))
        {
            var paid = (await AllAsync<OpsPayment>(KPayment, ct)).Where(p => p.JobId == job.Id).ToList();
            if (i.Currency is not null && i.Currency != job.Currency && paid.Count > 0)
                throw new OpsProblem(409, "This job already has payments, so its currency can't change.");
            var before = $"{job.Currency} {job.Price:0.##} less {job.Discount:0.##}";
            ApplyMoney(job, i.Currency, i.Price, i.Discount, i.PaymentPlan);
            if (job.Invoiced < paid.Sum(p => p.Amount))
                throw new OpsProblem(409, "The price can't be less than what the client has already paid.");
            var after = $"{job.Currency} {job.Price:0.##} less {job.Discount:0.##}";
            if (before != after) changes.Add($"price {before} → {after}");
        }
        else if (moneyGiven && isNew && !me.Can.Contains(OpsActions.MoneyEdit))
        {
            changes.Add("price left for an administrator to set");
        }

        job.UpdatedAt = Now;
        await PutAsync(KJob, job.Id, job, ct);
        await LogAsync(me.Name, isNew ? "Created job" : "Updated job", job.Id, string.Join("; ", changes), ct);
        return Ok(new { ok = true, id = job.Id });
    }

    private static void ApplyMoney(OpsJob job, string? currency, decimal? price, decimal? discount, string? plan)
    {
        if (currency is not null) job.Currency = OneOf(currency, OpsLists.Currencies, "currency");
        if (price is not null)
        {
            if (price < 0 || price > 1_000_000_000_000m) throw new OpsProblem(400, "Please enter a sensible price.");
            job.Price = Math.Round(price.Value, 2);
        }
        if (discount is not null)
        {
            if (discount < 0) throw new OpsProblem(400, "A discount can't be negative.");
            job.Discount = Math.Round(discount.Value, 2);
        }
        if (job.Discount > job.Price) throw new OpsProblem(400, "The discount can't be more than the price.");
        if (plan is not null) job.PaymentPlan = Line(plan, 200);
    }

    private async Task<OpsResult> DeleteJobAsync(Me me, IdIn i, CancellationToken ct)
    {
        Require(me, OpsActions.RecordsDelete);
        var job = await GetAsync<OpsJob>(KJob, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That job no longer exists.");
        if ((await AllAsync<OpsPayment>(KPayment, ct)).Any(p => p.JobId == job.Id))
            throw new OpsProblem(409, "This job has payments, so it is kept for the record. Cancel it instead.");
        await _store.DeleteAsync(KJob, job.Id, ct);
        if (job.LeadId.Length > 0 && await GetAsync<OpsLead>(KLead, job.LeadId, ct) is { } lead)
        {
            lead.JobId = "";
            lead.Status = "Quoted";
            await PutAsync(KLead, lead.Id, lead, ct);
        }
        await LogAsync(me.Name, "Deleted job", job.Id, job.Title, ct);
        return Ok(new { ok = true });
    }

    // =====================================================================
    // Money: payments (cash in) and expenses (cash out)
    // =====================================================================
    private async Task<OpsResult> AddPaymentAsync(Me me, PaymentIn i, CancellationToken ct)
    {
        Require(me, OpsActions.MoneyEdit);
        var job = await GetAsync<OpsJob>(KJob, i.JobId ?? "", ct) ?? throw new OpsProblem(404, "That job no longer exists.");
        if (i.Amount is not { } amount || amount <= 0) throw new OpsProblem(400, "Please enter the amount received.");
        amount = Math.Round(amount, 2);
        var paid = (await AllAsync<OpsPayment>(KPayment, ct)).Where(p => p.JobId == job.Id).Sum(p => p.Amount);
        var owed = job.Invoiced - paid;
        if (amount > owed)
            throw new OpsProblem(409, owed <= 0
                ? "This job is already fully paid. Check the price first if the client paid more."
                : $"That is more than the {Cash(job.Currency, owed)} still owed on this job. Check the price first if the client paid more.");

        var p = new OpsPayment
        {
            Id = await NewIdAsync(KPayment, "P", ct), JobId = job.Id, ClientId = job.ClientId, Currency = job.Currency,
            Amount = amount, Date = Date(i.Date, "payment date", allowEmpty: false),
            Method = OneOf(i.Method ?? "Bank transfer", OpsLists.PaymentMethods, "payment method"),
            Reference = Line(i.Reference, 80), RecordedBy = me.Name, RecordedAt = Now,
        };
        await PutAsync(KPayment, p.Id, p, ct);
        await LogAsync(me.Name, "Recorded payment", job.Id, $"{Cash(p.Currency, p.Amount)} by {p.Method} on {p.Date}", ct);
        return Ok(new { ok = true, payment = p, owed = owed - amount });
    }

    private async Task<OpsResult> DeletePaymentAsync(Me me, IdIn i, CancellationToken ct)
    {
        Require(me, OpsActions.MoneyEdit);
        Require(me, OpsActions.RecordsDelete);
        var p = await GetAsync<OpsPayment>(KPayment, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That payment no longer exists.");
        await _store.DeleteAsync(KPayment, p.Id, ct);
        await LogAsync(me.Name, "Deleted payment", p.JobId, $"{Cash(p.Currency, p.Amount)} of {p.Date}", ct);
        return Ok(new { ok = true });
    }

    private async Task<OpsResult> SaveExpenseAsync(Me me, ExpenseIn i, CancellationToken ct)
    {
        Require(me, OpsActions.MoneyEdit);
        var isNew = string.IsNullOrWhiteSpace(i.Id);
        var e = isNew
            ? new OpsExpense { Id = await NewIdAsync(KExpense, "E", ct), RecordedBy = me.Name, RecordedAt = Now }
            : await GetAsync<OpsExpense>(KExpense, i.Id!, ct) ?? throw new OpsProblem(404, "That expense no longer exists.");
        if (i.Amount is not { } amount || amount <= 0) throw new OpsProblem(400, "Please enter the amount spent.");
        e.Amount = Math.Round(amount, 2);
        e.Date = Date(i.Date, "date", allowEmpty: false);
        e.Category = OneOf(i.Category ?? "Other", OpsLists.ExpenseCategories, "category");
        e.Description = Line(i.Description, 200);
        if (e.Description.Length == 0) throw new OpsProblem(400, "Please say what the money was spent on.");
        e.Currency = OneOf(i.Currency ?? "NGN", OpsLists.Currencies, "currency");
        e.PaidBy = Line(i.PaidBy, 60);
        e.JobId = i.JobId is { Length: > 0 } jid && await GetAsync<OpsJob>(KJob, jid, ct) is not null ? jid : "";
        await PutAsync(KExpense, e.Id, e, ct);
        await LogAsync(me.Name, isNew ? "Recorded expense" : "Updated expense", e.Id, $"{Cash(e.Currency, e.Amount)}: {e.Description}", ct);
        return Ok(new { ok = true, expense = e });
    }

    private async Task<OpsResult> DeleteExpenseAsync(Me me, IdIn i, CancellationToken ct)
    {
        Require(me, OpsActions.MoneyEdit);
        Require(me, OpsActions.RecordsDelete);
        var e = await GetAsync<OpsExpense>(KExpense, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That expense no longer exists.");
        await _store.DeleteAsync(KExpense, e.Id, ct);
        await LogAsync(me.Name, "Deleted expense", e.Id, $"{Cash(e.Currency, e.Amount)}: {e.Description}", ct);
        return Ok(new { ok = true });
    }

    // =====================================================================
    // Staff and permissions
    // =====================================================================
    private async Task<OpsResult> SaveStaffAsync(Me me, StaffIn i, CancellationToken ct)
    {
        Require(me, OpsActions.StaffManage);
        var username = Username(i.Username);
        var existing = await GetAsync<OpsStaff>(KStaff, username, ct);
        var all = await AllAsync<OpsStaff>(KStaff, ct);

        if (existing is null)
        {
            var level = i.Level ?? OpsLevels.Member;
            if (!OpsLevels.IsValid(level)) throw new OpsProblem(400, "Please choose a level.");
            if (level == OpsLevels.Owner && !me.IsOwner) throw new OpsProblem(403, "Only an owner can add another owner.");
            if (OpsPasswords.Problem(i.Password) is { } bad) throw new OpsProblem(400, "Temporary password: " + bad);
            var s = new OpsStaff
            {
                Username = username, DisplayName = Line(i.DisplayName, 60), Level = level,
                PasswordHash = OpsPasswords.Hash(i.Password!), MustChangePassword = true,
                Email = Line(i.Email, 200), Phone = Line(i.Phone, 40), CreatedAt = Now,
            };
            if (s.DisplayName.Length == 0) throw new OpsProblem(400, "Please enter their name.");
            if (!await _store.AddAsync(KStaff, username, Ser(s), ct)) throw new OpsProblem(409, "That username is taken.");
            await LogAsync(me.Name, "Added staff", username, $"{s.DisplayName}, {OpsLevels.Names[level]}", ct);
            return Ok(new { ok = true });
        }

        var changes = new List<string>();
        var touchesOwner = existing.Level == OpsLevels.Owner || i.Level == OpsLevels.Owner;
        if (touchesOwner && !me.IsOwner) throw new OpsProblem(403, "Only an owner can change an owner's account.");
        if (i.DisplayName is not null) existing.DisplayName = Line(i.DisplayName, 60) is { Length: > 0 } dn ? dn : existing.DisplayName;
        if (i.Email is not null) existing.Email = Line(i.Email, 200);
        if (i.Phone is not null) existing.Phone = Line(i.Phone, 40);
        if (i.Level is { } newLevel && newLevel != existing.Level)
        {
            if (!OpsLevels.IsValid(newLevel)) throw new OpsProblem(400, "Please choose a level.");
            if (existing.Username == me.Name) throw new OpsProblem(409, "You can't change your own level. Ask another owner.");
            if (existing.Level == OpsLevels.Owner && !OtherActiveOwner(all, existing.Username))
                throw new OpsProblem(409, "Xolve Ops must always have at least one active owner.");
            changes.Add($"level {OpsLevels.Names[existing.Level]} → {OpsLevels.Names[newLevel]}");
            existing.Level = newLevel;
        }
        if (i.Active is { } active && active != existing.Active)
        {
            if (existing.Username == me.Name) throw new OpsProblem(409, "You can't switch off your own account.");
            if (!active && existing.Level == OpsLevels.Owner && !OtherActiveOwner(all, existing.Username))
                throw new OpsProblem(409, "Xolve Ops must always have at least one active owner.");
            existing.Active = active;
            existing.SessionVersion++;
            changes.Add(active ? "switched on" : "switched off and signed out");
        }
        await PutAsync(KStaff, existing.Username, existing, ct);
        await LogAsync(me.Name, "Updated staff", existing.Username, string.Join("; ", changes), ct);
        return Ok(new { ok = true });
    }

    private static bool OtherActiveOwner(IEnumerable<OpsStaff> all, string except) =>
        all.Any(s => s.Username != except && s.Active && s.Level == OpsLevels.Owner);

    private async Task<OpsResult> ResetPasswordAsync(Me me, StaffIn i, CancellationToken ct)
    {
        Require(me, OpsActions.StaffManage);
        var s = await GetAsync<OpsStaff>(KStaff, Username(i.Username), ct) ?? throw new OpsProblem(404, "That person is not in Xolve Ops.");
        if (s.Level == OpsLevels.Owner && !me.IsOwner) throw new OpsProblem(403, "Only an owner can reset an owner's password.");
        if (s.Username == me.Name) throw new OpsProblem(409, "Use \"My account\" to change your own password.");
        if (OpsPasswords.Problem(i.Password) is { } bad) throw new OpsProblem(400, "Temporary password: " + bad);
        s.PasswordHash = OpsPasswords.Hash(i.Password!);
        s.MustChangePassword = true;
        s.SessionVersion++;
        s.FailedLogins = 0;
        s.LockedUntil = null;
        await PutAsync(KStaff, s.Username, s, ct);
        await LogAsync(me.Name, "Reset password", s.Username, "They must choose a new one when they next sign in", ct);
        return Ok(new { ok = true });
    }

    private async Task<OpsResult> SavePermissionsAsync(Me me, PermissionsIn i, CancellationToken ct)
    {
        Require(me, OpsActions.SettingsManage);
        var next = new Dictionary<string, List<string>>();
        foreach (var level in new[] { OpsLevels.Member, OpsLevels.Admin })
        {
            var key = level.ToString(CultureInfo.InvariantCulture);
            var list = i.Permissions is not null && i.Permissions.TryGetValue(key, out var l) ? l : [];
            next[key] = list.Where(OpsActions.IsValid).Distinct().ToList();
        }
        await PutAsync(KSetting, "permissions", new OpsPermissions { ByLevel = next }, ct);
        await LogAsync(me.Name, "Changed permissions", "levels",
            string.Join("; ", next.Select(kv => $"{OpsLevels.Names[int.Parse(kv.Key, CultureInfo.InvariantCulture)]}: {string.Join(", ", kv.Value)}")), ct);
        return Ok(new { ok = true, permissions = next });
    }

    // =====================================================================
    // Helpers
    // =====================================================================
    private async Task LogAsync(string by, string action, string target, string detail, CancellationToken ct)
    {
        // Newest first: RowKeys sort ascending, so invert the time.
        // The sequence keeps entries made in the same instant in the order they happened.
        var seq = int.MaxValue - Interlocked.Increment(ref _logSeq);
        var id = $"{DateTimeOffset.MaxValue.Ticks - Now.Ticks:D19}-{seq:D10}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3))}";
        var entry = new OpsLogEntry { At = Now, By = by, Action = action, Target = target, Detail = Short(detail, 500) };
        await _store.PutAsync(KLog, id, Ser(entry), ct);
    }

    private async Task<string> NewIdAsync(string kind, string prefix, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var id = $"{prefix}-{Now:yyMMdd}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(2))}";
            if (await _store.GetAsync(kind, id, ct) is null) return id;
        }
        throw new OpsProblem(500, "Could not create a new reference. Please try again.");
    }

    private async Task<string> StaffOrEmptyAsync(string? username, CancellationToken ct)
    {
        var u = (username ?? "").Trim().ToLowerInvariant();
        if (u.Length == 0) return "";
        return UsernameRegex().IsMatch(u) && await GetAsync<OpsStaff>(KStaff, u, ct) is { Active: true }
            ? u
            : throw new OpsProblem(400, "Please choose someone from the team.");
    }

    private static string Username(string? raw)
    {
        var u = (raw ?? "").Trim().ToLowerInvariant();
        if (!UsernameRegex().IsMatch(u))
            throw new OpsProblem(400, "Usernames are 2 to 32 characters: small letters, numbers, dots, dashes or underscores.");
        return u;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{1,31}$")]
    private static partial Regex UsernameRegex();

    private string Date(string? value, string what, bool allowEmpty)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0)
        {
            if (allowEmpty) return "";
            throw new OpsProblem(400, $"Please enter the {what}.");
        }
        if (!DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new OpsProblem(400, $"The {what} is not a valid date.");
        if (d.Year < 2020 || d > DateOnly.FromDateTime(Now.UtcDateTime).AddYears(5)) throw new OpsProblem(400, $"The {what} looks wrong.");
        return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string OneOf(string value, string[] allowed, string what) =>
        allowed.FirstOrDefault(a => string.Equals(a, value?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new OpsProblem(400, $"Please choose a {what} from the list.");

    private static string Line(string? s, int max)
    {
        var clean = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > max ? clean[..max] : clean;
    }

    private static string Text(string? s, int max)
    {
        var clean = new string((s ?? "").Replace("\r\n", "\n").Where(c => c == '\n' || !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > max ? clean[..max] : clean;
    }

    /// <summary>"₦5,000" or "$1,250.50".</summary>
    private static string Cash(string currency, decimal amount)
    {
        var symbol = currency switch { "NGN" => "₦", "USD" => "$", "GBP" => "£", "EUR" => "€", _ => currency + " " };
        return symbol + amount.ToString(amount % 1 == 0 ? "N0" : "N2", CultureInfo.InvariantCulture);
    }

    private static string Short(string s, int max = 80) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());

    private static string Ser<T>(T value) => JsonSerializer.Serialize(value, Json);

    private Task PutAsync<T>(string kind, string id, T value, CancellationToken ct) => _store.PutAsync(kind, id, Ser(value), ct);

    private async Task<T?> GetAsync<T>(string kind, string id, CancellationToken ct) where T : class =>
        id.Length == 0 || id.Length > 100 || id.IndexOfAny(['/', '\\', '#', '?']) >= 0 ? null
        : await _store.GetAsync(kind, id, ct) is { } json ? JsonSerializer.Deserialize<T>(json, Json) : null;

    private async Task<List<T>> AllAsync<T>(string kind, CancellationToken ct) =>
        (await _store.ListAsync(kind, null, ct)).Select(j => JsonSerializer.Deserialize<T>(j, Json)!).ToList();

    private static async Task<T> BodyAsync<T>(OpsRequest r, CancellationToken ct) where T : new()
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int n;
        while ((n = await r.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > MaxBodyBytes) throw new OpsProblem(413, "That is too much text to save at once.");
            buffer.Write(chunk, 0, n);
        }
        if (buffer.Length == 0) return new T();
        buffer.Position = 0;
        return await JsonSerializer.DeserializeAsync<T>(buffer, Json, ct) ?? new T();
    }

    // ---- request bodies ----
    private sealed class SetupIn { public string? Code { get; set; } public string? Username { get; set; } public string? DisplayName { get; set; } public string? Password { get; set; } public string? Email { get; set; } }
    private sealed class LoginIn { public string? Username { get; set; } public string? Password { get; set; } }
    private sealed class PasswordIn { public string? Current { get; set; } public string? New { get; set; } }
    private sealed class IdIn { public string? Id { get; set; } }
    private sealed class NoteIn { public string? Id { get; set; } public string? Text { get; set; } }

    private sealed class LeadIn
    {
        public string? Id { get; set; } public string? Kind { get; set; } public string? Service { get; set; }
        public string? Name { get; set; } public string? Email { get; set; } public string? Phone { get; set; }
        public string? ContactBy { get; set; } public string? Summary { get; set; } public string? Status { get; set; }
        public string? AssignedTo { get; set; }
    }

    private sealed class ConvertIn
    {
        public string? LeadId { get; set; } public string? ClientId { get; set; } public string? Title { get; set; }
        public string? Currency { get; set; } public decimal? Price { get; set; } public decimal? Discount { get; set; }
        public string? PaymentPlan { get; set; } public string? DueDate { get; set; } public string? AssignedTo { get; set; }
    }

    private sealed class ClientIn
    {
        public string? Id { get; set; } public string? Name { get; set; } public string? Company { get; set; }
        public string? Email { get; set; } public string? Phone { get; set; } public string? Country { get; set; }
        public string? Notes { get; set; }
    }

    private sealed class JobIn
    {
        public string? Id { get; set; } public string? ClientId { get; set; } public string? Service { get; set; }
        public string? Title { get; set; } public string? Currency { get; set; } public decimal? Price { get; set; }
        public decimal? Discount { get; set; } public string? PaymentPlan { get; set; } public string? Status { get; set; }
        public string? AssignedTo { get; set; } public string? StartDate { get; set; } public string? DueDate { get; set; }
    }

    private sealed class PaymentIn
    {
        public string? JobId { get; set; } public decimal? Amount { get; set; } public string? Date { get; set; }
        public string? Method { get; set; } public string? Reference { get; set; }
    }

    private sealed class ExpenseIn
    {
        public string? Id { get; set; } public string? Date { get; set; } public string? Category { get; set; }
        public string? Description { get; set; } public string? Currency { get; set; } public decimal? Amount { get; set; }
        public string? PaidBy { get; set; } public string? JobId { get; set; }
    }

    private sealed class StaffIn
    {
        public string? Username { get; set; } public string? DisplayName { get; set; } public int? Level { get; set; }
        public bool? Active { get; set; } public string? Email { get; set; } public string? Phone { get; set; }
        public string? Password { get; set; }
    }

    private sealed class PermissionsIn { public Dictionary<string, List<string>>? Permissions { get; set; } }
}
